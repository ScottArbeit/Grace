namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Types.ContentBlockMetadata
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module ManifestContributionWorkflowActor = Grace.Actors.ManifestContributionWorkflow

/// Handle requests an older build wrote, read the way a silo reads a request body, and delivered to the real grain.
module ManifestContributionWorkflowLegacyRequest =

    open Grace.Actors.Interfaces
    open Microsoft.Extensions.DependencyInjection
    open Microsoft.Extensions.Logging
    open Orleans
    open Orleans.Runtime
    open Orleans.Serialization
    open Orleans.Serialization.Invocation
    open Orleans.Serialization.NodaTime
    open System.Threading
    open System.Threading.Tasks

    /// IManifestContributionWorkflowActor.Handle requests written by 58b5811a, which serialized the command with a
    /// generated codec that wrote none of its case fields. Each carries EventMetadata with correlation id
    /// `corr-legacy-<case>`.
    let requests =
        dict [ "Start",
               "MAF2uhnIzygiaW52IixbR3JhaW5SZWZdLFtHcmFjZS5BY3RvcnMuSW50ZXJmYWNlcytJTWFuaWZlc3RDb250cmlidXRpb25Xb3JrZmxvd0FjdG9yLEdyYWNlLkFjdG9yc10sIjg0MDdGMTEwIikwAYxSUNW9R3JhY2UuVHlwZXMuTWFuaWZlc3RDb250cmlidXRpb25Xb3JrZmxvdytNYW5pZmVzdENvbnRyaWJ1dGlvbldvcmtmbG93Q29tbWFuZCtTdGFydCxHcmFjZS5UeXBlc+jgMQHBrzyECWpzb25AWUdyYWNlLlR5cGVzLkNvbW1vbitFdmVudE1ldGFkYXRhLEdyYWNlLlR5cGVzQRoCeyJUaW1lc3RhbXAiOiIyMDI2LTEyLTA1VDAwOjAwOjAwWiIsIkNvcnJlbGF0aW9uSWQiOiJjb3JyLWxlZ2FjeS1TdGFydCIsIlByaW5jaXBhbCI6ImxlZ2FjeS1jYWxsZXIiLCJDbGllbnRUeXBlIjpudWxsLCJQcm9wZXJ0aWVzIjp7fX3g4A=="
               "RecordRangeSucceeded",
               "MAF2uhnIzygiaW52IixbR3JhaW5SZWZdLFtHcmFjZS5BY3RvcnMuSW50ZXJmYWNlcytJTWFuaWZlc3RDb250cmlidXRpb25Xb3JrZmxvd0FjdG9yLEdyYWNlLkFjdG9yc10sIjg0MDdGMTEwIikwAUC37jfbR3JhY2UuVHlwZXMuTWFuaWZlc3RDb250cmlidXRpb25Xb3JrZmxvdytNYW5pZmVzdENvbnRyaWJ1dGlvbldvcmtmbG93Q29tbWFuZCtSZWNvcmRSYW5nZVN1Y2NlZWRlZCxHcmFjZS5UeXBlc+jgMQHBrzyECWpzb25AWUdyYWNlLlR5cGVzLkNvbW1vbitFdmVudE1ldGFkYXRhLEdyYWNlLlR5cGVzQVYCeyJUaW1lc3RhbXAiOiIyMDI2LTEyLTA1VDAwOjAwOjAwWiIsIkNvcnJlbGF0aW9uSWQiOiJjb3JyLWxlZ2FjeS1SZWNvcmRSYW5nZVN1Y2NlZWRlZCIsIlByaW5jaXBhbCI6ImxlZ2FjeS1jYWxsZXIiLCJDbGllbnRUeXBlIjpudWxsLCJQcm9wZXJ0aWVzIjp7fX3g4A=="
               "RecordRangeFailed",
               "MAF2uhnIzygiaW52IixbR3JhaW5SZWZdLFtHcmFjZS5BY3RvcnMuSW50ZXJmYWNlcytJTWFuaWZlc3RDb250cmlidXRpb25Xb3JrZmxvd0FjdG9yLEdyYWNlLkFjdG9yc10sIjg0MDdGMTEwIikwAWxttaXVR3JhY2UuVHlwZXMuTWFuaWZlc3RDb250cmlidXRpb25Xb3JrZmxvdytNYW5pZmVzdENvbnRyaWJ1dGlvbldvcmtmbG93Q29tbWFuZCtSZWNvcmRSYW5nZUZhaWxlZCxHcmFjZS5UeXBlc+jgMQHBrzyECWpzb25AWUdyYWNlLlR5cGVzLkNvbW1vbitFdmVudE1ldGFkYXRhLEdyYWNlLlR5cGVzQUoCeyJUaW1lc3RhbXAiOiIyMDI2LTEyLTA1VDAwOjAwOjAwWiIsIkNvcnJlbGF0aW9uSWQiOiJjb3JyLWxlZ2FjeS1SZWNvcmRSYW5nZUZhaWxlZCIsIlByaW5jaXBhbCI6ImxlZ2FjeS1jYWxsZXIiLCJDbGllbnRUeXBlIjpudWxsLCJQcm9wZXJ0aWVzIjp7fX3g4A==" ]

    /// The serializer registration Grace.Server uses: generated codecs, NodaTime codecs and the Grace JSON fallback.
    let private serializer =
        lazy
            (let services = ServiceCollection()

             services.AddSerializer (fun builder ->
                 builder.AddAssembly(typeof<ManifestContributionWorkflowDto>.Assembly)
                 |> ignore

                 builder.AddAssembly(Reflection.Assembly.Load("Grace.Orleans.CodeGen"))
                 |> ignore

                 builder.AddNodaTimeSerializers() |> ignore

                 builder.AddJsonSerializer(
                     isSupported =
                         (fun candidateType ->
                             not (String.IsNullOrEmpty(candidateType.Namespace))
                             && candidateType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                     jsonSerializerOptions = Grace.Shared.Constants.JsonSerializerOptions
                 )
                 |> ignore)
             |> ignore

             services
                 .BuildServiceProvider()
                 .GetRequiredService<Serializer>())

    /// Reads one retained request as a silo reads a request body, and returns the two arguments Handle receives.
    let decode case =
        let request = serializer.Value.Deserialize<obj>(Convert.FromBase64String requests[case]) :?> IInvokable

        Assert.That(request.GetInterfaceType(), Is.EqualTo(typeof<IManifestContributionWorkflowActor>))
        Assert.That(request.GetMethodName(), Is.EqualTo("Handle"))

        // F# refuses to cast null to these types, but null is what this build reads.
        let argument index : 'T =
            match request.GetArgument index with
            | null -> Unchecked.defaultof<'T>
            | value -> value :?> 'T

        let command: ManifestContributionWorkflowCommand = argument 0
        let metadata: EventMetadata = argument 1
        command, metadata

    /// One log entry the grain wrote, with the structured values its rejection warning carries.
    type LogRecord = { Level: LogLevel; Command: string; Error: string; CorrelationId: string }

    /// What one Handle call did: its reply or the exception it threw, its log entries, and the stored document.
    type Delivery =
        {
            Outcome: Choice<GraceResult<ManifestContributionWorkflowDecision>, exn>
            Logs: LogRecord list
            Document: StoredGrainDocument<ManifestContributionWorkflowDto>
        }

    /// Activates the real grain over an empty stored document and calls Handle with the given arguments. A non-empty
    /// `callerCorrelationId` is set in the request context first, as `CreateActorProxyWithCorrelationId` does for a caller.
    let deliver (primaryKey: string) (callerCorrelationId: string) (command: ManifestContributionWorkflowCommand) (metadata: EventMetadata) =
        task {
            let document =
                StoredGrainDocument<ManifestContributionWorkflowDto>(
                    (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
                    (fun stored -> ActorTestHarness.fromCosmosGrainDocument<ManifestContributionWorkflowDto> (unbox<string> stored)),
                    (fun () -> ManifestContributionWorkflowDto.Default)
                )

            let logs = ResizeArray<LogRecord>()

            let logger =
                { new ILogger with
                    member _.BeginScope<'TState>(_: 'TState) = null
                    member _.IsEnabled _ = true

                    member _.Log<'TState>(level, _, state: 'TState, _: exn, _: Func<'TState, exn, string>) =
                        let value name =
                            match box state with
                            | :? IReadOnlyList<KeyValuePair<string, obj>> as pairs ->
                                pairs
                                |> Seq.tryFind (fun pair -> pair.Key = name)
                                |> Option.map (fun pair -> string pair.Value)
                                |> Option.defaultValue "<absent>"
                            | _ -> "<absent>"

                        lock logs (fun () -> logs.Add { Level = level; Command = value "Command"; Error = value "Error"; CorrelationId = value "CorrelationId" })
                }

            let loggerFactory =
                { new ILoggerFactory with
                    member _.CreateLogger _ = logger
                    member _.AddProvider _ = ()
                    member _.Dispose() = ()
                }

            let factory = ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"Handle made an unexpected grain call to {grainInterface.Name}.")
            let mutable outcome = Choice2Of2(InvalidOperationException "Handle never ran.": exn)

            do!
                ActorTestHarness.withActorContextLogging factory loggerFactory (fun () ->
                    task {
                        RequestContext.Clear()

                        if not (String.IsNullOrEmpty callerCorrelationId) then
                            RequestContext.Set(Grace.Shared.Constants.CorrelationId, callerCorrelationId)

                        let grain = Grace.Actors.ManifestContributionWorkflow.ManifestContributionWorkflowActor(document.Activate())
                        ActorTestHarness.attachGrain grain (GrainId.Create(GrainType.Create("manifestcontributionworkflow"), primaryKey)) factory ignore
                        do! grain.OnActivateAsync(CancellationToken.None)

                        try
                            let! result =
                                (grain :> IManifestContributionWorkflowActor)
                                    .Handle
                                    command
                                    metadata

                            outcome <- Choice1Of2 result
                        with
                        | ex -> outcome <- Choice2Of2 ex

                        RequestContext.Clear()
                    }
                    :> Task)

            return { Outcome = outcome; Logs = List.ofSeq logs; Document = document }
        }

/// Sends one Start, again and again, to the real workflow grain and its real ContentBlock grains over stored documents.
/// As in Orleans, a workflow activation answers every call until it retires; the next call then gets a new activation.
type RetriedContribution(repositoryId: RepositoryId, storagePoolId: StoragePoolId, manifestAddress: ManifestAddress, direction, addresses) =

    let workflowDocument =
        StoredGrainDocument<ManifestContributionWorkflowDto>(
            (fun state -> box (ActorTestHarness.toCosmosGrainDocument state)),
            (fun stored -> ActorTestHarness.fromCosmosGrainDocument<ManifestContributionWorkflowDto> (unbox<string> stored)),
            (fun () -> ManifestContributionWorkflowDto.Default),
            EnforceEtag = true
        )

    let blocks = Dictionary<string, IContentBlockMetadataActor>()
    let mutable activation: IManifestContributionWorkflowActor option = None
    let mutable afterRead: (unit -> Task) option = None

    let blockKey address = Grace.Actors.ContentBlockMetadataActorKey.Create storagePoolId address

    /// The block grain as the workflow sees it. Every call reaches the real grain.
    let observedBlock key =
        ActorTestHarness.dispatchProxy<IContentBlockMetadataActor> (fun methodInfo arguments ->
            if methodInfo.Name = "Get" then
                task {
                    let! current = blocks[ key ].Get(arguments[0] :?> CorrelationId)

                    match afterRead with
                    | Some change ->
                        afterRead <- None
                        do! change ()
                    | None -> ()

                    return current
                }
                |> box
            else
                methodInfo.Invoke(blocks[key], arguments))

    let dedupe = ActorTestHarness.dispatchProxy<IDedupeBlockWindowsActor> (fun _ _ -> box Task.CompletedTask)

    let factory =
        ActorTestHarness.grainFactory (fun grainInterface key ->
            if grainInterface = typeof<IContentBlockMetadataActor> then
                box (observedBlock (string key))
            elif grainInterface = typeof<IDedupeBlockWindowsActor> then
                box dedupe
            else
                failwith $"Unexpected grain {grainInterface.Name}.")

    /// The workflow's stored document, whose writes a test can fail.
    member _.Stored = workflowDocument

    /// The workflow as storage holds it.
    member _.Saved = ActorTestHarness.fromCosmosGrainDocument<ManifestContributionWorkflowDto> (unbox<string> workflowDocument.Document.Value)

    /// Ends the current workflow activation, as a server restart does.
    member _.Restart() = activation <- None

    /// Runs `change` once, after the workflow next reads a block's metadata and before it adjusts the count.
    member _.AfterNextRead change = afterRead <- Some change

    /// The real grain for one block.
    member _.Block address = blocks[blockKey address]

    /// Runs `body` with the block grains active and holding no metadata.
    member _.Run(body: unit -> Task) =
        ActorTestHarness.withActorContext factory (fun () ->
            task {
                for address in addresses do
                    let events =
                        StoredGrainDocument<List<ContentBlockMetadataEvent>>(
                            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                            (fun stored -> ActorTestHarness.fromCosmosGrainDocument<List<ContentBlockMetadataEvent>> (unbox<string> stored)),
                            (fun () -> List<ContentBlockMetadataEvent>())
                        )

                    let grain = Grace.Actors.ContentBlockMetadata.ContentBlockMetadataActor(events.Activate())
                    ActorTestHarness.attachGrain grain (GrainId.Create("contentblockmetadata", blockKey address)) factory ignore
                    do! grain.OnActivateAsync(CancellationToken.None)
                    blocks[blockKey address] <- grain

                do! body ()
            })

    /// Adds one physical range to a block, as a finished upload does.
    member this.Upload(address: ContentBlockAddress, ordinal) =
        task {
            let operationId = $"upload-{address}-{ordinal}"

            let! merged =
                (this.Block address).MergePhysicalRanges
                    {
                        OperationId = operationId
                        StoragePoolId = storagePoolId
                        ContentBlockAddress = address
                        BlockFormatVersion = 1s
                        StoragePlacement =
                            {
                                StorageAccountName = "cas-account"
                                StorageContainerName = StorageContainerName "cas-container"
                                ObjectKey = Grace.Shared.StorageKeys.contentBlockObjectKey address
                                ETag = Some "etag-1"
                            }
                        Ranges =
                            [|
                                {
                                    OrdinalStart = ordinal
                                    OrdinalCount = 1
                                    ActiveManifestCount = 0
                                    PhysicalOffset = int64 ordinal * 128L
                                    PhysicalLength = 128L
                                }
                            |]
                        ExpectedMetadataVersion = None
                        RequireMissingMetadata = false
                        ExpectedRanges = Array.empty
                        IsFinalizeContribution = true
                    }
                    (EventMetadata.New operationId "tester")

            match merged with
            | Ok _ -> ()
            | Error error -> Assert.Fail($"The upload failed: {error.Error}")
        }

    /// Sends the Start and returns its error, the message of the exception it threw, or "none".
    member _.StartError() =
        task {
            try
                let! current =
                    match activation with
                    | Some current -> Task.FromResult current
                    | None ->
                        task {
                            let grain = Grace.Actors.ManifestContributionWorkflow.ManifestContributionWorkflowActor(workflowDocument.Activate())
                            let key = Grace.Actors.ManifestContributionWorkflow.primaryKey repositoryId storagePoolId manifestAddress

                            ActorTestHarness.attachGrain grain (GrainId.Create("manifestcontributionworkflow", key)) factory (fun () -> activation <- None)

                            do! grain.OnActivateAsync(CancellationToken.None)
                            activation <- Some(grain :> IManifestContributionWorkflowActor)
                            return activation.Value
                        }

                let ranges =
                    addresses
                    |> List.map (fun address -> { StoragePoolId = storagePoolId; ContentBlockAddress = address })
                    |> List.toArray

                match! current.Start "workflow-start" repositoryId storagePoolId manifestAddress direction ranges 1L (EventMetadata.New "corr-start" "tester")
                    with
                | Ok _ -> return "none"
                | Error error -> return error.Error
            with
            | ex -> return ex.Message
        }

/// Covers manifest Contribution Workflow Actor behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ManifestContributionWorkflowActorTests() =

    /// Returns the ranges the workflow has yet to complete.
    let pendingRanges (workflow: ManifestContributionWorkflowDto) =
        workflow.Ranges
        |> Array.filter (fun range ->
            workflow.CompletedRanges
            |> Array.exists (fun completed -> completed.Range = range)
            |> not)

    let timestamp = Instant.FromUtc(2026, 5, 24, 14, 0)
    let repositoryId = Guid.Parse("a6c6b60a-d4d2-40f6-8362-258dbe75a5bf")
    let storagePoolId = StoragePoolId "pool-main"
    let otherStoragePoolId = StoragePoolId "pool-archive"
    let manifestAddress = "manifest:blake3:alpha"

    let range0 = { StoragePoolId = storagePoolId; ContentBlockAddress = ContentBlockAddress "block-a" }

    let range1 = { StoragePoolId = storagePoolId; ContentBlockAddress = ContentBlockAddress "block-b" }

    /// Constructs metadata fixtures used by the server unit manifest Contribution Workflow Actor assertions.
    let metadata correlationId =
        {
            Timestamp = timestamp
            CorrelationId = correlationId
            Principal = "tester"
            ClientType = Microsoft.FSharp.Core.Option.None
            Properties = Dictionary<string, string>()
        }

    /// Builds start With Ranges test data for the server unit manifest Contribution Workflow Actor scenarios in this file.
    let startWithRanges direction ranges =
        ManifestContributionWorkflowCommand.Start("workflow-start", repositoryId, storagePoolId, manifestAddress, direction, ranges, 1L)

    /// Builds a start command carrying the counter revision that orders contribution cycles.
    let startWithOperationAtRevision operationId direction ranges counterRevision =
        ManifestContributionWorkflowCommand.Start(operationId, repositoryId, storagePoolId, manifestAddress, direction, ranges, counterRevision)

    let start direction = startWithRanges direction [| range0; range1 |]

    let succeeded operationId range = ManifestContributionWorkflowCommand.RecordRangeSucceeded(operationId, repositoryId, storagePoolId, manifestAddress, range)

    /// Builds succeeded For test data for the server unit manifest Contribution Workflow Actor scenarios in this file.
    let succeededFor repositoryId manifestAddress operationId range =
        ManifestContributionWorkflowCommand.RecordRangeSucceeded(operationId, repositoryId, storagePoolId, manifestAddress, range)

    /// Builds failed test data for the server unit manifest Contribution Workflow Actor scenarios in this file.
    let failed operationId range message =
        ManifestContributionWorkflowCommand.RecordRangeFailed(operationId, repositoryId, storagePoolId, manifestAddress, range, message)

    /// Applies all inputs to drive the server unit manifest Contribution Workflow Actor state transition under test.
    let applyAll events current =
        events
        |> List.fold (fun state event -> ManifestContributionWorkflowDto.UpdateDto event state) current

    /// Builds expect Ok test data for the server unit manifest Contribution Workflow Actor scenarios in this file.
    let expectOk result =
        match result with
        | Ok decision -> decision
        | Error error ->
            Assert.Fail($"Expected command to succeed, got {error.Error}.")
            Unchecked.defaultof<ManifestContributionWorkflowDecision>

    /// Verifies add/remove/add cycles cannot reuse the original downstream ContentBlock operation identity.
    [<Test>]
    member _.CounterRevisionDistinguishesDownstreamContentBlockOperationIdentity() =
        let originalAdd = ManifestContributionWorkflowActor.contentBlockOperationId "workflow-cycle" 1L 0
        let removal = ManifestContributionWorkflowActor.contentBlockOperationId "workflow-cycle" 2L 0
        let laterAddAfterRedisLoss = ManifestContributionWorkflowActor.contentBlockOperationId "workflow-cycle" 3L 0

        Assert.That(removal, Is.Not.EqualTo(originalAdd))
        Assert.That(laterAddAfterRedisLoss, Is.Not.EqualTo(originalAdd))
        Assert.That(laterAddAfterRedisLoss, Is.Not.EqualTo(removal))

    /// Verifies a completed cycle is overwritten by the next bounded workflow snapshot.
    [<Test>]
    member _.NextCycleOverwritesPriorRangeProgress() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-bounded-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

        let firstRange =
            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "bounded-range-0" range0) (metadata "corr-bounded-range-0")
            |> expectOk

        let afterFirst = applyAll firstRange.Events afterStart

        let secondRange =
            ManifestContributionWorkflowActor.decideCommand
                (started.Events @ firstRange.Events)
                afterFirst
                (succeeded "bounded-range-1" range1)
                (metadata "corr-bounded-range-1")
            |> expectOk

        let restarted =
            ManifestContributionWorkflowActor.decideCommand
                (started.Events
                 @ firstRange.Events @ secondRange.Events)
                secondRange.Workflow
                (startWithOperationAtRevision "bounded-next-cycle" ManifestContributionDirection.Decrement [| range0 |] 2L)
                (metadata "corr-bounded-next-cycle")
            |> expectOk

        Assert.That(restarted.Workflow.Revision, Is.EqualTo(4L))
        Assert.That(restarted.Workflow.Ranges, Is.EquivalentTo([| range0 |]))
        Assert.That(restarted.Workflow.CompletedRanges, Is.Empty)
        Assert.That(restarted.Workflow.FailedRanges, Is.Empty)

    /// Verifies snapshot-only restart recovery replays start and range completion without persisted lifetime events.
    [<Test>]
    member _.SnapshotOnlyRecoveryReplaysCurrentProgress() =
        let startCommand = start ManifestContributionDirection.Increment

        let started =
            ManifestContributionWorkflowActor.decideCommand [] ManifestContributionWorkflowDto.Default startCommand (metadata "corr-snapshot-start")
            |> expectOk

        let replayedStart =
            ManifestContributionWorkflowActor.decideCommand [] started.Workflow startCommand (metadata "corr-snapshot-start-replay")
            |> expectOk

        Assert.That(replayedStart.WasIdempotentReplay, Is.True)
        Assert.That(replayedStart.Events, Is.Empty)

        let rangeCommand = succeeded "snapshot-range" range0

        let completed =
            ManifestContributionWorkflowActor.decideCommand [] started.Workflow rangeCommand (metadata "corr-snapshot-range")
            |> expectOk

        let replayedRange =
            ManifestContributionWorkflowActor.decideCommand [] completed.Workflow rangeCommand (metadata "corr-snapshot-range-replay")
            |> expectOk

        Assert.That(replayedRange.WasIdempotentReplay, Is.True)
        Assert.That(replayedRange.Events, Is.Empty)
        Assert.That(replayedRange.Intents, Is.Empty)

    /// Verifies bounded workflow progress uses a Cosmos-compatible JSON array shape.
    [<Test>]
    member _.BoundedProgressSerializesWithoutDictionaryKeys() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-json-start")
            |> expectOk

        let progressed =
            ManifestContributionWorkflowActor.decideCommand [] started.Workflow (succeeded "json-range" range0) (metadata "corr-json-range")
            |> expectOk

        let json = JsonSerializer.Serialize(progressed.Workflow, Grace.Shared.Constants.JsonSerializerOptions)
        use document = JsonDocument.Parse json
        let completedRanges = document.RootElement.GetProperty("CompletedRanges")
        let failedRanges = document.RootElement.GetProperty("FailedRanges")

        Assert.That(completedRanges.ValueKind, Is.EqualTo(JsonValueKind.Array))
        Assert.That(completedRanges.GetArrayLength(), Is.EqualTo(1))
        let completedRange = completedRanges[ 0 ].GetProperty("Range")
        Assert.That(completedRange.ValueKind, Is.EqualTo(JsonValueKind.Object))

        Assert.That(
            completedRange
                .GetProperty("StoragePoolId")
                .GetString(),
            Is.EqualTo(storagePoolId)
        )

        Assert.That(
            completedRange
                .GetProperty("ContentBlockAddress")
                .GetString(),
            Is.EqualTo(string range0.ContentBlockAddress)
        )

        let mutable ignoredProperty = Unchecked.defaultof<JsonElement>
        Assert.That(completedRange.TryGetProperty("OrdinalStart", &ignoredProperty), Is.False)
        Assert.That(completedRange.TryGetProperty("OrdinalCount", &ignoredProperty), Is.False)
        Assert.That(failedRanges.ValueKind, Is.EqualTo(JsonValueKind.Array))

    /// Verifies bounded failed-range progress retains enough identity for snapshot-only retries.
    [<Test>]
    member _.SnapshotOnlyRecoveryReplaysFailedRange() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-failure-start")
            |> expectOk

        let failureCommand = failed "snapshot-failure" range0 "transient"

        let failedRange =
            ManifestContributionWorkflowActor.decideCommand [] started.Workflow failureCommand (metadata "corr-failure")
            |> expectOk

        let replay =
            ManifestContributionWorkflowActor.decideCommand [] failedRange.Workflow failureCommand (metadata "corr-failure-replay")
            |> expectOk

        Assert.That(replay.WasIdempotentReplay, Is.True)
        Assert.That(replay.Events, Is.Empty)
        Assert.That(replay.Workflow.Revision, Is.EqualTo(failedRange.Workflow.Revision))

    /// Verifies that workflow Primary Key Combines Repository Id Storage Pool Id And Manifest Address.
    [<Test>]
    member _.WorkflowPrimaryKeyCombinesRepositoryIdStoragePoolIdAndManifestAddress() =
        let key = ManifestContributionWorkflowActor.primaryKey repositoryId storagePoolId manifestAddress

        Assert.That(key, Is.EqualTo("a6c6b60ad4d240f68362258dbe75a5bf|pool-main|manifest:blake3:alpha"))

    /// Verifies that start Rejects Duplicate Ranges.
    [<Test>]
    member _.StartRejectsDuplicateRanges() =
        let duplicateStart = startWithRanges ManifestContributionDirection.Increment [| range0; range0 |]

        let result = ManifestContributionWorkflowActor.decideCommand [] ManifestContributionWorkflowDto.Default duplicateStart (metadata "corr-duplicate")

        match result with
        | Ok _ -> Assert.Fail("Expected duplicate ranges to reject.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow ranges must be unique."))

    /// Verifies that start Rejects Ranges From Different Storage Pool.
    [<Test>]
    member _.StartRejectsRangesFromDifferentStoragePool() =
        let foreignRange = { range1 with StoragePoolId = otherStoragePoolId }
        let crossPoolStart = startWithRanges ManifestContributionDirection.Increment [| range0; foreignRange |]

        let result =
            ManifestContributionWorkflowActor.decideCommand [] ManifestContributionWorkflowDto.Default crossPoolStart (metadata "corr-cross-pool-range")

        match result with
        | Ok _ -> Assert.Fail("Expected workflow start with a foreign storage-pool range to reject.")
        | Error error ->
            Assert.That(
                error.Error,
                Is.EqualTo("ManifestContributionWorkflow range StoragePoolId must match workflow StoragePoolId. Expected pool-main, actual pool-archive.")
            )

    /// Verifies that reused Start Operation Id With Different Payload Rejects Instead Of Replaying.
    [<Test>]
    member _.ReusedStartOperationIdWithDifferentPayloadRejectsInsteadOfReplaying() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default
        let mismatchedStart = startWithRanges ManifestContributionDirection.Increment [| range0 |]

        let replay = ManifestContributionWorkflowActor.decideCommand started.Events afterStart mismatchedStart (metadata "corr-start-reused")

        match replay with
        | Ok _ -> Assert.Fail("Expected reused start operation id with different payload to reject.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow operation id was already used with a different payload."))

    /// Verifies a workflow start can resume after bounded range progress replaced LastOperationId.
    [<Test>]
    member _.StartReplayAfterRangeProgressResumesCurrentWorkflow() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start-resume")
            |> expectOk

        let progressed =
            ManifestContributionWorkflowActor.decideCommand [] started.Workflow (succeeded "range-resume" range0) (metadata "corr-range-resume")
            |> expectOk

        let replay =
            ManifestContributionWorkflowActor.decideCommand [] progressed.Workflow (start ManifestContributionDirection.Increment) (metadata "corr-start-retry")
            |> expectOk

        Assert.That(replay.WasIdempotentReplay, Is.True)
        Assert.That(replay.Events, Is.Empty)

        Assert.That(
            replay.Workflow.CompletedRanges
            |> Array.exists (fun completed -> completed.Range = range0),
            Is.True
        )

        let pending = pendingRanges replay.Workflow
        Assert.That(pending, Has.Length.EqualTo(1))
        Assert.That(pending[0], Is.EqualTo(range1))

    /// Verifies that reused Range Success Operation Id With Different Range Rejects Instead Of Replaying.
    [<Test>]
    member _.ReusedRangeSuccessOperationIdWithDifferentRangeRejectsInsteadOfReplaying() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

        let firstSuccess =
            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "range-shared" range0) (metadata "corr-range-0")
            |> expectOk

        let allEvents = started.Events @ firstSuccess.Events
        let afterSuccess = applyAll firstSuccess.Events afterStart

        let replay = ManifestContributionWorkflowActor.decideCommand allEvents afterSuccess (succeeded "range-shared" range1) (metadata "corr-range-reused")

        match replay with
        | Ok _ -> Assert.Fail("Expected reused range operation id with different range to reject.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow operation id was already used with a different payload."))

    /// Verifies that completed Workflow Can Start Next Cycle For Same Manifest.
    [<Test>]
    member _.CompletedWorkflowCanStartNextCycleForSameManifest() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

        let range0Done =
            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "range-0" range0) (metadata "corr-range-0")
            |> expectOk

        let afterRange0 = applyAll range0Done.Events afterStart

        let range1Done =
            ManifestContributionWorkflowActor.decideCommand
                (started.Events @ range0Done.Events)
                afterRange0
                (succeeded "range-1" range1)
                (metadata "corr-range-1")
            |> expectOk

        let completedEvents =
            started.Events
            @ range0Done.Events @ range1Done.Events

        let restarted =
            ManifestContributionWorkflowActor.decideCommand
                completedEvents
                range1Done.Workflow
                (startWithOperationAtRevision "workflow-restart" ManifestContributionDirection.Decrement [| range0 |] 2L)
                (metadata "corr-restart")
            |> expectOk

        Assert.That(restarted.Workflow.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.InProgress))
        Assert.That(restarted.Workflow.Direction, Is.EqualTo(ManifestContributionDirection.Decrement))
        let restartedPending = pendingRanges restarted.Workflow
        Assert.That(restartedPending.Length, Is.EqualTo(1))
        Assert.That(restartedPending[0], Is.EqualTo(range0))

    /// Verifies that a superseded completed start cannot reopen an older contribution cycle.
    [<Test>]
    member _.SupersededCompletedStartDoesNotReapplyContentBlockDelta() =
        let olderStart = startWithOperationAtRevision "workflow-older" ManifestContributionDirection.Increment [| range0 |] 1L

        let olderStarted =
            ManifestContributionWorkflowActor.decideCommand [] ManifestContributionWorkflowDto.Default olderStart (metadata "corr-older-start")
            |> expectOk

        let olderCompleted =
            ManifestContributionWorkflowActor.decideCommand [] olderStarted.Workflow (succeeded "workflow-older-range" range0) (metadata "corr-older-range")
            |> expectOk

        Assert.That(olderCompleted.Intents.Length, Is.EqualTo(1))

        let newerStart = startWithOperationAtRevision "workflow-newer" ManifestContributionDirection.Decrement [| range0 |] 2L

        let newerStarted =
            ManifestContributionWorkflowActor.decideCommand [] olderCompleted.Workflow newerStart (metadata "corr-newer-start")
            |> expectOk

        let newerCompleted =
            ManifestContributionWorkflowActor.decideCommand [] newerStarted.Workflow (succeeded "workflow-newer-range" range0) (metadata "corr-newer-range")
            |> expectOk

        Assert.That(newerCompleted.Intents.Length, Is.EqualTo(1))

        let supersededReplay =
            ManifestContributionWorkflowActor.decideCommand [] newerCompleted.Workflow olderStart (metadata "corr-older-replay")
            |> expectOk

        Assert.That(supersededReplay.WasIdempotentReplay, Is.True)
        Assert.That(supersededReplay.Events, Is.Empty)
        Assert.That(supersededReplay.Intents, Is.Empty)
        Assert.That(supersededReplay.Workflow.StartOperationId, Is.EqualTo(newerCompleted.Workflow.StartOperationId))
        Assert.That(supersededReplay.Workflow.Direction, Is.EqualTo(ManifestContributionDirection.Decrement))

    /// Verifies that one counter revision cannot identify two different contribution operations.
    [<Test>]
    member _.SameCounterRevisionWithDifferentOperationRejects() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (startWithOperationAtRevision "workflow-revision-owner" ManifestContributionDirection.Increment [| range0 |] 7L)
                (metadata "corr-revision-owner")
            |> expectOk

        let completed =
            ManifestContributionWorkflowActor.decideCommand
                []
                started.Workflow
                (succeeded "workflow-revision-owner-range" range0)
                (metadata "corr-revision-owner-range")
            |> expectOk

        let conflicting =
            ManifestContributionWorkflowActor.decideCommand
                []
                completed.Workflow
                (startWithOperationAtRevision "workflow-revision-conflict" ManifestContributionDirection.Decrement [| range0 |] 7L)
                (metadata "corr-revision-conflict")

        match conflicting with
        | Ok _ -> Assert.Fail("Expected a different operation at the current counter revision to reject.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow counter revision was already used by a different operation."))

    /// Verifies that range Progress Rejects When Command Target Does Not Match Workflow Target.
    [<Test>]
    member _.RangeProgressRejectsWhenCommandTargetDoesNotMatchWorkflowTarget() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default
        let wrongRepositoryId = Guid.Parse("24560efe-bb67-4be8-b0d1-1a11990e66b1")

        let result =
            ManifestContributionWorkflowActor.decideCommandForKey
                (Some(ManifestContributionWorkflowActor.primaryKey repositoryId storagePoolId manifestAddress))
                started.Events
                afterStart
                (succeededFor wrongRepositoryId manifestAddress "range-wrong-target" range0)
                (metadata "corr-wrong-target")

        match result with
        | Ok _ -> Assert.Fail("Expected range progress for a mismatched command target to reject.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow command target does not match the grain key."))

    /// Verifies that workflow Primary Key Distinguishes Same Manifest Address Across Storage Pools.
    [<Test>]
    member _.WorkflowPrimaryKeyDistinguishesSameManifestAddressAcrossStoragePools() =
        let mainKey = ManifestContributionWorkflowActor.primaryKey repositoryId storagePoolId manifestAddress
        let archiveKey = ManifestContributionWorkflowActor.primaryKey repositoryId otherStoragePoolId manifestAddress

        Assert.That(archiveKey, Is.Not.EqualTo(mainKey))

        let archiveRange = { range0 with StoragePoolId = otherStoragePoolId }

        let archiveStart =
            ManifestContributionWorkflowCommand.Start(
                "workflow-archive",
                repositoryId,
                otherStoragePoolId,
                manifestAddress,
                ManifestContributionDirection.Increment,
                [| archiveRange |],
                1L
            )

        let result =
            ManifestContributionWorkflowActor.decideCommandForKey
                (Some mainKey)
                []
                ManifestContributionWorkflowDto.Default
                archiveStart
                (metadata "corr-cross-pool")

        match result with
        | Ok _ -> Assert.Fail("Expected cross-pool workflow command on same manifest address to reject against the wrong grain key.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow command target does not match the grain key."))

    /// Verifies that activation Resume Returns Only Uncompleted Ranges.
    [<Test>]
    member _.ActivationResumeReturnsOnlyUncompletedRanges() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

        let completedRange0 =
            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "range-0" range0) (metadata "corr-range-0")
            |> expectOk

        let allEvents = started.Events @ completedRange0.Events
        let afterActivation = applyAll allEvents ManifestContributionWorkflowDto.Default

        Assert.That(afterActivation.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.InProgress))
        let pending = pendingRanges afterActivation
        Assert.That(pending.Length, Is.EqualTo(1))
        Assert.That(pending[0], Is.EqualTo(range1))

    /// Verifies that partial Batch Failure Retries Only Failed Range And Then Completes.
    [<Test>]
    member _.PartialBatchFailureRetriesOnlyFailedRangeAndThenCompletes() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

        let range0Done =
            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "range-0" range0) (metadata "corr-range-0")
            |> expectOk

        let afterRange0 = applyAll range0Done.Events afterStart

        let range1Failed =
            ManifestContributionWorkflowActor.decideCommand
                (started.Events @ range0Done.Events)
                afterRange0
                (failed "range-1-failed" range1 "transient")
                (metadata "corr-range-1-failed")
            |> expectOk

        let afterFailure = applyAll range1Failed.Events afterRange0

        Assert.That(afterFailure.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.InProgress))
        let pendingAfterFailure = pendingRanges afterFailure
        Assert.That(pendingAfterFailure.Length, Is.EqualTo(1))
        Assert.That(pendingAfterFailure[0], Is.EqualTo(range1))

        Assert.That(
            afterFailure.FailedRanges
            |> Array.exists (fun failure -> failure.Range = range1),
            Is.True
        )

        let retrySucceeded =
            ManifestContributionWorkflowActor.decideCommand
                (started.Events
                 @ range0Done.Events @ range1Failed.Events)
                afterFailure
                (succeeded "range-1-retry" range1)
                (metadata "corr-range-1-retry")
            |> expectOk

        Assert.That(retrySucceeded.Workflow.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.Completed))
        Assert.That(pendingRanges retrySucceeded.Workflow, Is.Empty)

    /// Verifies that range Success Emits One Active Count Intent And Replay Does Not Emit Second Intent.
    [<Test>]
    member _.RangeSuccessEmitsOneActiveCountIntentAndReplayDoesNotEmitSecondIntent() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

        let firstSuccess =
            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "range-0" range0) (metadata "corr-range-0")
            |> expectOk

        Assert.That(firstSuccess.Intents.Length, Is.EqualTo(1))
        Assert.That(firstSuccess.Intents[0], Is.EqualTo(ManifestContributionWorkflowIntent.AdjustRangeActiveManifestCount(range0, 1)))

        let allEvents = started.Events @ firstSuccess.Events
        let afterSuccess = applyAll firstSuccess.Events afterStart

        let replay =
            ManifestContributionWorkflowActor.decideCommand allEvents afterSuccess (succeeded "range-0" range0) (metadata "corr-range-0-replay")
            |> expectOk

        Assert.That(replay.WasIdempotentReplay, Is.True)
        Assert.That(replay.Events, Is.Empty)
        Assert.That(replay.Intents, Is.Empty)

    /// Verifies that increment And Decrement Directions Produce Opposite Active Range Deltas.
    [<Test>]
    member _.IncrementAndDecrementDirectionsProduceOppositeActiveRangeDeltas() =
        /// Builds start And Succeed test data for the server unit manifest Contribution Workflow Actor scenarios in this file.
        let startAndSucceed direction =
            let started =
                ManifestContributionWorkflowActor.decideCommand
                    []
                    ManifestContributionWorkflowDto.Default
                    (start direction)
                    (metadata $"corr-start-{direction}")
                |> expectOk

            let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "range-0" range0) (metadata $"corr-range-{direction}")
            |> expectOk

        let increment = startAndSucceed ManifestContributionDirection.Increment
        let decrement = startAndSucceed ManifestContributionDirection.Decrement

        Assert.That(increment.Intents.Length, Is.EqualTo(1))
        Assert.That(increment.Intents[0], Is.EqualTo(ManifestContributionWorkflowIntent.AdjustRangeActiveManifestCount(range0, 1)))
        Assert.That(decrement.Intents.Length, Is.EqualTo(1))
        Assert.That(decrement.Intents[0], Is.EqualTo(ManifestContributionWorkflowIntent.AdjustRangeActiveManifestCount(range0, -1)))

    /// A decrement stays in progress until both ranges succeed.
    [<Test>]
    member _.DecrementWorkflowCompletesOnlyAfterBothRangesSucceed() =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Decrement)
                (metadata "corr-start")
            |> expectOk

        let afterStart = applyAll started.Events ManifestContributionWorkflowDto.Default

        Assert.That(afterStart.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.InProgress))
        Assert.That(pendingRanges afterStart, Is.EquivalentTo([| range0; range1 |]))

        let range0Done =
            ManifestContributionWorkflowActor.decideCommand started.Events afterStart (succeeded "range-0" range0) (metadata "corr-range-0")
            |> expectOk

        let afterRange0 = applyAll range0Done.Events afterStart

        Assert.That(afterRange0.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.InProgress))
        Assert.That(pendingRanges afterRange0, Is.EqualTo([| range1 |]))

        let range1Done =
            ManifestContributionWorkflowActor.decideCommand
                (started.Events @ range0Done.Events)
                afterRange0
                (succeeded "range-1" range1)
                (metadata "corr-range-1")
            |> expectOk

        Assert.That(range1Done.Workflow.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.Completed))
        Assert.That(pendingRanges range1Done.Workflow, Is.Empty)

        Assert.That(
            range1Done.Workflow.CompletedRanges
            |> Array.map (fun completed -> completed.Range),
            Is.EquivalentTo([| range0; range1 |])
        )

    /// A Handle request from a build that still wrote commands with the generated codec arrives here with its command
    /// unreadable. The grain gives the typed refusal that build gave the same request, and writes nothing.
    [<TestCase("request", "Start")>]
    [<TestCase("request", "RecordRangeSucceeded")>]
    [<TestCase("request", "RecordRangeFailed")>]
    [<TestCase("request-without-caller-correlation", "Start")>]
    [<TestCase("request-without-caller-correlation", "RecordRangeSucceeded")>]
    [<TestCase("request-without-caller-correlation", "RecordRangeFailed")>]
    [<TestCase("command-with-metadata", "Start")>]
    [<TestCase("command-with-metadata", "RecordRangeSucceeded")>]
    [<TestCase("command-with-metadata", "RecordRangeFailed")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LegacyHandleRequestGetsThePriorTypedRefusalAndWritesNothing(shape: string, case: string) =
        task {
            let primaryKey = ManifestContributionWorkflowActor.primaryKey repositoryId storagePoolId manifestAddress
            let decodedCommand, decodedMetadata = ManifestContributionWorkflowLegacyRequest.decode case

            // This build reads the older build's command as null, and the request's EventMetadata after it as null too.
            Assert.That(isNull (box decodedCommand), Is.True, "The older build's command reads as null.")
            Assert.That(isNull (box decodedMetadata), Is.True, "The EventMetadata after that command reads as null.")

            // "request" is the request as it arrives over RPC, from a caller that set its correlation id in the request
            // context; "command-with-metadata" is the same unreadable command with the metadata intact.
            let callerCorrelationId, metadataArgument, expectedCorrelationId =
                match shape with
                | "request" -> $"corr-caller-{case}", decodedMetadata, $"corr-caller-{case}"
                | "request-without-caller-correlation" -> String.Empty, decodedMetadata, String.Empty
                | "command-with-metadata" -> String.Empty, metadata $"corr-metadata-{case}", $"corr-metadata-{case}"
                | other -> failwith $"Unknown shape {other}."

            // The older build read the same request as this case with every field empty, and its decider refused that.
            let emptyCase =
                match case with
                | "Start" -> ManifestContributionWorkflowCommand.Start(null, Guid.Empty, null, null, Unchecked.defaultof<_>, null, 0L)
                | "RecordRangeSucceeded" -> ManifestContributionWorkflowCommand.RecordRangeSucceeded(null, Guid.Empty, null, null, Unchecked.defaultof<_>)
                | "RecordRangeFailed" -> ManifestContributionWorkflowCommand.RecordRangeFailed(null, Guid.Empty, null, null, Unchecked.defaultof<_>, null)
                | other -> failwith $"Unknown case {other}."

            let priorRefusal =
                match
                    ManifestContributionWorkflowActor.decideCommandForKey
                        (Some primaryKey)
                        Seq.empty
                        ManifestContributionWorkflowDto.Default
                        emptyCase
                        (metadata expectedCorrelationId)
                    with
                | Error error -> error
                | Ok _ -> failwith "The decider accepted a command with every field empty."

            let! delivery = ManifestContributionWorkflowLegacyRequest.deliver primaryKey callerCorrelationId decodedCommand metadataArgument

            let thrown =
                match delivery.Outcome with
                | Choice2Of2 ex -> ex.GetType().FullName
                | Choice1Of2 _ -> "nothing"

            Assert.That(thrown, Is.EqualTo("nothing"), "Handle refuses a command it cannot read instead of throwing.")

            match delivery.Outcome with
            | Choice1Of2 (Error error) ->
                Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow command requires a non-empty operation id."))
                Assert.That(error.Error, Is.EqualTo(priorRefusal.Error))
                Assert.That(error.Exception, Is.EqualTo(priorRefusal.Exception))
                Assert.That(error.Properties, Is.Empty)
                Assert.That(error.CorrelationId, Is.EqualTo(expectedCorrelationId))
            | other -> Assert.Fail($"Expected the typed refusal, got {other}.")

            Assert.That(delivery.Document.Writes, Is.Zero, "Nothing is written.")
            Assert.That(delivery.Document.Document.IsNone, Is.True, "The stored document is unchanged.")

            let warnings =
                delivery.Logs
                |> List.filter (fun record -> record.Level = Microsoft.Extensions.Logging.LogLevel.Warning)

            Assert.That(warnings, Has.Length.EqualTo(1), "The refusal logs one warning, as before.")
            Assert.That(warnings.Head.Error, Is.EqualTo(priorRefusal.Error))
            Assert.That(warnings.Head.CorrelationId, Is.EqualTo(expectedCorrelationId))
            Assert.That(warnings.Head.Command, Is.EqualTo(nameof ManifestContributionWorkflowCommand))
        }

    /// A saved failure's operation id covers one Repository, storage pool, manifest and range. A new message doesn't let
    /// it be used for another.
    [<TestCase("Repository")>]
    [<TestCase("StoragePool")>]
    [<TestCase("Manifest")>]
    [<TestCase("Range")>]
    member _.FailedRangeOperationIdIsRejectedForAnotherScopeOrRangeWhenTheMessageDiffers(changed: string) =
        let started =
            ManifestContributionWorkflowActor.decideCommand
                []
                ManifestContributionWorkflowDto.Default
                (start ManifestContributionDirection.Increment)
                (metadata "corr-start")
            |> expectOk

        let failedRange =
            ManifestContributionWorkflowActor.decideCommand [] started.Workflow (failed "range-0-failed" range0 "first") (metadata "corr-first")
            |> expectOk

        let reused =
            let command repositoryId storagePoolId manifestAddress range =
                ManifestContributionWorkflowCommand.RecordRangeFailed("range-0-failed", repositoryId, storagePoolId, manifestAddress, range, "second")

            match changed with
            | "Repository" -> command (Guid.Parse("24560efe-bb67-4be8-b0d1-1a11990e66b1")) storagePoolId manifestAddress range0
            | "StoragePool" -> command repositoryId otherStoragePoolId manifestAddress range0
            | "Manifest" -> command repositoryId storagePoolId "manifest:blake3:beta" range0
            | "Range" -> command repositoryId storagePoolId manifestAddress range1
            | other -> failwith $"Unknown change {other}."

        match ManifestContributionWorkflowActor.decideCommand [] failedRange.Workflow reused (metadata "corr-reused") with
        | Ok _ -> Assert.Fail($"Expected the operation id to be rejected for another {changed}.")
        | Error error -> Assert.That(error.Error, Is.EqualTo("ManifestContributionWorkflow operation id was already used with a different payload."))

    /// Retries one Start through the real workflow and ContentBlock grains. Each retry reports why it failed, the saved
    /// failure keeps the newest reason, an identical failure writes nothing, and the retry that succeeds counts once.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetriedStartReportsAndSavesTheNewestFailureThenCountsOnce() =
        task {
            let addressA = ContentBlockAddress(String('a', 64))
            let addressB = ContentBlockAddress(String('b', 64))

            let contribution =
                RetriedContribution(repositoryId, storagePoolId, manifestAddress, ManifestContributionDirection.Increment, [ addressA; addressB ])

            let assertSavedFailure (expected: string) =
                let failures = contribution.Saved.FailedRanges
                Assert.That(failures, Has.Length.EqualTo(1))
                Assert.That(failures[0].Range, Is.EqualTo({ StoragePoolId = storagePoolId; ContentBlockAddress = addressB }))
                Assert.That(failures[0].Message, Is.EqualTo(expected))

            do!
                contribution.Run (fun () ->
                    task {
                        // Block B has no metadata yet, so its range fails after block A's range completes.
                        do! contribution.Upload(addressA, 0)
                        let missing = $"ContentBlockMetadata does not exist for workflow range {storagePoolId}/{addressB}."
                        let! firstError = contribution.StartError()
                        Assert.That(firstError, Is.EqualTo(missing))
                        assertSavedFailure missing
                        let writesAfterFirst = contribution.Stored.Writes
                        let documentAfterFirst = string contribution.Stored.Document.Value

                        // The same failure again changes nothing in storage.
                        let! repeatedError = contribution.StartError()
                        Assert.That(repeatedError, Is.EqualTo(missing))
                        Assert.That(contribution.Stored.Writes, Is.EqualTo(writesAfterFirst), "An identical failure writes nothing.")
                        Assert.That(string contribution.Stored.Document.Value, Is.EqualTo(documentAfterFirst))

                        // Block B arrives, then another upload changes it between the workflow's read and its count.
                        do! contribution.Upload(addressB, 0)
                        contribution.AfterNextRead(fun () -> contribution.Upload(addressB, 1))
                        let stale = "Stale ContentBlockMetadata active-count delta rejected. Expected MetadataVersion 1, current MetadataVersion 2."
                        let! secondError = contribution.StartError()
                        Assert.That(secondError, Is.EqualTo(stale), "The caller sees why this attempt failed.")
                        assertSavedFailure stale
                        Assert.That(contribution.Stored.Writes, Is.EqualTo(writesAfterFirst + 1), "A new message costs one write.")

                        // A new activation finishes the range.
                        contribution.Restart()
                        let! successError = contribution.StartError()
                        Assert.That(successError, Is.EqualTo("none"))
                        Assert.That(contribution.Saved.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.Completed))
                        Assert.That(contribution.Saved.FailedRanges, Is.Empty)
                        Assert.That(contribution.Stored.Writes, Is.EqualTo(writesAfterFirst + 2))

                        // Repeating the finished Start writes nothing and leaves every count at one.
                        let! replayError = contribution.StartError()
                        Assert.That(replayError, Is.EqualTo("none"))
                        Assert.That(contribution.Stored.Writes, Is.EqualTo(writesAfterFirst + 2))

                        for address in [ addressA; addressB ] do
                            let! current = (contribution.Block address).Get "corr-counts"

                            for range in current.Value.Ranges do
                                Assert.That(range.ActiveManifestCount, Is.EqualTo(1), $"Block {address} is counted once.")
                    }
                    :> Task)
        }

    /// Storage saves a new failure message, but the reply is lost. The next retry still returns and saves its own message,
    /// whether that is the message before the lost one or another new one, and a later success counts once.
    [<TestCase("count")>]
    [<TestCase("stale")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetryAfterALostFailureWriteReplySavesItsOwnMessage(retryFailure: string) =
        task {
            let address = ContentBlockAddress(String('c', 64))
            let contribution = RetriedContribution(repositoryId, storagePoolId, manifestAddress, ManifestContributionDirection.Decrement, [ address ])

            // A removal of a block whose count is already zero fails one way. An upload that changes the block between the
            // workflow's read and its count makes the same range fail another way.
            let countError = "AdjustActiveManifestCount would move an active manifest count outside its valid range."

            let staleError version =
                $"Stale ContentBlockMetadata active-count delta rejected. Expected MetadataVersion {version}, current MetadataVersion {version + 1}."

            let assertSavedFailure (expected: string) =
                Assert.That(contribution.Saved.FailedRanges, Has.Length.EqualTo(1))
                Assert.That(contribution.Saved.FailedRanges[0].Message, Is.EqualTo(expected))

            do!
                contribution.Run (fun () ->
                    task {
                        do! contribution.Upload(address, 0)
                        let! firstError = contribution.StartError()
                        Assert.That(firstError, Is.EqualTo(countError))
                        assertSavedFailure countError

                        // Storage saves the next message, but the grain never hears that it did.
                        contribution.Stored.AfterCommit <- fun _ -> raise (TimeoutException "The reply was lost.")
                        contribution.AfterNextRead(fun () -> contribution.Upload(address, 1))
                        let! writeError = contribution.StartError()
                        Assert.That(writeError, Is.EqualTo("The reply was lost."))
                        contribution.Stored.AfterCommit <- ignore
                        assertSavedFailure (staleError 1)

                        let expected =
                            if retryFailure = "stale" then
                                contribution.AfterNextRead(fun () -> contribution.Upload(address, 2))
                                staleError 2
                            else
                                countError

                        let! retryError = contribution.StartError()
                        Assert.That(retryError, Is.EqualTo(expected))
                        assertSavedFailure expected

                        // Once the block has a count to remove, the retry removes it once.
                        let! metadataBefore = (contribution.Block address).Get "corr-before"

                        let! added =
                            (contribution.Block address)
                                .AdjustActiveManifestCount
                                {
                                    OperationId = "earlier-add"
                                    ExpectedMetadataVersion = metadataBefore.Value.MetadataVersion
                                    StoragePoolId = storagePoolId
                                    ContentBlockAddress = address
                                    Delta = 1
                                }
                                (metadata "corr-earlier-add")

                        Assert.That(Result.isOk added, Is.True)
                        let! successError = contribution.StartError()
                        Assert.That(successError, Is.EqualTo("none"))
                        let! replayError = contribution.StartError()
                        Assert.That(replayError, Is.EqualTo("none"))
                        Assert.That(contribution.Saved.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.Completed))
                        Assert.That(contribution.Saved.FailedRanges, Is.Empty)
                        let! metadataAfter = (contribution.Block address).Get "corr-after"

                        for range in metadataAfter.Value.Ranges do
                            Assert.That(range.ActiveManifestCount, Is.Zero)
                    }
                    :> Task)
        }

    /// One block is counted, the next is refused, and saving the progress between them fails, either before it reaches storage
    /// or with its reply lost. The caller still gets the refusal, and nothing more is written from the uncertain state. The next
    /// call reads what storage holds and saves the refusal, and a later success counts each block once.
    [<TestCase(false)>]
    [<TestCase(true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RefusedRangeIsReportedWhenSavingTheProgressBeforeItFails(progressLands: bool) =
        task {
            let counted = ContentBlockAddress(String('d', 64))
            let refused = ContentBlockAddress(String('e', 64))

            let contribution = RetriedContribution(repositoryId, storagePoolId, manifestAddress, ManifestContributionDirection.Increment, [ counted; refused ])

            let refusal = $"ContentBlockMetadata does not exist for workflow range {storagePoolId}/{refused}."

            let failProgress (saved: ManifestContributionWorkflowDto) =
                if saved.CompletedRanges.Length > 0 then
                    raise (TimeoutException "The progress write failed.")

            do!
                contribution.Run (fun () ->
                    task {
                        do! contribution.Upload(counted, 0)

                        if progressLands then
                            contribution.Stored.AfterCommit <- failProgress
                        else
                            contribution.Stored.BeforeCommit <- failProgress

                        let! firstError = contribution.StartError()
                        contribution.Stored.AfterCommit <- ignore
                        contribution.Stored.BeforeCommit <- ignore
                        Assert.That(firstError, Is.EqualTo(refusal), "The caller sees why the block was refused.")
                        Assert.That(contribution.Saved.CompletedRanges, Has.Length.EqualTo(if progressLands then 1 else 0))
                        Assert.That(contribution.Saved.FailedRanges, Is.Empty, "Nothing is saved from state a failed write left uncertain.")
                        Assert.That(contribution.Stored.RejectedWrites, Is.Zero)

                        let! retryError = contribution.StartError()
                        Assert.That(retryError, Is.EqualTo(refusal))
                        Assert.That(contribution.Saved.CompletedRanges, Has.Length.EqualTo(1))
                        Assert.That(contribution.Saved.FailedRanges, Has.Length.EqualTo(1))
                        Assert.That(contribution.Saved.FailedRanges[0].Message, Is.EqualTo(refusal))

                        do! contribution.Upload(refused, 0)
                        let! successError = contribution.StartError()
                        Assert.That(successError, Is.EqualTo("none"))
                        Assert.That(contribution.Saved.LifecycleState, Is.EqualTo(ManifestContributionWorkflowLifecycleState.Completed))
                        Assert.That(contribution.Saved.FailedRanges, Is.Empty)

                        for address in [ counted; refused ] do
                            let! current = (contribution.Block address).Get "corr-counts"

                            for range in current.Value.Ranges do
                                Assert.That(range.ActiveManifestCount, Is.EqualTo(1), $"Block {address} is counted once.")
                    }
                    :> Task)
        }
