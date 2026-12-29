namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.ContentBlockMetadata
open Grace.Types.Common
open Grace.Types.UploadSession
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

/// Groups Orleans actor helpers for content block metadata actor key keys, proxies, state, or workflow transitions.
/// It compiles here, ahead of the ContentBlockMetadata grain, because the dedupe index reads that grain and
/// DirectoryVersion, which compiles before the grain, reads the dedupe index.
module ContentBlockMetadataActorKey =

    /// Builds the stable Orleans grain key used to address a ContentBlockMetadata actor.
    let Create (storagePoolId: StoragePoolId) (contentBlockAddress: ContentBlockAddress) = $"{storagePoolId}|{contentBlockAddress}"

/// Groups the dedupe index grains and the reads and writes Grace makes through them. Every call addresses one keyed
/// record; nothing here queries across partitions.
module DedupeIndexActor =

    /// How long a block-window record waits before retrying upkeep that failed.
    let RetryDelay = TimeSpan.FromSeconds 30.0

    /// Returns the manifest record grain for a key.
    let private manifestActor correlationId (key: string) = orleansClient.CreateActorProxyWithCorrelationId<IDedupeManifestActor>(key, correlationId)

    /// Returns a block's block-window grain.
    let private blockWindowsActor correlationId storagePoolId contentBlockAddress =
        orleansClient.CreateActorProxyWithCorrelationId<IDedupeBlockWindowsActor>(DedupeIndex.blockWindowsKey storagePoolId contentBlockAddress, correlationId)

    /// Returns a protected token's posting grain.
    let private postingActor correlationId storagePoolId protectedToken =
        orleansClient.CreateActorProxyWithCorrelationId<IDedupeTokenPostingActor>(DedupeIndex.tokenPostingKey storagePoolId protectedToken, correlationId)

    /// Returns a block's authoritative ContentBlockMetadata grain.
    let private metadataActor correlationId storagePoolId contentBlockAddress =
        orleansClient.CreateActorProxyWithCorrelationId<IContentBlockMetadataActor>(
            ContentBlockMetadataActorKey.Create storagePoolId contentBlockAddress,
            correlationId
        )

    /// Writes the manifest record a finalized upload session proves. Finalize awaits it before returning, because Save
    /// and downloads read it. A session that did not finalize this manifest proves no record and writes nothing.
    let registerFinalizedManifest correlationId (storagePoolId: StoragePoolId) (session: UploadSessionDto) (manifest: FileManifest) =
        task {
            match DedupeIndex.tryCreateManifestRecord storagePoolId session manifest with
            | None -> ()
            | Some record ->
                let key = DedupeIndex.manifestRecordKey storagePoolId record.RepositoryId record.ManifestAddress
                do! (manifestActor correlationId key).Register record correlationId
        }

    /// Hints each finalized block's chunk addresses to its block-window record. The hints are one-way, so the upkeep
    /// they start runs after Finalize returns. A payload whose trailer does not derive its address is skipped.
    let hintFinalizedBlocks
        correlationId
        (storagePoolId: StoragePoolId)
        (manifestAddress: ManifestAddress)
        (blockPayloads: FinalizeManifestBlockPayload array)
        =
        task {
            let payloads =
                (if isNull blockPayloads then Array.empty else blockPayloads)
                |> Array.filter (fun payload ->
                    not (isNull (box payload))
                    && not (String.IsNullOrWhiteSpace payload.Address)
                    && not (isNull payload.Payload))
                |> Array.distinctBy (fun payload -> payload.Address)

            for payload in payloads do
                match ContentBlockFormat.readChunkAddresses payload.Payload with
                | Ok (address, chunkAddresses) when address = payload.Address ->
                    do!
                        (blockWindowsActor correlationId storagePoolId address)
                            .IndexBlock
                            manifestAddress
                            chunkAddresses
                            correlationId
                | _ -> ()
        }

    /// Hints that a block's authoritative metadata changed. One-way, so the metadata write never waits for index upkeep.
    let hintMetadataChanged correlationId (metadata: ContentBlockMetadata) =
        task {
            if
                not (isNull (box metadata))
                && not (String.IsNullOrWhiteSpace metadata.StoragePoolId)
                && not (String.IsNullOrWhiteSpace metadata.ContentBlockAddress)
            then
                do!
                    (blockWindowsActor correlationId metadata.StoragePoolId metadata.ContentBlockAddress)
                        .MetadataChanged
                        metadata
                        correlationId
        }

    /// Checks the stored manifest once. The returned reader checks membership before reading each block's current metadata.
    let private tryGetScopedManifestBlockReader
        correlationId
        (storagePoolId: StoragePoolId)
        (repositoryId: RepositoryId)
        (authorizedScope: RelativePath)
        (manifestAddress: ManifestAddress)
        =
        task {
            if String.IsNullOrWhiteSpace(DedupeIndex.normalizeScopePath authorizedScope)
               || String.IsNullOrWhiteSpace storagePoolId
               || String.IsNullOrWhiteSpace manifestAddress then
                return None
            else
                let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId manifestAddress

                let! record =
                    (manifestActor correlationId key)
                        .Get correlationId

                match record with
                | Some found when DedupeIndex.manifestRecordAuthorizesScope storagePoolId repositoryId authorizedScope manifestAddress found ->
                    let manifestBlocks = Collections.Generic.HashSet<ContentBlockAddress>(found.ContentBlockAddresses)

                    /// Only the registered blocks in this pool can supply placement evidence.
                    let readBlock contentBlockAddress =
                        task {
                            if String.IsNullOrWhiteSpace contentBlockAddress || not (manifestBlocks.Contains contentBlockAddress) then
                                return None
                            else
                                let! metadata =
                                    (metadataActor correlationId storagePoolId contentBlockAddress)
                                        .Get correlationId

                                return DedupeIndex.authoritativeMetadataForBlock storagePoolId contentBlockAddress metadata
                        }

                    return Some readBlock
                | _ -> return None
        }

    /// One annotation reads its blocks in order. Register adds scopes and keeps the block list for the same manifest,
    /// so the first successful scope check holds for that read. Never share the reader between annotations.
    let internal scopedContentBlockMetadataResolver correlationId =
        let mutable cached = None

        fun storagePoolId repositoryId authorizedScope manifestAddress contentBlockAddress ->
            task {
                let key = struct (storagePoolId, repositoryId, authorizedScope, manifestAddress)

                match cached with
                | Some (cachedKey, readBlock) when cachedKey = key -> return! readBlock contentBlockAddress
                | _ ->
                    match! tryGetScopedManifestBlockReader correlationId storagePoolId repositoryId authorizedScope manifestAddress with
                    | None -> return None
                    | Some readBlock ->
                        cached <- Some(key, readBlock)
                        return! readBlock contentBlockAddress
            }

    /// Reads one manifest record, then each authorized block's current metadata in parallel, in the order requested.
    let tryGetFinalizedScopedContentBlockMetadatas
        correlationId
        (storagePoolId: StoragePoolId)
        (repositoryId: RepositoryId)
        (authorizedScope: RelativePath)
        (manifestAddress: ManifestAddress)
        (contentBlockAddresses: ContentBlockAddress array)
        =
        task {
            if isNull contentBlockAddresses || contentBlockAddresses.Length = 0 then
                return Array.empty
            else
                match! tryGetScopedManifestBlockReader correlationId storagePoolId repositoryId authorizedScope manifestAddress with
                | Some readBlock -> return! contentBlockAddresses |> Array.map readBlock |> Task.WhenAll
                | _ -> return Array.create contentBlockAddresses.Length None
        }

    /// Returns a block's authoritative metadata when the repository finalized the manifest under exactly this scope and
    /// the manifest contains the block: a point read of the manifest record, then of the block's ContentBlockMetadata.
    let tryGetFinalizedScopedContentBlockMetadata
        correlationId
        (storagePoolId: StoragePoolId)
        (repositoryId: RepositoryId)
        (authorizedScope: RelativePath)
        (manifestAddress: ManifestAddress)
        (contentBlockAddress: ContentBlockAddress)
        =
        task {
            let! found =
                tryGetFinalizedScopedContentBlockMetadatas correlationId storagePoolId repositoryId authorizedScope manifestAddress [| contentBlockAddress |]

            return found[0]
        }

    /// Returns a scoped range-presence check for one operation that reads each manifest record once, however many of its
    /// blocks the operation checks, then reads only each block's ContentBlockMetadata.
    let scopedRangePresenceResolver correlationId =
        let manifestRecords = Collections.Generic.Dictionary<string, DedupeIndex.DedupeManifestRecord option>()

        fun (storagePoolId: StoragePoolId) (repositoryId: RepositoryId) (authorizedScope: RelativePath) (manifestAddress: ManifestAddress) (contentBlockAddress: ContentBlockAddress) (query: ContentBlockRangeQuery) ->
            task {
                if String.IsNullOrWhiteSpace(DedupeIndex.normalizeScopePath authorizedScope)
                   || String.IsNullOrWhiteSpace storagePoolId
                   || String.IsNullOrWhiteSpace manifestAddress
                   || String.IsNullOrWhiteSpace contentBlockAddress then
                    return ContentBlockRangePresence.Absent
                else
                    let key = DedupeIndex.manifestRecordKey storagePoolId repositoryId manifestAddress

                    let! record =
                        match manifestRecords.TryGetValue key with
                        | true, record -> Task.FromResult record
                        | false, _ ->
                            task {
                                let! record =
                                    (manifestActor correlationId key)
                                        .Get correlationId

                                manifestRecords[key] <- record
                                return record
                            }

                    match record with
                    | Some found when
                        DedupeIndex.manifestRecordAuthorizesBlock storagePoolId repositoryId authorizedScope manifestAddress contentBlockAddress found
                        ->
                        let! metadata =
                            (metadataActor correlationId storagePoolId contentBlockAddress)
                                .Get correlationId

                        match DedupeIndex.authoritativeMetadataForBlock storagePoolId contentBlockAddress metadata with
                        | Some metadata -> return Grace.Types.ContentBlockMetadata.rangePresence metadata query
                        | None -> return ContentBlockRangePresence.Absent
                    | _ -> return ContentBlockRangePresence.Absent
            }

    /// Answers discovery with point reads only: one posting per accepted key chunk, in parallel, then each block-window
    /// record they name, once, in parallel. References whose window is gone are dropped from their postings, one-way. A
    /// record that cannot be read is left out, since discovery is non-authoritative.
    let discover correlationId (storagePoolId: StoragePoolId) (keyChunkAddresses: ChunkAddress array) =
        task {
            let log = loggerFactory.CreateLogger("DedupeIndex.Actor")

            let tokens =
                DedupeIndex.acceptedKeyChunkAddresses keyChunkAddresses
                |> Array.map (DedupeIndex.protectedChunkToken storagePoolId)
                |> Array.distinct

            let readOrSkip (description: string) (read: unit -> Task<'T>) =
                task {
                    try
                        let! value = read ()
                        return Some value
                    with
                    | ex ->
                        log.LogWarning(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Dedupe discovery skipped {Record}. Error: {Error}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            correlationId,
                            description,
                            ex.Message
                        )

                        return None
                }

            let! postings =
                tokens
                |> Array.map (fun token ->
                    readOrSkip "a token posting" (fun () ->
                        task {
                            let! references =
                                (postingActor correlationId storagePoolId token)
                                    .Get correlationId

                            return token, references
                        }))
                |> Task.WhenAll

            let postings = postings |> Array.choose id

            let blockAddresses =
                postings
                |> Array.collect (fun (_, references) ->
                    references
                    |> Array.map (fun reference -> reference.ContentBlockAddress))
                |> Array.distinct

            let! blocks =
                blockAddresses
                |> Array.map (fun address ->
                    readOrSkip "a block-window record" (fun () ->
                        task {
                            let! block =
                                (blockWindowsActor correlationId storagePoolId address)
                                    .Get correlationId

                            return address, block
                        }))
                |> Task.WhenAll

            let result, stale = DedupeIndex.discoverFromIndex storagePoolId keyChunkAddresses (getCurrentInstant ()) postings (blocks |> Array.choose id)

            for token, references in stale do
                do!
                    (postingActor correlationId storagePoolId token)
                        .RemoveReferences
                        references
                        correlationId

            return result
        }

    /// Implements the Orleans grain for one manifest record.
    type DedupeManifestActor
        (
            [<PersistentState(StateName.DedupeManifest, Constants.GraceActorStorage)>] state: IPersistentState<DedupeIndex.DedupeManifestRecord>
        ) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("DedupeManifest.Actor")

        /// Deactivates this grain once idle, so the next call reloads the record from storage.
        member private this.DeactivateActorOnIdle() = this.DeactivateOnIdle()

        override this.OnActivateAsync(ct) =
            logActorActivation log this.IdentityString (getCurrentInstant ()) (getActorActivationMessage state.RecordExists)
            Task.CompletedTask

        interface IDedupeManifestActor with
            /// Adds the registered scope to the stored record. A scope the record already lists writes nothing.
            member this.Register record correlationId =
                task {
                    let previous = state.State
                    let stored = if state.RecordExists then previous else Unchecked.defaultof<_>

                    match DedupeIndex.mergeManifestRecord stored record with
                    | None -> ()
                    | Some merged ->
                        state.State <- merged

                        try
                            do! state.WriteStateAsync()
                        with
                        | ex ->
                            // The write's outcome is unknown, so drop the unconfirmed scope and reload the stored record
                            // on the next call. A retried Finalize then decides from what that activation reads: it writes
                            // nothing when the reloaded record already lists the scope, and writes the scope otherwise. A
                            // read that misses a committed write, as Session consistency allows on another silo, makes
                            // Cosmos reject the attempted write: a create over a record read as missing conflicts, and a
                            // replace from an older version fails its ETag check. The retry fails the same way until a
                            // read sees the commit.
                            state.State <- previous
                            this.DeactivateActorOnIdle()
                            ExceptionDispatchInfo.Capture(ex).Throw()
                }
                :> Task

            /// Returns the stored record.
            member this.Get correlationId =
                if
                    state.RecordExists
                    && not (isNull (box state.State))
                then
                    Some state.State
                else
                    None
                |> returnTask

    /// Implements the Orleans grain for one block's block-window record. Hints update it in memory first. Upkeep stores the
    /// record before it writes any posting that names one of its windows, and discovery reads only the stored record, so
    /// discovery never judges a posting against a record older than the posting. Every step repeats safely, so a failed
    /// step is retried by a grain timer, by the next hint, or by the next activation.
    type DedupeBlockWindowsActor
        (
            [<PersistentState(StateName.DedupeBlockWindows, Constants.GraceActorStorage)>] state: IPersistentState<DedupeIndex.DedupeBlockWindowsState>
        ) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("DedupeBlockWindows.Actor")
        let mutable current = DedupeIndex.DedupeBlockWindowsState.Empty
        let mutable stored = DedupeIndex.DedupeBlockWindowsState.Empty
        let mutable retryTimer: IGrainTimer = null

        // True after a block-window write that threw: storage may have committed it without its reply, which leaves this
        // activation's ETag stale, so the next upkeep reloads the stored record before it writes again.
        let mutable writeOutcomeUnknown = false

        /// Stores the correlation id used by this actor while reporting timings and errors.
        member val private correlationId: CorrelationId = String.Empty with get, set

        /// Replaces how a retry is scheduled. Unset, a retry is a one-shot grain timer.
        member val ScheduleRetry: (TimeSpan -> unit) option = None with get, set

        /// The StoragePool id and block address in this grain's key.
        member private this.Identity =
            let key = this.GetPrimaryKeyString()
            let separator = key.LastIndexOf('|')
            StoragePoolId(key.Substring(0, separator)), ContentBlockAddress(key.Substring(separator + 1))

        /// Whether upkeep has work left: unread metadata, unwritten postings, or an unstored change.
        member private this.HasUnfinishedUpkeep =
            (current.ChunkAddresses.Length > 0
             && current.MetadataVersion = 0L)
            || DedupeIndex.hasPendingPostings current
            || current <> stored

        override this.OnActivateAsync(ct) =
            logActorActivation log this.IdentityString (getCurrentInstant ()) (getActorActivationMessage state.RecordExists)

            if
                state.RecordExists
                && not (isNull (box state.State))
            then
                current <- state.State
                stored <- state.State

            if this.HasUnfinishedUpkeep then this.RequestRetry()
            Task.CompletedTask

        /// Schedules one retry of unfinished upkeep, unless one is already scheduled.
        member private this.RequestRetry() =
            match this.ScheduleRetry with
            | Some schedule -> schedule RetryDelay
            | None ->
                if isNull retryTimer then
                    retryTimer <-
                        (this :> IGrainBase)
                            .RegisterGrainTimer((fun (_: CancellationToken) -> this.OnRetryTimer()), RetryDelay, Timeout.InfiniteTimeSpan)

        /// Runs upkeep again after a failure.
        member private this.OnRetryTimer() : Task =
            task {
                if not (isNull retryTimer) then
                    retryTimer.Dispose()
                    retryTimer <- null

                do! this.CompleteUpkeep()
            }

        /// Finishes upkeep for the current state: reloads the stored record after a write that threw, reads metadata the
        /// record has not seen, stores the record, writes the postings unposted windows need, then stores the windows as
        /// posted. Any failure schedules a retry.
        member this.CompleteUpkeep() : Task =
            task {
                let storagePoolId, contentBlockAddress = this.Identity
                let mutable failed = false

                // One point read, only after a write that threw: adopt what storage holds, so a write that committed is
                // not written again from a stale ETag, and a newer stored record is not overwritten.
                if writeOutcomeUnknown then
                    try
                        do! state.ReadStateAsync()

                        let reloaded =
                            if
                                state.RecordExists
                                && not (isNull (box state.State))
                            then
                                state.State
                            else
                                DedupeIndex.DedupeBlockWindowsState.Empty

                        stored <- reloaded

                        if reloaded.MetadataVersion > current.MetadataVersion then current <- reloaded

                        writeOutcomeUnknown <- false
                    with
                    | ex ->
                        failed <- true
                        this.LogUpkeepFailure "reload the block-window record" ex

                if not failed
                   && current.ChunkAddresses.Length > 0
                   && current.MetadataVersion = 0L then
                    try
                        let! metadata =
                            (metadataActor this.correlationId storagePoolId contentBlockAddress)
                                .Get this.correlationId

                        match metadata with
                        | Some metadata -> current <- DedupeIndex.applyMetadata current metadata
                        | None -> ()
                    with
                    | ex ->
                        failed <- true
                        this.LogUpkeepFailure "read ContentBlockMetadata" ex

                // The stored record holds every window before any posting names it.
                if not failed && current <> stored then
                    try
                        state.State <- current
                        do! state.WriteStateAsync()
                        stored <- current
                    with
                    | ex ->
                        failed <- true
                        writeOutcomeUnknown <- true
                        this.LogUpkeepFailure "store the block-window record" ex

                let pending = if failed then Array.empty else DedupeIndex.pendingPostings current

                if pending.Length > 0 then
                    try
                        do!
                            pending
                            |> Array.map (fun (token, reference) ->
                                (postingActor this.correlationId storagePoolId token)
                                    .AddReference
                                    reference
                                    this.correlationId)
                            |> Task.WhenAll

                        current <- DedupeIndex.markPosted current (pending |> Array.map snd |> Array.distinct)
                    with
                    | ex ->
                        failed <- true
                        this.LogUpkeepFailure "write token postings" ex

                if not writeOutcomeUnknown && current <> stored then
                    try
                        state.State <- current
                        do! state.WriteStateAsync()
                        stored <- current
                    with
                    | ex ->
                        failed <- true
                        writeOutcomeUnknown <- true
                        this.LogUpkeepFailure "store the block-window record" ex

                if failed then this.RequestRetry()
            }

        /// Logs an upkeep step that failed and will be retried.
        member private this.LogUpkeepFailure (step: string) (ex: exn) =
            log.LogWarning(
                "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Grain: {Grain}; Dedupe block-window upkeep could not {Step} and will retry. Error: {Error}",
                getCurrentInstantExtended (),
                getMachineName,
                this.correlationId,
                this.IdentityString,
                step,
                ex.Message
            )

        interface IDedupeBlockWindowsActor with
            /// Records the block's chunk addresses the first time, then finishes upkeep. A repeated hint changes nothing.
            member this.IndexBlock manifestAddress chunkAddresses correlationId =
                task {
                    this.correlationId <- correlationId
                    let storagePoolId, contentBlockAddress = this.Identity

                    match DedupeIndex.indexBlock current storagePoolId contentBlockAddress manifestAddress chunkAddresses with
                    | Error message ->
                        log.LogWarning(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {CorrelationId}; Grain: {Grain}; Dedupe index ignored a block hint. {Message}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            correlationId,
                            this.IdentityString,
                            message
                        )
                    | Ok indexed ->
                        current <- indexed
                        do! this.CompleteUpkeep()
                }
                :> Task

            /// Recomputes windows from newer metadata, then finishes upkeep. Older metadata changes nothing.
            member this.MetadataChanged metadata correlationId =
                task {
                    this.correlationId <- correlationId
                    current <- DedupeIndex.applyMetadata current metadata

                    if this.HasUnfinishedUpkeep then do! this.CompleteUpkeep()
                }
                :> Task

            /// Returns the stored record. Every posting names a window the stored record held when the posting was written.
            member this.Get correlationId =
                this.correlationId <- correlationId
                stored |> returnTask

    /// Implements the Orleans grain for one protected token's posting.
    type DedupeTokenPostingActor
        (
            [<PersistentState(StateName.DedupeTokenPosting, Constants.GraceActorStorage)>] state: IPersistentState<DedupeIndex.DedupeTokenPostingState>
        ) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("DedupeTokenPosting.Actor")
        let mutable current = DedupeIndex.DedupeTokenPostingState.Empty

        // True after a write threw: it may have committed with its reply lost, leaving `current` and the ETag stale.
        let mutable writeOutcomeUnknown = false

        let storedOrEmpty () =
            if
                state.RecordExists
                && not (isNull (box state.State))
            then
                state.State
            else
                DedupeIndex.DedupeTokenPostingState.Empty

        override this.OnActivateAsync(ct) =
            logActorActivation log this.IdentityString (getCurrentInstant ()) (getActorActivationMessage state.RecordExists)
            current <- storedOrEmpty ()
            Task.CompletedTask

        /// Reloads the stored posting with one point read when the last write's outcome is unknown, so the next change
        /// starts from what storage holds and its ETag. Every other call reads nothing.
        member private this.Reload() =
            task {
                if writeOutcomeUnknown then
                    do! state.ReadStateAsync()
                    current <- storedOrEmpty ()
                    writeOutcomeUnknown <- false
            }

        /// Stores a changed posting computed from the reloaded one.
        member private this.Change(change: DedupeIndex.DedupeTokenPostingState -> DedupeIndex.DedupeTokenPostingState option) =
            task {
                do! this.Reload()

                match change current with
                | Some next ->
                    state.State <- next

                    try
                        do! state.WriteStateAsync()
                    with
                    | ex ->
                        writeOutcomeUnknown <- true
                        ExceptionDispatchInfo.Capture(ex).Throw()

                    current <- next
                | None -> ()
            }

        interface IDedupeTokenPostingActor with
            /// Adds a window reference unless the posting already holds it.
            member this.AddReference reference correlationId = this.Change(fun posting -> DedupeIndex.addPostingReference posting reference) :> Task

            /// Drops stale references.
            member this.RemoveReferences references correlationId = this.Change(fun posting -> DedupeIndex.removePostingReferences posting references) :> Task

            /// Returns the posting's references.
            member this.Get correlationId =
                task {
                    do! this.Reload()
                    return (if isNull current.References then Array.empty else Array.copy current.References)
                }
