namespace Grace.CLI

open Microsoft.Extensions
open FSharp.Collections
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared.Client.Configuration
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Services
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open NodaTime
open Spectre.Console
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Parsing
open System.Diagnostics
open System.Globalization
open System.IO
open System.IO.Enumeration
open System.Linq
open System.Reflection
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks
open System.Threading
open Grace.Shared.Parameters
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.Storage
open Grace.Types.Branch
open Grace.Types.Reference

/// Groups the services command parser, handlers, and output helpers.
module Services =

    let mutable lockObject = new Lock()

    /// Freezes every configured input that selects a CLI command's server, repository tree, or local-state database.
    type internal OperationalConfigurationSnapshot =
        {
            OwnerId: OwnerId
            OwnerName: OwnerName
            OrganizationId: OrganizationId
            OrganizationName: OrganizationName
            RepositoryId: RepositoryId
            RepositoryName: RepositoryName
            BranchId: BranchId
            BranchName: BranchName
            ObjectStorageProvider: ObjectStorageProvider
            ServerUri: string
            ConfigurationPath: string
            RootDirectory: string
            GraceDirectory: string
            GraceStatusFile: string
            GraceFileIgnoreEntries: string array
            GraceDirectoryIgnoreEntries: string array
        }

    /// Canonicalizes the configured HTTP endpoint used by operational snapshot comparisons.
    let private canonicalOperationalServerUri (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps -> uri.AbsoluteUri.TrimEnd('/')
        | _ -> invalidOp $"Grace requires an absolute HTTP or HTTPS server URI: {value}"

    /// Copies mutable Grace configuration into the immutable shape used across command trust boundaries.
    let private operationalConfigurationSnapshot configurationPath (configuration: GraceConfiguration) =
        {
            OwnerId = configuration.OwnerId
            OwnerName = configuration.OwnerName
            OrganizationId = configuration.OrganizationId
            OrganizationName = configuration.OrganizationName
            RepositoryId = configuration.RepositoryId
            RepositoryName = configuration.RepositoryName
            BranchId = configuration.BranchId
            BranchName = configuration.BranchName
            ObjectStorageProvider = configuration.ObjectStorageProvider
            ServerUri = canonicalOperationalServerUri configuration.ServerUri
            ConfigurationPath = Path.GetFullPath(configurationPath)
            RootDirectory = Path.GetFullPath(configuration.RootDirectory)
            GraceDirectory = Path.GetFullPath(configuration.GraceDirectory)
            GraceStatusFile = Path.GetFullPath(configuration.GraceStatusFile)
            GraceFileIgnoreEntries = Array.copy configuration.GraceFileIgnoreEntries
            GraceDirectoryIgnoreEntries = Array.copy configuration.GraceDirectoryIgnoreEntries
        }

    /// Compares operational snapshots with platform path semantics and exact server/configuration semantics.
    let private operationalConfigurationSnapshotsMatch expected actual =
        let pathComparison =
            if OperatingSystem.IsWindows() then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal

        let samePath left right = String.Equals(left, right, pathComparison)

        actual.OwnerId = expected.OwnerId
        && actual.OwnerName = expected.OwnerName
        && actual.OrganizationId = expected.OrganizationId
        && actual.OrganizationName = expected.OrganizationName
        && actual.RepositoryId = expected.RepositoryId
        && actual.RepositoryName = expected.RepositoryName
        && actual.BranchId = expected.BranchId
        && actual.BranchName = expected.BranchName
        && actual.ObjectStorageProvider = expected.ObjectStorageProvider
        && String.Equals(actual.ServerUri, expected.ServerUri, StringComparison.Ordinal)
        && samePath actual.ConfigurationPath expected.ConfigurationPath
        && samePath actual.RootDirectory expected.RootDirectory
        && samePath actual.GraceDirectory expected.GraceDirectory
        && samePath actual.GraceStatusFile expected.GraceStatusFile
        && actual.GraceFileIgnoreEntries.Length = expected.GraceFileIgnoreEntries.Length
        && Array.forall2 (=) actual.GraceFileIgnoreEntries expected.GraceFileIgnoreEntries
        && actual.GraceDirectoryIgnoreEntries.Length = expected.GraceDirectoryIgnoreEntries.Length
        && Array.forall2 (=) actual.GraceDirectoryIgnoreEntries expected.GraceDirectoryIgnoreEntries

    /// Captures persisted operational configuration only after it agrees with the already-loaded process configuration.
    let internal captureOperationalConfigurationSnapshot commandName (cached: GraceConfiguration) =
        let cachedConfigurationPath = Path.Combine(cached.ConfigurationDirectory, Constants.GraceConfigFileName)
        let cachedSnapshot = operationalConfigurationSnapshot cachedConfigurationPath cached

        let persistedSnapshot =
            match tryInspectCurrentDirectoryConfiguration () with
            | Ok inspection -> operationalConfigurationSnapshot inspection.Path inspection.Configuration
            | Error error -> invalidOp $"Grace {commandName} could not read persisted repository configuration: {error}"

        if not (operationalConfigurationSnapshotsMatch cachedSnapshot persistedSnapshot) then
            invalidOp $"Grace {commandName} cached and persisted repository configuration do not match."

        persistedSnapshot

    /// Revalidates cached and freshly persisted inputs against the exact operational snapshot accepted at command entry.
    let internal requireOperationalConfigurationSnapshotCurrent commandName (cached: GraceConfiguration) expected =
        let cachedConfigurationPath = Path.Combine(cached.ConfigurationDirectory, Constants.GraceConfigFileName)
        let cachedCandidate = operationalConfigurationSnapshot cachedConfigurationPath cached

        let persistedCandidate =
            match tryInspectCurrentDirectoryConfiguration () with
            | Ok inspection -> operationalConfigurationSnapshot inspection.Path inspection.Configuration
            | Error error -> invalidOp $"Grace {commandName} could not reread persisted repository configuration: {error}"

        if
            not (operationalConfigurationSnapshotsMatch expected cachedCandidate)
            || not (operationalConfigurationSnapshotsMatch expected persistedCandidate)
        then
            invalidOp $"Grace {commandName} operational repository configuration changed after validation."

    /// Utility method to write to the console using color.
    let logToAnsiConsole (color: string) message =
        lock lockObject (fun () ->
            AnsiConsole.MarkupLine $"[{color}]{getCurrentInstantExtended ()} {Environment.CurrentManagedThreadId:X2} {Markup.Escape(message)}[/]")

    /// Where the current command gathers errors about single files, or null when they print to the console as they happen.
    let private fileErrorsForOperation = AsyncLocal<ConcurrentQueue<string>>()

    /// Gathers errors about single files into `errors` instead of printing them, for the lifetime of a single command operation.
    let collectFileErrors (errors: ConcurrentQueue<string>) =
        let previous = fileErrorsForOperation.Value
        fileErrorsForOperation.Value <- errors

        { new IDisposable with
            member _.Dispose() = fileErrorsForOperation.Value <- previous
        }

    /// Adds `summary` to the errors the current command gathers, or prints `consoleLines` when it gathers none. A failed Save also uses this.
    let private reportFileError (summary: string) (consoleLines: string list) =
        match fileErrorsForOperation.Value with
        | null ->
            for line in consoleLines do
                logToAnsiConsole Colors.Error line
        | errors -> errors.Enqueue(summary)

    /// Runs a step that fails when it can't read a working file. If the command gathers file errors, the failure joins them and
    /// `stopOnFileErrors` reports them all in the command's own words. Otherwise the step's own exception reaches the caller.
    let internal stopOnFailedRead (stopOnFileErrors: unit -> unit) (step: unit -> Task<'T>) =
        task {
            try
                return! step ()
            with :? IOException as ex ->
                match fileErrorsForOperation.Value with
                | null -> ()
                | errors -> errors.Enqueue(ex.Message)

                stopOnFileErrors ()
                return raise ex
        }

    /// A cache of paths that we've already decided to ignore or not.
    let private shouldIgnoreCache = ConcurrentDictionary<FilePath, bool>()

    /// Clears process-local `.graceignore` decisions after repository configuration changes.
    let clearShouldIgnoreCache () = shouldIgnoreCache.Clear()

    let private librariesForOperation = AsyncLocal<string array>()

    /// Applies one remote repository root-policy snapshot to local path decisions for the lifetime of a single command operation.
    let beginLibraryPolicy (libraries: string array) =
        let previous = librariesForOperation.Value
        librariesForOperation.Value <- if isNull libraries then Array.empty else Array.copy libraries
        clearShouldIgnoreCache ()

        { new IDisposable with
            member _.Dispose() =
                librariesForOperation.Value <- previous
                clearShouldIgnoreCache ()
        }

    /// Returns the Libraries supplied by the current remote command without persisting local participation state.
    let internal currentLibraries () =
        let libraries = librariesForOperation.Value
        if isNull libraries then Array.empty else libraries

    /// Identifies the Repository whose Library roots the CLI needs.
    type private CatalogParameters = Grace.Shared.Parameters.Library.GetLibraryCatalogParameters

    let private catalogForCommand = AsyncLocal<(CatalogParameters -> Task<string array>) option>()

    /// Reads the Repository's Library roots. A failed read must never authorize an ordinary scan.
    let internal readLibraryCatalog (parameters: Grace.Shared.Parameters.Library.GetLibraryCatalogParameters) =
        task {
            match! Grace.SDK.Libraries.GetCatalog parameters with
            | Ok result when
                (match Guid.TryParse parameters.RepositoryId with
                 | true, id -> id <> Guid.Empty && id <> result.ReturnValue.RepositoryId
                 | _ -> false)
                ->
                return invalidOp "The Library catalog belongs to a different Repository."
            | Ok result when isNull result.ReturnValue.Libraries -> return invalidOp "The Library catalog did not include a Library list."
            | Ok result -> return result.ReturnValue.Libraries
            | Error error -> return raise (InvalidOperationException($"Error retrieving Library policy: {error.Error}"))
        }

    /// Shares the first catalog request for each Repository across all steps of one CLI invocation.
    let internal beginLibraryCatalog (read: Grace.Shared.Parameters.Library.GetLibraryCatalogParameters -> Task<string array>) =
        let previous = catalogForCommand.Value
        let requests = ConcurrentDictionary<string * string * string, Lazy<Task<string array>>>()

        /// Names identify selectors for which the command has no ID yet.
        let load (parameters: CatalogParameters) =
            let selector id name = if String.IsNullOrWhiteSpace id || id = string Guid.Empty then name else id

            let key =
                selector parameters.OwnerId parameters.OwnerName,
                selector parameters.OrganizationId parameters.OrganizationName,
                selector parameters.RepositoryId parameters.RepositoryName

            requests.GetOrAdd(key, fun _ -> lazy (read parameters)).Value

        catalogForCommand.Value <- Some load

        { new IDisposable with
            member _.Dispose() = catalogForCommand.Value <- previous
        }

    /// Uses the same catalog for explicit command selectors and working-tree operations.
    let internal getCurrentLibraries ownerId ownerName organizationId organizationName repositoryId repositoryName correlationId =
        let parameters =
            CatalogParameters(
                OwnerId = string ownerId,
                OwnerName = string ownerName,
                OrganizationId = string organizationId,
                OrganizationName = string organizationName,
                RepositoryId = string repositoryId,
                RepositoryName = string repositoryName,
                CorrelationId = correlationId
            )

        let read = defaultArg catalogForCommand.Value readLibraryCatalog
        read parameters

    // This section is "borrowed" from Common.CLI.fs, because Services.CLI.fs comes before Common.CLI.fs in the build order.

    /// Checks if the output format from the command line is a specific format.
    let private isOutputFormat (outputFormat: string) (parseResult: ParseResult) =
        if parseResult.ToString().IndexOf($"<{outputFormat}>", StringComparison.InvariantCultureIgnoreCase) > 0 then
            true
        else if outputFormat = "Normal" then
            true
        else
            false

    /// Names the compact runtime state advertised by the Grace Watch IPC status file.
    type GraceWatchRuntimeMode =
        /// Grace Watch has claimed startup ownership but has not published a usable status snapshot yet.
        | StartingUp = 0
        /// Grace Watch has a usable root snapshot and can serve incremental status shortcuts.
        | HealthyIncremental = 1
        /// Grace Watch is rebuilding trusted state before incremental shortcuts can be used.
        | Resynchronizing = 2
        /// Grace Watch has stopped accepting incremental shortcuts until an explicit resume or resync occurs.
        | Suspended = 3
        /// Grace Watch is shutting down and should not be treated as a live incremental source.
        | Stopping = 4

    /// Checks whether the repository root resolves differently-cased names to the same file.
    let private detectWatchRootPathCaseInsensitiveLookup (rootDirectory: string) =
        let mutable probePath = String.Empty
        let mutable alternateProbePath = String.Empty

        try
            try
                let probeDirectory = Path.Combine(rootDirectory, Constants.GraceConfigDirectory)

                Directory.CreateDirectory(probeDirectory) |> ignore

                let probeName = $"grace-watch-root-case-probe-{Guid.NewGuid():N}"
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

    let mutable private watchRootPathCaseInsensitiveLookup = detectWatchRootPathCaseInsensitiveLookup

    /// Chooses the root path identity comparison used when trusting Watch IPC snapshots.
    let private watchRootPathComparisonForRepository rootDirectory =
        if watchRootPathCaseInsensitiveLookup rootDirectory then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    /// Compares normalized repository root paths using the supplied repository path identity semantics.
    let internal watchRootDirectoriesMatchWithComparison comparison persistedRootDirectory currentRootDirectory =
        let normalizeRootDirectory (rootDirectory: string) =
            Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

        String.Equals(normalizeRootDirectory persistedRootDirectory, normalizeRootDirectory currentRootDirectory, comparison)

    /// Installs root path case lookup behavior used by Watch IPC identity tests.
    let internal setWatchRootPathCaseInsensitiveLookupForTests detector = watchRootPathCaseInsensitiveLookup <- detector

    /// Restores the production root path case lookup behavior after Watch IPC identity tests.
    let internal resetWatchRootPathCaseInsensitiveLookupForTests () = watchRootPathCaseInsensitiveLookup <- detectWatchRootPathCaseInsensitiveLookup

    /// GraceWatchStatus defines the schema for the inter-process communication (IPC) file that lets Grace know if `grace watch` is already running.
    ///
    /// It's written by `grace watch`. It holds everything required to allow other instances of Grace to skip checking current status.
    [<Struct>]
    type GraceWatchStatus =
        {
            UpdatedAt: Instant
            IsStartupClaim: bool
            RepositoryId: RepositoryId
            RepositoryName: RepositoryName
            BranchId: BranchId
            BranchName: BranchName
            /// The saved configuration that was current before Grace Status was read for this snapshot.
            ConfigurationVersionId: Guid
            RootDirectory: string
            HasPendingWatchWork: bool
            IsWorkingTreeClean: bool
            RootDirectoryId: DirectoryVersionId
            RootDirectorySha256Hash: Sha256Hash
            RootDirectoryBlake3Hash: Blake3Hash
            LastFileUploadInstant: Instant
            LastDirectoryVersionInstant: Instant
            DirectoryIds: HashSet<DirectoryVersionId>
        }

        /// Reports whether this status has the root identity fields required for trusted incremental consumers.
        member private this.HasUsableRootSnapshot =
            this.RootDirectoryId <> Guid.Empty
            && not (String.IsNullOrWhiteSpace($"{this.RootDirectorySha256Hash}"))
            && not (String.IsNullOrWhiteSpace($"{this.RootDirectoryBlake3Hash}"))

        /// Reports whether this status has at least one directory identity for current-state comparisons.
        member private this.HasDirectoryIndexSnapshot = not (isNull this.DirectoryIds) && this.DirectoryIds.Count > 0

        /// Reports whether this status is recent enough to represent a live Watch process.
        member private this.IsFreshSnapshot = this.UpdatedAt > getCurrentInstant().Minus(Duration.FromMinutes(5.0))

        /// Identifies the current Grace Watch runtime mode without introducing a larger state hierarchy.
        member this.Mode =
            if this.IsStartupClaim then
                GraceWatchRuntimeMode.StartingUp
            elif this.HasUsableRootSnapshot && this.HasDirectoryIndexSnapshot then
                GraceWatchRuntimeMode.HealthyIncremental
            else
                GraceWatchRuntimeMode.Resynchronizing

        /// Lists compact safety facts that command and agent consumers can inspect before trusting the status snapshot.
        member this.SafetyFlags =
            let isStartupClaim = this.IsStartupClaim
            let hasUsableRootSnapshot = this.HasUsableRootSnapshot
            let hasDirectoryIndexSnapshot = this.HasDirectoryIndexSnapshot
            let isFreshSnapshot = this.IsFreshSnapshot
            let mode = this.Mode

            let hasPendingWatchWork = this.HasPendingWatchWork || not this.IsWorkingTreeClean

            let isTrustedCleanSnapshot =
                mode = GraceWatchRuntimeMode.HealthyIncremental
                && isFreshSnapshot
                && not isStartupClaim
                && hasUsableRootSnapshot
                && hasDirectoryIndexSnapshot
                && not hasPendingWatchWork

            let isLiveDirtySnapshot =
                mode = GraceWatchRuntimeMode.HealthyIncremental
                && isFreshSnapshot
                && not isStartupClaim
                && hasUsableRootSnapshot
                && hasDirectoryIndexSnapshot
                && hasPendingWatchWork

            [|
                if isStartupClaim then
                    "startupClaim"

                if not isFreshSnapshot then
                    "staleStatus"

                if hasPendingWatchWork then "pendingWatchWork"
                elif isTrustedCleanSnapshot then "cleanWorkingTree"
                else "noQueuedWatchWork"

                if hasUsableRootSnapshot then "usableRoot" else "missingRoot"

                if hasDirectoryIndexSnapshot then "directoryIndex" else "missingDirectoryIndex"

                if isTrustedCleanSnapshot then "incrementalSafe"
                elif isLiveDirtySnapshot then "pendingStatusApply"
                else "requiresExplicitResync"
            |]

        /// Defines the empty Grace Watch status used before a live status snapshot is available.
        static member Default =
            {
                UpdatedAt = Instant.MinValue
                IsStartupClaim = false
                RepositoryId = RepositoryId.Empty
                RepositoryName = RepositoryName String.Empty
                BranchId = BranchId.Empty
                BranchName = BranchName String.Empty
                ConfigurationVersionId = Guid.Empty
                RootDirectory = String.Empty
                HasPendingWatchWork = false
                IsWorkingTreeClean = true
                RootDirectoryId = Guid.Empty
                RootDirectorySha256Hash = Sha256Hash String.Empty
                RootDirectoryBlake3Hash = Blake3Hash String.Empty
                LastFileUploadInstant = Instant.MinValue
                LastDirectoryVersionInstant = Instant.MinValue
                DirectoryIds = HashSet<DirectoryVersionId>()
            }

    /// Mirrors GraceWatchStatus for IPC writes while adding compact runtime fields that older readers can ignore.
    type private GraceWatchStatusContract =
        {
            UpdatedAt: Instant
            IsStartupClaim: bool
            RepositoryId: RepositoryId
            RepositoryName: RepositoryName
            BranchId: BranchId
            BranchName: BranchName
            /// The saved configuration that was current before Grace Status was read for this snapshot.
            ConfigurationVersionId: Guid
            RootDirectory: string
            HasPendingWatchWork: bool
            IsWorkingTreeClean: bool
            RootDirectoryId: DirectoryVersionId
            RootDirectorySha256Hash: Sha256Hash
            RootDirectoryBlake3Hash: Blake3Hash
            LastFileUploadInstant: Instant
            LastDirectoryVersionInstant: Instant
            DirectoryIds: HashSet<DirectoryVersionId>
            Mode: GraceWatchRuntimeMode option
            SafetyFlags: string array
        }

    /// Describes the Watch IPC snapshot without requiring it to be trusted for incremental status shortcuts.
    type GraceWatchStatusInspection =
        {
            Exists: bool
            Status: GraceWatchStatus option
            PersistedMode: GraceWatchRuntimeMode option
            SafetyFlags: string array
            ReadError: string option
            /// True when a running Watch held its lock just before the status was read.
            WatchIsRunning: bool
        }

        /// Reports the best runtime mode available from persisted IPC metadata or derived status facts.
        member this.EffectiveMode =
            match this.PersistedMode, this.Status with
            | Some mode, _ -> Some mode
            | None, Some status -> Some status.Mode
            | None, None -> None

        /// Reports whether the IPC heartbeat is recent enough to represent a live Watch process.
        member this.IsFresh =
            match this.Status with
            | Some status -> status.UpdatedAt > getCurrentInstant().Minus(Duration.FromMinutes(5.0))
            | None -> false

        /// Reports whether the IPC snapshot belongs to the current repository identity before trust checks.
        member this.HasCurrentRepositoryIdentity =
            match this.Status, this.EffectiveMode with
            | Some status, Some _ ->
                let current = Current()

                let rootDirectoryMatchesCurrent =
                    if String.IsNullOrWhiteSpace(status.RootDirectory) then
                        false
                    else
                        try
                            watchRootDirectoriesMatchWithComparison
                                (watchRootPathComparisonForRepository current.RootDirectory)
                                status.RootDirectory
                                current.RootDirectory
                        with _ ->
                            false

                let repositoryIdentityMatches =
                    if status.RepositoryId <> RepositoryId.Empty then
                        status.RepositoryId = current.RepositoryId
                    else
                        not (String.IsNullOrWhiteSpace(string status.RepositoryName))
                        && String.Equals(string status.RepositoryName, current.RepositoryName, StringComparison.OrdinalIgnoreCase)

                let branchIdentityMatches =
                    if status.BranchId <> BranchId.Empty then
                        status.BranchId = current.BranchId
                    else
                        not (String.IsNullOrWhiteSpace(string status.BranchName))
                        && String.Equals(string status.BranchName, current.BranchName, StringComparison.OrdinalIgnoreCase)

                repositoryIdentityMatches
                && branchIdentityMatches
                && rootDirectoryMatchesCurrent
            | _ -> false

        /// Reports whether a recovery snapshot came from a same-branch legacy Watch writer without root identity fields.
        member private this.HasLegacyLiveWatchStateIdentity =
            match this.Status with
            | Some status ->
                String.IsNullOrWhiteSpace(status.RootDirectory)
                && status.RepositoryId = RepositoryId.Empty
                && String.IsNullOrWhiteSpace(string status.RepositoryName)
                && status.BranchId = BranchId.Empty
                && String.IsNullOrWhiteSpace(string status.BranchName)
            | None -> false

        /// Reports whether live Watch state has enough persisted identity to be preserved by another command.
        member this.HasCurrentLiveWatchStateIdentity =
            match this.Status, this.EffectiveMode with
            | Some _, Some effectiveMode ->
                this.HasCurrentRepositoryIdentity
                || (effectiveMode <> GraceWatchRuntimeMode.HealthyIncremental
                    && this.HasLegacyLiveWatchStateIdentity)
            | _ -> false

        /// Reports whether the status belongs to a running Watch and to the configuration this process selected.
        member this.IsFromCurrentWatchAndConfiguration =
            this.Status
            |> Option.exists (fun status -> WatchSession.mayUseStatus this.WatchIsRunning (Current().ConfigurationVersionId) status.ConfigurationVersionId)

        /// Reports whether the status is fresh, healthy, and clean for the current repository. It does not check the Watch lock
        /// or the configuration version, so callers must add the check that fits them.
        member private this.IsHealthyAndClean =
            match this.Status, this.EffectiveMode with
            | Some status, Some GraceWatchRuntimeMode.HealthyIncremental ->
                this.IsFresh
                && not status.IsStartupClaim
                && status.Mode = GraceWatchRuntimeMode.HealthyIncremental
                && status.IsWorkingTreeClean
                && not status.HasPendingWatchWork
                && this.HasCurrentRepositoryIdentity
            | _ -> false

        /// Reports whether the IPC snapshot can serve trusted incremental shortcuts.
        member this.IsUsable = this.IsHealthyAndClean && this.IsFromCurrentWatchAndConfiguration

        /// Reports whether the running Watch can confirm its own clean status. Only Watch may use this. It accepts a
        /// configuration without a version, which IsUsable refuses.
        member this.IsConfirmedByWatch =
            this.IsHealthyAndClean
            && this.Status
               |> Option.exists (fun status ->
                   WatchSession.mayConfirmOwnStatus this.WatchIsRunning (Current().ConfigurationVersionId) status.ConfigurationVersionId)

        /// Reports whether a fresh Watch process appears to own the IPC file even when shortcuts are unavailable.
        member this.IsLiveProcess =
            this.Exists
            && this.IsFresh
            && this.Status.IsSome
            && this.EffectiveMode <> Some GraceWatchRuntimeMode.Stopping

    /// Reports whether a compact Watch safety flag must be recomputed from a fresh heartbeat before consumers trust it.
    let private isRawGraceWatchSafetyFlagLivenessSensitive safetyFlag =
        String.Equals(safetyFlag, "incrementalSafe", StringComparison.Ordinal)
        || String.Equals(safetyFlag, "cleanWorkingTree", StringComparison.Ordinal)
        || String.Equals(safetyFlag, "pendingStatusApply", StringComparison.Ordinal)

    /// Reports whether a compact Watch safety flag would let a command skip local status verification.
    let private isCleanShortcutSafetyFlag safetyFlag =
        String.Equals(safetyFlag, "incrementalSafe", StringComparison.Ordinal)
        || String.Equals(safetyFlag, "cleanWorkingTree", StringComparison.Ordinal)

    /// Reports whether a compact Watch safety flag depends on current-repository identity validation.
    let private isIdentitySensitiveSafetyFlag safetyFlag =
        isCleanShortcutSafetyFlag safetyFlag
        || String.Equals(safetyFlag, "pendingStatusApply", StringComparison.Ordinal)

    /// Reports whether a compact Watch safety flag should be kept after inspection trust checks.
    let private isAllowedInspectedSafetyFlag isCurrentRepositoryLiveDirtySnapshot hasCurrentRepositoryIdentity safetyFlag =
        if isCleanShortcutSafetyFlag safetyFlag then
            false
        elif String.Equals(safetyFlag, "pendingStatusApply", StringComparison.Ordinal) then
            isCurrentRepositoryLiveDirtySnapshot
        elif hasCurrentRepositoryIdentity then
            true
        else
            not (isIdentitySensitiveSafetyFlag safetyFlag)

    /// Removes liveness-sensitive safety claims from persisted IPC JSON so raw readers never trust a dead Watch process.
    let private safetyFlagsForGraceWatchStatusContract persistedModeOverride (status: GraceWatchStatus) =
        let safetyFlags =
            status.SafetyFlags
            |> Array.filter (isRawGraceWatchSafetyFlagLivenessSensitive >> not)

        match persistedModeOverride with
        | Some GraceWatchRuntimeMode.Suspended
        | Some GraceWatchRuntimeMode.Resynchronizing
        | Some GraceWatchRuntimeMode.Stopping ->
            let nonIncrementalFlags =
                if
                    safetyFlags
                    |> Array.exists (fun safetyFlag -> String.Equals(safetyFlag, "pendingWatchWork", StringComparison.Ordinal))
                then
                    [| "requiresExplicitResync" |]
                else
                    [| "noQueuedWatchWork"; "requiresExplicitResync" |]

            safetyFlags |> Array.append nonIncrementalFlags |> Array.distinct
        | _ -> safetyFlags

    /// Removes clean shortcut claims from inspected IPC when current repository identity makes the snapshot unusable.
    let private safetyFlagsForGraceWatchStatusInspection (inspection: GraceWatchStatusInspection) =
        if inspection.IsUsable then
            inspection.SafetyFlags
        else
            let isCurrentRepositoryLiveDirtySnapshot =
                match inspection.Status, inspection.EffectiveMode with
                | Some status, Some GraceWatchRuntimeMode.HealthyIncremental ->
                    inspection.IsFresh
                    && not status.IsStartupClaim
                    && status.Mode = GraceWatchRuntimeMode.HealthyIncremental
                    && inspection.HasCurrentRepositoryIdentity
                    && (status.HasPendingWatchWork || not status.IsWorkingTreeClean)
                | _ -> false

            let safetyFlags =
                inspection.SafetyFlags
                |> Array.filter (isAllowedInspectedSafetyFlag isCurrentRepositoryLiveDirtySnapshot inspection.HasCurrentRepositoryIdentity)

            if
                safetyFlags
                |> Array.exists (fun safetyFlag -> String.Equals(safetyFlag, "requiresExplicitResync", StringComparison.Ordinal))
            then
                safetyFlags
            elif isCurrentRepositoryLiveDirtySnapshot then
                safetyFlags
            else
                [| yield! safetyFlags; "requiresExplicitResync" |] |> Array.distinct

    /// Selects only durable compact modes for persisted IPC JSON so liveness must be derived from the raw status data.
    let private modeForGraceWatchStatusContract (status: GraceWatchStatus) =
        match status.Mode with
        | GraceWatchRuntimeMode.StartingUp
        | GraceWatchRuntimeMode.HealthyIncremental
        | GraceWatchRuntimeMode.Resynchronizing
        | GraceWatchRuntimeMode.Stopping -> None
        | mode -> Some mode

    /// Reports whether Grace Watch may perform a full working-tree scan in the supplied runtime mode.
    let isGraceWatchScanLegal mode =
        match mode with
        | GraceWatchRuntimeMode.StartingUp
        | GraceWatchRuntimeMode.Resynchronizing -> true
        | GraceWatchRuntimeMode.HealthyIncremental
        | GraceWatchRuntimeMode.Suspended
        | GraceWatchRuntimeMode.Stopping
        | _ -> false

    /// Reports whether Grace Watch may record filesystem observations for later incremental application.
    let isGraceWatchObservationCaptureLegal mode =
        match mode with
        | GraceWatchRuntimeMode.StartingUp
        | GraceWatchRuntimeMode.HealthyIncremental
        | GraceWatchRuntimeMode.Resynchronizing -> true
        | GraceWatchRuntimeMode.Suspended
        | GraceWatchRuntimeMode.Stopping
        | _ -> false

    /// Reports whether Grace Watch may apply normal event-derived observations to Grace Status and branch history.
    let isGraceWatchObservationApplicationLegal mode =
        match mode with
        | GraceWatchRuntimeMode.HealthyIncremental -> true
        | GraceWatchRuntimeMode.StartingUp
        | GraceWatchRuntimeMode.Resynchronizing
        | GraceWatchRuntimeMode.Suspended
        | GraceWatchRuntimeMode.Stopping
        | _ -> false

    /// Names the reason Watch either should or should not materialize a same-branch remote Reference.
    type LatestCurrentBranchReferenceDecisionReason =
        /// No supplied Reference notification applies to the requested repository, branch, and eligible Reference types.
        | NoApplicableReference = 0
        /// The latest applicable Reference does not include the remote root identity required for safe materialization.
        | ReferenceRootIdentityUnavailable = 1
        /// The local Watch status is unavailable, so remote materialization cannot proceed from a trusted boundary.
        | LocalStatusUnavailable = 2
        /// The local Watch status belongs to a different repository or branch than the chosen Reference.
        | LocalStatusIdentityMismatch = 3
        /// The local Watch status is not a clean healthy-incremental snapshot.
        | LocalStatusRequiresResync = 4
        /// The remote Reference already matches the local root identity, so materialization would be a no-op.
        | SameRoot = 5
        /// The remote Reference is the latest eligible current-branch Reference and differs from the local root.
        | RemoteMaterializationRequired = 6
        /// The supplied Reference notification did not include a concrete Reference id.
        | ReferenceIdUnavailable = 7
        /// The current BranchDto no longer names the notification Reference as the latest eligible materialization input.
        | StaleLatestReference = 8

    /// Carries the Watch decision for the latest applicable current-branch Reference notification.
    type LatestCurrentBranchReferenceDecision =
        {
            NeedsMaterialization: bool
            Reason: LatestCurrentBranchReferenceDecisionReason
            Reference: CurrentBranchReferenceNotification option
        }

        /// Defines the deterministic no-reference decision used when all candidates are stale or unsupported.
        static member NoApplicableReference =
            { NeedsMaterialization = false; Reason = LatestCurrentBranchReferenceDecisionReason.NoApplicableReference; Reference = None }

        /// Defines a rejected notification decision with the rejected payload preserved for diagnostics.
        static member Rejected(reason, payload) = { NeedsMaterialization = false; Reason = reason; Reference = Some payload }

    /// Reports whether a current-branch Reference notification has enough root identity for a deterministic decision.
    let private currentBranchReferenceHasRootIdentity (payload: CurrentBranchReferenceNotification) =
        payload.DirectoryId <> DirectoryVersionId.Empty
        && not (String.IsNullOrWhiteSpace($"{payload.Sha256Hash}"))
        && not (String.IsNullOrWhiteSpace($"{payload.Blake3Hash}"))

    /// Reports whether a current-branch Reference notification applies to this Watch repository and branch.
    let private currentBranchReferenceAppliesToWatch repositoryId branchId (payload: CurrentBranchReferenceNotification) =
        payload.RepositoryId = repositoryId
        && payload.BranchId = branchId
        && CurrentBranchReferenceNotification.IsEligibleReferenceType payload.ReferenceType

    /// Reports whether a remote Reference has the exact root identity already held by the local Watch status.
    let internal currentBranchReferenceMatchesLocalRoot (status: GraceWatchStatus) (payload: CurrentBranchReferenceNotification) =
        status.RootDirectoryId = payload.DirectoryId
        && status.RootDirectorySha256Hash = payload.Sha256Hash
        && status.RootDirectoryBlake3Hash = payload.Blake3Hash

    /// Selects the latest eligible overall Reference, falling back to typed materializable slots when overall latest is ineligible.
    let internal tryLatestEligibleCurrentBranchReference (branchDto: Grace.Types.Branch.BranchDto) =
        let isEligible (referenceDto: ReferenceDto) =
            referenceDto.ReferenceId <> ReferenceId.Empty
            && CurrentBranchReferenceNotification.IsEligibleReferenceType referenceDto.ReferenceType

        if isEligible branchDto.LatestReference then
            Some branchDto.LatestReference
        else
            [| branchDto.LatestSave; branchDto.LatestCheckpoint; branchDto.LatestCommit |]
            |> Array.filter isEligible
            |> Array.sortByDescending (fun referenceDto -> referenceDto.UpdatedAt |> Option.defaultValue referenceDto.CreatedAt)
            |> Array.tryHead

    /// Reports whether the current BranchDto still names the notification as the latest eligible materialization input.
    let private currentBranchNotificationMatchesLatestEligibleReference (branchDto: Grace.Types.Branch.BranchDto) payload =
        tryLatestEligibleCurrentBranchReference branchDto
        |> Option.exists (fun latestEligibleReference -> latestEligibleReference.ReferenceId = payload.ReferenceId)

    /// Applies the non-latest safety checks that an already accepted mailbox request must repeat before mutation.
    let private decideAcceptedCurrentBranchReferenceMaterialization
        repositoryId
        branchId
        (localStatus: GraceWatchStatus option)
        (payload: CurrentBranchReferenceNotification)
        =
        match localStatus with
        | None -> LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.LocalStatusUnavailable, payload)
        | Some status when status.RepositoryId <> repositoryId || status.BranchId <> branchId ->
            LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.LocalStatusIdentityMismatch, payload)
        | Some status when
            status.SafetyFlags
            |> Array.exists (fun safetyFlag -> String.Equals(safetyFlag, "incrementalSafe", StringComparison.Ordinal))
            |> not
            ->
            LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.LocalStatusRequiresResync, payload)
        | Some status when currentBranchReferenceMatchesLocalRoot status payload ->
            LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.SameRoot, payload)
        | Some _ -> { NeedsMaterialization = true; Reason = LatestCurrentBranchReferenceDecisionReason.RemoteMaterializationRequired; Reference = Some payload }

    /// Rejects current-branch notifications that cannot safely wake same-branch materialization.
    let currentBranchReferenceProtocolValidationDecision repositoryId branchId (payload: CurrentBranchReferenceNotification) =
        if not (currentBranchReferenceAppliesToWatch repositoryId branchId payload) then
            Some LatestCurrentBranchReferenceDecision.NoApplicableReference
        elif payload.ReferenceId = ReferenceId.Empty then
            Some(LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.ReferenceIdUnavailable, payload))
        elif not (currentBranchReferenceHasRootIdentity payload) then
            Some(LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.ReferenceRootIdentityUnavailable, payload))
        else
            None

    /// Rechecks concrete Reference identity and current Watch root evidence for an already accepted mailbox Reference.
    let revalidateAcceptedCurrentBranchReferenceMaterialization
        repositoryId
        branchId
        (localStatus: GraceWatchStatus option)
        (payload: CurrentBranchReferenceNotification)
        =
        match currentBranchReferenceProtocolValidationDecision repositoryId branchId payload with
        | Some decision -> decision
        | None ->
            match localStatus with
            | Some status when status.RepositoryId <> repositoryId || status.BranchId <> branchId ->
                LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.LocalStatusIdentityMismatch, payload)
            | Some status when currentBranchReferenceMatchesLocalRoot status payload ->
                LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.SameRoot, payload)
            | _ -> { NeedsMaterialization = true; Reason = LatestCurrentBranchReferenceDecisionReason.RemoteMaterializationRequired; Reference = Some payload }

    /// Chooses whether the latest eligible BranchDto current-branch Reference requires remote materialization.
    let decideLatestCurrentBranchReferenceMaterialization
        repositoryId
        branchId
        (localStatus: GraceWatchStatus option)
        (branchDto: Grace.Types.Branch.BranchDto)
        (payload: CurrentBranchReferenceNotification)
        =
        match currentBranchReferenceProtocolValidationDecision repositoryId branchId payload with
        | Some decision -> decision
        | None ->
            if not (currentBranchNotificationMatchesLatestEligibleReference branchDto payload) then
                LatestCurrentBranchReferenceDecision.Rejected(LatestCurrentBranchReferenceDecisionReason.StaleLatestReference, payload)
            else
                decideAcceptedCurrentBranchReferenceMaterialization repositoryId branchId localStatus payload

    /// Converts the in-memory Watch status model to the IPC JSON contract written for commands and agents.
    let private toGraceWatchStatusContractWithPersistedMode persistedModeOverride (status: GraceWatchStatus) =
        {
            UpdatedAt = status.UpdatedAt
            IsStartupClaim = status.IsStartupClaim
            RepositoryId = status.RepositoryId
            RepositoryName = status.RepositoryName
            BranchId = status.BranchId
            BranchName = status.BranchName
            ConfigurationVersionId = status.ConfigurationVersionId
            RootDirectory = status.RootDirectory
            HasPendingWatchWork = status.HasPendingWatchWork
            IsWorkingTreeClean = status.IsWorkingTreeClean
            RootDirectoryId = status.RootDirectoryId
            RootDirectorySha256Hash = status.RootDirectorySha256Hash
            RootDirectoryBlake3Hash = status.RootDirectoryBlake3Hash
            LastFileUploadInstant = status.LastFileUploadInstant
            LastDirectoryVersionInstant = status.LastDirectoryVersionInstant
            DirectoryIds = status.DirectoryIds
            Mode =
                persistedModeOverride
                |> Option.orElseWith (fun () -> modeForGraceWatchStatusContract status)
            SafetyFlags = safetyFlagsForGraceWatchStatusContract persistedModeOverride status
        }

    /// Converts the in-memory Watch status model without forcing a runtime mode into IPC JSON.
    let private toGraceWatchStatusContract status = toGraceWatchStatusContractWithPersistedMode None status

    /// Writes the compact Watch IPC JSON contract to the already-open status stream.
    let private writeGraceWatchStatusContractToStream fileStream graceWatchStatus = serializeAsync fileStream (toGraceWatchStatusContract graceWatchStatus)

    /// Writes the compact Watch IPC JSON contract while preserving a known non-incremental runtime mode.
    let private writeGraceWatchStatusContractWithPersistedModeToStream fileStream mode graceWatchStatus =
        serializeAsync fileStream (toGraceWatchStatusContractWithPersistedMode (Some mode) graceWatchStatus)

    /// Reads the compact persisted Watch runtime mode from IPC JSON written by newer Watch processes.
    let private tryReadGraceWatchPersistedMode (json: string) =
        try
            use document = JsonDocument.Parse(json)
            let mutable modeElement = Unchecked.defaultof<JsonElement>

            if
                document.RootElement.TryGetProperty("Mode", &modeElement)
                && modeElement.ValueKind <> JsonValueKind.Null
                && modeElement.ValueKind <> JsonValueKind.Undefined
            then
                let modeText =
                    if modeElement.ValueKind = System.Text.Json.JsonValueKind.String then
                        modeElement.GetString()
                    else
                        modeElement.GetRawText()

                let mutable parsedMode = Unchecked.defaultof<GraceWatchRuntimeMode>

                if Enum.TryParse<GraceWatchRuntimeMode>(modeText, true, &parsedMode) then
                    Some parsedMode
                else
                    None
            else
                None
        with _ ->
            None

    let mutable graceWatchStatusUpdateTime = Instant.MinValue
    let mutable private graceWatchHasPendingWorkForStatus = 0
    let private graceWatchStatusWriteGate = new SemaphoreSlim(1, 1)
    /// The ConfigurationVersionId in the last Watch status this process wrote.
    let mutable private publishedConfigurationVersionId: Guid option = None

    let private configurationVersionHold = WatchSession.ConfigurationVersionHold()
    let mutable private watchLockOperations = WatchSession.fileLockOperations
    /// The lock this process holds while it runs as `grace watch`. The process keeps it open until it exits.
    let mutable private heldWatchLock: IDisposable option = None

    /// Replaces the lock file operations so tests never open a real Watch lock.
    let internal setWatchLockOperationsForTests operations = watchLockOperations <- operations

    /// Releases the Watch lock. Call this after deleting the status, so a command never sees the lock without a current status.
    let internal releaseGraceWatchLock () =
        heldWatchLock |> Option.iter (fun watchLock -> watchLock.Dispose())

        heldWatchLock <- None

    /// Uses the current ConfigurationVersionId for every Watch status this flow writes, until the result is disposed.
    /// Call it before reading Grace Status.
    let internal holdConfigurationVersionForWatchStatus () = configurationVersionHold.Start(Current().ConfigurationVersionId)

    /// Moves an existing hold to the configuration that Watch just loaded. The caller reads Grace Status again afterward.
    let internal renewHeldConfigurationVersion () = configurationVersionHold.Renew(Current().ConfigurationVersionId)

    /// Lets a running Watch follow a configuration save that kept the same repository, Branch, and root directory.
    /// A save that selected another Branch reaches Watch through the branch transition instead.
    let internal adoptSavedConfigurationVersion () =
        let current = Current()

        match tryInspectCurrentDirectoryConfiguration () with
        | Ok inspection when
            inspection.Configuration.RepositoryId = current.RepositoryId
            && inspection.Configuration.BranchId = current.BranchId
            && inspection.Configuration.RootDirectory = current.RootDirectory
            ->
            current.ConfigurationVersionId <- inspection.Configuration.ConfigurationVersionId
        | _ -> ()

    /// Reports whether the last status this process wrote names an older configuration, so commands no longer use it.
    let internal publishedConfigurationVersionIsOutdated () =
        publishedConfigurationVersionId
        |> Option.exists (fun published -> published <> Current().ConfigurationVersionId)

    let mutable parseResult: ParseResult = null
    let mutable private invocationCorrelationId: CorrelationId option = None

    /// Records whether the next Grace Watch IPC write should advertise unapplied local observations.
    let internal setGraceWatchHasPendingWorkForStatus hasPendingWork =
        Interlocked.Exchange(&graceWatchHasPendingWorkForStatus, (if hasPendingWork then 1 else 0))
        |> ignore

    /// Reads the pending-work fact that is copied into Grace Watch IPC status snapshots.
    let private hasGraceWatchPendingWorkForStatus () = Volatile.Read(&graceWatchHasPendingWorkForStatus) <> 0

    /// Restores fields omitted by Watch IPC snapshots written before the current status identity and clean contract.
    let private normalizeLegacyGraceWatchStatusFields (json: string) =
        try
            let statusNode = JsonNode.Parse(json).AsObject()

            let defaultStatusNode = JsonNode.Parse(serialize GraceWatchStatus.Default).AsObject()

            let mutable addedLegacyField = false

            for defaultProperty in defaultStatusNode do
                if not (statusNode.ContainsKey(defaultProperty.Key)) then
                    statusNode[defaultProperty.Key] <- defaultProperty.Value.DeepClone()
                    addedLegacyField <- true

            if addedLegacyField then
                statusNode.ToJsonString(Constants.JsonSerializerOptions)
            else
                json
        with _ ->
            json

    /// Reads Watch IPC JSON while backfilling fields omitted by legacy Watch writers.
    let private deserializeNormalizedGraceWatchStatus (json: string) = json |> normalizeLegacyGraceWatchStatusFields |> deserialize<GraceWatchStatus>

    /// Coordinates directory version preimage entries behavior for this CLI command path.
    let private directoryVersionPreimageEntries (directories: seq<LocalDirectoryVersion>) (files: seq<LocalFileVersion>) =
        let directoryEntries =
            directories
            |> Seq.map (fun directory ->
                DirectoryVersionPreimageEntry.Directory directory.RelativePath directory.Size directory.Blake3Hash directory.Sha256Hash)

        let fileEntries =
            files
            |> Seq.map (fun file -> DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash)

        Seq.append directoryEntries fileEntries |> Seq.toArray

    /// Checks whether compute directory version hashes is true for the parsed command input.
    let private computeDirectoryVersionHashes relativeDirectoryPath directories files =
        let entries = directoryVersionPreimageEntries directories files

        let sha256Hash = computeSha256ForDirectoryEntries relativeDirectoryPath entries
        let blake3Hash = computeBlake3ForDirectory relativeDirectoryPath entries

        sha256Hash, blake3Hash

    /// Coordinates reset invocation correlation id behavior for this CLI command path.
    let resetInvocationCorrelationId () = invocationCorrelationId <- None

    /// Require the Repository catalog even when a diagnostic runs outside the command dispatcher.
    let internal requireWorkingTreeLibrariesFor (current: GraceConfiguration) =
        match librariesForOperation.Value with
        | null ->
            getCurrentLibraries
                current.OwnerId
                current.OwnerName
                current.OrganizationId
                current.OrganizationName
                current.RepositoryId
                current.RepositoryName
                String.Empty
        | _ -> Task.FromResult(currentLibraries ())

    /// Watch and commands with explicit selectors already supply a snapshot, including an explicitly empty one.
    let internal workingTreeLibrariesFor (current: GraceConfiguration) =
        match catalogForCommand.Value with
        | Some _ -> requireWorkingTreeLibrariesFor current
        | None -> Task.FromResult(currentLibraries ())

    /// Uses the configuration active when the scan starts, after Connect has selected its Repository.
    let internal workingTreeLibraries () = workingTreeLibrariesFor (Current())

    /// Use a projection's visible source until the next edit. The older operand may still contain Library files after that edit.
    let internal workingTreeDiffSource rootId rootHash =
        task {
            let! libraries = workingTreeLibraries ()

            match LocalStateDb.readSwitchSource (Current().GraceStatusFile) rootId with
            | None -> return rootId, rootHash, libraries
            | Some(_, original, sha, _) -> return original, sha, libraries
        }

    /// Reads cli assembly file version from ParseResult, local configuration, or Grace ids.
    let getCliAssemblyFileVersion () =
        let assembly = Assembly.GetExecutingAssembly()

        if String.IsNullOrWhiteSpace assembly.Location then
            $"{assembly.GetName().Version}"
        else
            let fileVersion = FileVersionInfo.GetVersionInfo(assembly.Location).FileVersion

            if String.IsNullOrWhiteSpace fileVersion then
                $"{assembly.GetName().Version}"
            else
                fileVersion

    /// Reads cli client type from ParseResult, local configuration, or Grace ids.
    let getCliClientType () = ClientType.CLI(getCliAssemblyFileVersion ())

    /// Coordinates configure sdk client identity behavior for this CLI command path.
    let configureSdkClientIdentity () = Grace.SDK.ClientIdentity.configure (getCliClientType ())

    // Extension methods for dealing with local file changes.
    /// Adds CLI helper members to an existing Grace type.
    type DirectoryVersion with
        /// Gets the full path for this file in the working directory.
        member this.FullName = Path.Combine(Current().RootDirectory, $"{this.RelativePath}")

    // Extension methods for dealing with local files.
    /// Adds CLI helper members to an existing Grace type.
    type LocalDirectoryVersion with
        /// Gets the full path for this file in the working directory.
        member this.FullName = Path.Combine(Current().RootDirectory, $"{this.RelativePath}")

    /// Gets the local object-cache file name. Rows without BLAKE3 keep the SHA-only name; dual-hash rows
    /// include BLAKE3 so same-path SHA-256 collisions do not overwrite or reuse the wrong local bytes.
    let getLocalObjectCacheFileName (relativePath: RelativePath) (sha256Hash: Sha256Hash) (blake3Hash: Blake3Hash) =
        if String.IsNullOrWhiteSpace(string blake3Hash) then
            getObjectFileName relativePath sha256Hash
        else
            getObjectFileName relativePath (Sha256Hash $"{sha256Hash}_{blake3Hash}")

    // Extension methods for dealing with local files.
    /// Adds CLI helper members to an existing Grace type.
    type LocalFileVersion with
        /// Gets the full path for this file in the working directory.
        member this.FullName = getNativeFilePath (Path.Combine(Current().RootDirectory, $"{this.RelativePath}"))

        /// Gets a FileInfo instance for this local file.
        member this.FileInfo = FileInfo(this.FullName)

        /// Gets the RelativeDirectory for this file.
        member this.RelativeDirectory = Path.GetRelativePath(Current().RootDirectory, this.FileInfo.DirectoryName)

        /// Gets the full name of the object file for this LocalFileVersion.
        member this.FullObjectPath =
            getNativeFilePath (
                Path.Combine(Current().ObjectDirectory, this.RelativePath, getLocalObjectCacheFileName this.RelativePath this.Sha256Hash this.Blake3Hash)
            )

    /// Reads local object cache path for file version from ParseResult, local configuration, or Grace ids.
    let getLocalObjectCachePathForFileVersion (fileVersion: FileVersion) =
        getNativeFilePath (
            Path.Combine(
                Current().ObjectDirectory,
                fileVersion.RelativePath,
                getLocalObjectCacheFileName fileVersion.RelativePath fileVersion.Sha256Hash fileVersion.Blake3Hash
            )
        )

    /// Flag to determine if we should do case-insensitive file name processing on the current platform.
    let ignoreCase = runningOnWindows

    /// Checks a file name already extracted from the candidate path.
    let private fileNameMatchesIgnoreEntry (fileName: string) (graceIgnoreEntry: string) =
        FileSystemName.MatchesSimpleExpression(graceIgnoreEntry, fileName, ignoreCase)

    /// Checks whether a file path matches the parsed `.graceignore` entry.
    let checkIgnoreLineAgainstFile (fileToCheck: FilePath) (graceIgnoreEntry: string) =
        fileNameMatchesIgnoreEntry (Path.GetFileName(fileToCheck)) graceIgnoreEntry

    /// Prepares the three forms of a directory path once for all the rules checked against it.
    let private directoryIgnorePaths (directoryInfoToCheck: DirectoryInfo) =
        let normalizedDirectoryPath =
            if Path.EndsInDirectorySeparator(directoryInfoToCheck.FullName) then
                normalizeFilePath directoryInfoToCheck.FullName
            else
                normalizeFilePath (directoryInfoToCheck.FullName + "/")

        let normalizedDirectoryPathWithoutSeparator = Path.TrimEndingDirectorySeparator(normalizedDirectoryPath)
        struct (normalizedDirectoryPath, normalizedDirectoryPathWithoutSeparator, directoryInfoToCheck.Name)

    /// Checks the full path with and without the final separator, then the directory name.
    let private directoryMatchesIgnoreEntry (struct (path: string, withoutSeparator: string, name: string)) (graceIgnoreEntry: string) =
        FileSystemName.MatchesSimpleExpression(graceIgnoreEntry, path, ignoreCase)
        || FileSystemName.MatchesSimpleExpression(graceIgnoreEntry, withoutSeparator, ignoreCase)
        || FileSystemName.MatchesSimpleExpression(graceIgnoreEntry, name, ignoreCase)

    /// Checks whether a directory path matches the parsed `.graceignore` entry.
    let checkIgnoreLineAgainstDirectory (directoryInfoToCheck: DirectoryInfo) (graceIgnoreEntry: string) =
        directoryMatchesIgnoreEntry (directoryIgnorePaths directoryInfoToCheck) graceIgnoreEntry

    /// Identifies the filesystem shape available when Grace classifies a repository path.
    type RepositoryPathKind =
        /// The path is known to represent a file.
        | FilePath
        /// The path is known to represent a directory.
        | DirectoryPath
        /// The path is missing or its final filesystem shape is not yet known.
        | UnknownPath
        /// The path is a tracked removal or status could not be read, so configured ignores cannot discard reconciliation.
        | RemovalReconciliationPath

    /// Describes the admission outcomes shared by repository scans and Watch callbacks.
    type RepositoryPathClassification =
        /// The path may continue through ordinary repository processing.
        | Eligible
        /// The path is outside the repository, temporary, or matched by configured ignore rules.
        | Ignored
        /// The path is the Grace directory itself or a separator-bounded descendant.
        | GraceInternal
        /// The path is the exact local SQLite database or one of its supported side files.
        | LocalStateArtifact
        /// The path is owned by a configured Library and is excluded from version-controlled content.
        | Library

    /// Supplies the repository identity, ignore snapshot, and platform comparison used for one path decision.
    type RepositoryPathClassifierInput =
        {
            RootDirectory: string
            GraceDirectory: string
            GraceStatusFile: string
            DirectoryIgnoreEntries: string array
            FileIgnoreEntries: string array
            Libraries: string array
            PathComparison: StringComparison
        }

    /// Normalizes a path for boundary-aware repository identity checks.
    let private normalizeRepositoryClassifierPath path = path |> Path.GetFullPath |> Path.TrimEndingDirectorySeparator

    /// Resolves a directory path once and returns a check for whether a normalized path is that directory or a separator-bounded descendant.
    let private isNormalizedPathWithin pathComparison directoryPath =
        let normalizedDirectory = normalizeRepositoryClassifierPath directoryPath

        let directoryPrefix =
            if Path.EndsInDirectorySeparator(normalizedDirectory) then
                normalizedDirectory
            else
                normalizedDirectory + string Path.DirectorySeparatorChar

        fun (normalizedCandidate: string) ->
            String.Equals(normalizedCandidate, normalizedDirectory, pathComparison)
            || normalizedCandidate.StartsWith(directoryPrefix, pathComparison)

    /// Reports whether a path is a directory itself or a separator-bounded descendant under the supplied comparison policy.
    let isPathWithinDirectoryWithComparison pathComparison directoryPath candidatePath =
        isNormalizedPathWithin pathComparison directoryPath (normalizeRepositoryClassifierPath candidatePath)

    /// Matches status entries against the same Library roots as the disk walk, including files missing on disk.
    let internal libraryOwnsRelativePath comparison (libraries: string array) (path: RelativePath) =
        let relative = (string path).Replace('\\', '/')

        libraries
        |> Array.exists (fun library ->
            String.Equals(relative, library, comparison)
            || relative.StartsWith(library + "/", comparison))

    /// Project a validated selection onto the files Switch owns. Rebuild only ancestors of excluded entries.
    let internal excludeSwitchLibraries (selected: GraceStatus) =
        let libraries = currentLibraries ()

        if Array.isEmpty libraries then
            selected
        else
            let comparison =
                if runningOnWindows then
                    StringComparison.OrdinalIgnoreCase
                else
                    StringComparison.Ordinal

            let owned = libraryOwnsRelativePath comparison libraries
            let index = GraceIndex()

            /// Give an altered tree a repeatable local identity so a retry recognizes the same update.
            let rec visit id =
                let directory = selected.Index[id]

                let children =
                    directory.Directories
                    |> Seq.filter (fun child -> not (owned selected.Index[child].RelativePath))
                    |> Seq.map visit
                    |> Seq.toArray

                let files =
                    directory.Files
                    |> Seq.filter (fun file -> not (owned file.RelativePath))
                    |> Seq.toArray

                let local =
                    if
                        files.Length = directory.Files.Count
                        && children.Length = directory.Directories.Count
                        && Array.forall2
                            (fun (child: LocalDirectoryVersion) oldId -> child.DirectoryVersionId = oldId)
                            children
                            (directory.Directories.ToArray())
                    then
                        directory
                    else
                        let sha, blake = computeDirectoryVersionHashes directory.RelativePath children files

                        let identity =
                            System.Text.Encoding.UTF8.GetBytes($"{id:N}/{sha}/{blake}")
                            |> System.Security.Cryptography.SHA256.HashData

                        LocalDirectoryVersion.CreateWithHashes
                            (Guid(identity[0..15]))
                            directory.OwnerId
                            directory.OrganizationId
                            directory.RepositoryId
                            directory.RelativePath
                            sha
                            blake
                            (List<DirectoryVersionId>(children |> Array.map (fun child -> child.DirectoryVersionId)))
                            (List<LocalFileVersion>(files))
                            (files |> Array.sumBy (fun file -> file.Size))
                            directory.LastWriteTimeUtc

                index[local.DirectoryVersionId] <- local
                local

            let root = visit selected.RootDirectoryId

            { selected with
                Index = index
                RootDirectoryId = root.DirectoryVersionId
                RootDirectorySha256Hash = root.Sha256Hash
                RootDirectoryBlake3Hash = root.Blake3Hash
            }

    /// Resolves the configured repository paths once and returns the classifier that uses them, so a tree walk doesn't resolve them again
    /// for every path. Pass `parentIsEligible` only when this classifier already found the candidate's parent directory eligible; the
    /// directory rules then can't match the parent and aren't checked against it again.
    let private createRepositoryPathClassifier (input: RepositoryPathClassifierInput) =
        let normalizedStatusFile = normalizeRepositoryClassifierPath input.GraceStatusFile

        let localStateArtifacts =
            [|
                normalizedStatusFile
                normalizedStatusFile + "-wal"
                normalizedStatusFile + "-shm"
                normalizedStatusFile + "-journal"
            |]

        let isInsideRepository = isNormalizedPathWithin input.PathComparison input.RootDirectory
        let isGraceInternal = isNormalizedPathWithin input.PathComparison input.GraceDirectory

        let isInLibrary =
            input.Libraries
            |> Array.map (fun library ->
                isNormalizedPathWithin input.PathComparison (Path.Combine(input.RootDirectory, library.Replace('/', Path.DirectorySeparatorChar))))

        fun parentIsEligible pathKind candidatePath ->
            let normalizedCandidate = normalizeRepositoryClassifierPath candidatePath

            /// Reuses one set of paths across all rules for this directory.
            let matchesDirectoryRules directory =
                let paths = directoryIgnorePaths directory
                input.DirectoryIgnoreEntries |> Array.exists (directoryMatchesIgnoreEntry paths)

            /// Checks whether configured directory rules match the candidate's parent directory.
            let directoryRulesMatchParent () =
                not parentIsEligible
                && not (Array.isEmpty input.DirectoryIgnoreEntries)
                && (let parent = FileInfo(normalizedCandidate).Directory

                    not (isNull parent) && matchesDirectoryRules parent)

            /// Checks whether configured directory rules match the candidate as a directory.
            let directoryRulesMatchCandidate () =
                not (Array.isEmpty input.DirectoryIgnoreEntries)
                && matchesDirectoryRules (DirectoryInfo(normalizedCandidate))

            /// Extracts the file name only when there are rules, then tries directory rules before file rules.
            let anyRuleMatchesFileName () =
                if
                    Array.isEmpty input.DirectoryIgnoreEntries
                    && Array.isEmpty input.FileIgnoreEntries
                then
                    false
                else
                    let fileName = Path.GetFileName(normalizedCandidate)

                    input.DirectoryIgnoreEntries
                    |> Array.exists (fileNameMatchesIgnoreEntry fileName)
                    || input.FileIgnoreEntries |> Array.exists (fileNameMatchesIgnoreEntry fileName)

            /// Checks the candidate against the configured rules that apply to its kind.
            let matchesConfiguredIgnore () =
                match pathKind with
                | RepositoryPathKind.RemovalReconciliationPath -> false
                | RepositoryPathKind.DirectoryPath -> directoryRulesMatchCandidate ()
                | RepositoryPathKind.FilePath ->
                    normalizedCandidate.EndsWith(".gracetmp", input.PathComparison)
                    || directoryRulesMatchParent ()
                    || anyRuleMatchesFileName ()
                | RepositoryPathKind.UnknownPath ->
                    normalizedCandidate.EndsWith(".gracetmp", input.PathComparison)
                    || directoryRulesMatchParent ()
                    || directoryRulesMatchCandidate ()
                    || anyRuleMatchesFileName ()

            if
                localStateArtifacts
                |> Array.exists (fun artifact -> String.Equals(normalizedCandidate, artifact, input.PathComparison))
            then
                LocalStateArtifact
            elif not (isInsideRepository normalizedCandidate) then
                Ignored
            elif isGraceInternal normalizedCandidate then
                GraceInternal
            elif isInLibrary |> Array.exists (fun isWithin -> isWithin normalizedCandidate) then
                Library
            elif matchesConfiguredIgnore () then
                Ignored
            else
                Eligible

    /// Classifies a normalized repository path before indexing or Watch can perform ordinary side effects.
    let classifyRepositoryPath (input: RepositoryPathClassifierInput) pathKind candidatePath = createRepositoryPathClassifier input false pathKind candidatePath

    /// Builds the live repository classification inputs used by normal indexing, status, and save paths.
    let private currentRepositoryPathClassifierInput () =
        let current = Current()

        {
            RootDirectory = current.RootDirectory
            GraceDirectory = current.GraceDirectory
            GraceStatusFile = current.GraceStatusFile
            DirectoryIgnoreEntries = current.GraceDirectoryIgnoreEntries
            FileIgnoreEntries = current.GraceFileIgnoreEntries
            Libraries = currentLibraries ()
            PathComparison =
                if runningOnWindows then
                    StringComparison.OrdinalIgnoreCase
                else
                    StringComparison.Ordinal
        }

    /// Checks whether a repository file should be skipped by Grace indexing. Callers pass files they found by listing a directory, so this
    /// doesn't ask the file system again whether the path is a directory.
    let shouldIgnoreFile (filePath: FilePath) =
        let mutable shouldIgnore = false
        let wasAlreadyCached = shouldIgnoreCache.TryGetValue(filePath, &shouldIgnore)
        //logToConsole $"In shouldIgnoreFile: filePath: {filePath}; wasAlreadyCached: {wasAlreadyCached}; shouldIgnore: {shouldIgnore}"
        if wasAlreadyCached then
            shouldIgnore
        else
            let shouldIgnoreThisFile =
                classifyRepositoryPath (currentRepositoryPathClassifierInput ()) RepositoryPathKind.FilePath filePath
                <> Eligible


            //logToAnsiConsole Colors.Verbose $"In shouldIgnoreFile: filePath: {filePath}; shouldIgnore: {shouldIgnoreThisFile}"
            shouldIgnoreCache.TryAdd(filePath, shouldIgnoreThisFile) |> ignore

            shouldIgnoreThisFile

    /// Checks whether a repository directory should be skipped by Grace indexing.
    let shouldIgnoreDirectory (directoryPath: string) =
        let mutable shouldIgnore = false
        let wasAlreadyCached = shouldIgnoreCache.TryGetValue(directoryPath, &shouldIgnore)

        if wasAlreadyCached then
            shouldIgnore
        else
            let shouldIgnoreDirectory =
                classifyRepositoryPath (currentRepositoryPathClassifierInput ()) RepositoryPathKind.DirectoryPath directoryPath
                <> Eligible

            shouldIgnoreCache.TryAdd(directoryPath, shouldIgnoreDirectory) |> ignore
            //logToAnsiConsole Colors.Verbose $"In shouldIgnoreDirectory: directoryPath: {directoryPath}; shouldIgnore: {shouldIgnoreDirectory}"
            shouldIgnoreDirectory

    /// Checks whether a repository directory remains eligible for Grace indexing.
    let shouldNotIgnoreDirectory (directoryPath: string) = not <| shouldIgnoreDirectory directoryPath

    /// Watch needs the exact path to retry a failed working-file read without retrying unrelated I/O failures.
    type internal WorkingFileReadException(path: string, message: string, cause: exn) =
        inherit IOException(message, cause)

        /// Describes one file that couldn't be read.
        new(path: string, cause: exn) = WorkingFileReadException(path, $"Error reading {path}: {cause.Message}", cause)

        /// The working file Watch should queue for upload. When several files failed, this is the first, and later passes find the rest.
        member _.FilePath = path

    /// Hash a required file using the path from the caller's working tree. A failed read stops the scan.
    let private readRequiredFileVersionAt (relativePath: RelativePath) (fileInfo: FileInfo) =
        task {
            try
                // Open makes FileInfo read the write time again, and by then the file at this path can be a newer one than the one hashed.
                let lastWriteTimeUtc = fileInfo.LastWriteTimeUtc
                use stream = fileInfo.Open(fileStreamOptionsRead)

                let! isBinary = isBinaryFile stream

                stream.Position <- 0
                let! sha256Hash = computeSha256ForFile stream relativePath

                stream.Position <- 0
                let! fileContentHash = computeBlake3ForFile stream
                let blake3Hash = Blake3Hash $"{fileContentHash}"
                let hashedLength = stream.Position

                return
                    LocalFileVersion.CreateWithHashes
                        relativePath
                        sha256Hash
                        blake3Hash
                        isBinary
                        hashedLength
                        (Instant.FromDateTimeUtc(lastWriteTimeUtc))
                        true
                        lastWriteTimeUtc
            with
            | :? IOException as ex -> return raise (WorkingFileReadException(fileInfo.FullName, ex))
            | :? UnauthorizedAccessException as ex -> return raise (WorkingFileReadException(fileInfo.FullName, ex))
            | ex -> return raise (IOException($"Error reading {fileInfo.FullName}: {ex.Message}", ex))
        }

    /// Ordinary commands resolve the file relative to the active working tree.
    let private readRequiredFileVersion (fileInfo: FileInfo) =
        readRequiredFileVersionAt (Path.GetRelativePath(Current().RootDirectory, fileInfo.FullName)) fileInfo

    /// Watch can defer a file that is missing or busy and try it again on a later pass.
    let createLocalFileVersion (fileInfo: FileInfo) =
        task {
            if fileInfo.Exists then
                try
                    let! version = readRequiredFileVersion fileInfo
                    return Some version
                with ex ->
                    reportFileError
                        ex.Message
                        [
                            $"Exception in createLocalFileVersion for file {fileInfo.FullName}:"
                            $"{ExceptionResponse.Create ex}"
                        ]

                    return None
            else
                return None
        }

    /// Models working tree scan input values passed between the parser and services handlers.
    type WorkingTreeScanInput =
        {
            RootDirectory: string
            GraceDirectory: string
            GraceStatusFile: string
            DirectoryIgnoreEntries: string array
            FileIgnoreEntries: string array
            Libraries: string array
        }

    /// Converts a copied scan snapshot into the shared repository path-classification contract.
    let private repositoryPathClassifierInputForScan pathComparison (scanInput: WorkingTreeScanInput) =
        {
            RootDirectory = scanInput.RootDirectory
            GraceDirectory = scanInput.GraceDirectory
            GraceStatusFile = scanInput.GraceStatusFile
            DirectoryIgnoreEntries = scanInput.DirectoryIgnoreEntries
            FileIgnoreEntries = scanInput.FileIgnoreEntries
            Libraries = scanInput.Libraries
            PathComparison = pathComparison
        }

    /// Lists one eligible directory and returns its eligible files and all of its subdirectories. The listing already says which entries are
    /// directories and when each was written, so nothing is read again for each file.
    let private listWorkingDirectory classify (directoryInfo: DirectoryInfo) =
        let files = List<FileInfo>()
        let subdirectories = List<DirectoryInfo>()

        for entry in directoryInfo.EnumerateFileSystemInfos() do
            match entry with
            | :? DirectoryInfo as subdirectory -> subdirectories.Add(subdirectory)
            | :? FileInfo as file when classify true RepositoryPathKind.FilePath file.FullName = Eligible -> files.Add(file)
            | _ -> ()

        struct (files, subdirectories)

    /// Gets what a directory listing says about a file: its write time, its size, and whether it can be a link. No file is opened. Length throws
    /// for a file deleted during the listing, so that file gets a size no recorded file has.
    let private listedFileState (file: FileInfo) =
        let size = if file.Exists then file.Length else -1L
        struct (file.LastWriteTimeUtc, size, file.Attributes.HasFlag FileAttributes.ReparsePoint)

    /// Says whether a scan must hash a file to know if it changed. An equal write time and size mean it is unchanged, except for a link: editing
    /// the file it points to changes neither. A link whose file is gone or can't be reached has nothing to hash.
    let private mustHashFile
        rootDirectory
        (relativePath: RelativePath)
        (struct (lastWriteTimeUtc: DateTime, size: int64, canBeLink: bool))
        knownLastWriteTimeUtc
        knownSize
        =
        if lastWriteTimeUtc <> knownLastWriteTimeUtc then
            true
        elif canBeLink then
            try
                match File.ResolveLinkTarget(Path.Combine(rootDirectory, relativePath), returnFinalTarget = true) with
                | null -> size <> knownSize
                | linkedFile -> linkedFile.Exists
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false
        else
            size <> knownSize

    /// Reads the write times and file sizes of eligible working-tree entries for a copied scan snapshot, one directory at a time and parents first.
    let private getWorkingDirectoryWriteTimesForScan pathComparison (scanInput: WorkingTreeScanInput) =
        let classify = createRepositoryPathClassifier (repositoryPathClassifierInputForScan pathComparison scanInput)
        let localWriteTimes = Dictionary<FileSystemEntryType * RelativePath, struct (DateTime * int64 * bool)>()

        /// Gets an entry's RelativePath under the scanned root.
        let relativePath (entry: FileSystemInfo) = RelativePath(normalizeFilePath (Path.GetRelativePath(scanInput.RootDirectory, entry.FullName)))

        /// Records an eligible directory and its files, then does the same for its subdirectories.
        let rec collect (directoryInfo: DirectoryInfo) =
            if classify false RepositoryPathKind.DirectoryPath directoryInfo.FullName = Eligible then
                localWriteTimes[(FileSystemEntryType.Directory, relativePath directoryInfo)] <- struct (directoryInfo.LastWriteTimeUtc, 0L, false)
                let struct (files, subdirectories) = listWorkingDirectory classify directoryInfo

                for file in files do
                    localWriteTimes[(FileSystemEntryType.File, relativePath file)] <- listedFileState file

                for subdirectory in subdirectories do
                    collect subdirectory

        collect (DirectoryInfo(scanInput.RootDirectory))
        localWriteTimes

    /// Evaluates has file content changed against parsed options and command state.
    let private hasFileContentChanged existingSha256Hash existingBlake3Hash (newFileVersion: LocalFileVersion) =
        newFileVersion.Sha256Hash <> existingSha256Hash
        || (existingBlake3Hash <> Blake3Hash String.Empty
            && newFileVersion.Blake3Hash <> existingBlake3Hash)

    /// Switching away can leave an untracked parent on disk solely to hold a nested Library.
    let private onlyHoldsLibraries comparison (libraries: string array) (entries: seq<FileSystemEntryType * RelativePath>) kind (path: RelativePath) =
        let parent (candidate: string) =
            libraries
            |> Array.exists (fun root -> root.StartsWith(candidate + "/", comparison))

        kind = FileSystemEntryType.Directory
        && parent path
        && not (
            entries
            |> Seq.exists (fun (entryKind, child) ->
                child.StartsWith(path + "/", comparison)
                && (entryKind.IsFile || not (parent child)))
        )

    /// Let a test change disk after enumeration without racing another scan or changing its listing.
    let private afterCopiedScanListing = AsyncLocal<Action>()

    /// Restore the previous callback when the caller finishes its Watch or Rebase operation.
    let internal afterCopiedScanListingForTests (callback: unit -> unit) =
        let previous = afterCopiedScanListing.Value
        afterCopiedScanListing.Value <- Action(callback)

        { new IDisposable with
            member _.Dispose() = afterCopiedScanListing.Value <- previous
        }

    /// Scans a copied working-tree snapshot using the caller's repository path-identity comparison.
    let scanWorkingTreeForDifferencesReadOnlyWithComparison pathComparison (scanInput: WorkingTreeScanInput) (previousGraceStatus: GraceStatus) =
        task {
            try
                let lookupCache = Dictionary<FileSystemEntryType * RelativePath, DateTime * int64 * Sha256Hash * Blake3Hash>()

                for kvp in previousGraceStatus.Index do
                    let directoryVersion = kvp.Value

                    lookupCache.TryAdd(
                        (FileSystemEntryType.Directory, directoryVersion.RelativePath),
                        (directoryVersion.LastWriteTimeUtc, 0L, directoryVersion.Sha256Hash, Blake3Hash String.Empty)
                    )
                    |> ignore

                    for file in directoryVersion.Files do
                        lookupCache.TryAdd((FileSystemEntryType.File, file.RelativePath), (file.LastWriteTimeUtc, file.Size, file.Sha256Hash, file.Blake3Hash))
                        |> ignore

                let localWriteTimes = getWorkingDirectoryWriteTimesForScan pathComparison scanInput
                let afterListing = afterCopiedScanListing.Value

                if not (isNull afterListing) then
                    afterListing.Invoke()

                let differences = List<FileSystemDifference>()

                for kvp in localWriteTimes do
                    let fileSystemEntryType, relativePath = kvp.Key

                    if not (lookupCache.ContainsKey((fileSystemEntryType, relativePath))) then
                        if not (onlyHoldsLibraries pathComparison scanInput.Libraries localWriteTimes.Keys fileSystemEntryType relativePath) then
                            differences.Add(FileSystemDifference.Create Add fileSystemEntryType relativePath)
                    elif fileSystemEntryType.IsFile then
                        let knownLastWriteTimeUtc, knownSize, existingSha256Hash, existingBlake3Hash = lookupCache[(fileSystemEntryType, relativePath)]

                        if mustHashFile scanInput.RootDirectory relativePath kvp.Value knownLastWriteTimeUtc knownSize then
                            let fileInfo = FileInfo(Path.Combine(scanInput.RootDirectory, relativePath))
                            // The deletion pass still sees this path in the listing. Never skip a failed read here.
                            let! fileVersion = readRequiredFileVersionAt relativePath fileInfo

                            if hasFileContentChanged existingSha256Hash existingBlake3Hash fileVersion then
                                differences.Add(FileSystemDifference.Create Change fileSystemEntryType relativePath)

                for kvp in lookupCache do
                    let fileSystemEntryType, relativePath = kvp.Key

                    if
                        not (localWriteTimes.ContainsKey((fileSystemEntryType, relativePath)))
                        && not (libraryOwnsRelativePath pathComparison scanInput.Libraries relativePath)
                    then
                        differences.Add(FileSystemDifference.Create Delete fileSystemEntryType relativePath)

                return Ok differences
            with ex ->
                return Error ex.Message
        }

    /// Scans a copied working-tree snapshot using the current platform's default path comparison.
    let scanWorkingTreeForDifferencesReadOnly (scanInput: WorkingTreeScanInput) (previousGraceStatus: GraceStatus) =
        let pathComparison =
            if runningOnWindows then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal

        scanWorkingTreeForDifferencesReadOnlyWithComparison pathComparison scanInput previousGraceStatus

    /// Gets the LocalDirectoryVersion for the root directory of the repository from GraceStatus.
    let getRootDirectoryVersion (graceStatus: GraceStatus) =
        graceStatus.Index.Values.FirstOrDefault(
            (fun localDirectoryVersion -> localDirectoryVersion.RelativePath = Constants.RootDirectoryPath),
            LocalDirectoryVersion.Default
        )

    /// Checks whether sync grace status root directory hash is true for the parsed command input.
    let syncGraceStatusRootDirectoryHash (graceStatus: GraceStatus) =
        let rootDirectoryVersion = getRootDirectoryVersion graceStatus

        if rootDirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
            graceStatus
        else
            { graceStatus with
                RootDirectoryId = rootDirectoryVersion.DirectoryVersionId
                RootDirectorySha256Hash = rootDirectoryVersion.Sha256Hash
                RootDirectoryBlake3Hash = rootDirectoryVersion.Blake3Hash
            }

    let mutable private lastScanForDifferencesSucceeded = true

    /// Only Watch's resync uses this flag. Command scans fail the awaiting task directly.
    let internal wasLastScanForDifferencesSuccessful () = lastScanForDifferencesSucceeded

    /// Records the result of Watch's scan with its own ignore snapshot.
    let internal setLastScanForDifferencesSuccessfulForWatchTests succeeded = lastScanForDifferencesSucceeded <- succeeded

    /// Preserves the old test reset hook after working-tree scans moved to fresh per-scan write-time maps.
    let internal clearWorkingDirectoryWriteTimesForWatchRescan () = ()

    /// Gets a dictionary of local paths and what the directory listing says about each: write time, file size, and whether it can be a link.
    let getWorkingDirectoryWriteTimes (directoryInfo: DirectoryInfo) =
        let classifierInput = currentRepositoryPathClassifierInput ()
        let classify = createRepositoryPathClassifier classifierInput
        let localWriteTimes = ConcurrentDictionary<FileSystemEntryType * RelativePath, struct (DateTime * int64 * bool)>()

        /// Gets an entry's RelativePath under the repository root.
        let relativePath (entry: FileSystemInfo) = RelativePath(normalizeFilePath (Path.GetRelativePath(classifierInput.RootDirectory, entry.FullName)))

        /// Adds non-ignored working-tree entries to the current scan's write-time map.
        let rec addWorkingDirectoryWriteTimes (directoryInfo: DirectoryInfo) =
            if classify false RepositoryPathKind.DirectoryPath directoryInfo.FullName = Eligible then
                localWriteTimes[(FileSystemEntryType.Directory, relativePath directoryInfo)] <- struct (directoryInfo.LastWriteTimeUtc, 0L, false)

                try
                    let struct (files, subdirectories) = listWorkingDirectory classify directoryInfo

                    for file in files do
                        localWriteTimes[(FileSystemEntryType.File, relativePath file)] <- listedFileState file

                    Parallel.ForEach(subdirectories, Constants.ParallelOptions, addWorkingDirectoryWriteTimes)
                    |> ignore
                with
                | :? AggregateException as ex -> raise (ex.Flatten())
                | ex -> raise (IOException($"Error scanning {directoryInfo.FullName}: {ex.Message}", ex))

        addWorkingDirectoryWriteTimes directoryInfo
        localWriteTimes

    /// Reads local state db path from ParseResult, local configuration, or Grace ids.
    let private getLocalStateDbPath () = Current().GraceStatusFile

    /// Reads only GraceStatus meta fields (no index).
    let readGraceStatusMeta () =
        task {
            let! meta = LocalStateDb.readStatusMeta (getLocalStateDbPath ())

            return
                { GraceStatus.Default with
                    RootDirectoryId = meta.RootDirectoryId
                    RootDirectorySha256Hash = meta.RootDirectorySha256Hash
                    RootDirectoryBlake3Hash = meta.RootDirectoryBlake3Hash
                    LastSuccessfulFileUpload = meta.LastSuccessfulFileUpload
                    LastSuccessfulDirectoryVersionUpload = meta.LastSuccessfulDirectoryVersionUpload
                }
        }

    /// Reads the full GraceStatus snapshot including the index.
    let readGraceStatusSnapshot () = LocalStateDb.readStatusSnapshot (getLocalStateDbPath ())

    /// Retrieves the Grace status snapshot.
    let readGraceStatusFile () = readGraceStatusSnapshot ()

    /// Writes the full Grace status snapshot to disk.
    let writeGraceStatusFile (graceStatus: GraceStatus) = LocalStateDb.replaceStatusSnapshot (getLocalStateDbPath ()) graceStatus

    /// Atomically persists a materialized status snapshot and its matching remote Reference boundary.
    let writeGraceStatusFileWithRemoteReferenceBoundary graceStatus boundary cancellationToken =
        task {
            let! _ = LocalStateDb.replaceStatusSnapshotWithRemoteReferenceBoundary (getLocalStateDbPath ()) graceStatus boundary cancellationToken

            return ()
        }

    /// Applies incremental Grace status updates to the local DB.
    let applyGraceStatusIncremental
        (graceStatus: GraceStatus)
        (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        (differences: IEnumerable<FileSystemDifference>)
        =
        LocalStateDb.applyStatusIncremental (getLocalStateDbPath ()) graceStatus newDirectoryVersions differences

    /// Reads the Grace status snapshot with the committed revision it reflects. The revision is read before and after the
    /// snapshot, and the read is repeated when another writer committed in between.
    let readGraceStatusWithRevision () =
        task {
            let dbPath = getLocalStateDbPath ()
            let mutable result = None
            let mutable attempt = 0

            while result.IsNone do
                let! revisionBefore = LocalStateDb.readLocalStatusRevision dbPath
                let! graceStatus = LocalStateDb.readStatusSnapshot dbPath
                let! revisionAfter = LocalStateDb.readLocalStatusRevision dbPath

                if revisionBefore = revisionAfter then
                    result <- Some(graceStatus, revisionAfter)
                elif attempt >= 2 then
                    invalidOp "Local status kept changing while it was being read; try again."
                else
                    attempt <- attempt + 1

            return result.Value
        }

    /// Applies incremental Grace status updates only if local status is still at `expectedRevision`.
    let applyGraceStatusIncrementalIfRevision
        (expectedRevision: int64)
        (graceStatus: GraceStatus)
        (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        (differences: IEnumerable<FileSystemDifference>)
        =
        LocalStateDb.applyStatusIncrementalIfRevision (getLocalStateDbPath ()) expectedRevision graceStatus newDirectoryVersions differences

    /// Upserts new directory versions into the object cache tables.
    let upsertObjectCache (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>) =
        LocalStateDb.upsertObjectCache (getLocalStateDbPath ()) newDirectoryVersions

    /// Raises one error that names every file a step failed on, or does nothing when there were none. The error keeps the first
    /// failure's type and path, so Watch still retries that file.
    let private raiseFileFailures (failures: IReadOnlyCollection<IOException>) =
        if failures.Count = 1 then
            raise (Seq.head failures)
        elif failures.Count > 1 then
            let details = String.Join(Environment.NewLine, failures |> Seq.map (fun ex -> ex.Message) |> Seq.sort)

            let cause = AggregateException(failures |> Seq.cast<exn>)

            match Seq.head failures with
            | :? WorkingFileReadException as first -> raise (WorkingFileReadException(first.FilePath, details, cause))
            | _ -> raise (IOException(details, cause))

    /// Returns differences only after every eligible directory was listed and every new or changed file was readable. When files
    /// can't be read, it still checks the rest, so its error names them all.
    let scanForDifferences (previousGraceStatus: GraceStatus) =
        task {
            let! libraries = workingTreeLibraries ()
            use _policy = beginLibraryPolicy libraries

            try
                let lookupCache = Dictionary<FileSystemEntryType * RelativePath, (DateTime * int64 * Sha256Hash * Blake3Hash)>()

                let differences = ConcurrentStack<FileSystemDifference>()
                let failedReads = List<IOException>()

                let mutable fileCount = 0
                // Create an indexed lookup table of path -> lastWriteTimeUtc from the Grace Status index.
                for kvp in previousGraceStatus.Index do
                    let directoryVersion = kvp.Value

                    lookupCache.TryAdd(
                        (FileSystemEntryType.Directory, directoryVersion.RelativePath),
                        (directoryVersion.LastWriteTimeUtc, 0L, directoryVersion.Sha256Hash, Blake3Hash String.Empty)
                    )
                    |> ignore

                    for file in directoryVersion.Files do
                        fileCount <- fileCount + 1

                        lookupCache.TryAdd((FileSystemEntryType.File, file.RelativePath), (file.LastWriteTimeUtc, file.Size, file.Sha256Hash, file.Blake3Hash))
                        |> ignore

                if parseResult |> isOutputFormat "Verbose" then
                    logToAnsiConsole
                        Colors.Verbose
                        $"scanForDifferences: previousGraceStatus contains {previousGraceStatus.Index.Count} DirectoryVersion entries, and {fileCount} files."

                // Get an indexed lookup dictionary of path -> lastWriteTimeUtc from the working directory.
                let localWriteTimes = getWorkingDirectoryWriteTimes (DirectoryInfo(Current().RootDirectory))

                let comparison =
                    if runningOnWindows then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal

                let entries = lazy (localWriteTimes.Keys :> seq<_>)

                // Loop through the working directory list and compare it to the Grace Status index.
                for kvp in localWriteTimes do
                    let ((fileSystemEntryType, relativePath), listedState) = kvp.Deconstruct()
                    // Check for additions
                    if not <| lookupCache.ContainsKey((fileSystemEntryType, relativePath)) then
                        // Additions have no previous hash to compare. Check access before capture copies any files.
                        if fileSystemEntryType.IsFile then
                            let path = Path.Combine(Current().RootDirectory, relativePath)

                            try
                                use _stream = File.Open(path, fileStreamOptionsRead)
                                ()
                            with ex ->
                                failedReads.Add(IOException($"Error reading {path}: {ex.Message}", ex))

                        // This is new file or directory.
                        if
                            libraries.Length = 0
                            || fileSystemEntryType.IsFile
                            || not (onlyHoldsLibraries comparison libraries entries.Value fileSystemEntryType relativePath)
                        then
                            differences.Push(FileSystemDifference.Create Add fileSystemEntryType relativePath)

                    // Check for changes
                    if lookupCache.ContainsKey((fileSystemEntryType, relativePath)) then
                        let (knownLastWriteTimeUtc, knownSize, existingSha256Hash, existingBlake3Hash) = lookupCache[(fileSystemEntryType, relativePath)]
                        // Has the LastWriteTimeUtc or the size changed from the one in GraceStatus?
                        if
                            fileSystemEntryType.IsFile
                            && mustHashFile (Current().RootDirectory) relativePath listedState knownLastWriteTimeUtc knownSize
                        then
                            // If it's a directory, ignore it. I don't care when the local directory was created vs. the one stored in GraceIndex.
                            // If this is a file, then check that the contents have actually changed.
                            let fileInfo = FileInfo(Path.Combine(Current().RootDirectory, relativePath))

                            try
                                let! newFileVersion = readRequiredFileVersion fileInfo

                                if hasFileContentChanged existingSha256Hash existingBlake3Hash newFileVersion then
                                    differences.Push(FileSystemDifference.Create Change fileSystemEntryType relativePath)

                                    if parseResult |> isOutputFormat "Verbose" then
                                        logToAnsiConsole
                                            Colors.Verbose
                                            $"scanForDifferences: Found change in file: {relativePath}; existing Sha256Hash: {getShortSha256Hash existingSha256Hash}; new Sha256Hash: {getShortSha256Hash newFileVersion.Sha256Hash}; existing Blake3Hash: {existingBlake3Hash}; new Blake3Hash: {newFileVersion.Blake3Hash}."
                            with :? IOException as ex ->
                                failedReads.Add(ex)

                raiseFileFailures failedReads

                // Check for deletions
                for keyValuePair in lookupCache do
                    let (fileSystemEntryType, relativePath) = keyValuePair.Key

                    if
                        not (localWriteTimes.ContainsKey((fileSystemEntryType, relativePath)))
                        && not (libraryOwnsRelativePath comparison libraries relativePath)
                    then
                        if parseResult |> isOutputFormat "Verbose" then
                            logToAnsiConsole Colors.Verbose $"scanForDifferences: Deletion found: {relativePath}."

                        differences.Push(FileSystemDifference.Create Delete fileSystemEntryType relativePath)

                return differences.ToList()
            with
            | :? IOException as ex -> return raise ex
            | ex -> return raise (IOException($"Error scanning the working directory: {ex.Message}", ex))
        }

    /// Remove obsolete Library entries from the next root and SQLite update without reporting disk deletions.
    let internal changesForStatus (libraries: string array) (previous: GraceStatus) (changes: List<FileSystemDifference>) =
        if Array.isEmpty libraries then
            changes
        else
            let comparison =
                if runningOnWindows then
                    StringComparison.OrdinalIgnoreCase
                else
                    StringComparison.Ordinal

            let owned = libraryOwnsRelativePath comparison libraries

            let updates = List<FileSystemDifference>(changes |> Seq.filter (fun change -> not (owned change.RelativePath)))

            for directory in previous.Index.Values do
                if owned directory.RelativePath then
                    updates.Add(FileSystemDifference.Create Delete FileSystemEntryType.Directory directory.RelativePath)

                // SQLite removes each status_files row by path, independently of its parent row.
                for file in directory.Files do
                    if owned file.RelativePath then
                        updates.Add(FileSystemDifference.Create Delete FileSystemEntryType.File file.RelativePath)

            updates

    /// Prepare changes for a command that builds a new root, including a Save with no ordinary edits.
    let internal scanForStatusUpdate (previous: GraceStatus) =
        task {
            let! libraries = workingTreeLibraries ()
            let! changes = scanForDifferences previous

            return changesForStatus libraries previous changes
        }

    //let processedThings = ConcurrentQueue<string>()

    /// Gathers all of the LocalDirectoryVersions and LocalFileVersions for the requested directory and its subdirectories, and returns them along with the Sha256Hash of the requested directory.
    let rec collectDirectoriesAndFiles
        (relativeDirectoryPath: RelativePath)
        (previousDirectoryVersions: Dictionary<RelativePath, LocalDirectoryVersion>)
        (newGraceStatus: GraceStatus)
        (parseResult: ParseResult)
        =

        /// Gets a list of subdirectories and files from a specific directory
        let getDirectoryContents (previousDirectoryVersions: Dictionary<RelativePath, LocalDirectoryVersion>) (directoryInfo: DirectoryInfo) =
            task {
                try
                    let files = ConcurrentQueue<LocalFileVersion>()
                    let directories = ConcurrentQueue<LocalDirectoryVersion>()

                    // Create LocalFileVersion instances for each file in this directory.
                    do!
                        Parallel.ForEachAsync(
                            directoryInfo.GetFiles().Where(fun f -> not <| shouldIgnoreFile f.FullName),
                            Constants.ParallelOptions,
                            (fun fileInfo continuationToken ->
                                ValueTask(
                                    task {
                                        let! fileVersion = readRequiredFileVersion fileInfo
                                        files.Enqueue(fileVersion)
                                    }
                                ))
                        )

                    // Create or reuse existing LocalDirectoryVersion instances for each subdirectory in this directory.
                    do!
                        Parallel.ForEachAsync(
                            directoryInfo.GetDirectories().Where(fun d -> shouldNotIgnoreDirectory d.FullName),
                            Constants.ParallelOptions,
                            (fun subdirectoryInfo continuationToken ->
                                ValueTask(
                                    task {
                                        let subdirectoryRelativePath = Path.GetRelativePath(Current().RootDirectory, subdirectoryInfo.FullName)

                                        let! (subdirectoryVersions: List<LocalDirectoryVersion>,
                                              filesInSubdirectory: List<LocalFileVersion>,
                                              sha256Hash,
                                              blake3Hash) =
                                            collectDirectoriesAndFiles subdirectoryRelativePath previousDirectoryVersions newGraceStatus parseResult

                                        // Check if we already have a LocalDirectoryVersion for this subdirectory.
                                        let existingSubdirectoryVersion =
                                            match previousDirectoryVersions.TryGetValue(normalizeFilePath subdirectoryRelativePath) with
                                            | true, existingDirectoryVersion -> existingDirectoryVersion
                                            | _ -> LocalDirectoryVersion.Default

                                        // Check if we already have this exact SHA-256 hash for this relative path; if so, keep the existing SubdirectoryVersion and its Guid.
                                        // If the DirectoryId is Guid.Empty (from LocalDirectoryVersion.Default), or the Sha256Hash doesn't match, create a new LocalDirectoryVersion reflecting the changes.
                                        if
                                            existingSubdirectoryVersion.DirectoryVersionId = Guid.Empty
                                            || existingSubdirectoryVersion.Sha256Hash <> sha256Hash
                                            || existingSubdirectoryVersion.Blake3Hash <> blake3Hash
                                        then
                                            let directoryIds =
                                                subdirectoryVersions.OrderBy(fun d -> d.RelativePath).Select(fun d -> d.DirectoryVersionId).ToList()

                                            let subdirectoryVersion =
                                                LocalDirectoryVersion.CreateWithHashes
                                                    (Guid.NewGuid())
                                                    (Current().OwnerId)
                                                    (Current().OrganizationId)
                                                    (Current().RepositoryId)
                                                    (RelativePath(normalizeFilePath subdirectoryRelativePath))
                                                    sha256Hash
                                                    blake3Hash
                                                    directoryIds
                                                    filesInSubdirectory
                                                    (getLocalDirectorySize filesInSubdirectory)
                                                    subdirectoryInfo.LastWriteTimeUtc
                                            //processedThings.Enqueue($"New      {subdirectoryVersion.RelativePath}")
                                            newGraceStatus.Index.TryAdd(subdirectoryVersion.DirectoryVersionId, subdirectoryVersion)
                                            |> ignore

                                            directories.Enqueue(subdirectoryVersion)
                                        else
                                            //processedThings.Enqueue($"Existing {existingSubdirectoryVersion.RelativePath}")
                                            newGraceStatus.Index.TryAdd(existingSubdirectoryVersion.DirectoryVersionId, existingSubdirectoryVersion)
                                            |> ignore

                                            directories.Enqueue(existingSubdirectoryVersion)
                                    }
                                ))
                        )

                    return (directories.OrderBy(fun d -> d.RelativePath).ToList(), files.OrderBy(fun d -> d.RelativePath).ToList())
                with
                | :? IOException as ex -> return raise ex
                | ex -> return raise (IOException($"Error scanning {directoryInfo.FullName}: {ex.Message}", ex))
            }

        task {
            let directoryInfo = DirectoryInfo(Path.Combine(Current().RootDirectory, relativeDirectoryPath))

            let! (directories, files) = getDirectoryContents previousDirectoryVersions directoryInfo
            let sha256Hash, blake3Hash = computeDirectoryVersionHashes relativeDirectoryPath directories files

            return (directories, files, sha256Hash, blake3Hash)
        }

    /// Scans the repository working directory and assigns local identity to a changed root.
    let createNewGraceStatusFile (previousGraceStatus: GraceStatus) (parseResult: ParseResult) =
        task {
            let! libraries = workingTreeLibraries ()
            use _policy = beginLibraryPolicy libraries

            try
                // Start with a new GraceStatus instance.
                let newGraceStatus = GraceStatus.Default
                let rootDirectoryInfo = DirectoryInfo(Current().RootDirectory)

                // Get the previous GraceStatus index values into a Dictionary for faster lookup.
                let previousDirectoryVersions = Dictionary<RelativePath, LocalDirectoryVersion>()

                for kvp in previousGraceStatus.Index do
                    if not <| previousDirectoryVersions.TryAdd(kvp.Value.RelativePath, kvp.Value) then
                        logToAnsiConsole Colors.Error $"createNewGraceStatusFile: Failed to add {kvp.Value.RelativePath} to previousDirectoryVersions."

                let! (subdirectoriesInRootDirectory, filesInRootDirectory, rootSha256Hash, rootBlake3Hash) =
                    collectDirectoriesAndFiles Constants.RootDirectoryPath previousDirectoryVersions newGraceStatus parseResult

                //let getBySha256HashParameters = GetBySha256HashParameters(RepositoryId = $"{Current().RepositoryId}", Sha256Hash = rootSha256Hash)
                //let! directoryId = Directory.GetBySha256Hash(getBySha256HashParameters)

                // Check for existing root directory version so we don't update the Guid if it already exists.
                let rootDirectoryVersion =
                    let previousRootDirectoryVersion =
                        previousDirectoryVersions
                            .FirstOrDefault(
                                (fun existingDirectoryVersion -> existingDirectoryVersion.Key = Constants.RootDirectoryPath),
                                defaultValue = KeyValuePair(String.Empty, LocalDirectoryVersion.Default)
                            )
                            .Value

                    if
                        previousRootDirectoryVersion.Sha256Hash = rootSha256Hash
                        && previousRootDirectoryVersion.Blake3Hash = rootBlake3Hash
                    then
                        previousRootDirectoryVersion
                    else
                        let subdirectoryIds = subdirectoriesInRootDirectory.OrderBy(fun d -> d.RelativePath).Select(fun d -> d.DirectoryVersionId).ToList()

                        LocalDirectoryVersion.CreateWithHashes
                            (DirectoryVersionId.NewGuid())
                            (Current().OwnerId)
                            (Current().OrganizationId)
                            (Current().RepositoryId)
                            (RelativePath(normalizeFilePath Constants.RootDirectoryPath))
                            (Sha256Hash rootSha256Hash)
                            rootBlake3Hash
                            subdirectoryIds
                            filesInRootDirectory
                            (getLocalDirectorySize filesInRootDirectory)
                            rootDirectoryInfo.LastWriteTimeUtc

                newGraceStatus.Index.TryAdd(Guid.Parse($"{rootDirectoryVersion.DirectoryVersionId}"), rootDirectoryVersion)
                |> ignore

                //let sb = StringBuilder(processedThings.Count)
                //for dir in processedThings.OrderBy(fun d -> d) do
                //    sb.AppendLine(dir) |> ignore
                //do! File.WriteAllTextAsync(@$"C:\Intel\ProcessedThings{sb.Length}.txt", sb.ToString())
                let rootDirectoryVersion = getRootDirectoryVersion newGraceStatus

                if not (isNull parseResult) && parseResult |> isOutputFormat "Verbose" then
                    logToAnsiConsole Colors.Verbose $"Finished createNewGraceStatusFile. newGraceStatus.Index.Count: {newGraceStatus.Index.Count}."

                let newGraceStatus =
                    { newGraceStatus with
                        RootDirectoryId = rootDirectoryVersion.DirectoryVersionId
                        RootDirectorySha256Hash = rootDirectoryVersion.Sha256Hash
                        RootDirectoryBlake3Hash = rootDirectoryVersion.Blake3Hash
                    }

                return newGraceStatus
            with
            | :? IOException as ex -> return raise ex
            | ex -> return raise (IOException($"Could not build Grace Status for {Current().RootDirectory}: {ex.Message}", ex))
        }

    /// Defines structured data exchanged by CLI helpers.
    type internal ObjectStorageDownloadFile = { LocalFileVersion: LocalFileVersion; SourceFileVersion: FileVersion option }

    /// Reads object storage download file from local data needed by the command workflow without changing remote state.
    let internal objectStorageDownloadFileFromLocal localFileVersion = { LocalFileVersion = localFileVersion; SourceFileVersion = None }

    /// Reads object storage download file from file version data needed by the command workflow without changing remote state.
    let internal objectStorageDownloadFileFromFileVersion (fileVersion: FileVersion) =
        { LocalFileVersion = fileVersion.ToLocalFileVersion DateTime.UtcNow; SourceFileVersion = Some fileVersion }

    /// Reads file version for object storage download data needed by the command workflow without changing remote state.
    let internal fileVersionForObjectStorageDownload downloadFile =
        match downloadFile.SourceFileVersion with
        | Some fileVersion -> fileVersion
        | None -> downloadFile.LocalFileVersion.ToFileVersion

    /// The most files that one command downloads from object storage at the same time.
    [<Literal>]
    let private MaximumConcurrentDownloads = 16

    /// Downloads one file into the object cache. The file gets its final name only when it is complete and its content hash is right.
    let private downloadFileToObjectCache
        (manifestDownload: ManifestDownload.ManifestDownloadRequest -> Task<GraceResult<ManifestDownload.ManifestDownloadResult>>)
        (wholeFileDownload: GetDownloadUriParameters -> FileVersion -> string -> Task<GraceResult<string>>)
        (getDownloadUriParameters: GetDownloadUriParameters)
        (downloadFile: ObjectStorageDownloadFile)
        (correlationId: string)
        =
        task {
            let parameters = GetDownloadUriParameters()
            parameters.OwnerId <- getDownloadUriParameters.OwnerId
            parameters.OwnerName <- getDownloadUriParameters.OwnerName
            parameters.OrganizationId <- getDownloadUriParameters.OrganizationId
            parameters.OrganizationName <- getDownloadUriParameters.OrganizationName
            parameters.RepositoryId <- getDownloadUriParameters.RepositoryId
            parameters.RepositoryName <- getDownloadUriParameters.RepositoryName
            let fileVersion = fileVersionForObjectStorageDownload downloadFile
            parameters.ReferenceId <- getDownloadUriParameters.ReferenceId
            parameters.RelativePath <- fileVersion.RelativePath
            parameters.Sha256Hash <- fileVersion.Sha256Hash
            parameters.Blake3Hash <- fileVersion.Blake3Hash
            parameters.CorrelationId <- getDownloadUriParameters.CorrelationId

            if fileVersion.ContentReference.ReferenceType = FileContentReferenceType.FileManifest then
                let objectFilePath = downloadFile.LocalFileVersion.FullObjectPath
                let temporaryPath = getTemporarySiblingPath objectFilePath

                /// Deletes the temporary file after a manifest download that did not produce a complete file.
                let deleteTemporaryFile () =
                    try
                        File.Delete temporaryPath
                    with ex ->
                        logToAnsiConsole Colors.Verbose $"Failed to delete temporary manifest download {temporaryPath}: {ExceptionResponse.Create ex}"

                try
                    Directory.CreateDirectory(Path.GetDirectoryName objectFilePath) |> ignore

                    use outputStream = File.Open(temporaryPath, fileStreamOptionsWrite)

                    let manifestRequest: ManifestDownload.ManifestDownloadRequest =
                        {
                            OwnerId = getDownloadUriParameters.OwnerId
                            OwnerName = getDownloadUriParameters.OwnerName
                            OrganizationId = getDownloadUriParameters.OrganizationId
                            OrganizationName = getDownloadUriParameters.OrganizationName
                            RepositoryId = getDownloadUriParameters.RepositoryId
                            RepositoryName = getDownloadUriParameters.RepositoryName
                            ReferenceId = getDownloadUriParameters.ReferenceId
                            FileVersion = fileVersion
                            OutputStream = Some outputStream
                            CorrelationId = getDownloadUriParameters.CorrelationId
                            ExpectedChunkingSuiteId = ChunkingSuiteId RabinChunking.SuiteName
                        }

                    match! manifestDownload manifestRequest with
                    | Error error ->
                        outputStream.Dispose()
                        deleteTemporaryFile ()
                        return Error error
                    | Ok returnValue when returnValue.ReturnValue.UsedManifestDownload ->
                        outputStream.Dispose()

                        // The manifest download has already checked the bytes it wrote against the manifest's hash. They are the right bytes
                        // for this file when the FileVersion has the same hash, so the file isn't read again.
                        let isExpectedContent =
                            match returnValue.ReturnValue.Manifest with
                            | Some manifest -> String.Equals(manifest.FileContentHash, fileVersion.Blake3Hash, StringComparison.OrdinalIgnoreCase)
                            | None -> false

                        if isExpectedContent then
                            File.Move(temporaryPath, objectFilePath, overwrite = true)
                            return Ok(GraceReturnValue.Create "Retrieved manifest-backed file from object storage." correlationId)
                        else
                            deleteTemporaryFile ()
                            return Error(GraceError.Create $"The downloaded content of {fileVersion.RelativePath} does not match its hash." correlationId)
                    | Ok _ ->
                        outputStream.Dispose()
                        deleteTemporaryFile ()
                        return! wholeFileDownload parameters fileVersion correlationId
                with ex ->
                    deleteTemporaryFile ()

                    return Error(GraceError.Create $"Failed writing manifest-backed file to object cache: {ExceptionResponse.Create ex}" correlationId)
            else
                return! wholeFileDownload parameters fileVersion correlationId
        }

    /// Check size first. Watch and scanned files need both recorded hashes, which share one read of the cached bytes.
    let private checkObjectCacheContent requireBothHashes (fileVersion: LocalFileVersion) =
        task {
            let cachedFile = FileInfo(fileVersion.FullObjectPath)

            if not cachedFile.Exists || cachedFile.Length <> fileVersion.Size then
                return false
            else
                use stream = cachedFile.Open(fileStreamOptionsRead)

                if requireBothHashes then
                    let! sha256Hash, blake3Hash = computeHashesForFile stream fileVersion.RelativePath

                    return sha256Hash = fileVersion.Sha256Hash && blake3Hash = fileVersion.Blake3Hash
                else
                    let! hash = computeBlake3ForFile stream
                    return String.Equals(hash, fileVersion.Blake3Hash, StringComparison.OrdinalIgnoreCase)
        }

    /// A final cache name can still contain bytes left by an interrupted download from an older client.
    let isFileInObjectCache (fileVersion: LocalFileVersion) = checkObjectCacheContent false fileVersion

    /// Name the configured provider so the caller can diagnose a refused transfer.
    let internal unsupportedStorageMessage (provider: ObjectStorageProvider) = $"Grace cannot transfer files with object storage provider {provider}."

    /// Check the cache before requiring a provider. Leave a damaged file in place until a completed download replaces it.
    /// After the first failure no more downloads start. The running ones finish before this returns.
    let internal downloadFilesFromObjectStorageCore
        (requireBothHashes: bool)
        (manifestDownload: ManifestDownload.ManifestDownloadRequest -> Task<GraceResult<ManifestDownload.ManifestDownloadResult>>)
        (wholeFileDownload: GetDownloadUriParameters -> FileVersion -> string -> Task<GraceResult<string>>)
        (getDownloadUriParameters: GetDownloadUriParameters)
        (files: IEnumerable<ObjectStorageDownloadFile>)
        (correlationId: string)
        =
        task {
            let provider = Current().ObjectStorageProvider

            // A folder replaced by a file with the same name lists that file twice. Only one worker may write to each path.
            let distinctFiles =
                files.ToArray()
                |> Array.distinctBy (fun file -> file.LocalFileVersion.FullObjectPath)

            let errors = ConcurrentQueue<struct (RelativePath * GraceError)>()
            let checkCache = if requireBothHashes then checkObjectCacheContent true else isFileInObjectCache

            /// Downloads one file and records its failure, unless another download has already failed.
            let downloadUnlessFailed (downloadFile: ObjectStorageDownloadFile) =
                task {
                    if errors.IsEmpty then
                        let relativePath = downloadFile.LocalFileVersion.RelativePath

                        try
                            // Watch needs both recorded hashes. Check a hit once, and check a replacement only after publication.
                            let! cached = checkCache downloadFile.LocalFileVersion

                            if not cached && errors.IsEmpty then
                                match provider with
                                | AzureBlobStorage ->
                                    match! downloadFileToObjectCache manifestDownload wholeFileDownload getDownloadUriParameters downloadFile correlationId with
                                    | Ok _ when requireBothHashes ->
                                        let! valid = checkCache downloadFile.LocalFileVersion

                                        if not valid then
                                            let error = GraceError.Create $"Object-cache content is missing or corrupt for {relativePath}." correlationId
                                            errors.Enqueue(struct (relativePath, error))
                                    | Ok _ -> ()
                                    | Error error -> errors.Enqueue(struct (relativePath, error))
                                | _ -> errors.Enqueue(struct (relativePath, GraceError.Create (unsupportedStorageMessage provider) correlationId))
                        with ex ->
                            errors.Enqueue(struct (relativePath, GraceError.Create $"{ExceptionResponse.Create ex}" correlationId))
                }

            do!
                Parallel.ForEachAsync(
                    distinctFiles,
                    ParallelOptions(MaxDegreeOfParallelism = MaximumConcurrentDownloads),
                    fun downloadFile _ -> ValueTask(downloadUnlessFailed downloadFile :> Task)
                )

            if errors.IsEmpty then
                return Ok()
            else
                let sb = stringBuilderPool.Get()

                try
                    sb.Append($"Some files could not be downloaded from object storage.{Environment.NewLine}")
                    |> ignore

                    for struct (relativePath, error) in errors do
                        sb.AppendLine($"{relativePath}: {error.Error}{Environment.NewLine}{serialize error.Properties}")
                        |> ignore

                    return Error(sb.ToString())
                finally
                    stringBuilderPool.Return(sb) |> ignore
        }

    /// Ordinary downloads rely on the client's publication check for newly downloaded bytes.
    let internal downloadFilesFromObjectStorageWithClients manifestDownload wholeFileDownload parameters files correlationId =
        downloadFilesFromObjectStorageCore false manifestDownload wholeFileDownload parameters files correlationId

    /// Downloads files from object storage that aren't already present in the local object cache.
    let downloadFilesFromObjectStorage (getDownloadUriParameters: GetDownloadUriParameters) (files: IEnumerable<LocalFileVersion>) (correlationId: string) =
        let downloadFiles = files |> Seq.map objectStorageDownloadFileFromLocal

        downloadFilesFromObjectStorageWithClients
            ManifestDownload.downloadFile
            Storage.GetFileFromObjectStorage
            getDownloadUriParameters
            downloadFiles
            correlationId

    /// Scans the repository working directory and writes the Grace index file.
    let downloadFileVersionsFromObjectStorage (getDownloadUriParameters: GetDownloadUriParameters) (files: IEnumerable<FileVersion>) (correlationId: string) =
        let downloadFiles = files |> Seq.map objectStorageDownloadFileFromFileVersion

        downloadFilesFromObjectStorageWithClients
            ManifestDownload.downloadFile
            Storage.GetFileFromObjectStorage
            getDownloadUriParameters
            downloadFiles
            correlationId

    /// Reads find file version for upload metadata data needed by the command workflow without changing remote state.
    let internal findFileVersionForUploadMetadata (fileVersions: IEnumerable<FileVersion>) (uploadMetadata: UploadMetadata) =
        fileVersions.First(fun fileVersion ->
            fileVersion.RelativePath = uploadMetadata.RelativePath
            && fileVersion.Sha256Hash = uploadMetadata.Sha256Hash
            && fileVersion.Blake3Hash = uploadMetadata.Blake3Hash)

    /// Reads upload metadata identity data needed by the command workflow without changing remote state.
    let internal uploadMetadataIdentity (uploadMetadata: UploadMetadata) = uploadMetadata.RelativePath, uploadMetadata.Sha256Hash, uploadMetadata.Blake3Hash

    /// Coordinates local file version identity behavior for this CLI command path.
    let internal localFileVersionIdentity (fileVersion: LocalFileVersion) = fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash

    /// Charge original bytes before compression. An oversized file uses the entire allowance.
    let private uploadByteLimit = 4L * 1024L * 1024L

    /// Limit concurrent operations by size. Only metadata may overlap beyond the byte allowance.
    type internal UploadAdmission(maximumConcurrent: int, minimumConcurrent: int) =
        let admission = new SemaphoreSlim(1, 1)
        let syncRoot = obj ()
        let mutable bytes = 0L
        let mutable files = 0
        let mutable waiting = None

        /// Only the first queued file waits for space, so small files cannot starve a larger one.
        let reserve size (ct: CancellationToken) =
            task {
                do! admission.WaitAsync(ct)

                try
                    let mutable reserved = false

                    while not reserved do
                        let ready =
                            lock syncRoot (fun () ->
                                if
                                    files < maximumConcurrent
                                    && (files < minimumConcurrent || bytes + size <= uploadByteLimit)
                                then
                                    files <- files + 1
                                    bytes <- bytes + size
                                    reserved <- true
                                    Task.CompletedTask
                                else
                                    let changed = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                                    waiting <- Some changed
                                    changed.Task)

                        do! ready.WaitAsync(ct)
                finally
                    admission.Release() |> ignore
            }

        /// Return space even when a metadata request or upload fails or is cancelled.
        let release size =
            lock syncRoot (fun () ->
                files <- files - 1
                bytes <- bytes - size

                match waiting with
                | Some changed ->
                    waiting <- None
                    changed.SetResult()
                | None -> ())

        /// Keep the reservation until the operation finishes, including any SDK retries.
        member _.Run(size: int64, ct: CancellationToken, upload: unit -> Task<'T>) =
            task {
                let charge = Math.Clamp(size, 1L, uploadByteLimit)
                do! reserve charge ct

                try
                    ct.ThrowIfCancellationRequested()
                    return! upload ()
                finally
                    release charge
            }

        interface IDisposable with
            member _.Dispose() = admission.Dispose()

    /// All whole-file writes share the strict byte limit, including oversized files running alone.
    type internal WholeFileUploadLimit(maximumFiles: int) =
        inherit UploadAdmission(maximumFiles, 0)

        /// Pass the command or parent loop's cancellation token to each parallel loop.
        member _.Options(ct: CancellationToken) = ParallelOptions(MaxDegreeOfParallelism = maximumFiles, CancellationToken = ct)

        /// Wait for capacity across all groups before checking Watch confidence or calling storage.
        member this.UploadGroup
            (ct: CancellationToken)
            (metadata: List<UploadMetadata>)
            (findFile: UploadMetadata -> FileVersion)
            (upload: FileVersion -> UploadMetadata -> Task<unit>)
            =
            Parallel.ForEachAsync(
                metadata,
                this.Options(ct),
                fun item token ->
                    let file = findFile item
                    ValueTask(this.Run(file.Size, token, (fun () -> upload file item)))
            )

        /// Reserve group bytes before fetching metadata and keep them until the last file finishes.
        /// Allow two groups to overlap so the next metadata request can run while a large group drains.
        static member ForEachGroup
            (
                groups: seq<'T array>,
                fileSize: 'T -> int64,
                workers: int,
                cancellationToken: CancellationToken,
                processGroup: WholeFileUploadLimit -> 'T array -> CancellationToken -> ValueTask
            ) =
            task {
                let groupCount = min 16 workers
                // The original nested loops ran at most workers squared files, with 32 files per group.
                let fileCount = int (min (int64 groupCount * 32L) (int64 workers * int64 workers))
                use files = new WholeFileUploadLimit(fileCount)
                use metadata = new UploadAdmission(groupCount, 2)
                let options = ParallelOptions(MaxDegreeOfParallelism = groupCount, CancellationToken = cancellationToken)

                do!
                    Parallel.ForEachAsync(
                        groups,
                        options,
                        fun group token ->
                            // Clamp before summing so even several Int64.MaxValue files cannot overflow.
                            let size =
                                group
                                |> Array.sumBy (fun file -> Math.Clamp(fileSize file, 1L, uploadByteLimit))

                            ValueTask(metadata.Run(size, token, fun () -> task { do! processGroup files group token }))
                    )
            }

    /// The error an upload returns when the caller stopped trusting it before a write.
    let private uploadConfidenceLostError correlationId = GraceError.Create "Watch confidence lost before file-content upload." correlationId

    /// Uploads whole files to Azure Blob Storage through `getUploadMetadata` and `saveFile`. `stillAllowed` is asked in
    /// the CLI before each `saveFile` call; a refusal skips that call and fails the upload. `saveFile` may await a blob
    /// existence check before it writes, and is not asked again.
    let internal uploadWholeFilesToAzureBlobStorageWithClients
        (cancellationToken: CancellationToken)
        (stillAllowed: unit -> bool)
        (getUploadMetadata: GetUploadMetadataForFilesParameters -> Task<GraceResult<List<UploadMetadata>>>)
        (saveFile: RepositoryId -> FileVersion -> Uri -> CorrelationId -> Task<GraceResult<string>>)
        (parameters: GetUploadMetadataForFilesParameters)
        =
        task {
            cancellationToken.ThrowIfCancellationRequested()

            if parameters.FileVersions.Count() > 0 then
                match! getUploadMetadata parameters with
                | Ok graceReturnValue ->
                    let filesToUpload = graceReturnValue.ReturnValue
                    let errors = ConcurrentQueue<GraceError>()

                    use limit = new WholeFileUploadLimit(Constants.ParallelOptions.MaxDegreeOfParallelism)

                    do!
                        limit.UploadGroup
                            cancellationToken
                            filesToUpload
                            (findFileVersionForUploadMetadata parameters.FileVersions)
                            (fun fileVersion uploadMetadata ->
                                task {
                                    if not (stillAllowed ()) then
                                        errors.Enqueue(uploadConfidenceLostError parameters.CorrelationId)
                                    else
                                        match!
                                            saveFile
                                                (RepositoryId.Parse(parameters.RepositoryId))
                                                fileVersion
                                                (uploadMetadata.BlobUriWithSasToken)
                                                parameters.CorrelationId
                                        with
                                        | Ok _ -> ()
                                        | Error error ->
                                            reportFileError
                                                $"Error uploading {fileVersion.RelativePath} to object storage: {error.Error}"
                                                [
                                                    $"Error uploading {fileVersion.GetObjectFileName} to object storage: {error.Error}"
                                                ]

                                            errors.Enqueue(error)
                                })

                    if errors |> Seq.isEmpty then
                        return Ok(GraceReturnValue.Create parameters.FileVersions parameters.CorrelationId)
                    else
                        // use Seq.fold to create a single error message from the ConcurrentQueue<GraceError>
                        let errorMessage = errors |> Seq.fold (fun acc error -> $"{acc}\n{error.Error}") ""

                        let graceError = GraceError.Create (getErrorMessage StorageError.FailedUploadingFilesToObjectStorage) parameters.CorrelationId

                        return Error graceError |> enhance "Errors" errorMessage
                | Error error -> return Error error
            else
                return Ok(GraceReturnValue.Create parameters.FileVersions parameters.CorrelationId)
        }

    /// Uploads whole files to the configured object storage, asking `stillAllowed` before each blob write.
    let private uploadWholeFilesToObjectStorageWhile cancellationToken (stillAllowed: unit -> bool) (parameters: GetUploadMetadataForFilesParameters) =
        match Current().ObjectStorageProvider with
        | AzureBlobStorage ->
            uploadWholeFilesToAzureBlobStorageWithClients
                cancellationToken
                stillAllowed
                Storage.GetUploadMetadataForFiles
                Storage.SaveFileToObjectStorage
                parameters
        | provider -> Task.FromResult(Error(GraceError.Create (unsupportedStorageMessage provider) parameters.CorrelationId))


    /// Carries the parsed values consumed by the copy storage command handler.
    let private copyStorageParameters (source: GetUploadMetadataForFilesParameters) (fileVersions: FileVersion array) =
        let copy = GetUploadMetadataForFilesParameters()
        copy.OwnerId <- source.OwnerId
        copy.OwnerName <- source.OwnerName
        copy.OrganizationId <- source.OrganizationId
        copy.OrganizationName <- source.OrganizationName
        copy.BranchId <- source.BranchId
        copy.RepositoryId <- source.RepositoryId
        copy.RepositoryName <- source.RepositoryName
        copy.CorrelationId <- source.CorrelationId
        copy.FileVersions <- fileVersions
        copy

    /// Coordinates storage id or current behavior for this CLI command path.
    let private storageIdOrCurrent<'Id> (rawValue: string) (currentValue: 'Id) (parse: string -> 'Id) =
        if String.IsNullOrWhiteSpace rawValue then currentValue else parse rawValue

    /// Converts CLI parameter values into the manifest upload request sent to Grace services.
    let private createManifestUploadRequest (parameters: GetUploadMetadataForFilesParameters) (fileVersion: FileVersion) =
        let current = Current()

        let request: ManifestUpload.ManifestUploadRequest =
            {
                OwnerId = storageIdOrCurrent parameters.OwnerId current.OwnerId OwnerId.Parse
                OwnerName = parameters.OwnerName
                OrganizationId = storageIdOrCurrent parameters.OrganizationId current.OrganizationId OrganizationId.Parse
                OrganizationName = parameters.OrganizationName
                RepositoryId = storageIdOrCurrent parameters.RepositoryId current.RepositoryId RepositoryId.Parse
                RepositoryName = parameters.RepositoryName
                BranchId = parameters.BranchId
                AuthorizedScope = fileVersion.RelativePath
                FileVersion = fileVersion
                LocalFilePath = getLocalObjectCachePathForFileVersion fileVersion
                CorrelationId = parameters.CorrelationId
                PlannerOptions = LocalPlanner.Options.Default
            }

        request

    /// Uploads each file through `manifestUpload`, then sends the files it did not take to `wholeFileUpload`.
    /// `stillAllowed` is asked before each file's manifest upload and before the whole-file fallback; a refusal starts
    /// no further upload and fails the call.
    let internal uploadFilesToObjectStorageWithClientsWhile
        (stillAllowed: unit -> bool)
        (manifestUpload: FileVersion -> Task<GraceResult<ManifestUpload.ManifestUploadResult>>)
        (wholeFileUpload: GetUploadMetadataForFilesParameters -> Task<GraceResult<FileVersion array>>)
        (parameters: GetUploadMetadataForFilesParameters)
        =
        task {
            if parameters.FileVersions.Count() = 0 then
                return Ok(GraceReturnValue.Create Array.empty<FileVersion> parameters.CorrelationId)
            else
                let fallbackFileVersions = ConcurrentQueue<FileVersion>()
                let uploadedFileVersions = ConcurrentQueue<FileVersion>()
                let errors = ConcurrentQueue<GraceError>()
                let mutable fileVersionIndex = 0

                while fileVersionIndex < parameters.FileVersions.Length do
                    let fileVersion = parameters.FileVersions[fileVersionIndex]

                    if not (stillAllowed ()) then
                        errors.Enqueue(uploadConfidenceLostError parameters.CorrelationId)
                        fileVersionIndex <- parameters.FileVersions.Length
                    else
                        match! manifestUpload fileVersion with
                        | Ok result when not result.ReturnValue.UsedManifestUpload -> fallbackFileVersions.Enqueue(fileVersion)
                        | Ok result -> uploadedFileVersions.Enqueue(result.ReturnValue.FileVersion)
                        | Error error -> errors.Enqueue(error)

                        fileVersionIndex <- fileVersionIndex + 1

                if errors |> Seq.isEmpty |> not then
                    let errorMessage = errors |> Seq.fold (fun acc error -> $"{acc}\n{error.Error}") ""

                    // Callers show only this error's text, so it includes the first cause. One is enough, because a lost
                    // connection fails every file the same way. The Errors property has them all.
                    let graceError =
                        GraceError.Create
                            $"{getErrorMessage StorageError.FailedUploadingFilesToObjectStorage} Errors: {errors.Count}. The first one: {(Seq.head errors).Error}"
                            parameters.CorrelationId

                    return Error graceError |> enhance "Errors" errorMessage
                else
                    let fallback = fallbackFileVersions.ToArray()

                    if fallback.Length = 0 then
                        return Ok(GraceReturnValue.Create (uploadedFileVersions.ToArray()) parameters.CorrelationId)
                    elif not (stillAllowed ()) then
                        return Error(uploadConfidenceLostError parameters.CorrelationId)
                    else
                        match! wholeFileUpload (copyStorageParameters parameters fallback) with
                        | Error error -> return Error error
                        | Ok fallbackResult ->
                            for fileVersion in fallbackResult.ReturnValue do
                                uploadedFileVersions.Enqueue(fileVersion)

                            return Ok(GraceReturnValue.Create (uploadedFileVersions.ToArray()) parameters.CorrelationId)
        }

    /// Uploads each file through `manifestUpload`, then sends the files it did not take to `wholeFileUpload`.
    let internal uploadFilesToObjectStorageWithClients manifestUpload wholeFileUpload parameters =
        uploadFilesToObjectStorageWithClientsWhile (fun () -> true) manifestUpload wholeFileUpload parameters

    /// Wraps the write calls of a manifest upload client so each asks `stillAllowed` before calling the client and
    /// fails without calling it on a refusal. The client may await authentication or a signed URL before it writes,
    /// and is not asked again. ContentBlock discovery is a read and is left alone.
    let internal guardManifestUploadClient (stillAllowed: unit -> bool) (client: ManifestUpload.ManifestUploadClient) : ManifestUpload.ManifestUploadClient =
        let guarded (correlationId: CorrelationId) (write: unit -> Task<GraceResult<'T>>) =
            if stillAllowed () then
                write ()
            else
                Task.FromResult(Error(uploadConfidenceLostError correlationId))

        {
            StartSession = fun parameters -> guarded parameters.CorrelationId (fun () -> client.StartSession parameters)
            DiscoverContentBlocks = client.DiscoverContentBlocks
            IssueDedupeDiscovery = fun parameters -> guarded parameters.CorrelationId (fun () -> client.IssueDedupeDiscovery parameters)
            ClaimReuseRanges = fun parameters -> guarded parameters.CorrelationId (fun () -> client.ClaimReuseRanges parameters)
            RegisterBlockUpload = fun parameters -> guarded parameters.CorrelationId (fun () -> client.RegisterBlockUpload parameters)
            UploadContentBlock = fun parameters payload -> guarded parameters.CorrelationId (fun () -> client.UploadContentBlock parameters payload)
            ConfirmBlockUploaded = fun parameters -> guarded parameters.CorrelationId (fun () -> client.ConfirmBlockUploaded parameters)
            FinalizeManifest = fun parameters -> guarded parameters.CorrelationId (fun () -> client.FinalizeManifest parameters)
        }

    /// Uploads files through the given storage clients, asking `stillAllowed` in the CLI before each file's upload,
    /// each manifest write call, and each whole-file save call. The SDK calls may await authentication, a signed URL or
    /// a blob existence check before they write, and do not ask again.
    let internal uploadFilesToObjectStorageWithStorageClientsWhile
        (stillAllowed: unit -> bool)
        (manifestClient: ManifestUpload.ManifestUploadClient)
        (wholeFileUpload: (unit -> bool) -> GetUploadMetadataForFilesParameters -> Task<GraceResult<FileVersion array>>)
        (parameters: GetUploadMetadataForFilesParameters)
        =
        let provider = Current().ObjectStorageProvider

        if parameters.FileVersions.Length > 0 && provider <> AzureBlobStorage then
            Task.FromResult(Error(GraceError.Create (unsupportedStorageMessage provider) parameters.CorrelationId))
        else
            let manifestClient = guardManifestUploadClient stillAllowed manifestClient

            uploadFilesToObjectStorageWithClientsWhile
                stillAllowed
                (fun fileVersion -> ManifestUpload.uploadFileWithClient manifestClient (createManifestUploadRequest parameters fileVersion))
                (wholeFileUpload stillAllowed)
                parameters

    /// Uploads new or changed files to object storage while `stillAllowed` holds, checking it in the CLI before each
    /// SDK call that uploads a file or writes a blob or manifest step.
    let internal uploadFilesToObjectStorageWhile (stillAllowed: unit -> bool) (parameters: GetUploadMetadataForFilesParameters) =
        uploadFilesToObjectStorageWithStorageClientsWhile
            stillAllowed
            ManifestUpload.serverClient
            (uploadWholeFilesToObjectStorageWhile CancellationToken.None)
            parameters

    /// Pass command cancellation through the same provider and manifest checks as Watch.
    let internal uploadFilesToObjectStorageWithCancellation cancellationToken (parameters: GetUploadMetadataForFilesParameters) =
        uploadFilesToObjectStorageWithStorageClientsWhile
            (fun () -> true)
            ManifestUpload.serverClient
            (uploadWholeFilesToObjectStorageWhile cancellationToken)
            parameters

    /// Uploads new or changed files for callers without a command cancellation token.
    let uploadFilesToObjectStorage (parameters: GetUploadMetadataForFilesParameters) =
        uploadFilesToObjectStorageWithCancellation CancellationToken.None parameters

    /// Reads uploaded file version identity data needed by the command workflow without changing remote state.
    let private uploadedFileVersionIdentity (fileVersion: FileVersion) = (fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash)

    /// Reads uploaded file version path and sha identity data needed by the command workflow without changing remote state.
    let private uploadedFileVersionPathAndShaIdentity (fileVersion: FileVersion) = (fileVersion.RelativePath, fileVersion.Sha256Hash)

    /// Evaluates is manifest backed file version against parsed options and command state.
    let private isManifestBackedFileVersion (fileVersion: FileVersion) =
        not (isNull (box fileVersion.ContentReference))
        && fileVersion.ContentReference.ReferenceType = FileContentReferenceType.FileManifest

    /// Coordinates local unknown or same blake3 matches trusted behavior for this CLI command path.
    let private localUnknownOrSameBlake3MatchesTrusted savedBlake3 localBlake3 =
        not (String.IsNullOrWhiteSpace(string savedBlake3))
        && (String.IsNullOrWhiteSpace(string localBlake3) || savedBlake3 = localBlake3)

    /// Tries to map find single trusted path sha match and returns a GraceError instead of throwing on unsupported input.
    let private tryFindSingleTrustedPathShaMatch
        (savedManifestBackedByPathAndSha: Dictionary<RelativePath * Sha256Hash, List<FileVersion>>)
        (localFileVersion: FileVersion)
        =
        let mutable savedManifestBackedFileVersions = Unchecked.defaultof<List<FileVersion>>

        if savedManifestBackedByPathAndSha.TryGetValue(uploadedFileVersionPathAndShaIdentity localFileVersion, &savedManifestBackedFileVersions) then
            let compatibleFileVersions =
                savedManifestBackedFileVersions
                |> Seq.filter (fun savedFileVersion -> localUnknownOrSameBlake3MatchesTrusted savedFileVersion.Blake3Hash localFileVersion.Blake3Hash)
                |> Seq.distinctBy uploadedFileVersionIdentity
                |> Seq.truncate 2
                |> Seq.toArray

            if compatibleFileVersions.Length = 1 then
                Some compatibleFileVersions[0]
            else
                None
        else
            None

    /// Whole-file references all have the same payload. Serialize it once for large trees.
    let private wholeFileJson = serialize FileContentReference.WholeFileContent

    /// Bind the serialized reference to the exact saved file and DirectoryVersion so stale or damaged rows miss the cache.
    let private bindContentReference (id: DirectoryVersionId) (file: LocalFileVersion) (json: string) =
        let identity = $"{id:N}:{file.Sha256Hash}:{file.Blake3Hash}:{file.Size}:{file.RelativePath.Length}:{file.RelativePath}:{json}"
        let digest = ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes identity)
        digest + json

    /// Check the stored representation without choosing one from the file's size or hashes.
    let internal trySavedContentReference id (file: LocalFileVersion) =
        match file.SavedContentReference with
        | Some value when
            file.UploadedToObjectStorage
            && not (String.IsNullOrWhiteSpace file.Blake3Hash)
            && not (String.IsNullOrWhiteSpace file.Sha256Hash)
            ->
            try
                let json = value.Substring(64)

                if bindContentReference id file json <> value then
                    None
                else
                    let reference =
                        if json = wholeFileJson then
                            FileContentReference.WholeFileContent
                        else
                            deserialize<FileContentReference> json

                    match reference.ReferenceType, reference.Manifest with
                    | FileContentReferenceType.WholeFileContent, None when reference = FileContentReference.WholeFileContent -> Some reference
                    | FileContentReferenceType.FileManifest, Some manifest ->
                        let mutable offset = 0L

                        /// Check each range before advancing, including the last block.
                        let validBlock (block: ContentBlock) =
                            let valid =
                                block.Class = "ContentBlock"
                                && block.Offset = offset
                                && block.Size > 0L
                                && block.Size <= manifest.Size - offset

                            if valid then
                                offset <- offset + block.Size

                            valid

                        if
                            reference.Class = "FileContentReference"
                            && manifest.Class = "FileManifest"
                            && manifest.FileContentHash = file.Blake3Hash
                            && manifest.Size > 0L
                            && ContentAddress.isValidAddress manifest.FileContentHash
                            && manifest.Size = file.Size
                            && manifest.ChunkingSuiteId = RabinChunking.SuiteName
                            && not (String.IsNullOrWhiteSpace manifest.StoragePoolId)
                            && Seq.forall validBlock manifest.Blocks
                            && offset = file.Size
                            && ContentAddress.computeManifestAddressForManifest manifest = manifest.ManifestAddress
                        then
                            Some reference
                        else
                            None
                    | _ -> None
            with _ ->
                None
        | _ -> None

    /// Keep the server's exact reference without changing the recorded write time.
    let internal withConfirmedReference id (source: FileVersion) (file: LocalFileVersion) =
        if
            isNull (box source.ContentReference)
            || source.RelativePath <> file.RelativePath
            || source.Sha256Hash <> file.Sha256Hash
            || source.Blake3Hash <> file.Blake3Hash
            || source.Size <> file.Size
        then
            { file with SavedContentReference = None }
        else
            let json =
                if source.ContentReference = FileContentReference.WholeFileContent then
                    wholeFileJson
                else
                    serialize source.ContentReference

            { file with SavedContentReference = Some(bindContentReference id file json) }

    /// Pair a downloaded DirectoryVersion with its local files in their original order.
    let internal confirmedLocalDirectoryVersion (source: DirectoryVersion) lastWriteTimeUtc =
        let local = source.ToLocalDirectoryVersion lastWriteTimeUtc

        for i in 0 .. local.Files.Count - 1 do
            local.Files[i] <- withConfirmedReference source.DirectoryVersionId source.Files[i] local.Files[i]

        local

    /// Only a successful DirectoryVersion write confirms the representation of every unchanged sibling.
    let internal retainSavedReferences (locals: seq<LocalDirectoryVersion>) (saved: seq<DirectoryVersion>) =
        let byId =
            saved
            |> Seq.map (fun directory -> directory.DirectoryVersionId, directory)
            |> dict

        for local in locals do
            match byId.TryGetValue local.DirectoryVersionId with
            | true, source when source.Files.Count = local.Files.Count ->
                for i in 0 .. local.Files.Count - 1 do
                    local.Files[i] <- withConfirmedReference local.DirectoryVersionId source.Files[i] local.Files[i]
            | _ -> ()


    let applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
        (uploadedFileVersions: IEnumerable<FileVersion>)
        (savedDirectoryVersions: IEnumerable<DirectoryVersion>)
        (localDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        =
        let uploadedByIdentity = Dictionary<RelativePath * Sha256Hash * Blake3Hash, FileVersion>()

        for uploadedFileVersion in uploadedFileVersions do
            uploadedByIdentity[uploadedFileVersionIdentity uploadedFileVersion] <- uploadedFileVersion

        let savedManifestBackedByIdentity = Dictionary<RelativePath * Sha256Hash * Blake3Hash, FileVersion>()
        let savedManifestBackedByPathAndSha = Dictionary<RelativePath * Sha256Hash, List<FileVersion>>()
        let savedDirectoryVersionsById = Dictionary<DirectoryVersionId, DirectoryVersion>()

        for savedDirectoryVersion in savedDirectoryVersions do
            savedDirectoryVersionsById[savedDirectoryVersion.DirectoryVersionId] <- savedDirectoryVersion

            for savedFileVersion in savedDirectoryVersion.Files do
                if isManifestBackedFileVersion savedFileVersion then
                    savedManifestBackedByIdentity[uploadedFileVersionIdentity savedFileVersion] <- savedFileVersion

                    let pathAndShaIdentity = uploadedFileVersionPathAndShaIdentity savedFileVersion
                    let mutable savedFiles = Unchecked.defaultof<List<FileVersion>>

                    if not (savedManifestBackedByPathAndSha.TryGetValue(pathAndShaIdentity, &savedFiles)) then
                        savedFiles <- List<FileVersion>()
                        savedManifestBackedByPathAndSha[pathAndShaIdentity] <- savedFiles

                    savedFiles.Add(savedFileVersion)

        let directoryVersions = Dictionary<DirectoryVersionId, DirectoryVersion>()
        let localDirectoryVersionsById = Dictionary<DirectoryVersionId, LocalDirectoryVersion>()

        for localDirectoryVersion in localDirectoryVersions do
            localDirectoryVersionsById[localDirectoryVersion.DirectoryVersionId] <- localDirectoryVersion

        /// Builds command objects or parameters for execution.
        let rec buildDirectoryVersion (localDirectoryVersion: LocalDirectoryVersion) =
            if directoryVersions.ContainsKey localDirectoryVersion.DirectoryVersionId then
                directoryVersions[localDirectoryVersion.DirectoryVersionId]
            else
                let directoryVersion = localDirectoryVersion.ToDirectoryVersion

                for index in 0 .. directoryVersion.Files.Count - 1 do
                    let fileVersion = directoryVersion.Files[index]
                    let mutable uploadedFileVersion = Unchecked.defaultof<FileVersion>

                    if uploadedByIdentity.TryGetValue(uploadedFileVersionIdentity fileVersion, &uploadedFileVersion) then
                        directoryVersion.Files[index] <- uploadedFileVersion
                    else
                        let mutable savedManifestBackedFileVersion = Unchecked.defaultof<FileVersion>

                        if savedManifestBackedByIdentity.TryGetValue(uploadedFileVersionIdentity fileVersion, &savedManifestBackedFileVersion) then
                            directoryVersion.Files[index] <- savedManifestBackedFileVersion
                        else
                            match tryFindSingleTrustedPathShaMatch savedManifestBackedByPathAndSha fileVersion with
                            | Some savedManifestBackedFileVersion -> directoryVersion.Files[index] <- savedManifestBackedFileVersion
                            | None -> ()

                let localChildDirectories = List<LocalDirectoryVersion>()

                for childDirectoryId in directoryVersion.Directories do
                    let mutable localChildDirectoryVersion = Unchecked.defaultof<LocalDirectoryVersion>
                    let mutable savedChildDirectoryVersion = Unchecked.defaultof<DirectoryVersion>

                    if localDirectoryVersionsById.TryGetValue(childDirectoryId, &localChildDirectoryVersion) then
                        let childDirectoryVersion = buildDirectoryVersion localChildDirectoryVersion

                        localChildDirectories.Add(childDirectoryVersion.ToLocalDirectoryVersion localChildDirectoryVersion.LastWriteTimeUtc)
                    elif savedDirectoryVersionsById.TryGetValue(childDirectoryId, &savedChildDirectoryVersion) then
                        localChildDirectories.Add(savedChildDirectoryVersion.ToLocalDirectoryVersion localDirectoryVersion.LastWriteTimeUtc)
                    else
                        failwith
                            $"Unable to resolve child DirectoryVersionId '{childDirectoryId}' while recomputing DirectoryVersion '{directoryVersion.RelativePath}'."

                let localFiles =
                    directoryVersion.Files.Select(fun fileVersion -> fileVersion.ToLocalFileVersion localDirectoryVersion.LastWriteTimeUtc).ToList()

                let sha256Hash, blake3Hash = computeDirectoryVersionHashes directoryVersion.RelativePath localChildDirectories localFiles

                directoryVersion.Sha256Hash <- sha256Hash
                directoryVersion.Blake3Hash <- blake3Hash
                directoryVersions[directoryVersion.DirectoryVersionId] <- directoryVersion
                directoryVersion

        let uploadedDirectoryVersions = localDirectoryVersions |> Seq.map buildDirectoryVersion |> Seq.toList

        for uploadedDirectoryVersion in uploadedDirectoryVersions do
            let mutable localDirectoryVersion = Unchecked.defaultof<LocalDirectoryVersion>

            if localDirectoryVersionsById.TryGetValue(uploadedDirectoryVersion.DirectoryVersionId, &localDirectoryVersion) then
                let lastWriteTimeUtc = localDirectoryVersion.LastWriteTimeUtc
                let uploadedLocalDirectoryVersion = uploadedDirectoryVersion.ToLocalDirectoryVersion lastWriteTimeUtc

                // Keep each file's write time as read before its content was hashed, so the next scan opens only files written since.
                // The uploaded files were built from these local files, in the same order.
                let filesWithRecordedWriteTimes =
                    Seq.zip uploadedLocalDirectoryVersion.Files localDirectoryVersion.Files
                    |> Seq.map (fun (uploadedFile, recordedFile) -> { uploadedFile with LastWriteTimeUtc = recordedFile.LastWriteTimeUtc })
                    |> List<LocalFileVersion>

                localDirectoryVersion.Sha256Hash <- uploadedLocalDirectoryVersion.Sha256Hash
                localDirectoryVersion.Blake3Hash <- uploadedLocalDirectoryVersion.Blake3Hash
                localDirectoryVersion.Directories <- uploadedLocalDirectoryVersion.Directories
                localDirectoryVersion.Files <- filesWithRecordedWriteTimes
                localDirectoryVersion.Size <- uploadedLocalDirectoryVersion.Size

        List<DirectoryVersion>(uploadedDirectoryVersions)

    let applyUploadedFileVersionsToDirectoryVersions
        (uploadedFileVersions: IEnumerable<FileVersion>)
        (localDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        =
        applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions uploadedFileVersions Array.empty localDirectoryVersions

    /// Rebuilds a LocalDirectoryVersion with a new directory id after child file or directory changes.
    ///
    /// If this is a new subdirectory, the LocalDirectoryVersion will have just been created with empty subdirectory and file lists.
    let processChangedDirectoryVersion (newGraceStatus: GraceStatus) (previousDirectoryVersion: LocalDirectoryVersion) =

        // We process the deepest directories first, so we know any subdirectories of this one will already be in newGraceStatus.

        // Get LocalDirectoryVersion instances for the subdirectories of this DirectoryVersion.
        let subdirectoryVersions =
            if previousDirectoryVersion.Directories.Count > 0 then
                previousDirectoryVersion.Directories
                    .Select(fun directoryId ->
                        match newGraceStatus.Index.TryGetValue directoryId with
                        | true, localDirectoryVersion when localDirectoryVersion.DirectoryVersionId <> Guid.Empty -> Some localDirectoryVersion
                        | _ -> None)
                    .Where(fun opt -> Option.isSome opt)
                    .Select(fun opt -> Option.get opt)
                    .ToList()
            else
                List<LocalDirectoryVersion>()

        // Get the new SHA-256 hash for the updated contents of this directory.
        let newSha256Hash, newBlake3Hash =
            computeDirectoryVersionHashes previousDirectoryVersion.RelativePath subdirectoryVersions previousDirectoryVersion.Files

        let directoryInfo = DirectoryInfo(Path.Combine(Current().RootDirectory, previousDirectoryVersion.RelativePath))

        // Create a new LocalDirectoryVersion that contains a new Id and the updated SHA-256 hash.
        let newDirectoryVersion =
            LocalDirectoryVersion.CreateWithHashes
                (Guid.NewGuid())
                previousDirectoryVersion.OwnerId
                previousDirectoryVersion.OrganizationId
                previousDirectoryVersion.RepositoryId
                previousDirectoryVersion.RelativePath
                newSha256Hash
                newBlake3Hash
                previousDirectoryVersion.Directories
                previousDirectoryVersion.Files
                (getLocalDirectorySize previousDirectoryVersion.Files)
                directoryInfo.LastWriteTimeUtc

        newDirectoryVersion

    /// Determines if the given difference is for a directory, instead of a file.
    let isDirectoryChange (difference: FileSystemDifference) =
        match difference.FileSystemEntryType with
        | FileSystemEntryType.Directory -> true
        | FileSystemEntryType.File -> false

    /// Determines if the given difference is for a file, instead of a directory.
    let isFileChange difference = not <| isDirectoryChange difference

    /// Processes directory additions or changes.
    ///
    /// A new directory takes its owner, organization, and repository from the current configuration, like every other
    /// status builder, so the first save in a repository with no local status yet still names its repository.
    let private processDirectoryChange (newGraceStatus: GraceStatus) (previousGraceStatus: GraceStatus) (difference: FileSystemDifference) =

        let previousDirectoryVersion =
            previousGraceStatus.Index
                .FirstOrDefault((fun kvp -> kvp.Value.RelativePath = difference.RelativePath), KeyValuePair(Guid.Empty, LocalDirectoryVersion.Default))
                .Value

        if previousDirectoryVersion.DirectoryVersionId <> Guid.Empty then
            Some(processChangedDirectoryVersion newGraceStatus (previousDirectoryVersion.CopyForUpdate()))
        else
            let directoryInfo = DirectoryInfo(Path.Combine(Current().RootDirectory, difference.RelativePath))
            let sha256Hash, blake3Hash = computeDirectoryVersionHashes difference.RelativePath (List()) (List())

            Some(
                LocalDirectoryVersion.CreateWithHashes
                    (Guid.NewGuid())
                    (Current().OwnerId)
                    (Current().OrganizationId)
                    (Current().RepositoryId)
                    difference.RelativePath
                    sha256Hash
                    blake3Hash
                    (List())
                    (List())
                    0L
                    directoryInfo.LastWriteTimeUtc
            )

    /// The indexed paths stay fixed during the file loop. Grouping preserves the snapshot's order for duplicate paths.
    let private fileParentCandidates (index: GraceIndex) =
        let snapshot = lazy index.Values
        let byPath = lazy (snapshot.Value.ToLookup((fun dv -> dv.RelativePath), StringComparer.Ordinal))

        // Grouping 10,000 parents costs about 15 Values snapshots. Reuse one snapshot directly for small batches.
        let mutable directSearchesLeft = 16

        fun (path: RelativePath) ->
            if directSearchesLeft = 0 then
                byPath.Value[path]
            else
                directSearchesLeft <- directSearchesLeft - 1
                snapshot.Value :> IEnumerable<LocalDirectoryVersion>

    /// Adds a file to the changed parent or the first matching indexed parent.
    let private processFileAddition
        (fileVersion: LocalFileVersion)
        (changedDirectoryVersions: ConcurrentDictionary<RelativePath, LocalDirectoryVersion>)
        (parentCandidates: RelativePath -> IEnumerable<LocalDirectoryVersion>)
        (difference: FileSystemDifference)
        =
        let fileInfo = FileInfo(Path.Combine(Current().RootDirectory, difference.RelativePath))
        let relativeDirectoryPath = normalizeFilePath (getLocalRelativeDirectory fileInfo.DirectoryName (Current().RootDirectory))

        let directoryVersion =
            let mutable changedDirectoryVersion = LocalDirectoryVersion.Default

            if changedDirectoryVersions.TryGetValue(relativeDirectoryPath, &changedDirectoryVersion) then
                changedDirectoryVersion
            else
                (parentCandidates relativeDirectoryPath).FirstOrDefault((fun dv -> dv.RelativePath = relativeDirectoryPath), LocalDirectoryVersion.Default)

        directoryVersion.Files.Add(fileVersion)
        directoryVersion.Size <- directoryVersion.Files.Sum(fun file -> int64 (file.Size))
        let updated = directoryVersion

        changedDirectoryVersions.AddOrUpdate(directoryVersion.RelativePath, (fun _ -> updated), (fun _ _ -> updated))
        |> ignore

    /// Checks changed values before looking for the first matching indexed parent.
    let private processFileChange
        (fileVersion: LocalFileVersion)
        (changedDirectoryVersions: ConcurrentDictionary<RelativePath, LocalDirectoryVersion>)
        (parentCandidates: RelativePath -> IEnumerable<LocalDirectoryVersion>)
        (difference: FileSystemDifference)
        =
        let fileInfo = FileInfo(Path.Combine(Current().RootDirectory, difference.RelativePath))
        let relativeDirectoryPath = normalizeFilePath (getLocalRelativeDirectory fileInfo.DirectoryName (Current().RootDirectory))

        let directoryVersion =
            let alreadyChanged =
                changedDirectoryVersions.Values.FirstOrDefault((fun dv -> dv.RelativePath = relativeDirectoryPath), LocalDirectoryVersion.Default)

            if alreadyChanged.DirectoryVersionId <> Guid.Empty then
                alreadyChanged
            else
                (parentCandidates relativeDirectoryPath).First(fun dv -> dv.RelativePath = relativeDirectoryPath)

        let existingFileIndex = directoryVersion.Files.FindIndex(fun file -> file.RelativePath = difference.RelativePath)
        let existingFileVersion = directoryVersion.Files[existingFileIndex]

        if
            fileVersion.Sha256Hash <> existingFileVersion.Sha256Hash
            || fileVersion.Blake3Hash <> existingFileVersion.Blake3Hash
        then
            directoryVersion.Files.RemoveAt(existingFileIndex)
            directoryVersion.Files.Add(fileVersion)
            directoryVersion.Size <- directoryVersion.Files.Sum(fun file -> int64 (file.Size))
            let updated = directoryVersion

            changedDirectoryVersions.AddOrUpdate(directoryVersion.RelativePath, (fun _ -> updated), (fun _ _ -> updated))
            |> ignore

    /// Removes the file only when exactly one indexed parent matches.
    let private processFileDeletion
        (changedDirectoryVersions: ConcurrentDictionary<RelativePath, LocalDirectoryVersion>)
        (parentCandidates: RelativePath -> IEnumerable<LocalDirectoryVersion>)
        (difference: FileSystemDifference)
        =

        let fileInfo = FileInfo(Path.Combine(Current().RootDirectory, difference.RelativePath))
        let relativeDirectoryPath = normalizeFilePath (getLocalRelativeDirectory fileInfo.DirectoryName (Current().RootDirectory))

        let directoryVersion = (parentCandidates relativeDirectoryPath).Where(fun dv -> dv.RelativePath = relativeDirectoryPath).ToList()

        match directoryVersion.Count with
        | 0 -> ()
        | 1 ->
            let dv = directoryVersion[0]
            let index = dv.Files.FindIndex(fun file -> file.RelativePath = difference.RelativePath)
            dv.Files.RemoveAt(index)
            dv.Size <- dv.Files.Sum(fun file -> int64 (file.Size))
            let updated = dv

            changedDirectoryVersions.AddOrUpdate(dv.RelativePath, (fun _ -> updated), (fun _ _ -> updated))
            |> ignore
        | _ -> ()

    /// Rebuilds children before their parents, preserving the order that scan reports for paths at the same depth.
    let private processChangedDirectoriesBottomUp
        (previousGraceStatus: GraceStatus)
        (newGraceStatus: GraceStatus)
        (changedDirectoryVersions: ConcurrentDictionary<RelativePath, LocalDirectoryVersion>)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        =
        let levels = SortedList<int, HashSet<RelativePath>>()
        let mutable orderChanged = false

        /// Count segments once per queued path. Negative depths put the deepest level first.
        let enqueue path =
            let priority = -(countSegments path)

            match levels.TryGetValue priority with
            | true, paths -> paths.Add(path) |> ignore
            | _ -> levels.Add(priority, HashSet<RelativePath>([| path |], StringComparer.Ordinal))

            orderChanged <- true

        /// Replace all old links to this path before the parent is hashed, including IDs known only to the previous tree.
        let rec rebuild relativePath =
            let mutable previousDirectoryVersion = Unchecked.defaultof<LocalDirectoryVersion>

            if changedDirectoryVersions.TryRemove(relativePath, &previousDirectoryVersion) then
                let newDirectoryVersion = processChangedDirectoryVersion newGraceStatus previousDirectoryVersion
                newDirectoryVersions.Add(newDirectoryVersion)

                let mutable previous = Unchecked.defaultof<LocalDirectoryVersion>
                let foundPrevious = newGraceStatus.Index.TryRemove(previousDirectoryVersion.DirectoryVersionId, &previous)

                newGraceStatus.Index.TryAdd(newDirectoryVersion.DirectoryVersionId, newDirectoryVersion)
                |> ignore

                match getParentPath relativePath with
                | Some path ->
                    let mutable parent = Unchecked.defaultof<LocalDirectoryVersion>
                    let parentPending = changedDirectoryVersions.TryGetValue(path, &parent)

                    if not parentPending || parent.DirectoryVersionId = Guid.Empty then
                        parent <- newGraceStatus.Index.First(fun entry -> entry.Value.RelativePath = path).Value

                    parent.Directories.RemoveAll(fun directoryId ->
                        if foundPrevious && directoryId = previous.DirectoryVersionId then
                            true
                        else
                            let mutable directoryVersion = Unchecked.defaultof<LocalDirectoryVersion>

                            let found =
                                newGraceStatus.Index.TryGetValue(directoryId, &directoryVersion)
                                || previousGraceStatus.Index.TryGetValue(directoryId, &directoryVersion)

                            found && directoryVersion.RelativePath = relativePath)
                    |> ignore

                    parent.Directories.Add(newDirectoryVersion.DirectoryVersionId)
                    changedDirectoryVersions[path] <- parent

                    if not parentPending then
                        // With no other paths waiting, follow the remaining parents without splitting their paths.
                        if levels.Count = 0 then rebuild path else enqueue path
                | None -> ()

        if changedDirectoryVersions.Count = 1 then
            rebuild (changedDirectoryVersions.First().Key)
        else
            for KeyValue(path, _) in changedDirectoryVersions do
                enqueue path

        while levels.Count > 0 do
            let deepest = levels.GetValueAtIndex(0)

            if deepest.Count = 1 then
                levels.RemoveAt(0)
                rebuild (deepest.First())
            else
                // Removals preserve the order of the remaining keys. Adding a parent can resize the dictionary and reorder ties.
                use entries = changedDirectoryVersions.GetEnumerator()
                orderChanged <- false

                while not orderChanged && deepest.Count > 0 && entries.MoveNext() do
                    let path = entries.Current.Key

                    if deepest.Remove(path) then
                        if deepest.Count = 0 then
                            levels.RemoveAt(0)

                        rebuild path

    /// Normalizes Grace ids for directory difference path by keeping explicit scope values and clearing implicit child scopes.
    let private normalizeDirectoryDifferencePath (relativePath: RelativePath) =
        let normalized = normalizeFilePath $"{relativePath}"

        if normalized = Constants.RootDirectoryPath then
            Constants.RootDirectoryPath
        else
            normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

    /// Evaluates is directory path in subtree against parsed options and command state.
    let private isDirectoryPathInSubtree (subtreeRoot: RelativePath) (candidate: RelativePath) =
        let normalizedSubtreeRoot = normalizeDirectoryDifferencePath subtreeRoot
        let normalizedCandidate = normalizeDirectoryDifferencePath candidate

        normalizedCandidate.Equals(normalizedSubtreeRoot, StringComparison.Ordinal)
        || normalizedCandidate.StartsWith($"{normalizedSubtreeRoot}/", StringComparison.Ordinal)

    /// Coordinates select top level deleted directories behavior for this CLI command path.
    let private selectTopLevelDeletedDirectories (differences: IEnumerable<FileSystemDifference>) =
        let topLevelDeletedDirectories = List<RelativePath>()

        let deletedDirectories =
            differences
                .Where(fun difference -> isDirectoryChange difference && difference.DifferenceType = Delete)
                .Select(fun difference -> normalizeDirectoryDifferencePath difference.RelativePath)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(fun relativePath -> countSegments relativePath)

        for deletedDirectory in deletedDirectories do
            let ancestorAlreadyDeleted =
                topLevelDeletedDirectories
                |> Seq.exists (fun existingDeletedDirectory ->
                    not (existingDeletedDirectory.Equals(deletedDirectory, StringComparison.Ordinal))
                    && isDirectoryPathInSubtree existingDeletedDirectory deletedDirectory)

            if not ancestorAlreadyDeleted then
                topLevelDeletedDirectories.Add(deletedDirectory)

        topLevelDeletedDirectories

    /// Remove exact old spellings before comparing the remaining and added entries as a single snapshot.
    let internal tryFindSavePathCollision (status: GraceStatus) (differences: List<FileSystemDifference>) =
        let deleted = HashSet<FileSystemEntryType * RelativePath>()

        for difference in differences do
            if difference.DifferenceType = Delete then
                deleted.Add((difference.FileSystemEntryType, difference.RelativePath)) |> ignore

        /// A directory deletion can cover descendants that have no separate observation.
        let rec removedDirectory (path: RelativePath) =
            if deleted.Contains((FileSystemEntryType.Directory, path)) then
                true
            else
                let separator = path.LastIndexOf('/')

                separator > 0 && removedDirectory (path.Substring(0, separator))

        let paths =
            seq {
                for directory in status.Index.Values do
                    if deleted.Count = 0 || not (removedDirectory directory.RelativePath) then
                        yield directory.RelativePath

                        for file in directory.Files do
                            if not (deleted.Contains((FileSystemEntryType.File, file.RelativePath))) then
                                yield file.RelativePath

                for difference in differences do
                    if difference.DifferenceType = Add then
                        yield difference.RelativePath
            }

        tryFindRepositoryPathCollision paths

    /// Tries to map find surviving directory version and returns a GraceError instead of throwing on unsupported input.
    let private tryFindSurvivingDirectoryVersion
        (changedDirectoryVersions: ConcurrentDictionary<RelativePath, LocalDirectoryVersion>)
        (newGraceStatus: GraceStatus)
        (relativePath: RelativePath)
        =

        let mutable changedDirectoryVersion = LocalDirectoryVersion.Default

        if changedDirectoryVersions.TryGetValue(relativePath, &changedDirectoryVersion) then
            Some changedDirectoryVersion
        else
            let directoryVersion = newGraceStatus.Index.Values.FirstOrDefault((fun dv -> dv.RelativePath = relativePath), LocalDirectoryVersion.Default)

            if directoryVersion.DirectoryVersionId <> Guid.Empty then
                Some directoryVersion
            else
                None

    /// Coordinates rec behavior for this CLI command path.
    let rec private tryFindNearestSurvivingParentDirectoryVersion
        (changedDirectoryVersions: ConcurrentDictionary<RelativePath, LocalDirectoryVersion>)
        (newGraceStatus: GraceStatus)
        (relativePath: RelativePath)
        =

        match getParentPath relativePath with
        | None -> None
        | Some parentPath ->
            match tryFindSurvivingDirectoryVersion changedDirectoryVersions newGraceStatus parentPath with
            | Some parentDirectoryVersion -> Some parentDirectoryVersion
            | None -> tryFindNearestSurvivingParentDirectoryVersion changedDirectoryVersions newGraceStatus parentPath

    /// Coordinates process directory deletion behavior for this CLI command path.
    let private processDirectoryDeletion
        (changedDirectoryVersions: ConcurrentDictionary<RelativePath, LocalDirectoryVersion>)
        (newGraceStatus: GraceStatus)
        (relativePath: RelativePath)
        =

        if relativePath = Constants.RootDirectoryPath then
            ()
        else
            let deletedDirectoryVersions = newGraceStatus.Index.Values.Where(fun dv -> isDirectoryPathInSubtree relativePath dv.RelativePath).ToList()

            let deletedDirectoryVersion = deletedDirectoryVersions.FirstOrDefault((fun dv -> dv.RelativePath = relativePath), LocalDirectoryVersion.Default)

            if deletedDirectoryVersion.DirectoryVersionId <> Guid.Empty then
                for deletedDirectoryVersion in deletedDirectoryVersions do
                    let mutable removedDirectoryVersion = LocalDirectoryVersion.Default

                    newGraceStatus.Index.TryRemove(deletedDirectoryVersion.DirectoryVersionId, &removedDirectoryVersion)
                    |> ignore

                    let mutable changedRemovedDirectoryVersion = LocalDirectoryVersion.Default

                    changedDirectoryVersions.TryRemove(deletedDirectoryVersion.RelativePath, &changedRemovedDirectoryVersion)
                    |> ignore

                match tryFindNearestSurvivingParentDirectoryVersion changedDirectoryVersions newGraceStatus relativePath with
                | Some parentDirectoryVersion ->
                    parentDirectoryVersion.Directories.Remove(deletedDirectoryVersion.DirectoryVersionId)
                    |> ignore

                    changedDirectoryVersions.AddOrUpdate(
                        parentDirectoryVersion.RelativePath,
                        (fun _ -> parentDirectoryVersion),
                        (fun _ _ -> parentDirectoryVersion)
                    )
                    |> ignore
                | None -> ()

    /// An ordinary edit can reuse a projected child that the server has never seen. Include those ancestors in the existing batch.
    let internal includeFilteredAncestors (libraries: string array) (status: GraceStatus) (batch: List<LocalDirectoryVersion>) =
        let comparison =
            if runningOnWindows then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal

        let included = HashSet<_>(batch |> Seq.map _.DirectoryVersionId)

        for directory in status.Index.Values do
            let prefix = string directory.RelativePath + "/"

            if
                libraries
                |> Array.exists (fun library -> library.StartsWith(prefix, comparison))
            then
                if included.Add directory.DirectoryVersionId then
                    batch.Add directory

    /// Applies differences to Grace Status and returns it with the new DirectoryVersions. When added or changed files can't be read,
    /// its error names them all and previousGraceStatus hasn't changed.
    let getNewGraceStatusAndDirectoryVersions (previousGraceStatus: GraceStatus) (differences: IEnumerable<FileSystemDifference>) =
        task {
            if parseResult |> isOutputFormat "Verbose" then
                logToAnsiConsole Colors.Verbose $"In getNewGraceStatusAndDirectoryVersions: differences:{Environment.NewLine}{serialize differences}"

            // Read every added and changed file first. The new index shares its LocalDirectoryVersions with previousGraceStatus, so a
            // read that failed after an update would leave previousGraceStatus partly changed.
            let fileChanges = List<FileSystemDifference * LocalFileVersion option>()
            let failedReads = List<IOException>()

            for difference in differences.Where(fun d -> isFileChange d) do
                match difference.DifferenceType with
                | Add
                | Change ->
                    try
                        let! fileVersion = readRequiredFileVersion (FileInfo(Path.Combine(Current().RootDirectory, difference.RelativePath)))
                        fileChanges.Add((difference, Some fileVersion))
                    with :? IOException as ex ->
                        failedReads.Add(ex)
                | Delete -> fileChanges.Add((difference, None))

            raiseFileFailures failedReads

            let changedDirectoryVersions = ConcurrentDictionary<RelativePath, LocalDirectoryVersion>()
            let index = GraceIndex()

            for KeyValue(id, directory) in previousGraceStatus.Index do
                index[id] <- directory.CopyForUpdate()

            let mutable newGraceStatus = { previousGraceStatus with Index = index }

            // Process directory changes (Add/Change/Delete)
            for difference in differences.Where(fun d -> isDirectoryChange d) do
                match difference.DifferenceType with
                | Add
                | Change ->
                    match processDirectoryChange newGraceStatus previousGraceStatus difference with
                    | Some newDirectoryVersion ->
                        let previousDirectoryVersions = newGraceStatus.Index.Values.Where(fun dv -> dv.RelativePath = difference.RelativePath)

                        let mutable previous = LocalDirectoryVersion.Default
                        // Remove the previous directory version from the index.
                        for previousDirectoryVersion in previousDirectoryVersions do
                            newGraceStatus.Index.TryRemove(previousDirectoryVersion.DirectoryVersionId, &previous)
                            |> ignore

                        // Add the new directory version to the index.
                        newGraceStatus.Index.AddOrUpdate(
                            newDirectoryVersion.DirectoryVersionId,
                            (fun _ -> newDirectoryVersion),
                            (fun _ _ -> newDirectoryVersion)
                        )
                        |> ignore

                        if difference.DifferenceType = Add then
                            changedDirectoryVersions.AddOrUpdate(difference.RelativePath, (fun _ -> newDirectoryVersion), (fun _ _ -> newDirectoryVersion))
                            |> ignore
                    | None -> ()
                | Delete -> ()

            for deletedDirectory in selectTopLevelDeletedDirectories differences do
                processDirectoryDeletion changedDirectoryVersions newGraceStatus deletedDirectory

            // Process file changes (Add/Change/Delete)
            let parentCandidates = fileParentCandidates newGraceStatus.Index

            for (difference, fileVersion) in fileChanges do
                match fileVersion with
                | Some fileVersion when difference.DifferenceType = Add -> processFileAddition fileVersion changedDirectoryVersions parentCandidates difference
                | Some fileVersion -> processFileChange fileVersion changedDirectoryVersions parentCandidates difference
                | None -> processFileDeletion changedDirectoryVersions parentCandidates difference

            // Recursively process changed directories from leaf to root
            let newDirectoryVersions = List<LocalDirectoryVersion>()
            processChangedDirectoriesBottomUp previousGraceStatus newGraceStatus changedDirectoryVersions newDirectoryVersions

            if newDirectoryVersions.Count > 0 then
                let rootExists =
                    newGraceStatus.Index.Values
                        .FirstOrDefault((fun dv -> dv.RelativePath = Constants.RootDirectoryPath), LocalDirectoryVersion.Default)
                        .DirectoryVersionId
                    <> Guid.Empty

                if rootExists then
                    let newRootDirectoryVersion = getRootDirectoryVersion newGraceStatus

                    newGraceStatus <-
                        { newGraceStatus with
                            RootDirectoryId = newRootDirectoryVersion.DirectoryVersionId
                            RootDirectorySha256Hash = newRootDirectoryVersion.Sha256Hash
                            RootDirectoryBlake3Hash = newRootDirectoryVersion.Blake3Hash
                        }

                if
                    catalogForCommand.Value.IsSome
                    && (LocalStateDb.readSwitchSource (getLocalStateDbPath ()) previousGraceStatus.RootDirectoryId
                        |> Option.isSome)
                then
                    let! libraries = workingTreeLibraries ()
                    includeFilteredAncestors libraries newGraceStatus newDirectoryVersions

                return (newGraceStatus, newDirectoryVersions)
            else
                return (previousGraceStatus, newDirectoryVersions)
        }

    /// Ensures that the provided directory versions are uploaded to Grace Server.
    /// This will add new directory versions, and ignore existing directory versions, as they are immutable.
    let saveDirectoryVersions (directoryVersions: IEnumerable<DirectoryVersion>) correlationId =
        let saveParameters = SaveDirectoryVersionsParameters(BranchId = string (Current().BranchId))
        saveParameters.OwnerId <- $"{Current().OwnerId}"
        saveParameters.OwnerName <- Current().OwnerName
        saveParameters.OrganizationId <- $"{Current().OrganizationId}"
        saveParameters.OrganizationName <- Current().OrganizationName
        saveParameters.RepositoryId <- $"{Current().RepositoryId}"
        saveParameters.RepositoryName <- Current().RepositoryName
        saveParameters.CorrelationId <- correlationId
        saveParameters.DirectoryVersions <- directoryVersions.ToList()

        DirectoryVersion.SaveDirectoryVersions saveParameters


    /// Reads saved directory versions for root directory from ParseResult, local configuration, or Grace ids.
    let getSavedDirectoryVersionsForRootDirectory (rootDirectoryId: DirectoryVersionId) (correlationId: CorrelationId) =
        task {
            if rootDirectoryId = DirectoryVersionId.Empty then
                return Ok Array.empty
            else
                let current = Current()

                let parameters =
                    GetParameters(
                        OwnerId = $"{current.OwnerId}",
                        OwnerName = current.OwnerName,
                        OrganizationId = $"{current.OrganizationId}",
                        OrganizationName = current.OrganizationName,
                        RepositoryId = $"{current.RepositoryId}",
                        RepositoryName = current.RepositoryName,
                        DirectoryVersionId = $"{rootDirectoryId}",
                        CorrelationId = correlationId
                    )

                match! DirectoryVersion.GetDirectoryVersionsRecursive parameters with
                | Ok returnValue ->
                    return
                        Ok(
                            returnValue.ReturnValue
                            |> Seq.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion)
                            |> Seq.toArray
                        )
                | Error error -> return Error error
        }

    /// Adds the previous status's DirectoryVersions that the saved-tree read did not return, so recomputing a save's new
    /// DirectoryVersions resolves every unchanged child from the CLI's own record. The server's recursive read leaves out
    /// a child it no longer has; that child then reaches SaveDirectoryVersions, whose typed missing answer starts recovery.
    let withPreviousStatusDirectoryVersions (previousGraceStatus: GraceStatus) (savedDirectoryVersions: DirectoryVersion array) =
        let savedDirectoryVersionIds =
            HashSet<DirectoryVersionId>(
                savedDirectoryVersions
                |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
            )

        let unreturnedDirectoryVersions =
            previousGraceStatus.Index.Values
            |> Seq.filter (fun localDirectoryVersion -> not (savedDirectoryVersionIds.Contains localDirectoryVersion.DirectoryVersionId))
            |> Seq.map (fun localDirectoryVersion -> localDirectoryVersion.ToDirectoryVersion)

        Seq.append savedDirectoryVersions unreturnedDirectoryVersions |> Seq.toArray

    /// Reads one DirectoryVersion's state. A DirectoryVersion the server does not have answers with the typed missing id.
    let getDirectoryVersionForRecovery (directoryVersionId: DirectoryVersionId) (correlationId: CorrelationId) =
        task {
            let current = Current()

            let parameters =
                GetParameters(
                    OwnerId = $"{current.OwnerId}",
                    OwnerName = current.OwnerName,
                    OrganizationId = $"{current.OrganizationId}",
                    OrganizationName = current.OrganizationName,
                    RepositoryId = $"{current.RepositoryId}",
                    RepositoryName = current.RepositoryName,
                    DirectoryVersionId = $"{directoryVersionId}",
                    CorrelationId = correlationId
                )

            match! DirectoryVersion.Get parameters with
            | Ok returnValue -> return Ok returnValue.ReturnValue
            | Error error -> return Error error
        }

    /// The server calls and local steps a save uses to recover from DirectoryVersions the server no longer has.
    /// Injected so tests can count every call a save makes.
    type MissingDirectoryVersionRecoveryOperations =
        {
            /// Sends DirectoryVersions to SaveDirectoryVersions.
            SaveDirectoryVersions: List<DirectoryVersion> -> Task<Result<unit, GraceError>>
            /// Makes one file's bytes available in the local object cache, returning false when the working copy no
            /// longer has bytes with the file's SHA-256 and BLAKE3 hashes.
            EnsureLocalFileContent: LocalFileVersion -> Task<bool>
            /// Uploads file contents the server lacks and returns the FileVersions to reference.
            UploadFileVersions: seq<LocalFileVersion> -> Task<Result<FileVersion array, GraceError>>
            /// Creates a fresh DirectoryVersionId for a rebuilt DirectoryVersion.
            NewDirectoryVersionId: unit -> DirectoryVersionId
            /// Reads one DirectoryVersion's state, to classify a DirectoryVersion under a missing one during recovery.
            GetDirectoryVersion: DirectoryVersionId -> Task<Result<Grace.Types.DirectoryVersion.DirectoryVersionDto, GraceError>>
        }

    /// The local status and DirectoryVersions a save holds after its DirectoryVersion upload.
    type DirectoryVersionUploadOutcome =
        {
            /// The status whose root the save's Reference names.
            GraceStatus: GraceStatus
            /// The DirectoryVersions to write into local status after the Reference is created.
            NewDirectoryVersions: List<LocalDirectoryVersion>
            /// The server's DirectoryVersions this save already holds in memory: its saved-tree read and what it sent.
            /// Recovery reuses their FileVersions when it relinks one; it never reads them again.
            KnownDirectoryVersions: DirectoryVersion array
            /// True when a recovery rebuilt DirectoryVersions, so local status must take the rebuilt ids.
            Recovered: bool
        }

    /// Copies the missing DirectoryVersionIds `source` reports onto `error` as its typed property, so an error that
    /// wraps the server's answer in more text still carries them to the renderer.
    let withMissingDirectoryVersionIdsFrom (source: GraceError) (error: GraceError) =
        match Grace.Types.DirectoryVersion.MissingDirectoryVersions.get source with
        | [||] -> error
        | missingIds -> error |> Grace.Types.DirectoryVersion.MissingDirectoryVersions.addTo missingIds

    /// A save's DirectoryVersions after a rebuild of the ones the server no longer has.
    type internal RebuiltDirectoryVersions =
        {
            /// The status whose affected DirectoryVersions now carry fresh ids.
            GraceStatus: GraceStatus
            /// The DirectoryVersions to write into local status after the Reference is created.
            NewDirectoryVersions: List<LocalDirectoryVersion>
            /// The DirectoryVersions to send in the single retry.
            DirectoryVersionsToSave: List<DirectoryVersion>
        }

    /// The message tail for a recovery that stops: what the save did and did not change.
    let private recoveryStoppedText =
        "The save stopped before creating a Reference, so the branch and local status are unchanged; file contents and DirectoryVersions it already sent stay on the server without a Reference."

    /// Whether the save holds a FileVersion for a local file: same path and SHA-256, and the same BLAKE3 unless the local
    /// one is blank. This is the match the rebuild uses to reuse a held FileVersion.
    let private holdsFileVersion (heldByPathAndSha: Dictionary<RelativePath * Sha256Hash, List<FileVersion>>) (fileVersion: LocalFileVersion) =
        match heldByPathAndSha.TryGetValue((fileVersion.RelativePath, fileVersion.Sha256Hash)) with
        | true, held ->
            held
            |> Seq.exists (fun heldFileVersion ->
                heldFileVersion.Blake3Hash = fileVersion.Blake3Hash
                || String.IsNullOrWhiteSpace(string fileVersion.Blake3Hash))
        | _ -> false

    /// Indexes FileVersions by path and SHA-256.
    let private indexFileVersions (fileVersions: FileVersion seq) =
        let heldByPathAndSha = Dictionary<RelativePath * Sha256Hash, List<FileVersion>>()

        for fileVersion in fileVersions do
            let key = (fileVersion.RelativePath, fileVersion.Sha256Hash)

            match heldByPathAndSha.TryGetValue key with
            | true, held -> held.Add fileVersion
            | _ -> heldByPathAndSha[key] <- List<FileVersion>([ fileVersion ])

        heldByPathAndSha

    /// The files a rebuild resends through the storage path: every file of a missing DirectoryVersion, and every file of a
    /// relinked one that the save holds no FileVersion for, distinct by path and hashes.
    let private resendableFiles (heldFileVersions: FileVersion array) (missing: HashSet<DirectoryVersionId>) (affectedInOrder: LocalDirectoryVersion array) =
        let heldByPathAndSha = indexFileVersions heldFileVersions

        affectedInOrder
        |> Seq.collect (fun ldv ->
            if missing.Contains ldv.DirectoryVersionId then
                ldv.Files :> seq<LocalFileVersion>
            else
                ldv.Files
                |> Seq.filter (fun fileVersion -> not (holdsFileVersion heldByPathAndSha fileVersion)))
        |> Seq.distinctBy (fun fileVersion -> fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash)
        |> Seq.toArray

    /// The DirectoryVersionIds a previous-tree read declares, through the root or a returned DirectoryVersion's children,
    /// but does not return. Checked in memory on the response the save already has; an empty array means it is complete.
    let savedTreeGaps (rootDirectoryId: DirectoryVersionId) (savedDirectoryVersions: DirectoryVersion array) =
        let returned =
            HashSet<DirectoryVersionId>(
                savedDirectoryVersions
                |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
            )

        Seq.append
            [ rootDirectoryId ]
            (savedDirectoryVersions
             |> Seq.collect (fun directoryVersion -> directoryVersion.Directories))
        |> Seq.filter (fun directoryVersionId ->
            directoryVersionId <> DirectoryVersionId.Empty
            && not (returned.Contains directoryVersionId))
        |> Seq.distinct
        |> Seq.toArray

    /// Only unchanged files in rebuilt DirectoryVersions need saved references. The upload supplies the rest.
    let private tryLocalSavedTree (previous: GraceStatus) (newDirectories: seq<LocalDirectoryVersion>) (uploaded: FileVersion array) =
        let uploadedIds = HashSet<_>(uploaded |> Seq.map uploadedFileVersionIdentity)
        let required = HashSet<RelativePath * Sha256Hash * Blake3Hash * int64>()

        for directory in newDirectories do
            for file in directory.Files do
                if not (uploadedIds.Contains((file.RelativePath, file.Sha256Hash, file.Blake3Hash))) then
                    required.Add((file.RelativePath, file.Sha256Hash, file.Blake3Hash, file.Size))
                    |> ignore

        let saved = List<DirectoryVersion>()
        let mutable complete = true

        for KeyValue(id, local) in previous.Index do
            if complete then
                let directory = local.ToDirectoryVersion
                complete <- id = local.DirectoryVersionId

                for i in 0 .. local.Files.Count - 1 do
                    let file = local.Files[i]

                    if required.Remove((file.RelativePath, file.Sha256Hash, file.Blake3Hash, file.Size)) then
                        match trySavedContentReference id file with
                        | Some reference ->
                            directory.Files[i].ContentReference <- reference
                            directory.Files[i].CreatedAt <- file.CreatedAt
                        | None -> complete <- false

                saved.Add directory

        if
            complete
            && required.Count = 0
            && Result.isOk (LocalStateDb.validateCompleteStatusTree previous)
        then
            Some(saved.ToArray())
        else
            None

    /// Diff and switch prepare a Save directly and keep their existing error handling on a failed read.
    let internal getSavedDirectoryVersionsForSave previous newDirectories uploaded correlationId =
        match tryLocalSavedTree previous newDirectories uploaded with
        | Some saved -> Task.FromResult(Ok saved)
        | None ->
            let source =
                match LocalStateDb.readSwitchSource (getLocalStateDbPath ()) previous.RootDirectoryId with
                | Some(_, original, _, _) -> original
                | None -> previous.RootDirectoryId

            getSavedDirectoryVersionsForRootDirectory source correlationId

    /// When a changed save's previous-tree read is missing DirectoryVersions (the root is gone, or a 200 leaves some
    /// out), unchanged files that lived only in the missing ones have no FileVersion to reuse. Resends just those files,
    /// the ones neither this save's upload nor the read holds, through the storage path, which answers with a reference the
    /// server accepts and transfers only bytes it lacks. Runs only on that path. Returns the FileVersions to use, or names
    /// every file the working copy no longer has.
    let reconstructFileVersionsForIncompleteSavedTree
        (operations: MissingDirectoryVersionRecoveryOperations)
        (newDirectoryVersions: seq<LocalDirectoryVersion>)
        (savedDirectoryVersions: DirectoryVersion array)
        (uploadedFileVersions: FileVersion array)
        : Task<Result<FileVersion array, GraceError>>
        =
        task {
            let heldByPathAndSha =
                indexFileVersions (
                    Seq.append
                        uploadedFileVersions
                        (savedDirectoryVersions
                         |> Seq.collect (fun directoryVersion -> directoryVersion.Files))
                )

            let unreferencedFiles =
                newDirectoryVersions
                |> Seq.collect (fun ldv -> ldv.Files)
                |> Seq.filter (fun fileVersion -> not (holdsFileVersion heldByPathAndSha fileVersion))
                |> Seq.distinctBy (fun fileVersion -> fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash)
                |> Seq.toArray

            if unreferencedFiles.Length = 0 then
                return Ok uploadedFileVersions
            else
                let unavailablePaths = List<string>()

                for fileVersion in unreferencedFiles do
                    let! available = operations.EnsureLocalFileContent fileVersion

                    if not available then
                        unavailablePaths.Add(string fileVersion.RelativePath)

                if unavailablePaths.Count > 0 then
                    let pathsText = String.Join(", ", unavailablePaths |> Seq.distinct |> Seq.sort)

                    return
                        Error(
                            GraceError.Create
                                $"The server no longer has all of this save's previous tree, and the working copy no longer has these unchanged files to resend: {pathsText}. {recoveryStoppedText}"
                                (generateCorrelationId ())
                        )
                else
                    match! operations.UploadFileVersions unreferencedFiles with
                    | Error error -> return Error error
                    | Ok resentFileVersions -> return Ok(Array.append uploadedFileVersions resentFileVersions)
        }

    /// Resolves a changed save's previous-tree read into the saved DirectoryVersions and the FileVersions to build its new
    /// DirectoryVersions from. A typed missing answer is not a failure, and neither is a 200 that leaves DirectoryVersions
    /// out: the save proceeds, resending unchanged files it has no reference for, and its own answer names what the server
    /// lacks. A complete read costs nothing extra. Any other failure is returned.
    let resolveSavedTreeFileVersions
        (operations: MissingDirectoryVersionRecoveryOperations)
        (previousRootDirectoryId: DirectoryVersionId)
        (savedDirectoryVersionsResult: Result<DirectoryVersion array, GraceError>)
        (newDirectoryVersions: seq<LocalDirectoryVersion>)
        (uploadedFileVersions: FileVersion array)
        : Task<Result<DirectoryVersion array * FileVersion array, GraceError>>
        =
        task {
            match savedDirectoryVersionsResult with
            | Ok savedDirectoryVersions when (savedTreeGaps previousRootDirectoryId savedDirectoryVersions).Length = 0 ->
                return Ok(savedDirectoryVersions, uploadedFileVersions)
            | Ok savedDirectoryVersions ->
                match! reconstructFileVersionsForIncompleteSavedTree operations newDirectoryVersions savedDirectoryVersions uploadedFileVersions with
                | Ok fileVersions -> return Ok(savedDirectoryVersions, fileVersions)
                | Error reconstructError -> return Error reconstructError
            | Error error ->
                match Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error with
                | [||] -> return Error error
                | _ ->
                    match! reconstructFileVersionsForIncompleteSavedTree operations newDirectoryVersions Array.empty uploadedFileVersions with
                    | Ok fileVersions -> return Ok(Array.empty<DirectoryVersion>, fileVersions)
                    | Error reconstructError -> return Error reconstructError
        }

    /// Local references describe the previous tree, but only a server read establishes which files recovery can skip.
    let internal resolveSaveInputs
        operations
        (previous: GraceStatus)
        (readTree: DirectoryVersionId -> Task<Result<DirectoryVersion array, GraceError>>)
        newDirectories
        uploaded
        =
        task {
            match tryLocalSavedTree previous newDirectories uploaded with
            | Some saved -> return Ok(saved, uploaded, Array.empty)
            | None ->
                let! read = readTree previous.RootDirectoryId
                let! resolved = resolveSavedTreeFileVersions operations previous.RootDirectoryId read newDirectories uploaded

                return resolved |> Result.map (fun (saved, files) -> saved, files, saved)
        }

    /// Classifies the DirectoryVersions under the reported missing ones and returns every missing id, reported or found.
    ///
    /// The server names only the missing DirectoryVersions it saw: a child of what a save sent, or a gap in a Reference's
    /// traversal. Their descendants are unknown, so each is read once with /directory/get. Only an answer about the queried
    /// id counts as evidence: that id's record with DeletedAt, or a typed missing answer naming exactly that id, means
    /// missing (the server answers a read of an actor with no state with that typed answer, never a default record); that id's record without DeletedAt survives and keeps its id. A record for another
    /// id, a missing answer naming other ids, or any other failure stops recovery. This runs only after a typed missing
    /// answer, so a healthy save makes none of these reads.
    let private classifyMissingSubtrees
        (operations: MissingDirectoryVersionRecoveryOperations)
        (byId: Dictionary<DirectoryVersionId, LocalDirectoryVersion>)
        (thisSaveIds: HashSet<DirectoryVersionId>)
        (reportedMissingIds: DirectoryVersionId array)
        (survivors: List<DirectoryVersion>)
        correlationId
        : Task<Result<HashSet<DirectoryVersionId>, GraceError>>
        =
        task {
            let missing = HashSet<DirectoryVersionId>(reportedMissingIds)
            let visited = HashSet<DirectoryVersionId>(reportedMissingIds)
            let pending = Queue<DirectoryVersionId>()
            let mutable failure = None

            let enqueueChildren (id: DirectoryVersionId) =
                for childId in byId[id].Directories do
                    if byId.ContainsKey childId && visited.Add childId then
                        pending.Enqueue childId

            for reportedId in reportedMissingIds do
                enqueueChildren reportedId

            while failure.IsNone && pending.Count > 0 do
                let id = pending.Dequeue()

                // This save's own DirectoryVersions are in its request, not unknown, so they are not read.
                if thisSaveIds.Contains id then
                    enqueueChildren id
                else
                    match! operations.GetDirectoryVersion id with
                    | Ok directoryVersionDto when
                        directoryVersionDto.DirectoryVersion.DirectoryVersionId = id
                        && directoryVersionDto.DeletedAt.IsSome
                        ->
                        missing.Add id |> ignore
                        enqueueChildren id
                    | Ok directoryVersionDto when directoryVersionDto.DirectoryVersion.DirectoryVersionId = id ->
                        survivors.Add directoryVersionDto.DirectoryVersion
                        enqueueChildren id
                    | Ok directoryVersionDto ->
                        failure <-
                            Some(
                                GraceError.Create
                                    $"Reading DirectoryVersion '{id}' to recover a save returned DirectoryVersion '{directoryVersionDto.DirectoryVersion.DirectoryVersionId}' instead. {recoveryStoppedText}"
                                    correlationId
                            )
                    | Error error when Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error = [| id |] ->
                        missing.Add id |> ignore
                        enqueueChildren id
                    | Error error when
                        Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error
                        |> Array.isEmpty
                        |> not
                        ->
                        let namedText = String.Join(", ", Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error)

                        failure <-
                            Some(
                                GraceError.Create
                                    $"Reading DirectoryVersion '{id}' to recover a save answered that other DirectoryVersions are missing: {namedText}. {recoveryStoppedText}"
                                    error.CorrelationId
                            )
                    | Error error ->
                        failure <-
                            Some(
                                GraceError.Create
                                    $"Reading DirectoryVersion '{id}' to recover a save failed: {error.Error} {recoveryStoppedText}"
                                    error.CorrelationId
                            )

            match failure with
            | Some error -> return Error error
            | None -> return Ok missing
        }

    /// Rebuilds the DirectoryVersions the server no longer has, and relinks their ancestors up to the root, with fresh
    /// ids. A DirectoryVersion under a missing one is read once to learn whether the server still has it; survivors keep
    /// their ids. The missing DirectoryVersions' files are checked locally and resent through the storage path. A relinked
    /// ancestor reuses the FileVersions the save already holds for its files; a file it holds none for is resent too, so it
    /// keeps the server's reference (a manifest, when that is all the server has). Fails, before any upload or new id, when
    /// the working copy no longer has a file the rebuild needs, naming every such path, and fails before the retry if any
    /// rebuilt DirectoryVersion's hash differs from the one it replaces.
    let private rebuildMissingDirectoryVersions
        (operations: MissingDirectoryVersionRecoveryOperations)
        (graceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (directoryVersionsToSave: List<DirectoryVersion>)
        (knownDirectoryVersions: DirectoryVersion array)
        (reportedMissingIds: DirectoryVersionId array)
        : Task<Result<RebuiltDirectoryVersions, GraceError>>
        =
        task {
            let correlationId = generateCorrelationId ()
            let byId = Dictionary<DirectoryVersionId, LocalDirectoryVersion>()

            for localDirectoryVersion in graceStatus.Index.Values do
                byId[localDirectoryVersion.DirectoryVersionId] <- localDirectoryVersion

            for localDirectoryVersion in newDirectoryVersions do
                byId[localDirectoryVersion.DirectoryVersionId] <- localDirectoryVersion

            let root = getRootDirectoryVersion graceStatus

            // Walk the tree from the root, recording each DirectoryVersion's parent and a parents-first order.
            let parentOf = Dictionary<DirectoryVersionId, DirectoryVersionId>()
            let treeOrder = List<LocalDirectoryVersion>()
            let pending = Queue<LocalDirectoryVersion>()

            if byId.ContainsKey root.DirectoryVersionId then
                pending.Enqueue byId[root.DirectoryVersionId]

            while pending.Count > 0 do
                let current = pending.Dequeue()
                treeOrder.Add current

                for childId in current.Directories do
                    match byId.TryGetValue childId with
                    | true, child when not (parentOf.ContainsKey childId) ->
                        parentOf[childId] <- current.DirectoryVersionId
                        pending.Enqueue child
                    | _ -> ()

            let inTree = HashSet<DirectoryVersionId>(treeOrder |> Seq.map (fun ldv -> ldv.DirectoryVersionId))

            let unknownIds = reportedMissingIds |> Array.filter (fun id -> not (inTree.Contains id))

            if unknownIds.Length > 0 then
                let unknownText = String.Join(", ", unknownIds)

                return
                    Error(
                        GraceError.Create
                            $"The server no longer has DirectoryVersions this save does not hold locally, so they cannot be rebuilt: {unknownText}."
                            correlationId
                    )
            else
                let thisSaveIds = HashSet<DirectoryVersionId>(newDirectoryVersions |> Seq.map (fun ldv -> ldv.DirectoryVersionId))

                let survivors = List<DirectoryVersion>()

                match! classifyMissingSubtrees operations byId thisSaveIds reportedMissingIds survivors correlationId with
                | Error error -> return Error error
                | Ok missing ->
                    // Affected: every missing DirectoryVersion and its ancestors up to the root. Survivors keep their ids.
                    let affected = HashSet<DirectoryVersionId>(missing)

                    for missingId in missing do
                        let mutable ancestor = missingId

                        while parentOf.ContainsKey ancestor do
                            ancestor <- parentOf[ancestor]
                            affected.Add ancestor |> ignore

                    let affectedInOrder =
                        treeOrder
                        |> Seq.filter (fun ldv -> affected.Contains ldv.DirectoryVersionId)
                        |> Seq.toArray

                    // The FileVersions the save already holds: what it sent, what it read, and the survivors it classified.
                    let heldFileVersions =
                        Seq.concat
                            [
                                directoryVersionsToSave :> seq<DirectoryVersion>
                                knownDirectoryVersions
                                survivors
                            ]
                        |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
                        |> Seq.toArray

                    let missingFiles = resendableFiles heldFileVersions missing affectedInOrder

                    let unavailablePaths = List<string>()

                    for fileVersion in missingFiles do
                        let! available = operations.EnsureLocalFileContent fileVersion

                        if not available then
                            unavailablePaths.Add(string fileVersion.RelativePath)

                    if unavailablePaths.Count > 0 then
                        let pathsText = String.Join(", ", unavailablePaths |> Seq.distinct |> Seq.sort)

                        return
                            Error(
                                GraceError.Create
                                    $"The server no longer has DirectoryVersions this save needs, and the working copy no longer has these files to rebuild them: {pathsText}. {recoveryStoppedText}"
                                    correlationId
                            )
                    else
                        let! uploadResult =
                            if missingFiles.Length = 0 then
                                Task.FromResult(Ok Array.empty<FileVersion>)
                            else
                                operations.UploadFileVersions missingFiles

                        match uploadResult with
                        | Error error -> return Error error
                        | Ok uploadedFileVersions ->
                            let freshIds = Dictionary<DirectoryVersionId, DirectoryVersionId>()

                            for ldv in affectedInOrder do
                                freshIds[ldv.DirectoryVersionId] <- operations.NewDirectoryVersionId()

                            let remap (id: DirectoryVersionId) =
                                match freshIds.TryGetValue id with
                                | true, freshId -> freshId
                                | _ -> id

                            let rebuiltLocals =
                                affectedInOrder
                                |> Array.map (fun ldv ->
                                    LocalDirectoryVersion.CreateWithHashes
                                        (remap ldv.DirectoryVersionId)
                                        ldv.OwnerId
                                        ldv.OrganizationId
                                        ldv.RepositoryId
                                        ldv.RelativePath
                                        ldv.Sha256Hash
                                        ldv.Blake3Hash
                                        (List<DirectoryVersionId>(ldv.Directories |> Seq.map remap))
                                        (List<LocalFileVersion>(ldv.Files))
                                        ldv.Size
                                        ldv.LastWriteTimeUtc)

                            let unaffectedDirectoryVersions =
                                byId.Values
                                |> Seq.filter (fun ldv -> not (affected.Contains ldv.DirectoryVersionId))
                                |> Seq.map (fun ldv -> ldv.ToDirectoryVersion)

                            let rebuiltDirectoryVersions =
                                applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                                    (Seq.append heldFileVersions uploadedFileVersions)
                                    (Seq.concat
                                        [
                                            knownDirectoryVersions :> seq<DirectoryVersion>
                                            directoryVersionsToSave
                                            survivors
                                            unaffectedDirectoryVersions
                                        ])
                                    rebuiltLocals

                            // Reusing a held FileVersion can fill in a blank BLAKE3, which is part of the directory hash
                            // preimage. The retry must carry the hashes it replaces, so a changed one stops recovery.
                            let changedHashes =
                                Array.zip affectedInOrder rebuiltLocals
                                |> Array.filter (fun (original, rebuilt) ->
                                    original.Sha256Hash <> rebuilt.Sha256Hash
                                    || original.Blake3Hash <> rebuilt.Blake3Hash)
                                |> Array.map (fun (original, _) -> string original.RelativePath)

                            if changedHashes.Length > 0 then
                                let pathsText = String.Join(", ", changedHashes)

                                return
                                    Error(
                                        GraceError.Create
                                            $"Rebuilding DirectoryVersions the server no longer has changed their hashes: {pathsText}. {recoveryStoppedText}"
                                            correlationId
                                    )
                            else
                                let index = GraceIndex()

                                for KeyValue(id, ldv) in graceStatus.Index do
                                    if not (affected.Contains id) then
                                        index[id] <- ldv

                                for rebuilt in rebuiltLocals do
                                    index[rebuilt.DirectoryVersionId] <- rebuilt

                                let rebuiltStatus = syncGraceStatusRootDirectoryHash { graceStatus with Index = index }

                                let rebuiltNewDirectoryVersions =
                                    List<LocalDirectoryVersion>(
                                        Seq.append
                                            (newDirectoryVersions
                                             |> Seq.filter (fun ldv -> not (affected.Contains ldv.DirectoryVersionId)))
                                            rebuiltLocals
                                    )

                                let retryDirectoryVersions =
                                    List<DirectoryVersion>(
                                        Seq.append
                                            (directoryVersionsToSave
                                             |> Seq.filter (fun dv -> not (affected.Contains dv.DirectoryVersionId)))
                                            rebuiltDirectoryVersions
                                    )

                                return
                                    Ok
                                        {
                                            GraceStatus = rebuiltStatus
                                            NewDirectoryVersions = rebuiltNewDirectoryVersions
                                            DirectoryVersionsToSave = retryDirectoryVersions
                                        }
        }

    /// Rebuilds the missing DirectoryVersions and sends the single retry, failing without another retry if it fails.
    let private rebuildAndRetrySave
        rememberUpload
        (operations: MissingDirectoryVersionRecoveryOperations)
        (graceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (directoryVersionsToSave: List<DirectoryVersion>)
        (knownDirectoryVersions: DirectoryVersion array)
        (missingIds: DirectoryVersionId array)
        =
        task {
            match! rebuildMissingDirectoryVersions operations graceStatus newDirectoryVersions directoryVersionsToSave knownDirectoryVersions missingIds with
            | Error error -> return Error error
            | Ok rebuilt ->
                match! operations.SaveDirectoryVersions rebuilt.DirectoryVersionsToSave with
                | Ok() ->
                    retainSavedReferences rebuilt.NewDirectoryVersions rebuilt.DirectoryVersionsToSave

                    return
                        Ok
                            {
                                GraceStatus = rebuilt.GraceStatus
                                NewDirectoryVersions = rebuilt.NewDirectoryVersions
                                KnownDirectoryVersions = Array.append knownDirectoryVersions (rebuilt.DirectoryVersionsToSave.ToArray())
                                Recovered = true
                            }
                | Error error ->
                    rememberUpload (rebuilt, knownDirectoryVersions)

                    return
                        Error { error with Error = $"Saving DirectoryVersions failed again after rebuilding the ones the server no longer has. {error.Error}" }
        }

    /// Uploads a save's DirectoryVersions. When the server answers that DirectoryVersions are missing, rebuilds them
    /// from the working copy with fresh ids and retries once. A healthy save makes exactly one call.
    ///
    /// `savedDirectoryVersions` is the save's earlier read of its previous tree, held only so recovery can reuse its
    /// FileVersions; it may be empty when the server no longer has the previous root.
    let private uploadDirectoryVersionsRememberingFailure
        rememberUpload
        rememberRebuilt
        (operations: MissingDirectoryVersionRecoveryOperations)
        (graceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (directoryVersionsToSave: List<DirectoryVersion>)
        (savedDirectoryVersions: DirectoryVersion array)
        : Task<Result<DirectoryVersionUploadOutcome, GraceError>>
        =
        task {
            match! operations.SaveDirectoryVersions directoryVersionsToSave with
            | Ok() ->
                retainSavedReferences newDirectoryVersions directoryVersionsToSave

                return
                    Ok
                        {
                            GraceStatus = graceStatus
                            NewDirectoryVersions = newDirectoryVersions
                            KnownDirectoryVersions = Array.append savedDirectoryVersions (directoryVersionsToSave.ToArray())
                            Recovered = false
                        }
            | Error error ->
                match Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error with
                | [||] ->
                    rememberUpload (
                        { GraceStatus = graceStatus; NewDirectoryVersions = newDirectoryVersions; DirectoryVersionsToSave = directoryVersionsToSave },
                        savedDirectoryVersions
                    )

                    return Error error
                | missingIds ->
                    return!
                        rebuildAndRetrySave
                            rememberRebuilt
                            operations
                            graceStatus
                            newDirectoryVersions
                            directoryVersionsToSave
                            savedDirectoryVersions
                            missingIds
        }

    /// Manual Saves do not keep a failed upload for a later Watch tick.
    let uploadDirectoryVersionsWithRecovery operations = uploadDirectoryVersionsRememberingFailure ignore ignore operations

    /// After a Reference create answered that DirectoryVersions in its tree are missing, rebuilds those the answer names
    /// and any missing ones under them with fresh ids, relinks their ancestors, saves once, and retries the Reference once.
    let private recoverMissingReferenceTree
        (operations: MissingDirectoryVersionRecoveryOperations)
        (createReference: LocalDirectoryVersion -> Task<Result<'T, GraceError>>)
        (graceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (knownDirectoryVersions: DirectoryVersion array)
        (missingIds: DirectoryVersionId array)
        : Task<Result<'T * DirectoryVersionUploadOutcome, GraceError>>
        =
        task {
            match! rebuildAndRetrySave ignore operations graceStatus newDirectoryVersions (List<DirectoryVersion>()) knownDirectoryVersions missingIds with
            | Error error -> return Error error
            | Ok recovered ->
                match! createReference (getRootDirectoryVersion recovered.GraceStatus) with
                | Ok created -> return Ok(created, recovered)
                | Error error -> return Error error
        }

    /// Creates a save's Reference. When the server answers that DirectoryVersions in the root's tree are missing, rebuilds
    /// them from the working copy with fresh ids and retries the Reference once.
    ///
    /// The directory upload sees only the children of what a save sends, so it can miss a gap deeper under an unchanged
    /// DirectoryVersion that only the Reference's traversal finds. The Reference step therefore gets its own single
    /// recovery even after the upload recovered. Each step retries once, and the rebuild only accepts ids in the save's
    /// current tree, so a save sends at most three DirectoryVersion uploads and two Reference requests.
    let createReferenceWithRecovery
        (operations: MissingDirectoryVersionRecoveryOperations)
        (createReference: LocalDirectoryVersion -> Task<Result<'T, GraceError>>)
        (outcome: DirectoryVersionUploadOutcome)
        : Task<Result<'T * DirectoryVersionUploadOutcome, GraceError>>
        =
        task {
            match! createReference (getRootDirectoryVersion outcome.GraceStatus) with
            | Ok created -> return Ok(created, outcome)
            | Error error ->
                match Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error with
                | [||] -> return Error error
                | missingIds ->
                    return!
                        recoverMissingReferenceTree
                            operations
                            createReference
                            outcome.GraceStatus
                            outcome.NewDirectoryVersions
                            outcome.KnownDirectoryVersions
                            missingIds
        }

    /// Compare the prepared requests after resolving uploaded content. Only IDs allocated by this scan
    /// and creation times may differ. Children outside the batch must still name the same saved versions.
    let private sameWatchUpload (previous: List<DirectoryVersion>) (current: List<DirectoryVersion>) =
        let contents (batch: List<DirectoryVersion>) =
            let paths = batch |> Seq.map (fun dv -> dv.DirectoryVersionId, dv.RelativePath) |> dict

            let child id =
                match paths.TryGetValue id with
                | true, path -> Choice1Of2 path
                | _ -> Choice2Of2 id

            batch
            |> Seq.map (fun dv ->
                let files =
                    dv.Files
                    |> Seq.map (fun file -> file.RelativePath, file.Sha256Hash, file.Blake3Hash, file.Size, file.IsBinary, file.ContentReference, file.BlobUri)
                    |> Seq.sortBy (fun (path, _, _, _, _, _, _) -> path)
                    |> Seq.toArray

                dv.RelativePath,
                (dv.OwnerId,
                 dv.OrganizationId,
                 dv.RepositoryId,
                 dv.Sha256Hash,
                 dv.Blake3Hash,
                 dv.Size,
                 dv.Directories |> Seq.map child |> Seq.sort |> Seq.toArray,
                 files))
            |> Seq.sortBy fst
            |> Seq.toArray

        previous.Count = current.Count && contents previous = contents current

    /// Ordinary retries compare prepared requests. A resync has already checked the completed scan and its scope.
    type internal WatchUploadRetry =
        | OrdinaryUpload of RebuiltDirectoryVersions option ref
        | ResyncUpload of (RebuiltDirectoryVersions * DirectoryVersion array) option ref

    /// Uploads the DirectoryVersions of one of `grace watch`'s automatic saves and, when `createReference` is given, creates
    /// its Reference, with the recovery a manual save uses: a previous root the server no longer has is read as the typed
    /// missing answer, and a typed missing answer from the upload or the Reference rebuilds what is missing from local
    /// status with fresh ids and retries that step once. A healthy save makes the same calls as before.
    ///
    /// `stillAllowed` is asked before every server write the save or its recovery makes: each file-content upload, each
    /// DirectoryVersion upload, and each Reference request, including the retries. A refusal stops the save with an error
    /// naming the step. `afterUpload` runs once the upload succeeds; false stops the save there and returns None.
    let internal saveWatchChangesWithRecovery
        (retry: WatchUploadRetry)
        (operations: MissingDirectoryVersionRecoveryOperations)
        (readSavedTree: DirectoryVersionId -> Task<Result<DirectoryVersion array, GraceError>>)
        (stillAllowed: string -> bool)
        (afterUpload: DirectoryVersionUploadOutcome -> Task<bool>)
        (createReference: (LocalDirectoryVersion -> Task<Result<'T, GraceError>>) option)
        (previousGraceStatus: GraceStatus)
        (newGraceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (uploadedFileVersions: FileVersion array)
        correlationId
        : Task<Result<(DirectoryVersionUploadOutcome * 'T option) option, GraceError>>
        =
        /// Runs one server write only while Watch still trusts this save.
        let guarded step (write: unit -> Task<Result<'R, GraceError>>) =
            if stillAllowed step then
                write ()
            else
                Task.FromResult(Error(GraceError.Create $"Watch confidence lost before {step}." correlationId))

        let operations =
            { operations with
                UploadFileVersions = fun fileVersions -> guarded "file-content upload" (fun () -> operations.UploadFileVersions fileVersions)
                SaveDirectoryVersions =
                    fun directoryVersions -> guarded "directory-version upload" (fun () -> operations.SaveDirectoryVersions directoryVersions)
            }

        task {
            // A lost response may follow a successful write. Send the same IDs and child links,
            // including those allocated by missing-tree recovery, with this tick's trust checks.
            let remember (batch, known) =
                match retry with
                | OrdinaryUpload pending -> pending.Value <- Some batch
                | ResyncUpload pending -> pending.Value <- Some(batch, known)

            let prior, rememberRebuilt =
                match retry with
                | OrdinaryUpload _ -> None, ignore
                | ResyncUpload pending -> pending.Value, remember

            let upload = uploadDirectoryVersionsRememberingFailure remember rememberRebuilt operations

            let! result =
                task {
                    match prior with
                    | Some(batch, known) -> return! upload batch.GraceStatus batch.NewDirectoryVersions batch.DirectoryVersionsToSave known
                    | None ->
                        match! resolveSaveInputs operations previousGraceStatus readSavedTree newDirectoryVersions uploadedFileVersions with
                        | Error error -> return Error error
                        | Ok(savedDirectoryVersions, fileVersions, serverDirectories) ->
                            let directoryVersionsToSave =
                                applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                                    fileVersions
                                    (withPreviousStatusDirectoryVersions previousGraceStatus savedDirectoryVersions)
                                    newDirectoryVersions

                            let previous =
                                match retry with
                                | OrdinaryUpload pending ->
                                    let attempted = pending.Value
                                    pending.Value <- None
                                    attempted
                                | ResyncUpload _ -> None

                            match previous with
                            | Some prior when sameWatchUpload prior.DirectoryVersionsToSave directoryVersionsToSave ->
                                let status = { prior.GraceStatus with LastSuccessfulFileUpload = newGraceStatus.LastSuccessfulFileUpload }
                                return! upload status prior.NewDirectoryVersions prior.DirectoryVersionsToSave serverDirectories
                            | _ ->
                                return! upload (syncGraceStatusRootDirectoryHash newGraceStatus) newDirectoryVersions directoryVersionsToSave serverDirectories
                }

            match result with
            | Error error -> return Error error
            | Ok outcome ->
                let outcome = { outcome with GraceStatus = syncGraceStatusRootDirectoryHash outcome.GraceStatus }

                match! afterUpload outcome with
                | false -> return Ok None
                | true ->
                    match createReference with
                    | None -> return Ok(Some(outcome, None))
                    | Some createReference ->
                        let guardedCreateReference root = guarded "save reference creation" (fun () -> createReference root)

                        match! createReferenceWithRecovery operations guardedCreateReference outcome with
                        | Error error -> return Error error
                        | Ok(created, finalOutcome) ->
                            return Ok(Some({ finalOutcome with GraceStatus = syncGraceStatusRootDirectoryHash finalOutcome.GraceStatus }, Some created))
        }

    /// Creates the Reference for the root a running `grace watch` reports. When the server no longer has DirectoryVersions
    /// in that tree and local status records the same root, rebuilds them from local status with fresh ids, saves once,
    /// retries the Reference once, and writes the rebuilt ids to local status. Local status is read only after that
    /// failure, so a healthy watch save costs nothing extra.
    ///
    /// Watch keeps writing local status while this runs, so the write only commits if local status is still at the
    /// revision the recovery read; otherwise it fails rather than mix the rebuilt tree into a newer one.
    let createWatchReferenceWithRecovery
        (operations: MissingDirectoryVersionRecoveryOperations)
        (readGraceStatusWithRevision: unit -> Task<GraceStatus * int64>)
        (applyGraceStatusIfRevision:
            int64 -> GraceStatus -> IEnumerable<LocalDirectoryVersion> -> IEnumerable<FileSystemDifference> -> Task<Result<int64, int64>>)
        (createReference: LocalDirectoryVersion -> Task<Result<'T, GraceError>>)
        (watchRoot: LocalDirectoryVersion)
        : Task<Result<'T * DirectoryVersionUploadOutcome option, GraceError>>
        =
        task {
            match! createReference watchRoot with
            | Ok created -> return Ok(created, None)
            | Error error ->
                match Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error with
                | [||] -> return Error error
                | missingIds ->
                    let! (graceStatus, revision) = readGraceStatusWithRevision ()

                    if
                        graceStatus.RootDirectoryId <> watchRoot.DirectoryVersionId
                        || (getRootDirectoryVersion graceStatus).DirectoryVersionId
                           <> watchRoot.DirectoryVersionId
                    then
                        return Error error
                    else
                        match! recoverMissingReferenceTree operations createReference graceStatus (List<LocalDirectoryVersion>()) Array.empty missingIds with
                        | Error recoveryError -> return Error recoveryError
                        | Ok(created, outcome) ->
                            match! applyGraceStatusIfRevision revision outcome.GraceStatus outcome.NewDirectoryVersions (List<FileSystemDifference>()) with
                            | Ok _ -> return Ok(created, Some outcome)
                            | Error _ ->
                                let root = getRootDirectoryVersion outcome.GraceStatus

                                return
                                    Error(
                                        GraceError.Create
                                            $"The save was created with root DirectoryVersion {root.DirectoryVersionId} after rebuilding DirectoryVersions the server no longer had, but local status changed while it ran (grace watch may have saved), so local status was not updated with the rebuilt ids."
                                            error.CorrelationId
                                    )
        }

    /// Computes a stable path segment from repository identity text without leaking local paths into temp directory names.
    let private localRepositoryScopeSegment (value: string) =
        let normalizedValue = if String.IsNullOrWhiteSpace(value) then "empty" else value.Trim()

        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedValue))).ToLowerInvariant()

    /// Gets the normalized repository root text used to keep local coordination files scoped to one checkout.
    let private localRepositoryRootScope (rootDirectory: string) =
        if String.IsNullOrWhiteSpace(rootDirectory) then
            "empty-root"
        else
            let normalizedRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

            if runningOnWindows then normalizedRoot.ToUpperInvariant() else normalizedRoot

    /// Gets the temp directory shared by local coordination files for one repository root and branch identity.
    let internal localRepositoryBranchTempDirectoryForIdentity
        (repositoryId: Guid)
        (repositoryName: string)
        (rootDirectory: string)
        (branchId: Guid)
        (branchName: string)
        =
        let repositoryScope =
            if repositoryId <> Guid.Empty then
                repositoryId.ToString("N")
            else
                localRepositoryScopeSegment repositoryName

        let rootScope = rootDirectory |> localRepositoryRootScope |> localRepositoryScopeSegment

        let branchScope =
            if branchId <> Guid.Empty then
                branchId.ToString("N")
            else
                localRepositoryScopeSegment branchName

        Path.Combine(Path.GetTempPath(), "Grace", "repositories", repositoryScope, rootScope, "branches", branchScope)

    /// Gets the branch-independent temp directory that holds one Working Directory Update lease and its owned evidence.
    let internal workingDirectoryUpdateTempDirectory (repositoryId: Guid) (localRootScope: string) =
        if repositoryId = Guid.Empty then
            invalidArg (nameof repositoryId) "Working Directory Update coordination requires a repository id."
        elif not (Sha256FullHashRegex.IsMatch(localRootScope)) then
            invalidArg (nameof localRootScope) "Working Directory Update coordination requires a lowercase SHA-256 local-root scope."
        else
            Path.Combine(Path.GetTempPath(), "Grace", "repositories", repositoryId.ToString("N"), localRootScope, "working-directory-update")

    /// Gets the Watch status path for one working directory. Every Branch uses the same file, and its contents name the Branch.
    let internal IpcFileNameForRootDirectory (rootDirectory: string) =
        let rootScope = rootDirectory |> localRepositoryRootScope |> localRepositoryScopeSegment

        getNativeFilePath (Path.Combine(Path.GetTempPath(), "Grace", "working-directories", rootScope, Constants.IpcFileName))

    /// Gets the path of the lock that a running Watch holds open, next to the status file that it covers.
    let private watchLockFileName (ipcFileName: string) = Path.Combine(Path.GetDirectoryName(ipcFileName), Constants.WatchLockFileName)

    /// The full path of the inter-process communication file that grace watch uses to communicate with other invocations of Grace.
    let IpcFileName () = IpcFileNameForRootDirectory(Current().RootDirectory)

    /// Reads the status at one Watch IPC path. The caller sets WatchIsRunning from the lock check that came first.
    let private readGraceWatchStatusAtPath ipcFileName =
        task {
            if System.IO.File.Exists(ipcFileName) then
                try
                    let json = System.IO.File.ReadAllText(ipcFileName)

                    let status = deserializeNormalizedGraceWatchStatus json

                    return
                        {
                            Exists = true
                            Status = Some status
                            PersistedMode = tryReadGraceWatchPersistedMode json
                            SafetyFlags = status.SafetyFlags
                            ReadError = None
                            WatchIsRunning = false
                        }
                with _ ->
                    return
                        {
                            Exists = true
                            Status = None
                            PersistedMode = None
                            SafetyFlags = [| "unreadableStatus"; "requiresExplicitResync" |]
                            ReadError = Some "The Grace Watch status file exists but could not be read."
                            WatchIsRunning = false
                        }
            else
                return
                    {
                        Exists = false
                        Status = None
                        PersistedMode = None
                        SafetyFlags = [| "missingStatus"; "requiresExplicitResync" |]
                        ReadError = None
                        WatchIsRunning = false
                    }
        }

    /// Checks the Watch lock, then reads the status. The caller has already loaded its configuration.
    let private inspectGraceWatchStatusAtPath ipcFileName =
        task {
            let! watchIsRunning, read =
                WatchSession.readStatusAfterLock (fun () -> watchLockOperations.Observe(watchLockFileName ipcFileName)) (fun () ->
                    readGraceWatchStatusAtPath ipcFileName)

            let inspection = { read with WatchIsRunning = watchIsRunning }

            if inspection.Status.IsSome then
                return { inspection with SafetyFlags = safetyFlagsForGraceWatchStatusInspection inspection }
            else
                return inspection
        }

    /// Reads Watch IPC status for an immutable operational repository identity.
    let internal inspectGraceWatchStatusForOperationalConfiguration (snapshot: OperationalConfigurationSnapshot) =
        IpcFileNameForRootDirectory snapshot.RootDirectory
        |> inspectGraceWatchStatusAtPath

    /// Reads Watch IPC status for diagnostics without logging file paths, stack traces, or raw JSON.
    let inspectGraceWatchStatus () = inspectGraceWatchStatusAtPath (IpcFileName())

    /// Reports whether a command must leave local state alone because a status it already read may belong to a running Watch.
    /// This looks at the lock again, because WatchIsRunning was read before the status and can miss a Watch that is starting.
    let internal watchBlocksLocalStateChange rootDirectory statusReportsLiveWatch =
        WatchSession.mustRefuse statusReportsLiveWatch (fun () ->
            IpcFileNameForRootDirectory rootDirectory
            |> watchLockFileName
            |> watchLockOperations.Observe)

    /// Builds the persisted Grace Watch status snapshot used by check and startup coordination.
    let private createGraceWatchStatusWithPendingWork
        (pendingWorkOverride: bool option)
        (graceStatus: GraceStatus)
        (directoryIdsOverride: HashSet<DirectoryVersionId> option)
        =
        let current = Current()

        let hasPendingWatchWork = pendingWorkOverride |> Option.defaultWith hasGraceWatchPendingWorkForStatus

        let directoryIds =
            match directoryIdsOverride with
            | Some ids -> HashSet<DirectoryVersionId>(ids)
            | None -> HashSet<DirectoryVersionId>(graceStatus.Index.Keys)

        let mutable rootDirectoryVersion = LocalDirectoryVersion.Default

        let rootDirectoryBlake3Hash =
            if graceStatus.Index.TryGetValue(graceStatus.RootDirectoryId, &rootDirectoryVersion) then
                rootDirectoryVersion.Blake3Hash
            elif not (String.IsNullOrWhiteSpace(string graceStatus.RootDirectoryBlake3Hash)) then
                graceStatus.RootDirectoryBlake3Hash
            else
                Blake3Hash String.Empty

        {
            UpdatedAt = getCurrentInstant ()
            IsStartupClaim = false
            RepositoryId = current.RepositoryId
            RepositoryName = current.RepositoryName
            BranchId = current.BranchId
            BranchName = current.BranchName
            ConfigurationVersionId =
                configurationVersionHold.Held
                |> Option.defaultValue current.ConfigurationVersionId
            RootDirectory = current.RootDirectory
            HasPendingWatchWork = hasPendingWatchWork
            IsWorkingTreeClean = not hasPendingWatchWork
            RootDirectoryId = graceStatus.RootDirectoryId
            RootDirectorySha256Hash = graceStatus.RootDirectorySha256Hash
            RootDirectoryBlake3Hash = rootDirectoryBlake3Hash
            LastFileUploadInstant = graceStatus.LastSuccessfulFileUpload
            LastDirectoryVersionInstant = graceStatus.LastSuccessfulDirectoryVersionUpload
            DirectoryIds = directoryIds
        }

    /// Builds a Watch IPC snapshot using the current process pending-work flag.
    let private createGraceWatchStatus graceStatus directoryIdsOverride = createGraceWatchStatusWithPendingWork None graceStatus directoryIdsOverride

    /// Builds the startup-claim record that prevents duplicate Grace Watch instances for the current repository identity.
    let private createGraceWatchStartupClaim () =
        let current = Current()

        { GraceWatchStatus.Default with
            UpdatedAt = getCurrentInstant ()
            IsStartupClaim = true
            RepositoryId = current.RepositoryId
            RepositoryName = current.RepositoryName
            BranchId = current.BranchId
            BranchName = current.BranchName
            ConfigurationVersionId = current.ConfigurationVersionId
            RootDirectory = current.RootDirectory
        }

    /// Checks if the Grace Watch status is within the past 5m.
    let private isGraceWatchStatusFresh (graceWatchStatus: GraceWatchStatus) = graceWatchStatus.UpdatedAt > getCurrentInstant().Minus(Duration.FromMinutes(5.0))

    /// Writes Grace Watch IPC JSON to disk after the caller has acquired the status write gate.
    let private writeGraceWatchStatusWithPersistedModeCore persistedModeOverride fileMode graceWatchStatus =
        task {
            Directory.CreateDirectory(Path.GetDirectoryName(IpcFileName())) |> ignore

            use fileStream = new FileStream(IpcFileName(), fileMode, FileAccess.Write, FileShare.None)

            match persistedModeOverride with
            | Some mode -> do! writeGraceWatchStatusContractWithPersistedModeToStream fileStream mode graceWatchStatus
            | None -> do! writeGraceWatchStatusContractToStream fileStream graceWatchStatus

            graceWatchStatusUpdateTime <- graceWatchStatus.UpdatedAt
            publishedConfigurationVersionId <- Some graceWatchStatus.ConfigurationVersionId
        }

    /// Writes grace watch status data through the CLI output contract with an optional runtime-mode override.
    let private writeGraceWatchStatusWithPersistedMode persistedModeOverride fileMode graceWatchStatus =
        task {
            do! graceWatchStatusWriteGate.WaitAsync()

            try
                do! writeGraceWatchStatusWithPersistedModeCore persistedModeOverride fileMode graceWatchStatus
            finally
                graceWatchStatusWriteGate.Release() |> ignore
        }

    /// Watch can create its status file. Rebase can only refresh an existing file.
    let private writeWatchSnapshotUnderGate
        fileMode
        persistedModeOverride
        pendingWorkOverride
        (graceStatus: GraceStatus)
        (directoryIdsOverride: HashSet<DirectoryVersionId> option)
        =
        let newGraceWatchStatus = createGraceWatchStatusWithPendingWork pendingWorkOverride graceStatus directoryIdsOverride
        //logToAnsiConsole Colors.Important $"In updateGraceWatchStatus. newGraceWatchStatus.UpdatedAt: {newGraceWatchStatus.UpdatedAt.ToString(InstantPattern.ExtendedIso.PatternText, CultureInfo.InvariantCulture)}."
        //logToAnsiConsole Colors.Highlighted $"{Markup.Escape(EnhancedStackTrace.Current().ToString())}"

        writeGraceWatchStatusWithPersistedModeCore persistedModeOverride fileMode newGraceWatchStatus

    /// Writes Grace Watch IPC content after converting the current Grace status snapshot.
    let private updateGraceWatchInterprocessFileCore persistedModeOverride pendingWorkOverride graceStatus directoryIdsOverride =
        task {
            try
                do! graceWatchStatusWriteGate.WaitAsync()

                try
                    do! writeWatchSnapshotUnderGate FileMode.Create persistedModeOverride pendingWorkOverride graceStatus directoryIdsOverride
                finally
                    graceWatchStatusWriteGate.Release() |> ignore

                logToAnsiConsole Colors.Important $"Wrote inter-process communication file."
            with
            | :? IOException as ex when ex.HResult = 0x80070020 || ex.HResult = 0x80070021 ->
                logToAnsiConsole Colors.Important "Grace Watch is waiting to update the status file because another program has it open."
            | ex ->
                logToAnsiConsole Colors.Error $"Exception in updateGraceWatchInterprocessFile."
                logToAnsiConsole Colors.Error $"ex.GetType: {ex.GetType().FullName}{Environment.NewLine}{Environment.NewLine}"
                logToAnsiConsole Colors.Error $"ex.Message: {ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.StackTrace}"
        }

    /// Updates the contents of the `grace watch` status inter-process communication file.
    let updateGraceWatchInterprocessFile (graceStatus: GraceStatus) (directoryIdsOverride: HashSet<DirectoryVersionId> option) =
        updateGraceWatchInterprocessFileCore None None graceStatus directoryIdsOverride

    /// Selects the live Watch pending and mode facts that a non-Watch writer must not erase.
    let private liveWorkPreservationFromInspection (inspection: GraceWatchStatusInspection) =
        let shouldPreserveLiveWork =
            inspection.IsLiveProcess
            && match inspection.EffectiveMode with
               | Some GraceWatchRuntimeMode.HealthyIncremental ->
                   match inspection.Status with
                   | Some status when status.Mode = GraceWatchRuntimeMode.HealthyIncremental -> inspection.HasCurrentRepositoryIdentity
                   | _ -> false
               | Some GraceWatchRuntimeMode.StartingUp
               | Some GraceWatchRuntimeMode.Suspended
               | Some GraceWatchRuntimeMode.Resynchronizing
               | Some GraceWatchRuntimeMode.Stopping -> inspection.HasCurrentLiveWatchStateIdentity
               | Some _ -> inspection.HasCurrentLiveWatchStateIdentity
               | None -> false

        let pendingWorkOverride =
            if shouldPreserveLiveWork then
                match inspection.Status, inspection.EffectiveMode with
                | Some status, Some GraceWatchRuntimeMode.HealthyIncremental -> Some(status.HasPendingWatchWork || not status.IsWorkingTreeClean)
                | Some _, Some _ -> Some true
                | _ -> None
            else
                None

        let persistedModeOverride =
            if shouldPreserveLiveWork then
                match inspection.EffectiveMode with
                | Some GraceWatchRuntimeMode.StartingUp
                | Some GraceWatchRuntimeMode.Suspended
                | Some GraceWatchRuntimeMode.Resynchronizing
                | Some GraceWatchRuntimeMode.Stopping -> inspection.EffectiveMode
                | _ -> None
            else
                None

        persistedModeOverride, pendingWorkOverride

    /// Refreshes a running Watch's root only when its mode and pending work can be read.
    let private updateGraceWatchInterprocessFilePreservingLiveWorkStateCore beforeWriteBoundary graceStatus directoryIdsOverride =
        task {
            let! _ = inspectGraceWatchStatus ()

            try
                do! graceWatchStatusWriteGate.WaitAsync()

                try
                    beforeWriteBoundary ()

                    let! boundaryInspection = inspectGraceWatchStatus ()

                    if boundaryInspection.WatchIsRunning && boundaryInspection.Status.IsSome then
                        let persistedModeOverride, pendingWorkOverride = liveWorkPreservationFromInspection boundaryInspection

                        // Watch can delete its status after the lock check. Never recreate it on Watch's behalf.
                        do! writeWatchSnapshotUnderGate FileMode.Truncate persistedModeOverride pendingWorkOverride graceStatus directoryIdsOverride
                        logToAnsiConsole Colors.Important $"Wrote inter-process communication file."
                finally
                    graceWatchStatusWriteGate.Release() |> ignore
            with ex ->
                logToAnsiConsole Colors.Error $"Exception in updateGraceWatchInterprocessFile."
                logToAnsiConsole Colors.Error $"ex.GetType: {ex.GetType().FullName}{Environment.NewLine}{Environment.NewLine}"
                logToAnsiConsole Colors.Error $"ex.Message: {ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.StackTrace}"
        }

    /// Refreshes the running Watch's root after Rebase while preserving pending work and recovery mode.
    let updateGraceWatchInterprocessFilePreservingLiveWorkState (graceStatus: GraceStatus) (directoryIdsOverride: HashSet<DirectoryVersionId> option) =
        updateGraceWatchInterprocessFilePreservingLiveWorkStateCore ignore graceStatus directoryIdsOverride

    /// Exercises the non-Watch IPC write boundary after a test-controlled live Watch status change.
    let internal updateGraceWatchInterprocessFilePreservingLiveWorkStateAfterInspectionForWatchTests
        beforeWriteBoundary
        (graceStatus: GraceStatus)
        (directoryIdsOverride: HashSet<DirectoryVersionId> option)
        =
        updateGraceWatchInterprocessFilePreservingLiveWorkStateCore beforeWriteBoundary graceStatus directoryIdsOverride

    /// Exercises the gated Watch IPC write boundary after a test-controlled pending-work state change.
    let internal updateGraceWatchInterprocessFileAfterPendingWorkProbeForWatchTests
        beforeStatusCreation
        (graceStatus: GraceStatus)
        (directoryIdsOverride: HashSet<DirectoryVersionId> option)
        =
        task {
            try
                do! graceWatchStatusWriteGate.WaitAsync()

                try
                    beforeStatusCreation ()
                    let newGraceWatchStatus = createGraceWatchStatus graceStatus directoryIdsOverride
                    do! writeGraceWatchStatusWithPersistedModeCore None FileMode.Create newGraceWatchStatus
                finally
                    graceWatchStatusWriteGate.Release() |> ignore
            with ex ->
                logToAnsiConsole Colors.Error $"Exception in updateGraceWatchInterprocessFile."
                logToAnsiConsole Colors.Error $"ex.GetType: {ex.GetType().FullName}{Environment.NewLine}{Environment.NewLine}"
                logToAnsiConsole Colors.Error $"ex.Message: {ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.StackTrace}"
        }

    /// Updates Watch IPC while preserving the suspended mode that cannot be derived from the compact status payload.
    let internal updateGraceWatchInterprocessFileForSuspendedMode (graceStatus: GraceStatus) (directoryIdsOverride: HashSet<DirectoryVersionId> option) =
        updateGraceWatchInterprocessFileCore (Some GraceWatchRuntimeMode.Suspended) None graceStatus directoryIdsOverride

    /// Reads the `grace watch` status inter-process communication file.
    let getGraceWatchStatus () =
        task {
            let! inspection = inspectGraceWatchStatus ()

            // A killed `grace watch` leaves its status file behind, but the operating system closes its lock. A status is
            // usable only while a running Watch holds the lock and the status names the configuration this process loaded.
            // Otherwise the command scans the working directory.
            if inspection.IsUsable then return inspection.Status else return None
        }

    /// A live Watch may still advertise a root from before the Repository added a Library.
    let internal watchStatusForPublication () =
        task {
            match! getGraceWatchStatus () with
            | None -> return None
            | Some watch ->
                let! libraries = workingTreeLibraries ()

                if Array.isEmpty libraries then
                    return Some watch
                else
                    let! status = readGraceStatusFile ()
                    let owned = libraryOwnsRelativePath StringComparison.OrdinalIgnoreCase libraries

                    let stale =
                        status.Index.Values
                        |> Seq.exists (fun directory ->
                            owned directory.RelativePath
                            || (directory.Files |> Seq.exists (fun file -> owned file.RelativePath)))

                    return
                        if stale || status.RootDirectoryId <> watch.RootDirectoryId then
                            None
                        else
                            Some watch
        }

    /// Carries the previous clean root snapshot across the Watch startup claim.
    type GraceWatchInterprocessClaim = { Claimed: bool; RetainedStatus: GraceWatchStatus option }

    /// Reads the clean root that a stopped Watch left for the current repository identity, if there is one.
    let private readRetainedGraceWatchStatus (fileStream: FileStream) =
        task {
            use reader = new StreamReader(fileStream, Encoding.UTF8, detectEncodingFromByteOrderMarks = true, bufferSize = 4096, leaveOpen = true)
            let! json = reader.ReadToEndAsync()

            try
                let status = deserializeNormalizedGraceWatchStatus json

                let inspection =
                    {
                        Exists = true
                        Status = Some status
                        PersistedMode = tryReadGraceWatchPersistedMode json
                        SafetyFlags = status.SafetyFlags
                        ReadError = None
                        WatchIsRunning = false
                    }

                if
                    inspection.HasCurrentRepositoryIdentity
                    && not status.IsStartupClaim
                    && status.Mode = GraceWatchRuntimeMode.HealthyIncremental
                    && status.IsWorkingTreeClean
                    && not status.HasPendingWatchWork
                    && status.RootDirectoryId <> DirectoryVersionId.Empty
                    && not (String.IsNullOrWhiteSpace(string status.RootDirectorySha256Hash))
                    && not (String.IsNullOrWhiteSpace(string status.RootDirectoryBlake3Hash))
                then
                    return Some status
                else
                    return None
            with
            // A new file is empty, and a killed Watch can leave a partial one. Neither has a root to keep.
            | _ ->
                return None
        }

    /// Claims the working directory for this Watch and holds its lock, or reports that another Watch owns it.
    /// Keeps a stopped Watch's clean root for recovery before the first scan.
    let claimGraceWatchInterprocessFile () =
        task {
            let ipcFileName = IpcFileName()
            let lockFileName = watchLockFileName ipcFileName
            let claimStatus = createGraceWatchStartupClaim ()

            Directory.CreateDirectory(Path.GetDirectoryName(ipcFileName)) |> ignore

            let operations: WatchSession.StartupOperations<FileStream, GraceWatchStatus option> =
                {
                    TryOpenStatus =
                        fun () ->
                            try
                                Some(new FileStream(ipcFileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                            with :? IOException ->
                                None
                    ObserveLock = fun () -> watchLockOperations.Observe lockFileName
                    WriteClaim =
                        fun fileStream ->
                            task {
                                let! retainedStatus = readRetainedGraceWatchStatus fileStream
                                fileStream.SetLength(0L)
                                fileStream.Position <- 0L
                                do! writeGraceWatchStatusContractToStream fileStream claimStatus
                                return retainedStatus
                            }
                    TryTakeLock = fun () -> watchLockOperations.TryTake lockFileName
                    Pause = fun () -> task { do! Task.Delay(TimeSpan.FromMilliseconds(50.0)) }
                }

            match! WatchSession.start 20 operations with
            | None -> return { Claimed = false; RetainedStatus = None }
            | Some(watchLock, retainedStatus) ->
                heldWatchLock <- Some watchLock
                graceWatchStatusUpdateTime <- claimStatus.UpdatedAt
                publishedConfigurationVersionId <- Some claimStatus.ConfigurationVersionId
                return { Claimed = true; RetainedStatus = retainedStatus }
        }

    /// Preserves the existing boolean claim contract for callers that do not perform startup recovery.
    let tryClaimGraceWatchInterprocessFile () =
        task {
            let! claim = claimGraceWatchInterprocessFile ()
            return claim.Claimed
        }

    /// Combines fetched and local DirectoryVersions, keeping only those reachable from the selected root.
    let updateGraceStatusWithNewDirectoryVersionsFromServer
        (graceStatus: GraceStatus)
        (newDirectoryVersionDtos: IEnumerable<Grace.Types.DirectoryVersion.DirectoryVersionDto>)
        =
        let newGraceIndex = GraceIndex(graceStatus.Index)
        let mutable dvForDeletions = LocalDirectoryVersion.Default

        // Finds the entry for a RelativePath without searching the index. Each path has one entry, because the index comes from
        //   the local database, where relative_path is the primary key, or from a scan that replaces the entry for a changed path.
        let directoryVersionIdsByPath = Dictionary<RelativePath, DirectoryVersionId>()

        for kvp in newGraceIndex do
            directoryVersionIdsByPath[kvp.Value.RelativePath] <- kvp.Key

        if parseResult |> isOutputFormat "Verbose" then
            logToAnsiConsole
                Colors.Verbose
                $"In updateGraceStatusWithNewDirectoryVersionsFromServer: Processing {newDirectoryVersionDtos.Count()} new DirectoryVersions."

        // First, either add the new ones, or replace the existing ones.
        for newDirectoryVersionDto in newDirectoryVersionDtos do
            let newDirectoryVersion = newDirectoryVersionDto.DirectoryVersion

            if parseResult |> isOutputFormat "Verbose" then
                logToAnsiConsole Colors.Verbose $"Processing new DirectoryVersion: {newDirectoryVersion.RelativePath}."

            match directoryVersionIdsByPath.TryGetValue newDirectoryVersion.RelativePath with
            | true, existingDirectoryVersionId ->
                // We already have an entry with the same RelativePath, so remove the old one before adding the new one.
                if parseResult |> isOutputFormat "Verbose" then
                    logToAnsiConsole Colors.Verbose $"Replacing existing DirectoryVersion for path: {newDirectoryVersion.RelativePath}."

                newGraceIndex.TryRemove(existingDirectoryVersionId, &dvForDeletions) |> ignore

                if parseResult |> isOutputFormat "Verbose" then
                    logToAnsiConsole Colors.Verbose $"Removed old DirectoryVersion for path: {newDirectoryVersion.RelativePath}."
            | _ -> ()

            newGraceIndex.AddOrUpdate(
                newDirectoryVersion.DirectoryVersionId,
                (fun _ -> confirmedLocalDirectoryVersion newDirectoryVersion DateTime.UtcNow),
                (fun _ _ -> confirmedLocalDirectoryVersion newDirectoryVersion DateTime.UtcNow)
            )
            |> ignore

            directoryVersionIdsByPath[newDirectoryVersion.RelativePath] <- newDirectoryVersion.DirectoryVersionId

            if parseResult |> isOutputFormat "Verbose" then
                logToAnsiConsole Colors.Verbose $"Added new DirectoryVersion for path: {newDirectoryVersion.RelativePath}."

        // A removed parent still references its children. Only follow links from the selected root,
        // which may already be local when Switch has nothing to fetch.
        let rootDirectoryVersion = newGraceIndex[directoryVersionIdsByPath[Constants.RootDirectoryPath]]
        let reachable = HashSet<DirectoryVersionId>()
        let pending = Stack<DirectoryVersionId>()
        pending.Push(rootDirectoryVersion.DirectoryVersionId)

        while pending.Count > 0 do
            let id = pending.Pop()

            if reachable.Add(id) then
                match newGraceIndex.TryGetValue(id) with
                | false, _ -> invalidOp $"The selected tree is missing DirectoryVersion {id}."
                | true, directory ->
                    for childId in directory.Directories do
                        pending.Push(childId)

        for directoryVersion in newGraceIndex.Values do
            if not (reachable.Contains(directoryVersion.DirectoryVersionId)) then
                if parseResult |> isOutputFormat "Verbose" then
                    logToAnsiConsole
                        Colors.Verbose
                        $"Removing DirectoryVersion for path: {directoryVersion.RelativePath}; DirectoryVersionId: {directoryVersion.DirectoryVersionId}."

                newGraceIndex.TryRemove(directoryVersion.DirectoryVersionId, &dvForDeletions)
                |> ignore

        let newGraceStatus =
            {
                Index = newGraceIndex
                RootDirectoryId = rootDirectoryVersion.DirectoryVersionId
                RootDirectorySha256Hash = rootDirectoryVersion.Sha256Hash
                RootDirectoryBlake3Hash = rootDirectoryVersion.Blake3Hash
                LastSuccessfulDirectoryVersionUpload = graceStatus.LastSuccessfulDirectoryVersionUpload
                LastSuccessfulFileUpload = graceStatus.LastSuccessfulFileUpload
            }

        // Reused local descendants must match the fetched parents before Switch changes any files.
        LocalStateDb.validateCompleteStatusTree newGraceStatus
        |> Result.defaultWith invalidOp

        if parseResult |> isOutputFormat "Verbose" then
            logToAnsiConsole
                Colors.Verbose
                $"In updateGraceStatusWithNewDirectoryVersionsFromServer: Returning new GraceStatus with {newGraceStatus.Index.Count} DirectoryVersions."

        newGraceStatus

    /// Records the write time each file had just before Grace read it and found the content this status describes, so the next scan opens only
    /// files written since. FAT, HFS+ and exFAT keep write times to 10 ms or more, where an edit can get the time the file already had. A time
    /// that can come from such a clock is recorded one tick (100 ns) late. Those file systems can't store that time, so every scan hashes the file.
    let recordVerifiedWriteTimes (verifiedWriteTimes: IReadOnlyDictionary<RelativePath, DateTime>) (status: GraceStatus) =
        for directoryVersion in status.Index.Values do
            directoryVersion.Files <-
                directoryVersion.Files
                |> Seq.map (fun file ->
                    match verifiedWriteTimes.TryGetValue file.RelativePath with
                    | true, lastWriteTimeUtc ->
                        let mayBeCoarse = lastWriteTimeUtc.Ticks % (10L * TimeSpan.TicksPerMillisecond) = 0L
                        { file with LastWriteTimeUtc = if mayBeCoarse then lastWriteTimeUtc.AddTicks 1L else lastWriteTimeUtc }
                    | _ -> file)
                |> List<LocalFileVersion>

    /// Gets the repository-scoped update marker path for a specific local repository identity.
    let internal updateInProgressFileNameForIdentity
        (repositoryId: Guid)
        (repositoryName: string)
        (rootDirectory: string)
        (branchId: Guid)
        (branchName: string)
        =
        let directory = localRepositoryBranchTempDirectoryForIdentity repositoryId repositoryName rootDirectory branchId branchName

        Directory.CreateDirectory(directory) |> ignore

        getNativeFilePath (Path.Combine(directory, Constants.UpdateInProgressFileName))

    /// Gets the file name used to indicate to `grace watch` that updates are in progress from another Grace command, and that it should ignore them.
    let updateInProgressFileName () =
        let current = Current()

        updateInProgressFileNameForIdentity current.RepositoryId current.RepositoryName current.RootDirectory current.BranchId current.BranchName

    /// Identifies the internal operation that owns the shared working-directory update marker.
    type internal GraceUpdateMarkerPurpose =
        | BranchTransition
        | ReferenceMaterialization

    /// Serializes marker completion evidence so purpose survives marker deletion and Watch restart.
    let internal serializeGraceUpdateMarkerCompletion purpose (completedUtc: DateTime) =
        let purposeText =
            match purpose with
            | GraceUpdateMarkerPurpose.BranchTransition -> "branch-transition"
            | GraceUpdateMarkerPurpose.ReferenceMaterialization -> "reference-materialization"

        JsonSerializer.Serialize({| purpose = purposeText; completedUtc = completedUtc.ToString("O", CultureInfo.InvariantCulture) |})

    /// Parses trusted marker completion evidence; legacy or malformed content has no completion authority.
    let internal tryDeserializeGraceUpdateMarkerCompletion (content: string) =
        try
            use document = JsonDocument.Parse(content)
            let root = document.RootElement
            let purposeElement = root.GetProperty("purpose")
            let completedUtcElement = root.GetProperty("completedUtc")

            let purpose =
                match purposeElement.GetString() with
                | "branch-transition" -> Some GraceUpdateMarkerPurpose.BranchTransition
                | "reference-materialization" -> Some GraceUpdateMarkerPurpose.ReferenceMaterialization
                | _ -> None

            match purpose, DateTime.TryParse(completedUtcElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) with
            | Some parsedPurpose, (true, completedUtc) -> Some(parsedPurpose, completedUtc)
            | _ -> None
        with
        | :? JsonException
        | :? KeyNotFoundException
        | :? InvalidOperationException
        | :? FormatException -> None

    /// Build the cleanup function outside the update task so recursive traversal stays synchronous.
    let private obsoleteDirectoryRemover (previousGraceStatus: GraceStatus) libraries owned =
        // Remove only old Branch content under a retained Library parent. Never recurse into a Library or a link.
        let tracked =
            lazy
                (previousGraceStatus.Index.Values
                 |> Seq.collect (fun directory -> directory.Files)
                 |> Seq.map (fun file -> file.RelativePath)
                 |> Set.ofSeq)

        let rec removeTrackedContents (directory: DirectoryInfo) =
            let relative (entry: FileSystemInfo) =
                Path.GetRelativePath(Current().RootDirectory, entry.FullName)
                |> normalizeFilePath

            if
                not (owned (relative directory))
                && isNull directory.LinkTarget
                && shouldNotIgnoreDirectory directory.FullName
            then
                for child in directory.EnumerateDirectories() do
                    removeTrackedContents child

                for file in directory.EnumerateFiles() do
                    let path = relative file

                    if
                        not (owned path)
                        && tracked.Value.Contains path
                        && not (shouldIgnoreFile file.FullName)
                    then
                        file.Delete()

                let path = relative directory

                if
                    not (
                        libraries
                        |> Array.exists (Grace.Shared.Validation.Library.librariesOverlap path)
                    )
                    && (previousGraceStatus.Index.Values
                        |> Seq.exists (fun version -> version.RelativePath = path))
                    && Seq.isEmpty (directory.EnumerateFileSystemInfos())
                then
                    directory.Delete()

        /// Preserve Library parents when the new Branch no longer tracks their ordinary contents.
        let removeObsoleteDirectory (directory: DirectoryInfo) =
            let path =
                Path.GetRelativePath(Current().RootDirectory, directory.FullName)
                |> normalizeFilePath

            if not (owned path) && shouldNotIgnoreDirectory directory.FullName then
                if
                    libraries
                    |> Array.exists (Grace.Shared.Validation.Library.librariesOverlap path)
                then
                    removeTrackedContents directory
                else
                    directory.Delete(true)

        removeObsoleteDirectory

    /// Updates the working directory to match the contents of new DirectoryVersions.
    ///
    /// In general, this means copying new and changed files into place, and removing deleted files and directories.
    let updateWorkingDirectory
        (previousGraceStatus: GraceStatus)
        (updatedGraceStatus: GraceStatus)
        (newDirectoryVersionDtos: IEnumerable<Grace.Types.DirectoryVersion.DirectoryVersionDto>)
        (targetReferenceId: ReferenceId)
        (correlationId: CorrelationId)
        =
        task {
            let! libraries = workingTreeLibraries ()
            use _policy = beginLibraryPolicy libraries
            let owned = libraryOwnsRelativePath StringComparison.OrdinalIgnoreCase libraries

            // Validate the whole selection before the first copy or recursive delete.
            if not (Array.isEmpty libraries) then
                for directory in updatedGraceStatus.Index.Values do
                    if
                        owned directory.RelativePath
                        || (directory.Files |> Seq.exists (fun file -> owned file.RelativePath))
                    then
                        invalidOp "The selected DirectoryVersion contains a Library path."

            let removeObsoleteDirectory = obsoleteDirectoryRemover previousGraceStatus libraries owned

            // Loop through each new DirectoryVersion.
            for newDirectoryVersionDto in newDirectoryVersionDtos do
                let newDirectoryVersion = newDirectoryVersionDto.DirectoryVersion
                // Get the previous DirectoryVersion, so we can compare contents below.
                let previousDirectoryVersion =
                    previousGraceStatus.Index.Values.FirstOrDefault(
                        (fun dv -> dv.RelativePath = newDirectoryVersion.RelativePath),
                        LocalDirectoryVersion.Default
                    )
                // Ensure that the directory exists on disk.
                let directoryInfo = Directory.CreateDirectory(newDirectoryVersion.FullName)

                // Copy new and existing files into place.
                let sourceFileVersions = newDirectoryVersion.Files.ToArray()

                let newLocalFileVersions =
                    sourceFileVersions
                    |> Array.map (fun file -> file.ToLocalFileVersion DateTime.UtcNow)

                for index in 0 .. newLocalFileVersions.Length - 1 do
                    let sourceFileVersion = sourceFileVersions[index]
                    let fileVersion = newLocalFileVersions[index]
                    let existingFileOnDisk = FileInfo(fileVersion.FullName)
                    let objectFile = FileInfo(fileVersion.FullObjectPath)

                    if not <| objectFile.Exists then
                        // This is an error. There _should_ be a file in the object cache for every file in each DirectoryVersion.
                        //   Anyway, we'll just download it from the server (again).
                        let getDownloadUriParameters =
                            Storage.GetDownloadUriParameters(
                                OwnerId = $"{Current().OwnerId}",
                                OwnerName = Current().OwnerName,
                                OrganizationId = $"{Current().OrganizationId}",
                                OrganizationName = Current().OrganizationName,
                                RepositoryId = $"{Current().RepositoryId}",
                                RepositoryName = Current().RepositoryName,
                                ReferenceId = targetReferenceId,
                                CorrelationId = correlationId
                            )

                        match! downloadFileVersionsFromObjectStorage getDownloadUriParameters [| sourceFileVersion |] correlationId with
                        | Ok _ ->
                            logToAnsiConsole Colors.Verbose $"Downloaded {fileVersion.FullObjectPath} from the object storage provider."

                            ()
                        | Error error -> invalidOp error

                    if existingFileOnDisk.Exists then
                        // Need to compare existing file to new version from the object cache.
                        let findFileVersionFromPreviousGraceStatus = previousDirectoryVersion.Files.Where(fun f -> f.RelativePath = fileVersion.RelativePath)

                        if findFileVersionFromPreviousGraceStatus.Count() > 0 then
                            let fileVersionFromPreviousGraceStatus = findFileVersionFromPreviousGraceStatus.First()

                            // Save measures the linked file. Compare metadata without requiring read access to its contents.
                            let lengthMatches =
                                if existingFileOnDisk.Attributes.HasFlag(FileAttributes.ReparsePoint) then
                                    try
                                        match existingFileOnDisk.ResolveLinkTarget(true) with
                                        | null -> existingFileOnDisk.Length = fileVersion.Size
                                        | :? FileInfo as file -> file.Exists && file.Length = fileVersion.Size
                                        | _ -> false
                                    with
                                    | :? IOException
                                    | :? UnauthorizedAccessException -> false
                                else
                                    existingFileOnDisk.Length = fileVersion.Size

                            // If the length or content identity changes in the new version, we'll delete the
                            //   file in the working directory, and copy the version from the object cache to replace it.
                            if
                                not lengthMatches
                                || fileVersionFromPreviousGraceStatus.Sha256Hash <> fileVersion.Sha256Hash
                                || (fileVersionFromPreviousGraceStatus.Blake3Hash <> Blake3Hash String.Empty
                                    && fileVersion.Blake3Hash <> Blake3Hash String.Empty
                                    && fileVersionFromPreviousGraceStatus.Blake3Hash <> fileVersion.Blake3Hash)
                            then
                                //logToAnsiConsole
                                //    Colors.Verbose
                                //    $"Replacing {fileVersion.FullName}; previous length: {fileVersionFromPreviousGraceStatus.Size}; new length: {fileVersion.Size}."

                                existingFileOnDisk.Delete()
                                File.Copy(fileVersion.FullObjectPath, fileVersion.FullName)
                    else
                        // No existing file, so just copy it into place.
                        //logToAnsiConsole Colors.Verbose $"Copying file {fileVersion.FullName} from object cache; no existing file."
                        File.Copy(fileVersion.FullObjectPath, fileVersion.FullName)

                // Delete unnecessary directories.
                // Get DirectoryVersions for the subdirectories of the new DirectoryVersion.
                //logToAnsiConsole
                //    Colors.Verbose
                //    $"Services.CLI.fs: updateWorkingDirectory(): {Markup.Escape(serialize (updatedGraceStatus.Index.Select(fun x -> x.Value.DirectoryVersionId)))}"

                //logToAnsiConsole
                //    Colors.Verbose
                //    $"Services.CLI.fs: updateWorkingDirectory(): {Markup.Escape(serialize (newDirectoryVersions.Select(fun x -> x.DirectoryVersionId)))}"

                //let previousDirectoryIds = previousGraceStatus.Index.Values.Select(fun dv -> (dv.DirectoryVersionId, dv.RelativePath))
                //let updatedDirectoryIds = updatedGraceStatus.Index.Values.Select(fun dv -> (dv.DirectoryVersionId, dv.RelativePath))
                //logToAnsiConsole Colors.Verbose $"{serialize previousDirectoryIds}"
                //logToAnsiConsole Colors.Verbose $"{serialize updatedDirectoryIds}"

                let subdirectoryVersions = newDirectoryVersion.Directories.Select(fun directoryVersionId -> updatedGraceStatus.Index[directoryVersionId])
                // Loop through the actual subdirectories on disk.
                for subdirectoryInfo in directoryInfo.EnumerateDirectories().ToArray() do
                    // If we don't have this subdirectory listed in new parent DirectoryVersion, and it's a directory that we shouldn't ignore,
                    //    that means that it was deleted, and we should delete it from the working directory.
                    let relativeSubdirectoryPath =
                        Path.GetRelativePath(Current().RootDirectory, subdirectoryInfo.FullName)
                        |> normalizeFilePath

                    let retained =
                        subdirectoryVersions
                        |> Seq.exists (fun subdirectoryVersion -> subdirectoryVersion.RelativePath = relativeSubdirectoryPath)

                    if not retained then
                        removeObsoleteDirectory subdirectoryInfo

                // Delete unnecessary files.
                // Loop through the actual files on disk.
                for fileInfo in directoryInfo.EnumerateFiles() do
                    // If we don't have this file in the new version of the directory, and it's a file that we shouldn't ignore,
                    //   that means that it was deleted, and we should delete it from the working directory.
                    // Ignored files get... ignored.
                    if
                        not (newLocalFileVersions.Any(fun fileVersion -> fileVersion.FullName = fileInfo.FullName))
                        && not (
                            owned (
                                Path.GetRelativePath(Current().RootDirectory, fileInfo.FullName)
                                |> normalizeFilePath
                            )
                        )
                        && not (shouldIgnoreFile fileInfo.FullName)
                    then
                        //logToAnsiConsole Colors.Verbose $"Deleting file {fileInfo.FullName}."
                        fileInfo.Delete()
        }

    /// Sends the current save message to the SDK and records the resulting Grace reference.
    let createSaveReference (rootDirectoryVersion: LocalDirectoryVersion) message correlationId =
        task {
            //Activity.Current <- new Activity("createSaveReference")
            let createReferenceParameters =
                Parameters.Branch.CreateReferenceParameters(
                    OwnerId = $"{Current().OwnerId}",
                    OrganizationId = $"{Current().OrganizationId}",
                    RepositoryId = $"{Current().RepositoryId}",
                    BranchId = $"{Current().BranchId}",
                    CorrelationId = correlationId,
                    ReferenceId = ReferenceId.NewGuid(),
                    DirectoryVersionId = rootDirectoryVersion.DirectoryVersionId,
                    Sha256Hash = rootDirectoryVersion.Sha256Hash,
                    Message = message
                )

            let! result = Branch.Save createReferenceParameters
            //Activity.Current.SetTag("CorrelationId", correlationId) |> ignore
            match result with
            | Ok returnValue ->
                //logToAnsiConsole Colors.Verbose $"Created a save in branch {Current().BranchName}. Sha256Hash: {rootDirectoryVersion.Sha256Hash.Substring(0, 8)}. CorrelationId: {returnValue.CorrelationId}."
                //Activity.Current.AddTag("Created Save reference", "true")
                //                .SetStatus(ActivityStatusCode.Ok, returnValue.ReturnValue) |> ignore
                ()
            | Error error ->
                let message = $"An error occurred while creating a save that contains the current differences. CorrelationId: {error.CorrelationId}."
                reportFileError message [ message ]
            //Activity.Current.AddTag("Created Save reference", "false")
            //                .AddTag("Server path", error.Properties["Path"])
            //                .SetStatus(ActivityStatusCode.Error, error.Error) |> ignore
            //Activity.Current.Dispose()
            return result
        }

    /// Models cli current state capture source values passed between the parser and services handlers.
    type CliCurrentStateCaptureSource =
        | ExplicitReference
        | ExistingReference
        | GraceWatch
        | CreatedSave

    /// Models cli current state capture result values passed between the parser and services handlers.
    type CliCurrentStateCaptureResult =
        {
            TargetReferenceId: ReferenceId
            RootDirectoryId: DirectoryVersionId
            RootDirectorySha256Hash: Sha256Hash
            RootDirectoryBlake3Hash: Blake3Hash
            Source: CliCurrentStateCaptureSource
            CreatedSaveMessage: string option
        }

    /// Models cli current state capture operations values passed between the parser and services handlers.
    type CliCurrentStateCaptureOperations =
        {
            GetBranch: unit -> Task<GraceResult<BranchDto>>
            GetGraceWatchStatus: unit -> Task<GraceWatchStatus option>
            ReadGraceStatus: unit -> Task<GraceStatus>
            ScanForDifferences: GraceStatus -> Task<List<FileSystemDifference>>
            CopyUpdatedFilesToObjectCache: List<FileSystemDifference> -> Task<seq<LocalFileVersion>>
            BuildUpdatedGraceStatus: GraceStatus -> List<FileSystemDifference> -> Task<GraceStatus * List<LocalDirectoryVersion>>
            UploadFileVersions: seq<LocalFileVersion> -> Task<Result<FileVersion array, GraceError>>
            GetSavedDirectoryVersions: GraceStatus -> Task<Result<DirectoryVersion array, GraceError>>
            UploadDirectoryVersions: List<DirectoryVersion> -> Task<Result<unit, GraceError>>
            ApplyGraceStatusIncremental: GraceStatus -> IEnumerable<LocalDirectoryVersion> -> IEnumerable<FileSystemDifference> -> Task<unit>
            /// Reads local status with the revision it reflects, for a write that must not overwrite a concurrent one.
            ReadGraceStatusWithRevision: unit -> Task<GraceStatus * int64>
            /// Writes local status only if it is still at the given revision; Error carries the revision found instead.
            ApplyGraceStatusIncrementalIfRevision:
                int64 -> GraceStatus -> IEnumerable<LocalDirectoryVersion> -> IEnumerable<FileSystemDifference> -> Task<Result<int64, int64>>
            CreateSaveReference: LocalDirectoryVersion -> string -> Task<Result<ReferenceId, GraceError>>
            EnsureLocalFileContent: LocalFileVersion -> Task<bool>
            NewDirectoryVersionId: unit -> DirectoryVersionId
            /// Reads one DirectoryVersion's state, to classify a DirectoryVersion under a missing one during recovery.
            GetDirectoryVersion: DirectoryVersionId -> Task<Result<Grace.Types.DirectoryVersion.DirectoryVersionDto, GraceError>>
        }

    /// Projects the capture operations a save's missing-DirectoryVersion recovery uses.
    let private captureRecoveryOperations (operations: CliCurrentStateCaptureOperations) =
        {
            SaveDirectoryVersions = operations.UploadDirectoryVersions
            EnsureLocalFileContent = operations.EnsureLocalFileContent
            UploadFileVersions = operations.UploadFileVersions
            NewDirectoryVersionId = operations.NewDirectoryVersionId
            GetDirectoryVersion = operations.GetDirectoryVersion
        }

    /// Checks whether reference has root on branch is true for the parsed command input.
    let private referenceHasRootOnBranch branchId rootDirectoryId rootDirectorySha256Hash rootDirectoryBlake3Hash (referenceDto: ReferenceDto) =
        referenceDto.ReferenceId <> ReferenceId.Empty
        && referenceDto.BranchId = branchId
        && referenceDto.DirectoryId = rootDirectoryId
        && referenceDto.Sha256Hash = rootDirectorySha256Hash
        && localUnknownOrSameBlake3MatchesTrusted referenceDto.Blake3Hash rootDirectoryBlake3Hash

    /// Finds a Reference on this Branch that already records the complete local root.
    let internal tryFindReferenceForRoot rootDirectoryId rootDirectorySha256Hash rootDirectoryBlake3Hash (branchDto: BranchDto) =
        [
            branchDto.LatestReference
            branchDto.LatestSave
            branchDto.LatestCommit
            branchDto.LatestCheckpoint
            branchDto.LatestPromotion
        ]
        |> Seq.tryFind (referenceHasRootOnBranch branchDto.BranchId rootDirectoryId rootDirectorySha256Hash rootDirectoryBlake3Hash)

    /// Reads changed file versions referenced by updated directories from ParseResult, local configuration, or Grace ids.
    let internal getChangedFileVersionsReferencedByUpdatedDirectories
        (differences: List<FileSystemDifference>)
        (directoryVersions: List<LocalDirectoryVersion>)
        =
        let changedFilePaths = HashSet<RelativePath>()

        differences
        |> Seq.iter (fun difference ->
            match difference.DifferenceType, difference.FileSystemEntryType with
            | (DifferenceType.Add | DifferenceType.Change), FileSystemEntryType.File -> changedFilePaths.Add(difference.RelativePath) |> ignore
            | _ -> ())

        directoryVersions
        |> Seq.collect (fun directoryVersion -> directoryVersion.Files)
        |> Seq.filter (fun fileVersion -> changedFilePaths.Contains fileVersion.RelativePath)
        |> Seq.distinctBy (fun fileVersion -> fileVersion.RelativePath, fileVersion.Sha256Hash, fileVersion.Blake3Hash)
        |> Seq.toList

    /// Updates CLI authentication state for save disabled error while keeping token handling centralized.
    let private saveDisabledError correlationId =
        GraceError.Create "Save is disabled on this branch, and local changes require a Save before branch annotation can continue." correlationId

    /// Summarizes the files captured by Grace Watch and the save reference created for them.
    let private createCaptureResult source createdSaveMessage rootDirectoryId rootDirectorySha256Hash rootDirectoryBlake3Hash targetReferenceId =
        {
            TargetReferenceId = targetReferenceId
            RootDirectoryId = rootDirectoryId
            RootDirectorySha256Hash = rootDirectorySha256Hash
            RootDirectoryBlake3Hash = rootDirectoryBlake3Hash
            Source = source
            CreatedSaveMessage = createdSaveMessage
        }

    /// Coordinates trusted root blake3 for capture behavior for this CLI command path.
    let private trustedRootBlake3ForCapture localRootBlake3 (referenceDto: ReferenceDto) =
        if String.IsNullOrWhiteSpace(string localRootBlake3) then
            referenceDto.Blake3Hash
        else
            localRootBlake3

    /// Updates Annotate's local index and root hashes after applying the uploaded file metadata.
    let private syncGraceStatusWithUploadedDirectoryVersions
        (updatedGraceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (uploadedDirectoryVersions: List<DirectoryVersion>)
        =
        let localDirectoryVersionsById = Dictionary<DirectoryVersionId, LocalDirectoryVersion>()

        for localDirectoryVersion in newDirectoryVersions do
            localDirectoryVersionsById[localDirectoryVersion.DirectoryVersionId] <- localDirectoryVersion

        let syncedDirectoryVersions =
            uploadedDirectoryVersions
            |> Seq.map (fun uploadedDirectoryVersion ->
                match localDirectoryVersionsById.TryGetValue uploadedDirectoryVersion.DirectoryVersionId with
                | true, localDirectoryVersion ->
                    // The upload step already paired each uploaded file with the write time recorded before hashing it.
                    let synced = uploadedDirectoryVersion.ToLocalDirectoryVersion localDirectoryVersion.LastWriteTimeUtc
                    synced.Files <- List<LocalFileVersion>(localDirectoryVersion.Files)
                    synced
                | _ -> uploadedDirectoryVersion.ToLocalDirectoryVersion DateTime.UtcNow)
            |> Seq.toList

        let syncedIndex = GraceIndex()

        for kvp in updatedGraceStatus.Index do
            syncedIndex.TryAdd(kvp.Key, kvp.Value) |> ignore

        for localDirectoryVersion in syncedDirectoryVersions do
            syncedIndex[localDirectoryVersion.DirectoryVersionId] <- localDirectoryVersion

        let mutable syncedRootDirectoryVersion = Unchecked.defaultof<LocalDirectoryVersion>

        let rootDirectorySha256Hash =
            if syncedIndex.TryGetValue(updatedGraceStatus.RootDirectoryId, &syncedRootDirectoryVersion) then
                syncedRootDirectoryVersion.Sha256Hash
            else
                updatedGraceStatus.RootDirectorySha256Hash

        let rootDirectoryBlake3Hash =
            if syncedIndex.TryGetValue(updatedGraceStatus.RootDirectoryId, &syncedRootDirectoryVersion) then
                syncedRootDirectoryVersion.Blake3Hash
            else
                updatedGraceStatus.RootDirectoryBlake3Hash

        { updatedGraceStatus with Index = syncedIndex; RootDirectorySha256Hash = rootDirectorySha256Hash; RootDirectoryBlake3Hash = rootDirectoryBlake3Hash },
        List<LocalDirectoryVersion>(syncedDirectoryVersions)

    /// Captures the current repository root into a Grace save reference for watch-driven persistence.
    let private createSaveForCurrentRoot operations branchDto saveMessage correlationId rootDirectoryVersion =
        task {
            if not branchDto.SaveEnabled then
                return Error(saveDisabledError correlationId)
            else
                let createReference root = operations.CreateSaveReference root saveMessage

                match!
                    createWatchReferenceWithRecovery
                        (captureRecoveryOperations operations)
                        operations.ReadGraceStatusWithRevision
                        operations.ApplyGraceStatusIncrementalIfRevision
                        createReference
                        rootDirectoryVersion
                with
                | Error error -> return Error error
                | Ok(referenceId, recovered) ->
                    let finalRoot =
                        match recovered with
                        | None -> rootDirectoryVersion
                        | Some outcome -> getRootDirectoryVersion outcome.GraceStatus

                    return
                        Ok(
                            createCaptureResult
                                CreatedSave
                                (Some saveMessage)
                                finalRoot.DirectoryVersionId
                                finalRoot.Sha256Hash
                                finalRoot.Blake3Hash
                                referenceId
                        )
        }

    /// Resolves a Reference from the explicit selection, Watch, or a complete scan.
    let private resolveCurrentStateCore operations (explicitReferenceId: ReferenceId option) (saveMessage: string) (correlationId: CorrelationId) =
        task {
            match explicitReferenceId with
            | Some referenceId when referenceId <> ReferenceId.Empty ->
                return Ok(createCaptureResult ExplicitReference None DirectoryVersionId.Empty (Sha256Hash String.Empty) (Blake3Hash String.Empty) referenceId)
            | _ ->
                match! operations.GetBranch() with
                | Error error -> return Error error
                | Ok branchReturnValue ->
                    let branchDto = branchReturnValue.ReturnValue

                    match! operations.GetGraceWatchStatus() with
                    | Some graceWatchStatus ->
                        match
                            tryFindReferenceForRoot
                                graceWatchStatus.RootDirectoryId
                                graceWatchStatus.RootDirectorySha256Hash
                                graceWatchStatus.RootDirectoryBlake3Hash
                                branchDto
                        with
                        | Some referenceDto ->
                            return
                                Ok(
                                    createCaptureResult
                                        GraceWatch
                                        None
                                        graceWatchStatus.RootDirectoryId
                                        graceWatchStatus.RootDirectorySha256Hash
                                        (trustedRootBlake3ForCapture graceWatchStatus.RootDirectoryBlake3Hash referenceDto)
                                        referenceDto.ReferenceId
                                )
                        | None ->
                            let rootDirectoryVersion =
                                LocalDirectoryVersion.CreateWithHashes
                                    graceWatchStatus.RootDirectoryId
                                    (Current().OwnerId)
                                    (Current().OrganizationId)
                                    (Current().RepositoryId)
                                    Constants.RootDirectoryPath
                                    graceWatchStatus.RootDirectorySha256Hash
                                    graceWatchStatus.RootDirectoryBlake3Hash
                                    (List<DirectoryVersionId>())
                                    (List<LocalFileVersion>())
                                    0L
                                    DateTime.UtcNow

                            return! createSaveForCurrentRoot operations branchDto saveMessage correlationId rootDirectoryVersion
                    | None ->
                        let! previousGraceStatus = operations.ReadGraceStatus()
                        let! differences = operations.ScanForDifferences previousGraceStatus
                        let recoveryOperations = captureRecoveryOperations operations

                        /// Creates the Save Reference, recovering once if the server no longer has its root, and then
                        /// writes the local status the Reference names.
                        let createSaveAndApplyStatus (outcome: DirectoryVersionUploadOutcome) =
                            task {
                                if not branchDto.SaveEnabled then
                                    return Error(saveDisabledError correlationId)
                                else
                                    let createReference rootDirectoryVersion = operations.CreateSaveReference rootDirectoryVersion saveMessage

                                    match! createReferenceWithRecovery recoveryOperations createReference outcome with
                                    | Error error -> return Error error
                                    | Ok(referenceId, finalOutcome) ->
                                        if differences.Count > 0 || finalOutcome.Recovered then
                                            do! operations.ApplyGraceStatusIncremental finalOutcome.GraceStatus finalOutcome.NewDirectoryVersions differences

                                        let rootDirectoryVersion = getRootDirectoryVersion finalOutcome.GraceStatus

                                        return
                                            Ok(
                                                createCaptureResult
                                                    CreatedSave
                                                    (Some saveMessage)
                                                    rootDirectoryVersion.DirectoryVersionId
                                                    rootDirectoryVersion.Sha256Hash
                                                    rootDirectoryVersion.Blake3Hash
                                                    referenceId
                                            )
                            }

                        let collision = tryFindSavePathCollision previousGraceStatus differences

                        if collision.IsSome then
                            return Error(GraceError.Create collision.Value correlationId)
                        elif differences.Count = 0 then
                            match
                                tryFindReferenceForRoot
                                    previousGraceStatus.RootDirectoryId
                                    previousGraceStatus.RootDirectorySha256Hash
                                    previousGraceStatus.RootDirectoryBlake3Hash
                                    branchDto
                            with
                            | Some referenceDto ->
                                return
                                    Ok(
                                        createCaptureResult
                                            ExistingReference
                                            None
                                            previousGraceStatus.RootDirectoryId
                                            previousGraceStatus.RootDirectorySha256Hash
                                            (trustedRootBlake3ForCapture previousGraceStatus.RootDirectoryBlake3Hash referenceDto)
                                            referenceDto.ReferenceId
                                    )
                            | None ->
                                return!
                                    createSaveAndApplyStatus
                                        {
                                            GraceStatus = previousGraceStatus
                                            NewDirectoryVersions = List<LocalDirectoryVersion>()
                                            KnownDirectoryVersions = Array.empty
                                            Recovered = false
                                        }
                        elif not branchDto.SaveEnabled then
                            return Error(saveDisabledError correlationId)
                        else
                            let! _ = operations.CopyUpdatedFilesToObjectCache differences
                            let! (updatedGraceStatus, newDirectoryVersions) = operations.BuildUpdatedGraceStatus previousGraceStatus differences
                            let fileVersionsToUpload = getChangedFileVersionsReferencedByUpdatedDirectories differences newDirectoryVersions

                            match! operations.UploadFileVersions fileVersionsToUpload with
                            | Error error -> return Error error
                            | Ok uploadedFileVersions ->
                                /// Read the server tree only when local references cannot supply this Save.
                                let readTree _ = operations.GetSavedDirectoryVersions previousGraceStatus

                                match! resolveSaveInputs recoveryOperations previousGraceStatus readTree newDirectoryVersions uploadedFileVersions with
                                | Error error -> return Error error
                                | Ok(savedDirectoryVersions, uploadedFileVersions, serverDirectories) ->
                                    let uploadedDirectoryVersions =
                                        applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                                            uploadedFileVersions
                                            (withPreviousStatusDirectoryVersions previousGraceStatus savedDirectoryVersions)
                                            newDirectoryVersions

                                    let updatedGraceStatus, newDirectoryVersions =
                                        syncGraceStatusWithUploadedDirectoryVersions updatedGraceStatus newDirectoryVersions uploadedDirectoryVersions

                                    match!
                                        uploadDirectoryVersionsWithRecovery
                                            recoveryOperations
                                            updatedGraceStatus
                                            newDirectoryVersions
                                            uploadedDirectoryVersions
                                            serverDirectories
                                    with
                                    | Error error -> return Error error
                                    | Ok outcome ->
                                        let outcome =
                                            { outcome with
                                                GraceStatus =
                                                    { outcome.GraceStatus with
                                                        LastSuccessfulFileUpload = getCurrentInstant ()
                                                        LastSuccessfulDirectoryVersionUpload = getCurrentInstant ()
                                                    }
                                            }

                                        return! createSaveAndApplyStatus outcome
        }

    /// Report local read failures to the caller before it can use a stale Reference.
    let resolveCliCurrentStateTargetReference operations explicitReferenceId saveMessage correlationId =
        task {
            try
                return! resolveCurrentStateCore operations explicitReferenceId saveMessage correlationId
            with :? IOException as ex ->
                return Error(GraceError.Create ex.Message correlationId)
        }

    /// Parses command input into typed values.
    let parseCreatedReferenceId correlationId (returnValue: GraceReturnValue<string>) =
        let mutable referenceIdProperty = Unchecked.defaultof<obj>

        if returnValue.Properties.TryGetValue(nameof ReferenceId, &referenceIdProperty) then
            match Guid.TryParse(string referenceIdProperty) with
            | true, referenceId -> Ok referenceId
            | false, _ -> Error(GraceError.Create $"Save reference creation returned an invalid ReferenceId property: {referenceIdProperty}." correlationId)
        else
            Error(GraceError.Create "Save reference creation did not return a ReferenceId property." correlationId)

    /// Generates a temporary file name within the ObjectDirectory, and returns the full file path.
    /// This file name will be used to copy modified files into before renaming them with their proper names and SHA256 values.
    let getTemporaryFilePath () =
        // The rename is all-or-nothing only within one drive, and the system's temporary directory can be on another one.
        let objectDirectory = Directory.CreateDirectory(Current().ObjectDirectory)

        Path.GetFullPath(Path.Combine(objectDirectory.FullName, $"{Path.GetRandomFileName()}.gracetmp"))

    /// Captures the working file once and waits between attempts if a Windows reader blocks cache repair. A required copy raises its
    /// failure. An optional copy reports it and returns None.
    let private copyToObjectDirectoryCore required (wait: int -> Task) (filePath: FilePath) : Task<FileVersion option> =
        task {
            try
                if File.Exists(filePath) then
                    // First, capture the file by copying it to a temp name
                    let tempFilePath = getTemporaryFilePath ()

                    // A copy that was moved into place is already gone. One that can't be deleted is harmless, because its name is never used again.
                    use _ =
                        { new IDisposable with
                            member _.Dispose() =
                                try
                                    File.Delete(tempFilePath)
                                with
                                | :? IOException
                                | :? UnauthorizedAccessException -> ()
                        }

                    //logToConsole $"filePath: {filePath}; tempFilePath: {tempFilePath}"

                    Constants.DefaultFileCopyRetryPolicy.Execute(fun () -> File.Copy(sourceFileName = filePath, destFileName = tempFilePath, overwrite = true))

                    // Now that we've copied it, compute the SHA-256 hash.
                    let relativeFilePath = Path.GetRelativePath(Current().RootDirectory, filePath)

                    use tempFileStream = File.Open(tempFilePath, fileStreamOptionsRead)

                    let! isBinary = isBinaryFile tempFileStream
                    tempFileStream.Position <- 0
                    let! sha256Hash = computeSha256ForFile tempFileStream relativeFilePath
                    tempFileStream.Position <- 0
                    let! fileContentHash = computeBlake3ForFile tempFileStream
                    let blake3Hash = Blake3Hash $"{fileContentHash}"
                    //logToConsole $"filePath: {filePath}; tempFilePath: {tempFilePath}; SHA256: {sha256Hash}"

                    // I'm going to rename the temp file below, using the SHA-256 hash, so I'll close the file and dispose the stream first.
                    do! tempFileStream.DisposeAsync()

                    // Get the new name for this version of the file, including the SHA-256 hash.
                    let relativeDirectoryPath = getLocalRelativeDirectory filePath (Current().RootDirectory)

                    let objectFileName = getLocalObjectCacheFileName (RelativePath relativeFilePath) (Sha256Hash $"{sha256Hash}") blake3Hash

                    let objectDirectoryPath = Path.Combine(Current().ObjectDirectory, relativeDirectoryPath)

                    let objectFilePath = Path.Combine(objectDirectoryPath, objectFileName)
                    //logToConsole $"relativeDirectoryPath: {relativeDirectoryPath}; objectFileName: {objectFileName}; objectFilePath: {objectFilePath}"

                    /// Converts a filesystem entry into the file-version payload sent during save capture.
                    let createFileVersion (objectFilePathInfo: FileInfo) =
                        FileVersion.CreateWithHashes
                            (RelativePath relativeFilePath)
                            (Sha256Hash $"{sha256Hash}")
                            blake3Hash
                            String.Empty
                            isBinary
                            objectFilePathInfo.Length

                    // If we don't already have this file, with this exact SHA256, make sure the directory exists,
                    //   and rename the temp file to the proper SHA256-enhanced name of the file.
                    let movedIntoPlace =
                        if File.Exists(objectFilePath) then
                            false
                        else
                            //logToConsole $"Before moving temp file to object storage..."
                            Directory.CreateDirectory(objectDirectoryPath) |> ignore // No-op if the directory already exists

                            try
                                File.Move(tempFilePath, objectFilePath)
                                true
                            with
                            // Another process, such as Watch, just put a file here. Its content is checked below like any other existing file's.
                            | :? IOException when File.Exists(objectFilePath) ->
                                false

                    let mutable ready = movedIntoPlace
                    let mutable delayMs = 50

                    while not ready do
                        try
                            // Another process may have repaired the file while we waited.
                            use objectFileStream = File.Open(objectFilePath, fileStreamOptionsRead)
                            let! existingFileContentHash = computeBlake3ForFile objectFileStream
                            do! objectFileStream.DisposeAsync()

                            if Blake3Hash $"{existingFileContentHash}" <> blake3Hash then
                                File.Move(tempFilePath, objectFilePath, true)

                            ready <- true
                        with ex when
                            delayMs <= 400
                            && OperatingSystem.IsWindows()
                            && (ex.HResult = 0x80070020 || ex.HResult = 0x80070005) ->
                            do! wait delayMs
                            delayMs <- delayMs * 2

                    return Some(createFileVersion (FileInfo objectFilePath))
                //return result
                else
                    // Exists also returns false on access errors. Ask the filesystem for the reason before reporting a missing file.
                    if required then
                        File.GetAttributes(filePath) |> ignore

                    let message = $"File {filePath} does not exist."
                    reportFileError message [ message ]
                    return None
            with
            | ex when required -> return raise (IOException($"Error copying {filePath}: {ex.Message}", ex))
            | ex ->
                reportFileError $"Error copying {filePath}: {ex.Message}" [ $"Exception in copyToObjectDirectory: {ExceptionResponse.Create ex}" ]

                return None
        }

    /// Copies a file whose caller decides whether the content is still needed. Tests pass their own `wait`.
    let internal copyToObjectDirectoryWithRetryDelay (wait: int -> Task) (filePath: FilePath) = copyToObjectDirectoryCore false wait filePath

    /// Copies a file to the Object Directory and includes its SHA-256 hash in the object file name.
    let copyToObjectDirectory (filePath: FilePath) = copyToObjectDirectoryWithRetryDelay Task.Delay filePath

    /// A command must copy every changed file before it can publish the new root. It tries them all, so its error names each one it couldn't copy.
    let private copyUpdatedFilesToObjectCacheCore (progressTask: ProgressTask option) (differences: List<FileSystemDifference>) =
        task {
            // Get the list of files that have been added or changed.
            let relativePathsOfUpdatedFiles =
                differences
                    .Select(fun difference ->
                        match difference.DifferenceType with
                        | Add ->
                            match difference.FileSystemEntryType with
                            | FileSystemEntryType.File -> Some difference.RelativePath
                            | FileSystemEntryType.Directory -> None
                        | Change ->
                            match difference.FileSystemEntryType with
                            | FileSystemEntryType.File -> Some difference.RelativePath
                            | FileSystemEntryType.Directory -> None
                        | Delete -> None)
                    .Where(fun relativePathOption -> relativePathOption.IsSome)
                    .Select(fun relativePath -> relativePath.Value)
            //logToAnsiConsole Colors.Verbose $"relativePathsOfUpdatedFiles: {serialize relativePathsOfUpdatedFiles}"

            // Save and Diff stage the files before they ask for upload URLs. Refuse before the first cache write.
            let provider = Current().ObjectStorageProvider

            if provider <> AzureBlobStorage && relativePathsOfUpdatedFiles.Any() then
                invalidOp (unsupportedStorageMessage provider)

            // Create new LocalFileVersion instances for each updated file.
            let increment =
                match progressTask with
                | Some t when differences.Count > 0 -> (100.0 - t.Value) / float differences.Count
                | _ -> 0.0

            let newFileVersions = ConcurrentQueue<LocalFileVersion>()
            let failedCopies = ConcurrentQueue<IOException>()

            do!
                Parallel.ForEachAsync(
                    relativePathsOfUpdatedFiles,
                    Constants.ParallelOptions,
                    (fun relativePath continuationToken ->
                        ValueTask(
                            task {
                                //logToAnsiConsole Colors.Verbose $"In Services.CLI.copyToObjectDirectory: Copying {relativePath} to object storage."
                                try
                                    match! copyToObjectDirectoryCore true Task.Delay (Path.Combine(Current().RootDirectory, relativePath)) with
                                    | Some fileVersion -> newFileVersions.Enqueue(fileVersion.ToLocalFileVersion(DateTime.UtcNow))
                                    //logToAnsiConsole Colors.Verbose $"Copied {fileVersion.RelativePath} to {fileVersion.GetObjectFileName} in object storage."
                                    | None -> raise (IOException($"Could not copy {relativePath} to the object cache."))
                                with :? IOException as ex ->
                                    failedCopies.Enqueue(ex)

                                match progressTask with
                                | Some t -> t.Increment(increment)
                                | None -> ()
                            }
                        ))
                )

            raiseFileFailures failedCopies
            return newFileVersions
        }

    /// Makes one file's recorded bytes available in the local object cache. Uses the cached file when its content matches.
    /// Otherwise copies the working-tree file in, and only accepts it when its SHA-256 and BLAKE3 hashes match the recorded
    /// file, so the cache never holds other bytes under the recorded name.
    let ensureLocalFileContentInObjectCache (fileVersion: LocalFileVersion) =
        task {
            let! hasContent =
                task {
                    try
                        return! checkObjectCacheContent true fileVersion
                    with
                    // Try the working file if the cached copy can't be read.
                    | :? IOException
                    | :? UnauthorizedAccessException -> return false
                }

            if hasContent then
                return true
            else
                let workingFilePath = Path.Combine(Current().RootDirectory, string fileVersion.RelativePath)

                if not (File.Exists(workingFilePath)) then
                    return false
                else
                    match! copyToObjectDirectory workingFilePath with
                    | Some copiedFileVersion ->
                        return
                            copiedFileVersion.Sha256Hash = fileVersion.Sha256Hash
                            && copiedFileVersion.Blake3Hash = fileVersion.Blake3Hash
                    | None -> return false
        }

    /// Puts every scanned file in the object cache, and calls `onFileDone` after each one. Raises an error that names the files whose
    /// recorded bytes it can't find, so the caller stops before it uploads anything. The usual cause is an edit made since the scan.
    let ensureScannedFilesInObjectCache (onFileDone: unit -> unit) (fileVersions: seq<LocalFileVersion>) =
        task {
            let missingFiles = ConcurrentQueue<RelativePath>()

            do!
                Parallel.ForEachAsync(
                    fileVersions,
                    Constants.ParallelOptions,
                    (fun fileVersion _ ->
                        ValueTask(
                            task {
                                let! hasContent = ensureLocalFileContentInObjectCache fileVersion

                                if not hasContent then
                                    missingFiles.Enqueue(fileVersion.RelativePath)

                                onFileDone ()
                            }
                        ))
                )

            if not missingFiles.IsEmpty then
                let paths = String.Join(", ", missingFiles |> Seq.sort)
                invalidOp $"These files changed or could not be read after Grace scanned them: {paths}. Run the command again."
        }

    /// Check the complete scan before Branch or Diff writes any changed files to the object cache.
    let copyUpdatedFilesToObjectCache (t: ProgressTask) previousGraceStatus (differences: List<FileSystemDifference>) =
        tryFindSavePathCollision previousGraceStatus differences
        |> Option.iter invalidOp

        copyUpdatedFilesToObjectCacheCore (Some t) differences

    /// Coordinates copy updated files to object cache without progress behavior for this CLI command path.
    let copyUpdatedFilesToObjectCacheWithoutProgress (differences: List<FileSystemDifference>) = copyUpdatedFilesToObjectCacheCore None differences

    /// Uploads local file versions for the current repository through `upload`.
    let private uploadLocalFileVersionsWith
        (upload: GetUploadMetadataForFilesParameters -> Task<GraceResult<FileVersion array>>)
        (correlationId: CorrelationId)
        (fileVersions: seq<LocalFileVersion>)
        =
        task {
            let current = Current()

            let parameters =
                GetUploadMetadataForFilesParameters(
                    BranchId = string current.BranchId,
                    OwnerId = $"{current.OwnerId}",
                    OwnerName = current.OwnerName,
                    OrganizationId = $"{current.OrganizationId}",
                    OrganizationName = current.OrganizationName,
                    RepositoryId = $"{current.RepositoryId}",
                    RepositoryName = current.RepositoryName,
                    CorrelationId = correlationId,
                    FileVersions =
                        (fileVersions
                         |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                         |> Seq.toArray)
                )

            match! upload parameters with
            | Ok returnValue -> return Ok returnValue.ReturnValue
            | Error error -> return Error error
        }

    /// Coordinates default cli current state capture operations behavior for this CLI command path.
    let defaultCliCurrentStateCaptureOperations (correlationId: CorrelationId) =
        /// Reads branch from ParseResult, local configuration, or Grace ids.
        let getBranch () =
            let current = Current()

            let parameters =
                GetBranchParameters(
                    OwnerId = $"{current.OwnerId}",
                    OwnerName = current.OwnerName,
                    OrganizationId = $"{current.OrganizationId}",
                    OrganizationName = current.OrganizationName,
                    RepositoryId = $"{current.RepositoryId}",
                    RepositoryName = current.RepositoryName,
                    BranchId = $"{current.BranchId}",
                    BranchName = current.BranchName,
                    CorrelationId = correlationId
                )

            Grace.SDK.Branch.Get parameters


        /// Reads upload directory versions for capture data needed by the command workflow without changing remote state.
        let uploadDirectoryVersionsForCapture directoryVersions =
            task {
                match! saveDirectoryVersions directoryVersions correlationId with
                | Ok _ -> return Ok()
                | Error error -> return Error error
            }

        /// Builds the save-reference request that records a Grace Watch capture in the branch history.
        let createSaveReferenceForCapture rootDirectoryVersion saveMessage =
            task {
                match! createSaveReference rootDirectoryVersion saveMessage correlationId with
                | Ok returnValue -> return parseCreatedReferenceId correlationId returnValue
                | Error error -> return Error error
            }

        {
            GetBranch = getBranch
            GetGraceWatchStatus = watchStatusForPublication
            ReadGraceStatus = readGraceStatusFile
            ScanForDifferences = scanForStatusUpdate
            CopyUpdatedFilesToObjectCache =
                fun differences ->
                    task {
                        let! copied = copyUpdatedFilesToObjectCacheWithoutProgress differences
                        return copied :> seq<LocalFileVersion>
                    }
            BuildUpdatedGraceStatus = getNewGraceStatusAndDirectoryVersions
            UploadFileVersions = uploadLocalFileVersionsWith uploadFilesToObjectStorage correlationId
            GetSavedDirectoryVersions = fun previousGraceStatus -> getSavedDirectoryVersionsForRootDirectory previousGraceStatus.RootDirectoryId correlationId
            UploadDirectoryVersions = uploadDirectoryVersionsForCapture
            ApplyGraceStatusIncremental = applyGraceStatusIncremental
            ReadGraceStatusWithRevision = readGraceStatusWithRevision
            ApplyGraceStatusIncrementalIfRevision = applyGraceStatusIncrementalIfRevision
            CreateSaveReference = createSaveReferenceForCapture
            EnsureLocalFileContent = ensureLocalFileContentInObjectCache
            NewDirectoryVersionId = fun () -> DirectoryVersionId.NewGuid()
            GetDirectoryVersion = fun directoryVersionId -> getDirectoryVersionForRecovery directoryVersionId correlationId
        }

    /// Builds the server calls a save outside the capture path, such as `grace watch`'s, uses to recover from
    /// DirectoryVersions the server no longer has, scoped to the current repository configuration. File-content
    /// uploads ask `stillAllowed` in the CLI before each SDK call that uploads a file or writes a blob.
    let defaultMissingDirectoryVersionRecoveryOperations (stillAllowed: unit -> bool) (correlationId: CorrelationId) =
        { captureRecoveryOperations (defaultCliCurrentStateCaptureOperations correlationId) with
            UploadFileVersions = uploadLocalFileVersionsWith (uploadFilesToObjectStorageWhile stillAllowed) correlationId
        }

    let branchAnnotateImplicitSaveMessage = "Created during `grace branch annotate` operation."

    /// Resolves cli current state target reference for branch annotate from command options, configuration, or local state.
    let resolveCliCurrentStateTargetReferenceForBranchAnnotate (explicitReferenceId: ReferenceId option) (correlationId: CorrelationId) =
        resolveCliCurrentStateTargetReference
            (defaultCliCurrentStateCaptureOperations correlationId)
            explicitReferenceId
            branchAnnotateImplicitSaveMessage
            correlationId

    /// Coordinates matches option name behavior for this CLI command path.
    let private matchesOptionName (option: Option) (optionName: string) =
        let normalizedName = optionName.TrimStart('-')

        /// Evaluates has alias against parsed options and command state.
        let hasAlias alias = option.Aliases |> Seq.exists (fun optionAlias -> optionAlias = alias)

        option.Name = optionName
        || option.Name = normalizedName
        || hasAlias optionName
        || hasAlias normalizedName

    /// Looks up a parsed symbol by name, returning `ValueNone` when no symbol in the built command tree has that name.
    ///
    /// Startup builds only the requested top-level command's subtree, so shared helpers can ask for an option name that
    /// only other commands declare. System.CommandLine throws `ArgumentException` for such names.
    let private tryFindSymbolResultByName (parseResult: ParseResult) (name: string) =
        try
            ValueSome(parseResult.GetResult(name))
        with :? ArgumentException ->
            ValueNone

    /// Gets the parse result for a symbol by name, or null when it wasn't supplied or isn't declared in the built tree.
    let getResultByName (parseResult: ParseResult) (name: string) : SymbolResult =
        match tryFindSymbolResultByName parseResult name with
        | ValueSome result -> result
        | ValueNone -> null

    /// Gets a symbol's value by name, or the type's default when no command in the built tree declares that name.
    let getValueByName<'T> (parseResult: ParseResult) (name: string) : 'T =
        match tryFindSymbolResultByName parseResult name with
        | ValueSome _ -> parseResult.GetValue<'T>(name)
        | ValueNone -> Unchecked.defaultof<'T>

    /// Coordinates rec behavior for this CLI command path.
    let rec private hasOptionInCommandResult (commandResult: CommandResult) (optionName: string) =
        if isNull commandResult then
            false
        elif
            commandResult.Command.Options
            |> Seq.exists (fun option -> matchesOptionName option optionName)
        then
            true
        else
            match commandResult.Parent with
            | :? CommandResult as parent -> hasOptionInCommandResult parent optionName
            | _ -> false

    /// Checks if an option was present in the definition of the command.
    let isOptionPresent (parseResult: ParseResult) (optionName: string) =
        if not <| isNull (getResultByName parseResult optionName) then
            true
        else
            hasOptionInCommandResult parseResult.CommandResult optionName

    /// Checks if an option was implicitly specified (i.e. the default value was used), or explicitly specified by the user.
    let isOptionResultImplicit (parseResult: ParseResult) (optionName: string) =
        if isOptionPresent parseResult optionName then
            let result = getResultByName parseResult optionName

            if isNull result then
                true
            else
                let option = result :?> OptionResult
                option.Implicit
        else
            false

    /// Resolves correlation id from command options, configuration, or local state.
    let resolveCorrelationId (parseResult: ParseResult) : CorrelationId =
        if
            isOptionPresent parseResult OptionName.CorrelationId
            && not <| isOptionResultImplicit parseResult OptionName.CorrelationId
        then
            parseResult.GetValue(OptionName.CorrelationId)
        else
            match invocationCorrelationId with
            | Some correlationId -> correlationId
            | None ->
                let correlationId = generateCorrelationId ()
                invocationCorrelationId <- Some correlationId
                correlationId

    /// Adjusts command-line options to account for whether Id's or Name's were explicitly specified by the user,
    ///    or should be taken from default values.
    let getNormalizedIdsAndNames (parseResult: ParseResult) =

        /// Evaluates is explicit name against parsed options and command state.
        let isExplicitName (nameOption: string) =
            isOptionPresent parseResult nameOption
            && not <| isOptionResultImplicit parseResult nameOption
            && not <| String.IsNullOrWhiteSpace(getValueByName<string> parseResult nameOption)

        /// Coordinates needs fallback behavior for this CLI command path.
        let needsFallback (idOption: string) (nameOption: string) =
            isOptionPresent parseResult idOption
            && isOptionResultImplicit parseResult idOption
            && getValueByName<Guid> parseResult idOption = Guid.Empty
            && not <| isExplicitName nameOption

        let needsConfigFallback =
            needsFallback OptionName.OwnerId OptionName.OwnerName
            || needsFallback OptionName.OrganizationId OptionName.OrganizationName
            || needsFallback OptionName.RepositoryId OptionName.RepositoryName
            || needsFallback OptionName.BranchId OptionName.BranchName

        let config = if needsConfigFallback then Some(Current()) else None

        /// Reads normalized id from ParseResult, local configuration, or Grace ids.
        let getNormalizedId (idOption: string) (nameOption: string) (configValue: Guid) =
            let isImplicit = isOptionResultImplicit parseResult idOption
            let explicitName = isExplicitName nameOption
            let idValue = getValueByName<Guid> parseResult idOption

            if isImplicit && explicitName then Guid.Empty
            elif isImplicit && idValue = Guid.Empty && not explicitName then configValue
            else idValue

        // If the name was specified on the command line, but the id wasn't (i.e. the default value was specified, and Implicit = true),
        //   then we should only send the name, and we set the id to Guid.Empty.

        let mutable graceIds = GraceIds.Default

        if isOptionPresent parseResult OptionName.CorrelationId then
            graceIds <- { graceIds with CorrelationId = resolveCorrelationId parseResult }

        if
            isOptionPresent parseResult OptionName.OwnerId
            || isOptionPresent parseResult OptionName.OwnerName
        then
            let ownerId =
                let configValue =
                    config
                    |> Option.map (fun current -> current.OwnerId)
                    |> Option.defaultValue OwnerId.Empty

                getNormalizedId OptionName.OwnerId OptionName.OwnerName configValue

            graceIds <-
                { graceIds with
                    OwnerId = ownerId
                    OwnerIdString = if ownerId = Guid.Empty then "" else $"{ownerId}"
                    OwnerName = getValueByName<string> parseResult OptionName.OwnerName
                    HasOwner = true
                }

        if
            isOptionPresent parseResult OptionName.OrganizationId
            || isOptionPresent parseResult OptionName.OrganizationName
        then
            let organizationId =
                let configValue =
                    config
                    |> Option.map (fun current -> current.OrganizationId)
                    |> Option.defaultValue OrganizationId.Empty

                getNormalizedId OptionName.OrganizationId OptionName.OrganizationName configValue

            graceIds <-
                { graceIds with
                    OrganizationId = organizationId
                    OrganizationIdString = if organizationId = Guid.Empty then "" else $"{organizationId}"
                    OrganizationName = getValueByName<string> parseResult OptionName.OrganizationName
                    HasOrganization = true
                }

        if
            isOptionPresent parseResult OptionName.RepositoryId
            || isOptionPresent parseResult OptionName.RepositoryName
        then
            let repositoryId =
                let configValue =
                    config
                    |> Option.map (fun current -> current.RepositoryId)
                    |> Option.defaultValue RepositoryId.Empty

                getNormalizedId OptionName.RepositoryId OptionName.RepositoryName configValue

            graceIds <-
                { graceIds with
                    RepositoryId = repositoryId
                    RepositoryIdString = if repositoryId = Guid.Empty then "" else $"{repositoryId}"
                    RepositoryName = getValueByName<string> parseResult OptionName.RepositoryName
                    HasRepository = true
                }

        if
            isOptionPresent parseResult OptionName.BranchId
            || isOptionPresent parseResult OptionName.BranchName
        then
            let branchId =
                let configValue =
                    config
                    |> Option.map (fun current -> current.BranchId)
                    |> Option.defaultValue BranchId.Empty

                getNormalizedId OptionName.BranchId OptionName.BranchName configValue

            graceIds <-
                { graceIds with
                    BranchId = branchId
                    BranchIdString = if branchId = Guid.Empty then "" else $"{branchId}"
                    BranchName = getValueByName<string> parseResult OptionName.BranchName
                    HasBranch = true
                }

        graceIds

    /// Resolve the Branch once before staging a command's DirectoryVersions.
    let internal getDirectoryWriteIds parseResult =
        task {
            let ids = getNormalizedIdsAndNames parseResult

            if ids.BranchId <> Guid.Empty then
                return ids
            elif not ids.HasBranch then
                // update-index, diff sha and single-ID diff directoryid operate on the configured working tree.
                let branchId = Current().BranchId
                return { ids with BranchId = branchId; BranchIdString = string branchId; HasBranch = true }
            elif String.IsNullOrWhiteSpace ids.BranchName then
                return raise (InvalidOperationException "A destination Branch is required.")
            else
                let parameters =
                    GetBranchParameters(
                        OwnerId = ids.OwnerIdString,
                        OwnerName = ids.OwnerName,
                        OrganizationId = ids.OrganizationIdString,
                        OrganizationName = ids.OrganizationName,
                        RepositoryId = ids.RepositoryIdString,
                        RepositoryName = ids.RepositoryName,
                        BranchName = ids.BranchName,
                        CorrelationId = resolveCorrelationId parseResult
                    )

                match! Grace.SDK.Branch.Get parameters with
                | Ok result when result.ReturnValue.BranchId <> Guid.Empty ->
                    let branchId = result.ReturnValue.BranchId
                    return { ids with BranchId = branchId; BranchIdString = string branchId }
                | Ok _ -> return raise (InvalidOperationException "The destination Branch has no ID.")
                | Error error -> return raise (InvalidOperationException error.Error)
        }

    /// Use the same destination for every batch, including retries of missing children.
    let internal directoryWriteParameters (ids: GraceIds) correlationId =
        SaveDirectoryVersionsParameters(
            BranchId = ids.BranchIdString,
            OwnerId = ids.OwnerIdString,
            OwnerName = ids.OwnerName,
            OrganizationId = ids.OrganizationIdString,
            OrganizationName = ids.OrganizationName,
            RepositoryId = ids.RepositoryIdString,
            RepositoryName = ids.RepositoryName,
            CorrelationId = correlationId
        )
