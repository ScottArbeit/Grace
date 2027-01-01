namespace Grace.Server.Tests

open Grace.Actors.Constants
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open NUnit.Framework
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks

/// Issue #1679 on a running server: while one stored DirectoryVersion can't be read, no route may answer with a shorter
/// tree or a smaller size. This uses the real routes, Orleans, and the Cosmos DB and Azure Blob Storage emulators.
///
/// The record is damaged so that Orleans can't load it. That fails the grain's activation, as a failed Cosmos DB read does,
/// but Cosmos DB itself answers normally. Applying a PromotionSet isn't covered.
type UnreadableDirectoryVersionServerTests() =

    /// Reads or replaces the stored state of one DirectoryVersion in this test's own Repository.
    let withStateAsync (repositoryId: RepositoryId) (directoryVersionId: DirectoryVersionId) (replacement: JsonNode option) =
        task {
            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)

            let query =
                Microsoft.Azure.Cosmos
                    .QueryDefinition(
                        "SELECT * FROM c WHERE c.PartitionKey = @repositoryId AND c.PartitionKey2 = @grainType AND (ENDSWITH(c.id, @dashed, true) OR ENDSWITH(c.id, @compact, true))"
                    )
                    .WithParameter("@repositoryId", string repositoryId)
                    .WithParameter("@grainType", StateName.DirectoryVersion)
                    .WithParameter("@dashed", $"_{directoryVersionId:D}")
                    .WithParameter("@compact", $"_{directoryVersionId:N}")

            use iterator = container.GetItemQueryIterator<JsonElement>(query)
            let documents = ResizeArray<JsonObject>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    documents.Add(JsonNode.Parse(document.GetRawText()).AsObject())

            Assert.That(documents.Count, Is.EqualTo 1, $"Expected one stored DirectoryVersion {directoryVersionId}.")
            let document = documents[0]
            let state = document["State"].DeepClone()

            match replacement with
            | Option.None -> ()
            | Some replacement ->
                document["State"] <- replacement.DeepClone()

                let partitionKey =
                    Microsoft.Azure.Cosmos
                        .PartitionKeyBuilder()
                        .Add(string repositoryId)
                        .Add(document["PartitionKey2"].GetValue<string>())
                        .Add(document["PartitionKey3"].GetValue<string>())
                        .Build()

                use stream = new IO.MemoryStream(Text.Encoding.UTF8.GetBytes(document.ToJsonString()))
                use! response = container.ReplaceItemStreamAsync(stream, document["id"].GetValue<string>(), partitionKey)
                Assert.That(response.IsSuccessStatusCode, Is.True, response.ErrorMessage)

            return state
        }

    /// The recursive sizes stored for one DirectoryVersion.
    let storedSizesAsync repositoryId directoryVersionId =
        task {
            let! state = withStateAsync repositoryId directoryVersionId Option.None

            return
                deserialize<List<DirectoryVersionEvent>>(state.ToJsonString())
                |> Seq.choose (fun stored ->
                    match stored.Event with
                    | DirectoryVersionEventType.RecursiveSizeSet size -> Some size
                    | _ -> Option.None)
                |> Seq.toList
        }

    /// Requires an answer's status and returns its body.
    let requireStatusAsync (expected: HttpStatusCode) (name: string) (request: Task<HttpResponseMessage>) =
        task {
            use! response = request
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo expected, $"{name}: {body}")
            return body
        }

    /// A grandchild of a saved tree can't be read. The three routes and the CLI must report errors, and no size may be
    /// stored. Once the record is readable, the same requests return the whole tree and its whole size.
    [<Test; NonParallelizable>]
    member _.NoRouteAnswersWithAShorterTreeWhileAStoredDirectoryCannotBeRead() =
        MissingDirectoryVersionRecoveryHelpers.withFirstSaveAsync (fun saved ->
            task {
                let repositoryId = saved.RepositoryId
                let! status, tree = MissingDirectoryVersionRecoveryHelpers.assertLatestSaveTreeIsCompleteAsync saved
                let! branch = BranchServerTestHelpers.getBranchAsync (string repositoryId) (string saved.BranchId)
                let parent = MissingDirectoryVersionRecoveryHelpers.idInStatus status "a"
                let unreadable = MissingDirectoryVersionRecoveryHelpers.idInStatus status "a/b"

                // New ids have no saved listing, no stored size, and no activation that already read the record.
                let renames =
                    [ status.RootDirectoryId; parent; unreadable; branch.LatestSave.ReferenceId ]
                    |> List.map (fun id -> id, Guid.NewGuid())

                let renamed id =
                    renames
                    |> List.tryPick (fun (source, copy) -> if source = id then Some copy else Option.None)
                    |> Option.defaultValue id

                let root, reference = renamed status.RootDirectoryId, renamed branch.LatestSave.ReferenceId

                /// Keeps only the Created event, so a copy has no stored size.
                let keepCreated (document: JsonObject) =
                    let events = document["State"].AsArray()

                    while events.Count > 1 do
                        events.RemoveAt(events.Count - 1)

                for source, children in [ status.RootDirectoryId, [ parent ]; parent, [ unreadable ]; unreadable, [] ] do
                    do!
                        MissingDirectoryVersionRecoveryHelpers.copyGrainDocumentAsync
                            repositoryId
                            StateName.DirectoryVersion
                            source
                            (source :: children |> List.map (fun id -> id, renamed id))
                            keepCreated

                let! readable = withStateAsync repositoryId (renamed unreadable) (Some(JsonValue.Create "This state can't be read."))

                do!
                    MissingDirectoryVersionRecoveryHelpers.copyGrainDocumentAsync
                        repositoryId
                        StateName.Reference
                        branch.LatestSave.ReferenceId
                        [ branch.LatestSave.ReferenceId, reference; status.RootDirectoryId, root ]
                        ignore

                let parameters forceRecompute =
                    Parameters.Branch.ListContentsParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = string repositoryId,
                        BranchId = string saved.BranchId,
                        ReferenceId = string reference,
                        ForceRecompute = forceRecompute,
                        CorrelationId = generateCorrelationId ()
                    )

                let listContents forceRecompute = Client.PostAsync("/branch/listContents", createJsonContent (parameters forceRecompute))
                let recursiveSize () = Client.PostAsync("/branch/getRecursiveSize", createJsonContent (parameters false))

                let listDirectories () =
                    Client.PostAsync(
                        "/directory/getDirectoryVersionsRecursive",
                        createJsonContent (DirectoryVersionServerTestHelpers.getParameters (string repositoryId) root)
                    )

                /// Runs `grace branch list-contents` for the copied Reference.
                let listThroughCli () =
                    BranchServerTestHelpers.runGraceCommandWithCapturedStdout
                        [|
                            "branch"
                            "list-contents"
                            "--reference-id"
                            string reference
                            "--output"
                            "Normal"
                        |]

                let! _ = requireStatusAsync HttpStatusCode.InternalServerError "listContents" (listContents false)
                let! _ = requireStatusAsync HttpStatusCode.InternalServerError "listContents with ForceRecompute" (listContents true)
                let! _ = requireStatusAsync HttpStatusCode.InternalServerError "getDirectoryVersionsRecursive" (listDirectories ())
                let! _ = requireStatusAsync HttpStatusCode.InternalServerError "getRecursiveSize" (recursiveSize ())
                let failedExitCode, failedOutput = listThroughCli ()
                Assert.That(failedExitCode, Is.Not.Zero, failedOutput)
                let! sizesWhileUnreadable = storedSizesAsync repositoryId root
                Assert.That(sizesWhileUnreadable, Is.Empty, "No size is stored.")

                let! _ = withStateAsync repositoryId (renamed unreadable) (Some readable)

                let expectedIds =
                    tree
                    |> Array.map (fun directoryVersion -> renamed directoryVersion.DirectoryVersionId)

                let expectedSize = tree |> Array.sumBy (fun directoryVersion -> directoryVersion.Size)

                let requireWholeTree (name: string) (body: string) =
                    let returned = (deserialize<GraceReturnValue<DirectoryVersionDto array>> body).ReturnValue

                    Assert.That(
                        returned
                        |> Array.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.DirectoryVersionId),
                        Is.EquivalentTo expectedIds,
                        name
                    )

                    let files =
                        returned
                        |> Seq.collect (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.Files)
                        |> Seq.map (fun file -> string file.RelativePath)
                        |> Set.ofSeq

                    Assert.That(Set.isSubset (Set.ofList MissingDirectoryVersionRecoveryHelpers.savedFiles) files, Is.True, name)

                let! sizeBody = requireStatusAsync HttpStatusCode.OK "getRecursiveSize" (recursiveSize ())
                Assert.That((deserialize<GraceReturnValue<int64>> sizeBody).ReturnValue, Is.EqualTo expectedSize)
                let! storedSizes = storedSizesAsync repositoryId root
                Assert.That(storedSizes, Is.EqualTo [ expectedSize ])

                let! body = requireStatusAsync HttpStatusCode.OK "listContents" (listContents false)
                requireWholeTree "listContents" body
                let! body = requireStatusAsync HttpStatusCode.OK "listContents with ForceRecompute" (listContents true)
                requireWholeTree "listContents with ForceRecompute" body
                let! body = requireStatusAsync HttpStatusCode.OK "getDirectoryVersionsRecursive" (listDirectories ())
                requireWholeTree "getDirectoryVersionsRecursive" body
                let exitCode, output = listThroughCli ()
                Assert.That(exitCode, Is.Zero, output)
                Assert.That(output, Does.Contain "grand.txt")
            })
