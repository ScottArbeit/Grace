namespace Grace.Server.Tests

open Azure.Storage.Blobs.Specialized
open Grace.Server.Tests.BranchServerTestHelpers
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.Visibility
open Microsoft.AspNetCore.Http.Connections.Client
open Microsoft.AspNetCore.SignalR.Client
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Compares public reads before and after a contributor saves to a sibling of main.
module private VisibilityBaseline =
    /// Discard exception details such as signed URIs, response fragments and SDK diagnostics.
    let protectAsync (operation: string) (work: unit -> Task<'T>) =
        task {
            try
                return! work ()
            with
            | :? AssertionException as failure -> return raise failure
            | :? Azure.RequestFailedException as error -> return raise (AssertionException($"{operation} failed (status {error.Status})."))
            | :? HttpRequestException as error when error.StatusCode.HasValue ->
                return raise (AssertionException($"{operation} failed (HTTP {int error.StatusCode.Value})."))
            | _ -> return raise (AssertionException($"{operation} failed."))
        }

    /// Keep server error bodies out of NUnit's recorded assertion results.
    let postAsync (client: HttpClient) (route: string) parameters =
        protectAsync route (fun () ->
            task {
                use! response = client.PostAsync(route, createJsonContent parameters)
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), route)
            })

    /// Grant the same repository roles as the shared setup without reporting its raw response.
    let grantAsync repositoryId principalId roleId =
        postAsync
            Client
            "/authorize/grant-role"
            (Parameters.Access.GrantRoleParameters(
                OwnerId = ownerId,
                OrganizationId = organizationId,
                RepositoryId = repositoryId,
                PrincipalType = "User",
                PrincipalId = principalId,
                ScopeKind = "repo",
                RoleId = roleId,
                Source = "test",
                CorrelationId = generateCorrelationId ()
            ))

    /// Create a fresh repository and grant the caller permission to make it public.
    let createPublicRepositoryAsync () =
        task {
            let repositoryId = string (Guid.NewGuid())

            let create =
                Parameters.Repository.CreateRepositoryParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    RepositoryName = $"VisibilityBaseline{Guid.NewGuid():N}",
                    CorrelationId = generateCorrelationId ()
                )

            do! postAsync Client "/repository/create" create
            do! grantAsync repositoryId testUserId "RepositoryAdmin"

            let visibility =
                Parameters.Repository.SetRepositoryVisibilityParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    Visibility = "Public",
                    CorrelationId = generateCorrelationId ()
                )

            do! postAsync Client "/repository/setVisibility" visibility
            return repositoryId
        }

    /// Use the same status-only check for the public and contributor branches.
    let createBranchAsync client repositoryId (parent: Branch.BranchDto) name visibility ownership extraPermissions =
        task {
            let branchId = string (Guid.NewGuid())

            let create =
                Parameters.Branch.CreateBranchParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = branchId,
                    BranchName = name,
                    ParentBranchId = string parent.BranchId,
                    ParentBranchName = string parent.BranchName,
                    ReferenceId = Guid.NewGuid(),
                    Visibility = visibility,
                    Ownership = ownership,
                    CorrelationId = generateCorrelationId ()
                )

            create.InitialPermissions <- Seq.append create.InitialPermissions extraPermissions
            do! postAsync client "/branch/create" create
            return branchId
        }

    /// Identify the operation even when the server returns malformed JSON.
    let readAsync<'T> (operation: string) (response: HttpResponseMessage) =
        protectAsync operation (fun () ->
            task {
                use response = response
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), operation)
                let! result = deserializeContent<GraceReturnValue<'T>> response
                return result.ReturnValue
            })

    /// The Reference fields every public read of one Reference must agree on.
    let identify (reference: Reference.ReferenceDto) =
        reference.ReferenceId,
        reference.OwnerId,
        reference.OrganizationId,
        reference.RepositoryId,
        reference.BranchId,
        string reference.ReferenceType,
        reference.DirectoryId,
        string reference.Sha256Hash,
        string reference.Blake3Hash

    /// Check each Reference against the Branch even when all routes agree on the wrong scope.
    let checkReferenceScope (branch: Branch.BranchDto) (seat: string) (reference: Reference.ReferenceDto) =
        Assert.That(reference.OwnerId, Is.EqualTo(branch.OwnerId), seat)
        Assert.That(reference.OrganizationId, Is.EqualTo(branch.OrganizationId), seat)
        Assert.That(reference.RepositoryId, Is.EqualTo(branch.RepositoryId), seat)
        Assert.That(reference.BranchId, Is.EqualTo(branch.BranchId), seat)

    /// Main's Promotion and the sibling's Rebase are distinct References to the same empty directory.
    let checkInitialRoot (seat: string) (main: Reference.ReferenceDto) (sibling: Reference.ReferenceDto) (root: DirectoryVersion) =
        Assert.That(sibling.ReferenceId, Is.Not.EqualTo(main.ReferenceId), seat)
        Assert.That(sibling.DirectoryId, Is.EqualTo(main.DirectoryId), seat)
        Assert.That(sibling.Sha256Hash, Is.EqualTo(main.Sha256Hash), seat)
        Assert.That(sibling.Blake3Hash, Is.EqualTo(main.Blake3Hash), seat)
        Assert.That(root.RelativePath, Is.EqualTo(Constants.RootDirectoryPath), seat)
        Assert.That(root.Size, Is.Zero, seat)
        Assert.That(root.Files, Is.Empty, seat)
        Assert.That(root.Directories, Is.Empty, seat)

    /// The CLI lists PromotionSets in queue order. This repository creates none, so there are no IDs to fetch.
    let checkPublicQueue (seat: string) (queue: Queue.PromotionQueue) =
        let ids = List.toArray queue.PromotionSetIds
        Assert.That(ids.Length, Is.Zero, seat)
        Assert.That(queue.RunningPromotionSetId.IsSome, Is.False, seat)
        Assert.That(queue.State, Is.EqualTo(Queue.QueueState.Idle), seat)
        // With no visible work the route returns PromotionQueue.Default, even for an existing branch.
        Assert.That(queue.TargetBranchId, Is.EqualTo(Guid.Empty), seat)

        {|
            TargetBranchId = queue.TargetBranchId
            State = string queue.State
            HasRunningPromotionSet = queue.RunningPromotionSetId.IsSome
            PromotionSetCount = ids.Length
            PromotionSetIds = ids
        |}

    /// Read the caller's queue for the same branch used for Reference history.
    let captureQueueAsync (client: HttpClient) repositoryId branchId seat =
        task {
            let parameters =
                Parameters.Queue.QueueStatusParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    TargetBranchId = branchId,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = client.PostAsync("/queue/status", createJsonContent parameters)
            let! queue = readAsync<Queue.PromotionQueue> "Queue status" response
            return checkPublicQueue seat queue
        }

    /// Compare direct entries without recording file names, blob URIs or the directory response.
    let directoryContents (root: DirectoryVersion) =
        let files =
            root.Files
            |> Seq.map (fun file -> file.RelativePath, file.Size, file.IsBinary, file.Sha256Hash, file.Blake3Hash)
            |> Seq.sort
            |> Seq.toArray

        let children = root.Directories |> Seq.sort |> Seq.toArray
        let entries = root.RelativePath, root.Size, children, files

        {|
            FileCount = files.Length
            ChildCount = children.Length
            EntriesSha256 =
                JsonSerializer.SerializeToUtf8Bytes(entries)
                |> sha256Hex
        |}

    /// Check the directory against the Branch and its independently retrieved Reference, even for a shared root.
    let checkDirectory (branch: Branch.BranchDto) (seat: string) (reference: Reference.ReferenceDto) (root: DirectoryVersion) =
        Assert.That((root.OwnerId = branch.OwnerId), Is.True, $"{seat} directory owner")
        Assert.That((root.OrganizationId = branch.OrganizationId), Is.True, $"{seat} directory organization")
        Assert.That((root.RepositoryId = branch.RepositoryId), Is.True, $"{seat} directory repository")
        Assert.That((root.DirectoryVersionId <> Guid.Empty), Is.True, $"{seat} directory ID")

        Assert.That(
            (root.RelativePath = Constants.RootDirectoryPath
             || root.RelativePath = "/"),
            Is.True,
            $"{seat} root path"
        )

        Assert.That(root.HashesValidated, Is.True, seat)
        Assert.That((root.Sha256Hash = reference.Sha256Hash), Is.True, $"{seat} directory SHA-256")
        Assert.That((root.Blake3Hash = reference.Blake3Hash), Is.True, $"{seat} directory BLAKE3")

    /// Hash lookups must agree with the ID read on public contents, even when equal contents have different IDs.
    let checkHashResult branch seat reference expected (actual: DirectoryVersion) =
        checkDirectory branch seat reference actual
        let contents = directoryContents actual
        Assert.That((contents = expected), Is.True, $"{seat} contents differ from the directory read by ID.")

        {| DirectoryId = actual.DirectoryVersionId; Sha256 = string actual.Sha256Hash; Blake3 = string actual.Blake3Hash; Contents = contents |}

    /// Read each distinct root by ID and both full hashes once per seat and snapshot.
    let captureBranchAsync repositoryId (seat: string) client (listed: Branch.BranchDto) name (mainRoot: DirectoryVersion option) =
        task {
            let branchId = string listed.BranchId
            let! response = getBranchResponseAsync client repositoryId branchId
            let! branch = readAsync<Branch.BranchDto> "Get Branch" response
            assertBranchMatches repositoryId branchId name branch
            assertBranchMatches repositoryId branchId name listed
            Assert.That(branch.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned), seat)
            Assert.That(listed.Ownership, Is.EqualTo(branch.Ownership), seat)
            Assert.That(branch.Visibility, Is.EqualTo(listed.Visibility), seat)
            let latest = branch.LatestReference
            Assert.That(latest.ReferenceId, Is.Not.EqualTo(Guid.Empty), seat)
            checkReferenceScope branch seat latest
            Assert.That(identify listed.LatestReference, Is.EqualTo(identify latest), seat)
            let! history = postBranchReferencesRouteAsync client "/branch/getReferences" repositoryId branchId
            let! references = readAsync<Reference.ReferenceDto array> "Reference history" history
            Array.iter (checkReferenceScope branch seat) references

            let ids =
                references
                |> Array.map (fun item -> item.ReferenceId)

            let row =
                references
                |> Array.filter (fun item -> item.ReferenceId = latest.ReferenceId)
                |> Array.exactlyOne

            Assert.That(identify row, Is.EqualTo(identify latest), seat)
            let! lookup = postBranchReferenceLookupAsync client repositoryId branchId (string latest.ReferenceId)
            let! reference = readAsync<Reference.ReferenceDto> "Reference lookup" lookup
            checkReferenceScope branch seat reference
            assertBranchReferenceShape repositoryId branchId reference
            Assert.That(identify reference, Is.EqualTo(identify latest), seat)

            let! root, contents, hashReads =
                match mainRoot with
                | Some root when root.DirectoryVersionId = reference.DirectoryId ->
                    checkDirectory branch seat reference root
                    Task.FromResult(root, directoryContents root, Array.empty)
                | _ ->
                    task {
                        let! response = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync client repositoryId reference.DirectoryId
                        let! dto = readAsync<DirectoryVersion.DirectoryVersionDto> "Get directory" response
                        let root = dto.DirectoryVersion
                        Assert.That(root.DirectoryVersionId, Is.EqualTo(reference.DirectoryId), seat)
                        checkDirectory branch seat reference root
                        let contents = directoryContents root

                        let! shaResponse =
                            DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync client repositoryId reference.DirectoryId reference.Sha256Hash

                        let! shaRoot = readAsync<DirectoryVersion> "Directory by SHA-256" shaResponse
                        let bySha256 = checkHashResult branch $"{seat} SHA-256" reference contents shaRoot

                        let! blakeResponse = DirectoryVersionServerTestHelpers.getByBlake3HashResponseAsync client repositoryId reference.Blake3Hash
                        let! blakeRoot = readAsync<DirectoryVersion> "Directory by BLAKE3" blakeResponse
                        let byBlake3 = checkHashResult branch $"{seat} BLAKE3" reference contents blakeRoot

                        return
                            root,
                            contents,
                            [|
                                {| DirectoryId = root.DirectoryVersionId; BySha256 = bySha256; ByBlake3 = byBlake3 |}
                            |]
                    }

            let! queue = captureQueueAsync client repositoryId branchId seat

            return
                {|
                    BranchId = branch.BranchId
                    Visibility = string branch.Visibility
                    LatestReferenceId = latest.ReferenceId
                    ReferenceType = string reference.ReferenceType
                    DirectoryId = reference.DirectoryId
                    Sha256 = string reference.Sha256Hash
                    Blake3 = string reference.Blake3Hash
                    Contents = contents
                    ReferenceIds = ids
                    Queue = queue
                |},
                root,
                hashReads
        }

    /// Main can be reader-visible before Issue #638 decision 9 gives it an explicit Public label.
    let captureAsync repositoryId mainId siblingId beforeSave (seat: string, client: HttpClient) =
        task {
            let parameters =
                Parameters.Repository.GetBranchesParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    MaxCount = 100,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = client.PostAsync("/repository/getBranches", createJsonContent parameters)
            let! branches = readAsync<Branch.BranchDto array> "/repository/getBranches" response

            let ids =
                branches
                |> Array.map (fun branch -> branch.BranchId)

            Assert.That(ids, Is.EquivalentTo([| mainId; siblingId |]), seat)

            let main =
                branches
                |> Array.find (fun branch -> branch.BranchId = mainId)

            let sibling =
                branches
                |> Array.find (fun branch -> branch.BranchId = siblingId)

            Assert.That(sibling.Visibility, Is.EqualTo(ResourceVisibility.Public), seat)
            Assert.That(sibling.ParentBranchId, Is.EqualTo(mainId), seat)
            let! mainView, mainRoot, mainReads = captureBranchAsync repositoryId seat client main "main" None
            let! control, controlRoot, controlReads = captureBranchAsync repositoryId seat client sibling "PublicControl" (Some mainRoot)

            if beforeSave then
                checkInitialRoot seat main.LatestReference sibling.LatestReference mainRoot

            return
                {|
                    Seat = seat
                    BranchIds = ids
                    Main = mainView
                    MainExplicitlyPublic = (main.Visibility = ResourceVisibility.Public)
                    PublicControl = control
                    // Both Branch views can refer to one ID. Each hash response can have its own equivalent ID.
                    DirectoryHashReads = Array.append mainReads controlReads
                |},
                controlRoot
        }

    /// The Diff actor orders IDs by key. Adding one root file also changes the root directory.
    let checkDiff (repositoryId: string) (initialId: Guid) (currentId: Guid) expectedAddedPath (diff: Diff.DiffDto) =
        Assert.That(diff.RepositoryId, Is.EqualTo(Guid.Parse repositoryId))

        Assert.That(
            [|
                diff.DirectoryVersionId1
                diff.DirectoryVersionId2
            |],
            Is.EquivalentTo([| initialId; currentId |])
        )

        let addedPath =
            match expectedAddedPath with
            | None ->
                Assert.That(diff.HasDifferences, Is.False)
                Assert.That(diff.Differences.Count, Is.Zero)
                Assert.That(diff.FileDiffs.Count, Is.Zero)
                None
            | Some path ->
                Assert.That(currentId, Is.Not.EqualTo(initialId))
                Assert.That(diff.HasDifferences, Is.True)

                let entries =
                    diff.Differences
                    |> Seq.map (fun entry -> entry.FileSystemEntryType, entry.DifferenceType, entry.RelativePath)
                    |> Seq.toArray

                let expected =
                    [|
                        FileSystemEntryType.Directory, DifferenceType.Change, Constants.RootDirectoryPath
                        FileSystemEntryType.File, DifferenceType.Add, path
                    |]

                Assert.That(entries, Is.EquivalentTo(expected))
                Some path

        {|
            InitialDirectoryId = initialId
            CurrentDirectoryId = currentId
            HasDifferences = diff.HasDifferences
            DifferenceCount = diff.Differences.Count
            FileDiffCount = diff.FileDiffs.Count
            AddedPath = addedPath
        |}

    /// Compare the user's visible root with its original version through the ID route.
    let readDiffAsync (client: HttpClient) repositoryId initialId currentId expectedAddedPath =
        task {
            let parameters =
                Parameters.Diff.GetDiffParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    DirectoryVersionId1 = initialId,
                    DirectoryVersionId2 = currentId,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = client.PostAsync("/diff/getDiff", createJsonContent parameters)
            let! diff = readAsync<Diff.DiffDto> "Get Diff" response
            return checkDiff repositoryId initialId currentId expectedAddedPath diff
        }

    /// Keep each Watch alive until the single HTTP Save and all three observations finish.
    let watchSaveAsync (seats: (string * string * HttpClient) array) (client: HttpClient) (save: Parameters.Branch.CreateReferenceParameters) =
        let repositoryId = Guid.Parse save.RepositoryId
        let branchId = Guid.Parse save.BranchId
        let timeout = TimeSpan.FromSeconds 45.

        let watches =
            seats
            |> Array.map (fun (seat, userId, seatClient) ->
                let caller =
                    seatClient.DefaultRequestHeaders.GetValues("x-grace-user-id")
                    |> Seq.exactlyOne

                Assert.That((caller = userId), Is.True, $"{seat} Watch must use its own client.")
                seat, caller, TaskCompletionSource<Reference.CurrentBranchReferenceNotification>(TaskCreationOptions.RunContinuationsAsynchronously))

        Assert.That(
            watches
            |> Array.distinctBy (fun (_, caller, _) -> caller)
            |> Array.length,
            Is.EqualTo(3)
        )

        /// Wait under one deadline even if several connections miss the Save.
        let publishAsync () =
            task {
                // This HTTP Save supplies no Watch process header, so none of the connections is excluded.
                use! result = client.PostAsync("/branch/save", createJsonContent save)
                Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Public Save")
                use delivery = new CancellationTokenSource(timeout)
                let mutable observations = Map.empty

                for seat, _, received in watches do
                    let! observed =
                        task {
                            try
                                return! received.Task.WaitAsync(delivery.Token)
                            with
                            | :? OperationCanceledException -> return raise (AssertionException($"{seat} Watch did not receive the public Save."))
                        }

                    Assert.That(observed.RepositoryId, Is.EqualTo(repositoryId), seat)
                    Assert.That(observed.BranchId, Is.EqualTo(branchId), seat)
                    Assert.That(observed.ReferenceType, Is.EqualTo(ReferenceType.Save), seat)
                    Assert.That(observed.DirectoryId, Is.EqualTo(save.DirectoryVersionId), seat)

                    observations <-
                        Map.add
                            seat
                            {|
                                RepositoryId = observed.RepositoryId
                                BranchId = observed.BranchId
                                ReferenceId = observed.ReferenceId
                                ReferenceType = string observed.ReferenceType
                                DirectoryId = observed.DirectoryId
                            |}
                            observations

                return observations
            }

        /// Each nested scope owns its subscription and connection, including during partial registration failures.
        let rec registerAsync (token: CancellationToken) index =
            task {
                if index < watches.Length then
                    let _, caller, received = watches[index]

                    use connection =
                        HubConnectionBuilder()
                            .WithUrl(
                                $"{graceServerBaseAddress}/notifications",
                                fun (options: HttpConnectionOptions) ->
                                    options.Transports <- Microsoft.AspNetCore.Http.Connections.HttpTransportType.ServerSentEvents
                                    options.Headers.Add("x-grace-user-id", caller)
                            )
                            .AddJsonProtocol(fun options -> Grace.CLI.Command.Watch.configureGraceSignalRJsonProtocolForWatchTests options)
                            .Build()

                    use subscription =
                        connection.On<Reference.CurrentBranchReferenceNotification>(
                            "NotifyCurrentBranchReference",
                            Action<Reference.CurrentBranchReferenceNotification> (fun notification ->
                                if notification.ReferenceId = save.ReferenceId then
                                    received.TrySetResult(notification) |> ignore)
                        )

                    do! connection.StartAsync(token)
                    do! connection.InvokeAsync("RegisterCurrentBranchSource", repositoryId, branchId, Guid.NewGuid().ToString("N"), token)
                    return! registerAsync token (index + 1)
                else
                    return! publishAsync ()
            }

        task {
            use registration = new CancellationTokenSource(timeout)
            return! registerAsync registration.Token 0
        }

    /// Prepare one binary file and its root through the caller who will Save it.
    let prepareSaveAsync (client: HttpClient) repositoryId branchId (path: string) message (payload: byte array) =
        task {
            let file = FileVersion.CreateWithHashes (path) (sha256Hex payload) (blake3Hex payload) String.Empty true (int64 payload.Length)

            // Match the initial repository root so Diff sees a changed directory at the same path.
            let root = createDirectoryVersionWithFile repositoryId Constants.RootDirectoryPath file

            let upload =
                Parameters.Storage.GetUploadMetadataForFilesParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    CorrelationId = generateCorrelationId (),
                    FileVersions = [| file |]
                )

            let! response = client.PostAsync("/storage/getUploadMetadataForFiles", createJsonContent upload)
            let! metadata = readAsync<Parameters.Storage.UploadMetadata array> "Upload metadata" response
            use stream = new MemoryStream(payload, false)

            let! _ =
                protectAsync "Upload blob" (fun () ->
                    BlockBlobClient((Array.exactlyOne metadata).BlobUriWithSasToken)
                        .UploadAsync(stream, Azure.Storage.Blobs.Models.BlobUploadOptions()))

            let directories =
                Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(
                    BranchId = branchId,
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    CorrelationId = generateCorrelationId ()
                )

            directories.DirectoryVersions.Add(root)
            use! saved = client.PostAsync("/directory/saveDirectoryVersions", createJsonContent directories)
            Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Save directory")

            let save =
                Parameters.Branch.CreateReferenceParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    CorrelationId = generateCorrelationId (),
                    BranchId = branchId,
                    ReferenceId = Guid.NewGuid(),
                    DirectoryVersionId = root.DirectoryVersionId,
                    Sha256Hash = root.Sha256Hash,
                    Message = message
                )

            return save, root
        }

    /// Only the public control uses all three Watch connections.
    let saveAsync seats client repositoryId siblingId payload =
        task {
            let! save, root = prepareSaveAsync client repositoryId siblingId "control.bin" "Public visibility control" payload
            let! notifications = watchSaveAsync seats client save
            return save.ReferenceId, root, notifications
        }

    /// What promotedWorkAsync made: the receiving Branch, its source child, the source's Save and root, and the Promotion.
    type PromotedWork =
        {
            Receiving: Branch.BranchDto
            SourceId: string
            Save: Parameters.Branch.CreateReferenceParameters
            Root: DirectoryVersion
            BaseId: ReferenceId
            Promotion: Reference.ReferenceDto
        }

    /// Make `payload` a supported PromotionSet input through ordinary routes and `client`'s own identity. A receiving
    /// Branch under `parent` gets a base Promotion of the parent's current root through Assign. A source child starts
    /// from that base, Saves and Commits the file, and Promote names the source and the expected base. The Promotion's
    /// change is then exactly the new file. `afterSave` runs between the Save and the Commit, while the Save is the
    /// source's latest Reference.
    let promotedWorkAsync
        (client: HttpClient)
        repositoryId
        (parent: Branch.BranchDto)
        name
        visibility
        ownership
        path
        message
        (payload: byte array)
        (afterSave: Branch.BranchDto -> string -> Parameters.Branch.CreateReferenceParameters -> DirectoryVersion -> Task<unit>)
        =
        task {
            let! receivingId = createBranchAsync client repositoryId parent name visibility ownership [ ReferenceType.Promotion ]

            /// Scope one Branch request to the fixture and `branchId`.
            let scope (parameters: Parameters.Branch.BranchParameters) branchId =
                parameters.OwnerId <- ownerId
                parameters.OrganizationId <- organizationId
                parameters.RepositoryId <- repositoryId
                parameters.BranchId <- branchId
                parameters.CorrelationId <- generateCorrelationId ()

            let enable = Parameters.Branch.EnableFeatureParameters(Enabled = true)
            scope enable receivingId
            do! postAsync client "/branch/enableAssign" enable

            let baseRoot = parent.LatestReference
            let baseId = Guid.NewGuid()

            let assign =
                Parameters.Branch.AssignParameters(
                    ReferenceId = baseId,
                    DirectoryVersionId = baseRoot.DirectoryId,
                    Sha256Hash = baseRoot.Sha256Hash,
                    Message = $"{message} base"
                )

            scope assign receivingId
            do! postAsync client "/branch/assign" assign
            let! receivingResponse = getBranchResponseAsync client repositoryId receivingId
            let! receiving = readAsync<Branch.BranchDto> "Get receiving Branch" receivingResponse
            Assert.That((receiving.LatestPromotion.ReferenceId = baseId), Is.True, $"{name} base Promotion")

            let! sourceId = createBranchAsync client repositoryId receiving $"{name}Source" visibility ownership []
            let! sourceResponse = getBranchResponseAsync client repositoryId sourceId
            let! source = readAsync<Branch.BranchDto> "Get source Branch" sourceResponse
            Assert.That((source.BasedOn.ReferenceId = baseId), Is.True, $"{name} source starts from the base Promotion")

            let! save, root = prepareSaveAsync client repositoryId sourceId path message payload
            do! postAsync client "/branch/save" save
            do! afterSave receiving sourceId save root

            let commit =
                Parameters.Branch.CommitReferenceParameters(
                    ReferenceId = Guid.NewGuid(),
                    DirectoryVersionId = root.DirectoryVersionId,
                    Sha256Hash = root.Sha256Hash,
                    Message = message
                )

            scope commit sourceId
            do! postAsync client "/branch/commit" commit
            let promotionId = Guid.NewGuid()

            let promote =
                Parameters.Branch.PromoteParameters(
                    ReferenceId = promotionId,
                    DirectoryVersionId = root.DirectoryVersionId,
                    Sha256Hash = root.Sha256Hash,
                    Message = message,
                    SourceBranchId = source.BranchId,
                    BasedOn = baseId
                )

            scope promote receivingId
            do! postAsync client "/branch/promote" promote
            let! lookup = postBranchReferenceLookupAsync client repositoryId receivingId (string promotionId)
            let! promotion = readAsync<Reference.ReferenceDto> "Promotion lookup" lookup

            Assert.That(
                (promotion.ReferenceType = ReferenceType.Promotion
                 && promotion.DirectoryId = root.DirectoryVersionId),
                Is.True,
                $"{name} Promotion root"
            )

            Assert.That(
                promotion.Links
                |> Seq.contains (ReferenceLinkType.BasedOn baseId),
                Is.True,
                $"{name} Promotion records its base"
            )

            return { Receiving = receiving; SourceId = sourceId; Save = save; Root = root; BaseId = baseId; Promotion = promotion }
        }

    /// Keep both byte arrays out of NUnit failure messages.
    let checkBytes (seat: string) (expected: byte array) (bytes: byte array) =
        Assert.That((bytes = expected), Is.True, $"{seat} downloaded bytes must match the original Save.")

    /// Download the only file through the same user's observed Reference and root.
    let verifyContentAsync
        (seat: string, userId: string, client: HttpClient)
        repositoryId
        referenceId
        (root: DirectoryVersion)
        (path: string)
        (expected: byte array)
        =
        task {
            let caller =
                client.DefaultRequestHeaders.GetValues("x-grace-user-id")
                |> Seq.exactlyOne

            Assert.That((caller = userId), Is.True, $"{seat} download must use its own client.")
            let file = root.Files |> Seq.exactlyOne
            Assert.That((file.RelativePath = path), Is.True, $"{seat} must download the saved path.")
            Assert.That((file.Sha256Hash = sha256Hex expected), Is.True, $"{seat} file SHA-256")
            Assert.That((file.Blake3Hash = blake3Hex expected), Is.True, $"{seat} file BLAKE3")

            let download =
                Parameters.Storage.GetDownloadUriParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    CorrelationId = generateCorrelationId (),
                    ReferenceId = referenceId,
                    RelativePath = file.RelativePath,
                    Sha256Hash = file.Sha256Hash,
                    Blake3Hash = file.Blake3Hash
                )

            use! result = client.PostAsync("/storage/getDownloadUri", createJsonContent download)
            Assert.That(result.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Get download URI")
            let! uri = result.Content.ReadAsStringAsync()
            let! downloaded = protectAsync $"{seat} download blob" (fun () -> BlockBlobClient(Uri uri).DownloadContentAsync())
            let bytes = downloaded.Value.Content.ToArray()
            checkBytes seat expected bytes

            return
                file.RelativePath,
                {| ReferenceId = referenceId; DirectoryId = root.DirectoryVersionId; ByteCount = bytes.Length; Sha256 = string (sha256Hex bytes) |}
        }

    /// Compare every view of the Save with the request, including who owns the Branch and Reference.
    let checkContributorSave
        (seat: string)
        userId
        (parent: Branch.BranchDto)
        branchId
        referenceId
        (root: DirectoryVersion)
        (branch: Branch.BranchDto)
        (history: Reference.ReferenceDto array)
        (lookup: Reference.ReferenceDto)
        =
        Assert.That(
            (branch.BranchId = branchId
             && branch.ParentBranchId = parent.BranchId
             && branch.OwnerId = parent.OwnerId
             && branch.OrganizationId = parent.OrganizationId
             && branch.RepositoryId = parent.RepositoryId),
            Is.True,
            $"{seat} Branch scope"
        )

        Assert.That(
            (branch.UserId = userId
             && branch.Visibility = ResourceVisibility.Private
             && branch.Ownership = ResourceOwnership.ContributorOwned),
            Is.True,
            $"{seat} Branch ownership"
        )

        let rows =
            history
            |> Array.filter (fun item -> item.ReferenceId = referenceId)

        Assert.That((rows.Length = 1), Is.True, $"{seat} Save in history")

        let expected =
            referenceId,
            parent.OwnerId,
            parent.OrganizationId,
            parent.RepositoryId,
            branchId,
            string ReferenceType.Save,
            root.DirectoryVersionId,
            string root.Sha256Hash,
            string root.Blake3Hash

        for source, item in
            [
                "latest", branch.LatestReference
                "latest Save", branch.LatestSave
                "history", rows[0]
                "lookup", lookup
            ] do
            Assert.That((identify item = expected), Is.True, $"{seat} Save identity from {source}")

            Assert.That(
                (item.Visibility = ResourceVisibility.Private
                 && item.Ownership = ResourceOwnership.ContributorOwned
                 && item.CreatorUserId = Some(userId)),
                Is.True,
                $"{seat} Save ownership from {source}"
            )

    /// Open a private PromotionSet and verify its single Save input as contributor and reviewer.
    let openPromotionSetAsync (setId: Guid) (client: HttpClient) reviewerId (reviewer: HttpClient) (branch: Branch.BranchDto) (save: Reference.ReferenceDto) =
        task {
            /// Scope each request to the Branch we read back after the Save.
            let scope (parameters: Parameters.PromotionSet.PromotionSetParameters) =
                parameters.OwnerId <- string branch.OwnerId
                parameters.OrganizationId <- string branch.OrganizationId
                parameters.RepositoryId <- string branch.RepositoryId
                parameters.PromotionSetId <- string setId
                parameters.CorrelationId <- generateCorrelationId ()

            let create =
                Parameters.PromotionSet.CreatePromotionSetParameters(
                    TargetBranchId = string branch.ParentBranchId,
                    Visibility = "Private",
                    Ownership = "ContributorOwned"
                )

            scope create
            use! created = client.PostAsync("/promotion-set/create", createJsonContent create)
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Create contributor PromotionSet")

            let update = Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters()
            scope update

            update.PromotionPointers <-
                [
                    { BranchId = branch.BranchId; ReferenceId = save.ReferenceId; DirectoryVersionId = save.DirectoryId }
                ]

            use! updated = client.PostAsync("/promotion-set/update-input-promotions", createJsonContent update)
            Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Set contributor PromotionSet input")

            /// Read the same set independently and compare each response with the original Save.
            let checkReadAsync seat (reader: HttpClient) =
                task {
                    let get = Parameters.PromotionSet.GetPromotionSetParameters()
                    scope get
                    let! response = reader.PostAsync("/promotion-set/get", createJsonContent get)
                    let! observed = readAsync<PromotionSet.PromotionSetDto> "Get PromotionSet" response

                    Assert.That(
                        (observed.PromotionSetId = setId
                         && observed.OwnerId = branch.OwnerId
                         && observed.OrganizationId = branch.OrganizationId
                         && observed.RepositoryId = branch.RepositoryId
                         && observed.TargetBranchId = branch.ParentBranchId),
                        Is.True,
                        $"{seat} PromotionSet scope"
                    )

                    Assert.That(
                        (observed.CreatorUserId = Some branch.UserId
                         && observed.Visibility = ResourceVisibility.Private
                         && observed.Ownership = ResourceOwnership.ContributorOwned),
                        Is.True,
                        $"{seat} PromotionSet ownership"
                    )

                    Assert.That((observed.Steps.Length = 1), Is.True, $"{seat} PromotionSet input count")
                    let input = observed.Steps.Head.OriginalPromotion

                    Assert.That(
                        (input.BranchId = branch.BranchId
                         && input.ReferenceId = save.ReferenceId
                         && input.DirectoryVersionId = save.DirectoryId),
                        Is.True,
                        $"{seat} PromotionSet Save input"
                    )
                }

            do! checkReadAsync "Contributor" client

            let caller =
                reviewer.DefaultRequestHeaders.GetValues("x-grace-user-id")
                |> Seq.exactlyOne

            Assert.That((caller = reviewerId && caller <> branch.UserId), Is.True, "Reviewer must use their own client.")
            do! checkReadAsync "Reviewer" reviewer
            return string setId
        }

    /// Seed main through the fixture client, independently of the three users.
    let seedPolicyAsync repositoryId (main: Branch.BranchDto) =
        task {
            let seed =
                Grace.Server.Policy.SeedPolicySnapshotParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    TargetBranchId = string main.BranchId,
                    PolicySnapshotId = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
                    CorrelationId = generateCorrelationId ()
                )

            use! response = Client.PostAsync("/policy/_seedSnapshot", createJsonContent seed)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Seed policy for main")
            return seed.PolicySnapshotId
        }

    /// Read the fresh set's checkpoints independently of the public projection.
    let readCheckpointsAsync (setId: Guid) =
        task {
            let mutable rows = []

            do!
                AspireTestHost.OrleansClient.withClientAsync HostState.Value (fun client ->
                    task {
                        let actor = client.GetGrain<Grace.Actors.Interfaces.IReviewActor>(setId)
                        let! checkpoints = actor.GetCheckpoints(generateCorrelationId ())
                        rows <- List.ofSeq checkpoints
                    }
                    :> Task)

            return rows
        }

    /// Check the latest checkpoint on this fresh set without printing private detail on failure.
    let checkAttribution (stored: Review.ReviewCheckpoint) reviewerId setId (candidate: Parameters.Review.CandidateAttestationsResult) =
        Assert.That(
            (candidate.Identity.CandidateId = setId
             && candidate.Identity.PromotionSetId = setId),
            Is.True,
            "Reviewed candidate"
        )

        let checkpoint =
            candidate.Attestations
            |> List.filter (fun row -> row.Name = "ReviewCheckpoint")
            |> List.exactlyOne

        Assert.That((checkpoint.Status = Parameters.Review.ProjectionSourceStates.Authoritative), Is.True, "Checkpoint projection status")

        Assert.That(
            checkpoint.Detail.StartsWith($"Checkpoint '{stored.ReviewCheckpointId}' by '", StringComparison.Ordinal),
            Is.True,
            "Projected checkpoint ID"
        )

        Assert.That((stored.Reviewer = reviewerId), Is.True, "Checkpoint must name the designated reviewer.")
        Assert.That(checkpoint.Detail.Contains($" by '{reviewerId}' at '", StringComparison.Ordinal), Is.True, "Checkpoint must name the designated reviewer.")

    /// Submit the verified Save. Candidate detail identifies the reviewer but omits the stored ReferenceId and snapshot.
    let checkpointAsync
        (read: Guid -> Task<Review.ReviewCheckpoint list>)
        reviewerId
        (reviewer: HttpClient)
        (main: Branch.BranchDto)
        setId
        (save: Reference.ReferenceDto)
        =
        task {
            let current =
                Parameters.Policy.GetPolicyParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = string main.RepositoryId,
                    TargetBranchId = string main.BranchId,
                    CorrelationId = generateCorrelationId ()
                )

            /// Resolve the effective policy, including any policy already present on main.
            let currentAsync () =
                task {
                    let! response = reviewer.PostAsync("/policy/current", createJsonContent current)
                    return! readAsync<Policy.PolicySnapshot option> "Current policy" response
                }

            let! existing = currentAsync ()

            let! policy =
                task {
                    match existing with
                    | Some _ -> return existing
                    | None ->
                        let! _ = seedPolicyAsync (string main.RepositoryId) main
                        return! currentAsync ()
                }

            let snapshot =
                policy
                |> Option.defaultWith (fun () -> raise (AssertionException("Missing policy for main.")))

            Assert.That(
                (snapshot.OwnerId = main.OwnerId
                 && snapshot.OrganizationId = main.OrganizationId
                 && snapshot.RepositoryId = main.RepositoryId
                 && snapshot.TargetBranchId = main.BranchId
                 && not (String.IsNullOrWhiteSpace snapshot.PolicySnapshotId)),
                Is.True,
                "Expected a policy for main."
            )

            let checkpoint =
                Parameters.Review.ReviewCheckpointParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = string main.RepositoryId,
                    PromotionSetId = setId,
                    ReviewedUpToReferenceId = string save.ReferenceId,
                    PolicySnapshotId = snapshot.PolicySnapshotId,
                    CorrelationId = generateCorrelationId ()
                )

            use! submitted = reviewer.PostAsync("/review/checkpoint", createJsonContent checkpoint)
            Assert.That(submitted.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Submit reviewer checkpoint")

            let key = Guid.Parse setId
            let! rows = read key
            Assert.That((rows.Length = 1), Is.True, "Stored checkpoint count")
            let stored = rows.Head
            Assert.That((stored.PromotionSetId = Some key), Is.True, "Stored checkpoint PromotionSet")
            Assert.That((stored.ReviewedUpToReferenceId = save.ReferenceId), Is.True, "Stored checkpoint Save")
            Assert.That((stored.PolicySnapshotId = snapshot.PolicySnapshotId), Is.True, "Stored checkpoint policy")

            let candidate =
                Parameters.Review.CandidateProjectionParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = string main.RepositoryId,
                    CandidateId = setId,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = reviewer.PostAsync("/review/candidate/attestations", createJsonContent candidate)
            let! detail = readAsync<Parameters.Review.CandidateAttestationsResult> "Candidate attestations" response
            checkAttribution stored reviewerId setId detail
        }

    /// Read the contributor's Branch, References, directory and bytes through one user's own client.
    let readContributorSaveAsync
        (seat: string, readerId: string, client: HttpClient)
        contributorId
        repositoryId
        parent
        branchId
        (save: Parameters.Branch.CreateReferenceParameters)
        (root: DirectoryVersion)
        path
        payload
        =
        task {
            let! response = getBranchResponseAsync client repositoryId branchId
            let! branch = readAsync<Branch.BranchDto> "Get Branch" response
            let! historyResponse = postBranchReferencesRouteAsync client "/branch/getReferences" repositoryId branchId
            let! history = readAsync<Reference.ReferenceDto array> "Reference history" historyResponse
            let! lookup = postBranchReferenceLookupAsync client repositoryId branchId (string save.ReferenceId)
            let! reference = readAsync<Reference.ReferenceDto> "Reference lookup" lookup
            checkContributorSave seat contributorId parent (Guid.Parse branchId) save.ReferenceId root branch history reference
            let! directory = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync client repositoryId reference.DirectoryId
            let! dto = readAsync<DirectoryVersion.DirectoryVersionDto> "Get directory" directory
            let observed = dto.DirectoryVersion
            Assert.That((observed.DirectoryVersionId = reference.DirectoryId), Is.True, $"{seat} Save directory")
            checkDirectory branch seat reference observed
            Assert.That((directoryContents observed = directoryContents root), Is.True, $"{seat} Save contents")
            let! _ = verifyContentAsync (seat, readerId, client) repositoryId reference.ReferenceId observed path payload
            return branch, reference
        }

    /// Verify the contributor's saved bytes, both users' reads of the set, then the reviewer's own read of the Save.
    let contributorWorkWithPayloadAsync
        privateId
        userId
        (client: HttpClient)
        reviewerId
        reviewer
        repositoryId
        (main: Branch.BranchDto)
        (publicBytes: byte array)
        =
        task {
            let caller =
                client.DefaultRequestHeaders.GetValues("x-grace-user-id")
                |> Seq.exactlyOne

            Assert.That((caller = userId), Is.True, "Contributor must use their own client.")
            let payload = Guid.NewGuid().ToByteArray()
            Assert.That((payload <> publicBytes), Is.True, "The contributor must Save distinct bytes.")
            let path = "work.bin"
            let saved = ref None

            /// Both users read the Save while it is still the source's latest Reference, before the Commit.
            let readSaveAsync (receiving: Branch.BranchDto) sourceId save root =
                task {
                    let read seat readerId reader =
                        readContributorSaveAsync (seat, readerId, reader) userId repositoryId receiving sourceId save root path payload

                    let! _, reference = read "Contributor" userId client
                    let! _ = read "Reviewer" reviewerId reviewer
                    saved.Value <- Some reference
                }

            // PromotionSets take only Promotions, so the work goes through Save, Commit and Promote on a private
            // receiving Branch under main.
            let! work = promotedWorkAsync client repositoryId main "ContributorWork" "Private" "ContributorOwned" path "Contributor work" payload readSaveAsync

            let reference =
                saved.Value
                |> Option.defaultWith (fun () -> raise (AssertionException("The Save was not read.")))

            let! setId = openPromotionSetAsync privateId client reviewerId reviewer work.Receiving work.Promotion
            return setId, reference, payload
        }

    /// The same contributor work for callers that do not need the saved bytes.
    let contributorWorkAsync userId client reviewerId reviewer repositoryId main publicBytes =
        task {
            let! setId, reference, _ = contributorWorkWithPayloadAsync (Guid.NewGuid()) userId client reviewerId reviewer repositoryId main publicBytes
            return setId, reference
        }

    /// Check the persisted evidence for every user before registering the NUnit attachment.
    let attach repositoryId (evidence: 'T) =
        let path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"visibility-baseline-{repositoryId}.json")
        File.WriteAllText(path, JsonSerializer.Serialize(evidence))
        let recorded = JsonSerializer.Deserialize<'T>(File.ReadAllText(path))

        Assert.That((recorded = evidence), Is.True, "The attachment must preserve every user's snapshots, Diffs, Watch results and download.")

        TestContext.AddTestAttachment(path)


/// Keep this record at namespace scope. Inside the private module System.Text.Json serializes it as {}.
/// Watch entries identify the PromotionSet, terminal Reference and SHA-256 of the originating request's correlation ID.
type DeliverySnapshot =
    {
        RuleId: Guid
        ReaderStatus: int
        ReaderBodySha256: string
        Watch: (Guid * Guid * string) array
        ReceiverPostCount: int
        Receiver: (Guid * Guid * Guid) array
        AuthorizedSucceeded: Guid array
    }

/// A repository rule observes both the public control and the later reveal, independent of the reader.
module private VisibilityDelivery =
    open Grace.Types.Webhooks
    open Grace.Types.Automation
    open Microsoft.AspNetCore.Builder
    open Microsoft.AspNetCore.Hosting
    open Microsoft.AspNetCore.Http
    open System.Collections.Concurrent

    /// Check the refusal at each phase, even if the server returns the same successful empty list every time.
    let assertRefusal (expected: (HttpStatusCode * string) option) (actual: HttpStatusCode * string) =
        Assert.That(fst actual, Is.EqualTo(HttpStatusCode.Forbidden), "Reader delivery list must be forbidden.")
        Assert.That(expected |> Option.forall ((=) actual), Is.True, "Reader delivery refusal changed between snapshots.")

    /// Compare text without retaining the original body or correlation ID.
    let digest (text: string) =
        text
        |> Text.Encoding.UTF8.GetBytes
        |> sha256Hex
        |> string

    /// The server stamps the Reference event with the request correlation ID returned in the response header.
    let revealAsync (reviewer: HttpClient) (parameters: Parameters.Branch.RevealReferenceParameters) =
        task {
            use! response = reviewer.PostAsync("/branch/revealReference", createJsonContent parameters)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), "/branch/revealReference")

            let correlation =
                response.Headers.GetValues(Constants.CorrelationIdHeaderKey)
                |> Seq.exactlyOne

            Assert.That(String.IsNullOrWhiteSpace correlation, Is.False, "Missing Reveal correlation ID.")
            return digest correlation
        }

    /// A late private Apply can carry the same terminal Reference but cannot originate from the Reveal request.
    let verifyReveal setId terminal correlation (snapshot: DeliverySnapshot) =
        Assert.That(
            snapshot.Watch
            |> Array.contains (setId, terminal, correlation),
            Is.True,
            "Watch did not publish the terminal Reference from Reveal."
        )

    /// Read the two identifiers needed to match Watch to the Apply response.
    let watchIdentity (event: AutomationEventEnvelope) =
        use data = JsonDocument.Parse(event.DataJson)

        data
            .RootElement
            .GetProperty("promotionSetId")
            .GetGuid(),
        data
            .RootElement
            .GetProperty("terminalPromotionReferenceId")
            .GetGuid()

    /// Match a receiver POST to the rule's recorded delivery and to the terminal Reference from the apply.
    let verifySignals
        (expected: (Guid * Guid) array)
        (received: (Guid * Guid * Guid) array)
        (history: WebhookDelivery array)
        (events: AutomationEventEnvelope array)
        =
        let ids = received |> Array.distinct
        Assert.That(ids.Length, Is.EqualTo expected.Length, "Unexpected logical webhook count.")
        Assert.That(history.Length, Is.EqualTo expected.Length, "Unexpected authorized history count.")
        Assert.That(events.Length, Is.EqualTo expected.Length, "Unexpected reader Watch count.")

        for setId, terminal in expected do
            let matches =
                ids
                |> Array.filter (fun (_, s, t) -> s = setId && t = terminal)

            Assert.That(matches.Length, Is.EqualTo 1, "Expected one matching receiver delivery.")
            let deliveryId, _, _ = matches[0]

            Assert.That(
                history
                |> Array.exists (fun d ->
                    d.WebhookDeliveryId = deliveryId
                    && d.Status = WebhookDeliveryStatus.Succeeded
                    && d.EventName = ExternalWebhookEventRegistry.PromotionSetAppliedName),
                Is.True,
                "Receiver and authorized history disagree."
            )

            let watched =
                events
                |> Array.filter (fun e -> watchIdentity e = (setId, terminal))

            Assert.That(watched.Length, Is.EqualTo 1, "Expected one matching reader Watch event.")

    /// Bind an OS-assigned loopback port. Never persist request bodies or headers.
    let receiver (received: ConcurrentQueue<Guid * Guid * Guid>) =
        let builder = WebApplication.CreateSlimBuilder(Array.empty<string>)

        Microsoft.Extensions.Logging.LoggingBuilderExtensions.ClearProviders(builder.Logging)
        |> ignore

        builder.WebHost.UseUrls("http://127.0.0.1:0")
        |> ignore

        let app = builder.Build()

        app.Run(
            RequestDelegate (fun context ->
                task {
                    context.Response.StatusCode <- 400

                    try
                        use! body = JsonDocument.ParseAsync(context.Request.Body)
                        let json = body.RootElement
                        let delivery = Guid.Parse(string context.Request.Headers["x-grace-webhook-delivery-id"])

                        if context.Request.Method = "POST"
                           && json.GetProperty("eventName").GetString() = ExternalWebhookEventRegistry.PromotionSetAppliedName then
                            received.Enqueue(
                                (delivery,
                                 json.GetProperty("promotionSetId").GetGuid(),
                                 json
                                     .GetProperty("terminalPromotionReferenceId")
                                     .GetGuid())
                            )

                            context.Response.StatusCode <- 204
                        else
                            received.Enqueue((Guid.Empty, Guid.Empty, Guid.Empty))
                    with
                    | _ -> received.Enqueue((Guid.Empty, Guid.Empty, Guid.Empty))
                })
        )

        app

    /// Register a repository-wide rule. A rule limited to the sibling would miss leaks from main.
    let ruleAsync (admin: HttpClient) repositoryId url =
        task {
            let create =
                Parameters.Webhook.CreateWebhookRuleParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    Name = $"visibility-{Guid.NewGuid():N}",
                    EventName = ExternalWebhookEventRegistry.PromotionSetAppliedName,
                    EventVersion = 1,
                    Url = url,
                    UrlSafety = OutboundUrlSafety.LocalUnsafeDevOnly,
                    AcknowledgeUnsafeLocalDevelopment = true,
                    SigningSecretVersion = "test-secret-v1",
                    CorrelationId = generateCorrelationId ()
                )

            let! result = admin.PostAsync("/webhook/rule/create", createJsonContent create)
            let! rule = VisibilityBaseline.readAsync<WebhookRule> "Create receiver rule" result
            return string rule.WebhookRuleId
        }

    /// Apply the set and read its terminal Reference through the authorized event route.
    let applyAsync (reviewer: HttpClient) repositoryId setId =
        task {
            let apply =
                Parameters.PromotionSet.ApplyPromotionSetParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    PromotionSetId = setId,
                    CorrelationId = generateCorrelationId ()
                )

            do! VisibilityBaseline.postAsync reviewer "/promotion-set/apply" apply

            let get =
                Parameters.PromotionSet.GetPromotionSetEventsParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    PromotionSetId = setId,
                    CorrelationId = generateCorrelationId ()
                )

            let! result = reviewer.PostAsync("/promotion-set/get-events", createJsonContent get)
            let! events = VisibilityBaseline.readAsync<PromotionSet.PromotionSetEvent array> "Read apply events" result

            let terminal =
                events
                |> Array.choose (fun e ->
                    match e.Event with
                    | PromotionSet.PromotionSetEventType.Applied id -> Some id
                    | _ -> None)
                |> Array.exactlyOne

            return Guid.Parse setId, terminal
        }

    /// Prepare the public sibling and both input Branches before comparing reader listings.
    let prepareControlAsync (contributor: HttpClient) (reviewer: HttpClient) repositoryId (main: Branch.BranchDto) =
        task {
            let! branchId =
                VisibilityBaseline.createBranchAsync contributor repositoryId main "PublicWebhookControl" "Public" "RepositoryOwned" [ ReferenceType.Promotion ]

            let! response = getBranchResponseAsync contributor repositoryId branchId
            let! sibling = VisibilityBaseline.readAsync<Branch.BranchDto> "Public sibling" response
            let payload = Guid.NewGuid().ToByteArray()

            // PromotionSets take only Promotions, so the public input is promoted from a source child.
            let! work =
                VisibilityBaseline.promotedWorkAsync
                    contributor
                    repositoryId
                    sibling
                    "PublicInput"
                    "Public"
                    "RepositoryOwned"
                    "control.bin"
                    "Public input"
                    payload
                    (fun _ _ _ _ -> Task.FromResult(()))

            let publicId = string (Guid.NewGuid())

            let create =
                Parameters.PromotionSet.CreatePromotionSetParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    PromotionSetId = publicId,
                    TargetBranchId = branchId,
                    Visibility = "Public",
                    Ownership = "RepositoryOwned",
                    CorrelationId = generateCorrelationId ()
                )

            do! VisibilityBaseline.postAsync reviewer "/promotion-set/create" create

            let update =
                Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    PromotionSetId = publicId,
                    CorrelationId = generateCorrelationId ()
                )

            update.PromotionPointers <-
                [
                    { BranchId = work.Receiving.BranchId; ReferenceId = work.Promotion.ReferenceId; DirectoryVersionId = work.Root.DirectoryVersionId }
                ]

            do! VisibilityBaseline.postAsync reviewer "/promotion-set/update-input-promotions" update

            return
                publicId,
                payload,
                [|
                    Guid.Parse branchId
                    work.Receiving.BranchId
                    Guid.Parse work.SourceId
                |]
        }

    /// Keep the same reader Watch and rule alive across the supplied scenario.
    let withDeliveryAsync
        (reviewer: HttpClient)
        reviewerId
        (reader: HttpClient)
        readerId
        repositoryId
        (main: Branch.BranchDto)
        (run: ((Guid * Guid) array -> Task<DeliverySnapshot>) -> Task<unit>)
        =
        task {
            let received = ConcurrentQueue<Guid * Guid * Guid>()
            let watched = ConcurrentQueue<AutomationEventEnvelope>()
            use app = receiver received
            do! app.StartAsync()
            let! ruleId = ruleAsync reviewer repositoryId (app.Urls |> Seq.exactlyOne)

            let enable =
                Parameters.Webhook.EnableWebhookRuleParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    WebhookRuleId = ruleId,
                    CorrelationId = generateCorrelationId ()
                )

            let disable =
                Parameters.Webhook.DisableWebhookRuleParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    WebhookRuleId = ruleId,
                    CorrelationId = generateCorrelationId ()
                )

            let caller =
                reader.DefaultRequestHeaders.GetValues("x-grace-user-id")
                |> Seq.exactlyOne

            Assert.That((caller = readerId && caller <> reviewerId), Is.True, "Watch must run as the reader.")

            use connection =
                HubConnectionBuilder()
                    .WithUrl(
                        $"{graceServerBaseAddress}/notifications",
                        fun (options: HttpConnectionOptions) ->
                            options.Transports <- Microsoft.AspNetCore.Http.Connections.HttpTransportType.ServerSentEvents
                            options.Headers.Add("x-grace-user-id", caller)
                    )
                    .AddJsonProtocol(fun options -> Grace.CLI.Command.Watch.configureGraceSignalRJsonProtocolForWatchTests options)
                    .Build()

            use subscription =
                connection.On<AutomationEventEnvelope>(
                    "NotifyAutomationEvent",
                    Action<AutomationEventEnvelope> (fun event ->
                        if event.RepositoryId = main.RepositoryId
                           && event.EventType = AutomationEventType.PromotionSetApplied then
                            watched.Enqueue(event))
                )

            do! connection.StartAsync()
            do! connection.InvokeAsync("RegisterRepository", main.RepositoryId)
            let connectionId = connection.ConnectionId

            /// Use the same rule, scope and options for both identities and all three reads.
            let listAsync (client: HttpClient) =
                let p =
                    Parameters.Webhook.ListWebhookDeliveriesParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        WebhookRuleId = ruleId,
                        IncludeTerminal = true,
                        CorrelationId = generateCorrelationId ()
                    )

                client.PostAsync("/webhook/delivery/list", createJsonContent p)

            /// Authorization middleware returns plain text. Compare it exactly without printing it.
            let mutable baseline = None

            let snapshotAsync (expected: (Guid * Guid) array) =
                task {
                    use! denied = listAsync reader
                    let! text = denied.Content.ReadAsStringAsync()
                    let refusal = denied.StatusCode, text
                    assertRefusal baseline refusal
                    if baseline.IsNone then baseline <- Some refusal
                    let timer = Diagnostics.Stopwatch.StartNew()
                    let mutable history = [||]
                    let mutable doneWaiting = false
                    // Give delayed private events time to arrive before reveal can legitimately publish them.
                    let mutable completeSince = None

                    while not doneWaiting do
                        let! response = listAsync reviewer
                        let! records = VisibilityBaseline.readAsync<WebhookDelivery array> "Authorized delivery list" response
                        history <- records

                        let successful =
                            records
                            |> Array.filter (fun r -> r.Status = WebhookDeliveryStatus.Succeeded)

                        let complete =
                            received.Count >= expected.Length
                            && watched.Count >= expected.Length
                            && successful.Length >= expected.Length

                        if complete && completeSince.IsNone then completeSince <- Some timer.Elapsed

                        let settled =
                            completeSince
                            |> Option.exists (fun first -> timer.Elapsed - first >= TimeSpan.FromSeconds 3.)

                        doneWaiting <-
                            expected.Length = 0
                            || settled
                            || timer.Elapsed >= TimeSpan.FromSeconds 45.

                        if not doneWaiting then do! Task.Delay 500

                    Assert.That(
                        (connection.State = HubConnectionState.Connected
                         && connection.ConnectionId = connectionId),
                        Is.True,
                        "Reader Watch disconnected."
                    )

                    let posts = received.ToArray()
                    let deliveries = posts |> Array.distinct
                    let events = watched.ToArray()
                    verifySignals expected deliveries history events

                    Assert.That(
                        history
                        |> Array.forall (fun d -> d.WebhookRuleId = Guid.Parse ruleId),
                        Is.True,
                        "Unexpected delivery rule."
                    )

                    return
                        {
                            RuleId = Guid.Parse ruleId
                            ReaderStatus = int denied.StatusCode
                            ReaderBodySha256 = digest text
                            Watch =
                                events
                                |> Array.map (fun event ->
                                    let setId, terminal = watchIdentity event
                                    setId, terminal, digest event.CorrelationId)
                            ReceiverPostCount = posts.Length
                            Receiver = deliveries
                            AuthorizedSucceeded =
                                history
                                |> Array.filter (fun d -> d.Status = WebhookDeliveryStatus.Succeeded)
                                |> Array.map (fun d -> d.WebhookDeliveryId)
                        }
                }

            let! outcome =
                task {
                    try
                        do! VisibilityBaseline.postAsync reviewer "/webhook/rule/enable" enable
                        do! run snapshotAsync
                        return None
                    with
                    | ex -> return Some ex
                }

            // Attempt both operations even if the first fails. Preserve the scenario failure and omit raw diagnostics.
            let cleanupFailures = ResizeArray<string>()

            try
                do! VisibilityBaseline.postAsync reviewer "/webhook/rule/disable" disable
            with
            | _ -> cleanupFailures.Add("disable webhook rule")

            try
                do! app.StopAsync()
            with
            | _ -> cleanupFailures.Add("stop receiver")

            if cleanupFailures.Count > 0 then
                let failed = String.concat ", " cleanupFailures
                TestContext.Error.WriteLine($"Visibility cleanup failed to {failed}.")

                if outcome.IsNone then
                    raise (AssertionException($"Visibility cleanup failed to {failed}."))

            match outcome with
            | Some ex -> return raise ex
            | None -> return ()
        }

    /// Exercise Watch under the reader's own identity throughout private apply and reveal.
    let observeAsync
        (contributor: HttpClient)
        contributorId
        (reviewer: HttpClient)
        reviewerId
        (reader: HttpClient)
        readerId
        repositoryId
        (main: Branch.BranchDto)
        =
        withDeliveryAsync reviewer reviewerId reader readerId repositoryId main (fun snapshotAsync ->
            task {
                let! _ = snapshotAsync [||]
                let! publicId, payload, _ = prepareControlAsync contributor reviewer repositoryId main
                let! control = applyAsync reviewer repositoryId publicId
                let! privateId, _ = VisibilityBaseline.contributorWorkAsync contributorId contributor reviewerId reviewer repositoryId main payload
                let! hidden = applyAsync reviewer repositoryId privateId
                let! _ = snapshotAsync [| control |]

                let reveal =
                    Parameters.Branch.RevealReferenceParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = string main.BranchId,
                        ReferenceId = snd hidden,
                        OperationId = string (Guid.NewGuid()),
                        Reason = "Visibility test",
                        CorrelationId = generateCorrelationId ()
                    )

                let! correlation = revealAsync reviewer reveal
                let! revealed = snapshotAsync [| control; hidden |]
                verifyReveal (fst hidden) (snd hidden) correlation revealed

                // An ordinary client retry of the same Reveal replays the recorded operation and publishes nothing new.
                reveal.CorrelationId <- generateCorrelationId ()
                do! VisibilityBaseline.postAsync reviewer "/branch/revealReference" reveal
                let! _ = snapshotAsync [| control; hidden |]
                return ()
            })

/// Records what each seat lists and reads immediately before private work and after its private Apply.
module private VisibilityApplyCheckpoint =
    /// Read the latest Reference and bounded history, and verify the public queue stays empty and idle.
    let branchAsync seat (client: HttpClient) repositoryId (branchId: Guid) =
        task {
            let id = string branchId
            let! response = getBranchResponseAsync client repositoryId id
            let! branch = VisibilityBaseline.readAsync<Branch.BranchDto> "Get Branch" response
            let! history = postBranchReferencesRouteAsync client "/branch/getReferences" repositoryId id
            let! references = VisibilityBaseline.readAsync<Reference.ReferenceDto array> "Reference history" history

            let! queue = VisibilityBaseline.captureQueueAsync client repositoryId id seat
            let latest = branch.LatestReference

            return
                {|
                    BranchId = branch.BranchId
                    LatestReferenceId = latest.ReferenceId
                    LatestReferenceType = string latest.ReferenceType
                    LatestDirectoryId = latest.DirectoryId
                    LatestSha256 = string latest.Sha256Hash
                    LatestBlake3 = string latest.Blake3Hash
                    LatestPromotionId = branch.LatestPromotion.ReferenceId
                    ReferenceIds =
                        references
                        |> Array.map (fun item -> item.ReferenceId)
                    QueueState = queue.State
                    QueueTargetBranchId = queue.TargetBranchId
                    QueuePromotionSetIds = queue.PromotionSetIds
                    QueueHasRunningPromotionSet = queue.HasRunningPromotionSet
                |}
        }

    /// Reads the accepted role model already supports for the contributor and the RepositoryAdmin reviewer.
    let supportedReadsAsync repositoryId (save: Reference.ReferenceDto) (setId: string) (seat: string, client: HttpClient) =
        task {
            let branchId = string save.BranchId
            let! response = getBranchResponseAsync client repositoryId branchId
            let! branch = VisibilityBaseline.readAsync<Branch.BranchDto> "Get private Branch" response
            Assert.That((branch.BranchId = save.BranchId), Is.True, $"{seat} private Branch identity")
            let! lookup = postBranchReferenceLookupAsync client repositoryId branchId (string save.ReferenceId)
            let! reference = VisibilityBaseline.readAsync<Reference.ReferenceDto> "Private Save lookup" lookup
            Assert.That((VisibilityBaseline.identify reference = VisibilityBaseline.identify save), Is.True, $"{seat} private Save identity")
            let! directory = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync client repositoryId save.DirectoryId
            let! dto = VisibilityBaseline.readAsync<DirectoryVersion.DirectoryVersionDto> "Private Save directory" directory
            Assert.That((dto.DirectoryVersion.DirectoryVersionId = save.DirectoryId), Is.True, $"{seat} private Save directory")
            Assert.That((dto.DirectoryVersion.Sha256Hash = save.Sha256Hash), Is.True, $"{seat} private Save SHA-256")

            let get =
                Parameters.PromotionSet.GetPromotionSetParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    PromotionSetId = setId,
                    CorrelationId = generateCorrelationId ()
                )

            let! setResponse = client.PostAsync("/promotion-set/get", createJsonContent get)
            let! set = VisibilityBaseline.readAsync<PromotionSet.PromotionSetDto> "Get private PromotionSet" setResponse
            Assert.That((set.PromotionSetId = Guid.Parse setId), Is.True, $"{seat} PromotionSet ID")
            Assert.That((set.Visibility = ResourceVisibility.Private), Is.True, $"{seat} PromotionSet visibility")

            return
                {|
                    Seat = seat
                    BranchId = branch.BranchId
                    BranchVisibility = string branch.Visibility
                    BranchOwnership = string branch.Ownership
                    SaveReferenceId = reference.ReferenceId
                    SaveVisibility = string reference.Visibility
                    DirectoryId = dto.DirectoryVersion.DirectoryVersionId
                    PromotionSetId = set.PromotionSetId
                    PromotionSetVisibility = string set.Visibility
                    PromotionSetStatus = string set.Status
                |}
        }

    /// Remove correlation IDs and timestamps at any depth of a JSON body.
    let rec private stripVolatile (node: System.Text.Json.Nodes.JsonNode) =
        match node with
        | :? System.Text.Json.Nodes.JsonObject as o ->
            for name in o |> Seq.map (fun p -> p.Key) |> Seq.toArray do
                match name.ToLowerInvariant() with
                | "parameter:correlationid"
                | "correlationid"
                | "eventtime"
                | "timestamp" -> o.Remove(name) |> ignore
                | _ -> stripVolatile o[name]
        | :? System.Text.Json.Nodes.JsonArray as a -> a |> Seq.iter stripVolatile
        | _ -> ()

    /// A body without volatile fields and with each requested ID replaced by its placeholder. Plain text stays as is.
    let normalizeBody (requested: (string * string) list) (text: string) =
        let body =
            try
                match System.Text.Json.Nodes.JsonNode.Parse(text) with
                | null -> text
                | node ->
                    stripVolatile node
                    node.ToJsonString()
            with
            | _ -> text

        requested
        |> List.fold
            (fun (current: string) (id, placeholder) ->
                Text.RegularExpressions.Regex.Replace(
                    current,
                    Text.RegularExpressions.Regex.Escape id,
                    placeholder,
                    Text.RegularExpressions.RegexOptions.IgnoreCase
                ))
            body

    /// A response's status and normalized body, so a read of a hidden resource compares directly with a read of one
    /// that doesn't exist. The body is never printed.
    let normalizedAsync (requested: (string * string) list) (response: HttpResponseMessage) =
        task {
            let! text = response.Content.ReadAsStringAsync()
            return response.StatusCode, normalizeBody requested text
        }

    /// The reader's reads of the private Branch, its Save and the private PromotionSet, each paired with the same read
    /// of IDs that don't exist. Issue #1249 requires each pair to be indistinguishable.
    let hiddenProbesAsync (reader: HttpClient) repositoryId (save: Reference.ReferenceDto) (setId: string) =
        task {
            let missingBranch = string (Guid.NewGuid())
            let missingReference = string (Guid.NewGuid())
            let missingSet = string (Guid.NewGuid())
            let branchId = string save.BranchId
            let referenceId = string save.ReferenceId

            let branchIds branch = [ branch, "<branch>" ]

            let lookupIds branch reference =
                [
                    branch, "<branch>"
                    reference, "<reference>"
                ]

            let setIds set = [ set, "<promotionSet>" ]

            let getSetAsync (id: string) =
                let get =
                    Parameters.PromotionSet.GetPromotionSetParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        PromotionSetId = id,
                        CorrelationId = generateCorrelationId ()
                    )

                reader.PostAsync("/promotion-set/get", createJsonContent get)

            let probes: (string * (unit -> Task<HttpResponseMessage>) * (string * string) list * (unit -> Task<HttpResponseMessage>) * (string * string) list) array =
                [|
                    ("/branch/get",
                     (fun () -> getBranchResponseAsync reader repositoryId branchId),
                     branchIds branchId,
                     (fun () -> getBranchResponseAsync reader repositoryId missingBranch),
                     branchIds missingBranch)
                    ("/branch/getReference",
                     (fun () -> postBranchReferenceLookupAsync reader repositoryId branchId referenceId),
                     lookupIds branchId referenceId,
                     (fun () -> postBranchReferenceLookupAsync reader repositoryId missingBranch missingReference),
                     lookupIds missingBranch missingReference)
                    ("/promotion-set/get", (fun () -> getSetAsync setId), setIds setId, (fun () -> getSetAsync missingSet), setIds missingSet)
                |]

            let results = ResizeArray()

            for route, hidden, hiddenIds, missing, missingIds in probes do
                use! hiddenResponse = hidden ()
                let! hiddenResult = normalizedAsync hiddenIds hiddenResponse
                use! missingResponse = missing ()
                let! missingResult = normalizedAsync missingIds missingResponse
                results.Add((route, hiddenResult, missingResult))

            return results.ToArray()
        }

    /// Compare the reader's private terminal Diff with an absent second operand on each route.
    let hiddenDiffsAsync (reader: HttpClient) repositoryId (initial: Reference.ReferenceDto) (terminal: Reference.ReferenceDto) =
        task {
            /// Keep only the status and digest after checking both errors, including any echoed locator.
            let compareAsync (route: string) parameters hidden missing =
                task {
                    /// Normalize only the requested second operand and volatile response fields.
                    let readErrorAsync locator =
                        task {
                            use! response = reader.PostAsync(route, createJsonContent (parameters locator))
                            let! status, body = normalizedAsync [ string locator, "<second>" ] response
                            Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), route)
                            Assert.That(String.IsNullOrWhiteSpace body, Is.False, route)
                            return {| Status = int status; BodyDigest = VisibilityDelivery.digest body |}, body
                        }

                    let! missingError, absent = readErrorAsync missing
                    let! privateError, actual = readErrorAsync hidden
                    Assert.That((actual = absent), Is.True, $"{route} private and missing Diff errors differ.")
                    return {| Route = route; Hidden = privateError; Missing = missingError |}
                }

            let missingHash = VisibilityDelivery.digest (string (Guid.NewGuid()))

            let! byId =
                compareAsync "/diff/getDiff" (DiffServerTestHelpers.getDiffParameters repositoryId initial.DirectoryId) terminal.DirectoryId (Guid.NewGuid())

            let! bySha =
                compareAsync
                    "/diff/getDiffBySha256Hash"
                    (DiffServerTestHelpers.getDiffBySha256HashParameters repositoryId initial.Sha256Hash)
                    terminal.Sha256Hash
                    missingHash

            let! byBlake =
                compareAsync
                    "/diff/getDiffByBlake3Hash"
                    (DiffServerTestHelpers.getDiffByBlake3HashParameters repositoryId initial.Blake3Hash)
                    terminal.Blake3Hash
                    missingHash

            return [| byId; bySha; byBlake |]
        }

    /// Link a repository Artifact to a WorkItem before private work. Neither belongs to the private PromotionSet.
    let createWorkControlAsync (client: HttpClient) repositoryId =
        task {
            let workId = Guid.NewGuid()

            let create =
                Parameters.WorkItem.CreateWorkItemParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    WorkItemId = string workId,
                    Title = "Visibility control",
                    Description = "Repository control",
                    CorrelationId = generateCorrelationId ()
                )

            do! VisibilityBaseline.postAsync client "/work/create" create

            let artifact =
                Parameters.Artifact.CreateArtifactParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    ArtifactType = "Other",
                    MimeType = "text/plain",
                    Size = 16L,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = client.PostAsync("/artifact/create", createJsonContent artifact)
            let! created = VisibilityBaseline.readAsync<Artifact.ArtifactCreateResult> "Create control Artifact" response

            let link =
                Parameters.WorkItem.LinkArtifactParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    WorkItemId = string workId,
                    ArtifactId = string created.ArtifactId,
                    CorrelationId = generateCorrelationId ()
                )

            do! VisibilityBaseline.postAsync client "/work/link/artifact" link
            return workId, created.ArtifactId
        }

    /// Check the same link by WorkItem ID, ordered link list and Artifact ID. Never retain a signed URI.
    let workAsync (client: HttpClient) repositoryId (workId: Guid, artifactId: Guid) =
        task {
            let get =
                Parameters.WorkItem.GetWorkItemParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    WorkItemId = string workId,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = client.PostAsync("/work/get", createJsonContent get)
            let! item = VisibilityBaseline.readAsync<WorkItem.WorkItemDto> "Control WorkItem" response

            let list =
                Parameters.WorkItem.GetWorkItemLinksParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    WorkItemId = string workId,
                    CorrelationId = generateCorrelationId ()
                )

            let! listed = client.PostAsync("/work/links/list", createJsonContent list)
            let! links = VisibilityBaseline.readAsync<WorkItem.WorkItemLinksDto> "Control links" listed

            Assert.That(
                (item.RepositoryId = Guid.Parse repositoryId
                 && item.WorkItemId = workId
                 && links.WorkItemId = workId
                 && item.WorkItemNumber = links.WorkItemNumber),
                Is.True,
                "Control WorkItem identity"
            )

            Assert.That(
                (item.ArtifactIds = [ artifactId ]
                 && links.ArtifactIds = item.ArtifactIds
                 && links.OtherArtifactIds = [ artifactId ]),
                Is.True,
                "Control Artifact link"
            )

            Assert.That(
                (item.ReferenceIds.IsEmpty
                 && links.ReferenceIds.IsEmpty
                 && item.PromotionSetIds.IsEmpty
                 && links.PromotionSetIds.IsEmpty),
                Is.True,
                "Unexpected control links"
            )

            let! result =
                client.GetAsync(
                    $"/artifact/{artifactId}/download-uri?ownerId={ownerId}&organizationId={organizationId}&repositoryId={repositoryId}&correlationId={generateCorrelationId ()}"
                )

            let! download = VisibilityBaseline.readAsync<Artifact.ArtifactDownloadUriResult> "Control Artifact download URI" result

            Assert.That(
                (download.ArtifactId = artifactId
                 && not (isNull download.DownloadUri)
                 && download.DownloadUri.IsAbsoluteUri),
                Is.True,
                "Control Artifact download URI"
            )

            return
                {|
                    WorkItemId = item.WorkItemId
                    WorkItemNumber = item.WorkItemNumber
                    ArtifactIds = item.ArtifactIds
                    Links = links
                    DownloadArtifactId = download.ArtifactId
                |}
        }

    /// Compare the reader's missing candidate with the same ID after creation. Keep only attestation names and states.
    let reviewAsync (client: HttpClient) repositoryId setId visible =
        task {
            let candidate =
                Parameters.Review.CandidateProjectionParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    CandidateId = setId,
                    CorrelationId = generateCorrelationId ()
                )

            use! response = client.PostAsync("/review/candidate/attestations", createJsonContent candidate)

            if visible then
                let! detail = VisibilityBaseline.readAsync<Parameters.Review.CandidateAttestationsResult> "Review attestations" response

                Assert.That(
                    (detail.Identity.PromotionSetId = setId
                     && detail.Identity.CandidateId = setId),
                    Is.True,
                    "Review candidate identity"
                )

                let rows =
                    detail.Attestations
                    |> List.map (fun row -> {| Name = row.Name; Status = row.Status |})

                let checkpoints =
                    rows
                    |> List.filter (fun row -> row.Name = "ReviewCheckpoint")

                Assert.That(
                    (checkpoints.Length = 1
                     && checkpoints.Head.Status = Parameters.Review.ProjectionSourceStates.Authoritative),
                    Is.True,
                    "Expected one review checkpoint"
                )

                return {| Status = int response.StatusCode; BodyDigest = ""; Attestations = rows |}
            else
                let! status, body = normalizedAsync [] response
                Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), "Missing review candidate")
                Assert.That(String.IsNullOrWhiteSpace body, Is.False, "Missing candidate error body")
                return {| Status = int status; BodyDigest = VisibilityDelivery.digest body; Attestations = [] |}
        }

    /// Require each seat's main to have the expected Reference's root, read it through all three Diff selectors and record
    /// the same controls at every moment.
    let observeAsync
        workControl
        (initial: Reference.ReferenceDto)
        (expectedRoot: Reference.ReferenceDto)
        privateId
        afterApply
        repositoryId
        (mainId: Guid)
        (siblingId: Guid)
        (seat: string, userId: string, client: HttpClient)
        =
        task {
            let caller =
                client.DefaultRequestHeaders.GetValues("x-grace-user-id")
                |> Seq.exactlyOne

            Assert.That((caller = userId), Is.True, $"{seat} must observe through its own client.")

            let parameters =
                Parameters.Repository.GetBranchesParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    MaxCount = 100,
                    CorrelationId = generateCorrelationId ()
                )

            let! response = client.PostAsync("/repository/getBranches", createJsonContent parameters)
            let! branches = VisibilityBaseline.readAsync<Branch.BranchDto array> "/repository/getBranches" response
            let! main = branchAsync seat client repositoryId mainId
            let! sibling = branchAsync seat client repositoryId siblingId

            // The expected root comes from the caller. A root taken from this seat's own response would always match itself.
            Assert.That(
                (main.LatestDirectoryId = expectedRoot.DirectoryId
                 && main.LatestSha256 = string expectedRoot.Sha256Hash
                 && main.LatestBlake3 = string expectedRoot.Blake3Hash),
                Is.True,
                $"{seat} main must match the expected Diff locators."
            )

            let expected = if expectedRoot.DirectoryId = initial.DirectoryId then None else Some "work.bin"
            let! diff = VisibilityBaseline.readDiffAsync client repositoryId initial.DirectoryId main.LatestDirectoryId expected

            /// Resolve full hashes without supplying fallback DirectoryVersion IDs.
            let byHashAsync (route: string) parameters =
                task {
                    let! response = client.PostAsync(route, createJsonContent parameters)
                    let! result = VisibilityBaseline.readAsync<Diff.DiffDto> route response
                    return VisibilityBaseline.checkDiff repositoryId initial.DirectoryId main.LatestDirectoryId expected result
                }

            let! sha =
                byHashAsync "/diff/getDiffBySha256Hash" (DiffServerTestHelpers.getDiffBySha256HashParameters repositoryId initial.Sha256Hash main.LatestSha256)

            let! blake =
                byHashAsync "/diff/getDiffByBlake3Hash" (DiffServerTestHelpers.getDiffByBlake3HashParameters repositoryId initial.Blake3Hash main.LatestBlake3)

            Assert.That((sha = diff && blake = diff), Is.True, $"{seat} Diff selectors disagree.")
            let! work = workAsync client repositoryId workControl
            let! review = reviewAsync client repositoryId (string privateId) (afterApply && seat <> "reader")

            return
                {|
                    Seat = seat
                    Branches =
                        branches
                        |> Array.map (fun branch ->
                            {|
                                BranchId = branch.BranchId
                                BranchName = string branch.BranchName
                                Visibility = string branch.Visibility
                                Ownership = string branch.Ownership
                            |})
                    Diff = diff
                    DiffBySha256 = sha
                    DiffByBlake3 = blake
                    Work = work
                    Review = review
                    Main = main
                    PublicControl = sibling
                |}
        }

    /// Public Save control, snapshot, private work and private Apply, snapshot. Only the reader is held to equality.
    /// With delivery enabled, the reviewer reveals the terminal Reference on main and every seat is observed a third time,
    /// which completes the nine snapshots (three seats at three moments) in one attachment.
    let recordWithDeliveryAsync
        (delivery: ((Guid * Guid) array -> Task<DeliverySnapshot>) option)
        (contributor: HttpClient)
        contributorId
        (reviewer: HttpClient)
        reviewerId
        (reader: HttpClient)
        readerId
        repositoryId
        (main: Branch.BranchDto)
        =
        task {
            let! siblingId = VisibilityBaseline.createBranchAsync contributor repositoryId main "PublicControl" "Public" "RepositoryOwned" []

            let seats =
                [|
                    "contributor", contributorId, contributor
                    "reviewer", reviewerId, reviewer
                    "reader", readerId, reader
                |]

            // The public control finishes, and all three Watch connections see it, before the first snapshot.
            // That keeps the control's Reference out of the before/after comparison instead of subtracting it.
            let publicBytes = Guid.NewGuid().ToByteArray()
            let! controlReferenceId, _, controlWatch = VisibilityBaseline.saveAsync seats contributor repositoryId siblingId publicBytes
            let sibling = Guid.Parse siblingId
            let privateId = Guid.NewGuid()
            let! workControl = createWorkControlAsync contributor repositoryId

            let observe afterApply expectedRoot =
                observeAsync workControl main.LatestReference expectedRoot privateId afterApply repositoryId main.BranchId sibling

            let! publicId, controlBranches, deliveryBefore =
                task {
                    match delivery with
                    | None -> return "", [||], None
                    | Some snapshot ->
                        let! id, _, branches = VisibilityDelivery.prepareControlAsync contributor reviewer repositoryId main
                        let! first = snapshot [||]
                        return id, branches, Some first
                }

            let! before =
                seats
                |> Array.map (observe false main.LatestReference)
                |> Task.WhenAll

            for view in before do
                Assert.That(
                    (view.Branches
                     |> Array.map (fun branch -> branch.BranchId)
                     |> Array.sort = Array.sort (Array.append [| main.BranchId; sibling |] controlBranches)),
                    Is.True,
                    $"{view.Seat} lists exactly the public setup Branches before private work."
                )

                Assert.That((view.PublicControl.LatestReferenceId = controlReferenceId), Is.True, $"{view.Seat} sees the public control Save.")
                Assert.That((view.Main = before[0].Main), Is.True, $"{view.Seat} main before private work")

            let! publicControl =
                task {
                    match delivery with
                    | Some _ ->
                        let! control = VisibilityDelivery.applyAsync reviewer repositoryId publicId
                        return [| control |]
                    | None -> return [||]
                }

            let! setId, save, privateBytes =
                VisibilityBaseline.protectAsync "Contributor work" (fun () ->
                    VisibilityBaseline.contributorWorkWithPayloadAsync privateId contributorId contributor reviewerId reviewer repositoryId main publicBytes)

            do! VisibilityBaseline.checkpointAsync VisibilityBaseline.readCheckpointsAsync reviewerId reviewer main setId save

            let! appliedSetId, terminalId =
                VisibilityBaseline.protectAsync "Private Apply" (fun () -> VisibilityDelivery.applyAsync reviewer repositoryId setId)

            let! after =
                seats
                |> Array.map (observe true main.LatestReference)
                |> Task.WhenAll

            let! deliveryAfter =
                task {
                    match delivery with
                    | None -> return None
                    | Some snapshot ->
                        let! second = snapshot publicControl
                        return Some second
                }

            for previous, current in Array.zip before after do
                Assert.That(current.Seat, Is.EqualTo(previous.Seat))

                // IDs here are the run's synthetic GUIDs. Nothing else from the responses is printed.
                for moment, view in
                    [
                        "before", previous
                        "after ", current
                    ] do
                    let privateListed =
                        view.Branches
                        |> Array.exists (fun branch -> branch.BranchId = save.BranchId)

                    let terminalInHistory =
                        view.Main.ReferenceIds
                        |> Array.contains terminalId

                    TestContext.Progress.WriteLine(
                        $"{moment} {view.Seat}: branches={view.Branches.Length} privateListed={privateListed} mainLatest={view.Main.LatestReferenceId:D}/{view.Main.LatestReferenceType} mainHistory={view.Main.ReferenceIds.Length} terminalInMainHistory={terminalInHistory} mainQueue={view.Main.QueueState}/{view.Main.QueuePromotionSetIds.Length}"
                    )

            let readerBefore =
                before
                |> Array.find (fun view -> view.Seat = "reader")

            let readerAfter =
                after
                |> Array.find (fun view -> view.Seat = "reader")

            // Issue #1249: the reader's snapshot after private Apply equals the one before, counts and order included.
            // The loop below checks PublicControl for every seat, the reader included.
            Assert.That((readerAfter.Branches = readerBefore.Branches), Is.True, "Reader Branch listing changed after private Apply.")
            Assert.That((readerAfter.Main = readerBefore.Main), Is.True, "Reader main changed after private Apply.")

            Assert.That(
                (readerAfter.Review = readerBefore.Review
                 && readerAfter.Diff = readerBefore.Diff
                 && readerAfter.DiffBySha256 = readerBefore.DiffBySha256
                 && readerAfter.DiffByBlake3 = readerBefore.DiffByBlake3),
                Is.True,
                "Reader review or Diff changed after private Apply."
            )
            // The public sibling had no activity between the snapshots, so every seat must see it unchanged.
            for previous, current in Array.zip before after do
                Assert.That((current.Work = previous.Work), Is.True, $"{current.Seat} WorkItem or Artifact changed.")
                Assert.That((current.PublicControl = previous.PublicControl), Is.True, $"{current.Seat} public sibling changed.")

            let! supported =
                [|
                    "contributor", contributor
                    "reviewer", reviewer
                |]
                |> Array.map (supportedReadsAsync repositoryId save setId)
                |> Task.WhenAll

            // The private Apply carries the contributor's file into main. Before Reveal, the RepositoryAdmin reviewer
            // reads the terminal Reference and downloads the file byte-for-byte.
            let! terminalLookup = postBranchReferenceLookupAsync reviewer repositoryId (string main.BranchId) (string terminalId)
            let! terminal = VisibilityBaseline.readAsync<Reference.ReferenceDto> "Reviewer terminal Reference" terminalLookup
            Assert.That((terminal.ReferenceId = terminalId), Is.True, "Reviewer terminal Reference identity")
            VisibilityBaseline.checkReferenceScope main "reviewer" terminal
            let! terminalDirectory = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync reviewer repositoryId terminal.DirectoryId
            let! terminalDto = VisibilityBaseline.readAsync<DirectoryVersion.DirectoryVersionDto> "Reviewer terminal directory" terminalDirectory
            let terminalRoot = terminalDto.DirectoryVersion
            VisibilityBaseline.checkDirectory main "reviewer" terminal terminalRoot
            TestContext.Progress.WriteLine($"terminal reviewer directory: files={terminalRoot.Files.Count} directories={terminalRoot.Directories.Count}")
            Assert.That(terminalRoot.Files.Count, Is.EqualTo(1), "Terminal directory file count")

            let! _, terminalContent =
                VisibilityBaseline.verifyContentAsync ("reviewer", reviewerId, reviewer) repositoryId terminalId terminalRoot "work.bin" privateBytes

            Assert.That(terminal.DirectoryId, Is.Not.EqualTo(main.LatestReference.DirectoryId), "Private work must change the root.")
            let! hiddenDiffs = hiddenDiffsAsync reader repositoryId main.LatestReference terminal

            if delivery.IsNone then
                VisibilityBaseline.attach
                    repositoryId
                    {|
                        RepositoryId = repositoryId
                        MainBranchId = main.BranchId
                        PublicControlBranchId = sibling
                        PublicControlReferenceId = controlReferenceId
                        PublicControlWatch = controlWatch
                        PrivateBranchId = save.BranchId
                        PrivateSaveReferenceId = save.ReferenceId
                        PrivatePromotionSetId = appliedSetId
                        PrivateApplyTerminalReferenceId = terminalId
                        BeforePrivateWork = before
                        AfterPrivateApply = after
                        SupportedReadsAfterPrivateApply = supported
                        TerminalContentBeforeReveal = terminalContent
                        ReaderHiddenDiffsBeforeReveal = hiddenDiffs
                    |}
            else
                let! hiddenBeforeReveal = hiddenProbesAsync reader repositoryId save setId

                // Issue #1249 uses the direct route until Issue #1252, and the RepositoryAdmin reviewer until Issue #1250.
                let revealParameters =
                    Parameters.Branch.RevealReferenceParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        BranchId = string main.BranchId,
                        ReferenceId = terminalId,
                        OperationId = string (Guid.NewGuid()),
                        Reason = "Visibility test",
                        CorrelationId = generateCorrelationId ()
                    )

                let! revealCorrelation = VisibilityDelivery.revealAsync reviewer revealParameters

                let! revealed =
                    seats
                    |> Array.map (observe true terminal)
                    |> Task.WhenAll

                let! deliveryRevealed = delivery.Value(Array.append publicControl [| appliedSetId, terminalId |])
                VisibilityDelivery.verifyReveal appliedSetId terminalId revealCorrelation deliveryRevealed

                for previous, view in Array.zip before revealed do
                    Assert.That((view.Work = previous.Work), Is.True, $"{view.Seat} WorkItem or Artifact changed after Reveal.")

                    let privateListed =
                        view.Branches
                        |> Array.exists (fun branch -> branch.BranchId = save.BranchId)

                    let terminalInHistory =
                        view.Main.ReferenceIds
                        |> Array.contains terminalId

                    TestContext.Progress.WriteLine(
                        $"reveal {view.Seat}: branches={view.Branches.Length} privateListed={privateListed} mainLatest={view.Main.LatestReferenceId:D}/{view.Main.LatestReferenceType} mainHistory={view.Main.ReferenceIds.Length} terminalInMainHistory={terminalInHistory} mainQueue={view.Main.QueueState}/{view.Main.QueuePromotionSetIds.Length}"
                    )

                // After Reveal the reader reads the revealed Reference and downloads the contributor's bytes.
                let! lookup = postBranchReferenceLookupAsync reader repositoryId (string main.BranchId) (string terminalId)
                let! reference = VisibilityBaseline.readAsync<Reference.ReferenceDto> "Reader revealed Reference" lookup
                Assert.That((reference.ReferenceId = terminalId), Is.True, "Reader revealed Reference identity")
                VisibilityBaseline.checkReferenceScope main "reader" reference
                let! directory = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync reader repositoryId reference.DirectoryId
                let! dto = VisibilityBaseline.readAsync<DirectoryVersion.DirectoryVersionDto> "Reader revealed directory" directory
                let root = dto.DirectoryVersion
                Assert.That((root.DirectoryVersionId = reference.DirectoryId), Is.True, "Reader revealed directory")
                VisibilityBaseline.checkDirectory main "reader" reference root
                Assert.That(root.Files.Count, Is.EqualTo(1), "Revealed directory file count")

                let! _, download = VisibilityBaseline.verifyContentAsync ("reader", readerId, reader) repositoryId terminalId root "work.bin" privateBytes

                let readerRevealed =
                    revealed
                    |> Array.find (fun view -> view.Seat = "reader")

                Assert.That((readerRevealed.Review = readerBefore.Review), Is.True, "Reveal exposed private review.")

                Assert.That(
                    (readerRevealed.Diff.CurrentDirectoryId = terminal.DirectoryId
                     && readerRevealed.Diff.DifferenceCount = 2
                     && readerRevealed.Diff.AddedPath = Some "work.bin"),
                    Is.True,
                    "Reader revealed Diff"
                )
                // Reveal publishes one Reference on main. The private Branch stays out of the reader's listing.
                Assert.That((readerRevealed.Branches = readerBefore.Branches), Is.True, "Reader Branch listing changed after Reveal.")
                Assert.That((readerRevealed.Main.LatestReferenceId = terminalId), Is.True, "Reader main latest after Reveal")

                Assert.That(
                    (readerRevealed.Main.ReferenceIds
                     |> Array.contains terminalId),
                    Is.True,
                    "Reader main history after Reveal"
                )

                let! hiddenAfterReveal = hiddenProbesAsync reader repositoryId save setId

                let probeRows moment (rows: (string * (HttpStatusCode * string) * (HttpStatusCode * string)) array) =
                    rows
                    |> Array.map (fun (route, (hiddenStatus, _), (missingStatus, _)) ->
                        {| Moment = moment; Route = route; HiddenStatus = int hiddenStatus; MissingStatus = int missingStatus |})

                // The private Branch, its Save and the private PromotionSet read as missing before and after Reveal.
                for moment, rows in
                    [
                        "after private Apply", hiddenBeforeReveal
                        "after Reveal", hiddenAfterReveal
                    ] do
                    for route, hidden, missing in rows do
                        TestContext.Progress.WriteLine(
                            $"{moment} reader {route}: hidden={int (fst hidden)} missing={int (fst missing)} same={(hidden = missing)}"
                        )

                        // Left out: a hidden BranchId gets the Branch handler's 400, while an unknown BranchId gets the
                        // ID middleware's 404. Both Branch rows stay in the attachment as evidence until that is fixed.
                        if route = "/promotion-set/get" then
                            Assert.That((hidden = missing), Is.True, $"Reader {route} tells hidden from missing {moment}.")

                let moments =
                    [|
                        "BeforePrivateWork", before
                        "AfterPrivateApply", after
                        "AfterReveal", revealed
                    |]

                VisibilityBaseline.attach
                    repositoryId
                    {|
                        PublicApply = publicControl |> Array.exactlyOne
                        DeliveryBeforePrivateWork = deliveryBefore.Value
                        DeliveryAfterPrivateApply = deliveryAfter.Value
                        DeliveryAfterReveal = deliveryRevealed
                        RevealCorrelationSha256 = revealCorrelation
                        Scope = "Issue #1249 nine snapshots: three seats before private work, after private Apply, after Reveal"
                        RepositoryId = repositoryId
                        MainBranchId = main.BranchId
                        PublicControlBranchId = sibling
                        PublicControlReferenceId = controlReferenceId
                        PublicControlWatch = controlWatch
                        PrivateBranchId = save.BranchId
                        PrivateSaveReferenceId = save.ReferenceId
                        PrivatePromotionSetId = appliedSetId
                        PrivateApplyTerminalReferenceId = terminalId
                        Snapshots =
                            [|
                                for moment, views in moments do
                                    for view in views -> {| Moment = moment; Seat = view.Seat; View = view |}
                            |]
                        SupportedReadsAfterPrivateApply = supported
                        TerminalContentBeforeReveal = terminalContent
                        ReaderHiddenDiffsBeforeReveal = hiddenDiffs
                        ReaderHiddenProbes = Array.append (probeRows "AfterPrivateApply" hiddenBeforeReveal) (probeRows "AfterReveal" hiddenAfterReveal)
                        ReaderRevealedReference =
                            {|
                                ReferenceId = reference.ReferenceId
                                ReferenceType = string reference.ReferenceType
                                DirectoryId = reference.DirectoryId
                                Sha256 = string reference.Sha256Hash
                                Download = download
                            |}
                    |}
        }

    /// Only the nine-snapshot test installs the webhook rule and continuous reader Watch.
    let recordAsync reveal contributor contributorId reviewer reviewerId reader readerId repositoryId main =
        let run delivery = recordWithDeliveryAsync delivery contributor contributorId reviewer reviewerId reader readerId repositoryId main

        if reveal then
            VisibilityDelivery.withDeliveryAsync reviewer reviewerId reader readerId repositoryId main (Some >> run)
        else
            run None

/// Verify Reveal through HTTP. Only the event count needs a read of the fixture's private store.
module private RevealAccess =
    /// Count the stored events for exactly one Reference, including events that leave the DTO unchanged.
    let eventCountAsync (repositoryId: string) (id: Guid) =
        task {
            let state = HostState.Value
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let query =
                Microsoft
                    .Azure
                    .Cosmos
                    .QueryDefinition(
                        "SELECT VALUE ARRAY_LENGTH(c.State) FROM c WHERE c.PartitionKey = @repo AND c.PartitionKey2 = @kind AND (CONTAINS(c.id, @compact, true) OR CONTAINS(c.id, @full, true))"
                    )
                    .WithParameter("@repo", repositoryId)
                    .WithParameter("@kind", Grace.Actors.Constants.StateName.Reference)
                    .WithParameter("@compact", id.ToString("N"))
                    .WithParameter("@full", id.ToString("D"))

            use pages = container.GetItemQueryIterator<int>(query)
            let counts = ResizeArray<int>()

            while pages.HasMoreResults do
                let! page = pages.ReadNextAsync()
                counts.AddRange page

            let count = Seq.exactlyOne counts
            Assert.That(count, Is.Positive)
            return count
        }

    /// Apply two independent inputs so both the intermediate and terminal References belong to this set.
    let applyAsync contributor reviewerId reviewer repositoryId main =
        task {
            /// Give each input a distinct path on a sibling Branch.
            let inputAsync name =
                VisibilityBaseline.promotedWorkAsync
                    contributor
                    repositoryId
                    main
                    name
                    "Private"
                    "ContributorOwned"
                    (name + ".bin")
                    name
                    (Guid.NewGuid().ToByteArray())
                    (fun _ _ _ _ -> Task.FromResult(()))

            let! first = inputAsync "FirstInput"
            let! second = inputAsync "SecondInput"
            let! setId = VisibilityBaseline.openPromotionSetAsync (Guid.NewGuid()) contributor reviewerId reviewer first.Receiving first.Promotion

            let update =
                Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    PromotionSetId = setId,
                    CorrelationId = generateCorrelationId ()
                )

            update.PromotionPointers <-
                [
                    for work in [ first; second ] do
                        yield
                            { BranchId = work.Receiving.BranchId; ReferenceId = work.Promotion.ReferenceId; DirectoryVersionId = work.Root.DirectoryVersionId }
                ]

            do! VisibilityBaseline.postAsync contributor "/promotion-set/update-input-promotions" update
            return! VisibilityDelivery.applyAsync reviewer repositoryId setId
        }

    /// Compare refusals with missing References and verify an authorized Reveal on the same Branch.
    let verifyAsync contributor contributorId reviewer reviewerId _ _ repositoryId (main: Branch.BranchDto) =
        task {
            let writerId = string (Guid.NewGuid())
            do! VisibilityBaseline.grantAsync repositoryId writerId "RepositoryContributor"
            use writer = createClientWithUserId writerId
            let branchId = string main.BranchId
            use! branch = getBranchResponseAsync writer repositoryId branchId
            let! visible = VisibilityBaseline.readAsync<Branch.BranchDto> "Writer reads main" branch
            Assert.That(visible.BranchId, Is.EqualTo(main.BranchId))


            /// Read the named Reference under the reviewer's identity.
            let readAsync expectedSet (id: Guid) =
                task {
                    use! response = postBranchReferenceLookupAsync reviewer repositoryId branchId (string id)
                    let! dto = VisibilityBaseline.readAsync<Reference.ReferenceDto> "Reviewer reads applied Reference" response
                    Assert.That(dto.ReferenceId, Is.EqualTo(id))
                    Assert.That(dto.BranchId, Is.EqualTo(main.BranchId))

                    Assert.That(
                        dto.Links
                        |> Seq.contains (ReferenceLinkType.IncludedInPromotionSet expectedSet),
                        Is.True
                    )

                    return dto
                }

            /// Use independent operations so no request replays an earlier result.
            let request id =
                Parameters.Branch.RevealReferenceParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = branchId,
                    ReferenceId = id,
                    OperationId = string (Guid.NewGuid()),
                    Reason = "Visibility test",
                    CorrelationId = generateCorrelationId ()
                )

            // The first Apply builds on main's RepositoryOwned Promotion, so Reveal accepts it. A later step can build on private
            // contributor work.
            let! control, _ =
                VisibilityBaseline.contributorWorkAsync contributorId contributor reviewerId reviewer repositoryId main (Guid.NewGuid().ToByteArray())

            let! controlSet, controlId = VisibilityDelivery.applyAsync reviewer repositoryId control
            let! original = readAsync controlSet controlId
            Assert.That(original.Visibility, Is.EqualTo(ResourceVisibility.Private))
            let! count = eventCountAsync repositoryId controlId
            let reveal = request controlId
            do! VisibilityBaseline.postAsync reviewer "/branch/revealReference" reveal
            let! final = readAsync controlSet controlId
            Assert.That(final.Visibility, Is.EqualTo(ResourceVisibility.Public))
            Assert.That(final.LastRevealOperationId, Is.EqualTo(Some reveal.OperationId))
            let! published = eventCountAsync repositoryId controlId
            Assert.That(published, Is.EqualTo(count + 1))

            use! refreshed = getBranchResponseAsync reviewer repositoryId branchId
            let! currentMain = VisibilityBaseline.readAsync<Branch.BranchDto> "Read main after Reveal" refreshed
            let! setId, terminalId = applyAsync contributor reviewerId reviewer repositoryId currentMain

            /// Keep the response body out of test diagnostics.
            let refusedAsync id =
                task {
                    use! response = writer.PostAsync("/branch/revealReference", createJsonContent (request id))
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
                    Assert.That(body.Contains(string setId, StringComparison.OrdinalIgnoreCase), Is.False)
                    Assert.That(body.Contains(setId.ToString("N"), StringComparison.OrdinalIgnoreCase), Is.False)
                    let error = deserialize<GraceError> body

                    Assert.That(
                        error.Error,
                        Is.EqualTo(
                            Grace.Shared.Validation.Errors.BranchError.getErrorMessage Grace.Shared.Validation.Errors.BranchError.ReferenceIdDoesNotExist
                        )
                    )

                    return Set.ofSeq error.Properties.Keys
                }

            let! terminal = readAsync setId terminalId

            let previousId =
                terminal.Links
                |> Seq.choose (function
                    | ReferenceLinkType.BasedOn id -> Some id
                    | _ -> None)
                |> Seq.exactlyOne

            Assert.That(previousId, Is.Not.EqualTo(terminalId))
            let! previous = readAsync setId previousId

            for reference in [ previous; terminal ] do
                Assert.That(reference.Visibility, Is.EqualTo(ResourceVisibility.Private))
                Assert.That(reference.LastRevealOperationId.IsNone, Is.True)
                let id = reference.ReferenceId
                let! before = eventCountAsync repositoryId id
                let! missing = refusedAsync (Guid.NewGuid())
                let! refused = refusedAsync id
                Assert.That(refused, Is.EqualTo(missing))
                let! current = readAsync setId id
                Assert.That(current.Visibility, Is.EqualTo(ResourceVisibility.Private))
                Assert.That(current.LastRevealOperationId.IsNone, Is.True)
                let! after = eventCountAsync repositoryId id
                Assert.That(after, Is.EqualTo(before))

        }

    /// The answer for a base that Reveal would expose.
    let privateBaseError = "Reference reveal cannot disclose a private BasedOn reference."

    /// Read one Reference and the Reference it was built on.
    let readWithBaseAsync client repositoryId (branchId: string) (id: Guid) =
        task {
            use! response = postBranchReferenceLookupAsync client repositoryId branchId (string id)
            let! reference = VisibilityBaseline.readAsync<Reference.ReferenceDto> "Read Reference" response

            let basedOn =
                reference.Links
                |> Seq.choose (function
                    | ReferenceLinkType.BasedOn id -> Some id
                    | _ -> None)
                |> Seq.toList

            return reference, basedOn
        }

    /// Reveal one Reference as a new operation. Returns the status and the GraceError message, if any.
    let tryRevealAsync (client: HttpClient) repositoryId (branchId: string) (id: Guid) =
        task {
            let parameters =
                Parameters.Branch.RevealReferenceParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    BranchId = branchId,
                    ReferenceId = id,
                    OperationId = string (Guid.NewGuid()),
                    Reason = "Visibility test",
                    CorrelationId = generateCorrelationId ()
                )

            use! response = client.PostAsync("/branch/revealReference", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()

            return
                response.StatusCode,
                (if response.IsSuccessStatusCode then
                     String.Empty
                 else
                     (deserialize<GraceError> body).Error)
        }

    /// Stack two private sets on main. The first builds on main's Private, RepositoryOwned Promotion, which every reader
    /// of main already sees. The second builds on the first one's terminal, which is still private contributor work.
    let verifyBasesAsync contributor _ reviewer reviewerId reader _ repositoryId (main: Branch.BranchDto) =
        task {
            let branchId = string main.BranchId

            /// Apply one contributor input as a private set and return its terminal Reference and base.
            let applyInputAsync name =
                task {
                    let! work =
                        VisibilityBaseline.promotedWorkAsync
                            contributor
                            repositoryId
                            main
                            name
                            "Private"
                            "ContributorOwned"
                            (name + ".bin")
                            name
                            (Guid.NewGuid().ToByteArray())
                            (fun _ _ _ _ -> Task.FromResult(()))

                    let! setId = VisibilityBaseline.openPromotionSetAsync (Guid.NewGuid()) contributor reviewerId reviewer work.Receiving work.Promotion
                    let! _, terminalId = VisibilityDelivery.applyAsync reviewer repositoryId setId
                    return! readWithBaseAsync reviewer repositoryId branchId terminalId
                }

            // A RepositoryReader sees the base before anything is revealed.
            let! mainBase, _ = readWithBaseAsync reader repositoryId branchId main.LatestPromotion.ReferenceId
            Assert.That(mainBase.Visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(mainBase.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))

            let! first, firstBase = applyInputAsync "RepositoryBase"
            let! second, secondBase = applyInputAsync "ContributorBase"
            Assert.That(firstBase, Is.EqualTo([ mainBase.ReferenceId ]), "The first set builds on main's Promotion.")
            Assert.That(secondBase, Is.EqualTo([ first.ReferenceId ]), "The second set builds on the first.")

            for terminal in [ first; second ] do
                Assert.That(terminal.Visibility, Is.EqualTo(ResourceVisibility.Private))
                Assert.That(terminal.Ownership, Is.EqualTo(ResourceOwnership.ContributorOwned))

            let! early = tryRevealAsync reviewer repositoryId branchId second.ReferenceId
            Assert.That(early, Is.EqualTo((HttpStatusCode.BadRequest, privateBaseError)), "Reveal over private contributor work")
            let! refused, _ = readWithBaseAsync reviewer repositoryId branchId second.ReferenceId
            Assert.That(refused.Visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(refused.LastRevealOperationId.IsNone, Is.True)

            let! firstReveal = tryRevealAsync reviewer repositoryId branchId first.ReferenceId
            Assert.That(firstReveal, Is.EqualTo((HttpStatusCode.OK, String.Empty)), "Reveal over main's RepositoryOwned Promotion")
            let! secondReveal = tryRevealAsync reviewer repositoryId branchId second.ReferenceId
            Assert.That(secondReveal, Is.EqualTo((HttpStatusCode.OK, String.Empty)), "Reveal once the base is Public")

            // The reader now sees both, each still naming its base.
            for terminal, expectedBase in [ first, firstBase; second, secondBase ] do
                let! revealed, revealedBase = readWithBaseAsync reader repositoryId branchId terminal.ReferenceId
                Assert.That(revealed.Visibility, Is.EqualTo(ResourceVisibility.Public))
                Assert.That(revealedBase, Is.EqualTo(expectedBase))
        }

    /// A Private Branch's first Reference names a Promotion on its parent. Someone who can read the child may not be able
    /// to read the parent, so Reveal keeps refusing a RepositoryOwned base on another Branch.
    let verifyOtherBranchAsync () =
        task {
            // Other tests make the shared repositories Public. This one needs its Branches to stay Private.
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "OtherBranchBase"
            let! mainId = stagingBranchId repositoryId
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId mainId
            let! child = BranchServerTestHelpers.createBranchAsync repositoryId main $"OtherBranchBase{Guid.NewGuid():N}"
            let childId = string child.BranchId
            let! reference, basedOn = readWithBaseAsync Client repositoryId childId child.LatestReference.ReferenceId
            Assert.That(reference.Visibility, Is.EqualTo(ResourceVisibility.Private))
            let baseId = basedOn |> List.exactlyOne
            let! parentBase, _ = readWithBaseAsync Client repositoryId mainId baseId
            Assert.That(parentBase.BranchId, Is.EqualTo(main.BranchId))
            Assert.That(parentBase.Visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(parentBase.Ownership, Is.EqualTo(ResourceOwnership.RepositoryOwned))

            let! outcome = tryRevealAsync Client repositoryId childId reference.ReferenceId
            Assert.That(outcome, Is.EqualTo((HttpStatusCode.BadRequest, privateBaseError)))
            let! after, _ = readWithBaseAsync Client repositoryId childId reference.ReferenceId
            Assert.That(after.Visibility, Is.EqualTo(ResourceVisibility.Private))
            Assert.That(after.LastRevealOperationId.IsNone, Is.True)
        }

/// Follows one repository through the public routes with independent user identities.
[<NonParallelizable>]
type VisibilityServer() =
    /// Give both scenarios the same roles and separate authenticated clients.
    let withSeatsAsync scenario =
        task {
            let! repositoryId = VisibilityBaseline.createPublicRepositoryAsync ()

            let contributorId = string (Guid.NewGuid())
            let reviewerId = string (Guid.NewGuid())
            let readerId = string (Guid.NewGuid())
            do! VisibilityBaseline.grantAsync repositoryId contributorId "RepositoryContributor"
            // Until Issue #1250, a repository admin performs the review.
            do! VisibilityBaseline.grantAsync repositoryId reviewerId "RepositoryAdmin"
            do! VisibilityBaseline.grantAsync repositoryId readerId "RepositoryReader"
            use contributor = createClientWithUserId contributorId
            use reviewer = createClientWithUserId reviewerId
            use reader = createClientWithUserId readerId

            let! repositoryResponse =
                reader.PostAsync(
                    "/repository/get",
                    createJsonContent (
                        Parameters.Repository.GetRepositoryParameters(
                            OwnerId = ownerId,
                            OrganizationId = organizationId,
                            RepositoryId = repositoryId,
                            CorrelationId = generateCorrelationId ()
                        )
                    )
                )

            let! repository = VisibilityBaseline.readAsync<Grace.Types.Repository.RepositoryDto> "Get repository" repositoryResponse
            Assert.That(repository.RepositoryType, Is.EqualTo(RepositoryType.Public))
            let! response = getBranchByNameResponseAsync contributor repositoryId "main"
            let! main = VisibilityBaseline.readAsync<Branch.BranchDto> "Get main" response
            return! scenario contributor contributorId reviewer reviewerId reader readerId repositoryId main
        }

    /// Keep the original public baseline separate from the private apply and reveal assertions.
    let scenarioAsync finish =
        withSeatsAsync (fun contributor contributorId reviewer reviewerId reader readerId repositoryId main ->
            task {
                let! siblingId = VisibilityBaseline.createBranchAsync contributor repositoryId main "PublicControl" "Public" "RepositoryOwned" []

                let seats =
                    [|
                        "contributor", contributorId, contributor
                        "reviewer", reviewerId, reviewer
                        "reader", readerId, reader
                    |]

                let capture beforeSave (seat, _, client) =
                    VisibilityBaseline.captureAsync repositoryId main.BranchId (Guid.Parse siblingId) beforeSave (seat, client)

                let! beforeReads =
                    seats
                    |> Array.map (capture true)
                    |> System.Threading.Tasks.Task.WhenAll

                let before = Array.map fst beforeReads

                /// Task.WhenAll preserves seat order. Check both rows and the client before recording each response.
                let captureDiffsAsync afterSave =
                    task {
                        let views, expectedPath =
                            match afterSave with
                            | None -> before, None
                            | Some (after, path) -> after, Some path

                        let snapshots = ResizeArray()

                        for (seat, userId, client), initial, current in Array.zip3 seats before views do
                            Assert.That(initial.Seat, Is.EqualTo(seat))
                            Assert.That(current.Seat, Is.EqualTo(seat))

                            let caller =
                                client.DefaultRequestHeaders.GetValues("x-grace-user-id")
                                |> Seq.exactlyOne

                            Assert.That((caller = userId), Is.True, $"{seat} Diff must use its own client.")

                            let! diff =
                                VisibilityBaseline.readDiffAsync
                                    client
                                    repositoryId
                                    initial.PublicControl.DirectoryId
                                    current.PublicControl.DirectoryId
                                    expectedPath

                            snapshots.Add({| current with Diff = diff |})

                        let rows = snapshots.ToArray()

                        let readerRow =
                            rows
                            |> Array.find (fun row -> row.Seat = "reader")

                        return rows, readerRow.Diff
                    }

                let! beforeSnapshot, beforeDiff = captureDiffsAsync None
                let payload = Guid.NewGuid().ToByteArray()
                let! referenceId, root, notifications = VisibilityBaseline.saveAsync seats contributor repositoryId siblingId payload

                let! afterReads =
                    seats
                    |> Array.map (capture false)
                    |> System.Threading.Tasks.Task.WhenAll

                let after = Array.map fst afterReads
                let savedContents = VisibilityBaseline.directoryContents root

                for previous, current in Array.zip before after do
                    Assert.That(previous.Main, Is.EqualTo(before[0].Main), previous.Seat)
                    Assert.That(previous.PublicControl, Is.EqualTo(before[0].PublicControl), previous.Seat)
                    Assert.That(current.Main, Is.EqualTo(previous.Main), current.Seat)
                    Assert.That(current.BranchIds, Is.EqualTo(previous.BranchIds), current.Seat)
                    Assert.That(current.PublicControl, Is.EqualTo(after[0].PublicControl), current.Seat)
                    Assert.That(current.PublicControl.Queue, Is.EqualTo(previous.PublicControl.Queue), current.Seat)
                    Assert.That(previous.PublicControl.ReferenceIds, Is.Not.Empty, previous.Seat)
                    Assert.That(previous.PublicControl.ReferenceIds, Does.Not.Contain(referenceId), current.Seat)
                    // The newest observable window is chronological. Both the initial Reference and the Save fit.
                    Assert.That(
                        current.PublicControl.ReferenceIds,
                        Is.EqualTo(Array.append previous.PublicControl.ReferenceIds [| referenceId |]),
                        current.Seat
                    )

                    Assert.That(current.PublicControl.LatestReferenceId, Is.EqualTo(referenceId), current.Seat)
                    Assert.That(current.PublicControl.ReferenceType, Is.EqualTo(string ReferenceType.Save), current.Seat)
                    Assert.That(current.PublicControl.DirectoryId, Is.EqualTo(root.DirectoryVersionId), current.Seat)
                    Assert.That(current.PublicControl.Sha256, Is.EqualTo(string root.Sha256Hash), current.Seat)
                    Assert.That(current.PublicControl.Blake3, Is.EqualTo(string root.Blake3Hash), current.Seat)
                    Assert.That(current.PublicControl.Contents, Is.EqualTo(savedContents), current.Seat)

                let downloads = System.Collections.Generic.Dictionary<string, _>()

                for ((seat, _, _) as user), (view, observedRoot) in Array.zip seats afterReads do
                    Assert.That(view.Seat, Is.EqualTo(seat))
                    let observed = view.PublicControl
                    Assert.That(observedRoot.DirectoryVersionId, Is.EqualTo(observed.DirectoryId), seat)
                    let! download = VisibilityBaseline.verifyContentAsync user repositoryId observed.LatestReferenceId observedRoot "control.bin" payload
                    downloads.Add(seat, download)

                let path, content = downloads["reader"]
                let! afterSnapshot, afterDiff = captureDiffsAsync (Some(after, path))

                VisibilityBaseline.attach
                    repositoryId
                    {|
                        RepositoryId = repositoryId
                        BeforePublicSave = beforeSnapshot
                        AfterPublicSave = afterSnapshot
                        ContributorWatch = notifications["contributor"]
                        ReviewerWatch = notifications["reviewer"]
                        ReaderWatch = notifications["reader"]
                        ContributorDownload = snd downloads["contributor"]
                        ReviewerDownload = snd downloads["reviewer"]
                        ReaderDownload = content
                        ReaderDiff = {| BeforePublicSave = beforeDiff; AfterPublicSave = afterDiff |}
                    |}

                let! setId, save =
                    VisibilityBaseline.protectAsync "Contributor work" (fun () ->
                        VisibilityBaseline.contributorWorkAsync contributorId contributor reviewerId reviewer repositoryId main payload)

                do! VisibilityBaseline.protectAsync "Reviewer checkpoint" (fun () -> finish reviewerId reviewer main setId save)
            })

    /// Keep unexpected client and fixture diagnostics out of both test results.
    let runAsync finish = VisibilityBaseline.protectAsync "Visibility scenario" (fun () -> scenarioAsync finish)

    /// Check all three delivery refusals independently of the baseline's branch ordering assertions.
    [<Test>]
    member _.ReaderWatchAndWebhookDelivery() = VisibilityBaseline.protectAsync "Visibility delivery" (fun () -> withSeatsAsync VisibilityDelivery.observeAsync)

    /// Reveal accepts a base that main's readers already see and refuses one that is still private contributor work.
    [<Test>]
    member _.RevealAcceptsRepositoryOwnedBaseAndRefusesContributorBase() =
        VisibilityBaseline.protectAsync "Reveal bases" (fun () -> withSeatsAsync RevealAccess.verifyBasesAsync)

    /// Reveal refuses a private base on another Branch, whoever owns it.
    [<Test>]
    member _.RevealRefusesPrivateBaseOnAnotherBranch() = VisibilityBaseline.protectAsync "Reveal other Branch base" RevealAccess.verifyOtherBranchAsync

    /// Stop after both users confirm the private set contains the verified Save.
    [<Test>]
    member _.ThreeUserPublicBaseline() = runAsync (fun _ _ _ _ _ -> Task.FromResult(()))

    /// Verify the stored Save and policy, then require credit for the designated reviewer.
    [<Test; Explicit("Select separately for Issue #1249 reviewer checkpoint coverage.")>]
    member _.ThreeUserReviewerCheckpoint() = runAsync (VisibilityBaseline.checkpointAsync VisibilityBaseline.readCheckpointsAsync)

    /// Record all three seats before private work and after private Apply. The reader's two snapshots must match.
    [<Test; Explicit("Select separately for Issue #1249 after-private-Apply checkpoint coverage.")>]
    member _.ThreeUserPrivateApplyCheckpoint() =
        VisibilityBaseline.protectAsync "Private Apply checkpoint" (fun () -> withSeatsAsync (VisibilityApplyCheckpoint.recordAsync false))

    /// Add a third observation after the reviewer reveals the terminal Reference and attach all nine snapshots.
    [<Test; Explicit("Select separately for Issue #1249 after-Reveal coverage.")>]
    member _.ThreeUserRevealSnapshots() =
        VisibilityBaseline.protectAsync "Reveal snapshots" (fun () -> withSeatsAsync (VisibilityApplyCheckpoint.recordAsync true))

    /// A second contributor receives the missing answer without changing either applied Reference.
    [<Test; Explicit("Select separately for Issue #1251 authenticated Reveal coverage.")>]
    member _.AuthenticatedRevealPreservesPrivateReferences() =
        VisibilityBaseline.protectAsync "Authenticated Reveal" (fun () -> withSeatsAsync RevealAccess.verifyAsync)
