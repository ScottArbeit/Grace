namespace Grace.Server.Unit.Tests

open Grace.Actors.Interfaces
open Grace.Actors.ValidationSet
open Grace.Shared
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

/// Check the requirements Apply collects across pages and the Pass results that satisfy them.
[<TestFixture>]
type ValidationRequirementTests() =
    /// Final sigma and ordinary sigma match in result names. Keep the newest spelling across pages.
    [<Test>]
    member _.ApplyUsesTheSameNameComparisonForRequirementsAndPasses() =
        let branch = Guid.NewGuid()
        let promotion = Guid.NewGuid()
        let check = { Name = "ος"; Version = "V1"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }

        let older =
            { ValidationSetDto.Default with
                TargetBranchId = branch
                Validations =
                    [
                        { check with Name = "ΟΣ"; Version = "v1" }
                    ]
            }

        let newer =
            { older with
                CreatedAt =
                    older.CreatedAt
                    + NodaTime.Duration.FromSeconds(1L)
                Validations = [ check ]
            }

        let collect = Grace.Actors.Services.collectRequirements branch

        let requirements =
            collect (collect [] [ newer ]) [ older ]
            |> List.map (fun (_, _, v) -> v)

        let result = ValidationResultDto.Default

        let passing =
            { result with
                PromotionSetId = Some promotion
                StepsComputationAttempt = Some 1
                ValidationName = "ΟΣ"
                ValidationVersion = "v1"
                Output = { result.Output with Status = ValidationStatus.Pass }
            }

        Assert.That(Grace.Actors.Services.remainingValidations promotion 1 requirements [ passing ], Is.Empty)
        Assert.That(requirements, Is.EqualTo([ check ]))
        let padded = { passing with ValidationName = " ΟΣ " }
        Assert.That(Grace.Actors.Services.remainingValidations promotion 1 requirements [ padded ], Is.EqualTo([ check ]))

    /// The Kelvin sign lowercases to k, but a Pass for K cannot satisfy a requirement for K.
    [<Test>]
    member _.ApplyKeepsNamesThatNeedSeparatePasses() =
        let branch = Guid.NewGuid()
        let check = { Name = "K"; Version = "1"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
        let kelvin = { check with Name = "K" }
        let row = { ValidationSetDto.Default with TargetBranchId = branch; Validations = [ check; kelvin ] }

        let requirements =
            Grace.Actors.Services.collectRequirements branch [] [ row ]
            |> List.map (fun (_, _, v) -> v)

        Assert.That(requirements, Is.EqualTo([ check; kelvin ]))

    /// Keep version normalization separate from name comparison and trim only when collecting requirements.
    [<Test>]
    member _.ApplyPreservesVersionAndWhitespaceRules() =
        let branch = Guid.NewGuid()
        let check = { Name = " Build "; Version = " Σ "; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
        let other = { check with Version = "ς" }

        let row =
            { ValidationSetDto.Default with
                TargetBranchId = branch
                Validations =
                    [
                        check
                        { check with Name = "BUILD"; Version = "σ" }
                        other
                    ]
            }

        let requirements =
            Grace.Actors.Services.collectRequirements branch [] [ row ]
            |> List.map (fun (_, _, v) -> v)

        Assert.That(requirements, Is.EqualTo([ check; other ]))

/// Holds a ValidationSet actor's events in memory, and counts the writes the actor asks for.
type ValidationSetTestState(stored: seq<ValidationSetEvent>) =
    let storedEvents = List<ValidationSetEvent>(stored)
    let mutable activationEvents = List<ValidationSetEvent>(storedEvents)

    /// The number of times the actor wrote its state.
    member val WriteCount = 0 with get, set

    /// A copy of the events that were written.
    member _.StoredEvents = List<ValidationSetEvent>(storedEvents)

    interface IPersistentState<List<ValidationSetEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = storedEvents.Count > 0

        member _.ReadStateAsync() =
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

/// Stands in for Orleans' grain context, so a directly constructed ValidationSet actor has a grain identity to log.
type ValidationSetTestGrainContext() =
    inherit DispatchProxy()

    override _.Invoke(methodInfo, _arguments) =
        match methodInfo.Name with
        | "get_GrainId" -> box (GrainId.Create(GrainType.Create("grace-test-validation-set"), GrainIdKeyExtensions.CreateGuidKey(Guid.Empty)))
        | name -> failwith $"The test grain context doesn't implement {name}."

/// What the ValidationSet actor answered to one command, and what it held and had written afterwards.
type ValidationSetCommandOutcome =
    {
        Answer: string
        AnswerCorrelationId: string
        Exists: bool
        IsDeleted: bool
        TargetBranchId: Guid
        HeldEvents: int
        StoredEvents: int
        Writes: int
    }

/// Sends commands to the real ValidationSet actor inside a child process of this test assembly (see
/// Program.fs). Building the actor loads Grace.Actors' process-wide context, which reads Grace.Shared's Azure settings
/// once per process, so it must not run in the process that runs the other tests.
module ValidationSetActorChild =

    /// The first argument that sends Program.main here.
    [<Literal>]
    let Command = "validation-set-actor"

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

    /// Builds a ValidationSet for the Branch with `branchId`.
    let private validationSet branchId =
        { ValidationSetDto.Default with
            ValidationSetId = validationSetId
            RepositoryId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000004697")
            TargetBranchId = branchId
        }

    /// Builds and activates the real ValidationSet actor over `state`.
    let private activateAsync (state: ValidationSetTestState) =
        task {
            let actor = ValidationSetActor(state)

            typeof<Grain>
                .GetProperty(
                    "GrainContext",
                    BindingFlags.Instance
                    ||| BindingFlags.Public
                    ||| BindingFlags.NonPublic
                )
                .SetValue(actor, DispatchProxy.Create<IGrainContext, ValidationSetTestGrainContext>())

            do!
                (actor :> IGrainBase)
                    .OnActivateAsync(CancellationToken.None)

            return actor :> IValidationSetActor
        }

    /// Sends one command, and records the answer and the actor's state after it.
    let private sendAsync (state: ValidationSetTestState) (actor: IValidationSetActor) (correlationId: string) (command: ValidationSetCommand) =
        task {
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
                | UpdateBeforeCreate ->
                    (beforeCreateAsync (ValidationSetCommand.Update(validationSet updatedBranchId)))
                        .GetAwaiter()
                        .GetResult()
                | DeleteBeforeCreate ->
                    (beforeCreateAsync (ValidationSetCommand.DeleteLogical(false, "test")))
                        .GetAwaiter()
                        .GetResult()
                | CreateUpdateDelete -> createUpdateDeleteAsync().GetAwaiter().GetResult()
                | StaleUpdate
                | UpdateDeleted ->
                    (updateAfterDeleteAsync scenario)
                        .GetAwaiter()
                        .GetResult()
                | other -> failwith $"Unknown scenario {other}."

            Console.WriteLine(
                "OUTCOME "
                + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(outcomes)))
            )

            0
        with
        | ex ->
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

        startInfo.Environment[
            Constants.EnvironmentVariables.DebugEnvironment
        ] <- "Local"

        startInfo.Environment[
            Constants.EnvironmentVariables.AzureStorageConnectionString
        ] <- "BlobEndpoint=http://127.0.0.1:9/grace-unit-tests;"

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
