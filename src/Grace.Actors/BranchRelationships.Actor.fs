namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reminder
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks

/// Serialize only commands which can change membership in a Repository.
module internal BranchRelationships =
    /// An empty parent denotes no stored history. Only DefaultParentBranchId terminates a path.
    type Row = { Id: Guid; Parent: Guid; Deleted: bool; Version: string }

    /// Preserve the existing refusal without returning child identities.
    exception HasChildren

    /// A complete read showed that this parent cannot be used. Retrying the same path will not fix it.
    exception InvalidParent

    /// Keep a repeated command from partially processing a cascade before the Branch rejects it.
    exception DuplicateOperation

    /// The stored Branch state rules out the command.
    exception Refused of string

    /// A remote Gateway cannot supply the required read strategy.
    exception UnsupportedGateway

    /// Forward these requests without reading or changing activation state.
    let structural =
        function
        | BranchCommand.Create _
        | BranchCommand.UpdateParentBranch _
        | BranchCommand.DeleteLogical _
        | BranchCommand.DeletePhysical
        | BranchCommand.Undelete -> true
        | _ -> false

    /// Refuse incomplete or inconsistent storage observations.
    let require condition = if not condition then invalidOp "Cannot confirm the Branch relationship."

    /// Project only the fields that decide membership. Created remains immutable.
    let fold repository id version (history: seq<BranchEvent>) =
        let mutable row = { Id = id; Parent = Guid.Empty; Deleted = false; Version = version }

        for item in history do
            if row.Parent = Guid.Empty then
                match item.Event with
                | Created _ -> ()
                | _ -> invalidOp "Missing Branch creation."

            match item.Event with
            | Created (key, _, parent, _, _, _, repo, _, _, _, _) ->
                require (
                    key = id
                    && repo = repository
                    && row.Parent = Guid.Empty
                    && parent <> Guid.Empty
                )

                row <- { row with Parent = parent }
            | ParentBranchUpdated parent ->
                require (parent <> Guid.Empty)
                row <- { row with Parent = parent }
            | LogicalDeleted _ -> row <- { row with Deleted = true }
            | Undeleted -> row <- { row with Deleted = false }
            | _ -> ()

        row

    /// Validate the entire operation before dispatching a single child. Each retry starts over.
    let plan (read: Guid -> Task<Row>) (children: Guid -> Task<Guid list>) id command =
        task {
            if id = Guid.Empty || id = DefaultParentBranchId then raise InvalidParent
            let! source = read id

            let requireSource () =
                if source.Parent = Guid.Empty then
                    raise (Refused(BranchError.getErrorMessage BranchError.BranchDoesNotExist))

            let requireLive () =
                requireSource ()
                if source.Deleted then raise (Refused "The Branch is deleted.")

            let steps = ResizeArray<Row * BranchCommand>()
            let seen = HashSet<Guid>()
            seen.Add id |> ignore

            /// Check the destination independently of the old path so an administrator can repair an orphan.
            let path parent =
                task {
                    if parent = DefaultParentBranchId then raise InvalidParent
                    let mutable next = parent

                    while next <> DefaultParentBranchId do
                        if next = Guid.Empty || not (seen.Add next) then raise InvalidParent
                        let! ancestor = read next
                        if ancestor.Deleted || ancestor.Parent = Guid.Empty then raise InvalidParent
                        next <- ancestor.Parent
                }

            /// Recheck every returned child at its own complete key.
            let child parent key =
                task {
                    require (
                        key <> Guid.Empty
                        && key <> DefaultParentBranchId
                        && seen.Add key
                    )

                    let! row = read key
                    require (not row.Deleted && row.Parent = parent)
                    return row
                }

            match command with
            | BranchCommand.Create (key, name, parent, _, _, _, _, _, _, _, _, _) ->
                if key <> id then raise InvalidParent

                if source.Deleted then
                    raise (Refused(BranchError.getErrorMessage BranchError.BranchAlreadyExists))

                if parent = DefaultParentBranchId then
                    if name <> InitialBranchName then raise InvalidParent
                else
                    do! path parent
            | BranchCommand.UpdateParentBranch parent ->
                requireLive ()
                do! path parent
            | BranchCommand.Undelete ->
                requireSource ()
                if not source.Deleted then raise (Refused "The Branch is not deleted.")
                if source.Parent <> DefaultParentBranchId then do! path source.Parent
            | BranchCommand.DeletePhysical ->
                requireSource ()
                let! keys = children id
                if not keys.IsEmpty then raise HasChildren
            | BranchCommand.DeleteLogical (force, _, reassign, destination) ->
                requireLive ()
                let! keys = children id

                if not keys.IsEmpty then
                    if force then
                        if source.Parent <> DefaultParentBranchId then do! path source.Parent
                        // Explicit stack keeps a deep force delete within one coordinator turn.
                        let pending = Stack<Guid * Guid * Row option>()

                        for key in List.rev keys do
                            pending.Push((id, key, None))

                        while pending.Count > 0 do
                            match pending.Pop() with
                            | _, _, Some row -> steps.Add((row, BranchCommand.DeleteLogical(true, "Parent Branch deleted.", false, None)))
                            | parent, key, None ->
                                let! row = child parent key
                                let! nested = children key
                                pending.Push((parent, key, Some row))

                                for descendant in List.rev nested do
                                    pending.Push((key, descendant, None))
                    elif reassign then
                        let parent = defaultArg destination source.Parent
                        do! path parent

                        for key in keys do
                            let! row = child id key
                            steps.Add((row, BranchCommand.UpdateParentBranch parent))
                    else
                        raise HasChildren
            | _ -> invalidOp "Expected a Branch relationship command."

            steps.Add((source, command))
            return List.ofSeq steps
        }

    /// A changed version rules out a delayed conditional request. It does not prove which event won.
    let settle (original: string) (read: unit -> Task<string>) (fence: string -> Task<string>) =
        task {
            let! observed = read ()

            let! winner =
                task {
                    if observed <> original then
                        return observed
                    else
                        try
                            return! fence original
                        with
                        | _ -> return! read ()
                }

            require (
                not (String.IsNullOrWhiteSpace winner)
                && winner <> "*"
                && winner <> original
            )

            return winner
        }

    /// Use the same document ID provider as the Orleans reader.
    type IDocumentIds =
        abstract Id: GrainId -> string

    /// Scope all ranges of a child query to this Repository's Branch records.
    let prefix (repository: Guid) =
        PartitionKeyBuilder()
            .Add(string repository)
            .Add(StateName.Branch)

    /// Construct the existing full key, including the complete Orleans key.
    let key repository (grain: GrainId) =
        (prefix repository)
            .Add(grain.Key.ToString())
            .Build()

    /// Keep null on deleted histories so a missing field can never count as a negative lookup.
    let envelope repository (grain: GrainId) (documentId: string) (history: List<BranchEvent>) =
        let doc = JsonObject()
        doc["id"] <- JsonValue.Create documentId
        doc["GrainType"] <- JsonValue.Create StateName.Branch
        doc["PartitionKey"] <- JsonValue.Create(string repository)
        doc["PartitionKey2"] <- JsonValue.Create StateName.Branch
        doc["PartitionKey3"] <- JsonValue.Create(grain.Key.ToString())

        if isNull history then
            doc["State"] <- null
        else
            let row = fold repository (grain.GetGuidKey()) null history
            require (row.Parent <> Guid.Empty)
            doc["State"] <- JsonSerializer.SerializeToNode(history, BranchStorage.options)
            doc["liveParentBranchId"] <- if row.Deleted then null else JsonValue.Create(string row.Parent)

        doc

    /// A missing ETag means physical absence. Never upsert, even when recovering a cleared record.
    let write repository grain (documentId: string) (version: string) (doc: JsonObject) =
        task {
            let partition = key repository grain
            use body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes doc)

            use! response =
                if isNull version then
                    cosmosContainer.CreateItemStreamAsync(body, partition)
                else
                    require (
                        version <> "*"
                        && not (String.IsNullOrWhiteSpace version)
                    )

                    let options = ItemRequestOptions(IfMatchEtag = version)
                    cosmosContainer.ReplaceItemStreamAsync(body, documentId, partition, options)

            response.EnsureSuccessStatusCode() |> ignore
            let result = response.Headers.ETag

            require (
                not (String.IsNullOrWhiteSpace result)
                && result <> "*"
                && result <> version
            )

            return result
        }

    /// A debug setting alone cannot make a remote endpoint into a local emulator.
    let strategy mode emulatorConfigured (endpoint: Uri) =
        match mode with
        | ConnectionMode.Direct -> Nullable ReadConsistencyStrategy.LastCommittedSingleWriteRegion
        | ConnectionMode.Gateway when emulatorConfigured && endpoint.IsLoopback -> Nullable()
        | _ -> raise UnsupportedGateway

    /// Inspect the client that will actually issue the point read or query.
    let current () =
        let client = cosmosContainer.Database.Client
        strategy client.ClientOptions.ConnectionMode (Object.ReferenceEquals(client, localEmulatorClient)) client.Endpoint

    /// Distinguish physical absence from a cleared envelope with its own version.
    let load repository grain documentId =
        task {
            let options = ItemRequestOptions(ReadConsistencyStrategy = current ())
            use! response = cosmosContainer.ReadItemStreamAsync(documentId, key repository grain, options)

            if response.StatusCode = HttpStatusCode.NotFound
               && (String.IsNullOrEmpty response.Headers["x-ms-substatus"]
                   || response.Headers["x-ms-substatus"] = "0") then
                return null, null
            else
                response.EnsureSuccessStatusCode() |> ignore
                let doc = JsonNode.Parse(response.Content).AsObject()
                let version = response.Headers.ETag

                require (
                    not (String.IsNullOrWhiteSpace version)
                    && version <> "*"
                )

                require (
                    string doc["id"] = documentId
                    && string doc["PartitionKey"] = string repository
                    && string doc["PartitionKey2"] = StateName.Branch
                    && string doc["PartitionKey3"] = grain.Key.ToString()
                )

                return version, doc
        }

    /// Check the index against the events before relying on a point read.
    let inspect repository id (version, doc: JsonObject) =
        if isNull doc || isNull doc["State"] then
            { Id = id; Parent = Guid.Empty; Deleted = false; Version = version }, Array.empty
        else
            let events =
                doc["State"]
                    .Deserialize<BranchEvent array>(BranchStorage.options)

            let row = fold repository id version events

            require (
                row.Parent <> Guid.Empty
                && doc.ContainsKey "liveParentBranchId"
            )

            if row.Deleted then
                require (isNull doc["liveParentBranchId"])
            else
                require (string doc["liveParentBranchId"] = string row.Parent)

            row, events

    /// Empty pages can precede a match. Reject an incomplete or stalled traversal before returning any rows.
    let pages (next: unit -> Task<'T array * string option>) =
        task {
            let results = ResizeArray<'T>()
            let tokens = HashSet<string>()
            let mutable more = true

            while more do
                let! entries, continuation = next ()
                results.AddRange entries

                match continuation with
                | None -> more <- false
                | Some token ->
                    require (
                        not (String.IsNullOrEmpty token)
                        && tokens.Add token
                    )

            return List.ofSeq results
        }

    /// The prefix can span ranges. Keep the same current-read options for every continuation.
    let query repository (parent: Guid option) =
        task {
            let filter =
                match parent with
                | Some _ -> "c.liveParentBranchId = @parent OR (NOT IS_DEFINED(c.liveParentBranchId) AND IS_ARRAY(c.State))"
                | None -> "IS_ARRAY(c.State)"

            let sql =
                QueryDefinition($"SELECT c.PartitionKey3, c.liveParentBranchId FROM c WHERE c.PartitionKey = @repo AND c.PartitionKey2 = @type AND ({filter})")
                    .WithParameter("@repo", string repository)
                    .WithParameter("@type", StateName.Branch)

            parent
            |> Option.iter (fun id -> sql.WithParameter("@parent", string id) |> ignore)

            let options = QueryRequestOptions(PartitionKey = Nullable((prefix repository).Build()), ReadConsistencyStrategy = current ())
            use iterator = cosmosContainer.GetItemQueryIterator<JsonElement>(sql, requestOptions = options)

            return!
                pages (fun () ->
                    task {
                        let! page = iterator.ReadNextAsync()

                        let entries =
                            page
                            |> Seq.map (fun entry ->
                                let id = Guid.Parse(entry.GetProperty("PartitionKey3").GetString())
                                let value = entry.GetProperty("liveParentBranchId")
                                let owner = if value.ValueKind = JsonValueKind.Null then None else Some(value.GetGuid())
                                require (parent.IsNone || owner = parent)
                                id, owner)
                            |> Seq.toArray

                        return entries, (if iterator.HasMoreResults then Some page.ContinuationToken else None)
                    })
        }

    /// Private, on-demand inspection only. Report each path that loops or ends at a missing live parent.
    let diagnose repository =
        task {
            let! rows = query repository None

            let live =
                rows
                |> List.choose (fun (id, parent) -> parent |> Option.map (fun p -> id, p))
                |> Map.ofList

            return
                live
                |> Map.filter (fun id _ ->
                    let visited = HashSet<Guid>()
                    let mutable next = id

                    while live.ContainsKey next && visited.Add next do
                        next <- live[next]

                    next <> DefaultParentBranchId)
        }

    /// Only the coordinator dispatches a versioned operation. The receiving turn cannot renew the version.
    type IStep =
        inherit IGrainWithGuidKey

        abstract Apply:
            Guid * string * BranchCommand * EventMetadata * (RepositoryId * BranchId * string array * string array) option -> Task<GraceResult<string> * bool>

        abstract ClearDeleted: Guid * string * ReminderDto -> Task<Result<unit, GraceError> * bool>

    /// Keep the Repository turn until the last dispatched write is acknowledged or ruled out.
    type ICoordinator =
        inherit IGrainWithGuidKey
        abstract Change: Guid * BranchCommand * EventMetadata * (RepositoryId * BranchId * string array * string array) option -> Task<GraceResult<string>>
        abstract Remind: Guid * ReminderDto -> Task<Result<unit, GraceError>>

    /// Match the exact next event, including every command fact and the original operation identity.
    let intended =
        function
        | BranchCommand.Create (id, name, parent, basis, _, owner, org, repo, permissions, visibility, ownership, creator) ->
            Created(id, name, parent, basis, owner, org, repo, permissions, visibility, ownership, creator)
        | BranchCommand.UpdateParentBranch parent -> ParentBranchUpdated parent
        | BranchCommand.DeleteLogical (force, reason, reassign, destination) -> LogicalDeleted(force, reason, reassign, destination)
        | BranchCommand.Undelete -> Undeleted
        | BranchCommand.DeletePhysical -> PhysicalDeleted
        | _ -> invalidOp "Unexpected Branch command."

    /// Return a retryable error without disclosing another Branch or its storage exception.
    let retry correlation =
        (GraceError.Create (BranchError.getErrorMessage BranchError.FailedWhileApplyingEvent) correlation)
            .enhance ("IsRetryable", "true")

    /// Only incomplete observations or uncertain operations should ask the caller to retry.
    let failureResult correlation (failure: exn) =
        let refuse (reason: BranchError) = GraceError.Create (BranchError.getErrorMessage reason) correlation

        match failure with
        | Refused message -> GraceError.Create message correlation
        | UnsupportedGateway -> GraceError.Create "Branch relationship checks require Direct mode outside the local Cosmos emulator." correlation
        | HasChildren -> refuse BranchError.CannotDeleteBranchesWithChildrenWithoutReassigningChildren
        | InvalidParent -> refuse BranchError.InvalidBranchId
        | DuplicateOperation -> refuse BranchError.DuplicateCorrelationId
        | _ -> retry correlation

    /// Never propagate a child's message, exception or properties to the caller or the coordinator log.
    let childFailure correlation uncertain (error: GraceError) =
        if not uncertain
           && error.Error = BranchError.getErrorMessage BranchError.DuplicateCorrelationId then
            BranchError.DuplicateCorrelationId, failureResult correlation DuplicateOperation
        else
            BranchError.FailedWhileApplyingEvent, retry correlation

    /// A current read supplies the unchanged item for a conditional write only if recovery needs it.
    type IStore =
        abstract Read: Guid * Guid -> Task<Row * BranchEvent array * (string -> Task<string>)>
        abstract Children: Guid * Guid -> Task<Guid list>

    /// Bind a possible recovery write to the exact document read at the complete key.
    type CosmosStore(ids: IDocumentIds) =
        interface IStore with
            member _.Read(repository, id) =
                task {
                    let grain =
                        orleansClient
                            .GetGrain<IBranchActor>(id)
                            .GetGrainId()

                    let documentId = ids.Id grain
                    let! version, doc = load repository grain documentId
                    let row, events = inspect repository id (version, doc)

                    let fence original =
                        require (original = version)
                        let unchanged = if isNull original then envelope repository grain documentId null else doc
                        write repository grain documentId original unchanged

                    return row, events, fence
                }

            member _.Children(repository, id) =
                task {
                    let! rows = query repository (Some id)
                    return List.map fst rows
                }

    /// One non-reentrant grain per Repository. Losing the activation also loses knowledge of an outstanding RPC.
    type Coordinator(store: IStore) =
        inherit Grain()

        let log = loggerFactory.CreateLogger("BranchRelationships")
        let mutable pending: (unit -> Task<unit>) option = None

        /// Leave pending set if the winner cannot be determined. A subsequent turn must try again first.
        let recover () =
            task {
                match pending with
                | None -> ()
                | Some resolve ->
                    do! resolve ()
                    pending <- None
            }

        /// Freeze the operation before the RPC. A later read supplies evidence, never permission to retry the old command.
        let remember repository (row: Row) count command (metadata: EventMetadata) =
            let expected = serialize (intended command)

            let destination =
                match command with
                | BranchCommand.Create (_, _, parent, _, _, _, _, _, _, _, _, _)
                | BranchCommand.UpdateParentBranch parent -> Some parent
                | BranchCommand.Undelete -> Some row.Parent
                | _ -> None

            pending <-
                Some (fun () ->
                    task {
                        let mutable fence = None
                        let mutable committed = false

                        let read () =
                            task {
                                let! observed, events, unchanged = store.Read(repository, row.Id)
                                fence <- Some unchanged
                                let version = observed.Version

                                committed <-
                                    if command = BranchCommand.DeletePhysical then
                                        events.Length = 0 && not (isNull version)
                                    else
                                        events.Length > count
                                        && events[count].Metadata.CorrelationId = metadata.CorrelationId
                                        && events[count].Metadata.Timestamp = metadata.Timestamp
                                        && serialize events[count].Event = expected

                                return version
                            }

                        let! winner = settle row.Version read (fun original -> (Option.get fence) original)

                        log.LogWarning(
                            "Repository {RepositoryId} Branch {BranchId} previous parent {Parent} intended parent {Destination} operation {Operation} at {Timestamp} version {Version} observed {Winner} committed {Committed}",
                            repository,
                            row.Id,
                            row.Parent,
                            destination,
                            metadata.CorrelationId,
                            metadata.Timestamp,
                            row.Version,
                            winner,
                            committed
                        )
                    })

        /// Request the exclusive interface of the same Branch grain.
        let workerFor (id: Guid) = orleansClient.GetGrain<IStep>(id)

        interface ICoordinator with
            /// Finish independent sibling moves after a definite refusal. A retry recomputes membership from storage.
            member this.Change(id, command, metadata, permissions) =
                task {
                    let repository = this.GetPrimaryKey()
                    let correlation = metadata.CorrelationId

                    try
                        require (repository = getRepositoryId ())
                        do! recover ()

                        match command with
                        | BranchCommand.Create (_, _, _, _, _, _, _, repo, _, _, _, _) when repository <> repo ->
                            raise (Refused(BranchError.getErrorMessage BranchError.InvalidRepositoryId))
                        | _ -> ()

                        // A forced delete can dispatch children before the parent gets its own turn.
                        try
                            BranchStorage.validateInputs command metadata
                        with
                        | :? JsonException as error -> raise (Refused error.Message)

                        let counts = Dictionary<Guid, int>()

                        let read key =
                            task {
                                let! row, history, _ = store.Read(repository, key)

                                if key = id
                                   && history.Length > 3
                                   && (history
                                       |> Array.exists (fun e -> e.Metadata.CorrelationId = correlation)) then
                                    raise DuplicateOperation

                                counts[key] <- history.Length
                                return row
                            }

                        let! steps = plan read (fun key -> store.Children(repository, key)) id command
                        let mutable result = None
                        let mutable continueMoves = false

                        for row, change in steps do
                            let siblingMove =
                                match change with
                                | BranchCommand.UpdateParentBranch _ -> row.Id <> id
                                | _ -> false

                            if result.IsNone || (continueMoves && siblingMove) then
                                let worker = workerFor row.Id
                                let original = row.Id = id
                                let details = if original then metadata else EventMetadata.New correlation GraceSystemUser

                                if not original then
                                    match metadata.Properties.TryGetValue "RepositoryLogicalDeleteDays" with
                                    | true, days -> details.Properties[ "RepositoryLogicalDeleteDays" ] <- days
                                    | _ -> ()

                                remember repository row counts[row.Id] change details

                                let! reply, uncertain =
                                    task {
                                        try
                                            return! worker.Apply(repository, row.Version, change, details, (if original then permissions else None))
                                        with
                                        | _ -> return Error(retry correlation), true
                                    }

                                if not uncertain then pending <- None

                                match reply with
                                | Ok _ when original -> result <- Some reply
                                | Ok _ -> ()
                                | Error error when not original ->
                                    let reason, safe = childFailure correlation uncertain error

                                    log.LogWarning(
                                        "Child Branch {ChildBranchId} operation failed ({Reason}). Correlation {CorrelationId}",
                                        row.Id,
                                        reason,
                                        correlation
                                    )

                                    if uncertain then do! recover ()

                                    // Keep the first failure and skip the parent. Forced deletes and uncertain writes stop here.
                                    continueMoves <- siblingMove && not uncertain
                                    if result.IsNone then result <- Some(Error safe)
                                | Error _ when uncertain ->
                                    do! recover ()
                                    result <- Some(Error(retry correlation))
                                | Error _ -> result <- Some reply

                        return Option.get result
                    with
                    | ex ->
                        log.LogWarning("Branch relationship change stopped in {RepositoryId} for {BranchId} ({Failure})", repository, id, ex.GetType().Name)
                        return Error(failureResult correlation ex)
                }

            /// Run the existing deletion and Reference checks in the versioned Branch turn.
            member this.Remind(id, reminder) =
                task {
                    let repository = this.GetPrimaryKey()
                    let correlation = reminder.CorrelationId

                    try
                        require (
                            repository = getRepositoryId ()
                            && repository = reminder.RepositoryId
                        )

                        do! recover ()
                        let worker = workerFor id
                        let! row, history, _ = store.Read(repository, id)

                        if not row.Deleted then
                            return Ok()
                        else
                            let! keys = store.Children(repository, id)
                            require keys.IsEmpty
                            remember repository row history.Length BranchCommand.DeletePhysical (EventMetadata.New correlation GraceSystemUser)

                            let! reply, uncertain =
                                task {
                                    try
                                        return! worker.ClearDeleted(repository, row.Version, reminder)
                                    with
                                    | _ -> return Error(retry correlation), true
                                }

                            if uncertain then do! recover () else pending <- None
                            return reply
                    with
                    | ex ->
                        log.LogWarning("Branch reminder stopped in {RepositoryId} for {BranchId} ({Failure})", repository, id, ex.GetType().Name)
                        return Error(failureResult correlation ex)
                }
