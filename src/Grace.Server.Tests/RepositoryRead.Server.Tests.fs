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
