namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Actors.Interfaces
open Grace.Server
open Grace.Shared
open Grace.Shared.Validation.Errors
open Grace.Types
open Grace.Types.Common
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans
open Orleans.Runtime
open System
open System.Reflection
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Runs #1254's recorded-owner controls through the real Organization actor, inside a child process of this test assembly
/// (see Program.fs). Building the actor loads Grace.Actors' process-wide context, which reads Grace.Shared's Azure
/// settings once per process, so it must not run in the process that runs the other tests.
module OrganizationRecordedOwnerChild =

    /// The first argument that sends Program.main here.
    [<Literal>]
    let Command = "organization-recorded-owner"

    /// The scenario that sends commands to the real Organization actor.
    [<Literal>]
    let ActorCommands = "actor-commands"

    let recordedOwner = Guid.Parse("6a0b1c2d-0000-4000-8000-000000002254")
    let organizationId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000003254")

    /// A grain context whose GrainId is a fixed test identity.
    let private grainContext () = DispatchProxy.Create<IGrainContext, PhysicalDeletionTestGrainProxy>()

    /// Builds the real Organization actor over `state`, with a grain identity, and activates it.
    let private activateOrganization (state: PhysicalDeletionTestState<Organization.OrganizationEvent>) =
        task {
            let actor = Grace.Actors.Organization.OrganizationActor(state)
            let context = grainContext ()
            let runtime = DispatchProxy.Create<IGrainRuntime, PhysicalDeletionTestGrainProxy>()

            let flags = BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic

            typeof<Grain>.GetProperty("GrainContext", flags).SetValue(actor, context)

            typeof<Grain>.GetField("<Runtime>k__BackingField", flags).SetValue(actor, runtime)

            do! (actor :> IGrainBase).OnActivateAsync(CancellationToken.None)

            return actor
        }

    /// A rename naming the owner Grace recorded for the organization, then a rename naming no owner, as Grace's own
    /// internal callers send. Returns the answers, resulting names, stored event count and cleared name keys.
    let private actorCommandsAsync (cleared: ResizeArray<string>) =
        task {
            let created: Organization.OrganizationEvent =
                { Event = Organization.OrganizationEventType.Created(organizationId, "recorded", recordedOwner); Metadata = EventMetadata.New "created" "test" }

            let state = PhysicalDeletionTestState<Organization.OrganizationEvent>([ created ], false)
            let! actor = activateOrganization state
            let organizationActor = actor :> IOrganizationActor

            let send (command: Organization.OrganizationCommand) (namedOwner: OwnerId option) (correlationId: string) =
                task {
                    let metadata = EventMetadata.New correlationId "test"

                    namedOwner
                    |> Option.iter (fun ownerId -> metadata.Properties[nameof OwnerId] <- $"{ownerId}")

                    match! organizationActor.Handle command metadata with
                    | Ok _ -> return "Ok"
                    | Error error -> return error.Error
                }

            let! recordedOwnerAnswer = send (Organization.OrganizationCommand.SetName "renamed-by-owner") (Some recordedOwner) "set-name-recorded-owner"
            let! afterRecordedOwner = organizationActor.Get "read-after-recorded-owner"
            let! noOwnerAnswer = send (Organization.OrganizationCommand.SetName "renamed-unbound") None "set-name-no-owner"
            let! atEnd = organizationActor.Get "read-at-end"

            return
                {|
                    RecordedOwner = recordedOwnerAnswer
                    NameAfterRecordedOwner = afterRecordedOwner.OrganizationName
                    NoOwner = noOwnerAnswer
                    NameAtEnd = atEnd.OrganizationName
                    StoredAtEnd = state.DurableEvents.Count
                    ClearedNames = cleared.ToArray()
                |}
                |> box
        }

    /// Runs one scenario and prints its outcome as one base64 JSON line. Returns the process exit code.
    let run (scenario: string) =
        try
            // Services reads the logger factory when it first loads, so this comes before anything touches it.
            Grace.Actors.Context.setLoggerFactory NullLoggerFactory.Instance
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            let outcome =
                match scenario with
                | ActorCommands ->
                    let cleared = ResizeArray<string>()

                    let factory =
                        Grace.Server.Tests.ActorTestHarness.grainFactory (fun kind key ->
                            if kind <> typeof<IOrganizationNameActor> then
                                failwith $"Unexpected grain {kind.Name}."

                            Grace.Server.Tests.ActorTestHarness.clearingNameGrain<IOrganizationNameActor> key "ClearOrganizationId" cleared.Add)

                    let previous = Grace.Actors.Context.orleansClient
                    Grace.Actors.Context.setOrleansClient factory

                    try
                        actorCommandsAsync(cleared).GetAwaiter().GetResult()
                    finally
                        Grace.Actors.Context.setOrleansClient previous
                | other -> failwith $"Unknown scenario {other}."

            Console.WriteLine(
                "OUTCOME "
                + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(outcome)))
            )

            0
        with ex ->
            Console.WriteLine($"ERROR {ex}")
            2

/// Covers #1254's binding of OrganizationAdmin commands to the owner Grace recorded for the organization, through the
/// real Organization actor. Each case runs in its own child process with explicit local settings
/// (OrganizationRecordedOwnerChild).
[<NonParallelizable>]
type OrganizationRecordedOwnerTests() =

    /// Runs one scenario in a child process of this test assembly and returns the parsed outcome.
    let runChild (scenario: string) =
        let startInfo = Diagnostics.ProcessStartInfo("dotnet")
        startInfo.UseShellExecute <- false
        startInfo.CreateNoWindow <- true
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true

        startInfo.ArgumentList.Add(typeof<OrganizationRecordedOwnerTests>.Assembly.Location)

        startInfo.ArgumentList.Add(OrganizationRecordedOwnerChild.Command)
        startInfo.ArgumentList.Add(scenario)

        // Explicit local settings, as in BranchReferenceListHandlerTests: Grace.Actors' context builds a Blob client from
        // them and never connects. UseDevelopmentStorage=true is Azurite's public value. Inherited credential settings
        // are removed, so the child can't pick any up.
        for name in
            [
                Constants.EnvironmentVariables.AzureStorageKey
                Constants.EnvironmentVariables.AzureCosmosDBConnectionString
                Constants.EnvironmentVariables.AzureServiceBusConnectionString
                "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
                "GRACE_TESTING"
            ] do
            startInfo.Environment.Remove(name) |> ignore

        startInfo.Environment[Constants.EnvironmentVariables.DebugEnvironment] <- "Local"

        startInfo.Environment[Constants.EnvironmentVariables.AzureStorageConnectionString] <- "UseDevelopmentStorage=true"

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
        JsonDocument.Parse(json)

    /// The actor runs a rename that names the owner Grace recorded for the organization, and one that names no owner,
    /// and stores each.
    [<Test>]
    member _.``the organization actor runs a rename naming the recorded owner or no owner``() =
        use outcome = runChild OrganizationRecordedOwnerChild.ActorCommands
        let root = outcome.RootElement

        Assert.That(root.GetProperty("RecordedOwner").GetString(), Is.EqualTo "Ok", "a rename naming the recorded owner runs.")

        Assert.That(root.GetProperty("NameAfterRecordedOwner").GetString(), Is.EqualTo "renamed-by-owner")

        Assert.That(root.GetProperty("NoOwner").GetString(), Is.EqualTo "Ok", "a rename naming no owner runs.")
        Assert.That(root.GetProperty("NameAtEnd").GetString(), Is.EqualTo "renamed-unbound")
        Assert.That(root.GetProperty("StoredAtEnd").GetInt32(), Is.EqualTo 3)

        let owner = OrganizationRecordedOwnerChild.recordedOwner

        Assert.That(
            root.GetProperty("ClearedNames").EnumerateArray()
            |> Seq.map (fun key -> key.GetString()),
            Is.EqualTo
                [
                    $"{owner}|recorded"
                    $"{owner}|renamed-by-owner"
                    $"{owner}|renamed-by-owner"
                    $"{owner}|renamed-unbound"
                ]
        )

/// The Organization grain interface plus IGrainBase, so Orleans helpers can read a test grain's identity.
type IGatedOrganizationActor =
    inherit IOrganizationActor
    inherit IGrainBase

/// Covers #1254's handoff from the Organization routes to the actor: the six admin routes pass the owner the
/// request was authorized under in the command metadata, which is what the actor's recorded-owner check compares.
/// The Organization.Server handlers reach the actor through the process-wide grain factory, so this runs in the grain
/// test process.
[<NonParallelizable>]
type OrganizationRecordedOwnerHandoffTests() =

    let ownerId = Guid.Parse("6a0b1c2d-0000-4000-8000-000000004254")

    /// Sends `parameters` to `route` on a request that names `ownerId`, with a synthetic Organization grain that records
    /// the owner each command's metadata carries ("<none>" when it carries none). Returns the status, body and owners.
    let sendAsync (container: RecordingCosmosContainer) (route: HttpHandler) (organizationId: Guid) (isDeleted: bool) (parameters: obj) =
        task {
            let sentOwners = Collections.Generic.List<string>()

            let organization =
                Grace.Server.Tests.ActorTestHarness.dispatchProxy<IOrganizationActor>(fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "IsDeleted" -> box (Task.FromResult isDeleted)
                    | "Handle" ->
                        let metadata = arguments[1] :?> EventMetadata

                        match metadata.Properties.TryGetValue(nameof OwnerId) with
                        | true, value -> sentOwners.Add value
                        | _ -> sentOwners.Add "<none>"

                        box (Task.FromResult<GraceResult<string>>(Ok(GraceReturnValue.Create "handled" metadata.CorrelationId)))
                    | name -> failwith $"Unexpected Organization call {name}.")

            let organizationTurns = Grace.Server.Tests.SimulatedGrainTurns("organization", TimeSpan.FromSeconds 30.0)
            let organizationGrainId = GrainId.Create(GrainType.Create("organization"), GrainIdKeyExtensions.CreateGuidKey(organizationId))

            let factory =
                Grace.Server.Tests.ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<IOrganizationActor> then
                        box (Grace.Server.Tests.ActorTestHarness.turnGated<IGatedOrganizationActor> organizationTurns organizationGrainId organization)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            use services =
                ServiceCollection().AddGiraffe().AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions)).BuildServiceProvider()

            let correlationId = $"organization-owner-handoff-{organizationId:N}"
            let context = Microsoft.AspNetCore.Http.DefaultHttpContext()
            context.RequestServices <- services
            context.Items[Constants.CorrelationId] <- correlationId

            context.Items[nameof GraceIds] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    HasOwner = true
                    HasOrganization = true
                }

            context.Request.ContentType <- "application/json"
            context.Request.Body <- new IO.MemoryStream(Encoding.UTF8.GetBytes(Utilities.serialize parameters))
            use response = new IO.MemoryStream()
            context.Response.Body <- response

            let previousLoggerFactory = ApplicationContext.loggerFactory
            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance

            use activity = (new Diagnostics.Activity("organization-owner-handoff")).Start()

            try
                do!
                    Grace.Server.Tests.ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                            let previousContainer = Grace.Actors.Context.cosmosContainer

                            try
                                Grace.Actors.Context.setCosmosContainer container
                                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                                let! _ = route (fun context -> Task.FromResult(Some context)) context
                                ()
                            finally
                                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                                Grace.Actors.Context.setCosmosContainer previousContainer
                        }
                        :> Task)
            finally
                ApplicationContext.loggerFactory <- previousLoggerFactory

            return context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()), sentOwners.ToArray()
        }

    /// Each owner-bound route answers 200 and sends the actor one command whose metadata names the request's owner.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``every organization admin route passes the request's owner to the actor``() =
        task {
            let deleteParameters = Parameters.Organization.DeleteOrganizationParameters()
            deleteParameters.DeleteReason <- "handoff test"

            let setNameParameters = Parameters.Organization.SetOrganizationNameParameters()
            setNameParameters.NewName <- "HandoffRenamed"

            let routes: (string * HttpHandler * bool * obj) list =
                [
                    "delete", Grace.Server.Organization.Delete, false, box deleteParameters
                    "undelete", Grace.Server.Organization.Undelete, true, box (Parameters.Organization.UndeleteOrganizationParameters())
                    "setName", Grace.Server.Organization.SetName, false, box setNameParameters
                    "setType",
                    Grace.Server.Organization.SetType,
                    false,
                    box (Parameters.Organization.SetOrganizationTypeParameters(OrganizationType = "Private"))
                    "setSearchVisibility",
                    Grace.Server.Organization.SetSearchVisibility,
                    false,
                    box (Parameters.Organization.SetOrganizationSearchVisibilityParameters(SearchVisibility = "NotVisible"))
                    "setDescription",
                    Grace.Server.Organization.SetDescription,
                    false,
                    box (Parameters.Organization.SetOrganizationDescriptionParameters(Description = "handoff test"))
                ]

            for name, route, isDeleted, parameters in routes do
                let container = RecordingCosmosContainer(fun _ -> [ Ok [||] ])
                let! status, body, sentOwners = sendAsync container route (Guid.NewGuid()) isDeleted parameters
                Assert.That(status, Is.EqualTo 200, $"{name}: {body}")
                Assert.That(sentOwners, Is.EqualTo [| string ownerId |], $"{name} passes the request's owner to the actor.")
        }

    /// Another Organization's current name prevents the route from sending a rename command.
    [<Test; Category(Grace.Server.Tests.ActorTestHarness.InProcessGrains); Explicit(Grace.Server.Tests.ActorTestHarness.InProcessGrainsOnly)>]
    member _.``setName refuses another Organization's renamed name regardless of case before sending a command``() =
        task {
            let holder = Grace.Actors.Services.OrganizationEventValue()

            holder.State <-
                [|
                    { Event = Organization.OrganizationEventType.Created(Guid.NewGuid(), "Original", ownerId); Metadata = EventMetadata.New "created" "test" }
                    { Event = Organization.OrganizationEventType.NameSet "Reserved"; Metadata = EventMetadata.New "renamed" "test" }
                |]

            let container = RecordingCosmosContainer(fun _ -> [ Ok [| box holder |] ])
            let parameters = Parameters.Organization.SetOrganizationNameParameters()
            parameters.NewName <- "RESERVED"
            let! status, body, sentOwners = sendAsync container Grace.Server.Organization.SetName (Guid.NewGuid()) false parameters
            Assert.That(status, Is.EqualTo 400, body)
            let error = Utilities.deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(OrganizationError.getErrorMessage OrganizationError.OrganizationNameAlreadyExists), body)
            Assert.That(sentOwners, Is.Empty)
            Assert.That(container.PagesRead, Is.EqualTo 1)
        }
