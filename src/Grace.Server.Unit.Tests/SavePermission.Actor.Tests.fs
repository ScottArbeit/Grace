namespace Grace.Server.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Shared.Parameters.Branch
open Grace.Types.Authorization
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Visibility
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Claims
open System.Text
open System.Threading
open System.Threading.Tasks

/// Issue #1521: the Save permission check as it behaves today. Each Save runs through the real Branch.Save handler and the
/// real Branch grain, for a caller who has RepositoryReader, BranchWriter on the Branch, and Modify on one RelativePath.
/// The Branch never holds more than one Reference when a Save is checked, so no case depends on how References are ordered.
[<NonParallelizable>]
type SavePermissionActorTests() =

    /// A Save that changes one file under `changed` is accepted only when the caller's Modify rule covers that RelativePath.
    /// A refused Save sends nothing to a Reference grain. With `reactivated`, an accepted Save comes first, and a new
    /// activation of the Branch grain then checks the next Save against that saved Reference's tree.
    [<TestCase("src/client", "src/client", false, 200)>]
    [<TestCase("src/client", "src/client", true, 200)>]
    [<TestCase("src/client", "src/server", false, 403)>]
    [<TestCase("src/client", "src/server", true, 403)>]
    [<TestCase("src/server", "src/server", false, 200)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SaveIsAcceptedOnlyInsideTheAssignedPath(granted: string, changed: string, reactivated: bool, expectedStatus: int) =
        task {
            let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
            let branchId, parentBranchId = Guid.NewGuid(), Guid.NewGuid()
            let directoryVersions = Dictionary<Guid, DirectoryVersion>()

            /// A well-formed, unique hash; nothing here recomputes hashes from content.
            let newHash () = $"{Guid.NewGuid():N}{Guid.NewGuid():N}"

            /// Stores one DirectoryVersion holding `children` and `files`.
            let directory (path: string) (children: DirectoryVersion list) (files: FileVersion list) =
                let directoryVersion =
                    DirectoryVersion.CreateWithHashes
                        (Guid.NewGuid())
                        ownerId
                        organizationId
                        repositoryId
                        (RelativePath path)
                        (Sha256Hash(newHash ()))
                        (Blake3Hash(newHash ()))
                        (List<DirectoryVersionId>(
                            children
                            |> List.map (fun child -> child.DirectoryVersionId)
                        ))
                        (List<FileVersion>(files))
                        0L

                directoryVersions[directoryVersion.DirectoryVersionId] <- directoryVersion
                directoryVersion

            /// Stores `path` with one file whose content differs from every earlier version of it.
            let project (path: string) =
                directory
                    path
                    []
                    [
                        FileVersion.CreateWithHashes (RelativePath $"{path}/app.fs") (Sha256Hash(newHash ())) (Blake3Hash(newHash ())) String.Empty false 1L
                    ]

            let root client server =
                directory
                    Constants.RootDirectoryPath
                    [
                        directory "src" [ client; server ] []
                    ]
                    []

            let client, server = project "src/client", project "src/server"
            let baseline = root client server

            /// The two projects with a new version of the file under `path`, and nothing else changed.
            let change path (client, server) = if path = "src/client" then project path, server else client, project path

            /// The parent Branch's Promotion that this Branch was created on.
            let basedOn =
                { ReferenceDto.Default with
                    ReferenceId = Guid.NewGuid()
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = parentBranchId
                    DirectoryId = baseline.DirectoryVersionId
                    Sha256Hash = baseline.Sha256Hash
                    Blake3Hash = baseline.Blake3Hash
                    ReferenceType = ReferenceType.Promotion
                    ReferenceText = ReferenceText "base"
                }

            let createdMetadata = EventMetadata.New "branch-created" Constants.GraceSystemUser
            createdMetadata.Properties[ "basedOnReferenceDto" ] <- Utilities.serialize basedOn

            let branchCreated: BranchEvent =
                {
                    Event =
                        BranchEventType.Created(
                            branchId,
                            BranchName "assigned",
                            parentBranchId,
                            basedOn.ReferenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            [ ReferenceType.Save ],
                            ResourceVisibility.Public,
                            ResourceOwnership.RepositoryOwned,
                            UserId String.Empty
                        )
                    Metadata = createdMetadata
                }

            let branchDocument =
                StoredGrainDocument<List<BranchEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> stored)),
                    (fun () -> List<BranchEvent>())
                )

            branchDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<BranchEvent>([ branchCreated ]))))

            // What the Reference grains stored, in the form the Branch grain's queries return.
            let storedReferences = List<ReferenceEvent>()
            let referenceCommands = List<Guid * ReferenceCommand>()

            /// The Reference grain for one key. Handle records every command and stores a Create.
            let reference (key: Guid) =
                ActorTestHarness.dispatchProxy<IReferenceActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult false)
                    | "Handle" ->
                        let command = arguments[0] :?> ReferenceCommand
                        referenceCommands.Add((key, command))

                        match command with
                        | ReferenceCommand.Create (id, owner, organization, repository, branch, directoryId, sha256, blake3, referenceType, text, links, _) ->
                            let created: ReferenceEvent =
                                {
                                    Event =
                                        ReferenceEventType.Created(
                                            id,
                                            owner,
                                            organization,
                                            repository,
                                            branch,
                                            directoryId,
                                            sha256,
                                            blake3,
                                            referenceType,
                                            text,
                                            links,
                                            System.Text.Json.Serialization.Skippable.Skip
                                        )
                                    Metadata = arguments[1] :?> EventMetadata
                                }

                            storedReferences.Add created
                            let referenceDto = ReferenceDto.UpdateDto created ReferenceDto.Default
                            box (Task.FromResult(Ok(GraceReturnValue.Create referenceDto "save"): GraceResult<ReferenceDto>))
                        | other -> failwith $"Unexpected Reference command {other}."
                    | name -> failwith $"Unexpected Reference call {name}.")

            /// The DirectoryVersion grain for one key, over the trees stored above.
            let directoryVersion (key: Guid) =
                /// Lists a DirectoryVersion and everything below it.
                let rec reachable id =
                    seq {
                        yield { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = directoryVersions[id] }

                        for child in directoryVersions[id].Directories do
                            yield! reachable child
                    }

                ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult(Seq.head (reachable key)))
                    | "GetRecursiveDirectoryVersions" -> box (Task.FromResult(Orleans.Concurrency.Immutable(reachable key |> Seq.toArray)))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            /// The Repository's Library catalog, which owns no path here.
            let library =
                ActorTestHarness.dispatchProxy<IRepositoryLibraryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetAnchoredCatalog" ->
                        let version = Guid.NewGuid()

                        let catalog: Grace.Types.Library.LibraryCatalogDto =
                            {
                                RepositoryId = repositoryId
                                Version = version
                                Libraries = Array.empty
                                CreatedAt = Utilities.getCurrentInstant ()
                                CreatedBy = "test"
                                PreviousVersion = None
                            }

                        let anchored: Grace.Types.Library.LibraryAnchoredCatalogDto =
                            { Catalog = catalog; Anchor = { CommittedCursor = 0L; CatalogVersion = version } }

                        box (Task.FromResult anchored)
                    | name -> failwith $"Unexpected Library call {name}.")

            /// The caller's role assignment at one scope.
            let assignment scope roleId =
                {
                    Principal = { PrincipalType = PrincipalType.User; PrincipalId = "agent" }
                    Scope = scope
                    RoleId = roleId
                    Source = "test"
                    SourceDetail = None
                    CreatedAt = Utilities.getCurrentInstant ()
                }

            let assignments =
                [
                    assignment (Scope.Repository(ownerId, organizationId, repositoryId)) "RepositoryReader"
                    assignment (Scope.Branch(ownerId, organizationId, repositoryId, branchId)) "BranchWriter"
                ]

            /// The access-control grain for one scope key.
            let accessControl (scopeKey: string) =
                ActorTestHarness.dispatchProxy<IAccessControlActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetAssignments" ->
                        box (
                            Task.FromResult(
                                assignments
                                |> List.filter (fun assignment -> Grace.Actors.AccessControl.getScopeKey assignment.Scope = scopeKey)
                            )
                        )
                    | name -> failwith $"Unexpected access-control call {name}.")

            let pathPermissions: PathPermission list =
                [
                    {
                        Path = granted
                        Permissions =
                            List<ClaimPermission>(
                                [
                                    { Claim = "team"; DirectoryPermission = DirectoryPermission.Modify }
                                ]
                            )
                    }
                ]

            let repositoryPermission =
                ActorTestHarness.dispatchProxy<IRepositoryPermissionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "GetPathPermissions" -> box (Task.FromResult pathPermissions)
                    | name -> failwith $"Unexpected path-permission call {name}.")

            let mutable branchActivation = Unchecked.defaultof<IBranchActor>
            let timeout = TimeSpan.FromSeconds 30.0
            let turns = Dictionary<string, SimulatedGrainTurns>()

            /// One grain's turns, which run its calls one at a time as Orleans does, and its identity.
            let turnsAndId (grainType: string) (key: obj) =
                let name = $"{grainType}/{key}"

                if not (turns.ContainsKey name) then
                    turns[name] <- SimulatedGrainTurns(name, timeout)

                let grainKey =
                    match key with
                    | :? Guid as id -> GrainIdKeyExtensions.CreateGuidKey id
                    | _ -> IdSpan.Create(string key)

                turns[name], GrainId.Create(GrainType.Create grainType, grainKey)

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<IBranchActor> then
                        box (
                            (turnsAndId "branch" key
                             ||> ActorTestHarness.turnGated<IGatedBranchActor>)
                                branchActivation
                        )
                    elif grainInterface = typeof<IReferenceActor> then
                        box (
                            (turnsAndId "reference" key
                             ||> ActorTestHarness.turnGated<IRecordingReferenceActor>) (reference (unbox<Guid> key))
                        )
                    elif grainInterface = typeof<IDirectoryVersionActor> then
                        box (
                            (turnsAndId "directoryversion" key
                             ||> ActorTestHarness.turnGated<IGatedDirectoryVersionActor>) (directoryVersion (unbox<Guid> key))
                        )
                    elif grainInterface = typeof<IAccessControlActor> then
                        box (
                            (turnsAndId "accesscontrol" key
                             ||> ActorTestHarness.turnGated<IGatedAccessControlActor>) (accessControl (string key))
                        )
                    elif grainInterface = typeof<IRepositoryPermissionActor> then
                        box (
                            (turnsAndId "repositorypermission" key
                             ||> ActorTestHarness.turnGated<IGatedRepositoryPermissionActor>)
                                repositoryPermission
                        )
                    elif grainInterface = typeof<IRepositoryLibraryActor> then
                        box library
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            /// Starts a new activation of the Branch grain over its stored events.
            let activateBranch () =
                task {
                    let grain = Grace.Actors.Branch.BranchActor(branchDocument.Activate())
                    let grainId = GrainId.Create(GrainType.Create "branch", GrainIdKeyExtensions.CreateGuidKey branchId)
                    ActorTestHarness.attachGrain grain grainId factory ignore
                    do! grain.OnActivateAsync CancellationToken.None
                    branchActivation <- grain
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            /// Sends one Save of `tree` through the real handler as the caller, and returns its status code and body.
            let save (referenceId: Guid) (tree: DirectoryVersion) =
                task {
                    let correlationId = $"save-{referenceId:N}"
                    let parameters = CreateReferenceParameters()
                    parameters.BranchId <- string branchId
                    parameters.ReferenceId <- referenceId
                    parameters.DirectoryVersionId <- tree.DirectoryVersionId
                    parameters.Message <- "save"
                    parameters.CorrelationId <- correlationId

                    let context = DefaultHttpContext()
                    context.RequestServices <- services
                    context.Items[ Constants.CorrelationId ] <- correlationId

                    context.User <-
                        ClaimsPrincipal(
                            ClaimsIdentity(
                                [
                                    Claim(PrincipalMapper.GraceUserIdClaim, "agent")
                                    Claim(PrincipalMapper.GraceClaim, "team")
                                ],
                                "test"
                            )
                        )

                    context.Items[ nameof GraceIds ] <-
                        { GraceIds.Default with
                            OwnerId = ownerId
                            OwnerIdString = string ownerId
                            OrganizationId = organizationId
                            OrganizationIdString = string organizationId
                            RepositoryId = repositoryId
                            RepositoryIdString = string repositoryId
                            BranchId = branchId
                            BranchIdString = string branchId
                            HasOwner = true
                            HasOrganization = true
                            HasRepository = true
                            HasBranch = true
                        }

                    context.Request.ContentType <- "application/json"
                    context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Utilities.serialize parameters))
                    use response = new MemoryStream()
                    context.Response.Body <- response
                    let! _ = Grace.Server.Branch.Save (fun context -> Task.FromResult(Some context)) context
                    return context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray())
                }

            /// Answers the Branch grain's per-type query with the stored References of that type. Any other query finds none,
            /// because this Branch has no Promotion.
            let container =
                RecordingReferenceContainer (fun query _ ->
                    let requestedType =
                        query.GetQueryParameters()
                        |> Seq.tryPick (fun struct (name, value) -> if name = "@referenceType" then Some(string value) else None)

                    [
                        storedReferences
                        |> Seq.filter (fun stored ->
                            match stored.Event with
                            | ReferenceEventType.Created (_, _, _, _, _, _, _, _, referenceType, _, _, _) ->
                                requestedType = Some(Utilities.getDiscriminatedUnionCaseName referenceType)
                            | _ -> false)
                        |> Seq.map (fun stored -> box (Grace.Actors.Services.ReferenceEventValue(State = [| stored |])))
                        |> Seq.toArray
                    ])

            let referenceId = Guid.NewGuid()
            let mutable proposed = Unchecked.defaultof<DirectoryVersion>
            let mutable outcome = 0, String.Empty
            let mutable commandsBefore = 0
            use activity = (new Activity("save-permission")).Start()

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                        let previousContainer = Grace.Actors.Context.cosmosContainer
                        let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory

                        try
                            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                            Grace.Actors.Context.setCosmosContainer container
                            Grace.Server.ApplicationContext.loggerFactory <- NullLoggerFactory.Instance
                            do! activateBranch ()
                            let mutable current = client, server

                            if reactivated then
                                current <- change granted current
                                let! status, body = save (Guid.NewGuid()) (current ||> root)
                                Assert.That(status, Is.EqualTo 200, $"The Save before reactivation: {body}")
                                do! activateBranch ()

                            commandsBefore <- referenceCommands.Count
                            proposed <- change changed current ||> root
                            let! result = save referenceId proposed
                            outcome <- result
                        finally
                            Grace.Actors.Context.setActorStateStorageProvider previousProvider
                            Grace.Actors.Context.setCosmosContainer previousContainer
                            Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
                    }
                    :> Task)

            let created =
                referenceCommands
                |> Seq.skip commandsBefore
                |> Seq.map (fun (key, command) ->
                    match command with
                    | ReferenceCommand.Create (id, _, _, _, branch, directoryId, _, _, referenceType, _, _, _) -> key, id, branch, directoryId, referenceType
                    | other -> failwith $"Unexpected Reference command {other}.")
                |> Seq.toArray

            let expectedCreated =
                if expectedStatus = 200 then
                    [|
                        referenceId, referenceId, branchId, proposed.DirectoryVersionId, ReferenceType.Save
                    |]
                else
                    Array.empty

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(fst outcome, Is.EqualTo expectedStatus, snd outcome)
                    Assert.That(commandsBefore, Is.EqualTo(if reactivated then 1 else 0), "The Branch holds at most one Reference when the Save is checked.")
                    Assert.That(created, Is.EqualTo expectedCreated, "Only an accepted Save creates a Reference."))
            )
        }
