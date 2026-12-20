namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Server.Tests.BranchServerTestHelpers
open Grace.Server.Tests.DiffServerTestHelpers
open Grace.Shared
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Diff
open NUnit.Framework
open System
open System.Collections.Generic
open System.Text
open System.Net
open System.Net.Http
open Grace.Types.Reference
open Azure.Storage.Blobs.Specialized
open Grace.Actors.Extensions

/// Create one Save per sibling Branch so Save notifications cannot compare the pair.
module private RepositoryReadHelpers =
    /// Upload one unique object to the hosted test store.
    let upload repo (name: string) =
        task {
            let bytes = Encoding.UTF8.GetBytes($"{name}-{Guid.NewGuid():N}")

            let file = FileVersion.CreateWithHashes name (sha256Hex bytes) (blake3Hex bytes) String.Empty false (int64 bytes.Length)

            do! uploadFileToObjectStorageAsync repo bytes file
            return file
        }

    /// Stage a complete root and confirm the Branch exposes its Save.
    let saveAsync (repo: string) (files: FileVersion list) =
        task {
            let! parentId = stagingBranchId repo
            let! parent = ReferenceServerTestHelpers.getBranchAsync repo parentId
            let! branch = ReferenceServerTestHelpers.createBranchAsync repo parent

            let entries =
                files
                |> List.map (fun f -> DirectoryVersionPreimageEntry.File f.RelativePath f.Size f.Blake3Hash f.Sha256Hash)
                |> List.toArray

            let path = Constants.RootDirectoryPath

            let root =
                DirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    (Guid.Parse ownerId)
                    (Guid.Parse organizationId)
                    (Guid.Parse repo)
                    path
                    (computeSha256ForDirectoryEntries path entries)
                    (computeBlake3ForDirectory path entries)
                    (List<DirectoryVersionId>())
                    (List<FileVersion>(files))
                    (files |> List.sumBy (fun f -> f.Size))

            do! saveDirectoryVersionsAsync repo [ root ]
            use! response = saveReferenceResponseAsync repo branch root.DirectoryVersionId root.Sha256Hash
            Assert.That(response.StatusCode, Is.EqualTo(Net.HttpStatusCode.OK))
            let! saved = ReferenceServerTestHelpers.getBranchAsync repo (string branch.BranchId)
            Assert.That(saved.LatestSave.DirectoryId, Is.EqualTo(root.DirectoryVersionId))
            Assert.That(saved.LatestSave.ReferenceId, Is.Not.EqualTo(Guid.Empty))
            Assert.That(saved.LatestSave.BranchId, Is.EqualTo(branch.BranchId))
            return root, saved.LatestSave
        }

    /// Each principal is local to one case and uses the hosted test authentication handler.
    let clientFor (user: string) =
        let client = new HttpClient(BaseAddress = Client.BaseAddress)
        client.DefaultRequestHeaders.Add("x-grace-user-id", user)
        client

    /// Grant only the requested role, through the same route used by the access tests.
    let grant repo branch user role =
        task {
            let request =
                Parameters.Access.GrantRoleParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repo,
                    ScopeKind = (if String.IsNullOrEmpty branch then "repo" else "branch"),
                    BranchId = branch,
                    PrincipalType = "User",
                    PrincipalId = user,
                    RoleId = role,
                    Source = "test",
                    CorrelationId = generateCorrelationId ()
                )

            use! response = Client.PostAsync("/authorize/grant-role", createJsonContent request)
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), role)
        }

    /// Compare the public answer without request-specific timestamps and correlation IDs.
    let hiddenAnswer (response: HttpResponseMessage) =
        task {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
            let! body = response.Content.ReadAsStringAsync()
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(Grace.Server.Security.EntityNotFound.Message))
            Assert.That(error.Properties, Is.Empty)
            let answer = Text.Json.Nodes.JsonNode.Parse(body).AsObject()

            for name in
                answer
                |> Seq.map (fun property -> property.Key)
                |> Seq.toArray do
                if
                    name.Equals("EventTime", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("CorrelationId", StringComparison.OrdinalIgnoreCase)
                then
                    answer.Remove(name) |> ignore

            return answer
        }

    /// Look up all requested IDs in one Repository.
    let batch (client: HttpClient) repo (ids: Guid array) =
        let request =
            Parameters.Repository.GetReferencesByReferenceIdParameters(
                OwnerId = ownerId,
                OrganizationId = organizationId,
                RepositoryId = repo,
                ReferenceIds = ids,
                MaxCount = ids.Length,
                CorrelationId = generateCorrelationId ()
            )

        client.PostAsync("/repository/getReferencesByReferenceId", createJsonContent request)

    /// Check the exact Reference identities and Branches, independent of result order.
    let checkBatch client repo ids (expected: ReferenceDto array) =
        task {
            use! response = batch client repo ids
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK))
            let! result = deserializeContent<GraceReturnValue<ReferenceDto array>> response
            /// Include the Save's DirectoryVersion so a different Save cannot satisfy the control.
            let identity (r: ReferenceDto) = r.RepositoryId, r.BranchId, r.ReferenceId, r.DirectoryId, r.ReferenceType
            Assert.That(result.ReturnValue |> Array.map identity, Is.EquivalentTo(expected |> Array.map identity))
        }

open RepositoryReadHelpers

/// Exercise RepositoryRead with fresh test identities and the hosted fixture's isolated Repositories.
[<Parallelizable(ParallelScope.Self)>]
type RepositoryReadRoutes() =
    /// An ungranted caller cannot see the Repository. A RepositoryReader sees the actual added file.
    [<TestCase("/diff/getDiff"); TestCase("/diff/getDiffBySha256Hash"); TestCase("/diff/getDiffByBlake3Hash"); TestCase("/diff/populate")>]
    member _.DiffRequiresRepositoryRead(route: string) =
        task {
            let repo = repositoryIds[0]
            let! original = upload repo "base.txt"
            let! first, _ = saveAsync repo [ original ]
            let! added = upload repo "added.txt"
            let! second, _ = saveAsync repo [ original; added ]
            let a, b = first.DirectoryVersionId, second.DirectoryVersionId
            let readerId = string (Guid.NewGuid())
            do! grant repo "" readerId "RepositoryReader"
            use reader = clientFor readerId
            use outsider = clientFor (string (Guid.NewGuid()))

            /// Issue the same request with a fresh correlation ID for each caller.
            let post (client: HttpClient) =
                let content =
                    match route with
                    | "/diff/getDiff" -> createJsonContent (getDiffParameters repo a b)
                    | "/diff/getDiffBySha256Hash" -> createJsonContent (getDiffBySha256HashParameters repo first.Sha256Hash second.Sha256Hash)
                    | "/diff/getDiffByBlake3Hash" -> createJsonContent (getDiffByBlake3HashParameters repo first.Blake3Hash second.Blake3Hash)
                    | "/diff/populate" ->
                        createJsonContent (
                            Parameters.Diff.PopulateParameters(
                                OwnerId = ownerId,
                                OrganizationId = organizationId,
                                RepositoryId = repo,
                                DirectoryVersionId1 = a,
                                DirectoryVersionId2 = b,
                                CorrelationId = generateCorrelationId ()
                            )
                        )
                    | _ -> invalidArg "route" "Unknown Diff route."

                client.PostAsync(route, content)

            if route = "/diff/populate" then
                let! file = getFileObjectAzuriteBlockBlobClientAsync repo original

                let container =
                    file
                        .GetParentBlobContainerClient()
                        .GetParentBlobServiceClient()
                        .GetBlobContainerClient("diffs")

                let key = ActorProxy.Diff.GetPrimaryKey a b
                let grain = Orleans.Runtime.GrainId.Parse($"diffactor/{key}")
                let blob = container.GetBlobClient(Grace.Server.DiffBlobGrainStorage.safeBlobName "Diff" grain)
                let! before = blob.ExistsAsync()
                Assert.That(before.Value, Is.False, "Fresh pair")
                use! denied = post outsider
                let! after = blob.ExistsAsync()
                use! allowed = post reader
                let! stored = blob.ExistsAsync()

                Assert.Multiple (fun () ->
                    Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.NotFound))
                    Assert.That(after.Value, Is.False, "Unprivileged Populate stored a Diff")
                    Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                    Assert.That(stored.Value, Is.True, "Reader Populate must store the observed Diff"))

                let! result = deserializeContent<GraceReturnValue<string>> allowed
                Assert.That(result.ReturnValue, Is.EqualTo("DiffActor.Compute: populated."))
            else
                use! denied = post outsider
                let! _ = hiddenAnswer denied
                use! allowed = post reader
                Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK))
                let! result = deserializeContent<GraceReturnValue<DiffDto>> allowed
                let diff = result.ReturnValue
                Assert.That(diff.RepositoryId, Is.EqualTo(Guid.Parse repo))

                Assert.That(
                    [|
                        diff.DirectoryVersionId1
                        diff.DirectoryVersionId2
                    |],
                    Is.EquivalentTo([| a; b |])
                )

                Assert.That(
                    diff.Differences.Contains(FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.File (RelativePath "added.txt")),
                    Is.True
                )
        }

    /// Neither an unrelated Repository grant nor BranchReader on the requested Branch grants RepositoryRead.
    [<TestCase("none"); TestCase("branch"); TestCase("otherRepository")>]
    member _.HiddenBatchMatchesMissingIds(scope: string) =
        task {
            let repo = repositoryIds[0]
            let! file = upload repo "hidden.txt"
            let! _, saved = saveAsync repo [ file ]
            let user = string (Guid.NewGuid())

            if scope = "branch" then
                do! grant repo (string saved.BranchId) user "BranchReader"
            elif scope = "otherRepository" then
                do! grant repositoryIds[1] "" user "RepositoryReader"

            use caller = clientFor user

            if scope = "branch" then
                let parameters = getBranchParameters repo (string saved.BranchId)
                use! branch = caller.PostAsync("/branch/get", createJsonContent parameters)
                Assert.That(branch.StatusCode, Is.EqualTo(HttpStatusCode.OK), "BranchReader must be effective")
            elif scope = "otherRepository" then
                do! checkBatch caller repositoryIds[1] [| saved.ReferenceId |] [||]

            use! hidden = batch caller repo [| saved.ReferenceId |]
            use! missing = batch caller repo [| Guid.NewGuid() |]
            let! realAnswer = hiddenAnswer hidden
            let! missingAnswer = hiddenAnswer missing
            Assert.That(Text.Json.Nodes.JsonNode.DeepEquals(realAnswer, missingAnswer), Is.True)
        }

    /// Even a reader of both Repositories receives only References in the requested Repository.
    [<Test>]
    member _.BatchIncludesSiblingBranchesOnlyInRequestedRepository() =
        task {
            let repo, other = repositoryIds[0], repositoryIds[1]
            let! file = upload repo "left.txt"
            let! _, left = saveAsync repo [ file ]
            let! added = upload repo "right.txt"
            let! _, right = saveAsync repo [ file; added ]
            let! foreignFile = upload other "foreign.txt"
            let! _, foreign = saveAsync other [ foreignFile ]
            let user = string (Guid.NewGuid())
            do! grant repo "" user "RepositoryReader"
            do! grant other "" user "RepositoryReader"
            use reader = clientFor user
            let missing = Guid.NewGuid()

            let ids =
                [|
                    left.ReferenceId
                    foreign.ReferenceId
                    missing
                    right.ReferenceId
                |]

            do! checkBatch reader repo ids [| left; right |]
            do! checkBatch reader other ids [| foreign |]
            do! checkBatch reader repo [| foreign.ReferenceId |] [||]
            do! checkBatch reader repo [| missing |] [||]
        }

    /// The DirectoryVersion reads require RepositoryRead on the requested Repository (#1253). A caller without it, or
    /// with RepositoryReader only on another Repository, gets the hidden answer a missing DirectoryVersion gets. A direct
    /// or group RepositoryReader reads the DirectoryVersion.
    [<TestCase("/directory/get")>]
    [<TestCase("/directory/getByDirectoryIds")>]
    [<TestCase("/directory/getBySha256Hash")>]
    [<TestCase("/directory/getByBlake3Hash")>]
    [<TestCase("/directory/getDirectoryVersionsRecursive")>]
    member _.DirectoryVersionReadsRequireRepositoryRead(route: string) =
        task {
            let repo = repositoryIds[0]
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()
            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repo (RelativePath $"/read-{childId:N}/") []
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repo Constants.RootDirectoryPath [ child ]
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync child
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync root

            /// Publishes a root on a fresh public Repository-owned Branch that any RepositoryReader observes, since a
            /// DirectoryVersion is readable only through a visible Reference.
            let publishAsync repositoryIndex (published: DirectoryVersionServerTestHelpers.DirectoryVersionModel) =
                task {
                    let repositoryId = repositoryIds[repositoryIndex]
                    let! parentBranch = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[repositoryIndex]

                    let! branchId =
                        BranchServerTestHelpers.createBranchWithVisibilityAsync
                            Client
                            repositoryId
                            parentBranch
                            $"RepositoryRead{Guid.NewGuid():N}"
                            "Public"
                            "RepositoryOwned"

                    let! branch = BranchServerTestHelpers.waitForBranchAsync repositoryId branchId
                    use! saved = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch published.DirectoryVersionId published.Sha256Hash
                    saved.EnsureSuccessStatusCode() |> ignore
                }

            do! publishAsync 0 root

            /// Ask for the given DirectoryVersion in the given Repository, through the route under test.
            let post (client: HttpClient) repositoryId (directoryVersion: DirectoryVersionServerTestHelpers.DirectoryVersionModel) =
                let id = directoryVersion.DirectoryVersionId

                let content =
                    match route with
                    | "/directory/get"
                    | "/directory/getDirectoryVersionsRecursive" -> createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId id)
                    | "/directory/getByDirectoryIds" ->
                        let parameters = Parameters.DirectoryVersion.GetByDirectoryIdsParameters()
                        parameters.OwnerId <- ownerId
                        parameters.OrganizationId <- organizationId
                        parameters.RepositoryId <- repositoryId
                        parameters.DirectoryVersionId <- $"{id}"
                        parameters.DirectoryIds.Add(id)
                        parameters.CorrelationId <- generateCorrelationId ()
                        createJsonContent parameters
                    | "/directory/getBySha256Hash" ->
                        createJsonContent (DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId id directoryVersion.Sha256Hash)
                    | "/directory/getByBlake3Hash" ->
                        createJsonContent (DirectoryVersionServerTestHelpers.getByBlake3HashParameters repositoryId directoryVersion.Blake3Hash)
                    | _ -> invalidArg "route" "Unknown DirectoryVersion route."

                client.PostAsync(route, content)

            /// The DirectoryVersion ids an allowed read returned, whatever shape the route answers with.
            let returnedIds (response: HttpResponseMessage) =
                task {
                    do! DirectoryVersionServerTestHelpers.assertOk response

                    match route with
                    | "/directory/get" ->
                        let! result = deserializeContent<GraceReturnValue<Grace.Types.DirectoryVersion.DirectoryVersionDto>> response

                        return
                            [|
                                result.ReturnValue.DirectoryVersion.DirectoryVersionId
                            |]
                    | "/directory/getBySha256Hash"
                    | "/directory/getByBlake3Hash" ->
                        let! result = deserializeContent<GraceReturnValue<DirectoryVersionServerTestHelpers.DirectoryVersionModel>> response

                        return
                            [|
                                result.ReturnValue.DirectoryVersionId
                            |]
                    | _ ->
                        let! result = deserializeContent<GraceReturnValue<Grace.Types.DirectoryVersion.DirectoryVersionDto array>> response

                        return
                            result.ReturnValue
                            |> Array.map (fun dto -> dto.DirectoryVersion.DirectoryVersionId)
                }

            let expectedIds =
                if route = "/directory/getDirectoryVersionsRecursive" then
                    [| rootId; childId |]
                else
                    [| rootId |]

            // A never-created DirectoryVersion with its own id and hashes, for the answer a missing one gets.
            let missing = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repo (RelativePath $"/missing-{Guid.NewGuid():N}/") []

            let outsiderId = string (Guid.NewGuid())
            let otherReaderId = string (Guid.NewGuid())
            let readerId = string (Guid.NewGuid())
            let groupMemberId = string (Guid.NewGuid())
            let groupId = string (Guid.NewGuid())
            do! grant repositoryIds[1] "" otherReaderId "RepositoryReader"
            do! grant repo "" readerId "RepositoryReader"

            let groupGrant =
                Parameters.Access.GrantRoleParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repo,
                    ScopeKind = "repo",
                    PrincipalType = "Group",
                    PrincipalId = groupId,
                    RoleId = "RepositoryReader",
                    Source = "test",
                    CorrelationId = generateCorrelationId ()
                )

            use! groupGranted = Client.PostAsync("/authorize/grant-role", createJsonContent groupGrant)
            Assert.That(groupGranted.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Group RepositoryReader")

            use outsider = clientFor outsiderId
            use otherReader = clientFor otherReaderId
            use reader = clientFor readerId
            use groupMember = clientFor groupMemberId
            groupMember.DefaultRequestHeaders.Add("x-grace-groups", groupId)

            for client, name in
                [
                    outsider, "no grant"
                    otherReader, "RepositoryReader on another Repository"
                ] do
                use! hidden = post client repo root
                use! absent = post client repo missing
                let! realAnswer = hiddenAnswer hidden
                let! absentAnswer = hiddenAnswer absent
                Assert.That(Text.Json.Nodes.JsonNode.DeepEquals(realAnswer, absentAnswer), Is.True, name)

            // The other Repository's reader is effective there; the grant does not reach the requested Repository.
            let other =
                DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryIds[1] (RelativePath $"/other-{Guid.NewGuid():N}/") []

            let otherRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryIds[1] Constants.RootDirectoryPath [ other ]
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync other
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync otherRoot
            do! publishAsync 1 otherRoot
            use! otherAllowed = post otherReader repositoryIds[1] other
            let! otherIds = returnedIds otherAllowed
            Assert.That(otherIds, Is.EquivalentTo([| other.DirectoryVersionId |]))

            for client, name in
                [
                    reader, "direct RepositoryReader"
                    groupMember, "group RepositoryReader"
                ] do
                use! allowed = post client repo root
                let! ids = returnedIds allowed
                Assert.That(ids, Is.EquivalentTo(expectedIds), name)

            // A reader whose own claim denies this child gets the same answer as a missing child.
            reader.DefaultRequestHeaders.Add("x-grace-claims", readerId)
            do! PathPermissionTestHelpers.upsertPathPermissionAsync Client ownerId organizationId repo $"/read-{childId:N}/" [ readerId, "NoAccess" ]
            // Compare the route's missing error, allowing only the supplied locator and per-request values to vary.
            let missingResult (version: DirectoryVersionServerTestHelpers.DirectoryVersionModel) =
                task {
                    use! response = post reader repo version
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), route)
                    let! body = response.Content.ReadAsStringAsync()
                    let error = deserialize<GraceError> body

                    let normalize (value: string) =
                        value
                            .Replace(string version.DirectoryVersionId, "ID")
                            .Replace(string version.Blake3Hash, "HASH")

                    return normalize error.Error, normalize (serialize error.Properties)
                }

            let! absent = missingResult missing

            for version in [ child; root ] do
                let! denied = missingResult version
                Assert.That(denied, Is.EqualTo(absent), route)

            let permitted = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repo (RelativePath $"/public-{childId:N}/") []
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync permitted

            // Publish permitted under its own root, so a visible Reference reaches it outside the denied path.
            let permittedRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repo Constants.RootDirectoryPath [ permitted ]
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync permittedRoot
            do! publishAsync 0 permittedRoot
            use! visible = post reader repo permitted
            let! visibleIds = returnedIds visible
            Assert.That(visibleIds, Is.EquivalentTo([| permitted.DirectoryVersionId |]))
            use! stillAllowed = post groupMember repo root
            let! remainingIds = returnedIds stillAllowed
            Assert.That(remainingIds, Is.EquivalentTo(expectedIds))
        }
