namespace Grace.CLI.Command

open Grace.CLI
open Grace.CLI.LibraryLocalState
open Grace.CLI.LibraryOperation
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Library
open Grace.Shared.Utilities
open Grace.Shared.Validation.Library
open Grace.Types.Common
open Grace.Types.Library
open System
open System.IO
open System.Threading

/// Runs the Windows Library tracer using the existing SDK, local database, and shared root exclusion.
/// Backs `grace library sync enable/run/pause/resume/status`, which owns Windows Library participation and sync health in
/// four tables of the existing local database (see LibraryLocalState). Every run records its failure, with the affected
/// path and a next step, or its success, so status can tell the user what happened.
/// Pause invariants: pause is independent from progress. Under the shared root lease, reread pause before capture,
/// synchronization, echo classification or pruning. Only explicit resume clears pause; a racing Watch tick skips pause
/// without hiding other failures. Catalog classification and version-control exclusion still apply while paused.
/// Keep frozen requests, materialized edit bases, filesystem guards and completion transactions in the Library modules.
/// Never acquire the root lease again inside a helper that already holds it. Library work must never create a WDU
/// completion. Watch consumes `LibraryContentAvailable.v1` only as a pull hint.
module internal LibrarySynchronization =

    /// Exposes local participation, completed progress and the latest failure through the ordinary CLI result envelope.
    [<CLIMutable>]
    type LibrarySynchronizationStatus =
        {
            Enabled: bool
            Paused: bool
            State: string
            LibraryCatalogVersion: Guid option
            AppliedCursor: string option
            PendingOperationCount: int
            /// What failed most recently, until a later success shows it no longer applies.
            LastError: string option
            LastErrorAt: NodaTime.Instant option
            /// The repository-relative Library path the failure affected, when known.
            LastErrorPath: string option
            LastErrorOperationId: Guid option
            /// What the user can do about the failure.
            NextStep: string option
            LastSuccessfulSyncAt: NodaTime.Instant option
        }

    /// A Library sync failure that knows the affected path and the next step a user can take.
    type LibrarySyncFailureException(message: string, path: string option, operationId: Guid option, nextStep: string) =
        inherit InvalidOperationException(message)

        /// The repository-relative Library path the failure affected, when known.
        member _.Path = path

        /// The local operation the failure affected, when known.
        member _.OperationId = operationId

        /// What the user can do about the failure.
        member _.NextStep = nextStep

    /// Next step for a failure Grace knows nothing more about; Watch retries it on a backoff.
    let internal retryNextStep = "Grace Watch retries automatically. Run 'grace library sync run' to retry now and see the full error."

    /// Next step when the server refuses this copy's applied cursor, because it's ahead of the server or from elsewhere.
    let internal cursorMismatchNextStep =
        "This copy's Library state doesn't match the server, and Grace can't reset a copy yet, so Library sync is stopped here. Your saved work is kept. Version-control work isn't affected."

    /// Explains an accepted rename that one run didn't finish applying because earlier changes were still arriving.
    let internal renameCatchingUpDiagnostic =
        "Library sync is still applying earlier changes and stopped at its per-run page limit. Nothing is obstructed; rerun the same command to finish applying this rename."

    /// Next step when a Library was removed or moved, which a copy can't follow yet. Added Libraries are followed
    /// automatically.
    let internal catalogChangedNextStep =
        "A Library was removed from this repository or moved, and this copy can't follow that yet, so Library sync is stopped here. Your saved work is kept. Version-control work isn't affected."

    /// Next step when an added Library's folder already holds files on this copy.
    let internal occupiedRootNextStep (root: string) =
        $"Move the files out of '{root}', or delete the folder. Grace Watch then adds the Library on this copy automatically. Until then Library sync waits, and nothing in that folder is changed. Version-control work isn't affected."

    /// Next step when a Library folder that holds synced files is missing on this copy.
    let internal missingRootNextStep (root: string) =
        $"Restore '{root}'. Library sync is stopped here instead of deleting those files on every copy. Your saved work is kept. Version-control work isn't affected."

    /// Applies the validated local repository locator to one SDK request.
    let private scoped (configuration: GraceConfiguration) correlationId (parameters: #LibraryParameters) =
        parameters.OwnerId <- configuration.OwnerId.ToString("D")
        parameters.OwnerName <- configuration.OwnerName
        parameters.OrganizationId <- configuration.OrganizationId.ToString("D")
        parameters.OrganizationName <- configuration.OrganizationName
        parameters.RepositoryId <- configuration.RepositoryId.ToString("D")
        parameters.RepositoryName <- configuration.RepositoryName
        parameters.CorrelationId <- correlationId
        parameters

    /// Keeps SDK error details visible at the command boundary.
    let private value result =
        result
        |> Result.defaultWith (fun error -> invalidOp error.Error)
        |> fun result -> result.ReturnValue

    /// Reads the sole persisted participation record after initialization.
    let private state (configuration: GraceConfiguration) =
        readRepository configuration.GraceStatusFile configuration.RepositoryId
        |> Option.defaultWith (fun () -> invalidOp "Library synchronization is not enabled for this working copy.")

    /// Distinguishes an ordinary paused timer tick from synchronization failures that Watch must report.
    type private LibraryPausedException() =
        inherit InvalidOperationException("Library synchronization is paused. Run 'grace library sync resume' to continue.")

    /// Raised when the server's catalog only added Libraries since this copy selected its catalog. The run switches to
    /// the new catalog and continues; it isn't a failure.
    type private LibraryCatalogAddedException() =
        inherit InvalidOperationException("The repository gained a Library; Grace is adding it on this copy.")

    /// How many times one run switches to a newer catalog before leaving the rest to the next run.
    [<Literal>]
    let private MaximumCatalogSwitchesPerRun = 3

    /// Rejects active commands after their lease-protected participation read observes pause.
    let private requireActive (current: RepositoryState) =
        if current.Paused then
            raise (LibraryPausedException())

    /// Maps an accepted relative path into the configured working root.
    let private fullPath (configuration: GraceConfiguration) relative =
        let normalized = normalizeRepositoryRelativePath relative |> Result.defaultWith invalidOp

        let root =
            Path.GetFullPath(configuration.RootDirectory).TrimEnd(Path.DirectorySeparatorChar)
            + string Path.DirectorySeparatorChar

        let result = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)))

        if not (result.StartsWith(root, StringComparison.OrdinalIgnoreCase)) then
            invalidOp "Library path escaped the working root."

        result

    /// Returns the Library root a parent edge belongs to, following materialized live directories, or None when the
    /// chain doesn't reach a root. A path alone can't say this: a removed Library's item can flatten to the path of a
    /// Library added later.
    let rec private rootOf (items: LibraryItemDto array) (parent: LibraryParentDto) =
        match parent.Kind, parent.LibraryPath, parent.ItemId with
        | "root", Some root, None -> Some root
        | "item", None, Some id ->
            items
            |> Array.tryFind (fun item -> item.ItemId = id && item.Tombstone.IsNone)
            |> Option.bind (fun item -> item.Namespace)
            |> Option.bind (fun ns -> rootOf items ns.Parent)
        | _ -> None

    /// Resolves current item paths through materialized parent/name identity rather than duplicated descendant paths.
    let rec private parentPathWith (findLive: Guid -> LibraryItemDto) (parent: LibraryParentDto) =
        match parent.Kind, parent.LibraryPath, parent.ItemId with
        | "root", Some path, None -> path
        | "item", None, Some id ->
            let item = findLive id

            let ns =
                item.Namespace
                |> Option.defaultWith (fun () -> invalidOp "Materialized Library parent has no namespace.")

            parentPathWith findLive ns.Parent + "/" + ns.Name
        | _ -> invalidOp "Library parent does not identify a configured root or materialized directory."

    /// Finds the first live materialized item with this identity.
    let private findLiveItem (items: LibraryItemDto array) id = items |> Array.find (fun item -> item.ItemId = id && item.Tombstone.IsNone)

    /// Resolves a parent from the materialized snapshot.
    let private parentPath items = parentPathWith (findLiveItem items)

    /// Resolves a live item's current parent/name path.
    let private itemPathWith findLive (item: LibraryItemDto) =
        let ns =
            item.Namespace
            |> Option.defaultWith (fun () -> invalidOp "Library item has no live namespace.")

        parentPathWith findLive ns.Parent + "/" + ns.Name

    /// Resolves an item from the materialized snapshot.
    let private itemPath items = itemPathWith (findLiveItem items)

    /// Resolves a parent's current path, or None when a folder on the way isn't live on this copy.
    let rec private tryParentPath (items: LibraryItemDto array) (parent: LibraryParentDto) =
        match parent.Kind, parent.LibraryPath, parent.ItemId with
        | "root", Some path, None -> Some path
        | "item", None, Some id ->
            items
            |> Array.tryFind (fun item -> item.ItemId = id && item.Tombstone.IsNone)
            |> Option.bind (fun item -> item.Namespace)
            |> Option.bind (fun ns -> tryParentPath items ns.Parent |> Option.map (fun path -> path + "/" + ns.Name))
        | _ -> None

    /// #1144: where an item sits on disk now, through deleted folders too. A deleted folder that still holds a kept save
    /// may move to a provisional name. This walk uses last namespaces for delete checks. For actual
    /// retained locations, follow the pending SourcePath prefixes in retainedAncestors.
    let rec private diskPath (items: LibraryItemDto array) (item: LibraryItemDto) =
        item.Namespace
        |> Option.orElse (item.Tombstone |> Option.map (fun tombstone -> tombstone.LastNamespace))
        |> Option.bind (fun ns ->
            match ns.Parent.Kind, ns.Parent.LibraryPath, ns.Parent.ItemId with
            | "root", Some root, None -> Some(root + "/" + ns.Name)
            | "item", None, Some id ->
                items
                |> Array.tryFind (fun parent -> parent.ItemId = id)
                |> Option.bind (diskPath items)
                |> Option.map (fun path -> path + "/" + ns.Name)
            | _ -> None)

    /// #1143: where a deleted item's kept save sits now. A delete leaves a captured save's file in place, and a later
    /// rename of its folder moves it, so it's the item's last name under its parent's current path.
    let private keptPath items (item: LibraryItemDto) =
        item.Tombstone
        |> Option.bind (fun tombstone ->
            tryParentPath items tombstone.LastNamespace.Parent
            |> Option.map (fun path -> path + "/" + tombstone.LastNamespace.Name))

    /// Captures the exact materialized item and parent chain used to choose an effect.
    let private ancestry (items: LibraryItemDto array) (item: LibraryItemDto) =
        /// Retains every materialized parent whose namespace determines the target path.
        let rec parents (parent: LibraryParentDto) =
            match parent.ItemId with
            | None -> []
            | Some id ->
                let previous = items |> Array.find (fun value -> value.ItemId = id)

                previous :: parents previous.Namespace.Value.Parent

        let prior =
            items
            |> Array.tryFind (fun value -> value.ItemId = item.ItemId)
            |> Option.toList

        let ns =
            item.Namespace
            |> Option.orElseWith (fun () -> item.Tombstone |> Option.map (fun value -> value.LastNamespace))

        List.append prior (ns |> Option.map (fun value -> parents value.Parent) |> Option.defaultValue [])
        |> List.toArray

    /// Builds a complete-byte comparison key from an accepted content descriptor.
    let private contentFingerprint (content: LibraryContentVersionDto) = $"{content.Blake3Hash}:{content.Sha256Hash}:{content.Size}"

    /// Reads truthful local status without treating received metadata as completed work.
    let status (configuration: GraceConfiguration) =
        task {
            do! initialize configuration.GraceStatusFile
            let health = readHealth configuration.GraceStatusFile configuration.RepositoryId
            let failure = health.LastFailure

            let withHealth (value: LibrarySynchronizationStatus) =
                { value with
                    LastError = failure |> Option.map (fun value -> value.Message)
                    LastErrorAt =
                        failure
                        |> Option.map (fun value -> NodaTime.Instant.FromUnixTimeTicks value.AtUnixTicks)
                    LastErrorPath = failure |> Option.bind (fun value -> value.Path)
                    LastErrorOperationId = failure |> Option.bind (fun value -> value.OperationId)
                    NextStep = failure |> Option.map (fun value -> value.NextStep)
                    LastSuccessfulSyncAt = health.LastSuccessAtUnixTicks |> Option.map NodaTime.Instant.FromUnixTimeTicks
                }

            let empty =
                {
                    Enabled = false
                    Paused = false
                    State = "disabled"
                    LibraryCatalogVersion = None
                    AppliedCursor = None
                    PendingOperationCount = 0
                    LastError = None
                    LastErrorAt = None
                    LastErrorPath = None
                    LastErrorOperationId = None
                    NextStep = None
                    LastSuccessfulSyncAt = None
                }

            match readRepository configuration.GraceStatusFile configuration.RepositoryId with
            | None -> return withHealth empty
            | Some current ->
                let count =
                    readOperations configuration.GraceStatusFile configuration.RepositoryId
                    |> Array.filter (fun op -> not op.Terminal)
                    |> Array.length

                return
                    withHealth
                        { empty with
                            Enabled = true
                            Paused = current.Paused
                            State = current.State
                            LibraryCatalogVersion = Some current.Catalog.Version
                            AppliedCursor = if current.AppliedCursor = "" then None else Some current.AppliedCursor
                            PendingOperationCount = count
                        }
        }

    /// Converts any Library failure into the record status shows, keeping a typed failure's path and next step.
    let internal describeFailure source (fallbackPath: string option) (fallbackOperationId: Guid option) (ex: exn) =
        match ex with
        | :? LibrarySyncFailureException as failure ->
            {
                Source = source
                Message = ex.Message
                Path = failure.Path |> Option.orElse fallbackPath
                OperationId = failure.OperationId |> Option.orElse fallbackOperationId
                NextStep = failure.NextStep
                AtUnixTicks = getCurrentInstant().ToUnixTimeTicks()
            }
        | _ ->
            {
                Source = source
                Message = ex.Message
                Path = fallbackPath
                OperationId = fallbackOperationId
                NextStep = retryNextStep
                AtUnixTicks = getCurrentInstant().ToUnixTimeTicks()
            }

    /// Binds baseline acquisition to existing SDK routes and retained immutable content reads.
    let private baselineRemote configuration correlationId : LibraryBaseline.Remote =
        {
            Catalog =
                fun () ->
                    task {
                        let! result = Libraries.GetCatalog(scoped configuration correlationId (GetLibraryCatalogParameters()))
                        return value result
                    }
            Start =
                fun () ->
                    task {
                        let! result = Libraries.StartBootstrap(scoped configuration correlationId (StartLibraryBootstrapParameters()))
                        return value result
                    }
            Continue =
                fun id token ->
                    task {
                        let parameters = scoped configuration correlationId (ContinueLibraryBootstrapParameters())
                        parameters.BootstrapId <- id
                        parameters.PageToken <- token
                        let! result = Libraries.ContinueBootstrap parameters

                        match result with
                        | Error error when
                            (match error.Properties.TryGetValue "StatusCode" with
                             | true, status -> string status = "Gone"
                             | _ -> false)
                            ->
                            return None
                        | _ -> return Some(value result)
                    }
            Read =
                fun item ->
                    task {
                        let parameters = scoped configuration correlationId (PrepareLibraryContentReadParameters())
                        parameters.ItemId <- item.ItemId
                        parameters.ContentVersionId <- item.Content.Value.ContentVersionId
                        parameters.ContentRevision <- item.ContentRevision.Value
                        let! result = Libraries.PrepareContentRead parameters
                        let grant = value result
                        let prefix = "/libraries/content/"

                        if not (grant.DownloadPath.StartsWith(prefix, StringComparison.Ordinal)) then
                            invalidOp "Library read descriptor has an unexpected route."

                        let! result = Libraries.DownloadContent(Uri.UnescapeDataString(grant.DownloadPath.Substring(prefix.Length)), correlationId)
                        return value result
                    }
        }

    /// Selects a baseline only when every Library folder is absent or empty, preserving existing participation on retry.
    let private enableParticipation (configuration: GraceConfiguration) correlationId cancellationToken =
        task {
            if not (OperatingSystem.IsWindows()) then
                invalidOp "Library synchronization requires Windows 11."

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                |> Result.defaultWith invalidOp

            use! held = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken
            do! initialize configuration.GraceStatusFile

            readRepository configuration.GraceStatusFile configuration.RepositoryId
            |> Option.iter requireActive

            if (readRepository configuration.GraceStatusFile configuration.RepositoryId).IsNone then
                do! LibraryBaseline.startWith ignore (baselineRemote configuration correlationId) configuration

            return! status configuration
        }

    /// Reads the authoritative catalog for a Watch lifetime or a synchronization decision.
    let catalog configuration correlationId =
        task {
            let! result = Libraries.GetCatalog(scoped configuration correlationId (GetLibraryCatalogParameters()))
            return value result
        }

    /// Classifies Watch observations under the root lease. A locked path stays queued with its echo untouched.
    let classifyWatchObservations retry (configuration: GraceConfiguration) (paths: string array) cancellationToken =
        task {
            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                |> Result.defaultWith invalidOp

            use! held = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken

            match readRepository configuration.GraceStatusFile configuration.RepositoryId with
            | None -> ()
            | Some current when current.Paused -> ()
            | Some current ->
                for path in paths do
                    let relative = Path.GetRelativePath(configuration.RootDirectory, path).Replace('\\', '/')

                    if
                        current.Catalog.Libraries
                        |> Array.exists (fun root -> relative.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                    then
                        try
                            let observed = LibraryFilesystem.watchFingerprint path

                            consumeEcho configuration.GraceStatusFile configuration.RepositoryId relative observed
                            |> ignore
                        with LibraryFilesystem.CaptureSourceLocked ->
                            retry path

                pruneClassified configuration.GraceStatusFile configuration.RepositoryId 128
        }

    /// Rereads the server catalog through getCatalog while the shared root lease protects local decision state.
    let private checkCatalogWith (getCatalog: unit -> System.Threading.Tasks.Task<LibraryCatalogDto>) configuration (expected: RepositoryState) =
        task {
            let! catalog = getCatalog ()

            if catalog <> expected.Catalog then
                if catalogOnlyAdds expected.Catalog catalog then
                    raise (LibraryCatalogAddedException())

                raise (
                    LibrarySyncFailureException(
                        "A Library was removed from this repository or moved; synchronization has stopped before local effects.",
                        None,
                        None,
                        catalogChangedNextStep
                    )
                )

            if state configuration <> expected then
                invalidOp "Library catalog or applied predecessor changed; synchronization has stopped before local effects."
        }

    /// Rereads the server catalog while the shared root lease protects local decision state.
    let private checkCatalog configuration correlationId (expected: RepositoryState) =
        checkCatalogWith (fun () -> catalog configuration correlationId) configuration expected

    /// Requires every existing directory from the working root down to a Library folder to be an ordinary directory,
    /// so creating or using that folder can't follow a junction or land beside a file.
    let internal requireOrdinaryAncestryWith
        fileExists
        directoryExists
        (getAttributes: string -> FileAttributes)
        (configuration: GraceConfiguration)
        (library: string)
        =
        let workingRoot = Path.GetFullPath(configuration.RootDirectory).TrimEnd(Path.DirectorySeparatorChar)

        let mutable current = Path.GetDirectoryName(fullPath configuration library)

        while not (isNull current) && current.Length > workingRoot.Length do
            if fileExists current then
                invalidOp $"A file is in the way of the Library folder '{library}'."

            if
                directoryExists current
                && (getAttributes current).HasFlag(FileAttributes.ReparsePoint)
            then
                invalidOp $"Library synchronization does not follow reparse points above '{library}'."

            current <- Path.GetDirectoryName(current)

    /// Checks the current filesystem before adopting or using a Library.
    let private requireOrdinaryAncestry configuration library =
        requireOrdinaryAncestryWith File.Exists Directory.Exists File.GetAttributes configuration library

    /// Requires an added Library's folder to be absent or an empty ordinary directory. Anything else stops sync with a
    /// next step and leaves the folder alone, so files that were there before it became a Library never sync.
    let private requireAddableRoot (configuration: GraceConfiguration) (library: string) =
        requireOrdinaryAncestry configuration library
        let path = fullPath configuration library

        let occupied =
            File.Exists(path)
            || (Directory.Exists(path)
                && (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
                    || not (Directory.EnumerateFileSystemEntries(path) |> Seq.isEmpty)))

        if occupied then
            raise (
                LibrarySyncFailureException(
                    $"The repository added the Library '{library}', but that folder already has files on this copy.",
                    Some library,
                    None,
                    occupiedRootNextStep library
                )
            )

    /// Creates each selected Library folder that's missing. A missing folder that still holds synced or prepared work
    /// stops sync instead, because recreating it empty would delete those files on every copy.
    let private createMissingRoots (configuration: GraceConfiguration) (current: RepositoryState) =
        let items = readItems configuration.GraceStatusFile configuration.RepositoryId
        let operations = readOperations configuration.GraceStatusFile configuration.RepositoryId

        current.Catalog.Libraries
        |> Array.iter (fun library ->
            let path = fullPath configuration library

            if not (Directory.Exists(path)) then
                /// Reports whether a repository-relative path is this Library's folder or inside it.
                let owns (relative: string) =
                    pathsEqual relative library
                    || relative.StartsWith(library + "/", StringComparison.OrdinalIgnoreCase)

                let holdsWork =
                    items
                    |> Array.exists (fun item -> item.Tombstone.IsNone && owns (itemPath items item))
                    || operations
                       |> Array.exists (fun operation ->
                           operation.Prepared
                           && not operation.Terminal
                           && (owns operation.SourcePath || owns operation.TargetPath))

                if holdsWork then
                    raise (
                        LibrarySyncFailureException(
                            $"The Library folder '{library}' is missing on this copy.",
                            Some library,
                            None,
                            missingRootNextStep library
                        )
                    )

                requireAddableRoot configuration library
                Directory.CreateDirectory(path) |> ignore)

    /// Switches this copy to the server's catalog when it only added Libraries, then creates every selected Library
    /// folder that's missing. Runs under the root lease, before capture and pulls, and after the baseline is applied.
    /// The switch commits before any folder is created, so a crash in between leaves a selected Library whose folder the
    /// next run creates. getCatalog reads the server's catalog; afterSwitch lets tests stop the run at that point.
    let internal adoptCatalogWith afterSwitch (getCatalog: unit -> System.Threading.Tasks.Task<LibraryCatalogDto>) (configuration: GraceConfiguration) =
        task {
            let current = state configuration

            if current.Baseline |> Option.forall (fun baseline -> baseline.Applied) then
                let! latest = getCatalog ()

                if latest <> current.Catalog then
                    if not (catalogOnlyAdds current.Catalog latest) then
                        raise (
                            LibrarySyncFailureException(
                                "A Library was removed from this repository or moved; synchronization has stopped before local effects.",
                                None,
                                None,
                                catalogChangedNextStep
                            )
                        )

                    normalizeLibraries latest.Libraries |> Result.defaultWith invalidOp |> ignore

                    let added =
                        latest.Libraries
                        |> Array.filter (fun library -> not (current.Catalog.Libraries |> Array.exists (pathsEqual library)))

                    let requireAddable () = added |> Array.iter (requireAddableRoot configuration)

                    selectCatalogWith requireAddable configuration.GraceStatusFile current latest
                    afterSwitch ()

                createMissingRoots configuration (state configuration)
        }

    /// Separates completed filenames, retained rejection and uncertain or obstructed progress.
    [<RequireQualifiedAccess>]
    type RenameOutcome =
        | Completed
        | Rejected of RejectionCode
        | Ambiguous of string option
        | AcceptedButObstructed of string option

    /// Reports the selected rename using a typed internal outcome until the CLI output boundary.
    type RenameResult = { OperationId: Guid; SourcePath: string; TargetPath: string; Outcome: RenameOutcome }

    /// Checks every materialized parent before reading the file selected for rename.
    let internal requireRenameParentsWith directoryExists (getAttributes: string -> FileAttributes) (configuration: GraceConfiguration) (sourceFull: string) =
        let mutable parent = Path.GetDirectoryName(sourceFull)

        let root = Path.GetFullPath(configuration.RootDirectory).TrimEnd(Path.DirectorySeparatorChar)

        while not (isNull parent) && parent.Length >= root.Length do
            if
                not (directoryExists parent)
                || (getAttributes parent).HasFlag(FileAttributes.ReparsePoint)
            then
                invalidOp "Library rename requires ordinary materialized directories."

            parent <- Path.GetDirectoryName(parent)

    /// Selects one clean materialized file under root exclusion, or resumes its unchanged durable namespace intent. A
    /// retired rejection is a record, not an intent: rerunning the command selects again with the same checks as a first
    /// run, under a new operation.
    let internal selectRenameWith afterIntent (configuration: GraceConfiguration) sourcePath newName =
        let source = normalizeRepositoryRelativePath sourcePath |> Result.defaultWith invalidOp

        let name = normalizeName newName |> Result.defaultWith invalidOp

        let current = state configuration
        requireActive current
        let operations = readOperations configuration.GraceStatusFile configuration.RepositoryId

        let matching =
            operations
            |> Array.tryFindBack (fun operation ->
                operation.Rename
                && pathsEqual operation.SourcePath source
                && operation.Placement.Name = name)

        match matching with
        // A rejection not yet retired, and an unknown outcome, resume the same operation so a rename never doubles.
        | Some operation when not operation.Terminal -> operation
        // A completed rename reports completion again. A retired rejection falls through to a fresh selection.
        | Some operation when operation.Accepted.IsSome && not (File.Exists(fullPath configuration source)) -> operation
        | _ ->
            if
                current.Baseline.IsSome
                || current.State <> "current"
                || operations |> Array.exists (fun operation -> not operation.Terminal)
            then
                invalidOp "Library rename requires completed onboarding and no incompatible pending work. Resume the existing operation first."

            let items = readItems configuration.GraceStatusFile configuration.RepositoryId

            let item =
                items
                |> Array.tryFind (fun item -> item.Tombstone.IsNone && pathsEqual (itemPath items item) source)
                |> Option.defaultWith (fun () -> invalidOp "Library rename requires a materialized file.")

            if item.ItemKind <> ItemKind.File || item.Content.IsNone then
                invalidOp "Library rename accepts files only."

            let ns = item.Namespace.Value

            if pathsEqual ns.Name name then
                invalidOp "Library rename requires a different normalized name; case-only renames are excluded."

            let target = parentPath items ns.Parent + "/" + name
            let sourceFull = fullPath configuration source
            let targetFull = fullPath configuration target
            requireRenameParentsWith Directory.Exists File.GetAttributes configuration sourceFull

            let actual = LibraryFilesystem.stableIdentity sourceFull

            if
                actual.Size <= 0L
                || Some $"{actual.Blake3Hash}:{actual.Sha256Hash}:{actual.Size}"
                   <> (item.Content |> Option.map contentFingerprint)
            then
                invalidOp "Library rename requires a clean synchronized nonempty file."

            if
                File.Exists(targetFull)
                || Directory.Exists(targetFull)
                || items
                   |> Array.exists (fun candidate -> candidate.Tombstone.IsNone && pathsEqual (itemPath items candidate) target)
            then
                invalidOp "Library rename destination must be absent in the same parent."

            let operation =
                {
                    OperationId = Guid.NewGuid()
                    Work = OperationWork.ExplicitRename({ SourcePath = source; TargetPath = target; MaterializedItem = item }, RenameProgress.Selected)
                    CreatedAtTicks = DateTime.UtcNow.Ticks
                }

            insertOperation configuration.GraceStatusFile configuration.RepositoryId operation
            afterIntent ()
            operation

    /// Reports whether a terminal rejected rename left this copy blocked: the copy is blocked, and the failure its last
    /// failed sync run recorded names a rename operation that retired with a rejection. Only a failed sync run sets the
    /// copy blocked, so a later failure of another source, such as Watch's catalog read, doesn't change the answer. Only
    /// then does a rename attempt run the normal sync before its first-run checks. It reads the failure record and
    /// operations only for a blocked copy, so a healthy attempt reads nothing more.
    let internal rejectedRenameLeftBlocked (current: RepositoryState) (syncFailure: unit -> SyncFailure option) (operations: unit -> PendingOperation array) =
        current.State = "blocked"
        && match syncFailure () with
           | Some { Source = SyncFailureSource.Sync; OperationId = Some operationId } ->
               operations ()
               |> Array.exists (fun operation ->
                   operation.OperationId = operationId
                   && operation.Rename
                   && operation.Terminal
                   && (LibraryOperation.rejection operation).IsSome)
           | _ -> false

    /// Distinguishes server rejection, unresolved receipt, accepted obstruction, and completed local filenames.
    let internal renameResult (operation: PendingOperation) reason =
        let outcome =
            if operation.Terminal && operation.Accepted.IsSome then
                RenameOutcome.Completed
            elif (LibraryOperation.rejection operation).IsSome then
                RenameOutcome.Rejected((LibraryOperation.rejection operation).Value.ReasonCode)
            elif operation.Accepted.IsSome then
                RenameOutcome.AcceptedButObstructed reason
            else
                RenameOutcome.Ambiguous reason

        { OperationId = operation.OperationId; SourcePath = operation.SourcePath; TargetPath = operation.TargetPath; Outcome = outcome }

    /// Quotes a name for a message with its combining characters, and any character composing would change, written as
    /// code points ('cafe' + U+0301, U+212B + '.txt'), so two spellings that look the same read differently.
    let internal spellOut (name: string) =
        let spelled = stringBuilderPool.Get()

        try
            let mutable inQuote = false

            // Walk by code point, so a mark outside the Basic Multilingual Plane is spelled out too.
            for rune in name.EnumerateRunes() do
                let combining =
                    match Text.Rune.GetUnicodeCategory rune with
                    | Globalization.UnicodeCategory.NonSpacingMark
                    | Globalization.UnicodeCategory.SpacingCombiningMark
                    | Globalization.UnicodeCategory.EnclosingMark -> true
                    // Decomposed Hangul is a run of conjoining jamo, from the Hangul Jamo block and its two extensions.
                    | _ ->
                        (rune.Value >= 0x1100 && rune.Value <= 0x11FF)
                        || (rune.Value >= 0xA960 && rune.Value <= 0xA97F)
                        || (rune.Value >= 0xD7B0 && rune.Value <= 0xD7FF)
                        // A character that composes into another on its own, such as U+212B ANGSTROM SIGN into U+00C5.
                        || not (rune.ToString().IsNormalized(Text.NormalizationForm.FormC))

                if combining then
                    if inQuote then
                        spelled.Append("'") |> ignore

                    if spelled.Length > 0 then
                        spelled.Append(" + ") |> ignore

                    spelled.Append($"U+{rune.Value:X4}") |> ignore
                    inQuote <- false
                else
                    if not inQuote then
                        if spelled.Length > 0 then
                            spelled.Append(" + ") |> ignore

                        spelled.Append("'") |> ignore
                        inQuote <- true

                    spelled.Append(rune.ToString()) |> ignore

            if inQuote then
                spelled.Append("'") |> ignore

            spelled.ToString()
        finally
            stringBuilderPool.Return(spelled)

    /// Returns a name's composed (NFC) spelling when it differs from the name, or None when the name is already composed
    /// or holds text that has no composed form.
    let private composedSpelling (name: string) =
        try
            if name.IsNormalized(Text.NormalizationForm.FormC) then
                None
            else
                Some(name.Normalize(Text.NormalizationForm.FormC))
        with :? ArgumentException ->
            None

    /// Next step when a folder holds two spellings of one name, so Grace can't tell which one the person means.
    let internal twoSpellingsNextStep = "Rename or remove one of them. Library sync waits until then and changes neither. Version-control work isn't affected."

    /// Next step when a local entry holds another spelling of a name an incoming change would add.
    let internal incomingSpellingNextStep =
        "Rename or remove the local entry. Library sync waits until then and leaves it as it is. Version-control work isn't affected."

    /// Next step when Grace can't give an entry its composed spelling, usually because another program has it open.
    let internal composeBlockedNextStep =
        "Close any program that has it open. Grace Watch retries automatically; run 'grace library sync run' to retry now. Version-control work isn't affected."

    /// #1133: Renames every entry under the participating Library roots whose name isn't composed (NFC) to its composed
    /// spelling, which looks the same and is what the server stores and every other copy shows. Windows treats
    /// 'cafe' + U+0301 and 'café' as different names, so without this a decomposed entry never matches its item and the
    /// files inside it never sync. Grace records only composed paths, so a rename never leaves a pending operation's path
    /// stale, and a crash after any rename leaves names the next capture reads like any other.
    /// The pass checks every folder before it renames anything, and stops with every path as it was when a folder holds
    /// two spellings of one name. It then renames the deepest entries first, so each rename's parent path still holds.
    /// It stops, renaming nothing more, when an entry can't be renamed. It never walks through a reparse point, and it
    /// leaves reparse points inside a Library for capture to refuse. `afterRename` runs after each rename, for tests.
    let internal composeNamesWith afterRename (configuration: GraceConfiguration) =
        let current = state configuration

        let relative (path: string) = Path.GetRelativePath(configuration.RootDirectory, path).Replace('\\', '/')

        /// Stops because a folder holds two spellings of one name; `entry` is the one that isn't composed.
        let twoSpellings (entry: string) (otherName: string) =
            LibrarySyncFailureException(
                $"'{relative (Path.GetDirectoryName(entry))}' holds two spellings of one name: {spellOut otherName} and {spellOut (Path.GetFileName(entry))}. Windows keeps them apart, but Grace treats them as one name, so it can't tell which one you mean.",
                Some(relative entry),
                None,
                twoSpellingsNextStep
            )

        /// Requires every existing folder from `folder` up through the working-copy root, that root included, to be an
        /// ordinary directory, so a rename can't follow a junction out of the working copy. Publication checks the same
        /// folders.
        let requireOrdinaryUpTo (libraryRoot: string) (folder: string) =
            requireOrdinaryAncestry configuration libraryRoot

            let workingRoot = Path.GetFullPath(configuration.RootDirectory).TrimEnd(Path.DirectorySeparatorChar)

            let mutable current = folder

            while not (isNull current) && current.Length >= workingRoot.Length do
                if
                    Directory.Exists(current)
                    && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)
                then
                    invalidOp "Library synchronization does not follow reparse points."

                current <- Path.GetDirectoryName(current)

        if not (current.Paused || current.Baseline.IsSome) then
            // Each planned rename, across every Library: the entry's path now, its composed name, whether it's a folder,
            // its depth below its root, and its Library. Every Library is checked before any rename, so a stop in one
            // leaves the others as they were too.
            let renames = Collections.Generic.List<struct (string * string * bool * int * string)>()

            for libraryRoot in current.Catalog.Libraries do
                let root = fullPath configuration libraryRoot
                // A rename must never land outside the working copy, so the root and the folders above it must be ordinary.
                requireOrdinaryUpTo libraryRoot root

                if Directory.Exists(root) then
                    let directories = Collections.Generic.Stack<struct (string * int)>()
                    directories.Push(struct (root, 0))

                    while directories.Count > 0 do
                        let struct (directory, depth) = directories.Pop()

                        // The listing carries each entry's attributes, so the walk reads no file on its own. A folder
                        // removed since its parent was listed has nothing left to compose.
                        let entries =
                            try
                                DirectoryInfo(directory).GetFileSystemInfos()
                            with :? DirectoryNotFoundException ->
                                [||]

                        // Each composed name in this folder and the entry that has it, matched the way Grace matches names.
                        // Reparse points take their names here too, though the pass never walks into or renames them.
                        let seen = Collections.Generic.Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase)

                        for info in entries do
                            let composed = composedSpelling info.Name
                            let key = composed |> Option.defaultValue info.Name

                            match seen.TryGetValue key with
                            | true, other when composed.IsSome -> raise (twoSpellings info.FullName other.Name)
                            | true, other when (composedSpelling other.Name).IsSome -> raise (twoSpellings other.FullName info.Name)
                            | true, _ -> ()
                            | false, _ -> seen[key] <- info

                            if not (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) then
                                let isDirectory = info.Attributes.HasFlag(FileAttributes.Directory)

                                composed
                                |> Option.iter (fun composed -> renames.Add(struct (info.FullName, composed, isDirectory, depth, libraryRoot)))

                                if isDirectory then
                                    directories.Push(struct (info.FullName, depth + 1))

            let ordered =
                renames
                |> Seq.sortByDescending (fun struct (_, _, _, depth, _) -> depth)
                |> Seq.toArray

            for struct (entry, composed, directory, _, libraryRoot) in ordered do
                // Earlier renames take time, so check the folders this one goes through again, right before it.
                requireOrdinaryUpTo libraryRoot (Path.GetDirectoryName(entry))
                let target = Path.Combine(Path.GetDirectoryName(entry), composed)

                let blocked (ex: exn) =
                    LibrarySyncFailureException(
                        $"Grace couldn't rename {spellOut (Path.GetFileName(entry))} in '{relative (Path.GetDirectoryName(entry))}' to its composed spelling {spellOut composed}: {ex.Message}",
                        Some(relative entry),
                        None,
                        composeBlockedNextStep
                    )

                // Zero-byte files stay untouched (#1039), so an empty file keeps its name until it holds content. Its size
                // is read now, not from the listing, because earlier renames take time and the file may have changed.
                let empty = not directory && (let file = FileInfo(entry) in file.Exists && file.Length = 0L)

                let moved =
                    try
                        if empty then
                            false
                        else
                            if directory then Directory.Move(entry, target) else File.Move(entry, target)
                            true
                    with
                    // Removed since the listing, so there's nothing left to rename.
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> false
                    // The composed name appeared since the listing.
                    | :? IOException when File.Exists(target) || Directory.Exists(target) -> raise (twoSpellings entry composed)
                    | :? IOException as ex -> raise (blocked ex)
                    | :? UnauthorizedAccessException as ex -> raise (blocked ex)

                if moved then
                    afterRename target

    /// Finds a different Unicode composition of the same name (#1133). Apply checks case-only renames separately.
    let private anotherSpelling (path: string) =
        let name = Path.GetFileName(path)
        let key = composedSpelling name |> Option.defaultValue name

        try
            DirectoryInfo(Path.GetDirectoryName(path)).EnumerateFileSystemInfos()
            |> Seq.tryFind (fun entry ->
                not (String.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
                && String.Equals(composedSpelling entry.Name |> Option.defaultValue entry.Name, key, StringComparison.OrdinalIgnoreCase))
        with :? DirectoryNotFoundException ->
            None

    /// A late decomposed name (#1133) or a locked file leaves work for the next scan, so this copy isn't current yet.
    type internal CaptureOutcome =
        {
            Captured: bool
            DeferredName: bool
            LockedPaths: string list
        }

        /// Both reasons keep the copy catching up, but only a lock can wait for a later retry.
        member this.LeftForNextCapture = this.DeferredName || not this.LockedPaths.IsEmpty

    /// A pull can still have more pages even before it spends its budget, for example after an empty HasMore page.
    let internal watchRetryPaths caughtUp pendingCount (capture: CaptureOutcome) =
        if caughtUp && pendingCount = 0 && not capture.DeferredName then
            capture.LockedPaths
        else
            []

    /// A new item has no materialized base. Its placement identifies the parent even after a rename.
    let private creationParent (operation: PendingOperation) =
        match operation.Work with
        | OperationWork.DirectoryCreate(intent, _) -> Some intent.Placement.Parent
        | OperationWork.SavedFile({ Base = SavedBase.NewFile placement | SavedBase.PendingCreate(_, placement) }, _) -> Some placement.Parent
        | _ -> None

    /// A saved edit follows its item, while a create follows its placement.
    let private retainedParent (pending: PendingOperation) =
        if pending.Direction <> "local" || pending.Terminal || pending.Rename then
            None
        else
            creationParent pending
            |> Option.orElseWith (fun () ->
                pending.MaterializedBase
                |> Option.bind (fun item -> item.Namespace |> Option.map (fun ns -> ns.Parent)))

    /// Pair each still-deleted ancestor with its actual prefix, including a provisional name.
    let private retainedAncestors find (pending: PendingOperation) =
        let rec walk (parent: LibraryParentDto) (path: string) =
            match parent.ItemId |> Option.bind find with
            | Some(item: LibraryItemDto) when item.Tombstone.IsSome && path.Contains('/') ->
                let last = item.Tombstone.Value.LastNamespace
                let prefix = path.Substring(0, path.LastIndexOf('/'))
                (item.ItemId, last, prefix) :: walk last.Parent prefix
            | _ -> []

        retainedParent pending
        |> Option.map (fun parent -> walk parent pending.SourcePath)
        |> Option.defaultValue []

    /// Keep the entire suffix for each operation, even when children span several levels.
    let private retainedPathRows (operations: PendingOperation array) (source: string) (destination: string) =
        operations
        |> Array.choose (fun op ->
            if
                retainedParent op |> Option.isSome
                && (pathsEqual op.SourcePath source
                    || op.SourcePath.StartsWith(source + "/", StringComparison.OrdinalIgnoreCase))
            then
                let path = destination + op.SourcePath.Substring(source.Length)

                if path = op.SourcePath then
                    None
                else
                    Some(op, LibraryConflictCopyMove.withSourcePath path op)
            else
                None)

    /// With the root lease held, captures observable saved files before incoming metadata can replace their base; paused copies are skipped.
    /// Zero-byte input is excluded before creating pending operations or preparing uploads. Empty files remain present
    /// and protected; already-captured positive sources and exact submitted requests are retained. A save of a deleted
    /// file stays on disk and is captured as an edit that brings the item back (#1143), and is never captured again as an
    /// edit of another file arriving at its path (#1164). `compose` gives decomposed names
    /// their composed spelling first (#1133); tests pass one that changes the folder after it runs.
    let internal captureSavedAfter compose afterInsert (configuration: GraceConfiguration) =
        compose configuration
        let current = state configuration
        let items = readItems configuration.GraceStatusFile configuration.RepositoryId
        let mutable operations = readOperations configuration.GraceStatusFile configuration.RepositoryId
        let mutable captured = false
        let mutable deferredName = false
        let mutable lockedPaths = []

        // A directory move can reach the filesystem before its SQLite completion. Resolve observations
        // through that exact prepared placement while continuing to capture the original materialized item as the edit base.
        let pathItems =
            items
            |> Array.map (fun item ->
                operations
                |> Array.tryPick (fun operation ->
                    if
                        operation.Prepared
                        && not operation.Terminal
                        && operation.ExpectedCursor = current.AppliedCursor
                    then
                        operation.Accepted
                        |> Option.bind (fun change ->
                            if
                                change.Item.ItemId = item.ItemId
                                && item.ItemKind = ItemKind.Directory
                                // A prepared restore has no live source. Keep its tombstone so capture
                                // still recognizes pending descendants until the restore completes.
                                && item.Namespace.IsSome
                                && change.Item.Tombstone.IsNone
                                && ancestry items change.Item = operation.ExpectedAncestry
                                && not (Directory.Exists(fullPath configuration (itemPath items item)))
                                && Directory.Exists(fullPath configuration operation.TargetPath)
                            then
                                Some { item with Namespace = change.Item.Namespace }
                            else
                                None)
                    else
                        None)
                |> Option.defaultValue item)

        let liveById = Collections.Generic.Dictionary<Guid, LibraryItemDto>()

        for item in pathItems do
            if item.Tombstone.IsNone then
                liveById.TryAdd(item.ItemId, item) |> ignore

        /// Extend each index only as far as the original search would go. A later item may have a
        /// missing parent. Use observed placements for paths but return the original edit bases.
        let indexPaths includeItem =
            let byPath = Collections.Generic.Dictionary<string, LibraryItemDto>(StringComparer.OrdinalIgnoreCase)
            let mutable next = 0

            /// Keep the first matching item even when several names compare equal on Windows.
            let rec lookup path =
                match byPath.TryGetValue(path) with
                | true, item -> Some item
                | _ when next = items.Length -> None
                | _ ->
                    let item = items[next]

                    if item.Tombstone.IsNone && includeItem item then
                        let observed = itemPathWith (fun id -> liveById[id]) liveById[item.ItemId]
                        byPath.TryAdd(observed, item) |> ignore

                    next <- next + 1
                    lookup path

            lookup

        let directoryAt = indexPaths (fun item -> item.ItemKind = ItemKind.Directory)
        let itemAt = indexPaths (fun _ -> true)

        // Don't capture a deleted ancestor kept for a pending edit or creation as a new folder.
        let keptFolders = Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)

        // #1164: each deleted item's latest pending save, by where its kept file sits now (#1143). Built once per scan,
        // with items looked up by ID, so each scanned file costs one lookup in a map that's usually empty.
        let keptSaves =
            let latest = Collections.Generic.Dictionary<Guid, PendingOperation>()
            let parents = ResizeArray<LibraryParentDto>()

            for operation in operations do
                if operation.Direction = "local" && not operation.Terminal then
                    match creationParent operation with
                    | Some parent -> parents.Add(parent)
                    | None when operation.SourceObject.IsSome ->
                        operation.MaterializedBase
                        |> Option.iter (fun materialized -> latest[materialized.ItemId] <- operation)
                    | None -> ()

            let byPath = Collections.Generic.Dictionary<string, ResizeArray<PendingOperation>>(StringComparer.OrdinalIgnoreCase)

            if latest.Count > 0 || parents.Count > 0 then
                let byId = Collections.Generic.Dictionary<Guid, LibraryItemDto>()

                for item in pathItems do
                    byId[item.ItemId] <- item

                /// Resolves a parent's current path through live folders, or None when one on the way isn't live.
                let rec livePath (parent: LibraryParentDto) =
                    match parent.Kind, parent.LibraryPath, parent.ItemId with
                    | "root", Some path, None -> Some path
                    | "item", None, Some id ->
                        match byId.TryGetValue(id) with
                        | true, folder when folder.Tombstone.IsNone ->
                            folder.Namespace
                            |> Option.bind (fun ns -> livePath ns.Parent |> Option.map (fun path -> path + "/" + ns.Name))
                        | _ -> None
                    | _ -> None

                /// Only the topmost deleted ancestor has a live parent where capture could queue it again.
                let rec keepFolders (parent: LibraryParentDto) =
                    let folder =
                        parent.ItemId
                        |> Option.bind (fun id ->
                            match byId.TryGetValue(id) with
                            | true, folder -> Some folder
                            | _ -> None)

                    match folder with
                    | Some folder when folder.Tombstone.IsSome ->
                        let last = folder.Tombstone.Value.LastNamespace

                        livePath last.Parent
                        |> Option.iter (fun path -> keptFolders.Add(path + "/" + last.Name) |> ignore)

                        keepFolders last.Parent
                    | _ -> ()

                // After a move, the old namespace alone no longer identifies the retained tree.
                let find id =
                    match byId.TryGetValue(id) with
                    | true, item -> Some item
                    | _ -> None

                for pending in operations do
                    for _, _, path in retainedAncestors find pending do
                        keptFolders.Add(path) |> ignore

                for parent in parents do
                    keepFolders parent

                for KeyValue(itemId, save) in latest do
                    match byId.TryGetValue(itemId) with
                    | true, item when item.Tombstone.IsSome ->
                        let last = item.Tombstone.Value.LastNamespace
                        keepFolders last.Parent

                        // #1148: a moved chain's latest save sits at its rewritten SourcePath, not at the item's last name.
                        livePath last.Parent
                        |> Option.map (fun parent -> parent + "/" + last.Name)
                        |> LibraryConflictCopyMove.keptSaveKey operations save
                        |> Option.iter (fun kept ->
                            match byPath.TryGetValue(kept) with
                            | true, saves -> saves.Add(save)
                            | _ -> byPath[kept] <- ResizeArray [ save ])
                    | _ -> ()

            byPath

        for libraryRoot in
            (if current.Paused || current.Baseline.IsSome then
                 [||]
             else
                 current.Catalog.Libraries) do
            let root = fullPath configuration libraryRoot

            if not (Directory.Exists(root)) then
                invalidOp "A participating Library root is missing."

            let paths =
                Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
                |> Array.sortBy (fun path -> path.Length, path)

            for path in paths do
                if File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) then
                    invalidOp "Library synchronization does not follow reparse points."

                let relative = Path.GetRelativePath(configuration.RootDirectory, path).Replace('\\', '/')

                let parentRelative = Path.GetRelativePath(configuration.RootDirectory, Path.GetDirectoryName(path)).Replace('\\', '/')

                let parent =
                    // A name that turned decomposed after composing ran waits for the next capture to compose it, so no
                    // work is ever recorded under a spelling the server doesn't use.
                    if (composedSpelling relative).IsSome then
                        // An empty file stays as it is (#1039), so it's left over only beside the other spelling, which the
                        // next capture stops on. A file whose own name is composed is inside a folder left over already.
                        let file = FileInfo(path)

                        let besideOtherSpelling () =
                            (composedSpelling (Path.GetFileName(path))).IsSome
                            && (anotherSpelling path).IsSome

                        if
                            Directory.Exists(path)
                            || (file.Exists && (file.Length > 0L || besideOtherSpelling ()))
                        then
                            deferredName <- true

                        None
                    elif pathsEqual parentRelative libraryRoot then
                        Some { Kind = "root"; LibraryPath = Some libraryRoot; ItemId = None }
                    else
                        directoryAt parentRelative
                        |> Option.map (fun item -> { Kind = "item"; LibraryPath = None; ItemId = Some item.ItemId })

                /// A locked file has no observation, so it must never enter the directory or saved-file logic as None.
                let captureEntry (parent: LibraryParentDto) =
                    let prior =
                        itemAt relative
                        |> Option.orElseWith (fun () ->
                            let prepared =
                                operations
                                |> Array.choose (fun operation ->
                                    if
                                        operation.Prepared
                                        && not operation.Terminal
                                        && operation.ExpectedCursor = current.AppliedCursor
                                        && pathsEqual operation.TargetPath relative
                                    then
                                        operation.Accepted
                                        |> Option.bind (fun change ->
                                            if
                                                change.Item.ItemKind = ItemKind.File
                                                && change.Item.Tombstone.IsNone
                                                && ancestry items change.Item = operation.ExpectedAncestry
                                            then
                                                items
                                                |> Array.tryFind (fun item -> item.ItemId = change.Item.ItemId && item.Tombstone.IsNone)
                                            else
                                                None)
                                    else
                                        None)

                            if prepared.Length = 1 then Some prepared[0] else None)

                    let itemKind =
                        if Directory.Exists(path) then
                            Grace.Types.Common.ItemKind.Directory
                        else
                            Grace.Types.Common.ItemKind.File

                    let observed =
                        if itemKind = Grace.Types.Common.ItemKind.File then
                            Some(LibraryFilesystem.captureIdentity path)
                        else
                            None

                    // #1148: once the item's own file has moved to its conflict copy, what's at its path is a later save,
                    // even with the item's materialized bytes.
                    let unchanged =
                        match
                            prior
                            |> Option.filter (fun item -> not (LibraryConflictCopyMove.entryMovedAway operations item)),
                            observed
                        with
                        | Some item, None -> item.ItemKind = ItemKind.Directory
                        | Some item, Some captured ->
                            item.Content
                            |> Option.exists (fun content ->
                                content.Blake3Hash = captured.Blake3Hash
                                && content.Sha256Hash = captured.Sha256Hash
                                && content.Size = captured.Size)
                        | _ -> false

                    let pendingSource =
                        /// Whether these are exactly the bytes the operation saved.
                        let savedBytes (operation: PendingOperation) = (operation.SourceObject |> Option.map (fun value -> value.Content)) = observed

                        // A deleted item's kept save is found where it sits now, whether or not another item is live
                        // or arriving at that path, so a sync that stopped before writing the arriving file never
                        // captures the save again as an edit of it (#1164). Only the latest save counts, so a file
                        // reverted to an older save's bytes is still captured.
                        let kept =
                            observed.IsSome
                            && (match keptSaves.TryGetValue(relative) with
                                | true, saves -> saves |> Seq.exists savedBytes
                                | _ -> false)

                        // A live item's save is found by its item, not only by the path it was captured at, because a
                        // folder rename moves it. #1148: a moved chain is found only at its own SourcePath, so a later
                        // save at the original path is never taken for it.
                        kept
                        || LibraryConflictCopyMove.savesComparedAt operations prior relative
                           |> Array.tryLast
                           |> Option.exists savedBytes

                    let publishedPending =
                        operations
                        |> Array.filter (fun operation ->
                            operation.Prepared
                            && not operation.Terminal
                            && operation.ExpectedCursor = current.AppliedCursor
                            && pathsEqual operation.TargetPath relative
                            && operation.Accepted
                               |> Option.exists (fun change ->
                                   ancestry items change.Item = operation.ExpectedAncestry
                                   && (if change.Item.ItemKind = ItemKind.Directory then
                                           Directory.Exists(path)
                                       else
                                           change.Item.Content
                                           |> Option.exists (fun descriptor ->
                                               observed
                                               |> Option.exists (fun source ->
                                                   descriptor.Blake3Hash = source.Blake3Hash
                                                   && descriptor.Sha256Hash = source.Sha256Hash
                                                   && descriptor.Size = source.Size)))))

                    // Before publication, this selected destination belongs to neither the renamed item nor a new local create.
                    // Keep any arriving bytes as an obstruction until the user resolves it or the intent is rejected.
                    let unpreparedRenameTarget =
                        operations
                        |> Array.exists (fun operation ->
                            operation.Rename
                            && not operation.Prepared
                            && not operation.Terminal
                            && pathsEqual operation.TargetPath relative)

                    if
                        not (observed |> Option.exists (fun value -> value.Size = 0L))
                        && not unchanged
                        && not pendingSource
                        && not (prior.IsNone && observed.IsNone && keptFolders.Contains(relative))
                        && not unpreparedRenameTarget
                        && publishedPending.Length <> 1
                    then
                        // #1146: a save of a file whose earlier save hasn't applied chains on the newest such save, of
                        // this item or, with no live item here, at this path. It then edits whatever that save
                        // produces: the item, or its conflict copy. Saves of a new file chain on its create this way.
                        // #1148: never on a moved chain away from its own SourcePath.
                        let predecessor = LibraryConflictCopyMove.predecessorAt operations prior relative

                        let placement = { Parent = parent; Name = Path.GetFileName(path) }

                        let work =
                            match observed with
                            | None -> OperationWork.DirectoryCreate({ SourcePath = relative; Placement = placement }, DirectoryProgress.Selected)
                            | Some observed ->
                                let saved = LibraryFilesystem.captureObject configuration relative observed

                                let sourceBase =
                                    match predecessor, prior with
                                    | Some predecessor, Some item -> SavedBase.PendingSave(predecessor.OperationId, item)
                                    | Some predecessor, None ->
                                        match predecessor.MaterializedBase with
                                        | Some item -> SavedBase.PendingSave(predecessor.OperationId, item)
                                        | None -> SavedBase.PendingCreate(predecessor.OperationId, placement)
                                    | None, Some item -> SavedBase.MaterializedItem item
                                    | None, None -> SavedBase.NewFile placement

                                OperationWork.SavedFile({ SourcePath = relative; Object = saved; Base = sourceBase }, SavedFileProgress.Captured)

                        let operation = { OperationId = Guid.NewGuid(); Work = work; CreatedAtTicks = DateTime.UtcNow.Ticks }

                        insertOperation configuration.GraceStatusFile configuration.RepositoryId operation
                        afterInsert operation
                        operations <- Array.append operations [| operation |]
                        captured <- true

                match parent with
                | None -> ()
                | Some parent ->
                    try
                        captureEntry parent
                    with LibraryFilesystem.CaptureSourceLocked ->
                        lockedPaths <- relative :: lockedPaths

        { Captured = captured; DeferredName = deferredName; LockedPaths = List.rev lockedPaths }

    /// Captures saved changes after giving decomposed names their composed spelling (#1133), and says whether it left
    /// anything for the next capture.
    let private captureSavedOutcome configuration = captureSavedAfter (composeNamesWith ignore) ignore configuration

    /// Captures saved changes after giving decomposed names their composed spelling (#1133).
    let internal captureSavedWith afterInsert configuration = (captureSavedAfter (composeNamesWith ignore) afterInsert configuration).Captured

    /// Captures saved changes after complete object publication, without injecting an interruption.
    let internal captureSaved configuration = captureSavedWith ignore configuration

    /// Ordinary live renames need no extra transaction. Only rebasing a retained tree
    /// requires changing its pending paths before the next capture.
    let private retainedRenameRows (items: LibraryItemDto array) operations source destination =
        let rows = retainedPathRows operations source destination
        let find id = items |> Array.tryFind (fun item -> item.ItemId = id)

        if
            rows
            |> Array.exists (fun (op, _) -> not (List.isEmpty (retainedAncestors find op)))
        then
            rows
        else
            [||]

    /// The incoming row survives a crash before the SourcePath transaction. Recompute
    /// the move from the first submitted child and the accepted parent identities.
    let private retainedMove priorStillThere (items: LibraryItemDto array) (operations: PendingOperation array) =
        let find id = items |> Array.tryFind (fun item -> item.ItemId = id)

        operations
        |> Array.tryPick (fun incoming ->
            match incoming.Work with
            | OperationWork.Incoming(change, _, previous, _) when not incoming.Terminal && change.Item.Namespace.IsSome ->
                let item = change.Item
                let ns = item.Namespace.Value

                tryParentPath items ns.Parent
                |> Option.bind (fun parent ->
                    let destination = parent + "/" + ns.Name

                    operations
                    |> Array.tryPick (fun pending ->
                        let ancestors = retainedAncestors find pending

                        let acceptedParent =
                            pending.Accepted
                            |> Option.bind (fun accepted -> accepted.Item.Namespace)
                            |> Option.bind (fun placement -> placement.Parent.ItemId)

                        // An older attempt may already have prepared the rename before it
                        // noticed the obstruction. Only displace while the live source remains.
                        let rename = previous |> Option.exists (fun old -> old.Namespace.IsSome)
                        // Recreating a parent changes its ID without moving the retained tree.
                        // Match the prefix actually on disk, even below another deleted ancestor.
                        let obstruction = ancestors |> List.tryFind (fun (_, _, source) -> pathsEqual source destination)

                        let displace =
                            item.ItemKind = ItemKind.File
                            || (rename
                                && obstruction.IsSome
                                && not (pathsEqual incoming.SourcePath destination)
                                && (not incoming.Prepared || priorStillThere incoming.SourcePath))

                        if displace then
                            obstruction
                            |> Option.map (fun (_, last, source) ->
                                let rec vacant attempt =
                                    if attempt >= 100000 then
                                        invalidOp "No vacant Library conflict name."

                                    let name = conflictName parent last.Name pending.OperationId attempt

                                    if
                                        sameNameIdentity name ns.Name
                                        || (items
                                            |> Array.exists (fun other ->
                                                other.Namespace
                                                |> Option.exists (fun live -> live.Parent = ns.Parent && sameNameIdentity live.Name name)))
                                    then
                                        vacant (attempt + 1)
                                    else
                                        parent + "/" + name

                                source, vacant 0, None, false)
                        elif
                            rename
                            && (not incoming.Prepared
                                || (acceptedParent = Some item.ItemId
                                    && not ancestors.IsEmpty
                                    && priorStillThere incoming.SourcePath))
                        then
                            // The receipt identifies the live parent, even when the retained tree
                            // moved for a file on a previous page. Never merge whole directories.
                            let live = itemPath items previous.Value

                            match ancestors, pending.Accepted |> Option.bind (fun accepted -> accepted.Item.Namespace) with
                            | (_, _, provisional) :: _, Some accepted when
                                accepted.Parent.ItemId = Some item.ItemId
                                && not (pathsEqual live provisional)
                                && not (pathsEqual live destination)
                                && not (
                                    items
                                    |> Array.exists (fun other -> other.Namespace.IsSome && pathsEqual (itemPath items other) provisional)
                                )
                                ->
                                let cleanup =
                                    if
                                        operations
                                        |> Array.exists (fun op ->
                                            op.Direction = "local"
                                            && LibraryConflictCopyMove.carriesOperationId op.OperationId (Path.GetFileName provisional))
                                    then
                                        Some provisional
                                    else
                                        None

                                Some(pending.SourcePath, live + "/" + accepted.Name, cleanup, false)
                            | _ -> None
                        elif rename then
                            // A prepared rename may have reached disk before local completion.
                            let source = itemPath items previous.Value

                            if
                                incoming.Prepared
                                && not (pathsEqual source destination)
                                && not (Array.isEmpty (retainedRenameRows items operations source destination))
                                && not (priorStillThere source)
                            then
                                Some(source, destination, None, false)
                            else
                                None
                        else
                            ancestors
                            |> List.tryFind (fun (id, _, _) ->
                                id = item.ItemId
                                || (Some id = (retainedParent pending |> Option.bind (fun p -> p.ItemId))
                                    && acceptedParent = Some item.ItemId))
                            |> Option.bind (fun (ancestorId, _, source) ->
                                if pathsEqual source destination then
                                    None
                                elif
                                    items
                                    |> Array.exists (fun live -> live.Namespace.IsSome && pathsEqual (itemPath items live) source)
                                then
                                    // A replacement carried our child along when it was renamed. Leave its
                                    // other contents there. Each restored parent takes only its direct children
                                    // once normal publication has created the destination directory.
                                    if
                                        incoming.Prepared
                                        && (retainedParent pending |> Option.bind (fun p -> p.ItemId)) = Some ancestorId
                                        && priorStillThere destination
                                    then
                                        // Only this return can leave a live replacement child in place.
                                        // A prepared rename still lists its old source until completion.
                                        let ownedChild =
                                            items
                                            |> Array.exists (fun live -> live.Namespace.IsSome && pathsEqual (itemPath items live) pending.SourcePath)

                                        let name =
                                            pending.Accepted
                                            |> Option.bind (fun accepted -> accepted.Item.Namespace)
                                            |> Option.map (fun placement -> placement.Name)
                                            |> Option.defaultValue (Path.GetFileName pending.SourcePath)

                                        Some(pending.SourcePath, destination + "/" + name, None, ownedChild)
                                    else
                                        None
                                else
                                    let cleanup =
                                        ancestors
                                        |> List.tryPick (fun (_, _, ancestor) ->
                                            if
                                                source.StartsWith(ancestor + "/", StringComparison.OrdinalIgnoreCase)
                                                && not (destination.StartsWith(ancestor + "/", StringComparison.OrdinalIgnoreCase))
                                                && (operations
                                                    |> Array.exists (fun op ->
                                                        op.Direction = "local"
                                                        && LibraryConflictCopyMove.carriesOperationId op.OperationId (Path.GetFileName ancestor)))
                                                && not (
                                                    items
                                                    |> Array.exists (fun live -> live.Namespace.IsSome && pathsEqual (itemPath items live) ancestor)
                                                )
                                            then
                                                Some ancestor
                                            else
                                                None)

                                    Some(source, destination, cleanup, false))))
            | _ -> None)

    /// Move by directory kind, never by the bytes of a child which may have changed.
    /// If both paths disappeared, the accepted changes will materialize the contents.
    let private finishRetainedMove afterMove record (configuration: GraceConfiguration) items operations =
        let priorStillThere source =
            use held = LibraryFilesystem.holdConflictCopyRoot configuration.RootDirectory
            LibraryFilesystem.conflictCopyEntryKind held (fullPath configuration source) = Some Grace.Types.Common.ItemKind.Directory

        match retainedMove priorStillThere items operations with
        | None -> false
        | Some(source, destination, cleanup, ownedChild) ->
            let rows = retainedPathRows operations source destination
            use held = LibraryFilesystem.holdConflictCopyRoot configuration.RootDirectory
            let path = fullPath configuration
            let kind relative = LibraryFilesystem.conflictCopyEntryKind held (path relative)

            // A direct child can be a file. An ancestor move always requires a directory.
            let expected =
                rows
                |> Array.tryPick (fun (op, _) -> if pathsEqual op.SourcePath source then Some op.Kind else None)
                |> Option.defaultValue Grace.Types.Common.ItemKind.Directory

            // No physical rename means children captured under the live replacement keep their paths.
            let rows =
                if ownedChild then
                    let find id = items |> Array.tryFind (fun item -> item.ItemId = id)

                    rows
                    |> Array.filter (fun (op, _) -> not (List.isEmpty (retainedAncestors find op)))
                else
                    rows

            match (if ownedChild then None else kind source), kind destination with
            | None, Some _ when ownedChild -> invalidOp "The restored Library child destination is occupied."
            | Some actual, None when actual = expected ->
                if not (LibraryFilesystem.moveRetainedEntry held expected (path source) (path destination)) then
                    invalidOp "The retained Library entry changed during recovery."
            | None, Some actual when actual = expected -> ()
            | None, None -> ()
            | _ -> invalidOp "The retained Library directory or its destination is occupied."

            afterMove ()

            cleanup
            |> Option.iter (fun old -> LibraryFilesystem.removeEmptyRetainedDirectory held (path old))

            record configuration.GraceStatusFile configuration.RepositoryId rows
            true

    /// #1148: finishes every conflict-copy move this copy owes. A local create or save that came back as a conflict copy
    /// while its own entry still sits at the original name, where a stored incoming change brings the other kind
    /// (LibraryConflictCopyMove.provenOppositeKind), moves to the receipt's exact name, never over anything, and
    /// the move is then recorded (LibraryLocalState.recordConflictCopyMove); a move an interruption left unrecorded is
    /// recorded. Each step comes from LibraryConflictCopyMove.planConflictCopyStep over what's on disk after the last,
    /// so a pass interrupted anywhere resumes from what's there. Each retained move holds its own root. Nothing is
    /// opened when no move is owed. Sync runs it at run start before capture, and in apply once the incoming change's row
    /// is stored.
    let internal finishConflictCopyMovesObserving afterMove record (configuration: GraceConfiguration) =
        let mutable root: LibraryFilesystem.ConflictCopyRoot option = None

        try
            let mutable finished = false
            let mutable steps = 0

            while not finished do
                let items = readItems configuration.GraceStatusFile configuration.RepositoryId
                let operations = readOperations configuration.GraceStatusFile configuration.RepositoryId
                let parentPath = tryParentPath items

                match LibraryConflictCopyMove.conflictCopyProbes parentPath operations with
                | _ when finishRetainedMove afterMove record configuration items operations ->
                    steps <- steps + 1

                    if steps > operations.Length then
                        invalidOp "Retained Library moves did not settle."
                | [] -> finished <- true
                | paths ->
                    steps <- steps + 1

                    if steps > 2 * operations.Length + 2 then
                        invalidOp "Library conflict-copy moves didn't settle."

                    let held =
                        match root with
                        | Some held -> held
                        | None ->
                            let held = LibraryFilesystem.holdConflictCopyRoot configuration.RootDirectory
                            root <- Some held
                            held

                    let probed =
                        paths
                        |> List.map (fun path -> path, LibraryFilesystem.conflictCopyEntryKind held (fullPath configuration path))
                        |> Map.ofList

                    match LibraryConflictCopyMove.planConflictCopyStep parentPath operations probed with
                    | LibraryConflictCopyMove.ConflictCopyStep.Done -> finished <- true
                    | LibraryConflictCopyMove.ConflictCopyStep.Move(operation, source, destination) ->
                        // The record comes only from the next plan, after a rename that happened. False means nothing
                        // of that kind was there any more: nothing moved, and the rows stay as they are.
                        LibraryFilesystem.moveToConflictCopy held operation.Kind (fullPath configuration source) (fullPath configuration destination)
                        |> ignore
                    | LibraryConflictCopyMove.ConflictCopyStep.Record(_, rows) -> record configuration.GraceStatusFile configuration.RepositoryId rows
        finally
            root |> Option.iter (fun held -> (held :> IDisposable).Dispose())

    /// Run without a stop between the retained rename and empty-directory cleanup.
    let internal finishConflictCopyMovesWith record configuration = finishConflictCopyMovesObserving ignore record configuration

    /// #1148: finishes every conflict-copy move this copy owes (finishConflictCopyMovesWith).
    let internal finishConflictCopyMoves configuration = finishConflictCopyMovesWith recordConflictCopyMove configuration

    /// What a local operation's request edits: its materialized base, or nothing for a create. A save chained on an
    /// earlier save or create edits the item that one produced, so it's Error, naming the predecessor, until that one is
    /// ready (#1146). A save chained on a save is ready once this copy holds the predecessor's acceptance receipt, which
    /// submit verified against the frozen request before storing it; it then edits the exact item and version accepted,
    /// a conflict copy included, without waiting for the predecessor to apply. A save chained on a create still waits
    /// until the create is terminal.
    let private editBaseWith (carrying: Guid -> PendingOperation option) (operation: PendingOperation) =
        // #1145: an expired predecessor that was replaced hands its place in the chain to its replacement, so the save
        // waits on, and edits what's produced by, the operation that now carries the predecessor's intent.
        let predecessor id =
            let carrier = carrying id

            carrier |> Option.map (fun value -> value.OperationId) |> Option.defaultValue id, carrier

        match operation.Work with
        | OperationWork.SavedFile({ Base = SavedBase.PendingSave(id, _) }, _) ->
            let id, carrier = predecessor id

            match carrier |> Option.bind LibraryOperation.acceptance with
            | Some receipt when receipt.Change.OperationId = id -> Ok(Some receipt.Change.Item)
            | _ -> Error id
        | OperationWork.SavedFile({ Base = SavedBase.PendingCreate(id, _) }, _) ->
            let id, carrier = predecessor id

            match
                carrier
                |> Option.filter (fun value -> value.Terminal)
                |> Option.bind (fun value -> value.Accepted)
            with
            | Some accepted -> Ok(Some accepted.Item)
            | None -> Error id
        | _ -> Ok operation.MaterializedBase

    /// Resolves the edit base from a snapshot of the stored operations.
    let internal editBase (operations: PendingOperation array) (operation: PendingOperation) = editBaseWith (LibraryOperation.carrying operations) operation

    /// Shapes the one request a local operation submits: an edit of `prior` with its exact content or namespace as the
    /// precondition, or a create at the operation's placement when there's nothing to edit.
    let internal changeRequest (configuration: GraceConfiguration) correlationId (operation: PendingOperation) (prior: LibraryItemDto option) uploadSessionId =
        let request = scoped configuration correlationId (SubmitLibraryChangeParameters())
        request.OperationId <- operation.OperationId
        request.ItemKind <- LibraryOperation.kindToWire operation.Kind

        match prior with
        | Some item when operation.Rename ->
            request.ChangeKind <- ChangeKind.Rename
            request.ItemId <- Nullable(item.ItemId)
            request.NamespacePrecondition <- Some { ItemId = item.ItemId; ExpectedNamespaceVersion = item.Namespace.Value.NamespaceVersion }
            request.DestinationName <- operation.Placement.Name
        | Some item ->
            request.ChangeKind <- ChangeKind.UpdateContent
            request.ItemId <- Nullable(item.ItemId)

            request.ContentPrecondition <-
                Some
                    {
                        ItemId = item.ItemId
                        ExpectedContentVersionId = item.Content.Value.ContentVersionId
                        ExpectedContentRevision = item.ContentRevision.Value
                    }
        | None ->
            request.ChangeKind <-
                if operation.Kind = Grace.Types.Common.ItemKind.Directory then
                    ChangeKind.CreateDirectory
                else
                    ChangeKind.CreateFile

            // The server settles a name another copy took first: it merges the same bytes and keeps
            // different ones as a conflict copy, so a create never needs to look at the name first.
            request.DestinationParent <- Some operation.Placement.Parent
            request.DestinationName <- operation.Placement.Name

        uploadSessionId
        |> Option.iter (fun (id: Guid) -> request.UploadSessionId <- Nullable(id))

        validateChangeShape request |> Result.defaultWith invalidOp

        request

    /// Stores the receipt Grace returned for a local operation's frozen request and returns the operation as stored: an
    /// acceptance as is. A save rejected as preparedContentExpired is retired and replaced by the same save under a new
    /// operation, in one transaction (#1145), and the retired save is returned; `afterRetire` and `afterInsert` run
    /// inside that transaction, and tests stop there. A rejected explicit rename retires and raises. Any other rejection
    /// raises and stays pending.
    /// `uploadExpired` is true only for a save whose frozen request went in without an upload because Prepare answered
    /// that its upload expired (LibraryOperation.receiveWith).
    let private recordReceiptOf
        uploadExpired
        afterRetire
        afterInsert
        (configuration: GraceConfiguration)
        (operation: PendingOperation)
        (receipt: LibraryOperationReceiptDto)
        =
        let received = LibraryOperation.receiveWith uploadExpired receipt operation

        updateOperation configuration.GraceStatusFile configuration.RepositoryId operation received

        match receipt.Change with
        | Some _ -> received
        | None when
            operation.SourceObject.IsSome
            && receipt.Outcome = OutcomeKind.Rejected
            && receipt.ReasonCode = Some RejectionReason.PreparedContentExpired
            ->
            replaceExpiredSaveWith afterRetire afterInsert configuration.GraceStatusFile configuration.RepositoryId received (Guid.NewGuid())
        | None when operation.Rename && receipt.Outcome = OutcomeKind.Rejected ->
            retireRejectedRename configuration.GraceStatusFile configuration.RepositoryId received

            raise (
                LibrarySyncFailureException(
                    "Library rename was rejected; its receipt is retained and no local change was applied.",
                    Some operation.SourcePath,
                    Some operation.OperationId,
                    "The rename was withdrawn and no filenames changed. Run 'grace library rename' again if you still want it."
                )
            )
        | None ->
            raise (
                LibrarySyncFailureException(
                    $"Library submission returned {receipt.Outcome}: {receipt.ReasonCode}. Saved input remains pending.",
                    Some operation.SourcePath,
                    Some operation.OperationId,
                    "The server rejected this change. Your saved file is kept. Library sync on this copy can't continue past it yet. Version-control work isn't affected."
                )
            )

    /// Stores a local operation's receipt (recordReceiptOf); `afterRetire` and `afterInsert` are test stops.
    let internal recordReceiptWith afterRetire afterInsert configuration operation receipt =
        recordReceiptOf false afterRetire afterInsert configuration operation receipt

    /// Stores a local operation's receipt without injected interruption (recordReceiptWith).
    let internal recordReceipt configuration operation receipt = recordReceiptWith (fun _ _ -> ()) (fun _ _ -> ()) configuration operation receipt

    /// #1145: stores the receipt for a save whose frozen request went in without an upload, because Prepare answered
    /// that its upload expired. Grace's rejection is kept as it is: preparedContentExpired replaces the save, and any
    /// other rejection, such as pathTooLong found before the upload is read, raises and stays pending.
    let internal recordReceiptAfterExpiredPrepare configuration operation receipt =
        recordReceiptOf true (fun _ _ -> ()) (fun _ _ -> ()) configuration operation receipt

    /// #1145: whether Grace answered a prepare with 410 Gone because the operation's upload expired: its window passed
    /// or cleanup deleted it. Properties.ReasonCode is the reason code a submit's receipt carries.
    let private preparedContentExpired (error: GraceError) =
        let property name =
            match error.Properties.TryGetValue name with
            | true, value -> string value
            | _ -> String.Empty

        property "StatusCode" = "Gone"
        && property "ReasonCode" = RejectionReason.PreparedContentExpired

    /// Freezes saved content or an explicit namespace intent; a chained save resolves only from its predecessor's
    /// recorded acceptance (see editBase). Returns the operation as stored after its acceptance, or, for a save that
    /// expired, as stored after its replacement.
    let internal submitLocalWith
        (checkCatalog: GraceConfiguration -> string -> RepositoryState -> System.Threading.Tasks.Task<unit>)
        (prepare: PrepareLibraryContentParameters -> System.Threading.Tasks.Task<Result<GraceReturnValue<LibraryContentPreparationDto>, GraceError>>)
        (submit: SubmitLibraryChangeParameters -> System.Threading.Tasks.Task<Result<GraceReturnValue<LibraryOperationReceiptDto>, GraceError>>)
        transport
        (configuration: GraceConfiguration)
        correlationId
        (operation: PendingOperation)
        =
        task {
            let retry = operation.RequestJson.IsSome
            let mutable operation = operation

            use objectLease =
                operation.SourceObject
                |> Option.map (LibraryFilesystem.openObject configuration)
                |> Option.toObj

            if operation.Accepted.IsNone then
                let prior =
                    editBase (readOperations configuration.GraceStatusFile configuration.RepositoryId) operation
                    |> Result.defaultWith (fun _ -> invalidOp "An earlier save or create of this Library file isn't ready for this one to upload.")

                let current = state configuration
                do! checkCatalog configuration correlationId current

                let mutable prepared = None
                let mutable uploadExpired = false

                if operation.SourceObject.IsSome && not operation.Uploaded then
                    let content = operation.SourceObject.Value.Content
                    let parameters = scoped configuration correlationId (PrepareLibraryContentParameters())
                    parameters.OperationId <- operation.OperationId
                    parameters.Blake3Hash <- content.Blake3Hash
                    parameters.Sha256Hash <- content.Sha256Hash
                    parameters.Size <- content.Size
                    let! result = prepare parameters

                    match result with
                    // Only Submit's permanent expiry receipt authorizes replacing this Save.
                    | Error error when preparedContentExpired error -> uploadExpired <- true
                    | _ -> prepared <- Some(value result)

                let! request =
                    task {
                        match operation.RequestJson with
                        | Some json -> return deserialize<SubmitLibraryChangeParameters> json
                        | None ->
                            // Prepare may have committed Start but lost its reply before we froze the request.
                            // Recover the session Grace bound to this operation without starting another upload.
                            let sessionId =
                                if uploadExpired then
                                    Some(LibraryIdentity.deterministicGuid configuration.RepositoryId operation.OperationId "upload-session")
                                else
                                    prepared |> Option.map (fun value -> value.UploadSessionId)

                            let request = changeRequest configuration correlationId operation prior sessionId

                            let updated = LibraryOperation.freezeRequest (serialize request) operation
                            updateOperation configuration.GraceStatusFile configuration.RepositoryId operation updated
                            operation <- updated
                            return request
                    }

                match prepared with
                | Some prepared ->
                    if request.UploadSessionId.Value <> prepared.UploadSessionId then
                        invalidOp "Prepared Library session changed after the request was frozen."

                    let source = operation.SourceObject.Value

                    if
                        source.Content.Blake3Hash <> prepared.Blake3Hash
                        || source.Content.Sha256Hash <> prepared.Sha256Hash
                        || source.Content.Size <> prepared.Size
                    then
                        invalidOp "Prepared Library content does not match the saved file."

                    let objectPath = LibraryFilesystem.objectPath configuration source

                    do!
                        LibraryManifestUpload.uploadPrepared
                            transport
                            retry
                            configuration
                            operation.OperationId
                            prepared
                            operation.SourcePath
                            objectPath
                            correlationId

                    let updated = LibraryOperation.uploaded operation
                    updateOperation configuration.GraceStatusFile configuration.RepositoryId operation updated
                    operation <- updated
                | None -> ()

                do! checkCatalog configuration correlationId (state configuration)
                let! result = submit request
                let receipt = value result

                let expectedHash =
                    match toChangeCommand configuration.RepositoryId request with
                    | LibraryChangeCommand.CreateFile(_, hash, _, _, _)
                    | LibraryChangeCommand.CreateDirectory(_, hash, _, _)
                    | LibraryChangeCommand.UpdateContent(_, hash, _, _, _, _)
                    | LibraryChangeCommand.Rename(_, hash, _, _, _) -> hash
                    | _ -> invalidOp "Unexpected local Library request kind."

                if
                    receipt.OperationId <> operation.OperationId
                    || receipt.RequestHash <> expectedHash
                then
                    invalidOp "Library receipt does not match the frozen request."

                if uploadExpired then
                    return recordReceiptAfterExpiredPrepare configuration operation receipt
                else
                    return recordReceipt configuration operation receipt
            else
                return operation
        }

    /// Submits a local operation through the Library and manifest endpoints.
    let private submitLocal = submitLocalWith checkCatalog Libraries.PrepareContent Libraries.SubmitChange ManifestUpload.serverClient

    /// Submits, in capture order, each unsubmitted local operation whose edit base is ready, and returns whether it
    /// submitted any. Readiness is decided from the operations already read plus each acceptance a submit in this pass
    /// returned, so a save chained on a save submitted earlier in the pass goes in the same pass, with no extra read of
    /// local or server state. A save whose submit expired is replaced (recordReceipt), and its replacement is submitted
    /// right after it, once, so the save is accepted before this run pulls a later change to its file (#1145). If the
    /// replacement expires too, its own replacement waits for the run's next pass.
    let internal submitReady
        (cancellationToken: CancellationToken)
        (submit: PendingOperation -> Tasks.Task<PendingOperation>)
        (pending: PendingOperation array)
        =
        task {
            let known = Collections.Generic.Dictionary<Guid, PendingOperation>()
            let mutable indexed = false
            let mutable submitted = false

            /// Index the original rows only when a save needs a predecessor. TryAdd preserves replies already
            /// received and takes the first captured row for every other ID, as Array.tryFind does.
            let tryFind id =
                if not indexed then
                    known.EnsureCapacity(pending.Length) |> ignore

                    for value in pending do
                        known.TryAdd(value.OperationId, value) |> ignore

                    indexed <- true

                match known.TryGetValue id with
                | true, value -> Some value
                | _ -> None

            let carrying = LibraryOperation.carryingWith tryFind

            /// Later saves see the latest reply for each ID. The loop still visits every original operation.
            let record (received: PendingOperation) = known[received.OperationId] <- received

            let ready (operation: PendingOperation) =
                operation.Direction = "local"
                && not operation.Terminal
                && operation.Accepted.IsNone
                && Result.isOk (editBaseWith carrying operation)

            for operation in pending do
                cancellationToken.ThrowIfCancellationRequested()

                if ready operation then
                    let! received = submit operation
                    record received
                    submitted <- true

                    match LibraryOperation.replacementFrom received with
                    | Some replacement ->
                        record replacement

                        if ready replacement then
                            cancellationToken.ThrowIfCancellationRequested()
                            let! replaced = submit replacement
                            record replaced
                    | None -> ()

            return submitted
        }

    /// Whether a pending operation is this item's accepted local save holding exactly the bytes at a moved file's
    /// source. The save is matched by its item, not by the path it was captured at: a folder rename moves the saved file,
    /// so a later rename or move of that file finds it under another path (#1151).
    let internal isAcceptedSaveOf (itemId: Guid) (actual: string option) (pending: PendingOperation) =
        pending.Direction = "local"
        && not pending.Terminal
        && pending.Uploaded
        && pending.RequestJson.IsSome
        && (pending.MaterializedBase |> Option.exists (fun item -> item.ItemId = itemId))
        && (pending.SourceObject
            |> Option.exists (fun reference -> actual = Some(LibraryOperation.fingerprint reference.Content)))
        && (pending.Accepted
            |> Option.exists (fun accepted ->
                accepted.OperationId = pending.OperationId
                && (accepted.Item.Content |> Option.map contentFingerprint) = actual))

    /// Rechecks the destination parents immediately before publication.
    let internal requirePublicationParentsWith directoryExists (getAttributes: string -> FileAttributes) (configuration: GraceConfiguration) (target: string) =
        let mutable parent = Path.GetDirectoryName(target)

        let root = Path.GetFullPath(configuration.RootDirectory).TrimEnd(Path.DirectorySeparatorChar)

        while not (isNull parent) && parent.Length >= root.Length do
            if
                not (directoryExists parent)
                || (getAttributes parent).HasFlag(FileAttributes.ReparsePoint)
            then
                invalidOp "Library filesystem ancestry changed before publication."

            parent <- Path.GetDirectoryName(parent)

    /// A pull can capture a new child after the submission pass. Return to that pass
    /// before consuming a possible replacement, keeping this page charged to the run.
    exception private SubmitRetainedChild

    /// Only ready work can interrupt a page. A chained create still waiting for its
    /// predecessor must allow that predecessor to apply.
    let private needsSubmission (items: LibraryItemDto array) (operations: PendingOperation array) (change: LibraryChangeDto) destination =
        let find id = items |> Array.tryFind (fun item -> item.ItemId = id)

        change.Item.Namespace.IsSome
        && operations
           |> Array.exists (fun pending ->
               pending.Direction = "local"
               && not pending.Terminal
               && pending.Accepted.IsNone
               && Result.isOk (editBase operations pending)
               && retainedAncestors find pending
                  |> List.exists (fun (id, last, path) ->
                      pathsEqual path destination
                      || (change.Item.ItemKind = ItemKind.Directory
                          && (change.Item.ItemId = id || change.Item.Namespace.Value.Parent = last.Parent))))

    /// Applies one ordered accepted result after saving any newer local bytes and rechecking exact local preconditions.
    let internal applyChangeUsing
        (checkCatalog: GraceConfiguration -> string -> RepositoryState -> System.Threading.Tasks.Task<unit>)
        (download: LibraryItemDto -> System.Threading.Tasks.Task<byte array>)
        afterPublication
        (cancellationToken: CancellationToken)
        (configuration: GraceConfiguration)
        correlationId
        (expected: RepositoryState)
        (change: LibraryChangeDto)
        =
        task {
            cancellationToken.ThrowIfCancellationRequested()
            do! checkCatalog configuration correlationId expected
            captureSaved configuration |> ignore
            let items = readItems configuration.GraceStatusFile configuration.RepositoryId

            let previous = items |> Array.tryFind (fun item -> item.ItemId = change.Item.ItemId)

            let targetRelative =
                match change.Item.Namespace with
                | Some ns -> parentPath items ns.Parent + "/" + ns.Name
                | None -> let ns = change.Item.Tombstone.Value.LastNamespace in parentPath items ns.Parent + "/" + ns.Name

            let target = fullPath configuration targetRelative

            let priorPath =
                previous
                |> Option.filter (fun item -> item.Tombstone.IsNone)
                |> Option.map (itemPath items)
                |> Option.defaultValue targetRelative

            let priorTarget = fullPath configuration priorPath

            // Changes are pulled only after the copy has switched to the server's catalog, so a change whose Library root
            // isn't selected belongs to a Library removed since. Stop before anything durable or on disk changes: applying
            // it would write outside every Library, or into a Library added later at the same path.
            let changeRoot =
                change.Item.Namespace
                |> Option.orElse (change.Item.Tombstone |> Option.map (fun tombstone -> tombstone.LastNamespace))
                |> Option.bind (fun ns -> rootOf items ns.Parent)

            let selectedRoot root = expected.Catalog.Libraries |> Array.exists (pathsEqual root)

            let priorRoot =
                previous
                |> Option.filter (fun item -> item.Tombstone.IsNone)
                |> Option.bind (fun item -> item.Namespace)
                |> Option.map (fun ns -> rootOf items ns.Parent)

            if
                not (changeRoot |> Option.exists selectedRoot)
                || (priorRoot
                    |> Option.exists (fun root -> not (root |> Option.exists selectedRoot)))
                || not (configurationOwnsPath expected.Catalog targetRelative)
                || not (configurationOwnsPath expected.Catalog priorPath)
            then
                raise (
                    LibrarySyncFailureException(
                        "An incoming Library change is in a Library that was removed from this repository; synchronization has stopped before local effects.",
                        Some targetRelative,
                        Some change.OperationId,
                        catalogChangedNextStep
                    )
                )

            let operations = readOperations configuration.GraceStatusFile configuration.RepositoryId

            if needsSubmission items operations change targetRelative then
                raise SubmitRetainedChild

            let existing =
                operations
                |> Array.tryFind (fun operation -> operation.OperationId = change.OperationId)

            let mutable operation =
                existing
                |> Option.defaultValue
                    {
                        OperationId = change.OperationId
                        Work = OperationWork.Incoming(change, priorPath, previous, ApplicationProgress.AwaitingPreparation)
                        CreatedAtTicks = DateTime.UtcNow.Ticks
                    }

            if existing.IsNone then
                insertOperation configuration.GraceStatusFile configuration.RepositoryId operation

            // #1148: with this change's row stored, a move owed to a conflict copy happens before the change that needs
            // its name applies. The stored row is what proves a file and a folder collide there
            // (LibraryConflictCopyMove.provenOppositeKind), so a restart between the move and its record finds the
            // proof at run start and records the move there, before capture.
            finishConflictCopyMoves configuration
            let operations = readOperations configuration.GraceStatusFile configuration.RepositoryId

            if operation.Accepted.IsSome && operation.Accepted <> Some change then
                invalidOp "Library accepted operation identity changed."

            if operation.Terminal then
                if expected.AppliedCursor <> change.Item.LastChangeCursor then
                    invalidOp "Library terminal operation is out of pull order."
            else
                let expectedContent = change.Item.Content |> Option.map contentFingerprint

                /// Preserves excluded empty files both before preparation and immediately before later effects. Also keeps an
                /// incoming file or folder out while a local entry holds another spelling of its name, so Grace never makes
                /// the second spelling itself (#1133); the change stays unapplied and the cursor stays put. A removal adds
                /// nothing, so it may go ahead.
                let requireTargetUnobstructed () =
                    if
                        change.Item.ItemKind = ItemKind.File
                        && File.Exists(target)
                        && FileInfo(target).Length = 0L
                    then
                        invalidOp "Library synchronization preserves excluded empty files."

                    if change.Item.Tombstone.IsNone then
                        match anotherSpelling target with
                        | Some entry ->
                            let relative (path: string) = Path.GetRelativePath(configuration.RootDirectory, path).Replace('\\', '/')

                            raise (
                                LibrarySyncFailureException(
                                    $"'{relative (Path.GetDirectoryName(target))}' already holds {spellOut entry.Name}, another spelling of the incoming {spellOut (Path.GetFileName(target))}. Windows keeps them apart, but Grace treats them as one name, so it won't add the incoming one beside it.",
                                    Some(relative entry.FullName),
                                    None,
                                    incomingSpellingNextStep
                                )
                            )
                        | None -> ()

                requireTargetUnobstructed ()
                let actual = LibraryFilesystem.fingerprint target

                let retainedSourceObjects = ResizeArray<FileStream>()

                use retainedSources =
                    { new IDisposable with
                        /// Releases saved-object readers only after target publication and source removal finish.
                        member _.Dispose() = retainedSourceObjects |> Seq.iter (fun stream -> stream.Dispose())
                    }

                // A captured save is found where it sits now, as capture finds it: at the path it was captured at, as
                // a save of the changed item, or as a deleted item's kept save that a folder rename has moved since
                // (#1143).
                let savedHere (pending: PendingOperation) path =
                    pending.Direction = "local"
                    && not pending.Terminal
                    && (pathsEqual pending.SourcePath path
                        || pending.MaterializedBase
                           |> Option.exists (fun materialized ->
                               materialized.ItemId = change.Item.ItemId
                               || items
                                  |> Array.exists (fun item ->
                                      item.ItemId = materialized.ItemId
                                      && keptPath items item |> Option.exists (pathsEqual path))))

                let saved =
                    operations
                    |> Array.exists (fun pending ->
                        savedHere pending targetRelative
                        && pending.SourceObject
                           |> Option.exists (fun reference ->
                               if actual = Some(LibraryOperation.fingerprint reference.Content) then
                                   retainedSourceObjects.Add(LibraryFilesystem.openObject configuration reference)
                                   true
                               else
                                   false))

                // #1148: the deleted item's own file moved to its conflict copy, so what's at its path now is a later save,
                // which capture records: the delete keeps it.
                let movedAway =
                    change.Item.Tombstone.IsSome
                    && previous |> Option.exists (LibraryConflictCopyMove.entryMovedAway operations)

                // Keep ancestors for pending creations (including empty directories) and existing file edits.
                // Their own submissions restore the deleted ancestors.
                let keptFolder =
                    change.Item.Tombstone.IsSome
                    && change.Item.ItemKind = ItemKind.Directory
                    && operations
                       |> Array.exists (fun pending ->
                           let inside (path: string) = path.StartsWith(priorPath + "/", StringComparison.OrdinalIgnoreCase)

                           pending.Direction = "local"
                           && not pending.Terminal
                           && (match creationParent pending with
                               | Some parent ->
                                   // A replacement can occupy the retained path without owning the creation.
                                   inside pending.SourcePath
                                   || parent.ItemId
                                      |> Option.exists (fun id ->
                                          id = change.Item.ItemId
                                          || items
                                             |> Array.exists (fun item -> item.ItemId = id && diskPath items item |> Option.exists inside))
                               | None ->
                                   pending.SourceObject.IsSome
                                   && (inside pending.SourcePath
                                       || pending.MaterializedBase
                                          |> Option.exists (fun materialized ->
                                              items
                                              |> Array.exists (fun item -> item.ItemId = materialized.ItemId && diskPath items item |> Option.exists inside)))))

                if not operation.Prepared then
                    if operation.Rename && actual.IsSome then
                        invalidOp "Library rename destination is occupied before preparation; preserve or move the obstruction before retrying."

                    let materialized =
                        previous
                        |> Option.bind (fun item -> item.Content)
                        |> Option.map contentFingerprint

                    if
                        change.Item.ItemKind = ItemKind.File
                        && actual.IsSome
                        && actual <> expectedContent
                        && actual <> materialized
                        && not saved
                    then
                        invalidOp "Library target contains uncaptured local bytes."

                    let echoPending =
                        if change.Item.Tombstone.IsSome then
                            // A file kept for its captured save isn't removed, so there's no removal to echo. The delete
                            // keeps only bytes that differ from the materialized ones, so the echo decides the same way.
                            actual.IsSome
                            && not (saved && actual <> materialized)
                            && not keptFolder
                            && not movedAway
                        elif change.Item.ItemKind = ItemKind.Directory then
                            actual.IsNone || priorPath <> targetRelative
                        else
                            actual <> expectedContent || priorPath <> targetRelative

                    let preparation =
                        {
                            ExpectedCursor = expected.AppliedCursor
                            ExpectedAncestry = ancestry items change.Item
                            ExpectedTarget = LibraryOperation.targetObservation actual
                            SourcePath = priorPath
                            TargetPath = targetRelative
                            Echo = if echoPending then EchoState.Pending else EchoState.Clear
                        }

                    let prepared = LibraryOperation.prepare preparation operation

                    updateOperation configuration.GraceStatusFile configuration.RepositoryId operation prepared
                    operation <- prepared

                /// Rejects changed durable authority or physical ancestry immediately before filesystem effects and completion.
                let revalidate () =
                    cancellationToken.ThrowIfCancellationRequested()

                    if
                        state configuration <> expected
                        || expected.AppliedCursor <> operation.ExpectedCursor
                    then
                        invalidOp "Library catalog or predecessor changed before filesystem effects."

                    if
                        ancestry (readItems configuration.GraceStatusFile configuration.RepositoryId) change.Item
                        <> operation.ExpectedAncestry
                    then
                        invalidOp "Library materialized ancestry changed before filesystem effects."

                    let persisted =
                        readOperations configuration.GraceStatusFile configuration.RepositoryId
                        |> Array.find (fun value -> value.OperationId = operation.OperationId)

                    if serialize persisted <> serialize operation then
                        invalidOp "Library exact operation changed before filesystem effects."

                    requireTargetUnobstructed ()

                    requirePublicationParentsWith Directory.Exists File.GetAttributes configuration target

                revalidate ()

                /// Allows rename source removal only when changed positive bytes already have an exact accepted saved operation
                /// of this item, wherever a folder rename has moved it since capture.
                /// A file rename may remove changed source bytes only against their exact already-accepted pending content;
                /// an empty source is excluded input and is always preserved. Returns the source content it accepted, which
                /// is the only content the removal may then delete.
                let requireMovedSource () =
                    if
                        change.Item.Tombstone.IsNone
                        && change.Item.ItemKind = ItemKind.File
                        && priorPath <> targetRelative
                        && File.Exists(priorTarget)
                    then
                        let actual = LibraryFilesystem.fingerprint priorTarget

                        let materialized =
                            previous
                            |> Option.bind (fun item -> item.Content)
                            |> Option.map contentFingerprint

                        if FileInfo(priorTarget).Length = 0L then
                            invalidOp "Library rename preserves an excluded empty source."

                        if actual <> materialized then
                            let saved =
                                readOperations configuration.GraceStatusFile configuration.RepositoryId
                                |> Array.tryFind (fun pending ->
                                    isAcceptedSaveOf change.Item.ItemId actual pending
                                    && (pending.SourceObject
                                        |> Option.exists (fun reference ->
                                            use verified = LibraryFilesystem.openObject configuration reference
                                            true)))

                            match saved with
                            | None -> invalidOp "Moved Library source has no exact accepted saved content."
                            | Some saved ->
                                // Keep the verified shared object alive through the caller's removal effect.
                                let verified = LibraryFilesystem.openObject configuration saved.SourceObject.Value
                                retainedSourceObjects.Add(verified)
                                revalidate ()

                                let persisted =
                                    readOperations configuration.GraceStatusFile configuration.RepositoryId
                                    |> Array.find (fun pending -> pending.OperationId = saved.OperationId)

                                if
                                    serialize persisted <> serialize saved
                                    || LibraryFilesystem.fingerprint priorTarget <> actual
                                then
                                    invalidOp "Accepted Library source changed immediately before rename."

                        actual
                    else
                        None

                /// Verify both the pulled version and any original restored after a chained conflict Save.
                let verifiedContent (item: LibraryItemDto) =
                    task {
                        let! bytes = download item
                        let received = LibraryFilesystem.content bytes
                        let content = item.Content.Value

                        if
                            received.Blake3Hash <> content.Blake3Hash
                            || received.Sha256Hash <> content.Sha256Hash
                            || received.Size <> content.Size
                        then
                            invalidOp "Downloaded Library bytes do not match accepted content."

                        do! checkCatalog configuration correlationId expected
                        return bytes
                    }

                requireMovedSource () |> ignore

                // A saved target can change after preparation. Preserve it first, then refresh only the
                // filesystem precondition while retaining the original accepted result and exact edit base.
                if
                    change.Item.ItemKind = ItemKind.File
                    && operation.Prepared
                    && actual <> operation.ExpectedTarget
                    && actual <> expectedContent
                then
                    if not saved then
                        invalidOp "Library target changed after preparation without a durable saved source."

                    let refreshed = LibraryOperation.refreshTarget actual operation
                    updateOperation configuration.GraceStatusFile configuration.RepositoryId operation refreshed
                    operation <- refreshed
                    revalidate ()

                // On Windows, removing the old spelling after a case-only rename can delete the renamed file.
                // Keep both original spellings for the move and for replay.
                let differentPath = not (pathsEqual priorPath targetRelative)

                let caseOnly = change.Item.Tombstone.IsNone && priorPath <> targetRelative && not differentPath

                /// Exists and the fingerprint can match either spelling. Windows can also store some Unicode case
                /// pairs separately, so two entries mean an obstruction, never a completed rename.
                let hasAcceptedSpelling () =
                    let name = Path.GetFileName(target)

                    match
                        Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target))
                        |> Seq.map Path.GetFileName
                        |> Seq.filter (pathsEqual name)
                        |> Seq.truncate 2
                        |> Seq.toList
                    with
                    | [] -> false
                    | [ entry ] -> entry = name
                    | _ -> invalidOp "Both spellings of the incoming Library rename exist on disk."

                // A restart after the move but before completion already has the accepted spelling. A missing entry
                // still goes through the usual directory creation or verified content download below.
                if caseOnly && not (hasAcceptedSpelling ()) then
                    if change.Item.ItemKind = ItemKind.Directory && Directory.Exists(priorTarget) then
                        Directory.Move(priorTarget, target)
                    elif change.Item.ItemKind = ItemKind.File && File.Exists(priorTarget) then
                        File.Move(priorTarget, target, false)

                // #1143: a file an incoming delete would remove, but whose bytes are a captured save that hasn't
                // applied yet, stays where it is. The delete completes, and the save's own submit brings the item back.
                let mutable keptSave = None

                if change.Item.Tombstone.IsSome then
                    let materialized =
                        previous
                        |> Option.bind (fun item -> item.Content)
                        |> Option.map contentFingerprint

                    let current =
                        if File.Exists(priorTarget) then
                            LibraryFilesystem.fingerprint priorTarget
                        else
                            None

                    let captured =
                        (movedAway && current.IsSome)
                        || current.IsSome
                           && current <> materialized
                           && readOperations configuration.GraceStatusFile configuration.RepositoryId
                              |> Array.exists (fun pending ->
                                  savedHere pending priorPath
                                  && pending.SourceObject
                                     |> Option.exists (fun reference -> current = Some(LibraryOperation.fingerprint reference.Content)))

                    if captured then
                        keptSave <- current
                    elif File.Exists(priorTarget) then
                        if current <> materialized then
                            invalidOp "Library deletion would remove locally changed bytes."

                        // A save after that check is put back, not deleted.
                        if LibraryFilesystem.removeFile operation.OperationId priorTarget materialized configuration.RootDirectory then
                            invalidOp "Library deletion would remove locally changed bytes."
                    elif Directory.Exists(priorTarget) then
                        if keptFolder || movedAway then
                            keptSave <- Some "directory"
                        else
                            Directory.Delete(priorTarget, false)
                elif change.Item.ItemKind = ItemKind.Directory then
                    if differentPath && Directory.Exists(priorTarget) && Directory.Exists(target) then
                        invalidOp "Library directory move target is occupied."

                    if not (Directory.Exists(target)) then
                        if differentPath && Directory.Exists(priorTarget) then
                            Directory.Move(priorTarget, target)
                        else
                            Directory.CreateDirectory(target) |> ignore

                    // A live replacement can still own the source directory. Finish the child moves
                    // before completing the restore, while its incoming row still supports replay.
                    if previous |> Option.exists (fun old -> old.Tombstone.IsSome) then
                        finishConflictCopyMoves configuration

                    // Watch must compare a retained child at its new path before the next capture.
                    if differentPath then
                        let rows = retainedRenameRows items operations priorPath targetRelative

                        if rows.Length > 0 then
                            recordConflictCopyMove configuration.GraceStatusFile configuration.RepositoryId rows
                else
                    if LibraryFilesystem.fingerprint target <> expectedContent then
                        let! bytes = verifiedContent change.Item
                        let staged = Path.Combine(configuration.GraceDirectory, $"library-publish-{operation.OperationId:N}.tmp")

                        // A save after the last check is kept under the conflict-copy name, and capture syncs it.
                        LibraryFilesystem.publishAtomic
                            (fun () ->
                                revalidate ()
                                requireMovedSource () |> ignore)
                            operation.OperationId
                            staged
                            target
                            operation.ExpectedTarget
                            bytes
                            configuration.RootDirectory

                    if differentPath && File.Exists(priorTarget) then
                        let accepted = requireMovedSource ()

                        // A save to the old path after that check is put back, not deleted.
                        if LibraryFilesystem.removeFile operation.OperationId priorTarget accepted configuration.RootDirectory then
                            invalidOp "Accepted Library source changed immediately before rename."

                    if LibraryFilesystem.fingerprint target <> expectedContent then
                        invalidOp "Library final bytes do not match accepted content."

                    // A chained Save can edit a conflict copy while its bytes still occupy the original path.
                    // Restore the current original before completion makes those bytes look like a fresh edit.
                    match operation.Work with
                    | OperationWork.SavedFile({ Base = SavedBase.PendingSave(_, original); Object = saved }, _) when
                        original.ItemId <> change.Item.ItemId
                        && expectedContent = Some(LibraryOperation.fingerprint saved.Content)
                        ->
                        match items |> Array.tryFind (fun item -> item.ItemId = original.ItemId) with
                        | Some current when current.Tombstone.IsNone && current.Content.IsSome ->
                            // A parent rename can leave the saved SourcePath stale.
                            let currentRelative = itemPath items current
                            let path = fullPath configuration currentRelative

                            if
                                not (pathsEqual currentRelative targetRelative)
                                && Some(contentFingerprint current.Content.Value) <> expectedContent
                                && LibraryFilesystem.fingerprint path = expectedContent
                            then
                                let! bytes = verifiedContent current
                                let staged = Path.Combine(configuration.GraceDirectory, $"library-publish-{operation.OperationId:N}.tmp")

                                // publishAtomic checks the exact displaced bytes and keeps a racing edit.
                                LibraryFilesystem.publishAtomic
                                    (fun () ->
                                        revalidate ()
                                        requirePublicationParentsWith Directory.Exists File.GetAttributes configuration path)
                                    operation.OperationId
                                    staged
                                    path
                                    expectedContent
                                    bytes
                                    configuration.RootDirectory
                        | _ -> ()
                    | _ -> ()

                afterPublication ()
                do! checkCatalog configuration correlationId expected
                revalidate ()

                let finalExpected =
                    if change.Item.Tombstone.IsSome then keptSave
                    elif change.Item.ItemKind = ItemKind.Directory then Some "directory"
                    else expectedContent

                if
                    LibraryFilesystem.fingerprint target <> finalExpected
                    || (caseOnly && not (hasAcceptedSpelling ()))
                then
                    invalidOp "Library final filesystem state changed before atomic local completion."

                LibraryLocalState.complete configuration.GraceStatusFile expected operation
        }

    /// Reads the specified content revision from Grace.
    let private downloadContent configuration correlationId (item: LibraryItemDto) =
        task {
            let content = item.Content.Value
            let readParameters = scoped configuration correlationId (PrepareLibraryContentReadParameters())
            readParameters.ItemId <- item.ItemId
            readParameters.ContentVersionId <- content.ContentVersionId
            readParameters.ContentRevision <- item.ContentRevision.Value
            let! readResult = Libraries.PrepareContentRead readParameters
            let grant = value readResult
            let prefix = "/libraries/content/"

            if not (grant.DownloadPath.StartsWith(prefix, StringComparison.Ordinal)) then
                invalidOp "Library read descriptor has an unexpected route."

            let token = Uri.UnescapeDataString(grant.DownloadPath.Substring(prefix.Length))
            let! downloaded = Libraries.DownloadContent(token, correlationId)
            let bytes = value downloaded
            return bytes
        }

    /// Applies a pulled change using the repository catalog and content service.
    let internal applyChangeWithCancellation afterPublication cancellationToken configuration correlationId expected change =
        applyChangeUsing
            checkCatalog
            (downloadContent configuration correlationId)
            afterPublication
            cancellationToken
            configuration
            correlationId
            expected
            change

    /// Keeps the existing deterministic interruption seam for callers without a cancellation request.
    let internal applyChangeWith afterPublication configuration correlationId expected change =
        applyChangeWithCancellation afterPublication CancellationToken.None configuration correlationId expected change

    /// The most change pages one run pulls, across all its pulls. Each page asks the server for changes up to its latest
    /// commit, so on a busy repository a run could otherwise keep pulling, and keep holding the working-directory lease,
    /// indefinitely.
    [<Literal>]
    let internal MaximumPagesPerRun = 20

    /// Pulls contiguous changes, always from the applied cursor, so an interrupted or long-paused pull resumes exactly
    /// where local application stopped. An empty HasMore page remains incomplete and is retried by a later run, and so
    /// does a pull that uses up the run's remaining page budget; the run then reports catchingUp. Each page is charged
    /// to pagesLeft when it's requested, so a pull interrupted by an added Library still spends what it used. Returns
    /// whether the pull caught up.
    let private pull configuration correlationId (pagesLeft: int ref) (cancellationToken: CancellationToken) =
        task {
            let mutable continuePages = true
            let mutable caughtUp = false

            while continuePages && pagesLeft.Value > 0 do
                cancellationToken.ThrowIfCancellationRequested()
                let before = state configuration
                do! checkCatalog configuration correlationId before
                let parameters = scoped configuration correlationId (GetLibraryChangesParameters())
                parameters.AfterCursor <- before.AppliedCursor
                // Charged as the request goes out, so a catalog switch found just before it doesn't spend a page.
                pagesLeft.Value <- pagesLeft.Value - 1
                let! result = Libraries.GetChanges parameters

                let page =
                    match result with
                    | Error error when
                        error.Error = LibraryCursorError.AheadOfServer
                        || error.Error = LibraryCursorError.NotIssuedHere
                        ->
                        raise (LibrarySyncFailureException(error.Error, None, None, cursorMismatchNextStep))
                    | _ -> value result

                let mutable index = 0

                while index < page.Changes.Length do
                    do! applyChangeWithCancellation ignore cancellationToken configuration correlationId (state configuration) page.Changes[index]
                    index <- index + 1

                if (state configuration).AppliedCursor <> page.LastCursor then
                    invalidOp "Library page cursor does not describe completed local application."

                caughtUp <- not page.HasMore
                continuePages <- page.HasMore && page.Changes.Length > 0
                do! checkCatalog configuration correlationId (state configuration)

            return caughtUp
        }

    /// Records why a run stopped. A requested stop isn't a failure: it records nothing and leaves the state as it was.
    /// Any other failure is recorded with the operation being submitted, when there is one, and blocks the copy.
    let internal finishFailedRun (configuration: GraceConfiguration) (submitting: PendingOperation option) (cancellationToken: CancellationToken) (ex: exn) =
        if not (ex :? OperationCanceledException && cancellationToken.IsCancellationRequested) then
            try
                let path = submitting |> Option.map (fun operation -> operation.SourcePath)

                let operationId = submitting |> Option.map (fun operation -> operation.OperationId)

                describeFailure SyncFailureSource.Sync path operationId ex
                |> recordFailure configuration.GraceStatusFile configuration.RepositoryId
            with
            // The original failure is raised either way; a failed status write must not replace it.
            | _ ->
                ()

            setState configuration.GraceStatusFile (state configuration) "blocked"

    /// Takes the shared root lease and runs work only if proceed still holds for the copy's state under that lease, so a
    /// decision made under an earlier lease can't act on a copy that changed since. Returns None, having changed nothing
    /// and made no network call, when proceed no longer holds.
    let internal underLeaseWhen
        proceed
        (work: RepositoryState -> System.Threading.Tasks.Task<'T>)
        (configuration: GraceConfiguration)
        (cancellationToken: CancellationToken)
        =
        task {
            if not (OperatingSystem.IsWindows()) then
                invalidOp "Library synchronization requires Windows 11."

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                |> Result.defaultWith invalidOp

            use! held = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken
            do! initialize configuration.GraceStatusFile
            let original = state configuration
            requireActive original

            if proceed original then
                let! result = work original
                return Some result
            else
                return None
        }

    /// Runs submissions and pulls under the shared root lease. Rename needs the page budget result and Watch needs
    /// the locked paths from the last scan when nothing else remains.
    let private runCountedHeld (configuration: GraceConfiguration) correlationId cancellationToken (original: RepositoryState) =
        task {
            if original.Baseline.IsNone then
                setState configuration.GraceStatusFile original "catchingUp"

            // The local operation being submitted, so a failure without its own path still names what it affected.
            let submitting: PendingOperation option ref = ref None

            try
                do! adoptCatalogWith ignore (fun () -> catalog configuration correlationId) configuration

                if (state configuration).Baseline.IsSome then
                    do! LibraryBaseline.resumeWith ignore (baselineRemote configuration correlationId) configuration cancellationToken

                let mutable again = true
                let mutable caughtUp = false
                let mutable lastCapture = { Captured = false; DeferredName = false; LockedPaths = [] }
                let pagesLeft = ref MaximumPagesPerRun
                let mutable catalogSwitches = 0

                while again do
                    let mutable catalogAdded = false

                    try
                        cancellationToken.ThrowIfCancellationRequested()
                        // #1148: finish or record any conflict-copy move before capture looks at its paths.
                        finishConflictCopyMoves configuration
                        captureSaved configuration |> ignore
                        let before = state configuration
                        let pending = readOperations configuration.GraceStatusFile configuration.RepositoryId

                        let! submitted =
                            submitReady
                                cancellationToken
                                (fun operation ->
                                    task {
                                        submitting.Value <- Some operation
                                        let! received = submitLocal configuration correlationId operation
                                        submitting.Value <- None
                                        return received
                                    })
                                pending

                        cancellationToken.ThrowIfCancellationRequested()
                        let! completePull = pull configuration correlationId pagesLeft cancellationToken
                        caughtUp <- completePull

                        if completePull && (state configuration).Baseline.IsSome then
                            finishOnboarding configuration.GraceStatusFile (state configuration)

                        lastCapture <- captureSavedOutcome configuration

                        let remaining =
                            readOperations configuration.GraceStatusFile configuration.RepositoryId
                            |> Array.filter (fun operation -> not operation.Terminal)

                        again <-
                            completePull
                            && pagesLeft.Value > 0
                            && remaining.Length > 0
                            && (submitted
                                || lastCapture.Captured
                                || before.AppliedCursor <> (state configuration).AppliedCursor)
                    with
                    | SubmitRetainedChild ->
                        caughtUp <- false
                        again <- pagesLeft.Value > 0
                    | :? LibraryCatalogAddedException when catalogSwitches < MaximumCatalogSwitchesPerRun -> catalogAdded <- true

                    // A Library was added while this run was working. Everything done so far is durable and idempotent,
                    // so switch to the new catalog and go around again.
                    if catalogAdded then
                        catalogSwitches <- catalogSwitches + 1
                        submitting.Value <- None
                        do! adoptCatalogWith ignore (fun () -> catalog configuration correlationId) configuration

                let current = state configuration

                let pendingCount =
                    readOperations configuration.GraceStatusFile configuration.RepositoryId
                    |> Array.filter (fun operation -> not operation.Terminal)
                    |> Array.length

                // Only the last scan tells us which files still need another pass.
                setState
                    configuration.GraceStatusFile
                    current
                    (if caughtUp && pendingCount = 0 && not lastCapture.LeftForNextCapture then
                         "current"
                     else
                         "catchingUp")

                pruneClassified configuration.GraceStatusFile configuration.RepositoryId 128

                match lastCapture.LockedPaths with
                | [] -> recordSyncSuccess configuration.GraceStatusFile configuration.RepositoryId (getCurrentInstant().ToUnixTimeTicks())
                | first :: others ->
                    let message =
                        match others with
                        | [] -> "Grace couldn't read this file because another program has it locked."
                        | _ ->
                            "Grace couldn't read these locked files: "
                            + String.concat ", " lastCapture.LockedPaths

                    recordFailure
                        configuration.GraceStatusFile
                        configuration.RepositoryId
                        {
                            Source = SyncFailureSource.Sync
                            Message = message
                            Path = Some first
                            OperationId = None
                            NextStep = "Close the file in the other program. Grace will retry on the next Library sync."
                            AtUnixTicks = getCurrentInstant().ToUnixTimeTicks()
                        }

                let! current = status configuration
                return current, pagesLeft.Value = 0 && not caughtUp, watchRetryPaths caughtUp pendingCount lastCapture
            with ex ->
                finishFailedRun configuration submitting.Value cancellationToken ex
                return raise ex
        }

    /// Runs the normal sync under the shared root lease only if proceed still holds under that lease.
    let private runCountedWhen proceed (configuration: GraceConfiguration) correlationId cancellationToken =
        underLeaseWhen proceed (runCountedHeld configuration correlationId cancellationToken) configuration cancellationToken

    /// Runs an unconditional sync and retains the scheduling results for its caller.
    let private runCounted (configuration: GraceConfiguration) correlationId cancellationToken =
        task {
            let! result = runCountedWhen (fun _ -> true) configuration correlationId cancellationToken
            return result.Value
        }

    /// Runs finite pending submissions and ordered pulls under the existing shared root lease.
    let run configuration correlationId cancellationToken =
        task {
            let! current, _, _ = runCounted configuration correlationId cancellationToken
            return current
        }

    /// Match Watch's full observation paths. A racing pause skips the tick and leaves nothing to retry.
    let runFromWatch configuration correlationId cancellationToken =
        task {
            try
                let! _, _, locked = runCounted configuration correlationId cancellationToken

                return
                    locked
                    |> List.map (fun path -> Path.GetFullPath(path, configuration.RootDirectory))
            with :? LibraryPausedException ->
                return []
        }

    /// Enables or resumes populated-Library onboarding, then catches up through genuine accepted changes.
    let enable configuration correlationId cancellationToken =
        task {
            let! selected = enableParticipation configuration correlationId cancellationToken

            if (state configuration).Baseline.IsSome then
                return! run configuration correlationId cancellationToken
            else
                return selected
        }

    /// Commits a local setting without network access or draining retained operations.
    let internal changePause (configuration: GraceConfiguration) paused cancellationToken =
        task {
            if not (OperatingSystem.IsWindows()) then
                invalidOp "Library synchronization requires Windows 11."

            let scope =
                WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                |> Result.defaultWith invalidOp

            use! held = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken
            do! initialize configuration.GraceStatusFile
            let current = state configuration

            if current.Baseline.IsSome then
                invalidOp "Library pause and resume require completed onboarding."

            setPaused configuration.GraceStatusFile current paused
            return! status configuration
        }

    /// Pauses this participating copy after its existing root lease holder finishes or stops.
    let pause configuration cancellationToken = changePause configuration true cancellationToken

    /// Commits active participation before a finite run whose fresh lease read honors any newer pause.
    let resume configuration correlationId cancellationToken =
        task {
            let! _ = changePause configuration false cancellationToken
            return! run configuration correlationId cancellationToken
        }

    /// Persists an explicit rename before submission and resumes it through genuine ordered synchronization.
    /// `grace library rename <path> <new-name>` selects one clean nonempty materialized file in its existing parent. Keep
    /// the selected intent, generated operation ID, frozen namespace-only request and genuine receipt in the existing
    /// operation row. Acceptance applies through ordered pull; a definitive rejected unprepared rename retires and
    /// returns before pulling. When that rejection left the copy blocked, the next attempt runs the normal sync before
    /// selecting. Preserve saved-content rejection, exact prepared Watch classification and the four human/JSON outcomes
    /// (RenameOutcome). getCatalog reads the server catalog. sync runs the normal sync only if its proceed check still
    /// holds under the sync's own root lease, returning whether it used up its page budget, or None when it didn't run.
    let internal renameWith
        (getCatalog: unit -> System.Threading.Tasks.Task<LibraryCatalogDto>)
        (sync: (RepositoryState -> bool) -> System.Threading.Tasks.Task<bool option>)
        (configuration: GraceConfiguration)
        sourcePath
        newName
        cancellationToken
        =
        task {
            if not (OperatingSystem.IsWindows()) then
                invalidOp "Library rename requires Windows 11."

            let leftBlockedByRejection current =
                rejectedRenameLeftBlocked current (fun () -> readSyncFailure configuration.GraceStatusFile configuration.RepositoryId) (fun () ->
                    readOperations configuration.GraceStatusFile configuration.RepositoryId)

            // Selects under the root lease. When syncFirst allows it and a terminal rejected rename left this copy
            // blocked, it selects nothing, so the caller can run the normal sync outside the lease.
            let select syncFirst =
                task {
                    let scope =
                        WorkingDirectoryUpdateCoordination.Scope.create configuration.RepositoryId configuration.RootDirectory
                        |> Result.defaultWith invalidOp

                    use! held = WorkingDirectoryUpdateCoordination.Lease.acquire scope cancellationToken
                    do! initialize configuration.GraceStatusFile
                    let current = state configuration
                    requireActive current

                    if syncFirst && leftBlockedByRejection current then
                        return None
                    else
                        // Pick up any added Library first, so a rename right after an addition isn't refused.
                        do! adoptCatalogWith ignore getCatalog configuration
                        do! checkCatalogWith getCatalog configuration (state configuration)
                        return Some(selectRenameWith ignore configuration sourcePath newName)
                }

            let! first = select true

            let! selected =
                task {
                    match first with
                    | Some selected -> return selected
                    | None ->
                        // The normal sync clears the block and catches up, then the rename is selected with first-run
                        // checks, so a source that moved or went away is refused before anything is submitted. The sync
                        // checks again under its own lease; if something else changed the copy since, it doesn't run
                        // and selection proceeds as it would without this retry.
                        let! _ = sync leftBlockedByRejection
                        let! retried = select false
                        return retried.Value
                }

            if selected.Terminal then
                return renameResult selected None
            else
                let! reason, outOfPages =
                    task {
                        try
                            let! ran = sync (fun _ -> true)
                            return None, ran.Value
                        with ex ->
                            return Some ex.Message, false
                    }

                let persisted =
                    readOperations configuration.GraceStatusFile configuration.RepositoryId
                    |> Array.find (fun operation -> operation.OperationId = selected.OperationId)

                // A run that used up its page budget while earlier changes were still arriving stopped before it reached
                // the rename. Nothing is obstructed; another run continues.
                let reason =
                    match reason with
                    | None when outOfPages && persisted.Accepted.IsSome && not persisted.Terminal -> Some renameCatchingUpDiagnostic
                    | _ -> reason

                return renameResult persisted reason
        }

    /// `grace library rename <path> <new-name>` through the server catalog and the normal sync. See renameWith.
    let rename (configuration: GraceConfiguration) correlationId sourcePath newName cancellationToken =
        renameWith
            (fun () -> catalog configuration correlationId)
            (fun proceed ->
                task {
                    let! ran = runCountedWhen proceed configuration correlationId cancellationToken

                    return ran |> Option.map (fun (_, exhausted, _) -> exhausted)
                })
            configuration
            sourcePath
            newName
            cancellationToken
