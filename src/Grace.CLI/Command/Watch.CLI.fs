namespace Grace.CLI.Command

open Grace.CLI.Common
open Grace.CLI.Services
open Grace.SDK
open Grace.SDK.Common
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Services
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Http.Connections
open Microsoft.AspNetCore.SignalR
open Microsoft.AspNetCore.SignalR.Client
open NodaTime
open Spectre.Console
open System
open System.Buffers
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.ComponentModel
open System.Diagnostics
open System.Globalization
open System.IO
open System.IO.Compression
open System.IO.Enumeration
open System.Linq
open System.Net
open System.Net.Http
open System.Reactive.Linq
open System.Security.Cryptography
open System.Text.Json
open System.Threading.Tasks
open System.Threading
open System.Collections.Concurrent
open Spectre.Console
open System.Text
open Grace.Shared.Parameters.Storage
open Grace.CLI.Text
open Grace.Types.Automation
open Microsoft.Extensions.DependencyInjection

/// Groups the watch command parser, handlers, and output helpers.
module Watch =
    /// Use the current working tree scope when the parent Promotion arrives, including after a Branch switch.
    let internal automaticRebaseIds (config: GraceConfiguration) correlationId : GraceIds =
        {
            OwnerId = config.OwnerId
            OwnerIdString = string config.OwnerId
            OwnerName = config.OwnerName
            OrganizationId = config.OrganizationId
            OrganizationIdString = string config.OrganizationId
            OrganizationName = config.OrganizationName
            RepositoryId = config.RepositoryId
            RepositoryIdString = string config.RepositoryId
            RepositoryName = config.RepositoryName
            BranchId = config.BranchId
            BranchIdString = string config.BranchId
            BranchName = config.BranchName
            HasOwner = true
            HasOrganization = true
            HasRepository = true
            HasBranch = true
            CorrelationId = correlationId
        }

    exception private WatchCommandExit of int

    let private watchProcessId = Guid.NewGuid()
    let mutable private graceWatchRuntimeModeValue = int GraceWatchRuntimeMode.HealthyIncremental

    /// Reads the process-local Grace Watch runtime mode used to gate scans and filesystem observations.
    let private currentGraceWatchRuntimeMode () = enum<GraceWatchRuntimeMode>(Volatile.Read(&graceWatchRuntimeModeValue))

    /// Updates the process-local Grace Watch runtime mode used by event handlers and status application.
    let private setGraceWatchRuntimeMode mode = Interlocked.Exchange(&graceWatchRuntimeModeValue, int mode) |> ignore

    /// Sets Grace Watch runtime mode for tests that exercise state-gated observation behavior.
    let internal setGraceWatchRuntimeModeForWatchTests mode = setGraceWatchRuntimeMode mode

    /// Reads Grace Watch runtime mode for tests that exercise confidence-loss transitions.
    let internal currentGraceWatchRuntimeModeForWatchTests () = currentGraceWatchRuntimeMode ()

    /// Identifies one process-local save attempt without exposing its mutable ledger entry.
    [<Struct>]
    type internal LocalCurrentBranchReferenceEchoIntentHandle = private LocalCurrentBranchReferenceEchoIntentHandle of Guid

    /// Carries the exact locally emitted root identity that a returned Reference may later complete.
    type private LocalCurrentBranchReferenceEchoIntentIdentity =
        {
            RepositoryId: RepositoryId
            BranchId: BranchId
            DirectoryId: DirectoryVersionId
            Sha256Hash: Sha256Hash
            Blake3Hash: Blake3Hash
            CorrelationId: CorrelationId
        }

    /// Holds one bounded local intent while notification-before-response ordering settles.
    type private LocalCurrentBranchReferenceEchoEntry =
        {
            Token: Guid
            Identity: LocalCurrentBranchReferenceEchoIntentIdentity
            ExpiresAtUtc: DateTime
            Completion: TaskCompletionSource<ReferenceId option>
            mutable ReferenceId: ReferenceId option
        }

    /// Tracks exact current-process save References long enough to silence every matching SignalR or lifecycle delivery.
    type internal LocalCurrentBranchReferenceEchoLedger(capacity: int, lifetime: TimeSpan, utcNow: unit -> DateTime) =
        let ledgerLock = obj ()
        let entries = Dictionary<Guid, LocalCurrentBranchReferenceEchoEntry>()
        let insertionOrder = LinkedList<Guid>()

        do
            if capacity <= 0 then
                invalidArg (nameof capacity) "The local self-reference ledger capacity must be positive."

            if lifetime <= TimeSpan.Zero then
                invalidArg (nameof lifetime) "The local self-reference ledger lifetime must be positive."

        /// Removes one entry and releases any early notification to ordinary coordinator handling.
        let removeEntry token =
            match entries.TryGetValue(token) with
            | true, entry ->
                entries.Remove(token) |> ignore
                insertionOrder.Remove(token) |> ignore

                entry.Completion.TrySetResult(None) |> ignore
            | _ -> ()

        /// Removes expired intents in insertion order before any admission decision uses them.
        let pruneExpired nowUtc =
            let mutable pruning = true

            while pruning && not (isNull insertionOrder.First) do
                let token = insertionOrder.First.Value

                match entries.TryGetValue(token) with
                | true, entry when entry.ExpiresAtUtc <= nowUtc -> removeEntry token
                | true, _ -> pruning <- false
                | _ -> insertionOrder.RemoveFirst()

        /// Reports whether a notification exactly matches the save identity known before the server assigns its response.
        let intentMatchesPayload identity (payload: CurrentBranchReferenceNotification) =
            identity.RepositoryId = payload.RepositoryId
            && identity.BranchId = payload.BranchId
            && identity.DirectoryId = payload.DirectoryId
            && identity.Sha256Hash = payload.Sha256Hash
            && identity.Blake3Hash = payload.Blake3Hash
            && String.Equals(identity.CorrelationId, payload.CorrelationId, StringComparison.Ordinal)

        /// Reports whether cursor replay names the exact completed local Reference and root.
        let completedReferenceMatchesPayload (entry: LocalCurrentBranchReferenceEchoEntry) (payload: CurrentBranchReferenceNotification) =
            entry.ReferenceId = Some payload.ReferenceId
            && entry.Identity.RepositoryId = payload.RepositoryId
            && entry.Identity.BranchId = payload.BranchId
            && entry.Identity.DirectoryId = payload.DirectoryId
            && entry.Identity.Sha256Hash = payload.Sha256Hash
            && entry.Identity.Blake3Hash = payload.Blake3Hash

        /// Records an exact local save intent before its server publication can race the response.
        member _.Begin(repositoryId, branchId, directoryId, sha256Hash, blake3Hash, correlationId) =
            lock ledgerLock (fun () ->
                pruneExpired (utcNow ())

                while entries.Count >= capacity && not (isNull insertionOrder.First) do
                    removeEntry insertionOrder.First.Value

                let token = Guid.NewGuid()

                let entry =
                    {
                        Token = token
                        Identity =
                            {
                                RepositoryId = repositoryId
                                BranchId = branchId
                                DirectoryId = directoryId
                                Sha256Hash = sha256Hash
                                Blake3Hash = blake3Hash
                                CorrelationId = correlationId
                            }
                        ExpiresAtUtc = (utcNow ()).Add(lifetime)
                        Completion = TaskCompletionSource<ReferenceId option>(TaskCreationOptions.RunContinuationsAsynchronously)
                        ReferenceId = None
                    }

                entries.Add(token, entry)
                insertionOrder.AddLast(token) |> ignore
                LocalCurrentBranchReferenceEchoIntentHandle token)

        /// Promotes a local intent only after the save response and local status application both succeed.
        member _.Complete(LocalCurrentBranchReferenceEchoIntentHandle token, referenceId) =
            lock ledgerLock (fun () ->
                pruneExpired (utcNow ())

                match entries.TryGetValue(token) with
                | true, entry when referenceId <> ReferenceId.Empty ->
                    entry.ReferenceId <- Some referenceId

                    entry.Completion.TrySetResult(Some referenceId) |> ignore
                | true, _ -> removeEntry token
                | _ -> ())

        /// Removes a failed or uncertain save intent so its later notification follows ordinary coordinator behavior.
        member _.Fail(LocalCurrentBranchReferenceEchoIntentHandle token) = lock ledgerLock (fun () -> removeEntry token)

        /// Recognizes an exact completed local Reference replay event without retiring retained echo evidence.
        member _.TryConsume(payload: CurrentBranchReferenceNotification) =
            task {
                let pendingCompletion =
                    lock ledgerLock (fun () ->
                        pruneExpired (utcNow ())

                        entries.Values
                        |> Seq.tryFind (fun entry -> intentMatchesPayload entry.Identity payload)
                        |> Option.map (fun entry -> entry.Token, entry.ExpiresAtUtc, entry.Completion.Task))

                match pendingCompletion with
                | None -> return false
                | Some(token, expiresAtUtc, completionTask) ->
                    let remainingLifetime = expiresAtUtc - utcNow ()

                    let! completedBeforeExpiry =
                        task {
                            if remainingLifetime <= TimeSpan.Zero then
                                return false
                            else
                                let! completedTask = Task.WhenAny(completionTask :> Task, Task.Delay(remainingLifetime))
                                return Object.ReferenceEquals(completedTask, completionTask)
                        }

                    if not completedBeforeExpiry then
                        lock ledgerLock (fun () -> removeEntry token)
                        return false
                    else
                        let! completedReferenceId = completionTask

                        return
                            lock ledgerLock (fun () ->
                                pruneExpired (utcNow ())

                                match completedReferenceId, entries.TryGetValue(token) with
                                | Some referenceId, (true, entry) when
                                    referenceId = payload.ReferenceId
                                    && completedReferenceMatchesPayload entry payload
                                    ->
                                    true
                                | _ -> false)
            }

        /// A reply can have been captured before this copy finished a later Save. Use local publication
        /// order only to defer that reply, never to infer a server cursor or acknowledge a missing event.
        member _.HasLaterLocalRoot(payload: CurrentBranchReferenceNotification, status: GraceStatus) =
            lock ledgerLock (fun () ->
                pruneExpired (utcNow ())
                let mutable after = false

                insertionOrder
                |> Seq.exists (fun token ->
                    let entry = entries[token]

                    if after then
                        entry.ReferenceId.IsSome
                        && entry.Identity.RepositoryId = payload.RepositoryId
                        && entry.Identity.BranchId = payload.BranchId
                        && entry.Identity.DirectoryId = status.RootDirectoryId
                        && entry.Identity.Sha256Hash = status.RootDirectorySha256Hash
                        && entry.Identity.Blake3Hash = status.RootDirectoryBlake3Hash
                    else
                        after <- completedReferenceMatchesPayload entry payload
                        false))

        /// Discards all process-local evidence and releases notifications waiting on incomplete saves.
        member _.Clear() =
            lock ledgerLock (fun () ->
                let tokens = insertionOrder |> Seq.toArray

                for token in tokens do
                    removeEntry token)

        /// Reports retained entries after pruning for deterministic capacity and expiry tests.
        member _.Count =
            lock ledgerLock (fun () ->
                pruneExpired (utcNow ())
                entries.Count)

    let private localCurrentBranchReferenceEchoLedger = LocalCurrentBranchReferenceEchoLedger(64, TimeSpan.FromMinutes(2.0), (fun () -> DateTime.UtcNow))

    /// Begins a production local save intent using the repository identity and complete root version being published.
    let private beginLocalCurrentBranchReferenceIntent (rootDirectoryVersion: LocalDirectoryVersion) correlationId =
        let current = Current()

        localCurrentBranchReferenceEchoLedger.Begin(
            current.RepositoryId,
            current.BranchId,
            rootDirectoryVersion.DirectoryVersionId,
            rootDirectoryVersion.Sha256Hash,
            rootDirectoryVersion.Blake3Hash,
            correlationId
        )

    /// Records the identity carried by a test notification before simulating save completion.
    let internal recordLocalCurrentBranchReferenceIntentForWatchTests (payload: CurrentBranchReferenceNotification) =
        localCurrentBranchReferenceEchoLedger.Begin(
            payload.RepositoryId,
            payload.BranchId,
            payload.DirectoryId,
            payload.Sha256Hash,
            payload.Blake3Hash,
            payload.CorrelationId
        )

    /// Promotes a focused-test intent with the server-created Reference identity.
    let internal completeLocalCurrentBranchReferenceIntentForWatchTests intent referenceId = localCurrentBranchReferenceEchoLedger.Complete(intent, referenceId)

    /// Clears process-local self-reference evidence between focused Watch test lifetimes.
    let internal resetLocalCurrentBranchReferenceEchoLedgerForWatchTests () = localCurrentBranchReferenceEchoLedger.Clear()

    /// Provides the fallback path comparison until the repository volume can be probed.
    let private defaultWatchPathComparison () =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let mutable private watchPathComparison = defaultWatchPathComparison ()
    let mutable private watchPathComparisonOverride: StringComparison option = None
    let mutable private watchPathComparisonConfiguredRoot: string option = None

    /// Converts a Watch filesystem comparison policy into the matching collection comparer.
    let private stringComparerForWatchPathComparison pathComparison =
        match pathComparison with
        | StringComparison.OrdinalIgnoreCase -> StringComparer.OrdinalIgnoreCase
        | _ -> StringComparer.Ordinal

    /// Holds the copied ignore inputs that govern every Watch eligibility decision for one Watch lifetime.
    type private WatchIgnoreSnapshot =
        {
            RootDirectory: string
            GraceDirectory: string
            GraceStatusFile: string
            FileEntries: string array
            DirectoryEntries: string array
            Libraries: string array
        }

    let mutable private activeWatchIgnoreSnapshot: WatchIgnoreSnapshot option = None

    /// Coalesces advisory Library callbacks until the existing timer can classify their terminal echoes.
    let private libraryObservedPaths = ConcurrentDictionary<string, unit>(StringComparer.OrdinalIgnoreCase)

    /// Reads queued Library callbacks without draining them during handler tests.
    let internal libraryObservedPathsForWatchTests () = libraryObservedPaths.Keys |> Seq.toArray

    /// Requeues locked paths for the next attempt. Other failures keep the whole batch for the existing retry.
    let internal classifyLibraryObservations configuration (pending: ConcurrentDictionary<string, unit>) cancellationToken =
        task {
            let observations = pending.Keys |> Seq.toArray

            /// Coalesce retries with any new observation of the same path.
            let retry path = pending[path] <- ()

            observations |> Array.iter (fun path -> pending.TryRemove(path) |> ignore)

            try
                do! LibrarySynchronization.classifyWatchObservations retry configuration observations cancellationToken
            with ex ->
                observations |> Array.iter retry
                return raise ex
        }

    /// Coalesces content-free Library hints without accepting their advertised cursor as local progress.
    let mutable private libraryWakePending = 0

    /// Coalesce Library notifications, reconnects and filesystem watcher errors until the next tick.
    let private requestLibraryWake () = Interlocked.Exchange(&libraryWakePending, 1) |> ignore

    /// Accepts only the named advisory event for this repository; ordering still comes from an authenticated pull.
    let internal recordLibraryWake repositoryId (payload: Grace.Types.Library.LibraryContentAvailable) =
        if
            payload.EventName = "LibraryContentAvailable.v1"
            && payload.RepositoryId = repositoryId
        then
            requestLibraryWake ()

    /// Consumes coalesced hints once at the existing Watch timer boundary.
    let internal takeLibraryWake () = Interlocked.Exchange(&libraryWakePending, 0) = 1

    /// Reads a complete ignore snapshot without accepting an unreadable configured `.graceignore` as an empty set.
    let private tryReadWatchIgnoreSnapshot () =
        match tryInspectCurrentDirectoryConfiguration () with
        | Error configurationError -> Error $"Grace Watch could not inspect the repository configuration: {configurationError}"
        | Ok inspection ->
            match inspection.Ignore.ErrorMessage with
            | Some ignoreError -> Error $"Grace Watch could not read {inspection.Ignore.Path}: {ignoreError}"
            | None ->
                Ok
                    {
                        RootDirectory = Path.GetFullPath(inspection.Configuration.RootDirectory)
                        GraceDirectory = Path.GetFullPath(inspection.Configuration.GraceDirectory)
                        GraceStatusFile = Path.GetFullPath(inspection.Configuration.GraceStatusFile)
                        FileEntries = Array.copy inspection.Configuration.GraceFileIgnoreEntries
                        DirectoryEntries = Array.copy inspection.Configuration.GraceDirectoryIgnoreEntries
                        Libraries = currentLibraries ()
                    }

    /// Replaces Watch's ignore snapshot only after the repository configuration and `.graceignore` read together successfully.
    let private tryActivateWatchIgnoreSnapshot () =
        match tryReadWatchIgnoreSnapshot () with
        | Ok snapshot ->
            activeWatchIgnoreSnapshot <- Some snapshot
            Ok()
        | Error error ->
            setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing
            Error error

    /// Gets the active ignore snapshot, loading it once for focused Watch tests that invoke callbacks without foreground startup.
    let private currentWatchIgnoreSnapshot () =
        match activeWatchIgnoreSnapshot with
        | Some snapshot -> snapshot
        | None ->
            match tryActivateWatchIgnoreSnapshot () with
            | Ok() ->
                match activeWatchIgnoreSnapshot with
                | Some snapshot -> snapshot
                | None -> invalidOp "Grace Watch did not retain the ignore snapshot it just loaded."
            | Error error -> invalidOp error

    /// Clears the active snapshot between deterministic Watch tests without changing production Watch lifecycle behavior.
    let internal resetWatchIgnoreSnapshotForWatchTests () =
        activeWatchIgnoreSnapshot <- None
        libraryObservedPaths.Clear()
        takeLibraryWake () |> ignore

    /// Loads the current repository snapshot for focused Watch tests that prove restart and invalid-file behavior.
    let internal tryActivateWatchIgnoreSnapshotForWatchTests () = tryActivateWatchIgnoreSnapshot ()



    /// Reads the Library catalog Watch needs before it starts; without it Grace can't tell which paths a Library owns.
    let private readStartupLibraryCatalog configuration correlationId =
        task {
            try
                return! LibrarySynchronization.catalog configuration correlationId
            with ex ->
                return
                    raise (
                        InvalidOperationException(
                            $"Grace Watch can't start: it couldn't read this repository's Library catalog, which it needs to keep Library files out of version control. {ex.Message}",
                            ex
                        )
                    )
        }

    /// Checks a directory and its descendants using the repository's path comparison.
    let private isPathWithinDirectoryForWatch (directoryPath: string) (candidatePath: string) =
        isPathWithinDirectoryWithComparison watchPathComparison directoryPath candidatePath

    /// Exposes Watch namespace containment for deterministic path-comparison tests.
    let internal isPathWithinDirectoryForWatchTests directoryPath candidatePath = isPathWithinDirectoryForWatch directoryPath candidatePath

    /// Converts the immutable Watch-lifetime ignore snapshot into the shared repository path-classification contract.
    let private repositoryPathClassifierInputForWatch (snapshot: WatchIgnoreSnapshot) =
        {
            RootDirectory = snapshot.RootDirectory
            GraceDirectory = snapshot.GraceDirectory
            GraceStatusFile = snapshot.GraceStatusFile
            DirectoryIgnoreEntries = snapshot.DirectoryEntries
            FileIgnoreEntries = snapshot.FileEntries
            Libraries = snapshot.Libraries
            PathComparison = watchPathComparison
        }

    /// Classifies one Watch path against the immutable lifetime snapshot before ordinary observation side effects.
    let private classifyRepositoryPathForWatch pathKind fullPath =
        let snapshot = currentWatchIgnoreSnapshot ()
        classifyRepositoryPath (repositoryPathClassifierInputForWatch snapshot) pathKind fullPath

    /// Checks a file path against the copied Watch-lifetime ignore snapshot.
    let private shouldIgnoreFileForWatch fullPath =
        let pathKind =
            if Directory.Exists(fullPath) then
                RepositoryPathKind.DirectoryPath
            else
                RepositoryPathKind.FilePath

        classifyRepositoryPathForWatch pathKind fullPath <> Eligible

    /// Checks a directory path against the copied Watch-lifetime ignore snapshot.
    let private shouldIgnoreDirectoryForWatch directoryPath =
        classifyRepositoryPathForWatch RepositoryPathKind.DirectoryPath directoryPath
        <> Eligible

    /// Checks whether a directory remains eligible under the copied Watch-lifetime ignore snapshot.
    let private shouldNotIgnoreDirectoryForWatch directoryPath = not <| shouldIgnoreDirectoryForWatch directoryPath

    /// Exposes Watch-lifetime file eligibility for deterministic ignore lifecycle tests.
    let internal shouldIgnoreFileForWatchTests fullPath = shouldIgnoreFileForWatch fullPath

    /// Reports whether Watch retains a previously valid ignore snapshot after a failed reload attempt.
    let internal hasActiveWatchIgnoreSnapshotForWatchTests () = activeWatchIgnoreSnapshot.IsSome

    /// Returns working-tree differences or the scan failure while retaining the copied Watch-lifetime ignore inputs.
    let private tryScanForDifferencesWithWatchIgnoreSnapshot (previousGraceStatus: GraceStatus) =
        let snapshot = currentWatchIgnoreSnapshot ()

        let scanInput: WorkingTreeScanInput =
            {
                RootDirectory = snapshot.RootDirectory
                GraceDirectory = snapshot.GraceDirectory
                GraceStatusFile = snapshot.GraceStatusFile
                DirectoryIgnoreEntries = snapshot.DirectoryEntries
                FileIgnoreEntries = snapshot.FileEntries
                Libraries = snapshot.Libraries
            }

        scanWorkingTreeForDifferencesReadOnlyWithComparison watchPathComparison scanInput previousGraceStatus

    /// Scans the working tree with the copied Watch-lifetime ignore inputs instead of live configuration values.
    let private scanForDifferencesWithWatchIgnoreSnapshot (previousGraceStatus: GraceStatus) =
        task {
            match! tryScanForDifferencesWithWatchIgnoreSnapshot previousGraceStatus with
            | Ok differences ->
                setLastScanForDifferencesSuccessfulForWatchTests true
                return differences
            | Error error ->
                setLastScanForDifferencesSuccessfulForWatchTests false
                logToAnsiConsole Colors.Error $"Grace Watch could not scan the working tree with its active ignore snapshot: {error}"
                return List<FileSystemDifference>()
        }

    /// Exposes frozen-snapshot scan failures for deterministic Watch startup regression tests.
    let internal tryScanForDifferencesWithWatchIgnoreSnapshotForWatchTests previousGraceStatus =
        tryScanForDifferencesWithWatchIgnoreSnapshot previousGraceStatus

    /// Exposes frozen-snapshot scans for deterministic Watch startup and resync regression tests.
    let internal scanForDifferencesWithWatchIgnoreSnapshotForWatchTests previousGraceStatus = scanForDifferencesWithWatchIgnoreSnapshot previousGraceStatus

    /// Checks whether the current runtime mode can record filesystem observations.
    let private canCaptureFilesystemObservation () = isGraceWatchObservationCaptureLegal (currentGraceWatchRuntimeMode ())

    let mutable private appendWatchJournalObservationsForWatch =
        fun observations -> Grace.CLI.LocalStateDb.appendWatchJournalObservations (Current().GraceStatusFile) observations

    let mutable private advanceWatchJournalAppliedThroughSequencesForWatch =
        fun sequences -> Grace.CLI.LocalStateDb.advanceWatchJournalAppliedThroughContiguousSequences (Current().GraceStatusFile) sequences

    let mutable private recoverWatchJournalBoundaryGapForWatch =
        fun _ _ ->
            task {
                let! _ = Grace.CLI.LocalStateDb.clearWatchJournal (Current().GraceStatusFile)
                return ()
            }

    let mutable private pruneWatchJournalRetentionForWatch = fun () -> Grace.CLI.LocalStateDb.pruneWatchJournalRetention (Current().GraceStatusFile)

    let mutable private recoverWatchJournalForStartupForWatch =
        fun scope -> Grace.CLI.LocalStateDb.recoverWatchJournalForStartup (Current().GraceStatusFile) scope

    let mutable private quarantineWatchJournalSequencesForWatch =
        fun sequences reason -> Grace.CLI.LocalStateDb.quarantineWatchJournalSequences (Current().GraceStatusFile) sequences reason

    let mutable private readWatchJournalPendingWorkSummaryForWatch =
        fun () -> Grace.CLI.LocalStateDb.readWatchJournalPendingWorkSummary (Current().GraceStatusFile)

    let mutable private recordWatchLifecycleEventForWatch = fun event -> Grace.CLI.LocalStateDb.recordWatchLifecycleEvent (Current().GraceStatusFile) event

    /// Installs durable journal clients used by append-before-apply ordering tests.
    let internal setWatchJournalClientsForWatchTests appendObservations advanceAppliedSequences =
        appendWatchJournalObservationsForWatch <- appendObservations
        advanceWatchJournalAppliedThroughSequencesForWatch <- advanceAppliedSequences

    /// Installs durable journal maintenance clients used by boundary repair and retention tests.
    let internal setWatchJournalMaintenanceClientsForWatchTests recoverBoundaryGap pruneRetention =
        recoverWatchJournalBoundaryGapForWatch <- recoverBoundaryGap
        pruneWatchJournalRetentionForWatch <- pruneRetention

    /// Installs startup recovery clients used by replay and quarantine ordering tests.
    let internal setWatchJournalStartupClientsForWatchTests recoverStartup recordLifecycle =
        recoverWatchJournalForStartupForWatch <- recoverStartup
        recordWatchLifecycleEventForWatch <- recordLifecycle

    /// Installs the durable journal status reader used by transition and status integration tests.
    let internal setWatchJournalStatusClientForWatchTests readPendingWorkSummary = readWatchJournalPendingWorkSummaryForWatch <- readPendingWorkSummary

    /// Restores durable journal clients after tests replace append or boundary behavior.
    let internal resetWatchJournalClientsForWatchTests () =
        appendWatchJournalObservationsForWatch <-
            fun observations -> Grace.CLI.LocalStateDb.appendWatchJournalObservations (Current().GraceStatusFile) observations

        advanceWatchJournalAppliedThroughSequencesForWatch <-
            fun sequences -> Grace.CLI.LocalStateDb.advanceWatchJournalAppliedThroughContiguousSequences (Current().GraceStatusFile) sequences

        recoverWatchJournalBoundaryGapForWatch <-
            fun _ _ ->
                task {
                    let! _ = Grace.CLI.LocalStateDb.clearWatchJournal (Current().GraceStatusFile)
                    return ()
                }

        pruneWatchJournalRetentionForWatch <- fun () -> Grace.CLI.LocalStateDb.pruneWatchJournalRetention (Current().GraceStatusFile)

        recoverWatchJournalForStartupForWatch <- fun scope -> Grace.CLI.LocalStateDb.recoverWatchJournalForStartup (Current().GraceStatusFile) scope

        quarantineWatchJournalSequencesForWatch <-
            fun sequences reason -> Grace.CLI.LocalStateDb.quarantineWatchJournalSequences (Current().GraceStatusFile) sequences reason

        readWatchJournalPendingWorkSummaryForWatch <- fun () -> Grace.CLI.LocalStateDb.readWatchJournalPendingWorkSummary (Current().GraceStatusFile)

        recordWatchLifecycleEventForWatch <- fun event -> Grace.CLI.LocalStateDb.recordWatchLifecycleEvent (Current().GraceStatusFile) event

    let private uploadedFileVersions = ConcurrentDictionary<RelativePath * Sha256Hash * Blake3Hash, FileVersion>()

    /// Reads uploaded file version identity data needed by the command workflow without changing remote state.
    let private uploadedFileVersionIdentity (fileVersion: FileVersion) = (fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash)

    /// Couples an uploaded file path with the exact observation generation whose content still needs status accounting.
    type private ProcessedFileStatusSnapshot = { RelativePath: RelativePath; Generation: int64 }

    let private processedFileRelativePathsPendingStatusLock = obj ()

    let private processedFileRelativePathsPendingStatus = List<ProcessedFileStatusSnapshot>()

    let private canceledFileUploadDeleteRelativePathsLock = obj ()

    let private canceledFileUploadDeleteRelativePaths = List<RelativePath>()

    /// Makes an uploaded identity available under the casing that status application will write to GraceStatus.
    let private recordUploadedFileVersionForCanonicalPath (canonicalRelativePath: RelativePath) (uploadedFileVersion: FileVersion) =
        let canonicalRelativePath = RelativePath(normalizeFilePath $"{canonicalRelativePath}")

        if uploadedFileVersion.RelativePath <> canonicalRelativePath then
            let canonicalUploadedFileVersion = FileVersion()
            canonicalUploadedFileVersion.Class <- uploadedFileVersion.Class
            canonicalUploadedFileVersion.RelativePath <- canonicalRelativePath
            canonicalUploadedFileVersion.Sha256Hash <- uploadedFileVersion.Sha256Hash
            canonicalUploadedFileVersion.Blake3Hash <- uploadedFileVersion.Blake3Hash
            canonicalUploadedFileVersion.IsBinary <- uploadedFileVersion.IsBinary
            canonicalUploadedFileVersion.Size <- uploadedFileVersion.Size
            canonicalUploadedFileVersion.CreatedAt <- uploadedFileVersion.CreatedAt
            canonicalUploadedFileVersion.BlobUri <- uploadedFileVersion.BlobUri
            canonicalUploadedFileVersion.ContentReference <- uploadedFileVersion.ContentReference
            uploadedFileVersions[uploadedFileVersionIdentity canonicalUploadedFileVersion] <- canonicalUploadedFileVersion

    /// Records uploaded file identity data for watch tests that replace the storage upload client.
    let internal recordUploadedFileVersionForWatchTests (fileVersion: FileVersion) =
        uploadedFileVersions[uploadedFileVersionIdentity fileVersion] <- fileVersion

    /// Lists uploaded identity paths so watch tests can prove casing aliases are present or removed.
    let internal uploadedFileVersionRelativePathsForWatchTests () =
        uploadedFileVersions.Values
        |> Seq.map (fun fileVersion -> $"{fileVersion.RelativePath}")
        |> Seq.sort
        |> Seq.toArray

    /// Defines the options parsed by the watch command handlers.
    module private Options =
        let check =
            new Option<bool>(OptionName.Check, Required = false, Description = "Checks whether GraceWatch is already running without starting the watcher.")

    /// Evaluates is check requested against parsed options and command state.
    let isCheckRequested (parseResult: ParseResult) = parseResult.GetValue(Options.check)

    /// Holds one file-content candidate together with the Watch identity and bounded stabilization state that owns it.
    type private PendingFileWorkSnapshot =
        {
            FullPath: string
            Generation: int64
            RepositoryId: RepositoryId
            RepositoryName: string
            BranchId: BranchId
            BranchName: string
            RootDirectory: string
            StabilizationAttempts: int
            RetryNotBeforeUtc: DateTime
        }

    /// Marks a storage-side failure after Watch has already proven local file bytes and identity for this generation.
    type private StableFileUploadFailureException(message: string, innerException: Exception) =
        inherit Exception(message, innerException)

    /// Holds a list of the created or changed files that we need to process, as determined by the FileSystemWatcher.
    ///
    /// The generation lets a same-path change observed during an upload remain queued after the upload removes only
    /// the snapshot it processed.
    let private filesToProcess = ConcurrentDictionary<string, PendingFileWorkSnapshot>()

    /// Retains current-scope file work from acceptance through a trusted status boundary, including uploads no longer in the retry queue.
    let private fileRecoveryEvidence = ConcurrentDictionary<string, PendingFileWorkSnapshot>()

    let mutable private fileUploadWorkGeneration = 0L

    /// Bounds local file identity attempts so an unreadable or changing path cannot keep healthy incremental mode alive indefinitely.
    let private stableFileIdentityMaximumAttempts = 3

    /// Supplies deterministic time to file stabilization so tests can advance retry eligibility without sleeping.
    let mutable private stableFileIdentityNowForWatch = fun () -> DateTime.UtcNow

    /// Holds one incomplete directory inspection together with the repository and branch scope allowed to retry its bounded subtree.
    type private PendingDirectoryWorkSnapshot =
        {
            FullPath: string
            Generation: int64
            RepositoryId: RepositoryId
            RepositoryName: string
            BranchId: BranchId
            BranchName: string
            RootDirectory: string
        }

    /// Holds a list of the created or changed directories that we need to process, as determined by the FileSystemWatcher.
    ///
    /// Each value keeps retry ownership bound to the exact repository, branch, and root that admitted the final directory observation.
    let private directoriesToProcess = ConcurrentDictionary<string, PendingDirectoryWorkSnapshot>()

    let mutable private directoryWorkGeneration = 0L

    /// Defines structured data exchanged by CLI helpers.
    type private StatusUpdateTriggerSnapshot = { RelativePath: string; Generation: int64 }

    /// Holds a list of repo-relative paths that should trigger a Grace Status update without uploading file content.
    ///
    /// FileSystemWatcher delete and rename-old events do not have durable file content to upload. They wake the timer
    /// loop so status application can derive delete differences from GraceStatus and final path state.
    let mutable private statusUpdateTriggerGeneration = 0L

    let private statusUpdateTriggers = ConcurrentDictionary<string, int64>()

    let private pendingStatusDifferencesLock = obj ()

    let private pendingStatusDifferences = List<FileSystemDifference>()

    /// Tracks startup-replayed journal sequences by normalized difference so status application does not append duplicates.
    let mutable private pendingStatusDifferenceReplaySequences = Dictionary<string, Queue<int64>>(StringComparer.Ordinal)

    let mutable private quarantinedWatchObservationCount = 0

    let mutable private graceWatchResyncGeneration = 0L

    /// Defines structured data exchanged by CLI helpers.
    type internal PendingWatchWorkSnapshot = { FilesToProcess: string array; DirectoriesToProcess: string array; StatusUpdateTriggers: string array }

    let mutable private graceStatus = GraceStatus.Default
    let mutable private graceStatusDirectoryIds = HashSet<DirectoryVersionId>()
    let mutable graceStatusMemoryStream: MemoryStream = null
    let mutable graceStatusHasChanged = false
    let mutable private graceStatusRefreshGeneration = 0L
    let mutable private localStatusRevisionCheckGeneration = 0L
    let mutable private lastKnownLocalStatusRevision = 0L
    let mutable private localStatusRevisionInitialized = 0
    let private localStatusRevisionGate = new SemaphoreSlim(1, 1)
    let private watchStatusPublishLock = obj ()
    let mutable private lastPublishedHasPendingWatchWork: bool option = None

    /// Evaluates is not directory against parsed options and command state.
    let isNotDirectory path = not <| Directory.Exists(path)
    /// Coordinates update in progress behavior for this CLI command path.
    let updateInProgress () = File.Exists(updateInProgressFileName ())
    /// Coordinates update not in progress behavior for this CLI command path.
    let updateNotInProgress () = not <| updateInProgress ()

    /// Reports whether the deleted callback path is an update marker path owned by any branch temp directory.
    let private isUpdateMarkerPath (markerFileName: string) =
        String.Equals(Path.GetFileName(markerFileName), Constants.UpdateInProgressFileName, watchPathComparison)

    let private graceUpdateMarkerDeletionLock = obj ()
    let private graceUpdateMarkerDeletedObservationWindow = TimeSpan.FromSeconds(30.0)
    let private recentGraceUpdateMarkerCompletedUtc = List<DateTime>()
    let mutable private observedGraceUpdateMarkerLastWriteUtc = Dictionary<string, DateTime>(stringComparerForWatchPathComparison watchPathComparison)
    let mutable private markerCompletionConfidenceLossActive = 0

    /// Drops marker freshness captured under an obsolete path policy before later callbacks can trust it.
    let private ensureObservedGraceUpdateMarkerPathComparer () =
        let desiredComparer = stringComparerForWatchPathComparison watchPathComparison

        lock graceUpdateMarkerDeletionLock (fun () ->
            if not (obj.ReferenceEquals(observedGraceUpdateMarkerLastWriteUtc.Comparer, desiredComparer)) then
                observedGraceUpdateMarkerLastWriteUtc <- Dictionary<string, DateTime>(desiredComparer))

    /// Gets the completion sidecar written before the Grace update marker is removed.
    let private updateMarkerCompletedFileName () = updateInProgressFileName () + ".completed"

    /// Gets the completion sidecar paired with a specific update marker callback path.
    let private updateMarkerCompletedFileNameForMarker markerFileName = markerFileName + ".completed"

    /// Records the completed Grace-owned update instant so delayed callbacks can be classified by switch authority.
    let private recordGraceUpdateMarkerCompletedUtc completedUtc =
        lock graceUpdateMarkerDeletionLock (fun () ->
            if completedUtc <> DateTime.MinValue then
                let cutoffUtc = DateTime.UtcNow - graceUpdateMarkerDeletedObservationWindow

                recentGraceUpdateMarkerCompletedUtc.RemoveAll(fun recordedUtc -> recordedUtc < cutoffUtc)
                |> ignore

                recentGraceUpdateMarkerCompletedUtc.Add(completedUtc))

    /// Clears every recent marker-deletion fact when tests reset Watch state.
    let private clearGraceUpdateMarkerDeletedUtcForReset () =
        lock graceUpdateMarkerDeletionLock (fun () ->
            recentGraceUpdateMarkerCompletedUtc.Clear()
            observedGraceUpdateMarkerLastWriteUtc.Clear())

    /// Removes the current marker sidecar when a new marker supersedes stale sidecar evidence.
    let private clearCurrentGraceUpdateMarkerCompletedSidecar () =
        try
            let completedFileName = updateMarkerCompletedFileName ()

            if File.Exists(completedFileName) then
                File.Delete(completedFileName)
        with
        | :? IOException -> ()
        | :? UnauthorizedAccessException -> ()

    /// Sets the recent Grace update marker deletion instant for deterministic Watch callback tests.
    let internal recordGraceUpdateMarkerDeletedUtcForTests deletedUtc =
        clearGraceUpdateMarkerDeletedUtcForReset ()
        recordGraceUpdateMarkerCompletedUtc deletedUtc

    /// Reads a marker completion sidecar for the specific marker path that produced the callback.
    let private tryReadGraceUpdateMarkerCompletionFrom completedFileName =
        try
            if File.Exists(completedFileName) then
                File.ReadAllText(completedFileName) |> tryDeserializeGraceUpdateMarkerCompletion
            else
                None
        with
        | :? IOException -> None
        | :? UnauthorizedAccessException -> None

    /// Reads the marker completion sidecar when a file callback arrives before Watch observes marker deletion.
    let private tryReadGraceUpdateMarkerCompletion () = updateMarkerCompletedFileName () |> tryReadGraceUpdateMarkerCompletionFrom

    /// Reads the completion instant for the marker whose deletion callback is being processed.
    let private tryReadGraceUpdateMarkerCompletionForMarker markerFileName =
        markerFileName
        |> updateMarkerCompletedFileNameForMarker
        |> tryReadGraceUpdateMarkerCompletionFrom

    /// Records marker file freshness while the marker still exists so deletion cannot trust stale sidecars.
    let private observeGraceUpdateMarkerInstance markerFileName =
        try
            if File.Exists(markerFileName) then
                lock graceUpdateMarkerDeletionLock (fun () -> observedGraceUpdateMarkerLastWriteUtc[markerFileName] <- File.GetLastWriteTimeUtc(markerFileName))
        with
        | :? IOException -> ()
        | :? UnauthorizedAccessException -> ()

    /// Retires marker freshness state after a deletion callback consumes or rejects it.
    let private forgetObservedGraceUpdateMarkerInstance markerFileName =
        lock graceUpdateMarkerDeletionLock (fun () -> observedGraceUpdateMarkerLastWriteUtc.Remove(markerFileName) |> ignore)

    /// Reports whether the completed sidecar was written for the current marker instance Watch observed.
    let private currentUpdateMarkerMatchesCompletedSidecar completedUtc =
        try
            let currentMarkerFileName = updateInProgressFileName ()

            if File.Exists(currentMarkerFileName) then
                File.GetLastWriteTimeUtc(currentMarkerFileName) <= completedUtc
            else
                lock graceUpdateMarkerDeletionLock (fun () ->
                    match observedGraceUpdateMarkerLastWriteUtc.TryGetValue(currentMarkerFileName) with
                    | true, markerLastWriteUtc -> markerLastWriteUtc <= completedUtc
                    | false, _ -> false)
        with
        | :? IOException -> false
        | :? UnauthorizedAccessException -> false

    /// Classifies whether a deleted marker sidecar can be trusted for branch transition authority.
    type private DeletedMarkerSidecarAuthority =
        | ObservedCurrentMarker
        | ObservedStaleMarker
        | UnobservedMarker

    /// Proves whether a deleted marker sidecar was written for the marker instance Watch observed.
    let private classifyDeletedMarkerCompletedSidecar markerFileName completedUtc =
        lock graceUpdateMarkerDeletionLock (fun () ->
            match observedGraceUpdateMarkerLastWriteUtc.TryGetValue(markerFileName) with
            | true, markerLastWriteUtc ->
                observedGraceUpdateMarkerLastWriteUtc.Remove(markerFileName) |> ignore

                if markerLastWriteUtc <= completedUtc then
                    ObservedCurrentMarker
                else
                    ObservedStaleMarker
            | false, _ -> UnobservedMarker)

    /// Reports whether a deleted marker path is the current transition marker Watch was expected to observe.
    let private deletedMarkerIsCurrentMarker markerFileName = String.Equals(markerFileName, updateInProgressFileName (), watchPathComparison)

    /// Reports whether the on-disk repository config has moved beyond Watch's cached branch identity.
    let private persistedConfigurationChangedSinceWatchCached () =
        try
            let cached = Current()

            match tryInspectCurrentDirectoryConfiguration () with
            | Ok inspection ->
                let persisted = inspection.Configuration

                cached.RepositoryId <> persisted.RepositoryId
                || not (String.Equals(cached.RepositoryName, persisted.RepositoryName, StringComparison.OrdinalIgnoreCase))
                || cached.BranchId <> persisted.BranchId
                || not (String.Equals(cached.BranchName, persisted.BranchName, StringComparison.OrdinalIgnoreCase))
                || not (String.Equals(cached.RootDirectory, persisted.RootDirectory, watchPathComparison))
            | Error _ -> false
        with _ ->
            false

    /// Models the explicit access-assignment scope selected by mutually exclusive CLI options.
    type private DeletedPathKind =
        | DeletedFile
        | DeletedDirectory
        | DeletedPathKindUnknown
        | DeletedPathStatusUnavailable

    /// Maps tracked or uncertain removals to reconciliation while unknown paths retain configured-ignore admission.
    let private repositoryPathKindForDeletedPath pathKind =
        match pathKind with
        | DeletedFile
        | DeletedDirectory
        | DeletedPathStatusUnavailable -> RepositoryPathKind.RemovalReconciliationPath
        | DeletedPathKindUnknown -> RepositoryPathKind.UnknownPath

    /// Supplies an in-memory Watch snapshot without reading configuration from a synthetic root.
    let internal usePathRootForWatchTests root =
        let previousSnapshot = activeWatchIgnoreSnapshot

        activeWatchIgnoreSnapshot <-
            Some
                {
                    RootDirectory = root
                    GraceDirectory = Path.Combine(root, ".grace")
                    GraceStatusFile = Path.Combine(root, ".grace", "status")
                    FileEntries = Array.empty
                    DirectoryEntries = Array.empty
                    Libraries = Array.empty
                }

        { new IDisposable with
            member _.Dispose() = activeWatchIgnoreSnapshot <- previousSnapshot
        }

    /// Converts a Watch event path to the repository spelling used by status updates.
    let internal repositoryRelativePathFrom root (fullPath: string) =
        let rootDirectory = root |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator

        let normalizedFullPath = Path.GetFullPath(fullPath)

        if normalizedFullPath.Equals(rootDirectory, watchPathComparison) then
            Some Constants.RootDirectoryPath
        elif isPathWithinDirectoryForWatch rootDirectory normalizedFullPath then
            // A volume root already includes its separator. Keep the event's spelling after the root.
            let start =
                if Path.EndsInDirectorySeparator(rootDirectory) then
                    rootDirectory.Length
                else
                    rootDirectory.Length + 1

            Some(normalizedFullPath.Substring(start).Replace(Path.DirectorySeparatorChar, '/'))
        else
            None

    /// Resolves an event against the active repository.
    let private repositoryRelativePath fullPath = repositoryRelativePathFrom (Current().RootDirectory) fullPath

    /// Normalizes Grace ids for relative path by keeping explicit scope values and clearing implicit child scopes.
    let private normalizeRelativePath (relativePath: RelativePath) =
        $"{relativePath}".Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/')

    /// Preserves first-seen normalized relative paths under the active worktree path policy.
    let private distinctNormalizedRelativePathsForWatch (relativePaths: seq<RelativePath>) =
        let normalizedPaths = HashSet<string>(stringComparerForWatchPathComparison watchPathComparison)

        relativePaths
        |> Seq.filter (fun relativePath -> normalizedPaths.Add(normalizeRelativePath relativePath))

    /// Avoids allocating a set when either the path batch or the retained snapshot is small.
    let private indexRetirementPaths (normalizedPaths: string array) retainedCount =
        if normalizedPaths.Length <= 16 || retainedCount <= 16 then
            ValueNone
        else
            ValueSome(HashSet<string>(normalizedPaths, stringComparerForWatchPathComparison watchPathComparison))

    /// Uses the original paths if the active repository comparison has changed since the index was built.
    let private matchesRetirementPath normalizedPaths (index: HashSet<string> voption) path =
        match index with
        | ValueSome paths when paths.Comparer = stringComparerForWatchPathComparison watchPathComparison -> paths.Contains(path)
        | _ ->
            normalizedPaths
            |> Array.exists (fun candidate -> String.Equals(candidate, path, watchPathComparison))

    /// Removes uploaded identities after their matching watch work is either applied or proven content-equivalent.
    let private removeUploadedFileVersionsForPaths (relativePaths: seq<RelativePath>) =
        let normalizedPaths = relativePaths |> Seq.map normalizeFilePath |> Seq.toArray
        let versions = uploadedFileVersions.Values.ToArray()
        let pathIndex = indexRetirementPaths normalizedPaths versions.Length

        for uploadedFileVersion in versions do
            let normalizedUploadedPath = normalizeFilePath $"{uploadedFileVersion.RelativePath}"

            if matchesRetirementPath normalizedPaths pathIndex normalizedUploadedPath then
                let mutable removedFileVersion = Unchecked.defaultof<FileVersion>

                uploadedFileVersions.TryRemove(uploadedFileVersionIdentity uploadedFileVersion, &removedFileVersion)
                |> ignore

    /// Checks whether the repository volume resolves differently-cased names to the same file.
    let private detectRepositoryPathCaseInsensitiveLookup (rootDirectory: string) =
        let mutable probePath = String.Empty
        let mutable alternateProbePath = String.Empty

        try
            try
                let probeDirectory =
                    let graceDirectory = Current().GraceDirectory

                    if String.IsNullOrWhiteSpace(graceDirectory) then
                        Path.Combine(rootDirectory, Constants.GraceConfigDirectory)
                    else
                        graceDirectory

                Directory.CreateDirectory(probeDirectory) |> ignore

                let probeName = $"grace-watch-case-probe-{Guid.NewGuid():N}"
                probePath <- Path.Combine(probeDirectory, probeName.ToLowerInvariant())
                alternateProbePath <- Path.Combine(probeDirectory, probeName.ToUpperInvariant())

                File.WriteAllText(probePath, String.Empty)
                File.Exists(alternateProbePath)
            with _ ->
                OperatingSystem.IsWindows()
        finally
            for path in [| probePath; alternateProbePath |] do
                try
                    if not (String.IsNullOrWhiteSpace(path)) && File.Exists(path) then
                        File.Delete(path)
                with _ ->
                    ()

    let mutable private repositoryPathCaseInsensitiveLookupForWatch = detectRepositoryPathCaseInsensitiveLookup

    /// Aligns watch path matching with the active repository volume's case behavior.
    let private configureWatchPathComparisonForCurrentRepository () =
        match watchPathComparisonOverride with
        | Some comparison -> watchPathComparison <- comparison
        | None ->
            let normalizedRoot = Path.GetFullPath(Current().RootDirectory)

            if watchPathComparisonConfiguredRoot <> Some normalizedRoot then
                watchPathComparison <-
                    if repositoryPathCaseInsensitiveLookupForWatch normalizedRoot then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal

                watchPathComparisonConfiguredRoot <- Some normalizedRoot

        ensureObservedGraceUpdateMarkerPathComparer ()

    /// Identifies the origin allowed to create a local Watch scheduling candidate.
    type internal WatchObservationOrigin =
        | LocalFileSystem
        | RemoteReference

    /// Describes the final local observation that should be interpreted after its quiet window elapses.
    type internal WatchObservationKind =
        | CreatedOrChanged
        | Changed
        | Deleted

    /// Captures the immutable repository and root identity that owned a raw local observation at admission.
    type internal WatchObservationScope =
        {
            RepositoryId: RepositoryId
            RepositoryName: string
            BranchId: BranchId
            BranchName: string
            RootDirectory: string
            PathComparison: StringComparison
            RootDirectoryId: DirectoryVersionId
            RootDirectorySha256Hash: Sha256Hash
            RootDirectoryBlake3Hash: Blake3Hash
        }

    /// Captures one coalesced local filesystem observation and the generation that owns its due work.
    type internal WatchObservationCandidate =
        {
            FullPath: string
            Kind: WatchObservationKind
            RequiresRemovalProof: bool
            Generation: int64
            LastSeenAt: DateTime
            DueAt: DateTime
            Scope: WatchObservationScope option
        }

    let mutable private lastPublishedWatchObservationScope: WatchObservationScope option = None

    /// Captures the current configuration and the supplied status identity for callback admission or publication tracking.
    let private watchObservationScopeForStatus (status: GraceStatus) =
        let current = Current()

        {
            RepositoryId = current.RepositoryId
            RepositoryName = current.RepositoryName
            BranchId = current.BranchId
            BranchName = current.BranchName
            RootDirectory = Path.GetFullPath(current.RootDirectory) |> Path.TrimEndingDirectorySeparator
            PathComparison = watchPathComparison
            RootDirectoryId = status.RootDirectoryId
            RootDirectorySha256Hash = status.RootDirectorySha256Hash
            RootDirectoryBlake3Hash = status.RootDirectoryBlake3Hash
        }

    /// Identifies whether a status snapshot carries a root identity that can safely represent a published Watch scope.
    let private hasWatchObservationRootIdentity (status: GraceStatus) =
        status.RootDirectoryId <> GraceStatus.Default.RootDirectoryId
        || status.RootDirectorySha256Hash <> GraceStatus.Default.RootDirectorySha256Hash
        || status.RootDirectoryBlake3Hash <> GraceStatus.Default.RootDirectoryBlake3Hash

    /// Discards a published identity when its Watch lifetime ends so it cannot bridge a later configuration.
    let private clearPublishedWatchObservationScope () = lock watchStatusPublishLock (fun () -> lastPublishedWatchObservationScope <- None)

    /// Checks whether a retained publication belongs to the configuration that currently owns callback admission.
    let private publishedWatchObservationScopeMatchesCurrentConfiguration (scope: WatchObservationScope) =
        let current = Current()

        let rootDirectory = Path.GetFullPath(current.RootDirectory) |> Path.TrimEndingDirectorySeparator

        scope.RepositoryId = current.RepositoryId
        && String.Equals(scope.RepositoryName, current.RepositoryName, StringComparison.Ordinal)
        && scope.BranchId = current.BranchId
        && String.Equals(scope.BranchName, current.BranchName, StringComparison.Ordinal)
        && String.Equals(scope.RootDirectory, rootDirectory, scope.PathComparison)
        && scope.PathComparison = watchPathComparison

    /// Coalesces local filesystem observations until their deterministic quiet window has elapsed.
    type internal WatchObservationCandidateScheduler(quietWindow: TimeSpan, pathComparison: StringComparison) =
        let gate = obj ()

        let pathComparer = stringComparerForWatchPathComparison pathComparison

        let candidates = Dictionary<string, WatchObservationCandidate>(pathComparer)
        let mutable nextGeneration = 0L
        let mutable disposed = false

        /// Normalizes a callback path without touching the filesystem so equivalent spellings share one candidate key.
        let tryNormalizeCandidatePath (fullPath: string) =
            try
                if String.IsNullOrWhiteSpace(fullPath) then
                    None
                else
                    Some(Path.GetFullPath(fullPath))
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> None

        /// Orders due candidates independently of callback arrival order when their due instants match.
        let compareDueCandidates (left: WatchObservationCandidate) (right: WatchObservationCandidate) =
            let dueComparison = left.DueAt.CompareTo(right.DueAt)

            if dueComparison <> 0 then
                dueComparison
            else
                let generationComparison = left.Generation.CompareTo(right.Generation)

                if generationComparison <> 0 then
                    generationComparison
                else
                    pathComparer.Compare(left.FullPath, right.FullPath)

        /// Retains create or rename intent when a trailing change callback describes the same final directory state.
        let mergeObservationKind incomingKind existingCandidate =
            match incomingKind, existingCandidate with
            | Changed, Some existing when existing.Kind = CreatedOrChanged -> CreatedOrChanged
            | _ -> incomingKind

        /// Records one local observation, replacing any older generation while retaining delete proof only within the same observation scope.
        member _.ObserveScoped
            (origin: WatchObservationOrigin, kind: WatchObservationKind, fullPath: string, seenAt: DateTime, scope: WatchObservationScope option)
            =
            lock gate (fun () ->
                match origin, disposed, tryNormalizeCandidatePath fullPath with
                | LocalFileSystem, false, Some normalizedPath ->
                    let generation = Interlocked.Increment(&nextGeneration)

                    let existingCandidate =
                        match candidates.TryGetValue(normalizedPath) with
                        | true, existing -> Some existing
                        | false, _ -> None

                    // Candidate state may cross the same path key only when its complete observation scope also matches.
                    let existingCandidateInSameScope = existingCandidate |> Option.filter (fun existing -> existing.Scope = scope)

                    let mergedKind = mergeObservationKind kind existingCandidateInSameScope

                    let carriesRemovalProofFromSameScope =
                        existingCandidateInSameScope
                        |> Option.exists (fun existing -> existing.RequiresRemovalProof)

                    let requiresRemovalProof = kind = Deleted || carriesRemovalProofFromSameScope

                    let candidate =
                        {
                            FullPath = normalizedPath
                            Kind = mergedKind
                            RequiresRemovalProof = requiresRemovalProof
                            Generation = generation
                            LastSeenAt = seenAt
                            DueAt = seenAt + quietWindow
                            Scope = scope
                        }

                    candidates[normalizedPath] <- candidate
                    Some candidate
                | _ -> None)

        /// Records a scheduler-only observation for tests that do not own a live repository scope.
        member this.Observe(origin: WatchObservationOrigin, kind: WatchObservationKind, fullPath: string, seenAt: DateTime) =
            this.ObserveScoped(origin, kind, fullPath, seenAt, None)

        /// Returns the current due snapshot without consuming it so a newer generation can still supersede it before dispatch.
        member _.SnapshotDue(now: DateTime) =
            lock gate (fun () ->
                candidates.Values
                |> Seq.filter (fun candidate -> candidate.DueAt <= now)
                |> Seq.sortWith compareDueCandidates
                |> Seq.toArray)

        /// Claims a due candidate only when the snapshot generation remains current at the dispatch boundary.
        member _.TryClaim(candidate: WatchObservationCandidate, now: DateTime) =
            lock gate (fun () ->
                match candidates.TryGetValue(candidate.FullPath) with
                | true, current when current.Generation = candidate.Generation && current.DueAt <= now ->
                    candidates.Remove(candidate.FullPath) |> ignore

                    Some current
                | _ -> None)

        /// Lists pending candidates for deterministic tests without exposing the scheduler's mutable dictionary.
        member _.Snapshot() = lock gate (fun () -> candidates.Values |> Seq.sortWith compareDueCandidates |> Seq.toArray)

        /// Reports whether local observations still await a due claim.
        member _.HasPending = lock gate (fun () -> candidates.Count > 0)

        /// Clears process-local candidates during Watch reset or shutdown.
        member _.Clear() = lock gate (fun () -> candidates.Clear())

        /// Retires all candidates and rejects later callbacks after the owning Watch lifetime ends.
        member _.Dispose() =
            lock gate (fun () ->
                disposed <- true
                candidates.Clear())

        interface IDisposable with
            member this.Dispose() = this.Dispose()

    let private localObservationCandidateSchedulerLock = obj ()
    let private liveLocalObservationQuietWindow = TimeSpan.FromSeconds(1.0)
    let mutable private localObservationCandidateScheduler = new WatchObservationCandidateScheduler(TimeSpan.Zero, watchPathComparison)
    let mutable private localObservationCandidateSchedulingActive = 0
    let mutable private immediateLocalObservationProcessingForWatchTests = 0
    let private localObservationConfidenceLossLock = obj ()
    let mutable private localObservationConfidenceLossReason: string option = None
    let mutable private localObservationConfidenceLossActive = 0

    /// Reports whether raw-observation confidence loss still has an unconsumed diagnostic reason.
    let private hasUnconsumedLocalObservationConfidenceLoss () = lock localObservationConfidenceLossLock (fun () -> localObservationConfidenceLossReason.IsSome)

    /// Reports whether raw-observation confidence loss remains pending through its exact resync recovery boundary.
    let private hasLocalObservationConfidenceLoss () =
        hasUnconsumedLocalObservationConfidenceLoss ()
        || Volatile.Read(&localObservationConfidenceLossActive) <> 0

    /// Reports whether marker or raw-observation confidence loss blocks all local incremental callback paths.
    let private localObservationIncrementalWorkBlocked () =
        Volatile.Read(&markerCompletionConfidenceLossActive) <> 0
        || hasLocalObservationConfidenceLoss ()

    /// Reports whether a live Watch lifetime has activated quiet-window candidate scheduling for raw callbacks.
    let private isLocalObservationCandidateSchedulingActive () = Volatile.Read(&localObservationCandidateSchedulingActive) <> 0

    /// Activates or clears candidate scheduling for the live Watch lifetime.
    let private setLocalObservationCandidateSchedulingActive active = Volatile.Write(&localObservationCandidateSchedulingActive, (if active then 1 else 0))

    /// Reports whether a direct callback test intentionally preserves its immediate legacy harness behavior.
    let private useImmediateLocalObservationProcessingForWatchTests () = Volatile.Read(&immediateLocalObservationProcessingForWatchTests) <> 0

    /// Selects candidate scheduling or the explicit direct-callback compatibility seam for focused Watch tests.
    let internal setLocalObservationCandidateSchedulingForWatchTests active =
        Volatile.Write(&immediateLocalObservationProcessingForWatchTests, (if active then 0 else 1))
        setLocalObservationCandidateSchedulingActive active

    /// Aligns candidate coalescing with the active repository path comparison before Watch starts accepting callbacks.
    let private configureLocalObservationCandidateScheduler quietWindow =
        lock localObservationCandidateSchedulerLock (fun () ->
            if localObservationCandidateScheduler.HasPending then
                ()
            else
                localObservationCandidateScheduler.Dispose()
                localObservationCandidateScheduler <- new WatchObservationCandidateScheduler(quietWindow, watchPathComparison))

    /// Captures the current repository and exact root identity before a raw callback can be coalesced.
    let private currentWatchObservationScope () =
        if hasWatchObservationRootIdentity graceStatus then
            watchObservationScopeForStatus graceStatus
        else
            match lastPublishedWatchObservationScope with
            | Some scope when publishedWatchObservationScopeMatchesCurrentConfiguration scope -> scope
            | _ -> watchObservationScopeForStatus graceStatus

    /// Checks that a due raw candidate still belongs to its admission repository, branch, root, and exact root content.
    let private watchObservationScopeMatchesCurrent (scope: WatchObservationScope) =
        let currentScope = currentWatchObservationScope ()

        scope.RepositoryId = currentScope.RepositoryId
        && String.Equals(scope.RepositoryName, currentScope.RepositoryName, StringComparison.Ordinal)
        && scope.BranchId = currentScope.BranchId
        && String.Equals(scope.BranchName, currentScope.BranchName, StringComparison.Ordinal)
        && String.Equals(scope.RootDirectory, currentScope.RootDirectory, scope.PathComparison)
        && scope.PathComparison = currentScope.PathComparison
        && scope.RootDirectoryId = currentScope.RootDirectoryId
        && scope.RootDirectorySha256Hash = currentScope.RootDirectorySha256Hash
        && scope.RootDirectoryBlake3Hash = currentScope.RootDirectoryBlake3Hash

    /// Records a raw local event without reading content, enumerating paths, or scheduling remote Reference work.
    let private recordLocalObservationCandidate kind fullPath seenAt =
        let scope = currentWatchObservationScope ()

        lock localObservationCandidateSchedulerLock (fun () ->
            localObservationCandidateScheduler.ObserveScoped(LocalFileSystem, kind, fullPath, seenAt, Some scope))

    /// Records a timestamped local candidate for deterministic Watch scheduler tests.
    let internal recordLocalObservationCandidateForWatchTests kind fullPath seenAt = recordLocalObservationCandidate kind fullPath seenAt

    /// Reads the active scheduler snapshot after a test has installed a deterministic clock or direct candidate sequence.
    let internal localObservationCandidateSnapshotForWatchTests () =
        lock localObservationCandidateSchedulerLock (fun () -> localObservationCandidateScheduler.Snapshot())

    /// Clears local candidate state without affecting current-branch cursor replay.
    let private clearLocalObservationCandidateScheduler () = lock localObservationCandidateSchedulerLock (fun () -> localObservationCandidateScheduler.Clear())

    /// Retires candidate state when a Watch lifetime ends so later lifetimes cannot observe stale paths.
    let private retireLocalObservationCandidateScheduler () =
        setLocalObservationCandidateSchedulingActive false

        lock localObservationCandidateSchedulerLock (fun () -> localObservationCandidateScheduler.Dispose())

    /// Reports whether candidate metadata alone keeps the Watch process locally dirty.
    let private hasPendingLocalObservationCandidates () = lock localObservationCandidateSchedulerLock (fun () -> localObservationCandidateScheduler.HasPending)

    /// Captures due candidates while retaining generation checks for the subsequent claim boundary.
    let private dueLocalObservationCandidates now =
        lock localObservationCandidateSchedulerLock (fun () -> localObservationCandidateScheduler, localObservationCandidateScheduler.SnapshotDue(now))

    /// Claims a due candidate only if no newer same-path raw event has superseded it.
    let private tryClaimLocalObservationCandidate (scheduler: WatchObservationCandidateScheduler) candidate now = scheduler.TryClaim(candidate, now)

    /// Classifies whether a due candidate can trust the active update marker observation boundary.
    type private GraceUpdateMarkerObservationBoundary =
        | NoActiveMarker
        | ActiveMarker of DateTime
        | AmbiguousMarkerBoundary of string

    /// Reads the active Grace update marker observation boundary used to classify a due candidate before it is retired.
    let private tryGetActiveGraceUpdateMarkerObservationBoundary () =
        try
            let markerFileName = updateInProgressFileName ()

            if File.Exists(markerFileName) then
                ActiveMarker(File.GetLastWriteTimeUtc(markerFileName))
            else
                NoActiveMarker
        with
        | :? IOException as ex -> AmbiguousMarkerBoundary $"could not read active update marker boundary: {ex.Message}"
        | :? UnauthorizedAccessException as ex -> AmbiguousMarkerBoundary $"could not read active update marker boundary: {ex.Message}"

    /// Finds the tracked file entry that owns a repository-relative path with the requested comparison.
    let private tryFindTrackedFileWithComparison (comparison: StringComparison) (status: GraceStatus) (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath

        status.Index.Values
        |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
        |> Seq.tryFind (fun fileVersion -> String.Equals(normalizeRelativePath fileVersion.RelativePath, normalizedRelativePath, comparison))

    /// Finds the tracked directory entry that owns a repository-relative path with the requested comparison.
    let private tryFindTrackedDirectoryWithComparison (comparison: StringComparison) (status: GraceStatus) (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath

        status.Index.Values
        |> Seq.tryFind (fun directoryVersion -> String.Equals(normalizeRelativePath directoryVersion.RelativePath, normalizedRelativePath, comparison))

    /// Coordinates tracked deleted path kind behavior for this CLI command path.
    let private trackedDeletedPathKind (status: GraceStatus) (relativePath: string) =
        let deletedRelativePath = RelativePath(normalizeRelativePath relativePath)

        let isTrackedFile =
            tryFindTrackedFileWithComparison watchPathComparison status deletedRelativePath
            |> Option.isSome

        let isTrackedDirectory =
            tryFindTrackedDirectoryWithComparison watchPathComparison status deletedRelativePath
            |> Option.isSome

        match isTrackedFile, isTrackedDirectory with
        | true, _ -> DeletedFile
        | false, true -> DeletedDirectory
        | false, false -> DeletedPathKindUnknown

    let mutable private readGraceStatusFileForDeletedPathClassification = readGraceStatusFile

    let mutable private readGraceStatusFileForPendingWorkTransition = readGraceStatusFile
    let mutable private readGraceStatusFileForTransitionCompletion = readGraceStatusFile

    /// Records the branch-scoped SignalR identity that Watch currently trusts for auto-rebase events.
    type internal SignalRBranchSubscriptionState = { BranchId: BranchId; ParentBranchId: BranchId; Generation: int64 }

    /// Names the branch and generation that an in-flight SignalR parent refresh is allowed to update.
    type internal SignalRBranchSubscriptionRefreshAuthority = { BranchId: BranchId; Generation: int64 }

    /// What one SignalR branch registration did, with the registration generation it belongs to. Only `Registered` means
    /// the current branch was registered on the active connection, and only while its generation is still current: a later
    /// registration, branch change, or lost connection turns it into an invalidated one, which wakes no cursor replay.
    type internal SignalRBranchRegistration =
        /// Registered the current branch, and the parent branch when there is one; `None` means the branch has no parent.
        | Registered of generation: int64 * parentBranch: Grace.Types.Branch.BranchDto option
        /// Registered nothing because the connection was not active; the Reconnected handler registers again.
        | DeferredUntilReconnect of generation: int64
        /// Stopped because a branch change replaced the generation it was registering; the transition registers again.
        | InvalidatedByBranchChange of generation: int64

    /// Watch's SignalR branch registration on its hub connection. Every field belongs to `Generation`: starting a
    /// registration, a branch change, and a lost connection each begin a new generation that keeps nothing from the old
    /// one. Only code holding `signalRRegistrationLock` reads or changes it, and every reader decides under that lock.
    type internal SignalRRegistrationState =
        {
            Generation: int64
            /// The branch this generation registers; Empty until a registration starts in this generation.
            BranchId: BranchId
            /// Whether the hub registered BranchId, and granted its parent when it has one, in this generation.
            RegistrationCompleted: bool
            /// The parent the hub granted in this generation; Empty when Watch trusts no parent.
            TrustedParentBranchId: BranchId
            /// Whether branch-transition recovery still owes a registration attempt.
            RefreshNeededAfterTransition: bool
        }

    /// A registration state that keeps nothing but its generation and the transition refresh flag.
    let private newSignalRRegistration generation refreshNeededAfterTransition =
        {
            Generation = generation
            BranchId = BranchId.Empty
            RegistrationCompleted = false
            TrustedParentBranchId = BranchId.Empty
            RefreshNeededAfterTransition = refreshNeededAfterTransition
        }

    /// The parent trust snapshot of a registration state.
    let private trustedSubscriptionOf (state: SignalRRegistrationState) : SignalRBranchSubscriptionState =
        if state.TrustedParentBranchId = BranchId.Empty then
            { BranchId = BranchId.Empty; ParentBranchId = BranchId.Empty; Generation = state.Generation }
        else
            { BranchId = state.BranchId; ParentBranchId = state.TrustedParentBranchId; Generation = state.Generation }

    let private signalRRegistrationLock = obj ()
    let mutable private signalRRegistration = newSignalRRegistration 0L false
    let private signalRSubscriptionRefreshLock = obj ()
    let private signalRBranchSubscriptionRefreshSemaphore = new SemaphoreSlim(1, 1)
    let mutable private refreshSignalRBranchSubscriptionsForTransitionCompletion: unit -> bool = fun () -> false
    let private transitionReplayRequestLock = obj ()
    let mutable private requestCurrentBranchReferenceReplayAfterTransitionCompletion = ignore

    /// Requests current-branch cursor replay only after transition SignalR subscriptions are current.
    let internal requestCurrentBranchReplayAfterTransitionSubscriptionRefresh () =
        let request = lock transitionReplayRequestLock (fun () -> requestCurrentBranchReferenceReplayAfterTransitionCompletion)
        request ()

    /// Begins a new registration generation that keeps nothing from the old one, recording whether transition recovery
    /// still owes a registration attempt.
    let private clearSignalRBranchSubscriptionWithRefreshFlag refreshNeededAfterTransition =
        lock signalRRegistrationLock (fun () ->
            let generation = signalRRegistration.Generation + 1L
            signalRRegistration <- newSignalRRegistration generation refreshNeededAfterTransition
            generation)

    /// Begins a new registration generation because the hub connection that carried the registration is gone.
    let private invalidateSignalRRegistrationForConnectionLoss () =
        lock signalRRegistrationLock (fun () ->
            let generation = signalRRegistration.Generation + 1L
            signalRRegistration <- newSignalRRegistration generation signalRRegistration.RefreshNeededAfterTransition
            generation)

    /// Begins the registration generation of a refresh for the current branch.
    let private beginSignalRBranchSubscriptionRefresh () =
        lock signalRRegistrationLock (fun () ->
            let generation = signalRRegistration.Generation + 1L
            let currentBranchId = Current().BranchId

            signalRRegistration <- { newSignalRRegistration generation signalRRegistration.RefreshNeededAfterTransition with BranchId = currentBranchId }

            { BranchId = currentBranchId; Generation = generation })

    /// Whether a refresh still owns the registration: its generation is current and Watch is still on its branch. The caller
    /// holds the registration lock.
    let private refreshOwnsSignalRRegistration (refreshAuthority: SignalRBranchSubscriptionRefreshAuthority) =
        signalRRegistration.Generation = refreshAuthority.Generation
        && Current().BranchId = refreshAuthority.BranchId

    /// Reports whether a SignalR refresh still owns the current branch before it joins the same-branch delivery group.
    let private signalRBranchSubscriptionRefreshStillCurrent refreshAuthority =
        lock signalRRegistrationLock (fun () -> refreshOwnsSignalRRegistration refreshAuthority)

    /// Records parent trust only if the refresh still owns the registration.
    let private trySetSignalRBranchSubscription refreshAuthority parentBranchId =
        lock signalRRegistrationLock (fun () ->
            if refreshOwnsSignalRRegistration refreshAuthority then
                signalRRegistration <- { signalRRegistration with TrustedParentBranchId = parentBranchId; RefreshNeededAfterTransition = false }

                true
            else
                false)

    /// Completes the registration after the hub registered the current branch and granted the parent when there is one:
    /// in one step it records completion and installs parent trust. Returns false, and changes nothing, when a later
    /// generation or a branch change replaced the registration.
    let private tryCompleteSignalRRegistration refreshAuthority (parentBranchId: BranchId option) =
        lock signalRRegistrationLock (fun () ->
            if refreshOwnsSignalRRegistration refreshAuthority then
                signalRRegistration <-
                    { signalRRegistration with
                        RegistrationCompleted = true
                        TrustedParentBranchId = parentBranchId |> Option.defaultValue BranchId.Empty
                        RefreshNeededAfterTransition = false
                    }

                true
            else
                false)

    /// Returns the trust snapshot when Watch trusts `targetBranchId` as the current generation's granted parent. A
    /// promotion of a parent whose grant is still pending finds no trust and is dropped.
    let private signalRTrustedParentSubscriptionFor targetBranchId =
        lock signalRRegistrationLock (fun () ->
            if
                targetBranchId <> BranchId.Empty
                && signalRRegistration.TrustedParentBranchId = targetBranchId
                && signalRRegistration.BranchId <> BranchId.Empty
            then
                Some(trustedSubscriptionOf signalRRegistration)
            else
                None)

    /// Whether the current generation's registration completed for the branch Watch is on now.
    let private signalRRegistrationCompletedForCurrentBranch () =
        lock signalRRegistrationLock (fun () ->
            signalRRegistration.RegistrationCompleted
            && signalRRegistration.BranchId = Current().BranchId)

    /// Names the completed registration whose generation and branch admitted a cursor-replay wake, while that registration
    /// is still current.
    let private completedSignalRRegistrationWake () : SignalRBranchSubscriptionRefreshAuthority option =
        lock signalRRegistrationLock (fun () ->
            if
                signalRRegistration.RegistrationCompleted
                && signalRRegistration.BranchId = Current().BranchId
            then
                Some { BranchId = signalRRegistration.BranchId; Generation = signalRRegistration.Generation }
            else
                None)

    /// Whether the registration that admitted a replay wake is still the current, completed one for the branch Watch is on.
    let private signalRReplayWakeStillCurrent (wake: SignalRBranchSubscriptionRefreshAuthority) =
        lock signalRRegistrationLock (fun () ->
            signalRRegistration.Generation = wake.Generation
            && signalRRegistration.RegistrationCompleted
            && signalRRegistration.BranchId = wake.BranchId
            && Current().BranchId = wake.BranchId)

    /// Whether `generation` is still the current registration generation and its registration completed for the branch
    /// Watch is on now.
    let private signalRRegistrationCompletedFor generation =
        lock signalRRegistrationLock (fun () ->
            signalRRegistration.Generation = generation
            && signalRRegistration.RegistrationCompleted
            && signalRRegistration.BranchId = Current().BranchId)

    /// Clears branch-scoped SignalR trust while Watch recalculates the current parent branch.
    let private clearSignalRBranchSubscription () = clearSignalRBranchSubscriptionWithRefreshFlag false |> ignore

    /// Clears branch-scoped SignalR trust because transition completion invalidated the old parent.
    let private clearSignalRBranchSubscriptionForTransition () = clearSignalRBranchSubscriptionWithRefreshFlag true |> ignore

    /// Records that the registration of `generation` was attempted and left local parent trust empty. A registration whose
    /// generation a newer one replaced changes nothing: the newer generation owns the flag.
    let private completeSignalRBranchSubscriptionRefreshWithoutTrust generation =
        lock signalRRegistrationLock (fun () ->
            if signalRRegistration.Generation = generation then
                signalRRegistration <- { signalRRegistration with RefreshNeededAfterTransition = false })

    /// Reports whether transition recovery still owes a SignalR parent refresh attempt.
    let private signalRBranchSubscriptionRefreshNeededForTransition () =
        lock signalRRegistrationLock (fun () -> signalRRegistration.RefreshNeededAfterTransition)

    /// Reports whether resync recovery owes a SignalR registration attempt: transition recovery still owes one, or the
    /// registration belongs to a branch Watch is no longer on. Watch can reload the branch identity without transition
    /// completion, as when its own replay reads the configuration that `grace branch switch` wrote, and that leaves the
    /// old branch's registration and parent trust in place.
    let private signalRRegistrationOwedAfterResync () =
        lock signalRRegistrationLock (fun () ->
            signalRRegistration.RefreshNeededAfterTransition
            || (signalRRegistration.BranchId <> BranchId.Empty
                && signalRRegistration.BranchId <> Current().BranchId))

    /// Reads the watched SignalR branch identity without exposing the mutable cell.
    let internal signalRBranchSubscriptionForWatchTests () = lock signalRRegistrationLock (fun () -> trustedSubscriptionOf signalRRegistration)

    /// Reads the whole SignalR registration state for Watch tests.
    let internal signalRRegistrationForWatchTests () = lock signalRRegistrationLock (fun () -> signalRRegistration)

    /// Replaces the SignalR registration in Watch tests with a completed one that trusts `parentBranchId`.
    let internal setSignalRBranchSubscriptionForWatchTests branchId parentBranchId =
        lock signalRRegistrationLock (fun () ->
            let generation = signalRRegistration.Generation + 1L

            signalRRegistration <-
                { newSignalRRegistration generation false with BranchId = branchId; RegistrationCompleted = true; TrustedParentBranchId = parentBranchId })

    /// Begins a test-controlled SignalR parent refresh for the current branch.
    let internal beginSignalRBranchSubscriptionRefreshForWatchTests () = beginSignalRBranchSubscriptionRefresh ()

    /// Attempts to commit a test-controlled SignalR parent refresh.
    let internal trySetSignalRBranchSubscriptionForWatchTests refreshAuthority parentBranchId = trySetSignalRBranchSubscription refreshAuthority parentBranchId

    /// Clears SignalR parent trust through the same transition path used by branch switch recovery.
    let internal clearSignalRBranchSubscriptionForTransitionForWatchTests () = clearSignalRBranchSubscriptionForTransition ()

    /// Ends the SignalR registration through the same path a lost hub connection uses.
    let internal invalidateSignalRRegistrationForConnectionLossForWatchTests () = invalidateSignalRRegistrationForConnectionLoss () |> ignore

    /// Reports whether transition recovery still owes a SignalR parent refresh attempt.
    let internal signalRBranchSubscriptionRefreshNeededForTransitionForWatchTests () = signalRBranchSubscriptionRefreshNeededForTransition ()

    /// Reports whether a SignalR automation event targets the parent branch Watch currently trusts.
    let internal signalRAutomationEventTargetsWatchedParentBranchForWatchTests targetBranchId =
        lock signalRRegistrationLock (fun () ->
            signalRRegistration.TrustedParentBranchId = targetBranchId
            && signalRRegistration.TrustedParentBranchId <> BranchId.Empty)

    /// Reports whether the SignalR trust snapshot still belongs to the branch about to mutate its working tree.
    let private signalRBranchSubscriptionStillTrusted trustedSubscription =
        lock signalRRegistrationLock (fun () -> trustedSubscriptionOf signalRRegistration = trustedSubscription)

    /// Installs the active SignalR parent-branch refresh operation used after branch identity changes.
    let private registerSignalRSubscriptionRefresh refresh =
        lock signalRSubscriptionRefreshLock (fun () -> refreshSignalRBranchSubscriptionsForTransitionCompletion <- refresh)

        { new IDisposable with
            member _.Dispose() = lock signalRSubscriptionRefreshLock (fun () -> refreshSignalRBranchSubscriptionsForTransitionCompletion <- fun () -> false)
        }

    /// Runs the current SignalR subscription refresh after transition identity reloads, and wakes current-branch cursor
    /// replay only when the refresh registered the current branch.
    /// When the refresh fails before a registration records its own outcome, the attempt is recorded for the generation
    /// that was current when it began, never for one that replaced it.
    let private refreshSignalRSubscriptionsAndReplayAfterTransitionCompletion () =
        let refresh = lock signalRSubscriptionRefreshLock (fun () -> refreshSignalRBranchSubscriptionsForTransitionCompletion)
        let generationBeforeRefresh = lock signalRRegistrationLock (fun () -> signalRRegistration.Generation)

        try
            if refresh () then
                requestCurrentBranchReplayAfterTransitionSubscriptionRefresh ()
        with _ ->
            completeSignalRBranchSubscriptionRefreshWithoutTrust generationBeforeRefresh
            reraise ()

    /// Refreshes SignalR branch groups after reconnect or branch transition recovery.
    /// Only a registration that registered the current branch, in the generation that is still current, counts as
    /// recovered, so cursor replay never starts after a deferred, invalidated, or replaced one.
    let private refreshSignalRSubscriptionsForActiveConnection (refresh: unit -> Task<Result<SignalRBranchRegistration, GraceError>>) =
        try
            match refresh().GetAwaiter().GetResult() with
            | Ok(Registered(generation, _)) when signalRRegistrationCompletedFor generation -> true
            | Ok(Registered(generation, _)) ->
                logToAnsiConsole
                    Colors.Important
                    $"Grace Watch did not count SignalR registration generation {generation} as recovered; a later registration or branch change replaced it."

                false
            | Ok(DeferredUntilReconnect _)
            | Ok(InvalidatedByBranchChange _) -> false
            | Error error ->
                logToAnsiConsole Colors.Error $"Failed to refresh SignalR parent branch subscription: {error.ToString()}"
                false
        with ex ->
            logToAnsiConsole
                Colors.Error
                $"Failed to refresh SignalR parent branch subscription; parent-triggered auto-rebase is disabled until the next successful registration: {ex.Message}."

            false

    /// Exposes SignalR reconnect refresh behavior to Watch tests without opening a HubConnection.
    let internal refreshSignalRSubscriptionsForActiveConnectionForWatchTests refresh = refreshSignalRSubscriptionsForActiveConnection refresh

    /// Runs cursor replay only after SignalR subscription recovery succeeds for the active connection.
    let private completeSignalRReconnectWithReplay refreshSignalRSubscriptions replayCurrentBranchReferences =
        task {
            if refreshSignalRSubscriptions () then
                do! replayCurrentBranchReferences ()
                return true
            else
                return false
        }

    /// Exposes SignalR reconnect ordering to Watch tests without opening a HubConnection.
    let internal completeSignalRReconnectWithReplayForWatchTests refreshSignalRSubscriptions replayCurrentBranchReferences =
        completeSignalRReconnectWithReplay refreshSignalRSubscriptions replayCurrentBranchReferences

    /// Wakes cursor replay only when the current generation's SignalR branch registration completed for the branch Watch is
    /// on now, and hands the replay that registration's generation and branch so it can check them again after it waits;
    /// otherwise the registration that later completes wakes replay itself.
    let private replayAfterCompletedBranchRegistration (replayCurrentBranchReferences: SignalRBranchSubscriptionRefreshAuthority -> Task<unit>) =
        match completedSignalRRegistrationWake () with
        | Some wake -> replayCurrentBranchReferences wake
        | None ->
            logToAnsiConsole Colors.Verbose "Grace Watch skipped cursor replay until SignalR branch registration completes for the current branch."
            Task.FromResult(())

    /// Wakes cursor replay for a live current-branch notification only when the registration completed for the current
    /// branch. Watch joins the current-branch group before the parent lookup and grant finish, so a notification can arrive
    /// mid-registration; the registration that completes then wakes replay itself.
    let private handleCurrentBranchReferenceNotification (replayCurrentBranchReferences: SignalRBranchSubscriptionRefreshAuthority -> Task<unit>) =
        replayAfterCompletedBranchRegistration replayCurrentBranchReferences

    /// Exposes the live current-branch notification handler to Watch tests.
    let internal handleCurrentBranchReferenceNotificationForWatchTests replayCurrentBranchReferences =
        handleCurrentBranchReferenceNotification replayCurrentBranchReferences

    /// Exposes the cursor-replay registration gate to Watch tests.
    let internal replayAfterCompletedBranchRegistrationForWatchTests replayCurrentBranchReferences =
        replayAfterCompletedBranchRegistration replayCurrentBranchReferences

    /// Installs the SignalR parent-branch refresh operation used by transition-completion tests.
    let internal setSignalRSubscriptionRefreshForWatchTests refresh =
        lock signalRSubscriptionRefreshLock (fun () -> refreshSignalRBranchSubscriptionsForTransitionCompletion <- refresh)

    /// Restores SignalR subscription refresh state after transition-completion tests.
    let internal resetSignalRSubscriptionRefreshForWatchTests () =
        lock signalRSubscriptionRefreshLock (fun () -> refreshSignalRBranchSubscriptionsForTransitionCompletion <- fun () -> false)
        clearSignalRBranchSubscription ()

    let private updateMarkerWatcherRebindLock = obj ()
    let mutable private rebindUpdateMarkerWatcherForTransitionCompletion = ignore
    let private branchTransitionCompletionProbeLock = obj ()
    let mutable private branchTransitionCompletionAfterRetireProbe = ignore
    let private previousBranchIpcDowngradeRetryProbeLock = obj ()
    let mutable private previousBranchIpcDowngradeRetryProbe = ignore

    /// Installs the active update-marker watcher retarget operation used after branch identity changes.
    let private registerUpdateMarkerWatcherRebind rebind =
        lock updateMarkerWatcherRebindLock (fun () -> rebindUpdateMarkerWatcherForTransitionCompletion <- rebind)

        { new IDisposable with
            member _.Dispose() = lock updateMarkerWatcherRebindLock (fun () -> rebindUpdateMarkerWatcherForTransitionCompletion <- ignore)
        }

    /// Runs the current update-marker watcher retarget operation after transition identity reloads.
    let private rebindUpdateMarkerWatcherAfterTransitionCompletion () =
        let rebind = lock updateMarkerWatcherRebindLock (fun () -> rebindUpdateMarkerWatcherForTransitionCompletion)
        rebind ()

    /// Installs the update-marker watcher retarget operation used by transition-completion tests.
    let internal setUpdateMarkerWatcherRebindForWatchTests rebind =
        lock updateMarkerWatcherRebindLock (fun () -> rebindUpdateMarkerWatcherForTransitionCompletion <- rebind)

    /// Restores the default no-op update-marker watcher retarget operation after transition-completion tests.
    let internal resetUpdateMarkerWatcherRebindForWatchTests () =
        lock updateMarkerWatcherRebindLock (fun () -> rebindUpdateMarkerWatcherForTransitionCompletion <- ignore)

    /// Runs the transition-boundary probe after old branch IPC retirement but before branch identity reload.
    let private runBranchTransitionCompletionAfterRetireProbe () =
        let probe = lock branchTransitionCompletionProbeLock (fun () -> branchTransitionCompletionAfterRetireProbe)
        probe ()

    /// Installs a transition-boundary probe used to prove publishers cannot race old branch IPC retirement.
    let internal setBranchTransitionCompletionAfterRetireProbeForWatchTests probe =
        lock branchTransitionCompletionProbeLock (fun () -> branchTransitionCompletionAfterRetireProbe <- probe)

    /// Restores the transition-boundary probe to the production no-op behavior after Watch tests.
    let internal resetBranchTransitionCompletionAfterRetireProbeForWatchTests () =
        lock branchTransitionCompletionProbeLock (fun () -> branchTransitionCompletionAfterRetireProbe <- ignore)

    /// Runs the current previous-branch IPC downgrade retry probe after a failed verification.
    let private runPreviousBranchIpcDowngradeRetryProbe () =
        let probe = lock previousBranchIpcDowngradeRetryProbeLock (fun () -> previousBranchIpcDowngradeRetryProbe)
        probe ()

    /// Installs a retry probe used to make previous-branch IPC downgrade verification deterministic in tests.
    let internal setPreviousBranchIpcDowngradeRetryProbeForWatchTests probe =
        lock previousBranchIpcDowngradeRetryProbeLock (fun () -> previousBranchIpcDowngradeRetryProbe <- probe)

    /// Restores the previous-branch IPC downgrade retry probe to the production no-op behavior after Watch tests.
    let internal resetPreviousBranchIpcDowngradeRetryProbeForWatchTests () =
        lock previousBranchIpcDowngradeRetryProbeLock (fun () -> previousBranchIpcDowngradeRetryProbe <- ignore)

    /// Removes stale source-branch Watch IPC before transition completion publishes under the target identity.
    let mutable private retirePreviousBranchWatchIpcForTransitionCompletion = fun previousIpcFileName -> File.Delete(previousIpcFileName)

    /// Installs the previous-branch IPC retirement operation used by transition-completion tests.
    let internal setRetirePreviousBranchWatchIpcForTransitionCompletionForWatchTests retirePreviousBranchIpc =
        retirePreviousBranchWatchIpcForTransitionCompletion <- retirePreviousBranchIpc

    /// Restores previous-branch IPC retirement to the production file-delete behavior after Watch tests.
    let internal resetRetirePreviousBranchWatchIpcForTransitionCompletionForWatchTests () =
        retirePreviousBranchWatchIpcForTransitionCompletion <- fun previousIpcFileName -> File.Delete(previousIpcFileName)

    /// Reloads repository configuration after another Grace process changes the current branch.
    let private reloadConfigurationForTransitionCompletion () =
        match tryReadWatchIgnoreSnapshot () with
        | Error error ->
            setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing
            invalidOp error
        | Ok snapshot ->
            resetConfiguration ()
            Current() |> ignore
            renewHeldConfigurationVersion ()
            clearShouldIgnoreCache ()
            activeWatchIgnoreSnapshot <- Some snapshot
            configureWatchPathComparisonForCurrentRepository ()

    let mutable private enumerateFilesForDirectoryUpload = fun directoryPath -> Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories)

    /// Checks whether a directory and each repository-relative ancestor remains eligible for watch indexing.
    let internal directoryAndAncestorsShouldNotBeIgnoredFrom root (directoryPath: string) =
        let rootDirectory = root |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator

        let normalizedDirectoryPath = directoryPath |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator

        let mutable eligible = isPathWithinDirectoryForWatch rootDirectory normalizedDirectoryPath
        let mutable currentDirectory = DirectoryInfo(normalizedDirectoryPath)

        while eligible
              && not (isNull currentDirectory)
              && not (currentDirectory.FullName.Equals(rootDirectory, watchPathComparison)) do
            if shouldNotIgnoreDirectoryForWatch currentDirectory.FullName then
                currentDirectory <- currentDirectory.Parent
            else
                eligible <- false

        eligible

    /// Stops the ancestor check at the active repository root.
    let private directoryAndAncestorsShouldNotBeIgnored path = directoryAndAncestorsShouldNotBeIgnoredFrom (Current().RootDirectory) path

    /// Enumerates directory-add candidates under an affected subtree while pruning ignored directory branches.
    let private enumerateDirectoriesForDirectoryStatusAddWithPruning directoryPath =
        seq {
            let pendingDirectories = Stack<string>()
            pendingDirectories.Push(directoryPath)

            while pendingDirectories.Count > 0 do
                let parentDirectory = pendingDirectories.Pop()

                for childDirectory in Directory.EnumerateDirectories(parentDirectory) do
                    if directoryAndAncestorsShouldNotBeIgnored childDirectory then
                        yield childDirectory
                        pendingDirectories.Push(childDirectory)
        }

    let mutable private enumerateDirectoriesForDirectoryStatusAdd = enumerateDirectoriesForDirectoryStatusAddWithPruning

    /// Records an uploaded file generation until the matching status boundary accounts for that exact observation.
    let private addProcessedFileRelativePathPendingStatus (processedFile: ProcessedFileStatusSnapshot) =
        lock processedFileRelativePathsPendingStatusLock (fun () ->
            let normalizedRelativePath = normalizeRelativePath processedFile.RelativePath

            let alreadyRecorded =
                processedFileRelativePathsPendingStatus
                |> Seq.exists (fun existing ->
                    existing.Generation = processedFile.Generation
                    && String.Equals(normalizeRelativePath existing.RelativePath, normalizedRelativePath, watchPathComparison))

            if not alreadyRecorded then
                processedFileRelativePathsPendingStatus.Add(processedFile))

    /// Captures uploaded watch paths that still need status application.
    let private processedFileRelativePathsPendingStatusSnapshot () =
        lock processedFileRelativePathsPendingStatusLock (fun () -> processedFileRelativePathsPendingStatus.ToList())

    /// Indexes the completed snapshot once so both cleanup steps match the same generation and normalized path.
    let private completedFileStatusGenerations (processedFiles: List<ProcessedFileStatusSnapshot>) =
        let pathComparer = stringComparerForWatchPathComparison watchPathComparison

        // Watch assigns a new generation to each observation. Only normalize paths when generations match.
        let comparer =
            { new IEqualityComparer<struct (int64 * string)> with
                member _.Equals(struct (generation, path), struct (otherGeneration, otherPath)) =
                    generation = otherGeneration
                    && pathComparer.Equals(normalizeRelativePath path, normalizeRelativePath otherPath)

                member _.GetHashCode(struct (generation, _)) = generation.GetHashCode()
            }

        let completed = HashSet<_>(processedFiles.Count, comparer)

        for processedFile in processedFiles do
            completed.Add(struct (processedFile.Generation, processedFile.RelativePath))
            |> ignore

        completed

    /// Clears only uploaded file generations whose matching status boundary has completed or transferred responsibility.
    let private clearProcessedFileRelativePathsPendingStatus (completed: HashSet<struct (int64 * string)>) =
        lock processedFileRelativePathsPendingStatusLock (fun () ->
            if completed.Count > 0 then
                processedFileRelativePathsPendingStatus.RemoveAll(fun existing -> completed.Contains(struct (existing.Generation, existing.RelativePath)))
                |> ignore)

    /// Clears every processed generation for paths whose upload proof was invalidated before a status boundary.
    let private clearProcessedFileRelativePathsPendingStatusForPaths (relativePaths: seq<RelativePath>) =
        let normalizedRelativePaths = relativePaths |> Seq.map normalizeRelativePath |> Seq.toArray

        lock processedFileRelativePathsPendingStatusLock (fun () ->
            processedFileRelativePathsPendingStatus.RemoveAll(fun existing ->
                normalizedRelativePaths
                |> Array.exists (fun relativePath -> String.Equals(normalizeRelativePath existing.RelativePath, relativePath, watchPathComparison)))
            |> ignore)

    /// Reads tracked deleted path kind data needed by the CLI workflow.
    let private readTrackedDeletedPathKind (relativePath: string) =
        try
            let status =
                if graceStatusHasChanged || graceStatus.Index.Count = 0 then
                    let refreshedStatus = readGraceStatusFileForDeletedPathClassification().GetAwaiter().GetResult()

                    graceStatus <- refreshedStatus
                    refreshedStatus
                else
                    graceStatus

            trackedDeletedPathKind status relativePath
        with _ ->
            DeletedPathStatusUnavailable

    /// Classifies one raw callback path from current filesystem shape or trusted tracked delete evidence.
    let private classifyRawLocalObservation (fallbackKind: WatchObservationKind) (fullPath: string) =
        match fallbackKind with
        | Deleted ->
            match classifyRepositoryPathForWatch RepositoryPathKind.RemovalReconciliationPath fullPath with
            | RepositoryPathClassification.Eligible ->
                let pathKind =
                    match repositoryRelativePath fullPath with
                    | Some relativePath -> relativePath |> readTrackedDeletedPathKind |> repositoryPathKindForDeletedPath
                    | None -> RepositoryPathKind.UnknownPath

                classifyRepositoryPathForWatch pathKind fullPath
            | classification -> classification
        | _ when Directory.Exists(fullPath) -> classifyRepositoryPathForWatch RepositoryPathKind.DirectoryPath fullPath
        | _ when File.Exists(fullPath) -> classifyRepositoryPathForWatch RepositoryPathKind.FilePath fullPath
        | _ -> classifyRepositoryPathForWatch RepositoryPathKind.UnknownPath fullPath

    /// Reports whether a marker completion instant is recent enough to suppress delayed Watch callbacks.
    let private isRecentGraceUpdateMarkerCompletion completedUtc =
        completedUtc <> DateTime.MinValue
        && DateTime.UtcNow - completedUtc <= graceUpdateMarkerDeletedObservationWindow

    /// Reads the switch-owned completion instant that should govern delayed Watch callback suppression.
    let private tryRecentGraceUpdateMarkerCompletedUtc () =
        let recordedUtc =
            lock graceUpdateMarkerDeletionLock (fun () ->
                let cutoffUtc = DateTime.UtcNow - graceUpdateMarkerDeletedObservationWindow

                recentGraceUpdateMarkerCompletedUtc.RemoveAll(fun completedUtc -> completedUtc < cutoffUtc)
                |> ignore

                recentGraceUpdateMarkerCompletedUtc |> Seq.sortDescending |> Seq.tryHead)

        let currentSidecarUtc =
            match tryReadGraceUpdateMarkerCompletion () with
            | Some(_, completedUtc) when
                isRecentGraceUpdateMarkerCompletion completedUtc
                && currentUpdateMarkerMatchesCompletedSidecar completedUtc
                ->
                Some completedUtc
            | _ -> None

        match currentSidecarUtc, recordedUtc with
        | Some currentCompletedUtc, Some recordedCompletedUtc when isRecentGraceUpdateMarkerCompletion recordedCompletedUtc ->
            Some(max currentCompletedUtc recordedCompletedUtc)
        | Some currentCompletedUtc, _ -> Some currentCompletedUtc
        | None, Some recordedCompletedUtc when isRecentGraceUpdateMarkerCompletion recordedCompletedUtc -> Some recordedCompletedUtc
        | None, _ -> None

    /// Reports whether a missing path is already absent from the post-switch GraceStatus snapshot.
    let private completedSwitchRemovedPathFromGraceStatus fullPath =
        match repositoryRelativePath fullPath with
        | None -> false
        | Some relativePath ->
            try
                let completedStatus = readGraceStatusFileForDeletedPathClassification().GetAwaiter().GetResult()

                match trackedDeletedPathKind completedStatus relativePath with
                | DeletedPathKindUnknown -> true
                | DeletedFile
                | DeletedDirectory
                | DeletedPathStatusUnavailable -> false
            with _ ->
                false

    /// Reports whether an existing path belongs to the post-switch GraceStatus snapshot.
    let private completedSwitchTracksExistingPathFromGraceStatus fullPath =
        match repositoryRelativePath fullPath with
        | None -> false
        | Some relativePath ->
            try
                let completedStatus = readGraceStatusFileForDeletedPathClassification().GetAwaiter().GetResult()

                match trackedDeletedPathKind completedStatus relativePath with
                | DeletedFile -> File.Exists fullPath
                | DeletedDirectory -> Directory.Exists fullPath
                | DeletedPathKindUnknown
                | DeletedPathStatusUnavailable -> false
            with _ ->
                false

    /// Identifies delayed callbacks for writes that completed while a Grace update marker was still present.
    let private isDelayedGraceOwnedFileObservation fullPath observedAt =
        match tryRecentGraceUpdateMarkerCompletedUtc () with
        | None -> false
        | Some markerCompletedUtc when observedAt < markerCompletedUtc -> false
        | Some markerCompletedUtc when not (File.Exists fullPath) && not (Directory.Exists fullPath) -> completedSwitchRemovedPathFromGraceStatus fullPath
        | Some markerCompletedUtc ->
            completedSwitchTracksExistingPathFromGraceStatus fullPath
            && (try
                    let lastWriteTimeUtc =
                        if File.Exists fullPath then
                            File.GetLastWriteTimeUtc(fullPath)
                        else
                            Directory.GetLastWriteTimeUtc(fullPath)

                    lastWriteTimeUtc <= markerCompletedUtc
                with
                | :? IOException -> false
                | :? UnauthorizedAccessException -> false)

    /// Coordinates set grace status for watch tests behavior for this CLI command path.
    let internal setGraceStatusForWatchTests status =
        graceStatus <- status

        if not (hasWatchObservationRootIdentity status) then
            clearPublishedWatchObservationScope ()

    /// Replaces Watch's cached directory identity set after a trusted GraceStatus reload.
    let internal updateGraceStatusDirectoryIds (status: GraceStatus) = graceStatusDirectoryIds <- status.Index.Keys.ToHashSet()
    /// Reads the in-memory Grace Status snapshot so transition-publication tests can prove state isolation.
    let internal graceStatusForWatchTests () = graceStatus
    /// Reads the in-memory Grace Status directory identities so transition-publication tests can prove state isolation.
    let internal graceStatusDirectoryIdsForWatchTests () = graceStatusDirectoryIds

    /// Checks whether set grace status has changed for watch tests is true for the parsed command input.
    let internal setGraceStatusHasChangedForWatchTests hasChanged =
        if hasChanged then
            Interlocked.Increment(&graceStatusRefreshGeneration) |> ignore

            graceStatusHasChanged <- true
        else
            Interlocked.Exchange(&graceStatusRefreshGeneration, 0L) |> ignore

            graceStatusHasChanged <- false

    /// Coordinates set read grace status file for watch tests behavior for this CLI command path.
    let internal setReadGraceStatusFileForWatchTests readStatusFile =
        readGraceStatusFileForDeletedPathClassification <- readStatusFile
        readGraceStatusFileForTransitionCompletion <- readStatusFile

    /// Sets the Grace Status reader used by pending-work transition tests.
    let internal setReadGraceStatusFileForPendingWorkTransitionForWatchTests readStatusFile = readGraceStatusFileForPendingWorkTransition <- readStatusFile
    /// Sets the Grace Status reader used by branch-transition completion tests.
    let internal setReadGraceStatusFileForTransitionCompletionForWatchTests readStatusFile = readGraceStatusFileForTransitionCompletion <- readStatusFile
    /// Reads set enumerate files for directory upload for watch tests data needed by the command workflow without changing remote state.
    let internal setEnumerateFilesForDirectoryUploadForWatchTests enumerateFiles = enumerateFilesForDirectoryUpload <- enumerateFiles

    /// Coordinates set watch path comparison for watch tests behavior for this CLI command path.
    let internal setWatchPathComparisonForWatchTests comparison =
        watchPathComparison <- comparison
        watchPathComparisonOverride <- Some comparison
        ensureObservedGraceUpdateMarkerPathComparer ()
        configureLocalObservationCandidateScheduler TimeSpan.Zero

    /// Installs the repository case-sensitivity detector used by watch tests.
    let internal setRepositoryPathCaseInsensitiveLookupForWatchTests detector =
        repositoryPathCaseInsensitiveLookupForWatch <- detector
        watchPathComparisonConfiguredRoot <- None

    /// Finds the tracked file entry that owns a repository-relative path in GraceStatus.
    let private tryFindTrackedFile (status: GraceStatus) (relativePath: RelativePath) = tryFindTrackedFileWithComparison watchPathComparison status relativePath

    /// Checks whether GraceStatus already tracks a repository-relative file path.
    let private isTrackedFile (status: GraceStatus) (relativePath: RelativePath) = tryFindTrackedFile status relativePath |> Option.isSome

    /// Checks whether GraceStatus already tracks a repository-relative directory path.
    let private isTrackedDirectory (status: GraceStatus) (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath

        status.Index.Values
        |> Seq.exists (fun directoryVersion -> String.Equals(normalizeRelativePath directoryVersion.RelativePath, normalizedRelativePath, watchPathComparison))

    /// Finds the tracked directory entry that owns a repository-relative path in GraceStatus.
    let private tryFindTrackedDirectory (status: GraceStatus) (relativePath: RelativePath) =
        tryFindTrackedDirectoryWithComparison watchPathComparison status relativePath

    /// Uses the longest tracked ancestor casing before status application performs exact path lookups.
    let private canonicalizeTrackedAncestorCasing (status: GraceStatus) (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath
        let segments = normalizedRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
        let mutable canonicalRelativePath = relativePath
        let mutable foundTrackedAncestor = false

        if segments.Length > 0 then
            for prefixLength in segments.Length .. -1 .. 1 do
                if not foundTrackedAncestor then
                    let ancestorRelativePath = RelativePath(String.Join("/", segments[0 .. prefixLength - 1]))

                    match tryFindTrackedDirectory status ancestorRelativePath with
                    | Some trackedAncestorDirectory ->
                        let trackedAncestorPath = normalizeRelativePath trackedAncestorDirectory.RelativePath

                        let canonicalPath =
                            if prefixLength = segments.Length then
                                trackedAncestorPath
                            else
                                let suffixPath = String.Join("/", segments[prefixLength..])
                                $"{trackedAncestorPath}/{suffixPath}"

                        canonicalRelativePath <- RelativePath canonicalPath
                        foundTrackedAncestor <- true
                    | None -> ()

        canonicalRelativePath

    /// Checks whether the uploaded file identity would change the tracked GraceStatus file content.
    let private uploadedFileContentChanged (trackedFile: LocalFileVersion) (uploadedFile: FileVersion) =
        uploadedFile.Sha256Hash <> trackedFile.Sha256Hash
        || (trackedFile.Blake3Hash <> Blake3Hash String.Empty
            && uploadedFile.Blake3Hash <> trackedFile.Blake3Hash)

    /// Describes the final filesystem kind for a path when event-derived status work is applied.
    type private FinalPathKind =
        | FinalPathMissing
        | FinalPathFile
        | FinalPathDirectory

    let mutable private fileExistsForWatchFinalPath = File.Exists
    let mutable private directoryExistsForWatchFinalPath = Directory.Exists

    /// Classifies the filesystem object currently occupying a final Watch path before recovery selects file-upload behavior.
    let private finalPathKindForFullPath fullPath =
        if fileExistsForWatchFinalPath fullPath then FinalPathFile
        elif directoryExistsForWatchFinalPath fullPath then FinalPathDirectory
        else FinalPathMissing

    /// Reads the final filesystem kind for a repository-relative path.
    let private finalPathKind (relativePath: RelativePath) =
        let fullPath = Path.Combine(Current().RootDirectory, $"{relativePath}")

        finalPathKindForFullPath fullPath

    /// Installs final path existence readers used by watch classification tests.
    let internal setFinalPathExistsForWatchTests fileExists directoryExists =
        fileExistsForWatchFinalPath <- fileExists
        directoryExistsForWatchFinalPath <- directoryExists

    /// Checks whether final path state still has the same kind as a delete difference.
    let private finalPathMatchesEntryType entryType relativePath =
        match entryType, finalPathKind relativePath with
        | FileSystemEntryType.File, FinalPathFile -> true
        | FileSystemEntryType.Directory, FinalPathDirectory -> true
        | _ -> false

    /// Checks whether a repository-relative path is inside a directory trigger.
    let private isPathUnderDirectoryTrigger (directoryRelativePath: RelativePath) (candidateRelativePath: RelativePath) =
        let normalizedDirectoryPath = normalizeRelativePath directoryRelativePath |> fun path -> path.TrimEnd('/')

        let normalizedCandidatePath = normalizeRelativePath candidateRelativePath

        normalizedCandidatePath.StartsWith(normalizedDirectoryPath + "/", watchPathComparison)

    /// Resolves a repository-relative directory through the active worktree path policy without changing production filesystem detection.
    let private tryResolveDirectoryUsingWatchPathComparison (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath
        let segments = normalizedRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
        let mutable currentDirectory = Path.GetFullPath(Current().RootDirectory)
        let mutable exists = Directory.Exists(currentDirectory)
        let mutable index = 0

        while exists && index < segments.Length do
            let matchingDirectory =
                Directory.EnumerateDirectories(currentDirectory)
                |> Seq.tryFind (fun candidate -> String.Equals(Path.GetFileName(candidate), segments[index], watchPathComparison))

            match matchingDirectory with
            | Some directory ->
                currentDirectory <- directory
                index <- index + 1
            | None -> exists <- false

        if exists && index = segments.Length then Some currentDirectory else None

    /// Checks directory existence using the active watch path comparison so case-insensitive event paths still match disk.
    let private directoryExistsUsingWatchPathComparison (relativePath: RelativePath) = tryResolveDirectoryUsingWatchPathComparison relativePath |> Option.isSome

    /// Exposes active-policy directory resolution for host-independent Watch path-comparison tests.
    let internal directoryExistsUsingWatchPathComparisonForWatchTests relativePath = directoryExistsUsingWatchPathComparison relativePath

    /// Describes whether a completed upload can be matched against the current final path content.
    type private UploadedFinalFileVersionResolution =
        | UploadedFinalFileVersionFound of FileVersion
        | UploadedFinalFileVersionUnavailable
        | UploadedFinalFileVersionUnmatched
        | UploadedFinalFileVersionMissing

    let mutable private createLocalFileVersionForWatchStatus = createLocalFileVersion

    /// Finds the uploaded identity that matches the final file content for a processed watch path.
    let private tryFindUploadedFinalFileVersion (relativePath: RelativePath) =
        task {
            let fullPath = Path.Combine(Current().RootDirectory, $"{relativePath}")

            if File.Exists(fullPath) then
                match! createLocalFileVersionForWatchStatus (FileInfo(fullPath)) with
                | Some localFileVersion ->
                    let identity = (localFileVersion.RelativePath, localFileVersion.Sha256Hash, localFileVersion.Blake3Hash)
                    let mutable uploadedFileVersion = Unchecked.defaultof<FileVersion>

                    if uploadedFileVersions.TryGetValue(identity, &uploadedFileVersion) then
                        return UploadedFinalFileVersionFound uploadedFileVersion
                    else
                        return UploadedFinalFileVersionUnmatched
                | None -> return UploadedFinalFileVersionUnavailable
            else
                return UploadedFinalFileVersionMissing
        }

    /// Installs the local file-version reader used by watch status derivation tests.
    let internal setCreateLocalFileVersionForWatchTests createLocalFileVersionClient = createLocalFileVersionForWatchStatus <- createLocalFileVersionClient

    /// Lists untracked directory add differences through the selected repository-relative path segment.
    let private deriveDirectoryAddDifferencesThroughSegment (status: GraceStatus) (relativePath: RelativePath) lastSegmentIndex =
        let differences = List<FileSystemDifference>()
        let normalizedRelativePath = normalizeRelativePath relativePath
        let segments = normalizedRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)

        if segments.Length > 0 && lastSegmentIndex >= 0 then
            for index in 0 .. min lastSegmentIndex (segments.Length - 1) do
                let parentRelativePath = RelativePath(String.Join("/", segments[0..index]))
                let parentDifferenceRelativePath = canonicalizeTrackedAncestorCasing status parentRelativePath

                let alreadyAdded =
                    differences
                    |> Seq.exists (fun difference ->
                        difference.FileSystemEntryType = FileSystemEntryType.Directory
                        && difference.DifferenceType = Add
                        && String.Equals(
                            normalizeRelativePath difference.RelativePath,
                            normalizeRelativePath parentDifferenceRelativePath,
                            watchPathComparison
                        ))

                if
                    not alreadyAdded
                    && not (isTrackedDirectory status parentDifferenceRelativePath)
                    && directoryExistsUsingWatchPathComparison parentDifferenceRelativePath
                then
                    differences.Add(FileSystemDifference.Create Add FileSystemEntryType.Directory parentDifferenceRelativePath)

        differences

    /// Lists missing parent directories that must be added before a new uploaded file can link into GraceStatus.
    let private deriveParentDirectoryAddDifferences (status: GraceStatus) (relativePath: RelativePath) =
        let segmentCount = (normalizeRelativePath relativePath).Split('/', StringSplitOptions.RemoveEmptyEntries).Length

        deriveDirectoryAddDifferencesThroughSegment status relativePath (segmentCount - 2)

    /// Lists new non-ignored directories under the observed directory without scanning outside that subtree.
    let private tryDeriveDirectorySubtreeAddDifferences (status: GraceStatus) (directoryPath: string) =
        let differences = List<FileSystemDifference>()

        /// Adds one directory add difference when GraceStatus does not already track the final path.
        let addDirectoryDifference fullPath =
            match repositoryRelativePath fullPath with
            | Some relativePath ->
                let canonicalRelativePath = RelativePath relativePath |> canonicalizeTrackedAncestorCasing status

                let segmentCount = (normalizeRelativePath canonicalRelativePath).Split('/', StringSplitOptions.RemoveEmptyEntries).Length

                let directoryAddDifferences = deriveDirectoryAddDifferencesThroughSegment status canonicalRelativePath (segmentCount - 1)

                for directoryAddDifference in directoryAddDifferences do
                    let directoryDifferenceFullPath = Path.Combine(Current().RootDirectory, normalizeRelativePath directoryAddDifference.RelativePath)

                    let alreadyAdded =
                        differences
                        |> Seq.exists (fun difference ->
                            difference.FileSystemEntryType = FileSystemEntryType.Directory
                            && difference.DifferenceType = Add
                            && String.Equals(
                                normalizeRelativePath difference.RelativePath,
                                normalizeRelativePath directoryAddDifference.RelativePath,
                                watchPathComparison
                            ))

                    if
                        not alreadyAdded
                        && directoryAndAncestorsShouldNotBeIgnored directoryDifferenceFullPath
                    then
                        differences.Add(directoryAddDifference)
            | None -> ()

        if
            Directory.Exists(directoryPath)
            && directoryAndAncestorsShouldNotBeIgnored directoryPath
        then
            try
                addDirectoryDifference directoryPath

                for childDirectoryPath in enumerateDirectoriesForDirectoryStatusAdd directoryPath do
                    if shouldNotIgnoreDirectoryForWatch childDirectoryPath then
                        addDirectoryDifference childDirectoryPath

                differences, true
            with ex ->
                logToAnsiConsole
                    Colors.Error
                    $"Unable to enumerate directory subtree {directoryPath}; status update will retry after directory adds can be queued. {ex.Message}"

                differences, false
        else
            differences, true

    /// Finds the first tracked file for each resolved path within one batch of completed uploads.
    let private createUploadedFileLookup (status: GraceStatus) =
        let comparison = watchPathComparison
        let versions = lazy status.Index.Values
        let fileCount = lazy (versions.Value |> Seq.sumBy (fun version -> version.Files.Count))
        let mutable filesExamined = 0L

        // Each status read supplies fresh file lists. Keep the first equivalent path in the same order as the scan.
        let filesByPath =
            lazy
                let files = Dictionary<string, LocalFileVersion>(fileCount.Value, stringComparerForWatchPathComparison comparison)

                for version in versions.Value do
                    for file in version.Files do
                        files.TryAdd(normalizeRelativePath file.RelativePath, file) |> ignore

                files

        fun relativePath ->
            // A final-file read can resume under a different path comparison policy.
            let activeComparison = watchPathComparison

            if activeComparison <> comparison then
                tryFindTrackedFileWithComparison activeComparison status relativePath
            else
                let path = normalizeRelativePath relativePath

                // Skip counting on the first lookup. Early hits can stay cheap even in a large batch.
                // Build the index once earlier lookups have examined the equivalent of three full scans.
                if not versions.IsValueCreated || filesExamined < 3L * int64 fileCount.Value then
                    let matches = Predicate<LocalFileVersion>(fun file -> String.Equals(normalizeRelativePath file.RelativePath, path, comparison))

                    versions.Value
                    |> Seq.tryPick (fun version ->
                        let files = version.Files
                        let index = files.FindIndex(matches)
                        filesExamined <- filesExamined + int64 (if index < 0 then files.Count else index + 1)
                        if index < 0 then None else Some files[index])
                else
                    match filesByPath.Value.TryGetValue(path) with
                    | true, file -> Some file
                    | false, _ -> None

    /// Derives add and change differences from uploads already completed by the watch loop.
    let private deriveUploadedFileDifferences (status: GraceStatus) (processedFilePaths: seq<RelativePath>) =
        task {
            let differences = List<FileSystemDifference>()
            let unresolvedFilePaths = List<RelativePath>()
            let findTrackedFile = createUploadedFileLookup status

            for relativePath in processedFilePaths |> distinctNormalizedRelativePathsForWatch do
                match! tryFindUploadedFinalFileVersion relativePath with
                | UploadedFinalFileVersionFound uploadedFileVersion ->
                    match findTrackedFile uploadedFileVersion.RelativePath with
                    | Some trackedFile when uploadedFileContentChanged trackedFile uploadedFileVersion ->
                        recordUploadedFileVersionForCanonicalPath trackedFile.RelativePath uploadedFileVersion
                        differences.Add(FileSystemDifference.Create Change FileSystemEntryType.File trackedFile.RelativePath)
                    | Some _ -> ()
                    | None ->
                        differences.AddRange(deriveParentDirectoryAddDifferences status uploadedFileVersion.RelativePath)
                        let addRelativePath = canonicalizeTrackedAncestorCasing status uploadedFileVersion.RelativePath
                        recordUploadedFileVersionForCanonicalPath addRelativePath uploadedFileVersion
                        differences.Add(FileSystemDifference.Create Add FileSystemEntryType.File addRelativePath)
                | UploadedFinalFileVersionUnavailable
                | UploadedFinalFileVersionUnmatched -> unresolvedFilePaths.Add(relativePath)
                | UploadedFinalFileVersionMissing -> ()

            return differences, unresolvedFilePaths
        }

    /// Resolves only the requested spellings against one GraceStatus snapshot, in the order Watch encounters them.
    let private indexTrackedDeletePaths (status: GraceStatus) (paths: string array) =
        let comparer = stringComparerForWatchPathComparison watchPathComparison
        let first = Dictionary<string, (FileSystemEntryType * RelativePath) option>(paths.Length, comparer)
        let exact = Dictionary<string, (FileSystemEntryType * RelativePath) option>(paths.Length, StringComparer.Ordinal)

        for path in paths do
            first[path] <- None
            exact[path] <- None

        let mutable remaining = exact.Count

        /// Keep the first compatible match and the first exact match, retaining the original tracked path for disk checks.
        let remember entryType relativePath =
            let key = normalizeRelativePath relativePath

            match first.TryGetValue(key) with
            | false, _ -> ()
            | true, Some(FileSystemEntryType.File, _) when entryType = FileSystemEntryType.Directory -> ()
            | true, previous ->
                let tracked = Some(entryType, relativePath)

                if previous.IsNone then
                    first[key] <- tracked

                match exact.TryGetValue(key) with
                | true, None ->
                    exact[key] <- tracked
                    remaining <- remaining - 1
                | _ -> ()

        // A file wins even over an exact directory match. Stop early when every spelling has an exact file.
        let directories = status.Index.Values
        use iterator = directories.GetEnumerator()

        while remaining > 0 && iterator.MoveNext() do
            let files = iterator.Current.Files
            let mutable i = 0

            while remaining > 0 && i < files.Count do
                remember FileSystemEntryType.File files[i].RelativePath
                i <- i + 1

        if remaining > 0 then
            for directory in directories do
                remember FileSystemEntryType.Directory directory.RelativePath

        fun path -> exact[path] |> Option.orElse first[path]

    /// Check the current kind for every tracked trigger, including repeated events whose disk state may have changed.
    let private deriveDeleteDifferences (status: GraceStatus) (statusTriggerSnapshot: StatusUpdateTriggerSnapshot array) =
        let differences = List<FileSystemDifference>()

        if statusTriggerSnapshot.Length > 0 then
            let paths =
                statusTriggerSnapshot
                |> Array.map (fun trigger -> normalizeRelativePath trigger.RelativePath)

            let tryFindTrackedPath = indexTrackedDeletePaths status paths

            for path in paths do
                match tryFindTrackedPath path with
                | Some(entryType, relativePath) when not (finalPathMatchesEntryType entryType relativePath) ->
                    differences.Add(FileSystemDifference.Create Delete entryType relativePath)
                | _ -> ()

        differences

    /// Models the differences that can be applied and the queued work they resolve.
    type private StatusDifferencesForApply = { Applicable: List<FileSystemDifference>; Resolved: List<FileSystemDifference> }

    /// Returns the root BLAKE3 hash that durable Watch journal identity expects for replay.
    let private rootDirectoryBlake3HashForWatchJournal (status: GraceStatus) =
        let mutable rootDirectoryVersion = LocalDirectoryVersion.Default

        if status.Index.TryGetValue(status.RootDirectoryId, &rootDirectoryVersion) then
            rootDirectoryVersion.Blake3Hash
        elif not (String.IsNullOrWhiteSpace(string status.RootDirectoryBlake3Hash)) then
            status.RootDirectoryBlake3Hash
        else
            Blake3Hash String.Empty

    /// Captures the current repository identity that makes normalized Watch journal rows replayable.
    let private currentWatchJournalScope (status: GraceStatus) : Grace.CLI.LocalStateDb.WatchJournalScope =
        {
            RepositoryId = Current().RepositoryId
            BranchId = Current().BranchId
            WorkspaceRoot = Path.GetFullPath(Current().RootDirectory)
            WatchRoot = Path.GetFullPath(Current().RootDirectory)
            PathComparison = watchPathComparison
            RootDirectoryId = status.RootDirectoryId
            RootDirectorySha256Hash = status.RootDirectorySha256Hash
            RootDirectoryBlake3Hash = rootDirectoryBlake3HashForWatchJournal status
            WatchMode = "repository-root"
        }

    /// Persists a terminal Watch boundary diagnostic without creating replayable local work.
    let private recordWatchBoundaryDiagnostic eventType message =
        try
            (recordWatchLifecycleEventForWatch (
                { Scope = currentWatchJournalScope graceStatus; EventType = eventType; Message = message }: Grace.CLI.LocalStateDb.WatchLifecycleEvent
            ))
                .GetAwaiter()
                .GetResult()
        with ex ->
            logToAnsiConsole Colors.Error $"Grace Watch could not record boundary diagnostic: {ex.Message}"

    /// Converts an already-normalized status difference into the replay payload owned by the local Watch journal.
    let private journalObservationForDifference (difference: FileSystemDifference) : Grace.CLI.LocalStateDb.WatchJournalObservation =
        {
            Scope = currentWatchJournalScope graceStatus
            DifferenceType = difference.DifferenceType
            EntryType = difference.FileSystemEntryType
            RelativePath = difference.RelativePath
        }

    /// Checks whether a pending uploaded file difference must be dropped because final path state no longer has a file.
    let private isStaleUploadedFileDifference (difference: FileSystemDifference) =
        difference.FileSystemEntryType = FileSystemEntryType.File
        && (difference.DifferenceType = Add || difference.DifferenceType = Change)
        && finalPathKind difference.RelativePath <> FinalPathFile

    /// Checks whether a pending parent directory add no longer exists in final path state.
    let private isStaleParentDirectoryAddDifference (difference: FileSystemDifference) =
        difference.FileSystemEntryType = FileSystemEntryType.Directory
        && difference.DifferenceType = Add
        && not (directoryExistsUsingWatchPathComparison difference.RelativePath)

    /// Checks whether a queued directory add was already incorporated by a fresher GraceStatus snapshot.
    let private isAlreadyTrackedDirectoryAddDifference (status: GraceStatus) (difference: FileSystemDifference) =
        difference.FileSystemEntryType = FileSystemEntryType.Directory
        && difference.DifferenceType = Add
        && isTrackedDirectory status difference.RelativePath

    /// Checks whether a status-only trigger covers the same path as a pending file difference.
    let private hasMatchingStatusTrigger (statusTriggerSnapshot: StatusUpdateTriggerSnapshot array) (difference: FileSystemDifference) =
        statusTriggerSnapshot
        |> Array.exists (fun statusTrigger ->
            String.Equals(normalizeRelativePath statusTrigger.RelativePath, normalizeRelativePath difference.RelativePath, watchPathComparison))

    /// Checks whether a status-only directory trigger covers a pending file difference.
    let private hasContainingStatusTrigger (statusTriggerSnapshot: StatusUpdateTriggerSnapshot array) (difference: FileSystemDifference) =
        statusTriggerSnapshot
        |> Array.exists (fun statusTrigger -> isPathUnderDirectoryTrigger (RelativePath statusTrigger.RelativePath) difference.RelativePath)

    /// Checks whether a completed file upload already waits for status application on this path.
    let private hasProcessedFileRelativePath (processedRelativePaths: List<RelativePath>) (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath

        processedRelativePaths
        |> Seq.exists (fun processedPath -> String.Equals(normalizeRelativePath processedPath, normalizedRelativePath, watchPathComparison))

    /// Checks whether startup recovery already owns the stale delete decision for this path.
    let private hasMatchingStartupFileDeleteDifference (startupPendingDifferences: List<FileSystemDifference>) (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath

        startupPendingDifferences
        |> Seq.exists (fun difference ->
            difference.DifferenceType = DifferenceType.Delete
            && difference.FileSystemEntryType = FileSystemEntryType.File
            && String.Equals(normalizeRelativePath difference.RelativePath, normalizedRelativePath, watchPathComparison))

    /// Finds the GraceStatus file entry represented by a status-only trigger.
    let private tryFindTrackedFileForStatusTrigger (status: GraceStatus) (relativePath: RelativePath) =
        match tryFindTrackedFileWithComparison StringComparison.Ordinal status relativePath with
        | Some exactTrackedFile -> Some exactTrackedFile
        | None -> tryFindTrackedFileWithComparison watchPathComparison status relativePath

    /// Checks whether a stale delete trigger's final file content differs from GraceStatus.
    let private finalFileContentChangedFromTrackedStatus (status: GraceStatus) (relativePath: RelativePath) =
        task {
            match tryFindTrackedFileForStatusTrigger status relativePath with
            | Some trackedFile when finalPathMatchesEntryType FileSystemEntryType.File relativePath ->
                let fullPath = Path.Combine(Current().RootDirectory, $"{relativePath}")

                match! createLocalFileVersionForWatchStatus (FileInfo(fullPath)) with
                | Some finalFileVersion -> return uploadedFileContentChanged trackedFile finalFileVersion.ToFileVersion
                | None -> return false
            | _ -> return false
        }

    /// Records a delete-triggered cancellation that may need the final file re-uploaded if the delete proves stale.
    let private addCanceledFileUploadDeleteRelativePath (relativePath: RelativePath) =
        lock canceledFileUploadDeleteRelativePathsLock (fun () ->
            let normalizedRelativePath = normalizeRelativePath relativePath

            let alreadyRecorded =
                canceledFileUploadDeleteRelativePaths
                |> Seq.exists (fun existing -> String.Equals(normalizeRelativePath existing, normalizedRelativePath, watchPathComparison))

            if not alreadyRecorded then
                canceledFileUploadDeleteRelativePaths.Add(relativePath))

    /// Captures delete-triggered upload cancellations waiting for final path resolution.
    let private canceledFileUploadDeleteRelativePathsSnapshot () =
        lock canceledFileUploadDeleteRelativePathsLock (fun () -> canceledFileUploadDeleteRelativePaths.ToList())

    /// Clears delete-triggered upload cancellations after they are requeued or their status trigger drains.
    let private clearCanceledFileUploadDeleteRelativePaths (relativePaths: seq<RelativePath>) =
        lock canceledFileUploadDeleteRelativePathsLock (fun () ->
            for relativePath in relativePaths do
                let normalizedRelativePath = normalizeRelativePath relativePath

                canceledFileUploadDeleteRelativePaths.RemoveAll(fun existing ->
                    String.Equals(normalizeRelativePath existing, normalizedRelativePath, watchPathComparison))
                |> ignore)

    /// Removes stale differences when final path state proves newer same-path work superseded them.
    let private splitApplicableStatusDifferences
        (status: GraceStatus)
        (statusTriggerSnapshot: StatusUpdateTriggerSnapshot array)
        (differences: List<FileSystemDifference>)
        =
        let applicable = List<FileSystemDifference>()
        let resolved = List<FileSystemDifference>()

        for difference in differences do
            if
                difference.DifferenceType = Delete
                && finalPathMatchesEntryType difference.FileSystemEntryType difference.RelativePath
            then
                resolved.Add(difference)
            elif
                isStaleUploadedFileDifference difference
                && (hasMatchingStatusTrigger statusTriggerSnapshot difference
                    || hasContainingStatusTrigger statusTriggerSnapshot difference)
            then
                resolved.Add(difference)
            elif isStaleParentDirectoryAddDifference difference then
                resolved.Add(difference)
            elif isAlreadyTrackedDirectoryAddDifference status difference then
                resolved.Add(difference)
            else
                applicable.Add(difference)
                resolved.Add(difference)

        { Applicable = applicable; Resolved = resolved }

    /// Checks a deleted path against the shared classifier while preserving status-unavailable recovery behavior.
    let private shouldIgnoreDeletedPath (pathKind: DeletedPathKind) (fullPath: string) =
        classifyRepositoryPathForWatch (repositoryPathKindForDeletedPath pathKind) fullPath
        <> Eligible

    /// Queues an eligible deletion under its repository-relative spelling.
    let internal enqueueStatusUpdateTriggerFrom root fullPath =
        match repositoryRelativePathFrom root fullPath with
        | Some relativePath when
            not
            <| shouldIgnoreDeletedPath (readTrackedDeletedPathKind relativePath) fullPath
            ->
            let generation = Interlocked.Increment(&statusUpdateTriggerGeneration)

            statusUpdateTriggers.AddOrUpdate(relativePath, generation, (fun _ _ -> generation))
            |> ignore

            true
        | _ -> false

    /// Queues a deletion for the active repository.
    let private enqueueStatusUpdateTrigger fullPath = enqueueStatusUpdateTriggerFrom (Current().RootDirectory) fullPath

    /// Compares pending file work scopes, using stored repository and branch names only when their accepted identifiers were absent.
    let private pendingFileWorkMatchesScope (acceptedPendingFile: PendingFileWorkSnapshot) (candidatePendingFile: PendingFileWorkSnapshot) =
        let repositoryMatches =
            if acceptedPendingFile.RepositoryId <> RepositoryId.Empty then
                acceptedPendingFile.RepositoryId = candidatePendingFile.RepositoryId
            else
                String.Equals(acceptedPendingFile.RepositoryName, candidatePendingFile.RepositoryName, StringComparison.Ordinal)

        let branchMatches =
            if acceptedPendingFile.BranchId <> BranchId.Empty then
                acceptedPendingFile.BranchId = candidatePendingFile.BranchId
            else
                String.Equals(acceptedPendingFile.BranchName, candidatePendingFile.BranchName, StringComparison.Ordinal)

        repositoryMatches
        && branchMatches
        && String.Equals(acceptedPendingFile.RootDirectory, candidatePendingFile.RootDirectory, watchPathComparison)

    /// Tests whether queued file work still belongs to the repository, branch, and root that accepted its due local observation.
    let private pendingFileWorkMatchesCurrentScope (pendingFile: PendingFileWorkSnapshot) =
        let currentScope =
            { pendingFile with
                RepositoryId = Current().RepositoryId
                RepositoryName = Current().RepositoryName
                BranchId = Current().BranchId
                BranchName = Current().BranchName
                RootDirectory = Current().RootDirectory |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator
            }

        pendingFileWorkMatchesScope pendingFile currentScope

    /// Checks whether an incomplete directory inspection still belongs to the repository, branch, and root that accepted it.
    let private pendingDirectoryWorkMatchesCurrentScope (pendingDirectory: PendingDirectoryWorkSnapshot) =
        let current = Current()

        let repositoryMatches =
            if pendingDirectory.RepositoryId <> RepositoryId.Empty then
                pendingDirectory.RepositoryId = current.RepositoryId
            else
                String.Equals(pendingDirectory.RepositoryName, current.RepositoryName, StringComparison.Ordinal)

        let branchMatches =
            if pendingDirectory.BranchId <> BranchId.Empty then
                pendingDirectory.BranchId = current.BranchId
            else
                String.Equals(pendingDirectory.BranchName, current.BranchName, StringComparison.Ordinal)

        repositoryMatches
        && branchMatches
        && String.Equals(pendingDirectory.RootDirectory, current.RootDirectory |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator, watchPathComparison)

    /// Converts accepted file work to the relative path owned by its recorded repository root.
    let private relativePathForPendingFileWork (pendingFile: PendingFileWorkSnapshot) =
        Path.GetRelativePath(pendingFile.RootDirectory, pendingFile.FullPath)
        |> RelativePath
        |> normalizeRelativePath
        |> RelativePath

    /// Keeps the newest accepted file state until a status boundary proves that state accounted for.
    let private retainFileRecoveryEvidence (pendingFile: PendingFileWorkSnapshot) =
        if pendingFileWorkMatchesCurrentScope pendingFile then
            fileRecoveryEvidence.AddOrUpdate(
                pendingFile.FullPath,
                pendingFile,
                (fun _ existing -> if pendingFile.Generation >= existing.Generation then pendingFile else existing)
            )
            |> ignore

    /// Captures retained queue entries before confidence loss removes the untrusted incremental scheduler state.
    let private retainFileRecoveryEvidenceFromPendingWork retainPendingFile =
        for pendingFile in filesToProcess.Values do
            if retainPendingFile pendingFile then
                retainFileRecoveryEvidence pendingFile

    /// Retires evidence only for file states whose matching status paths reached a trusted terminal boundary.
    let private retireFileRecoveryEvidenceForPaths (relativePaths: seq<RelativePath>) =
        let normalizedRelativePaths = relativePaths |> Seq.map normalizeRelativePath |> Seq.toArray
        let retainedEvidence = fileRecoveryEvidence.ToArray()
        let pathIndex = indexRetirementPaths normalizedRelativePaths retainedEvidence.Length

        for evidence in retainedEvidence do
            let evidenceRelativePath = relativePathForPendingFileWork evidence.Value

            if
                pendingFileWorkMatchesCurrentScope evidence.Value
                && matchesRetirementPath normalizedRelativePaths pathIndex evidenceRelativePath
            then
                let mutable retiredEvidence = Unchecked.defaultof<PendingFileWorkSnapshot>

                fileRecoveryEvidence.TryRemove(evidence.Key, &retiredEvidence) |> ignore

    /// Retires only the recovery evidence generation that a completed file status boundary actually accounted for.
    let private retireFileRecoveryEvidenceForProcessedStatusFiles (completed: HashSet<struct (int64 * string)>) =
        for evidence in fileRecoveryEvidence.ToArray() do
            let evidenceRelativePath = relativePathForPendingFileWork evidence.Value
            let accountedFor = completed.Contains(struct (evidence.Value.Generation, evidenceRelativePath))

            if pendingFileWorkMatchesCurrentScope evidence.Value && accountedFor then
                (fileRecoveryEvidence :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Remove(KeyValuePair(evidence.Key, evidence.Value))
                |> ignore

    /// Removes stale-scope recovery state for a path after an upload completes outside its accepted branch and root scope.
    let private discardStaleFileRecoveryStateForScopeChangedPath (pendingFile: PendingFileWorkSnapshot) =
        let staleRelativePath = relativePathForPendingFileWork pendingFile

        for evidence in fileRecoveryEvidence.ToArray() do
            let evidenceRelativePath = relativePathForPendingFileWork evidence.Value

            if
                not (pendingFileWorkMatchesCurrentScope evidence.Value)
                && String.Equals(normalizeRelativePath evidenceRelativePath, normalizeRelativePath staleRelativePath, watchPathComparison)
            then
                let mutable discardedEvidence = Unchecked.defaultof<PendingFileWorkSnapshot>

                fileRecoveryEvidence.TryRemove(evidence.Key, &discardedEvidence) |> ignore

        // Uploaded identities are not scope-tagged, so retire every identity for this path before the new scope can reuse it.
        removeUploadedFileVersionsForPaths [ staleRelativePath ]

    /// Lists retained current-scope evidence for deterministic recovery lifecycle tests.
    let internal fileRecoveryEvidencePathsForWatchTests () =
        fileRecoveryEvidence.Values
        |> Seq.map (fun pendingFile -> pendingFile.FullPath)
        |> Seq.sort
        |> Seq.toArray

    /// Captures one already accepted pending file as recovery evidence for deterministic trusted-boundary tests.
    let internal retainAcceptedFileRecoveryEvidenceForWatchTests fullPath =
        let mutable pendingFile = Unchecked.defaultof<PendingFileWorkSnapshot>

        if filesToProcess.TryGetValue(fullPath, &pendingFile) then
            retainFileRecoveryEvidence pendingFile
            fileRecoveryEvidence.ContainsKey(fullPath)
        else
            false

    /// Gives a path the one spelling used as a key in filesToProcess and fileRecoveryEvidence, so a file reached through
    /// its own event, a directory listing or a repository-relative path is one entry. Casing is left alone.
    let private fileWorkPath (path: string) = Path.GetFullPath(path, Path.GetFullPath(Current().RootDirectory))

    /// Queues one file for upload, replacing any entry already queued for the same path, unless Watch ignores the file.
    let private enqueueFileUpload path =
        let fullPath = fileWorkPath path
        let shouldIgnore = shouldIgnoreFileForWatch fullPath

        if not shouldIgnore then
            let generation = Interlocked.Increment(&fileUploadWorkGeneration)

            let pendingFileWork =
                {
                    FullPath = fullPath
                    Generation = generation
                    RepositoryId = Current().RepositoryId
                    RepositoryName = Current().RepositoryName
                    BranchId = Current().BranchId
                    BranchName = Current().BranchName
                    RootDirectory = Path.GetFullPath(Current().RootDirectory) |> Path.TrimEndingDirectorySeparator
                    StabilizationAttempts = 0
                    RetryNotBeforeUtc = stableFileIdentityNowForWatch ()
                }

            filesToProcess.AddOrUpdate(
                fullPath,
                pendingFileWork,
                (fun _ existingPendingFile ->
                    if pendingFileWorkMatchesScope existingPendingFile pendingFileWork then
                        { pendingFileWork with
                            StabilizationAttempts = existingPendingFile.StabilizationAttempts
                            RetryNotBeforeUtc = existingPendingFile.RetryNotBeforeUtc
                        }
                    else
                        pendingFileWork)
            )
            |> ignore

            true
        else
            false

    /// Retains a final directory inspection that could not enumerate every required status or file descendant yet.
    let private enqueueDirectoryUploadRetry directoryPath =
        if
            Directory.Exists(directoryPath)
            && shouldNotIgnoreDirectoryForWatch directoryPath
        then
            let generation = Interlocked.Increment(&directoryWorkGeneration)

            let pendingDirectory =
                {
                    FullPath = directoryPath
                    Generation = generation
                    RepositoryId = Current().RepositoryId
                    RepositoryName = Current().RepositoryName
                    BranchId = Current().BranchId
                    BranchName = Current().BranchName
                    RootDirectory = Current().RootDirectory |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator
                }

            directoriesToProcess.AddOrUpdate(
                directoryPath,
                pendingDirectory,
                (fun _ existing ->
                    if pendingDirectory.Generation >= existing.Generation then
                        pendingDirectory
                    else
                        existing)
            )
            |> ignore

    /// Queues every non-ignored file under a directory and reports whether enumeration reached a durable answer.
    let private tryEnqueueDirectoryContentsForUpload directoryPath =
        if
            Directory.Exists(directoryPath)
            && shouldNotIgnoreDirectoryForWatch directoryPath
        then
            try
                for filePath in enumerateFilesForDirectoryUpload directoryPath do
                    enqueueFileUpload filePath |> ignore

                true
            with ex ->
                logToAnsiConsole
                    Colors.Error
                    $"Unable to enumerate renamed directory {directoryPath}; status update will retry after file uploads can be queued. {ex.Message}"

                false
        else
            true

    /// Requeues uploaded paths whose final content could not be matched while the final file still exists.
    let private reenqueueUnresolvedUploadedFinalFileVersions (relativePaths: seq<RelativePath>) =
        let requeuedRelativePaths = List<RelativePath>()

        for relativePath in relativePaths |> distinctNormalizedRelativePathsForWatch do
            let fullPath = Path.Combine(Current().RootDirectory, $"{relativePath}")

            if
                finalPathMatchesEntryType FileSystemEntryType.File relativePath
                && File.Exists(fullPath)
                && enqueueFileUpload fullPath
            then
                requeuedRelativePaths.Add(relativePath)

        requeuedRelativePaths

    /// Requeues uploads when stale delete triggers resolve to live final file or directory content.
    let private reenqueueUploadsForResolvedDeletes
        (status: GraceStatus)
        (statusTriggerSnapshot: StatusUpdateTriggerSnapshot array)
        (canceledRelativePaths: List<RelativePath>)
        (processedRelativePaths: List<RelativePath>)
        (startupPendingDifferences: List<FileSystemDifference>)
        =
        task {
            let requeuedRelativePaths = List<RelativePath>()
            let mutable index = 0

            while index < statusTriggerSnapshot.Length do
                let statusTrigger = statusTriggerSnapshot[index]
                let relativePath = RelativePath statusTrigger.RelativePath

                if not (hasProcessedFileRelativePath processedRelativePaths relativePath) then
                    let uploadWasCanceled =
                        canceledRelativePaths
                        |> Seq.exists (fun canceledPath ->
                            String.Equals(normalizeRelativePath canceledPath, normalizeRelativePath relativePath, watchPathComparison))

                    let! finalFileContentChanged =
                        if
                            uploadWasCanceled
                            || hasMatchingStartupFileDeleteDifference startupPendingDifferences relativePath
                        then
                            Task.FromResult(false)
                        else
                            finalFileContentChangedFromTrackedStatus status relativePath

                    if
                        (uploadWasCanceled || finalFileContentChanged)
                        && finalPathMatchesEntryType FileSystemEntryType.File relativePath
                    then
                        let fullPath = Path.Combine(Current().RootDirectory, $"{relativePath}")

                        if enqueueFileUpload fullPath then
                            requeuedRelativePaths.Add(relativePath)
                    elif
                        uploadWasCanceled
                        && finalPathMatchesEntryType FileSystemEntryType.Directory relativePath
                    then
                        let fullPath = Path.Combine(Current().RootDirectory, $"{relativePath}")

                        if tryEnqueueDirectoryContentsForUpload fullPath then
                            requeuedRelativePaths.Add(relativePath)
                        else
                            enqueueDirectoryUploadRetry fullPath
                            requeuedRelativePaths.Add(relativePath)

                index <- index + 1

            clearCanceledFileUploadDeleteRelativePaths requeuedRelativePaths
            return requeuedRelativePaths
        }

    /// Reads remove pending file upload data needed by the command workflow without changing remote state.
    let private removePendingFileUpload filePath =
        let mutable pendingFile = Unchecked.defaultof<PendingFileWorkSnapshot>

        filesToProcess.TryRemove(fileWorkPath filePath, &pendingFile)

    /// Cancels pending upload work covered by a delete or rename-old path before status observes the disappearance.
    let private cancelPendingUploadsForDeletedPath fullPath =
        let mutable canceledFileUpload = false
        let normalizedFullPath = Path.TrimEndingDirectorySeparator(fileWorkPath fullPath)

        let fullPathPrefix = normalizedFullPath + string Path.DirectorySeparatorChar

        for queuedFile in filesToProcess.Keys.ToArray() do
            if
                (queuedFile.Equals(normalizedFullPath, watchPathComparison)
                 || queuedFile.StartsWith(fullPathPrefix, watchPathComparison))
                && removePendingFileUpload queuedFile
            then
                canceledFileUpload <- true

        canceledFileUpload

    /// Retires same-path file stabilization and status evidence when final-state inspection proves the path is now a directory.
    let private transferFileWorkToDirectoryProcessing directoryPath =
        removePendingFileUpload directoryPath |> ignore

        match repositoryRelativePath directoryPath with
        | Some relativePath ->
            let directoryRelativePath = RelativePath relativePath
            let mutable removedRecoveryEvidence = Unchecked.defaultof<PendingFileWorkSnapshot>

            fileRecoveryEvidence.TryRemove(fileWorkPath directoryPath, &removedRecoveryEvidence)
            |> ignore

            clearProcessedFileRelativePathsPendingStatusForPaths [ directoryRelativePath ]
            clearCanceledFileUploadDeleteRelativePaths [ directoryRelativePath ]
            removeUploadedFileVersionsForPaths [ directoryRelativePath ]
        | None -> ()

    /// Checks whether two status differences represent the same repository path observation.
    let private statusDifferenceMatches (left: FileSystemDifference) (right: FileSystemDifference) =
        left.DifferenceType = right.DifferenceType
        && left.FileSystemEntryType = right.FileSystemEntryType
        && String.Equals(normalizeRelativePath left.RelativePath, normalizeRelativePath right.RelativePath, watchPathComparison)

    /// Records an already-derived filesystem difference so status application can retry without duplicating work.
    let private addPendingStatusDifference (difference: FileSystemDifference) =
        lock pendingStatusDifferencesLock (fun () ->
            if
                not
                <| pendingStatusDifferences.Exists(fun existing -> statusDifferenceMatches existing difference)
            then
                pendingStatusDifferences.Add(difference))

    /// Builds the stable key used to pair a startup-replayed difference with its existing journal sequence.
    let private pendingStatusDifferenceReplayKey (difference: FileSystemDifference) =
        $"{getDiscriminatedUnionCaseName difference.DifferenceType}|{getDiscriminatedUnionCaseName difference.FileSystemEntryType}|{normalizeRelativePath difference.RelativePath}"

    /// Rebuilds the replay sequence dictionary when repository path comparison changes.
    let private ensureStartupReplaySequenceComparer () =
        let desiredComparer = stringComparerForWatchPathComparison watchPathComparison

        if not (obj.ReferenceEquals(pendingStatusDifferenceReplaySequences.Comparer, desiredComparer)) then
            let replacement = Dictionary<string, Queue<int64>>(desiredComparer)

            for pair in pendingStatusDifferenceReplaySequences do
                replacement[pair.Key] <- Queue<int64>(pair.Value)

            pendingStatusDifferenceReplaySequences <- replacement

    /// Records one replay sequence and optionally queues its difference for startup status application.
    let private recordStartupReplaySequence queueDifference sequence (difference: FileSystemDifference) =
        lock pendingStatusDifferencesLock (fun () ->
            ensureStartupReplaySequenceComparer ()

            if queueDifference then
                addPendingStatusDifference difference

            let key = pendingStatusDifferenceReplayKey difference
            let mutable queue = Unchecked.defaultof<Queue<int64>>

            if not (pendingStatusDifferenceReplaySequences.TryGetValue(key, &queue)) then
                queue <- Queue<int64>()
                pendingStatusDifferenceReplaySequences.Add(key, queue)

            queue.Enqueue(sequence))

    /// Queues one startup-replayed difference without creating a duplicate durable journal row.
    let private addStartupReplayedStatusDifference sequence (difference: FileSystemDifference) = recordStartupReplaySequence true sequence difference

    /// Remembers a row appended during deferred replay so the next retry does not append it again.
    let private rememberDeferredStartupReplaySequence sequence (difference: FileSystemDifference) = recordStartupReplaySequence false sequence difference

    /// Reads the existing startup replay sequences for a difference that should not be appended again.
    let private startupReplaySequencesForDifference (difference: FileSystemDifference) =
        lock pendingStatusDifferencesLock (fun () ->
            ensureStartupReplaySequenceComparer ()
            let key = pendingStatusDifferenceReplayKey difference
            let mutable queue = Unchecked.defaultof<Queue<int64>>

            if
                pendingStatusDifferenceReplaySequences.TryGetValue(key, &queue)
                && queue.Count > 0
            then
                queue.ToArray()
            else
                Array.empty<int64>)

    /// Reads the first existing startup replay sequence for tests that assert duplicate append prevention.
    let private tryPeekStartupReplaySequence (difference: FileSystemDifference) =
        match startupReplaySequencesForDifference difference with
        | [||] -> None
        | sequences -> Some sequences[0]

    /// Reports the replay sequence queued for a difference in startup recovery tests.
    let internal tryPeekStartupReplaySequenceForWatchTests difference = tryPeekStartupReplaySequence difference

    /// Reads the replay sequences represented by differences that reached a durable terminal outcome.
    let private startupReplaySequencesForTerminalDifferences (differences: seq<FileSystemDifference>) =
        differences |> Seq.collect startupReplaySequencesForDifference |> Seq.toArray

    /// Removes replay metadata for one pending difference and returns the durable rows it represented.
    let private takeStartupReplaySequencesForDifference (difference: FileSystemDifference) =
        let key = pendingStatusDifferenceReplayKey difference
        let mutable queue = Unchecked.defaultof<Queue<int64>>

        if pendingStatusDifferenceReplaySequences.TryGetValue(key, &queue) then
            pendingStatusDifferenceReplaySequences.Remove(key) |> ignore

            queue.ToArray()
        else
            Array.empty<int64>

    /// Removes replay metadata for one pending difference after it has reached a terminal local outcome.
    let private clearStartupReplaySequenceForDifference (difference: FileSystemDifference) = takeStartupReplaySequencesForDifference difference |> ignore

    /// Consumes replay sequence metadata only after the corresponding pending status difference is cleared.
    let private clearStartupReplaySequences (differences: seq<FileSystemDifference>) =
        lock pendingStatusDifferencesLock (fun () ->
            ensureStartupReplaySequenceComparer ()

            for difference in differences do
                clearStartupReplaySequenceForDifference difference)

    /// Reads the GraceStatus snapshot that authorizes a bounded directory inspection, refusing to derive additions from an unavailable status.
    let private readGraceStatusForDirectoryAddClassification () =
        if (not graceStatusHasChanged) && graceStatus.Index.Count > 0 then
            Some graceStatus
        else
            try
                let refreshedStatus = (readGraceStatusFileForDeletedPathClassification ()).GetAwaiter().GetResult()

                graceStatus <- refreshedStatus
                Some refreshedStatus
            with ex ->
                logToAnsiConsole Colors.Important $"Grace Watch deferred directory inspection because current Grace Status could not be read: {ex.Message}"

                None

    /// Finds the first untracked directory below the tracked tree that bounds an observed directory's affected subtree.
    let private affectedDirectorySubtreeRoot (status: GraceStatus) fullPath =
        match repositoryRelativePath fullPath with
        | Some relativePath ->
            let segments = (normalizeRelativePath (RelativePath relativePath)).Split('/', StringSplitOptions.RemoveEmptyEntries)

            let mutable subtreeRoot = fullPath
            let mutable foundUntrackedAncestor = false

            for segmentIndex in 0 .. segments.Length - 1 do
                if not foundUntrackedAncestor then
                    let candidateRelativePath =
                        RelativePath(String.Join("/", segments[0..segmentIndex]))
                        |> canonicalizeTrackedAncestorCasing status

                    let candidatePath = Path.Combine(Current().RootDirectory, normalizeRelativePath candidateRelativePath)

                    if
                        not (isTrackedDirectory status candidateRelativePath)
                        && Directory.Exists(candidatePath)
                        && directoryAndAncestorsShouldNotBeIgnored candidatePath
                    then
                        subtreeRoot <- candidatePath
                        foundUntrackedAncestor <- true

            subtreeRoot
        | None -> fullPath

    /// Queues directory add differences and reports whether final-state inspection must enumerate the affected subtree.
    let private tryEnqueueDirectoryStatusAdds fullPath =
        match readGraceStatusForDirectoryAddClassification () with
        | Some status ->
            match repositoryRelativePath fullPath with
            | Some relativePath ->
                let finalDirectoryRelativePath = RelativePath relativePath

                let replacedTrackedFile = tryFindTrackedFile status finalDirectoryRelativePath

                match replacedTrackedFile with
                | Some trackedFile -> addPendingStatusDifference (FileSystemDifference.Create Delete FileSystemEntryType.File trackedFile.RelativePath)
                | None -> ()

                let subtreeRoot = affectedDirectorySubtreeRoot status fullPath
                let directoryAddDifferences, completedEnumeration = tryDeriveDirectorySubtreeAddDifferences status subtreeRoot

                for difference in directoryAddDifferences do
                    addPendingStatusDifference difference

                directoryAddDifferences.Count > 0 || replacedTrackedFile.IsSome, completedEnumeration, true, subtreeRoot
            | None -> false, true, false, fullPath
        | None -> false, false, false, fullPath

    /// Queues the final directory state and all retained descendants, transferring stale same-path file work before bounded enumeration.
    let private enqueueFinalDirectoryWork fullPath =
        transferFileWorkToDirectoryProcessing fullPath

        let directoryStatusAddQueued, directoryStatusEnumerationComplete, requiresSubtreeEnumeration, subtreeRoot = tryEnqueueDirectoryStatusAdds fullPath

        let fileUploadWorkCountBefore = filesToProcess.Count

        let fileUploadEnumerationComplete =
            if directoryStatusEnumerationComplete && requiresSubtreeEnumeration then
                tryEnqueueDirectoryContentsForUpload subtreeRoot
            else
                directoryStatusEnumerationComplete

        if not directoryStatusEnumerationComplete || not fileUploadEnumerationComplete then
            enqueueDirectoryUploadRetry subtreeRoot

        directoryStatusAddQueued
        || filesToProcess.Count > fileUploadWorkCountBefore
        || not directoryStatusEnumerationComplete
        || not fileUploadEnumerationComplete

    /// Captures the already-derived differences waiting for the shared status-application path.
    let private pendingStatusDifferencesSnapshot () = lock pendingStatusDifferencesLock (fun () -> pendingStatusDifferences.ToList())

    /// Checks whether any pre-derived filesystem differences still need status application.
    let private hasPendingStatusDifferences () = lock pendingStatusDifferencesLock (fun () -> pendingStatusDifferences.Count > 0)

    /// Clears only the differences that a successful status update already applied.
    let private clearPendingStatusDifferences (differences: List<FileSystemDifference>) =
        lock pendingStatusDifferencesLock (fun () ->
            for difference in differences do
                pendingStatusDifferences.Remove(difference) |> ignore

            ())

    /// Clears pre-derived differences when tests reset watch module state.
    let private clearPendingStatusDifferencesForTests () = lock pendingStatusDifferencesLock (fun () -> pendingStatusDifferences.Clear())

    /// Records one pending observation as quarantined so confidence recovery never replays it implicitly.
    let private quarantineWatchObservation reason observationKind path =
        Interlocked.Increment(&quarantinedWatchObservationCount) |> ignore

        logToAnsiConsole Colors.Verbose $"Grace Watch quarantined {observationKind} observation for {path}: {reason}."

    /// Moves queued Watch observations out of the trusted incremental path after confidence is lost, retaining only file snapshots whose final bytes still belong to the active recovery scope.
    let private quarantinePendingWatchWork reason retainPendingFile =
        let mutable quarantinedCount = 0
        let mutable removedPendingFile = Unchecked.defaultof<PendingFileWorkSnapshot>
        let mutable removedPendingDirectory = Unchecked.defaultof<PendingDirectoryWorkSnapshot>
        let mutable triggerGeneration = 0L
        let discardedEvidenceRelativePaths = List<RelativePath>()

        for pendingFile in filesToProcess.ToArray() do
            if
                not (retainPendingFile pendingFile.Value)
                && filesToProcess.TryRemove(pendingFile.Key, &removedPendingFile)
            then
                quarantineWatchObservation reason "file" pendingFile.Key
                quarantinedCount <- quarantinedCount + 1

        for evidence in fileRecoveryEvidence.ToArray() do
            if
                not (retainPendingFile evidence.Value)
                && fileRecoveryEvidence.TryRemove(evidence.Key, &removedPendingFile)
            then
                discardedEvidenceRelativePaths.Add(relativePathForPendingFileWork evidence.Value)
                quarantineWatchObservation reason "file-recovery-evidence" evidence.Key
                quarantinedCount <- quarantinedCount + 1

        for pendingDirectory in directoriesToProcess.ToArray() do
            if directoriesToProcess.TryRemove(pendingDirectory.Key, &removedPendingDirectory) then
                quarantineWatchObservation reason "directory" pendingDirectory.Key
                quarantinedCount <- quarantinedCount + 1

        for pendingTrigger in statusUpdateTriggers.ToArray() do
            if statusUpdateTriggers.TryRemove(pendingTrigger.Key, &triggerGeneration) then
                quarantineWatchObservation reason "status-trigger" pendingTrigger.Key
                quarantinedCount <- quarantinedCount + 1

        let pendingDifferences, startupReplaySequencesToQuarantine =
            lock pendingStatusDifferencesLock (fun () ->
                ensureStartupReplaySequenceComparer ()
                let snapshot = pendingStatusDifferences.ToArray()
                let replaySequences = ResizeArray<int64>()

                for pendingDifference in snapshot do
                    replaySequences.AddRange(takeStartupReplaySequencesForDifference pendingDifference)

                pendingStatusDifferences.Clear()
                snapshot, replaySequences.ToArray())

        for pendingDifference in pendingDifferences do
            quarantineWatchObservation reason "status-difference" $"{pendingDifference.RelativePath}"
            quarantinedCount <- quarantinedCount + 1

        let startupReplayRowsDurablyTerminal =
            if startupReplaySequencesToQuarantine.Length > 0 then
                try
                    let advancedThrough =
                        (quarantineWatchJournalSequencesForWatch startupReplaySequencesToQuarantine $"confidence loss discarded startup replay work: {reason}")
                            .GetAwaiter()
                            .GetResult()

                    logToAnsiConsole
                        Colors.Verbose
                        $"Grace Watch durably quarantined {startupReplaySequencesToQuarantine.Length} startup replay journal rows through applied boundary {advancedThrough} after confidence loss."

                    true
                with ex ->
                    logToAnsiConsole
                        Colors.Error
                        $"Grace Watch could not durably quarantine startup replay journal rows after confidence loss; Watch will remain suspended so the old startup replay sequence cannot block later applied-boundary advancement silently: {ex.Message}."

                    false
            else
                true

        if discardedEvidenceRelativePaths.Count > 0 then
            removeUploadedFileVersionsForPaths discardedEvidenceRelativePaths

        lock processedFileRelativePathsPendingStatusLock (fun () -> processedFileRelativePathsPendingStatus.Clear())
        lock canceledFileUploadDeleteRelativePathsLock (fun () -> canceledFileUploadDeleteRelativePaths.Clear())

        if quarantinedCount > 0 then
            logToAnsiConsole Colors.Important $"Grace Watch quarantined {quarantinedCount} pending observations after confidence loss: {reason}."

        startupReplayRowsDurablyTerminal

    /// Requeues evidence whose final bytes cannot yet prove the uploaded state still matches before scan-derived recovery runs.
    let private recoveryEvidenceReadyForResyncScan () =
        task {
            let mutable readyForScan = true

            for evidence in fileRecoveryEvidence.ToArray() do
                let pendingFile = evidence.Value

                if not (pendingFileWorkMatchesCurrentScope pendingFile) then
                    let mutable discardedEvidence = Unchecked.defaultof<PendingFileWorkSnapshot>

                    if fileRecoveryEvidence.TryRemove(evidence.Key, &discardedEvidence) then
                        removeUploadedFileVersionsForPaths [ relativePathForPendingFileWork pendingFile ]
                        quarantineWatchObservation "recovery evidence scope changed before scan" "file-recovery-evidence" evidence.Key
                elif filesToProcess.ContainsKey(pendingFile.FullPath) then
                    readyForScan <- false
                else
                    match! tryFindUploadedFinalFileVersion (relativePathForPendingFileWork pendingFile) with
                    | UploadedFinalFileVersionFound _
                    | UploadedFinalFileVersionMissing -> ()
                    | UploadedFinalFileVersionUnavailable
                    | UploadedFinalFileVersionUnmatched ->
                        filesToProcess.TryAdd(pendingFile.FullPath, pendingFile) |> ignore

                        readyForScan <- false

            return readyForScan
        }

    /// Reads the active explicit-resync attempt token used to reject stale recovery side effects.
    let private currentGraceWatchResyncAttempt () = Volatile.Read(&graceWatchResyncGeneration)

    /// Reports whether an explicit resync scan must run before incremental observation application resumes.
    let private isGraceWatchResyncPending () = currentGraceWatchResyncAttempt () <> 0L

    /// Reports whether an explicit resync scan is pending for Watch confidence-boundary tests.
    let internal isGraceWatchResyncPendingForWatchTests () = isGraceWatchResyncPending ()

    /// Reports whether an in-flight resync attempt still owns the recovery boundary.
    let private isGraceWatchResyncAttemptCurrent attempt = attempt <> 0L && currentGraceWatchResyncAttempt () = attempt

    /// Reports whether an in-flight resync attempt may still apply recovery side effects.
    let private isGraceWatchResyncAttemptActive attempt =
        isGraceWatchResyncAttemptCurrent attempt
        && currentGraceWatchRuntimeMode () = GraceWatchRuntimeMode.Resynchronizing

    let mutable private statusSideEffectTrustPredicate = fun () -> true

    let mutable private beforeWatchStatusCommitProbe = fun () -> ()

    /// Overrides the local status-commit interleaving probe for deterministic generation handoff tests.
    let internal setBeforeWatchStatusCommitProbeForWatchTests probe = beforeWatchStatusCommitProbe <- probe

    /// Restores the local status-commit interleaving probe after deterministic generation handoff tests.
    let internal resetBeforeWatchStatusCommitProbeForWatchTests () = beforeWatchStatusCommitProbe <- fun () -> ()

    /// Reports whether Watch still trusts the current status update enough to write remote or local side effects.
    let private statusSideEffectsStillTrusted () = statusSideEffectTrustPredicate ()

    /// Reports the active status side-effect trust state for Watch confidence-boundary tests.
    let internal statusSideEffectsStillTrustedForWatchTests () = statusSideEffectsStillTrusted ()

    /// Runs status application with a confidence predicate that can be rechecked between side effects.
    let private runWithStatusSideEffectTrustPredicate predicate operation =
        task {
            let previousPredicate = statusSideEffectTrustPredicate
            statusSideEffectTrustPredicate <- predicate

            try
                return! operation ()
            finally
                statusSideEffectTrustPredicate <- previousPredicate
        }

    /// Stops status application before a side effect when Watch lost the confidence boundary for this update.
    let private statusSideEffectStillAllowed sideEffectName =
        let allowed = statusSideEffectsStillTrusted ()

        if not allowed then
            logToAnsiConsole Colors.Important $"Grace Watch skipped {sideEffectName} because confidence was lost before status side effects completed."

        allowed

    /// Clears the pending resync request once scan-derived status has reached the durable boundary.
    let private clearGraceWatchResyncPending () = Volatile.Write(&graceWatchResyncGeneration, 0L)

    /// Clears a specific resync attempt without losing a newer confidence-loss request.
    let private tryClearGraceWatchResyncAttempt attempt = Interlocked.CompareExchange(&graceWatchResyncGeneration, 0L, attempt) = attempt

    let private graceWatchResyncTransitionLock = obj ()

    // Each new resync starts without a delay, including when a retired generation number is reused.
    let mutable private resyncSaveRetry: (int * DateTime) option = None

    /// The last upload may already exist on the server. Keep its links and status together.
    type internal PendingWatchUpload =
        {
            Scope: Grace.CLI.LocalStateDb.WatchJournalScope
            Contents: Set<RelativePath * Sha256Hash * Blake3Hash>
            Batch: RebuiltDirectoryVersions * DirectoryVersion array
        }

    let mutable private pendingResyncUpload: PendingWatchUpload option = None

    /// Consume the batch once. Only another failed upload can put it back.
    let private takePendingUpload attempt =
        lock graceWatchResyncTransitionLock (fun () ->
            if isGraceWatchResyncAttemptActive attempt then
                let batch = pendingResyncUpload
                pendingResyncUpload <- None
                batch
            else
                None)

    /// Keeps timer ticks from repeating the scan before the next Save is due.
    let private resyncSaveDeferred () =
        lock graceWatchResyncTransitionLock (fun () ->
            resyncSaveRetry
            |> Option.exists (fun (_, due) -> stableFileIdentityNowForWatch () < due))

    /// Only the resync that saw the failure may delay its next attempt.
    let private deferResyncSave attempt pending =
        lock graceWatchResyncTransitionLock (fun () ->
            if isGraceWatchResyncAttemptActive attempt then
                let seconds =
                    match resyncSaveRetry with
                    | None -> 5
                    | Some(prior, _) -> min 300 (2 * prior)

                let due = (stableFileIdentityNowForWatch ()).AddSeconds(float seconds)
                pendingResyncUpload <- pending
                resyncSaveRetry <- Some(seconds, due)
                logToAnsiConsole Colors.Error $"Grace Watch resync Save failed. Retrying in {seconds} seconds at {due:O}.")

    /// Keep at most one failed ordinary upload. A resync discards the previous observation scope.
    let mutable private pendingWatchUpload: (WatchObservationScope * RebuiltDirectoryVersions) option = None

    /// Clears the direct-callback marker-completion block only after this exact resync attempt reached a clean recovery boundary.
    let private tryClearGraceWatchResyncAttemptAndMarkerCompletionConfidenceLoss attempt =
        lock graceWatchResyncTransitionLock (fun () ->
            if tryClearGraceWatchResyncAttempt attempt then
                pendingResyncUpload <- None
                Volatile.Write(&markerCompletionConfidenceLossActive, 0)
                Volatile.Write(&localObservationConfidenceLossActive, 0)
                true
            else
                false)

    let mutable private beforeGraceWatchResyncEvidenceRetirementProbe = fun () -> ()

    /// Overrides the evidence-retirement interleaving probe for deterministic Watch resync transition tests.
    let internal setBeforeGraceWatchResyncEvidenceRetirementProbeForWatchTests probe = beforeGraceWatchResyncEvidenceRetirementProbe <- probe

    /// Restores the evidence-retirement interleaving probe after deterministic Watch resync transition tests.
    let internal resetBeforeGraceWatchResyncEvidenceRetirementProbeForWatchTests () = beforeGraceWatchResyncEvidenceRetirementProbe <- fun () -> ()

    /// Capture deletion generations before reading the working tree.
    let private snapshotStatusTriggers () =
        statusUpdateTriggers.ToArray().Select(fun trigger -> { RelativePath = trigger.Key; Generation = trigger.Value }).ToArray()

    /// A later deletion at the same path must survive the completed scan.
    let private retireStatusTriggers (snapshot: StatusUpdateTriggerSnapshot array) =
        for trigger in snapshot do
            let pair = KeyValuePair(trigger.RelativePath, trigger.Generation)

            (statusUpdateTriggers :> ICollection<KeyValuePair<string, int64>>).Remove(pair)
            |> ignore

    /// Atomically retires recovery evidence and resumes incremental mode only while this exact attempt still owns recovery.
    let private tryCompleteGraceWatchResyncRecovery attempt recoveredEvidencePaths scannedTriggers =
        lock graceWatchResyncTransitionLock (fun () ->
            if isGraceWatchResyncAttemptActive attempt then
                retireFileRecoveryEvidenceForPaths recoveredEvidencePaths
                removeUploadedFileVersionsForPaths recoveredEvidencePaths
                retireStatusTriggers scannedTriggers
                setGraceWatchRuntimeMode GraceWatchRuntimeMode.HealthyIncremental
                true
            else
                false)

    let mutable private beforeGraceWatchResyncAttemptRetirementProbe = fun () -> ()

    /// Overrides the exact resync-attempt retirement probe for deterministic Watch recovery race tests.
    let internal setBeforeGraceWatchResyncAttemptRetirementProbeForWatchTests probe = beforeGraceWatchResyncAttemptRetirementProbe <- probe

    /// Restores the exact resync-attempt retirement probe after deterministic Watch recovery race tests.
    let internal resetBeforeGraceWatchResyncAttemptRetirementProbeForWatchTests () = beforeGraceWatchResyncAttemptRetirementProbe <- fun () -> ()

    let mutable private afterGraceWatchResyncRecoveryProvisionalCleanPublicationProbe = fun () -> ()

    /// Overrides the post-clean recovery probe for deterministic stale-attempt publication tests.
    let internal setAfterGraceWatchResyncRecoveryProvisionalCleanPublicationProbeForWatchTests probe =
        afterGraceWatchResyncRecoveryProvisionalCleanPublicationProbe <- probe

    /// Restores the post-clean recovery probe after deterministic stale-attempt publication tests.
    let internal resetAfterGraceWatchResyncRecoveryProvisionalCleanPublicationProbeForWatchTests () =
        afterGraceWatchResyncRecoveryProvisionalCleanPublicationProbe <- fun () -> ()

    let mutable private manualPendingWatchWorkStatusFlag = 0

    /// Reports whether a coordinator-owned side effect must keep Watch IPC dirty before normal queues can observe it.
    let private hasManualPendingWatchWorkStatusFlag () = Volatile.Read(&manualPendingWatchWorkStatusFlag) <> 0

    /// Reads whether unresolved durable journal rows still need local Watch processing.
    let private inspectDurableWatchJournalPendingEvidence () =
        try
            let summary = readWatchJournalPendingWorkSummaryForWatch().GetAwaiter().GetResult()

            Ok summary.HasPendingRows
        with ex ->
            Error ex.Message

    /// Names each active producer that can prevent Watch from advertising a clean local boundary.
    type internal PendingWatchWorkReason =
        | ResyncRequired
        | LocalObservationConfidenceLost
        | GraceStatusRefreshPending
        | LocalObservationCandidatesPending
        | FileUploadsPending
        | FileRecoveryPending
        | DirectoryInspectionsPending
        | StatusTriggersPending
        | StatusDifferencesPending
        | DurableJournalPending
        | DurableJournalUnreadable
        | RemoteMaterializationApplying

        /// Describes the concrete producer in diagnostics without changing the public Watch IPC contract.
        member this.Description =
            match this with
            | ResyncRequired -> "Watch resync is pending"
            | LocalObservationConfidenceLost -> "local observation confidence is lost"
            | GraceStatusRefreshPending -> "Grace Status refresh is pending"
            | LocalObservationCandidatesPending -> "local observation candidates are pending"
            | FileUploadsPending -> "file uploads are pending"
            | FileRecoveryPending -> "file recovery evidence is pending"
            | DirectoryInspectionsPending -> "directory inspections are pending"
            | StatusTriggersPending -> "status triggers are pending"
            | StatusDifferencesPending -> "status differences are pending"
            | DurableJournalPending -> "durable Watch journal observations are pending"
            | DurableJournalUnreadable -> "durable Watch journal is unreadable"
            | RemoteMaterializationApplying -> "remote materialization is applying"

        /// Reports whether this reason is ordinary local work rather than durable or coordinator-owned evidence.
        member this.IsProcessableLocalWork =
            match this with
            | DurableJournalPending
            | DurableJournalUnreadable
            | RemoteMaterializationApplying -> false
            | _ -> true

    /// Describes pending Watch work without merging distinct local, durable, and coordinator-owned causes.
    type private PendingWatchWorkEvidence =
        {
            Reasons: PendingWatchWorkReason array
        }

        /// Reports whether Watch work, confidence loss, or durable journal evidence must keep IPC dirty.
        member this.HasPendingWork = this.Reasons.Length > 0

        /// Reports whether process-local work can advance during the current timer pass.
        member this.HasProcessablePendingWork = this.Reasons |> Array.exists (fun reason -> reason.IsProcessableLocalWork)

        /// Reports whether the coordinator-owned remote apply latch contributes to this snapshot.
        member this.HasManualPendingStatusEvidence = this.Reasons |> Array.contains RemoteMaterializationApplying

        /// Reports whether durable journal rows or an unreadable journal contribute to this snapshot.
        member this.HasDurableWatchJournalEvidence =
            this.Reasons
            |> Array.exists (fun reason -> reason = DurableJournalPending || reason = DurableJournalUnreadable)

        /// Reports whether raw local observation confidence has been lost.
        member this.HasLocalObservationConfidenceLoss = this.Reasons |> Array.contains LocalObservationConfidenceLost

        /// Reports whether durable journal evidence is the only reason IPC must be dirty.
        member this.HasDurableOnlyPendingWork =
            this.HasDurableWatchJournalEvidence
            && not this.HasProcessablePendingWork
            && not this.HasManualPendingStatusEvidence
            && not this.HasLocalObservationConfidenceLoss

    let private pendingWatchReasonDiagnosticLock = obj ()
    let mutable private lastReportedPendingWatchReasons: PendingWatchWorkReason array option = None

    let mutable private pendingWatchReasonDiagnostic =
        fun (description: string) ->
            let color =
                if description.Contains("unreadable", StringComparison.Ordinal) then
                    Colors.Error
                else
                    Colors.Important

            logToAnsiConsole color $"Grace Watch pending reason transition: {description}."

    /// Emits one diagnostic only when the concrete pending-reason set changes.
    let private reportPendingWatchReasonTransition (evidence: PendingWatchWorkEvidence) =
        let descriptionToReport =
            lock pendingWatchReasonDiagnosticLock (fun () ->
                match lastReportedPendingWatchReasons, evidence.Reasons with
                | Some previous, current when previous = current -> None
                | None, current when current.Length = 0 ->
                    lastReportedPendingWatchReasons <- Some Array.empty
                    None
                | _ ->
                    lastReportedPendingWatchReasons <- Some(Array.copy evidence.Reasons)

                    evidence.Reasons
                    |> Array.map (fun reason -> reason.Description)
                    |> String.concat "; "
                    |> function
                        | "" -> Some "no pending Watch reason"
                        | description -> Some description)

        descriptionToReport |> Option.iter pendingWatchReasonDiagnostic

    /// Captures the concrete process-local producers without treating the manual remote-apply latch as local work.
    let private readProcessLocalPendingWatchReasons () =
        [|
            if isGraceWatchResyncPending () then
                ResyncRequired
            if hasLocalObservationConfidenceLoss () then
                LocalObservationConfidenceLost
            if graceStatusHasChanged then
                GraceStatusRefreshPending
            if hasPendingLocalObservationCandidates () then
                LocalObservationCandidatesPending
            if not filesToProcess.IsEmpty then
                FileUploadsPending
            if not fileRecoveryEvidence.IsEmpty then
                FileRecoveryPending
            if not directoriesToProcess.IsEmpty then
                DirectoryInspectionsPending
            if not statusUpdateTriggers.IsEmpty then
                StatusTriggersPending
            if hasPendingStatusDifferences () then
                StatusDifferencesPending
        |]

    /// Distinguishes exact IPC verification from the pending-work state that snapshot advertises.
    type private PendingWatchWorkPublicationVerification =
        /// A verified IPC snapshot advertises no pending Watch work.
        | VerifiedCleanPendingWorkPublication
        /// A verified IPC snapshot advertises pending Watch work.
        | VerifiedDirtyPendingWorkPublication
        /// No stable IPC snapshot was verified for the attempted publication.
        | UnverifiedPendingWorkPublication

    /// Distinguishes a verified clean recovery from a verified dirty recovery publication that must retain retry state.
    type private ResyncRecoveryPublicationResult =
        /// The recovered status is clean and healthy, is confirmed as Watch's own, and has no fresh pending-work evidence.
        | VerifiedCleanRecoveryPublication
        /// Recovery wrote and verified a dirty IPC snapshot, so latch and resync retirement remain forbidden.
        | VerifiedDirtyRecoveryPublication
        /// Recovery could not prove a clean result and must retain fail-closed pending state.
        | UnverifiedRecoveryPublication

    /// Reads process-local and durable pending-work facts once for a single status publication decision.
    let private readPendingWatchWorkEvidence () =
        let durableReason =
            match inspectDurableWatchJournalPendingEvidence () with
            | Ok true -> Some DurableJournalPending
            | Ok false -> None
            | Error _ -> Some DurableJournalUnreadable

        let reasons =
            [|
                yield! readProcessLocalPendingWatchReasons ()
                match durableReason with
                | Some reason -> yield reason
                | None -> ()
                if hasManualPendingWatchWorkStatusFlag () then
                    yield RemoteMaterializationApplying
            |]

        let evidence = { Reasons = reasons }
        reportPendingWatchReasonTransition evidence
        evidence

    /// Reports whether Watch has queued process-local work other than the remote materialization latch.
    let private hasProcessablePendingWatchWorkExceptManual () =
        readProcessLocalPendingWatchReasons ()
        |> Array.exists (fun reason -> reason.IsProcessableLocalWork)

    /// Evaluates pending Watch work without counting the coordinator-owned remote materialization latch.
    let private hasPendingWatchWorkExceptManual () =
        let evidence = readPendingWatchWorkEvidence ()

        evidence.Reasons
        |> Array.exists (fun reason -> reason <> RemoteMaterializationApplying)

    /// Reports whether Watch has queued process-local work that can advance during the current timer pass.
    let private hasProcessablePendingWatchWork () = hasProcessablePendingWatchWorkExceptManual ()

    /// Evaluates all pending Watch reasons from one coherent publication snapshot.
    let private hasPendingWatchWork () = (readPendingWatchWorkEvidence ()).HasPendingWork

    /// Exposes pending Watch work checks to tests without running the foreground timer loop.
    let internal pendingWatchWorkEvidenceForWatchTests () =
        let evidence = readPendingWatchWorkEvidence ()

        evidence.HasProcessablePendingWork, evidence.HasPendingWork

    /// Lists the concrete pending reasons in stable diagnostic order for focused Watch tests.
    let internal pendingWatchWorkReasonNamesForWatchTests () =
        (readPendingWatchWorkEvidence ()).Reasons
        |> Array.map (fun reason -> reason.Description)

    /// Captures pending-reason transition diagnostics without redirecting process-wide console output.
    let internal setPendingWatchReasonDiagnosticForWatchTests diagnostic = pendingWatchReasonDiagnostic <- diagnostic

    /// Restores production pending-reason diagnostics after a focused Watch test.
    let internal resetPendingWatchReasonDiagnosticForWatchTests () =
        pendingWatchReasonDiagnostic <-
            fun (description: string) ->
                let color =
                    if description.Contains("unreadable", StringComparison.Ordinal) then
                        Colors.Error
                    else
                        Colors.Important

                logToAnsiConsole color $"Grace Watch pending reason transition: {description}."

    /// Reads the generation for Grace Status DB refresh events observed from the filesystem.
    let private currentGraceStatusRefreshGeneration () = Volatile.Read(&graceStatusRefreshGeneration)

    /// Records that a Grace Status DB, WAL, SHM, or journal observation must be applied by a timer pass.
    let private recordGraceStatusRefreshObservation () =
        Interlocked.Increment(&graceStatusRefreshGeneration) |> ignore

        graceStatusHasChanged <- true

    /// Coalesces status DB, WAL, SHM, and journal callbacks without creating ordinary filesystem work.
    let private recordLocalStatusRevisionCheckObservation () = Interlocked.Increment(&localStatusRevisionCheckGeneration) |> ignore

    /// Records the latest trusted revision established at startup, committed by Watch, or accepted from an external writer.
    let private recordKnownLocalStatusRevision revision =
        Volatile.Write(&lastKnownLocalStatusRevision, revision)
        Volatile.Write(&localStatusRevisionInitialized, 1)

    /// Runs a Watch-owned status transaction and records its committed revision under the timer check gate.
    let private runWatchOwnedLocalStatusWrite writeStatus =
        task {
            do! localStatusRevisionGate.WaitAsync()

            try
                let! committedRevision = writeStatus ()
                recordKnownLocalStatusRevision committedRevision
            finally
                localStatusRevisionGate.Release() |> ignore
        }

    /// Reads one coalesced revision signal and routes external advances or untrusted evidence without publishing from callbacks.
    let private processLocalStatusRevisionCheck readRevision revisionAdvanced revisionUntrusted =
        task {
            if Volatile.Read(&localStatusRevisionCheckGeneration) <> 0L then
                do! localStatusRevisionGate.WaitAsync()

                try
                    let observedGeneration = Volatile.Read(&localStatusRevisionCheckGeneration)

                    if observedGeneration <> 0L then
                        let! revisionResult =
                            task {
                                try
                                    let! revision = readRevision ()
                                    return Ok revision
                                with ex ->
                                    return Error ex
                            }

                        match revisionResult with
                        | Error ex -> revisionUntrusted $"local-status revision could not be read: {ex.Message}"
                        | Ok durableRevision ->
                            if Volatile.Read(&localStatusRevisionInitialized) = 0 then
                                revisionUntrusted "local-status revision was not established before callback processing"
                            else
                                let knownRevision = Volatile.Read(&lastKnownLocalStatusRevision)

                                if durableRevision < knownRevision then
                                    revisionUntrusted $"local-status revision regressed from {knownRevision} to {durableRevision}"
                                else
                                    if durableRevision > knownRevision then
                                        recordKnownLocalStatusRevision durableRevision
                                        revisionAdvanced ()

                                    Interlocked.CompareExchange(&localStatusRevisionCheckGeneration, 0L, observedGeneration)
                                    |> ignore
                finally
                    localStatusRevisionGate.Release() |> ignore
        }

    /// Establishes the durable revision that owns startup status before filesystem callbacks are enabled.
    let private initializeLocalStatusRevision readRevision revisionUntrusted =
        task {
            try
                let! revision = readRevision ()
                recordKnownLocalStatusRevision revision
            with ex ->
                revisionUntrusted $"local-status revision could not be established at startup: {ex.Message}"
        }

    /// Establishes the durable startup revision before enabling any source of local-state artifact callbacks.
    let private initializeLocalStatusRevisionBeforeArtifactCallbacks readRevision admitCallbacks revisionUntrusted =
        task {
            do! initializeLocalStatusRevision readRevision revisionUntrusted
            do! admitCallbacks ()
        }

    /// Applies a Watch-owned incremental status change and remembers its committed local-status revision.
    let private applyGraceStatusIncrementalAndRecordRevision graceStatus directoryVersions differences =
        runWatchOwnedLocalStatusWrite (fun () ->
            Grace.CLI.LocalStateDb.applyStatusIncrementalWithRevision (Current().GraceStatusFile) graceStatus directoryVersions differences)

    /// Exposes deterministic local-status revision processing without starting the foreground timer.
    let internal processLocalStatusRevisionCheckForWatchTests readRevision revisionAdvanced revisionUntrusted =
        processLocalStatusRevisionCheck readRevision revisionAdvanced revisionUntrusted

    /// Exercises the production external-revision transition while keeping revision reads and failure handling deterministic.
    let internal processLocalStatusRevisionCheckWithRefreshForWatchTests readRevision revisionUntrusted =
        processLocalStatusRevisionCheck readRevision recordGraceStatusRefreshObservation revisionUntrusted

    /// Exercises startup revision initialization and callback admission in production order with deterministic clients.
    let internal initializeLocalStatusRevisionBeforeArtifactCallbacksForWatchTests readRevision admitCallbacks revisionUntrusted =
        initializeLocalStatusRevisionBeforeArtifactCallbacks readRevision admitCallbacks revisionUntrusted

    /// Exercises the production gate that records a Watch-owned committed local-status revision.
    let internal runWatchOwnedLocalStatusWriteForWatchTests writeStatus = runWatchOwnedLocalStatusWrite writeStatus

    /// Establishes a known local-status revision for callback and restart tests.
    let internal setKnownLocalStatusRevisionForWatchTests revision = recordKnownLocalStatusRevision revision

    /// Reports whether SQLite artifact callbacks still owe one coalesced revision check.
    let internal localStatusRevisionCheckPendingForWatchTests () = Volatile.Read(&localStatusRevisionCheckGeneration) <> 0L

    /// Clears exactly the Grace Status refresh generation consumed by a successful publication.
    let private tryClearGraceStatusRefreshGeneration observedGeneration =
        if Interlocked.CompareExchange(&graceStatusRefreshGeneration, 0L, observedGeneration) = observedGeneration then
            graceStatusHasChanged <- false
            true
        else
            graceStatusHasChanged <- true
            false

    /// Records the pending-work flag that the next Watch IPC snapshot should publish.
    let private setGraceWatchPendingWorkStatusFlag hasPendingWork =
        lock watchStatusPublishLock (fun () ->
            Interlocked.Exchange(&manualPendingWatchWorkStatusFlag, (if hasPendingWork then 1 else 0))
            |> ignore

            setGraceWatchHasPendingWorkForStatus hasPendingWork)

    /// Sets the materialization pending status marker for focused Watch tests.
    let internal setGraceWatchPendingWorkStatusFlagForWatchTests hasPendingWork = setGraceWatchPendingWorkStatusFlag hasPendingWork

    /// Reports whether focused Watch tests still have the manual materialization pending marker set.
    let internal hasManualPendingWatchWorkStatusFlagForWatchTests () = hasManualPendingWatchWorkStatusFlag ()

    /// Reports the cached pending-work result so recovery tests can prove failed dirty reassertion discards clean evidence.
    let internal lastPublishedHasPendingWatchWorkForWatchTests () = lock watchStatusPublishLock (fun () -> lastPublishedHasPendingWatchWork)

    /// Drops the in-memory publication cache so tests can prove persisted semantic equality prevents a rewrite.
    let internal forgetPendingWatchWorkPublicationForWatchTests () = lock watchStatusPublishLock (fun () -> lastPublishedHasPendingWatchWork <- None)

    /// Returns the exact verified status scope retained for callback admission in focused Watch tests.
    let internal lastPublishedWatchObservationScopeForWatchTests () = lock watchStatusPublishLock (fun () -> lastPublishedWatchObservationScope)

    /// Reports whether the last verified IPC pending-work publication is stale against fresh evidence.
    let private pendingWatchWorkTransitionNeedsPublication () =
        File.Exists(IpcFileName())
        && lastPublishedHasPendingWatchWork
           <> Some((readPendingWatchWorkEvidence ()).HasPendingWork)

    /// Returns the root BLAKE3 hash that Watch expects to see in the IPC snapshot it just published.
    let private expectedRootDirectoryBlake3Hash (status: GraceStatus) =
        let mutable rootDirectoryVersion = LocalDirectoryVersion.Default

        if status.Index.TryGetValue(status.RootDirectoryId, &rootDirectoryVersion) then
            rootDirectoryVersion.Blake3Hash
        elif not (String.IsNullOrWhiteSpace(string status.RootDirectoryBlake3Hash)) then
            status.RootDirectoryBlake3Hash
        else
            Blake3Hash String.Empty

    /// Supplies one process-stable non-incremental status payload so unchanged recovery reasons do not change observable IPC timestamps.
    let private nonIncrementalPendingWorkPublicationStatus = GraceStatus.Default

    /// Verifies the on-disk Watch IPC snapshot has the exact pending-work and content identity expected by a publication.
    let private statusMatchesExpectedPendingWorkPublication
        (expectedStatus: GraceStatus)
        (expectedDirectoryIds: HashSet<DirectoryVersionId>)
        hasPendingWork
        (status: GraceWatchStatus)
        =
        let current = Current()

        status.RepositoryId = current.RepositoryId
        && status.RepositoryName = current.RepositoryName
        && status.BranchId = current.BranchId
        && status.BranchName = current.BranchName
        && status.ConfigurationVersionId = current.ConfigurationVersionId
        && String.Equals(status.RootDirectory, current.RootDirectory, watchPathComparison)
        && status.HasPendingWatchWork = hasPendingWork
        && status.IsWorkingTreeClean = not hasPendingWork
        && status.RootDirectoryId = expectedStatus.RootDirectoryId
        && status.RootDirectorySha256Hash = expectedStatus.RootDirectorySha256Hash
        && status.RootDirectoryBlake3Hash = expectedRootDirectoryBlake3Hash expectedStatus
        && status.LastFileUploadInstant = expectedStatus.LastSuccessfulFileUpload
        && status.LastDirectoryVersionInstant = expectedStatus.LastSuccessfulDirectoryVersionUpload
        && not (isNull status.DirectoryIds)
        && status.DirectoryIds.SetEquals(expectedDirectoryIds)

    /// Verifies the current durable GraceStatus still has the exact identity represented by a clean IPC publication.
    let private graceStatusMatchesExpectedPendingWorkPublication
        (expectedStatus: GraceStatus)
        (expectedDirectoryIds: HashSet<DirectoryVersionId>)
        (currentStatus: GraceStatus)
        =
        currentStatus.RootDirectoryId = expectedStatus.RootDirectoryId
        && currentStatus.RootDirectorySha256Hash = expectedStatus.RootDirectorySha256Hash
        && expectedRootDirectoryBlake3Hash currentStatus = expectedRootDirectoryBlake3Hash expectedStatus
        && expectedDirectoryIds.SetEquals(currentStatus.Index.Keys)

    /// Re-reads durable GraceStatus for a clean publication return boundary and fails closed when its identity is unavailable or changed.
    let private tryVerifyCurrentGraceStatusMatchesExpectedPendingWorkPublication expectedStatus expectedDirectoryIds =
        try
            readGraceStatusFileForPendingWorkTransition().GetAwaiter().GetResult()
            |> graceStatusMatchesExpectedPendingWorkPublication expectedStatus expectedDirectoryIds
        with _ ->
            false

    /// Verifies the on-disk Watch IPC snapshot is the snapshot this publication attempt wrote.
    let private statusMatchesVerifiedPublication expectedStatus expectedDirectoryIds hasPendingWork publicationStartedAt (status: GraceWatchStatus) =
        status.UpdatedAt >= publicationStartedAt
        && statusMatchesExpectedPendingWorkPublication expectedStatus expectedDirectoryIds hasPendingWork status

    /// Compares the observable Watch IPC contract while deliberately ignoring only its heartbeat timestamp.
    let private inspectionMatchesExpectedPendingWorkContract
        expectedStatus
        expectedDirectoryIds
        expectedMode
        hasPendingWork
        (inspection: GraceWatchStatusInspection)
        =
        inspection.EffectiveMode = Some expectedMode
        && (inspection.Status
            |> Option.exists (statusMatchesExpectedPendingWorkPublication expectedStatus expectedDirectoryIds hasPendingWork))

    /// Advances pending-work and observation-scope caches together only after the exact IPC snapshot proves it reached disk.
    let private cachePendingWatchWorkPublicationIfVerified expectedStatus expectedDirectoryIds expectedObservationScope hasPendingWork publicationStartedAt =
        let transitionWasPublished =
            try
                let inspection = inspectGraceWatchStatus().GetAwaiter().GetResult()

                inspection.Status
                |> Option.exists (statusMatchesVerifiedPublication expectedStatus expectedDirectoryIds hasPendingWork publicationStartedAt)
            with _ ->
                false

        lock watchStatusPublishLock (fun () ->
            lastPublishedHasPendingWatchWork <- if transitionWasPublished then Some hasPendingWork else None

            if transitionWasPublished then
                match expectedObservationScope with
                | Some observationScope when publishedWatchObservationScopeMatchesCurrentConfiguration observationScope ->
                    lastPublishedWatchObservationScope <- Some observationScope
                | _ -> ())

        if not transitionWasPublished then
            logToAnsiConsole Colors.Important $"Grace Watch will retry pending-work status publication on the next transition check."

        transitionWasPublished

    /// Publishes Watch IPC after reading pending-work evidence inside the serialized status boundary.
    let private tryPublishWatchIpcWithPendingWorkEvidenceProbeResult
        (readPendingWorkEvidence: unit -> PendingWatchWorkEvidence)
        expectedStatus
        expectedDirectoryIds
        (writeSnapshot: unit -> Task<unit>)
        =
        lock watchStatusPublishLock (fun () ->
            let mutable attempts = 0
            let mutable transitionWasPublished = false
            let mutable pendingWorkChangedDuringWrite = true
            let mutable publishedHasPendingWork = None

            while pendingWorkChangedDuringWrite && attempts < 2 do
                attempts <- attempts + 1
                let pendingEvidence = readPendingWorkEvidence ()
                let hasPendingWork = pendingEvidence.HasPendingWork
                setGraceWatchHasPendingWorkForStatus hasPendingWork
                let publicationStartedAt = getCurrentInstant ()

                let statusForVerification, directoryIdsForVerification =
                    if pendingEvidence.HasDurableOnlyPendingWork then
                        nonIncrementalPendingWorkPublicationStatus, HashSet<DirectoryVersionId>()
                    else
                        expectedStatus, expectedDirectoryIds

                let observationScopeForVerification =
                    if hasWatchObservationRootIdentity statusForVerification then
                        Some(watchObservationScopeForStatus statusForVerification)
                    else
                        None

                try
                    let existingDurableOnlyContractMatches =
                        pendingEvidence.HasDurableOnlyPendingWork
                        && (try
                                let expectedMode =
                                    match currentGraceWatchRuntimeMode () with
                                    | GraceWatchRuntimeMode.Suspended -> GraceWatchRuntimeMode.Suspended
                                    | _ -> GraceWatchRuntimeMode.Resynchronizing

                                inspectGraceWatchStatus().GetAwaiter().GetResult()
                                |> inspectionMatchesExpectedPendingWorkContract statusForVerification directoryIdsForVerification expectedMode hasPendingWork
                            with _ ->
                                false)

                    if existingDurableOnlyContractMatches then
                        transitionWasPublished <- true
                        lastPublishedHasPendingWatchWork <- Some hasPendingWork
                    else
                        if pendingEvidence.HasDurableOnlyPendingWork then
                            match currentGraceWatchRuntimeMode () with
                            | GraceWatchRuntimeMode.Suspended ->
                                updateGraceWatchInterprocessFileForSuspendedMode statusForVerification (Some directoryIdsForVerification)
                            | _ -> updateGraceWatchInterprocessFile statusForVerification (Some directoryIdsForVerification)
                            |> fun writeTask -> writeTask.GetAwaiter().GetResult()
                        else
                            writeSnapshot().GetAwaiter().GetResult()

                        transitionWasPublished <-
                            cachePendingWatchWorkPublicationIfVerified
                                statusForVerification
                                directoryIdsForVerification
                                observationScopeForVerification
                                hasPendingWork
                                publicationStartedAt

                    publishedHasPendingWork <- if transitionWasPublished then Some hasPendingWork else None
                with ex ->
                    transitionWasPublished <- false
                    publishedHasPendingWork <- None
                    lastPublishedHasPendingWatchWork <- None
                    logToAnsiConsole Colors.Error $"Grace Watch failed to publish pending-work status transition: {ex.Message}"

                pendingWorkChangedDuringWrite <- (readPendingWorkEvidence ()).HasPendingWork <> hasPendingWork

            match transitionWasPublished, pendingWorkChangedDuringWrite, publishedHasPendingWork with
            | true, false, Some false -> VerifiedCleanPendingWorkPublication
            | true, false, Some true -> VerifiedDirtyPendingWorkPublication
            | _ -> UnverifiedPendingWorkPublication)

    /// Reports whether a pending-work publication result proved that any exact IPC snapshot reached disk.
    let private isPendingWatchWorkPublicationVerified publicationResult =
        match publicationResult with
        | VerifiedCleanPendingWorkPublication
        | VerifiedDirtyPendingWorkPublication -> true
        | UnverifiedPendingWorkPublication -> false

    /// Publishes Watch IPC after reading pending-work evidence inside the serialized status boundary.
    let private tryPublishWatchIpcWithPendingWorkEvidenceProbe readPendingWorkEvidence expectedStatus expectedDirectoryIds writeSnapshot =
        tryPublishWatchIpcWithPendingWorkEvidenceProbeResult readPendingWorkEvidence expectedStatus expectedDirectoryIds writeSnapshot
        |> isPendingWatchWorkPublicationVerified

    /// Verifies that Watch can confirm the inspected IPC snapshot as its own healthy clean publication of the expected status.
    let private isUsableHealthyCleanPendingWorkPublication expectedStatus expectedDirectoryIds (inspection: GraceWatchStatusInspection) =
        inspection.IsConfirmedByWatch
        && inspection.EffectiveMode = Some GraceWatchRuntimeMode.HealthyIncremental
        && (inspection.Status
            |> Option.exists (statusMatchesExpectedPendingWorkPublication expectedStatus expectedDirectoryIds false))

    /// Reads the inspected Watch IPC snapshot and confirms it is Watch's own healthy, clean publication of the expected status.
    let private tryVerifyUsableHealthyCleanPendingWorkPublication expectedStatus expectedDirectoryIds =
        try
            inspectGraceWatchStatus().GetAwaiter().GetResult()
            |> isUsableHealthyCleanPendingWorkPublication expectedStatus expectedDirectoryIds
        with _ ->
            false

    /// Publishes Watch IPC after reading queued work inside the serialized status boundary.
    let private tryPublishWatchIpcWithFreshPendingWorkProbe expectedStatus expectedDirectoryIds (writeSnapshot: unit -> Task<unit>) =
        tryPublishWatchIpcWithPendingWorkEvidenceProbe readPendingWatchWorkEvidence expectedStatus expectedDirectoryIds writeSnapshot

    /// Reads new pending work while excluding only the current recovery attempt and its materialization latch.
    let private readPendingWatchWorkEvidenceForResyncRecoveryPublication attempt =
        let recoveryStillOwnsPublication =
            isGraceWatchResyncAttemptCurrent attempt
            && currentGraceWatchRuntimeMode () = GraceWatchRuntimeMode.HealthyIncremental

        let durableReason =
            match inspectDurableWatchJournalPendingEvidence () with
            | Ok true -> Some DurableJournalPending
            | Ok false -> None
            | Error _ -> Some DurableJournalUnreadable

        {
            Reasons =
                [|
                    if not recoveryStillOwnsPublication then
                        yield ResyncRequired
                    if graceStatusHasChanged then
                        yield GraceStatusRefreshPending
                    if hasPendingLocalObservationCandidates () then
                        yield LocalObservationCandidatesPending
                    if not filesToProcess.IsEmpty then
                        yield FileUploadsPending
                    if not directoriesToProcess.IsEmpty then
                        yield DirectoryInspectionsPending
                    if not statusUpdateTriggers.IsEmpty then
                        yield StatusTriggersPending
                    if hasPendingStatusDifferences () then
                        yield StatusDifferencesPending

                    if
                        hasUnconsumedLocalObservationConfidenceLoss ()
                        || (not recoveryStillOwnsPublication
                            && Volatile.Read(&localObservationConfidenceLossActive) <> 0)
                    then
                        yield LocalObservationConfidenceLost

                    match durableReason with
                    | Some reason -> yield reason
                    | None -> ()
                |]
        }

    /// Publishes clean IPC for one recovered resync attempt while retaining its own fail-closed pending anchors.
    let private tryPublishWatchIpcForResyncRecovery attempt expectedStatus expectedDirectoryIds writeSnapshot =
        let publicationResult =
            tryPublishWatchIpcWithPendingWorkEvidenceProbeResult
                (fun () -> readPendingWatchWorkEvidenceForResyncRecoveryPublication attempt)
                expectedStatus
                expectedDirectoryIds
                writeSnapshot

        if publicationResult = VerifiedCleanPendingWorkPublication then
            afterGraceWatchResyncRecoveryProvisionalCleanPublicationProbe ()

        if
            not (isGraceWatchResyncAttemptCurrent attempt)
            || currentGraceWatchRuntimeMode () <> GraceWatchRuntimeMode.HealthyIncremental
        then
            UnverifiedRecoveryPublication
        else
            match publicationResult with
            | VerifiedDirtyPendingWorkPublication -> VerifiedDirtyRecoveryPublication
            | VerifiedCleanPendingWorkPublication ->
                let postPublicationEvidence = readPendingWatchWorkEvidenceForResyncRecoveryPublication attempt

                if postPublicationEvidence.HasPendingWork then
                    UnverifiedRecoveryPublication
                elif tryVerifyUsableHealthyCleanPendingWorkPublication expectedStatus expectedDirectoryIds then
                    let finalPendingEvidence = readPendingWatchWorkEvidenceForResyncRecoveryPublication attempt

                    if finalPendingEvidence.HasPendingWork then
                        UnverifiedRecoveryPublication
                    elif tryVerifyCurrentGraceStatusMatchesExpectedPendingWorkPublication expectedStatus expectedDirectoryIds then
                        VerifiedCleanRecoveryPublication
                    else
                        UnverifiedRecoveryPublication
                else
                    UnverifiedRecoveryPublication
            | UnverifiedPendingWorkPublication -> UnverifiedRecoveryPublication

    /// Publishes Watch IPC after reading queued work inside the serialized status boundary.
    let private publishWatchIpcWithFreshPendingWorkProbe expectedStatus expectedDirectoryIds writeSnapshot =
        tryPublishWatchIpcWithFreshPendingWorkProbe expectedStatus expectedDirectoryIds writeSnapshot
        |> ignore

    /// Publishes a clean or dirty Watch IPC transition and reports whether the exact snapshot was verified on disk.
    let private tryPublishPendingWatchWorkTransitionIfNeeded () =
        lock watchStatusPublishLock (fun () ->
            use _ = holdConfigurationVersionForWatchStatus ()
            let pendingEvidence = readPendingWatchWorkEvidence ()
            let hasPendingWork = pendingEvidence.HasPendingWork
            let mutable transitionWasPublished = false

            if File.Exists(IpcFileName()) then
                setGraceWatchHasPendingWorkForStatus hasPendingWork

                let runtimeMode = currentGraceWatchRuntimeMode ()

                let shouldPublish, statusForPublish, directoryIdsForPublish =
                    if pendingEvidence.HasDurableOnlyPendingWork then
                        true, nonIncrementalPendingWorkPublicationStatus, Some(HashSet<DirectoryVersionId>())
                    elif
                        runtimeMode = GraceWatchRuntimeMode.HealthyIncremental
                        && not (isGraceWatchResyncPending ())
                    then
                        try
                            let status = readGraceStatusFileForPendingWorkTransition().GetAwaiter().GetResult()

                            let statusDirectoryIds = status.Index.Keys.ToHashSet()
                            true, status, Some statusDirectoryIds
                        with ex ->
                            if hasPendingWork then
                                logToAnsiConsole
                                    Colors.Error
                                    $"Grace Watch could not read Grace Status for pending-work dirty status transition; publishing non-incremental status and retrying later: {ex.Message}"

                                true, nonIncrementalPendingWorkPublicationStatus, Some(HashSet<DirectoryVersionId>())
                            else
                                lastPublishedHasPendingWatchWork <- None

                                logToAnsiConsole
                                    Colors.Error
                                    $"Grace Watch could not read Grace Status for pending-work clean status transition; retrying later: {ex.Message}"

                                false, nonIncrementalPendingWorkPublicationStatus, Some(HashSet<DirectoryVersionId>())
                    else
                        true, nonIncrementalPendingWorkPublicationStatus, Some(HashSet<DirectoryVersionId>())

                if shouldPublish then
                    let expectedDirectoryIds =
                        directoryIdsForPublish
                        |> Option.defaultWith (fun () -> statusForPublish.Index.Keys.ToHashSet())

                    let expectedMode =
                        if runtimeMode = GraceWatchRuntimeMode.Suspended then
                            GraceWatchRuntimeMode.Suspended
                        elif hasWatchObservationRootIdentity statusForPublish then
                            GraceWatchRuntimeMode.HealthyIncremental
                        else
                            GraceWatchRuntimeMode.Resynchronizing

                    let existingContractMatches =
                        try
                            inspectGraceWatchStatus().GetAwaiter().GetResult()
                            |> inspectionMatchesExpectedPendingWorkContract statusForPublish expectedDirectoryIds expectedMode hasPendingWork
                        with _ ->
                            false

                    if existingContractMatches then
                        transitionWasPublished <- true
                        lastPublishedHasPendingWatchWork <- Some hasPendingWork
                    else
                        let publicationStartedAt = getCurrentInstant ()

                        try
                            let writeTask =
                                if runtimeMode = GraceWatchRuntimeMode.Suspended then
                                    updateGraceWatchInterprocessFileForSuspendedMode statusForPublish directoryIdsForPublish
                                else
                                    updateGraceWatchInterprocessFile statusForPublish directoryIdsForPublish

                            writeTask.GetAwaiter().GetResult()
                        with ex ->
                            lastPublishedHasPendingWatchWork <- None
                            logToAnsiConsole Colors.Error $"Grace Watch failed to publish pending-work status transition: {ex.Message}"

                        transitionWasPublished <-
                            try
                                let inspection = inspectGraceWatchStatus().GetAwaiter().GetResult()

                                inspectionMatchesExpectedPendingWorkContract statusForPublish expectedDirectoryIds expectedMode hasPendingWork inspection
                                && (inspection.Status
                                    |> Option.exists (fun status -> status.UpdatedAt >= publicationStartedAt))
                            with _ ->
                                false

                        if transitionWasPublished then
                            lastPublishedHasPendingWatchWork <- Some hasPendingWork
                        else
                            lastPublishedHasPendingWatchWork <- None
                            logToAnsiConsole Colors.Important $"Grace Watch will retry pending-work status publication on the next transition check."

            transitionWasPublished)

    /// Publishes only clean/dirty Watch IPC transitions so duplicate raw observations do not churn status.
    let private publishPendingWatchWorkTransitionIfNeeded () = tryPublishPendingWatchWorkTransitionIfNeeded () |> ignore

    /// Records one non-replayable raw-observation confidence loss and immediately publishes its dirty Watch state.
    let private recordLocalObservationConfidenceLoss reason =
        let recorded =
            lock localObservationConfidenceLossLock (fun () ->
                if localObservationConfidenceLossReason.IsNone then
                    localObservationConfidenceLossReason <- Some reason
                    Volatile.Write(&localObservationConfidenceLossActive, 1)
                    true
                else
                    false)

        if recorded then
            publishPendingWatchWorkTransitionIfNeeded ()

    /// Takes the oldest pending raw-observation confidence loss without allowing it to be rebound as local work.
    let private takeLocalObservationConfidenceLoss () =
        lock localObservationConfidenceLossLock (fun () ->
            let pendingReason = localObservationConfidenceLossReason
            localObservationConfidenceLossReason <- None
            pendingReason)

    /// Verifies the current Watch IPC file still represents the requested pending-work state and GraceStatus identity.
    let private tryVerifyCurrentPendingWorkPublication expectedStatus expectedDirectoryIds hasPendingWork =
        try
            let inspection = inspectGraceWatchStatus().GetAwaiter().GetResult()

            inspection.Status
            |> Option.exists (statusMatchesExpectedPendingWorkPublication expectedStatus expectedDirectoryIds hasPendingWork)
        with _ ->
            false

    /// Verifies that the persisted IPC snapshot forces readers away from incremental shortcuts during resync.
    let private isGraceWatchResyncRequiredStatusPublished (inspection: GraceWatchStatusInspection) =
        inspection.Status
        |> Option.exists (fun status ->
            status.HasPendingWatchWork
            && not status.IsWorkingTreeClean
            && not inspection.IsUsable
            && inspection.EffectiveMode <> Some GraceWatchRuntimeMode.HealthyIncremental)

    /// Replaces provisional clean recovery IPC with verified dirty resync IPC before a recovery attempt returns without exact retirement.
    let private reassertDirtyResyncIpcAfterProvisionalCleanRecovery attempt writeSnapshot =
        setGraceWatchPendingWorkStatusFlag true

        if isGraceWatchResyncAttemptCurrent attempt then
            setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing

        let emptyDirectoryIds = HashSet<DirectoryVersionId>()
        let dirtyStatus = nonIncrementalPendingWorkPublicationStatus

        let dirtyPublicationVerified =
            tryPublishWatchIpcWithFreshPendingWorkProbe dirtyStatus emptyDirectoryIds (fun () -> writeSnapshot dirtyStatus emptyDirectoryIds)
            && (try
                    inspectGraceWatchStatus().GetAwaiter().GetResult()
                    |> isGraceWatchResyncRequiredStatusPublished
                with _ ->
                    false)

        if not dirtyPublicationVerified then
            lastPublishedHasPendingWatchWork <- None

        dirtyPublicationVerified

    /// Verifies an already-published clean snapshot through the inspected IPC trust boundary before final materialization success.
    let private tryVerifyCurrentBranchMaterializationCleanPublication expectedStatus expectedDirectoryIds =
        tryVerifyUsableHealthyCleanPendingWorkPublication expectedStatus expectedDirectoryIds

    /// Publishes a final clean materialization snapshot only while pending work is empty and durable status identity remains current.
    let private tryPublishCurrentBranchMaterializationCleanStatus () =
        lock watchStatusPublishLock (fun () ->
            use _ = holdConfigurationVersionForWatchStatus ()

            if (readPendingWatchWorkEvidence ()).HasPendingWork then
                false
            elif
                currentGraceWatchRuntimeMode () <> GraceWatchRuntimeMode.HealthyIncremental
                || isGraceWatchResyncPending ()
            then
                false
            else
                try
                    let status = readGraceStatusFileForPendingWorkTransition().GetAwaiter().GetResult()

                    let directoryIds = status.Index.Keys.ToHashSet()

                    let cleanPublicationVerified =
                        if tryVerifyCurrentBranchMaterializationCleanPublication status directoryIds then
                            lastPublishedHasPendingWatchWork <- Some false
                            true
                        else
                            let published =
                                tryPublishWatchIpcWithFreshPendingWorkProbe status directoryIds (fun () ->
                                    updateGraceWatchInterprocessFile status (Some directoryIds))

                            let usableCleanPublication =
                                published
                                && tryVerifyCurrentBranchMaterializationCleanPublication status directoryIds

                            if not usableCleanPublication then
                                lastPublishedHasPendingWatchWork <- None

                            usableCleanPublication

                    let finalPendingWorkIsEmpty = not (readPendingWatchWorkEvidence ()).HasPendingWork

                    let finalCleanPublicationVerified =
                        if cleanPublicationVerified && finalPendingWorkIsEmpty then
                            tryVerifyCurrentGraceStatusMatchesExpectedPendingWorkPublication status directoryIds
                        else
                            false

                    if not finalCleanPublicationVerified then
                        lastPublishedHasPendingWatchWork <- None

                    finalCleanPublicationVerified
                with ex ->
                    lastPublishedHasPendingWatchWork <- None
                    logToAnsiConsole Colors.Error $"Grace Watch could not prove final clean materialization IPC/status publication: {ex.Message}"
                    false)

    /// Replaces an unproven clean materialization snapshot with a verified dirty IPC state before degraded resync begins.
    let private tryPublishCurrentBranchMaterializationDirtyStatus () =
        lock watchStatusPublishLock (fun () ->
            use _ = holdConfigurationVersionForWatchStatus ()
            let pendingEvidence = readPendingWatchWorkEvidence ()

            if not pendingEvidence.HasPendingWork then
                false
            else
                try
                    let runtimeMode = currentGraceWatchRuntimeMode ()

                    let status, directoryIds =
                        if pendingEvidence.HasDurableOnlyPendingWork then
                            nonIncrementalPendingWorkPublicationStatus, HashSet<DirectoryVersionId>()
                        elif
                            runtimeMode = GraceWatchRuntimeMode.HealthyIncremental
                            && not (isGraceWatchResyncPending ())
                        then
                            let status = readGraceStatusFileForPendingWorkTransition().GetAwaiter().GetResult()

                            status, status.Index.Keys.ToHashSet()
                        else
                            nonIncrementalPendingWorkPublicationStatus, HashSet<DirectoryVersionId>()

                    if tryVerifyCurrentPendingWorkPublication status directoryIds true then
                        lastPublishedHasPendingWatchWork <- Some true
                        true
                    else
                        tryPublishWatchIpcWithFreshPendingWorkProbe status directoryIds (fun () ->
                            match runtimeMode with
                            | GraceWatchRuntimeMode.Suspended -> updateGraceWatchInterprocessFileForSuspendedMode status (Some directoryIds)
                            | _ -> updateGraceWatchInterprocessFile status (Some directoryIds))
                with ex ->
                    lastPublishedHasPendingWatchWork <- None
                    logToAnsiConsole Colors.Error $"Grace Watch could not verify dirty materialization IPC/status publication: {ex.Message}"
                    false)

    /// Publishes final clean materialization IPC through the production verification path for focused Watch tests.
    let internal tryPublishCurrentBranchMaterializationCleanStatusForWatchTests () = tryPublishCurrentBranchMaterializationCleanStatus ()

    /// Publishes a pending-work transition through the normal Watch IPC writer for deterministic Watch tests.
    let internal publishPendingWatchWorkTransitionIfNeededForWatchTests () = publishPendingWatchWorkTransitionIfNeeded ()

    /// Records an accepted production candidate and publishes the pending state unless Watch has already published it.
    ///
    /// Publishing reads the journal, Grace Status and the Watch status file. Doing that for every event of a bulk change
    /// holds up the FileSystemWatcher until its buffer overflows. A failed publication clears the last published value,
    /// so the next event tries again. If another process rewrites the status file, the next timer tick restores it,
    /// because this candidate makes that tick publish.
    let private acceptLocalObservationCandidate kind fullPath seenAt =
        match recordLocalObservationCandidate kind fullPath seenAt with
        | Some _ ->
            // The candidate is recorded first, so a clean publication either sees it or leaves Some false here.
            let pendingWorkAlreadyPublished = lock watchStatusPublishLock (fun () -> lastPublishedHasPendingWatchWork = Some true)

            if not pendingWorkAlreadyPublished then
                publishPendingWatchWorkTransitionIfNeeded ()
        | None -> ()

    /// Applies a due create or rename candidate after its quiet window has separated raw callbacks from filesystem work.
    let private applyCreatedOrChangedLocalObservationCandidate fullPath observedAt =
        if isDelayedGraceOwnedFileObservation fullPath observedAt then
            false
        elif Directory.Exists(fullPath) then
            let queuedDirectoryWork = enqueueFinalDirectoryWork fullPath

            if queuedDirectoryWork then
                logToAnsiConsole Colors.Added $"I saw that directory {fullPath} was created."

            queuedDirectoryWork
        elif isNotDirectory fullPath then
            if enqueueFileUpload fullPath then
                logToAnsiConsole Colors.Changed $"I saw that {fullPath} changed."
                true
            else
                false
        else
            false

    /// Applies a change-only candidate, retaining unreadable directory classification as scoped retry work while rejecting proven mtime-only noise.
    let private applyChangedLocalObservationCandidate fullPath observedAt =
        if Directory.Exists(fullPath) then
            match repositoryRelativePath fullPath with
            | Some relativePath ->
                match readGraceStatusForDirectoryAddClassification () with
                | Some status when tryFindTrackedFile status (RelativePath relativePath) |> Option.isSome -> enqueueFinalDirectoryWork fullPath
                | Some _ -> false
                | None ->
                    transferFileWorkToDirectoryProcessing fullPath
                    enqueueDirectoryUploadRetry fullPath
                    true
            | None -> false
        else
            applyCreatedOrChangedLocalObservationCandidate fullPath observedAt

    /// Applies a due delete candidate after the current marker and final filesystem state can be examined safely.
    let private applyDeletedLocalObservationCandidate fullPath observedAt =
        let canceledFileUpload = cancelPendingUploadsForDeletedPath fullPath

        if isDelayedGraceOwnedFileObservation fullPath observedAt && not canceledFileUpload then
            false
        elif enqueueStatusUpdateTrigger fullPath then
            match repositoryRelativePath fullPath with
            | Some relativePath ->
                let invalidatedRelativePath = RelativePath relativePath

                if
                    canceledFileUpload
                    || not (finalPathMatchesEntryType FileSystemEntryType.File invalidatedRelativePath)
                then
                    clearProcessedFileRelativePathsPendingStatusForPaths [ invalidatedRelativePath ]
                    removeUploadedFileVersionsForPaths [ invalidatedRelativePath ]
            | None -> ()

            if canceledFileUpload then
                match repositoryRelativePath fullPath with
                | Some relativePath -> addCanceledFileUploadDeleteRelativePath (RelativePath relativePath)
                | None -> ()

            logToAnsiConsole Colors.Deleted $"I saw that {fullPath} was deleted."
            true
        else
            false

    /// Claims every due candidate, then reconciles IPC from the complete post-claim pending state even when no local work was queued.
    let private processDueLocalObservationCandidates now =
        let scheduler, dueCandidates = dueLocalObservationCandidates now
        let mutable queuedPendingWork = false
        let mutable claimedCandidate = false

        for dueCandidate in dueCandidates do
            if localObservationIncrementalWorkBlocked () then
                match tryClaimLocalObservationCandidate scheduler dueCandidate now with
                | Some _ -> claimedCandidate <- true
                | None -> ()
            else
                match tryGetActiveGraceUpdateMarkerObservationBoundary () with
                | ActiveMarker markerObservedAt when dueCandidate.LastSeenAt < markerObservedAt -> ()
                | markerBoundary ->
                    match tryClaimLocalObservationCandidate scheduler dueCandidate now with
                    | Some candidate ->
                        claimedCandidate <- true

                        let candidateQueuedWork =
                            match markerBoundary with
                            | AmbiguousMarkerBoundary reason ->
                                recordLocalObservationConfidenceLoss reason
                                false
                            | ActiveMarker _ -> false
                            | NoActiveMarker ->
                                match candidate.Scope with
                                | Some scope when not (watchObservationScopeMatchesCurrent scope) ->
                                    recordLocalObservationConfidenceLoss
                                        $"raw local observation scope changed before claim for {candidate.FullPath}; incremental work was rejected."

                                    false
                                | _ ->
                                    match candidate.Kind with
                                    | CreatedOrChanged ->
                                        let removalQueuedWork =
                                            if candidate.RequiresRemovalProof then
                                                applyDeletedLocalObservationCandidate candidate.FullPath candidate.LastSeenAt
                                            else
                                                false

                                        let finalQueuedWork = applyCreatedOrChangedLocalObservationCandidate candidate.FullPath candidate.LastSeenAt

                                        removalQueuedWork || finalQueuedWork
                                    | Changed ->
                                        let removalQueuedWork =
                                            if candidate.RequiresRemovalProof then
                                                applyDeletedLocalObservationCandidate candidate.FullPath candidate.LastSeenAt
                                            else
                                                false

                                        let finalQueuedWork = applyChangedLocalObservationCandidate candidate.FullPath candidate.LastSeenAt

                                        removalQueuedWork || finalQueuedWork
                                    | Deleted -> applyDeletedLocalObservationCandidate candidate.FullPath candidate.LastSeenAt

                        queuedPendingWork <- queuedPendingWork || candidateQueuedWork
                    | None -> ()

        if claimedCandidate || queuedPendingWork || hasPendingLocalObservationCandidates () then
            publishPendingWatchWorkTransitionIfNeeded ()

    /// Drains due local candidates at a caller-supplied instant for deterministic Watch tests.
    let internal processDueLocalObservationCandidatesForWatchTests now = processDueLocalObservationCandidates now

    /// Applies an observation immediately only for direct callback harnesses that did not start the Watch lifetime.
    let private processLocalObservationImmediately kind fullPath =
        if localObservationIncrementalWorkBlocked () then
            ()
        else
            let observedAt = DateTime.UtcNow

            let queuedPendingWork =
                match kind with
                | CreatedOrChanged -> applyCreatedOrChangedLocalObservationCandidate fullPath observedAt
                | Changed -> applyChangedLocalObservationCandidate fullPath observedAt
                | Deleted -> applyDeletedLocalObservationCandidate fullPath observedAt

            if queuedPendingWork then
                publishPendingWatchWorkTransitionIfNeeded ()

    /// Drains zero-window test candidates before reporting whether Watch still owes a Grace Status refresh pass.
    let internal graceStatusHasChangedForWatchTests () =
        processDueLocalObservationCandidates DateTime.UtcNow
        graceStatusHasChanged

    /// Completes startup only when recovery did not leave Watch in another runtime mode or with pending resync work.
    let private promoteStartupModeIfRecoverySucceeded () =
        if
            currentGraceWatchRuntimeMode () = GraceWatchRuntimeMode.StartingUp
            && not (isGraceWatchResyncPending ())
        then
            setGraceWatchRuntimeMode GraceWatchRuntimeMode.HealthyIncremental

    /// Completes startup for tests that verify failed recovery does not resume incremental mode.
    let internal promoteStartupModeIfRecoverySucceededForWatchTests () = promoteStartupModeIfRecoverySucceeded ()

    /// Publishes a non-incremental IPC snapshot so other Grace processes do not trust stale Watch status during resync.
    let private publishGraceWatchResyncRequired () =
        let hasPendingWork = hasPendingWatchWork ()
        let emptyDirectoryIds = HashSet<DirectoryVersionId>()

        try
            lock watchStatusPublishLock (fun () -> setGraceWatchHasPendingWorkForStatus hasPendingWork)

            let writeTask =
                match currentGraceWatchRuntimeMode () with
                | GraceWatchRuntimeMode.Suspended ->
                    updateGraceWatchInterprocessFileForSuspendedMode nonIncrementalPendingWorkPublicationStatus (Some emptyDirectoryIds)
                | _ -> updateGraceWatchInterprocessFile nonIncrementalPendingWorkPublicationStatus (Some emptyDirectoryIds)

            writeTask.GetAwaiter().GetResult()

            let resyncRequiredWasPublished =
                try
                    inspectGraceWatchStatus().GetAwaiter().GetResult()
                    |> isGraceWatchResyncRequiredStatusPublished
                with _ ->
                    false

            lock watchStatusPublishLock (fun () -> lastPublishedHasPendingWatchWork <- if resyncRequiredWasPublished then Some hasPendingWork else None)

            if not resyncRequiredWasPublished then
                logToAnsiConsole Colors.Important $"Grace Watch will retry resync-required status publication on the next transition check."
        with ex ->
            lock watchStatusPublishLock (fun () -> lastPublishedHasPendingWatchWork <- None)
            logToAnsiConsole Colors.Error $"Grace Watch could not publish resync-required status: {ex.Message}."

    /// Suspends only the resync attempt that observed the failure, preserving newer overflow requests.
    let private suspendGraceWatchAttemptAfterFailedRecovery attempt reason =
        if isGraceWatchResyncAttemptActive attempt then
            retainFileRecoveryEvidenceFromPendingWork pendingFileWorkMatchesCurrentScope

            quarantinePendingWatchWork reason pendingFileWorkMatchesCurrentScope |> ignore

            setGraceWatchRuntimeMode GraceWatchRuntimeMode.Suspended

            if tryClearGraceWatchResyncAttempt attempt then
                pendingResyncUpload <- None
                publishGraceWatchResyncRequired ()
                logToAnsiConsole Colors.Error $"Grace Watch suspended incremental processing: {reason}."
            else
                setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing

                logToAnsiConsole Colors.Important $"Grace Watch kept newer resync attempt pending after stale attempt {attempt} failed."
        else
            logToAnsiConsole Colors.Important $"Grace Watch ignored stale resync failure for attempt {attempt} because a newer resync attempt is pending."

    /// Requests a scan-derived resync, retaining only file evidence selected by the caller's current recovery boundary.
    let private requestGraceWatchExplicitResyncCore reason retainPendingFile =
        lock graceWatchResyncTransitionLock (fun () ->
            pendingWatchUpload <- None
            retainFileRecoveryEvidenceFromPendingWork retainPendingFile

            let startupReplayRowsDurablyTerminal = quarantinePendingWatchWork reason retainPendingFile

            resyncSaveRetry <- None
            pendingResyncUpload <- None
            Interlocked.Increment(&graceWatchResyncGeneration) |> ignore

            if startupReplayRowsDurablyTerminal then
                setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing
            else
                setGraceWatchRuntimeMode GraceWatchRuntimeMode.Suspended

            publishGraceWatchResyncRequired ()

            if startupReplayRowsDurablyTerminal then
                logToAnsiConsole Colors.Important $"Grace Watch requires an explicit resync before incremental observations can resume: {reason}."
            else
                logToAnsiConsole
                    Colors.Error
                    $"Grace Watch suspended incremental processing because startup replay journal rows could not be made terminal after confidence loss: {reason}.")

    /// Requests a scan-derived resync and quarantines stale observations while retaining current-scope file evidence through recovery.
    let private requestGraceWatchExplicitResync reason = requestGraceWatchExplicitResyncCore reason pendingFileWorkMatchesCurrentScope

    /// Blocks direct callbacks and requests exact resync after marker completion can no longer prove the source of a filesystem observation.
    let private requestGraceWatchMarkerCompletionConfidenceLossResync reason =
        lock graceWatchResyncTransitionLock (fun () ->
            Volatile.Write(&markerCompletionConfidenceLossActive, 1)
            requestGraceWatchExplicitResync reason)

    /// Requests a scan-derived resync while retaining every current-scope file whose final bytes still block clean recovery.
    let private requestGraceWatchExplicitResyncRetainingPendingFiles reason = requestGraceWatchExplicitResyncCore reason pendingFileWorkMatchesCurrentScope

    /// Requests explicit resync for tests that exercise confidence-loss and deferred-observation behavior.
    let internal requestGraceWatchExplicitResyncForWatchTests reason = requestGraceWatchExplicitResync reason

    /// Widens Watch's Library exclusion to every root that any catalog read during this Watch lifetime marked as
    /// Library-owned. Excluding both old and new roots means version control never publishes a Library file, including
    /// one in a Library this copy's sync hasn't switched to yet. Work Watch queued before a root was added was classified under the old catalog, so an
    /// added root requests a resync that drops queued files the wider exclusion now covers and rescans with it. Call this
    /// from Watch's own async flow: the shared path policy it sets is async-local, and Watch's startup policy lifetime
    /// restores the original value when Watch exits.
    let private widenWatchLibraryExclusion (libraries: string array) =
        let snapshot = currentWatchIgnoreSnapshot ()
        let widened = HashSet<string>(snapshot.Libraries, StringComparer.OrdinalIgnoreCase)

        let added = libraries |> Array.filter (fun library -> widened.Add(library))

        if added.Length > 0 then
            let widenedLibraries = Seq.toArray widened
            activeWatchIgnoreSnapshot <- Some { snapshot with Libraries = widenedLibraries }
            beginLibraryPolicy widenedLibraries |> ignore

            // An edit under a new root may have arrived before Watch knew to queue it for Library sync.
            requestLibraryWake ()

            requestGraceWatchExplicitResyncCore $"""the Library catalog added {String.Join(", ", added)}""" (fun pendingFile ->
                pendingFileWorkMatchesCurrentScope pendingFile
                && classifyRepositoryPathForWatch RepositoryPathKind.FilePath pendingFile.FullPath
                   <> RepositoryPathClassification.Library)

    /// Widens Library exclusion for focused Watch tests.
    let internal widenWatchLibraryExclusionForWatchTests libraries = widenWatchLibraryExclusion libraries

    let private pendingTransitionConfigurationReloadLock = obj ()
    let mutable private pendingTransitionConfigurationReloadReason: string option = None
    /// Advances whenever a newer branch transition supersedes an in-flight configuration retry.
    let mutable private pendingTransitionConfigurationReloadGeneration = 0L
    /// Prevents concurrent timer passes from activating the same pending branch configuration twice.
    let mutable private pendingTransitionConfigurationReloadInProgress = false
    let private pendingTransitionConfigurationReloadStatusPublicationProbeLock = obj ()
    /// Holds the deterministic test probe that pauses a claimed retry after target activation and before IPC publication.
    let mutable private pendingTransitionConfigurationReloadStatusPublicationProbe = ignore

    /// Runs the deterministic test probe after the target configuration is active but before its required non-incremental IPC publication.
    let private runPendingTransitionConfigurationReloadStatusPublicationProbe () =
        let probe = lock pendingTransitionConfigurationReloadStatusPublicationProbeLock (fun () -> pendingTransitionConfigurationReloadStatusPublicationProbe)

        probe ()

    /// Installs a deterministic retry/publication interleaving probe for Watch tests.
    let internal setPendingTransitionConfigurationReloadStatusPublicationProbeForWatchTests probe =
        lock pendingTransitionConfigurationReloadStatusPublicationProbeLock (fun () -> pendingTransitionConfigurationReloadStatusPublicationProbe <- probe)

    /// Restores the production no-op retry/publication probe after Watch tests.
    let internal resetPendingTransitionConfigurationReloadStatusPublicationProbeForWatchTests () =
        lock pendingTransitionConfigurationReloadStatusPublicationProbeLock (fun () -> pendingTransitionConfigurationReloadStatusPublicationProbe <- ignore)

    /// Reports whether a target configuration retry remains pending after a deterministic Watch test interleaving.
    let internal hasPendingTransitionConfigurationReloadForWatchTests () =
        lock pendingTransitionConfigurationReloadLock (fun () -> pendingTransitionConfigurationReloadReason.IsSome)

    /// Defers target-branch configuration activation until the existing resync loop can retry it without trusting the source snapshot.
    let private deferTransitionConfigurationReload reason =
        lock pendingTransitionConfigurationReloadLock (fun () ->
            pendingTransitionConfigurationReloadGeneration <- pendingTransitionConfigurationReloadGeneration + 1L

            pendingTransitionConfigurationReloadReason <- Some reason)

        requestGraceWatchExplicitResync reason

    /// Retries one claimed target-branch activation without holding the pending-reload monitor across IPC publication or other side effects.
    let private tryReloadPendingTransitionConfiguration () =
        let mutable claimedReload: (int64 * string) option = None

        let noReloadWasPending =
            lock pendingTransitionConfigurationReloadLock (fun () ->
                match pendingTransitionConfigurationReloadReason with
                | None -> true
                | Some _ when pendingTransitionConfigurationReloadInProgress -> false
                | Some reason ->
                    pendingTransitionConfigurationReloadInProgress <- true
                    claimedReload <- Some(pendingTransitionConfigurationReloadGeneration, reason)
                    false)

        match claimedReload with
        | None -> noReloadWasPending
        | Some(generation, reason) ->
            let wasSuspended = currentGraceWatchRuntimeMode () = GraceWatchRuntimeMode.Suspended

            try
                reloadConfigurationForTransitionCompletion ()
                rebindUpdateMarkerWatcherAfterTransitionCompletion ()
                runPendingTransitionConfigurationReloadStatusPublicationProbe ()
                // Current now identifies the target branch. Publish its existing non-incremental contract before recovery can block.
                publishGraceWatchResyncRequired ()

                lock pendingTransitionConfigurationReloadLock (fun () ->
                    pendingTransitionConfigurationReloadInProgress <- false

                    if pendingTransitionConfigurationReloadGeneration = generation then
                        pendingTransitionConfigurationReloadReason <- None
                        true
                    else
                        // A marker-deletion failure arrived while this retry was outside the lock; preserve its newer retry.
                        false)
            with ex ->
                lock pendingTransitionConfigurationReloadLock (fun () -> pendingTransitionConfigurationReloadInProgress <- false)

                if wasSuspended then
                    setGraceWatchRuntimeMode GraceWatchRuntimeMode.Suspended
                else
                    setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing

                logToAnsiConsole
                    Colors.Important
                    $"Grace Watch retained degraded recovery because target branch configuration reload is still unavailable: {ex.Message}. {reason}"

                false

    /// Schedules the next timer-driven identity attempt or classifies the final path before bounded exhaustion selects resync recovery.
    let private retryPendingFileStabilization (pendingFile: PendingFileWorkSnapshot) (now: DateTime) (reason: string) =
        let attemptsAfterFailure = pendingFile.StabilizationAttempts + 1

        if attemptsAfterFailure >= stableFileIdentityMaximumAttempts then
            let pendingPair = KeyValuePair(pendingFile.FullPath, pendingFile)

            match finalPathKindForFullPath pendingFile.FullPath with
            | FinalPathMissing ->
                if (filesToProcess :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Remove(pendingPair) then
                    requestGraceWatchExplicitResyncRetainingPendingFiles
                        $"Watch could not compute stable final identity for {pendingFile.FullPath} after {stableFileIdentityMaximumAttempts} attempts because the final path remained absent: {reason}"
            | FinalPathFile
            | FinalPathDirectory ->
                let exhaustedPendingFile = { pendingFile with StabilizationAttempts = attemptsAfterFailure; RetryNotBeforeUtc = now }

                if filesToProcess.TryUpdate(pendingFile.FullPath, exhaustedPendingFile, pendingFile) then
                    requestGraceWatchExplicitResyncRetainingPendingFiles
                        $"Watch could not compute stable final identity for {pendingFile.FullPath} after {stableFileIdentityMaximumAttempts} attempts: {reason}"
        else
            let retryNotBeforeUtc =
                if isLocalObservationCandidateSchedulingActive () then
                    now.AddSeconds(float attemptsAfterFailure)
                else
                    now

            let updatedPendingFile = { pendingFile with StabilizationAttempts = attemptsAfterFailure; RetryNotBeforeUtc = retryNotBeforeUtc }

            if filesToProcess.TryUpdate(pendingFile.FullPath, updatedPendingFile, pendingFile) then
                logToAnsiConsole
                    Colors.Important
                    $"Grace Watch deferred stable identity attempt {attemptsAfterFailure + 1} for {pendingFile.FullPath}: {reason}"

    /// Defers a storage-side retry without spending local stabilization attempts for bytes already proven locally.
    let private retryPendingFileUpload (pendingFile: PendingFileWorkSnapshot) (now: DateTime) (reason: string) =
        if not (pendingFileWorkMatchesCurrentScope pendingFile) then
            discardStaleFileRecoveryStateForScopeChangedPath pendingFile

            requestGraceWatchExplicitResyncRetainingPendingFiles $"Watch file identity scope changed after stable bytes were proven for {pendingFile.FullPath}."
        else
            let retryPendingFile = { pendingFile with RetryNotBeforeUtc = now.AddSeconds(1.0) }

            if filesToProcess.TryUpdate(pendingFile.FullPath, retryPendingFile, pendingFile) then
                logToAnsiConsole
                    Colors.Important
                    $"Grace Watch deferred storage upload for proven bytes at {pendingFile.FullPath}; the same generation remains queued for the next timer tick: {reason}"

    /// Replaces the stabilization clock for deterministic Watch retry tests.
    let internal setStableFileIdentityNowForWatchTests (now: unit -> DateTime) = stableFileIdentityNowForWatch <- now

    /// Reports the local stabilization attempts still charged to one queued file generation.
    let internal pendingFileStabilizationAttemptsForWatchTests fullPath =
        let mutable pendingFile = Unchecked.defaultof<PendingFileWorkSnapshot>

        if filesToProcess.TryGetValue(fullPath, &pendingFile) then
            Some pendingFile.StabilizationAttempts
        else
            None

    /// Creates a storage-side failure for tests after the local file identity has already been established.
    let internal stableFileUploadFailureForWatchTests message = StableFileUploadFailureException(message, null) :> Exception

    /// Counts quarantined observations for tests that verify confidence loss does not replay stale work.
    let internal quarantinedWatchObservationCountForWatchTests () = Volatile.Read(&quarantinedWatchObservationCount)

    /// Verifies a reloaded branch configuration has enough identity to own a branch-scoped Watch IPC file.
    let private isTransitionCompletionConfigurationCoherent () =
        let current = Current()

        let hasRepositoryIdentity =
            current.RepositoryId <> RepositoryId.Empty
            || not (String.IsNullOrWhiteSpace(string current.RepositoryName))

        let hasBranchIdentity =
            current.BranchId <> BranchId.Empty
            || not (String.IsNullOrWhiteSpace(string current.BranchName))

        hasRepositoryIdentity
        && hasBranchIdentity
        && not (String.IsNullOrWhiteSpace current.RootDirectory)
        && Directory.Exists(current.RootDirectory)

    /// Verifies a reloaded GraceStatus can support a trusted incremental Watch snapshot after branch switch.
    let private isTransitionCompletionGraceStatusCoherent (status: GraceStatus) =
        let hasRootIdentity =
            status.RootDirectoryId <> DirectoryVersionId.Empty
            && not (String.IsNullOrWhiteSpace($"{status.RootDirectorySha256Hash}"))
            && not (String.IsNullOrWhiteSpace($"{status.RootDirectoryBlake3Hash}"))

        let mutable rootDirectoryVersion = LocalDirectoryVersion.Default

        hasRootIdentity
        && not (isNull status.Index)
        && status.Index.TryGetValue(status.RootDirectoryId, &rootDirectoryVersion)
        && rootDirectoryVersion.Sha256Hash = status.RootDirectorySha256Hash
        && rootDirectoryVersion.Blake3Hash = status.RootDirectoryBlake3Hash

    /// Publishes a branch-scoped non-incremental transition snapshot when Watch cannot safely resume.
    let private publishNonIncrementalTransitionCompletionStatus context =
        let emptyDirectoryIds = HashSet<DirectoryVersionId>()
        let nonIncrementalStatus = nonIncrementalPendingWorkPublicationStatus

        publishWatchIpcWithFreshPendingWorkProbe nonIncrementalStatus emptyDirectoryIds (fun () ->
            match currentGraceWatchRuntimeMode () with
            | GraceWatchRuntimeMode.Suspended -> updateGraceWatchInterprocessFileForSuspendedMode nonIncrementalStatus (Some emptyDirectoryIds)
            | _ -> updateGraceWatchInterprocessFile nonIncrementalStatus (Some emptyDirectoryIds))

        logToAnsiConsole Colors.Important $"Grace Watch published non-incremental IPC for branch transition completion: {context}."

    /// Removes the previous branch IPC snapshot so stale healthy status cannot survive a branch transition.
    let private retirePreviousBranchWatchIpc previousIpcFileName =
        if File.Exists(previousIpcFileName) then
            retirePreviousBranchWatchIpcForTransitionCompletion previousIpcFileName

            logToAnsiConsole Colors.Important $"Grace Watch retired previous branch IPC before completing branch transition: {previousIpcFileName}."

        not (File.Exists(previousIpcFileName))

    /// Verifies that the previous branch IPC no longer exposes a healthy incremental shortcut.
    let private previousBranchWatchIpcRetiredOrNonIncremental previousIpcFileName =
        if not (File.Exists(previousIpcFileName)) then
            true
        else
            try
                let inspection = inspectGraceWatchStatus().GetAwaiter().GetResult()

                String.Equals(IpcFileName(), previousIpcFileName, watchPathComparison)
                && isGraceWatchResyncRequiredStatusPublished inspection
            with _ ->
                false

    /// Retries deletion or downgrades the previous branch IPC before Watch abandons that branch identity.
    let private retryOrDowngradePreviousBranchWatchIpc previousIpcFileName failure =
        requestGraceWatchExplicitResync $"previous branch IPC retirement failed: {failure}"

        let maxAttempts = 3
        let mutable attempt = 1
        let mutable verified = previousBranchWatchIpcRetiredOrNonIncremental previousIpcFileName

        while not verified && attempt < maxAttempts do
            runPreviousBranchIpcDowngradeRetryProbe ()

            Thread.Sleep(TimeSpan.FromMilliseconds(float (attempt * 25)))
            attempt <- attempt + 1

            try
                retirePreviousBranchWatchIpc previousIpcFileName |> ignore
            with ex ->
                logToAnsiConsole
                    Colors.Important
                    $"Grace Watch retry {attempt} could not retire previous branch IPC before transition completion: {ex.Message}."

            if File.Exists(previousIpcFileName) then
                publishGraceWatchResyncRequired ()

            verified <- previousBranchWatchIpcRetiredOrNonIncremental previousIpcFileName

        if not verified then
            logToAnsiConsole
                Colors.Error
                $"Grace Watch could not verify previous branch IPC was retired or downgraded after {attempt} attempts; target branch IPC publication is deferred."

        verified

    /// Publishes a target-branch non-incremental snapshot when old IPC retirement is temporarily blocked and returns any deferred reload reason.
    let private publishNonIncrementalTransitionCompletionAfterRetireFailure completedUtc failure =
        clearSignalRBranchSubscriptionForTransition ()
        let previousIpcFileName = IpcFileName()

        logToAnsiConsole
            Colors.Error
            $"Grace Watch could not retire previous branch IPC after transition marker deletion at {completedUtc:O}; verifying old IPC downgrade before target publication: {failure}."

        let retired = retryOrDowngradePreviousBranchWatchIpc previousIpcFileName failure

        let deferredReason =
            Grace.CLI.WatchSession.activateBranchAfterRetireFailure retired (fun () ->
                reloadConfigurationForTransitionCompletion ()
                rebindUpdateMarkerWatcherAfterTransitionCompletion ()
                publishNonIncrementalTransitionCompletionStatus $"previous branch IPC retirement failed: {failure}")

        deferredReason
        |> Option.iter (fun reason -> logToAnsiConsole Colors.Important $"{reason} Grace Watch will try again on the next timer tick.")

        deferredReason

    /// Completes a Grace-owned branch transition, then records any failed target activation after releasing the status publication monitor.
    let private completeGraceUpdateTransitionAfterMarkerDeletion completedUtc =
        localCurrentBranchReferenceEchoLedger.Clear()

        let deferredTransitionConfigurationReloadReason =
            lock watchStatusPublishLock (fun () ->
                let mutable deferredConfigurationReloadReason = None

                recordGraceUpdateMarkerCompletedUtc completedUtc
                clearSignalRBranchSubscriptionForTransition ()
                let previousIpcFileName = IpcFileName()

                let previousIpcRetired =
                    try
                        let retired = retirePreviousBranchWatchIpc previousIpcFileName

                        if not retired then
                            deferredConfigurationReloadReason <-
                                publishNonIncrementalTransitionCompletionAfterRetireFailure completedUtc "previous branch IPC still existed after delete"

                        retired
                    with ex ->
                        deferredConfigurationReloadReason <- publishNonIncrementalTransitionCompletionAfterRetireFailure completedUtc ex.Message
                        false

                if previousIpcRetired then
                    runBranchTransitionCompletionAfterRetireProbe ()

                    let reloadedConfiguration =
                        try
                            reloadConfigurationForTransitionCompletion ()
                            rebindUpdateMarkerWatcherAfterTransitionCompletion ()
                            true
                        with ex ->
                            graceStatusHasChanged <- true

                            lastPublishedHasPendingWatchWork <- None

                            deferredConfigurationReloadReason <-
                                Some $"branch transition completion could not reload target configuration after marker deletion: {ex.Message}"

                            logToAnsiConsole
                                Colors.Error
                                $"Grace Watch could not reload configuration or rebind marker watcher after transition marker deletion at {completedUtc:O}; old branch IPC will not be republished: {ex.Message}."

                            false

                    if reloadedConfiguration then
                        use _ = holdConfigurationVersionForWatchStatus ()

                        try
                            let refreshedStatus = readGraceStatusFileForTransitionCompletion().GetAwaiter().GetResult()

                            graceStatus <- refreshedStatus
                            updateGraceStatusDirectoryIds graceStatus

                            if
                                isTransitionCompletionConfigurationCoherent ()
                                && isTransitionCompletionGraceStatusCoherent graceStatus
                            then
                                if
                                    currentGraceWatchRuntimeMode () = GraceWatchRuntimeMode.HealthyIncremental
                                    && not (isGraceWatchResyncPending ())
                                then
                                    try
                                        refreshSignalRSubscriptionsAndReplayAfterTransitionCompletion ()

                                        let transitionPublicationVerified =
                                            tryPublishWatchIpcWithFreshPendingWorkProbe graceStatus graceStatusDirectoryIds (fun () ->
                                                updateGraceWatchInterprocessFile graceStatus (Some graceStatusDirectoryIds))

                                        if transitionPublicationVerified then
                                            logToAnsiConsole
                                                Colors.Important
                                                $"Grace Watch completed branch transition from marker deletion at {completedUtc:O}; incremental observations may resume for {Current().BranchName}."
                                        else
                                            requestGraceWatchExplicitResync "branch transition completion could not verify new branch IPC publication"
                                    with ex ->
                                        requestGraceWatchExplicitResync
                                            "branch transition completion could not refresh SignalR subscriptions and request cursor replay"

                                        logToAnsiConsole
                                            Colors.Error
                                            $"Grace Watch completed branch transition but could not refresh SignalR subscriptions and request current-branch cursor replay before healthy target IPC publication: {ex.Message}."
                                else
                                    publishNonIncrementalTransitionCompletionStatus
                                        $"runtime mode is {currentGraceWatchRuntimeMode ()} and resync pending is {isGraceWatchResyncPending ()}"
                            else
                                requestGraceWatchExplicitResync "branch transition completion reloaded incoherent configuration or GraceStatus"
                        with ex ->
                            requestGraceWatchExplicitResync $"branch transition completion could not reload GraceStatus: {ex.Message}"

                deferredConfigurationReloadReason)

        deferredTransitionConfigurationReloadReason
        |> Option.iter deferTransitionConfigurationReload

    /// Combines status differences without applying the same filesystem observation twice.
    let internal mergeStatusDifferences (first: List<FileSystemDifference>) (second: List<FileSystemDifference>) =
        let merged = List<FileSystemDifference>()
        let mutable index: HashSet<FileSystemDifference> option = None

        /// Avoid building a set for small batches or repeated deliveries of a few changes.
        let inline addIfMissing (difference: FileSystemDifference) =
            let isNew =
                match index with
                | Some seen -> seen.Add(difference)
                | None when merged.Count < 10 ->
                    let mutable i = 0

                    while i < merged.Count && not (statusDifferenceMatches merged[i] difference) do
                        i <- i + 1

                    i = merged.Count
                | None ->
                    let comparer = StringComparer.FromComparison watchPathComparison

                    /// Hash the same kinds and normalized path that statusDifferenceMatches compares.
                    let hash (item: FileSystemDifference) =
                        HashCode.Combine(item.DifferenceType, item.FileSystemEntryType, comparer.GetHashCode(normalizeRelativePath item.RelativePath))

                    // The second batch may replay the first, so reserve space for the larger input.
                    let seen = HashSet<FileSystemDifference>(max first.Count second.Count, HashIdentity.FromFunctions hash statusDifferenceMatches)
                    seen.UnionWith(merged)
                    index <- Some seen
                    seen.Add(difference)

            if isNew then
                merged.Add(difference)

        for difference in first do
            addIfMissing difference

        for difference in second do
            addIfMissing difference

        merged

    /// Checks whether a difference came from uploaded file work that newer event-derived upload state can supersede.
    let private isUploadedFileAddOrChangeDifference (difference: FileSystemDifference) =
        difference.FileSystemEntryType = FileSystemEntryType.File
        && (difference.DifferenceType = DifferenceType.Add
            || difference.DifferenceType = DifferenceType.Change)

    /// Checks whether uploaded identity data exists for a repository-relative path.
    let private hasUploadedFileVersionForPath (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath

        uploadedFileVersions.Values
        |> Seq.exists (fun uploadedFileVersion ->
            String.Equals(normalizeRelativePath uploadedFileVersion.RelativePath, normalizedRelativePath, watchPathComparison))

    /// A matching current event keeps the original pending record. Only the remaining processed paths need a live upload check.
    let private pathsRequiringUploadCheck (processedPaths: string array) (events: List<FileSystemDifference>) comparison differenceType =
        let paths = HashSet<string>(processedPaths, stringComparerForWatchPathComparison comparison)

        for difference in events do
            if
                difference.FileSystemEntryType = FileSystemEntryType.File
                && difference.DifferenceType = differenceType
            then
                paths.Remove(normalizeRelativePath difference.RelativePath) |> ignore

        paths

    /// Combines retryable pending differences with the current event-derived result for the same watch pass.
    let internal mergeCurrentStatusDifferences
        (hasUploadedFileVersionForPath: RelativePath -> bool)
        (processedFilePaths: RelativePath seq)
        (pendingDifferences: List<FileSystemDifference>)
        (eventDerivedDifferences: List<FileSystemDifference>)
        =
        let retainedPendingDifferences = List<FileSystemDifference>()

        let processedUploadedPaths = processedFilePaths |> Seq.map normalizeRelativePath |> Seq.toArray

        let indexes =
            if pendingDifferences.Count <= 8 || processedUploadedPaths.Length = 0 then
                None
            else
                Some(Dictionary<struct (StringComparison * DifferenceType), HashSet<string>>())

        /// Scan small retries directly, using the current comparison for each path.
        let scanForUploadCheck (difference: FileSystemDifference) path =
            processedUploadedPaths
            |> Array.exists (fun processedPath -> String.Equals(path, processedPath, watchPathComparison))
            && not (eventDerivedDifferences.Exists(statusDifferenceMatches difference))

        /// Index only the file kinds and comparison policies encountered in this pass.
        let needsUploadCheck (difference: FileSystemDifference) path comparison =
            match indexes with
            | None -> scanForUploadCheck difference path
            | Some byComparisonAndKind ->
                let key = struct (comparison, difference.DifferenceType)

                let paths =
                    match byComparisonAndKind.TryGetValue(key) with
                    | true, paths -> paths
                    | false, _ ->
                        let paths = pathsRequiringUploadCheck processedUploadedPaths eventDerivedDifferences comparison difference.DifferenceType
                        byComparisonAndKind.Add(key, paths)
                        paths

                // A configuration reload can change the policy while the index is being built.
                if watchPathComparison = comparison then
                    paths.Contains(path)
                else
                    scanForUploadCheck difference path

        for pendingDifference in pendingDifferences do
            let supersededUploadedDifference =
                if
                    isUploadedFileAddOrChangeDifference pendingDifference
                    && processedUploadedPaths.Length > 0
                then
                    let path = normalizeRelativePath pendingDifference.RelativePath
                    let comparison = watchPathComparison

                    // Uploads can be retired during resync. Recheck membership if the path policy changed during the live lookup.
                    needsUploadCheck pendingDifference path comparison
                    && hasUploadedFileVersionForPath pendingDifference.RelativePath
                    && (comparison = watchPathComparison
                        || needsUploadCheck pendingDifference path watchPathComparison)
                else
                    false

            if not supersededUploadedDifference then
                retainedPendingDifferences.Add(pendingDifference)

        mergeStatusDifferences retainedPendingDifferences eventDerivedDifferences

    /// Clears inherited pending watch work for tests values so explicitly scoped access commands do not target child resources accidentally.
    let internal clearPendingWatchWorkForTests () =
        pendingWatchUpload <- None
        clearLocalObservationCandidateScheduler ()
        localCurrentBranchReferenceEchoLedger.Clear()
        setLocalObservationCandidateSchedulingActive false
        Volatile.Write(&markerCompletionConfidenceLossActive, 0)
        Volatile.Write(&localObservationConfidenceLossActive, 0)
        lock localObservationConfidenceLossLock (fun () -> localObservationConfidenceLossReason <- None)
        filesToProcess.Clear()
        fileRecoveryEvidence.Clear()
        directoriesToProcess.Clear()
        statusUpdateTriggers.Clear()
        uploadedFileVersions.Clear()
        lock processedFileRelativePathsPendingStatusLock (fun () -> processedFileRelativePathsPendingStatus.Clear())
        lock canceledFileUploadDeleteRelativePathsLock (fun () -> canceledFileUploadDeleteRelativePaths.Clear())
        setGraceWatchPendingWorkStatusFlag false
        clearPendingStatusDifferencesForTests ()
        lock pendingStatusDifferencesLock (fun () -> pendingStatusDifferenceReplaySequences.Clear())
        clearGraceWatchResyncPending ()

        lock pendingTransitionConfigurationReloadLock (fun () ->
            pendingTransitionConfigurationReloadReason <- None
            pendingTransitionConfigurationReloadGeneration <- 0L
            pendingTransitionConfigurationReloadInProgress <- false)

        Interlocked.Exchange(&quarantinedWatchObservationCount, 0) |> ignore

        Interlocked.Exchange(&statusUpdateTriggerGeneration, 0L) |> ignore

        Interlocked.Exchange(&fileUploadWorkGeneration, 0L) |> ignore

        Interlocked.Exchange(&directoryWorkGeneration, 0L) |> ignore

        Interlocked.Exchange(&graceStatusRefreshGeneration, 0L) |> ignore

        Interlocked.Exchange(&localStatusRevisionCheckGeneration, 0L) |> ignore

        Volatile.Write(&lastKnownLocalStatusRevision, 0L)
        Volatile.Write(&localStatusRevisionInitialized, 0)

        stableFileIdentityNowForWatch <- fun () -> DateTime.UtcNow

        graceStatus <- GraceStatus.Default
        clearPublishedWatchObservationScope ()
        graceStatusHasChanged <- false

        lock watchStatusPublishLock (fun () ->
            lastPublishedHasPendingWatchWork <- None
            setGraceWatchHasPendingWorkForStatus false)

        lock pendingWatchReasonDiagnosticLock (fun () -> lastReportedPendingWatchReasons <- None)
        resetPendingWatchReasonDiagnosticForWatchTests ()

        readGraceStatusFileForDeletedPathClassification <- readGraceStatusFile
        readGraceStatusFileForPendingWorkTransition <- readGraceStatusFile
        readGraceStatusFileForTransitionCompletion <- readGraceStatusFile
        clearShouldIgnoreCache ()
        resetBeforeWatchStatusCommitProbeForWatchTests ()
        resetBranchTransitionCompletionAfterRetireProbeForWatchTests ()
        resetBeforeGraceWatchResyncAttemptRetirementProbeForWatchTests ()
        resetAfterGraceWatchResyncRecoveryProvisionalCleanPublicationProbeForWatchTests ()
        resetPendingTransitionConfigurationReloadStatusPublicationProbeForWatchTests ()
        resetSignalRSubscriptionRefreshForWatchTests ()
        resetWatchJournalClientsForWatchTests ()
        enumerateFilesForDirectoryUpload <- fun directoryPath -> Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories)
        enumerateDirectoriesForDirectoryStatusAdd <- enumerateDirectoriesForDirectoryStatusAddWithPruning
        clearGraceUpdateMarkerDeletedUtcForReset ()
        clearCurrentGraceUpdateMarkerCompletedSidecar ()
        watchPathComparison <- defaultWatchPathComparison ()
        watchPathComparisonOverride <- None
        watchPathComparisonConfiguredRoot <- None
        ensureObservedGraceUpdateMarkerPathComparer ()
        configureLocalObservationCandidateScheduler TimeSpan.Zero
        repositoryPathCaseInsensitiveLookupForWatch <- detectRepositoryPathCaseInsensitiveLookup
        fileExistsForWatchFinalPath <- File.Exists
        directoryExistsForWatchFinalPath <- Directory.Exists
        createLocalFileVersionForWatchStatus <- createLocalFileVersion
        setGraceWatchRuntimeMode GraceWatchRuntimeMode.HealthyIncremental
        setLastScanForDifferencesSuccessfulForWatchTests true

    /// Coordinates pending watch work snapshot for tests behavior for this CLI command path.
    let internal pendingWatchWorkSnapshotForTests () =
        processDueLocalObservationCandidates DateTime.UtcNow

        {
            FilesToProcess = filesToProcess.Keys.OrderBy(id).ToArray()
            DirectoriesToProcess = directoriesToProcess.Keys.OrderBy(id).ToArray()
            StatusUpdateTriggers = statusUpdateTriggers.Keys.OrderBy(id).ToArray()
        }

    /// Reads queued Watch work without draining a due local observation candidate for raw-callback boundary tests.
    let internal pendingWatchWorkSnapshotWithoutCandidateDrainForTests () =
        {
            FilesToProcess = filesToProcess.Keys.OrderBy(id).ToArray()
            DirectoriesToProcess = directoriesToProcess.Keys.OrderBy(id).ToArray()
            StatusUpdateTriggers = statusUpdateTriggers.Keys.OrderBy(id).ToArray()
        }

    /// Lists processed upload paths that are waiting for GraceStatus application in watch tests.
    let internal processedFileRelativePathsPendingStatusForWatchTests () =
        processedFileRelativePathsPendingStatusSnapshot ()
        |> Seq.map (fun processedFile -> string processedFile.RelativePath)
        |> Seq.sort
        |> Seq.toArray

    /// Coordinates status only trigger snapshot behavior for this CLI command path.
    let private statusOnlyTriggerSnapshot () = directoriesToProcess.Keys.ToArray(), snapshotStatusTriggers ()

    /// Coordinates drain status only triggers behavior for this CLI command path.
    let private drainStatusOnlyTriggers (directorySnapshot: string array) (statusTriggerSnapshot: StatusUpdateTriggerSnapshot array) =
        let mutable removedPendingDirectory = Unchecked.defaultof<PendingDirectoryWorkSnapshot>

        for directory in directorySnapshot do
            directoriesToProcess.TryRemove(directory, &removedPendingDirectory) |> ignore

        retireStatusTriggers statusTriggerSnapshot

    /// Drains the watch work proven by either a scan-derived update or the matched pre-derived differences.
    let private drainAppliedStatusWork
        (directorySnapshot: string array)
        (statusTriggerSnapshot: StatusUpdateTriggerSnapshot array)
        (appliedDifferences: List<FileSystemDifference>)
        =
        if appliedDifferences.Count = 0 then
            drainStatusOnlyTriggers directorySnapshot statusTriggerSnapshot
        else
            let directoryPathsToDrain =
                appliedDifferences
                |> Seq.filter (fun difference -> difference.FileSystemEntryType = FileSystemEntryType.Directory)
                |> Seq.map (fun difference -> string difference.RelativePath)
                |> fun paths -> HashSet<string>(paths, stringComparerForWatchPathComparison watchPathComparison)

            let statusTriggerPathsToDrain =
                appliedDifferences
                |> Seq.map (fun difference -> string difference.RelativePath)
                |> fun paths -> HashSet<string>(paths, stringComparerForWatchPathComparison watchPathComparison)

            let mutable removedPendingDirectory = Unchecked.defaultof<PendingDirectoryWorkSnapshot>

            for directory in directorySnapshot do
                if directoryPathsToDrain.Contains(directory) then
                    directoriesToProcess.TryRemove(directory, &removedPendingDirectory) |> ignore

            for statusTrigger in statusTriggerSnapshot do
                let statusTriggerRelativePath = RelativePath statusTrigger.RelativePath

                let statusTriggerResolvedByChild =
                    appliedDifferences
                    |> Seq.exists (fun difference -> isPathUnderDirectoryTrigger statusTriggerRelativePath difference.RelativePath)

                if
                    statusTriggerPathsToDrain.Contains(statusTrigger.RelativePath)
                    || statusTriggerResolvedByChild
                then
                    let pair = KeyValuePair(statusTrigger.RelativePath, statusTrigger.Generation)

                    (statusUpdateTriggers :> ICollection<KeyValuePair<string, int64>>).Remove(pair)
                    |> ignore

    /// Resolves signal raccess token result from command options, configuration, or local state.
    let resolveSignalRAccessTokenResult (tokenResult: Result<string option, string>) =
        match tokenResult with
        | Ok(Some token) when not (String.IsNullOrWhiteSpace token) -> Ok token
        | Ok _ ->
            Error $"No access token is available. Run `grace authenticate login` or set {Constants.EnvironmentVariables.GraceToken} before starting watch."
        | Error message -> Error $"Unable to acquire an access token for SignalR notifications: {message}"

    /// Reads signal raccess token from ParseResult, local configuration, or Grace ids.
    let private getSignalRAccessToken () =
        task {
            let! tokenResult = Grace.CLI.Command.Auth.tryGetAccessToken ()
            return resolveSignalRAccessTokenResult tokenResult
        }

    /// Defines the machine-readable payload emitted by `grace watch --check`.
    type private WatchCheckStatusDto =
        {
            IsRunning: bool
            CanUseIncrementalStatus: bool
            Mode: string
            Reason: string
            Message: string
            SafetyFlags: string array
            IsFresh: bool
            HasUsableRootSnapshot: bool
            HasDirectoryIndexSnapshot: bool
            IsStartupClaim: bool
            UpdatedAt: string option
            RootDirectoryId: DirectoryVersionId option
        }

    /// Combines IPC inspection with durable journal evidence that must fail closed before status shortcuts are trusted.
    type private WatchCheckTrustInspection =
        {
            Inspection: GraceWatchStatusInspection
            DurablePendingRows: int64 option
            DurableInspectionError: string option
        }

        /// Reports whether Watch check may advertise incremental status shortcuts.
        member this.CanUseIncrementalStatus =
            this.Inspection.IsUsable
            && this.DurableInspectionError.IsNone
            && (this.DurablePendingRows |> Option.defaultValue 0L) = 0L

        /// Reports whether durable local-state evidence blocks a clean IPC snapshot.
        member this.HasDurablePendingRows = this.DurablePendingRows |> Option.exists (fun pendingRows -> pendingRows > 0L)

    /// Reads durable journal evidence for `watch --check` without treating a missing local-state DB as clean.
    let private inspectWatchCheckDurableTrust (inspection: GraceWatchStatusInspection) =
        task {
            if inspection.IsUsable then
                try
                    let! pendingJournalSummary = Grace.CLI.LocalStateDb.readWatchJournalPendingWorkSummaryForTransitionCheck (Current().GraceStatusFile)

                    return { Inspection = inspection; DurablePendingRows = Some pendingJournalSummary.PendingRowCount; DurableInspectionError = None }
                with ex ->
                    return { Inspection = inspection; DurablePendingRows = None; DurableInspectionError = Some ex.Message }
            else
                return { Inspection = inspection; DurablePendingRows = None; DurableInspectionError = None }
        }

    /// Reports whether a Watch IPC snapshot has the root identity needed by incremental status shortcuts.
    let private hasUsableRootSnapshotForCheck (status: GraceWatchStatus) =
        status.RootDirectoryId <> Guid.Empty
        && not (String.IsNullOrWhiteSpace($"{status.RootDirectorySha256Hash}"))
        && not (String.IsNullOrWhiteSpace($"{status.RootDirectoryBlake3Hash}"))

    /// Reports whether a Watch IPC snapshot includes directory identities for current-state comparisons.
    let private hasDirectoryIndexSnapshotForCheck (status: GraceWatchStatus) = not (isNull status.DirectoryIds) && status.DirectoryIds.Count > 0

    /// Builds safety flags for `watch --check` after combining persisted and derived mode facts.
    let private safetyFlagsForWatchCheck (trustInspection: WatchCheckTrustInspection) =
        let inspection = trustInspection.Inspection
        let flags = HashSet<string>(inspection.SafetyFlags, StringComparer.Ordinal)

        if trustInspection.HasDurablePendingRows then
            flags.Add("pendingWatchWork") |> ignore

        if trustInspection.DurableInspectionError.IsSome then
            flags.Add("durableJournalInspectionFailed") |> ignore

        if not trustInspection.CanUseIncrementalStatus then
            flags.Remove("incrementalSafe") |> ignore
            flags.Remove("cleanWorkingTree") |> ignore

            flags.Add("requiresExplicitResync") |> ignore

        flags |> Seq.sort |> Seq.toArray

    /// Maps a Watch IPC inspection result to the stable status reason emitted to humans and agents.
    let private watchCheckReason (trustInspection: WatchCheckTrustInspection) =
        let inspection = trustInspection.Inspection

        match inspection.ReadError, inspection.Exists, inspection.Status, inspection.EffectiveMode with
        | Some _, _, _, _ -> "unreadableStatus"
        | None, false, _, _ -> "notRunning"
        | None, true, None, _ -> "unreadableStatus"
        | None, true, Some _, _ when not inspection.IsFresh || not inspection.WatchIsRunning -> "staleStatus"
        | None, true, Some status, _ when status.IsStartupClaim -> "startingUp"
        | None, true, Some _, Some GraceWatchRuntimeMode.HealthyIncremental when trustInspection.DurableInspectionError.IsSome -> "durableStatusUnavailable"
        | None, true, Some _, Some GraceWatchRuntimeMode.HealthyIncremental when trustInspection.HasDurablePendingRows -> "resynchronizing"
        | None, true, Some _, Some GraceWatchRuntimeMode.HealthyIncremental when trustInspection.CanUseIncrementalStatus -> "running"
        | None, true, Some _, Some GraceWatchRuntimeMode.Resynchronizing -> "resynchronizing"
        | None, true, Some _, Some GraceWatchRuntimeMode.Suspended -> "suspended"
        | None, true, Some _, Some GraceWatchRuntimeMode.Stopping -> "stopping"
        | None, true, Some _, Some GraceWatchRuntimeMode.StartingUp -> "startingUp"
        | _ -> "notReady"

    /// Explains Watch check status without exposing local IPC paths, raw repository paths, or exception stacks.
    let private watchCheckMessage reason =
        match reason with
        | "running" -> "GraceWatch is running in HealthyIncremental mode. Incremental status shortcuts are available."
        | "durableStatusUnavailable" -> "GraceWatch status cannot prove incremental shortcuts because durable local-state evidence could not be inspected."
        | "startingUp" -> "GraceWatch is starting and has not published a usable status snapshot yet."
        | "resynchronizing" -> "GraceWatch is resynchronizing trusted state; incremental status shortcuts are suspended until resync completes."
        | "suspended" -> "GraceWatch is suspended after confidence loss; restart watch or run an explicit resync before relying on incremental status."
        | "stopping" -> "GraceWatch is stopping and should not be treated as a live incremental source."
        | "staleStatus" -> "GraceWatch status is stale. The previous watcher may have exited before removing its status file."
        | "unreadableStatus" -> "GraceWatch status exists but could not be read. Restart watch or clear the stale status file by starting watch again."
        | "notRunning" -> "GraceWatch is not running."
        | _ -> "GraceWatch status is not ready for incremental shortcuts."

    /// Converts Watch IPC inspection into the public `watch --check` status payload.
    let private toWatchCheckStatusDto (trustInspection: WatchCheckTrustInspection) =
        let inspection = trustInspection.Inspection
        let status = inspection.Status
        let reason = watchCheckReason trustInspection

        let mode =
            inspection.EffectiveMode
            |> Option.map (fun mode -> $"{mode}")
            |> Option.defaultValue "Unavailable"

        {
            IsRunning = inspection.IsLiveProcess && inspection.WatchIsRunning
            CanUseIncrementalStatus = trustInspection.CanUseIncrementalStatus
            Mode = mode
            Reason = reason
            Message = watchCheckMessage reason
            SafetyFlags = safetyFlagsForWatchCheck trustInspection
            IsFresh = inspection.IsFresh
            HasUsableRootSnapshot = status |> Option.map hasUsableRootSnapshotForCheck |> Option.defaultValue false
            HasDirectoryIndexSnapshot =
                status
                |> Option.map hasDirectoryIndexSnapshotForCheck
                |> Option.defaultValue false
            IsStartupClaim =
                status
                |> Option.map (fun status -> status.IsStartupClaim)
                |> Option.defaultValue false
            UpdatedAt = status |> Option.map (fun status -> status.UpdatedAt.ToString())
            RootDirectoryId = status |> Option.map (fun status -> status.RootDirectoryId)
        }

    /// Renders `watch --check` in either human or machine-readable mode while preserving check exit semantics.
    let private renderWatchCheckStatus parseResult (status: WatchCheckStatusDto) =
        if parseResult |> json then
            let renderExit =
                Ok(GraceReturnValue.Create status (getCorrelationId parseResult))
                |> renderOutput parseResult

            if renderExit <> 0 then renderExit
            elif status.CanUseIncrementalStatus then 0
            else -1
        else
            let color =
                if status.CanUseIncrementalStatus then Colors.Important
                elif status.IsRunning then Colors.Important
                else Colors.Error

            logToAnsiConsole color status.Message

            if status.CanUseIncrementalStatus then 0 else -1

    /// Keeps the server used for notifications available for the completion report.
    let internal resolveWatchServer () =
        let server = (ServerAddress.resolveGraceServerUri ()).TrimEnd('/')

        server, Uri($"{server}/notifications")

    /// Reports the server selected when Watch opened its connection.
    let internal watchResult server started completed message : LocalOutputDto.WatchResultDto =
        let configuration = Current()

        {
            Started = started
            Completed = completed
            Message = message
            RootDirectory = configuration.RootDirectory
            ServerUri = server
            RepositoryId = configuration.RepositoryId
            BranchId = configuration.BranchId
        }

    /// Writes the completed Watch result as JSON.
    let private renderJsonResult parseResult server =
        let dto = watchResult server true true "Watch completed because cancellation was requested or the timer stopped."

        Ok(GraceReturnValue.Create dto (getCorrelationId parseResult))
        |> renderOutput parseResult

    /// Renders json error results only when the selected output mode includes human-readable console text.
    let private renderJsonError parseResult message =
        Error(GraceError.Create message (getCorrelationId parseResult))
        |> renderOutput parseResult

    /// Applies Grace's F#-aware JSON serializer options to the SignalR protocol used by Watch.
    let private configureGraceSignalRJsonProtocol (options: JsonHubProtocolOptions) = options.PayloadSerializerOptions <- Constants.JsonSerializerOptions

    /// Exposes SignalR JSON protocol configuration to Watch tests without opening a connection.
    let internal configureGraceSignalRJsonProtocolForWatchTests options = configureGraceSignalRJsonProtocol options

    /// Keep SignalR's initial delays, then retry once a minute until Watch stops.
    let private signalRRetryPolicy (cancellationToken: CancellationToken) =
        { new IRetryPolicy with
            member _.NextRetryDelay context =
                if cancellationToken.IsCancellationRequested then
                    Nullable<TimeSpan>()
                else
                    match context.PreviousRetryCount with
                    | 0L -> Nullable TimeSpan.Zero
                    | 1L -> Nullable(TimeSpan.FromSeconds(2.0))
                    | 2L -> Nullable(TimeSpan.FromSeconds(10.0))
                    | 3L -> Nullable(TimeSpan.FromSeconds(30.0))
                    | _ -> Nullable(TimeSpan.FromMinutes(1.0))
        }

    /// Configures the SignalR connection Grace Watch uses to receive server-side notifications.
    let internal signalRConnectionBuilder (signalRUrl: Uri) cancellationToken =
        HubConnectionBuilder()
            .WithAutomaticReconnect(signalRRetryPolicy cancellationToken)
            .WithUrl(
                signalRUrl,
                fun options ->
                    options.Transports <- HttpTransportType.ServerSentEvents

                    options.AccessTokenProvider <-
                        Func<Task<string>>(fun () ->
                            task {
                                let! accessTokenResult = getSignalRAccessToken ()

                                match accessTokenResult with
                                | Ok accessToken -> return accessToken
                                | Error message -> return raise (InvalidOperationException(message))
                            })
            )
            .AddJsonProtocol(configureGraceSignalRJsonProtocol)

    /// Describes a closed SignalR connection. SignalR passes a null exception when it closes without an error.
    let internal signalRConnectionClosedMessage (ex: exn) =
        if isNull ex then
            "SignalR connection closed. Live notifications have stopped."
        else
            $"SignalR connection closed: {ex.Message}."

    /// Describes a reconnecting SignalR connection, with the error text when SignalR supplies an exception.
    let internal signalRConnectionReconnectingMessage (ex: exn) =
        if isNull ex then
            "SignalR connection reconnecting."
        else
            $"SignalR connection reconnecting: {ex.Message}."

    /// Reads a GUID-valued property from a SignalR automation event payload without throwing on unsupported input.
    let private tryParseAutomationEventGuidProperty (propertyName: string) (dataJson: string) =
        try
            use document = JsonDocument.Parse(dataJson)
            let root = document.RootElement
            let mutable propertyValue = Unchecked.defaultof<JsonElement>

            if root.TryGetProperty(propertyName, &propertyValue) then
                let propertyText = propertyValue.GetString()
                let mutable parsedGuid = Guid.Empty

                if
                    String.IsNullOrWhiteSpace propertyText |> not
                    && Guid.TryParse(propertyText, &parsedGuid)
                then
                    Some parsedGuid
                else
                    Option.None
            else
                Option.None
        with _ ->
            Option.None

    /// Returns the target branch of a promotion event, or `None` for other events.
    let private promotionTargetBranchId (envelope: AutomationEventEnvelope) =
        if envelope.EventType = AutomationEventType.PromotionSetApplied then
            tryParseAutomationEventGuidProperty "targetBranchId" envelope.DataJson
            |> Option.defaultValue BranchId.Empty
            |> Some
        else
            Option.None

    let private rebaseAndFileProcessing = new SemaphoreSlim(1, 1)

    /// Serialize Watch's own Rebase and file processing, including the initial status read on either path.
    let private withRebaseExclusion (work: unit -> Task<'a>) =
        task {
            do! rebaseAndFileProcessing.WaitAsync()

            try
                return! work ()
            finally
                rebaseAndFileProcessing.Release() |> ignore
        }

    /// A stopped Rebase leaves pending file events for a later pass. Do not scan or drain them yet.
    let internal withWorkingTreeCapture deferred (work: unit -> Task<'a>) =
        task {
            match! Branch.tryAcquireWorkingTreeCapture () with
            | None -> return deferred
            | Some lease ->
                use _capture = lease
                return! work ()
        }

    /// Runs the auto-rebase for a promotion of the trusted parent, unless Watch's branch identity changed first.
    let private rebaseAfterParentPromotion
        readStatus
        rebaseCurrentBranch
        (terminalReferenceId: ReferenceId option)
        (trustedSubscription: SignalRBranchSubscriptionState)
        =
        task {
            logToAnsiConsole
                Colors.Highlighted
                $"Parent branch {trustedSubscription.ParentBranchId} received terminal promotion {terminalReferenceId |> Option.defaultValue ReferenceId.Empty}; evaluating auto-rebase."

            let! currentStatus = readStatus ()

            let configuration = Current()

            if
                configuration.BranchId = trustedSubscription.BranchId
                && signalRBranchSubscriptionStillTrusted trustedSubscription
            then
                logToAnsiConsole
                    Colors.Highlighted
                    $"Parent branch {trustedSubscription.ParentBranchId} still matches branch {trustedSubscription.BranchId}; starting auto-rebase."

                do! rebaseCurrentBranch configuration currentStatus
            else
                logToAnsiConsole
                    Colors.Important
                    $"Skipped auto-rebase for parent branch {trustedSubscription.ParentBranchId} because Watch branch identity changed before rebase."
        }

    /// Handles SignalR automation events that can drive Watch auto-rebase. A promotion starts an auto-rebase only when
    /// Watch trusts its target as the parent the hub granted in the current registration generation; one that arrives
    /// while that grant is pending, or after a disconnect or branch change cleared trust, is dropped.
    let internal handleSignalRAutomationEvent readStatus rebaseCurrentBranch (envelope: AutomationEventEnvelope) : Task<unit> =
        task {
            try
                match
                    promotionTargetBranchId envelope
                    |> Option.bind signalRTrustedParentSubscriptionFor
                with
                | Some trustedSubscription ->
                    let terminalReferenceId =
                        tryParseAutomationEventGuidProperty "terminalPromotionReferenceId" envelope.DataJson
                        |> Option.filter (fun referenceId -> referenceId <> ReferenceId.Empty)

                    do! withRebaseExclusion (fun () -> rebaseAfterParentPromotion readStatus rebaseCurrentBranch terminalReferenceId trustedSubscription)
                | None -> ()
            with ex ->
                logToAnsiConsole Colors.Error $"Failed to process automation event payload for {envelope.EventType}: {ex.Message}."
        }

    /// Exposes the SignalR automation-event path to Watch tests without opening a HubConnection.
    let internal handleSignalRAutomationEventForWatchTests readStatus rebaseCurrentBranch envelope =
        handleSignalRAutomationEvent readStatus (fun _ -> rebaseCurrentBranch) envelope

    /// Lists the exact target paths that a remote Reference materialization will mutate.
    type internal CurrentBranchRemoteMaterializationPlan =
        {
            FileDeletes: RelativePath array
            DirectoryDeletes: RelativePath array
            DirectoryCreates: RelativePath array
            FileWrites: LocalFileVersion array
            RetainedFiles: LocalFileVersion array
            RetainedDirectories: LocalDirectoryVersion array
        }

    /// Converts the active repository path comparison into dictionary lookup semantics.
    let private materializationStringComparer () = stringComparerForWatchPathComparison watchPathComparison

    /// Normalizes paths for exact materialization target comparisons.
    let private normalizedMaterializationPath (relativePath: RelativePath) = normalizeFilePath $"{relativePath}"

    /// Verifies that the persisted status still represents the clean snapshot accepted by the serialized coordinator gate.
    let private validateCurrentBranchMaterializationAcceptedStatus (acceptedStatus: GraceWatchStatus) (currentStatus: GraceStatus) =
        let currentDirectoryIds = currentStatus.Index.Keys.ToHashSet()

        if
            currentStatus.RootDirectoryId <> acceptedStatus.RootDirectoryId
            || currentStatus.RootDirectorySha256Hash <> acceptedStatus.RootDirectorySha256Hash
            || currentStatus.RootDirectoryBlake3Hash <> acceptedStatus.RootDirectoryBlake3Hash
            || not (currentDirectoryIds.SetEquals(acceptedStatus.DirectoryIds))
        then
            invalidOp "Remote materialization persisted status no longer matches the clean snapshot accepted by the coordinator gate."

    /// Rejects fetched metadata that is not an exact canonical tree for the configured repository and worktree.
    let private validateCurrentBranchMaterializationAcceptedMetadata (remoteDirectoryVersions: DirectoryVersion array) =
        let current = Current()
        let rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current.RootDirectory))

        let reservedPaths =
            let uniquePaths = HashSet<string>(materializationStringComparer ())

            [|
                current.GraceDirectory
                current.ObjectDirectory
                current.DirectoryVersionCache
                current.GraceStatusFile
                current.GraceObjectCacheFile
                current.ConfigurationDirectory
            |]
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.map (fun path -> Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            |> Array.choose (fun path -> if uniquePaths.Add(path) then Some path else None)

        let targetFullPath (relativePath: RelativePath) =
            let fullPath = Path.GetFullPath(Path.Combine(rootDirectory, string relativePath))

            if not (isPathWithinDirectoryForWatch rootDirectory fullPath) then
                invalidOp $"Remote materialization target escapes the repository root: {relativePath}."

            fullPath

        let pathIsReserved (relativePath: RelativePath) =
            let fullPath = targetFullPath relativePath |> Path.TrimEndingDirectorySeparator

            reservedPaths
            |> Array.exists (fun reservedPath -> isPathWithinDirectoryForWatch reservedPath fullPath)

        let validateCanonicalPath allowRoot (relativePath: RelativePath) =
            let rawPath = string relativePath
            let normalizedPath = normalizedMaterializationPath relativePath

            let isCanonical =
                if allowRoot && rawPath = Constants.RootDirectoryPath then
                    true
                else
                    not (String.IsNullOrWhiteSpace(rawPath))
                    && rawPath = normalizedPath
                    && not (Path.IsPathRooted(rawPath))
                    && not (rawPath.StartsWith("/", StringComparison.Ordinal))
                    && not (rawPath.EndsWith("/", StringComparison.Ordinal))
                    && rawPath.Split('/', StringSplitOptions.None)
                       |> Array.forall (fun segment -> not (String.IsNullOrWhiteSpace(segment)) && segment <> "." && segment <> "..")

            if not isCanonical then
                invalidOp $"Remote materialization path is not in canonical repository-relative form: '{rawPath}'."

            let fullPath = targetFullPath relativePath |> Path.TrimEndingDirectorySeparator

            if not allowRoot && String.Equals(fullPath, rootDirectory, watchPathComparison) then
                invalidOp $"Remote materialization non-root target resolves to the repository root: '{rawPath}'."

            if pathIsReserved relativePath then
                invalidOp $"Remote materialization target overlaps Grace local storage: '{rawPath}'."

        for directoryVersion in remoteDirectoryVersions do
            if directoryVersion.OwnerId <> current.OwnerId then
                invalidOp $"Remote materialization DirectoryVersion {directoryVersion.DirectoryVersionId} has a mismatched owner id."

            if directoryVersion.OrganizationId <> current.OrganizationId then
                invalidOp $"Remote materialization DirectoryVersion {directoryVersion.DirectoryVersionId} has a mismatched organization id."

            if directoryVersion.RepositoryId <> current.RepositoryId then
                invalidOp $"Remote materialization DirectoryVersion {directoryVersion.DirectoryVersionId} has a mismatched repository id."

            validateCanonicalPath true directoryVersion.RelativePath

            for fileVersion in directoryVersion.Files do
                validateCanonicalPath false fileVersion.RelativePath

    /// Compares declared size and content hashes so equal hashes cannot conceal impossible file metadata.
    let internal currentBranchMaterializationFileIdentityMatchesForWatchTests
        expectedSize
        expectedSha256Hash
        expectedBlake3Hash
        actualSize
        actualSha256Hash
        actualBlake3Hash
        =
        actualSize = expectedSize
        && actualSha256Hash = expectedSha256Hash
        && (String.IsNullOrWhiteSpace(string expectedBlake3Hash)
            || actualBlake3Hash = expectedBlake3Hash)

    /// Reports whether recursive metadata describes a normalized immediate child of its parent path.
    let internal currentBranchMaterializationPathIsImmediateChildForWatchTests (parentPath: RelativePath) (childPath: RelativePath) =
        let rawParentPath = string parentPath
        let rawChildPath = string childPath

        let hasTraversalSegment (path: string) =
            path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.exists (fun segment -> segment = "." || segment = "..")

        let isAbsolutePath (path: string) =
            Path.IsPathRooted(path)
            || path.StartsWith("/", StringComparison.Ordinal)
            || path.StartsWith("\\", StringComparison.Ordinal)
            || (path.Length >= 2 && Char.IsLetter(path[0]) && path[1] = ':')

        let parent = normalizedMaterializationPath parentPath
        let child = normalizedMaterializationPath childPath

        not (String.IsNullOrWhiteSpace(rawChildPath))
        && not (isAbsolutePath rawChildPath)
        && not (hasTraversalSegment rawChildPath)
        && (parent = Constants.RootDirectoryPath
            && child <> Constants.RootDirectoryPath
            && not (child.Contains('/'))
            || parent <> Constants.RootDirectoryPath
               && child.StartsWith(parent + "/", watchPathComparison)
               && not (child.Substring(parent.Length + 1).Contains('/')))

    /// Reports whether a child materialization path is within a parent materialization path.
    let private materializationPathIsUnder parentPath childPath =
        let parentPath = normalizedMaterializationPath parentPath
        let childPath = normalizedMaterializationPath childPath

        String.Equals(parentPath, Constants.RootDirectoryPath, watchPathComparison)
        || childPath.StartsWith(parentPath + "/", watchPathComparison)

    /// Gets a full target path while rejecting relative paths that leave the repository root.
    let private materializationTargetFullPath (relativePath: RelativePath) =
        let rootDirectory = Path.GetFullPath(Current().RootDirectory)
        let fullPath = Path.GetFullPath(Path.Combine(rootDirectory, $"{relativePath}"))

        if not (isPathWithinDirectoryForWatch rootDirectory fullPath) then
            invalidOp $"Remote materialization target escapes the repository root: {relativePath}."

        fullPath

    /// Builds a lookup keyed by repository-relative path.
    let private materializationDirectoriesByPath (status: GraceStatus) =
        status.Index.Values.ToDictionary(
            (fun (directoryVersion: LocalDirectoryVersion) -> normalizedMaterializationPath directoryVersion.RelativePath),
            id,
            materializationStringComparer ()
        )

    /// Builds a file lookup keyed by repository-relative path.
    let private materializationFilesByPath (status: GraceStatus) =
        let filesByPath = Dictionary<string, LocalFileVersion>(materializationStringComparer ())

        for fileVersion in
            status.Index.Values
            |> Seq.collect (fun (directoryVersion: LocalDirectoryVersion) -> directoryVersion.Files :> seq<LocalFileVersion>) do
            filesByPath[normalizedMaterializationPath fileVersion.RelativePath] <- fileVersion

        filesByPath

    /// Chooses the local timestamp that an unchanged remote file should keep in the replacement status.
    let private remoteMaterializationFileWriteTimeUtc
        (currentFiles: Dictionary<string, LocalFileVersion>)
        materializationStartedUtc
        (fileVersion: FileVersion)
        =
        let path = normalizedMaterializationPath fileVersion.RelativePath
        let mutable currentFile = Unchecked.defaultof<LocalFileVersion>

        if
            currentFiles.TryGetValue(path, &currentFile)
            && currentBranchMaterializationFileIdentityMatchesForWatchTests
                fileVersion.Size
                fileVersion.Sha256Hash
                fileVersion.Blake3Hash
                currentFile.Size
                currentFile.Sha256Hash
                currentFile.Blake3Hash
        then
            let fullPath = materializationTargetFullPath fileVersion.RelativePath

            if File.Exists(fullPath) then
                File.GetLastWriteTimeUtc(fullPath)
            else
                currentFile.LastWriteTimeUtc
        else
            materializationStartedUtc

    /// Creates a GraceStatus snapshot from remote DirectoryVersion metadata without scanning the working tree.
    let private createRemoteGraceStatus (currentStatus: GraceStatus) (remoteDirectoryVersions: DirectoryVersion array) =
        let lastWriteTimeUtc = DateTime.UtcNow
        let currentFiles = materializationFilesByPath currentStatus
        let index = GraceIndex()

        for directoryVersion in remoteDirectoryVersions do
            let localFiles =
                directoryVersion.Files
                |> Seq.map (fun fileVersion ->
                    let fileLastWriteTimeUtc = remoteMaterializationFileWriteTimeUtc currentFiles lastWriteTimeUtc fileVersion

                    fileVersion.ToLocalFileVersion fileLastWriteTimeUtc
                    |> withConfirmedReference directoryVersion.DirectoryVersionId fileVersion)
                |> Seq.toList
                |> List<LocalFileVersion>

            let localDirectoryVersion =
                LocalDirectoryVersion.CreateWithHashes
                    directoryVersion.DirectoryVersionId
                    directoryVersion.OwnerId
                    directoryVersion.OrganizationId
                    directoryVersion.RepositoryId
                    directoryVersion.RelativePath
                    directoryVersion.Sha256Hash
                    directoryVersion.Blake3Hash
                    directoryVersion.Directories
                    localFiles
                    directoryVersion.Size
                    lastWriteTimeUtc

            index.TryAdd(localDirectoryVersion.DirectoryVersionId, localDirectoryVersion)
            |> ignore

        let rootDirectoryVersion =
            index.Values.FirstOrDefault((fun directoryVersion -> directoryVersion.RelativePath = Constants.RootDirectoryPath), LocalDirectoryVersion.Default)

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = rootDirectoryVersion.DirectoryVersionId
            RootDirectorySha256Hash = rootDirectoryVersion.Sha256Hash
            RootDirectoryBlake3Hash = rootDirectoryVersion.Blake3Hash
            LastSuccessfulFileUpload = currentStatus.LastSuccessfulFileUpload
            LastSuccessfulDirectoryVersionUpload = currentStatus.LastSuccessfulDirectoryVersionUpload
        }

    /// Chooses only paths that are not already covered by an ancestor directory delete.
    let private topLevelDirectoryDeletePaths (paths: seq<RelativePath>) =
        let uniquePaths = HashSet<string>(materializationStringComparer ())

        let ordered =
            paths
            |> Seq.filter (fun path -> uniquePaths.Add(normalizedMaterializationPath path))
            |> Seq.sortBy (fun path -> (normalizedMaterializationPath path).Length)
            |> Seq.toArray

        ordered
        |> Array.filter (fun candidate ->
            not (
                ordered
                |> Array.exists (fun other ->
                    not (String.Equals(normalizedMaterializationPath other, normalizedMaterializationPath candidate, watchPathComparison))
                    && materializationPathIsUnder other candidate)
            ))

    /// Gets the normalized repository-relative parent directory for a materialization target.
    let private materializationParentDirectoryPath (relativePath: RelativePath) =
        let path = normalizedMaterializationPath relativePath
        let separatorIndex = path.LastIndexOf('/')

        if separatorIndex < 0 then
            Constants.RootDirectoryPath
        else
            path.Substring(0, separatorIndex)

    /// Enumerates every non-root parent directory that would be recreated while materializing a target.
    let private materializationAncestorDirectoryPaths (relativePath: RelativePath) =
        Seq.unfold
            (fun path ->
                let parentPath = materializationParentDirectoryPath path

                if parentPath = Constants.RootDirectoryPath then
                    None
                else
                    Some(parentPath, parentPath))
            relativePath

    /// Computes the exact target set that differs between local status and the remote Reference tree.
    let internal buildCurrentBranchRemoteMaterializationPlanForWatchTests (currentStatus: GraceStatus) (remoteStatus: GraceStatus) =
        let currentDirectories = materializationDirectoriesByPath currentStatus
        let currentFiles = materializationFilesByPath currentStatus
        let remoteDirectories = materializationDirectoriesByPath remoteStatus
        let remoteFiles = materializationFilesByPath remoteStatus

        let directoryDeletes =
            currentDirectories.Values
            |> Seq.filter (fun (directoryVersion: LocalDirectoryVersion) ->
                normalizedMaterializationPath directoryVersion.RelativePath
                <> Constants.RootDirectoryPath
                && (not (remoteDirectories.ContainsKey(normalizedMaterializationPath directoryVersion.RelativePath))
                    || remoteFiles.ContainsKey(normalizedMaterializationPath directoryVersion.RelativePath)))
            |> Seq.map (fun directoryVersion -> directoryVersion.RelativePath)
            |> topLevelDirectoryDeletePaths

        let directoryDeleteSet = HashSet<string>(materializationStringComparer ())

        directoryDeletes
        |> Seq.map normalizedMaterializationPath
        |> Seq.iter (fun path -> directoryDeleteSet.Add(path) |> ignore)

        let fileIsUnderDirectoryDelete (relativePath: RelativePath) =
            directoryDeleteSet
            |> Seq.exists (fun directoryPath -> materializationPathIsUnder (RelativePath directoryPath) relativePath)

        let fileDeletes =
            let deletedPaths = HashSet<string>(materializationStringComparer ())

            currentFiles.Values
            |> Seq.choose (fun (fileVersion: LocalFileVersion) ->
                let path = normalizedMaterializationPath fileVersion.RelativePath

                if
                    not (fileIsUnderDirectoryDelete fileVersion.RelativePath)
                    && (not (remoteFiles.ContainsKey path) || remoteDirectories.ContainsKey path)
                    && deletedPaths.Add(path)
                then
                    Some fileVersion.RelativePath
                else
                    None)
            |> Seq.toArray

        let directoryCreates =
            remoteDirectories.Values
            |> Seq.filter (fun (directoryVersion: LocalDirectoryVersion) ->
                normalizedMaterializationPath directoryVersion.RelativePath
                <> Constants.RootDirectoryPath
                && (not (currentDirectories.ContainsKey(normalizedMaterializationPath directoryVersion.RelativePath))
                    || currentFiles.ContainsKey(normalizedMaterializationPath directoryVersion.RelativePath)))
            |> Seq.sortBy (fun directoryVersion -> (normalizedMaterializationPath directoryVersion.RelativePath).Count(fun c -> c = '/'))
            |> Seq.map (fun directoryVersion -> directoryVersion.RelativePath)
            |> Seq.toArray

        let fileWrites =
            remoteFiles.Values
            |> Seq.filter (fun (remoteFile: LocalFileVersion) ->
                let path = normalizedMaterializationPath remoteFile.RelativePath
                let mutable currentFile = Unchecked.defaultof<LocalFileVersion>

                currentDirectories.ContainsKey path
                || not (currentFiles.TryGetValue(path, &currentFile))
                || not (
                    currentBranchMaterializationFileIdentityMatchesForWatchTests
                        remoteFile.Size
                        remoteFile.Sha256Hash
                        remoteFile.Blake3Hash
                        currentFile.Size
                        currentFile.Sha256Hash
                        currentFile.Blake3Hash
                ))
            |> Seq.toArray

        let retainedFiles =
            remoteFiles.Values
            |> Seq.filter (fun (remoteFile: LocalFileVersion) ->
                let path = normalizedMaterializationPath remoteFile.RelativePath
                let mutable currentFile = Unchecked.defaultof<LocalFileVersion>

                not (currentDirectories.ContainsKey path)
                && currentFiles.TryGetValue(path, &currentFile)
                && currentBranchMaterializationFileIdentityMatchesForWatchTests
                    remoteFile.Size
                    remoteFile.Sha256Hash
                    remoteFile.Blake3Hash
                    currentFile.Size
                    currentFile.Sha256Hash
                    currentFile.Blake3Hash)
            |> Seq.toArray

        let retainedDirectories =
            let retainedDirectoryPaths = HashSet<string>(materializationStringComparer ())

            seq {
                yield! directoryCreates

                yield! fileWrites |> Seq.map (fun fileVersion -> fileVersion.RelativePath)
            }
            |> Seq.collect materializationAncestorDirectoryPaths
            |> Seq.filter (fun path -> retainedDirectoryPaths.Add(normalizedMaterializationPath path))
            |> Seq.choose (fun path ->
                let mutable currentDirectory = Unchecked.defaultof<LocalDirectoryVersion>

                if
                    currentDirectories.TryGetValue(path, &currentDirectory)
                    && remoteDirectories.ContainsKey(path)
                then
                    Some currentDirectory
                else
                    None)
            |> Seq.toArray

        {
            FileDeletes = fileDeletes
            DirectoryDeletes = directoryDeletes
            DirectoryCreates = directoryCreates
            FileWrites = fileWrites
            RetainedFiles = retainedFiles
            RetainedDirectories = retainedDirectories
        }

    /// Verifies a tracked target file still matches the local status snapshot.
    let private targetFileStillMatchesStatus (fileVersion: LocalFileVersion) =
        task {
            let fullPath = materializationTargetFullPath fileVersion.RelativePath

            if not (File.Exists(fullPath)) then
                return false
            else
                match! createLocalFileVersion (FileInfo fullPath) with
                | Some actual ->
                    return
                        currentBranchMaterializationFileIdentityMatchesForWatchTests
                            fileVersion.Size
                            fileVersion.Sha256Hash
                            fileVersion.Blake3Hash
                            actual.Size
                            actual.Sha256Hash
                            actual.Blake3Hash
                | None -> return false
        }

    /// Verifies a deleted directory target has no local edits beyond the local status snapshot.
    let private targetDirectoryStillMatchesStatus (currentStatus: GraceStatus) (relativePath: RelativePath) =
        task {
            match tryResolveDirectoryUsingWatchPathComparison relativePath with
            | None -> return false
            | Some fullPath ->
                let currentDirectories = materializationDirectoriesByPath currentStatus
                let currentFiles = materializationFilesByPath currentStatus

                let expectedDirectoryPaths =
                    let targetPath = normalizedMaterializationPath relativePath

                    currentDirectories.Values
                    |> Seq.filter (fun directoryVersion ->
                        let directoryPath = normalizedMaterializationPath directoryVersion.RelativePath

                        String.Equals(directoryPath, targetPath, watchPathComparison)
                        || materializationPathIsUnder relativePath directoryVersion.RelativePath)
                    |> Seq.map (fun directoryVersion -> normalizedMaterializationPath directoryVersion.RelativePath)
                    |> fun paths -> HashSet<string>(paths, materializationStringComparer ())

                let expectedFiles =
                    currentFiles.Values
                    |> Seq.filter (fun fileVersion -> materializationPathIsUnder relativePath fileVersion.RelativePath)
                    |> Seq.toArray

                let expectedFilePaths =
                    expectedFiles
                    |> Seq.map (fun fileVersion -> normalizedMaterializationPath fileVersion.RelativePath)
                    |> fun paths -> HashSet<string>(paths, materializationStringComparer ())

                let actualFiles =
                    Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
                    |> Seq.map (fun filePath -> RelativePath(normalizeFilePath (Path.GetRelativePath(Current().RootDirectory, filePath))))
                    |> Seq.toArray

                let actualDirectoryPaths =
                    seq {
                        yield relativePath

                        yield!
                            Directory.EnumerateDirectories(fullPath, "*", SearchOption.AllDirectories)
                            |> Seq.map (fun directoryPath -> RelativePath(normalizeFilePath (Path.GetRelativePath(Current().RootDirectory, directoryPath))))
                    }
                    |> Seq.map normalizedMaterializationPath
                    |> fun paths -> HashSet<string>(paths, materializationStringComparer ())

                let actualFilePaths =
                    actualFiles
                    |> Seq.map normalizedMaterializationPath
                    |> fun paths -> HashSet<string>(paths, materializationStringComparer ())

                let hasUnexpectedDirectories = actualDirectoryPaths |> Seq.exists (expectedDirectoryPaths.Contains >> not)

                let missingExpectedDirectories = expectedDirectoryPaths |> Seq.exists (actualDirectoryPaths.Contains >> not)

                let hasUnexpectedFiles = actualFilePaths |> Seq.exists (expectedFilePaths.Contains >> not)

                if hasUnexpectedDirectories || missingExpectedDirectories || hasUnexpectedFiles then
                    return false
                else
                    let mutable allTrackedFilesMatch = true

                    for fileVersion in expectedFiles do
                        let! matchesStatus = targetFileStillMatchesStatus fileVersion

                        if not matchesStatus then
                            allTrackedFilesMatch <- false

                    return allTrackedFilesMatch
        }

    /// Exposes retained-tree preflight for deterministic path-comparison tests.
    let internal currentBranchMaterializationRetainedDirectoryMatchesStatusForWatchTests currentStatus relativePath =
        targetDirectoryStillMatchesStatus currentStatus relativePath

    /// Fails before exact target change when a tracked parent directory no longer matches the accepted clean snapshot.
    let private verifyCurrentBranchMaterializationRetainedDirectories (currentStatus: GraceStatus) (plan: CurrentBranchRemoteMaterializationPlan) =
        task {
            for directoryVersion in plan.RetainedDirectories do
                let! matchesStatus = targetDirectoryStillMatchesStatus currentStatus directoryVersion.RelativePath

                if not matchesStatus then
                    invalidOp $"Remote materialization retained directory changed before apply: {directoryVersion.RelativePath}."
        }

    /// Fails immediately before parent creation when a retained tracked ancestor was deleted or replaced after the final clean proof.
    let private verifyCurrentBranchMaterializationRetainedAncestorsForTarget (plan: CurrentBranchRemoteMaterializationPlan) (relativePath: RelativePath) =
        for directoryVersion in plan.RetainedDirectories do
            if materializationPathIsUnder directoryVersion.RelativePath relativePath then
                let fullPath = materializationTargetFullPath directoryVersion.RelativePath

                if not (Directory.Exists(fullPath)) then
                    invalidOp $"Remote materialization retained ancestor directory changed at change boundary: {directoryVersion.RelativePath}."

    /// Fails before target change when a changed target no longer matches the trusted local status.
    let private verifyCurrentBranchMaterializationTargetsUnchanged (currentStatus: GraceStatus) (plan: CurrentBranchRemoteMaterializationPlan) =
        task {
            let currentFiles = materializationFilesByPath currentStatus
            let currentDirectories = materializationDirectoriesByPath currentStatus

            for relativePath in plan.FileDeletes do
                let path = normalizedMaterializationPath relativePath
                let mutable currentFile = Unchecked.defaultof<LocalFileVersion>

                if currentFiles.TryGetValue(path, &currentFile) then
                    let! matchesStatus = targetFileStillMatchesStatus currentFile

                    if not matchesStatus then
                        invalidOp $"Remote materialization target changed before apply: {relativePath}."

            for relativePath in plan.DirectoryDeletes do
                let! matchesStatus = targetDirectoryStillMatchesStatus currentStatus relativePath

                if not matchesStatus then
                    invalidOp $"Remote materialization directory target changed before apply: {relativePath}."

            for fileVersion in plan.FileWrites do
                let path = normalizedMaterializationPath fileVersion.RelativePath
                let mutable currentFile = Unchecked.defaultof<LocalFileVersion>

                if currentFiles.TryGetValue(path, &currentFile) then
                    let! matchesStatus = targetFileStillMatchesStatus currentFile

                    if not matchesStatus then
                        invalidOp $"Remote materialization target changed before apply: {fileVersion.RelativePath}."
                elif not (currentDirectories.ContainsKey path) then
                    let fullPath = materializationTargetFullPath fileVersion.RelativePath

                    if File.Exists(fullPath) || Directory.Exists(fullPath) then
                        invalidOp $"Remote materialization create target appeared before apply: {fileVersion.RelativePath}."

            for relativePath in plan.DirectoryCreates do
                let path = normalizedMaterializationPath relativePath

                if not (currentDirectories.ContainsKey path) && not (currentFiles.ContainsKey path) then
                    let fullPath = materializationTargetFullPath relativePath

                    if File.Exists(fullPath) || Directory.Exists(fullPath) then
                        invalidOp $"Remote materialization create target appeared before apply: {relativePath}."
        }

    /// Verifies files omitted from change still match the clean snapshot represented by replacement status.
    let private verifyCurrentBranchMaterializationRetainedFiles (plan: CurrentBranchRemoteMaterializationPlan) =
        task {
            for fileVersion in plan.RetainedFiles do
                let! matchesStatus = targetFileStillMatchesStatus fileVersion

                if not matchesStatus then
                    invalidOp $"Remote materialization retained file changed before status replacement: {fileVersion.RelativePath}."
        }

    /// Proves the recursive response is exactly one acyclic root closure and that every directory hash matches its canonical contents.
    let private validateCurrentBranchMaterializationDirectoryClosureAndHashes
        (rootDirectoryId: DirectoryVersionId)
        (remoteDirectoryVersions: DirectoryVersion array)
        =
        let versionsById = Dictionary<DirectoryVersionId, DirectoryVersion>()

        for directoryVersion in remoteDirectoryVersions do
            if not (versionsById.TryAdd(directoryVersion.DirectoryVersionId, directoryVersion)) then
                invalidOp $"Remote materialization metadata contains duplicate DirectoryVersionId {directoryVersion.DirectoryVersionId}."

        if not (versionsById.ContainsKey(rootDirectoryId)) then
            invalidOp $"Remote materialization metadata did not include requested root DirectoryVersionId {rootDirectoryId}."

        let rootDirectoryVersion = versionsById[rootDirectoryId]

        if
            normalizedMaterializationPath rootDirectoryVersion.RelativePath
            <> Constants.RootDirectoryPath
        then
            invalidOp $"Remote materialization root DirectoryVersion {rootDirectoryId} has non-root path {rootDirectoryVersion.RelativePath}."

        let visiting = HashSet<DirectoryVersionId>()
        let visited = HashSet<DirectoryVersionId>()

        let rec validate directoryId =
            if visiting.Contains(directoryId) then
                invalidOp $"Remote materialization metadata contains a cycle through DirectoryVersionId {directoryId}."

            if not (visited.Contains(directoryId)) then
                let directoryVersion = versionsById[directoryId]
                visiting.Add(directoryId) |> ignore
                let childIds = HashSet<DirectoryVersionId>()
                let children = ResizeArray<DirectoryVersion>()

                let expectedDirectorySize = getDirectorySize directoryVersion.Files

                if directoryVersion.Size <> expectedDirectorySize then
                    invalidOp
                        $"Remote materialization DirectoryVersion {directoryId} has size {directoryVersion.Size}, but its direct files total {expectedDirectorySize}."

                for childId in directoryVersion.Directories do
                    if not (childIds.Add(childId)) then
                        invalidOp $"Remote materialization metadata contains duplicate child DirectoryVersionId {childId} under {directoryId}."

                    let mutable child = Unchecked.defaultof<DirectoryVersion>

                    if not (versionsById.TryGetValue(childId, &child)) then
                        invalidOp $"Remote materialization metadata is missing child DirectoryVersion entry {directoryVersion.RelativePath}->{childId}."

                    if not (currentBranchMaterializationPathIsImmediateChildForWatchTests directoryVersion.RelativePath child.RelativePath) then
                        invalidOp
                            $"Remote materialization child DirectoryVersion path {child.RelativePath} is not an immediate descendant of {directoryVersion.RelativePath}."

                    validate childId
                    children.Add(child)

                let entries =
                    seq {
                        for child in children do
                            yield DirectoryVersionPreimageEntry.Directory child.RelativePath child.Size child.Blake3Hash child.Sha256Hash

                        for fileVersion in directoryVersion.Files do
                            if not (currentBranchMaterializationPathIsImmediateChildForWatchTests directoryVersion.RelativePath fileVersion.RelativePath) then
                                invalidOp
                                    $"Remote materialization FileVersion path {fileVersion.RelativePath} is not an immediate child of {directoryVersion.RelativePath}."

                            yield DirectoryVersionPreimageEntry.File fileVersion.RelativePath fileVersion.Size fileVersion.Blake3Hash fileVersion.Sha256Hash
                    }

                let expectedSha256Hash = computeSha256ForDirectoryEntries directoryVersion.RelativePath entries
                let expectedBlake3Hash = computeBlake3ForDirectory directoryVersion.RelativePath entries

                if directoryVersion.Sha256Hash <> expectedSha256Hash then
                    invalidOp $"Remote materialization DirectoryVersion {directoryId} has a mismatched SHA-256 hash."

                if directoryVersion.Blake3Hash <> expectedBlake3Hash then
                    invalidOp $"Remote materialization DirectoryVersion {directoryId} has a mismatched BLAKE3 hash."

                visiting.Remove(directoryId) |> ignore
                visited.Add(directoryId) |> ignore

        validate rootDirectoryId

        if visited.Count <> versionsById.Count then
            let unreachable =
                versionsById.Keys
                |> Seq.filter (visited.Contains >> not)
                |> Seq.map string
                |> String.concat ", "

            invalidOp $"Remote materialization metadata contains DirectoryVersion entries outside the accepted root closure: {unreachable}."

    /// Rejects remote paths that cannot map one-to-one onto the active worktree filesystem.
    let private validateCurrentBranchMaterializationPathRepresentability (remoteDirectoryVersions: DirectoryVersion array) =
        let targetPaths = Dictionary<string, string>(materializationStringComparer ())
        let collisions = ResizeArray<string>()

        let remoteTargets =
            seq {
                for directoryVersion in remoteDirectoryVersions do
                    yield directoryVersion.RelativePath

                    for fileVersion in directoryVersion.Files do
                        yield fileVersion.RelativePath
            }

        for relativePath in remoteTargets do
            let normalizedPath = normalizedMaterializationPath relativePath
            let mutable existingPath = Unchecked.defaultof<string>

            if targetPaths.TryGetValue(normalizedPath, &existingPath) then
                collisions.Add($"{existingPath} <> {relativePath}")
            else
                targetPaths.Add(normalizedPath, $"{relativePath}")

        if collisions.Count > 0 then
            let collisionDescription = String.concat ", " collisions
            invalidOp $"Remote materialization metadata contains case-colliding or duplicate target paths: {collisionDescription}."

    /// Verifies the fetched root metadata is the exact id and hash pair carried by the accepted Reference.
    let private validateCurrentBranchMaterializationRootIdentity
        (payload: CurrentBranchReferenceNotification)
        (remoteDirectoryVersions: DirectoryVersion array)
        =
        match
            remoteDirectoryVersions
            |> Array.tryFind (fun directoryVersion -> directoryVersion.DirectoryVersionId = payload.DirectoryId)
        with
        | None -> invalidOp $"Remote materialization metadata did not include requested root DirectoryVersionId {payload.DirectoryId}."
        | Some rootDirectoryVersion ->
            if
                rootDirectoryVersion.Sha256Hash <> payload.Sha256Hash
                || rootDirectoryVersion.Blake3Hash <> payload.Blake3Hash
            then
                invalidOp $"Remote materialization root identity did not match accepted Reference payload for {payload.DirectoryId}."

    /// Verifies remote binary flags against the accepted cache or retained working-tree bytes before clean status replacement.
    let private verifyCurrentBranchMaterializationBinaryClassifications (plan: CurrentBranchRemoteMaterializationPlan) =
        task {
            for fileVersion in plan.FileWrites do
                let objectCachePath = getLocalObjectCachePathForFileVersion fileVersion.ToFileVersion
                use stream = File.Open(objectCachePath, fileStreamOptionsRead)
                let! actualIsBinary = isBinaryFile stream

                if actualIsBinary <> fileVersion.IsBinary then
                    invalidOp $"Remote materialization binary classification does not match object-cache bytes for {fileVersion.RelativePath}."

            for fileVersion in plan.RetainedFiles do
                let targetPath = materializationTargetFullPath fileVersion.RelativePath
                use stream = File.Open(targetPath, fileStreamOptionsRead)
                let! actualIsBinary = isBinaryFile stream

                if actualIsBinary <> fileVersion.IsBinary then
                    invalidOp $"Remote materialization binary classification does not match retained working-tree bytes for {fileVersion.RelativePath}."
        }

    /// Supplies immutable WDU preparation bytes from verified cache content or the accepted retained working file.
    type private CurrentBranchWatchPreparedContentReader(targetStatus: GraceStatus, plan: CurrentBranchRemoteMaterializationPlan) =
        let comparer = materializationStringComparer ()
        let files = Dictionary<string, LocalFileVersion>(comparer)

        let retainedPaths =
            HashSet<string>(
                plan.RetainedFiles
                |> Seq.map (fun file -> normalizedMaterializationPath file.RelativePath),
                comparer
            )

        let writePaths =
            HashSet<string>(
                plan.FileWrites
                |> Seq.map (fun file -> normalizedMaterializationPath file.RelativePath),
                comparer
            )

        do
            for directory in targetStatus.Index.Values do
                for file in directory.Files do
                    files[normalizedMaterializationPath file.RelativePath] <- file

        interface WorkingDirectoryUpdateContracts.IPreparedContentReader with
            member _.FilePaths = files.Values |> Seq.map (fun file -> string file.RelativePath)

            member _.OpenReadAsync((relativePath: RelativePath), cancellationToken) =
                task {
                    cancellationToken.ThrowIfCancellationRequested()

                    let normalizedPath = normalizedMaterializationPath relativePath

                    match files.TryGetValue(normalizedPath) with
                    | false, _ -> return raise (FileNotFoundException($"Watch prepared-content metadata is missing '{relativePath}'."))
                    | true, file ->
                        let cachePath = getLocalObjectCachePathForFileVersion file.ToFileVersion
                        let retainedPath = materializationTargetFullPath relativePath

                        let sourcePath =
                            if
                                retainedPaths.Contains(normalizedPath)
                                && File.Exists(retainedPath)
                                && not (Directory.Exists(retainedPath))
                            then
                                retainedPath
                            elif
                                writePaths.Contains(normalizedPath)
                                && File.Exists(cachePath)
                                && not (Directory.Exists(cachePath))
                            then
                                cachePath
                            elif File.Exists(retainedPath) && not (Directory.Exists(retainedPath)) then
                                raise (InvalidOperationException($"Watch apply planning did not classify retained content for '{relativePath}'."))
                            else
                                raise (FileNotFoundException($"Watch prepared content is unavailable for '{relativePath}'."))

                        return File.Open(sourcePath, fileStreamOptionsRead) :> Stream
                }

            member _.Dispose() = ()

    /// Builds the exact WDU manifest represented by one complete Watch target status.
    let private createCurrentBranchWatchManifest (targetStatus: GraceStatus) =
        targetStatus.Index
        |> Seq.collect (fun pair ->
            seq {
                let directory = pair.Value

                if directory.DirectoryVersionId <> targetStatus.RootDirectoryId then
                    yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory directory.RelativePath

                for file in directory.Files do
                    yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(file.RelativePath, file.Sha256Hash, file.Blake3Hash)
            })
        |> WorkingDirectoryUpdateContracts.PreparedManifest.create

    /// Report a failed replay unless Watch was asked to stop.
    let internal reportReplayFailure (token: CancellationToken) report (ex: exn) =
        match ex with
        | :? OperationCanceledException when token.IsCancellationRequested -> ()
        | _ -> report $"Watch replay stopped without acknowledging the failing event: {ex.Message}."

    /// Resolves and applies one exact cursor-backed current-Reference through the shared WDU transaction.
    let internal applyCurrentBranchReferenceWithClients
        (getDirectories: GetParameters -> Task<GraceResult<IEnumerable<Grace.Types.DirectoryVersion.DirectoryVersionDto>>>)
        manifestDownload
        wholeFileDownload
        (payload: CurrentBranchReferenceNotification)
        acceptedStatus
        eventCursor
        (cancellationToken: CancellationToken)
        =
        task {
            configureWatchPathComparisonForCurrentRepository ()
            let current = Current()
            let! revisionBefore = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly current.GraceStatusFile

            let! acceptedStatusResult =
                Grace.CLI.LocalStateDb.readCompleteStatusSnapshotReadOnly current.GraceStatusFile current.OwnerId current.OrganizationId current.RepositoryId

            let! revisionAfter = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly current.GraceStatusFile

            let acceptedLocalStatus =
                match acceptedStatusResult with
                | Error error ->
                    requestGraceWatchExplicitResync $"Watch WDU local status read failed before preparation: {error}"
                    invalidOp error
                | Ok status when revisionBefore <> revisionAfter ->
                    requestGraceWatchExplicitResync "Watch WDU local status changed during preparation admission"
                    invalidOp "Watch local status changed during WDU preparation admission."
                | Ok status ->
                    try
                        validateCurrentBranchMaterializationAcceptedStatus acceptedStatus status
                        status
                    with ex ->
                        requestGraceWatchExplicitResync $"Watch WDU accepted status changed before preparation: {ex.Message}"
                        raise ex

            let sameRoot =
                acceptedLocalStatus.RootDirectoryId = payload.DirectoryId
                && acceptedLocalStatus.RootDirectorySha256Hash = payload.Sha256Hash
                && acceptedLocalStatus.RootDirectoryBlake3Hash = payload.Blake3Hash

            let! targetStatus, remoteDirectories =
                if sameRoot then
                    Task.FromResult(acceptedLocalStatus, Array.empty<DirectoryVersion>)
                else
                    task {
                        let parameters =
                            GetParameters(
                                OwnerId = $"{current.OwnerId}",
                                OwnerName = current.OwnerName,
                                OrganizationId = $"{current.OrganizationId}",
                                OrganizationName = current.OrganizationName,
                                RepositoryId = $"{current.RepositoryId}",
                                RepositoryName = current.RepositoryName,
                                DirectoryVersionId = $"{payload.DirectoryId}",
                                CorrelationId = payload.CorrelationId
                            )

                        match! getDirectories parameters with
                        | Error error ->
                            requestGraceWatchExplicitResync $"Watch WDU metadata fetch failed before preparation: {error.Error}"
                            return raise (InvalidOperationException(error.Error))
                        | Ok returnValue ->
                            let remoteDirectoryVersions =
                                returnValue.ReturnValue
                                |> Seq.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion)
                                |> Seq.toArray

                            try
                                validateCurrentBranchMaterializationAcceptedMetadata remoteDirectoryVersions
                                validateCurrentBranchMaterializationDirectoryClosureAndHashes payload.DirectoryId remoteDirectoryVersions
                                validateCurrentBranchMaterializationPathRepresentability remoteDirectoryVersions
                                validateCurrentBranchMaterializationRootIdentity payload remoteDirectoryVersions
                                let targetStatus = createRemoteGraceStatus acceptedLocalStatus remoteDirectoryVersions
                                return targetStatus, remoteDirectoryVersions
                            with ex ->
                                requestGraceWatchExplicitResync $"Watch WDU target metadata was invalid before preparation: {ex.Message}"
                                return raise ex
                    }

            let plan = buildCurrentBranchRemoteMaterializationPlanForWatchTests acceptedLocalStatus targetStatus

            try
                do! verifyCurrentBranchMaterializationTargetsUnchanged acceptedLocalStatus plan
                do! verifyCurrentBranchMaterializationRetainedFiles plan

                if plan.FileWrites.Length > 0 then
                    cancellationToken.ThrowIfCancellationRequested()

                    // LocalFileVersion drops the manifest. Select the original FileVersions from the validated response.
                    let writes = HashSet<RelativePath>(plan.FileWrites |> Seq.map (fun file -> file.RelativePath))

                    let downloads =
                        remoteDirectories
                        |> Seq.collect (fun directory -> directory.Files)
                        |> Seq.filter (fun file -> writes.Contains file.RelativePath)
                        |> Seq.map objectStorageDownloadFileFromFileVersion

                    let parameters =
                        GetDownloadUriParameters(
                            OwnerId = string current.OwnerId,
                            OwnerName = current.OwnerName,
                            OrganizationId = string current.OrganizationId,
                            OrganizationName = current.OrganizationName,
                            RepositoryId = string current.RepositoryId,
                            RepositoryName = current.RepositoryName,
                            ReferenceId = payload.ReferenceId,
                            CorrelationId = payload.CorrelationId
                        )

                    match! downloadFilesFromObjectStorageCore true manifestDownload wholeFileDownload parameters downloads payload.CorrelationId with
                    | Error error -> invalidOp error
                    | Ok() -> cancellationToken.ThrowIfCancellationRequested()

                do! verifyCurrentBranchMaterializationBinaryClassifications plan
            with
            // Stopping before or after a download does not invalidate the working copy.
            | :? OperationCanceledException as ex when cancellationToken.IsCancellationRequested -> return raise ex
            | ex ->
                requestGraceWatchExplicitResync $"Watch WDU preparation validation failed: {ex.Message}"
                return raise ex

            let manifest =
                createCurrentBranchWatchManifest targetStatus
                |> Result.defaultWith (fun error -> invalidOp $"Watch WDU manifest is invalid: {error}")

            let! preparedContentResult =
                WorkingDirectoryUpdateContracts.PreparedContent.create
                    manifest
                    (new CurrentBranchWatchPreparedContentReader(targetStatus, plan))
                    cancellationToken

            let preparedContent =
                preparedContentResult
                |> Result.defaultWith (fun error -> invalidOp $"Watch WDU content preparation failed: {error}")

            let! outcome =
                WorkingDirectoryUpdate.Watch.runAtRevision
                    acceptedLocalStatus
                    targetStatus
                    (targetStatus.Index.Values |> Seq.toArray)
                    preparedContent
                    eventCursor
                    revisionBefore
                    cancellationToken
                    WorkingDirectoryUpdate.Watch.none

            match outcome with
            | WorkingDirectoryUpdateContracts.Outcome.Updated _
            | WorkingDirectoryUpdateContracts.Outcome.Unchanged _ ->
                let! completedStatus = readGraceStatusFile ()
                graceStatus <- completedStatus
                updateGraceStatusDirectoryIds completedStatus
            | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(_, failure)
            | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure
            | WorkingDirectoryUpdateContracts.Outcome.Rejected failure ->
                let reason = WorkingDirectoryUpdateContracts.Failure.reason failure
                requestGraceWatchExplicitResync $"Watch WDU did not reach terminal local completion: {reason}"
                invalidOp reason
        }

    /// Fetch metadata and file content before starting the working directory update.
    let private applyCurrentBranchReferenceThroughWorkingDirectoryUpdate payload acceptedStatus eventCursor cancellationToken =
        applyCurrentBranchReferenceWithClients
            DirectoryVersion.GetDirectoryVersionsRecursive
            ManifestDownload.downloadFile
            Storage.GetFileFromObjectStorage
            payload
            acceptedStatus
            eventCursor
            cancellationToken

    /// Exercises the production Watch-to-WDU adapter without server replay orchestration.
    let internal applyCurrentBranchReferenceThroughWorkingDirectoryUpdateForWatchTests payload acceptedStatus eventCursor cancellationToken =
        applyCurrentBranchReferenceThroughWorkingDirectoryUpdate payload acceptedStatus eventCursor cancellationToken

    /// Identifies the exact dirty Watch snapshot published for one coordinator-owned materialization boundary.
    type private CurrentBranchMaterializationPendingPublication =
        { ExpectedStatus: GraceStatus; ExpectedDirectoryIds: HashSet<DirectoryVersionId>; StartedAt: Instant }

    /// Publishes and verifies the dirty materialization boundary before target change can begin.
    let private tryPublishCurrentBranchMaterializationPendingStatus () =
        use _ = holdConfigurationVersionForWatchStatus ()

        try
            let expectedStatus = readGraceStatusFileForPendingWorkTransition().GetAwaiter().GetResult()

            let directoryIds = expectedStatus.Index.Keys.ToHashSet()
            let publicationStartedAt = getCurrentInstant ()

            if
                tryPublishWatchIpcWithFreshPendingWorkProbe expectedStatus directoryIds (fun () ->
                    updateGraceWatchInterprocessFile expectedStatus (Some directoryIds))
            then
                Some { ExpectedStatus = expectedStatus; ExpectedDirectoryIds = directoryIds; StartedAt = publicationStartedAt }
            else
                None
        with ex ->
            logToAnsiConsole Colors.Error $"Grace Watch could not prove materialization-pending IPC/status publication: {ex.Message}"
            None

    /// Names the coordinator result for one exact same-branch Reference notification.
    type internal CurrentBranchMaterializationCoordinatorOutcomeReason =
        /// The notification was ignored because it did not target the current Watch branch.
        | NotCurrentBranch = 0
        /// The notification failed the concrete Reference and root-identity protocol checks.
        | ProtocolRejected = 1
        /// The latest eligible Reference comparison or current Watch evidence rejected the notification without change.
        | LatestEligibleReferenceRejected = 2
        /// Local Watch status is clean and trusted, so the apply seam completed for this exact Reference.
        | Applied = 3
        /// Local Watch status is trustworthy but currently blocks remote materialization until a later safe point.
        | WaitingForSafePoint = 4
        /// Watch could not trust local IPC/status authority even after degraded resync revalidation.
        | WaitingForDegradedResync = 5

    /// Carries the terminal coordinator result for one exact same-branch Reference notification.
    type internal CurrentBranchMaterializationCoordinatorOutcome =
        { ReferenceId: ReferenceId; Reason: CurrentBranchMaterializationCoordinatorOutcomeReason; Decision: LatestCurrentBranchReferenceDecision option }

    /// Serializes current-branch Reference coordination inside this Watch process.
    let private currentBranchMaterializationCoordinatorLane = new SemaphoreSlim(1, 1)

    /// Names the local status gate that decides whether a BranchDto-latest Reference may reach apply.
    type internal CurrentBranchMaterializationStatusGate =
        | NotCurrentBranch
        | Clean of GraceWatchStatus
        | Blocked of string
        | Degraded of string

    let private currentBranchWaitTransitionLock = obj ()
    let mutable private lastReportedCurrentBranchWait: (RepositoryId * BranchId * ReferenceId * string * string) option = None

    let mutable private currentBranchWaitDiagnostic =
        fun (payload: CurrentBranchReferenceNotification) waitKind reason ->
            let color = if waitKind = "safe local Watch point" then Colors.Verbose else Colors.Important

            logToAnsiConsole color $"Current-branch reference notification {payload.ReferenceId} is waiting for {waitKind}: {reason}."

    /// Reports a changed event wait reason once while suppressing duplicate replay diagnostics for the same reason.
    let private reportCurrentBranchWaitTransition (payload: CurrentBranchReferenceNotification) gate =
        let waitKind, reason =
            match gate with
            | Blocked reason -> "safe local Watch point", reason
            | Degraded reason -> "degraded Watch IPC resync", reason
            | _ -> invalidArg (nameof gate) "Only waiting materialization gates have transition diagnostics."

        let transition = payload.RepositoryId, payload.BranchId, payload.ReferenceId, waitKind, reason

        let changed =
            lock currentBranchWaitTransitionLock (fun () ->
                if lastReportedCurrentBranchWait = Some transition then
                    false
                else
                    lastReportedCurrentBranchWait <- Some transition
                    true)

        if changed then
            currentBranchWaitDiagnostic payload waitKind reason

    /// Retires diagnostic state only after the matching remote event reaches a non-waiting outcome.
    let private retireCurrentBranchWaitTransition (payload: CurrentBranchReferenceNotification) =
        lock currentBranchWaitTransitionLock (fun () ->
            match lastReportedCurrentBranchWait with
            | Some(repositoryId, branchId, referenceId, _, _) when
                repositoryId = payload.RepositoryId
                && branchId = payload.BranchId
                && referenceId = payload.ReferenceId
                ->
                lastReportedCurrentBranchWait <- None
            | _ -> ())

    /// Captures transition-filtered remote wait diagnostics for focused tests.
    let internal setCurrentBranchWaitDiagnosticForWatchTests diagnostic = currentBranchWaitDiagnostic <- diagnostic

    /// Exercises the production wait-transition filter without starting SignalR or cursor replay.
    let internal reportCurrentBranchWaitTransitionForWatchTests payload gate = reportCurrentBranchWaitTransition payload gate

    /// Restores production remote wait diagnostics after a focused Watch test.
    let internal resetCurrentBranchWaitDiagnosticForWatchTests () =
        currentBranchWaitDiagnostic <-
            fun payload waitKind reason ->
                let color = if waitKind = "safe local Watch point" then Colors.Verbose else Colors.Important

                logToAnsiConsole color $"Current-branch reference notification {payload.ReferenceId} is waiting for {waitKind}: {reason}."

        lock currentBranchWaitTransitionLock (fun () -> lastReportedCurrentBranchWait <- None)

    /// Coordinates one admitted current-branch cursor event through the active Watch replay lifecycle.
    type private CurrentBranchMaterializationCoordinatorClients =
        {
            InspectLocalStatus: unit -> Task<GraceWatchStatusInspection>
            RequestDegradedResync: string -> unit
            ApplyReference: CurrentBranchReferenceNotification -> GraceWatchStatus -> Task<unit>
        }

    /// Reports whether a same-branch Reference notification still matches the repository identity Watch has loaded.
    let private currentBranchReferenceNotificationTargetsCurrentBranch (payload: CurrentBranchReferenceNotification) =
        let current = Current()

        payload.RepositoryId = current.RepositoryId
        && payload.BranchId = current.BranchId

    /// Reports whether a same-branch Reference notification still matches the repository identity persisted on disk.
    let private currentBranchReferenceNotificationTargetsPersistedCurrentBranch (payload: CurrentBranchReferenceNotification) =
        match tryInspectCurrentDirectoryConfiguration () with
        | Ok inspection ->
            payload.RepositoryId = inspection.Configuration.RepositoryId
            && payload.BranchId = inspection.Configuration.BranchId
        | Error _ -> false

    /// Reports whether cached Watch identity and persisted repository identity both still match the notification.
    let private currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch (payload: CurrentBranchReferenceNotification) =
        currentBranchReferenceNotificationTargetsCurrentBranch payload
        && currentBranchReferenceNotificationTargetsPersistedCurrentBranch payload

    /// Reports whether the local-state database can be opened as durable Watch authority before materialization side effects.
    let private hasReadableLocalStateDbAuthority () =
        let inspection = Grace.CLI.LocalStateDb.inspectReadOnly (Current().GraceStatusFile)

        inspection.ParentDirectoryExists
        && inspection.DbFileExists
        && not inspection.DbPathIsDirectory
        && inspection.OpenedReadOnly

    /// Converts current target, local queues, durable DB evidence, and inspected IPC into the private materialization gate.
    let private currentBranchMaterializationStatusGate
        ignoreOwnedMaterializationPendingLatch
        ownedPendingPublication
        payload
        (inspection: GraceWatchStatusInspection)
        =
        let processLocalReasons = readProcessLocalPendingWatchReasons ()

        let inspectionMatchesOwnedPendingPublication =
            match ownedPendingPublication, inspection.Status, inspection.EffectiveMode with
            | Some publication, Some status, Some GraceWatchRuntimeMode.HealthyIncremental when
                hasManualPendingWatchWorkStatusFlag ()
                && inspection.IsFresh
                && inspection.HasCurrentRepositoryIdentity
                && statusMatchesVerifiedPublication publication.ExpectedStatus publication.ExpectedDirectoryIds true publication.StartedAt status
                ->
                true
            | _ -> false

        if not (currentBranchReferenceNotificationTargetsCurrentBranch payload) then
            NotCurrentBranch
        elif updateInProgress () then
            Blocked "Grace update marker is present"
        elif
            not ignoreOwnedMaterializationPendingLatch
            && hasManualPendingWatchWorkStatusFlag ()
        then
            Blocked "materialization pending status has not reached IPC"
        elif processLocalReasons.Length > 0 then
            processLocalReasons
            |> Array.map (fun reason -> reason.Description)
            |> String.concat "; "
            |> Blocked
        elif inspection.IsConfirmedByWatch || inspectionMatchesOwnedPendingPublication then
            if not (hasReadableLocalStateDbAuthority ()) then
                Degraded "missing local-state DB authority"
            else
                match inspectDurableWatchJournalPendingEvidence () with
                | Error _ -> Degraded "unreadable durable Watch journal authority"
                | Ok true -> Blocked "durable Watch journal has pending local observations"
                | Ok false ->
                    let acceptedStatus =
                        if inspectionMatchesOwnedPendingPublication then
                            { inspection.Status.Value with HasPendingWatchWork = false; IsWorkingTreeClean = true }
                        else
                            inspection.Status.Value

                    Clean acceptedStatus
        elif inspection.ReadError.IsSome then
            Degraded "unreadable Watch IPC/status authority"
        elif not inspection.Exists then
            Degraded "missing Watch IPC/status authority"
        elif not inspection.IsFresh then
            Degraded "stale Watch IPC/status authority"
        elif not inspection.HasCurrentRepositoryIdentity then
            Degraded "ambiguous Watch IPC/status authority"
        else
            match inspection.Status, inspection.EffectiveMode with
            | Some status, Some GraceWatchRuntimeMode.HealthyIncremental when status.HasPendingWatchWork || not status.IsWorkingTreeClean ->
                Blocked "local Watch status has dirty or pending work"
            | _, Some GraceWatchRuntimeMode.StartingUp -> Blocked "Watch startup catch-up is still in progress"
            | _, Some GraceWatchRuntimeMode.Resynchronizing -> Blocked "Watch resync is still in progress"
            | _, Some GraceWatchRuntimeMode.Suspended -> Degraded "Watch is suspended"
            | _, Some GraceWatchRuntimeMode.Stopping -> Degraded "Watch IPC/status authority is stopping"
            | _ -> Degraded "ambiguous Watch IPC/status authority"

    /// Runs protocol admission and current local-root checks without consulting a BranchDto summary.
    let private currentBranchMaterializationDecision
        (clients: CurrentBranchMaterializationCoordinatorClients)
        (current: Grace.Shared.Client.Configuration.GraceConfiguration)
        (payload: CurrentBranchReferenceNotification)
        =
        task {
            match currentBranchReferenceProtocolValidationDecision current.RepositoryId current.BranchId payload with
            | Some decision -> return decision
            | None ->
                let! inspection = clients.InspectLocalStatus()

                let localStatus =
                    match inspection.Status with
                    | Some status when inspection.HasCurrentRepositoryIdentity -> Some status
                    | _ -> None

                return revalidateAcceptedCurrentBranchReferenceMaterialization current.RepositoryId current.BranchId localStatus payload
        }

    /// Rechecks accepted Reference identity and root evidence while the coordinator refreshes the remaining Watch gates separately.
    let private revalidateAcceptedCurrentBranchMaterializationDecision
        (current: Grace.Shared.Client.Configuration.GraceConfiguration)
        (payload: CurrentBranchReferenceNotification)
        (inspection: GraceWatchStatusInspection)
        =
        let localStatus =
            match inspection.Status with
            | Some status when inspection.HasCurrentRepositoryIdentity -> Some status
            | _ -> None

        revalidateAcceptedCurrentBranchReferenceMaterialization current.RepositoryId current.BranchId localStatus payload

    /// Processes one exact same-branch Reference notification behind the serialized materialization lane.
    let private processCurrentBranchMaterializationNotification
        sameRootOnly
        (clients: CurrentBranchMaterializationCoordinatorClients)
        (payload: CurrentBranchReferenceNotification)
        =
        task {
            let current = Current()

            let shouldApplyDecision reason =
                (not sameRootOnly
                 && reason = LatestCurrentBranchReferenceDecisionReason.RemoteMaterializationRequired)
                || reason = LatestCurrentBranchReferenceDecisionReason.SameRoot

            let outcome reason decision = { ReferenceId = payload.ReferenceId; Reason = reason; Decision = Some decision }

            let waitForBlockedState decision reason persistedIdentityRequired =
                reportCurrentBranchWaitTransition payload (CurrentBranchMaterializationStatusGate.Blocked reason)

                let stillCurrent =
                    if persistedIdentityRequired then
                        currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch payload
                    else
                        currentBranchReferenceNotificationTargetsCurrentBranch payload

                if stillCurrent then
                    outcome CurrentBranchMaterializationCoordinatorOutcomeReason.WaitingForSafePoint decision
                else
                    outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch decision

            let waitForDegradedState decision reason persistedIdentityRequired =
                let stillCurrent =
                    if persistedIdentityRequired then
                        currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch payload
                    else
                        currentBranchReferenceNotificationTargetsCurrentBranch payload

                if stillCurrent then
                    clients.RequestDegradedResync reason
                    reportCurrentBranchWaitTransition payload (CurrentBranchMaterializationStatusGate.Degraded reason)
                    outcome CurrentBranchMaterializationCoordinatorOutcomeReason.WaitingForDegradedResync decision
                else
                    outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch decision

            let applyAfterAdmission acceptedDecision =
                task {
                    let! admittedInspection = clients.InspectLocalStatus()

                    if not (currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch payload) then
                        return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch acceptedDecision
                    else
                        let admittedDecision = revalidateAcceptedCurrentBranchMaterializationDecision current payload admittedInspection

                        if not (shouldApplyDecision admittedDecision.Reason) then
                            return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.LatestEligibleReferenceRejected admittedDecision
                        else
                            match currentBranchMaterializationStatusGate false None payload admittedInspection with
                            | NotCurrentBranch -> return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch acceptedDecision
                            | Blocked reason -> return waitForBlockedState acceptedDecision reason true
                            | Degraded reason -> return waitForDegradedState acceptedDecision reason true
                            | Clean _ ->
                                if not (currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch payload) then
                                    return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch acceptedDecision
                                else
                                    setGraceWatchPendingWorkStatusFlag true
                                    let materializationPendingPublication = tryPublishCurrentBranchMaterializationPendingStatus ()

                                    if materializationPendingPublication.IsNone then
                                        setGraceWatchPendingWorkStatusFlag false
                                        clients.RequestDegradedResync "materialization pending Watch IPC/status publication failed"

                                        return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.WaitingForDegradedResync acceptedDecision
                                    elif not (currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch payload) then
                                        setGraceWatchPendingWorkStatusFlag false
                                        publishPendingWatchWorkTransitionIfNeeded ()
                                        return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch acceptedDecision
                                    else
                                        let! preApplyInspection = clients.InspectLocalStatus()

                                        if not (currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch payload) then
                                            setGraceWatchPendingWorkStatusFlag false
                                            publishPendingWatchWorkTransitionIfNeeded ()
                                            return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch acceptedDecision
                                        else
                                            let preApplyDecision = revalidateAcceptedCurrentBranchMaterializationDecision current payload preApplyInspection

                                            if not (shouldApplyDecision preApplyDecision.Reason) then
                                                setGraceWatchPendingWorkStatusFlag false
                                                publishPendingWatchWorkTransitionIfNeeded ()

                                                return
                                                    outcome
                                                        CurrentBranchMaterializationCoordinatorOutcomeReason.LatestEligibleReferenceRejected
                                                        preApplyDecision
                                            else
                                                match
                                                    currentBranchMaterializationStatusGate true materializationPendingPublication payload preApplyInspection
                                                with
                                                | NotCurrentBranch ->
                                                    setGraceWatchPendingWorkStatusFlag false
                                                    publishPendingWatchWorkTransitionIfNeeded ()
                                                    return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch acceptedDecision
                                                | Blocked reason ->
                                                    setGraceWatchPendingWorkStatusFlag false
                                                    publishPendingWatchWorkTransitionIfNeeded ()
                                                    return waitForBlockedState acceptedDecision reason true
                                                | Degraded reason ->
                                                    setGraceWatchPendingWorkStatusFlag false
                                                    publishPendingWatchWorkTransitionIfNeeded ()

                                                    if currentBranchReferenceNotificationTargetsCurrentAndPersistedBranch payload then
                                                        clients.RequestDegradedResync reason

                                                        return
                                                            outcome
                                                                CurrentBranchMaterializationCoordinatorOutcomeReason.WaitingForDegradedResync
                                                                acceptedDecision
                                                    else
                                                        return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch acceptedDecision
                                                | Clean preApplyStatus ->
                                                    try
                                                        do! clients.ApplyReference payload preApplyStatus
                                                        setGraceWatchPendingWorkStatusFlag false

                                                        // Clean IPC belongs to terminal replay acknowledgement after exact cursor advancement.
                                                        return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.Applied acceptedDecision
                                                    with ex ->
                                                        setGraceWatchPendingWorkStatusFlag true
                                                        publishPendingWatchWorkTransitionIfNeeded ()
                                                        return raise ex
                }

            let! decision = currentBranchMaterializationDecision clients current payload

            match decision.Reason with
            | reason when shouldApplyDecision reason ->
                let! inspection = clients.InspectLocalStatus()

                match currentBranchMaterializationStatusGate false None payload inspection with
                | NotCurrentBranch -> return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch decision
                | Clean _ -> return! applyAfterAdmission decision
                | Blocked reason -> return waitForBlockedState decision reason false
                | Degraded reason -> return waitForDegradedState decision reason false
            | LatestCurrentBranchReferenceDecisionReason.NoApplicableReference ->
                return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch decision
            | LatestCurrentBranchReferenceDecisionReason.ReferenceIdUnavailable
            | LatestCurrentBranchReferenceDecisionReason.ReferenceRootIdentityUnavailable ->
                return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.ProtocolRejected decision
            | LatestCurrentBranchReferenceDecisionReason.LocalStatusUnavailable
            | LatestCurrentBranchReferenceDecisionReason.LocalStatusIdentityMismatch
            | LatestCurrentBranchReferenceDecisionReason.LocalStatusRequiresResync ->
                let! inspection = clients.InspectLocalStatus()

                match currentBranchMaterializationStatusGate false None payload inspection with
                | NotCurrentBranch -> return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.NotCurrentBranch decision
                | Clean _ -> return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.LatestEligibleReferenceRejected decision
                | Blocked reason -> return waitForBlockedState decision reason false
                | Degraded reason -> return waitForDegradedState decision reason false
            | _ -> return outcome CurrentBranchMaterializationCoordinatorOutcomeReason.LatestEligibleReferenceRejected decision
        }

    /// Serializes current-branch materialization so queued References revalidate only when they own the lane.
    let private runCurrentBranchMaterializationCoordinator
        sameRootOnly
        (clients: CurrentBranchMaterializationCoordinatorClients)
        (payload: CurrentBranchReferenceNotification)
        =
        task {
            do! currentBranchMaterializationCoordinatorLane.WaitAsync()

            try
                let! outcome = processCurrentBranchMaterializationNotification sameRootOnly clients payload

                match outcome.Reason with
                | CurrentBranchMaterializationCoordinatorOutcomeReason.WaitingForSafePoint
                | CurrentBranchMaterializationCoordinatorOutcomeReason.WaitingForDegradedResync -> ()
                | _ -> retireCurrentBranchWaitTransition payload

                return outcome
            finally
                currentBranchMaterializationCoordinatorLane.Release() |> ignore
        }

    /// Names the terminal result of one cursor-backed replay wake.
    type internal CurrentBranchReferenceReplayOutcomeReason =
        /// The exact current repository and branch have no persisted cursor; recovery belongs to issue #804.
        | MissingBoundary = 0
        /// The server rejected or failed the replay request without changing the durable cursor.
        | ReplayFailed = 1
        /// One eligible event did not reach a terminal acknowledgement, so the response interval remains open.
        | EventNotAcknowledged = 2
        /// Every eligible event and the server-declared scanned interval were durably acknowledged.
        | IntervalAcknowledged = 3
        /// The registration that admitted the wake was replaced while the wake waited, so nothing was replayed.
        | WakeNoLongerCurrent = 4

    /// Reports the bounded work completed by one durable cursor replay wake.
    type internal CurrentBranchReferenceReplayOutcome =
        { Reason: CurrentBranchReferenceReplayOutcomeReason; ReceivedEventCount: int; AcknowledgedEventCount: int; ScannedThroughAcknowledged: bool }

    /// Provides injectable durable replay, materialization, and cursor-acknowledgement operations.
    type internal CurrentBranchReferenceReplayClients =
        {
            ReadBoundary: unit -> Task<ReferenceMaterializationBoundaryDto option>
            ResolveMissingBoundary: CancellationToken -> Task<ReferenceMaterializationBoundaryDto option>
            Replay: ReferenceMaterializationBoundaryDto -> Task<Result<GraceReturnValue<ReferenceReplayDto>, GraceError>>
            ProcessReference: bool -> CurrentBranchReferenceNotification -> string -> Task<CurrentBranchMaterializationCoordinatorOutcome>
            AcknowledgeCursor:
                ReferenceMaterializationBoundaryDto
                    -> CurrentBranchReferenceNotification option
                    -> string
                    -> CancellationToken
                    -> Task<ReferenceMaterializationBoundaryDto>
        }

    /// Reports whether the coordinator outcome permits the matching eligible event cursor to advance.
    let private currentBranchReplayEventReachedTerminalAcknowledgement (outcome: CurrentBranchMaterializationCoordinatorOutcome) =
        match outcome.Reason, outcome.Decision with
        | CurrentBranchMaterializationCoordinatorOutcomeReason.Applied, _ -> true
        | CurrentBranchMaterializationCoordinatorOutcomeReason.LatestEligibleReferenceRejected, Some decision when
            decision.Reason = LatestCurrentBranchReferenceDecisionReason.SameRoot
            ->
            true
        | _ -> false

    /// A completed Watch Save already applied its status locally. Only a consecutive run of such events
    /// ending at the current root can share one same-root update. Never cross another writer's event.
    let private completedLocalSavePrefix (boundary: ReferenceMaterializationBoundaryDto) (events: ReferenceReplayEventDto array) =
        task {
            let mutable index = 0
            let mutable matched = 0
            let mutable local = true

            while local && index < events.Length && matched = 0 do
                let entry = events[index]
                let payload = entry.Reference

                if
                    String.IsNullOrWhiteSpace entry.EventCursor
                    || payload.ReferenceType <> ReferenceType.Save
                    || (currentBranchReferenceProtocolValidationDecision boundary.RepositoryId boundary.BranchId payload).IsSome
                then
                    local <- false
                else
                    let! completed = localCurrentBranchReferenceEchoLedger.TryConsume(payload)
                    local <- completed
                    let status = graceStatus

                    if
                        completed
                        && status.RootDirectoryId = payload.DirectoryId
                        && status.RootDirectorySha256Hash = payload.Sha256Hash
                        && status.RootDirectoryBlake3Hash = payload.Blake3Hash
                    then
                        matched <- index + 1

                index <- index + 1

            let superseded =
                local
                && matched = 0
                && index > 0
                && localCurrentBranchReferenceEchoLedger.HasLaterLocalRoot(events[index - 1].Reference, graceStatus)

            return matched, superseded
        }

    /// Replays one immutable server interval sequentially and advances only terminally acknowledged opaque cursors. A
    /// wake that is no longer current once it holds the replay gate, or after it reads its boundary, replays nothing.
    let private replayCurrentBranchReferenceEventsWithClients
        (coverLocalSave: ReferenceReplayEventDto -> ReferenceReplayEventDto -> unit)
        (replayGate: SemaphoreSlim)
        (wakeStillCurrent: unit -> bool)
        (clients: CurrentBranchReferenceReplayClients)
        (cancellationToken: CancellationToken)
        =
        let wakeNoLongerCurrent =
            {
                Reason = CurrentBranchReferenceReplayOutcomeReason.WakeNoLongerCurrent
                ReceivedEventCount = 0
                AcknowledgedEventCount = 0
                ScannedThroughAcknowledged = false
            }

        task {
            do! replayGate.WaitAsync(cancellationToken)

            try
                cancellationToken.ThrowIfCancellationRequested()

                if not (wakeStillCurrent ()) then
                    return wakeNoLongerCurrent
                else
                    let! initialBoundary =
                        task {
                            match! clients.ReadBoundary() with
                            | Some boundary -> return Some boundary
                            | None -> return! clients.ResolveMissingBoundary cancellationToken
                        }

                    match initialBoundary with
                    | None ->
                        return
                            {
                                Reason = CurrentBranchReferenceReplayOutcomeReason.MissingBoundary
                                ReceivedEventCount = 0
                                AcknowledgedEventCount = 0
                                ScannedThroughAcknowledged = false
                            }
                    // Reading the boundary can wait on a pending completion, and the registration can change meanwhile.
                    | Some _ when not (wakeStillCurrent ()) -> return wakeNoLongerCurrent
                    | Some initialBoundary ->
                        match! clients.Replay initialBoundary with
                        | Error _ ->
                            return
                                {
                                    Reason = CurrentBranchReferenceReplayOutcomeReason.ReplayFailed
                                    ReceivedEventCount = 0
                                    AcknowledgedEventCount = 0
                                    ScannedThroughAcknowledged = false
                                }
                        | Ok returnValue ->
                            let replay = returnValue.ReturnValue

                            if
                                replay.RepositoryId <> initialBoundary.RepositoryId
                                || replay.BranchId <> initialBoundary.BranchId
                                || String.IsNullOrWhiteSpace replay.ScannedThroughCursor
                            then
                                return
                                    {
                                        Reason = CurrentBranchReferenceReplayOutcomeReason.ReplayFailed
                                        ReceivedEventCount = replay.Events.Length
                                        AcknowledgedEventCount = 0
                                        ScannedThroughAcknowledged = false
                                    }
                            else
                                let mutable currentBoundary = initialBoundary
                                let! localCount, superseded = completedLocalSavePrefix initialBoundary replay.Events
                                let mutable eventIndex = max 0 (localCount - 1)
                                let mutable acknowledgedEventCount = 0
                                let mutable responseIntervalOpen = not superseded

                                while responseIntervalOpen && eventIndex < replay.Events.Length do
                                    cancellationToken.ThrowIfCancellationRequested()
                                    let replayEvent = replay.Events[eventIndex]

                                    if String.IsNullOrWhiteSpace replayEvent.EventCursor then
                                        responseIntervalOpen <- false
                                    else
                                        let! outcome = clients.ProcessReference (eventIndex < localCount) replayEvent.Reference replayEvent.EventCursor

                                        if currentBranchReplayEventReachedTerminalAcknowledgement outcome then
                                            // Local completion can resume at the last Save if its cursor write fails.
                                            // Record that exact target before attempting the write, without announcing yet.
                                            if eventIndex < localCount then
                                                for skipped in 0 .. eventIndex - 1 do
                                                    coverLocalSave replay.Events[skipped] replayEvent

                                            let! acceptedBoundary =
                                                clients.AcknowledgeCursor currentBoundary (Some replayEvent.Reference) replayEvent.EventCursor cancellationToken

                                            currentBoundary <- acceptedBoundary
                                            acknowledgedEventCount <- eventIndex + 1
                                            eventIndex <- eventIndex + 1
                                        else
                                            responseIntervalOpen <- false

                                if responseIntervalOpen then
                                    let! _ = clients.AcknowledgeCursor currentBoundary None replay.ScannedThroughCursor cancellationToken

                                    return
                                        {
                                            Reason = CurrentBranchReferenceReplayOutcomeReason.IntervalAcknowledged
                                            ReceivedEventCount = replay.Events.Length
                                            AcknowledgedEventCount = acknowledgedEventCount
                                            ScannedThroughAcknowledged = true
                                        }
                                else
                                    return
                                        {
                                            Reason = CurrentBranchReferenceReplayOutcomeReason.EventNotAcknowledged
                                            ReceivedEventCount = replay.Events.Length
                                            AcknowledgedEventCount = acknowledgedEventCount
                                            ScannedThroughAcknowledged = false
                                        }
            finally
                replayGate.Release() |> ignore
        }

    /// Serializes current-branch replay wakes so each interval starts from the latest durable cursor.
    let private currentBranchReferenceReplayGate = new SemaphoreSlim(1, 1)

    /// Serialize automatic Rebase with the replay that can otherwise restore its Save over a newer edit.
    type internal AutomaticRebaseCompletion(gate: SemaphoreSlim, announce: unit -> unit) =
        let mutable pending: (RepositoryId * BranchId * ReferenceId * bool) option = None
        let mutable mergedCursor: string option = None

        /// The Save notification can precede the command response. Record the result before admitting replay.
        member _.Run(rebase, wakeRecovery: unit -> unit, token: CancellationToken) =
            task {
                do! gate.WaitAsync(token)
                let mutable recovered = false

                try
                    let completed (repositoryId, branchId, saveId, reused) =
                        pending <- Some(repositoryId, branchId, saveId, reused)
                        mergedCursor <- None
                        recovered <- reused

                    return! rebase completed
                finally
                    gate.Release() |> ignore
                    // A previously recorded Save need not produce a new notification.
                    if recovered then
                        wakeRecovery ()
            }

        /// Remember the exact cursor even if local completion later advances it during ReadBoundary.
        /// A recovered Rebase can also start beyond its Save. The server includes the latest Save
        /// slot and every eligible event after the cursor, so require a complete replay in that case.
        member _.Replay(wakeStillCurrent, clients: CurrentBranchReferenceReplayClients, token) =
            let mutable recoveredBoundary = false

            let observe (boundary: ReferenceMaterializationBoundaryDto) =
                task {
                    let! response = clients.Replay boundary

                    match pending, response with
                    | Some(repo, branch, id, reused), Ok result when boundary.RepositoryId = repo && boundary.BranchId = branch ->
                        let replay = result.ReturnValue

                        if replay.RepositoryId = repo && replay.BranchId = branch then
                            match
                                replay.Events
                                |> Array.tryFind (fun e ->
                                    let r = e.Reference

                                    r.RepositoryId = repo
                                    && r.BranchId = branch
                                    && r.ReferenceId = id
                                    && r.ReferenceType = ReferenceType.Save)
                            with
                            | Some event when not (String.IsNullOrWhiteSpace event.EventCursor) -> mergedCursor <- Some event.EventCursor
                            | None -> recoveredBoundary <- mergedCursor = Some boundary.EventCursor || (reused && mergedCursor.IsNone)
                            | _ -> ()
                    | _ -> ()

                    return response
                }

            /// Announce only after the durable cursor covers the awaited Save.
            let reportCompletion (reference: CurrentBranchReferenceNotification option) cursor =
                let acknowledged =
                    match pending, reference with
                    | Some(repo, branch, id, _), Some save ->
                        save.RepositoryId = repo
                        && save.BranchId = branch
                        && save.ReferenceId = id
                        && save.ReferenceType = ReferenceType.Save
                        && mergedCursor = Some cursor
                    | Some _, None -> recoveredBoundary
                    | _ -> false

                if acknowledged then
                    mergedCursor <- None

                    if wakeStillCurrent () then
                        pending <- None
                        announce ()
                    else
                        // This interval may advance past the Save before the next registration.
                        // The next complete replay can report it just like an already recorded Save.
                        pending <- pending |> Option.map (fun (repo, branch, id, _) -> repo, branch, id, true)

            /// Follow the awaited Save only through a proven, consecutive prefix of completed local Saves.
            let covered (event: ReferenceReplayEventDto) (target: ReferenceReplayEventDto) =
                match pending with
                | Some(repo, branch, id, reused) when
                    event.Reference.ReferenceId = id
                    && event.Reference.RepositoryId = repo
                    && event.Reference.BranchId = branch
                    && mergedCursor = Some event.EventCursor
                    ->
                    pending <- Some(repo, branch, target.Reference.ReferenceId, reused)
                    mergedCursor <- Some target.EventCursor
                | _ -> ()

            let acknowledge prior reference cursor cancellationToken =
                task {
                    let! accepted = clients.AcknowledgeCursor prior reference cursor cancellationToken

                    reportCompletion reference cursor
                    return accepted
                }

            replayCurrentBranchReferenceEventsWithClients covered gate wakeStillCurrent { clients with Replay = observe; AcknowledgeCursor = acknowledge } token

    /// Rejects replay acknowledgement unless the current local root exactly matches the event root identity.
    let internal ensureCurrentBranchReplayReferenceRootAcknowledged (status: GraceWatchStatus) (reference: CurrentBranchReferenceNotification option) =
        match reference with
        | Some payload when not (currentBranchReferenceMatchesLocalRoot status payload) ->
            invalidOp "Watch local root does not acknowledge the replayed Reference."
        | _ -> ()

    /// Captures every durable and configured identity that must remain stable across the Watch IPC startup claim.
    type private InitializedWatchLocalState =
        {
            Status: GraceStatus
            OwnerId: OwnerId
            OrganizationId: OrganizationId
            RepositoryId: RepositoryId
            BranchId: BranchId
            RootDirectory: string
            GraceStatusFile: string
            LocalStatusRevision: int64
            Boundary: ReferenceMaterializationBoundaryDto
        }

    let mutable private afterWatchStartupClaim = fun () -> ()
    let mutable private beforeWatchCallbackRuntimeSetup = fun () -> ()

    /// Installs a deterministic change after IPC claim so tests can prove the second trust boundary fails closed.
    let internal setAfterWatchStartupClaimForTests probe = afterWatchStartupClaim <- probe

    /// Restores the production Watch startup path after post-claim race tests.
    let internal resetAfterWatchStartupClaimForTests () = afterWatchStartupClaim <- fun () -> ()

    /// Installs an observer at the first callback/runtime setup boundary for public startup-order tests.
    let internal setBeforeWatchCallbackRuntimeSetupForTests probe = beforeWatchCallbackRuntimeSetup <- probe

    /// Restores the production callback/runtime setup boundary after public startup-order tests.
    let internal resetBeforeWatchCallbackRuntimeSetupForTests () = beforeWatchCallbackRuntimeSetup <- fun () -> ()

    /// When SQLite closes its last connection to .grace/grace-local.db, it deletes `-shm` before `-wal`, so a Watch that
    /// starts right after another grace command exits can find `-wal` alone. Watch startup re-checks for up to this long
    /// before it treats a lone `-wal` as a damaged sidecar set and refuses to start.
    let private watchStartupWalSidecarSettleBound = TimeSpan.FromSeconds(2.0)

    /// How often Watch startup re-checks a lone `-wal` within watchStartupWalSidecarSettleBound.
    let private watchStartupWalSidecarPollInterval = TimeSpan.FromMilliseconds(50.0)

    /// Reads the monotonic clock that sets Watch startup's sidecar deadline.
    let private systemWatchStartupWalSidecarClock () = System.Diagnostics.Stopwatch.GetElapsedTime(0L)

    /// Waits between Watch startup's sidecar re-checks.
    let private systemWatchStartupWalSidecarDelay (interval: TimeSpan) = Task.Delay(interval)

    let mutable private watchStartupWalSidecarClock: unit -> TimeSpan = systemWatchStartupWalSidecarClock
    let mutable private watchStartupWalSidecarDelay: TimeSpan -> Task = systemWatchStartupWalSidecarDelay
    let mutable private beforeWatchStartupGuardedRead: string -> unit = fun _ -> ()

    /// Replaces the clock and the wait for Watch startup's sidecar re-checks so tests control time instead of sleeping.
    let internal setWatchStartupWalSidecarTimeForTests clock delay =
        watchStartupWalSidecarClock <- clock
        watchStartupWalSidecarDelay <- delay

    /// Installs an observer that runs before each attempt of a guarded Watch startup read ("inspection" or "status"), so
    /// tests can stage another process's close at that exact point.
    let internal setBeforeWatchStartupGuardedReadForTests probe = beforeWatchStartupGuardedRead <- probe

    /// Restores the real clock, wait, and read boundary for Watch startup's sidecar re-checks.
    let internal resetWatchStartupWalSidecarSeamsForTests () =
        watchStartupWalSidecarClock <- systemWatchStartupWalSidecarClock
        watchStartupWalSidecarDelay <- systemWatchStartupWalSidecarDelay
        beforeWatchStartupGuardedRead <- fun _ -> ()

    /// Runs one of Watch startup's read-only reads. While that read refuses because its own sidecar check found `-wal`
    /// without `-shm`, re-runs it until a monotonic deadline one bound away, capping each wait to the time left. After
    /// the deadline the last refusal stands, so a damaged sidecar set still fails with today's message. Only Watch startup
    /// retries; other callers of these reads refuse at once.
    let private retryWatchStartupReadWhileWalWithoutShm (readName: string) (read: unit -> Task<'T * bool>) =
        task {
            let deadline = watchStartupWalSidecarClock () + watchStartupWalSidecarSettleBound

            beforeWatchStartupGuardedRead readName
            let! first = read ()
            let mutable result = fst first
            let mutable walWithoutShm = snd first
            let mutable remaining = deadline - watchStartupWalSidecarClock ()

            if walWithoutShm && remaining > TimeSpan.Zero then
                logToAnsiConsole
                    Colors.Verbose
                    $"Grace Watch found local state's -wal without its -shm; re-checking for up to {watchStartupWalSidecarSettleBound.TotalSeconds:F0} s while another grace process finishes closing it."

            while walWithoutShm && remaining > TimeSpan.Zero do
                do!
                    watchStartupWalSidecarDelay (
                        if remaining < watchStartupWalSidecarPollInterval then
                            remaining
                        else
                            watchStartupWalSidecarPollInterval
                    )

                beforeWatchStartupGuardedRead readName
                let! next = read ()
                result <- fst next
                walWithoutShm <- snd next
                remaining <- deadline - watchStartupWalSidecarClock ()

            return result
        }

    /// Reads a complete status tree and permits only an exact recoverable Watch completion to explain a predecessor boundary.
    let private requireInitializedLocalStateForWatch allowRecoverableWatchCompletion cachedConfiguration operationalConfiguration =
        task {
            requireOperationalConfigurationSnapshotCurrent "Watch" cachedConfiguration operationalConfiguration

            let! inspection =
                retryWatchStartupReadWhileWalWithoutShm "inspection" (fun () ->
                    Task.FromResult(Grace.CLI.LocalStateDb.inspectReadOnlyReportingWalWithoutShm operationalConfiguration.GraceStatusFile))

            if
                not inspection.OpenedReadOnly
                || inspection.SchemaVersion <> Some Grace.CLI.LocalStateDb.SchemaVersion
                || inspection.MissingRequiredTables.Length > 0
                || inspection.MissingRequiredIndexes.Length > 0
                || inspection.IntegrityCheckRows <> [| "ok" |]
                || inspection.ForeignKeyViolations.Length > 0
            then
                invalidOp "Grace Watch requires healthy initialized local state; run materializing grace connect or grace doctor --repair-local-state."

            let! revisionBefore = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly operationalConfiguration.GraceStatusFile

            let! statusResult =
                retryWatchStartupReadWhileWalWithoutShm "status" (fun () ->
                    Grace.CLI.LocalStateDb.readCompleteStatusSnapshotReadOnlyReportingWalWithoutShm
                        operationalConfiguration.GraceStatusFile
                        operationalConfiguration.OwnerId
                        operationalConfiguration.OrganizationId
                        operationalConfiguration.RepositoryId)

            let status =
                match statusResult with
                | Ok value -> value
                | Error error -> invalidOp $"Grace Watch could not read initialized local status: {error}"

            let mutable root = LocalDirectoryVersion.Default

            if
                status.RootDirectoryId = DirectoryVersionId.Empty
                || String.IsNullOrWhiteSpace(string status.RootDirectorySha256Hash)
                || String.IsNullOrWhiteSpace(string status.RootDirectoryBlake3Hash)
                || isNull status.Index
                || not (status.Index.TryGetValue(status.RootDirectoryId, &root))
                || root.RelativePath <> Constants.RootDirectoryPath
                || root.Sha256Hash <> status.RootDirectorySha256Hash
                || root.Blake3Hash <> status.RootDirectoryBlake3Hash
            then
                invalidOp "Grace Watch requires a complete initialized local status tree; run materializing grace connect or grace doctor --repair-local-state."

            let! boundaryResult =
                Grace.CLI.LocalStateDb.readRemoteReferenceBoundary
                    operationalConfiguration.GraceStatusFile
                    operationalConfiguration.RepositoryId
                    operationalConfiguration.BranchId

            let boundaryTargetsStatus (boundary: ReferenceMaterializationBoundaryDto) =
                boundary.DirectoryId = status.RootDirectoryId
                && boundary.Sha256Hash = status.RootDirectorySha256Hash
                && boundary.Blake3Hash = status.RootDirectoryBlake3Hash

            let boundaryHasCurrentIdentity (boundary: ReferenceMaterializationBoundaryDto) =
                boundary.RepositoryId = operationalConfiguration.RepositoryId
                && boundary.BranchId = operationalConfiguration.BranchId
                && not (String.IsNullOrWhiteSpace boundary.EventCursor)

            let! exactRecoverableCompletion =
                match boundaryResult with
                | Some boundary when
                    allowRecoverableWatchCompletion
                    && boundaryHasCurrentIdentity boundary
                    && not (boundaryTargetsStatus boundary)
                    ->
                    task {
                        match! WorkingDirectoryUpdate.Watch.tryReadCompletionForStatus status with
                        | Some(eventCursor, _, Grace.CLI.LocalStateDb.WorkingDirectoryUpdateCompletion.Pending) when eventCursor <> boundary.EventCursor ->
                            return true
                        | Some(eventCursor, _, Grace.CLI.LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal) when eventCursor <> boundary.EventCursor ->
                            return true
                        | _ -> return false
                    }
                | _ -> Task.FromResult false

            let boundary =
                match boundaryResult with
                | Some boundary when
                    boundaryHasCurrentIdentity boundary
                    && (boundaryTargetsStatus boundary || exactRecoverableCompletion)
                    ->
                    boundary
                | _ ->
                    invalidOp
                        "Grace Watch requires a matching initialized remote-event boundary; run materializing grace connect or grace doctor --repair-local-state."

            let! revisionAfter = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly operationalConfiguration.GraceStatusFile

            if revisionAfter <> revisionBefore then
                invalidOp "Grace Watch local state changed while startup trust was being validated."

            return
                {
                    Status = status
                    OwnerId = operationalConfiguration.OwnerId
                    OrganizationId = operationalConfiguration.OrganizationId
                    RepositoryId = operationalConfiguration.RepositoryId
                    BranchId = operationalConfiguration.BranchId
                    RootDirectory = operationalConfiguration.RootDirectory
                    GraceStatusFile = operationalConfiguration.GraceStatusFile
                    LocalStatusRevision = revisionAfter
                    Boundary = boundary
                }
        }

    /// Rejects any configured or durable identity change across the atomic Watch IPC startup claim.
    let private requireWatchLocalStateUnchangedAfterClaim expected actual =
        let pathComparison =
            if OperatingSystem.IsWindows() then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal

        let samePath left right = String.Equals(Path.GetFullPath(left), Path.GetFullPath(right), pathComparison)

        if
            actual.OwnerId <> expected.OwnerId
            || actual.OrganizationId <> expected.OrganizationId
            || actual.RepositoryId <> expected.RepositoryId
            || actual.BranchId <> expected.BranchId
            || not (samePath actual.RootDirectory expected.RootDirectory)
            || not (samePath actual.GraceStatusFile expected.GraceStatusFile)
            || actual.LocalStatusRevision <> expected.LocalStatusRevision
            || actual.Status.RootDirectoryId <> expected.Status.RootDirectoryId
            || actual.Status.RootDirectorySha256Hash <> expected.Status.RootDirectorySha256Hash
            || actual.Status.RootDirectoryBlake3Hash <> expected.Status.RootDirectoryBlake3Hash
            || actual.Boundary.RepositoryId <> expected.Boundary.RepositoryId
            || actual.Boundary.BranchId <> expected.Boundary.BranchId
            || actual.Boundary.DirectoryId <> expected.Boundary.DirectoryId
            || actual.Boundary.Sha256Hash <> expected.Boundary.Sha256Hash
            || actual.Boundary.Blake3Hash <> expected.Boundary.Blake3Hash
            || actual.Boundary.EventCursor <> expected.Boundary.EventCursor
        then
            invalidOp "Grace Watch local state changed after the Watch startup claim; startup was aborted before callback or runtime setup."

    /// Persists an opaque cursor only after current branch, safe-state, root, and prior-boundary evidence are reread.
    let private acknowledgeCurrentBranchReferenceReplayCursor
        (expectedBoundary: ReferenceMaterializationBoundaryDto)
        (reference: CurrentBranchReferenceNotification option)
        eventCursor
        (cancellationToken: CancellationToken)
        =
        task {
            cancellationToken.ThrowIfCancellationRequested()
            let current = Current()

            match tryInspectCurrentDirectoryConfiguration () with
            | Error error -> invalidOp $"Watch could not reread persisted repository identity before cursor acknowledgement: {error}"
            | Ok persisted when
                persisted.Configuration.RepositoryId <> current.RepositoryId
                || persisted.Configuration.BranchId <> current.BranchId
                || expectedBoundary.RepositoryId <> current.RepositoryId
                || expectedBoundary.BranchId <> current.BranchId
                ->
                invalidOp "Watch repository or branch identity changed before cursor acknowledgement."
            | Ok _ -> ()

            match reference with
            | Some payload ->
                let target =
                    WorkingDirectoryUpdateContracts.Target.create
                        current.RepositoryId
                        current.BranchId
                        payload.DirectoryId
                        payload.Sha256Hash
                        payload.Blake3Hash
                    |> Result.defaultWith (fun error -> invalidOp $"Watch replay target is invalid before cursor acknowledgement: {error}")

                let operation =
                    WorkingDirectoryUpdateContracts.Operation.watchReplay current.RepositoryId current.BranchId eventCursor
                    |> Result.defaultWith (fun error -> invalidOp $"Watch replay operation is invalid before cursor acknowledgement: {error}")

                match! Grace.CLI.LocalStateDb.readWorkingDirectoryUpdateCompletion current.GraceStatusFile target operation with
                | Some Grace.CLI.LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal -> ()
                | Some Grace.CLI.LocalStateDb.WorkingDirectoryUpdateCompletion.Pending ->
                    invalidOp "Watch replay local completion remained pending before cursor acknowledgement."
                | None -> invalidOp "Watch replay local completion was missing before cursor acknowledgement."

                let! revisionBefore = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly current.GraceStatusFile

                let! completeStatus =
                    Grace.CLI.LocalStateDb.readCompleteStatusSnapshotReadOnly
                        current.GraceStatusFile
                        current.OwnerId
                        current.OrganizationId
                        current.RepositoryId

                let! revisionAfter = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly current.GraceStatusFile

                let status =
                    match completeStatus with
                    | Error error -> invalidOp $"Watch could not reread complete local status before cursor acknowledgement: {error}"
                    | Ok _ when revisionBefore <> revisionAfter -> invalidOp "Watch local status changed while cursor acknowledgement facts were reread."
                    | Ok status when
                        status.RootDirectoryId <> payload.DirectoryId
                        || status.RootDirectorySha256Hash <> payload.Sha256Hash
                        || status.RootDirectoryBlake3Hash <> payload.Blake3Hash
                        ->
                        invalidOp "Watch local status did not match the terminal replay target before cursor acknowledgement."
                    | Ok status -> status

                let acceptedBoundary =
                    { expectedBoundary with
                        DirectoryId = status.RootDirectoryId
                        Sha256Hash = status.RootDirectorySha256Hash
                        Blake3Hash = status.RootDirectoryBlake3Hash
                        EventCursor = eventCursor
                    }

                let! durableBoundary =
                    Grace.CLI.LocalStateDb.readRemoteReferenceBoundary current.GraceStatusFile expectedBoundary.RepositoryId expectedBoundary.BranchId

                if durableBoundary <> Some expectedBoundary then
                    invalidOp "Watch replay cursor changed before this event could acknowledge it."

                cancellationToken.ThrowIfCancellationRequested()

                let! advancedBoundary =
                    Grace.CLI.LocalStateDb.advanceRemoteReferenceBoundaryCursor current.GraceStatusFile expectedBoundary acceptedBoundary cancellationToken

                if tryPublishCurrentBranchMaterializationCleanStatus () then
                    return advancedBoundary
                else
                    setGraceWatchPendingWorkStatusFlag true
                    let dirtyPublicationVerified = tryPublishCurrentBranchMaterializationDirtyStatus ()

                    let reason =
                        if dirtyPublicationVerified then
                            "Watch replay cursor advanced after terminal local completion, but clean IPC/status publication failed"
                        else
                            "Watch replay cursor advanced after terminal local completion, but clean IPC/status publication failed and dirty replacement was unproven"

                    requestGraceWatchExplicitResync reason
                    return advancedBoundary
            | None ->
                let! inspection = inspectGraceWatchStatus ()

                let gatePayload = { CurrentBranchReferenceNotification.Default with RepositoryId = current.RepositoryId; BranchId = current.BranchId }

                match currentBranchMaterializationStatusGate true None gatePayload inspection with
                | Clean status ->
                    let acceptedBoundary =
                        { expectedBoundary with
                            DirectoryId = status.RootDirectoryId
                            Sha256Hash = status.RootDirectorySha256Hash
                            Blake3Hash = status.RootDirectoryBlake3Hash
                            EventCursor = eventCursor
                        }

                    let! durableBoundary =
                        Grace.CLI.LocalStateDb.readRemoteReferenceBoundary current.GraceStatusFile expectedBoundary.RepositoryId expectedBoundary.BranchId

                    if durableBoundary <> Some expectedBoundary then
                        invalidOp "Watch replay cursor changed before this response interval could acknowledge it."

                    cancellationToken.ThrowIfCancellationRequested()

                    return!
                        Grace.CLI.LocalStateDb.advanceRemoteReferenceBoundaryCursor current.GraceStatusFile expectedBoundary acceptedBoundary cancellationToken
                | NotCurrentBranch -> return invalidOp "Watch branch identity changed before cursor acknowledgement."
                | Blocked reason -> return invalidOp $"Watch local work blocked cursor acknowledgement: {reason}."
                | Degraded reason -> return invalidOp $"Watch local state blocked cursor acknowledgement: {reason}."
        }

    /// Exposes the production terminal-completion, cursor-CAS, and clean-IPC sequence to focused Watch tests.
    let internal acknowledgeCurrentBranchReferenceReplayCursorForWatchTests expectedBoundary reference eventCursor cancellationToken =
        acknowledgeCurrentBranchReferenceReplayCursor expectedBoundary reference eventCursor cancellationToken

    /// Completes a crash-retained Watch WDU row and advances only its exact cursor before replaying newer events.
    let private resumePendingWatchCompletionBeforeReplay (cancellationToken: CancellationToken) =
        task {
            let current = Current()

            let! expectedBoundary = Grace.CLI.LocalStateDb.readRemoteReferenceBoundary current.GraceStatusFile current.RepositoryId current.BranchId

            let acknowledgeCompletion eventCursor receipt =
                task {
                    let boundary =
                        expectedBoundary
                        |> Option.defaultWith (fun () -> invalidOp "Watch cannot advance a recovered WDU completion without its prior durable cursor boundary.")

                    if boundary.EventCursor = eventCursor then
                        invalidOp "Watch recovered completion already matches the durable cursor boundary."

                    let target = WorkingDirectoryUpdateContracts.Receipt.target receipt

                    let payload =
                        { CurrentBranchReferenceNotification.Default with
                            RepositoryId = WorkingDirectoryUpdateContracts.Target.repositoryId target
                            BranchId = WorkingDirectoryUpdateContracts.Target.branchId target
                            DirectoryId = WorkingDirectoryUpdateContracts.Target.rootDirectoryVersionId target
                            Sha256Hash = WorkingDirectoryUpdateContracts.Target.sha256Hash target
                            Blake3Hash = WorkingDirectoryUpdateContracts.Target.blake3Hash target
                        }

                    let! advancedBoundary = acknowledgeCurrentBranchReferenceReplayCursor boundary (Some payload) eventCursor cancellationToken

                    return Some advancedBoundary
                }

            match! WorkingDirectoryUpdate.Watch.resumePendingFinalization cancellationToken WorkingDirectoryUpdate.Watch.none with
            | None ->
                match expectedBoundary with
                | None -> return None
                | Some boundary ->
                    let! statusResult =
                        Grace.CLI.LocalStateDb.readCompleteStatusSnapshotReadOnly
                            current.GraceStatusFile
                            current.OwnerId
                            current.OrganizationId
                            current.RepositoryId

                    let status =
                        statusResult
                        |> Result.defaultWith (fun error -> invalidOp $"Watch could not read local status while recovering terminal completion: {error}")

                    match! WorkingDirectoryUpdate.Watch.tryReadCompletionForStatus status with
                    | Some(eventCursor, receipt, Grace.CLI.LocalStateDb.WorkingDirectoryUpdateCompletion.Terminal) when
                        boundary.EventCursor <> eventCursor
                        && (boundary.DirectoryId <> status.RootDirectoryId
                            || boundary.Sha256Hash <> status.RootDirectorySha256Hash
                            || boundary.Blake3Hash <> status.RootDirectoryBlake3Hash)
                        ->
                        return! acknowledgeCompletion eventCursor receipt
                    | _ -> return expectedBoundary
            | Some(eventCursor, outcome) ->
                match outcome with
                | WorkingDirectoryUpdateContracts.Outcome.Updated receipt
                | WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt -> return! acknowledgeCompletion eventCursor receipt
                | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(_, failure)
                | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure
                | WorkingDirectoryUpdateContracts.Outcome.Rejected failure ->
                    return invalidOp $"Watch could not recover pending local completion: {WorkingDirectoryUpdateContracts.Failure.reason failure}"
        }

    /// Claims Watch startup, settles an exact retained completion, and crosses the runtime boundary only after clean IPC is verified.
    let private recoverInitializedLocalStateBeforeWatchRuntime cachedOperationalConfiguration operationalConfiguration (cancellationToken: CancellationToken) =
        task {
            let! initializedStateBeforeClaim = requireInitializedLocalStateForWatch true cachedOperationalConfiguration operationalConfiguration

            let! graceWatchClaim = claimGraceWatchInterprocessFile ()

            if not graceWatchClaim.Claimed then
                logToAnsiConsole Colors.Error "GraceWatch is already running."
                raise (WatchCommandExit -1)

            // Read the saved configuration again now that this Watch owns the working directory.
            adoptSavedConfigurationVersion ()
            use _ = holdConfigurationVersionForWatchStatus ()
            afterWatchStartupClaim ()

            let! initializedStateAfterClaim = requireInitializedLocalStateForWatch true cachedOperationalConfiguration operationalConfiguration

            requireWatchLocalStateUnchangedAfterClaim initializedStateBeforeClaim initializedStateAfterClaim

            let predecessorBoundary: ReferenceMaterializationBoundaryDto = initializedStateAfterClaim.Boundary
            let! recoveredBoundary = resumePendingWatchCompletionBeforeReplay cancellationToken

            let recoveryAdvanced =
                match recoveredBoundary with
                | Some(boundary: ReferenceMaterializationBoundaryDto) ->
                    boundary.DirectoryId <> predecessorBoundary.DirectoryId
                    || boundary.Sha256Hash <> predecessorBoundary.Sha256Hash
                    || boundary.Blake3Hash <> predecessorBoundary.Blake3Hash
                    || boundary.EventCursor <> predecessorBoundary.EventCursor
                | None -> false

            let! initializedState = requireInitializedLocalStateForWatch false cachedOperationalConfiguration operationalConfiguration

            if recoveryAdvanced then
                match recoveredBoundary with
                | Some(boundary: ReferenceMaterializationBoundaryDto) when
                    boundary.RepositoryId = initializedState.Boundary.RepositoryId
                    && boundary.BranchId = initializedState.Boundary.BranchId
                    && boundary.DirectoryId = initializedState.Boundary.DirectoryId
                    && boundary.Sha256Hash = initializedState.Boundary.Sha256Hash
                    && boundary.Blake3Hash = initializedState.Boundary.Blake3Hash
                    && boundary.EventCursor = initializedState.Boundary.EventCursor
                    ->
                    ()
                | _ -> invalidOp "Watch startup recovery did not retain its exact advanced cursor boundary."

                let! inspection = inspectGraceWatchStatus ()

                match inspection.Status with
                | Some status when
                    inspection.IsConfirmedByWatch
                    && status.RootDirectoryId = initializedState.Status.RootDirectoryId
                    && status.RootDirectorySha256Hash = initializedState.Status.RootDirectorySha256Hash
                    && status.RootDirectoryBlake3Hash = initializedState.Status.RootDirectoryBlake3Hash
                    && not status.HasPendingWatchWork
                    && status.IsWorkingTreeClean
                    ->
                    ()
                | _ -> invalidOp "Watch startup recovery did not publish verified clean IPC before runtime admission."

            beforeWatchCallbackRuntimeSetup ()
            return initializedState
        }

    /// Exercises the production pre-runtime Watch recovery boundary without creating callbacks, scans, or SignalR connections.
    let internal recoverInitializedLocalStateBeforeWatchRuntimeForTests cancellationToken =
        task {
            let cachedOperationalConfiguration = Current()

            let operationalConfiguration = captureOperationalConfigurationSnapshot "Watch" cachedOperationalConfiguration

            let! initializedState = recoverInitializedLocalStateBeforeWatchRuntime cachedOperationalConfiguration operationalConfiguration cancellationToken

            return initializedState.Status
        }

    /// Invokes the typed replay route from the current durable boundary and processes eligible events one at a time,
    /// while `wakeStillCurrent` holds once the wake owns the replay gate and again after it reads its boundary. The replay
    /// asks for `replayBranchId`, the branch whose registration admitted the wake, when there is one; the call is not
    /// made when Watch's current branch is no longer that branch.
    let private replayCurrentBranchReferenceEventsWhile
        (completion: AutomaticRebaseCompletion)
        (replayBranchId: BranchId option)
        (wakeStillCurrent: unit -> bool)
        (cancellationToken: CancellationToken)
        =
        task {
            try
                let clients =
                    {
                        ReadBoundary = fun () -> resumePendingWatchCompletionBeforeReplay cancellationToken
                        ResolveMissingBoundary = fun _ -> Task.FromResult(None)
                        Replay =
                            fun boundary ->
                                let current = Current()

                                let branchId = replayBranchId |> Option.defaultValue current.BranchId

                                let correlationId = generateCorrelationId ()

                                if current.BranchId <> branchId then
                                    Task.FromResult(
                                        Error(
                                            GraceError.Create
                                                "Watch's current branch changed before the replay call; the next registration replays."
                                                correlationId
                                        )
                                    )
                                else
                                    let parameters =
                                        ReplayReferenceEventsParameters(
                                            OwnerId = $"{current.OwnerId}",
                                            OwnerName = current.OwnerName,
                                            OrganizationId = $"{current.OrganizationId}",
                                            OrganizationName = current.OrganizationName,
                                            RepositoryId = $"{current.RepositoryId}",
                                            RepositoryName = current.RepositoryName,
                                            BranchId = $"{branchId}",
                                            BranchName = current.BranchName,
                                            CursorRepositoryId = $"{boundary.RepositoryId}",
                                            CursorBranchId = $"{boundary.BranchId}",
                                            EventCursor = boundary.EventCursor,
                                            CorrelationId = correlationId
                                        )

                                    Grace.SDK.Branch.ReplayReferenceEvents parameters
                        ProcessReference =
                            fun sameRootOnly payload eventCursor ->
                                runCurrentBranchMaterializationCoordinator
                                    sameRootOnly
                                    {
                                        InspectLocalStatus = inspectGraceWatchStatus
                                        RequestDegradedResync = requestGraceWatchExplicitResync
                                        ApplyReference =
                                            fun acceptedPayload acceptedStatus ->
                                                applyCurrentBranchReferenceThroughWorkingDirectoryUpdate
                                                    acceptedPayload
                                                    acceptedStatus
                                                    eventCursor
                                                    cancellationToken
                                    }
                                    payload
                        AcknowledgeCursor = acknowledgeCurrentBranchReferenceReplayCursor
                    }

                let! outcome = completion.Replay(wakeStillCurrent, clients, cancellationToken)

                match outcome.Reason with
                | CurrentBranchReferenceReplayOutcomeReason.WakeNoLongerCurrent ->
                    logToAnsiConsole
                        Colors.Verbose
                        "Watch skipped a cursor replay wake because the SignalR registration that admitted it changed while it waited; the next completed registration replays."
                | CurrentBranchReferenceReplayOutcomeReason.MissingBoundary ->
                    logToAnsiConsole Colors.Verbose "Watch replay kept the current local root unchanged because no safe remote event boundary was established."
                | CurrentBranchReferenceReplayOutcomeReason.ReplayFailed ->
                    logToAnsiConsole Colors.Error "Watch could not replay the current branch cursor; the durable cursor remains unchanged."
                | CurrentBranchReferenceReplayOutcomeReason.EventNotAcknowledged -> ()
                | CurrentBranchReferenceReplayOutcomeReason.IntervalAcknowledged -> ()
                | _ -> logToAnsiConsole Colors.Error "Watch replay returned an unsupported local outcome; the durable cursor remains unchanged."
            with ex ->
                reportReplayFailure cancellationToken (logToAnsiConsole Colors.Error) ex
        }

    /// Replays for a wake admitted by a completed SignalR registration, only while that registration is still current once
    /// the wake owns the replay gate.
    let private replayCurrentBranchReferenceEvents completion (wake: SignalRBranchSubscriptionRefreshAuthority) (cancellationToken: CancellationToken) =
        replayCurrentBranchReferenceEventsWhile completion (Some wake.BranchId) (fun () -> signalRReplayWakeStillCurrent wake) cancellationToken

    /// Keep the transition and marker callbacks registered only for the lifetime of this Watch command.
    let internal registerTransitionReplay (token: CancellationToken) replay =
        let request () = replay token
        lock transitionReplayRequestLock (fun () -> requestCurrentBranchReferenceReplayAfterTransitionCompletion <- request)

        { new IDisposable with
            member _.Dispose() =
                lock transitionReplayRequestLock (fun () ->
                    if obj.ReferenceEquals(requestCurrentBranchReferenceReplayAfterTransitionCompletion, request) then
                        requestCurrentBranchReferenceReplayAfterTransitionCompletion <- ignore)
        }

    /// The production transition and marker replay wake, admitted by a completed SignalR registration.
    let private requestRegisteredCurrentBranchReplay completion cancellationToken =
        replayAfterCompletedBranchRegistration (fun wake -> replayCurrentBranchReferenceEvents completion wake cancellationToken)
        |> ignore

    /// Installs a deterministic cursor-replay wake used by marker and transition tests.
    let internal setCurrentBranchReferenceReplayRequestForWatchTests request =
        lock transitionReplayRequestLock (fun () -> requestCurrentBranchReferenceReplayAfterTransitionCompletion <- request)

    /// Clear the test callback when no Watch command is running.
    let internal resetCurrentBranchReferenceReplayRequestForWatchTests () = setCurrentBranchReferenceReplayRequestForWatchTests ignore

    /// Exposes sequential cursor replay to deterministic Watch tests without a server or filesystem watcher.
    let internal replayCurrentBranchReferenceEventsWithClientsForWatchTests replayGate clients cancellationToken =
        replayCurrentBranchReferenceEventsWithClients (fun _ _ -> ()) replayGate (fun () -> true) clients cancellationToken

    /// Exposes a registration-admitted replay wake to Watch tests: it replays only while the registration that admitted
    /// `wake` is still current once the wake owns `replayGate`.
    let internal replayCurrentBranchReferenceEventsForRegistrationWakeForWatchTests replayGate wake clients cancellationToken =
        replayCurrentBranchReferenceEventsWithClients (fun _ _ -> ()) replayGate (fun () -> signalRReplayWakeStillCurrent wake) clients cancellationToken

    /// Runs the composed production missing-boundary, SDK replay, materialization, and cursor-acknowledgement path for hosted acceptance tests.
    let internal replayCurrentBranchReferenceEventsForHostedTests cancellationToken =
        replayCurrentBranchReferenceEventsWhile (AutomaticRebaseCompletion(currentBranchReferenceReplayGate, ignore)) None (fun () -> true) cancellationToken

    /// Exposes same-branch Reference notification identity matching to Watch tests without opening a HubConnection.
    let internal currentBranchReferenceNotificationTargetsCurrentBranchForWatchTests payload = currentBranchReferenceNotificationTargetsCurrentBranch payload

    /// Exposes the active cursor-backed materialization coordinator to focused Watch replay tests.
    let internal processReplayWithRootCheckForWatchTests sameRootOnly inspectLocalStatus requestDegradedResync applyReference payload =
        task {
            if currentBranchReferenceNotificationTargetsCurrentBranch payload then
                let! outcome =
                    runCurrentBranchMaterializationCoordinator
                        sameRootOnly
                        { InspectLocalStatus = inspectLocalStatus; RequestDegradedResync = requestDegradedResync; ApplyReference = applyReference }
                        payload

                return Some outcome
            else
                return None
        }

    /// Exercises ordinary remote replay without requiring a same-root acknowledgement.
    let internal processCurrentBranchReferenceReplayWithClientsForWatchTests = processReplayWithRootCheckForWatchTests false

    /// How many times one registration runs again because the hub connection changed under it.
    let private maxSignalRRegistrationRestarts = 3

    /// Look up the parent by the identity of the watched Branch, even when the notification was delayed.
    let private parentLookupParameters (current: Grace.Shared.Client.Configuration.GraceConfiguration) =
        GetBranchParameters(
            OwnerId = $"{current.OwnerId}",
            OrganizationId = $"{current.OrganizationId}",
            RepositoryId = $"{current.RepositoryId}",
            BranchId = $"{current.BranchId}"
        )

    /// Registers the SignalR repository and branch groups only while the local refresh still has authority for the
    /// active branch.
    let private registerCurrentSignalRParentBranchWithClients
        (connectionState: unit -> HubConnectionState)
        (connectionId: unit -> string)
        (getParentBranch: GetBranchParameters -> Task<Result<GraceReturnValue<Grace.Types.Branch.BranchDto>, GraceError>>)
        (registerRepository: RepositoryId -> CancellationToken -> Task)
        (registerCurrentBranch: RepositoryId -> BranchId -> CancellationToken -> Task)
        (registerParentBranch: BranchId -> BranchId -> CancellationToken -> Task)
        (cancellationToken: CancellationToken)
        =
        /// The generation the latest registration sequence began, so a final failure is recorded for that generation only.
        let startedGeneration = ref None

        /// Runs the whole registration sequence, repository then current branch then parent branch, on the connection
        /// `sequenceConnectionId` names. The registration completes only when that connection is still the active one,
        /// so all three joins ran on it; a replacement connection supersedes it, and the caller runs the sequence again
        /// on the new connection.
        let registerSequence (sequenceConnectionId: string) =
            task {
                let refreshAuthority = beginSignalRBranchSubscriptionRefresh ()
                startedGeneration.Value <- Some refreshAuthority.Generation

                let current = Current()

                let branchGetParameters = parentLookupParameters current

                /// Logs that a branch change replaced this registration's generation, and reports it.
                let invalidated (message: string) =
                    logToAnsiConsole
                        Colors.Important
                        $"Grace Watch ignored stale SignalR registration generation {refreshAuthority.Generation} for branch {refreshAuthority.BranchId}; {message}."

                    Ok(InvalidatedByBranchChange refreshAuthority.Generation)

                /// Refuses to complete a registration whose joins did not all run on `sequenceConnectionId`. The client
                /// reports a replacement connection's ID before Watch's Reconnecting handler advances the generation.
                let requireSequenceConnection () =
                    let activeConnectionId = connectionId ()

                    if activeConnectionId <> sequenceConnectionId then
                        raise (
                            InvalidOperationException(
                                $"SignalR connection changed from {sequenceConnectionId} to {activeConnectionId} before registration generation {refreshAuthority.Generation} completed."
                            )
                        )

                if not (signalRBranchSubscriptionRefreshStillCurrent refreshAuthority) then
                    return invalidated "current branch identity changed before hub registration"
                else
                    // A replacement connection belongs to no group, and Promotions reach only the repository group, so
                    // every registration joins the repository group again. Joining it trusts no parent branch.
                    do! registerRepository current.RepositoryId cancellationToken

                    logToAnsiConsole
                        Colors.Highlighted
                        $"SignalR Hub connection state: {connectionState ()}. Listening for changes in repository {current.RepositoryName} ({current.RepositoryId}); connectionId: {connectionId ()}."

                    if not (signalRBranchSubscriptionRefreshStillCurrent refreshAuthority) then
                        return invalidated "current branch identity changed after repository registration"
                    else
                        do! registerCurrentBranch current.RepositoryId refreshAuthority.BranchId cancellationToken

                        if not (signalRBranchSubscriptionRefreshStillCurrent refreshAuthority) then
                            return invalidated "current branch identity changed after current-branch registration"
                        else
                            match! getParentBranch branchGetParameters with
                            | Ok returnValue ->
                                let parentBranchDto = returnValue.ReturnValue

                                // Trust the parent only after the hub admitted this connection to its group. A promotion that
                                // arrives while the registration is pending finds no trusted parent and starts no auto-rebase.
                                if signalRBranchSubscriptionRefreshStillCurrent refreshAuthority then
                                    do! registerParentBranch refreshAuthority.BranchId parentBranchDto.BranchId cancellationToken
                                    requireSequenceConnection ()

                                    if tryCompleteSignalRRegistration refreshAuthority (Some parentBranchDto.BranchId) then
                                        logToAnsiConsole
                                            Colors.Highlighted
                                            $"SignalR Hub connection state: {connectionState ()}. Listening for changes in parent branch {parentBranchDto.BranchName} ({parentBranchDto.BranchId}); connectionId: {connectionId ()}."

                                        return Ok(Registered(refreshAuthority.Generation, Some parentBranchDto))
                                    else
                                        return invalidated "current branch identity changed before the parent registration completed"
                                else
                                    return invalidated "current branch identity changed before the parent registration started"
                            | Error error when error.Error = BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist ->
                                requireSequenceConnection ()

                                if tryCompleteSignalRRegistration refreshAuthority None then
                                    return Ok(Registered(refreshAuthority.Generation, None))
                                else
                                    return invalidated "current branch identity changed while Watch looked up the parent branch"
                            | Error error ->
                                completeSignalRBranchSubscriptionRefreshWithoutTrust refreshAuthority.Generation
                                return Error error
            }

        /// Whether the hub connection can carry a registration now: connected, with an ID.
        let connectionActive () =
            connectionState () = HubConnectionState.Connected
            && not (String.IsNullOrEmpty(connectionId ()))

        /// Leaves registration to the Reconnected handler, which runs the whole sequence once the connection is back.
        /// The registration on a connection that is not active is gone, so the deferral begins a new generation.
        let deferToReconnect (reason: string) =
            let generation = invalidateSignalRRegistrationForConnectionLoss ()
            logToAnsiConsole Colors.Important $"SignalR connection is not active {reason}; Grace Watch registers branch groups again when it reconnects."
            Ok(DeferredUntilReconnect generation)

        /// Runs the sequence on an active connection. A new connection has none of the registrations the old one made,
        /// so the server refuses a parent registration that arrives on it first, and a sequence whose joins split across
        /// connections does not complete: when the connection was replaced, the whole sequence runs again on the new one. When the connection is not active, registration waits for the
        /// Reconnected handler instead of failing. A refusal on the same, active connection still fails.
        let rec registerOnActiveConnection restartsLeft =
            task {
                if not (connectionActive ()) then
                    return deferToReconnect $"(state {connectionState ()}) before branch registration"
                else
                    let startingConnectionId = connectionId ()

                    try
                        return! registerSequence startingConnectionId
                    with
                    | _ when not (connectionActive ()) ->
                        return deferToReconnect $"(state {connectionState ()}) after connection {startingConnectionId} failed during branch registration"
                    | _ when connectionId () <> startingConnectionId && restartsLeft > 0 ->
                        logToAnsiConsole
                            Colors.Important
                            $"SignalR connection changed from {startingConnectionId} to {connectionId ()} during branch registration; registering again on the new connection."

                        return! registerOnActiveConnection (restartsLeft - 1)
            }

        task {
            do! signalRBranchSubscriptionRefreshSemaphore.WaitAsync(cancellationToken)

            try
                try
                    return! registerOnActiveConnection maxSignalRRegistrationRestarts
                with ex ->
                    startedGeneration.Value
                    |> Option.iter completeSignalRBranchSubscriptionRefreshWithoutTrust

                    return raise ex
            finally
                signalRBranchSubscriptionRefreshSemaphore.Release() |> ignore
        }

    /// Exposes SignalR branch registration on a hub connection whose state and ID can change to Watch tests without opening one.
    let internal registerCurrentSignalRParentBranchOnConnectionForWatchTests
        connectionState
        connectionId
        getParentBranch
        registerRepository
        registerCurrentBranch
        registerParentBranch
        cancellationToken
        =
        registerCurrentSignalRParentBranchWithClients
            connectionState
            connectionId
            getParentBranch
            registerRepository
            registerCurrentBranch
            registerParentBranch
            cancellationToken

    /// Exposes SignalR branch registration ordering to Watch tests without opening a HubConnection.
    let internal registerCurrentSignalRParentBranchWithClientsForWatchTests getParentBranch registerCurrentBranch registerParentBranch cancellationToken =
        registerCurrentSignalRParentBranchWithClients
            (fun () -> HubConnectionState.Connected)
            (fun () -> "test-connection")
            getParentBranch
            (fun _ _ -> Task.CompletedTask)
            registerCurrentBranch
            registerParentBranch
            cancellationToken

    /// Ask the hub to authorize the parent returned by GetParentBranch.
    let private registerParentOnConnection (connection: HubConnection) (branchId: BranchId) (parentId: BranchId) (cancellationToken: CancellationToken) =
        connection.InvokeAsync("RegisterParentBranch", branchId, parentId, cancellationToken)

    /// Registers the current repository branch with its parent-branch SignalR group and refreshes local event trust.
    let private registerCurrentSignalRParentBranch (signalRConnection: HubConnection) cancellationToken =
        registerCurrentSignalRParentBranchWithClients
            (fun () -> signalRConnection.State)
            (fun () -> $"{signalRConnection.ConnectionId}")
            Branch.GetParentBranch
            (fun repositoryId cancellationToken -> signalRConnection.InvokeAsync("RegisterRepository", repositoryId, cancellationToken))
            (fun repositoryId branchId cancellationToken ->
                signalRConnection.InvokeAsync("RegisterCurrentBranchSource", repositoryId, branchId, watchProcessId.ToString("N"), cancellationToken))
            (registerParentOnConnection signalRConnection)
            cancellationToken

    /// Refresh only the parent on the existing connection. Keep same-Branch replay active even if the new parent is refused.
    let internal handleParentBranchUpdated
        (connectionId: unit -> string)
        (getParentBranch: GetBranchParameters -> Task<Result<GraceReturnValue<Grace.Types.Branch.BranchDto>, GraceError>>)
        (registerParentBranch: BranchId -> BranchId -> CancellationToken -> Task)
        (cancellationToken: CancellationToken)
        (repositoryId: RepositoryId)
        (branchId: BranchId)
        =
        task {
            let originalConnection = connectionId ()
            do! signalRBranchSubscriptionRefreshSemaphore.WaitAsync(cancellationToken)

            try
                let current = Current()

                match completedSignalRRegistrationWake () with
                | Some registration when
                    registration.BranchId = branchId
                    && current.RepositoryId = repositoryId
                    && not (String.IsNullOrEmpty originalConnection)
                    && connectionId () = originalConnection
                    && trySetSignalRBranchSubscription registration BranchId.Empty
                    ->
                    try
                        // Neither parent is trusted during the lookup or while the hub decides the grant.
                        match! getParentBranch (parentLookupParameters current) with
                        | Ok response when
                            connectionId () = originalConnection
                            && signalRReplayWakeStillCurrent registration
                            ->
                            let parentId = response.ReturnValue.BranchId
                            do! registerParentBranch branchId parentId cancellationToken

                            if connectionId () = originalConnection then
                                trySetSignalRBranchSubscription registration parentId |> ignore
                        | Error error when error.Error <> BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist ->
                            logToAnsiConsole Colors.Error $"Failed to refresh SignalR parent branch subscription: {error.ToString()}"
                        | _ -> ()
                    with ex ->
                        logToAnsiConsole Colors.Error $"Failed to refresh SignalR parent branch subscription: {ex.Message}"
                | _ -> ()
            finally
                signalRBranchSubscriptionRefreshSemaphore.Release() |> ignore
        }

    /// Admits one raw callback only after the shared classifier selects its complete side-effect boundary.
    let private admitRawLocalObservation fallbackKind fullPath seenAt =
        match classifyRawLocalObservation fallbackKind fullPath with
        | LocalStateArtifact -> recordLocalStatusRevisionCheckObservation ()
        | Library -> libraryObservedPaths[fullPath] <- ()
        | GraceInternal
        | Ignored -> ()
        | Eligible when isLocalObservationCandidateSchedulingActive () -> acceptLocalObservationCandidate fallbackKind fullPath seenAt
        | Eligible when useImmediateLocalObservationProcessingForWatchTests () -> processLocalObservationImmediately fallbackKind fullPath
        | Eligible -> ()

    /// Check Library ownership from the active snapshot without reading tracked delete evidence during an update.
    let private tryQueueLibraryObservation fullPath =
        match activeWatchIgnoreSnapshot with
        | Some snapshot when not (Array.isEmpty snapshot.Libraries) ->
            let input = repositoryPathClassifierInputForWatch snapshot

            if classifyRepositoryPath input RepositoryPathKind.RemovalReconciliationPath fullPath = Library then
                libraryObservedPaths[fullPath] <- ()
                true
            else
                false
        | _ -> false

    /// Library edits still need capture while Watch suspends version-controlled work.
    let private observeFilesystemPath kind fullPath =
        if
            not (tryQueueLibraryObservation fullPath)
            && canCaptureFilesystemObservation ()
            && updateNotInProgress ()
        then
            admitRawLocalObservation kind fullPath DateTime.UtcNow

    /// Route a created path to Library sync or ordinary Watch processing.
    let OnCreated (args: FileSystemEventArgs) = observeFilesystemPath CreatedOrChanged args.FullPath

    /// Route a changed path to Library sync or ordinary Watch processing.
    let OnChanged (args: FileSystemEventArgs) = observeFilesystemPath Changed args.FullPath

    /// Reads enqueue directory contents for upload data needed by the command workflow without changing remote state.
    let private enqueueDirectoryContentsForUpload directoryPath = tryEnqueueDirectoryContentsForUpload directoryPath

    /// Retries a scoped directory inspection before status application consumes its related delete or rename-old trigger.
    let private retryPendingDirectoryUploads () =
        for pendingDirectory in directoriesToProcess.Values.ToArray() do
            let pendingPair = KeyValuePair(pendingDirectory.FullPath, pendingDirectory)

            if not (pendingDirectoryWorkMatchesCurrentScope pendingDirectory) then
                (directoriesToProcess :> ICollection<KeyValuePair<string, PendingDirectoryWorkSnapshot>>).Remove(pendingPair)
                |> ignore

                requestGraceWatchExplicitResync $"Watch directory inspection scope changed before bounded retry for {pendingDirectory.FullPath}."
            else
                let _, directoryStatusEnumerationComplete, requiresSubtreeEnumeration, subtreeRoot = tryEnqueueDirectoryStatusAdds pendingDirectory.FullPath

                let fileUploadEnumerationComplete =
                    if directoryStatusEnumerationComplete then
                        if requiresSubtreeEnumeration then
                            enqueueDirectoryContentsForUpload subtreeRoot
                        else
                            true
                    else
                        false

                if directoryStatusEnumerationComplete && fileUploadEnumerationComplete then
                    (directoriesToProcess :> ICollection<KeyValuePair<string, PendingDirectoryWorkSnapshot>>).Remove(pendingPair)
                    |> ignore

    /// Route a deleted path even when the file no longer exists.
    let OnDeleted (args: FileSystemEventArgs) = observeFilesystemPath Deleted args.FullPath

    /// A rename can cross a Library root. Keep one capture decision and timestamp for the ordinary paths.
    let OnRenamed (args: RenamedEventArgs) =
        let oldLibrary = tryQueueLibraryObservation args.OldFullPath
        let newLibrary = tryQueueLibraryObservation args.FullPath

        if
            not (oldLibrary && newLibrary)
            && canCaptureFilesystemObservation ()
            && updateNotInProgress ()
        then
            let seenAt = DateTime.UtcNow

            if not oldLibrary then
                admitRawLocalObservation Deleted args.OldFullPath seenAt

            if not newLibrary then
                admitRawLocalObservation CreatedOrChanged args.FullPath seenAt

    /// A watcher error can drop local edits under Library roots as well as version-controlled paths.
    let OnError (args: ErrorEventArgs) =
        requestLibraryWake ()
        let correlationId = generateCorrelationId ()
        let message = args.GetException().Message

        requestGraceWatchExplicitResync $"FileSystemWatcher error {correlationId}: {message}"

        logToAnsiConsole
            Colors.Error
            $"I saw that the FileSystemWatcher threw an exception: {message}. grace watch is resynchronizing before incremental work resumes."

    /// Coordinates on grace update in progress created behavior for this CLI command path.
    let OnGraceUpdateInProgressCreated (args: FileSystemEventArgs) =
        if isUpdateMarkerPath args.FullPath then
            observeGraceUpdateMarkerInstance args.FullPath

        if args.FullPath = updateInProgressFileName () then
            if updateInProgress () then
                let hasCurrentCompletedSidecar =
                    match tryReadGraceUpdateMarkerCompletion () with
                    | Some(_, completedUtc) -> currentUpdateMarkerMatchesCompletedSidecar completedUtc
                    | None -> false

                if not hasCurrentCompletedSidecar then
                    clearCurrentGraceUpdateMarkerCompletedSidecar ()

                logToAnsiConsole Colors.Important $"Update is in progress from another Grace instance."
            else
                logToAnsiConsole Colors.Important $"{updateInProgressFileName ()} should already exist, but it doesn't."

    /// Reports whether a marker deletion callback still owns branch transition completion authority.
    let private deletedMarkerCanCompleteCurrentTransition markerFileName =
        let currentMarkerFileName = updateInProgressFileName ()

        String.Equals(markerFileName, currentMarkerFileName, watchPathComparison)
        || not (File.Exists(currentMarkerFileName))

    /// Coordinates on grace update in progress deleted behavior for this CLI command path.
    let OnGraceUpdateInProgressDeleted (args: FileSystemEventArgs) =
        if isUpdateMarkerPath args.FullPath then
            if not (File.Exists(args.FullPath)) then
                match tryReadGraceUpdateMarkerCompletionForMarker args.FullPath with
                | Some(GraceUpdateMarkerPurpose.BranchTransition, completedUtc) ->
                    match classifyDeletedMarkerCompletedSidecar args.FullPath completedUtc with
                    | ObservedCurrentMarker ->
                        if deletedMarkerCanCompleteCurrentTransition args.FullPath then
                            completeGraceUpdateTransitionAfterMarkerDeletion completedUtc
                            logToAnsiConsole Colors.Important $"Update has finished in another Grace instance."
                        else
                            recordGraceUpdateMarkerCompletedUtc completedUtc
                            let reason = $"stale branch-transition marker deletion for {args.FullPath} could not complete the current transition."

                            recordWatchBoundaryDiagnostic "marker-completion-confidence-loss" reason
                            requestGraceWatchMarkerCompletionConfidenceLossResync reason

                            logToAnsiConsole
                                Colors.Important
                                $"Ignored stale update marker deletion for {args.FullPath}; grace watch is resynchronizing before incremental work resumes."
                    | UnobservedMarker when
                        deletedMarkerIsCurrentMarker args.FullPath
                        && isRecentGraceUpdateMarkerCompletion completedUtc
                        && persistedConfigurationChangedSinceWatchCached ()
                        ->
                        requestGraceWatchMarkerCompletionConfidenceLossResync
                            "branch transition marker deletion had a fresh completion sidecar but no observed marker creation"

                        recordWatchBoundaryDiagnostic
                            "marker-completion-confidence-loss"
                            $"branch-transition marker deletion had a fresh completion sidecar but no observed marker creation for {args.FullPath}."

                        completeGraceUpdateTransitionAfterMarkerDeletion completedUtc

                        logToAnsiConsole
                            Colors.Important
                            $"Update marker ended with an unobserved fresh completed sidecar for {args.FullPath}; grace watch is resynchronizing before incremental work resumes."
                    | ObservedStaleMarker
                    | UnobservedMarker ->
                        let reason = $"branch-transition marker deletion did not provide current observed completion evidence for {args.FullPath}."

                        recordWatchBoundaryDiagnostic "marker-completion-confidence-loss" reason
                        requestGraceWatchMarkerCompletionConfidenceLossResync reason

                        logToAnsiConsole
                            Colors.Important
                            $"Update marker ended with incomplete completion evidence for {args.FullPath}; grace watch is resynchronizing before incremental work resumes."
                | Some(GraceUpdateMarkerPurpose.ReferenceMaterialization, completedUtc) ->
                    match classifyDeletedMarkerCompletedSidecar args.FullPath completedUtc with
                    | ObservedCurrentMarker when isRecentGraceUpdateMarkerCompletion completedUtc ->
                        recordGraceUpdateMarkerCompletedUtc completedUtc

                        if signalRRegistrationCompletedForCurrentBranch () then
                            requestCurrentBranchReplayAfterTransitionSubscriptionRefresh ()

                        logToAnsiConsole Colors.Important $"Reference materialization update has finished."
                    | _ ->
                        let reason = $"reference-materialization marker deletion did not provide current observed completion evidence for {args.FullPath}."

                        recordWatchBoundaryDiagnostic "marker-completion-confidence-loss" reason
                        requestGraceWatchMarkerCompletionConfidenceLossResync reason
                | None ->
                    forgetObservedGraceUpdateMarkerInstance args.FullPath
                    let reason = $"update marker deletion had missing or malformed completion evidence for {args.FullPath}."
                    recordWatchBoundaryDiagnostic "marker-completion-confidence-loss" reason
                    requestGraceWatchMarkerCompletionConfidenceLossResync reason

                    logToAnsiConsole
                        Colors.Important
                        $"Update marker ended without trustworthy completion evidence; grace watch is resynchronizing before incremental work resumes."
            else
                logToAnsiConsole Colors.Important $"{updateInProgressFileName ()} should have been deleted, but it hasn't yet."

    /// Instantiates the FileSystemWatcher used to observe repository changes under the requested path.
    let createFileSystemWatcher path =
        let fileSystemWatcher = new FileSystemWatcher(path)
        fileSystemWatcher.InternalBufferSize <- (64 * 1024) // Default is 4K, choosing maximum of 64K for safety.
        fileSystemWatcher.IncludeSubdirectories <- true

        fileSystemWatcher.NotifyFilter <-
            NotifyFilters.DirectoryName
            ||| NotifyFilters.FileName
            ||| NotifyFilters.LastWrite
            ||| NotifyFilters.Security

        fileSystemWatcher

    /// Formats print differences data for Spectre.Console output.
    let printDifferences (differences: List<FileSystemDifference>) =
        if differences.Count > 0 then
            logToAnsiConsole Colors.Verbose $"Differences detected since last save/checkpoint/commit:"

        for difference in differences.OrderBy(fun diff -> diff.RelativePath) do
            logToAnsiConsole
                Colors.Verbose
                $"{getDiscriminatedUnionCaseName difference.DifferenceType} for {getDiscriminatedUnionCaseName difference.FileSystemEntryType} {difference.RelativePath}"

    /// Update the Grace Object Cache file with the new DirectoryVersions.
    let updateObjectCacheFile (newDirectoryVersions: List<LocalDirectoryVersion>) = task { do! upsertObjectCache newDirectoryVersions }

    /// The calls one of Watch's automatic saves makes outside Watch's own state: building the new status, the server
    /// calls, and the local writes. Injected so tests can drive the background save path.
    type internal WatchSaveClients =
        {
            BuildUpdatedGraceStatus: GraceStatus -> List<FileSystemDifference> -> Task<GraceStatus * List<LocalDirectoryVersion>>
            Recovery: MissingDirectoryVersionRecoveryOperations
            ReadSavedTree: DirectoryVersionId -> Task<Result<DirectoryVersion array, GraceError>>
            CreateSaveReference: LocalDirectoryVersion -> string -> Task<GraceResult<string>>
            UpdateObjectCache: List<LocalDirectoryVersion> -> Task<unit>
            ApplyGraceStatusIncremental: GraceStatus -> List<LocalDirectoryVersion> -> List<FileSystemDifference> -> Task<unit>
        }

    /// The production calls for one of Watch's automatic saves.
    let private defaultWatchSaveClients correlationId =
        {
            BuildUpdatedGraceStatus = fun graceStatus differences -> getNewGraceStatusAndDirectoryVersions graceStatus differences
            Recovery = defaultMissingDirectoryVersionRecoveryOperations (fun () -> statusSideEffectStillAllowed "file-content upload") correlationId
            ReadSavedTree = fun rootDirectoryId -> getSavedDirectoryVersionsForRootDirectory rootDirectoryId correlationId
            CreateSaveReference = fun rootDirectoryVersion message -> createSaveReference rootDirectoryVersion message correlationId
            UpdateObjectCache = updateObjectCacheFile
            ApplyGraceStatusIncremental =
                fun graceStatus directoryVersions differences -> applyGraceStatusIncrementalAndRecordRevision graceStatus directoryVersions differences
        }

    /// The longest Save message Grace Server accepts, in UTF-16 characters.
    let private saveMessageMaximumLength = 4096

    /// Builds the Save message for the changed files, one per line. When they don't all fit, the message lists as many as
    /// it can and ends with how many more there are.
    let private saveMessageForFileDifferences (fileDifferences: List<FileSystemDifference>) =
        let lines =
            fileDifferences
            |> Seq.map (fun fileDifference ->
                match fileDifference.DifferenceType with
                | Change -> $"{fileDifference.RelativePath}"
                | Add -> $"Add {fileDifference.RelativePath}"
                | Delete -> $"Delete {fileDifference.RelativePath}")
            |> Seq.toArray

        let newLineLength = Environment.NewLine.Length

        let completeLength =
            (lines |> Array.sumBy (fun line -> line.Length))
            + newLineLength * (lines.Length - 1)

        if completeLength <= saveMessageMaximumLength then
            String.Join(Environment.NewLine, lines)
        else
            let moreFiles count = if count = 1 then "and 1 more file" else $"and {count} more files"

            let mutable listed = 0
            let mutable listedLength = 0

            // Each listed line leaves room for the ending that would follow it.
            while listed < lines.Length
                  && listedLength
                     + lines[listed].Length
                     + newLineLength
                     + (moreFiles (lines.Length - listed - 1)).Length
                     <= saveMessageMaximumLength do
                listedLength <- listedLength + lines[listed].Length + newLineLength

                listed <- listed + 1

            String.Join(Environment.NewLine, Array.append (Array.take listed lines) [| moreFiles (lines.Length - listed) |])

    /// Publish only after the complete set of DirectoryVersions has been built.
    let private saveBuiltStatus
        (statusChanges: List<FileSystemDifference>)
        (clients: WatchSaveClients)
        (resyncAttempt: int64 option, reportFailure)
        graceStatus
        (differences: List<FileSystemDifference>)
        correlationId
        (newGraceStatus: GraceStatus, newDirectoryVersions: List<LocalDirectoryVersion>)
        =
        task {
            // Resolving saved file references can rewrite both hashes. Compare the two scans before that happens.
            let contents =
                if isGraceWatchResyncPending () then
                    newDirectoryVersions
                    |> Seq.map (fun dv -> dv.RelativePath, dv.Sha256Hash, dv.Blake3Hash)
                    |> Set.ofSeq
                else
                    Set.empty

            let scope = currentWatchJournalScope graceStatus

            let pending =
                // A locked file can postpone this build. Consume the retained IDs only after a complete build.
                resyncAttempt
                |> Option.bind takePendingUpload
                |> Option.filter (fun prior -> prior.Scope = scope && prior.Contents = contents)
                |> Option.map (fun prior -> prior.Batch)
                |> ref

            /// A failed read has no upload to retain.
            let reportRecoverableFailure () =
                reportFailure (
                    pending.Value
                    |> Option.map (fun batch -> { Scope = scope; Contents = contents; Batch = batch })
                )

            // Log the changes.
            for dv in newDirectoryVersions do
                logToAnsiConsole
                    Colors.Verbose
                    $"new Sha256Hash: {dv.Sha256Hash.Substring(0, 8)}; DirectoryId: {dv.DirectoryVersionId.ToString().Substring(0, 9)}...; RelativePath: {dv.RelativePath}"

            let directoryUploadedFileVersions =
                let fileIdentities =
                    newDirectoryVersions
                    |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
                    |> Seq.map (fun fileVersion -> (fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash))
                    |> HashSet

                uploadedFileVersions.Values
                |> Seq.filter (fun fileVersion -> fileIdentities.Contains(uploadedFileVersionIdentity fileVersion))
                |> Seq.toArray

            let uploadedFileVersionIdentities = directoryUploadedFileVersions |> Seq.map uploadedFileVersionIdentity |> HashSet

            let newFileVersionsByPath = Dictionary<RelativePath, LocalFileVersion>()

            for directoryVersion in newDirectoryVersions do
                for fileVersion in directoryVersion.Files do
                    newFileVersionsByPath[fileVersion.RelativePath] <- fileVersion

            let unuploadedFileDifferences =
                differences
                    .Where(fun diff ->
                        diff.FileSystemEntryType = FileSystemEntryType.File
                        && (diff.DifferenceType = DifferenceType.Add
                            || diff.DifferenceType = DifferenceType.Change))
                    .Where(fun diff ->
                        let mutable fileVersion = Unchecked.defaultof<LocalFileVersion>

                        if newFileVersionsByPath.TryGetValue(diff.RelativePath, &fileVersion) then
                            not
                            <| uploadedFileVersionIdentities.Contains((fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash))
                        else
                            true)
                    .ToList()

            if unuploadedFileDifferences.Count > 0 then
                if statusSideEffectStillAllowed "missing-upload retry queueing" then
                    for fileDifference in unuploadedFileDifferences do
                        let fullPath = Path.Combine(Current().RootDirectory, string fileDifference.RelativePath)

                        enqueueFileUpload fullPath |> ignore

                    logToAnsiConsole
                        Colors.Important
                        $"Grace Status update found {unuploadedFileDifferences.Count} file add/change differences without uploaded file content; file uploads will run before retrying the status update."

                return None
            else
                let fileDifferences = differences.Where(fun diff -> diff.FileSystemEntryType = FileSystemEntryType.File).ToList()

                let message = saveMessageForFileDifferences fileDifferences

                // The echo intent for the root this save's Reference names. Recovery can rebuild the root, so each
                // attempt records its own root and fails the previous attempt's intent.
                let localReferenceIntent = ref None

                let failLocalReferenceIntent () =
                    localReferenceIntent.Value
                    |> Option.iter localCurrentBranchReferenceEchoLedger.Fail

                    localReferenceIntent.Value <- None

                let createReferenceForRoot (rootDirectoryVersion: LocalDirectoryVersion) =
                    failLocalReferenceIntent ()
                    localReferenceIntent.Value <- Some(beginLocalCurrentBranchReferenceIntent rootDirectoryVersion correlationId)
                    clients.CreateSaveReference rootDirectoryVersion message

                // The DirectoryVersions written to the object cache after the upload, so only a Reference-step
                // recovery that rebuilt them writes the cache again.
                let cachedDirectoryVersions = ref None

                let updateObjectCacheAfterUpload (outcome: DirectoryVersionUploadOutcome) =
                    task {
                        if not (statusSideEffectStillAllowed "object-cache update") then
                            return false
                        else
                            do! clients.UpdateObjectCache outcome.NewDirectoryVersions
                            cachedDirectoryVersions.Value <- Some outcome.NewDirectoryVersions
                            return true
                    }

                let scope = watchObservationScopeForStatus graceStatus

                let ordinaryPending =
                    lock graceWatchResyncTransitionLock (fun () ->
                        let prior = pendingWatchUpload
                        pendingWatchUpload <- None

                        match prior with
                        | Some(previous, batch) when previous = scope -> ref (Some batch)
                        | _ -> ref None)

                let retry =
                    match resyncAttempt with
                    | Some _ -> ResyncUpload pending
                    | None -> OrdinaryUpload ordinaryPending

                // If there are changes either to files or just to directories, create a save reference.
                let! saveResult =
                    task {
                        try
                            return!
                                saveWatchChangesWithRecovery
                                    retry
                                    clients.Recovery
                                    clients.ReadSavedTree
                                    statusSideEffectStillAllowed
                                    updateObjectCacheAfterUpload
                                    (if differences.Count > 0 then Some createReferenceForRoot else None)
                                    graceStatus
                                    newGraceStatus
                                    newDirectoryVersions
                                    directoryUploadedFileVersions
                                    correlationId
                        with ex ->
                            failLocalReferenceIntent ()
                            return raise ex
                    }

                match saveResult with
                | Error error ->
                    // Once Reference creation starts, an error can mean that only the reply was lost.
                    // A new scan would generate a different ReferenceId.
                    let beforeReference = localReferenceIntent.Value.IsNone

                    lock graceWatchResyncTransitionLock (fun () ->
                        // A file notification invalidates writes for this pass even if the bytes did not change.
                        // The next pass checks scope, prepared content and write permission again.
                        if resyncAttempt.IsNone && not (isGraceWatchResyncPending ()) then
                            pendingWatchUpload <- ordinaryPending.Value |> Option.map (fun batch -> scope, batch))

                    failLocalReferenceIntent ()
                    logToAnsiConsole Colors.Error error.Error

                    if beforeReference then
                        match error.Properties.TryGetValue "StatusCode", error.Properties.TryGetValue "TransportFailure" with
                        | (true, (:? string as code)), _ when
                            Set.contains
                                code
                                (set
                                    [
                                        "RequestTimeout"
                                        "TooManyRequests"
                                        "BadGateway"
                                        "ServiceUnavailable"
                                        "GatewayTimeout"
                                    ])
                            ->
                            reportRecoverableFailure ()
                        | (false, _), (true, value) when Object.Equals(value, "true") -> reportRecoverableFailure ()
                        | _ -> ()

                    return None
                | Ok None -> return None
                | Ok(Some(_, None)) ->
                    // There were no changes to process, so just return the existing GraceStatus.
                    return Some graceStatus
                | Ok(Some(finalOutcome, Some returnValue)) ->
                    let completedLocalReferenceId =
                        match parseCreatedReferenceId correlationId returnValue with
                        | Ok referenceId -> Some referenceId
                        | Error _ -> None

                    let newGraceStatusWithUpdatedTime = { finalOutcome.GraceStatus with LastSuccessfulDirectoryVersionUpload = getCurrentInstant () }

                    if statusSideEffectStillAllowed "local status application" then
                        try
                            // A Reference-step recovery rebuilt DirectoryVersions after the object cache was updated.
                            match cachedDirectoryVersions.Value with
                            | Some cached when Object.ReferenceEquals(cached, finalOutcome.NewDirectoryVersions) -> ()
                            | _ -> do! clients.UpdateObjectCache finalOutcome.NewDirectoryVersions

                            // Apply incremental changes to the Grace Status DB.
                            do! clients.ApplyGraceStatusIncremental newGraceStatusWithUpdatedTime finalOutcome.NewDirectoryVersions statusChanges

                            match localReferenceIntent.Value, completedLocalReferenceId with
                            | Some intent, Some referenceId -> localCurrentBranchReferenceEchoLedger.Complete(intent, referenceId)
                            | Some intent, None -> localCurrentBranchReferenceEchoLedger.Fail(intent)
                            | _ -> ()

                            for fileVersion in directoryUploadedFileVersions do
                                let mutable removedFileVersion = Unchecked.defaultof<FileVersion>

                                uploadedFileVersions.TryRemove(uploadedFileVersionIdentity fileVersion, &removedFileVersion)
                                |> ignore

                            graceStatusHasChanged <- currentGraceStatusRefreshGeneration () <> 0L // We *just* changed it ourselves, but a newer observed refresh must still be processed.
                            return Some newGraceStatusWithUpdatedTime
                        with ex ->
                            failLocalReferenceIntent ()
                            return raise ex
                    else
                        failLocalReferenceIntent ()
                        return None
        }

    /// A listed Add may still be locked. Queue its normal upload retry and discard the incomplete build.
    let internal updateGraceStatusFromDifferencesWith
        (clients: WatchSaveClients)
        (resyncAttempt: int64 option, reportFailure)
        graceStatus
        (differences: List<FileSystemDifference>)
        correlationId
        =
        task {
            printDifferences differences

            let statusChanges = changesForStatus (currentLibraries ()) graceStatus differences

            let! built =
                task {
                    try
                        let! result = clients.BuildUpdatedGraceStatus graceStatus statusChanges
                        return Some result
                    with :? WorkingFileReadException as ex ->
                        if statusSideEffectStillAllowed "working-file retry queueing" then
                            enqueueFileUpload ex.FilePath |> ignore
                            logToAnsiConsole Colors.Important ex.Message

                        return None
                }

            match built with
            | None -> return None
            | Some result -> return! saveBuiltStatus statusChanges clients (resyncAttempt, reportFailure) graceStatus differences correlationId result
        }

    /// Applies already-derived filesystem differences to Grace Status, object cache, and save history.
    let updateGraceStatusFromDifferences graceStatus (differences: List<FileSystemDifference>) correlationId =
        updateGraceStatusFromDifferencesWith (defaultWatchSaveClients correlationId) (None, ignore) graceStatus differences correlationId

    /// Runs one automatic save through Watch's background status update with injected clients, while Watch's confidence
    /// in the update follows `trustPredicate`.
    let internal updateGraceStatusFromDifferencesWithClientsForWatchTests trustPredicate clients graceStatus differences correlationId =
        runWithStatusSideEffectTrustPredicate trustPredicate (fun () ->
            updateGraceStatusFromDifferencesWith clients (None, ignore) graceStatus differences correlationId)

    /// Updates the Grace Status file's Index with updates detected from the file system.
    let updateGraceStatus graceStatus correlationId =
        task {
            let runtimeMode = currentGraceWatchRuntimeMode ()

            if not (isGraceWatchScanLegal runtimeMode) then
                logToAnsiConsole Colors.Verbose $"Grace Watch skipped working-tree scan while runtime mode is {runtimeMode}."
                return Some graceStatus
            else
                // Get the list of differences between what's in the working directory, and what Grace Index knows about.
                let! differences = scanForDifferencesWithWatchIgnoreSnapshot graceStatus
                return! updateGraceStatusFromDifferences graceStatus differences correlationId
        }

    /// Reads cached file version for upload skip from ParseResult, local configuration, or Grace ids.
    let private getCachedFileVersionForUploadSkip (fullPath: FilePath) =
        task {
            let fileInfo = FileInfo(fullPath)

            match! createLocalFileVersion fileInfo with
            | Some localFileVersion ->
                let relativeDirectoryPath = getLocalRelativeDirectory fullPath (Current().RootDirectory)

                let objectFilePath =
                    Path.Combine(
                        Current().ObjectDirectory,
                        relativeDirectoryPath,
                        getLocalObjectCacheFileName localFileVersion.RelativePath localFileVersion.Sha256Hash localFileVersion.Blake3Hash
                    )

                if File.Exists(objectFilePath) then
                    return Some localFileVersion.ToFileVersion
                else
                    return None
            | _ -> return None
        }

    /// Reads upload file version to storage data needed by the command workflow without changing remote state.
    let internal uploadFileVersionToStorage
        (uploadFileVersions: GetUploadMetadataForFilesParameters -> Task<GraceResult<FileVersion array>>)
        (getUploadMetadataForFilesParameters: GetUploadMetadataForFilesParameters)
        (fileVersion: FileVersion)
        =
        task {
            getUploadMetadataForFilesParameters.FileVersions <- [| fileVersion |]

            match! uploadFileVersions getUploadMetadataForFilesParameters with
            | Ok returnValue ->
                for uploadedFileVersion in returnValue.ReturnValue do
                    uploadedFileVersions[uploadedFileVersionIdentity uploadedFileVersion] <- uploadedFileVersion

                logToAnsiConsole Colors.Verbose $"File {fileVersion.GetObjectFileName} has been uploaded to storage."
            | Error error -> raise (InvalidOperationException($"Failed to upload {fileVersion.GetObjectFileName} to storage: {error.Error}"))
        }

    /// Reads copy file to object directory and upload to storage with clients data needed by the command workflow without changing remote state.
    let internal copyFileToObjectDirectoryAndUploadToStorageWithClients
        (copyFileToObjectCache: FilePath -> Task<FileVersion option>)
        (getCachedFileVersion: FilePath -> Task<FileVersion option>)
        (uploadFileVersions: GetUploadMetadataForFilesParameters -> Task<GraceResult<FileVersion array>>)
        (getUploadMetadataForFilesParameters: GetUploadMetadataForFilesParameters)
        fullPath
        =
        task {
            //logToConsole $"*In fileChanged for {fullPath}."
            let! copiedOrCachedFileVersion =
                task {
                    // File.Copy and its retry policy can block before the first await. Keep them off the Watch loop.
                    let copy = Task.Run<FileVersion option>(Func<Task<FileVersion option>>(fun () -> copyFileToObjectCache fullPath))

                    match! copy with
                    | Some fileVersion -> return Some fileVersion
                    | None -> return! getCachedFileVersion fullPath
                }

            match copiedOrCachedFileVersion with
            | Some fileVersion ->
                try
                    do! uploadFileVersionToStorage uploadFileVersions getUploadMetadataForFilesParameters fileVersion
                with ex ->
                    return raise (StableFileUploadFailureException($"Failed to upload proven file bytes for {fullPath} to storage.", ex))
            | None -> raise (InvalidOperationException($"Failed to copy {fullPath} to the object cache before upload."))
        }

    /// Copies a file from the working directory to the object directory, with its SHA-256 hash, and then uploads it to
    /// storage, asking `stillAllowed` in the CLI before each SDK call that uploads a file or writes a blob or manifest
    /// step. An SDK call may await authentication, a signed URL or a blob existence check before it writes, and does
    /// not ask again.
    let copyFileToObjectDirectoryAndUploadToStorageWhile
        (stillAllowed: unit -> bool)
        (getUploadMetadataForFilesParameters: GetUploadMetadataForFilesParameters)
        fullPath
        =
        copyFileToObjectDirectoryAndUploadToStorageWithClients
            copyToObjectDirectory
            getCachedFileVersionForUploadSkip
            (uploadFilesToObjectStorageWhile stillAllowed)
            getUploadMetadataForFilesParameters
            fullPath


    /// Decompresses the GraceStatus information from the memory stream.
    let retrieveGraceStatusFromMemoryStream () =
        task {
            logToAnsiConsole Colors.Verbose $"Retrieving Grace Status from compressed memory stream."
            graceStatusMemoryStream.Position <- 0
            use gzStream = new GZipStream(graceStatusMemoryStream, CompressionMode.Decompress)

            let! retrievedGraceStatus = JsonSerializer.DeserializeAsync<GraceStatus>(gzStream, Constants.JsonSerializerOptions)
            graceStatus <- retrievedGraceStatus
            logToAnsiConsole Colors.Verbose $"Retrieved Grace Status from compressed memory stream."

            do! gzStream.DisposeAsync() // Dispose the GZipStream first, before disposing the MemoryStream.
            do! graceStatusMemoryStream.DisposeAsync()
            graceStatusMemoryStream <- null
        }

    /// Compresses the GraceStatus information into a gzipped memory stream.
    let storeGraceStatusInMemoryStream () =
        task {
            logToAnsiConsole Colors.Verbose $"Storing Grace Status in compressed memory stream."
            graceStatusMemoryStream <- new MemoryStream()

            use gzStream = new GZipStream(graceStatusMemoryStream, CompressionLevel.SmallestSize, leaveOpen = true)

            do! serializeAsync gzStream graceStatus
            do! gzStream.FlushAsync()
            do! graceStatusMemoryStream.FlushAsync()
            logToAnsiConsole Colors.Verbose $"Stored Grace Status in compressed memory stream."
            do! gzStream.DisposeAsync()
            graceStatus <- GraceStatus.Default
        }

    /// Publishes a trusted Watch IPC snapshot only when incremental mode is currently safe for other processes.
    let private tryPublishGraceWatchInterprocessFileForCurrentConfidence trustedStatus directoryIds updateGraceWatchInterprocessFileClient context =
        task {
            let runtimeMode = currentGraceWatchRuntimeMode ()

            let publicationVerified =
                if
                    runtimeMode = GraceWatchRuntimeMode.HealthyIncremental
                    && not (isGraceWatchResyncPending ())
                then
                    tryPublishWatchIpcWithFreshPendingWorkProbe trustedStatus directoryIds (fun () ->
                        updateGraceWatchInterprocessFileClient trustedStatus (Some directoryIds))
                else
                    let emptyDirectoryIds = HashSet<DirectoryVersionId>()
                    let nonIncrementalStatus = nonIncrementalPendingWorkPublicationStatus

                    let verified =
                        tryPublishWatchIpcWithFreshPendingWorkProbe nonIncrementalStatus emptyDirectoryIds (fun () ->
                            updateGraceWatchInterprocessFileClient nonIncrementalStatus (Some emptyDirectoryIds))

                    logToAnsiConsole
                        Colors.Important
                        $"Grace Watch published non-incremental IPC for {context} while runtime mode is {runtimeMode} and resync pending is {isGraceWatchResyncPending ()}."

                    verified

            return publicationVerified
        }

    /// Publishes a trusted Watch IPC snapshot only when incremental mode is currently safe for other processes.
    let private publishGraceWatchInterprocessFileForCurrentConfidence trustedStatus directoryIds updateGraceWatchInterprocessFileClient context =
        task {
            let! _ = tryPublishGraceWatchInterprocessFileForCurrentConfidence trustedStatus directoryIds updateGraceWatchInterprocessFileClient context

            ()
        }

    /// Publishes Watch IPC for tests that verify confidence-lost states cannot advertise incremental safety.
    let internal publishGraceWatchInterprocessFileForCurrentConfidenceForWatchTests trustedStatus directoryIds updateGraceWatchInterprocessFileClient =
        publishGraceWatchInterprocessFileForCurrentConfidence trustedStatus directoryIds updateGraceWatchInterprocessFileClient "test refresh"

    /// Publishes a reloaded Grace Status snapshot after clearing the refresh flag consumed by this timer tick.
    let private publishGraceStatusRefreshSnapshot observedRefreshGeneration updatedGraceStatus updateGraceWatchInterprocessFileClient =
        task {
            graceStatus <- updatedGraceStatus
            updateGraceStatusDirectoryIds graceStatus

            graceStatusHasChanged <- currentGraceStatusRefreshGeneration () <> observedRefreshGeneration

            let! publicationVerified =
                tryPublishGraceWatchInterprocessFileForCurrentConfidence
                    graceStatus
                    graceStatusDirectoryIds
                    updateGraceWatchInterprocessFileClient
                    "Grace Status refresh"

            if publicationVerified then
                tryClearGraceStatusRefreshGeneration observedRefreshGeneration |> ignore
            else
                graceStatusHasChanged <- true
        }

    /// Publishes a Grace Status refresh snapshot for tests that verify clean IPC after refresh consumption.
    let internal publishGraceStatusRefreshSnapshotForWatchTests updatedGraceStatus updateGraceWatchInterprocessFileClient =
        publishGraceStatusRefreshSnapshot (currentGraceStatusRefreshGeneration ()) updatedGraceStatus updateGraceWatchInterprocessFileClient

    /// Publishes the startup catch-up boundary as dirty so commands cannot trust pre-scan incremental status.
    let private publishStartupCatchUpPendingStatus trustedStatus directoryIds updateGraceWatchInterprocessFileClient =
        task {
            setGraceWatchPendingWorkStatusFlag true
            let publicationStartedAt = getCurrentInstant ()

            let observationScopeForPublication =
                if hasWatchObservationRootIdentity trustedStatus then
                    Some(watchObservationScopeForStatus trustedStatus)
                else
                    None

            do! updateGraceWatchInterprocessFileClient trustedStatus (Some directoryIds)

            cachePendingWatchWorkPublicationIfVerified trustedStatus directoryIds observationScopeForPublication true publicationStartedAt
            |> ignore
        }

    /// Publishes startup catch-up IPC for tests that verify startup scans do not expose trusted clean state early.
    let internal publishStartupCatchUpPendingStatusForWatchTests trustedStatus directoryIds updateGraceWatchInterprocessFileClient =
        publishStartupCatchUpPendingStatus trustedStatus directoryIds updateGraceWatchInterprocessFileClient

    /// Keeps the batch status snapshot bounded to the same resync confidence that admitted its file uploads.
    let private pendingFileBatchStatusApplicationStillTrusted resyncAttempt =
        match resyncAttempt with
        | Some attempt -> isGraceWatchResyncAttemptActive attempt
        | None -> not (isGraceWatchResyncPending ())

    /// Uploads pending file content while preserving the confidence boundary for the current Watch mode.
    let private uploadPendingWatchFilesForStatusRetry
        readGraceStatusMetaClient
        copyFileToObjectDirectoryAndUploadToStorageClient
        applyGraceStatusIncrementalClient
        correlationId
        recordProcessedPaths
        resyncAttempt
        =
        task {
            let! graceStatusFromDisk = readGraceStatusMetaClient ()
            graceStatus <- graceStatusFromDisk

            let mutable lastFileUploadInstant = graceStatus.LastSuccessfulFileUpload
            let mutable processedAnyFile = false

            retryPendingDirectoryUploads ()

            // FileVersions is mutable. Each pending upload owns its request until the SDK returns.
            let createRequest () =
                GetUploadMetadataForFilesParameters(
                    BranchId = string (Current().BranchId),
                    OwnerId = $"{Current().OwnerId}",
                    OrganizationId = $"{Current().OrganizationId}",
                    RepositoryId = $"{Current().RepositoryId}",
                    CorrelationId = correlationId
                )

            let active = ResizeArray<string * Task<unit> * (Task<unit> -> unit)>()
            let deferred = HashSet<int64>()
            let slots = 8
            let resyncFailures = ResizeArray<PendingFileWorkSnapshot * DateTime * string>()

            /// Exhaustion can replace the resync attempt. Finish its other uploads before applying that transition.
            let deferStabilization (pendingFile: PendingFileWorkSnapshot) now reason =
                deferred.Add(pendingFile.Generation) |> ignore

                match resyncAttempt with
                | Some _ -> resyncFailures.Add((pendingFile, now, reason))
                | None -> retryPendingFileStabilization pendingFile now reason

            /// Start eligible work and serialize completion handling in the timer loop.
            let startUpload (pendingFile: PendingFileWorkSnapshot) =
                let pendingPair = KeyValuePair(pendingFile.FullPath, pendingFile)
                let now = stableFileIdentityNowForWatch ()

                let mayStabilizePendingFile =
                    match resyncAttempt with
                    | Some attempt -> isGraceWatchResyncAttemptActive attempt
                    | None ->
                        not (isGraceWatchResyncPending ())
                        && currentGraceWatchRuntimeMode () <> GraceWatchRuntimeMode.Suspended

                if
                    mayStabilizePendingFile
                    && (filesToProcess :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Contains(pendingPair)
                then
                    if pendingFile.RetryNotBeforeUtc > now then
                        ()
                    elif not (pendingFileWorkMatchesCurrentScope pendingFile) then
                        discardStaleFileRecoveryStateForScopeChangedPath pendingFile

                        requestGraceWatchExplicitResyncRetainingPendingFiles
                            $"Watch file identity scope changed before stabilization for {pendingFile.FullPath}."
                    elif updateInProgress () then
                        // A pre-marker local candidate remains pending until the marker ends; do not inspect bytes during Grace-owned change.
                        ()
                    elif Directory.Exists(pendingFile.FullPath) then
                        (filesToProcess :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Remove(pendingPair)
                        |> ignore

                        enqueueStatusUpdateTrigger pendingFile.FullPath |> ignore
                    elif
                        Path.IsPathRooted(pendingFile.FullPath)
                        && not (File.Exists(pendingFile.FullPath))
                    then
                        deferStabilization pendingFile now "the final path was absent"
                    else
                        // A newer generation can replace this file during the copy or between SDK writes.
                        let pendingUploadStillAllowed () =
                            pendingFileWorkMatchesCurrentScope pendingFile
                            && (filesToProcess :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Contains(pendingPair)
                            && (match resyncAttempt with
                                | Some attempt -> isGraceWatchResyncAttemptActive attempt
                                | None ->
                                    not (isGraceWatchResyncPending ())
                                    && currentGraceWatchRuntimeMode () <> GraceWatchRuntimeMode.Suspended)

                        /// Records only a completion that still belongs to the queued generation.
                        let completeUpload () =
                            let scopeStillCurrent = pendingFileWorkMatchesCurrentScope pendingFile
                            let currentMode = currentGraceWatchRuntimeMode ()

                            let uploadResultStillTrusted =
                                scopeStillCurrent
                                && (match resyncAttempt with
                                    | Some attempt -> isGraceWatchResyncAttemptActive attempt
                                    | None ->
                                        recordProcessedPaths
                                        && not (isGraceWatchResyncPending ())
                                        && (isGraceWatchObservationApplicationLegal currentMode
                                            || currentMode = GraceWatchRuntimeMode.StartingUp
                                            || currentMode = GraceWatchRuntimeMode.Stopping))

                            if not scopeStillCurrent then
                                discardStaleFileRecoveryStateForScopeChangedPath pendingFile

                                requestGraceWatchExplicitResync $"Watch file identity scope changed during stabilization for {pendingFile.FullPath}."
                            elif
                                uploadResultStillTrusted
                                && (filesToProcess :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Contains(pendingPair)
                            then
                                retainFileRecoveryEvidence pendingFile

                                (filesToProcess :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Remove(pendingPair)
                                |> ignore

                                if recordProcessedPaths then
                                    match repositoryRelativePath pendingFile.FullPath with
                                    | Some relativePath ->
                                        addProcessedFileRelativePathPendingStatus
                                            { RelativePath = RelativePath relativePath; Generation = pendingFile.Generation }
                                    | None -> ()

                                processedAnyFile <- true
                                lastFileUploadInstant <- getCurrentInstant ()
                            else
                                logToAnsiConsole
                                    Colors.Important
                                    $"Grace Watch discarded upload completion for {pendingFile.FullPath} because runtime mode is {currentMode} and resync pending is {isGraceWatchResyncPending ()}."

                        /// Observe both synchronous and asynchronous failures with the same retry rules.
                        let finish (upload: Task<unit>) =
                            try
                                upload.GetAwaiter().GetResult()
                                completeUpload ()
                            with
                            | :? OperationCanceledException -> deferred.Add(pendingFile.Generation) |> ignore
                            | :? StableFileUploadFailureException as ex ->
                                deferred.Add(pendingFile.Generation) |> ignore
                                retryPendingFileUpload pendingFile now ex.Message
                            | ex -> deferStabilization pendingFile now ex.Message

                        logToAnsiConsole Colors.Verbose $"Stabilizing {pendingFile.FullPath}. filesToProcess.Count: {filesToProcess.Count}."

                        let upload =
                            try
                                copyFileToObjectDirectoryAndUploadToStorageClient pendingUploadStillAllowed (createRequest ()) (FilePath pendingFile.FullPath)
                            with ex ->
                                Task.FromException<unit>(ex)

                        if upload.IsCompleted then
                            finish upload
                        else
                            active.Add((pendingFile.FullPath, upload, finish))

            /// Leave retries for the next pass so overlapping timeouts cannot keep this pass alive.
            /// Each new observation gets a new generation, even if it replaces a failed file.
            let nextBatch () =
                let now = stableFileIdentityNowForWatch ()

                filesToProcess.ToArray()
                |> Seq.filter (fun entry ->
                    entry.Value.RetryNotBeforeUtc <= now
                    && not (deferred.Contains(entry.Value.Generation))
                    && not (active.Exists(fun (path, _, _) -> path = entry.Key)))
                |> Seq.sortWith (fun left right -> StringComparer.Ordinal.Compare(left.Key, right.Key))
                |> Seq.truncate 50
                |> Seq.toArray

            let mutable pending = nextBatch ()
            let mutable next = 0
            let interval = Stopwatch.StartNew()

            try
                while next < pending.Length || active.Count > 0 do
                    if next < pending.Length && active.Count < slots then
                        startUpload pending[next].Value
                        next <- next + 1
                    else
                        // If a write spans the next tick, admit another 50 without waiting for that write.
                        let canExtend =
                            next = pending.Length
                            && active.Count < slots
                            && pendingFileBatchStatusApplicationStillTrusted resyncAttempt

                        let remaining = 1000L - interval.ElapsedMilliseconds

                        if canExtend && remaining <= 0L then
                            interval.Restart()

                            // A resync can drain retained files, but only incremental Watch admits new filesystem observations.
                            if resyncAttempt.IsNone then
                                processDueLocalObservationCandidates DateTime.UtcNow

                                match takeLocalObservationConfidenceLoss () with
                                | Some reason ->
                                    recordWatchBoundaryDiagnostic "local-observation-confidence-loss" reason
                                    requestGraceWatchExplicitResync reason
                                | None -> ()

                            if pendingFileBatchStatusApplicationStillTrusted resyncAttempt then
                                pending <- nextBatch ()
                                next <- 0
                        else
                            let waits = ResizeArray<Task>()

                            for _, upload, _ in active do
                                waits.Add(upload)

                            if canExtend then
                                waits.Add(Task.Delay(int remaining))

                            let! _ = Task.WhenAny(waits)

                            for index in active.Count - 1 .. -1 .. 0 do
                                let _, upload, finish = active[index]

                                if upload.IsCompleted then
                                    active.RemoveAt(index)
                                    finish upload

            with ex ->
                // Keep the working tree capture until every started operation has returned.
                for _, upload, _ in active do
                    try
                        do! upload
                    with _ ->
                        ()

                raise ex

            // Remaining queued files keep the caller from applying the resync scan.
            if pendingFileBatchStatusApplicationStillTrusted resyncAttempt then
                for pendingFile, now, reason in resyncFailures do
                    let pair = KeyValuePair(pendingFile.FullPath, pendingFile)

                    if (filesToProcess :> ICollection<KeyValuePair<string, PendingFileWorkSnapshot>>).Contains(pair) then
                        retryPendingFileStabilization pendingFile now reason

            if
                recordProcessedPaths
                && processedAnyFile
                && pendingFileBatchStatusApplicationStillTrusted resyncAttempt
            then
                graceStatus <- { graceStatus with LastSuccessfulFileUpload = lastFileUploadInstant }
                do! applyGraceStatusIncrementalClient graceStatus Seq.empty Seq.empty

            return processedAnyFile
        }

    /// Invokes status application only while the caller's confidence boundary still holds.
    let private updateGraceStatusFromDifferencesWhenTrusted trustPredicate updateGraceStatusFromDifferencesClient graceStatus differences correlationId =
        task {
            if trustPredicate () then
                return!
                    runWithStatusSideEffectTrustPredicate trustPredicate (fun () ->
                        updateGraceStatusFromDifferencesClient graceStatus differences correlationId)
            else
                logToAnsiConsole Colors.Important "Grace Watch skipped status application because confidence was lost before status side effects started."
                return None
        }

    /// Prunes applied Watch journal rows immediately after a trusted applied-boundary advance.
    let private pruneWatchJournalAfterTrustedBoundaryAdvance (appendedWatchJournalSequences: int64 array) =
        task {
            if appendedWatchJournalSequences.Length > 0 then
                try
                    do! pruneWatchJournalRetentionForWatch ()
                with ex ->
                    logToAnsiConsole
                        Colors.Verbose
                        $"Grace Watch could not prune applied journal rows after a trusted boundary advance; retention will retry after later status work: {ex.Message}."
        }

    /// Requests resync before fallible journal repair so non-incremental IPC is published even when repair fails.
    let private repairWatchJournalAfterStatusTrustLoss advancedThrough requiredAppliedThrough resyncReason repairFailureContext =
        task {
            requestGraceWatchExplicitResync resyncReason

            try
                do! recoverWatchJournalBoundaryGapForWatch advancedThrough requiredAppliedThrough
            with ex ->
                logToAnsiConsole Colors.Error $"{repairFailureContext}; resync was already requested before repair failed: {ex.Message}."
        }

    /// Clears appended journal rows after status returns no durable result so the pending retry can reappend them.
    let private clearWatchJournalAfterNoDurableStatus appendedWatchJournalSequences =
        task {
            if Array.isEmpty appendedWatchJournalSequences then
                return false
            else
                let requiredAppliedThrough = appendedWatchJournalSequences |> Array.max

                try
                    do! recoverWatchJournalBoundaryGapForWatch 0L requiredAppliedThrough
                    return false
                with ex ->
                    requestGraceWatchExplicitResync $"Watch status application returned no durable status and journal repair failed: {ex.Message}"

                    logToAnsiConsole
                        Colors.Error
                        $"Grace Watch appended normalized observations and status application returned no durable status, but journal repair failed; resync is required before incremental work can resume: {ex.Message}."

                    return true
        }

    /// Combines durable journal sequences without reordering the first observation for each sequence.
    let private combineWatchJournalSequences (first: int64 array) (second: int64 array) =
        seq {
            yield! first
            yield! second
        }
        |> Seq.filter (fun sequence -> sequence > 0L)
        |> Seq.distinct
        |> Seq.toArray

    /// Converges appended journal rows after status side effects commit so recovery never resumes from stale pending rows.
    let private convergeWatchJournalAfterStatusApplication (appendedWatchJournalSequences: int64 array) =
        task {
            if appendedWatchJournalSequences.Length = 0 then
                return true
            else
                let requiredAppliedThrough = appendedWatchJournalSequences |> Array.max

                try
                    let! advancedThrough = advanceWatchJournalAppliedThroughSequencesForWatch appendedWatchJournalSequences

                    if advancedThrough < requiredAppliedThrough then
                        do!
                            repairWatchJournalAfterStatusTrustLoss
                                advancedThrough
                                requiredAppliedThrough
                                $"Watch journal applied boundary advanced only through {advancedThrough} after status application required {requiredAppliedThrough}."
                                "Grace Watch applied status but could not repair the durable journal boundary through the appended observations"

                        logToAnsiConsole
                            Colors.Error
                            $"Grace Watch applied status but could not advance the durable journal boundary through the appended observations; resync is required before status work is drained."

                        return false
                    else
                        do! pruneWatchJournalAfterTrustedBoundaryAdvance appendedWatchJournalSequences
                        return true
                with ex ->
                    do!
                        repairWatchJournalAfterStatusTrustLoss
                            0L
                            requiredAppliedThrough
                            $"Watch journal applied boundary advancement failed after status application: {ex.Message}"
                            "Grace Watch applied status but could not repair the durable journal boundary after advancement failed"

                    logToAnsiConsole
                        Colors.Error
                        $"Grace Watch applied status but could not advance the durable journal boundary; resync was requested before journal repair so incremental shortcuts cannot replay already-applied work: {ex.Message}."

                    return false
        }

    /// Processes any changed files since the last timer tick. `copyFileToObjectDirectoryAndUploadToStorageClient`
    /// receives the pending file's check, which it asks before each write it starts.
    let internal processChangedFilesWithGuardedClients
        readGraceStatusMetaClient
        readGraceStatusFileClient
        copyFileToObjectDirectoryAndUploadToStorageClient
        _updateGraceStatusClient
        (_scanForDifferencesClient: GraceStatus -> Task<List<FileSystemDifference>>)
        (updateGraceStatusFromDifferencesClient:
            (int64 option * (PendingWatchUpload option -> unit)) -> GraceStatus -> List<FileSystemDifference> -> CorrelationId -> Task<GraceStatus option>)
        applyGraceStatusIncrementalClient
        updateGraceWatchInterprocessFileClient
        =
        task {
            configureWatchPathComparisonForCurrentRepository ()

            // A target branch must install its own snapshot before Watch can classify due filesystem candidates.
            let targetConfigurationActive = tryReloadPendingTransitionConfiguration ()

            if targetConfigurationActive then
                processDueLocalObservationCandidates DateTime.UtcNow

            match takeLocalObservationConfidenceLoss () with
            | Some reason ->
                recordWatchBoundaryDiagnostic "local-observation-confidence-loss" reason
                requestGraceWatchExplicitResync reason
            | None -> ()

            if not targetConfigurationActive then
                ()
            elif isGraceWatchResyncPending () then
                let resyncAttempt = currentGraceWatchResyncAttempt ()

                if not (isGraceWatchResyncAttemptActive resyncAttempt) then
                    logToAnsiConsole Colors.Important $"Grace Watch skipped retained-file recovery for inactive resync attempt {resyncAttempt}."
                else
                    try
                        let correlationId = generateCorrelationId ()

                        let! uploadedRetryContent, uploadRetryBlocked =
                            if filesToProcess.IsEmpty then
                                Task.FromResult(false, false)
                            else
                                task {
                                    try
                                        let! uploadedRetryContent =
                                            uploadPendingWatchFilesForStatusRetry
                                                readGraceStatusMetaClient
                                                copyFileToObjectDirectoryAndUploadToStorageClient
                                                applyGraceStatusIncrementalClient
                                                correlationId
                                                false
                                                (Some resyncAttempt)

                                        return uploadedRetryContent, not filesToProcess.IsEmpty
                                    with ex ->
                                        if isGraceWatchResyncAttemptActive resyncAttempt then
                                            setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing

                                        logToAnsiConsole
                                            Colors.Error
                                            $"Grace Watch resync upload retry failed and will remain queued for another tick: {ex.Message}"

                                        return false, true
                                }

                        let resyncStatusUpdateStillTrusted () = isGraceWatchResyncAttemptActive resyncAttempt

                        let deferred = resyncSaveDeferred ()

                        let! recoveryEvidenceReady =
                            if deferred || uploadRetryBlocked || not (resyncStatusUpdateStillTrusted ()) then
                                Task.FromResult(false)
                            else
                                recoveryEvidenceReadyForResyncScan ()

                        if deferred then
                            if
                                resyncStatusUpdateStillTrusted ()
                                && (graceWatchStatusUpdateTime < getCurrentInstant().Minus(Duration.FromMinutes(4.8))
                                    || publishedConfigurationVersionIsOutdated ())
                            then
                                let emptyDirectoryIds = HashSet<DirectoryVersionId>()

                                publishWatchIpcWithFreshPendingWorkProbe nonIncrementalPendingWorkPublicationStatus emptyDirectoryIds (fun () ->
                                    updateGraceWatchInterprocessFileClient nonIncrementalPendingWorkPublicationStatus (Some emptyDirectoryIds))
                        elif uploadRetryBlocked then
                            logToAnsiConsole
                                Colors.Important
                                "Grace Watch retained pending file work during resync; scan-derived status recovery will retry after final bytes are uploadable."
                        elif not (recoveryEvidenceReady) then
                            logToAnsiConsole
                                Colors.Important
                                "Grace Watch retained recovery evidence whose final bytes are not yet safe for scan-derived status recovery."
                        elif not (resyncStatusUpdateStillTrusted ()) then
                            logToAnsiConsole
                                Colors.Important
                                $"Grace Watch skipped stale resync attempt {resyncAttempt} because a newer resync attempt is pending."
                        else
                            if uploadedRetryContent then
                                logToAnsiConsole
                                    Colors.Important
                                    "Grace Watch uploaded file content queued by resync recovery; retrying the scan-derived status boundary."

                            let! graceStatusSnapshot = readGraceStatusFileClient ()
                            graceStatus <- graceStatusSnapshot

                            let scannedTriggers = snapshotStatusTriggers ()
                            let! scanDerivedDifferences = _scanForDifferencesClient graceStatus

                            if not (wasLastScanForDifferencesSuccessful ()) then
                                failwith "scan-derived resync did not complete successfully"

                            let mutable recoverableSaveFailure = None

                            let! statusUpdateResult =
                                if scanDerivedDifferences.Count > 0 then
                                    updateGraceStatusFromDifferencesWhenTrusted
                                        resyncStatusUpdateStillTrusted
                                        (updateGraceStatusFromDifferencesClient (Some resyncAttempt, fun batch -> recoverableSaveFailure <- Some batch))
                                        graceStatus
                                        scanDerivedDifferences
                                        correlationId
                                else
                                    Task.FromResult(Some graceStatus)

                            match statusUpdateResult with
                            | Some newGraceStatus when resyncStatusUpdateStillTrusted () ->
                                graceStatus <- newGraceStatus
                                updateGraceStatusDirectoryIds graceStatus

                                let recoveredEvidencePaths =
                                    fileRecoveryEvidence.Values
                                    |> Seq.filter pendingFileWorkMatchesCurrentScope
                                    |> Seq.map relativePathForPendingFileWork
                                    |> Seq.toArray

                                beforeGraceWatchResyncEvidenceRetirementProbe ()

                                if tryCompleteGraceWatchResyncRecovery resyncAttempt recoveredEvidencePaths scannedTriggers then
                                    let materializationPendingLatchOwned = hasManualPendingWatchWorkStatusFlag ()

                                    if materializationPendingLatchOwned then
                                        let recoveryPublication =
                                            tryPublishWatchIpcForResyncRecovery resyncAttempt graceStatus graceStatusDirectoryIds (fun () ->
                                                updateGraceWatchInterprocessFileClient graceStatus (Some graceStatusDirectoryIds))

                                        match recoveryPublication with
                                        | VerifiedCleanRecoveryPublication ->
                                            beforeGraceWatchResyncAttemptRetirementProbe ()

                                            if tryClearGraceWatchResyncAttemptAndMarkerCompletionConfidenceLoss resyncAttempt then
                                                setGraceWatchPendingWorkStatusFlag false

                                                if signalRRegistrationOwedAfterResync () then
                                                    try
                                                        refreshSignalRSubscriptionsAndReplayAfterTransitionCompletion ()
                                                    with ex ->
                                                        logToAnsiConsole
                                                            Colors.Error
                                                            $"Grace Watch resync recovered local status but could not refresh SignalR parent subscription; parent-triggered auto-rebase is disabled until the next successful registration: {ex.Message}."

                                                logToAnsiConsole
                                                    Colors.Important
                                                    $"Grace Watch resync applied {scanDerivedDifferences.Count} scan-derived differences; incremental observations may resume."
                                            else
                                                let dirtyPublicationVerified =
                                                    reassertDirtyResyncIpcAfterProvisionalCleanRecovery resyncAttempt (fun status directoryIds ->
                                                        updateGraceWatchInterprocessFileClient status (Some directoryIds))

                                                let dirtyPublicationOutcome = if dirtyPublicationVerified then "verified" else "unproven"

                                                logToAnsiConsole
                                                    (if dirtyPublicationVerified then Colors.Important else Colors.Error)
                                                    $"Grace Watch kept newer resync attempt pending after stale attempt {resyncAttempt} completed provisional clean publication; dirty resync IPC was {dirtyPublicationOutcome} before return."
                                        | VerifiedDirtyRecoveryPublication ->
                                            let dirtyResyncIpcAlreadyVerified =
                                                try
                                                    inspectGraceWatchStatus().GetAwaiter().GetResult()
                                                    |> isGraceWatchResyncRequiredStatusPublished
                                                with _ ->
                                                    false

                                            if dirtyResyncIpcAlreadyVerified then
                                                if isGraceWatchResyncAttemptCurrent resyncAttempt then
                                                    setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing

                                                logToAnsiConsole
                                                    Colors.Important
                                                    $"Grace Watch retained resync attempt {resyncAttempt} because recovery IPC publication was verified dirty, not a verified clean recovery; dirty resync IPC was already verified before return."
                                            else
                                                let dirtyPublicationVerified =
                                                    reassertDirtyResyncIpcAfterProvisionalCleanRecovery resyncAttempt (fun status directoryIds ->
                                                        updateGraceWatchInterprocessFileClient status (Some directoryIds))

                                                let dirtyPublicationOutcome = if dirtyPublicationVerified then "verified" else "unproven"

                                                logToAnsiConsole
                                                    (if dirtyPublicationVerified then Colors.Important else Colors.Error)
                                                    $"Grace Watch retained resync attempt {resyncAttempt} because recovery IPC publication was verified dirty, not a verified clean recovery; dirty resync IPC was {dirtyPublicationOutcome} before return."
                                        | UnverifiedRecoveryPublication ->
                                            let dirtyPublicationVerified =
                                                reassertDirtyResyncIpcAfterProvisionalCleanRecovery resyncAttempt (fun status directoryIds ->
                                                    updateGraceWatchInterprocessFileClient status (Some directoryIds))

                                            let dirtyPublicationOutcome = if dirtyPublicationVerified then "verified" else "unproven"

                                            logToAnsiConsole
                                                (if dirtyPublicationVerified then Colors.Important else Colors.Error)
                                                $"Grace Watch retained resync attempt {resyncAttempt} because recovery IPC publication was unproven, not a verified clean recovery; dirty resync IPC was {dirtyPublicationOutcome} before return."
                                    else
                                        let clearedResyncAttempt = tryClearGraceWatchResyncAttemptAndMarkerCompletionConfidenceLoss resyncAttempt

                                        if clearedResyncAttempt then
                                            setGraceWatchPendingWorkStatusFlag false

                                            publishWatchIpcWithFreshPendingWorkProbe graceStatus graceStatusDirectoryIds (fun () ->
                                                updateGraceWatchInterprocessFileClient graceStatus (Some graceStatusDirectoryIds))

                                            if signalRRegistrationOwedAfterResync () then
                                                try
                                                    refreshSignalRSubscriptionsAndReplayAfterTransitionCompletion ()
                                                with ex ->
                                                    logToAnsiConsole
                                                        Colors.Error
                                                        $"Grace Watch resync recovered local status but could not refresh SignalR parent subscription; parent-triggered auto-rebase is disabled until the next successful registration: {ex.Message}."

                                            logToAnsiConsole
                                                Colors.Important
                                                $"Grace Watch resync applied {scanDerivedDifferences.Count} scan-derived differences; incremental observations may resume."
                                        else
                                            setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing

                                            logToAnsiConsole
                                                Colors.Important
                                                $"Grace Watch kept newer resync attempt pending after stale attempt {resyncAttempt} completed."
                                else
                                    logToAnsiConsole
                                        Colors.Important
                                        $"Grace Watch retained recovery evidence because resync attempt {resyncAttempt} became stale before terminal recovery retirement."
                            | Some _ ->
                                logToAnsiConsole
                                    Colors.Important
                                    $"Grace Watch skipped stale resync commit for attempt {resyncAttempt} because confidence changed before commit."
                            | None when recoverableSaveFailure.IsSome -> deferResyncSave resyncAttempt recoverableSaveFailure.Value
                            | None ->
                                if filesToProcess.IsEmpty then
                                    suspendGraceWatchAttemptAfterFailedRecovery resyncAttempt "scan-derived status update returned no durable status"
                                else
                                    setGraceWatchRuntimeMode GraceWatchRuntimeMode.Resynchronizing

                                    logToAnsiConsole
                                        Colors.Important
                                        $"Grace Watch resync queued file uploads before applying scan-derived status; retry will continue after uploads complete."

                            graceStatus <- GraceStatus.Default
                            GC.Collect(2, GCCollectionMode.Forced, blocking = true, compacting = true)
                    with ex ->
                        suspendGraceWatchAttemptAfterFailedRecovery resyncAttempt $"resync failed before the durable status boundary: {ex.Message}"

                        logToAnsiConsole
                            Colors.Error
                            $"Error in processChangedFiles resync: Message: {ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.StackTrace}"
            elif hasProcessablePendingWatchWork () then
                try
                    let correlationId = generateCorrelationId ()

                    let! _ =
                        uploadPendingWatchFilesForStatusRetry
                            readGraceStatusMetaClient
                            copyFileToObjectDirectoryAndUploadToStorageClient
                            applyGraceStatusIncrementalClient
                            correlationId
                            true
                            None

                    // If we've drained all of the files that changed (and we'll almost always have done so), update all the things:
                    //   GraceStatus, directory versions, etc.
                    if
                        not (isGraceWatchResyncPending ())
                        && filesToProcess.IsEmpty
                        && directoriesToProcess.IsEmpty
                    then
                        let directorySnapshot, statusTriggerSnapshot = statusOnlyTriggerSnapshot ()
                        let fileWorkGenerationBeforeStatusUpdate = Volatile.Read(&fileUploadWorkGeneration)
                        let! graceStatusSnapshot = readGraceStatusFileClient ()
                        graceStatus <- graceStatusSnapshot
                        let canceledFileUploadDeleteRelativePathsForStatus = canceledFileUploadDeleteRelativePathsSnapshot ()
                        let processedFileStatusSnapshotsForStatus = processedFileRelativePathsPendingStatusSnapshot ()

                        let processedFileRelativePathsForStatus =
                            processedFileStatusSnapshotsForStatus
                            |> Seq.map (fun processedFile -> processedFile.RelativePath)
                            |> distinctNormalizedRelativePathsForWatch
                            |> List<RelativePath>

                        let startupPendingDifferences = pendingStatusDifferencesSnapshot ()

                        let! requeuedResolvedFileDeletePaths =
                            reenqueueUploadsForResolvedDeletes
                                graceStatus
                                statusTriggerSnapshot
                                canceledFileUploadDeleteRelativePathsForStatus
                                processedFileRelativePathsForStatus
                                startupPendingDifferences

                        let! uploadedFileDifferences, unresolvedUploadedFilePaths =
                            deriveUploadedFileDifferences graceStatus processedFileRelativePathsForStatus

                        let requeuedUnresolvedUploadedFilePaths = reenqueueUnresolvedUploadedFinalFileVersions unresolvedUploadedFilePaths

                        let deleteDifferences = deriveDeleteDifferences graceStatus statusTriggerSnapshot
                        let eventDerivedDifferences = mergeStatusDifferences deleteDifferences uploadedFileDifferences

                        for eventDerivedDifference in (eventDerivedDifferences :> seq<FileSystemDifference>) do
                            addPendingStatusDifference eventDerivedDifference

                        let pendingDifferencesToClear = mergeStatusDifferences startupPendingDifferences eventDerivedDifferences

                        let statusDifferencesForApply =
                            splitApplicableStatusDifferences
                                graceStatus
                                statusTriggerSnapshot
                                (mergeCurrentStatusDifferences
                                    hasUploadedFileVersionForPath
                                    processedFileRelativePathsForStatus
                                    startupPendingDifferences
                                    eventDerivedDifferences)

                        let statusApplicationModeStillTrusted () =
                            let runtimeModeBeforeStatusApplication = currentGraceWatchRuntimeMode ()

                            if runtimeModeBeforeStatusApplication = GraceWatchRuntimeMode.Stopping then
                                false
                            elif startupPendingDifferences.Count > 0 then
                                runtimeModeBeforeStatusApplication = GraceWatchRuntimeMode.StartingUp
                                || runtimeModeBeforeStatusApplication = GraceWatchRuntimeMode.HealthyIncremental
                            else
                                isGraceWatchObservationApplicationLegal runtimeModeBeforeStatusApplication

                        let statusApplicationLegal = statusApplicationModeStillTrusted ()
                        let mutable appendedWatchJournalSequences = Array.empty<int64>
                        let mutable newlyAppendedWatchJournalSequences = Array.empty<int64>
                        let mutable newlyAppendedWatchJournalReplayRows = Array.empty<int64 * FileSystemDifference>
                        let mutable startupReplayRowsParticipated = false
                        let mutable appendedWatchJournalConverged = false

                        let statusUpdateStillTrusted () =
                            filesToProcess.IsEmpty
                            && Volatile.Read(&fileUploadWorkGeneration) = fileWorkGenerationBeforeStatusUpdate
                            && not (isGraceWatchResyncPending ())
                            && statusApplicationModeStillTrusted ()

                        let! statusUpdateResult =
                            if requeuedResolvedFileDeletePaths.Count > 0 then
                                logToAnsiConsole
                                    Colors.Important
                                    $"Grace Status stale delete differences requeued live final content; requeued uploads will finish before status application."

                                Task.FromResult(None)
                            elif requeuedUnresolvedUploadedFilePaths.Count > 0 then
                                logToAnsiConsole
                                    Colors.Important
                                    $"Grace Status uploaded file differences include unresolved final content; requeued uploads will finish before status application."

                                Task.FromResult(None)
                            elif not statusApplicationLegal then
                                logToAnsiConsole
                                    Colors.Verbose
                                    $"Grace Watch deferred status application while runtime mode is {currentGraceWatchRuntimeMode ()}."

                                Task.FromResult(None)
                            elif statusDifferencesForApply.Applicable.Count > 0 then
                                task {
                                    let! appendResult =
                                        task {
                                            try
                                                let startupReplaySequences =
                                                    statusDifferencesForApply.Applicable
                                                    |> Seq.collect startupReplaySequencesForDifference
                                                    |> Seq.toArray

                                                let differencesNeedingJournalAppend =
                                                    statusDifferencesForApply.Applicable
                                                    |> Seq.filter (fun difference -> tryPeekStartupReplaySequence difference |> Option.isNone)
                                                    |> Seq.toArray

                                                let! sequences =
                                                    if Array.isEmpty differencesNeedingJournalAppend then
                                                        Task.FromResult(Array.empty<int64>)
                                                    else
                                                        differencesNeedingJournalAppend
                                                        |> Seq.map journalObservationForDifference
                                                        |> appendWatchJournalObservationsForWatch

                                                return Ok(startupReplaySequences, sequences, differencesNeedingJournalAppend)
                                            with ex ->
                                                return Error ex
                                        }

                                    match appendResult with
                                    | Ok(startupReplaySequences, sequences, newlyAppendedDifferences) ->
                                        startupReplayRowsParticipated <- startupReplaySequences.Length > 0
                                        newlyAppendedWatchJournalSequences <- sequences
                                        newlyAppendedWatchJournalReplayRows <- Array.zip sequences newlyAppendedDifferences
                                        appendedWatchJournalSequences <- combineWatchJournalSequences startupReplaySequences sequences

                                        try
                                            return!
                                                updateGraceStatusFromDifferencesWhenTrusted
                                                    statusUpdateStillTrusted
                                                    (updateGraceStatusFromDifferencesClient (None, ignore))
                                                    graceStatus
                                                    statusDifferencesForApply.Applicable
                                                    correlationId
                                        with ex ->
                                            let requiredAppliedThrough =
                                                if appendedWatchJournalSequences.Length = 0 then
                                                    0L
                                                else
                                                    appendedWatchJournalSequences |> Array.max

                                            do!
                                                repairWatchJournalAfterStatusTrustLoss
                                                    0L
                                                    requiredAppliedThrough
                                                    $"Watch status application failed after journal append: {ex.Message}"
                                                    "Grace Watch appended normalized observations but could not repair the journal after status application failed"

                                            appendedWatchJournalConverged <- true

                                            logToAnsiConsole
                                                Colors.Error
                                                $"Grace Watch appended normalized observations but status application failed; resync was requested before journal repair so pending rows cannot replay as still-unapplied work: {ex.Message}."

                                            return None
                                    | Error ex ->
                                        requestGraceWatchExplicitResync $"Watch journal append failed before status application: {ex.Message}"

                                        logToAnsiConsole
                                            Colors.Error
                                            $"Grace Watch could not append normalized observations to the durable journal; unjournaled status application was skipped and resync is required: {ex.Message}."

                                        return None
                                }
                            else
                                Task.FromResult(Some graceStatus)

                        match statusUpdateResult with
                        | Some newGraceStatus ->
                            beforeWatchStatusCommitProbe ()

                            let commitRuntimeMode = currentGraceWatchRuntimeMode ()

                            let resolvedStartupReplaySequences =
                                startupReplaySequencesForTerminalDifferences (
                                    mergeStatusDifferences pendingDifferencesToClear statusDifferencesForApply.Resolved
                                )

                            appendedWatchJournalSequences <- combineWatchJournalSequences appendedWatchJournalSequences resolvedStartupReplaySequences

                            let statusUpdateCanCommit =
                                statusUpdateStillTrusted ()
                                && (startupPendingDifferences.Count > 0
                                    || isGraceWatchObservationApplicationLegal commitRuntimeMode)

                            let! watchJournalBoundaryTrusted = convergeWatchJournalAfterStatusApplication appendedWatchJournalSequences
                            appendedWatchJournalConverged <- true

                            if statusUpdateCanCommit then
                                if watchJournalBoundaryTrusted then
                                    graceStatus <- newGraceStatus

                                    if startupPendingDifferences.Count = 0 then
                                        drainStatusOnlyTriggers directorySnapshot statusTriggerSnapshot
                                    else
                                        drainAppliedStatusWork directorySnapshot statusTriggerSnapshot statusDifferencesForApply.Resolved

                                    let canceledFileUploadDeletePathsToClear =
                                        if startupPendingDifferences.Count = 0 then
                                            statusTriggerSnapshot
                                            |> Seq.map (fun statusTrigger -> RelativePath statusTrigger.RelativePath)
                                        else
                                            statusDifferencesForApply.Resolved
                                            |> Seq.filter (fun difference -> difference.FileSystemEntryType = FileSystemEntryType.File)
                                            |> Seq.map (fun difference -> difference.RelativePath)

                                    clearCanceledFileUploadDeleteRelativePaths canceledFileUploadDeletePathsToClear

                                    clearPendingStatusDifferences (mergeStatusDifferences pendingDifferencesToClear statusDifferencesForApply.Resolved)
                                    clearStartupReplaySequences (mergeStatusDifferences pendingDifferencesToClear statusDifferencesForApply.Resolved)
                                    let completed = completedFileStatusGenerations processedFileStatusSnapshotsForStatus
                                    clearProcessedFileRelativePathsPendingStatus completed

                                    let trustedFileStatusPaths =
                                        seq {
                                            yield! canceledFileUploadDeletePathsToClear

                                            yield!
                                                statusDifferencesForApply.Resolved
                                                |> Seq.filter (fun difference -> difference.FileSystemEntryType = FileSystemEntryType.File)
                                                |> Seq.map (fun difference -> difference.RelativePath)
                                        }

                                    retireFileRecoveryEvidenceForProcessedStatusFiles completed
                                    retireFileRecoveryEvidenceForPaths trustedFileStatusPaths

                                    removeUploadedFileVersionsForPaths (
                                        seq {
                                            yield! processedFileRelativePathsForStatus
                                            yield! trustedFileStatusPaths
                                        }
                                    )
                            else
                                clearPendingStatusDifferences pendingDifferencesToClear
                                clearStartupReplaySequences pendingDifferencesToClear
                                let completed = completedFileStatusGenerations processedFileStatusSnapshotsForStatus
                                clearProcessedFileRelativePathsPendingStatus completed
                                retireFileRecoveryEvidenceForProcessedStatusFiles completed

                                logToAnsiConsole
                                    Colors.Important
                                    $"Grace Status file update completed while newer file upload work was pending; status-only triggers will retry."
                        | None ->
                            if startupReplayRowsParticipated then
                                for sequence, difference in newlyAppendedWatchJournalReplayRows do
                                    rememberDeferredStartupReplaySequence sequence difference

                                appendedWatchJournalConverged <- true

                                if newlyAppendedWatchJournalReplayRows.Length > 0 then
                                    logToAnsiConsole
                                        Colors.Important
                                        $"Grace Watch kept existing startup replay rows durable after status application deferred; newly appended rows will retry without duplicate journal append."
                            elif
                                newlyAppendedWatchJournalSequences.Length > 0
                                && not appendedWatchJournalConverged
                            then
                                let! noDurableStatusRepairFailed = clearWatchJournalAfterNoDurableStatus newlyAppendedWatchJournalSequences
                                appendedWatchJournalConverged <- true

                                if noDurableStatusRepairFailed then
                                    logToAnsiConsole
                                        Colors.Error
                                        $"Grace Watch appended normalized observations but status application returned no durable status; repair failed and resync is required before incremental work can resume."
                                else
                                    logToAnsiConsole
                                        Colors.Important
                                        $"Grace Watch appended normalized observations but status application returned no durable status; appended journal rows were cleared so the pending status work can retry."

                            logToAnsiConsole Colors.Important $"Grace Status file was not updated."
                            () // Something went wrong, don't update the in-memory Grace Status.

                    let runtimeModeAfterProcessing = currentGraceWatchRuntimeMode ()

                    if
                        runtimeModeAfterProcessing = GraceWatchRuntimeMode.HealthyIncremental
                        && not (isGraceWatchResyncPending ())
                    then
                        updateGraceStatusDirectoryIds graceStatus

                        publishWatchIpcWithFreshPendingWorkProbe graceStatus graceStatusDirectoryIds (fun () ->
                            updateGraceWatchInterprocessFileClient graceStatus (Some graceStatusDirectoryIds))
                    else
                        let emptyDirectoryIds = HashSet<DirectoryVersionId>()
                        let nonIncrementalStatus = nonIncrementalPendingWorkPublicationStatus

                        publishWatchIpcWithFreshPendingWorkProbe nonIncrementalStatus emptyDirectoryIds (fun () ->
                            updateGraceWatchInterprocessFileClient nonIncrementalStatus (Some emptyDirectoryIds))

                        logToAnsiConsole
                            Colors.Important
                            $"Grace Watch published non-incremental IPC after processing ended in runtime mode {runtimeModeAfterProcessing} with resync pending {isGraceWatchResyncPending ()}."

                    // Reset the in-memory Grace Status to empty to minimize memory usage.
                    graceStatus <- GraceStatus.Default
                    GC.Collect(2, GCCollectionMode.Forced, blocking = true, compacting = true)
                with ex ->
                    logToAnsiConsole
                        Colors.Error
                        $"Error in processChangedFiles: Message: {ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.StackTrace}"
            elif pendingWatchWorkTransitionNeedsPublication () then
                publishPendingWatchWorkTransitionIfNeeded ()
            // Refresh the file every (just under) 5 minutes to indicate that `grace watch` is still alive, and right after a
            // configuration save so commands can use the status again.
            elif
                graceWatchStatusUpdateTime < getCurrentInstant().Minus(Duration.FromMinutes(4.8))
                || publishedConfigurationVersionIsOutdated ()
            then
                let runtimeMode = currentGraceWatchRuntimeMode ()

                if
                    runtimeMode = GraceWatchRuntimeMode.HealthyIncremental
                    && not (isGraceWatchResyncPending ())
                then
                    let! graceStatusFromDisk = readGraceStatusMetaClient ()

                    publishWatchIpcWithFreshPendingWorkProbe graceStatusFromDisk graceStatusDirectoryIds (fun () ->
                        updateGraceWatchInterprocessFileClient graceStatusFromDisk (Some graceStatusDirectoryIds))
                elif runtimeMode = GraceWatchRuntimeMode.Suspended then
                    let emptyDirectoryIds = HashSet<DirectoryVersionId>()
                    let nonIncrementalStatus = nonIncrementalPendingWorkPublicationStatus

                    publishWatchIpcWithFreshPendingWorkProbe nonIncrementalStatus emptyDirectoryIds (fun () ->
                        updateGraceWatchInterprocessFileForSuspendedMode nonIncrementalStatus (Some emptyDirectoryIds))
                else
                    let emptyDirectoryIds = HashSet<DirectoryVersionId>()
                    let nonIncrementalStatus = nonIncrementalPendingWorkPublicationStatus

                    publishWatchIpcWithFreshPendingWorkProbe nonIncrementalStatus emptyDirectoryIds (fun () ->
                        updateGraceWatchInterprocessFileClient nonIncrementalStatus (Some emptyDirectoryIds))

                    logToAnsiConsole
                        Colors.Important
                        $"Grace Watch refreshed non-incremental IPC while runtime mode is {runtimeMode} and resync pending is {isGraceWatchResyncPending ()}."

                GC.Collect(2, GCCollectionMode.Forced, blocking = true, compacting = true)
        }

    /// Processes any changed files since the last timer tick, with a copy-and-upload client that ignores the pending
    /// file's check.
    let internal processChangedFilesWithClients
        readGraceStatusMetaClient
        readGraceStatusFileClient
        (copyFileToObjectDirectoryAndUploadToStorageClient: GetUploadMetadataForFilesParameters -> FilePath -> Task<unit>)
        updateGraceStatusClient
        scanForDifferencesClient
        updateGraceStatusFromDifferencesClient
        applyGraceStatusIncrementalClient
        updateGraceWatchInterprocessFileClient
        =
        processChangedFilesWithGuardedClients
            readGraceStatusMetaClient
            readGraceStatusFileClient
            (fun (_: unit -> bool) parameters fullPath -> copyFileToObjectDirectoryAndUploadToStorageClient parameters fullPath)
            updateGraceStatusClient
            scanForDifferencesClient
            (fun _ -> updateGraceStatusFromDifferencesClient)
            applyGraceStatusIncrementalClient
            updateGraceWatchInterprocessFileClient

    /// A Working Directory Update can select a Branch without deleting the legacy transition marker.
    /// Check under the capture lease so a switch cannot finish between this read and the Save.
    let private processAvailableFiles () =
        let cached = Current()

        match tryInspectDirectoryConfiguration cached.RootDirectory with
        | Ok inspection when
            inspection.Configuration.RepositoryId = cached.RepositoryId
            && String.Equals(inspection.Configuration.RootDirectory, cached.RootDirectory, watchPathComparison)
            ->
            if inspection.Configuration.BranchId <> cached.BranchId then
                localCurrentBranchReferenceEchoLedger.Clear()
                clearSignalRBranchSubscriptionForTransition ()
                deferTransitionConfigurationReload "The working directory switched Branches before Watch captured local changes."

            // The pending reload runs before candidate processing. Resync reads the selected Branch's Grace Status.
            processChangedFilesWithGuardedClients
                readGraceStatusMeta
                readGraceStatusFile
                copyFileToObjectDirectoryAndUploadToStorageWhile
                updateGraceStatus
                scanForDifferencesWithWatchIgnoreSnapshot
                (fun reportFailure status differences correlationId ->
                    updateGraceStatusFromDifferencesWith (defaultWatchSaveClients correlationId) reportFailure status differences correlationId)
                applyGraceStatusIncrementalAndRecordRevision
                updateGraceWatchInterprocessFile
        | _ ->
            logToAnsiConsole Colors.Important "Grace Watch is waiting to confirm the working directory configuration before saving changes."
            Task.FromResult(())

    /// Keep the working-directory lease through the final status write, then release it before replay.
    let processChangedFiles () = withWorkingTreeCapture () processAvailableFiles

    /// Resolve a startup directory against the repository root so its queue key matches live events.
    let internal startupDirectoryPath (root: string) (relativePath: RelativePath) = Path.GetFullPath(relativePath, root)

    /// Keep status differences repository-relative and queue directory work by full path.
    let internal queueStartupDifferenceForWatch (difference: FileSystemDifference) =
        addPendingStatusDifference difference

        match difference.FileSystemEntryType, difference.DifferenceType with
        | Directory, _ ->
            let root = Current().RootDirectory |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator
            let fullPath = startupDirectoryPath root difference.RelativePath
            let generation = Interlocked.Increment(&directoryWorkGeneration)

            directoriesToProcess.TryAdd(
                fullPath,
                {
                    FullPath = fullPath
                    Generation = generation
                    RepositoryId = Current().RepositoryId
                    RepositoryName = Current().RepositoryName
                    BranchId = Current().BranchId
                    BranchName = Current().BranchName
                    RootDirectory = root
                }
            )
            |> ignore
        | File, Delete ->
            let generation = Interlocked.Increment(&statusUpdateTriggerGeneration)

            statusUpdateTriggers.AddOrUpdate(difference.RelativePath, generation, (fun _ _ -> generation))
            |> ignore
        | File, _ -> enqueueFileUpload difference.RelativePath |> ignore

    /// Finds the parent directory path that must exist before a replayed directory add can be materialized.
    let private tryParentRelativePathForDirectoryReplayAdd (relativePath: RelativePath) =
        let segments = (normalizeRelativePath relativePath).Split('/', StringSplitOptions.RemoveEmptyEntries)

        if segments.Length <= 1 then
            None
        else
            Some(RelativePath(String.Join("/", segments[0 .. segments.Length - 2])))

    /// Checks whether startup replay can provide an untracked directory add's missing parent in the same batch.
    let private replayRowsContainDirectoryAdd (rows: Grace.CLI.LocalStateDb.WatchJournalPendingReplay array) (relativePath: RelativePath) =
        let normalizedRelativePath = normalizeRelativePath relativePath

        rows
        |> Array.exists (fun row ->
            row.EntryType = FileSystemEntryType.Directory
            && row.DifferenceType = DifferenceType.Add
            && String.Equals(normalizeRelativePath row.RelativePath, normalizedRelativePath, watchPathComparison))

    /// Checks whether a replayed directory add can link to a tracked parent or one replayed by the same startup batch.
    let private replayDirectoryAddHasParentContinuity
        (status: GraceStatus)
        (replayRows: Grace.CLI.LocalStateDb.WatchJournalPendingReplay array)
        (relativePath: RelativePath)
        =
        match tryParentRelativePathForDirectoryReplayAdd relativePath with
        | None -> true
        | Some parentRelativePath ->
            isTrackedDirectory status parentRelativePath
            || replayRowsContainDirectoryAdd replayRows parentRelativePath

    /// Classifies compatible durable replay rows against current startup scan applicability before status change.
    let private tryStartupReplayRetirementReason
        (status: GraceStatus)
        (compatibleReplayRows: Grace.CLI.LocalStateDb.WatchJournalPendingReplay array)
        (row: Grace.CLI.LocalStateDb.WatchJournalPendingReplay)
        =
        let fullPath = Path.Combine(Current().RootDirectory, $"{row.RelativePath}")

        match row.EntryType, row.DifferenceType, finalPathKind row.RelativePath with
        | FileSystemEntryType.File, (DifferenceType.Add | DifferenceType.Change), FinalPathFile ->
            if shouldIgnoreFileForWatch fullPath then
                Some "current startup replay file content ignored before status application"
            elif row.DifferenceType = DifferenceType.Add && isTrackedFile status row.RelativePath then
                Some "startup replay file add already tracked"
            elif
                row.DifferenceType = DifferenceType.Change
                && not (isTrackedFile status row.RelativePath)
            then
                Some "startup replay file change is not tracked"
            else
                None
        | FileSystemEntryType.File, (DifferenceType.Add | DifferenceType.Change), (FinalPathMissing | FinalPathDirectory) ->
            Some "stale startup replay file content missing before status application"
        | FileSystemEntryType.File, DifferenceType.Delete, FinalPathDirectory -> Some "startup replay file delete now targets a directory"
        | FileSystemEntryType.File, DifferenceType.Delete, _ ->
            if isTrackedFile status row.RelativePath then
                None
            else
                Some "startup replay file delete is not tracked"
        | FileSystemEntryType.Directory, DifferenceType.Add, FinalPathDirectory ->
            if shouldIgnoreDirectoryForWatch fullPath then
                Some "current startup replay directory ignored before status application"
            elif isTrackedDirectory status row.RelativePath then
                Some "startup replay directory add already tracked"
            elif not (replayDirectoryAddHasParentContinuity status compatibleReplayRows row.RelativePath) then
                Some "startup replay directory add parent is not tracked or replayed"
            else
                None
        | FileSystemEntryType.Directory, DifferenceType.Add, (FinalPathMissing | FinalPathFile) ->
            Some "stale startup replay directory missing before status application"
        | FileSystemEntryType.Directory, DifferenceType.Change, _ -> Some "directory change rows are not emitted by Watch startup scan"
        | FileSystemEntryType.Directory, DifferenceType.Delete, FinalPathFile -> Some "startup replay directory delete now targets a file"
        | FileSystemEntryType.Directory, DifferenceType.Delete, _ ->
            if isTrackedDirectory status row.RelativePath then
                None
            else
                Some "startup replay directory delete is not tracked"

    /// Records a startup lifecycle event as diagnostics that cannot be replayed as Watch correctness data.
    let private recordStartupLifecycleEvent status eventType message =
        recordWatchLifecycleEventForWatch (
            { Scope = currentWatchJournalScope status; EventType = eventType; Message = message }: Grace.CLI.LocalStateDb.WatchLifecycleEvent
        )

    /// Replays compatible pending journal rows after startup reconciliation and quarantines rows from stale scopes.
    let private recoverStartupWatchJournalAfterReconciliation status =
        task {
            do! recordStartupLifecycleEvent status "startup-reconciliation-complete" "Startup scan reconciliation completed before journal replay."
            let! recovery = recoverWatchJournalForStartupForWatch (currentWatchJournalScope status)

            if recovery.QuarantinedRows.Length > 0 then
                Interlocked.Add(&quarantinedWatchObservationCount, recovery.QuarantinedRows.Length)
                |> ignore

                logToAnsiConsole Colors.Important $"Grace Watch quarantined {recovery.QuarantinedRows.Length} incompatible startup journal rows before replay."

            let startupReplayClassifications =
                recovery.CompatibleReplayRows
                |> Array.map (fun row -> row, tryStartupReplayRetirementReason status recovery.CompatibleReplayRows row)

            let retiredReplayRows =
                startupReplayClassifications
                |> Array.choose (fun (row, reason) -> reason |> Option.map (fun retirementReason -> row, retirementReason))

            let replayRows =
                startupReplayClassifications
                |> Array.choose (fun (row, reason) ->
                    match reason with
                    | Some _ -> None
                    | None -> Some row)

            if retiredReplayRows.Length > 0 then
                for row, reason in retiredReplayRows |> Array.sortBy (fun (row, _) -> row.Sequence) do
                    let! _ = quarantineWatchJournalSequencesForWatch [| row.Sequence |] reason

                    let lifecycleEventType, lifecycleMessage =
                        match reason with
                        | "stale startup replay file content missing before status application" ->
                            "startup-stale-file-replay-retired",
                            $"Startup replay retired stale file add/change row {row.Sequence} because its final file content was missing."
                        | "current startup replay file content ignored before status application" ->
                            "startup-ignored-file-replay-retired",
                            $"Startup replay retired file add/change row {row.Sequence} because current startup ignore rules skip its final file content."
                        | "current startup replay directory ignored before status application" ->
                            "startup-ignored-directory-replay-retired",
                            $"Startup replay retired directory add row {row.Sequence} because current startup ignore rules skip that directory."
                        | "stale startup replay directory missing before status application" ->
                            "startup-stale-directory-replay-retired",
                            $"Startup replay retired directory add row {row.Sequence} because its final directory was missing."
                        | "startup replay file delete now targets a directory" ->
                            "startup-file-delete-replay-retired",
                            $"Startup replay retired file delete row {row.Sequence} because the current path is a directory."
                        | "startup replay directory delete now targets a file" ->
                            "startup-directory-delete-replay-retired",
                            $"Startup replay retired directory delete row {row.Sequence} because the current path is a file."
                        | "startup replay file add already tracked" ->
                            "startup-tracked-file-add-replay-retired",
                            $"Startup replay retired file add row {row.Sequence} because GraceStatus already tracks that file."
                        | "startup replay file change is not tracked" ->
                            "startup-untracked-file-change-replay-retired",
                            $"Startup replay retired file change row {row.Sequence} because GraceStatus does not track that file."
                        | "startup replay file delete is not tracked" ->
                            "startup-untracked-file-delete-replay-retired",
                            $"Startup replay retired file delete row {row.Sequence} because GraceStatus does not track that file."
                        | "startup replay directory add already tracked" ->
                            "startup-tracked-directory-add-replay-retired",
                            $"Startup replay retired directory add row {row.Sequence} because GraceStatus already tracks that directory."
                        | "startup replay directory add parent is not tracked or replayed" ->
                            "startup-orphan-directory-add-replay-retired",
                            $"Startup replay retired directory add row {row.Sequence} because its parent directory was not tracked or replayed."
                        | "startup replay directory delete is not tracked" ->
                            "startup-untracked-directory-delete-replay-retired",
                            $"Startup replay retired directory delete row {row.Sequence} because GraceStatus does not track that directory."
                        | _ -> "startup-replay-retired", $"Startup replay retired row {row.Sequence} because current startup rules would not apply it."

                    do! recordStartupLifecycleEvent status lifecycleEventType lifecycleMessage

                Interlocked.Add(&quarantinedWatchObservationCount, retiredReplayRows.Length)
                |> ignore

                logToAnsiConsole Colors.Important $"Grace Watch retired {retiredReplayRows.Length} startup replay rows before status application."

            for row in replayRows do
                let difference = FileSystemDifference.Create row.DifferenceType row.EntryType row.RelativePath
                addStartupReplayedStatusDifference row.Sequence difference

            if replayRows.Length > 0 then
                logToAnsiConsole Colors.Important $"Grace Watch replayed {replayRows.Length} compatible pending journal rows after startup reconciliation."

            do!
                recordStartupLifecycleEvent
                    status
                    "startup-replay-complete"
                    $"Startup replay queued {replayRows.Length} compatible rows, retired {retiredReplayRows.Length} replay rows, and quarantined {recovery.QuarantinedRows.Length} incompatible rows."

            return recovery
        }

    /// Exposes startup journal recovery to tests without starting the foreground watcher loop.
    let internal recoverStartupWatchJournalAfterReconciliationForWatchTests status = recoverStartupWatchJournalAfterReconciliation status

    /// Re-enters startup recovery, publishes a verified clean local boundary, and then wakes cursor replay.
    let private completeStartupRecoveryIfPendingWorkDrainedWithReplay
        readGraceStatusFileClient
        updateGraceWatchInterprocessFileClient
        processChangedFilesClient
        replayCurrentBranchReferences
        =
        task {
            let mutable attemptedStartupCompletion = false

            if
                not (hasProcessablePendingWatchWorkExceptManual ())
                && currentGraceWatchRuntimeMode () = GraceWatchRuntimeMode.StartingUp
            then
                attemptedStartupCompletion <- true
                let! reconciledStartupStatus = readGraceStatusFileClient ()
                graceStatus <- reconciledStartupStatus
                updateGraceStatusDirectoryIds reconciledStartupStatus
                let! startupRecovery = recoverStartupWatchJournalAfterReconciliation reconciledStartupStatus

                if startupRecovery.CompatibleReplayRows.Length > 0 then
                    graceStatus <- GraceStatus.Default
                    do! withRebaseExclusion processChangedFilesClient

            if attemptedStartupCompletion && not (hasPendingWatchWorkExceptManual ()) then
                promoteStartupModeIfRecoverySucceeded ()

            if attemptedStartupCompletion && not (hasPendingWatchWorkExceptManual ()) then
                let! startupCatchUpStatus = readGraceStatusFileClient ()
                updateGraceStatusDirectoryIds startupCatchUpStatus

                setGraceWatchPendingWorkStatusFlag false

                let! cleanStartupStatusPublished =
                    tryPublishGraceWatchInterprocessFileForCurrentConfidence
                        startupCatchUpStatus
                        graceStatusDirectoryIds
                        updateGraceWatchInterprocessFileClient
                        "startup catch-up"

                if cleanStartupStatusPublished then
                    do! replayCurrentBranchReferences ()
                else
                    setGraceWatchPendingWorkStatusFlag true
        }

    /// Re-enters startup replay and promotion after delayed startup work drains on a later timer pass.
    let private completeStartupRecoveryIfPendingWorkDrained readGraceStatusFileClient updateGraceWatchInterprocessFileClient processChangedFilesClient =
        completeStartupRecoveryIfPendingWorkDrainedWithReplay
            readGraceStatusFileClient
            updateGraceWatchInterprocessFileClient
            processChangedFilesClient
            (fun () -> Task.FromResult(()))

    /// Exposes delayed startup replay completion to tests without starting the foreground watcher loop.
    let internal completeStartupRecoveryIfPendingWorkDrainedForWatchTests
        readGraceStatusFileClient
        updateGraceWatchInterprocessFileClient
        processChangedFilesClient
        =
        completeStartupRecoveryIfPendingWorkDrained readGraceStatusFileClient updateGraceWatchInterprocessFileClient processChangedFilesClient

    /// Exposes verified startup publication before the cursor-replay wake for focused Watch tests.
    let internal completeStartupRecoveryIfPendingWorkDrainedWithReplayForWatchTests
        readGraceStatusFileClient
        updateGraceWatchInterprocessFileClient
        processChangedFilesClient
        replayCurrentBranchReferences
        =
        completeStartupRecoveryIfPendingWorkDrainedWithReplay
            readGraceStatusFileClient
            updateGraceWatchInterprocessFileClient
            processChangedFilesClient
            replayCurrentBranchReferences

    /// Preserves pending-work recovery evidence across local processing before invoking one cursor replay wake.
    let private processWatchTimerLocalRecoveryWithReplay
        refreshGraceStatusIfChanged
        processChangedFilesClient
        completeStartupRecovery
        hasPendingWork
        isResyncPending
        requestReplay
        =
        task {
            let localWorkWasPending = hasPendingWork ()
            let resyncWasPending = isResyncPending ()

            do!
                withRebaseExclusion (fun () ->
                    task {
                        do! refreshGraceStatusIfChanged ()
                        do! processChangedFilesClient ()
                    })

            do! completeStartupRecovery ()

            if
                (localWorkWasPending && not (hasPendingWork ()))
                || (resyncWasPending && not (isResyncPending ()))
            then
                do! requestReplay "local Watch recovery"
        }

    /// Exposes timer recovery sequencing so Watch tests can prove a refresh cannot erase its blocked-to-safe wake-up.
    let internal processWatchTimerLocalRecoveryWithReplayForWatchTests
        refreshGraceStatusIfChanged
        processChangedFilesClient
        completeStartupRecovery
        hasPendingWork
        isResyncPending
        requestReplay
        =
        processWatchTimerLocalRecoveryWithReplay
            refreshGraceStatusIfChanged
            processChangedFilesClient
            completeStartupRecovery
            hasPendingWork
            isResyncPending
            requestReplay

    /// Runs one timer pass of local recovery as Watch does. Both cursor-replay wakes the pass can make, after delayed
    /// startup completes and after local recovery drains, wait for a completed SignalR branch registration for the
    /// current branch.
    let private runWatchTimerLocalRecoveryPass
        refreshGraceStatusIfChanged
        readGraceStatusFileClient
        updateGraceWatchInterprocessFileClient
        processChangedFilesClient
        hasPendingWork
        isResyncPending
        replayCurrentBranchReferences
        =
        let replayAfterRegistration () = replayAfterCompletedBranchRegistration replayCurrentBranchReferences

        processWatchTimerLocalRecoveryWithReplay
            refreshGraceStatusIfChanged
            processChangedFilesClient
            (fun () ->
                completeStartupRecoveryIfPendingWorkDrainedWithReplay
                    readGraceStatusFileClient
                    updateGraceWatchInterprocessFileClient
                    processChangedFilesClient
                    replayAfterRegistration)
            hasPendingWork
            isResyncPending
            (fun _ -> replayAfterRegistration ())

    /// Exposes the timer's local recovery pass, with its registration-gated replay wakes, to Watch tests.
    let internal runWatchTimerLocalRecoveryPassForWatchTests
        refreshGraceStatusIfChanged
        readGraceStatusFileClient
        updateGraceWatchInterprocessFileClient
        processChangedFilesClient
        hasPendingWork
        isResyncPending
        replayCurrentBranchReferences
        =
        runWatchTimerLocalRecoveryPass
            refreshGraceStatusIfChanged
            readGraceStatusFileClient
            updateGraceWatchInterprocessFileClient
            processChangedFilesClient
            hasPendingWork
            isResyncPending
            replayCurrentBranchReferences

    /// Executes the watch command by binding ParseResult values to the SDK request and CLI output contract.
    type Watch() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous watch action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) =
            task {
                let childCancellation = Grace.CLI.WatchSession.cancellationForTests

                use linked =
                    if childCancellation.CanBeCanceled then
                        CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, childCancellation)
                    else
                        null

                let cancellationToken = if isNull linked then cancellationToken else linked.Token

                use localObservationCandidateLifetime =
                    { new IDisposable with
                        member _.Dispose() = retireLocalObservationCandidateScheduler ()
                    }

                localCurrentBranchReferenceEchoLedger.Clear()

                use localCurrentBranchReferenceEchoLifetime =
                    { new IDisposable with
                        member _.Dispose() = localCurrentBranchReferenceEchoLedger.Clear()
                    }

                use currentBranchWaitDiagnosticLifetime =
                    { new IDisposable with
                        member _.Dispose() = resetCurrentBranchWaitDiagnosticForWatchTests ()
                    }

                try
                    if isCheckRequested parseResult then
                        let! watchStatusInspection = inspectGraceWatchStatus ()
                        let! trustInspection = inspectWatchCheckDurableTrust watchStatusInspection
                        let watchCheckStatus = toWatchCheckStatusDto trustInspection
                        raise (WatchCommandExit(renderWatchCheckStatus parseResult watchCheckStatus))

                    let cachedOperationalConfiguration = Current()

                    let operationalConfiguration = captureOperationalConfigurationSnapshot "Watch" cachedOperationalConfiguration

                    let! initializedState =
                        recoverInitializedLocalStateBeforeWatchRuntime cachedOperationalConfiguration operationalConfiguration cancellationToken

                    let initializedStatus = initializedState.Status

                    let! libraryCatalog = readStartupLibraryCatalog cachedOperationalConfiguration (getCorrelationId parseResult)
                    use libraryPolicyLifetime = beginLibraryPolicy libraryCatalog.Libraries
                    let! _ = LibrarySynchronization.status cachedOperationalConfiguration
                    libraryObservedPaths.Clear()
                    takeLibraryWake () |> ignore

                    use libraryObservationLifetime =
                        { new IDisposable with
                            member _.Dispose() =
                                libraryObservedPaths.Clear()
                                takeLibraryWake () |> ignore
                        }

                    ClientIdentity.configureWatchProcessId watchProcessId

                    use watchProcessIdentityLifetime =
                        { new IDisposable with
                            member _.Dispose() = ClientIdentity.clearWatchProcessId ()
                        }

                    setGraceWatchRuntimeMode GraceWatchRuntimeMode.StartingUp

                    match tryActivateWatchIgnoreSnapshot () with
                    | Ok() -> ()
                    | Error error -> raise (InvalidOperationException(error))

                    configureWatchPathComparisonForCurrentRepository ()

                    // A live watcher waits one timer interval after the most recent raw callback before it reads filesystem state.
                    configureLocalObservationCandidateScheduler liveLocalObservationQuietWindow
                    setLocalObservationCandidateSchedulingActive true

                    let announce () = AnsiConsole.MarkupLine($"[{Colors.Important}]Rebase succeeded.[/]")
                    let completion = AutomaticRebaseCompletion(currentBranchReferenceReplayGate, announce)
                    let replayCurrentBranchReferenceEvents = replayCurrentBranchReferenceEvents completion
                    use transitionReplay = registerTransitionReplay cancellationToken (requestRegisteredCurrentBranchReplay completion)

                    // Create the FileSystemWatcher, but don't enable it yet.
                    use rootDirectoryFileSystemWatcher = createFileSystemWatcher operationalConfiguration.RootDirectory

                    use created =
                        Observable
                            .FromEventPattern<FileSystemEventArgs>(rootDirectoryFileSystemWatcher, "Created")
                            .Select(fun e -> e.EventArgs)
                            .Subscribe(OnCreated)

                    use changed =
                        Observable
                            .FromEventPattern<FileSystemEventArgs>(rootDirectoryFileSystemWatcher, "Changed")
                            .Select(fun e -> e.EventArgs)
                            .Subscribe(OnChanged)

                    use deleted =
                        Observable
                            .FromEventPattern<FileSystemEventArgs>(rootDirectoryFileSystemWatcher, "Deleted")
                            .Select(fun e -> e.EventArgs)
                            .Subscribe(OnDeleted)

                    use renamed =
                        Observable
                            .FromEventPattern<RenamedEventArgs>(rootDirectoryFileSystemWatcher, "Renamed")
                            .Select(fun e -> e.EventArgs)
                            .Subscribe(OnRenamed)

                    use errored =
                        Observable.FromEventPattern<ErrorEventArgs>(rootDirectoryFileSystemWatcher, "Error").Select(fun e -> e.EventArgs).Subscribe(OnError) // I want all of the errors.

                    Directory.CreateDirectory(Path.GetDirectoryName(updateInProgressFileName ()))
                    |> ignore

                    use updateInProgressFileSystemWatcher = createFileSystemWatcher (Path.GetDirectoryName(updateInProgressFileName ()))

                    use updateMarkerWatcherRebindRegistration =
                        registerUpdateMarkerWatcherRebind (fun () ->
                            let markerDirectory = Path.GetDirectoryName(updateInProgressFileName ())

                            Directory.CreateDirectory(markerDirectory) |> ignore

                            let currentPath = Path.GetFullPath(updateInProgressFileSystemWatcher.Path)
                            let targetPath = Path.GetFullPath(markerDirectory)

                            if not <| String.Equals(currentPath, targetPath, watchPathComparison) then
                                let wasEnabled = updateInProgressFileSystemWatcher.EnableRaisingEvents
                                updateInProgressFileSystemWatcher.EnableRaisingEvents <- false
                                updateInProgressFileSystemWatcher.Path <- markerDirectory
                                updateInProgressFileSystemWatcher.EnableRaisingEvents <- wasEnabled

                                logToAnsiConsole Colors.Important $"Grace Watch rebound update marker watcher to {markerDirectory}.")

                    use updateInProgressChanged =
                        Observable
                            .FromEventPattern<FileSystemEventArgs>(updateInProgressFileSystemWatcher, "Created")
                            .Select(fun e -> e.EventArgs)
                            .Subscribe(OnGraceUpdateInProgressCreated)

                    use updateInProgressDeleted =
                        Observable
                            .FromEventPattern<FileSystemEventArgs>(updateInProgressFileSystemWatcher, "Deleted")
                            .Select(fun e -> e.EventArgs)
                            .Subscribe(OnGraceUpdateInProgressDeleted)

                    // Use only the read-only validated status captured before callback infrastructure was created.
                    graceStatus <- initializedStatus
                    updateGraceStatusDirectoryIds graceStatus

                    do!
                        initializeLocalStatusRevisionBeforeArtifactCallbacks
                            (fun () -> Grace.CLI.LocalStateDb.readLocalStatusRevision operationalConfiguration.GraceStatusFile)
                            (fun () ->
                                task {
                                    // Create the inter-process communication file.
                                    do! publishStartupCatchUpPendingStatus graceStatus graceStatusDirectoryIds updateGraceWatchInterprocessFile

                                    // Enable the FileSystemWatcher only after the durable local-status revision is established.
                                    rootDirectoryFileSystemWatcher.EnableRaisingEvents <- true
                                    updateInProgressFileSystemWatcher.EnableRaisingEvents <- true
                                })
                            (fun reason -> requestGraceWatchExplicitResync reason)

                    let timerTimeSpan = TimeSpan.FromSeconds(1.0)

                    logToAnsiConsole Colors.Verbose $"The change processor timer will tick every {timerTimeSpan.TotalSeconds:F1} seconds."

                    // Open a SignalR connection to the server.
                    let server, signalRUrl = resolveWatchServer ()
                    logToConsole $"signalRUrl: {signalRUrl}."

                    match! getSignalRAccessToken () with
                    | Error message -> raise (InvalidOperationException(message))
                    | Ok _ -> ()

                    use signalRConnection = (signalRConnectionBuilder signalRUrl cancellationToken).Build()

                    let libraryRegistration =
                        LibraryWatch.Registration(
                            (fun () -> signalRConnection.State = HubConnectionState.Connected),
                            (fun () -> signalRConnection.InvokeAsync("RegisterLibraryContent", operationalConfiguration.RepositoryId, cancellationToken)),
                            requestLibraryWake
                        )

                    // Library work for each timer tick. A failure here is recorded and retried; it never stops Watch.
                    let libraryWatchPorts: LibraryWatch.Ports =
                        {
                            Now = fun () -> DateTime.UtcNow
                            ReadStatus = fun () -> LibrarySynchronization.status cachedOperationalConfiguration
                            EnsureRegistered = libraryRegistration.EnsureRegistered
                            Classify = fun () -> classifyLibraryObservations cachedOperationalConfiguration libraryObservedPaths cancellationToken :> Task
                            Run = fun () -> LibrarySynchronization.runFromWatch cachedOperationalConfiguration (getCorrelationId parseResult) cancellationToken
                            ReadCatalog = fun () -> LibrarySynchronization.catalog cachedOperationalConfiguration (getCorrelationId parseResult)
                            ReadHealth =
                                fun () ->
                                    Grace.CLI.LibraryLocalState.readHealth
                                        cachedOperationalConfiguration.GraceStatusFile
                                        cachedOperationalConfiguration.RepositoryId
                            RecordFailure =
                                fun failure ->
                                    Grace.CLI.LibraryLocalState.recordFailure
                                        cachedOperationalConfiguration.GraceStatusFile
                                        cachedOperationalConfiguration.RepositoryId
                                        failure
                            ClearFailure =
                                fun sources ->
                                    Grace.CLI.LibraryLocalState.clearFailure
                                        cachedOperationalConfiguration.GraceStatusFile
                                        cachedOperationalConfiguration.RepositoryId
                                        sources
                            Log = fun message -> logToAnsiConsole Colors.Error message
                        }

                    let catalogRefresh = LibraryWatch.CatalogRefresh(operationalConfiguration.RepositoryId, requestLibraryWake)

                    use notifyLibraryCatalog = signalRConnection.On<RepositoryId>("NotifyLibraryCatalogChanged", (fun id -> catalogRefresh.Changed(id)))

                    use notifyLibraryContent =
                        signalRConnection.On<Grace.Types.Library.LibraryContentAvailable>(
                            "NotifyLibraryContentAvailable",
                            fun payload -> recordLibraryWake operationalConfiguration.RepositoryId payload
                        )

                    use refreshSignalRSubscriptions =
                        registerSignalRSubscriptionRefresh (fun () ->
                            refreshSignalRSubscriptionsForActiveConnection (fun () -> registerCurrentSignalRParentBranch signalRConnection cancellationToken))

                    use notifyRepository =
                        signalRConnection.On<RepositoryId, ReferenceId>(
                            "NotifyRepository",
                            fun repositoryId referenceId ->
                                (task { logToAnsiConsole Colors.Highlighted $"ReferenceId {referenceId} was created in repository {repositoryId}." }) :> Task
                        )

                    use serverToClient =
                        signalRConnection.On<string>(
                            "ServerToClientMessage",
                            (fun message -> logToAnsiConsole Colors.Important $"From Grace Server: {message}")
                        )

                    use notifyParentBranchUpdated =
                        signalRConnection.On<RepositoryId, BranchId>(
                            "NotifyParentBranchUpdated",
                            fun repositoryId branchId ->
                                handleParentBranchUpdated
                                    (fun () -> signalRConnection.ConnectionId)
                                    Branch.GetParentBranch
                                    (registerParentOnConnection signalRConnection)
                                    cancellationToken
                                    repositoryId
                                    branchId
                                :> Task
                        )

                    use notifyAutomationEvent =
                        signalRConnection.On<AutomationEventEnvelope>(
                            "NotifyAutomationEvent",
                            fun envelope ->
                                (handleSignalRAutomationEvent
                                    readGraceStatusFile
                                    (fun configuration currentStatus ->
                                        task {
                                            let referenceId = ReferenceId.NewGuid()

                                            let rebase completed =
                                                Branch.rebaseHandlerWithCompletion
                                                    completed
                                                    (automaticRebaseIds configuration (getCorrelationId parseResult))
                                                    currentStatus
                                                    referenceId

                                            let! result =
                                                completion.Run(
                                                    rebase,
                                                    (fun () -> requestRegisteredCurrentBranchReplay completion cancellationToken),
                                                    cancellationToken
                                                )

                                            if result <> 0 then
                                                logToAnsiConsole
                                                    Colors.Error
                                                    "Automatic rebase failed. Watch will continue without retrying this notification."
                                        })
                                    envelope)
                                :> Task
                        )

                    use notifyCurrentBranchReference =
                        signalRConnection.On<CurrentBranchReferenceNotification>(
                            "NotifyCurrentBranchReference",
                            fun _payload ->
                                (handleCurrentBranchReferenceNotification (fun wake -> replayCurrentBranchReferenceEvents wake cancellationToken)) :> Task
                        )

                    use notifyOnSave =
                        signalRConnection.On<BranchName, BranchName, BranchId, ReferenceId>(
                            "NotifyOnSave",
                            fun branchName parentBranchName parentBranchId referenceId ->
                                (task {
                                    logToAnsiConsole
                                        Colors.Highlighted
                                        $"Branch {branchName} with parent branch {parentBranchName} has a new save; referenceId: {referenceId}."
                                })
                                :> Task
                        )

                    use notifyOnCheckpoint =
                        signalRConnection.On<BranchName, BranchName, BranchId, ReferenceId>(
                            "NotifyOnCheckpoint",
                            fun branchName parentBranchName parentBranchId referenceId ->
                                (task {
                                    logToAnsiConsole
                                        Colors.Highlighted
                                        $"Branch {branchName} with parent branch {parentBranchName} has a new checkpoint; referenceId: {referenceId}."
                                })
                                :> Task
                        )

                    use notifyOnCommit =
                        signalRConnection.On<BranchName, BranchName, BranchId, ReferenceId>(
                            "NotifyOnCommit",
                            fun branchName parentBranchName parentBranchId referenceId ->
                                (task {
                                    logToAnsiConsole
                                        Colors.Highlighted
                                        $"Branch {branchName} with parent branch {parentBranchName} has a new commit; referenceId: {referenceId}."
                                })
                                :> Task
                        )

                    // The registrations of a lost connection are gone, so its registration generation ends with it.
                    signalRConnection.add_Closed (fun ex ->
                        task {
                            invalidateSignalRRegistrationForConnectionLoss () |> ignore

                            logToAnsiConsole Colors.Error (signalRConnectionClosedMessage ex)
                        })

                    signalRConnection.add_Reconnecting (fun ex ->
                        task {
                            invalidateSignalRRegistrationForConnectionLoss () |> ignore

                            logToAnsiConsole Colors.Important (signalRConnectionReconnectingMessage ex)
                        })

                    signalRConnection.add_Reconnected (fun connectionId ->
                        task {
                            libraryRegistration.Reconnected()

                            logToAnsiConsole Colors.Important $"SignalR connection reconnected: {connectionId}."

                            let! _ =
                                completeSignalRReconnectWithReplay
                                    (fun () ->
                                        let registered =
                                            refreshSignalRSubscriptionsForActiveConnection (fun () ->
                                                registerCurrentSignalRParentBranch signalRConnection cancellationToken)

                                        // Cover the gap before group registration, even if registration failed.
                                        catalogRefresh.Reconnected()
                                        registered)
                                    (fun () -> replayAfterCompletedBranchRegistration (fun wake -> replayCurrentBranchReferenceEvents wake cancellationToken))

                            ()
                        })

                    do! signalRConnection.StartAsync(cancellationToken)

                    match! registerCurrentSignalRParentBranch signalRConnection cancellationToken with
                    | Ok _ -> ()
                    | Error error ->
                        logToAnsiConsole Colors.Error $"Failed to retrieve branch metadata. Cannot connect to SignalR Hub."

                        logToAnsiConsole Colors.Error (error.ToString())

                    let! startupRecovery = recoverStartupWatchJournalAfterReconciliation graceStatus

                    if startupRecovery.CompatibleReplayRows.Length > 0 then
                        logToAnsiConsole Colors.Verbose $"Grace Watch recovered startup journal rows before scanning for offline differences."

                    // Check for changes that occurred while not running.
                    logToAnsiConsole Colors.Verbose $"Scanning for differences."

                    let! startupScan =
                        if isGraceWatchScanLegal (currentGraceWatchRuntimeMode ()) then
                            withRebaseExclusion (fun () ->
                                withWorkingTreeCapture (Error "Rebase has not finished updating the working directory.") (fun () ->
                                    tryScanForDifferencesWithWatchIgnoreSnapshot graceStatus))
                        else
                            logToAnsiConsole Colors.Verbose $"Grace Watch skipped startup scan while runtime mode is {currentGraceWatchRuntimeMode ()}."

                            Task.FromResult(Error "startup working-tree scan is not legal in the current Watch runtime mode")

                    match startupScan with
                    | Ok differences ->
                        setLastScanForDifferencesSuccessfulForWatchTests true

                        if differences |> Seq.isEmpty then
                            logToAnsiConsole Colors.Verbose $"Already up-to-date."
                        else
                            logToAnsiConsole Colors.Verbose $"Found {differences.Count} differences."

                        for difference in differences do
                            queueStartupDifferenceForWatch difference
                    | Error error ->
                        setLastScanForDifferencesSuccessfulForWatchTests false
                        requestGraceWatchExplicitResync "startup working-tree scan did not complete with the active Watch ignore snapshot"

                        logToAnsiConsole Colors.Error "Grace Watch kept startup non-incremental because the working-tree scan did not complete successfully."
                        logToAnsiConsole Colors.Error $"Grace Watch startup scan failure: {error}"

                    // Process any changes that occurred while not running.
                    let! startupLibraryCatalog = readStartupLibraryCatalog cachedOperationalConfiguration (getCorrelationId parseResult)

                    if startupLibraryCatalog <> libraryCatalog then
                        widenWatchLibraryExclusion startupLibraryCatalog.Libraries

                    let mutable libraryWatchState = LibraryWatch.initialState DateTime.UtcNow startupLibraryCatalog

                    graceStatus <- GraceStatus.Default

                    do!
                        task {
                            adoptSavedConfigurationVersion ()
                            use _ = holdConfigurationVersionForWatchStatus ()
                            do! withRebaseExclusion processChangedFiles

                            do!
                                completeStartupRecoveryIfPendingWorkDrainedWithReplay
                                    readGraceStatusFile
                                    updateGraceWatchInterprocessFile
                                    processChangedFiles
                                    (fun () -> replayAfterCompletedBranchRegistration (fun wake -> replayCurrentBranchReferenceEvents wake cancellationToken))
                        }

                    // Create a timer to process the file changes detected by the FileSystemWatcher.
                    // This timer is the reason that there's a delay in stopping `grace watch`.
                    logToAnsiConsole Colors.Verbose $"Starting timer."
                    use periodicTimer = new PeriodicTimer(timerTimeSpan)
                    let! tick = periodicTimer.WaitForNextTickAsync()
                    let mutable previousGC = getCurrentInstant ()
                    let mutable ticked = true

                    while ticked && not (cancellationToken.IsCancellationRequested) do
                        let observedLibraryPaths = LibraryWatch.hasNewObservation libraryObservedPaths libraryWatchState
                        let libraryWoke = takeLibraryWake ()
                        let previousLibraryCatalog = libraryWatchState.Catalog

                        let! nextLibraryWatchState =
                            LibraryWatch.tick libraryWatchPorts cancellationToken observedLibraryPaths libraryWoke (catalogRefresh.BeforeTick libraryWatchState)

                        libraryWatchState <- nextLibraryWatchState

                        if libraryWatchState.Catalog <> previousLibraryCatalog then
                            widenWatchLibraryExclusion libraryWatchState.Catalog.Libraries

                        // This tick's sync run may have switched the copy to a catalog with an added Library, and
                        // downloaded into it, before Watch's own catalog read sees the addition. Exclude every root sync
                        // selected before version control looks at this tick's changes. Widening is a no-op when
                        // nothing is new, and a failed read leaves the next catalog refresh to catch up.
                        let selectedLibraries =
                            try
                                Grace.CLI.LibraryLocalState.readRepository cachedOperationalConfiguration.GraceStatusFile operationalConfiguration.RepositoryId
                                |> Option.map (fun selected -> selected.Catalog.Libraries)
                                |> Option.defaultValue Array.empty
                            with _ ->
                                Array.empty

                        widenWatchLibraryExclusion selectedLibraries

                        do!
                            task {
                                adoptSavedConfigurationVersion ()
                                use _ = holdConfigurationVersionForWatchStatus ()

                                do!
                                    runWatchTimerLocalRecoveryPass
                                        (fun () ->
                                            task {
                                                do!
                                                    processLocalStatusRevisionCheck
                                                        (fun () -> Grace.CLI.LocalStateDb.readLocalStatusRevision operationalConfiguration.GraceStatusFile)
                                                        recordGraceStatusRefreshObservation
                                                        requestGraceWatchExplicitResync

                                                // Grace Status may have changed from branch switch, or other commands.
                                                if graceStatusHasChanged then
                                                    let refreshGeneration = currentGraceStatusRefreshGeneration ()
                                                    let! updatedGraceStatus = readGraceStatusFile ()

                                                    do! publishGraceStatusRefreshSnapshot refreshGeneration updatedGraceStatus updateGraceWatchInterprocessFile
                                            })
                                        readGraceStatusFile
                                        updateGraceWatchInterprocessFile
                                        processChangedFiles
                                        hasPendingWatchWork
                                        isGraceWatchResyncPending
                                        (fun wake -> replayCurrentBranchReferenceEvents wake cancellationToken)
                            }

                        let! tick = periodicTimer.WaitForNextTickAsync()
                        ticked <- tick

                        // About once a minute, do a full GC to be kind with our memory usage. This is for looks, not for function.
                        //
                        // In .NET, when a computer has lots of available memory, and there's no memory pressure signal from the OS, GC doesn't happen much, if at all.
                        //   With no memory pressure, `grace watch` wouldn't bother releasing its unused heap after handling events like saves and auto-rebases.
                        //   Seeing that kind of memory usage could lead to uninformed people saying things like, "OMG, `grace watch` takes up so much memory!"
                        //   Actually, `grace watch` only grabs a lot of memory at the moment of processing events. As soon as we're done, we want to release that
                        //   memory back to the OS, that means forcing a full GC.
                        //
                        // Because of DATAS (see https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/datas), it may take more than one GC.Collect()
                        //   call to fully compact the heap (and that's OK). If we weren't being so aggressive about memory usage, we would just let DATAS compute
                        //   a close-to-optimal heap size on its own over time.
                        if previousGC < getCurrentInstant().Minus(Duration.FromMinutes(1.0)) then
                            //let memoryBeforeGC = Process.GetCurrentProcess().WorkingSet64
                            GC.Collect(2, GCCollectionMode.Forced, blocking = true, compacting = true)
                            //logToAnsiConsole Colors.Verbose $"Memory before GC: {memoryBeforeGC:N0}; after: {Process.GetCurrentProcess().WorkingSet64:N0}."
                            previousGC <- getCurrentInstant ()

                    setGraceWatchRuntimeMode GraceWatchRuntimeMode.Stopping

                    if parseResult |> json then
                        return renderJsonResult parseResult server
                    else
                        return 0
                with
                | WatchCommandExit exitCode -> return exitCode
                | :? HttpRequestException as httpEx when
                    httpEx.StatusCode.HasValue
                    && httpEx.StatusCode.Value = HttpStatusCode.Unauthorized
                    ->
                    let message =
                        $"SignalR negotiation failed with 401 Unauthorized. Run `grace authenticate login` or set {Constants.EnvironmentVariables.GraceToken}, then retry `grace watch`."

                    if parseResult |> json then
                        return renderJsonError parseResult message
                    else
                        logToAnsiConsole Colors.Error message
                        return -1
                | :? InvalidOperationException as invalidOperationException when
                    invalidOperationException.Message.Contains("access token", StringComparison.OrdinalIgnoreCase)
                    ->
                    if parseResult |> json then
                        return renderJsonError parseResult invalidOperationException.Message
                    else
                        logToAnsiConsole Colors.Error $"{Markup.Escape(invalidOperationException.Message)}"
                        return -1
                | ex ->
                    //let exceptionMarkup = Markup.Escape($"{ExceptionResponse.Create ex}").Replace("\\\\", @"\").Replace("\r\n", Environment.NewLine)
                    //logToAnsiConsole Colors.Error $"{exceptionMarkup}"
                    if parseResult |> json then
                        return renderJsonError parseResult $"{ExceptionResponse.Create ex}"
                    else
                        let exceptionSettings = ExceptionSettings(Format = ExceptionFormats.Default)
                        // Need to fill in some exception styles here.
                        AnsiConsole.WriteException(ex, exceptionSettings)
                        return -1
            }

    let Build =
        let watchCommand =
            new Command("watch", Description = "Watches your repo for changes, and uploads new versions of your files.")
            |> addOption Options.check

        watchCommand.Aliases.Add("w")
        watchCommand.Action <- Watch()
        watchCommand
