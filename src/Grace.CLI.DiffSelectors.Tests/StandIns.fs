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

/// Supplies Tags and a distinct current root. The tests reset the request log before each comparison.
module Synthetic =
    let rootId = Guid.NewGuid()
    let rootHash = String.replicate 64 "c"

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
    let previousV1 = tag "v1" 0L
    let mutable jsonOutput = false
    let mutable watchRunning = true
    let recordedRootId = Guid.NewGuid()

    /// Records the SDK operation and its two operands in call order.
    type Request =
        | ById of Guid * Guid
        | BySha of string * string
        | ByBlake3 of string * string

    let requests = ResizeArray<Request>()
    let mutable rejectDiff = false

    /// Returns a recognizable file change or the configured rejection.
    let compareVersions request : Task<GraceResult<DiffDto>> =
        requests.Add request

        if rejectDiff then
            Task.FromResult(Error(GraceError.Create "comparison rejected" "selectors"))
        else
            let diff =
                { DiffDto.Default with
                    HasDifferences = true
                    Differences = List [ FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File "from-diff.txt" ]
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

/// Only Tag reads are expected in these tests.
module Branch =
    /// Select the newest Tags, then return the selected window in creation order.
    let GetTags (p: GetReferencesParameters) : Task<GraceResult<ReferenceDto array>> =
        let tags =
            [| v2; v1; previousV1 |]
            |> Array.truncate p.MaxCount
            |> Array.rev

        Task.FromResult(Ok(GraceReturnValue.Create tags "selectors"))

    /// Refuse reads of other Reference types.
    let private unexpected (_: GetReferencesParameters) : Task<GraceResult<ReferenceDto array>> = failwith "Expected a Tag lookup."

    let GetCommits = unexpected
    let GetCheckpoints = unexpected
    let GetSaves = unexpected
    let GetExternals = unexpected
    let GetRebases = unexpected
    /// Refuse Promotion lookups.
    let Get _ : Task<GraceResult<BranchDto>> = failwith "Unexpected Branch lookup."

/// The synthetic Watch status requires no writes.
module DirectoryVersion =
    /// Fail immediately if a handler tries to save anything.
    let SaveDirectoryVersions _ : Task<GraceResult<unit>> = failwith "Unexpected write."

namespace Grace.Shared.Client

/// Keep rendering independent of configuration and user preferences.
module Configuration =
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
    /// Use synthetic scope for all requests.
    let getNormalizedIdsAndNames _ = { GraceIds.Default with CorrelationId = "selectors" }

    /// Supply the same scope for commands that normally prepare a Save.
    let getDirectoryWriteIds parsed = Task.FromResult(getNormalizedIdsAndNames parsed)

    /// Supply a stable request identifier.
    let getCorrelationId _ = "selectors"

    /// No file reads occur while Watch supplies the current root.
    let collectFileErrors _ =
        { new System.IDisposable with
            member _.Dispose() = ()
        }

    /// Supply the current root only when the synthetic Watch is running.
    let getGraceWatchStatus () =
        Task.FromResult(
            if watchRunning then
                Some {| RootDirectoryId = rootId; RootDirectorySha256Hash = rootHash; DirectoryIds = HashSet [ rootId ] |}
            else
                None
        )

    /// Fail if the handler takes the scan or upload path.
    let private unexpected () = failwith "A clean Watch root must not require file or storage operations."

    /// Supply an in-memory status only when Watch is stopped.
    let readGraceStatusFile () =
        if watchRunning then unexpected ()
        Task.FromResult { GraceStatus.Default with RootDirectoryId = recordedRootId }

    /// Forbid scanning the working tree.
    let scanForDifferences _ : Task<unit> = unexpected ()
    /// Forbid populating the object cache.
    let copyUpdatedFilesToObjectCache _ _ : Task<LocalFileVersion array> = unexpected ()
    /// Forbid rebuilding the Watch snapshot.
    let getNewGraceStatusAndDirectoryVersions _ _ : Task<GraceStatus * List<DirectoryVersion>> = unexpected ()
    /// Forbid file uploads.
    let uploadFilesToObjectStorage _ : Task<GraceResult<unit>> = unexpected ()
    /// Forbid preparing a write.
    let directoryWriteParameters _ _ : SaveDirectoryVersionsParameters = unexpected ()
    /// Forbid reading stored DirectoryVersions.
    let getSavedDirectoryVersionsForRootDirectory _ _ : Task<GraceResult<unit>> = unexpected ()

    /// Forbid applying upload results.
    let applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions _ _ _ : List<DirectoryVersion> = unexpected ()

    /// The clean root already has both selectors.
    let syncGraceStatusRootDirectoryHash _ : GraceStatus = unexpected ()
    /// No Save should need a new root.
    let getRootDirectoryVersion _ : unit = unexpected ()
    /// Forbid creating a Save.
    let createSaveReference _ _ _ : Task<GraceResult<unit>> = unexpected ()
    /// Forbid writing Grace Status.
    let applyGraceStatusIncremental _ _ _ : Task<unit> = unexpected ()

/// Limit the test to valid selectors in Normal or JSON output.
module Common =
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
    /// Select JSON independently of the real CLI configuration.
    let json _ = jsonOutput
    /// Only Normal output uses the human-readable diff.
    let hasOutput _ = not jsonOutput
    /// No verbose parse report is expected.
    let printParseResult _ = failwith "Unexpected verbose output."
    /// These comparisons need no wall clock.
    let ago _ = "now"
    /// Keep progress separate from the captured diff.
    let progressColumns: ProgressColumn array = [| TaskDescriptionColumn() |]

    let progress =
        AnsiConsole
            .Create(AnsiConsoleSettings(Out = AnsiConsoleOutput System.IO.TextWriter.Null))
            .Progress(AutoRefresh = false)

    /// Discard progress in either output mode.
    let progressForOutput _ = progress

    /// Capture diagnostics alongside the rendered diff.
    let logToAnsiConsole _ (message: string) = AnsiConsole.WriteLine message

    /// Record the envelope handed to the JSON renderer without loading the CLI.
    let renderOutput _ (result: GraceResult<'T>) =
        if not jsonOutput then failwith "Unexpected structured output."

        match result with
        | Ok value ->
            AnsiConsole.WriteLine(Grace.Shared.Utilities.serialize value)
            0
        | Error error ->
            AnsiConsole.WriteLine(Grace.Shared.Utilities.serialize error)
            -1

namespace Grace.CLI.Command

open Grace.Types.Common
open System.Threading.Tasks

/// Run guarded Diff comparisons against the synthetic root without opening a working tree.
module internal WorkingDirectoryUpdateCoordination =
    /// The selector tests have exclusive use of their in-memory state.
    module Lease =
        /// Model a successful capture without acquiring a file lease.
        let withCapture (_: CorrelationId) (work: unit -> Task<Result<'T, GraceError>>) = work ()
