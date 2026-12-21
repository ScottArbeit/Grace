namespace Grace.Server

open Azure
open Azure.Data.Tables
open Azure.Messaging.ServiceBus
open Microsoft.Azure.Cosmos
open System
open System.Net
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Pulls one logical feed range. The caller assigns the range and supplies the actor-specific message projection.
module internal EventPublication =

    /// A continuation is opaque and already contains its feed range. Never log its value.
    [<NoEquality; NoComparison>]
    type Position =
        {
            Token: string
            Advance: string -> CancellationToken -> Task<Position>
        }
        override _.ToString() = "Change feed position"

    /// A missing or rejected position requires operator recovery. Starting at Now would lose saved events.
    let private requireToken token =
        if String.IsNullOrWhiteSpace token then
            invalidOp "Missing change feed continuation. Publication is blocked pending recovery."

        token

    /// Keep one row per logical range across restarts and physical partition splits. Only an explicitly
    /// assigned successor claims the row. A failed conditional write terminates the old assignment.
    type RangeCheckpoint(table: TableClient, stream: string, range: string) =
        /// Build a partial update so a handoff never overwrites the saved token.
        let update field (value: string) =
            let row = TableEntity(stream, range)
            row[field] <- value
            row

        /// Use the response ETag directly. A follow-up read could adopt a successor's ownership.
        let rec write row (version: ETag) token ct =
            task {
                if
                    version = ETag.All
                    || String.IsNullOrWhiteSpace(version.ToString())
                then
                    invalidOp "A conditional change feed checkpoint requires a concrete Table ETag."

                let! response = table.UpdateEntityAsync<TableEntity>(row, version, TableUpdateMode.Merge, ct)

                if not response.Headers.ETag.HasValue then
                    invalidOp "Missing change feed checkpoint ETag. Reload the assignment."

                let nextVersion = response.Headers.ETag.Value
                /// Bind a continuation to its own row and ETag. Table ETags are not unique across ranges.
                let advance next cancellation = write (update "Continuation" (requireToken next)) nextVersion next cancellation
                return { Token = token; Advance = advance }
            }

        /// Insert only, before enabling feed publication. Never initialize on an unsuccessful resume.
        member _.Initialize(token, ct) = table.AddEntityAsync(update "Continuation" (requireToken token), ct)

        /// Fence the previous worker even if the replacement hasn't published anything yet.
        member _.Claim(ct: CancellationToken) =
            task {
                let! response = table.GetEntityAsync<TableEntity>(stream, range, cancellationToken = ct)
                let token = requireToken (response.Value.GetString "Continuation")
                return! write (update "Assignment" (Guid.NewGuid().ToString("N"))) response.Value.ETag token ct
            }

    /// A delete has no Grace event payload. All other operations need a current image, even on emulators
    /// that also supply a previous image. A malformed entry must not disappear behind the next checkpoint.
    let private current (entry: JsonElement) =
        let metadata = entry.GetProperty "metadata"

        match metadata.GetProperty("operationType").GetString() with
        | "delete" -> None
        | "create"
        | "replace" ->
            let document = entry.GetProperty("current")

            if document.ValueKind <> JsonValueKind.Object then
                invalidOp "Missing current change feed document."

            Some document
        | _ -> invalidOp "Unrecognized change feed operation."

    /// Await each acceptance in document and event order. A fault, including an unknown acknowledgment,
    /// unwinds the page. Recovery must reload the durable position and may repeat earlier sends.
    let publishPage
        (position: Position)
        token
        (entries: JsonElement)
        (project: JsonElement -> ServiceBusMessage array)
        (send: ServiceBusMessage -> Task)
        (ct: CancellationToken)
        =
        task {
            let next = requireToken token

            for entry in entries.EnumerateArray() do
                ct.ThrowIfCancellationRequested()

                match current entry with
                | None -> ()
                | Some document ->
                    for message in project document do
                        ct.ThrowIfCancellationRequested()

                        if String.IsNullOrWhiteSpace message.MessageId then
                            invalidOp "Publication requires a stable message identity."

                        do! send message

            ct.ThrowIfCancellationRequested()
            return! position.Advance next ct
        }

    /// A single SDK pull. Discard the iterator after the read so a failed page cannot advance an in-memory cursor.
    let private read (container: Container) start (ct: CancellationToken) =
        task {
            use iterator = container.GetChangeFeedStreamIterator(start, ChangeFeedMode.AllVersionsAndDeletes)
            return! iterator.ReadNextAsync(ct)
        }

    /// Capture a boundary while direct publishers still own all writes. If writes raced the initial
    /// pull, don't move the boundary past them. The caller must explicitly retry before cutover.
    let initializeRange container (range: FeedRange) (checkpoint: RangeCheckpoint) ct =
        task {
            use! response = read container (ChangeFeedStartFrom.Now(range)) ct

            if response.StatusCode <> HttpStatusCode.NotModified then
                response.EnsureSuccessStatusCode() |> ignore
                invalidOp "Change feed initialization overlapped a write. Keep direct publication enabled."

            let! _ = checkpoint.Initialize(response.ContinuationToken, ct)
            return response.Headers.RequestCharge
        }

    /// Return feed charges separately for idle polls. An idle response can carry a refreshed continuation.
    /// Propagate Cosmos errors (including expired continuations) without changing the stored position.
    let publishNext container (position: Position) project (sender: ServiceBusSender) ct =
        task {
            use! response = read container (ChangeFeedStartFrom.ContinuationToken(requireToken position.Token)) ct

            if response.StatusCode = HttpStatusCode.NotModified then
                let token = requireToken response.ContinuationToken

                let! next =
                    if position.Token = token then
                        Task.FromResult position
                    else
                        position.Advance token ct

                return next, true, response.Headers.RequestCharge
            else
                response.EnsureSuccessStatusCode() |> ignore

                if response.StatusCode <> HttpStatusCode.OK then
                    invalidOp "Unexpected change feed response."

                use! page = JsonDocument.ParseAsync(response.Content, cancellationToken = ct)
                let send (message: ServiceBusMessage) = sender.SendMessageAsync(message, ct)
                let! next = publishPage position response.ContinuationToken (page.RootElement.GetProperty "Documents") project send ct
                return next, false, response.Headers.RequestCharge
        }
