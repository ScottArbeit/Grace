namespace Grace.Actors

open Azure.Storage.Blobs
open Azure.Storage.Blobs.Specialized
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Events
open Grace.Types.PromotionSetConflictModel
open Grace.Types.PromotionSet
open Grace.Types.Queue
open Grace.Types.Reference
open Grace.Types.Reminder
open Grace.Types.Common
open Grace.Types.Validation
open Grace.Types.Visibility
open Grace.Types.Webhooks
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Threading.Tasks

/// A process instance is never reused. An attempt identifies one coordinator, including direct Handle calls.
type RecomputeIdentity = { ProcessId: Guid; AttemptId: Guid }

/// Track coordinator lifetimes independently of caller timeouts and Orleans activation lifetimes.
module internal RecomputeCompletion =
    /// The subscriber must leave this refusal unsettled for delivery after shutdown.
    [<Literal>]
    let Stopping = "Grace Server is stopping."

    /// Release one admission exactly once, after the coordinator's final save attempt.
    type Reservation(identity: RecomputeIdentity, release: unit -> unit) =
        let once = lazy (release ())
        member _.ProcessId = identity.ProcessId
        member _.AttemptId = identity.AttemptId
        member _.Identity = identity
        member _.Dispose() = once.Force()

        interface IDisposable with
            member this.Dispose() = this.Dispose()

    /// Closing and admitting share a lock so an empty snapshot cannot race a new coordinator.
    type Registry() =
        let gate = obj ()
        let instance = Guid.NewGuid()
        let drained = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable closed = false
        let active = System.Collections.Generic.HashSet<Guid>()

        /// Signal only after closing, even if the registry was idle earlier.
        let signal () =
            if closed && active.Count = 0 then
                drained.TrySetResult(()) |> ignore

        /// A diagnostic snapshot only. An empty registry does not establish completion until closed.
        member _.ActiveCount = lock gate (fun () -> active.Count)

        /// A process match without the exact live reservation is insufficient.
        member _.Running(identity: RecomputeIdentity) = lock gate (fun () -> identity.ProcessId = instance && active.Contains identity.AttemptId)

        /// Reserve before any RecomputeStarted write.
        member _.TryEnter() =
            lock gate (fun () ->
                if closed then
                    Option.None
                else
                    let attempt = Guid.NewGuid()
                    active.Add attempt |> ignore

                    let release () =
                        lock gate (fun () ->
                            active.Remove attempt |> ignore
                            signal ())

                    Some(new Reservation({ ProcessId = instance; AttemptId = attempt }, release)))

        /// Reject future coordinators, including requests queued before shutdown.
        member _.Close() =
            lock gate (fun () ->
                closed <- true
                signal ())

        /// Cancellation stops the wait without certifying unfinished work.
        member this.Complete(save: Guid -> Task, token: System.Threading.CancellationToken) =
            task {
                this.Close()
                do! drained.Task.WaitAsync(token)
                token.ThrowIfCancellationRequested()
                do! save instance
            }

    /// One registry for the entire Grace Server process, never per activation.
    let registry = Registry()

    /// Fail closed until the server binds its deployment-scoped reader.
    let mutable confirmed: Guid -> Task<bool> = fun _ -> Task.FromResult false

    /// A missing or malformed identity never authorizes a lookup or restart.
    let inspect (owner: Registry) (lookup: Guid -> Task<bool>) (identity: RecomputeIdentity option) =
        task {
            let unknown = { RecomputeStatus = RecomputeStatus.Unconfirmed; RestartAttemptId = System.Text.Json.Serialization.Skippable.Skip }

            match identity with
            | Some id when owner.Running id -> return { unknown with RecomputeStatus = RecomputeStatus.Running }
            | Some id when id.ProcessId <> Guid.Empty && id.AttemptId <> Guid.Empty ->
                try
                    let! complete = lookup id.ProcessId

                    if complete then
                        return
                            { RecomputeStatus = RecomputeStatus.Restartable; RestartAttemptId = System.Text.Json.Serialization.Skippable.Include id.AttemptId }
                    else
                        return unknown
                with _ ->
                    return unknown
            | _ -> return unknown
        }

    /// Exact format shared by the create-only writer and the bounded reader.
    type Receipt(scope: string, instance: Guid) =
        let name = $"recompute-completion/v1/{scope}/{instance:N}.json"

        let body =
            System.Text.Json.JsonSerializer.Serialize(
                {| schemaVersion = 1; deploymentScope = scope; processInstanceId = instance; recomputeExecutionEnded = true |}
            )

        /// Only the expected bytes for this deployment and process are positive evidence.
        member _.Exists(read: string -> Task<string option>) =
            task {
                try
                    let! actual = read name
                    return actual = Some body
                with _ ->
                    return false
            }

        /// A duplicate create or lost response needs one exact readback. Never overwrite an existing record.
        member this.Confirm(create: string -> string -> Task, read) =
            task {
                try
                    do! create name body
                    return true
                with _ ->
                    return! this.Exists read
            }

/// Groups Orleans actor helpers for promotion set keys, proxies, state, or workflow transitions.
module PromotionSet =

    /// Apply must stop before ApplyStarted if the Repository cannot supply its policies.
    [<Literal>]
    let PoliciesUnavailable = "Approval policies could not be read. Please retry."

    /// The server returns this conflict only after checking the caller's visibility.
    [<Literal>]
    let OperationInProgress = "A Recompute or Apply is already in progress for this PromotionSet."

    /// A delayed query can still return an earlier Assign. Compute and Apply need both values from the same visible Promotion.
    let internal selectCurrentPromotion
        (workflow: PromotionSetDto)
        (found: ReferenceDto)
        (slot: ReferenceDto)
        (readReference: ReferenceId -> Task<ReferenceDto>)
        =
        task {
            if
                slot.ReferenceId <> ReferenceId.Empty
                && (found.ReferenceId = ReferenceId.Empty || isNewerReference slot found)
            then
                // The Branch copy can predate a deletion or a change in visibility.
                let! current = readReference slot.ReferenceId

                if
                    current.ReferenceId = slot.ReferenceId
                    && current.RepositoryId = workflow.RepositoryId
                    && current.BranchId = workflow.TargetBranchId
                    && current.ReferenceType = ReferenceType.Promotion
                    && isNotDeletedReference current
                    && terminalPromotionVisibleToPromotionSet workflow current
                then
                    return Some(current.ReferenceId, current.DirectoryId, current.CreatedAt)
                else
                    return Option.None
            else
                return Some(found.ReferenceId, found.DirectoryId, found.CreatedAt)
        }

    /// Re-read a newer installed Promotion and verify its set committed before using its root.
    let private selectInstalledPromotion (promotionSetDto: PromotionSetDto) correlationId found slot (usable: ReferenceDto -> Task<bool>) =
        selectCurrentPromotion promotionSetDto found slot (fun id ->
            task {
                let reference = Reference.CreateActorProxy id promotionSetDto.RepositoryId correlationId
                let! current = reference.Get correlationId
                let! confirmed = usable current
                return if confirmed then current else ReferenceDto.Default
            })

    /// The root a PromotionSet builds on when its receiving Branch has no Promotion of its own.
    let private inheritedRoot (branchDto: Grace.Types.Branch.BranchDto) =
        if branchDto.BasedOn.ReferenceId <> ReferenceId.Empty then
            branchDto.BasedOn.DirectoryId
        else
            branchDto.LatestReference.DirectoryId

    /// Reads the Promotion this PromotionSet must be computed against, with its root and creation time. None means the
    /// installed Promotion can't be used by this set. A public set builds only on the Branch's current Promotion, which
    /// its publication record decides (Decision 34R2A). A private contributor-owned set can also build on its creator's
    /// newer private Promotions, which only the query finds. With `publicOnly`, as for a set that was applied before and
    /// now recomputes for a stale Reveal (Decision 25A), a private set builds only on the Branch's current Promotion too.
    let private readCurrentTerminalPromotion (publicOnly: bool) (promotionSetDto: PromotionSetDto) correlationId =
        task {
            let repositoryId = promotionSetDto.RepositoryId
            let branchId = promotionSetDto.TargetBranchId
            let outcome = Grace.Actors.Branch.readPromotionSetOutcome repositoryId correlationId

            let usable reference =
                if
                    isNotDeletedReference reference
                    && terminalPromotionVisibleToPromotionSet promotionSetDto reference
                then
                    Grace.Actors.Branch.isProjectablePromotion outcome reference
                else
                    Task.FromResult false

            let! queried =
                if publicOnly || promotionSetDto.Visibility = ResourceVisibility.Public then
                    Task.FromResult Option.None
                else
                    findLatestPromotion (findNewestQualifyingReferenceWithAsync usable) repositoryId branchId

            let branch = Branch.CreateActorProxy branchId repositoryId correlationId
            let! slot = branch.GetLatestPromotion correlationId

            if queried.IsNone && slot.ReferenceId = ReferenceId.Empty then
                let! dto = branch.Get correlationId

                if dto.LatestPromotion.ReferenceId = ReferenceId.Empty then
                    return Some(ReferenceId.Empty, inheritedRoot dto, Instant.MinValue)
                else
                    return! selectInstalledPromotion promotionSetDto correlationId ReferenceDto.Default dto.LatestPromotion usable
            else
                return! selectInstalledPromotion promotionSetDto correlationId (Option.defaultValue ReferenceDto.Default queried) slot usable
        }

    /// Reports whether the steps were computed against this Promotion. With no installed Promotion, the first step must
    /// also have been computed against the inherited root.
    let internal stepsMatchBase (promotionSetDto: PromotionSetDto) (id: ReferenceId) (root: DirectoryVersionId) =
        promotionSetDto.ComputedAgainstParentTerminalPromotionReferenceId = Some id
        && (id <> ReferenceId.Empty
            || (promotionSetDto.Steps
                |> List.sortBy (fun s -> s.Order)
                |> List.tryHead
                |> Option.forall (fun step -> step.ComputedAgainstBaseDirectoryVersionId = root)))

    /// Reports whether Apply would have to recompute these steps because the receiving Branch has moved. None means there
    /// is no answer: the set was applied or deleted, its latest computation didn't succeed, its last save has an unknown
    /// outcome, or its installed Promotion can't be used. A failed or blocked computation keeps the earlier steps, but the
    /// saved Promotion can belong to the attempt that failed.
    ///
    /// The Branch grain already keeps the Promotion that most sets build on, so this usually reads only memory. A private
    /// contributor-owned set can also build on its creator's private Promotions. The Branch doesn't keep those that came
    /// from a PromotionSet, so that set needs the same query as Apply.
    let internal readStepsOutOfDate (promotionSetDto: PromotionSetDto) correlationId =
        task {
            let hasComputedSteps =
                promotionSetDto.StepsComputationStatus = StepsComputationStatus.Computed
                && promotionSetDto.ComputedAgainstParentTerminalPromotionReferenceId.IsSome
                && promotionSetDto.Status <> PromotionSetStatus.Succeeded
                && promotionSetDto.DeletedAt.IsNone

            // An old notification may have replaced the Succeeded status. The outcome comes from the Applied event, and
            // reading it doesn't wait for a running Apply.
            let! outcome =
                if hasComputedSteps then
                    (Grace.Actors.Extensions.ActorProxy.PromotionSet.CreateActorProxy promotionSetDto.PromotionSetId promotionSetDto.RepositoryId correlationId)
                        .GetOutcome
                        correlationId
                else
                    Task.FromResult Option.None

            match outcome with
            | Some({ AppliedReferenceId = Option.None } as unapplied) when
                promotionSetDto.Visibility = ResourceVisibility.Private
                && promotionSetDto.Ownership = ResourceOwnership.ContributorOwned
                ->
                // A set reopened after a stale Reveal builds only on the current public Promotion, as Apply does.
                let! current = readCurrentTerminalPromotion unapplied.EverApplied promotionSetDto correlationId

                return
                    current
                    |> Option.map (fun (id, root, _) -> not (stepsMatchBase promotionSetDto id root))
            | Some { AppliedReferenceId = Option.None } ->
                let! branchDto = (Branch.CreateActorProxy promotionSetDto.TargetBranchId promotionSetDto.RepositoryId correlationId).Get correlationId
                let latest = branchDto.LatestPromotion

                // A Branch can install a direct private Promotion that Apply doesn't let this set build on.
                if
                    latest.ReferenceId <> ReferenceId.Empty
                    && not (terminalPromotionVisibleToPromotionSet promotionSetDto latest)
                then
                    return Option.None
                else
                    return Some(not (stepsMatchBase promotionSetDto latest.ReferenceId (inheritedRoot branchDto)))
            | _ -> return Option.None
        }

    /// Immutable inputs to the failed comparison. Earlier successful steps may have advanced the accumulated root.
    type BlockedInputs = { Base: DirectoryVersionId; Accumulated: DirectoryVersionId; Incoming: DirectoryVersionId }

    /// The total includes every detected conflict, even when no path fits in the stored sample.
    type BlockedDetails =
        { StepId: PromotionSetStepId; Paths: RelativePath list; TotalCount: int; Inputs: System.Text.Json.Serialization.Skippable<BlockedInputs> }

    /// Keep a prefix of the detection order. Cosmos stores compact UTF-8 JSON, including array delimiters,
    /// quotes, escapes and commas. Stop at the first path that would exceed either budget.
    let private blockedPaths (paths: seq<RelativePath>) =
        let mutable remaining = 16 * 1024 - 2

        paths
        |> Seq.truncate 100
        |> Seq.takeWhile (fun path ->
            let overhead = if remaining = 16 * 1024 - 2 then 2 else 3

            if path.Length + overhead > remaining then
                false
            else
                let encoded = System.Text.Json.JsonEncodedText.Encode(path, Grace.Shared.Constants.JsonSerializerOptions.Encoder)

                remaining <- remaining - overhead - encoded.EncodedUtf8Bytes.Length

                remaining >= 0)
        |> Seq.toList

    /// Keep the existing event fields at the document root so histories without details still replay.
    [<RequireQualifiedAccess>]
    type StoredPromotionSetEvent =
        {
            Event: PromotionSetEventType
            Metadata: EventMetadata
            BlockedDetails: System.Text.Json.Serialization.Skippable<BlockedDetails>
            RecomputeIdentity: System.Text.Json.Serialization.Skippable<RecomputeIdentity>
        }

        /// Only the original event crosses the actor boundary, including publication and history reads.
        member this.ToEvent() : PromotionSetEvent = { Event = this.Event; Metadata = this.Metadata }

    type private RecomputeFailure =
        | Blocked of reason: PromotionSetBlockedReason * artifactId: ArtifactId option * details: BlockedDetails
        | ReviewNotSaved
        | Failed of reason: string

    /// Check the total time once before starting a step. An expired budget must skip even the first Reference read.
    let internal hydrateWithinRecomputeBudget
        (elapsedMilliseconds: int64)
        (limitMilliseconds: int)
        (correlationId: CorrelationId)
        (hydrate: unit -> Task<Result<PromotionSetStep, GraceError>>)
        =
        if elapsedMilliseconds > int64 limitMilliseconds then
            let reason = $"Recompute exceeded total time budget ({elapsedMilliseconds} ms > {limitMilliseconds} ms)."
            Task.FromResult(Error(GraceError.Create reason correlationId))
        else
            hydrate ()

    type private DirectorySnapshot = { DirectoriesByPath: Dictionary<RelativePath, DirectoryVersion>; FilesByPath: Dictionary<RelativePath, FileVersion> }

    /// Refuse duplicate slots before a dictionary can discard the first spelling.
    let private snapshotOf (directoryVersions: seq<DirectoryVersion>) =
        let directoriesByPath = Dictionary<RelativePath, DirectoryVersion>(StringComparer.OrdinalIgnoreCase)
        let filesByPath = Dictionary<RelativePath, FileVersion>(StringComparer.OrdinalIgnoreCase)

        for directoryVersion in directoryVersions do
            let path = normalizeFilePath directoryVersion.RelativePath

            if
                filesByPath.ContainsKey path
                || not (directoriesByPath.TryAdd(path, directoryVersion))
            then
                invalidOp "The snapshot contains colliding paths."

            for fileVersion in directoryVersion.Files do
                let filePath = normalizeFilePath fileVersion.RelativePath

                if
                    directoriesByPath.ContainsKey filePath
                    || not (filesByPath.TryAdd(filePath, fileVersion))
                then
                    invalidOp "The snapshot contains colliding paths."

        { DirectoriesByPath = directoriesByPath; FilesByPath = filesByPath }

    /// Builds the snapshot that loading `rootDirectoryVersionId` would return, following child IDs through DirectoryVersions
    /// already in memory. Returns None when any of them is missing, so an incomplete tree is loaded again instead of reused.
    let private tryBuildSnapshot (known: Dictionary<DirectoryVersionId, DirectoryVersion>) (rootDirectoryVersionId: DirectoryVersionId) =
        let tree = ResizeArray<DirectoryVersion>()
        let pending = Stack<DirectoryVersionId>([ rootDirectoryVersionId ])
        let mutable complete = true

        while complete && pending.Count > 0 do
            match known.TryGetValue(pending.Pop()) with
            | true, directoryVersion ->
                tree.Add directoryVersion

                for childDirectoryVersionId in directoryVersion.Directories do
                    pending.Push childDirectoryVersionId
            | _ -> complete <- false

        if complete then tree |> snapshotOf |> Some else Option.None

    /// Replaces everything in `treesInMemory` with the trees under `roots`, built from the `known` DirectoryVersions.
    let private keepTrees (treesInMemory: Dictionary<DirectoryVersionId, DirectorySnapshot>) (known: seq<DirectoryVersion>) roots =
        let knownById = Dictionary<DirectoryVersionId, DirectoryVersion>()

        for directoryVersion in known do
            knownById[directoryVersion.DirectoryVersionId] <- directoryVersion

        treesInMemory.Clear()

        for root in roots do
            tryBuildSnapshot knownById root
            |> Option.iter (fun snapshot -> treesInMemory[root] <- snapshot)

    /// Check the entire assembled tree, including reused directories, before the first actor create.
    let internal createForCheckedTree correlationId directories files (create: unit -> Task<GraceError option>) =
        match Seq.append directories files |> tryFindRepositoryPathCollision with
        | Option.Some message -> Task.FromResult(Option.Some(GraceError.Create message correlationId))
        | Option.None -> create ()

    /// Defines the contract for internal.
    type internal ComputedDirectoryMetadata = { DirectoryVersionId: DirectoryVersionId; Sha256Hash: Sha256Hash; Blake3Hash: Blake3Hash; Size: int64 }

    /// Coordinates local directory version for promotion hash logic for the PromotionSet actor.
    let internal localDirectoryVersionForPromotionHash ownerId organizationId repositoryId relativePath metadata lastWriteTimeUtc =
        LocalDirectoryVersion.CreateWithHashes
            metadata.DirectoryVersionId
            ownerId
            organizationId
            repositoryId
            relativePath
            metadata.Sha256Hash
            metadata.Blake3Hash
            (List<DirectoryVersionId>())
            (List<LocalFileVersion>())
            metadata.Size
            lastWriteTimeUtc

    /// A spelling change is significant even if both content hashes match.
    let internal fileVersionEquivalent (left: FileVersion option) (right: FileVersion option) =
        match left, right with
        | Option.None, Option.None -> true
        | Option.Some leftFile, Option.Some rightFile ->
            let leftBlake3Hash = string leftFile.Blake3Hash
            let rightBlake3Hash = string rightFile.Blake3Hash

            leftFile.RelativePath = rightFile.RelativePath
            && leftFile.Sha256Hash = rightFile.Sha256Hash
            && (String.IsNullOrWhiteSpace leftBlake3Hash
                || String.IsNullOrWhiteSpace rightBlake3Hash
                || leftFile.Blake3Hash = rightFile.Blake3Hash)
        | _ -> false

    /// The one answer for a pointer that does not name a live Promotion in the PromotionSet's Repository. A missing
    /// Reference, one in another Repository, a deleted one, another Reference type, and a pointer whose Branch or root
    /// differs from the Reference all get it, so the answer reveals nothing about a Reference the pointer doesn't match.
    [<Literal>]
    let InputPromotionNotFoundMessage = "The PromotionPointer does not identify a Promotion in this Repository."

    /// The answer for a genuine input Promotion whose BasedOn link is missing or does not resolve to a live Promotion in
    /// this Repository. Without its base, the Promotion's own change can't be computed.
    [<Literal>]
    let InputPromotionBaseUnverifiableMessage = "The base of this Promotion cannot be verified, so its change cannot be computed."

    /// Checks that `referenceDto`, read for `pointer`, is a live Promotion in `repositoryId` whose Branch and root match
    /// the pointer. Returns the Promotion's BasedOn Reference ID, which is empty when the Promotion has none.
    let internal validateInputPromotion (repositoryId: RepositoryId) (pointer: PromotionPointer) (referenceDto: ReferenceDto) =
        if
            referenceDto.ReferenceId <> pointer.ReferenceId
            || referenceDto.RepositoryId <> repositoryId
            || referenceDto.DeletedAt.IsSome
            || referenceDto.ReferenceType <> ReferenceType.Promotion
            || referenceDto.BranchId <> pointer.BranchId
            || referenceDto.DirectoryId <> pointer.DirectoryVersionId
            || referenceDto.DirectoryId = DirectoryVersionId.Empty
        then
            Error InputPromotionNotFoundMessage
        else
            referenceDto.Links
            |> Seq.tryPick (fun link ->
                match link with
                | ReferenceLinkType.BasedOn referenceId -> Option.Some referenceId
                | _ -> Option.None)
            |> Option.defaultValue ReferenceId.Empty
            |> Ok

    /// Returns the root of `basedOnReferenceDto`, read for `basedOnReferenceId`, when it is a live Promotion in
    /// `repositoryId`; otherwise returns the empty DirectoryVersionId, which means the base can't be verified.
    let internal verifiedBaseDirectoryVersionId (repositoryId: RepositoryId) (basedOnReferenceId: ReferenceId) (basedOnReferenceDto: ReferenceDto) =
        if
            basedOnReferenceId <> ReferenceId.Empty
            && basedOnReferenceDto.ReferenceId = basedOnReferenceId
            && basedOnReferenceDto.RepositoryId = repositoryId
            && basedOnReferenceDto.DeletedAt.IsNone
            && basedOnReferenceDto.ReferenceType = ReferenceType.Promotion
        then
            basedOnReferenceDto.DirectoryId
        else
            DirectoryVersionId.Empty

    /// Builds the FileVersion for override content and the payload to store for it. Both describe exactly the bytes supplied.
    /// The bytes decide IsBinary by the same check the CLI uses, because Watch refuses a file whose flag disagrees with its bytes.
    /// Text is stored as gzip and binary content is stored as is, which is what every reader expects.
    let internal prepareOverrideContent (filePath: RelativePath) (content: byte array) =
        task {
            use contentStream = new MemoryStream(content)
            let! sha256Hash, blake3Hash = computeHashesForFile contentStream filePath
            let! isBinary = isBinaryFile contentStream
            let fileVersion = FileVersion.CreateWithHashes filePath sha256Hash blake3Hash String.Empty isBinary content.LongLength

            if isBinary then
                return fileVersion, content
            else
                use compressed = new MemoryStream()
                use gzipStream = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen = true)
                gzipStream.Write(content, 0, content.Length)
                gzipStream.Dispose()
                return fileVersion, compressed.ToArray()
        }

    type internal StepConflictFile =
        {
            ParentConflict: bool
            FilePath: RelativePath
            BaseFile: FileVersion option
            OursFile: FileVersion option
            TheirsFile: FileVersion option
            IsBinary: bool
        }

    /// Only the Artifact uses this representation. A reviewer receives the original text.
    [<RequireQualifiedAccess>]
    type internal PackedProposal =
        | Text of utf8Length: int * sha256: string * brotli: byte array
        | Delete

    /// Store one independent copy of the model's answer, including its exact whitespace.
    let internal packProposal =
        function
        | ConflictProposal.Delete -> PackedProposal.Delete
        | ConflictProposal.Text content ->
            let bytes = UTF8Encoding(false, true).GetBytes content
            use stream = new MemoryStream()
            use writer = new BrotliStream(stream, CompressionLevel.Optimal, true)
            writer.Write(bytes, 0, bytes.Length)
            writer.Close()
            PackedProposal.Text(bytes.Length, Convert.ToHexString(SHA256.HashData bytes), stream.ToArray())

    /// Reject an incomplete or damaged answer before offering or replaying any of it.
    let internal unpackProposal =
        function
        | PackedProposal.Delete -> ConflictProposal.Delete
        | PackedProposal.Text(length, hash, data) ->
            use stream = new MemoryStream(data, false)
            use reader = new BrotliStream(stream, CompressionMode.Decompress)
            use decoded = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 16384
            let mutable count = reader.Read(buffer, 0, buffer.Length)

            while count > 0 do
                if decoded.Length + int64 count > int64 length then
                    invalidOp "Invalid proposal size."

                decoded.Write(buffer, 0, count)
                count <- reader.Read(buffer, 0, buffer.Length)

            let bytes = decoded.ToArray()

            if bytes.Length <> length || Convert.ToHexString(SHA256.HashData bytes) <> hash then
                invalidOp "Invalid proposal content."

            ConflictProposal.Text(UTF8Encoding(false, true).GetString bytes)

    /// Record the immutable identity without a storage URI or the source content.
    type internal ReportFile = { Path: RelativePath; Sha256: string; Blake3: string; Binary: bool }

    /// The final result is identified by the report's applied root and the per-path file, absent for deletion.
    type internal ReportAnalysis =
        {
            FilePath: RelativePath
            Base: ReportFile option
            Accumulated: ReportFile option
            Incoming: ReportFile option
            Result: ReportFile option
            ResolutionMethod: ConflictResolutionMethod
            ProposedResolution: ConflictResolutionOutcome option
            Packed: PackedProposal option
        }

    /// The report omits presentation hunks and never stores an uncompressed copy of the answer.
    let internal storeAnalysis (analysis: ConflictAnalysis) (conflict: StepConflictFile option) (result: FileVersion option) =
        let identity (version: FileVersion) =
            { Path = version.RelativePath; Sha256 = version.Sha256Hash; Blake3 = version.Blake3Hash; Binary = version.IsBinary }

        {
            FilePath = analysis.FilePath
            Base = conflict |> Option.bind (fun file -> file.BaseFile) |> Option.map identity
            Accumulated = conflict |> Option.bind (fun file -> file.OursFile) |> Option.map identity
            Incoming = conflict |> Option.bind (fun file -> file.TheirsFile) |> Option.map identity
            Result = Option.map identity result
            ResolutionMethod = analysis.ResolutionMethod
            ProposedResolution =
                analysis.ProposedResolution
                |> Option.map (fun value -> { value with Proposal = System.Text.Json.Serialization.Skippable.Skip })
            Packed =
                analysis.ProposedResolution
                |> Option.bind (fun value -> System.Text.Json.Serialization.Skippable.toOption value.Proposal)
                |> Option.map packProposal
        }

    /// Project version identities without loading file contents or invoking a resolution provider.
    let internal entryFor (file: StepConflictFile) : ConflictEntry =
        let hash = Option.map (fun (version: FileVersion) -> version.Sha256Hash)

        {
            RelativePath = file.FilePath
            Kind =
                match file.BaseFile, file.OursFile, file.TheirsFile with
                | Option.None, Option.None, Some _ -> "incoming addition"
                | Option.None, Some _, Option.None -> "accumulated addition"
                | Option.None, _, _ -> "add/add"
                | _, Option.None, _ -> "delete/modify"
                | _, _, Option.None -> "modify/delete"
                | _ -> "modify/modify"
            IsBinary = Some file.IsBinary
            BaseSha256 = hash file.BaseFile
            AccumulatedSha256 = hash file.OursFile
            AccumulatedPath = file.OursFile |> Option.map (fun version -> version.RelativePath)
            IncomingPath = file.TheirsFile |> Option.map (fun version -> version.RelativePath)
            IncomingSha256 = hash file.TheirsFile
            Proposed = Option.None
            Accepted = Option.None
            Analysis = Option.None
        }

    /// A stored path is part of the object address. A model or replacement cannot decide its spelling.
    let private needsVersion (file: StepConflictFile) =
        file.ParentConflict
        || match file.OursFile, file.TheirsFile with
           | Some ours, Some theirs -> ours.RelativePath <> theirs.RelativePath
           | _ -> false

    /// Visit all parent slots, including ancestors with no files of their own.
    let private parents (file: FileVersion) = Seq.unfold (fun path -> getParentPath path |> Option.map (fun parent -> parent, parent)) file.RelativePath

    /// A choice for one file can also decide the spelling of its siblings' parent.
    let private mixedParents (files: seq<FileVersion>) =
        let names = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        let mixed = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for file in files do
            for parent in parents file do
                match names.TryGetValue parent with
                | true, name when name <> parent -> mixed.Add parent |> ignore
                | false, _ -> names.Add(parent, parent)
                | _ -> ()

        mixed

    /// Compute and inspect the same three-way plan before any content resolution or creation.
    let internal planFiles
        (b: Dictionary<RelativePath, FileVersion>)
        (o: Dictionary<RelativePath, FileVersion>)
        (t: Dictionary<RelativePath, FileVersion>)
        (decisions: ConflictResolutionDecision list)
        =
        let paths = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for snapshot in [ b; o; t ] do
            paths.UnionWith snapshot.Keys

        let selected = Dictionary<string, FileVersion>(StringComparer.OrdinalIgnoreCase)
        let conflicts = Dictionary<string, StepConflictFile>(StringComparer.OrdinalIgnoreCase)

        let lookup (snapshot: Dictionary<string, FileVersion>) path =
            match snapshot.TryGetValue path with
            | true, file -> Some file
            | _ -> Option.None

        let conflict path =
            let ours, theirs = lookup o path, lookup t path

            {
                ParentConflict = false
                FilePath =
                    (ours
                     |> Option.orElse theirs
                     |> Option.map (fun f -> f.RelativePath)
                     |> Option.defaultValue path)
                BaseFile = lookup b path
                OursFile = ours
                TheirsFile = theirs
                IsBinary = (ours |> Option.orElse theirs |> Option.exists (fun f -> f.IsBinary))
            }

        for path in paths do
            let original, ours, theirs = lookup b path, lookup o path, lookup t path

            let result =
                if fileVersionEquivalent original theirs || fileVersionEquivalent ours theirs then
                    ours
                elif fileVersionEquivalent original ours then
                    theirs
                else
                    conflicts.Add(path, conflict path)
                    Option.None

            result |> Option.iter (fun file -> selected.Add(path, file))

        let mixed =
            mixedParents (
                seq {
                    yield! selected.Values

                    for file in conflicts.Values do
                        yield! Option.toList file.OursFile
                        yield! Option.toList file.TheirsFile
                }
            )

        if mixed.Count > 0 then
            for path in conflicts.Keys |> Seq.toArray do
                let file = conflicts[path]

                if
                    [ file.OursFile; file.TheirsFile ]
                    |> List.exists (Option.exists (fun version -> parents version |> Seq.exists mixed.Contains))
                then
                    conflicts[path] <- { file with ParentConflict = true }

            for path in selected.Keys |> Seq.toArray do
                if parents selected[path] |> Seq.exists mixed.Contains then
                    conflicts.Add(path, { conflict path with ParentConflict = true })
                    selected.Remove path |> ignore

        let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let mutable invalid = false
        let mutable chose = false

        for decision in decisions do
            let key =
                if String.IsNullOrWhiteSpace decision.FilePath then
                    ""
                else
                    normalizeFilePath decision.FilePath

            if not (seen.Add key) then
                invalid <- true

            match System.Text.Json.Serialization.Skippable.toOption decision.SelectedVersion, conflicts.TryGetValue key with
            | Some side, (true, file) when decision.Accepted && decision.OverrideContentArtifactId.IsNone ->
                let version =
                    match side with
                    | ConflictVersion.Accumulated -> file.OursFile
                    | ConflictVersion.Incoming -> file.TheirsFile

                match version with
                | Some existing ->
                    selected.Add(key, existing)
                    conflicts.Remove key |> ignore
                    chose <- true
                | _ -> invalid <- true
            | Some _, _ -> invalid <- true
            | Option.None, (true, file) when needsVersion file -> invalid <- true
            | _ -> ()

        let remaining = ResizeArray(conflicts.Values |> Seq.sortBy (fun file -> file.FilePath))

        if
            invalid
            || (chose
                && (remaining |> Seq.exists needsVersion || (mixedParents selected.Values).Count > 0))
        then
            Error
                "Choose an existing version for each conflict with consistent parent spelling and no replacement content. If no combination works, align the spelling on the source Branch and submit a new Promotion."
        else
            Ok(selected, remaining)

    /// Traverse only ordinary reads. Recursive DirectoryVersion calls can populate a cache and schedule deletion.
    let private readInput repositoryId correlationId (token: Threading.CancellationToken) label root =
        task {
            let files = Dictionary<RelativePath, FileVersion>(StringComparer.OrdinalIgnoreCase)
            let directories = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            let pending = Stack<DirectoryVersionId>()
            let visited = HashSet<DirectoryVersionId>()

            if root <> DirectoryVersionId.Empty then
                pending.Push root

            let mutable failure = Option.None

            try
                while pending.Count > 0 && failure.IsNone do
                    token.ThrowIfCancellationRequested()
                    let id = pending.Pop()

                    let! dto = ((DirectoryVersion.CreateActorProxy id repositoryId correlationId).Get correlationId).WaitAsync(token)

                    let version = dto.DirectoryVersion

                    if
                        id = DirectoryVersionId.Empty
                        || version.DirectoryVersionId <> id
                        || version.RepositoryId <> repositoryId
                        || dto.DeletedAt.IsSome
                        || not (visited.Add id)
                    then
                        failure <- Some $"The {label} DirectoryVersion or a descendant is unavailable."
                    else
                        for child in Seq.rev version.Directories do
                            pending.Push child

                        let path = normalizeFilePath version.RelativePath

                        if files.ContainsKey path || not (directories.Add path) then
                            failure <- Some "The input contains colliding paths."

                        for file in version.Files do
                            let filePath = normalizeFilePath file.RelativePath

                            if directories.Contains filePath || not (files.TryAdd(filePath, file)) then
                                failure <- Some "The input contains colliding paths."
            with _ ->
                failure <- Some $"Could not read the {label} DirectoryVersion."

            return
                match failure with
                | Some reason -> Error reason
                | _ -> Ok files
        }

    /// Compare exactly the original three snapshots in the same order and with the same equivalence as computation.
    let private reconstruct repositoryId correlationId token (inputs: BlockedInputs) =
        task {
            let read = readInput repositoryId correlationId token
            let! original = read "base" inputs.Base
            let! accumulated = read "accumulated" inputs.Accumulated
            let! incoming = read "incoming" inputs.Incoming

            match original, accumulated, incoming with
            | Ok b, Ok o, Ok t ->
                return
                    planFiles b o t []
                    |> Result.map (fun (_, conflicts) -> conflicts |> Seq.map entryFor |> Seq.toList)
            | _ ->
                return
                    Error(
                        [ original; accumulated; incoming ]
                        |> List.choose (function
                            | Error message -> Some message
                            | _ -> Option.None)
                        |> String.concat " "
                    )
        }

    /// The sample contains paths only. Unknown metadata must remain distinguishable from a deletion.
    let private sampleEntry path : ConflictEntry =
        {
            RelativePath = path
            Kind = "Unknown"
            IsBinary = Option.None
            BaseSha256 = Option.None
            AccumulatedSha256 = Option.None
            AccumulatedPath = Option.None
            IncomingPath = Option.None
            IncomingSha256 = Option.None
            Proposed = Option.None
            Accepted = Option.None
            Analysis = Option.None
        }

    /// Names, in a Recompute's metadata, the terminal whose Reveal the receiving Branch refused as stale. Only that
    /// Recompute reopens the set that applied the terminal (Decision 25A); any other Recompute of an applied set still
    /// answers that it was already applied.
    [<Literal>]
    let StaleRevealReferenceId = "StaleRevealReferenceId"

    /// Names, in a reopening RecomputeStarted event's metadata, the applied terminal that the recompute supersedes.
    let private ReopensAppliedReferenceId = "ReopensAppliedReferenceId"

    /// Reads one property from event metadata, which older events may store without properties.
    let private metadataProperty (metadata: EventMetadata) key =
        if isNull metadata.Properties then
            Option.None
        else
            match metadata.Properties.TryGetValue key with
            | true, value -> Some value
            | _ -> Option.None

    /// Reports whether this event is the RecomputeStarted that reopened a privately applied set (Decision 25A).
    let private reopensAppliedSet (item: StoredPromotionSetEvent) =
        match item.Event with
        | PromotionSetEventType.RecomputeStarted _ -> (metadataProperty item.Metadata ReopensAppliedReferenceId).IsSome
        | _ -> false

    /// The terminal the set's latest Apply created, read from events because an old notification may have changed the
    /// status after Applied. An old recompute after Applied still leaves the set applied. Only the marked
    /// RecomputeStarted that reopens a privately applied set after a stale Reveal (Decision 25A) ends it; the Applied
    /// event stays in the history.
    let private appliedReference (events: seq<StoredPromotionSetEvent>) =
        events
        |> Seq.rev
        |> Seq.tryPick (fun item ->
            match item.Event with
            | PromotionSetEventType.Applied id -> Some(Some id)
            | _ when reopensAppliedSet item -> Some Option.None
            | _ -> Option.None)
        |> Option.flatten

    /// Reports whether any Apply of this set ever finished. Such a set was accepted privately and now recomputes only
    /// against the Branch's current public Promotion (Decision 25A), never its own or its creator's private terminals.
    let private everApplied (events: seq<StoredPromotionSetEvent>) =
        events
        |> Seq.exists (fun item ->
            match item.Event with
            | PromotionSetEventType.Applied _ -> true
            | _ -> false)

    /// Only queue notifications can remove an applied set from the queue.
    let private shouldCleanUpQueue (metadata: EventMetadata) (id: PromotionSetId) (events: seq<StoredPromotionSetEvent>) =
        metadata.Principal = GraceSystemUser
        && metadata.Properties.TryGetValue("ActorId") = (true, string id)
        && (appliedReference events).IsSome

    /// Accept retries even with the original correlation. Notification cleanup still takes its own path.
    let private alreadyApplied (dto: PromotionSetDto) events command =
        match command with
        | PromotionSetCommand.Apply _
        | PromotionSetCommand.RecomputeStepsIfStale _ -> dto.Status = PromotionSetStatus.Succeeded || (appliedReference events).IsSome
        | _ -> false

    /// Inspection and resolution must select the same Blocked event even after repeated retries.
    let private latestBlock (events: seq<StoredPromotionSetEvent>) =
        events
        |> Seq.rev
        |> Seq.tryPick (fun item ->
            match item.Event with
            | PromotionSetEventType.Blocked(reason, artifact) -> Some(item, reason, artifact)
            | _ -> Option.None)

    /// A failed review write reopens the same report under a fresh command ID. Its payload still names its first block.
    let private reportBlockId (events: seq<StoredPromotionSetEvent>) artifactId fallback =
        events
        |> Seq.tryPick (fun item ->
            match item.Event with
            | PromotionSetEventType.Blocked(_, Some id) when id = artifactId -> Some item.Metadata.CorrelationId
            | _ -> Option.None)
        |> Option.defaultValue fallback

    /// Match inspection requests the same way the merge matches manual decisions.
    let private matchesPath requested actual =
        not (String.IsNullOrEmpty requested)
        && String.Equals(normalizeFilePath requested, normalizeFilePath actual, StringComparison.OrdinalIgnoreCase)

    /// Keep every reviewed proposal available if another conflict blocks this step again.
    let internal restoreProposals (outcomes: Dictionary<RelativePath, ConflictResolutionOutcome>) (entries: ConflictEntry list) =
        for entry in entries do
            match entry.Analysis |> Option.bind (fun analysis -> analysis.ProposedResolution) with
            | Some outcome when (System.Text.Json.Serialization.Skippable.toOption outcome.Proposal).IsSome -> outcomes[entry.RelativePath] <- outcome
            | _ -> ()

    /// Only a new suggestion needs a model. A reviewed file bypasses the automatic confidence threshold.
    let internal resolveProposal
        stepId
        path
        (reviewed: HashSet<RelativePath>)
        (outcomes: Dictionary<RelativePath, ConflictResolutionOutcome>)
        (files: Dictionary<RelativePath, 'file>)
        (suggest: unit -> Task<Result<ConflictResolutionOutcome, PromotionSetBlockedReason>>)
        (save: byte array -> Task<Result<'file, unit>>)
        =
        task {
            let accepted = reviewed.Contains path

            let! answer =
                if accepted then
                    match outcomes.TryGetValue path with
                    | true, outcome -> Task.FromResult(Ok { outcome with Accepted = Some true })
                    | _ -> Task.FromResult(Error(SavedProposalUnavailable stepId))
                else
                    suggest ()

            match answer with
            | Error reason -> return Error reason
            | Ok outcome ->
                match System.Text.Json.Serialization.Skippable.toOption outcome.Proposal with
                | Option.None
                | Some(ConflictProposal.Text null) -> return Error(SavedProposalUnavailable stepId)
                | Some proposal ->
                    outcomes[path] <- outcome

                    let! version =
                        task {
                            match proposal with
                            | ConflictProposal.Delete -> return Ok Option.None
                            | ConflictProposal.Text text ->
                                let! result = save (Encoding.UTF8.GetBytes text)
                                return Result.map Some result
                        }

                    match version with
                    | Error() ->
                        return
                            Error(
                                if accepted then
                                    SavedProposalWriteFailed stepId
                                else
                                    ModelResolutionFailed stepId
                            )
                    | Ok file ->
                        if accepted then
                            match file with
                            | Some value -> files[path] <- value
                            | Option.None -> files.Remove path |> ignore

                        return Ok(outcome, file)
        }

    /// Decision 34R1A: a stored ApplyStarted at the tail of a Running set with computed steps is an Apply that stopped
    /// before it recorded Applied or ApplyFailed. Returns that Apply's correlation. An interrupted Recompute leaves its
    /// steps Computing, so it never matches. A live Apply holds the grain's turn, so command validation never sees it, and
    /// a write with an unknown outcome retires the activation before the next request, which reloads the stored events.
    /// Later in that same turn the events may be stale, so a caller there must also check outcomeUnknown.
    let internal interruptedApply (events: seq<StoredPromotionSetEvent>) (dto: PromotionSetDto) =
        if
            dto.Status = PromotionSetStatus.Running
            && dto.StepsComputationStatus = StepsComputationStatus.Computed
        then
            match Seq.tryLast events with
            | Some { Event = PromotionSetEventType.ApplyStarted; Metadata = started } -> Some started.CorrelationId
            | _ -> Option.None
        else
            Option.None

    /// Reject stale or duplicate commands before applying any events.
    let internal validateCommandForState
        (existingEvents: seq<StoredPromotionSetEvent>)
        (currentPromotionSetDto: PromotionSetDto)
        (promotionSetCommand: PromotionSetCommand)
        (eventMetadata: EventMetadata)
        =
        let resumable =
            match promotionSetCommand with
            | PromotionSetCommand.Apply _ -> interruptedApply existingEvents currentPromotionSetDto
            | _ -> Option.None

        if alreadyApplied currentPromotionSetDto existingEvents promotionSetCommand then
            Ok promotionSetCommand
        elif
            // Only the unfinished Apply itself may repeat its correlation.
            resumable <> Some eventMetadata.CorrelationId
            && existingEvents
               |> Seq.exists (fun event -> event.Metadata.CorrelationId = eventMetadata.CorrelationId)
        then
            Error(GraceError.Create "Duplicate correlation ID for PromotionSet command." eventMetadata.CorrelationId)
        else
            match promotionSetCommand with
            | PromotionSetCommand.CreatePromotionSet _ when currentPromotionSetDto.PromotionSetId <> PromotionSetId.Empty ->
                Error(GraceError.Create "PromotionSet already exists." eventMetadata.CorrelationId)
            | PromotionSetCommand.CreatePromotionSet _ -> Ok promotionSetCommand
            | _ when currentPromotionSetDto.PromotionSetId = PromotionSetId.Empty ->
                Error(GraceError.Create "PromotionSet does not exist." eventMetadata.CorrelationId)
            | PromotionSetCommand.Apply _ when currentPromotionSetDto.Status = PromotionSetStatus.Running && resumable.IsNone ->
                Error(GraceError.Create "PromotionSet is already running." eventMetadata.CorrelationId)
            | PromotionSetCommand.RecomputeStepsIfStale _ when
                currentPromotionSetDto.StepsComputationStatus = StepsComputationStatus.Computing
                && not (shouldCleanUpQueue eventMetadata currentPromotionSetDto.PromotionSetId existingEvents)
                ->
                Error(GraceError.Create "PromotionSet steps are already computing." eventMetadata.CorrelationId)
            | PromotionSetCommand.ResolveConflicts _ when currentPromotionSetDto.Status <> PromotionSetStatus.Blocked ->
                Error(GraceError.Create "PromotionSet is not blocked for conflict review." eventMetadata.CorrelationId)
            | PromotionSetCommand.ResolveConflicts(stepId, blockedId, _) ->
                let matches =
                    latestBlock existingEvents
                    |> Option.exists (fun (item, _, _) ->
                        not (String.IsNullOrWhiteSpace blockedId)
                        && item.Metadata.CorrelationId = blockedId
                        && (item.BlockedDetails
                            |> System.Text.Json.Serialization.Skippable.toOption
                            |> Option.exists (fun details -> details.StepId = stepId)))

                if matches then
                    Ok promotionSetCommand
                else
                    Error(
                        GraceError.Create
                            $"Decisions do not match the current blocked step. Inspect conflicts again. Run grace promotion-set conflicts show --promotion-set {currentPromotionSetDto.PromotionSetId}"
                            eventMetadata.CorrelationId
                    )
            | PromotionSetCommand.UpdateInputPromotions _ when currentPromotionSetDto.Status = PromotionSetStatus.Succeeded ->
                Error(GraceError.Create "PromotionSet has already succeeded and cannot be edited." eventMetadata.CorrelationId)
            // InputPromotionsUpdated clears Computing before starting another Recompute.
            | PromotionSetCommand.UpdateInputPromotions _ when currentPromotionSetDto.StepsComputationStatus = StepsComputationStatus.Computing ->
                Error(GraceError.Create "PromotionSet steps are already computing." eventMetadata.CorrelationId)
            | _ -> Ok promotionSetCommand

    let private approvalSubject = "promotion"

    /// Coordinates canonical segment logic for the PromotionSet actor.
    let private canonicalSegment (value: string) =
        let segment = if isNull value then String.Empty else value
        $"{segment.Length}:{segment}"

    /// Coordinates canonical guid logic for the PromotionSet actor.
    let private canonicalGuid (value: Guid) = value.ToString("D").ToLowerInvariant()

    /// Coordinates canonical optional guid logic for the PromotionSet actor.
    let private canonicalOptionalGuid (value: Guid option) =
        match value with
        | Some guid -> canonicalGuid guid
        | Option.None -> String.Empty

    /// Coordinates canonical optional int logic for the PromotionSet actor.
    let private canonicalOptionalInt (value: int option) =
        match value with
        | Some attempt -> attempt.ToString(CultureInfo.InvariantCulture)
        | Option.None -> String.Empty

    /// Builds deterministic guid data needed by the PromotionSet actor.
    let private createDeterministicGuid (seed: string) =
        let seedBytes = Encoding.UTF8.GetBytes(seed)

        use hasher = SHA256.Create()
        let hash = hasher.ComputeHash(seedBytes)
        let guidBytes = hash[0..15]
        guidBytes[6] <- (guidBytes[6] &&& 0x0Fuy) ||| 0x50uy
        guidBytes[8] <- (guidBytes[8] &&& 0x3Fuy) ||| 0x80uy
        Guid(guidBytes)

    /// Until StepsUpdated saves the computed steps, the input command identifies the generation.
    /// Commands on this set reject duplicate correlation IDs. Order distinguishes repeated References.
    let private projectEvent (dto: PromotionSetDto) (stored: StoredPromotionSetEvent) =
        let projected = PromotionSetDto.UpdateDto (stored.ToEvent()) dto

        match stored.Event with
        | InputPromotionsUpdated _ ->
            let identify (step: PromotionSetStep) =
                let stepId =
                    [|
                        "grace.promotion-set.step.v1"
                        canonicalGuid dto.PromotionSetId
                        stored.Metadata.CorrelationId
                        step.Order.ToString(CultureInfo.InvariantCulture)
                        canonicalGuid step.OriginalPromotion.ReferenceId
                    |]
                    |> Array.map canonicalSegment
                    |> String.concat "|"
                    |> createDeterministicGuid

                { step with StepId = stepId }

            { projected with Steps = projected.Steps |> List.map identify }
        | _ -> projected

    /// Derives one stable promotion Reference identity from every varying immutable input owned by a PromotionSet step.
    let internal buildPromotionReferenceId (promotionSetId: PromotionSetId) (basedOn: Guid) (step: PromotionSetStep) (isTerminal: bool) =
        [|
            "grace.promotion-set.reference.v3"
            canonicalGuid basedOn
            canonicalGuid promotionSetId
            canonicalGuid step.StepId
            canonicalGuid step.AppliedDirectoryVersionId
            step.Order.ToString(CultureInfo.InvariantCulture)
            isTerminal.ToString().ToLowerInvariant()
        |]
        |> Array.map canonicalSegment
        |> String.concat "|"
        |> createDeterministicGuid

    /// Builds build generated approval request id data returned by the PromotionSet actor workflow.
    let internal buildGeneratedApprovalRequestId (request: ApprovalRequest) =
        let scope = if isNull (box request.Scope) then ApprovalScope.Default else request.Scope

        [|
            "grace.approval-request.generated.v1"
            canonicalGuid request.ApprovalPolicyId
            request.ApprovalPolicyVersion.ToString(CultureInfo.InvariantCulture)
            request.Subject
            canonicalGuid scope.OwnerId
            canonicalGuid scope.OrganizationId
            canonicalGuid scope.RepositoryId
            canonicalGuid scope.TargetBranchId
            canonicalOptionalGuid scope.PromotionSetId
            canonicalOptionalInt scope.StepsComputationAttempt
            request.RequiredResponder
        |]
        |> Array.map canonicalSegment
        |> String.concat "|"
        |> createDeterministicGuid

    /// Coordinates policy matches apply scope logic for the PromotionSet actor.
    let internal policyMatchesApplyScope (promotionSetDto: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) =
        policy.OwnerId = promotionSetDto.OwnerId
        && policy.OrganizationId = promotionSetDto.OrganizationId
        && policy.RepositoryId = promotionSetDto.RepositoryId
        && policy.TargetBranchId = promotionSetDto.TargetBranchId
        && String.Equals(policy.Subject, approvalSubject, StringComparison.OrdinalIgnoreCase)

    /// Coordinates policy is valid for apply logic for the PromotionSet actor.
    let internal policyIsValidForApply (policy: PromotionSetApprovalPolicySnapshot) =
        policy.ApprovalPolicyId <> Guid.Empty
        && policy.Version > 0
        && String.IsNullOrWhiteSpace policy.RequiredResponder |> not

    /// Coordinates scope matches policy logic for the PromotionSet actor.
    let internal scopeMatchesPolicy (promotionSetDto: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) =
        policyMatchesApplyScope promotionSetDto policy && policyIsValidForApply policy

    /// Coordinates invalid matching approval policy logic for the PromotionSet actor.
    let internal invalidMatchingApprovalPolicy (promotionSetDto: PromotionSetDto) (approvalPolicies: PromotionSetApprovalPolicySnapshot list) =
        approvalPolicies
        |> List.filter (policyMatchesApplyScope promotionSetDto)
        |> List.filter (policyIsValidForApply >> not)
        |> List.sortBy (fun policy -> policy.ApprovalPolicyId, policy.Version)
        |> List.tryHead

    /// Coordinates valid matching approval policies logic for the PromotionSet actor.
    let internal validMatchingApprovalPolicies (promotionSetDto: PromotionSetDto) (approvalPolicies: PromotionSetApprovalPolicySnapshot list) =
        approvalPolicies
        |> List.filter (scopeMatchesPolicy promotionSetDto)
        |> List.sortBy (fun policy -> policy.ApprovalPolicyId, policy.Version)

    /// Selects select approval policy data for the PromotionSet actor workflow.
    let internal selectApprovalPolicy (promotionSetDto: PromotionSetDto) (approvalPolicies: PromotionSetApprovalPolicySnapshot list) =
        validMatchingApprovalPolicies promotionSetDto approvalPolicies |> List.tryHead

    /// Wraps approval policy selection failure records exchanged by actor queries or projections.
    type ApprovalPolicySelectionFailure =
        | InvalidMatchingApprovalPolicy of PromotionSetApprovalPolicySnapshot
        | MultipleMatchingApprovalPolicies of PromotionSetApprovalPolicySnapshot list

    /// Selects select approval policy or invalid data for the PromotionSet actor workflow.
    let selectApprovalPolicyOrInvalid (promotionSetDto: PromotionSetDto) (approvalPolicies: PromotionSetApprovalPolicySnapshot list) =
        match invalidMatchingApprovalPolicy promotionSetDto approvalPolicies with
        | Option.Some invalidPolicy -> Error(InvalidMatchingApprovalPolicy invalidPolicy)
        | Option.None ->
            match validMatchingApprovalPolicies promotionSetDto approvalPolicies with
            | [] -> Ok Option.None
            | [ policy ] -> Ok(Option.Some policy)
            | matchingPolicies -> Error(MultipleMatchingApprovalPolicies matchingPolicies)

    let internal currentApprovalPoliciesForGate
        (resolver: IApprovalPolicySnapshotResolver option)
        (promotionSetDto: PromotionSetDto)
        (fallbackApprovalPolicies: PromotionSetApprovalPolicySnapshot list)
        correlationId
        =
        task {
            match resolver with
            | Option.Some policyResolver ->
                try
                    let! policies =
                        policyResolver.GetCurrentApprovalPoliciesForPromotionApply(
                            promotionSetDto.OwnerId,
                            promotionSetDto.OrganizationId,
                            promotionSetDto.RepositoryId,
                            promotionSetDto.TargetBranchId,
                            correlationId
                        )

                    return Ok policies
                with ex ->
                    loggerFactory
                        .CreateLogger("PromotionSet.Actor")
                        .LogWarning(
                            ex,
                            "Could not read approval policies for Repository {RepositoryId}. CorrelationId {CorrelationId}",
                            promotionSetDto.RepositoryId,
                            correlationId
                        )

                    return Error(GraceError.Create PoliciesUnavailable correlationId)
            | Option.None when fallbackApprovalPolicies.IsEmpty ->
                return Error(GraceError.Create "Approval policy resolver is unavailable for promotion apply." correlationId)
            | Option.None -> return Ok fallbackApprovalPolicies
        }

    /// Coordinates approval scope logic for the PromotionSet actor.
    let internal approvalScope (promotionSetDto: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) =
        { ApprovalScope.Default with
            OwnerId = promotionSetDto.OwnerId
            OrganizationId = promotionSetDto.OrganizationId
            RepositoryId = promotionSetDto.RepositoryId
            TargetBranchId = promotionSetDto.TargetBranchId
            PromotionSetId = Option.Some promotionSetDto.PromotionSetId
            StepsComputationAttempt = Option.Some promotionSetDto.StepsComputationAttempt
            ApprovalPolicyId = Option.Some policy.ApprovalPolicyId
            ApprovalPolicyVersion = Option.Some policy.Version
        }

    /// Coordinates request matches current attempt logic for the PromotionSet actor.
    let internal requestMatchesCurrentAttempt (promotionSetDto: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) (request: ApprovalRequest) =
        request.ApprovalPolicyId = policy.ApprovalPolicyId
        && request.ApprovalPolicyVersion = policy.Version
        && request.Subject = approvalSubject
        && request.RequiredResponder = policy.RequiredResponder
        && request.Scope = approvalScope promotionSetDto policy

    /// Coordinates expiration is valid logic for the PromotionSet actor.
    let internal expirationIsValid (now: NodaTime.Instant) (request: ApprovalRequest) =
        match request.ExpiresAt with
        | Some expiresAt when expiresAt <= now -> false
        | _ -> true

    /// Coordinates approval summary logic for the PromotionSet actor.
    let private approvalSummary (promotionSetDto: PromotionSetDto) (policy: PromotionSetApprovalPolicySnapshot) (request: ApprovalRequest option) state reason =
        { (PromotionSetApprovalSummary.NotRequired promotionSetDto.PromotionSetId promotionSetDto.TargetBranchId promotionSetDto.StepsComputationAttempt) with
            State = state
            ApprovalRequestId = request |> Option.map (fun approvalRequest -> approvalRequest.ApprovalRequestId)
            ApprovalPolicyId = Option.Some policy.ApprovalPolicyId
            RequiredResponder = Option.Some policy.RequiredResponder
            LastDecisionAt =
                request
                |> Option.bind (fun approvalRequest -> approvalRequest.Decision |> Option.map (fun decision -> decision.DecidedAt))
            ExpiresAt = request |> Option.bind (fun approvalRequest -> approvalRequest.ExpiresAt)
            Reason = reason
        }

    /// Implements the Orleans grain for promotion set actor.
    type PromotionSetActor([<PersistentState(StateName.PromotionSet, Constants.GraceActorStorage)>] state: IPersistentState<List<StoredPromotionSetEvent>>) =
        inherit Grain()

        static let actorName = ActorName.PromotionSet
        let log = loggerFactory.CreateLogger("PromotionSet.Actor")

        let mutable promotionSetDto = PromotionSetDto.Default
        let mutable interrupted: (RecomputeIdentity * ReferenceId) option = Option.None

        /// Only a committed start at the event tail may be recovered.
        let captureStart (item: StoredPromotionSetEvent) =
            match item.Event with
            | PromotionSetEventType.RecomputeStarted terminal ->
                System.Text.Json.Serialization.Skippable.toOption item.RecomputeIdentity
                |> Option.map (fun id -> id, terminal)
            | _ -> Option.None
        // Never inspect the event list from an interleaved read. It includes the in-flight append.
        let mutable committedTerminal: ReferenceId option = Option.None
        // Whether any Apply of this set finished, kept beside committedTerminal for the same reason.
        let mutable committedEverApplied = false
        let mutable outcomeUnknown = false
        // A timeout can outlive the Branch call while the callback is still awaiting storage.
        let mutable committing = false
        // Admission can interleave. Only the ordinary RunAdmitted turn can consume this request and write events.
        let mutable admitted: (Guid * PromotionSetCommand * EventMetadata) option = Option.None
        let mutable running = false
        let mutable pendingCommit: (Guid * ReferenceId * (unit -> Task<bool>)) option = Option.None

        /// Returns int environment setting data from the PromotionSet actor state or related storage.
        let getIntEnvironmentSetting (name: string) (defaultValue: int) =
            let rawValue = Environment.GetEnvironmentVariable(name)
            let mutable parsedValue = 0

            if
                String.IsNullOrWhiteSpace rawValue |> not
                && Int32.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, &parsedValue)
                && parsedValue > 0
            then
                parsedValue
            else
                defaultValue

        let maxStepsPerRecompute = getIntEnvironmentSetting "grace__promotionset__recompute__max_steps" 1000

        let maxStepTimeMilliseconds = getIntEnvironmentSetting "grace__promotionset__recompute__max_step_time_ms" 30000

        let maxTotalTimeMilliseconds = getIntEnvironmentSetting "grace__promotionset__recompute__max_total_time_ms" 300000

        let maxFilesPerStep = getIntEnvironmentSetting "grace__promotionset__recompute__max_files_per_step" 20000

        /// In-process tests can advance this activation's total budget clock without changing process-wide settings.
        member val internal RecomputeBudgetOverride: (int * (unit -> int64)) option = Option.None with get, set

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Coordinates with actor metadata logic for the PromotionSet actor.
        member private this.WithActorMetadata(metadata: EventMetadata) =
            let properties = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

            metadata.Properties |> Seq.iter (fun kvp -> properties[kvp.Key] <- kvp.Value)

            if promotionSetDto.RepositoryId <> RepositoryId.Empty then
                properties[nameof RepositoryId] <- $"{promotionSetDto.RepositoryId}"
                properties[nameof OwnerId] <- $"{promotionSetDto.OwnerId}"
                properties[nameof OrganizationId] <- $"{promotionSetDto.OrganizationId}"
                properties[nameof BranchId] <- $"{promotionSetDto.TargetBranchId}"
                properties["TargetBranchId"] <- $"{promotionSetDto.TargetBranchId}"
                properties["Visibility"] <- $"{promotionSetDto.Visibility}"
                properties["Ownership"] <- $"{promotionSetDto.Ownership}"

                promotionSetDto.CreatorUserId
                |> Option.iter (fun creatorUserId -> properties["CreatorUserId"] <- $"{creatorUserId}")

            let actorId =
                if promotionSetDto.PromotionSetId <> PromotionSetId.Empty then
                    $"{promotionSetDto.PromotionSetId}"
                else
                    $"{this.GetPrimaryKey()}"

            properties["ActorId"] <- actorId

            let principal =
                if String.IsNullOrWhiteSpace metadata.Principal then
                    GraceSystemUser
                else
                    metadata.Principal

            { metadata with Principal = principal; Properties = properties }

        /// Builds build success data returned by the PromotionSet actor workflow.
        member private this.BuildSuccess(message: string, correlationId: CorrelationId, ?status: PromotionSetStatus) =
            let graceReturnValue: GraceReturnValue<string> =
                (GraceReturnValue.Create message correlationId)
                    .enhance(nameof RepositoryId, promotionSetDto.RepositoryId)
                    .enhance(nameof PromotionSetId, promotionSetDto.PromotionSetId)
                    .enhance("Status", getDiscriminatedUnionCaseName (defaultArg status promotionSetDto.Status))

            Ok graceReturnValue

        /// Builds build error data returned by the PromotionSet actor workflow.
        member private this.BuildError(errorMessage: string, correlationId: CorrelationId) =
            Error(
                (GraceError.Create errorMessage correlationId)
                    .enhance(nameof RepositoryId, promotionSetDto.RepositoryId)
                    .enhance(nameof PromotionSetId, promotionSetDto.PromotionSetId)
            )

        /// Returns current terminal promotion data from the PromotionSet actor state or related storage.
        member private this.GetCurrentTerminalPromotion() = readCurrentTerminalPromotion (everApplied state.State) promotionSetDto this.correlationId

        /// Returns conflict resolution policy data from the PromotionSet actor state or related storage.
        member private this.GetConflictResolutionPolicy() =
            task {
                let repositoryActorProxy = Repository.CreateActorProxy promotionSetDto.RepositoryId this.correlationId
                let! repositoryDto = repositoryActorProxy.Get this.correlationId
                return repositoryDto.ConflictResolutionPolicy
            }

        /// Returns repository dto data from the PromotionSet actor state or related storage.
        member private this.GetRepositoryDto() =
            task {
                let repositoryActorProxy = Repository.CreateActorProxy promotionSetDto.RepositoryId this.correlationId
                return! repositoryActorProxy.Get this.correlationId
            }

        /// Returns conflict resolution model provider data from the PromotionSet actor state or related storage.
        member private this.GetConflictResolutionModelProvider() =
            match hostServiceProvider with
            | null -> NullConflictResolutionModelProvider() :> IConflictResolutionModelProvider
            | services ->
                match services.GetService(typeof<IConflictResolutionModelProvider>) with
                | null -> NullConflictResolutionModelProvider() :> IConflictResolutionModelProvider
                | provider -> provider :?> IConflictResolutionModelProvider

        /// Returns approval policy snapshot resolver data from the PromotionSet actor state or related storage.
        member private this.GetApprovalPolicySnapshotResolver() =
            match hostServiceProvider with
            | null -> Option.None
            | services ->
                match services.GetService(typeof<IApprovalPolicySnapshotResolver>) with
                | null -> Option.None
                | resolver -> Option.Some(resolver :?> IApprovalPolicySnapshotResolver)

        /// Coordinates upload artifact payload logic for the PromotionSet actor.
        member private this.UploadArtifactPayload(blobPath: string, payloadJson: string, metadata: EventMetadata) =
            task {
                try
                    let! repositoryDto = this.GetRepositoryDto()
                    let! uploadUri = getUriWithWriteSharedAccessSignature repositoryDto blobPath metadata.CorrelationId
                    let blockBlobClient = BlockBlobClient(uploadUri)
                    let payloadBytes = Encoding.UTF8.GetBytes(payloadJson)
                    use payloadStream = new MemoryStream(payloadBytes)
                    do! blockBlobClient.UploadAsync(payloadStream) :> Task
                    return Ok()
                with ex ->
                    let graceError = GraceError.CreateWithException ex "Failed while uploading Artifact payload." metadata.CorrelationId

                    graceError.enhance (nameof PromotionSetId, promotionSetDto.PromotionSetId)
                    |> ignore

                    graceError.enhance (nameof RepositoryId, promotionSetDto.RepositoryId) |> ignore

                    return Error(graceError)
            }

        /// Bound the payload read by the same deadline as the metadata and retained inputs.
        member private this.DownloadReport (artifact: ArtifactMetadata) (token: Threading.CancellationToken) =
            task {
                let! repo = this.GetRepositoryDto().WaitAsync(token)

                let! uri = (getUriWithReadSharedAccessSignature repo artifact.BlobPath this.correlationId).WaitAsync(token)

                let! blob = BlobClient(uri).DownloadContentAsync(token)
                return blob.Value.Content.ToString()
            }

        /// Rebuild the requested comparison only. Missing input content must never hide a saved proposal.
        member private this.Comparison(id: ArtifactId, entry: ConflictEntry, analysis: ReportAnalysis, token: Threading.CancellationToken) =
            task {
                let file (identity: ReportFile) = FileVersion.CreateWithHashes identity.Path identity.Sha256 identity.Blake3 "" identity.Binary 0L

                try
                    let pair =
                        {
                            FilePath = analysis.FilePath
                            ParentConflict = false
                            BaseFile = Option.None
                            OursFile = Option.map file analysis.Accumulated
                            TheirsFile = Option.map file analysis.Incoming
                            IsBinary = entry.IsBinary = Some true
                        }

                    let expected = entryFor pair

                    if
                        expected.AccumulatedPath <> entry.AccumulatedPath
                        || expected.IncomingPath <> entry.IncomingPath
                        || expected.AccumulatedSha256 <> entry.AccumulatedSha256
                        || expected.IncomingSha256 <> entry.IncomingSha256
                    then
                        return []
                    else
                        // Keep at most the last inspected path per PromotionSet. The report is always read and scoped first.
                        let key = struct ("ConflictComparison", promotionSetDto.RepositoryId, promotionSetDto.PromotionSetId)

                        match memoryCache.TryGetValue<ArtifactId * RelativePath * ConflictHunk list>(key) with
                        | true, (cachedId, path, hunks) when id = cachedId && path = entry.RelativePath -> return hunks
                        | _ ->
                            let! repo = (this.GetRepositoryDto()).WaitAsync(token)

                            match! (this.ReadConflictTextPair(repo, pair)).WaitAsync(token) with
                            | Error _ -> return []
                            | Ok(ours, theirs) ->
                                let hunks =
                                    [
                                        {
                                            StartLine = 1
                                            EndLine = max (ours.Split('\n').Length) (theirs.Split('\n').Length)
                                            OursContent = ours
                                            TheirsContent = theirs
                                        }
                                    ]

                                if repo.DiffCacheDays > 0.0f then
                                    memoryCache.Set(key, (id, entry.RelativePath, hunks), TimeSpan.FromDays(float repo.DiffCacheDays))
                                    |> ignore

                                return hunks
                with _ ->
                    return []
            }

        /// Only a scoped, live report for this block can supply proposals or file contents.
        member private this.TryReadReport
            (
                id,
                details: BlockedDetails,
                blockedId,
                includeAnalysis,
                compareInputs: bool,
                download: ArtifactMetadata -> Threading.CancellationToken -> Task<string>,
                token: Threading.CancellationToken
            ) =
            task {
                try
                    token.ThrowIfCancellationRequested()

                    let! metadata = ((Artifact.CreateActorProxy id promotionSetDto.RepositoryId this.correlationId).Get this.correlationId).WaitAsync(token)

                    match metadata with
                    | Some artifact when
                        artifact.ArtifactId = id
                        && artifact.OwnerId = promotionSetDto.OwnerId
                        && artifact.OrganizationId = promotionSetDto.OrganizationId
                        && artifact.RepositoryId = promotionSetDto.RepositoryId
                        && not artifact.IsDeleted
                        && artifact.ArtifactType = ArtifactType.ConflictReport
                        ->
                        let! payload = (download artifact token).WaitAsync(token)

                        let report =
                            deserialize<
                                {|
                                    promotionSetId: Guid
                                    stepId: Guid
                                    blockedCorrelationId: string
                                    inventory: ConflictEntry list
                                    conflicts: ReportAnalysis list
                                |}
                             >(
                                payload
                            )

                        if
                            report.promotionSetId <> promotionSetDto.PromotionSetId
                            || report.stepId <> details.StepId
                            || report.blockedCorrelationId <> reportBlockId state.State id blockedId
                            || report.inventory.Length <> details.TotalCount
                            || (report.inventory
                                |> List.map (fun e -> e.RelativePath)
                                |> List.truncate details.Paths.Length)
                               <> details.Paths
                            || (report.inventory
                                |> List.pairwise
                                |> List.exists (fun (a, b) -> String.CompareOrdinal(a.RelativePath, b.RelativePath) >= 0))
                        then
                            return Option.None
                        else
                            let entries = ResizeArray<ConflictEntry>()

                            for entry, stored in List.zip report.inventory report.conflicts do
                                if entry.RelativePath <> stored.FilePath then
                                    invalidOp "Mismatched conflict analysis."

                                let selected = includeAnalysis entry.RelativePath

                                let! hunks =
                                    if selected && compareInputs then
                                        this.Comparison(id, entry, stored, token)
                                    else
                                        Task.FromResult []

                                let analysis =
                                    if not selected then
                                        Option.None
                                    else
                                        let outcome =
                                            stored.ProposedResolution
                                            |> Option.map (fun outcome ->
                                                { outcome with
                                                    Proposal =
                                                        stored.Packed
                                                        |> Option.map unpackProposal
                                                        |> System.Text.Json.Serialization.Skippable.ofOption
                                                })

                                        Some
                                            {
                                                FilePath = stored.FilePath
                                                ResolutionMethod = stored.ResolutionMethod
                                                ProposedResolution = outcome
                                                OriginalHunks = hunks
                                            }

                                entries.Add
                                    { entry with
                                        Proposed = Some stored.ProposedResolution.IsSome
                                        Accepted = stored.ProposedResolution |> Option.bind (fun outcome -> outcome.Accepted)
                                        Analysis = analysis
                                    }

                            return Some(List.ofSeq entries)
                    | _ -> return Option.None
                with _ ->
                    return Option.None
            }

        /// A missing report never initiates a recomputation. The saved prefix remains available on read failures.
        member internal this.ReadInventory
            (request: ConflictInspectionRequest, details: BlockedDetails, blockedId, artifactId: ArtifactId option, download, token: Threading.CancellationToken) =
            task {
                let summary = request.PageSize = 0 && String.IsNullOrEmpty request.Path

                let sample = details.Paths |> List.map sampleEntry
                let status = if artifactId.IsSome then "Saved" else "Not saved"

                if summary then
                    return sample, status, Option.None
                else
                    let! report =
                        match artifactId with
                        | Some id -> this.TryReadReport(id, details, blockedId, matchesPath request.Path, true, download, token)
                        | _ -> Task.FromResult Option.None

                    match report with
                    | Some entries -> return entries, "Available", Option.None
                    | _ ->
                        let status = if artifactId.IsSome then "Unavailable" else status

                        let! result =
                            match System.Text.Json.Serialization.Skippable.toOption details.Inputs with
                            | Some inputs -> reconstruct promotionSetDto.RepositoryId this.correlationId token inputs
                            | _ -> Task.FromResult(Error "The original inputs were not recorded.")

                        match result with
                        | Ok entries when
                            entries.Length = details.TotalCount
                            && (List.truncate details.Paths.Length entries |> List.map (fun e -> e.RelativePath)) = details.Paths
                            ->
                            return entries, status, Option.None
                        | _ ->
                            let reason =
                                if token.IsCancellationRequested then
                                    "Conflict inspection reached its time limit."
                                else
                                    match result with
                                    | Error message -> message
                                    | _ -> "The retained inputs no longer match the saved conflicts."

                            let recovery =
                                match details.Inputs with
                                | System.Text.Json.Serialization.Skippable.Skip -> reason
                                | _ ->
                                    reason
                                    + $" Retry grace promotion-set conflicts show --promotion-set {promotionSetDto.PromotionSetId} --all."

                            return sample, status, Some recovery
            }

        /// Downloads the bytes of a manual override Artifact without decoding them.
        member private this.GetArtifactContent(artifactId: ArtifactId, metadata: EventMetadata) =
            task {
                let artifactActorProxy = Artifact.CreateActorProxy artifactId promotionSetDto.RepositoryId this.correlationId
                let! artifact = artifactActorProxy.Get this.correlationId

                match artifact with
                | Option.None ->
                    let graceError = GraceError.Create "Manual override artifact was not found." metadata.CorrelationId

                    graceError.enhance (nameof ArtifactId, artifactId) |> ignore

                    graceError.enhance (nameof PromotionSetId, promotionSetDto.PromotionSetId)
                    |> ignore

                    return Error(graceError)
                | Option.Some artifactMetadata ->
                    try
                        let! repositoryDto = this.GetRepositoryDto()
                        let! downloadUri = getUriWithReadSharedAccessSignature repositoryDto artifactMetadata.BlobPath metadata.CorrelationId
                        let blobClient = BlobClient(downloadUri)
                        let! downloadResult = blobClient.DownloadContentAsync()
                        return Ok(downloadResult.Value.Content.ToArray())
                    with ex ->
                        let graceError = GraceError.CreateWithException ex "Failed while downloading manual override artifact payload." metadata.CorrelationId

                        graceError.enhance (nameof ArtifactId, artifactId) |> ignore

                        graceError.enhance (nameof PromotionSetId, promotionSetDto.PromotionSetId)
                        |> ignore

                        return Error(graceError)
            }

        /// Validates manual override artifacts before the operation continues.
        member private this.ValidateManualOverrideArtifacts(decisions: ConflictResolutionDecision list, metadata: EventMetadata) =
            task {
                let overrideArtifactIds =
                    decisions
                    |> List.choose (fun decision -> if decision.Accepted then decision.OverrideContentArtifactId else Option.None)
                    |> List.distinct

                let mutable validationError: GraceError option = Option.None
                let mutable index = 0

                while index < overrideArtifactIds.Length && validationError.IsNone do
                    let artifactId = overrideArtifactIds[index]
                    let! artifactContentResult = this.GetArtifactContent(artifactId, metadata)

                    match artifactContentResult with
                    | Error graceError -> validationError <- Some graceError
                    | Ok artifactContent ->
                        // Decoding here only finds blank content. The decoded text is never saved.
                        if String.IsNullOrWhiteSpace(Encoding.UTF8.GetString artifactContent) then
                            let graceError = GraceError.Create "Manual override artifact content is empty." metadata.CorrelationId

                            graceError.enhance (nameof ArtifactId, artifactId) |> ignore

                            graceError.enhance (nameof PromotionSetId, promotionSetDto.PromotionSetId)
                            |> ignore

                            validationError <- Some graceError

                    index <- index + 1

                match validationError with
                | Some graceError -> return Error graceError
                | Option.None -> return Ok()
            }

        /// Resolves a step's input Promotion and the base it was created from. The input must be a live Promotion in this
        /// Repository whose Branch and root match the submitted pointer, and its stored BasedOn link must name a live
        /// Promotion in this Repository. A base recorded by an earlier computation is kept, so later moves of either Branch
        /// never change it.
        member private this.HydrateStepProvenance(step: PromotionSetStep) =
            task {
                let referenceActorProxy = Reference.CreateActorProxy step.OriginalPromotion.ReferenceId promotionSetDto.RepositoryId this.correlationId
                let! promotionReferenceDto = referenceActorProxy.Get this.correlationId

                match validateInputPromotion promotionSetDto.RepositoryId step.OriginalPromotion promotionReferenceDto with
                | Error message ->
                    return
                        Error(
                            (GraceError.Create message this.correlationId)
                                .enhance(nameof PromotionSetStepId, step.StepId)
                                .enhance(nameof ReferenceId, step.OriginalPromotion.ReferenceId)
                        )
                | Ok basedOnReferenceIdFromLink ->
                    let basedOnReferenceId =
                        if step.OriginalBasePromotionReferenceId <> ReferenceId.Empty then
                            step.OriginalBasePromotionReferenceId
                        else
                            basedOnReferenceIdFromLink

                    let! basedOnDirectoryVersionId =
                        if step.OriginalBaseDirectoryVersionId <> DirectoryVersionId.Empty then
                            Task.FromResult step.OriginalBaseDirectoryVersionId
                        else
                            task {
                                let basedOnReferenceActorProxy = Reference.CreateActorProxy basedOnReferenceId promotionSetDto.RepositoryId this.correlationId
                                let! basedOnReferenceDto = basedOnReferenceActorProxy.Get this.correlationId
                                return verifiedBaseDirectoryVersionId promotionSetDto.RepositoryId basedOnReferenceId basedOnReferenceDto
                            }

                    if basedOnDirectoryVersionId = DirectoryVersionId.Empty then
                        return
                            Error(
                                (GraceError.Create InputPromotionBaseUnverifiableMessage this.correlationId)
                                    .enhance(nameof PromotionSetStepId, step.StepId)
                                    .enhance(nameof ReferenceId, step.OriginalPromotion.ReferenceId)
                            )
                    else
                        return
                            Ok { step with OriginalBasePromotionReferenceId = basedOnReferenceId; OriginalBaseDirectoryVersionId = basedOnDirectoryVersionId }
            }

        /// Returns the tree under a root DirectoryVersion: the one in `treesInMemory` with exactly that DirectoryVersionId, or
        /// else the one the DirectoryVersion actors return. A tree that can't be read completely is an Error, so the recompute
        /// fails and can be retried: a short tree would look like deleted files, and an exception would leave the steps
        /// Computing forever.
        member private this.LoadDirectorySnapshot
            (treesInMemory: Dictionary<DirectoryVersionId, DirectorySnapshot>, directoryVersionId: DirectoryVersionId)
            : Task<Result<DirectorySnapshot, GraceError>> =
            task {
                try
                    match treesInMemory.TryGetValue directoryVersionId with
                    | true, snapshot -> return Ok snapshot
                    | _ -> return! this.LoadCompleteDirectorySnapshot directoryVersionId
                with ex ->
                    log.LogError(
                        ex,
                        "Failed to read DirectoryVersionId {DirectoryVersionId} for PromotionSetId {PromotionSetId}; CorrelationId: {CorrelationId}.",
                        directoryVersionId,
                        promotionSetDto.PromotionSetId,
                        this.correlationId
                    )

                    return Error(GraceError.Create $"DirectoryVersion {directoryVersionId} could not be read completely. Try again." this.correlationId)
            }

        /// Reads one side's tree. It raises when a DirectoryVersion can't be read, and returns an Error when one doesn't exist.
        member private this.LoadCompleteDirectorySnapshot(directoryVersionId: DirectoryVersionId) : Task<Result<DirectorySnapshot, GraceError>> =
            task {
                if directoryVersionId = DirectoryVersionId.Empty then
                    return Ok(snapshotOf Seq.empty)
                else
                    let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy directoryVersionId promotionSetDto.RepositoryId this.correlationId
                    let! rootDirectoryVersion = directoryVersionActorProxy.Get this.correlationId

                    if rootDirectoryVersion.DirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
                        let graceError = GraceError.Create "DirectoryVersion was not found while recomputing PromotionSet step." this.correlationId

                        graceError.enhance (nameof DirectoryVersionId, directoryVersionId) |> ignore

                        graceError.enhance (nameof PromotionSetId, promotionSetDto.PromotionSetId)
                        |> ignore

                        return Error graceError
                    else
                        let! recursiveResult = directoryVersionActorProxy.GetRecursiveDirectoryVersions false this.correlationId

                        // Check the tree before it becomes a snapshot, because a missing DirectoryVersion looks like deleted files.
                        return
                            Grace.Actors.DirectoryVersion.validateRecursiveDirectoryVersionsComplete directoryVersionId recursiveResult.Value this.correlationId
                            |> Result.map (
                                Seq.map (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion)
                                >> snapshotOf
                            )
            }

        /// Reads read text file version content required by the PromotionSet actor workflow.
        member private this.ReadTextFileVersion(repositoryDto, fileVersion: FileVersion option, correlationId: CorrelationId) =
            task {
                match fileVersion with
                | Option.None -> return Ok Option.None
                | Option.Some currentFileVersion when currentFileVersion.IsBinary -> return Ok Option.None
                | Option.Some currentFileVersion ->
                    try
                        let! readUri = getUriWithReadSharedAccessSignatureForFileVersion repositoryDto currentFileVersion correlationId
                        let blobClient = BlockBlobClient(readUri)
                        use! blobStream = blobClient.OpenReadAsync(position = 0, bufferSize = (64 * 1024))

                        use contentStream = new GZipStream(stream = blobStream, mode = CompressionMode.Decompress, leaveOpen = false) :> Stream

                        use streamReader = new StreamReader(contentStream, Encoding.UTF8, true, 16 * 1024, leaveOpen = false)
                        let! textContents = streamReader.ReadToEndAsync()
                        return Ok(Option.Some textContents)
                    with ex ->
                        return
                            Error(
                                (GraceError.CreateWithException ex "Failed while reading conflicted text file for PromotionSet recompute." correlationId)
                                    .enhance(nameof PromotionSetId, promotionSetDto.PromotionSetId)
                                    .enhance("FilePath", currentFileVersion.RelativePath)
                            )
            }

        /// Uploads override content exactly as supplied and returns its FileVersion.
        member private this.CreateOverrideFileVersion(filePath: RelativePath, content: byte array, repositoryDto, metadata: EventMetadata) =
            task {
                try
                    let! fileVersion, payload = prepareOverrideContent filePath content

                    let! writeUri = getUriWithWriteSharedAccessSignatureForFileVersion repositoryDto fileVersion metadata.CorrelationId
                    let blobClient = BlobClient(writeUri)
                    use uploadStream = new MemoryStream(payload)
                    do! blobClient.UploadAsync(uploadStream, overwrite = true) :> Task
                    return Ok fileVersion
                with ex ->
                    return
                        Error(
                            (GraceError.CreateWithException ex "Failed while creating manual override file version." metadata.CorrelationId)
                                .enhance(nameof PromotionSetId, promotionSetDto.PromotionSetId)
                                .enhance("FilePath", filePath)
                        )
            }

        /// Reads read conflict text pair content required by the PromotionSet actor workflow.
        member private this.ReadConflictTextPair(repositoryDto, conflictFile: StepConflictFile) : Task<Result<string * string, GraceError>> =
            task {
                let! oursTextResult = this.ReadTextFileVersion(repositoryDto, conflictFile.OursFile, this.correlationId)

                match oursTextResult with
                | Error graceError -> return Error graceError
                | Ok oursTextOption ->
                    let! theirsTextResult = this.ReadTextFileVersion(repositoryDto, conflictFile.TheirsFile, this.correlationId)

                    match theirsTextResult with
                    | Error graceError -> return Error graceError
                    | Ok theirsTextOption ->
                        let oursContent =
                            match oursTextOption with
                            | Option.Some text -> text
                            | Option.None ->
                                match conflictFile.OursFile with
                                | Option.Some fileVersion when fileVersion.IsBinary -> $"<binary sha={fileVersion.Sha256Hash}>"
                                | Option.Some _ -> "<text unavailable>"
                                | Option.None -> "<deleted>"

                        let theirsContent =
                            match theirsTextOption with
                            | Option.Some text -> text
                            | Option.None ->
                                match conflictFile.TheirsFile with
                                | Option.Some fileVersion when fileVersion.IsBinary -> $"<binary sha={fileVersion.Sha256Hash}>"
                                | Option.Some _ -> "<text unavailable>"
                                | Option.None -> "<deleted>"

                        return Ok(oursContent, theirsContent)
            }

        /// Keep file and provider diagnostics out of the Blocked reason returned to the caller.
        member private this.ResolveConflictWithModel(stepId, conflictNumber, repositoryDto, conflictFile: StepConflictFile, metadata: EventMetadata) =
            task {
                let modelProvider = this.GetConflictResolutionModelProvider()
                let! baseTextResult = this.ReadTextFileVersion(repositoryDto, conflictFile.BaseFile, metadata.CorrelationId)

                match baseTextResult with
                | Error _ -> return Error(ModelResolutionFailed stepId)
                | Ok baseTextOption ->
                    let! oursTextResult = this.ReadTextFileVersion(repositoryDto, conflictFile.OursFile, metadata.CorrelationId)

                    match oursTextResult with
                    | Error _ -> return Error(ModelResolutionFailed stepId)
                    | Ok oursTextOption ->
                        let! theirsTextResult = this.ReadTextFileVersion(repositoryDto, conflictFile.TheirsFile, metadata.CorrelationId)

                        match theirsTextResult with
                        | Error _ -> return Error(ModelResolutionFailed stepId)
                        | Ok theirsTextOption ->
                            let request: ConflictResolutionModelRequest =
                                {
                                    FilePath = conflictFile.FilePath
                                    BaseContent = baseTextOption
                                    OursContent = oursTextOption
                                    TheirsContent = theirsTextOption
                                }

                            let! modelResponseResult =
                                task {
                                    try
                                        return! modelProvider.SuggestResolution request
                                    with
                                    | :? OperationCanceledException as cancelled -> return raise cancelled
                                    | ex -> return Error ex.Message
                                }

                            match modelResponseResult, modelProvider with
                            | Error _, (:? NullConflictResolutionModelProvider as unavailable) when unavailable.MissingApiKeyEnvVar ->
                                return Error(ModelApiKeyEnvVarMissing stepId)
                            | Error message, _ when isModelInputTooLong message -> return Error(ModelInputTooLong(stepId, conflictNumber))
                            | Error _, _ -> return Error(ModelResolutionFailed stepId)
                            | Ok modelResponse, _ ->
                                let modelResolutionSummary =
                                    match modelResponse.Explanation with
                                    | Option.Some explanation when not <| String.IsNullOrWhiteSpace explanation -> explanation
                                    | _ ->
                                        if modelResponse.ShouldDelete then
                                            "Model proposed deleting the conflicted file."
                                        else
                                            "Model-suggested merge proposal."

                                let proposal =
                                    if modelResponse.ShouldDelete then
                                        Some ConflictProposal.Delete
                                    else
                                        modelResponse.ProposedContent
                                        |> Option.filter (isNull >> not)
                                        |> Option.map ConflictProposal.Text

                                match proposal with
                                | Option.None -> return Error(ModelResolutionFailed stepId)
                                | Some value ->
                                    return
                                        Ok
                                            {
                                                ModelResolution = modelResolutionSummary
                                                Confidence = modelResponse.Confidence
                                                Accepted = Option.None
                                                Proposal = System.Text.Json.Serialization.Skippable.Include value
                                            }
            }

        /// Saves the DirectoryVersions the merged files need, reusing any with the same content, and returns the root's ID.
        /// Then, if another step follows, leaves only this step's Promotion tree and result tree in `treesInMemory`, because the
        /// next step usually starts from both.
        member private this.MaterializeMergedDirectoryVersion
            (
                repositoryDto,
                step: PromotionSetStep,
                treesInMemory: Dictionary<DirectoryVersionId, DirectorySnapshot>,
                baseSnapshot: DirectorySnapshot,
                oursSnapshot: DirectorySnapshot,
                theirsSnapshot: DirectorySnapshot,
                mergedFilesByPath: Dictionary<RelativePath, FileVersion>,
                metadata: EventMetadata
            ) =
            task {
                let directoryPaths = HashSet<RelativePath>(StringComparer.OrdinalIgnoreCase)
                directoryPaths.Add(RootDirectoryPath) |> ignore
                let filesByDirectory = Dictionary<RelativePath, ResizeArray<FileVersion>>(StringComparer.OrdinalIgnoreCase)
                let mergedFileValues = mergedFilesByPath.Values |> Seq.toArray
                let mutable fileIndex = 0

                while fileIndex < mergedFileValues.Length do
                    let fileVersion = mergedFileValues[fileIndex]
                    let fileDirectoryPath = getRelativeDirectory fileVersion.RelativePath RootDirectoryPath
                    let mutable currentDirectoryPath = fileDirectoryPath
                    let mutable continueUpTree = true

                    while continueUpTree do
                        directoryPaths.Add(currentDirectoryPath) |> ignore

                        match getParentPath currentDirectoryPath with
                        | Option.Some parentPath -> currentDirectoryPath <- parentPath
                        | Option.None -> continueUpTree <- false

                    let mutable filesInDirectory = Unchecked.defaultof<ResizeArray<FileVersion>>

                    if not <| filesByDirectory.TryGetValue(fileDirectoryPath, &filesInDirectory) then
                        filesInDirectory <- ResizeArray<FileVersion>()
                        filesByDirectory[fileDirectoryPath] <- filesInDirectory

                    filesInDirectory.Add(fileVersion)
                    fileIndex <- fileIndex + 1

                let orderedDirectoryPaths = directoryPaths |> Seq.sortByDescending countSegments |> Seq.toArray

                let childDirectoriesByParent = Dictionary<RelativePath, ResizeArray<RelativePath>>(StringComparer.OrdinalIgnoreCase)
                let mutable directoryPathIndex = 0

                while directoryPathIndex < orderedDirectoryPaths.Length do
                    let directoryPath = orderedDirectoryPaths[directoryPathIndex]

                    match getParentPath directoryPath with
                    | Option.Some parentPath ->
                        let mutable childDirectories = Unchecked.defaultof<ResizeArray<RelativePath>>

                        if not <| childDirectoriesByParent.TryGetValue(parentPath, &childDirectories) then
                            childDirectories <- ResizeArray<RelativePath>()
                            childDirectoriesByParent[parentPath] <- childDirectories

                        childDirectories.Add(directoryPath)
                    | Option.None -> ()

                    directoryPathIndex <- directoryPathIndex + 1

                let computedDirectoryMetadata = Dictionary<RelativePath, ComputedDirectoryMetadata>(StringComparer.OrdinalIgnoreCase)
                let directoryVersionsToCreate = ResizeArray<DirectoryVersion>()
                let mutable buildIndex = 0

                while buildIndex < orderedDirectoryPaths.Length do
                    let directoryPath = orderedDirectoryPaths[buildIndex]
                    let mutable childDirectoryPaths = Unchecked.defaultof<ResizeArray<RelativePath>>

                    let childDirectoryPathsArray =
                        if childDirectoriesByParent.TryGetValue(directoryPath, &childDirectoryPaths) then
                            childDirectoryPaths |> Seq.sortBy id |> Seq.toArray
                        else
                            Array.Empty<RelativePath>()

                    let localChildDirectories = List<LocalDirectoryVersion>()
                    let childDirectoryIds = List<DirectoryVersionId>()
                    let mutable childIndex = 0

                    while childIndex < childDirectoryPathsArray.Length do
                        let childDirectoryPath = childDirectoryPathsArray[childIndex]
                        let childMetadata = computedDirectoryMetadata[childDirectoryPath]
                        childDirectoryIds.Add(childMetadata.DirectoryVersionId)

                        localChildDirectories.Add(
                            localDirectoryVersionForPromotionHash
                                promotionSetDto.OwnerId
                                promotionSetDto.OrganizationId
                                promotionSetDto.RepositoryId
                                childDirectoryPath
                                childMetadata
                                DateTime.UtcNow
                        )

                        childIndex <- childIndex + 1

                    let directoryFiles = List<FileVersion>()
                    let localDirectoryFiles = List<LocalFileVersion>()
                    let mutable filesForDirectory = Unchecked.defaultof<ResizeArray<FileVersion>>

                    if filesByDirectory.TryGetValue(directoryPath, &filesForDirectory) then
                        let orderedFiles =
                            filesForDirectory
                            |> Seq.sortBy (fun fileVersion -> fileVersion.RelativePath)
                            |> Seq.toArray

                        let mutable orderedFileIndex = 0

                        while orderedFileIndex < orderedFiles.Length do
                            let fileVersion = orderedFiles[orderedFileIndex]
                            directoryFiles.Add(fileVersion)
                            localDirectoryFiles.Add(fileVersion.ToLocalFileVersion DateTime.UtcNow)
                            orderedFileIndex <- orderedFileIndex + 1

                    let directorySize = getDirectorySize directoryFiles

                    let preimageEntries =
                        Seq.append
                            (localChildDirectories
                             |> Seq.map (fun directory ->
                                 DirectoryVersionPreimageEntry.Directory directory.RelativePath directory.Size directory.Blake3Hash directory.Sha256Hash))
                            (localDirectoryFiles
                             |> Seq.map (fun file -> DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash))
                        |> Seq.toArray

                    let computedSha = computeSha256ForDirectoryEntries directoryPath preimageEntries
                    let computedBlake3 = computeBlake3ForDirectory directoryPath preimageEntries

                    /// Attempts to reuse directory id and returns no value when the required invariant is not met.
                    let tryReuseDirectoryId (snapshot: DirectorySnapshot) =
                        let mutable existingDirectoryVersion = DirectoryVersion.Default

                        if
                            snapshot.DirectoriesByPath.TryGetValue(directoryPath, &existingDirectoryVersion)
                            && existingDirectoryVersion.RelativePath = directoryPath
                            && existingDirectoryVersion.Sha256Hash = computedSha
                            && existingDirectoryVersion.Blake3Hash = computedBlake3
                        then
                            Option.Some existingDirectoryVersion.DirectoryVersionId
                        else
                            Option.None

                    let reusedDirectoryVersionId =
                        [ oursSnapshot; theirsSnapshot; baseSnapshot ]
                        |> Seq.tryPick tryReuseDirectoryId

                    let directoryVersionId = reusedDirectoryVersionId |> Option.defaultValue (Guid.NewGuid())

                    if reusedDirectoryVersionId.IsNone then
                        let directoryVersion =
                            DirectoryVersion.CreateWithHashes
                                directoryVersionId
                                promotionSetDto.OwnerId
                                promotionSetDto.OrganizationId
                                promotionSetDto.RepositoryId
                                directoryPath
                                computedSha
                                computedBlake3
                                childDirectoryIds
                                directoryFiles
                                directorySize

                        directoryVersionsToCreate.Add(directoryVersion)

                    computedDirectoryMetadata[directoryPath] <-
                        { DirectoryVersionId = directoryVersionId; Sha256Hash = computedSha; Blake3Hash = computedBlake3; Size = directorySize }

                    buildIndex <- buildIndex + 1

                /// Create only versions that could not be reused, stopping on the first actor error.
                let createVersions () =
                    task {
                        let mutable createIndex = 0
                        let mutable error = Option.None

                        while createIndex < directoryVersionsToCreate.Count && error.IsNone do
                            let directoryVersion = directoryVersionsToCreate[createIndex]

                            let directoryVersionActorProxy =
                                DirectoryVersion.CreateActorProxy directoryVersion.DirectoryVersionId promotionSetDto.RepositoryId this.correlationId

                            match!
                                directoryVersionActorProxy.Handle
                                    (Grace.Types.DirectoryVersion.DirectoryVersionCommand.Create(directoryVersion, repositoryDto))
                                    (this.WithActorMetadata metadata)
                            with
                            | Ok _ -> ()
                            | Error graceError -> error <- Option.Some graceError

                            createIndex <- createIndex + 1

                        return error
                    }

                let! materializationError =
                    if (mixedParents mergedFileValues).Count > 0 then
                        Task.FromResult(Some(GraceError.Create "The merged files disagree on parent spelling." this.correlationId))
                    else
                        createForCheckedTree
                            this.correlationId
                            orderedDirectoryPaths
                            (mergedFileValues |> Seq.map (fun file -> file.RelativePath))
                            createVersions

                match materializationError with
                | Option.Some graceError -> return Error graceError
                | Option.None ->
                    let mutable rootDirectory = Unchecked.defaultof<ComputedDirectoryMetadata>

                    if computedDirectoryMetadata.TryGetValue(RootDirectoryPath, &rootDirectory) then
                        // The last step has no next step to keep trees for.
                        if promotionSetDto.Steps |> List.exists (fun other -> other.Order > step.Order) then
                            keepTrees
                                treesInMemory
                                (Seq.concat
                                    [
                                        baseSnapshot.DirectoriesByPath.Values :> seq<DirectoryVersion>
                                        oursSnapshot.DirectoriesByPath.Values
                                        theirsSnapshot.DirectoriesByPath.Values
                                        directoryVersionsToCreate
                                    ])
                                [ step.OriginalPromotion.DirectoryVersionId; rootDirectory.DirectoryVersionId ]

                        return Ok rootDirectory.DirectoryVersionId
                    else
                        return
                            Error(
                                (GraceError.Create "Failed to materialize root DirectoryVersion for PromotionSet recompute." metadata.CorrelationId)
                                    .enhance(nameof PromotionSetId, promotionSetDto.PromotionSetId)
                            )
            }

        /// Computes the directory version produced by applying one promotion step. `treesInMemory` holds trees the step before
        /// left, and a successful step replaces them with its own if another step follows.
        member private this.ComputeAppliedDirectoryVersionForStep
            (
                step: PromotionSetStep,
                treesInMemory: Dictionary<DirectoryVersionId, DirectorySnapshot>,
                computedAgainstBaseDirectoryVersionId: DirectoryVersionId,
                conflictResolutionPolicy: ConflictResolutionPolicy,
                manualDecisionsForStep: ConflictResolutionDecision list option,
                savedReport: Lazy<Task<ConflictEntry list option>>,
                repositoryDto,
                metadata: EventMetadata
            ) =
            task {
                let! baseSnapshotResult = this.LoadDirectorySnapshot(treesInMemory, step.OriginalBaseDirectoryVersionId)

                match baseSnapshotResult with
                | Error graceError -> return Error(Failed graceError.Error)
                | Ok baseSnapshot ->
                    let! oursSnapshotResult = this.LoadDirectorySnapshot(treesInMemory, computedAgainstBaseDirectoryVersionId)

                    match oursSnapshotResult with
                    | Error graceError -> return Error(Failed graceError.Error)
                    | Ok oursSnapshot ->
                        let! theirsSnapshotResult = this.LoadDirectorySnapshot(treesInMemory, step.OriginalPromotion.DirectoryVersionId)

                        match theirsSnapshotResult with
                        | Error graceError -> return Error(Failed graceError.Error)
                        | Ok theirsSnapshot ->
                            let allFilePaths = HashSet<RelativePath>(StringComparer.OrdinalIgnoreCase)

                            for snapshot in [ baseSnapshot; oursSnapshot; theirsSnapshot ] do
                                allFilePaths.UnionWith snapshot.FilesByPath.Keys

                            let plan =
                                if allFilePaths.Count > maxFilesPerStep then
                                    Error $"Step {step.StepId} exceeded configured file budget ({allFilePaths.Count} > {maxFilesPerStep})."
                                else
                                    planFiles
                                        baseSnapshot.FilesByPath
                                        oursSnapshot.FilesByPath
                                        theirsSnapshot.FilesByPath
                                        (Option.defaultValue [] manualDecisionsForStep)

                            match plan with
                            | Error error -> return Error(Failed error)
                            | Ok(_, conflicts) when conflicts |> Seq.exists needsVersion ->
                                let details =
                                    {
                                        StepId = step.StepId
                                        Paths = conflicts |> Seq.map (fun file -> file.FilePath) |> blockedPaths
                                        TotalCount = conflicts.Count
                                        Inputs =
                                            System.Text.Json.Serialization.Skippable.Include
                                                {
                                                    Base = step.OriginalBaseDirectoryVersionId
                                                    Accumulated = computedAgainstBaseDirectoryVersionId
                                                    Incoming = step.OriginalPromotion.DirectoryVersionId
                                                }
                                    }

                                return Error(Blocked(StoredVersionRequired step.StepId, Option.None, details))
                            | Ok(mergedFilesByPath, conflicts) when conflicts.Count = 0 ->
                                match!
                                    this.MaterializeMergedDirectoryVersion(
                                        repositoryDto,
                                        step,
                                        treesInMemory,
                                        baseSnapshot,
                                        oursSnapshot,
                                        theirsSnapshot,
                                        mergedFilesByPath,
                                        metadata
                                    )
                                with
                                | Ok appliedDirectoryVersionId ->
                                    let choseVersion =
                                        manualDecisionsForStep
                                        |> Option.exists (
                                            List.exists (fun d ->
                                                System.Text.Json.Serialization.Skippable.toOption d.SelectedVersion
                                                |> Option.isSome)
                                        )

                                    let status =
                                        if choseVersion then
                                            StepConflictStatus.AutoResolved
                                        else
                                            StepConflictStatus.NoConflicts

                                    if choseVersion then
                                        let! report =
                                            this.CreateConflictArtifact(
                                                step,
                                                "Reviewer chose existing versions.",
                                                Option.None,
                                                computedAgainstBaseDirectoryVersionId,
                                                metadata,
                                                manualDecisionsForStep,
                                                [],
                                                Dictionary(),
                                                Dictionary(),
                                                mergedFilesByPath,
                                                Some appliedDirectoryVersionId
                                            )

                                        if report.IsNone then
                                            return Error ReviewNotSaved
                                        else
                                            return Ok(appliedDirectoryVersionId, status, report)
                                    else
                                        return Ok(appliedDirectoryVersionId, status, Option.None)
                                | Error graceError -> return Error(Failed graceError.Error)
                            | Ok(mergedFilesByPath, conflicts) ->
                                let acceptedDecisionsByPath = Dictionary<RelativePath, ConflictResolutionDecision>(StringComparer.OrdinalIgnoreCase)
                                let manualAcceptedWithoutOverride = HashSet<RelativePath>(StringComparer.OrdinalIgnoreCase)
                                let outcomesByPath = Dictionary<RelativePath, ConflictResolutionOutcome>(StringComparer.OrdinalIgnoreCase)
                                let resolutionMethodByPath = Dictionary<RelativePath, ConflictResolutionMethod>(StringComparer.OrdinalIgnoreCase)
                                let modelResolvedFilesByPath = Dictionary<RelativePath, FileVersion option>(StringComparer.OrdinalIgnoreCase)
                                let decisions = manualDecisionsForStep |> Option.defaultValue []

                                if manualDecisionsForStep.IsSome then
                                    let! entries = savedReport.Value
                                    let previous = Option.defaultValue [] entries
                                    restoreProposals outcomesByPath previous

                                    for entry in previous do
                                        match entry.Analysis with
                                        | Some analysis when outcomesByPath.ContainsKey entry.RelativePath ->
                                            resolutionMethodByPath[entry.RelativePath] <- analysis.ResolutionMethod
                                        | _ -> ()

                                let rejectedPaths = HashSet<RelativePath>(StringComparer.OrdinalIgnoreCase)

                                for decision in decisions do
                                    if decision.Accepted then
                                        acceptedDecisionsByPath[normalizeFilePath decision.FilePath] <- decision
                                    elif not (String.IsNullOrWhiteSpace decision.FilePath) then
                                        rejectedPaths.Add(normalizeFilePath decision.FilePath) |> ignore

                                let unresolvedConflicts = ResizeArray<StepConflictFile>()
                                // Keep the one-based position in the complete inspection inventory, before filtering manual decisions.
                                let conflictsNeedingProposal = ResizeArray<int * StepConflictFile>()
                                let mutable resolutionError: GraceError option = Option.None
                                let mutable blockedReason: PromotionSetBlockedReason option = Option.None
                                let mutable conflictIndex = 0

                                while conflictIndex < conflicts.Count
                                      && resolutionError.IsNone
                                      && blockedReason.IsNone do
                                    let conflictFile = conflicts[conflictIndex]
                                    let normalizedFilePath = normalizeFilePath conflictFile.FilePath
                                    let mutable acceptedDecision = Unchecked.defaultof<ConflictResolutionDecision>

                                    // Only decisions for this computation can prevent a new model proposal.
                                    if rejectedPaths.Contains normalizedFilePath then
                                        blockedReason <- Some(ProposalRejected(step.StepId, conflictFile.FilePath))
                                    elif acceptedDecisionsByPath.TryGetValue(normalizedFilePath, &acceptedDecision) then
                                        match acceptedDecision.OverrideContentArtifactId with
                                        | Option.Some artifactId ->
                                            let! artifactContentResult = this.GetArtifactContent(artifactId, metadata)

                                            match artifactContentResult with
                                            | Error graceError -> resolutionError <- Option.Some graceError
                                            | Ok artifactContent ->
                                                let! overrideFileVersionResult =
                                                    this.CreateOverrideFileVersion(conflictFile.FilePath, artifactContent, repositoryDto, metadata)

                                                match overrideFileVersionResult with
                                                | Error graceError -> resolutionError <- Option.Some graceError
                                                | Ok overrideFileVersion ->
                                                    mergedFilesByPath[conflictFile.FilePath] <- overrideFileVersion

                                                    outcomesByPath[conflictFile.FilePath] <-
                                                        {
                                                            ModelResolution = "Manual override artifact accepted."
                                                            Proposal = System.Text.Json.Serialization.Skippable.Skip
                                                            Confidence = 1.0
                                                            Accepted = Option.Some true
                                                        }

                                                    resolutionMethodByPath[conflictFile.FilePath] <- ConflictResolutionMethod.ManualOverride
                                        | Option.None ->
                                            if conflictFile.IsBinary then
                                                blockedReason <- Option.Some BinaryConflictRequiresOverrideContent
                                            else
                                                manualAcceptedWithoutOverride.Add(conflictFile.FilePath) |> ignore

                                                conflictsNeedingProposal.Add(conflictIndex + 1, conflictFile)
                                    else
                                        unresolvedConflicts.Add(conflictFile)

                                        if not conflictFile.IsBinary then
                                            conflictsNeedingProposal.Add(conflictIndex + 1, conflictFile)

                                    conflictIndex <- conflictIndex + 1

                                match resolutionError with
                                | Option.Some graceError -> return Error(Failed graceError.Error)
                                | Option.None ->
                                    let hasUnresolvedConflicts = unresolvedConflicts.Count > 0

                                    let hasUnresolvedBinaryConflict = unresolvedConflicts |> Seq.exists (fun conflict -> conflict.IsBinary)

                                    let mutable confidence: float option = Option.None
                                    let mutable appliedByPolicy = false
                                    let mutable minAutoResolvedConfidence = 1.0

                                    if blockedReason.IsNone && hasUnresolvedBinaryConflict then
                                        blockedReason <- Option.Some BinaryConflictRequiresManualOverride

                                    if blockedReason.IsNone && hasUnresolvedConflicts then
                                        match conflictResolutionPolicy with
                                        | ConflictResolutionPolicy.NoConflicts _ -> blockedReason <- Option.Some(ConflictsNotAllowedByPolicy step.StepId)
                                        | ConflictResolutionPolicy.ConflictsAllowed _ -> ()

                                    if blockedReason.IsNone && conflictsNeedingProposal.Count > 0 then
                                        let mutable proposalIndex = 0

                                        while proposalIndex < conflictsNeedingProposal.Count && blockedReason.IsNone do
                                            let conflictNumber, conflictFile = conflictsNeedingProposal[proposalIndex]

                                            let save bytes =
                                                task {
                                                    let! result = this.CreateOverrideFileVersion(conflictFile.FilePath, bytes, repositoryDto, metadata)
                                                    return result |> Result.mapError ignore
                                                }

                                            let suggest () = this.ResolveConflictWithModel(step.StepId, conflictNumber, repositoryDto, conflictFile, metadata)

                                            match!
                                                resolveProposal
                                                    step.StepId
                                                    conflictFile.FilePath
                                                    manualAcceptedWithoutOverride
                                                    outcomesByPath
                                                    mergedFilesByPath
                                                    suggest
                                                    save
                                            with
                                            | Error reason -> blockedReason <- Some reason
                                            | Ok(_, version) ->
                                                if manualAcceptedWithoutOverride.Contains conflictFile.FilePath then
                                                    resolutionMethodByPath[conflictFile.FilePath] <- ConflictResolutionMethod.ManualOverride
                                                else
                                                    modelResolvedFilesByPath[conflictFile.FilePath] <- version
                                                    resolutionMethodByPath[conflictFile.FilePath] <- ConflictResolutionMethod.ModelSuggested

                                            proposalIndex <- proposalIndex + 1

                                    if blockedReason.IsNone && hasUnresolvedConflicts then
                                        match conflictResolutionPolicy with
                                        | ConflictResolutionPolicy.NoConflicts _ -> ()
                                        | ConflictResolutionPolicy.ConflictsAllowed threshold ->
                                            let mutable unresolvedIndex = 0

                                            while unresolvedIndex < unresolvedConflicts.Count && blockedReason.IsNone do
                                                let unresolvedConflict = unresolvedConflicts[unresolvedIndex]
                                                let mutable modelOutcome = Unchecked.defaultof<ConflictResolutionOutcome>

                                                if outcomesByPath.TryGetValue(unresolvedConflict.FilePath, &modelOutcome) then
                                                    if modelOutcome.Confidence >= float threshold then
                                                        outcomesByPath[unresolvedConflict.FilePath] <- { modelOutcome with Accepted = Option.Some true }

                                                        minAutoResolvedConfidence <- min minAutoResolvedConfidence modelOutcome.Confidence
                                                        appliedByPolicy <- true

                                                        let mutable resolvedFileVersion = Unchecked.defaultof<FileVersion option>

                                                        if modelResolvedFilesByPath.TryGetValue(unresolvedConflict.FilePath, &resolvedFileVersion) then
                                                            match resolvedFileVersion with
                                                            | Option.Some fileVersion -> mergedFilesByPath[unresolvedConflict.FilePath] <- fileVersion
                                                            | Option.None -> mergedFilesByPath.Remove(unresolvedConflict.FilePath) |> ignore
                                                        else
                                                            blockedReason <- Option.Some(ModelResolutionReturnedNoContent step.StepId)
                                                    else
                                                        blockedReason <-
                                                            Option.Some(ConfidenceBelowThreshold(step.StepId, modelOutcome.Confidence, float threshold))
                                                else
                                                    blockedReason <- Option.Some(ModelResolutionReturnedNoProposal step.StepId)

                                                unresolvedIndex <- unresolvedIndex + 1

                                            if appliedByPolicy then
                                                confidence <- Option.Some minAutoResolvedConfidence

                                    let conflictFilesForArtifact = conflicts |> Seq.toList

                                    // A manual decision must be recorded before replacing the block.
                                    let blocked reason artifactId =
                                        let details =
                                            {
                                                StepId = step.StepId
                                                Paths = conflictFilesForArtifact |> Seq.map (fun file -> file.FilePath) |> blockedPaths
                                                TotalCount = conflicts.Count
                                                Inputs =
                                                    System.Text.Json.Serialization.Skippable.Include
                                                        {
                                                            Base = step.OriginalBaseDirectoryVersionId
                                                            Accumulated = computedAgainstBaseDirectoryVersionId
                                                            Incoming = step.OriginalPromotion.DirectoryVersionId
                                                        }
                                            }

                                        Error(Blocked(reason, artifactId, details))

                                    let saveReport reason appliedId =
                                        this.CreateConflictArtifact(
                                            step,
                                            reason,
                                            confidence,
                                            computedAgainstBaseDirectoryVersionId,
                                            metadata,
                                            manualDecisionsForStep,
                                            conflictFilesForArtifact,
                                            outcomesByPath,
                                            resolutionMethodByPath,
                                            mergedFilesByPath,
                                            appliedId
                                        )

                                    match blockedReason with
                                    | Some reason ->
                                        let! artifactId = saveReport reason.Message Option.None

                                        // A binary acceptance without content is invalid. With no earlier report to protect,
                                        // preserve the actionable refusal and the newly verified input roots for the retry.
                                        if reason = BinaryConflictRequiresOverrideContent && artifactId.IsNone then
                                            match latestBlock state.State with
                                            | Some(_, _, Some _) -> return Error ReviewNotSaved
                                            | _ -> return blocked reason Option.None
                                        elif manualDecisionsForStep.IsSome && artifactId.IsNone then
                                            return Error ReviewNotSaved
                                        else
                                            return blocked reason artifactId
                                    | Option.None ->
                                        let resolutionReason =
                                            if appliedByPolicy && confidence.IsSome then
                                                sprintf "Conflicts auto-resolved by policy at confidence %.2f." confidence.Value
                                            elif manualDecisionsForStep.IsSome then
                                                "Conflicts resolved through manual review decisions."
                                            else
                                                "Conflicts resolved."

                                        match!
                                            this.MaterializeMergedDirectoryVersion(
                                                repositoryDto,
                                                step,
                                                treesInMemory,
                                                baseSnapshot,
                                                oursSnapshot,
                                                theirsSnapshot,
                                                mergedFilesByPath,
                                                metadata
                                            )
                                        with
                                        | Ok appliedDirectoryVersionId ->
                                            let! artifactId = saveReport resolutionReason (Some appliedDirectoryVersionId)

                                            if manualDecisionsForStep.IsSome && artifactId.IsNone then
                                                return Error ReviewNotSaved
                                            else
                                                return Ok(appliedDirectoryVersionId, StepConflictStatus.AutoResolved, artifactId)
                                        | Error graceError -> return Error(Failed graceError.Error)
            }

        /// Stores a step's conflict report as an Artifact: its metadata, then its payload. Returns the ArtifactId only when
        /// both writes succeed; otherwise returns None, so callers never name a report that can't be read.
        member private this.CreateConflictArtifact
            (
                step: PromotionSetStep,
                reason: string,
                confidence: float option,
                computedAgainstBaseDirectoryVersionId: DirectoryVersionId,
                metadata: EventMetadata,
                manualDecisions: ConflictResolutionDecision list option,
                files: StepConflictFile list,
                outcomes: Dictionary<RelativePath, ConflictResolutionOutcome>,
                methods: Dictionary<RelativePath, ConflictResolutionMethod>,
                merged: Dictionary<RelativePath, FileVersion>,
                appliedId: DirectoryVersionId option
            ) : Task<ArtifactId option> =
            task {
                try
                    let reviewed = manualDecisions |> Option.bind (fun _ -> latestBlock state.State)

                    let analyses =
                        files
                        |> List.map (fun file ->
                            let path = file.FilePath

                            let outcome =
                                match outcomes.TryGetValue path with
                                | true, value -> Some value
                                | _ -> Option.None

                            let method =
                                match methods.TryGetValue path with
                                | true, value -> value
                                | _ -> ConflictResolutionMethod.None

                            let result =
                                match appliedId, merged.TryGetValue path with
                                | Some _, (true, value) -> Some value
                                | _ -> Option.None

                            storeAnalysis { FilePath = path; OriginalHunks = []; ProposedResolution = outcome; ResolutionMethod = method } (Some file) result)

                    let report =
                        {|
                            promotionSetId = promotionSetDto.PromotionSetId
                            targetBranchId = promotionSetDto.TargetBranchId
                            stepId = step.StepId
                            order = step.Order
                            reason = reason
                            confidence = confidence
                            computedAgainstBaseDirectoryVersionId = computedAgainstBaseDirectoryVersionId
                            originalBaseDirectoryVersionId = step.OriginalBaseDirectoryVersionId
                            originalPromotionDirectoryVersionId = step.OriginalPromotion.DirectoryVersionId
                            inventory = files |> List.map entryFor
                            blockedCorrelationId = if appliedId.IsNone then Some metadata.CorrelationId else Option.None
                            reviewedReportId = reviewed |> Option.bind (fun (_, _, id) -> id)
                            reviewedBlockId = reviewed |> Option.map (fun (event, _, _) -> event.Metadata.CorrelationId)
                            reviewer = reviewed |> Option.map (fun _ -> metadata.Principal)
                            correlationId = metadata.CorrelationId
                            appliedDirectoryVersionId = appliedId
                            conflicts = analyses
                            manualDecisions =
                                (manualDecisions
                                 |> Option.defaultValue []
                                 |> List.map (fun decision ->
                                     {|
                                         filePath = decision.FilePath
                                         accepted = decision.Accepted
                                         overrideContentArtifactId = decision.OverrideContentArtifactId
                                         selectedVersion = decision.SelectedVersion
                                         resultFile =
                                             if appliedId.IsNone || String.IsNullOrWhiteSpace decision.FilePath then
                                                 Option.None
                                             else
                                                 match merged.TryGetValue(normalizeFilePath decision.FilePath) with
                                                 | true, file ->
                                                     Some
                                                         {
                                                             Path = file.RelativePath
                                                             Sha256 = file.Sha256Hash
                                                             Blake3 = file.Blake3Hash
                                                             Binary = file.IsBinary
                                                         }
                                                 | _ -> Option.None
                                     |}))
                        |}

                    let reportJson = serialize report
                    let artifactId: ArtifactId = Guid.NewGuid()
                    let nowUtc = getCurrentInstant().InUtc()

                    let blobPath = sprintf "grace-artifacts/%04i/%02i/%02i/%02i/%O" nowUtc.Year nowUtc.Month nowUtc.Day nowUtc.Hour artifactId

                    let artifactMetadata: ArtifactMetadata =
                        { ArtifactMetadata.Default with
                            ArtifactId = artifactId
                            OwnerId = promotionSetDto.OwnerId
                            OrganizationId = promotionSetDto.OrganizationId
                            RepositoryId = promotionSetDto.RepositoryId
                            ArtifactType = ArtifactType.ConflictReport
                            MimeType = "application/json"
                            Size = int64 (Encoding.UTF8.GetByteCount reportJson)
                            BlobPath = blobPath
                            CreatedAt = getCurrentInstant ()
                            CreatedBy = UserId metadata.Principal
                        }

                    let artifactActorProxy = Artifact.CreateActorProxy artifactId promotionSetDto.RepositoryId this.correlationId

                    // Stamp the owning PromotionSet at creation so public fanout re-checks it without relying on ActorId.
                    let artifactEventMetadata = this.WithActorMetadata metadata
                    artifactEventMetadata.Properties[nameof PromotionSetId] <- $"{promotionSetDto.PromotionSetId}"

                    match! artifactActorProxy.Handle (ArtifactCommand.Create(ArtifactCreated.FromMetadata artifactMetadata)) artifactEventMetadata with
                    | Ok _ ->
                        match! this.UploadArtifactPayload(blobPath, reportJson, metadata) with
                        | Ok() -> return Option.Some artifactId
                        | Error uploadError ->
                            // The metadata stays, but without its payload the report can't be read, so it isn't named.
                            log.LogWarning(
                                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Conflict artifact metadata was created but payload upload failed for PromotionSetId {PromotionSetId}; ArtifactId {ArtifactId} will not be recorded as the conflict report. Error: {GraceError}.",
                                getCurrentInstantExtended (),
                                getMachineName,
                                metadata.CorrelationId,
                                promotionSetDto.PromotionSetId,
                                artifactId,
                                uploadError
                            )

                            return Option.None
                    | Error graceError ->
                        log.LogWarning(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Failed to persist conflict artifact metadata for PromotionSetId {PromotionSetId}. Error: {GraceError}.",
                            getCurrentInstantExtended (),
                            getMachineName,
                            metadata.CorrelationId,
                            promotionSetDto.PromotionSetId,
                            graceError
                        )

                        return Option.None
                with ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Exception while creating conflict artifact for PromotionSetId {PromotionSetId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        metadata.CorrelationId,
                        promotionSetDto.PromotionSetId
                    )

                    return Option.None
            }

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime (getActorActivationMessage state.RecordExists)

            // Replay the same stored events used by the live projection.
            promotionSetDto <- state.State |> Seq.fold projectEvent promotionSetDto
            interrupted <- state.State |> Seq.tryLast |> Option.bind captureStart

            committedTerminal <- appliedReference state.State
            committedEverApplied <- everApplied state.State
            Task.CompletedTask

        interface IGraceReminderWithGuidKey with
            /// Schedules schedule reminder async work for the PromotionSet actor.
            member this.ScheduleReminderAsync reminderType delay reminderState correlationId =
                task {
                    let reminderDto =
                        ReminderDto.Create
                            actorName
                            $"{this.IdentityString}"
                            promotionSetDto.OwnerId
                            promotionSetDto.OrganizationId
                            promotionSetDto.RepositoryId
                            reminderType
                            (getFutureInstant delay)
                            reminderState
                            correlationId

                    do! createReminder reminderDto
                }
                :> Task

            /// Handles receive reminder async callbacks for the PromotionSet actor.
            member this.ReceiveReminderAsync(reminder: ReminderDto) : Task<Result<unit, GraceError>> =
                task {
                    this.correlationId <- reminder.CorrelationId

                    return
                        Error(
                            (GraceError.Create
                                $"{actorName} does not process reminder type {getDiscriminatedUnionCaseName reminder.ReminderType} with state {getDiscriminatedUnionCaseName reminder.State}."
                                this.correlationId)
                                .enhance("IsRetryable", "false")
                        )
                }

        /// Requests deactivation so the next call reloads the durable events and ETag together.
        member private this.RetireActivation() = this.DeactivateOnIdle()

        /// Persists a PromotionSet event before updating the projection and publishing it.
        member private this.ApplyEvent(promotionSetEvent: PromotionSetEvent, ?details: BlockedDetails, ?identity: RecomputeIdentity) =
            task {
                let normalizedMetadata = this.WithActorMetadata promotionSetEvent.Metadata
                let normalizedEvent = { promotionSetEvent with Metadata = normalizedMetadata }
                let correlationId = normalizedMetadata.CorrelationId

                try
                    let events = state.State
                    let index = events.Count

                    events.Add(
                        {
                            Event = normalizedEvent.Event
                            Metadata = normalizedMetadata
                            BlockedDetails = System.Text.Json.Serialization.Skippable.ofOption details
                            RecomputeIdentity = System.Text.Json.Serialization.Skippable.ofOption identity
                        }
                    )

                    try
                        do! state.WriteStateAsync()
                    with ex ->
                        // The write may have committed. Discard only the local append.
                        outcomeUnknown <- true
                        this.RetireActivation()
                        events.RemoveAt(index)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex)

                    promotionSetDto <- projectEvent promotionSetDto events[index]
                    interrupted <- captureStart events[index]

                    match normalizedEvent.Event with
                    | PromotionSetEventType.Applied id ->
                        committedTerminal <- Some id
                        committedEverApplied <- true
                    // Only the marked recompute reopens a privately applied set (Decision 25A), matching appliedReference
                    // on activation. Its earlier terminal stays in history.
                    | _ when reopensAppliedSet events[index] -> committedTerminal <- Option.None
                    | _ -> ()

                    let graceEvent = GraceEvent.PromotionSetEvent normalizedEvent
                    do! publishGraceEvent graceEvent normalizedMetadata
                    return this.BuildSuccess("Promotion set command succeeded.", correlationId)
                with ex ->
                    log.LogError(
                        ex,
                        "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Failed to apply event for PromotionSetId: {PromotionSetId}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        correlationId,
                        promotionSetDto.PromotionSetId
                    )

                    return
                        Error(
                            (GraceError.CreateWithException ex "Failed while applying PromotionSet event." correlationId)
                                .enhance(nameof RepositoryId, promotionSetDto.RepositoryId)
                                .enhance(nameof PromotionSetId, promotionSetDto.PromotionSetId)
                        )
            }

        /// Replaying earlier steps can create a fresh root for identical content.
        member private this.SameRootContent(saved: DirectoryVersionId, current: DirectoryVersionId) =
            let identity id =
                task {
                    let! dto = (DirectoryVersion.CreateActorProxy id promotionSetDto.RepositoryId this.correlationId).Get this.correlationId

                    let root = dto.DirectoryVersion

                    if
                        dto.DeletedAt.IsSome
                        || root.DirectoryVersionId <> id
                        || root.RepositoryId <> promotionSetDto.RepositoryId
                        || String.IsNullOrWhiteSpace root.Sha256Hash
                        || String.IsNullOrWhiteSpace root.Blake3Hash
                    then
                        return Option.None
                    else
                        return Some(root.Sha256Hash, root.Blake3Hash)
                }

            task {
                if saved = current then
                    return true
                elif saved = DirectoryVersionId.Empty || current = DirectoryVersionId.Empty then
                    return false
                else
                    let! previous = identity saved
                    let! actual = identity current
                    return previous.IsSome && previous = actual
            }

        /// Drop stale choices before validating artifacts. Normal recomputation records any remaining conflicts.
        member private this.CurrentDecisions(inputs: BlockedInputs, step: PromotionSetStep, accumulated, decisions: ConflictResolutionDecision list) =
            task {
                let! sameBase = this.SameRootContent(inputs.Base, step.OriginalBaseDirectoryVersionId)
                let! sameIncoming = this.SameRootContent(inputs.Incoming, step.OriginalPromotion.DirectoryVersionId)
                let! sameAccumulated = this.SameRootContent(inputs.Accumulated, accumulated)

                return
                    if sameBase && sameIncoming && sameAccumulated then
                        Some decisions
                    else
                        Option.None
            }

        /// Validate the inspected versions before RecomputeStarted or any content writes. Reuse these trees in the selected step.
        member private this.CheckVersionChoices
            (inputs: BlockedInputs option, decisions: ConflictResolutionDecision list, snapshots: Dictionary<DirectoryVersionId, DirectorySnapshot>)
            =
            task {
                match inputs with
                | Option.None -> return Error "The conflict inputs changed. Recompute the PromotionSet before inspecting conflicts again."
                | Some roots ->
                    let mutable failure = Option.None

                    for id in [ roots.Base; roots.Accumulated; roots.Incoming ] do
                        if failure.IsNone && not (snapshots.ContainsKey id) then
                            match! this.LoadDirectorySnapshot(snapshots, id) with
                            | Error error -> failure <- Some error.Error
                            | Ok snapshot -> snapshots.Add(id, snapshot)

                    match failure with
                    | Some error -> return Error error
                    | _ ->
                        return
                            planFiles snapshots[roots.Base].FilesByPath snapshots[roots.Accumulated].FilesByPath snapshots[roots.Incoming].FilesByPath decisions
                            |> Result.bind (fun (_, remaining) ->
                                if remaining |> Seq.exists needsVersion then
                                    Error "Choose an existing version for each conflicting spelling."
                                else
                                    Ok())
            }

        /// Keep admission until every coordinator continuation, including failure handling, returns.
        member private this.RecomputeSteps
            (metadata: EventMetadata, reason: string option, manualResolution: (PromotionSetStepId * ConflictResolutionDecision list) option)
            =
            task {
                match RecomputeCompletion.registry.TryEnter() with
                | Option.None -> return this.BuildError(RecomputeCompletion.Stopping, metadata.CorrelationId)
                | Some reservation ->
                    use admission = reservation
                    return! this.RunRecompute(metadata, reason, manualResolution, admission.Identity)
            }

        /// Compute under the reservation shared by all four entry points.
        member private this.RunRecompute
            (
                metadata: EventMetadata,
                reason: string option,
                manualResolution: (PromotionSetStepId * ConflictResolutionDecision list) option,
                identity: RecomputeIdentity
            ) =
            task {
                if promotionSetDto.StepsComputationStatus = StepsComputationStatus.Computing then
                    return this.BuildError("PromotionSet steps are already computing.", metadata.CorrelationId)
                else
                    match! this.GetCurrentTerminalPromotion() with
                    | Option.None -> return this.BuildError("The installed Promotion cannot be used by this PromotionSet.", metadata.CorrelationId)
                    // The reopen check saw a private terminal, but the set's own terminal was revealed and became current
                    // before this read. It isn't stale, so the set stays applied.
                    | Some(currentTerminalReferenceId, _, _) when
                        (metadataProperty metadata ReopensAppliedReferenceId).IsSome
                        && committedTerminal = Some currentTerminalReferenceId
                        ->
                        return this.BuildSuccess("PromotionSet was already applied.", metadata.CorrelationId, PromotionSetStatus.Succeeded)
                    | Some(currentTerminalReferenceId, targetBaseDirectoryVersionId, _) ->

                        // RecomputeStarted replaces the projected terminal, so capture the inspected inputs first.
                        let inspectedBlock = latestBlock state.State

                        let savedReport =
                            lazy
                                (task {
                                    match inspectedBlock with
                                    | Some(item, _, Some id) ->
                                        match System.Text.Json.Serialization.Skippable.toOption item.BlockedDetails with
                                        | Some details ->
                                            use deadline = new Threading.CancellationTokenSource(min 30000 maxStepTimeMilliseconds)

                                            return!
                                                this.TryReadReport(
                                                    id,
                                                    details,
                                                    item.Metadata.CorrelationId,
                                                    (fun _ -> true),
                                                    false,
                                                    this.DownloadReport,
                                                    deadline.Token
                                                )
                                        | _ -> return Option.None
                                    | _ -> return Option.None
                                })

                        let inspectedInputs =
                            match manualResolution with
                            | Some(stepId, _) when promotionSetDto.ComputedAgainstParentTerminalPromotionReferenceId = Some currentTerminalReferenceId ->
                                inspectedBlock
                                |> Option.bind (fun (item, _, _) -> System.Text.Json.Serialization.Skippable.toOption item.BlockedDetails)
                                |> Option.filter (fun details -> details.StepId = stepId)
                                |> Option.bind (fun details -> System.Text.Json.Serialization.Skippable.toOption details.Inputs)
                            | _ -> Option.None

                        if
                            manualResolution.IsNone
                            && promotionSetDto.StepsComputationStatus = StepsComputationStatus.Computed
                            && this.MatchesBase(currentTerminalReferenceId, targetBaseDirectoryVersionId)
                        then
                            return this.BuildSuccess("PromotionSet steps are already computed against the current terminal promotion.", metadata.CorrelationId)
                        else
                            let inspectedTrees = Dictionary<DirectoryVersionId, DirectorySnapshot>()

                            let beginRecompute =
                                task {
                                    let! validation =
                                        match manualResolution with
                                        | Some(_, decisions) when
                                            (decisions
                                             |> List.exists (fun d ->
                                                 System.Text.Json.Serialization.Skippable.toOption d.SelectedVersion
                                                 |> Option.isSome))
                                            || (latestBlock state.State
                                                |> Option.exists (function
                                                    | _, StoredVersionRequired _, _ -> true
                                                    | _ -> false))
                                            ->
                                            this.CheckVersionChoices(inspectedInputs, decisions, inspectedTrees)
                                        | _ -> Task.FromResult(Ok())

                                    // A named report that cannot be read should remain available for retry.
                                    // With no report, let recomputation check the current inputs and classify binary or text conflicts.
                                    let! validation =
                                        match validation, manualResolution, inspectedBlock with
                                        | Ok(), Some(stepId, decisions), Some(_, _, Some _) when
                                            inspectedInputs.IsSome
                                            && (decisions
                                                |> List.exists (fun d ->
                                                    d.Accepted
                                                    && d.OverrideContentArtifactId.IsNone
                                                    && (System.Text.Json.Serialization.Skippable.toOption d.SelectedVersion).IsNone))
                                            ->
                                            task {
                                                let! entries = savedReport.Value
                                                return if entries.IsSome then Ok() else Error (SavedProposalUnavailable stepId).Message
                                            }
                                        | _ -> Task.FromResult validation

                                    match validation with
                                    | Error message -> return this.BuildError(message, metadata.CorrelationId)
                                    | Ok() ->
                                        return!
                                            this.ApplyEvent(
                                                { Event = PromotionSetEventType.RecomputeStarted currentTerminalReferenceId; Metadata = metadata },
                                                identity = identity
                                            )
                                }

                            match! beginRecompute with
                            | Error graceError -> return Error graceError
                            | Ok _ ->
                                let computedSteps = ResizeArray<PromotionSetStep>()
                                // A successful recomputation can still have discarded the caller's decisions.
                                let mutable staleDecisions = manualResolution.IsSome && inspectedInputs.IsNone
                                let staleMessage = "The receiving Branch or conflict inputs changed. Your decisions were not applied."
                                let mutable recomputeFailure: RecomputeFailure option = Option.None

                                // Only computation can become RecomputeFailed. A terminal save may already have committed.
                                try
                                    let! conflictResolutionPolicy = this.GetConflictResolutionPolicy()
                                    let! repositoryDto = this.GetRepositoryDto()

                                    let orderedSteps = promotionSetDto.Steps |> List.sortBy (fun step -> step.Order)

                                    // Lives only for this computation, so a retry or a restart loads everything again.
                                    let treesInMemory = Dictionary<DirectoryVersionId, DirectorySnapshot>()
                                    let mutable currentHeadDirectoryVersionId = targetBaseDirectoryVersionId
                                    let mutable index = 0
                                    let recomputeStopwatch = Stopwatch.StartNew()

                                    if orderedSteps.Length > maxStepsPerRecompute then
                                        recomputeFailure <-
                                            Option.Some(Failed($"Recompute exceeded configured step budget ({orderedSteps.Length} > {maxStepsPerRecompute})."))

                                    while index < orderedSteps.Length && recomputeFailure.IsNone do
                                        let struct (limitMilliseconds, elapsedMilliseconds) =
                                            match this.RecomputeBudgetOverride with
                                            | Some(limit, elapsed) -> struct (limit, elapsed ())
                                            | Option.None -> struct (maxTotalTimeMilliseconds, recomputeStopwatch.ElapsedMilliseconds)

                                        let currentStep = orderedSteps[index]
                                        let stepStopwatch = Stopwatch.StartNew()

                                        let! hydratedStepResult =
                                            hydrateWithinRecomputeBudget elapsedMilliseconds limitMilliseconds metadata.CorrelationId (fun () ->
                                                this.HydrateStepProvenance currentStep)

                                        match hydratedStepResult with
                                        | Error graceError -> recomputeFailure <- Option.Some(Failed graceError.Error)
                                        | Ok hydratedStep ->
                                            let computedAgainstBaseDirectoryVersionId = currentHeadDirectoryVersionId

                                            let! manualDecisionsForStep =
                                                match manualResolution, inspectedInputs with
                                                | Some(resolvedStepId, decisions), Some inputs when resolvedStepId = hydratedStep.StepId ->
                                                    this.CurrentDecisions(inputs, hydratedStep, computedAgainstBaseDirectoryVersionId, decisions)
                                                | _ -> Task.FromResult Option.None

                                            match manualResolution with
                                            | Some(stepId, _) when stepId = hydratedStep.StepId -> staleDecisions <- manualDecisionsForStep.IsNone
                                            | _ -> ()

                                            if manualDecisionsForStep.IsSome then
                                                for pair in inspectedTrees do
                                                    treesInMemory[pair.Key] <- pair.Value

                                            let hasManualOverride =
                                                manualDecisionsForStep
                                                |> Option.defaultValue []
                                                |> List.exists (fun decision -> decision.Accepted && decision.OverrideContentArtifactId.IsSome)

                                            let! manualOverrideValidation =
                                                if hasManualOverride then
                                                    this.ValidateManualOverrideArtifacts(manualDecisionsForStep |> Option.defaultValue [], metadata)
                                                else
                                                    Task.FromResult(Ok())

                                            match manualOverrideValidation with
                                            | Error graceError -> recomputeFailure <- Option.Some(Failed graceError.Error)
                                            | Ok() ->
                                                let! stepComputationResult =
                                                    this.ComputeAppliedDirectoryVersionForStep(
                                                        hydratedStep,
                                                        treesInMemory,
                                                        computedAgainstBaseDirectoryVersionId,
                                                        conflictResolutionPolicy,
                                                        manualDecisionsForStep,
                                                        savedReport,
                                                        repositoryDto,
                                                        metadata
                                                    )

                                                match stepComputationResult with
                                                | Ok(appliedDirectoryVersionId, conflictStatus, conflictArtifactId) ->
                                                    let computedStep =
                                                        { hydratedStep with
                                                            ComputedAgainstBaseDirectoryVersionId = computedAgainstBaseDirectoryVersionId
                                                            AppliedDirectoryVersionId = appliedDirectoryVersionId
                                                            ConflictSummaryArtifactId = conflictArtifactId
                                                            ConflictStatus = conflictStatus
                                                        }

                                                    computedSteps.Add(computedStep)
                                                    currentHeadDirectoryVersionId <- computedStep.AppliedDirectoryVersionId
                                                | Error stepFailure -> recomputeFailure <- Option.Some stepFailure

                                        if
                                            recomputeFailure.IsNone
                                            && stepStopwatch.ElapsedMilliseconds > int64 maxStepTimeMilliseconds
                                        then
                                            recomputeFailure <-
                                                Option.Some(
                                                    Failed(
                                                        $"Step {currentStep.StepId} exceeded step time budget ({stepStopwatch.ElapsedMilliseconds} ms > {maxStepTimeMilliseconds} ms)."
                                                    )
                                                )

                                        index <- index + 1
                                with ex ->
                                    recomputeFailure <- Some(Failed "An unexpected error interrupted computation. Recompute the PromotionSet.")

                                    log.LogError(
                                        ex,
                                        "PromotionSet {PromotionSetId} recomputation failed. CorrelationId: {CorrelationId}",
                                        promotionSetDto.PromotionSetId,
                                        metadata.CorrelationId
                                    )

                                match recomputeFailure with
                                | Option.None ->
                                    match!
                                        this.ApplyEvent
                                            {
                                                Event = PromotionSetEventType.StepsUpdated(computedSteps |> Seq.toList, currentTerminalReferenceId)
                                                Metadata = metadata
                                            }
                                    with
                                    | Ok _ when staleDecisions -> return this.BuildError($"{staleMessage} No conflicts remain.", metadata.CorrelationId)
                                    | Ok graceReturnValue -> return Ok graceReturnValue
                                    | Error graceError -> return Error graceError
                                | Option.Some(Blocked(reason, artifactId, details)) ->
                                    match! this.ApplyEvent({ Event = PromotionSetEventType.Blocked(reason, artifactId); Metadata = metadata }, details) with
                                    | Ok _ when staleDecisions ->
                                        return
                                            this.BuildError(
                                                $"{staleMessage} To inspect the current conflicts, run grace promotion-set conflicts show --promotion-set {promotionSetDto.PromotionSetId}",
                                                metadata.CorrelationId
                                            )
                                    | Ok _ -> return this.BuildError(reason.Message, metadata.CorrelationId)
                                    | Error graceError -> return Error graceError
                                | Some ReviewNotSaved ->
                                    // Keep the inspected input identities and report. A retry gets a fresh block ID.
                                    match inspectedBlock with
                                    | Some(previous, reason, report) ->
                                        match!
                                            this.ApplyEvent(
                                                { Event = PromotionSetEventType.Blocked(reason, report); Metadata = metadata },
                                                ?details = System.Text.Json.Serialization.Skippable.toOption previous.BlockedDetails
                                            )
                                        with
                                        | Ok _ ->
                                            return
                                                this.BuildError(
                                                    "Grace could not save the review. Inspect the blocked step and retry your decisions.",
                                                    metadata.CorrelationId
                                                )
                                        | Error error -> return Error error
                                    | _ -> return this.BuildError("Grace could not save the review.", metadata.CorrelationId)
                                | Option.Some(Failed reasonText) ->
                                    match!
                                        this.ApplyEvent
                                            { Event = PromotionSetEventType.RecomputeFailed(reasonText, currentTerminalReferenceId); Metadata = metadata }
                                    with
                                    | Ok _ -> return this.BuildError(reasonText, metadata.CorrelationId)
                                    | Error graceError -> return Error graceError
            }

        /// Writes the Promotion for one applied step. Besides its membership and terminal links, it records BasedOn: the
        /// Promotion this step was computed against, so it can later serve as another PromotionSet's input. An empty
        /// `basedOnReferenceId` means the target Branch had no Promotion to compute against, and no BasedOn is written.
        member private this.CreatePromotionReference(step: PromotionSetStep, isTerminal: bool, basedOnReferenceId: ReferenceId, metadata: EventMetadata) =
            task {
                let directoryVersionActorProxy =
                    DirectoryVersion.CreateActorProxy step.AppliedDirectoryVersionId promotionSetDto.RepositoryId this.correlationId

                let! directoryVersionDto = directoryVersionActorProxy.Get this.correlationId

                if directoryVersionDto.DirectoryVersion.DirectoryVersionId = DirectoryVersionId.Empty then
                    return
                        Error(
                            (GraceError.Create "Applied directory version does not exist." metadata.CorrelationId)
                                .enhance(nameof PromotionSetStepId, step.StepId)
                                .enhance(nameof DirectoryVersionId, step.AppliedDirectoryVersionId)
                        )
                else
                    let referenceId =
                        buildPromotionReferenceId
                            promotionSetDto.PromotionSetId
                            (if basedOnReferenceId = ReferenceId.Empty then
                                 step.ComputedAgainstBaseDirectoryVersionId
                             else
                                 basedOnReferenceId)
                            step
                            isTerminal

                    let links = ResizeArray<ReferenceLinkType>()
                    links.Add(ReferenceLinkType.IncludedInPromotionSet promotionSetDto.PromotionSetId)

                    if isTerminal then
                        links.Add(ReferenceLinkType.PromotionSetTerminal promotionSetDto.PromotionSetId)

                    if basedOnReferenceId <> ReferenceId.Empty then
                        links.Add(ReferenceLinkType.BasedOn basedOnReferenceId)

                    let referenceMetadata = this.WithActorMetadata metadata
                    referenceMetadata.Properties["ActorId"] <- $"{referenceId}"
                    referenceMetadata.Properties[nameof BranchId] <- $"{promotionSetDto.TargetBranchId}"
                    referenceMetadata.Properties["InheritedVisibility"] <- $"{promotionSetDto.Visibility}"
                    referenceMetadata.Properties["InheritedOwnership"] <- $"{promotionSetDto.Ownership}"

                    promotionSetDto.CreatorUserId
                    |> Option.iter (fun creatorUserId -> referenceMetadata.Properties["InheritedCreatorUserId"] <- $"{creatorUserId}")


                    referenceMetadata.Properties[Grace.Actors.Reference.ReferenceCreatedRequiresBrokerAcceptanceProperty] <- Boolean.TrueString

                    let referenceActorProxy = Reference.CreateActorProxy referenceId promotionSetDto.RepositoryId this.correlationId
                    let referenceText = ReferenceText $"PromotionSet {promotionSetDto.PromotionSetId} Step {step.Order}"

                    let referenceCommand =
                        ReferenceCommand.Create(
                            referenceId,
                            promotionSetDto.OwnerId,
                            promotionSetDto.OrganizationId,
                            promotionSetDto.RepositoryId,
                            promotionSetDto.TargetBranchId,
                            step.AppliedDirectoryVersionId,
                            directoryVersionDto.DirectoryVersion.Sha256Hash,
                            directoryVersionDto.DirectoryVersion.Blake3Hash,
                            ReferenceType.Promotion,
                            referenceText,
                            links,
                            Option<_>.None
                        )

                    match! referenceActorProxy.Handle referenceCommand referenceMetadata with
                    | Ok result -> return Ok result.ReturnValue
                    | Error graceError -> return Error graceError
            }

        /// Validates required validations pass before the operation continues.
        member private this.EnsureRequiredValidationsPass(metadata: EventMetadata) =
            task {
                let! requiredValidations = getRequiredValidations promotionSetDto.RepositoryId promotionSetDto.TargetBranchId this.correlationId

                if requiredValidations.IsEmpty then
                    return Ok()
                else
                    let! missingOrFailing =
                        getMissingValidations
                            promotionSetDto.RepositoryId
                            promotionSetDto.PromotionSetId
                            promotionSetDto.StepsComputationAttempt
                            requiredValidations
                            this.correlationId

                    if missingOrFailing.IsEmpty then
                        return Ok()
                    else
                        let details =
                            missingOrFailing
                            |> List.map (fun validation -> $"{validation.Name}:{validation.Version}")
                            |> String.concat ", "

                        return
                            Error(
                                (GraceError.Create
                                    $"Required validations have not passed for StepsComputationAttempt {promotionSetDto.StepsComputationAttempt}: {details}."
                                    metadata.CorrelationId)
                                    .enhance(nameof PromotionSetId, promotionSetDto.PromotionSetId)
                                    .enhance("StepsComputationAttempt", promotionSetDto.StepsComputationAttempt)
                            )
            }

        /// Returns approval request from durable history data from the PromotionSet actor state or related storage.
        member private this.GetApprovalRequestFromDurableHistory(approvalRequestId: ApprovalRequestId, scope: ApprovalScope, correlationId: CorrelationId) =
            task {
                let actor = ApprovalRequest.CreateActorProxy approvalRequestId scope.RepositoryId correlationId
                let! requestJson = actor.GetJson correlationId

                match requestJson with
                | Option.Some json when String.IsNullOrWhiteSpace json |> not -> return Option.Some(deserialize<ApprovalRequest> json)
                | _ ->
                    let! events = actor.GetEvents correlationId

                    let request =
                        events
                        |> Seq.filter (fun event -> isNull (box event) |> not)
                        |> Seq.filter (fun event -> isNull (box event.Event) |> not)
                        |> Seq.fold
                            (fun current event -> Grace.Types.Webhooks.ApprovalRequest.UpdateDto event current)
                            Grace.Types.Webhooks.ApprovalRequest.Default

                    if request.ApprovalRequestId = ApprovalRequestId.Empty then
                        return Option.None
                    else
                        return Option.Some request
            }

        /// Builds pending approval request data needed by the PromotionSet actor.
        member private this.CreatePendingApprovalRequest(request: ApprovalRequest, metadata: EventMetadata) =
            task {
                let scope = request.Scope
                let approvalRequestId = request.ApprovalRequestId
                let actor = ApprovalRequest.CreateActorProxy approvalRequestId scope.RepositoryId this.correlationId

                let! createResult = actor.Create request metadata

                match createResult with
                | Error graceError -> return Error graceError
                | Ok result ->
                    let request = result.ReturnValue.Request
                    let indexActor = ApprovalRequest.CreateIndexActorProxy scope this.correlationId

                    let! indexResult = indexActor.RegisterRequest(request, metadata)

                    match indexResult with
                    | Error graceError -> return Error graceError
                    | Ok _ -> return Ok request
            }

        /// Validates approval allows apply before the operation continues. An ApprovalRequest saved here records
        /// `callerUserId` as its creator, or the metadata's Principal when there is no Grace user.
        member private this.EnsureApprovalAllowsApply
            (approvalPolicies: PromotionSetApprovalPolicySnapshot list, callerUserId: UserId option, metadata: EventMetadata)
            =
            task {
                let! currentApprovalPoliciesResult =
                    currentApprovalPoliciesForGate (this.GetApprovalPolicySnapshotResolver()) promotionSetDto approvalPolicies metadata.CorrelationId

                match currentApprovalPoliciesResult with
                | Error graceError -> return Error graceError
                | Ok currentApprovalPolicies ->
                    match selectApprovalPolicyOrInvalid promotionSetDto currentApprovalPolicies with
                    | Error(InvalidMatchingApprovalPolicy invalidPolicy) ->
                        let summary =
                            approvalSummary
                                promotionSetDto
                                invalidPolicy
                                Option.None
                                PromotionSetApprovalState.Stale
                                (Option.Some "Approval policy is invalid for apply because RequiredResponder is blank or policy identity is invalid.")

                        return
                            Error(
                                (GraceError.Create
                                    "Approval policy is invalid for apply because RequiredResponder is blank or policy identity is invalid."
                                    metadata.CorrelationId)
                                |> withApprovalSummary summary
                            )
                    | Error(MultipleMatchingApprovalPolicies matchingPolicies) ->
                        let summary =
                            { (PromotionSetApprovalSummary.NotRequired
                                  promotionSetDto.PromotionSetId
                                  promotionSetDto.TargetBranchId
                                  promotionSetDto.StepsComputationAttempt) with
                                State = PromotionSetApprovalState.Stale
                                Reason = Option.Some "Multiple enabled approval policies match promotion apply scope; apply requires exactly one."
                            }

                        return
                            Error(
                                ((GraceError.Create
                                    "Multiple enabled approval policies match promotion apply scope; apply requires exactly one."
                                    metadata.CorrelationId)
                                    .enhance("ApprovalPolicyCount", matchingPolicies.Length))
                                |> withApprovalSummary summary
                            )
                    | Ok Option.None ->
                        return
                            Ok(
                                PromotionSetApprovalSummary.NotRequired
                                    promotionSetDto.PromotionSetId
                                    promotionSetDto.TargetBranchId
                                    promotionSetDto.StepsComputationAttempt
                            )
                    | Ok(Option.Some policy) ->
                        let scope = approvalScope promotionSetDto policy

                        let requestTemplate =
                            { Grace.Types.Webhooks.ApprovalRequest.Default with
                                ApprovalPolicyId = policy.ApprovalPolicyId
                                ApprovalPolicyVersion = policy.Version
                                Subject = approvalSubject
                                Scope = scope
                                RequiredResponder = policy.RequiredResponder
                                Status = ApprovalRequestStatus.Pending
                                CreatedBy = callerUserId |> Option.defaultValue (UserId metadata.Principal)
                                CreatedAt = metadata.Timestamp
                                ExpiresAt =
                                    policy.TimeoutSeconds
                                    |> Option.map (fun seconds -> metadata.Timestamp.Plus(Duration.FromSeconds(float seconds)))
                            }

                        let approvalRequestId = buildGeneratedApprovalRequestId requestTemplate
                        let! currentRequest = this.GetApprovalRequestFromDurableHistory(approvalRequestId, scope, metadata.CorrelationId)
                        let now = getCurrentInstant ()

                        match currentRequest with
                        | Option.Some request when not <| requestMatchesCurrentAttempt promotionSetDto policy request ->
                            let summary =
                                approvalSummary
                                    promotionSetDto
                                    policy
                                    (Option.Some request)
                                    PromotionSetApprovalState.Stale
                                    (Option.Some "Approval request is not valid for the current apply attempt.")

                            return
                                Error(
                                    (GraceError.Create "Approval request is not valid for the current apply attempt." metadata.CorrelationId)
                                    |> withApprovalSummary summary
                                )
                        | Option.Some request when request.Status = ApprovalRequestStatus.Approved && expirationIsValid now request ->
                            return Ok(approvalSummary promotionSetDto policy (Option.Some request) PromotionSetApprovalState.Approved Option.None)
                        | Option.Some request when request.Status = ApprovalRequestStatus.Pending && expirationIsValid now request ->
                            let summary =
                                approvalSummary
                                    promotionSetDto
                                    policy
                                    (Option.Some request)
                                    PromotionSetApprovalState.Pending
                                    (Option.Some "Approval is required before apply can continue.")

                            return
                                Error(
                                    (GraceError.Create "Approval is required before apply can continue." metadata.CorrelationId)
                                    |> withApprovalSummary summary
                                )
                        | Option.Some request ->
                            /// Coordinates state logic for the PromotionSet actor.
                            let state, message =
                                match request.Status with
                                | ApprovalRequestStatus.Rejected -> PromotionSetApprovalState.Rejected, "Approval request was rejected."
                                | ApprovalRequestStatus.Approved -> PromotionSetApprovalState.Stale, "Approval request is expired."
                                | ApprovalRequestStatus.Pending -> PromotionSetApprovalState.Stale, "Approval request is expired."

                            let summary = approvalSummary promotionSetDto policy (Option.Some request) state (Option.Some message)

                            return
                                Error(
                                    (GraceError.Create message metadata.CorrelationId)
                                    |> withApprovalSummary summary
                                )
                        | Option.None ->
                            match! this.CreatePendingApprovalRequest({ requestTemplate with ApprovalRequestId = approvalRequestId }, metadata) with
                            | Error graceError -> return Error graceError
                            | Ok request ->
                                let summary =
                                    approvalSummary
                                        promotionSetDto
                                        policy
                                        (Option.Some request)
                                        PromotionSetApprovalState.Pending
                                        (Option.Some "Approval is required before apply can continue.")

                                return
                                    Error(
                                        (GraceError.Create "Approval is required before apply can continue." metadata.CorrelationId)
                                        |> withApprovalSummary summary
                                    )
            }

        /// Compares the current steps with a Promotion, or with the inherited root when no Promotion is installed.
        member private _.MatchesBase(id, root) = stepsMatchBase promotionSetDto id root

        /// Only this attempt may commit. If the Branch times out, drain an already started callback before releasing the set.
        member private this.PublishTerminal(terminal: ReferenceDto, expected, root, metadata: EventMetadata) =
            task {
                let commit () = this.ApplyEvent { Event = PromotionSetEventType.Applied terminal.ReferenceId; Metadata = metadata }

                if promotionSetDto.Visibility <> ResourceVisibility.Public then
                    return! commit ()
                else
                    let branch = Branch.CreateActorProxy promotionSetDto.TargetBranchId promotionSetDto.RepositoryId metadata.CorrelationId
                    let attempt = Guid.NewGuid()
                    let mutable started: Task<GraceResult<string>> option = Option.None

                    let callback () =
                        task {
                            let writing = commit ()
                            started <- Some writing
                            let! _ = writing

                            return committedTerminal = Some terminal.ReferenceId && not outcomeUnknown
                        }

                    pendingCommit <- Some(attempt, terminal.ReferenceId, callback)

                    let! response =
                        task {
                            try
                                let! accepted =
                                    branch.PublishPromotionSet(promotionSetDto.PromotionSetId, attempt, expected, root, terminal, metadata.CorrelationId)

                                return Ok accepted
                            with ex ->
                                return Error ex
                        }

                    // Claim the callback in this turn before awaiting ApplyFailed. CommitApplied consumes
                    // the same slot before starting storage, so only one path can win.
                    let revoked =
                        match pendingCommit with
                        | Some(key, _, _) when key = attempt ->
                            pendingCommit <- Option.None
                            true
                        | _ -> false

                    match response, started with
                    | (Ok false | Error _), Option.None when revoked ->
                        let message =
                            match response with
                            | Error _ -> "The receiving Branch could not confirm the base. Apply again."
                            | _ -> "The receiving Branch changed. Apply again against its current Promotion."

                        match! this.ApplyEvent { Event = PromotionSetEventType.ApplyFailed message; Metadata = metadata } with
                        | Error error -> return Error error
                        | Ok _ -> return this.BuildError(message, metadata.CorrelationId)
                    | Ok true, Some writing -> return! writing
                    | _, writing ->
                        match writing with
                        | Some pending ->
                            let! _ = pending
                            ()
                        | _ -> ()

                        return this.BuildError("The PromotionSet publication outcome is unknown.", metadata.CorrelationId)
            }

        /// Returns an Apply refusal. When it refuses a resumed Apply (Decision 34R1A), it first stores ApplyFailed, as an
        /// uninterrupted Apply does when it fails after ApplyStarted, so the set leaves Running. Other refusals store nothing,
        /// and so does a refusal after a write in this turn has an unknown outcome: the next activation reloads the events.
        member private this.RefuseApply(refusal: GraceResult<string>, metadata: EventMetadata) =
            task {
                match refusal with
                | Error error when not outcomeUnknown && (interruptedApply state.State promotionSetDto).IsSome ->
                    match! this.ApplyEvent { Event = PromotionSetEventType.ApplyFailed error.Error; Metadata = metadata } with
                    | Error failure -> return Error failure
                    | Ok _ -> return refusal
                | _ -> return refusal
            }

        /// Applies promotion set changes to the PromotionSet actor state.
        member private this.ApplyPromotionSet(approvalPolicies: PromotionSetApprovalPolicySnapshot list, callerUserId: UserId option, metadata: EventMetadata) =
            task {
                if promotionSetDto.DeletedAt.IsSome then
                    return this.BuildError("PromotionSet has been deleted and cannot be applied.", metadata.CorrelationId)
                else
                    match! this.GetCurrentTerminalPromotion() with
                    | Option.None ->
                        return!
                            this.RefuseApply(this.BuildError("The installed Promotion cannot be used by this PromotionSet.", metadata.CorrelationId), metadata)
                    | Some(_, _, createdAt) when
                        promotionSetDto.Visibility = ResourceVisibility.Public
                        && metadata.Timestamp < createdAt
                        ->
                        return!
                            this.RefuseApply(
                                this.BuildError("The receiving Promotion is newer than this request. Apply again.", metadata.CorrelationId),
                                metadata
                            )
                    | Some(currentTerminalReferenceId, currentRoot, _) ->

                        let needsRecompute =
                            promotionSetDto.StepsComputationStatus <> StepsComputationStatus.Computed
                            || not (this.MatchesBase(currentTerminalReferenceId, currentRoot))

                        let mutable recomputeError: GraceError option = Option.None

                        if needsRecompute then
                            let! recomputeResult = this.RecomputeSteps(metadata, Option.Some "Apply requested on stale or uncomputed steps.", Option.None)

                            match recomputeResult with
                            | Ok _ -> ()
                            | Error graceError -> recomputeError <- Option.Some graceError

                        let mutable preconditionError: GraceError option = recomputeError

                        if
                            preconditionError.IsNone
                            && promotionSetDto.StepsComputationStatus <> StepsComputationStatus.Computed
                        then
                            preconditionError <- Option.Some(GraceError.Create "PromotionSet steps are not computed." metadata.CorrelationId)

                        if preconditionError.IsNone && promotionSetDto.Steps.IsEmpty then
                            preconditionError <- Option.Some(GraceError.Create "PromotionSet does not have any steps to apply." metadata.CorrelationId)

                        // Recompute performs its own read. A change during that read needs a fresh request timestamp.
                        if
                            preconditionError.IsNone
                            && not (this.MatchesBase(currentTerminalReferenceId, currentRoot))
                        then
                            preconditionError <-
                                Some(GraceError.Create "The receiving Branch changed during recomputation. Apply again." metadata.CorrelationId)

                        if preconditionError.IsNone then
                            match! this.EnsureRequiredValidationsPass metadata with
                            | Ok _ -> ()
                            | Error graceError -> preconditionError <- Option.Some graceError

                        if preconditionError.IsNone then
                            match! this.EnsureApprovalAllowsApply(approvalPolicies, callerUserId, metadata) with
                            | Ok _ -> ()
                            | Error graceError -> preconditionError <- Option.Some graceError

                        if preconditionError.IsSome then
                            return! this.RefuseApply(Error preconditionError.Value, metadata)
                        else
                            // Decision 34R1A: a resumed Apply keeps its stored start. A Recompute above replaced it.
                            let! started =
                                if (interruptedApply state.State promotionSetDto).IsSome then
                                    Task.FromResult(Ok())
                                else
                                    task {
                                        match! this.ApplyEvent { Event = PromotionSetEventType.ApplyStarted; Metadata = metadata } with
                                        | Ok _ -> return Ok()
                                        | Error graceError -> return Error graceError
                                    }

                            match started with
                            | Error graceError -> return Error graceError
                            | Ok() ->
                                let createdReferences = List<ReferenceDto>()

                                let orderedSteps = promotionSetDto.Steps |> List.sortBy (fun step -> step.Order)

                                let mutable applyError: GraceError option = Option.None
                                let mutable index = 0

                                // Each step was computed against the step before it; the first against the target's terminal Promotion.
                                let firstStepBasedOn =
                                    promotionSetDto.ComputedAgainstParentTerminalPromotionReferenceId
                                    |> Option.defaultValue ReferenceId.Empty

                                while index < orderedSteps.Length && applyError.IsNone do
                                    let step = orderedSteps[index]
                                    let isTerminal = index = (orderedSteps.Length - 1)

                                    let basedOnReferenceId = if index = 0 then firstStepBasedOn else createdReferences[index - 1].ReferenceId

                                    let! createReferenceResult = this.CreatePromotionReference(step, isTerminal, basedOnReferenceId, metadata)

                                    match createReferenceResult with
                                    | Ok reference -> createdReferences.Add(reference)
                                    | Error graceError -> applyError <- Option.Some graceError

                                    index <- index + 1

                                match applyError with
                                | Option.None ->
                                    let branchActorProxy =
                                        Branch.CreateActorProxy promotionSetDto.TargetBranchId promotionSetDto.RepositoryId this.correlationId

                                    if promotionSetDto.Visibility = ResourceVisibility.Public then
                                        do! branchActorProxy.MarkForRecompute metadata.CorrelationId

                                    let terminal = createdReferences[createdReferences.Count - 1]

                                    match!
                                        this.PublishTerminal(terminal, firstStepBasedOn, orderedSteps.Head.ComputedAgainstBaseDirectoryVersionId, metadata)
                                    with
                                    | Error graceError -> return Error graceError
                                    | Ok graceReturnValue ->
                                        if promotionSetDto.Visibility = ResourceVisibility.Public then
                                            do! branchActorProxy.MarkForRecompute metadata.CorrelationId

                                        let queueActorProxy =
                                            PromotionQueue.CreateActorProxy promotionSetDto.TargetBranchId promotionSetDto.RepositoryId this.correlationId

                                        let! queueExists = queueActorProxy.Exists metadata.CorrelationId

                                        if queueExists then
                                            let dequeueMetadata = this.WithActorMetadata metadata

                                            match! queueActorProxy.Handle (PromotionQueueCommand.Dequeue promotionSetDto.PromotionSetId) dequeueMetadata with
                                            | Ok _ -> ()
                                            | Error graceError ->
                                                log.LogWarning(
                                                    "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Failed to dequeue PromotionSetId {PromotionSetId} after apply. Error: {GraceError}",
                                                    getCurrentInstantExtended (),
                                                    getMachineName,
                                                    metadata.CorrelationId,
                                                    promotionSetDto.PromotionSetId,
                                                    graceError
                                                )

                                        return Ok graceReturnValue
                                | Option.Some graceError ->
                                    match! this.ApplyEvent { Event = PromotionSetEventType.ApplyFailed graceError.Error; Metadata = metadata } with
                                    | Ok _ -> return Error graceError
                                    | Error applyFailureError -> return Error applyFailureError
            }

        /// Reserve the activation before yielding. Queue the mutation on this same grain, so Get and other
        /// commands still wait for it. A lost reply must never release an operation that is still running.
        member private this.Admit(command, metadata: EventMetadata) =
            task {
                if running || admitted.IsSome || committing then
                    return Error(GraceError.Create OperationInProgress metadata.CorrelationId)
                else
                    let attempt = Guid.NewGuid()
                    admitted <- Some(attempt, command, metadata)

                    try
                        return! this.AsReference<IPromotionSetActor>().RunAdmitted attempt
                    finally
                        match admitted with
                        | Some(id, _, _) when id = attempt -> admitted <- Option.None
                        | _ -> ()
            }

        /// Never expose the process identity or an uncommitted attempt.
        member private _.InspectRecovery() =
            task {
                if promotionSetDto.StepsComputationStatus <> StepsComputationStatus.Computing then
                    return { RecomputeStatus = RecomputeStatus.NotComputing; RestartAttemptId = System.Text.Json.Serialization.Skippable.Skip }
                else
                    let snapshot = interrupted
                    let! result = RecomputeCompletion.inspect RecomputeCompletion.registry RecomputeCompletion.confirmed (snapshot |> Option.map fst)

                    if outcomeUnknown || snapshot <> interrupted then
                        return { RecomputeStatus = RecomputeStatus.Unconfirmed; RestartAttemptId = System.Text.Json.Serialization.Skippable.Skip }
                    else
                        return result
            }

        interface IPromotionSetActor with
            member this.RecomputeStatus() = this.InspectRecovery()

            /// Input replacement and conflict resolution can own a live reservation outside Admit.
            /// Refuse before queuing a self-call behind a coordinator whose final save may retire this activation.
            member this.RestartRecompute expected metadata =
                match interrupted with
                | Some(identity, _) when RecomputeCompletion.registry.Running identity ->
                    Task.FromResult(Error(GraceError.Create OperationInProgress metadata.CorrelationId))
                | _ -> this.Admit(PromotionSetCommand.RestartRecompute expected, metadata)

            /// Only the projection changes after a successful write. Leave the active correlation alone.
            member _.GetForOperation() = Task.FromResult promotionSetDto

            /// Admit an explicit or system-requested recomputation.
            member this.Recompute reason metadata = this.Admit(PromotionSetCommand.RecomputeStepsIfStale reason, metadata)

            /// Resolve policies through the existing Apply path.
            member this.Apply callerUserId metadata = this.Admit(PromotionSetCommand.Apply([], callerUserId), metadata)

            /// Consume the local request once. A delayed message cannot start work on another activation.
            member this.RunAdmitted attempt =
                task {
                    match admitted with
                    | Some(id, command, metadata) when id = attempt ->
                        admitted <- Option.None
                        running <- true

                        try
                            return! (this :> IPromotionSetActor).Handle command metadata
                        finally
                            running <- false
                    | _ -> return invalidOp "The PromotionSet operation is no longer pending."
                }

            /// Consume the waiting Apply callback once. A late or duplicate call cannot append Applied.
            member _.CommitApplied(attempt, terminal) =
                match pendingCommit with
                | Some(key, id, commit) when key = attempt && id = terminal ->
                    pendingCommit <- Option.None

                    task {
                        committing <- true

                        try
                            return! commit ()
                        finally
                            committing <- false
                    }
                | _ -> Task.FromResult false

            /// Both fields change in the same Orleans turn after storage acknowledges the append.
            member _.GetOutcome _ =
                if outcomeUnknown then
                    returnTask Option.None
                else
                    returnTask (
                        Some
                            {
                                CommittedStatus = promotionSetDto.Status
                                AppliedReferenceId = committedTerminal
                                CommitPending = pendingCommit.IsSome || committing
                                EverApplied = committedEverApplied
                            }
                    )

            /// Reports whether this PromotionSet actor has persisted state.
            member this.Exists correlationId =
                this.correlationId <- correlationId

                not <| promotionSetDto.PromotionSetId.Equals(PromotionSetId.Empty) |> returnTask

            /// Returns the current PromotionSet actor state snapshot.
            member this.Get correlationId =
                this.correlationId <- correlationId
                promotionSetDto |> returnTask

            /// A stored stream with no usable projection is still a record. Storage failures abort activation.
            member this.GetStored correlationId =
                this.correlationId <- correlationId

                if not state.RecordExists && state.State.Count = 0 then
                    Option.None
                else
                    Some promotionSetDto
                |> returnTask

            /// Pin every page to the saved command. A retry can reuse both the step and the computation counter.
            member this.InspectConflicts request correlationId =
                task {
                    this.correlationId <- correlationId

                    let current = latestBlock state.State

                    match current with
                    | Some(item, reason, artifact) when
                        promotionSetDto.Status = PromotionSetStatus.Blocked
                        && (String.IsNullOrEmpty request.BlockedCorrelationId
                            || request.BlockedCorrelationId = item.Metadata.CorrelationId)
                        ->
                        match System.Text.Json.Serialization.Skippable.toOption item.BlockedDetails with
                        | Option.None -> return Option.None
                        | Some details when promotionSetDto.Steps |> List.forall (fun step -> step.StepId <> details.StepId) -> return Option.None
                        | Some details ->
                            use deadline = new Threading.CancellationTokenSource(min 30000 maxStepTimeMilliseconds)

                            let! entries, status, recovery =
                                this.ReadInventory(request, details, item.Metadata.CorrelationId, artifact, this.DownloadReport, deadline.Token)

                            let page =
                                if not (String.IsNullOrEmpty request.Path) then
                                    entries |> List.filter (fun e -> matchesPath request.Path e.RelativePath)
                                elif request.PageSize = 0 then
                                    entries
                                else
                                    entries
                                    |> List.skip (min entries.Length request.Offset)
                                    |> List.truncate request.PageSize

                            let next = request.Offset + page.Length

                            let order = promotionSetDto.Steps |> List.findIndex (fun s -> s.StepId = details.StepId)

                            return
                                Some
                                    {
                                        PromotionSetId = promotionSetDto.PromotionSetId
                                        StepId = details.StepId
                                        Order = order + 1
                                        BlockedCorrelationId = item.Metadata.CorrelationId
                                        Reason = reason.Message
                                        ReportStatus = status
                                        TotalCount = details.TotalCount
                                        AvailableCount = entries.Length
                                        ReturnedCount = page.Length
                                        Complete = entries.Length = details.TotalCount && recovery.IsNone
                                        NextOffset =
                                            if
                                                request.PageSize > 0
                                                && String.IsNullOrEmpty request.Path
                                                && next < entries.Length
                                            then
                                                Some next
                                            else
                                                Option.None
                                        Recovery = recovery
                                        Entries = page
                                    }
                    | _ -> return Option.None
                }

            /// Returns the persisted PromotionSet event stream for replay or audit.
            member this.GetEvents correlationId =
                this.correlationId <- correlationId

                state.State.ConvertAll(fun item -> item.ToEvent()) :> IReadOnlyList<PromotionSetEvent>
                |> returnTask

            member this.CreatePromotionSet
                (promotionSetId, ownerId, organizationId, repositoryId, targetBranchId, visibility, ownership, creatorUserId, metadata)
                =
                task {
                    let command =
                        PromotionSetCommand.CreatePromotionSet(
                            promotionSetId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            targetBranchId,
                            visibility,
                            ownership,
                            creatorUserId
                        )

                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Constants.CurrentCommandProperty, getDiscriminatedUnionCaseName command)

                    match validateCommandForState state.State promotionSetDto command metadata with
                    | Error validationError -> return Error validationError
                    | Ok _ ->
                        let createdMetadata = this.WithActorMetadata metadata
                        createdMetadata.Properties[nameof OwnerId] <- $"{ownerId}"
                        createdMetadata.Properties[nameof OrganizationId] <- $"{organizationId}"
                        createdMetadata.Properties[nameof RepositoryId] <- $"{repositoryId}"
                        createdMetadata.Properties[nameof BranchId] <- $"{targetBranchId}"
                        createdMetadata.Properties["TargetBranchId"] <- $"{targetBranchId}"
                        createdMetadata.Properties["Visibility"] <- $"{visibility}"
                        createdMetadata.Properties["Ownership"] <- $"{ownership}"

                        creatorUserId
                        |> Option.iter (fun creator -> createdMetadata.Properties["CreatorUserId"] <- $"{creator}")

                        return!
                            this.ApplyEvent
                                {
                                    Event =
                                        PromotionSetEventType.Created(
                                            promotionSetId,
                                            ownerId,
                                            organizationId,
                                            repositoryId,
                                            targetBranchId,
                                            visibility,
                                            ownership,
                                            creatorUserId
                                        )
                                    Metadata = createdMetadata
                                }
                }

            /// Routes a public actor command to the domain operation that validates and persists it.
            member this.Handle command metadata =
                /// Checks whether command validation succeeded before emitting the domain event.
                let isValid (promotionSetCommand: PromotionSetCommand) (eventMetadata: EventMetadata) =
                    task { return validateCommandForState state.State promotionSetDto promotionSetCommand eventMetadata }

                /// Runs PromotionSet command decisions, applies emitted events, and persists the result.
                let processCommand (promotionSetCommand: PromotionSetCommand) (eventMetadata: EventMetadata) =
                    task {
                        // Decision 25A: only the Recompute that follows a stale Reveal of this set's applied terminal
                        // reopens it, while the terminal is still private, so the Reveal recomputes in the same set.
                        // RunRecompute writes nothing when the steps still match the current public Promotion.
                        let! reopens =
                            match promotionSetCommand, committedTerminal with
                            | PromotionSetCommand.RecomputeStepsIfStale _, Some terminalId when
                                metadataProperty eventMetadata StaleRevealReferenceId = Some $"{terminalId}"
                                && promotionSetDto.Visibility <> ResourceVisibility.Public
                                && promotionSetDto.DeletedAt.IsNone
                                && not outcomeUnknown
                                ->
                                task {
                                    let reference = Reference.CreateActorProxy terminalId promotionSetDto.RepositoryId eventMetadata.CorrelationId
                                    let! terminal = reference.Get eventMetadata.CorrelationId

                                    return
                                        terminal.ReferenceId = terminalId
                                        && not (terminalPromotionCanPublishBranchAuthority terminal)
                                }
                            | _ -> Task.FromResult false

                        match promotionSetCommand with
                        | PromotionSetCommand.CreatePromotionSet(promotionSetId,
                                                                 ownerId,
                                                                 organizationId,
                                                                 repositoryId,
                                                                 targetBranchId,
                                                                 visibility,
                                                                 ownership,
                                                                 creatorUserId) ->
                            let createdMetadata = this.WithActorMetadata eventMetadata
                            createdMetadata.Properties[nameof OwnerId] <- $"{ownerId}"
                            createdMetadata.Properties[nameof OrganizationId] <- $"{organizationId}"
                            createdMetadata.Properties[nameof RepositoryId] <- $"{repositoryId}"
                            createdMetadata.Properties[nameof BranchId] <- $"{targetBranchId}"
                            createdMetadata.Properties["TargetBranchId"] <- $"{targetBranchId}"
                            createdMetadata.Properties["Visibility"] <- $"{visibility}"
                            createdMetadata.Properties["Ownership"] <- $"{ownership}"

                            creatorUserId
                            |> Option.iter (fun creator -> createdMetadata.Properties["CreatorUserId"] <- $"{creator}")

                            return!
                                this.ApplyEvent
                                    {
                                        Event =
                                            PromotionSetEventType.Created(
                                                promotionSetId,
                                                ownerId,
                                                organizationId,
                                                repositoryId,
                                                targetBranchId,
                                                visibility,
                                                ownership,
                                                creatorUserId
                                            )
                                        Metadata = createdMetadata
                                    }
                        | PromotionSetCommand.UpdateInputPromotions promotionPointers ->
                            match! this.ApplyEvent { Event = PromotionSetEventType.InputPromotionsUpdated promotionPointers; Metadata = eventMetadata } with
                            | Error graceError -> return Error graceError
                            | Ok _ -> return! this.RecomputeSteps(eventMetadata, Option.Some "Input promotions changed.", Option.None)
                        | PromotionSetCommand.RecomputeStepsIfStale _ when shouldCleanUpQueue eventMetadata promotionSetDto.PromotionSetId state.State ->
                            // A notification can outlive a successful dequeue. Only write if this set is still queued.
                            let queue = PromotionQueue.CreateActorProxy promotionSetDto.TargetBranchId promotionSetDto.RepositoryId eventMetadata.CorrelationId
                            let! queueJson = queue.GetForRoute eventMetadata.CorrelationId
                            let snapshot = deserialize<PromotionQueue> queueJson

                            if List.contains promotionSetDto.PromotionSetId snapshot.PromotionSetIds then
                                return! queue.Handle (PromotionQueueCommand.Dequeue promotionSetDto.PromotionSetId) (this.WithActorMetadata eventMetadata)
                            else
                                return this.BuildSuccess("Applied PromotionSet is no longer queued.", eventMetadata.CorrelationId)
                        | command when alreadyApplied promotionSetDto state.State command && not reopens ->
                            let result = this.BuildSuccess("PromotionSet was already applied.", eventMetadata.CorrelationId, PromotionSetStatus.Succeeded)

                            // A caller who lost the first response learns which Promotion the first Apply created.
                            match command, committedTerminal with
                            | PromotionSetCommand.Apply _, Some referenceId ->
                                return
                                    result
                                    |> Result.map (fun returnValue -> returnValue.enhance (nameof ReferenceId, referenceId))
                            | _ -> return result
                        | PromotionSetCommand.RestartRecompute expected ->
                            match interrupted with
                            | Some(identity, terminal) when identity.AttemptId = expected && not outcomeUnknown && committedTerminal.IsNone ->
                                let! evidence = this.InspectRecovery()

                                if
                                    System.Text.Json.Serialization.Skippable.toOption evidence.RestartAttemptId
                                    <> Some expected
                                then
                                    return this.BuildError("Recompute termination is unconfirmed.", eventMetadata.CorrelationId)
                                else
                                    match RecomputeCompletion.registry.TryEnter() with
                                    | Option.None -> return this.BuildError(RecomputeCompletion.Stopping, eventMetadata.CorrelationId)
                                    | Some reservation ->
                                        use admission = reservation

                                        match!
                                            this.ApplyEvent
                                                {
                                                    Event = PromotionSetEventType.RecomputeFailed("Interrupted before completion.", terminal)
                                                    Metadata = eventMetadata
                                                }
                                        with
                                        | Error e -> return Error e
                                        | Ok _ -> return! this.RunRecompute(eventMetadata, Option.None, Option.None, admission.Identity)
                            | _ -> return this.BuildError("The interrupted Recompute attempt is no longer current.", eventMetadata.CorrelationId)
                        | PromotionSetCommand.RecomputeStepsIfStale reason when reopens ->
                            // Mark the RecomputeStarted event so the history shows which applied terminal it supersedes.
                            let reopening = { eventMetadata with Properties = Dictionary<string, string>(eventMetadata.Properties) }
                            reopening.Properties[ReopensAppliedReferenceId] <- $"{committedTerminal.Value}"
                            return! this.RecomputeSteps(reopening, reason, Option.None)
                        | PromotionSetCommand.RecomputeStepsIfStale reason -> return! this.RecomputeSteps(eventMetadata, reason, Option.None)
                        | PromotionSetCommand.ResolveConflicts(stepId, _, resolutions) ->
                            return! this.RecomputeSteps(eventMetadata, Option.Some "Manual conflict resolutions submitted.", Option.Some(stepId, resolutions))
                        | PromotionSetCommand.Apply(approvalPolicies, callerUserId) ->
                            return! this.ApplyPromotionSet(approvalPolicies, callerUserId, eventMetadata)
                        | PromotionSetCommand.DeleteLogical(force, deleteReason) ->
                            return! this.ApplyEvent { Event = PromotionSetEventType.LogicalDeleted(force, deleteReason); Metadata = eventMetadata }
                    }

                task {
                    this.correlationId <- metadata.CorrelationId
                    RequestContext.Set(Constants.CurrentCommandProperty, getDiscriminatedUnionCaseName command)

                    match! isValid command metadata with
                    | Ok validCommand -> return! processCommand validCommand metadata
                    | Error validationError -> return Error validationError
                }
