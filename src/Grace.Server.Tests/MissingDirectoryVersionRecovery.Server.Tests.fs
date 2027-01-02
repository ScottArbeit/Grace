namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Checks a disposable working copy after its last Connect or Switch.
module WorkingCopyTimestampChecks =
    /// Read the persisted files independently of the CLI process, then edit two files before cleanup.
    let verify (root: string) (repository: Guid) (paths: string list) sizePath timePath =
        task {
            let grace = Path.Combine(root, Constants.GraceConfigDirectory)
            let db = Path.Combine(grace, Constants.GraceLocalStateDbFileName)
            let! snapshot = Grace.CLI.LocalStateDb.readStatusSnapshotReadOnly db (Guid.Parse ownerId) (Guid.Parse organizationId) repository
            let status = snapshot |> Result.defaultWith failwith

            let times =
                status.Index.Values
                |> Seq.collect (fun directory -> directory.Files)
                |> Seq.map (fun file -> string file.RelativePath, file.LastWriteTimeUtc)
                |> dict

            let path (relative: string) = Path.Combine(root, relative)

            for relative in paths do
                let disk = File.GetLastWriteTimeUtc(path relative)
                // Grace forces a rehash when a coarse clock could hide a second write.
                let expected = if disk.Ticks % 100_000L = 0L then disk.AddTicks 1L else disk
                Assert.That(times[relative], Is.EqualTo(expected), relative)

            let input: Grace.CLI.Services.WorkingTreeScanInput =
                {
                    RootDirectory = root
                    GraceDirectory = grace
                    GraceStatusFile = db
                    DirectoryIgnoreEntries = Array.empty
                    FileIgnoreEntries = Array.empty
                    Libraries = Array.empty
                }

            /// Compare both scans to the same snapshot without updating the working copy.
            let scan () =
                task {
                    let! result = Grace.CLI.Services.scanWorkingTreeForDifferencesReadOnly input status

                    return
                        result
                        |> Result.defaultWith failwith
                        |> Seq.map (fun item -> item.DifferenceType, string item.RelativePath)
                        |> Seq.toArray
                }

            let! unchanged = scan ()
            Assert.That(unchanged, Is.Empty)

            let longer = path sizePath
            let original = File.GetLastWriteTimeUtc longer
            File.AppendAllText(longer, "!")
            File.SetLastWriteTimeUtc(longer, original)
            Assert.That(File.GetLastWriteTimeUtc longer, Is.EqualTo(original))

            let edited = path timePath
            let later = (File.GetLastWriteTimeUtc edited).AddSeconds 4.
            let bytes = File.ReadAllBytes edited
            bytes[0] <- bytes[0] ^^^ 1uy
            File.WriteAllBytes(edited, bytes)
            File.SetLastWriteTimeUtc(edited, later)
            Assert.That(File.GetLastWriteTimeUtc edited, Is.GreaterThan(times[timePath]))
            let! changed = scan ()
            Assert.That(changed, Is.EquivalentTo([| DifferenceType.Change, sizePath; DifferenceType.Change, timePath |]))
        }

/// Groups the setup that issue 1161's hosted save-recovery tests share.
module MissingDirectoryVersionRecoveryHelpers =
    /// The repository a test saved once through the CLI.
    type SavedRepository = { RepositoryId: RepositoryId; BranchId: BranchId; RootDirectory: string }

    /// Every file the first save stores. `a/b` is the grandchild under the unchanged parent `a`; `c` is the sibling a later
    /// save edits; `d` is a sibling no save changes, so recovery must keep its id.
    let savedFiles = [ "root.txt"; "a/child.txt"; "a/b/grand.txt"; "c/sibling.txt"; "d/kept.txt" ]

    /// Runs `grace branch save` in Normal output, the mode that records local status.
    let saveThroughCli message =
        let exitCode, output = BranchServerTestHelpers.runGraceCommandWithCapturedStdout [| "branch"; "save"; "--message"; message; "--output"; "Normal" |]

        Assert.That(exitCode, Is.EqualTo(0), output)

    /// Creates a repository through the CLI and saves the supplied files before running the test.
    let withSavedFilesAsync (files: string list) (testBody: SavedRepository -> Task<unit>) =
        BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
            task {
                do! BranchServerTestHelpers.configureSdkForServerAsync ()
                let! publicCliToken = BranchServerTestHelpers.createPublicCliTokenAsync ()
                let previousGraceToken = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken)
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, publicCliToken)

                try
                    let initialConfiguration = Current()
                    initialConfiguration.OwnerId <- Guid.Parse(ownerId)
                    initialConfiguration.OrganizationId <- Guid.Parse(organizationId)
                    initialConfiguration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                    let configPath = Path.Combine(initialConfiguration.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

                    saveConfigFile configPath initialConfiguration
                    let repositoryId = Guid.NewGuid()

                    let createExitCode =
                        Grace.CLI.Tests.TestUserDirectory.runMain
                            [|
                                "repository"
                                "create"
                                "--repository-name"
                                $"MissingDirectoryVersion{Guid.NewGuid():N}"
                                "--repository-id"
                                string repositoryId
                                "--owner-id"
                                ownerId
                                "--organization-id"
                                organizationId
                                "--output"
                                "Json"
                            |]

                    Assert.That(createExitCode, Is.EqualTo(0))
                    resetConfiguration ()
                    let configuration = Current()
                    Assert.That(configuration.RepositoryId, Is.EqualTo(repositoryId))

                    let enableSaveExitCode, enableSaveOutput =
                        BranchServerTestHelpers.runGraceCommandWithCapturedStdout [| "branch"; "enable-save"; "--enabled"; "true"; "--output"; "Json" |]

                    Assert.That(enableSaveExitCode, Is.EqualTo(0), enableSaveOutput)

                    for relativePath in files do
                        let fullPath = Path.Combine(configuration.RootDirectory, relativePath)

                        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)) |> ignore

                        File.WriteAllText(fullPath, $"first save of {relativePath}")

                    saveThroughCli "first save"

                    do! testBody { RepositoryId = repositoryId; BranchId = configuration.BranchId; RootDirectory = configuration.RootDirectory }
                finally
                    Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, previousGraceToken)
                    // Release SQLite handles before the enclosing helper removes the disposable working copy.
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
            })

    /// Starts recovery cases with the original nested tree.
    let withFirstSaveAsync testBody = withSavedFilesAsync savedFiles testBody

    /// The id local status holds for one directory.
    let idInStatus (status: GraceStatus) (relativePath: string) =
        status.Index.Values
        |> Seq.filter (fun directoryVersion -> string directoryVersion.RelativePath = relativePath)
        |> Seq.exactlyOne
        |> fun directoryVersion -> directoryVersion.DirectoryVersionId

    /// Rewrites local status so it names other ids for some directories, as a client holds ids from an earlier save.
    let renameInLocalStatus (renames: (DirectoryVersionId * DirectoryVersionId) list) =
        task {
            let renames = dict renames

            let rename directoryVersionId =
                match renames.TryGetValue directoryVersionId with
                | true, renamed -> renamed
                | false, _ -> directoryVersionId

            let! status = Grace.CLI.Services.readGraceStatusFile ()
            let index = GraceIndex()

            for directoryVersion in status.Index.Values do
                let renamed =
                    LocalDirectoryVersion.CreateWithHashes
                        (rename directoryVersion.DirectoryVersionId)
                        directoryVersion.OwnerId
                        directoryVersion.OrganizationId
                        directoryVersion.RepositoryId
                        directoryVersion.RelativePath
                        directoryVersion.Sha256Hash
                        directoryVersion.Blake3Hash
                        (List<DirectoryVersionId>(directoryVersion.Directories |> Seq.map rename))
                        (List<LocalFileVersion>(directoryVersion.Files))
                        directoryVersion.Size
                        directoryVersion.LastWriteTimeUtc

                index[renamed.DirectoryVersionId] <- renamed

            do! Grace.CLI.Services.writeGraceStatusFile { status with Index = index; RootDirectoryId = rename status.RootDirectoryId }
        }

    /// Counts the branch's Save references.
    let saveCountAsync (saved: SavedRepository) =
        task {
            let! references = BranchServerTestHelpers.getBranchReferencesAsync (string saved.RepositoryId) (string saved.BranchId)

            return
                references
                |> Seq.filter (fun reference -> reference.ReferenceType = ReferenceType.Save)
                |> Seq.length
        }

    /// Asks the server for one DirectoryVersion.
    let getDirectoryVersionResponseAsync (repositoryId: RepositoryId) (directoryVersionId: DirectoryVersionId) =
        Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters (string repositoryId) directoryVersionId))

    /// Requires a 400 whose typed answer names exactly the expected missing DirectoryVersions.
    let assertTypedMissing (expected: DirectoryVersionId array) (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            Assert.That(Grace.Types.DirectoryVersion.MissingDirectoryVersions.get (deserialize<GraceError> body), Is.EqualTo(expected), body)
        }

    /// Checks that the branch's latest Save is the local root, and that the server's tree from that Save's Reference holds
    /// every DirectoryVersion it names and every saved file. Returns local status and the tree.
    ///
    /// The tree is read through the Save's ReferenceId, not by root hashes: a recovery after a refused Reference leaves
    /// the refused attempt's root stored with the same hash pair as the recovered root, and a lookup by hash answers that
    /// two DirectoryVersions with one hash pair are ambiguous.
    let assertLatestSaveTreeIsCompleteAsync (saved: SavedRepository) =
        task {
            let! status = Grace.CLI.Services.readGraceStatusFile ()
            let! branch = BranchServerTestHelpers.getBranchAsync (string saved.RepositoryId) (string saved.BranchId)
            Assert.That(branch.LatestSave.DirectoryId, Is.EqualTo(status.RootDirectoryId))
            Assert.That(branch.LatestSave.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))

            let parameters = Parameters.Branch.ListContentsParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- string saved.RepositoryId
            parameters.BranchId <- string saved.BranchId
            parameters.ReferenceId <- string branch.LatestSave.ReferenceId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/listContents", createJsonContent parameters)

            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

            let tree =
                (deserialize<GraceReturnValue<DirectoryVersion.DirectoryVersionDto array>> body).ReturnValue
                |> Array.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion)

            let treeIds =
                tree
                |> Array.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
                |> Set.ofArray

            Assert.That(treeIds, Does.Contain(status.RootDirectoryId))

            for directoryVersion in tree do
                for childId in directoryVersion.Directories do
                    Assert.That(treeIds, Does.Contain(childId), $"'{directoryVersion.RelativePath}' names {childId}, which the saved tree doesn't hold.")

            let files =
                tree
                |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
                |> Seq.map (fun fileVersion -> string fileVersion.RelativePath)
                |> Set.ofSeq

            for relativePath in savedFiles do
                Assert.That(files, Does.Contain(relativePath))

            return status, tree
        }

    /// `assertLatestSaveTreeIsCompleteAsync`, returning the tree's DirectoryVersion ids.
    let assertLatestSaveIsCompleteAsync (saved: SavedRepository) =
        task {
            let! status, tree = assertLatestSaveTreeIsCompleteAsync saved

            return
                status,
                tree
                |> Array.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
                |> Set.ofArray
        }

    /// Matches one id in its dashed or compact form, in either case.
    let private idPattern (directoryVersionId: DirectoryVersionId) = Regex($"{directoryVersionId:D}|{directoryVersionId:N}", RegexOptions.IgnoreCase)

    /// Replaces one id with another in the same form and case.
    let private replaceId (oldId: DirectoryVersionId) (newId: DirectoryVersionId) (text: string) =
        (idPattern oldId)
            .Replace(
                text,
                MatchEvaluator(fun found ->
                    let formatted = if found.Value.Length = 32 then newId.ToString("N") else newId.ToString("D")

                    if found.Value <> found.Value.ToLowerInvariant() then
                        formatted.ToUpperInvariant()
                    else
                        formatted)
            )

    /// Stores a copy of one DirectoryVersion's grain document with its ids replaced, so the server holds a DirectoryVersion
    /// that names a child it never had. No route can store one: every DirectoryVersion create checks that its children
    /// exist. A stored parent over a reclaimed child is the state issue 1161 recovers from.
    let copyDirectoryVersionDocumentAsync
        (repositoryId: RepositoryId)
        (sourceId: DirectoryVersionId)
        (renames: (DirectoryVersionId * DirectoryVersionId) list)
        =
        task {
            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)


            // Restrict this lookup to the Repository and DirectoryVersion prefix.
            let query =
                Microsoft.Azure.Cosmos
                    .QueryDefinition(
                        "SELECT * FROM c WHERE c.PartitionKey = @repositoryId AND c.PartitionKey2 = @grainType AND (ENDSWITH(c.id, @dashed, true) OR ENDSWITH(c.id, @compact, true))"
                    )
                    .WithParameter("@repositoryId", string repositoryId)
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.DirectoryVersion)
                    .WithParameter("@dashed", $"_{sourceId:D}")
                    .WithParameter("@compact", $"_{sourceId:N}")

            use iterator = container.GetItemQueryIterator<JsonElement>(query)

            let documents = ResizeArray<string>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for document in page do
                    documents.Add(document.GetRawText())

            Assert.That(documents.Count, Is.EqualTo(1), $"Expected one DirectoryVersion grain document for {sourceId} in repository {repositoryId}.")

            let document = JsonNode.Parse(documents[0]).AsObject()

            // Cosmos system properties belong to the source document; the copy gets its own.
            let systemProperties =
                document
                |> Seq.map (fun property -> property.Key)
                |> Seq.filter (fun name -> name.StartsWith("_", StringComparison.Ordinal))
                |> Seq.toArray

            for name in systemProperties do
                document.Remove(name) |> ignore

            let original = document.ToJsonString()

            for oldId, _ in renames do
                Assert.That((idPattern oldId).IsMatch(original), Is.True, $"The grain document for {sourceId} doesn't hold {oldId}.")

            let copied =
                renames
                |> List.fold (fun text (oldId, newId) -> replaceId oldId newId text) original

            use stream = new MemoryStream(Encoding.UTF8.GetBytes(copied))
            let fields = JsonNode.Parse(copied)

            let partitionKey =
                Microsoft.Azure.Cosmos
                    .PartitionKeyBuilder()
                    .Add(string repositoryId)
                    .Add(fields["PartitionKey2"].GetValue<string>())
                    .Add(fields["PartitionKey3"].GetValue<string>())
                    .Build()

            use! response = container.CreateItemStreamAsync(stream, partitionKey)
            Assert.That(response.IsSuccessStatusCode, Is.True, $"Storing the copied grain document failed with {response.StatusCode}: {response.ErrorMessage}")
        }

    /// Every stored DirectoryVersion whose Created event carries this id, read back from the repository's partition and
    /// deserialized from the stored event, not from the document the caller wrote.
    let storedDirectoryVersionsAsync (repositoryId: RepositoryId) (directoryVersionId: DirectoryVersionId) =
        task {
            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)

            let partitionKey =
                Microsoft.Azure.Cosmos.PartitionKeyBuilder().Add(string repositoryId).Add(Grace.Actors.Constants.StateName.DirectoryVersion).Build()

            let query =
                Microsoft.Azure.Cosmos
                    .QueryDefinition(
                        "SELECT VALUE c.State[0].Event.created FROM c WHERE c.PartitionKey = @repositoryId AND c.PartitionKey2 = @grainType AND STRINGEQUALS(c.State[0].Event.created.DirectoryVersionId, @directoryVersionId, true)"
                    )
                    .WithParameter("@repositoryId", string repositoryId)
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.DirectoryVersion)
                    .WithParameter("@directoryVersionId", string directoryVersionId)

            use iterator =
                container.GetItemQueryIterator<JsonElement>(query, requestOptions = Microsoft.Azure.Cosmos.QueryRequestOptions(PartitionKey = partitionKey))

            let directoryVersions = ResizeArray<DirectoryVersion>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for created in page do
                    directoryVersions.Add(JsonSerializer.Deserialize<DirectoryVersion>(created.GetRawText(), Constants.JsonSerializerOptions))

            return directoryVersions.ToArray()
        }

    /// The ids of the stored root DirectoryVersions with exactly this hash pair, read from the repository's partition.
    let rootDirectoryVersionIdsWithHashesAsync (repositoryId: RepositoryId) (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) =
        task {
            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)


            let query =
                Microsoft.Azure.Cosmos
                    .QueryDefinition(
                        "SELECT VALUE c.State[0].Event.created.DirectoryVersionId FROM c WHERE c.PartitionKey = @repositoryId AND c.PartitionKey2 = @grainType AND STRINGEQUALS(c.State[0].Event.created.RelativePath, @root) AND STRINGEQUALS(c.State[0].Event.created.Sha256Hash, @sha256Hash, true) AND STRINGEQUALS(c.State[0].Event.created.Blake3Hash, @blake3Hash, true)"
                    )
                    .WithParameter("@repositoryId", string repositoryId)
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.DirectoryVersion)
                    .WithParameter("@root", string Constants.RootDirectoryPath)
                    .WithParameter("@sha256Hash", string sha256Hash)
                    .WithParameter("@blake3Hash", string blake3Hash)

            use iterator = container.GetItemQueryIterator<JsonElement>(query)

            let ids = ResizeArray<DirectoryVersionId>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()

                for id in page do
                    ids.Add(Guid.Parse(id.GetString()))

            return ids |> Set.ofSeq
        }

    /// Waits for a whole test, including `withFirstSaveAsync`'s cleanup, then writes one line naming the checks it passed.
    /// The line is written only when every assertion held; Validate's console otherwise lists only failed and skipped
    /// tests. Like AspireTestHost's logProgress, it also writes to standard error, which the default console logger shows
    /// for a passing test. Callers pass only fixed text, never names, identifiers or process output.
    let writeReceiptAfter (testCase: string) (checks: string) (testRun: Task<unit>) =
        task {
            do! testRun
            let receipt = $"Grace.Server.Tests progress: #1161 receipt {testCase}: {checks}"
            TestContext.Progress.WriteLine(receipt)
            TestContext.Progress.Flush()
            Console.Error.WriteLine(receipt)
            Console.Error.Flush()
        }

/// Exercises the implicit Save through the public Annotate command.
type AnnotateTimestampServerTests() =
    /// Annotate must select the new Save and preserve each uploaded file's write time in local status.
    [<Test; NonParallelizable>]
    member _.AnnotateImplicitSavePreservesFileWriteTimes() =
        MissingDirectoryVersionRecoveryHelpers.withSavedFilesAsync [ "edited.txt" ] (fun saved ->
            task {
                let repository = string saved.RepositoryId
                let branch = string saved.BranchId
                let! before = BranchServerTestHelpers.getBranchAsync repository branch
                let first = DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks 1_234_567L
                let paths = [ "edited.txt"; "added.txt" ]

                for index, name in List.indexed paths do
                    let path = Path.Combine(saved.RootDirectory, name)
                    File.WriteAllText(path, $"annotate {name}")
                    File.SetLastWriteTimeUtc(path, first.AddMinutes(float index))

                let code, output =
                    BranchServerTestHelpers.runGraceCommandWithCapturedStdout [| "branch"; "annotate"; "--path"; "edited.txt"; "--output"; "Json" |]

                Assert.That(code, Is.Zero, output)
                use document = JsonDocument.Parse(output)
                let selected = document.RootElement.GetProperty("ReturnValue").GetProperty("TargetReferenceId").GetGuid()
                let! after = BranchServerTestHelpers.getBranchAsync repository branch
                Assert.That(selected, Is.Not.EqualTo(Guid.Empty))
                Assert.That(selected, Is.Not.EqualTo(before.LatestSave.ReferenceId))
                Assert.That(selected, Is.EqualTo(after.LatestSave.ReferenceId))
                let! status = Grace.CLI.Services.readGraceStatusFile ()
                Assert.That(status.RootDirectoryId, Is.EqualTo(after.LatestSave.DirectoryId))

                for index, name in List.indexed paths do
                    Assert.That(File.GetLastWriteTimeUtc(Path.Combine(saved.RootDirectory, name)), Is.EqualTo(first.AddMinutes(float index)), name)

                do! WorkingCopyTimestampChecks.verify saved.RootDirectory saved.RepositoryId paths "added.txt" "edited.txt"
            })

/// Exercises Switch against saved versions on a disposable server.
type NestedSwitchServerTests() =
    /// Use two Saves on the child for exact selectors and the parent for the Branch-name round trip.
    [<Test; NonParallelizable>]
    member _.SwitchRestoresNestedFilesAndKeepsSharedFiles() =
        let shared = [ "root.txt"; "kept/shared/file.txt" ]
        let nested = [ "a/one.txt"; "a/b/two.txt"; "a/b/c/three.txt" ]

        MissingDirectoryVersionRecoveryHelpers.withSavedFilesAsync shared (fun saved ->
            task {
                let repository = string saved.RepositoryId
                let! parent = BranchServerTestHelpers.getBranchAsync repository (string saved.BranchId)
                let! parentStatus = Grace.CLI.Services.readGraceStatusFile ()

                /// Run the public command and reload the persisted selection.
                let run args =
                    let code, output = BranchServerTestHelpers.runGraceCommandWithCapturedStdout (Array.append args [| "--output"; "Normal" |])
                    Assert.That(code, Is.Zero, String.concat " " args + Environment.NewLine + output)
                    resetConfiguration ()

                let path (relative: string) = Path.Combine(saved.RootDirectory, relative)
                run [| "branch"; "create"; "--branch-name"; "NestedChild" |]
                let childId = (Current()).BranchId
                Assert.That(childId, Is.Not.EqualTo(saved.BranchId))
                run [| "branch"; "enable-save"; "--enabled"; "true" |]
                File.WriteAllText(path "root.txt", "child root")
                MissingDirectoryVersionRecoveryHelpers.saveThroughCli "shared tree"
                let! smaller = Grace.CLI.Services.readGraceStatusFile ()
                let! before = BranchServerTestHelpers.getBranchAsync repository (string childId)

                for file in nested do
                    Directory.CreateDirectory(Path.GetDirectoryName(path file)) |> ignore
                    File.WriteAllText(path file, file)

                MissingDirectoryVersionRecoveryHelpers.saveThroughCli "nested tree"
                let! larger = Grace.CLI.Services.readGraceStatusFile ()
                let! after = BranchServerTestHelpers.getBranchAsync repository (string childId)

                /// Supply the same clean Watch snapshot as the CLI tests for this saved tree.
                let switch selector value (source: GraceStatus) (expected: GraceStatus) (branchId: BranchId) =
                    task {
                        let config = Current()
                        let ipc = Grace.CLI.Services.IpcFileName()
                        Directory.CreateDirectory(Path.GetDirectoryName(ipc)) |> ignore

                        let snapshot =
                            { Grace.CLI.Services.GraceWatchStatus.Default with
                                UpdatedAt = getCurrentInstant ()
                                RepositoryId = config.RepositoryId
                                RepositoryName = config.RepositoryName
                                BranchId = config.BranchId
                                BranchName = config.BranchName
                                ConfigurationVersionId = config.ConfigurationVersionId
                                RootDirectory = config.RootDirectory
                                RootDirectoryId = source.RootDirectoryId
                                RootDirectorySha256Hash = source.RootDirectorySha256Hash
                                RootDirectoryBlake3Hash = source.RootDirectoryBlake3Hash
                                DirectoryIds = HashSet<DirectoryVersionId>(source.Index.Keys)
                            }

                        File.WriteAllText(ipc, serialize snapshot)

                        use watch =
                            File.Open(
                                Path.Combine(Path.GetDirectoryName(ipc), Constants.WatchLockFileName),
                                FileMode.OpenOrCreate,
                                FileAccess.ReadWrite,
                                FileShare.None
                            )

                        run [| "branch"; "switch"; selector; value |]
                        let! actual = Grace.CLI.Services.readGraceStatusFile ()
                        Assert.That((Current()).BranchId, Is.EqualTo(branchId))
                        Assert.That(actual.RootDirectoryId, Is.EqualTo(expected.RootDirectoryId))
                        Assert.That(actual.Index.Keys, Is.EquivalentTo(expected.Index.Keys))
                        let restored = expected.RootDirectoryId = larger.RootDirectoryId
                        Assert.That(Directory.Exists(path "a"), Is.EqualTo(restored))

                        for file in shared @ (if restored then nested else []) do
                            let contents =
                                if file = "root.txt" && branchId = childId then "child root"
                                elif List.contains file shared then $"first save of {file}"
                                else file

                            Assert.That(File.ReadAllBytes(path file), Is.EqualTo(Encoding.UTF8.GetBytes(contents)), file)

                        TestContext.Progress.WriteLine($"{selector} {value} selected {actual.RootDirectoryId}, {actual.Index.Count} DirectoryVersions")
                    }

                for selector, away, back in
                    [
                        "--sha256-hash", string smaller.RootDirectorySha256Hash, string larger.RootDirectorySha256Hash
                        "--blake3-hash", string smaller.RootDirectoryBlake3Hash, string larger.RootDirectoryBlake3Hash
                        "--reference-id", string before.LatestSave.ReferenceId, string after.LatestSave.ReferenceId
                    ] do
                    do! switch selector away larger smaller childId
                    do! switch selector back smaller larger childId

                do! switch "--to-branch-name" parent.BranchName larger parentStatus saved.BranchId
                do! switch "--to-branch-name" after.BranchName parentStatus larger childId
                do! WorkingCopyTimestampChecks.verify saved.RootDirectory saved.RepositoryId (shared @ nested) "kept/shared/file.txt" "a/b/c/three.txt"
            })

/// Issue 1161: a real CLI save against the hosted server recovers when the server is missing a DirectoryVersion the save
/// reaches, and the branch never gets a Save whose tree is incomplete.
type MissingDirectoryVersionRecoveryServerTests() =

    /// Local status names a DirectoryVersion for the unchanged `a` that the server never had. The live
    /// SaveDirectoryVersions check names it, the CLI reads the survivor `a/b` through `/directory/get`, rebuilds `a` and
    /// the root under fresh ids, keeps `a/b`, and the stored Save reaches the whole replacement tree.
    [<Test; NonParallelizable>]
    member _.SaveRebuildsAnUnchangedDirectoryTheServerDoesNotHave() =
        MissingDirectoryVersionRecoveryHelpers.withFirstSaveAsync (fun saved ->
            task {
                let! firstStatus = Grace.CLI.Services.readGraceStatusFile ()
                let a0 = MissingDirectoryVersionRecoveryHelpers.idInStatus firstStatus "a"
                let g0 = MissingDirectoryVersionRecoveryHelpers.idInStatus firstStatus "a/b"
                let c0 = MissingDirectoryVersionRecoveryHelpers.idInStatus firstStatus "c"
                let d0 = MissingDirectoryVersionRecoveryHelpers.idInStatus firstStatus "d"
                let a1 = Guid.NewGuid()

                let! a1Response = MissingDirectoryVersionRecoveryHelpers.getDirectoryVersionResponseAsync saved.RepositoryId a1
                do! MissingDirectoryVersionRecoveryHelpers.assertTypedMissing [| a1 |] a1Response

                do! MissingDirectoryVersionRecoveryHelpers.renameInLocalStatus [ a0, a1 ]
                let! savesBefore = MissingDirectoryVersionRecoveryHelpers.saveCountAsync saved

                File.WriteAllText(Path.Combine(saved.RootDirectory, "c", "sibling.txt"), "second save of c/sibling.txt")
                MissingDirectoryVersionRecoveryHelpers.saveThroughCli "save after the server lost a"

                let! status, treeIds = MissingDirectoryVersionRecoveryHelpers.assertLatestSaveIsCompleteAsync saved
                let a2 = MissingDirectoryVersionRecoveryHelpers.idInStatus status "a"
                Assert.That([ a0; a1 ], Does.Not.Contain(a2), "The rebuilt `a` gets a fresh id.")
                Assert.That(MissingDirectoryVersionRecoveryHelpers.idInStatus status "a/b", Is.EqualTo(g0), "The surviving `a/b` keeps its id.")
                Assert.That(MissingDirectoryVersionRecoveryHelpers.idInStatus status "c", Is.Not.EqualTo(c0))
                Assert.That(MissingDirectoryVersionRecoveryHelpers.idInStatus status "d", Is.EqualTo(d0), "The unchanged sibling `d` keeps its id.")
                Assert.That(treeIds, Does.Contain(a2))
                Assert.That(treeIds, Does.Contain(g0))
                Assert.That(treeIds, Does.Contain(d0))
                Assert.That(treeIds, Does.Not.Contain(a1))

                let! savesAfter = MissingDirectoryVersionRecoveryHelpers.saveCountAsync saved
                Assert.That(savesAfter, Is.EqualTo(savesBefore + 1), "Recovery creates exactly one Save.")
            })
        |> MissingDirectoryVersionRecoveryHelpers.writeReceiptAfter
            "SaveRebuildsAnUnchangedDirectoryTheServerDoesNotHave"
            "typed missing answer for the unknown parent; CLI save exited 0; rebuilt parent got a fresh id; surviving grandchild and unchanged sibling kept their ids; stored Save reaches the whole replacement tree; exactly one Save created; token restored"

    /// The server holds the unchanged `a`, but its grandchild `a/b` is gone. Every DirectoryVersion the next save sends
    /// passes the child check, so the live Reference handler is what refuses the incomplete tree. The CLI then rebuilds
    /// `a/b`, `a` and the root under fresh ids, and the stored Save reaches the whole replacement tree.
    [<Test; NonParallelizable>]
    member _.SaveRebuildsAMissingGrandchildUnderAnUnchangedParent() =
        MissingDirectoryVersionRecoveryHelpers.withFirstSaveAsync (fun saved ->
            task {
                let repositoryId = string saved.RepositoryId
                let! firstStatus = Grace.CLI.Services.readGraceStatusFile ()
                let a0 = MissingDirectoryVersionRecoveryHelpers.idInStatus firstStatus "a"
                let g0 = MissingDirectoryVersionRecoveryHelpers.idInStatus firstStatus "a/b"
                let d0 = MissingDirectoryVersionRecoveryHelpers.idInStatus firstStatus "d"
                let a1 = Guid.NewGuid()
                let g1 = Guid.NewGuid()

                do! MissingDirectoryVersionRecoveryHelpers.copyDirectoryVersionDocumentAsync saved.RepositoryId a0 [ a0, a1; g0, g1 ]

                // No Reference reaches the synthetic `a`, so `/directory/get` doesn't show it to API callers (#1246); read
                // the stored DirectoryVersion back from storage instead.
                let! storedA1s = MissingDirectoryVersionRecoveryHelpers.storedDirectoryVersionsAsync saved.RepositoryId a1
                Assert.That(storedA1s.Length, Is.EqualTo(1), "Exactly one stored DirectoryVersion carries the copied id.")
                let storedA1 = storedA1s[0]

                Assert.That(storedA1.DirectoryVersionId, Is.EqualTo(a1))
                Assert.That(storedA1.Directories, Is.EqualTo([ g1 ]))

                let! g1Response = MissingDirectoryVersionRecoveryHelpers.getDirectoryVersionResponseAsync saved.RepositoryId g1
                do! MissingDirectoryVersionRecoveryHelpers.assertTypedMissing [| g1 |] g1Response

                // A root over the stored `a` passes the child check; the Reference handler refuses it and names `a/b`.
                let probeRoot = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId Constants.RootDirectoryPath [ storedA1 ]
                do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ probeRoot ]
                let! branch = BranchServerTestHelpers.getBranchAsync repositoryId (string saved.BranchId)

                let! probeResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch probeRoot.DirectoryVersionId probeRoot.Sha256Hash

                do! MissingDirectoryVersionRecoveryHelpers.assertTypedMissing [| g1 |] probeResponse

                let! branchAfterProbe = BranchServerTestHelpers.getBranchAsync repositoryId (string saved.BranchId)
                Assert.That(branchAfterProbe.LatestSave.DirectoryId, Is.EqualTo(firstStatus.RootDirectoryId), "The refused Save leaves the branch alone.")

                do! MissingDirectoryVersionRecoveryHelpers.renameInLocalStatus [ a0, a1; g0, g1 ]

                let! savesBefore = MissingDirectoryVersionRecoveryHelpers.saveCountAsync saved

                File.WriteAllText(Path.Combine(saved.RootDirectory, "c", "sibling.txt"), "second save of c/sibling.txt")
                MissingDirectoryVersionRecoveryHelpers.saveThroughCli "save after the server lost a/b"

                let! status, treeIds = MissingDirectoryVersionRecoveryHelpers.assertLatestSaveIsCompleteAsync saved
                let a2 = MissingDirectoryVersionRecoveryHelpers.idInStatus status "a"
                let g2 = MissingDirectoryVersionRecoveryHelpers.idInStatus status "a/b"
                Assert.That([ a0; a1 ], Does.Not.Contain(a2), "The relinked `a` gets a fresh id.")
                Assert.That([ g0; g1 ], Does.Not.Contain(g2), "The rebuilt `a/b` gets a fresh id.")
                Assert.That(MissingDirectoryVersionRecoveryHelpers.idInStatus status "d", Is.EqualTo(d0), "The unchanged sibling `d` keeps its id.")
                Assert.That(treeIds, Does.Contain(a2))
                Assert.That(treeIds, Does.Contain(g2))
                Assert.That(treeIds, Does.Contain(d0))
                Assert.That(treeIds, Does.Not.Contain(a1))
                Assert.That(treeIds, Does.Not.Contain(g1))

                // The refused attempt stored its root before the Reference handler refused it. The recovered root has the
                // same content under a fresh id, so the two share one hash pair. That is why the tree is read through the
                // Save's Reference rather than by root hashes.
                let! rootsWithSaveHashes =
                    MissingDirectoryVersionRecoveryHelpers.rootDirectoryVersionIdsWithHashesAsync
                        saved.RepositoryId
                        status.RootDirectorySha256Hash
                        status.RootDirectoryBlake3Hash

                Assert.That(rootsWithSaveHashes.Count, Is.EqualTo(2), $"Roots with the saved hash pair: {rootsWithSaveHashes}.")
                Assert.That(rootsWithSaveHashes, Does.Contain(status.RootDirectoryId))

                let refusedRoot = rootsWithSaveHashes |> Set.remove status.RootDirectoryId |> Seq.exactlyOne

                Assert.That(refusedRoot, Is.Not.EqualTo(status.RootDirectoryId))

                Assert.That([ firstStatus.RootDirectoryId; probeRoot.DirectoryVersionId ], Does.Not.Contain(refusedRoot))

                Assert.That(treeIds, Does.Not.Contain(refusedRoot), "The refused attempt's root isn't part of the stored Save.")

                let! savesAfter = MissingDirectoryVersionRecoveryHelpers.saveCountAsync saved
                Assert.That(savesAfter, Is.EqualTo(savesBefore + 1), "Recovery creates exactly one Save.")
            })
        |> MissingDirectoryVersionRecoveryHelpers.writeReceiptAfter
            "SaveRebuildsAMissingGrandchildUnderAnUnchangedParent"
            "Reference handler refused the incomplete tree with a typed missing answer and left the branch alone; CLI save exited 0; rebuilt grandchild and relinked parent got fresh ids; unchanged sibling kept its id; stored Save reaches the replacement tree and not the refused root; exactly one Save created; token restored"
