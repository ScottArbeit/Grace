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

    /// Delivers one due reminder, then deletes it only when its handler answers Ok; an Error leaves it stored for the
    /// next pass. An UploadSession reminder is read from its Reminder grain and handed straight to its UploadSession
    /// grain, so no Reminder grain call is outstanding while the session handles it and the session may write that
    /// Reminder without waiting on itself (#1276). It is then deleted only if it is still the one delivered; a delete
    /// that storage does not confirm propagates to the caller, which logs it, and the reminder may still be stored or
    /// may already be cleared. Every other reminder goes through the Reminder grain's Remind. A DirectoryVersion
    /// reminder is then deleted only if it is still the one delivered, so a reclaim requested again after Remind
    /// answered stays stored; any other is deleted.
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
            | Ok () when
                reminderDto.ActorName = ActorName.UploadSession
                || reminderDto.ActorName = ActorName.DirectoryVersion
                ->
                // The Reminder grain was free while the session ran, so it may have been replaced under the same id. A
                // DirectoryVersion reclaim may be requested again between Remind and this delete, after an edge its
                // delivery saw is gone (#1401). Delete only what was delivered.
                let! _ = reminderActorProxy.DeleteIfUnchanged reminderDto correlationId
                ()
            | Ok () -> do! reminderActorProxy.Delete correlationId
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

            if Int32.TryParse(environmentValue, &seconds)
               && seconds >= 1
               && seconds <= maximumReminderIntervalSeconds then
                TimeSpan.FromSeconds(float seconds)
            else
                TimeSpan.FromSeconds(float defaultReminderIntervalSeconds)

        /// The most due reminders one pass loads. An invalid setting stops the server from starting.
        let reminderBatchSize =
            match getReminderBatchSize (Configuration()) with
            | Ok batchSize -> batchSize
            | Error error -> invalidOp error

        /// Retrieves reminders from storage.
        let retrieveReminders (cancellationToken: CancellationToken) =
            task {
                // Grows with the reminders found: the setting has no upper limit, so it can't size the list up front.
                let reminders = List<ReminderValue>()

                match actorStateStorageProvider with
                | Unknown -> ()
                | AzureCosmosDb ->
                    let queryDefinition =
                        QueryDefinition(
                            """
                            SELECT TOP @maxCount c.id as Id, c.State.Reminder.ReminderId AS ReminderId, c.State.Reminder.CorrelationId AS CorrelationId
                            FROM c
                            WHERE c.PartitionKey2 = @grainType
                                AND c.PartitionKey = @partitionKey
                                AND c.State.Reminder.ReminderTime < GetCurrentDateTime()
                                ORDER BY c._ts ASC
                            """
                        )
                            .WithParameter("@maxCount", reminderBatchSize)
                            .WithParameter("@grainType", StateName.Reminder)
                            .WithParameter("@partitionKey", StateName.Reminder)

                    use iterator = ApplicationContext.cosmosContainer.GetItemQueryIterator<ReminderValue>(queryDefinition)

                    while iterator.HasMoreResults do
                        let! results = iterator.ReadNextAsync(cancellationToken)
                        //logToConsole $"*******Reminders retrieved: {results.Resource.Count()}."

                        for reminder in results do
                            reminders.Add(reminder)

                | MongoDB -> ()

                return reminders :> IReadOnlyList<ReminderValue>
            }

        /// Processes reminders by:
        ///   1. retrieving them,
        ///   2. delivering each one to its source actor (see deliverDueReminder), and
        ///   3. deleting the reminder from storage when its handler answers Ok.
        let processReminders (cancellationToken: CancellationToken) =
            task {
                let start = getCurrentInstant ()

                try
                    log.LogTrace(
                        "{CurrentInstant}: Node: {HostName}; In ReminderService.ProcessReminders. Retrieving reminders.",
                        getCurrentInstantExtended (),
                        getMachineName
                    )

                    let! reminders = retrieveReminders cancellationToken

                    if reminders.Count > 0 then
                        log.LogInformation(
                            "{CurrentInstant}: Node: {HostName}; In ReminderService.ProcessReminders. Processing {reminderCount} reminder(s).",
                            getCurrentInstantExtended (),
                            getMachineName,
                            reminders.Count
                        )

                        do!
                            Parallel.ForEachAsync(
                                reminders,
                                ParallelOptions,
                                (fun reminder ct ->
                                    ValueTask(
                                        task {
                                            try
                                                // Insert random delay to smooth out the processing load.
                                                do! Task.Delay(Random.Shared.Next(0, timer.Milliseconds))

                                                match! deliverDueReminder reminder.ReminderId reminder.CorrelationId with
                                                | Ok () -> ()
                                                | Error error ->
                                                    log.LogError(
                                                        "{CurrentInstant}: Node: {HostName}; Error processing reminder: {reminder.id}. {error}.",
                                                        getCurrentInstantExtended (),
                                                        getMachineName,
                                                        reminder.Id,
                                                        error
                                                    )
                                            with
                                            | ex ->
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
                with
                | ex ->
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

                    while ticked
                          && not (stoppingToken.IsCancellationRequested) do
                        let! locked = globalLockActorProxy.AcquireLock(getMachineName)

                        if locked then
                            do! processReminders (stoppingToken)

                            match! globalLockActorProxy.ReleaseLock(getMachineName) with
                            | Ok () -> ()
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
