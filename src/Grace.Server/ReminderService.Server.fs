namespace Grace.Server

open Grace.Actors.Constants
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Services
open Grace.Actors.Types
open Grace.Server.ApplicationContext
open Grace.Shared
open Grace.Types.Reminder
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open NodaTime
open System
open System.Collections.Generic
open System.Globalization
open System.Linq
open System.Threading
open System.Threading.Tasks
open System.Text
open Microsoft.Azure.Cosmos
open Grace.Shared.Constants
open System.Net

/// Contains Grace Server reminder service behavior and supporting helpers.
module ReminderService =

    /// Represents reminder value used by Grace Server APIs and background services.
    type ReminderValue() =
        /// Cosmos last-write timestamp in seconds.
        member val Written = 0L with get, set
        /// Cosmos document id for the persisted reminder record.
        member val Id = String.Empty with get, set
        /// Cosmos partition key used when querying reminder records.
        member val PartitionKey = String.Empty with get, set
        /// Grace reminder id that the background service will execute.
        member val ReminderId = ReminderId.Empty with get, set
        /// Correlation id recorded when the reminder was scheduled.
        member val CorrelationId: CorrelationId = String.Empty with get, set
        /// Serializes the reminder value for diagnostic logging.
        override this.ToString() = serialize this

    /// The timestamp and document id uniquely order writes within the Reminder partition.
    let internal position (row: ReminderValue) = row.Written, row.Id

    /// Keep only the last attempted key and the inclusive upper bound of this instance's sweep.
    type internal Sweep = (int64 * string) * (int64 * string)

    /// Start a bounded sweep or resume it. A failed delivery consumes its slot. A failed pass returns no new cursor.
    let internal runPass
        limit
        (cursor: Sweep option)
        (read: int -> (int64 * string) option -> (int64 * string) option -> Task<ReminderValue array>)
        (attempt: ReminderValue array -> Task)
        =
        task {
            let! upper =
                task {
                    match cursor with
                    | Some(_, bound) -> return Some bound
                    | None ->
                        let! newest = read 1 None None
                        return newest |> Array.tryHead |> Option.map position
                }

            match upper with
            | None -> return None
            | Some bound ->
                let! batch = read limit (Option.map fst cursor) upper

                if batch.Length > limit then
                    invalidOp "Reminder query exceeded its batch limit."

                if batch.Length > 0 then
                    do! attempt batch

                if batch.Length < limit || position (Array.last batch) = bound then
                    return None
                else
                    return Some(position (Array.last batch), bound)
        }

    /// UploadSession handles delivery outside the Reminder grain to avoid waiting on itself. Other actors use Remind.
    /// A successful delivery clears only the unchanged snapshot. Errors stay due for a later sweep.
    let internal deliverDueReminder (reminderId: ReminderId) (correlationId: CorrelationId) =
        task {
            let reminderActorProxy = Reminder.CreateActorProxy reminderId correlationId
            let! reminderDto = reminderActorProxy.Get correlationId

            let! result =
                if reminderDto.ActorName = ActorName.UploadSession then
                    // Example ActorId: "uploadsessionactor/da3926330c394275813d95e390a5c374", the scoped primary key.
                    let primaryKey = Guid.ParseExact(reminderDto.ActorId.Split("/")[1], "N")

                    let uploadSessionActorProxy = UploadSession.CreateActorProxyForPrimaryKey primaryKey reminderDto.RepositoryId correlationId

                    uploadSessionActorProxy.ReceiveReminderAsync reminderDto
                else
                    reminderActorProxy.Remind correlationId

            match result with
            | Ok() ->
                let! _ = reminderActorProxy.DeleteIfUnchanged reminderDto correlationId
                ()
            | Error _ -> ()

            return result
        }

    /// How many due reminders one pass loads when `grace__reminder__batch__size` is unset.
    [<Literal>]
    let DefaultReminderBatchSize = 1000

    /// Reads `grace__reminder__batch__size`: unset or blank uses the default; anything but a positive integer is an error.
    let getReminderBatchSize (configuration: IConfiguration) : Result<int, string> =
        let configured = configuration[getConfigKey EnvironmentVariables.GraceReminderBatchSize]

        if String.IsNullOrWhiteSpace configured then
            Ok DefaultReminderBatchSize
        else
            match Int32.TryParse(configured.Trim(), NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, value when value > 0 -> Ok value
            | _ -> Error $"Configuration '{EnvironmentVariables.GraceReminderBatchSize}' must be a positive integer."

    /// Represents reminder service used by Grace Server APIs and background services.
    type ReminderService() =
        inherit BackgroundService()

        let defaultReminderIntervalSeconds = 60
        let log = loggerFactory.CreateLogger("ReminderService.Server")

        /// The longest interval PeriodicTimer accepts, in whole seconds (its limit is 4,294,967,294 milliseconds).
        let maximumReminderIntervalSeconds = 4294967

        /// How often the service looks for due reminders: `grace__reminder__interval__seconds` when it holds a whole
        /// number of seconds from 1 to 4,294,967, otherwise 60 seconds.
        let timer =
            let mutable seconds = 0

            let environmentValue = Configuration()[getConfigKey EnvironmentVariables.GraceReminderIntervalSeconds]

            if
                Int32.TryParse(environmentValue, &seconds)
                && seconds >= 1
                && seconds <= maximumReminderIntervalSeconds
            then
                TimeSpan.FromSeconds(float seconds)
            else
                TimeSpan.FromSeconds(float defaultReminderIntervalSeconds)

        /// The most due reminders one pass loads. An invalid setting stops the server from starting.
        let reminderBatchSize =
            match getReminderBatchSize (Configuration()) with
            | Ok batchSize -> batchSize
            | Error error -> invalidOp error

        // A new service instance always starts with a fresh bound. No Reminder is rewritten to move the cursor.
        let mutable cursor: Sweep option = None

        /// Read one upper key or one bounded page. Both directions use the same composite index on /_ts and /id.
        let retrieveReminders (cancellationToken: CancellationToken) limit after upper =
            task {
                let reminders = List<ReminderValue>()

                match actorStateStorageProvider with
                | Unknown -> ()
                | AzureCosmosDb ->
                    let lowerClause =
                        if Option.isSome after then
                            " AND (c._ts > @lastTime OR (c._ts = @lastTime AND c.id > @lastId))"
                        else
                            ""

                    let order =
                        match upper with
                        | None -> " ORDER BY c._ts DESC, c.id DESC"
                        | Some _ -> " AND (c._ts < @endTime OR (c._ts = @endTime AND c.id <= @endId)) ORDER BY c._ts ASC, c.id ASC"

                    let sql =
                        """SELECT TOP @maxCount c.id AS Id, c._ts AS Written, c.State.Reminder.ReminderId AS ReminderId, c.State.Reminder.CorrelationId AS CorrelationId
                           FROM c WHERE c.PartitionKey2 = @grainType AND c.PartitionKey = @partitionKey
                           AND c.State.Reminder.ReminderTime < GetCurrentDateTime()"""
                        + lowerClause
                        + order

                    let queryDefinition =
                        QueryDefinition(sql)
                            .WithParameter("@maxCount", limit)
                            .WithParameter("@grainType", StateName.Reminder)
                            .WithParameter("@partitionKey", StateName.Reminder)

                    match after with
                    | Some(time, id) ->
                        queryDefinition.WithParameter("@lastTime", time).WithParameter("@lastId", id)
                        |> ignore
                    | None -> ()

                    match upper with
                    | Some(time, id) ->
                        queryDefinition.WithParameter("@endTime", time).WithParameter("@endId", id)
                        |> ignore
                    | None -> ()

                    use iterator = ApplicationContext.cosmosContainer.GetItemQueryIterator<ReminderValue>(queryDefinition)

                    while iterator.HasMoreResults do
                        let! results = iterator.ReadNextAsync(cancellationToken)
                        //logToConsole $"*******Reminders retrieved: {results.Resource.Count()}."

                        for reminder in results do
                            reminders.Add(reminder)

                | MongoDB -> ()

                return reminders.ToArray()
            }

        /// Attempt each selected row once, retaining and logging failures.
        let attemptBatch (reminders: ReminderValue array) =
            task {
                log.LogInformation(
                    "{CurrentInstant}: Node: {HostName}; In ReminderService.ProcessReminders. Processing {reminderCount} reminder(s).",
                    getCurrentInstantExtended (),
                    getMachineName,
                    reminders.Length
                )

                do!
                    Parallel.ForEachAsync(
                        reminders,
                        ParallelOptions,
                        (fun reminder ct ->
                            ValueTask(
                                task {
                                    try
                                        match! deliverDueReminder reminder.ReminderId reminder.CorrelationId with
                                        | Ok() -> ()
                                        | Error error ->
                                            log.LogError(
                                                "{CurrentInstant}: Node: {HostName}; Error processing reminder: {reminder.id}. {error}.",
                                                getCurrentInstantExtended (),
                                                getMachineName,
                                                reminder.Id,
                                                error
                                            )
                                    with ex ->
                                        log.LogError(
                                            "{CurrentInstant}: Node: {HostName}; Error processing reminder. Reminder: {Reminder}. Error: {error}.",
                                            getCurrentInstantExtended (),
                                            getMachineName,
                                            reminder,
                                            (ExceptionResponse.Create ex)
                                        )
                                }
                                :> Task
                            ))
                    )
            }
            :> Task

        /// Publish the next cursor only after the whole pass completes.
        let processReminders (cancellationToken: CancellationToken) =
            task {
                try
                    let! next = runPass reminderBatchSize cursor (retrieveReminders cancellationToken) attemptBatch
                    cursor <- next
                with ex ->
                    log.LogError(
                        "{CurrentInstant}: Node: {HostName}; Error processing reminder. Error: {error}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        (ExceptionResponse.Create ex)
                    )

            }
            :> Task

        /// Logs startup configuration before the background reminder loop begins.
        override this.StartAsync(cancellationToken: CancellationToken) =
            log.LogInformation("{CurrentInstant}: Node: {HostName}; ReminderService is starting.", getCurrentInstantExtended (), getMachineName)

            log.LogInformation(
                "{CurrentInstant}: Node: {HostName}; Reminder batch size set to {reminderBatchSize}.",
                getCurrentInstantExtended (),
                getMachineName,
                reminderBatchSize
            )

            ``base``.StartAsync(cancellationToken)

        /// Delays initial processing, then polls due reminders until the host stops.
        override this.ExecuteAsync(stoppingToken: CancellationToken) =
            task {
                try
                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; In ReminderService.ExecuteAsync. Pausing for {DelaySeconds} seconds before processing reminders.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        secondsToDelayReminderProcessing
                    )

                    // Initial delay before processing reminders; allowing the server to fully start up.
                    do! Task.Delay(TimeSpan.FromSeconds(secondsToDelayReminderProcessing), stoppingToken)

                    log.LogInformation(
                        "{CurrentInstant}: Node: {HostName}; In ReminderService.ExecuteAsync. Starting reminder timer; checking for reminders every {ReminderTimer} seconds.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        timer.TotalSeconds
                    )

                    use periodicTimer = new PeriodicTimer(timer)
                    let mutable ticked = true
                    let globalLockActorProxy = GlobalLock.CreateActorProxy LockName.ReminderLock (generateCorrelationId ())

                    while ticked && not (stoppingToken.IsCancellationRequested) do
                        let! locked = globalLockActorProxy.AcquireLock(getMachineName)

                        if locked then
                            do! processReminders (stoppingToken)

                            match! globalLockActorProxy.ReleaseLock(getMachineName) with
                            | Ok() -> ()
                            | Error error ->
                                log.LogError(
                                    "{CurrentInstant}: Node: {HostName}; Error releasing reminder lock: {error}.",
                                    getCurrentInstantExtended (),
                                    getMachineName,
                                    error
                                )

                            let! tick = periodicTimer.WaitForNextTickAsync(stoppingToken)
                            ticked <- tick
                        else
                            do! Task.Delay(TimeSpan.FromSeconds(1.0), stoppingToken)
                with
                | :? OperationCanceledException -> ()
                | ex ->
                    log.LogError(
                        "{CurrentInstant}: Node: {HostName}; Error in ReminderService.ExecuteAsync. Error: {error}.",
                        getCurrentInstantExtended (),
                        getMachineName,
                        (ExceptionResponse.Create ex)
                    )
            }
            :> Task

        /// Logs reminder-service shutdown before delegating to the background service base class.
        override this.StopAsync(cancellationToken: CancellationToken) =
            log.LogInformation("{CurrentInstant}: Node: {HostName}; ReminderService is stopping.", getCurrentInstantExtended (), getMachineName)
            ``base``.StopAsync(cancellationToken)
