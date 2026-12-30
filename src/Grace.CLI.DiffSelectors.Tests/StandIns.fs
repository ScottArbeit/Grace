namespace Grace.SDK

open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.Diff
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Diff
open Grace.Types.Reference
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Supplies References and a distinct current root. The tests reset the request log before each comparison.
module Synthetic =
    let rootId = Guid.NewGuid()
    let rootHash = String.replicate 64 "c"
    let comparisonFiles = List<FileDiff>()

    /// Gives each Tag its own DirectoryVersion and creation time.
    let private tag name seconds =
        { ReferenceDto.Default with
            ReferenceType = Tag
            ReferenceText = name
            CreatedAt = NodaTime.Instant.FromUnixTimeSeconds seconds
            DirectoryId = Guid.NewGuid()
            ReferenceId = Guid.NewGuid()
        }

    let v1 = tag "v1" 1L
    let v2 = tag "v2" 2L
    let previousV1 = tag "V1" 0L
    let fileBranch, fileRepo = Guid.NewGuid(), Guid.NewGuid()
    let fileReads = ResizeArray<Guid>()
    let fileRoutes = ResizeArray<string * string>()
    let downloads = ResizeArray<Guid>()
    let mutable fullTree = false
    let mutable quiet = false
    let mutable diagnostics = false
    let treeReads = ResizeArray<Guid>()
    let versions = Dictionary<Guid, FileVersion>()
    let mutable cachePath = ""
    let fileBytes = Dictionary<Guid, byte array>()

    do
        fileBytes[v1.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes("same\nnew")
        fileBytes[v2.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes("same\nold")

    let currentTag = { (tag "current" (-1L)) with DirectoryId = rootId }
    let mutable jsonOutput = false
    let mutable watchRunning = true
    let recordedRootId = Guid.NewGuid()
    let commitId, checkpointId, promotionId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let mutable statusRoot = recordedRootId
    let mutable latestSave = Some recordedRootId
    let mutable rejectLookup = false
    let mutable rejectCapture = false
    let mutable rejectSave = false
    let mutable rejectRead = false
    let mutable editPending: bool option = None
    let mutable workingTreeAccesses = 0

    /// Detect even a read or a lease that finishes without uploading anything.
    let recordWorkingTreeAccess () = workingTreeAccesses <- workingTreeAccesses + 1

    /// Record lookups, writes and comparison operands in call order.
    type Request =
        | ReadSave
        | UploadFiles
        | UploadDirectories
        | CreateSave of Guid
        | ById of Guid * Guid
        | BySha of string * string
        | ByBlake3 of string * string

    let requests = ResizeArray<Request>()
    let tagRequests = ResizeArray<string * int>()
    let mutable rejectDiff = false
    let mutable rejectCursor = false

    /// Equal roots have no differences. Distinct roots differ by one file.
    let compareVersions request : Task<GraceResult<DiffDto>> =
        requests.Add request

        match request with
        | _ when rejectDiff -> Task.FromResult(Error(GraceError.Create "comparison rejected" "selectors"))
        | ById(left, right) when left = right -> Task.FromResult(Ok(GraceReturnValue.Create DiffDto.Default "selectors"))
        | BySha(left, right) when left = right -> Task.FromResult(Ok(GraceReturnValue.Create DiffDto.Default "selectors"))
        | _ ->
            let diff =
                { DiffDto.Default with
                    HasDifferences = true
                    FileDiffs = comparisonFiles
                    Differences =
                        let change = FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File

                        if comparisonFiles.Count = 0 then
                            List [ change "from-diff.txt" ]
                        else
                            comparisonFiles.ConvertAll(fun file -> change file.RelativePath)
                }

            Task.FromResult(Ok(GraceReturnValue.Create diff "selectors"))

open Synthetic

/// Receives the request objects constructed by the linked handlers.
module Diff =
    /// Records a comparison of DirectoryVersions.
    let GetDiff (p: GetDiffParameters) = compareVersions (ById(p.DirectoryVersionId1, p.DirectoryVersionId2))

    /// Records a SHA-256 comparison.
    let GetDiffBySha256Hash (p: GetDiffBySha256HashParameters) = compareVersions (BySha(p.Sha256Hash1, p.Sha256Hash2))

    /// Records a BLAKE3 comparison.
    let GetDiffByBlake3Hash (p: GetDiffByBlake3HashParameters) = compareVersions (ByBlake3(p.Blake3Hash1, p.Blake3Hash2))

/// Return the current Reference at the instant of each lookup.
module Branch =
    /// Record exact selectors and simulate withdrawal during the final read.
    let GetConnect (p: GetReferenceMaterializationBoundaryParameters) : Task<GraceResult<ConnectReadDto>> =
        task {
            let id = Guid.Parse p.ReferenceId
            fileReads.Add id
            fileRoutes.Add((p.BranchId, p.BranchName))
            use stream = new System.IO.MemoryStream(fileBytes[id])
            let! sha, blake, size = Grace.Shared.Services.computeHashesAndSizeForFile stream
            let file = FileVersion(RelativePath = "a.txt", Size = size, Sha256Hash = sha, Blake3Hash = blake)
            versions[id] <- file

            let boundary =
                { ReferenceMaterializationBoundaryDto.Default with RepositoryId = fileRepo; BranchId = fileBranch; EventCursor = "test"; DirectoryId = id }

            let read: ConnectReadDto =
                {
                    BranchName = "main"
                    Boundary = boundary
                    ReferenceId = id
                    Filtered = not fullTree
                    RelativeDirectories = [||]
                    Files = if fullTree then [||] else [| file |]
                }

            if rejectCursor || (rejectDiff && fileReads.Count > 2) then
                return Error(GraceError.Create "Access withdrawn" "selectors")
            else
                return Ok(GraceReturnValue.Create read "selectors")
        }

    /// Require the resolved Branch and the exact Reference on every request.
    let GetReference (p: GetReferenceParameters) : Task<GraceResult<ReferenceDto>> =
        let reference =
            { v1 with
                DirectoryId = Guid.Parse p.ReferenceId
                ReferenceId = Guid.Parse p.ReferenceId
                RepositoryId = Guid.Parse p.RepositoryId
                BranchId = Guid.Parse p.BranchId
            }

        Task.FromResult(Ok(GraceReturnValue.Create reference "selectors"))

    /// Record the selector and apply the name before limiting the newest Tags.
    let GetTags (p: GetReferencesParameters) : Task<GraceResult<ReferenceDto array>> =
        tagRequests.Add((p.TagName, p.MaxCount))

        let tags =
            [| v2; v1; previousV1; currentTag |]
            |> Array.filter (fun tag ->
                isNull p.TagName
                || String.Equals(tag.ReferenceText, p.TagName, StringComparison.OrdinalIgnoreCase))
            |> Array.truncate p.MaxCount
            |> Array.rev

        Task.FromResult(Ok(GraceReturnValue.Create tags "selectors"))

    /// A successful Save changes the next GetSaves reply.
    let GetSaves (_: GetReferencesParameters) : Task<GraceResult<ReferenceDto array>> =
        requests.Add ReadSave

        if rejectLookup then
            Task.FromResult(Error(GraceError.Create "Save lookup rejected" "selectors"))
        else
            latestSave
            |> Option.map (fun id -> { ReferenceDto.Default with ReferenceType = Save; DirectoryId = id })
            |> Option.toArray
            |> fun saves -> Task.FromResult(Ok(GraceReturnValue.Create saves "selectors"))

    /// Other References keep their original roots when the command creates a Save.
    let private fixedReference kind id : Task<GraceResult<ReferenceDto array>> =
        let reference = { ReferenceDto.Default with ReferenceType = kind; DirectoryId = id }
        Task.FromResult(Ok(GraceReturnValue.Create [| reference |] "selectors"))

    /// Return the latest Commit.
    let GetCommits (_: GetReferencesParameters) = fixedReference Commit commitId
    /// Return the latest Checkpoint.
    let GetCheckpoints (_: GetReferencesParameters) = fixedReference Checkpoint checkpointId

    /// Refuse unused Reference types.
    let private unexpected (_: GetReferencesParameters) : Task<GraceResult<ReferenceDto array>> = failwith "Unexpected Reference lookup."

    let GetExternals = unexpected
    let GetRebases = unexpected

    /// Promotion comparisons use the Branch's BasedOn Reference.
    let Get _ : Task<GraceResult<BranchDto>> =
        let promotion = { ReferenceDto.Default with ReferenceType = Promotion; DirectoryId = promotionId }
        Task.FromResult(Ok(GraceReturnValue.Create { BranchDto.Default with BasedOn = promotion } "selectors"))

/// Record synthetic DirectoryVersion uploads.
module DirectoryVersion =
    /// Supply the single root identified by the exact request.
    let GetDirectoryVersionsRecursive
        (p: Grace.Shared.Parameters.DirectoryVersion.GetParameters)
        : Task<GraceResult<seq<Grace.Types.DirectoryVersion.DirectoryVersionDto>>>
        =
        let id = Guid.Parse p.DirectoryVersionId
        treeReads.Add id
        let root = Grace.Types.Common.DirectoryVersion(DirectoryVersionId = id, RepositoryId = fileRepo)
        root.Files.Add versions[id]
        let node = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }
        Task.FromResult(Ok(GraceReturnValue.Create (Seq.singleton node) "selectors"))

    /// Accept the rebuilt root in memory.
    let SaveDirectoryVersions _ : Task<GraceResult<unit>> =
        requests.Add UploadDirectories
        Task.FromResult(Ok(GraceReturnValue.Create () "selectors"))

namespace Grace.Shared.Client

/// Keep rendering independent of configuration and user preferences.
module Configuration =
    /// Provide only the synthetic repository scope.
    let private owner, organization = System.Guid.NewGuid(), System.Guid.NewGuid()

    let Current () =
        {|
            OwnerId = owner
            OrganizationId = organization
            RepositoryId = Grace.SDK.Synthetic.fileRepo
            RepositoryName = "test"
            BranchId = Grace.SDK.Synthetic.fileBranch
        |}

    /// Use valid Spectre styles even with colour disabled.
    module Colors =
        let Added, Changed, Deleted, Highlighted = "green", "yellow", "red", "blue"
        let Important, Deemphasized, Verbose = "white", "grey", "grey"
        let Error = "red"

namespace Grace.CLI

open Grace.SDK.Synthetic
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Types.Common
open Spectre.Console
open System.Collections.Generic
open System.CommandLine
open System.Threading.Tasks

/// Provide a clean root without reading a working tree, Watch, or configuration.
module Services =
    /// Both versions deliberately use the same synthetic path to exercise hash rejection.
    let getLocalObjectCachePathForFileVersion _ = cachePath

    /// Use synthetic scope for all requests.
    let getNormalizedIdsAndNames _ = { GraceIds.Default with CorrelationId = "selectors" }

    /// Supply the same scope for commands that normally prepare a Save.
    let getDirectoryWriteIds parsed =
        recordWorkingTreeAccess ()
        Task.FromResult(getNormalizedIdsAndNames parsed)

    /// Supply a stable request identifier.
    let getCorrelationId _ = "selectors"

    let mutable private fileErrors: System.Collections.Concurrent.ConcurrentQueue<string> option = None

    /// Route synthetic read errors to the current comparison until it finishes.
    let collectFileErrors errors =
        let previous = fileErrors
        fileErrors <- Some errors

        { new System.IDisposable with
            member _.Dispose() = fileErrors <- previous
        }

    /// Supply the current root only when the synthetic Watch is running.
    let getGraceWatchStatus () =
        recordWorkingTreeAccess ()

        Task.FromResult(
            if watchRunning then
                Some {| RootDirectoryId = rootId; RootDirectorySha256Hash = rootHash; DirectoryIds = HashSet [ rootId ] |}
            else
                None
        )

    /// Fail if a selector unexpectedly needs working files.
    let private unexpected () = failwith "This selector must not access the working tree."

    /// Supply an in-memory status only when Watch is stopped.
    let readGraceStatusFile () =
        recordWorkingTreeAccess ()

        if watchRunning then
            unexpected ()

        Task.FromResult { GraceStatus.Default with RootDirectoryId = statusRoot }

    /// Report one pending edit until Grace Status records the new root.
    let scanForDifferences _ =
        if watchRunning then
            unexpected ()

        if rejectRead then
            fileErrors |> Option.iter (fun errors -> errors.Enqueue "Unreadable edit")

        Task.FromResult(Option.defaultWith unexpected editPending)

    /// Supply a changed file without using an object cache.
    let copyUpdatedFilesToObjectCache _ _ changed =
        Task.FromResult
            [|
                if changed then
                    LocalFileVersion.CreateWithHashes "from-diff.txt" rootHash rootHash false 1L NodaTime.Instant.MinValue false System.DateTime.MinValue
            |]

    /// Rebuild only the root containing the edit.
    let getNewGraceStatusAndDirectoryVersions status changed =
        if changed then
            Task.FromResult({ status with RootDirectoryId = rootId }, List [ DirectoryVersion(DirectoryVersionId = rootId) ])
        else
            Task.FromResult(status, List<DirectoryVersion>())

    /// Record only uploads with a payload.
    let uploadFilesToObjectStorage (parameters: Grace.Shared.Parameters.Storage.GetUploadMetadataForFilesParameters) : Task<GraceResult<unit>> =
        if parameters.FileVersions.Length > 0 then
            requests.Add UploadFiles

        Task.FromResult(Ok(GraceReturnValue.Create () "selectors"))

    /// Prepare the in-memory batch.
    let directoryWriteParameters _ _ = SaveDirectoryVersionsParameters()
    /// The stand-in needs no previously uploaded files.
    let getSavedDirectoryVersionsForSave _ _ _ _ : Task<GraceResult<unit>> = Task.FromResult(Ok(GraceReturnValue.Create () "selectors"))
    /// The selector stand-in stores only root identities.
    let retainSavedReferences _ _ = ()
    /// Preserve the rebuilt root.
    let applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions _ _ versions = versions
    /// The test compares roots by ID.
    let syncGraceStatusRootDirectoryHash status = status
    /// Pass the actual selected root to the Save.
    let getRootDirectoryVersion (status: GraceStatus) = status.RootDirectoryId

    /// Make a successful Save immediately visible to the next lookup.
    let createSaveReference id _ _ : Task<GraceResult<unit>> =
        requests.Add(CreateSave id)

        if rejectSave then
            Task.FromResult(Error(GraceError.Create "Save refused" "selectors"))
        else
            latestSave <- Some id
            Task.FromResult(Ok(GraceReturnValue.Create () "selectors"))

    /// A second scan now sees the same working files and recorded root.
    let applyGraceStatusIncremental (status: GraceStatus) _ _ =
        statusRoot <- status.RootDirectoryId
        editPending <- Some false
        Task.FromResult()

/// Supply the global options used by the linked Diff handlers without loading the CLI.
module Common =
    let private output = new Option<string>("--output", Recursive = true)
    let private select = new Option<string>("--select", Recursive = true)

    /// Register the two options normally inherited from the root command.
    let addOutputOptions (command: Command) =
        command.Options.Add output
        command.Options.Add select
        command

    /// Register each option on its subcommand.
    let addOption (option: Option) (command: Command) =
        command.Options.Add option
        command

    /// All inputs are already valid lower-case hashes.
    module HashOptions =
        /// The linked option declarations distinguish the two algorithms.
        type Algorithm =
            | Sha256Compatibility
            | Blake3

        /// Keep the option for binding. Validation belongs to the CLI parser tests.
        let addVersionHashValidator _ _ option = option

    /// Scope validation is outside these tests.
    module Validations =
        /// Supply valid input to the handler.
        let CommonValidations parsed : Result<ParseResult, GraceError> = Ok parsed

    /// Omit verbose diagnostics.
    let verbose _ = false
    /// Detect a projection independently of the explicit output mode.
    let hasSelect (parsed: ParseResult) = not (isNull (parsed.GetResult select))
    /// A projection requests JSON independently of the explicit output mode.
    let json (parsed: ParseResult) = jsonOutput || hasSelect parsed
    /// Minimal prints the comparison without progress.
    let minimal (parsed: ParseResult) = parsed.GetValue(output) = "Minimal"
    /// Silent reports only the exit code.
    let silent (parsed: ParseResult) = quiet || parsed.GetValue(output) = "Silent"
    /// Only Normal uses the visible progress display in these tests.
    let hasOutput parsed = not (jsonOutput || minimal parsed || silent parsed)
    /// No verbose parse report is expected.
    let printParseResult _ = failwith "Unexpected verbose output."
    /// These comparisons need no wall clock.
    let ago _ = "now"
    /// Keep progress separate from the captured diff.
    let progressColumns: ProgressColumn array = [| TaskDescriptionColumn() |]

    let progress = AnsiConsole.Create(AnsiConsoleSettings(Out = AnsiConsoleOutput System.IO.TextWriter.Null)).Progress(AutoRefresh = false)

    /// Discard progress in either output mode.
    let progressForOutput _ = progress

    /// Capture diagnostics alongside the rendered diff.
    let logToAnsiConsole _ (message: string) = AnsiConsole.WriteLine message

    /// Record the envelope handed to the JSON renderer without loading the CLI.
    let renderOutput (parsed: ParseResult) (result: GraceResult<'T>) =
        match result with
        | Ok value when diagnostics ->
            AnsiConsole.WriteLine(Grace.Shared.Utilities.serialize value.Properties)
            0
        | Ok _ when parsed.CommandResult.Command.Name = "file" && not (json parsed) -> 0
        | Ok value ->
            if not (json parsed) then
                failwith "Unexpected structured output."

            System.Console.Out.WriteLine(Grace.Shared.Utilities.serialize value)
            0
        | Error error when not (json parsed) ->
            AnsiConsole.WriteLine error.Error
            -1
        | Error error ->
            AnsiConsole.WriteLine(Grace.Shared.Utilities.serialize error)
            -1

namespace Grace.CLI.Command

open Grace.Types.Common
open System.Threading.Tasks

/// These tests supply only valid paths. Production path validation is covered separately.
module internal WorkingDirectoryUpdateContracts =
    type PreparedManifestEntry =
        | Directory of string
        | File of string * string * string

    module PreparedManifest =
        /// Accept the synthetic manifest.
        let create (_: PreparedManifestEntry list) : Result<unit, string> = Ok()

/// Supply synthetic bytes to the real verification and comparison code.
module internal Connect =
    /// Require exactly the selected synthetic root.
    let createTargetStatus
        _
        (boundary: Grace.Types.Reference.ReferenceMaterializationBoundaryDto)
        (nodes: Grace.Types.DirectoryVersion.DirectoryVersionDto array)
        =
        if
            nodes.Length = 1
            && nodes[0].DirectoryVersion.DirectoryVersionId = boundary.DirectoryId
        then
            Ok()
        else
            Error "Wrong root"

    /// Record the immutable ID used to recover a missing or corrupt cache entry.
    let downloadSelectedFile _ id _ _ _ (output: System.IO.Stream) (ct: System.Threading.CancellationToken) =
        Grace.SDK.Synthetic.downloads.Add id
        let bytes = Grace.SDK.Synthetic.fileBytes[id]
        output.WriteAsync(bytes, 0, bytes.Length, ct)

/// Run guarded Diff comparisons against the synthetic root without opening a working tree.
module internal WorkingDirectoryUpdateCoordination =
    /// The selector tests have exclusive use of their in-memory state.
    module Lease =
        /// A refused lease never invokes the working copy comparison.
        let withCapture (_: CorrelationId) (work: unit -> Task<Result<'T, GraceError>>) =
            Grace.SDK.Synthetic.recordWorkingTreeAccess ()

            if Grace.SDK.Synthetic.rejectCapture then
                Task.FromResult(Error(GraceError.Create "capture refused" "selectors"))
            else
                work ()
