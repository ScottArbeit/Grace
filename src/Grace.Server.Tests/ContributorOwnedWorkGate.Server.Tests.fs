namespace Grace.Server.Tests

open Grace.Server.Tests.BranchServerTestHelpers
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.Visibility
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Reflection
open System.Security.Cryptography
open System.Text
open Grace.Shared.Parameters.Cache
open Grace.Types.ArtifactGrant
open System.Threading.Tasks

/// Shared ZIP requests for the closed-gate and contributor-owned hosted cases.
module ZipDownloadTests =
    /// Encodes public-key coordinates and signatures for the Cache contract.
    let encode (bytes: byte array) =
        Convert
            .ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_')

    /// Exports the run's public key for preparation.
    let publicJwk (key: ECDsa) : P256PublicJwk =
        let parameters = key.ExportParameters(false)
        { Kty = "EC"; Crv = "P-256"; X = encode parameters.Q.X; Y = encode parameters.Q.Y }

    /// Redeem as Cache without forwarding the user's headers, and verify both links retrieve the selected ZIP.
    let verifyRetrievalAsync (caller: HttpClient) repositoryId directoryId =
        task {
            use! direct = DirectoryVersionServerTestHelpers.getZipFileResponseAsync caller repositoryId directoryId
            Assert.That(direct.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! link = deserializeContent<GraceReturnValue<Uri>> direct
            use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let parameters = PrepareDirectoryVersionZipParameters()
            parameters.RepositoryId <- repositoryId
            parameters.DirectoryVersionId <- string directoryId
            parameters.CachePublicKey <- publicJwk key
            use! response = caller.PostAsync("/cache/prepareDirectoryVersionZip", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! prepared = deserializeContent<GraceReturnValue<DirectoryVersionZipPreparation>> response
            let permit = prepared.ReturnValue.Permit
            let redemption = RedeemDirectoryVersionZipFillParameters()
            redemption.Permit <- permit

            redemption.Signature <-
                key.SignData(Encoding.UTF8.GetBytes(permit), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                |> encode

            use cache = PublishedAnswerCheck.CreateClient Client.BaseAddress
            use! redeemed = cache.PostAsync("/cache/redeemDirectoryVersionZipFill", createJsonContent redemption)
            Assert.That(redeemed.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! source = deserializeContent<GraceReturnValue<DirectoryVersionZipFillSource>> redeemed
            use storage = new HttpClient()
            let! directBytes = storage.GetByteArrayAsync(link.ReturnValue)
            let! cacheBytes = storage.GetByteArrayAsync(source.ReturnValue.SourceUri)
            Assert.That(prepared.ReturnValue.Artifact.DirectoryVersionId, Is.EqualTo(string directoryId))
            Assert.That(blake3Hex directBytes, Is.EqualTo(prepared.ReturnValue.Artifact.Blake3Hash))
            Assert.That((cacheBytes = directBytes), Is.True)
        }

/// Finds every request parameter that carries ownership or visibility, by name, in the OpenAPI document and in the
/// request types the server binds, including routes the OpenAPI document leaves out.
module ContributorOwnedWorkGateDiscovery =
    /// The request property names that can ask for contributor-owned work.
    let carriedNames = set [ "Visibility"; "Ownership" ]

    /// Every route a request type with those properties binds to. Request types outside this map fail discovery.
    let routesByRequestType =
        Map.ofList [ nameof Parameters.Branch.CreateBranchParameters, "/branch/create"
                     nameof Parameters.PromotionSet.CreatePromotionSetParameters, "/promotion-set/create"
                     nameof Parameters.Repository.SetRepositoryVisibilityParameters, "/repository/setVisibility" ]

    /// Returns the indented block that follows one exact line, up to the next line at the same or lower indent.
    let private blockAfter (lines: string array) (start: int) =
        let indent =
            lines[start].Length
            - lines[start].TrimStart().Length

        lines
        |> Seq.skip (start + 1)
        |> Seq.takeWhile (fun line ->
            String.IsNullOrWhiteSpace line
            || line.Length - line.TrimStart().Length > indent)
        |> Seq.toArray

    /// Reads, from the bundled OpenAPI document, each POST route whose request schema carries a property in
    /// `carriedNames`, directly or through `allOf`, with the names it carries.
    let fromOpenApi (openApiPath: string) =
        let lines = File.ReadAllLines openApiPath
        let schemasStart = Array.findIndex ((=) "  schemas:") lines
        let schemaLines = blockAfter lines schemasStart

        let schemas =
            schemaLines
            |> Array.indexed
            |> Array.choose (fun (index, line) ->
                if
                    line.Length > 4
                    && line.StartsWith("    ")
                    && not (line.StartsWith("     "))
                    && line.TrimEnd().EndsWith(":")
                then
                    Some(line.Trim().TrimEnd(':'), blockAfter schemaLines index)
                else
                    None)
            |> Map.ofArray

        let refName (line: string) =
            let marker = "#/components/schemas/"
            let at = line.IndexOf(marker, StringComparison.Ordinal)

            if at < 0 then
                None
            else
                Some(
                    line
                        .Substring(at + marker.Length)
                        .Trim('\'', '"', ' ')
                )

        let rec carried (schemaName: string) =
            match schemas.TryFind schemaName with
            | None -> Set.empty
            | Some block ->
                let direct =
                    block
                    |> Array.map (fun line -> line.Trim())
                    |> Array.filter (fun line -> line.EndsWith(":"))
                    |> Array.map (fun line -> line.TrimEnd(':'))
                    |> Array.filter carriedNames.Contains
                    |> Set.ofArray

                let inherited =
                    block
                    |> Array.filter (fun line -> line.TrimStart().StartsWith("- $ref:"))
                    |> Array.choose refName
                    |> Array.map carried
                    |> Set.unionMany

                Set.union direct inherited

        let pathsStart = Array.findIndex ((=) "paths:") lines
        let pathLines = blockAfter lines pathsStart

        pathLines
        |> Array.indexed
        |> Array.choose (fun (index, line) ->
            if
                line.StartsWith("  /")
                && line.TrimEnd().EndsWith(":")
            then
                let block = blockAfter pathLines index

                block
                |> Array.tryFindIndex (fun candidate -> candidate.Trim() = "post:")
                |> Option.bind (fun postIndex ->
                    blockAfter block postIndex
                    |> Array.skipWhile (fun candidate -> candidate.Trim() <> "requestBody:")
                    |> Array.tryPick (fun candidate -> if candidate.Contains("$ref:") then refName candidate else None))
                |> Option.map (fun schemaName -> line.Trim().TrimEnd(':'), carried schemaName)
            else
                None)
        |> Array.filter (fun (_, names) -> not names.IsEmpty)
        |> Map.ofArray

    /// Reads every request parameter type in Grace.Shared with a public property in `carriedNames`.
    let fromRequestTypes () =
        typeof<Parameters.Branch.CreateBranchParameters>.Assembly.GetTypes ()
        |> Array.filter (fun requestType ->
            not (isNull requestType.Namespace)
            && requestType.Namespace.StartsWith("Grace.Shared.Parameters", StringComparison.Ordinal))
        |> Array.choose (fun requestType ->
            let names =
                requestType.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
                |> Array.map (fun property -> property.Name)
                |> Array.filter carriedNames.Contains
                |> Set.ofArray

            if names.IsEmpty then None else Some(requestType.Name, names))
        |> Map.ofArray

/// With contributor-owned work switched off, every route that carries ownership or visibility either refuses
/// contributor-owned work or can't create it, and nothing stored ends up contributor-owned (Issue #1248). It runs once
/// with the setting left out of Grace.Server's environment, which is the default, and once with it set to false.
[<TestFixture("unset")>]
[<TestFixture("false")>]
[<NonParallelizable>]
[<FixtureLifeCycle(LifeCycle.SingleInstance)>]
type ContributorOwnedWorkGateServer(startupSetting: string) =
    /// The setting Grace.Server starts with: None leaves it out of the environment, so the server's default applies.
    let startupValue =
        match startupSetting with
        | "unset" -> None
        | "false" -> Some false
        | other -> invalidArg (nameof startupSetting) $"Unknown contributor-owned work startup setting '{other}'."

    /// The message both create routes answer while contributor-owned work is off.
    let refusal = "Contributor-owned work isn't enabled on this server."

    let mutable repositoryId = String.Empty
    let mutable main = Unchecked.defaultof<Branch.BranchDto>
    let attemptedBranchIds = List<string * bool>()
    let attemptedPromotionSetIds = List<string * bool>()

    /// Requires the shared hosted test state.
    let hostState () =
        HostState
        |> Option.defaultWith (fun () -> invalidOp "The hosted Grace.Server test state is unavailable.")

    /// Posts a Branch create with the given ownership and visibility and records whether it should have been stored.
    let createBranchAsync (visibility: string) (ownership: string) =
        task {
            let branchId = string (Guid.NewGuid())

            let parameters =
                Parameters.Branch.CreateBranchParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = branchId,
                    BranchName = $"Gate{Guid.NewGuid():N}",
                    ParentBranchId = string main.BranchId,
                    ParentBranchName = string main.BranchName,
                    ReferenceId = Guid.NewGuid(),
                    Visibility = visibility,
                    Ownership = ownership,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = Client.PostAsync("/branch/create", createJsonContent parameters)
            return branchId, response
        }

    /// Posts a PromotionSet create targeting main with the given visibility and ownership.
    let createPromotionSetAsync (visibility: string) (ownership: string) =
        task {
            let promotionSetId = string (Guid.NewGuid())

            let parameters =
                Parameters.PromotionSet.CreatePromotionSetParameters(TargetBranchId = string main.BranchId, Visibility = visibility, Ownership = ownership)

            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PromotionSetId <- promotionSetId
            parameters.CorrelationId <- generateCorrelationId ()
            let! response = Client.PostAsync("/promotion-set/create", createJsonContent parameters)
            return promotionSetId, response
        }

    /// Restarts Grace.Server with contributor-owned work off or unset and makes a fresh repository for this fixture.
    [<OneTimeSetUp>]
    member _.CloseGateAsync() =
        task {
            // Unset must mean absent: Grace.Server could otherwise inherit a value from the test process.
            if startupValue.IsNone then
                let inherited = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceContributorOwnedWorkEnabled

                if not (isNull inherited) then
                    invalidOp $"{Constants.EnvironmentVariables.GraceContributorOwnedWorkEnabled} is set in the test process, so the unset case can't run."

            do! AspireTestHost.restartGraceServerWithContributorOwnedWorkAsync (hostState ()) startupValue $"Issue #1248 gate closed ({startupSetting})"
            let! createdRepositoryId = createRepositoryAsync "ContributorOwnedGate"
            repositoryId <- createdRepositoryId
            let! response = getBranchByNameResponseAsync Client repositoryId "main"
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> response
            main <- returnValue.ReturnValue
        }

    /// Restores the hosted run's default, contributor-owned work on, for the fixtures that follow.
    [<OneTimeTearDown>]
    member _.ReopenGateAsync() =
        AspireTestHost.restartGraceServerWithContributorOwnedWorkAsync (hostState ()) (Some true) $"Issue #1248 gate reopened ({startupSetting})"

    /// Both startup settings preserve downloads for a reader of a published Repository-owned root.
    [<Test>]
    member _.ReachableZipDownloadsWithGateClosed() =
        task {
            let! repo, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "GateZip"
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repo Constants.RootDirectoryPath []
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repo branch root [ root ]
            let readerId = string (Guid.NewGuid())
            do! grantRepositoryRoleAsync repo readerId "RepositoryReader"
            use reader = createClientWithUserId readerId
            do! ZipDownloadTests.verifyRetrievalAsync reader repo root.DirectoryVersionId
        }

    /// Discovery by name finds exactly the request types and OpenAPI routes this fixture tries.
    [<Test>]
    member _.DiscoveryFindsEveryRouteThatCarriesOwnershipOrVisibility() =
        let openApiPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", "Grace.OpenAPI.yaml"))
        let openApiRoutes = ContributorOwnedWorkGateDiscovery.fromOpenApi openApiPath
        let requestTypes = ContributorOwnedWorkGateDiscovery.fromRequestTypes ()

        Assert.That(
            requestTypes.Keys |> Seq.sort |> Seq.toArray,
            Is.EqualTo(
                ContributorOwnedWorkGateDiscovery.routesByRequestType.Keys
                |> Seq.sort
                |> Seq.toArray
            ),
            "A request type that carries Visibility or Ownership needs a route in this fixture."
        )

        let knownRoutes =
            ContributorOwnedWorkGateDiscovery.routesByRequestType
            |> Map.toSeq
            |> Seq.map snd
            |> Set.ofSeq

        for KeyValue (route, names) in openApiRoutes do
            Assert.That(knownRoutes.Contains route, Is.True, $"OpenAPI route {route} carries {names} but this fixture doesn't try it.")

        Assert.That(openApiRoutes.TryFind "/branch/create", Is.EqualTo(Some(set [ "Ownership"; "Visibility" ])))
        Assert.That(openApiRoutes.TryFind "/repository/setVisibility", Is.EqualTo(Some(set [ "Visibility" ])))
        // The OpenAPI document leaves PromotionSet routes out (internalOnlyContract); the request type finds it.
        Assert.That(openApiRoutes.ContainsKey "/promotion-set/create", Is.False)
        Assert.That(requestTypes.TryFind(nameof Parameters.PromotionSet.CreatePromotionSetParameters), Is.EqualTo(Some(set [ "Ownership"; "Visibility" ])))

    /// POST /branch/create refuses ContributorOwned, in any case and with any visibility, and still creates ordinary Branches.
    member private _.BranchCreateRefusesContributorOwnedWorkAsync() =
        task {
            for visibility in [ ""; "Public"; "Private" ] do
                for ownership in
                    [
                        "ContributorOwned"
                        " contributorowned "
                    ] do
                    let! branchId, response = createBranchAsync visibility ownership
                    attemptedBranchIds.Add((branchId, false))
                    do! assertBadRequestGraceError refusal response

            for visibility, ownership in
                [
                    "", ""
                    "Public", "RepositoryOwned"
                    "Private", "RepositoryOwned"
                    "", "repositoryowned"
                ] do
                let! branchId, response = createBranchAsync visibility ownership
                attemptedBranchIds.Add((branchId, true))
                do! assertOk response
        }

    /// POST /promotion-set/create refuses Private or ContributorOwned, alone, together or conflicting, and still creates
    /// ordinary PromotionSets.
    member private _.PromotionSetCreateRefusesContributorOwnedWorkAsync() =
        task {
            for visibility, ownership in
                [
                    "Private", ""
                    "", "ContributorOwned"
                    "Private", "ContributorOwned"
                    " private ", "RepositoryOwned"
                    "Public", "contributorOwned"
                    "PRIVATE", ""
                ] do
                let! promotionSetId, response = createPromotionSetAsync visibility ownership
                attemptedPromotionSetIds.Add((promotionSetId, false))
                do! assertBadRequestGraceError refusal response

            for visibility, ownership in
                [
                    "", ""
                    "Public", ""
                    "", "RepositoryOwned"
                    "public", "RepositoryOwned"
                ] do
                let! promotionSetId, response = createPromotionSetAsync visibility ownership
                attemptedPromotionSetIds.Add((promotionSetId, true))
                do! assertOk response
        }

    /// POST /repository/setVisibility carries Visibility for the repository, which isn't contributor-owned work.
    member private _.RepositoryVisibilityCreatesNoContributorOwnedWorkAsync() =
        task {
            for visibility in [ "Private"; "Public"; "Private" ] do
                do! setRepositoryVisibilityAsync repositoryId visibility

                if visibility = "Public" then
                    for ownership in [ ""; " RepositoryOwned " ] do
                        let! branchId, response = createBranchAsync " private " ownership
                        attemptedBranchIds.Add((branchId, false))
                        do! assertBadRequestGraceError "A RepositoryOwned Branch in a Public Repository must be Public." response

                    let! controlId, control = createBranchAsync "" ""
                    attemptedBranchIds.Add((controlId, true))
                    do! assertOk control
                    let! read = getBranchResponseAsync Client repositoryId controlId
                    do! assertOk read
                    let! created = deserializeContent<GraceReturnValue<Branch.BranchDto>> read
                    Assert.That(created.ReturnValue.Visibility, Is.EqualTo(ResourceVisibility.Public))

            let! privateId, restored = createBranchAsync "Private" "RepositoryOwned"
            attemptedBranchIds.Add((privateId, true))
            do! assertOk restored
        }

    /// `grace branch create --ownership ContributorOwned` shows the server's refusal and fails.
    member private _.CliBranchCreateShowsTheRefusalAsync() =
        task {
            let! token = createPublicCliTokenAsync ()

            let! exitCode, output =
                withExplicitSdkConfigurationForServerAsync (fun () ->
                    task {
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)
                        Grace.SDK.Auth.setTokenProvider (fun () -> task { return Some token })
                        let config = Current()
                        config.OwnerId <- Guid.Parse(ownerId)
                        config.OrganizationId <- Guid.Parse(organizationId)
                        config.RepositoryId <- Guid.Parse(repositoryId)
                        config.BranchId <- main.BranchId
                        config.BranchName <- string main.BranchName

                        saveConfigFile (Path.Combine(config.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) config

                        return
                            runGraceCommandWithCapturedStdout [| "branch"
                                                                 "create"
                                                                 "--branch-name"
                                                                 $"GateCli{Guid.NewGuid():N}"
                                                                 "--parent-branch-name"
                                                                 string main.BranchName
                                                                 "--ownership"
                                                                 "ContributorOwned"
                                                                 "--do-not-switch" |]
                    })

            // The CLI prints the GraceError as JSON, which escapes the apostrophe, and Spectre can wrap a long line.
            let shown =
                String
                    .Join(" ", output.Split((null: char array), StringSplitOptions.RemoveEmptyEntries))
                    .Replace("\\u0027", "'")

            Assert.That(exitCode, Is.Not.Zero, output)
            Assert.That(shown, Does.Contain(refusal), output)
        }

    /// Nothing stored in the fixture's repository is contributor-owned, and no refused create was stored.
    member private _.NothingStoredIsContributorOwnedAsync() =
        task {
            let parameters =
                Parameters.Repository.GetBranchesParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    IncludeDeleted = true,
                    MaxCount = 1000,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = Client.PostAsync("/repository/getBranches", createJsonContent parameters)
            do! assertOk response
            let! branches = deserializeContent<GraceReturnValue<Branch.BranchDto array>> response

            let storedBranchIds =
                branches.ReturnValue
                |> Array.map (fun branch -> string branch.BranchId)
                |> Set.ofArray

            for branch in branches.ReturnValue do
                Assert.That(branch.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned), $"Branch {branch.BranchName}")
                let! references = getBranchReferencesAsync repositoryId (string branch.BranchId)

                for reference in references do
                    Assert.That(reference.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned), $"Reference {reference.ReferenceId}")

            Assert.That(attemptedBranchIds, Is.Not.Empty)

            for branchId, shouldExist in attemptedBranchIds do
                Assert.That(storedBranchIds.Contains branchId, Is.EqualTo(shouldExist), $"Branch {branchId}")

            Assert.That(attemptedPromotionSetIds, Is.Not.Empty)

            for promotionSetId, shouldExist in attemptedPromotionSetIds do
                let get = Parameters.PromotionSet.GetPromotionSetParameters()
                get.OwnerId <- ownerId
                get.OrganizationId <- organizationId
                get.RepositoryId <- repositoryId
                get.PromotionSetId <- promotionSetId
                get.CorrelationId <- generateCorrelationId ()
                let! response = Client.PostAsync("/promotion-set/get", createJsonContent get)
                let! body = response.Content.ReadAsStringAsync()

                // A PromotionSet that was never created reads back as 200 with an empty PromotionSetId.
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"PromotionSet {promotionSetId}: {body}")

                let promotionSet =
                    (deserialize<GraceReturnValue<PromotionSet.PromotionSetDto>> body)
                        .ReturnValue

                if shouldExist then
                    Assert.That(string promotionSet.PromotionSetId, Is.EqualTo(promotionSetId))
                    Assert.That(promotionSet.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))
                    Assert.That(promotionSet.Visibility, Is.EqualTo(ResourceVisibility.Public))
                else
                    Assert.That(promotionSet.PromotionSetId, Is.EqualTo(PromotionSetId.Empty), $"Refused PromotionSet {promotionSetId}")
        }

    /// Tries every discovered route with contributor-owned work off, then checks what the repository stored.
    [<Test>]
    member this.EveryRouteRefusesOrCreatesNoContributorOwnedWork() =
        task {
            do! this.BranchCreateRefusesContributorOwnedWorkAsync()
            do! this.PromotionSetCreateRefusesContributorOwnedWorkAsync()
            do! this.RepositoryVisibilityCreatesNoContributorOwnedWorkAsync()
            do! this.CliBranchCreateShowsTheRefusalAsync()
            do! this.NothingStoredIsContributorOwnedAsync()
        }
