namespace Grace.Server.Unit.Tests

open Grace.Actors.Interfaces
open Grace.Actors.ValidationSet
open Grace.Shared
open Grace.Shared.Parameters.Validation
open Grace.Shared.Validation.Errors
open Grace.Types.Authorization
open Grace.Types.Automation
open Grace.Types.Common
open Grace.Types.Validation
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Reflection
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Holds a ValidationSet actor's events in memory, and counts the writes the actor asks for.
type ValidationSetTestState(stored: seq<ValidationSetEvent>, ?savedEmptyRecord: bool) =
    let storedEvents = List<ValidationSetEvent>(stored)
    let mutable activationEvents = List<ValidationSetEvent>(storedEvents)

    /// The number of times the actor wrote its state.
    member val WriteCount = 0 with get, set

    /// Counts explicit reloads after activation.
    member val ReadCount = 0 with get, set

    /// Records when Orleans would retire this activation.
    member val Deactivations = PhysicalDeletionTestDeactivations()

    /// A copy of the events that were written.
    member _.StoredEvents = List<ValidationSetEvent>(storedEvents)

    interface IPersistentState<List<ValidationSetEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = storedEvents.Count > 0 || defaultArg savedEmptyRecord false

        member this.ReadStateAsync() =
            this.ReadCount <- this.ReadCount + 1
            activationEvents <- List<ValidationSetEvent>(storedEvents)
            Task.CompletedTask

        member this.WriteStateAsync() =
            this.WriteCount <- this.WriteCount + 1
            storedEvents.Clear()
            storedEvents.AddRange activationEvents
            Task.CompletedTask

        member _.ClearStateAsync() =
            storedEvents.Clear()
            activationEvents.Clear()
            Task.CompletedTask

/// What the ValidationSet actor answered to one command, and what it held and had written afterwards.
type ValidationSetCommandOutcome =
    { Answer: string; AnswerCorrelationId: string; Exists: bool; IsDeleted: bool; TargetBranchId: Guid; HeldEvents: int; StoredEvents: int; Writes: int }

/// Sends commands to the real ValidationSet actor inside a child process of this test assembly (see
/// Program.fs). Building the actor loads Grace.Actors' process-wide context, which reads Grace.Shared's Azure settings
/// once per process, so it must not run in the process that runs the other tests.
module ValidationSetActorChild =

    /// The first argument that sends Program.main here.
    [<Literal>]
    let Command = "validation-set-actor"

    /// Read synthetic snapshots without issuing any commands.
    [<Literal>]
    let Lifecycle = "read-lifecycle"

    /// Send SDK requests to the in-memory route pipeline.
    [<Literal>]
    let Positive = "positive-routes"

    /// Exercise the same registered routes with a visible Repository and no granted operation.
    [<Literal>]
    let NoGrant = "visible-without-grant"

    /// Drive a real actor backed only by the child's in-memory event list.
    [<Literal>]
    let SdkReadback = "sdk-readback"

    /// Exercise logical deletion with fabricated assignments and an in-memory event store.
    [<Literal>]
    let SdkDelete = "sdk-delete-readback"

    /// Compare absent and mismatched snapshots within a single synthetic request scope.
    [<Literal>]
    let Ownership = "ownership"

    /// Update as the first command, then Create.
    [<Literal>]
    let UpdateBeforeCreate = "update-before-create"

    /// DeleteLogical as the first command, then Create.
    [<Literal>]
    let DeleteBeforeCreate = "delete-before-create"

    /// Create, then Update and DeleteLogical on an activation that loaded the created ValidationSet from storage.
    [<Literal>]
    let CreateUpdateDelete = "create-update-delete"

    /// The route read the ValidationSet before another request deleted it.
    [<Literal>]
    let StaleUpdate = "stale-update"

    /// The route read the already deleted ValidationSet on a new activation.
    [<Literal>]
    let UpdateDeleted = "update-deleted"

    let validationSetId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000001697")
    let createdBranchId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000002697")
    let updatedBranchId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000003697")

    let repositoryId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000004697")

    /// Builds a ValidationSet for the Branch with `branchId`.
    let private validationSet branchId =
        { ValidationSetDto.Default with ValidationSetId = validationSetId; RepositoryId = repositoryId; TargetBranchId = branchId }

    /// Builds and activates the real ValidationSet actor over `state`.
    let private activateAsync (state: ValidationSetTestState) =
        task {
            let actor = ValidationSetActor(state)

            let flags = BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic
            let context = DispatchProxy.Create<IGrainContext, PhysicalDeletionTestGrainProxy>()
            let runtime = DispatchProxy.Create<IGrainRuntime, PhysicalDeletionTestGrainProxy>()
            (context :?> PhysicalDeletionTestGrainProxy).Deactivations <- state.Deactivations
            (runtime :?> PhysicalDeletionTestGrainProxy).Deactivations <- state.Deactivations
            typeof<Grain>.GetProperty("GrainContext", flags).SetValue(actor, context)
            typeof<Grain>.GetField("<Runtime>k__BackingField", flags).SetValue(actor, runtime)

            do! (actor :> IGrainBase).OnActivateAsync(CancellationToken.None)

            return actor :> IValidationSetActor
        }

    /// Read through the public SDK and require a successful, correlated reply.
    let private readViaSdk correlation =
        task {
            let! result =
                Grace.SDK.ValidationSet.Get(
                    GetValidationSetParameters(RepositoryId = string repositoryId, ValidationSetId = string validationSetId, CorrelationId = correlation)
                )

            match result with
            | Error error -> return failwith error.Error
            | Ok response ->
                Assert.That(response.CorrelationId, Is.EqualTo correlation)
                return response.ReturnValue
        }

    /// Both accepted Update grants must save exactly one event that survives activation from the saved copy.
    let private sdkReadbackAsync () =
        let original = { validationSet createdBranchId with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); CreatedBy = UserId "seed" }

        let created: ValidationSetEvent = { Event = ValidationSetEventType.Created original; Metadata = EventMetadata.New "created" "seed" }

        /// Compare immediate and replayed SDK reads without invoking a storage reload.
        let exercise (session: ValidationSetPositive.RouteSession) =
            task {
                for grant in [ RepositoryWrite; RepositoryAdmin ] do
                    let state = ValidationSetTestState([ created ])
                    let! actor = activateAsync state
                    session.UseActor actor
                    session.Grant <- Some RepositoryRead
                    let! before = readViaSdk "before"
                    Assert.That(before.ValidationSetId, Is.EqualTo validationSetId)
                    Assert.That(before.RepositoryId, Is.EqualTo repositoryId)
                    Assert.That(before.TargetBranchId, Is.EqualTo createdBranchId)
                    Assert.That(state.WriteCount, Is.Zero)

                    let correlation = $"update-{grant}"

                    let update =
                        UpdateValidationSetParameters(
                            RepositoryId = string repositoryId,
                            ValidationSetId = string validationSetId,
                            TargetBranchId = string updatedBranchId,
                            CorrelationId = correlation
                        )

                    update.Rules <-
                        [
                            { EventTypes = [ AutomationEventType.ValidationRequested ]; BranchNameGlob = "release/*" }
                        ]

                    update.Validations <-
                        [
                            { Name = "compile"; Version = "2"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = false }
                        ]

                    session.Grant <- Some grant
                    session.Checks.Clear()
                    let! result = Grace.SDK.ValidationSet.Update update

                    match result with
                    | Error error -> failwith error.Error
                    | Ok response -> Assert.That(response.CorrelationId, Is.EqualTo correlation)

                    Assert.That(session.Checks, Does.Contain grant)
                    let stored = state.StoredEvents
                    Assert.That(stored.Count, Is.EqualTo 2)
                    Assert.That(stored[0], Is.EqualTo created)
                    Assert.That(stored[1].Metadata.CorrelationId, Is.EqualTo correlation)
                    let expected = { before with TargetBranchId = updatedBranchId; Rules = update.Rules; Validations = update.Validations }
                    Assert.That(stored[1].Event, Is.EqualTo(ValidationSetEventType.Updated expected))

                    session.Grant <- Some RepositoryRead
                    let! after = readViaSdk "after"
                    Assert.That(after.TargetBranchId, Is.EqualTo updatedBranchId)
                    Assert.That(after.Rules, Is.EqualTo update.Rules)
                    Assert.That(after.Validations, Is.EqualTo update.Validations)
                    Assert.That(after.CreatedBy, Is.EqualTo original.CreatedBy)
                    Assert.That(state.ReadCount, Is.Zero)
                    Assert.That(state.WriteCount, Is.EqualTo 1)
                    Assert.That(state.Deactivations.Requests, Is.Zero)

                    let replay = ValidationSetTestState(stored)
                    let! reactivated = activateAsync replay
                    session.UseActor reactivated
                    let! reloaded = readViaSdk "replayed"
                    Assert.That(reloaded, Is.EqualTo after)
                    Assert.That(replay.ReadCount, Is.Zero)
                    Assert.That(replay.WriteCount, Is.Zero)
                    Assert.That(replay.Deactivations.Requests, Is.Zero)
            }

        ValidationSetPositive.withRoutes original exercise

    /// A logical delete must keep the original record readable and replay exactly one deletion event.
    let private sdkDeleteAsync () =
        let original = { validationSet createdBranchId with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); CreatedBy = UserId "seed" }
        let created: ValidationSetEvent = { Event = ValidationSetEventType.Created original; Metadata = EventMetadata.New "created" "seed" }

        /// Each role gets an independent activation and a copy of the same synthetic history.
        let exercise (session: ValidationSetPositive.RouteSession) =
            task {
                for role, permission, force in
                    [
                        "RepositoryContributor", RepositoryWrite, false
                        "RepositoryAdmin", RepositoryAdmin, true
                    ] do
                    let state = ValidationSetTestState([ created ])
                    let! actor = activateAsync state
                    session.UseActor actor
                    session.UseRepositoryRole(original, role)
                    session.Statuses.Clear()
                    session.Checks.Clear()

                    let reason = $"retired by {role}"
                    let correlation = $"delete-{role}"

                    let! result =
                        Grace.SDK.ValidationSet.Delete(
                            DeleteValidationSetParameters(
                                RepositoryId = string repositoryId,
                                ValidationSetId = string validationSetId,
                                Force = force,
                                DeleteReason = reason,
                                CorrelationId = correlation
                            )
                        )

                    match result with
                    | Error error -> failwith error.Error
                    | Ok response -> Assert.That(response.CorrelationId, Is.EqualTo correlation)

                    Assert.That(Seq.last session.Checks, Is.EqualTo permission)
                    let stored = state.StoredEvents
                    Assert.That(stored.Count, Is.EqualTo 2)
                    Assert.That(stored[0], Is.EqualTo created)
                    let deleted = stored[1]
                    Assert.That(deleted.Event, Is.EqualTo(ValidationSetEventType.LogicalDeleted(force, reason)))
                    Assert.That(deleted.Metadata.CorrelationId, Is.EqualTo correlation)
                    Assert.That(deleted.Metadata.Properties[nameof RepositoryId], Is.EqualTo(string repositoryId))

                    let! after = readViaSdk $"after-{role}"
                    Assert.That(after.ValidationSetId, Is.EqualTo validationSetId)
                    Assert.That(after.RepositoryId, Is.EqualTo repositoryId)
                    Assert.That(after.TargetBranchId, Is.EqualTo createdBranchId)
                    Assert.That(after.CreatedBy, Is.EqualTo original.CreatedBy)
                    Assert.That(after.DeletedAt, Is.EqualTo(Some deleted.Metadata.Timestamp))
                    Assert.That(after.DeleteReason, Is.EqualTo reason)
                    Assert.That(state.WriteCount, Is.EqualTo 1)
                    Assert.That(state.ReadCount, Is.Zero)
                    Assert.That(state.Deactivations.Requests, Is.Zero)

                    let replay = ValidationSetTestState(stored)
                    let! reactivated = activateAsync replay
                    session.UseActor reactivated
                    let! reloaded = readViaSdk $"replayed-{role}"
                    Assert.That(reloaded, Is.EqualTo after)
                    Assert.That(replay.StoredEvents, Is.EqualTo stored)
                    Assert.That(replay.WriteCount, Is.Zero)
                    Assert.That(replay.ReadCount, Is.Zero)
                    Assert.That(replay.Deactivations.Requests, Is.Zero)
                    Assert.That(session.Statuses.ToArray(), Is.EqualTo [| 200; 200; 200 |])
            }

        ValidationSetPositive.withRoutes original exercise

    /// Keep the request fixed and vary only the events supplied to each in-memory activation.
    let private ownershipAsync () =
        let matching = { validationSet createdBranchId with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid() }
        let mismatched = { matching with RepositoryId = Guid.NewGuid() }

        /// Seed a saved snapshot without sending a command or selecting a storage partition.
        let created dto : ValidationSetEvent = { Event = ValidationSetEventType.Created dto; Metadata = EventMetadata.New "seed" "test" }

        /// Compare each route with its own missing response, including non-timing SDK properties.
        let exercise (session: ValidationSetPositive.RouteSession) =
            task {
                let repository, id = string repositoryId, string validationSetId
                let get = GetValidationSetParameters(RepositoryId = repository, ValidationSetId = id, CorrelationId = "get")

                let update =
                    UpdateValidationSetParameters(
                        RepositoryId = repository,
                        ValidationSetId = id,
                        TargetBranchId = string updatedBranchId,
                        CorrelationId = "update"
                    )

                update.Rules <-
                    [
                        { EventTypes = [ AutomationEventType.ValidationRequested ]; BranchNameGlob = "release/*" }
                    ]

                update.Validations <-
                    [
                        { Name = "compile"; Version = "2"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = false }
                    ]

                let delete = DeleteValidationSetParameters(RepositoryId = repository, ValidationSetId = id, DeleteReason = "test", CorrelationId = "delete")

                /// Ignore the server timestamp and the elapsed time added by the SDK.
                let missing (correlation: string) grant (request: unit -> Task<Result<unit, GraceError>>) (events: ValidationSetEvent list) =
                    task {
                        let state = ValidationSetTestState(events)
                        let! actor = activateAsync state
                        let! before = if events.IsEmpty then Task.FromResult None else actor.Get "before"
                        session.UseActor actor
                        session.Grant <- Some grant
                        session.Statuses.Clear()
                        let! result = request ()
                        Assert.That(session.Statuses.ToArray(), Is.EqualTo [| 400 |], correlation)
                        Assert.That(state.ReadCount, Is.Zero)
                        Assert.That(state.WriteCount, Is.Zero)
                        Assert.That(state.StoredEvents.ToArray(), Is.EqualTo(List.toArray events))
                        let! history = actor.GetEvents "history"
                        Assert.That(Seq.toArray history, Is.EqualTo(List.toArray events))

                        if List.isEmpty events then
                            Assert.That(state.Deactivations.Requests, Is.EqualTo 1)
                        else
                            let! current = actor.Get "check"
                            Assert.That(before |> Option.map (fun dto -> dto.RepositoryId), Is.EqualTo(Some mismatched.RepositoryId))
                            Assert.That(current, Is.EqualTo before)
                            Assert.That(state.Deactivations.Requests, Is.Zero)

                        match result with
                        | Ok _ -> return failwith $"Unexpected {correlation} success."
                        | Error error ->
                            Assert.That(error.CorrelationId, Is.EqualTo correlation)
                            Assert.That(error.Error, Is.EqualTo(ValidationSetError.getErrorMessage ValidationSetError.ValidationSetDoesNotExist))
                            error.Properties.Remove("ServerResponseTime") |> ignore
                            return JsonSerializer.SerializeToNode({ error with EventTime = NodaTime.Instant.MinValue }, Constants.JsonSerializerOptions)
                    }

                /// Discard successful payloads of different types. All three calls must fail here.
                let reply (work: Task<Result<'T, GraceError>>) =
                    task {
                        let! result = work
                        return Result.map ignore result
                    }

                for check in
                    [
                        missing "get" RepositoryRead (fun () -> reply (Grace.SDK.ValidationSet.Get get))
                        missing "update" RepositoryWrite (fun () -> reply (Grace.SDK.ValidationSet.Update update))
                        missing "delete" RepositoryWrite (fun () -> reply (Grace.SDK.ValidationSet.Delete delete))
                    ] do
                    let! warm = check [ created mismatched ]
                    let! absent = check []
                    Assert.That(Nodes.JsonNode.DeepEquals(warm, absent), Is.True, $"Expected {absent}, received {warm}")

                    // Model the next activation explicitly. Orleans scheduling and partition selection are outside this fixture.
                    let saved = ValidationSetTestState([ created matching ])
                    let! next = activateAsync saved
                    session.UseActor next
                    session.Grant <- Some RepositoryRead
                    let! current = readViaSdk "after-miss"
                    Assert.That(current.ValidationSetId, Is.EqualTo validationSetId)
                    Assert.That(current.RepositoryId, Is.EqualTo repositoryId)
                    Assert.That(current.TargetBranchId, Is.EqualTo createdBranchId)
                    Assert.That(saved.ReadCount, Is.Zero)
                    Assert.That(saved.WriteCount, Is.Zero)
            }

        ValidationSetPositive.withRoutes matching exercise

    /// Only an absent record should release its activation. No read should reload or write storage.
    let private readLifecycleAsync () =
        task {
            let dto = validationSet createdBranchId
            let created: ValidationSetEvent = { Event = ValidationSetEventType.Created dto; Metadata = EventMetadata.New "saved" "test" }

            for state, expected, requests in
                [
                    ValidationSetTestState([ created ]), Some validationSetId, 0
                    ValidationSetTestState([], savedEmptyRecord = true), None, 0
                    ValidationSetTestState([]), None, 1
                ] do
                let! actor = activateAsync state
                Assert.That(state.Deactivations.Requests, Is.Zero, "Activation alone must not retire the grain.")
                let! result = actor.Get "read"
                Assert.That(result |> Option.map (fun value -> value.ValidationSetId), Is.EqualTo expected)
                Assert.That(state.ReadCount, Is.Zero)
                Assert.That(state.WriteCount, Is.Zero)
                Assert.That(state.Deactivations.Requests, Is.EqualTo requests)
        }

    /// Sends one command, and records the answer and the actor's state after it.
    let private sendAsync (state: ValidationSetTestState) (actor: IValidationSetActor) (correlationId: string) (command: ValidationSetCommand) =
        task {
            // Supply the RepositoryId that CreateActorProxy sets for a server call.
            RequestContext.Set(nameof RepositoryId, repositoryId)
            let! result = actor.Handle command (EventMetadata.New correlationId "test")

            let answer, answerCorrelationId =
                match result with
                | Ok returnValue -> "Ok", returnValue.CorrelationId
                | Error error -> error.Error, error.CorrelationId

            let! exists = actor.Exists correlationId
            let! isDeleted = actor.IsDeleted correlationId
            let! current = actor.Get correlationId
            let! events = actor.GetEvents correlationId

            return
                {
                    Answer = answer
                    AnswerCorrelationId = answerCorrelationId
                    Exists = exists
                    IsDeleted = isDeleted
                    TargetBranchId =
                        current
                        |> Option.map (fun dto -> dto.TargetBranchId)
                        |> Option.defaultValue Guid.Empty
                    HeldEvents = events.Count
                    StoredEvents = state.StoredEvents.Count
                    Writes = state.WriteCount
                }
        }

    /// Sends `command` to an actor with no events, then Create to the same activation.
    let private beforeCreateAsync command =
        task {
            let state = ValidationSetTestState([])
            let! actor = activateAsync state
            let! refused = sendAsync state actor "before-create" command
            let! created = sendAsync state actor "create" (ValidationSetCommand.Create(validationSet createdBranchId))
            return [| refused; created |]
        }

    /// Creates a ValidationSet, then updates and deletes it on a new activation.
    let private createUpdateDeleteAsync () =
        task {
            let createState = ValidationSetTestState([])
            let! creator = activateAsync createState
            let! created = sendAsync createState creator "create" (ValidationSetCommand.Create(validationSet createdBranchId))

            let state = ValidationSetTestState(createState.StoredEvents)
            let! actor = activateAsync state
            let! updated = sendAsync state actor "update" (ValidationSetCommand.Update(validationSet updatedBranchId))
            let! deleted = sendAsync state actor "delete" (ValidationSetCommand.DeleteLogical(false, "test"))
            return [| created; updated; deleted |]
        }

    /// Sends the route's full copy back after DeleteLogical, then reloads the saved events.
    let private updateAfterDeleteAsync scenario =
        task {
            let state = ValidationSetTestState([])
            let! actor = activateAsync state
            let! created = sendAsync state actor "create" (ValidationSetCommand.Create(validationSet createdBranchId))
            let! beforeDelete = actor.Get "read"
            let! deleted = sendAsync state actor "delete" (ValidationSetCommand.DeleteLogical(false, "retired"))

            let! writer = if scenario = StaleUpdate then Task.FromResult actor else activateAsync state

            let! current = writer.Get "read-deleted"
            let snapshot = if scenario = StaleUpdate then beforeDelete.Value else current.Value
            let update = ValidationSetCommand.Update { snapshot with TargetBranchId = updatedBranchId }
            let! refused = sendAsync state writer "update" update
            let! reloaded = activateAsync (ValidationSetTestState(state.StoredEvents))
            let! saved = reloaded.Get "reload"
            Assert.That(saved, Is.EqualTo current, "The persisted deletion must survive replay.")
            return [| created; deleted; refused |]
        }

    /// Runs one scenario and prints its outcomes as one base64 JSON line. Returns the process exit code.
    let run (scenario: string) =
        try
            // The actor's modules read the logger factory when they first load, so this comes before anything touches them.
            Grace.Actors.Context.setLoggerFactory NullLoggerFactory.Instance

            let outcomes =
                match scenario with
                | Ownership ->
                    (ownershipAsync ()).GetAwaiter().GetResult()
                    [||]
                | SdkDelete ->
                    (sdkDeleteAsync ()).GetAwaiter().GetResult()
                    [||]
                | SdkReadback ->
                    (sdkReadbackAsync ()).GetAwaiter().GetResult()
                    [||]
                | Positive ->
                    (ValidationSetPositive.run false).GetAwaiter().GetResult()
                    [||]
                | NoGrant ->
                    (ValidationSetPositive.run true).GetAwaiter().GetResult()
                    [||]
                | Lifecycle ->
                    (readLifecycleAsync ()).GetAwaiter().GetResult()
                    [||]
                | UpdateBeforeCreate -> (beforeCreateAsync (ValidationSetCommand.Update(validationSet updatedBranchId))).GetAwaiter().GetResult()
                | DeleteBeforeCreate -> (beforeCreateAsync (ValidationSetCommand.DeleteLogical(false, "test"))).GetAwaiter().GetResult()
                | CreateUpdateDelete -> createUpdateDeleteAsync().GetAwaiter().GetResult()
                | StaleUpdate
                | UpdateDeleted -> (updateAfterDeleteAsync scenario).GetAwaiter().GetResult()
                | other -> failwith $"Unknown scenario {other}."

            Console.WriteLine(
                "OUTCOME "
                + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(outcomes)))
            )

            0
        with ex ->
            Console.WriteLine($"ERROR {ex}")
            2

/// Covers which commands the real ValidationSet actor accepts before Create and after Create or DeleteLogical. Each case runs in its
/// own child process with explicit local settings (ValidationSetActorChild).
[<NonParallelizable>]
type ValidationSetActorTests() =

    /// Runs one scenario in a child process of this test assembly and returns the outcome of each command it sent.
    let runChild (scenario: string) =
        let startInfo = Diagnostics.ProcessStartInfo("dotnet")
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.ArgumentList.Add(typeof<ValidationSetActorTests>.Assembly.Location)
        startInfo.ArgumentList.Add(ValidationSetActorChild.Command)
        startInfo.ArgumentList.Add(scenario)

        // The child inherits no Grace or Azure settings. Grace.Actors' context builds a Blob client from the settings
        // below and never connects. Nothing listens on port 9.
        for name in Seq.toArray startInfo.Environment.Keys do
            if
                name.StartsWith("grace", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("azure", StringComparison.OrdinalIgnoreCase)
            then
                startInfo.Environment.Remove(name) |> ignore

        startInfo.Environment[Constants.EnvironmentVariables.DebugEnvironment] <- "Local"

        startInfo.Environment[Constants.EnvironmentVariables.AzureStorageConnectionString] <- "BlobEndpoint=http://127.0.0.1:9/grace-unit-tests;"

        use child = Diagnostics.Process.Start(startInfo)
        let standardOutput = child.StandardOutput.ReadToEndAsync()
        let standardError = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit(TimeSpan.FromMinutes(2.0))) then
            child.Kill(true)
            Assert.Fail($"{scenario}: the child process did not finish.")

        let output = standardOutput.Result
        let errors = standardError.Result
        Assert.That(child.ExitCode, Is.EqualTo 0, $"{scenario}: child exit code. Output: {output} Errors: {errors}")

        let line =
            output.Split('\n')
            |> Array.map (fun line -> line.Trim())
            |> Array.find (fun line -> line.StartsWith("OUTCOME ", StringComparison.Ordinal))

        let json = Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring("OUTCOME ".Length)))
        JsonSerializer.Deserialize<ValidationSetCommandOutcome array>(json)

    /// A missing record must not keep an empty activation alive for the next caller.
    [<Test>]
    member _.ValidationSetReadLifecycle() = runChild ValidationSetActorChild.Lifecycle |> ignore

    /// Verify the approved positive grants through the SDK and registered routes.
    [<Test>]
    member _.ValidationSetPositiveRoutes() = runChild ValidationSetActorChild.Positive |> ignore

    /// A visible Repository without the requested grant must return 403 before reaching the actor.
    [<Test>]
    member _.ValidationSetVisibleWithoutGrant() = runChild ValidationSetActorChild.NoGrant |> ignore

    /// Verify SDK readback and event replay with the real ValidationSet actor and in-memory state.
    [<Test>]
    member _.ValidationSetSdkUpdateReadback() = runChild ValidationSetActorChild.SdkReadback |> ignore

    /// Check Delete and subsequent SDK Get on both the original and a replayed activation.
    [<Test>]
    member _.ValidationSetSdkDeleteReadback() = runChild ValidationSetActorChild.SdkDelete |> ignore

    /// Check missing responses, saved history and subsequent reads using one fabricated request scope.
    [<Test>]
    member _.ValidationSetOwnershipLifecycle() = runChild ValidationSetActorChild.Ownership |> ignore

    /// The actor refuses Update and DeleteLogical before Create, holds and writes nothing, and still accepts Create.
    [<TestCase(ValidationSetActorChild.UpdateBeforeCreate)>]
    [<TestCase(ValidationSetActorChild.DeleteBeforeCreate)>]
    member _.``a command for a ValidationSet that was never created is refused and saves nothing``(scenario: string) =
        let outcomes = runChild scenario

        let refused =
            {
                Answer = "The validation set does not exist."
                AnswerCorrelationId = "before-create"
                Exists = false
                IsDeleted = false
                TargetBranchId = Guid.Empty
                HeldEvents = 0
                StoredEvents = 0
                Writes = 0
            }

        let created =
            {
                Answer = "Ok"
                AnswerCorrelationId = "create"
                Exists = true
                IsDeleted = false
                TargetBranchId = ValidationSetActorChild.createdBranchId
                HeldEvents = 1
                StoredEvents = 1
                Writes = 1
            }

        Assert.That(outcomes, Is.EqualTo<ValidationSetCommandOutcome array> [| refused; created |])

    /// The actor accepts Update and DeleteLogical for a ValidationSet it loaded from storage, and writes each.
    [<Test>]
    member _.``an existing ValidationSet can be updated and deleted``() =
        let outcomes = runChild ValidationSetActorChild.CreateUpdateDelete

        let created =
            {
                Answer = "Ok"
                AnswerCorrelationId = "create"
                Exists = true
                IsDeleted = false
                TargetBranchId = ValidationSetActorChild.createdBranchId
                HeldEvents = 1
                StoredEvents = 1
                Writes = 1
            }

        // The new activation starts its own write count with one event already stored.
        let updated =
            { created with AnswerCorrelationId = "update"; TargetBranchId = ValidationSetActorChild.updatedBranchId; HeldEvents = 2; StoredEvents = 2 }

        let deleted = { updated with AnswerCorrelationId = "delete"; IsDeleted = true; HeldEvents = 3; StoredEvents = 3; Writes = 2 }

        Assert.That(outcomes, Is.EqualTo<ValidationSetCommandOutcome array> [| created; updated; deleted |])

    /// An Update cannot undo or edit a logical deletion, even when the caller read the old DTO.
    [<TestCase(ValidationSetActorChild.StaleUpdate)>]
    [<TestCase(ValidationSetActorChild.UpdateDeleted)>]
    member _.``a deleted ValidationSet refuses Update and saves nothing``(scenario: string) =
        let outcomes = runChild scenario
        let deleted = outcomes[1]
        Assert.That(outcomes[0].Answer, Is.EqualTo "Ok")
        Assert.That(deleted.Answer, Is.EqualTo "Ok")
        Assert.That(deleted.IsDeleted, Is.True)
        Assert.That(deleted.TargetBranchId, Is.EqualTo ValidationSetActorChild.createdBranchId)
        let refused = { deleted with Answer = "The ValidationSet was deleted."; AnswerCorrelationId = "update" }
        Assert.That(outcomes[2], Is.EqualTo refused)
