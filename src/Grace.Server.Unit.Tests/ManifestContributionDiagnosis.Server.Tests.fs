namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Actors
open Grace.Actors.Interfaces
open Grace.Server.ManifestContributionDiagnosis
open Grace.Server.Tests
open Grace.Shared
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.ManifestContributionAccounting
open Grace.Types.ManifestContributionWorkflow
open Grace.Types.Reference
open Grace.Types.RepositoryContentCounter
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Text.Json

/// Proves the bounded diagnosis request and report contracts without starting Grace runtime resources.
[<Parallelizable(ParallelScope.All)>]
type ManifestContributionDiagnosisServerTests() =

    let ownerId = Guid.Parse("11111111-7340-4000-8000-111111111111")
    let organizationId = Guid.Parse("22222222-7340-4000-8000-222222222222")
    let repositoryId = Guid.Parse("33333333-7340-4000-8000-333333333333")
    let directoryVersionId = Guid.Parse("44444444-7340-4000-8000-444444444444")
    let otherDirectoryVersionId = Guid.Parse("55555555-7340-4000-8000-555555555555")
    let referenceId = Guid.Parse("77777777-7340-4000-8000-777777777777")
    let storagePoolId = StoragePoolId "diagnosis:pool"
    let fileContentHash = FileContentHash(String.replicate 64 "b")

    let finalizedManifest =
        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                ChunkingSuiteId "fixed-v1",
                fileContentHash,
                4L,
                storagePoolId,
                [
                    ContentBlock.Create(ContentBlockAddress(String.replicate 64 "c"), 0L, 2L)
                    ContentBlock.Create(ContentBlockAddress(String.replicate 64 "d"), 2L, 2L)
                ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    let manifestAddress = finalizedManifest.ManifestAddress

    let workflowRanges =
        finalizedManifest.Blocks
        |> Seq.distinctBy (fun block -> block.Address)
        |> Seq.map (fun block -> { StoragePoolId = storagePoolId; ContentBlockAddress = block.Address })
        |> Seq.toArray

    /// Builds current DirectoryVersion state that directly names the test manifest.
    let directoryVersionDto id =
        let file = FileVersion.CreateWithHashes (RelativePath "diagnose.bin") (Sha256Hash "sha-diagnose") (Blake3Hash fileContentHash) "" true 4L
        file.ContentReference <- FileContentReference.FileManifest finalizedManifest
        let files = List<FileVersion>()
        files.Add file

        {
            DirectoryVersion =
                DirectoryVersion.CreateWithHashes
                    id
                    ownerId
                    organizationId
                    repositoryId
                    (RelativePath ".")
                    (Sha256Hash $"sha-{id:N}")
                    (Blake3Hash $"b3-{id:N}")
                    (List<DirectoryVersionId>())
                    files
                    4L
            RecursiveSize = 4L
            DeletedAt = None
            DeleteReason = String.Empty
            HashesValidated = true
        }

    /// Creates the shared counter tuple used by focused diagnosis tests.
    let counterTuple () = { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress }

    /// Creates a completed workflow snapshot that can support complete diagnosis evidence.
    let completedWorkflow (target: CounterTuple) =
        let operationId = ManifestContributionWorkflowOperationId "diagnosis-completed"

        { ManifestContributionWorkflowDto.Default with
            RepositoryId = target.RepositoryId
            StoragePoolId = target.StoragePoolId
            ManifestAddress = target.ManifestAddress
            LifecycleState = ManifestContributionWorkflowLifecycleState.Completed
            StartOperationId = Some operationId
            LastOperationId = Some operationId
            Ranges = workflowRanges
            CompletedRanges =
                workflowRanges
                |> Array.map (fun range ->
                    {
                        OperationId = operationId
                        RepositoryId = target.RepositoryId
                        StoragePoolId = target.StoragePoolId
                        ManifestAddress = target.ManifestAddress
                        Range = range
                    })
            CounterRevision = 7L
            Revision = 8L
        }

    /// Creates the exact manifest relationship named by the focused DirectoryVersion source.
    let manifestRelationship id =
        ExactRelationship.DirectoryVersionManifest
            { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; DirectoryVersionId = id }

    /// Creates a valid exact read bound for focused tests.
    let readBound value =
        match ExactRelationshipReadBound.create value with
        | Ok bound -> bound
        | Error error -> invalidOp error

    /// Supplies read-only fakes with per-test relationship behavior.
    let dependencies directoryVersions enumerate verify recentResult storedCount =
        {
            GetReference = fun _ _ _ -> Task.FromResult ReferenceDto.Default
            GetDirectoryVersion =
                fun _ id _ ->
                    Task.FromResult(
                        directoryVersions
                        |> Map.tryFind id
                        |> Option.defaultValue DirectoryVersionDto.Default
                    )
            EnumerateRelationships =
                fun _ _ continuationToken _ ->
                    if continuationToken.IsSome then
                        Task.FromResult { Relationships = Array.empty; ContinuationToken = None }
                    else
                        Task.FromResult(enumerate ())
            VerifyRelationship = fun relationship _ -> Task.FromResult(verify relationship)
            GetCounter =
                fun target _ ->
                    Task.FromResult
                        { RepositoryContentCounterDto.Default with
                            RepositoryId = target.RepositoryId
                            StoragePoolId = target.StoragePoolId
                            ManifestAddress = target.ManifestAddress
                            Count = storedCount
                            Revision = 7L
                        }
            GetWorkflow = fun target _ -> Task.FromResult(completedWorkflow target)
            GetRecentResult = fun _ _ _ -> Task.FromResult recentResult
        }

    /// Reads two persisted directory holders separated by an empty relationship page, and one counter.
    let libraryHolderDependencies storedCount libraryHolderCount =
        let sources =
            Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId
                         otherDirectoryVersionId, directoryVersionDto otherDirectoryVersionId ]

        let firstPage () =
            {
                Relationships =
                    [|
                        manifestRelationship directoryVersionId
                    |]
                ContinuationToken = Some "empty"
            }

        let reads = dependencies sources firstPage (fun _ -> ExactRelationshipPresence.Present) None storedCount

        { reads with
            EnumerateRelationships =
                fun partition bound token cancellationToken ->
                    match token with
                    | None -> reads.EnumerateRelationships partition bound token cancellationToken
                    | Some "empty" -> Task.FromResult { Relationships = Array.empty; ContinuationToken = Some "last" }
                    | Some "last" ->
                        Task.FromResult
                            {
                                Relationships =
                                    [|
                                        manifestRelationship otherDirectoryVersionId
                                    |]
                                ContinuationToken = None
                            }
                    | Some unexpected -> invalidOp $"Unexpected continuation token {unexpected}."
            GetCounter =
                fun target cancellationToken ->
                    task {
                        let! counter = reads.GetCounter target cancellationToken
                        return { counter with LibraryHolderCount = libraryHolderCount }
                    }
        }

    /// Diagnoses the DirectoryVersion behind the first of those holders.
    let diagnoseWithLibraryHolders storedCount libraryHolderCount =
        diagnoseWith
            (libraryHolderDependencies storedCount libraryHolderCount)
            "2026-07-27T00:00:00Z"
            "diagnosis-test"
            CancellationToken.None
            (readBound 10)
            (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

    /// A recent-result store that remembers nothing. Writes are counted, not thrown: a caller may swallow a failed one.
    let recentResultsCounting (writes: int ref) =
        { new IRepositoryCounterRecentResult with
            member _.TryGetAsync(_, _, _, _, _) = Task.FromResult None

            member _.TrySetAsync(_, _, _, _, _) =
                writes.Value <- writes.Value + 1
                Task.FromResult false
        }

    /// Answers only a grain's `Get`.
    let onlyGet (answer: unit -> obj) (methodInfo: Reflection.MethodInfo) (_: obj array) =
        match methodInfo.Name with
        | "Get" -> answer ()
        | name -> failwith $"Diagnosis called {methodInfo.DeclaringType.Name}.{name}."

    /// Posts one request to the production `Diagnose` handler over the given grains and container, and returns any error
    /// the handler let through, the status and the body. `requestAborted` is the request's own cancellation. Call it only
    /// from a grain test: it replaces the server's process-wide grain factory and container.
    let attemptDiagnoseHandler
        (factory: Orleans.IGrainFactory)
        (container: Microsoft.Azure.Cosmos.Container)
        (recentResults: IRepositoryCounterRecentResult)
        (parameters: DiagnoseManifestContributionParameters)
        (requestAborted: CancellationToken)
        =
        task {
            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                    .AddSingleton<IRepositoryCounterRecentResult>(recentResults)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(parameters, Constants.JsonSerializerOptions))
            context.Response.Body <- new MemoryStream()
            context.Items[ Constants.CorrelationId ] <- "diagnosis-handler"
            context.RequestAborted <- requestAborted
            let mutable error = None

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let previousFactory = Grace.Server.ApplicationContext.grainFactory
                            let previousContainer = Grace.Server.ApplicationContext.cosmosContainer
                            Grace.Server.ApplicationContext.grainFactory <- factory
                            Grace.Server.ApplicationContext.cosmosContainer <- container

                            try
                                let! _ = Diagnose (fun context -> Task.FromResult(Some context)) context
                                ()
                            finally
                                Grace.Server.ApplicationContext.grainFactory <- previousFactory
                                Grace.Server.ApplicationContext.cosmosContainer <- previousContainer
                        }
                        :> Task)
            with
            | ex -> error <- Some ex

            return error, context.Response.StatusCode, Encoding.UTF8.GetString((context.Response.Body :?> MemoryStream).ToArray())
        }

    /// Posts one request that the caller never cancels, and returns the status and body. An error from the handler fails
    /// the test.
    let runDiagnoseHandler factory container recentResults parameters =
        task {
            let! error, status, body = attemptDiagnoseHandler factory container recentResults parameters CancellationToken.None

            match error with
            | Some error -> return raise error
            | None -> return status, body
        }

    /// Builds the smallest valid Reference selector.
    let referenceParameters () =
        let parameters = DiagnoseManifestContributionParameters()
        parameters.ReferenceId <- "11111111-1111-1111-1111-111111111111"
        parameters.MaxRelationships <- 1
        parameters

    /// Verifies the selector gate rejects an accidental broad diagnosis.
    [<Test>]
    member _.RequiresExactlyOneSelector() =
        let empty = DiagnoseManifestContributionParameters()
        empty.MaxRelationships <- 1

        match validateParameters empty with
        | Error message -> Assert.That(message, Does.Contain("exactly one selector"))
        | Ok _ -> Assert.Fail("An empty selector must not produce a diagnosis target.")

        let multiple = referenceParameters ()
        multiple.DirectoryVersionId <- "22222222-2222-2222-2222-222222222222"

        match validateParameters multiple with
        | Error message -> Assert.That(message, Does.Contain("exactly one selector"))
        | Ok _ -> Assert.Fail("Multiple selector forms must not produce a diagnosis target.")

    /// Verifies the exact relationship maximum is enforced before any read dependency can run.
    [<Test>]
    member _.RejectsRelationshipBoundsOutsideTheSharedLimit() =
        let parameters = referenceParameters ()
        parameters.MaxRelationships <- ExactRelationshipReadBound.Maximum + 1

        match validateParameters parameters with
        | Error message -> Assert.That(message, Does.Contain(string ExactRelationshipReadBound.Maximum))
        | Ok _ -> Assert.Fail("A relationship bound above the shared maximum must be rejected.")

    /// Verifies a counter tuple is one selector and not three independent selector choices.
    [<Test>]
    member _.AcceptsOnlyCompleteCounterTuple() =
        let parameters = DiagnoseManifestContributionParameters()
        parameters.RepositoryId <- "33333333-3333-3333-3333-333333333333"
        parameters.StoragePoolId <- "pool-main"
        parameters.ManifestAddress <- String.replicate 64 "a"
        parameters.MaxRelationships <- 10

        match validateParameters parameters with
        | Ok (DiagnosisSelector.CounterTuple target) ->
            Assert.That(target.RepositoryId, Is.EqualTo(Guid.Parse parameters.RepositoryId))
            Assert.That(target.StoragePoolId, Is.EqualTo(parameters.StoragePoolId))
            Assert.That(target.ManifestAddress, Is.EqualTo(parameters.ManifestAddress))
        | Ok other -> Assert.Fail($"Expected the counter tuple selector, got {other}.")
        | Error message -> Assert.Fail(message)

        parameters.ManifestAddress <- String.Empty

        match validateParameters parameters with
        | Error message -> Assert.That(message, Does.Contain("complete counter tuple"))
        | Ok _ -> Assert.Fail("A partial counter tuple must be rejected.")

    /// Verifies the report digest covers the compact report with only its digest value blanked.
    [<Test>]
    member _.ReportSha256CanBeVerifiedFromTheSerializedReport() =
        let unsigned =
            emptyReport
                "2026-07-27T00:00:00Z"
                (DiagnosisTarget.Reference "11111111-1111-1111-1111-111111111111")
                10
                DiagnosisOutcome.IncompleteRetain
                [| "RebuiltCount" |]

        let signed = signReport unsigned
        let serialized = JsonSerializer.Serialize(signed, Grace.Shared.Constants.JsonSerializerOptions)
        use document = JsonDocument.Parse serialized

        Assert.That(signed.ReportSha256, Has.Length.EqualTo(64))
        Assert.That(verifySerializedReportSha256 serialized, Is.True)

        Assert.That(
            document.RootElement.TryGetProperty("ReclamationPermitted")
            |> fst,
            Is.False
        )

    /// Verifies Decision A preserves bounded evidence but never invents completeness for a source-less tuple.
    [<Test>]
    member _.CounterTupleWithoutReadableSourceReturnsIncompleteRetain() =
        task {
            let deps =
                dependencies Map.empty (fun () -> { Relationships = Array.empty; ContinuationToken = None }) (fun _ -> ExactRelationshipPresence.Absent) None 0L

            let! report =
                diagnoseWith
                    deps
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.CounterTuple(counterTuple ()))

            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.UnknownFields, Does.Contain("MissingRelationships"))
            Assert.That(report.UnknownFields, Does.Contain("RebuiltCount"))

            Assert.That(
                report.ActorFacts
                |> Array.map (fun fact -> fact.ActorType),
                Does.Contain("RepositoryContentCounter")
            )

            Assert.That(
                report.ActorFacts
                |> Array.map (fun fact -> fact.ActorType),
                Does.Contain("ManifestContributionWorkflow")
            )

            Assert.That(report.RedisEvidence, Does.Contain("NotRequested"))
            Assert.That(verifySerializedReportSha256 (JsonSerializer.Serialize(report, Grace.Shared.Constants.JsonSerializerOptions)), Is.True)
        }

    /// Verifies an absent workflow actor remains diagnosable when Orleans returns null enum-like union fields.
    [<Test>]
    member _.AbsentWorkflowSnapshotUsesExplicitNullEvidence() =
        task {
            let target = counterTuple ()

            let absentWorkflow =
                { ManifestContributionWorkflowDto.Default with
                    RepositoryId = target.RepositoryId
                    StoragePoolId = target.StoragePoolId
                    ManifestAddress = target.ManifestAddress
                    Direction = Unchecked.defaultof<ManifestContributionDirection>
                    Ranges = null
                    CompletedRanges = null
                    FailedRanges = null
                    LifecycleState = Unchecked.defaultof<ManifestContributionWorkflowLifecycleState>
                }

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () ->
                        {
                            Relationships =
                                [|
                                    manifestRelationship directoryVersionId
                                |]
                            ContinuationToken = None
                        })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let deps = { baseDependencies with GetWorkflow = fun _ _ -> Task.FromResult absentWorkflow }

            let! report =
                diagnoseWith
                    deps
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            let workflowFact =
                report.ActorFacts
                |> Array.find (fun fact -> fact.ActorType = "ManifestContributionWorkflow")

            use snapshot = JsonDocument.Parse(workflowFact.SnapshotJson)

            Assert.That(
                snapshot
                    .RootElement
                    .GetProperty(
                        "Direction"
                    )
                    .ValueKind,
                Is.EqualTo(JsonValueKind.Null)
            )

            Assert.That(
                snapshot
                    .RootElement
                    .GetProperty(
                        "LifecycleState"
                    )
                    .ValueKind,
                Is.EqualTo(JsonValueKind.Null)
            )

            Assert.That(
                snapshot
                    .RootElement
                    .GetProperty(
                        "FailedRanges"
                    )
                    .ValueKind,
                Is.EqualTo(JsonValueKind.Null)
            )

            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(None))
            Assert.That(report.RepairTargets, Has.None.StartsWith("ReconcileRepositoryContentCount:"))
            Assert.That(report.EvidenceGaps, Has.Some.Contains("absent or unreadable"))
        }

    /// Verifies a readable source produces a concrete missing relationship and counter reconciliation target.
    [<Test>]
    member _.DirectoryVersionSourceProducesConcreteMissingRelationshipEvidence() =
        task {
            let deps =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = Array.empty; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Absent)
                    None
                    0L

            let! report =
                diagnoseWith
                    deps
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.MissingRelationships, Has.Length.EqualTo(1))
            Assert.That(report.RepairTargets, Has.Some.StartsWith("GetOrAddExactRelationship:"))
            Assert.That(report.RepairTargets, Has.Some.StartsWith("ReconcileRepositoryContentCount:"))
            Assert.That(report.CountEvidence, Has.Length.EqualTo(1))
            Assert.That(report.CountEvidence[0].StoredCount, Is.EqualTo(Some 0L))
            Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(Some 1L))
        }

    /// Verifies the Library subtotal contributes once across all pages before comparing the stored count.
    [<TestCase(3L); TestCase(2L); TestCase(4L)>]
    member _.KnownLibrarySubtotalContributesOnceAcrossPages(storedCount: int64) =
        task {
            let! report = diagnoseWithLibraryHolders storedCount (Some 1L)
            let evidence = Array.exactlyOne report.CountEvidence
            Assert.That(report.ObservedRelationships, Has.Length.EqualTo(2))
            Assert.That(evidence.StoredCount, Is.EqualTo(Some storedCount))
            Assert.That(evidence.RebuiltCount, Is.EqualTo(Some 3L))
            Assert.That(evidence.Completeness, Is.EqualTo("Complete"))

            if storedCount = 3L then
                Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.VerifiedComplete))
                Assert.That(report.RepairTargets, Is.Empty)
            else
                Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))

                Assert.That(
                    Array.exactlyOne report.RepairTargets,
                    Is.EqualTo($"ReconcileRepositoryContentCount:{repositoryId:D}|{storagePoolId}|{manifestAddress}")
                )
        }

    /// Verifies an unknown Library subtotal prevents a directory-only comparison or repair suggestion.
    [<Test>]
    member _.UnknownLibrarySubtotalWithholdsRebuiltCountAndRepair() =
        task {
            let! report = diagnoseWithLibraryHolders 3L None
            let evidence = Array.exactlyOne report.CountEvidence
            Assert.That(report.ObservedRelationships, Has.Length.EqualTo(2))
            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(evidence.StoredCount, Is.EqualTo(Some 3L))
            Assert.That(evidence.RebuiltCount, Is.EqualTo(None))
            Assert.That(report.UnknownFields, Does.Contain("RebuiltCount"))
            Assert.That(report.RepairTargets, Is.Empty)
        }

    /// An operator runs `scripts/diagnose-manifest-contribution.ps1` as its own process against a loopback server that
    /// binds, diagnoses, signs and writes as the `Diagnose` handler does, over in-memory reads. The operator must get the
    /// server's report unchanged, including both counts, and an exit code that tells matching counts (0) from a report that
    /// needs attention (2). A refused request (4) must leave the earlier report alone.
    [<TestCase("matching", 0); TestCase("mismatched", 2); TestCase("incomplete", 2); TestCase("refused", 4)>]
    member _.OperatorScriptSavesTheServersReportAndExitsByItsOutcome(scenario: string, expectedExit: int) =
        task {
            let token = "diagnosis-operator-token"
            let earlierReport = "earlier report"
            let requests = List<string>()
            let mutable sent = Array.empty<byte>

            let reads =
                let matching = libraryHolderDependencies (if scenario = "mismatched" then 4L else 3L) (Some 1L)

                if scenario = "incomplete" then
                    { matching with GetWorkflow = fun _ _ -> Task.FromResult ManifestContributionWorkflowDto.Default }
                else
                    matching

            let respond (context: HttpContext) : Task =
                task {
                    requests.Add $"{context.Request.Method} {context.Request.Path} {context.Request.Headers.Authorization}"

                    if scenario = "refused" then
                        context.Response.StatusCode <- 403
                    else
                        let! parameters = context.BindJsonAsync<DiagnoseManifestContributionParameters>()

                        let selector =
                            match validateParameters parameters with
                            | Ok selector -> selector
                            | Error error -> invalidOp error

                        let! report =
                            diagnoseWith reads "2026-07-27T00:00:00Z" "diagnosis-script" context.RequestAborted (readBound parameters.MaxRelationships) selector

                        // Keep the exact bytes that WriteJsonAsync sends.
                        let network = context.Response.Body
                        use buffer = new MemoryStream()
                        context.Response.Body <- buffer
                        let! _ = context.WriteJsonAsync report
                        context.Response.Body <- network
                        sent <- buffer.ToArray()
                        do! network.WriteAsync(ReadOnlyMemory sent)
                }

            let builder = WebApplication.CreateSlimBuilder()
            builder.Logging.ClearProviders() |> ignore

            builder
                .Services
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
            |> ignore

            use app = builder.Build()
            app.Urls.Add "http://127.0.0.1:0"
            app.Run(RequestDelegate respond)
            do! app.StartAsync()

            let root = Path.Combine(Path.GetTempPath(), $"grace-diagnosis-script-{Guid.NewGuid():N}")
            Directory.CreateDirectory root |> ignore

            try
                let outputPath = Path.Combine(root, "report.json")
                File.WriteAllText(outputPath, earlierReport)
                let script = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "scripts", "diagnose-manifest-contribution.ps1"))

                let start =
                    Diagnostics.ProcessStartInfo(
                        "pwsh",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                start.Environment[ "GRACE_SERVER_URI" ] <- Seq.head app.Urls
                start.Environment[ "GRACE_TOKEN" ] <- token

                [
                    "-NoProfile"
                    "-NonInteractive"
                    "-File"
                    script
                    "-DirectoryVersionId"
                    $"{directoryVersionId:D}"
                    "-RepositoryId"
                    $"{repositoryId:D}"
                    "-MaxRelationships"
                    "10"
                    "-OutputPath"
                    outputPath
                ]
                |> List.iter start.ArgumentList.Add

                use operator = Diagnostics.Process.Start start
                let output = operator.StandardOutput.ReadToEndAsync()
                let error = operator.StandardError.ReadToEndAsync()

                try
                    do!
                        operator
                            .WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds 60.0)
                finally
                    if not operator.HasExited then operator.Kill true

                let! output = output
                let! error = error
                Assert.That(operator.ExitCode, Is.EqualTo expectedExit, $"{output}{error}")

                Assert.That(requests, Is.EqualTo [ $"POST /admin/manifest-contribution/diagnose Bearer {token}" ])

                Assert.That(Directory.GetFiles root, Is.EqualTo [| outputPath |], "Only the report may remain.")

                if scenario = "refused" then
                    Assert.That(File.ReadAllText outputPath, Is.EqualTo earlierReport)
                    Assert.That(error, Does.Contain "403")
                else
                    Assert.That(File.ReadAllBytes outputPath, Is.EqualTo sent)
                    let saved = JsonSerializer.Deserialize<ManifestContributionDiagnosisReport>(File.ReadAllText outputPath, Constants.JsonSerializerOptions)
                    let counts = Array.exactlyOne saved.CountEvidence
                    Assert.That(saved.Target, Is.EqualTo(DiagnosisTarget.DirectoryVersion $"{directoryVersionId:D}"))
                    Assert.That(saved.MaxRelationships, Is.EqualTo 10)
                    Assert.That(counts.StoredCount, Is.EqualTo(Some(if scenario = "mismatched" then 4L else 3L)))
                    Assert.That(counts.RebuiltCount, Is.EqualTo(if scenario = "incomplete" then None else Some 3L))
            finally
                Directory.Delete(root, true)

            do! app.StopAsync()
        }

    /// Verifies only a readable, target-matching completed workflow can support complete diagnosis evidence.
    [<Test>]
    member _.WorkflowEvidenceMustBeReadableTargetMatchingAndCompleted() =
        task {
            let target = counterTuple ()
            let relationship = manifestRelationship directoryVersionId
            let range = { StoragePoolId = storagePoolId; ContentBlockAddress = finalizedManifest.Blocks[0].Address }
            let operationId = ManifestContributionWorkflowOperationId "diagnosis-incomplete"

            let unfinishedWorkflow =
                { completedWorkflow target with
                    Ranges = [| range |]
                    CompletedRanges = Array.empty
                    LifecycleState = ManifestContributionWorkflowLifecycleState.InProgress
                }

            let failedWorkflow =
                { completedWorkflow target with
                    Ranges = [| range |]
                    CompletedRanges = Array.empty
                    FailedRanges =
                        [|
                            {
                                OperationId = operationId
                                RepositoryId = repositoryId
                                StoragePoolId = storagePoolId
                                ManifestAddress = manifestAddress
                                Range = range
                                Message = "focused failure"
                            }
                        |]
                    LifecycleState = ManifestContributionWorkflowLifecycleState.InProgress
                }

            let mismatchedWorkflow = { completedWorkflow target with RepositoryId = Guid.Parse("66666666-7340-4000-8000-666666666666") }
            let classIncompatibleWorkflow = { completedWorkflow target with Class = "UnexpectedWorkflow" }

            let directionIncompatibleWorkflow = { completedWorkflow target with Direction = ManifestContributionDirection.Decrement }
            let revisionIncompatibleWorkflow = { completedWorkflow target with CounterRevision = 0L }

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = [| relationship |]; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let! completeReport =
                diagnoseWith
                    baseDependencies
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(completeReport.Outcome, Is.EqualTo(DiagnosisOutcome.VerifiedComplete))
            Assert.That(completeReport.CountEvidence[0].RebuiltCount, Is.EqualTo(Some 1L))

            let verifyIncompleteWorkflow workflow =
                task {
                    let deps = { baseDependencies with GetWorkflow = fun _ _ -> Task.FromResult workflow }

                    let! report =
                        diagnoseWith
                            deps
                            "2026-07-27T00:00:00Z"
                            "diagnosis-test"
                            CancellationToken.None
                            (readBound 10)
                            (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

                    Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
                    Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(None))
                    Assert.That(report.CountEvidence[0].Completeness, Is.EqualTo("IncompleteRetain"))
                    Assert.That(report.RepairTargets, Has.None.StartsWith("ReconcileRepositoryContentCount:"))
                    Assert.That(report.RepairTargets, Has.None.StartsWith("ResumeManifestContributionWorkflow:"))
                }

            do! verifyIncompleteWorkflow unfinishedWorkflow
            do! verifyIncompleteWorkflow failedWorkflow
            do! verifyIncompleteWorkflow mismatchedWorkflow
            do! verifyIncompleteWorkflow classIncompatibleWorkflow
            do! verifyIncompleteWorkflow directionIncompatibleWorkflow
            do! verifyIncompleteWorkflow revisionIncompatibleWorkflow
        }

    /// Verifies workflow evidence cannot come from a counter revision newer than the counter snapshot read by diagnosis.
    [<Test>]
    member _.WorkflowCounterRevisionMustNotExceedCounterSnapshotRevision() =
        task {
            let target = counterTuple ()
            let relationship = manifestRelationship directoryVersionId

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = [| relationship |]; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            /// Runs the otherwise-complete diagnosis against one selected workflow snapshot.
            let diagnose workflow =
                diagnoseWith
                    { baseDependencies with GetWorkflow = fun _ _ -> Task.FromResult workflow }
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            let! equalRevisionReport = diagnose (completedWorkflow target)
            Assert.That(equalRevisionReport.Outcome, Is.EqualTo(DiagnosisOutcome.VerifiedComplete))

            let! olderRevisionReport = diagnose { completedWorkflow target with CounterRevision = 6L }

            Assert.That(olderRevisionReport.Outcome, Is.EqualTo(DiagnosisOutcome.VerifiedComplete))

            let! newerRevisionReport = diagnose { completedWorkflow target with CounterRevision = 8L }

            Assert.That(newerRevisionReport.MissingRelationships, Is.Empty)
            Assert.That(newerRevisionReport.StaleRelationships, Is.Empty)
            Assert.That(newerRevisionReport.CountEvidence[0].StoredCount, Is.EqualTo(Some 1L))
            Assert.That(newerRevisionReport.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(newerRevisionReport.CountEvidence[0].RebuiltCount, Is.EqualTo(None))
            Assert.That(newerRevisionReport.CountEvidence[0].Completeness, Is.EqualTo("IncompleteRetain"))
            Assert.That(newerRevisionReport.RepairTargets, Has.None.StartsWith("ReconcileRepositoryContentCount:"))
            Assert.That(newerRevisionReport.EvidenceGaps, Has.Length.EqualTo(1))
            Assert.That(newerRevisionReport.EvidenceGaps, Has.Some.Contains("newer than the counter snapshot revision"))
        }

    /// Verifies stale relationship removal is advice only when the selected target's workflow and counter evidence are complete.
    [<Test>]
    member _.StaleRelationshipRemovalRequiresCompleteTargetEvidence() =
        task {
            let target = counterTuple ()
            let expectedRelationship = manifestRelationship directoryVersionId
            let staleRelationship = manifestRelationship otherDirectoryVersionId
            let staleSource = directoryVersionDto otherDirectoryVersionId
            staleSource.DirectoryVersion.Files.Clear()

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId
                                  otherDirectoryVersionId, staleSource ])
                    (fun () ->
                        {
                            Relationships =
                                [|
                                    expectedRelationship
                                    staleRelationship
                                |]
                            ContinuationToken = None
                        })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let diagnose dependencies =
                diagnoseWith
                    dependencies
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            let! completeEvidenceReport = diagnose baseDependencies
            Assert.That(completeEvidenceReport.StaleRelationships, Has.Length.EqualTo(1))
            Assert.That(completeEvidenceReport.RepairTargets, Has.Some.StartsWith("RemoveStaleExactRelationship:"))

            let incompleteWorkflow = { completedWorkflow target with Ranges = Array.empty; CompletedRanges = Array.empty }

            let invalidCounter =
                { RepositoryContentCounterDto.Default with
                    RepositoryId = target.RepositoryId
                    StoragePoolId = target.StoragePoolId
                    ManifestAddress = target.ManifestAddress
                    Count = 1L
                    Revision = 0L
                }

            let! incompleteWorkflowReport = diagnose { baseDependencies with GetWorkflow = fun _ _ -> Task.FromResult incompleteWorkflow }

            let! invalidCounterReport = diagnose { baseDependencies with GetCounter = fun _ _ -> Task.FromResult invalidCounter }

            Assert.That(incompleteWorkflowReport.RepairTargets, Has.None.StartsWith("RemoveStaleExactRelationship:"))
            Assert.That(invalidCounterReport.RepairTargets, Has.None.StartsWith("RemoveStaleExactRelationship:"))
        }

    /// Verifies completed workflow evidence exactly covers the distinct ContentBlocks in the current source manifest.
    [<Test>]
    member _.CompletedWorkflowMustExactlyCoverCurrentSourceManifestRanges() =
        task {
            let target = counterTuple ()
            let relationship = manifestRelationship directoryVersionId
            let operationId = ManifestContributionWorkflowOperationId "diagnosis-invalid-coverage"

            let progress range =
                {
                    OperationId = operationId
                    RepositoryId = target.RepositoryId
                    StoragePoolId = target.StoragePoolId
                    ManifestAddress = target.ManifestAddress
                    Range = range
                }

            let unexpectedRange = { StoragePoolId = storagePoolId; ContentBlockAddress = ContentBlockAddress(String.replicate 64 "e") }

            let mismatchedRange = { StoragePoolId = storagePoolId; ContentBlockAddress = ContentBlockAddress(String.replicate 64 "f") }

            let completedWith ranges = { completedWorkflow target with Ranges = ranges; CompletedRanges = ranges |> Array.map progress }

            let nullProgressWorkflow =
                { completedWorkflow target with
                    CompletedRanges = Array.create workflowRanges.Length (Unchecked.defaultof<ManifestContributionWorkflowRangeProgress>)
                }

            let invalidWorkflows =
                [|
                    completedWith Array.empty
                    completedWith [| workflowRanges[0] |]
                    completedWith [| workflowRanges[0]
                                     workflowRanges[1]
                                     unexpectedRange |]
                    completedWith [| workflowRanges[0]
                                     mismatchedRange |]
                    completedWith [| workflowRanges[0]
                                     workflowRanges[0] |]
                    nullProgressWorkflow
                |]

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = [| relationship |]; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let! completeReport =
                diagnoseWith
                    baseDependencies
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(completeReport.Outcome, Is.EqualTo(DiagnosisOutcome.VerifiedComplete))

            for invalidWorkflow in invalidWorkflows do
                let deps = { baseDependencies with GetWorkflow = fun _ _ -> Task.FromResult invalidWorkflow }

                let! report =
                    diagnoseWith
                        deps
                        "2026-07-27T00:00:00Z"
                        "diagnosis-test"
                        CancellationToken.None
                        (readBound 10)
                        (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

                Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
                Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(None))
                Assert.That(report.RepairTargets, Has.None.StartsWith("ReconcileRepositoryContentCount:"))
                Assert.That(report.RepairTargets, Has.None.StartsWith("ResumeManifestContributionWorkflow:"))
        }

    /// A removal decrements the counter before its exact relationship disappears.
    [<Test>]
    member _.PendingRemovalWithholdsComparisonUntilConfirmation() =
        task {
            let surviving = manifestRelationship directoryVersionId
            let removing = manifestRelationship otherDirectoryVersionId
            let operationId = RepositoryContentCounterOperationId "diagnosis-removal"
            let metadata = EventMetadata.New "diagnosis-test" "test"

            /// Apply the same removal and confirmation events as the counter.
            let apply event = RepositoryContentCounterDto.UpdateDto metadata.Timestamp { Event = event; Metadata = metadata }

            let initial =
                { RepositoryContentCounterDto.Default with
                    RepositoryId = repositoryId
                    StoragePoolId = storagePoolId
                    ManifestAddress = manifestAddress
                    Count = 2L
                    Revision = 7L
                }

            /// Read the visible relationships and counter at one point in the removal.
            let diagnose (counter: RepositoryContentCounterDto) relationships =
                let deps =
                    dependencies
                        (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId
                                      otherDirectoryVersionId, directoryVersionDto otherDirectoryVersionId ])
                        (fun () -> { Relationships = relationships; ContinuationToken = None })
                        (fun _ -> ExactRelationshipPresence.Present)
                        None
                        counter.Count

                diagnoseWith
                    { deps with GetCounter = fun _ _ -> Task.FromResult counter }
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            let pending =
                initial
                |> apply (RepositoryContentCounterEventType.ReferenceRemoved operationId)

            let! report = diagnose pending [| surviving; removing |]
            Assert.That(report.CountEvidence[0].StoredCount, Is.EqualTo(Some 1L))
            Assert.That(report.CountEvidence[0].RebuiltCount, Is.Null)
            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.CountEvidence[0].Completeness, Is.EqualTo("IncompleteRetain"))
            Assert.That(report.UnknownFields, Does.Contain("RebuiltCount"))
            Assert.That(report.EvidenceGaps, Has.Some.Contains("PendingRemovals"))
            Assert.That(report.RepairTargets, Is.Empty)

            let confirmed =
                pending
                |> apply (RepositoryContentCounterEventType.ReferenceRemovalCompleted operationId)

            let! complete = diagnose confirmed [| surviving |]
            Assert.That(complete.Outcome, Is.EqualTo(DiagnosisOutcome.VerifiedComplete))
            Assert.That(complete.CountEvidence[0].RebuiltCount, Is.EqualTo(Some 1L))
            Assert.That(complete.RepairTargets, Is.Empty)
        }

    /// Verifies only an initialized, class-correct counter snapshot for the selected tuple contributes stored count evidence.
    [<Test>]
    member _.CounterSnapshotMustBeInitializedClassCorrectAndTargetMatching() =
        task {
            let target = counterTuple ()
            let relationship = manifestRelationship directoryVersionId

            let validCounter =
                { RepositoryContentCounterDto.Default with
                    RepositoryId = target.RepositoryId
                    StoragePoolId = target.StoragePoolId
                    ManifestAddress = target.ManifestAddress
                    Count = 1L
                    Revision = 7L
                }

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = [| relationship |]; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let completeDependencies = { baseDependencies with GetCounter = fun _ _ -> Task.FromResult validCounter }

            let! completeReport =
                diagnoseWith
                    completeDependencies
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(completeReport.Outcome, Is.EqualTo(DiagnosisOutcome.VerifiedComplete))

            let invalidCounters =
                [|
                    { validCounter with Revision = 0L; Count = 0L }
                    { validCounter with Class = "UnexpectedCounter"; Count = 0L }
                    { validCounter with RepositoryId = Guid.Parse("66666666-7340-4000-8000-666666666666"); Count = 0L }
                    { validCounter with StoragePoolId = StoragePoolId "diagnosis:other"; Count = 0L }
                    { validCounter with ManifestAddress = ManifestAddress(String.replicate 64 "a"); Count = 0L }
                |]

            for invalidCounter in invalidCounters do
                let deps = { baseDependencies with GetCounter = fun _ _ -> Task.FromResult invalidCounter }

                let! report =
                    diagnoseWith
                        deps
                        "2026-07-27T00:00:00Z"
                        "diagnosis-test"
                        CancellationToken.None
                        (readBound 10)
                        (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

                Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
                Assert.That(report.CountEvidence[0].StoredCount, Is.EqualTo(None))
                Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(Some 1L))
                Assert.That(report.CountEvidence[0].Completeness, Is.EqualTo("IncompleteRetain"))
                Assert.That(report.RepairTargets, Has.None.StartsWith("ReconcileRepositoryContentCount:"))
                Assert.That(report.EvidenceGaps, Has.Some.Contains("counter"))
        }

    /// Verifies unreadable current source state cannot turn an observed relationship into stale-removal advice.
    [<Test>]
    member _.UnreadableObservedRelationshipRemainsUnknownInsteadOfStale() =
        task {
            let expectedRelationship = manifestRelationship directoryVersionId
            let unreadableRelationship = manifestRelationship otherDirectoryVersionId

            let deps =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () ->
                        {
                            Relationships =
                                [|
                                    expectedRelationship
                                    unreadableRelationship
                                |]
                            ContinuationToken = None
                        })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let! report =
                diagnoseWith
                    deps
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.StaleRelationships, Is.Empty)
            Assert.That(report.RepairTargets, Has.None.StartsWith("RemoveStaleExactRelationship:"))
            Assert.That(report.RepairTargets, Has.None.StartsWith("ReconcileRepositoryContentCount:"))
            Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(None))
            Assert.That(report.EvidenceGaps, Has.Some.Contains("did not return readable current state"))
        }

    /// Verifies an incomplete exact-partition continuation chain cannot support counter reconciliation.
    [<Test>]
    member _.RepeatedContinuationKeepsRebuiltCountIncomplete() =
        task {
            let relationship = manifestRelationship directoryVersionId

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = [| relationship |]; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    0L

            let deps =
                { baseDependencies with
                    EnumerateRelationships = fun _ _ _ _ -> Task.FromResult { Relationships = [| relationship |]; ContinuationToken = Some "repeated-token" }
                }

            let! report =
                diagnoseWith
                    deps
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 10)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(None))
            Assert.That(report.CountEvidence[0].Completeness, Is.EqualTo("IncompleteRetain"))
            Assert.That(report.RepairTargets, Has.None.StartsWith("ReconcileRepositoryContentCount:"))
            Assert.That(report.EvidenceGaps, Has.Some.Contains("repeated a continuation token"))
        }

    /// Verifies DirectoryVersion discovery charges distinct expected relationships before reading a later child actor.
    [<Test>]
    member _.DirectoryVersionDiscoveryStopsBeforeReadingPastTheRelationshipBound() =
        task {
            let root = directoryVersionDto directoryVersionId
            root.DirectoryVersion.Directories.Add otherDirectoryVersionId
            root.DirectoryVersion.Directories.Add otherDirectoryVersionId

            let child = directoryVersionDto otherDirectoryVersionId
            child.DirectoryVersion.Files.Clear()

            let directoryVersions =
                Map.ofList [ directoryVersionId, root
                             otherDirectoryVersionId, child ]

            let createDependencies (reads: ResizeArray<DirectoryVersionId>) =
                let baseDependencies =
                    dependencies
                        directoryVersions
                        (fun () ->
                            {
                                Relationships =
                                    [|
                                        manifestRelationship directoryVersionId
                                    |]
                                ContinuationToken = None
                            })
                        (fun _ -> ExactRelationshipPresence.Present)
                        None
                        1L

                { baseDependencies with
                    GetDirectoryVersion =
                        fun _ id _ ->
                            reads.Add id
                            Task.FromResult directoryVersions[id]
                }

            let exactReads = ResizeArray<DirectoryVersionId>()

            let! exactReport =
                diagnoseWith
                    (createDependencies exactReads)
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 2)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(exactReport.ExpectedRelationships, Has.Length.EqualTo(2))

            Assert.That(
                exactReads.ToArray() =
                    [|
                        directoryVersionId
                        otherDirectoryVersionId
                    |],
                Is.True
            )

            let exceededReads = ResizeArray<DirectoryVersionId>()

            let! _ =
                Assert.ThrowsAsync<RelationshipBoundExceeded>(
                    Func<Task> (fun () ->
                        diagnoseWith
                            (createDependencies exceededReads)
                            "2026-07-27T00:00:00Z"
                            "diagnosis-test"
                            CancellationToken.None
                            (readBound 1)
                            (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))
                        :> Task)
                )

            Assert.That(exceededReads.ToArray() = [| directoryVersionId |], Is.True)
        }

    /// Verifies Reference discovery charges its root relationship and stops before reading a child beyond the bound.
    [<Test>]
    member _.ReferenceDiscoveryStopsBeforeReadingPastTheRelationshipBound() =
        task {
            let root = directoryVersionDto directoryVersionId
            root.DirectoryVersion.Directories.Add otherDirectoryVersionId
            root.DirectoryVersion.Directories.Add otherDirectoryVersionId

            let child = directoryVersionDto otherDirectoryVersionId
            child.DirectoryVersion.Files.Clear()

            let directoryVersions =
                Map.ofList [ directoryVersionId, root
                             otherDirectoryVersionId, child ]

            let reference = { ReferenceDto.Default with ReferenceId = referenceId; RepositoryId = repositoryId; DirectoryId = directoryVersionId }

            let createDependencies (reads: ResizeArray<DirectoryVersionId>) =
                let baseDependencies =
                    dependencies
                        directoryVersions
                        (fun () ->
                            {
                                Relationships =
                                    [|
                                        manifestRelationship directoryVersionId
                                    |]
                                ContinuationToken = None
                            })
                        (fun _ -> ExactRelationshipPresence.Present)
                        None
                        1L

                { baseDependencies with
                    GetReference = fun _ _ _ -> Task.FromResult reference
                    GetDirectoryVersion =
                        fun _ id _ ->
                            reads.Add id
                            Task.FromResult directoryVersions[id]
                }

            let exactReads = ResizeArray<DirectoryVersionId>()

            let! exactReport =
                diagnoseWith
                    (createDependencies exactReads)
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 3)
                    (DiagnosisSelector.ReferenceId(referenceId, Some repositoryId))

            Assert.That(exactReport.ExpectedRelationships, Has.Length.EqualTo(3))

            Assert.That(
                exactReads.ToArray() =
                    [|
                        directoryVersionId
                        otherDirectoryVersionId
                    |],
                Is.True
            )

            let exceededReads = ResizeArray<DirectoryVersionId>()

            let! _ =
                Assert.ThrowsAsync<RelationshipBoundExceeded>(
                    Func<Task> (fun () ->
                        diagnoseWith
                            (createDependencies exceededReads)
                            "2026-07-27T00:00:00Z"
                            "diagnosis-test"
                            CancellationToken.None
                            (readBound 2)
                            (DiagnosisSelector.ReferenceId(referenceId, Some repositoryId))
                        :> Task)
                )

            Assert.That(exceededReads.ToArray() = [| directoryVersionId |], Is.True)
        }

    /// Verifies the cumulative relationship bound stops a report before it can imply complete evidence.
    [<Test>]
    member _.RelationshipBoundCountsDistinctEnumeratedIdentities() =
        task {
            let first =
                ExactRelationship.DirectoryVersionManifest
                    { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifestAddress; DirectoryVersionId = directoryVersionId }

            let second =
                ExactRelationship.DirectoryVersionManifest
                    {
                        RepositoryId = repositoryId
                        StoragePoolId = storagePoolId
                        ManifestAddress = manifestAddress
                        DirectoryVersionId = otherDirectoryVersionId
                    }

            let deps =
                dependencies
                    Map.empty
                    (fun () -> { Relationships = [| first; second |]; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    2L

            do!
                Assert.ThrowsAsync<RelationshipBoundExceeded>(
                    Func<Task> (fun () ->
                        diagnoseWith
                            deps
                            "2026-07-27T00:00:00Z"
                            "diagnosis-test"
                            CancellationToken.None
                            (readBound 1)
                            (DiagnosisSelector.CounterTuple(counterTuple ()))
                        :> Task)
                )
                :> Task
        }

    /// Verifies each exact-relationship page receives only the distinct allowance left after discovery and earlier pages.
    [<Test>]
    member _.EnumerationUsesRemainingRelationshipAllowanceAcrossPages() =
        task {
            let expectedRelationship = manifestRelationship directoryVersionId
            let secondRelationship = manifestRelationship otherDirectoryVersionId
            let thirdDirectoryVersionId = Guid.Parse("66666666-7340-4000-8000-666666666666")
            let thirdRelationship = manifestRelationship thirdDirectoryVersionId
            let requestedBounds = ResizeArray<int>()

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = Array.empty; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let deps =
                { baseDependencies with
                    EnumerateRelationships =
                        fun _ pageBound continuationToken _ ->
                            requestedBounds.Add(ExactRelationshipReadBound.value pageBound)

                            match continuationToken with
                            | None ->
                                Task.FromResult
                                    {
                                        Relationships =
                                            [|
                                                expectedRelationship
                                                secondRelationship
                                            |]
                                        ContinuationToken = Some "next-page"
                                    }
                            | Some _ -> Task.FromResult { Relationships = [| thirdRelationship |]; ContinuationToken = None }
                }

            let! report =
                diagnoseWith
                    deps
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 3)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(requestedBounds.ToArray() = [| 2; 1 |], Is.True)
            Assert.That(report.RelationshipsRead, Is.EqualTo(3))
        }

    /// Verifies an exact discovery bound is not exceeded by an unbudgeted enumeration probe.
    [<Test>]
    member _.EnumerationRetainsWithoutReadingWhenDiscoveryConsumesTheBound() =
        task {
            let mutable enumerationCalls = 0

            let baseDependencies =
                dependencies
                    (Map.ofList [ directoryVersionId, directoryVersionDto directoryVersionId ])
                    (fun () -> { Relationships = Array.empty; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Present)
                    None
                    1L

            let deps =
                { baseDependencies with
                    EnumerateRelationships =
                        fun _ _ _ _ ->
                            enumerationCalls <- enumerationCalls + 1
                            Task.FromResult { Relationships = Array.empty; ContinuationToken = None }
                }

            let! report =
                diagnoseWith
                    deps
                    "2026-07-27T00:00:00Z"
                    "diagnosis-test"
                    CancellationToken.None
                    (readBound 1)
                    (DiagnosisSelector.DirectoryVersionId(directoryVersionId, Some repositoryId))

            Assert.That(enumerationCalls, Is.Zero)
            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.CountEvidence[0].RebuiltCount, Is.EqualTo(None))
            Assert.That(report.EvidenceGaps, Has.Some.Contains("no remaining relationship allowance"))
        }

    /// Issue #1367: runs the production diagnosis handler, exact-relationship store and counter grain for one Repository's
    /// active counter. The counter still holds a meter change that a usage read would apply to SQL and release. Diagnosis
    /// must read the counter without doing either, request no more rows than the bound has left, and refuse to report
    /// when the bound runs out before the last page. An unexpected grain, such as the storage meter, and any Cosmos write
    /// throw.
    [<TestCase(2, 200)>]
    [<TestCase(1, 400)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ProductionDiagnosisReadsOneActiveCounterWithinTheBoundAndWritesNothing(maximumRelationships: int, expectedStatus: int) =
        task {
            let correlationId = "diagnosis-active-counter"

            let addHolder (counter: RepositoryContentCounterDto) (holder: DirectoryVersionId) =
                let command =
                    RepositoryContentCounterCommand.AddReference(
                        RepositoryContentCounterOperationId $"holder-{holder:N}",
                        repositoryId,
                        storagePoolId,
                        manifestAddress,
                        finalizedManifest.Size
                    )

                match Grace.Actors.RepositoryContentCounter.decideCommand [] counter command (EventMetadata.New correlationId "unit-test") with
                | Ok decision -> decision.Counter
                | Error error -> failwith error.Error

            let holders =
                [|
                    directoryVersionId
                    otherDirectoryVersionId
                |]

            let active = Array.fold addHolder RepositoryContentCounterDto.Default holders
            Assert.That(active.PendingMeterChanges, Has.Length.EqualTo 1, "The counter must hold a change that a usage read would drain.")

            let storedCounter = ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState active)
            let counterDocument = ActorTestHarness.counterDocument ()
            counterDocument.Document <- Some(box storedCounter)

            let recentResultWrites = ref 0
            let recentResults = recentResultsCounting recentResultWrites
            let counterCalls = List<string>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<IRepositoryContentCounterActor> then
                        let counter = ActorTestHarness.activateCounter counterDocument recentResults (string key) factory.Value

                        ActorTestHarness.dispatchProxy<IRepositoryContentCounterActor> (fun methodInfo arguments ->
                            counterCalls.Add methodInfo.Name
                            methodInfo.Invoke(counter, arguments))
                        |> box
                    elif grainInterface = typeof<IManifestContributionWorkflowActor> then
                        ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor> (
                            onlyGet (fun () -> box (Task.FromResult(completedWorkflow (counterTuple ()))))
                        )
                        |> box
                    elif grainInterface = typeof<IDirectoryVersionActor> then
                        ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (
                            onlyGet (fun () -> box (Task.FromResult(directoryVersionDto (unbox<Guid> key))))
                        )
                        |> box
                    else
                        failwith $"Diagnosis requested {grainInterface.Name}.")

            // One row per page. Each request starts one page after the previous one; the assertions check its continuation token.
            let pages =
                holders
                |> Array.map (fun holder ->
                    match ExactRelationshipKey.create (manifestRelationship holder) with
                    | Ok key ->
                        let row = Grace.Server.ManifestContributionAccounting.ExactRelationshipDocument()
                        row.id <- key.ItemId
                        row.PartitionKey <- key.PartitionKey
                        Ok [| box row |]
                    | Error error -> invalidOp error)
                |> Array.toList

            let opened = ref 0

            let container =
                RecordingCosmosContainer (fun _ ->
                    let remaining = List.skip opened.Value pages
                    opened.Value <- opened.Value + 1
                    remaining)

            let parameters = DiagnoseManifestContributionParameters()
            parameters.RepositoryId <- $"{repositoryId:D}"
            parameters.StoragePoolId <- $"{storagePoolId}"
            parameters.ManifestAddress <- $"{manifestAddress}"
            parameters.MaxRelationships <- maximumRelationships

            let! status, body = runDiagnoseHandler factory.Value container recentResults parameters
            Assert.That(status, Is.EqualTo expectedStatus, body)

            let requests =
                container.PageRequests
                |> Seq.map (fun (token, size) -> $"{token}:{size}")
                |> Seq.toArray

            if expectedStatus = 200 then
                Assert.That(requests, Is.EqualTo<string array> [| ":2"; "more:1" |], "Each page may request only the rows the bound has left.")
                let report = JsonSerializer.Deserialize<ManifestContributionDiagnosisReport>(body, Constants.JsonSerializerOptions)
                Assert.That(report.RelationshipsRead, Is.EqualTo 2)

                Assert.That(
                    report.ObservedRelationships,
                    Is.EquivalentTo(
                        holders
                        |> Array.map (manifestRelationship >> relationshipIdentity)
                    )
                )

                Assert.That(report.CountEvidence[0].StoredCount, Is.EqualTo(Some 2L))
                Assert.That(counterCalls, Is.EqualTo [ "Get" ], "Diagnosis must read the counter exactly once and call nothing else on it.")
            else
                Assert.That(requests, Is.EqualTo<string array> [| ":1" |], "The page past the bound must not be requested.")
                Assert.That(body, Does.Contain "exceeded MaxRelationships=1 before the next exact relationship page")
                Assert.That(counterCalls, Is.Empty, "A partial enumeration must not be compared with the counter.")

            Assert.That(container.PagesRead, Is.EqualTo maximumRelationships)
            Assert.That(recentResultWrites.Value, Is.Zero, "Diagnosis must not write a recent result.")
            Assert.That(counterDocument.Writes, Is.Zero)
            Assert.That(counterDocument.Document, Is.EqualTo(Some(box storedCounter)), "The pending meter change must still be stored.")
        }

    /// Issue #1367: one DirectoryVersion names four manifests, so one report holds known and unknown Library subtotals. The
    /// manifests come in pairs with the same stored count and one visible relationship each. In each pair the first
    /// counter knows its Library subtotal, and the second was stored before `LibraryHolderCount` existed. Diagnosis must
    /// compare only the known ones, name the unknown ones, and carry neither answer over to the next manifest. The counters
    /// load through the real grain, which also accepted the Library adds. DirectoryVersion and workflow grains are doubles.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ProductionDiagnosisKeepsKnownAndUnknownLibrarySubtotalsApartAcrossOneDirectoryVersion() =
        task {
            let manifest (digit: string) =
                let content = { finalizedManifest with FileContentHash = FileContentHash(String.replicate 64 digit) }
                { content with ManifestAddress = ContentAddress.computeManifestAddressForManifest content }

            // Manifest, whether its counter predates the field, whether the Library also holds it, expected stored count,
            // and expected Library subtotal. Each unknown counter sits next to known ones, in both orders.
            let cases =
                [|
                    manifest "1", false, false, 1L, Some 0L
                    manifest "2", true, false, 1L, None
                    manifest "3", false, true, 2L, Some 1L
                    manifest "4", true, true, 2L, None
                |]

            let source =
                let dto = directoryVersionDto directoryVersionId
                dto.DirectoryVersion.Files.Clear()

                for manifest, _, _, _, _ in cases do
                    let file =
                        FileVersion.CreateWithHashes
                            (RelativePath $"{manifest.FileContentHash}.bin")
                            (Sha256Hash "sha-diagnose")
                            (Blake3Hash manifest.FileContentHash)
                            ""
                            true
                            manifest.Size

                    file.ContentReference <- FileContentReference.FileManifest manifest
                    dto.DirectoryVersion.Files.Add file

                dto

            let counterKey (manifest: FileManifest) = RepositoryContentCounter.primaryKey repositoryId storagePoolId manifest.ManifestAddress
            let recentResultWrites = ref 0
            let recentResults = recentResultsCounting recentResultWrites

            let setupFactory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<IRepositoryStorageMeterActor> then
                        box (ActorTestHarness.acceptingStorageMeter ())
                    else
                        failwith $"Setup requested {grainInterface.Name}.")

            /// Stores the counter one Save left, optionally as an older build wrote it.
            let storeCounter (manifest: FileManifest) storedBeforeField =
                let save =
                    RepositoryContentCounterCommand.AddReference(
                        RepositoryContentCounterOperationId "holder-save",
                        repositoryId,
                        storagePoolId,
                        manifest.ManifestAddress,
                        manifest.Size
                    )

                let counter =
                    match RepositoryContentCounter.decideCommand [] RepositoryContentCounterDto.Default save (EventMetadata.New "setup" "unit-test") with
                    | Ok decision -> decision.Counter
                    | Error error -> failwith error.Error

                let stored = Nodes.JsonNode.Parse(ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState counter))

                if storedBeforeField then
                    Assert.That(
                        stored["State"]
                            .AsObject()
                            .Remove "LibraryHolderCount",
                        Is.True
                    )

                let document = ActorTestHarness.counterDocument ()
                document.Document <- Some(box (stored.ToJsonString()))
                document

            let documents = Dictionary<string, StoredGrainDocument<RepositoryContentCounterState>>(StringComparer.Ordinal)

            for manifest, storedBeforeField, _, _, _ in cases do
                documents.Add(counterKey manifest, storeCounter manifest storedBeforeField)

            // The Library add and its confirmation go through the real grain.
            do!
                ActorTestHarness.withActorContext setupFactory (fun () ->
                    task {
                        for manifest, _, heldByLibrary, _, _ in cases do
                            if heldByLibrary then
                                let key = counterKey manifest
                                let counter = ActorTestHarness.activateCounter documents[key] recentResults key setupFactory
                                let operationId = RepositoryContentCounterOperationId "holder-library"
                                let metadata = EventMetadata.New "setup" "unit-test"

                                match! counter.AddTrackedReference operationId repositoryId storagePoolId manifest.ManifestAddress manifest.Size metadata with
                                | Ok _ -> ()
                                | Error error -> failwith error.Error

                                match! counter.CompleteTrackedReference operationId metadata with
                                | Ok _ -> ()
                                | Error error -> failwith error.Error
                    }
                    :> Task)

            let writesBefore =
                documents.Values
                |> Seq.map (fun document -> document.Writes)
                |> Seq.toArray

            let storedBefore =
                documents.Values
                |> Seq.map (fun document -> document.Document)
                |> Seq.toArray

            recentResultWrites.Value <- 0

            let counterCalls = List<string>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<IRepositoryContentCounterActor> then
                        let counter = ActorTestHarness.activateCounter documents[string key] recentResults (string key) factory.Value

                        ActorTestHarness.dispatchProxy<IRepositoryContentCounterActor> (fun methodInfo arguments ->
                            counterCalls.Add $"{methodInfo.Name} {key}"
                            methodInfo.Invoke(counter, arguments))
                        |> box
                    elif grainInterface = typeof<IManifestContributionWorkflowActor> then
                        let manifest, _, _, _, _ =
                            cases
                            |> Array.find (fun (manifest, _, _, _, _) ->
                                ManifestContributionWorkflow.primaryKey repositoryId storagePoolId manifest.ManifestAddress = string key)

                        let workflow =
                            { completedWorkflow { RepositoryId = repositoryId; StoragePoolId = storagePoolId; ManifestAddress = manifest.ManifestAddress } with
                                CounterRevision = 1L
                            }

                        ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor> (onlyGet (fun () -> box (Task.FromResult workflow)))
                        |> box
                    elif grainInterface = typeof<IDirectoryVersionActor>
                         && unbox<Guid> key = directoryVersionId then
                        ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (onlyGet (fun () -> box (Task.FromResult source)))
                        |> box
                    else
                        failwith $"Diagnosis requested {grainInterface.Name} {key}.")

            let edges =
                cases
                |> Array.map (fun (manifest, _, _, _, _) ->
                    let relationship =
                        ExactRelationship.DirectoryVersionManifest
                            {
                                RepositoryId = repositoryId
                                StoragePoolId = storagePoolId
                                ManifestAddress = manifest.ManifestAddress
                                DirectoryVersionId = directoryVersionId
                            }

                    match ExactRelationshipKey.create relationship with
                    | Ok key -> key
                    | Error error -> invalidOp error)

            let scopeOf (query: Microsoft.Azure.Cosmos.QueryDefinition) =
                query.GetQueryParameters()
                |> Seq.pick (fun struct (name, value) -> if name = "@scope" then Some(string value) else None)

            // Each query sees only the edges in the partition it names, and a point read finds only an edge that exists.
            let container =
                { new RecordingCosmosContainer(fun query ->
                    [
                        edges
                        |> Array.filter (fun edge -> edge.PartitionKey = scopeOf query)
                        |> Array.map (fun edge ->
                            let row = Grace.Server.ManifestContributionAccounting.ExactRelationshipDocument()
                            row.id <- edge.ItemId
                            row.PartitionKey <- edge.PartitionKey
                            box row)
                        |> Ok
                    ]) with
                      override _.ReadItemAsync<'T>
                          (
                              id: string,
                              partitionKey: Microsoft.Azure.Cosmos.PartitionKey,
                              _requestOptions: Microsoft.Azure.Cosmos.ItemRequestOptions,
                              _cancellationToken: CancellationToken
                          ) : Task<Microsoft.Azure.Cosmos.ItemResponse<'T>> =
                          let found =
                              edges
                              |> Array.exists (fun edge ->
                                  let edgePartition =
                                      Microsoft
                                          .Azure
                                          .Cosmos
                                          .PartitionKeyBuilder()
                                          .Add(edge.PartitionKey)
                                          .Add("ExactRelationship")
                                          .Add(edge.ItemId)
                                          .Build()

                                  edge.ItemId = id
                                  && edgePartition.Equals partitionKey)

                          if found then
                              Task.FromResult Unchecked.defaultof<_>
                          else
                              failwith $"Diagnosis read an edge that does not exist: {id}."
                }

            let parameters = DiagnoseManifestContributionParameters()
            parameters.RepositoryId <- $"{repositoryId:D}"
            parameters.DirectoryVersionId <- $"{directoryVersionId:D}"
            parameters.MaxRelationships <- 10

            let! status, body = runDiagnoseHandler factory.Value container recentResults parameters
            TestContext.Out.WriteLine body
            Assert.That(status, Is.EqualTo 200, body)
            let report = JsonSerializer.Deserialize<ManifestContributionDiagnosisReport>(body, Constants.JsonSerializerOptions)

            /// Reads the Library subtotal an operator sees in one counter's snapshot: a number, or "unknown" for JSON null.
            let subtotalShown (manifest: FileManifest) =
                let fact =
                    report.ActorFacts
                    |> Array.find (fun fact ->
                        fact.ActorId = counterKey manifest
                        && fact.ActorType = "RepositoryContentCounter")

                match Nodes.JsonNode.Parse(fact.SnapshotJson)["LibraryHolderCount"] with
                | null -> "unknown"
                | value -> value.ToJsonString()

            for manifest, _, _, storedCount, librarySubtotal in cases do
                let name = $"Manifest {manifest.FileContentHash[0]}"

                let evidence =
                    report.CountEvidence
                    |> Array.filter (fun evidence -> evidence.ManifestAddress = $"{manifest.ManifestAddress}")
                    |> Array.exactlyOne

                let gaps =
                    report.EvidenceGaps
                    |> Array.filter (fun gap -> gap.Contains $"{manifest.ManifestAddress}")

                Assert.That(evidence.StoredCount, Is.EqualTo(Some storedCount), $"{name}: stored count.")

                match librarySubtotal with
                | Some subtotal ->
                    Assert.That(evidence.RebuiltCount, Is.EqualTo(Some(1L + subtotal)), $"{name}: one relationship plus its own known subtotal.")
                    Assert.That(evidence.Completeness, Is.EqualTo "Complete", name)
                    Assert.That(gaps, Is.Empty, name)
                    Assert.That(subtotalShown manifest, Is.EqualTo $"{subtotal}", name)
                | None ->
                    Assert.That(evidence.RebuiltCount, Is.EqualTo None, $"{name}: an unknown subtotal gives no rebuilt count.")
                    Assert.That(evidence.Completeness, Is.EqualTo "IncompleteRetain", name)
                    Assert.That(Array.exactlyOne gaps, Does.StartWith "LibraryHolderCount is unknown", name)
                    Assert.That(subtotalShown manifest, Is.EqualTo "unknown", name)

            Assert.That(report.EvidenceGaps, Has.Length.EqualTo 2)
            Assert.That(report.Outcome, Is.EqualTo DiagnosisOutcome.IncompleteRetain, "Matching manifests must not verify the unknown ones.")
            Assert.That(report.RepairTargets, Is.Empty, "An unknown subtotal is not a discrepancy.")

            let scopes =
                container.Received
                |> Seq.map scopeOf
                |> Seq.toArray

            Assert.That(
                scopes,
                Is.EquivalentTo(edges |> Array.map (fun edge -> edge.PartitionKey)),
                "Diagnosis must query only the named manifests' partitions, once each."
            )

            Assert.That(
                counterCalls,
                Is.EquivalentTo(
                    documents.Keys
                    |> Seq.map (fun key -> $"Get {key}")
                ),
                "Diagnosis must read each counter once and call nothing else on it."
            )

            Assert.That(recentResultWrites.Value, Is.Zero)

            Assert.That(
                documents.Values
                |> Seq.map (fun document -> document.Writes),
                Is.EqualTo writesBefore
            )

            Assert.That(
                documents.Values
                |> Seq.map (fun document -> document.Document),
                Is.EqualTo storedBefore,
                "An unknown subtotal must not be backfilled."
            )
        }

    /// Issue #1367: a DirectoryVersion diagnosis reads the first page of a manifest's two holders, then the second page
    /// fails or the caller cancels. The handler must return no report and read neither the counter nor the workflow,
    /// because one holder plus the Library's one looks like an overcount. The same request sent again must start from the
    /// first page and account for all three holders. Pages are served by continuation token, so a request that resumed
    /// would skip the first one. Cosmos writes and unexpected grains throw.
    [<TestCase("failed"); TestCase("canceled")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ProductionDiagnosisReportsNothingWhenTheSecondPageIsInterruptedAndAFreshRequestReadsEveryPage(interruption: string) =
        task {
            let afterFirstPage = "after-the-first-page"

            let edges =
                [|
                    directoryVersionId
                    otherDirectoryVersionId
                |]
                |> Array.map (fun holder ->
                    match ExactRelationshipKey.create (manifestRelationship holder) with
                    | Ok key -> key
                    | Error error -> invalidOp error)

            /// Applies one Save's holder to the counter.
            let addHolder counter (holder: DirectoryVersionId) =
                let command =
                    RepositoryContentCounterCommand.AddReference(
                        RepositoryContentCounterOperationId $"holder-{holder:N}",
                        repositoryId,
                        storagePoolId,
                        manifestAddress,
                        finalizedManifest.Size
                    )

                match RepositoryContentCounter.decideCommand [] counter command (EventMetadata.New "setup" "unit-test") with
                | Ok decision -> decision.Counter
                | Error error -> failwith error.Error

            let saved =
                [|
                    directoryVersionId
                    otherDirectoryVersionId
                |]
                |> Array.fold addHolder RepositoryContentCounterDto.Default

            // Two Saves and one Library file hold the manifest. The counter still has a meter change that a usage read would drain.
            let counter = { saved with Count = saved.Count + 1L; LibraryHolderCount = Some 1L }
            Assert.That(counter.Count, Is.EqualTo 3L)
            Assert.That(counter.PendingMeterChanges, Is.Not.Empty)
            let storedCounter = ActorTestHarness.toCosmosGrainDocument (RepositoryContentCounterState counter)
            let counterDocument = ActorTestHarness.counterDocument ()
            counterDocument.Document <- Some(box storedCounter)

            let recentResultWrites = ref 0
            let recentResults = recentResultsCounting recentResultWrites
            let comparisonReads = List<string>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<IRepositoryContentCounterActor> then
                        let grain = ActorTestHarness.activateCounter counterDocument recentResults (string key) factory.Value

                        ActorTestHarness.dispatchProxy<IRepositoryContentCounterActor> (fun methodInfo arguments ->
                            comparisonReads.Add $"counter {methodInfo.Name}"
                            methodInfo.Invoke(grain, arguments))
                        |> box
                    elif grainInterface = typeof<IManifestContributionWorkflowActor> then
                        let workflow = { completedWorkflow (counterTuple ()) with CounterRevision = counter.Revision }

                        ActorTestHarness.dispatchProxy<IManifestContributionWorkflowActor> (
                            onlyGet (fun () ->
                                comparisonReads.Add "workflow Get"
                                box (Task.FromResult workflow))
                        )
                        |> box
                    elif grainInterface = typeof<IDirectoryVersionActor> then
                        ActorTestHarness.dispatchProxy<IDirectoryVersionActor> (
                            onlyGet (fun () -> box (Task.FromResult(directoryVersionDto (unbox<Guid> key))))
                        )
                        |> box
                    else
                        failwith $"Diagnosis requested {grainInterface.Name}.")

            use caller = new CancellationTokenSource()
            let interrupting = ref true
            let pageRequests = List<string>()

            let container =
                { new RecordingCosmosContainer(fun _ -> []) with
                    override _.GetItemQueryIterator<'T>
                        (
                            _queryDefinition: Microsoft.Azure.Cosmos.QueryDefinition,
                            continuationToken: string,
                            _requestOptions: Microsoft.Azure.Cosmos.QueryRequestOptions
                        ) : Microsoft.Azure.Cosmos.FeedIterator<'T> =
                        let edge, next =
                            match continuationToken with
                            | null -> edges[0], afterFirstPage
                            | token when token = afterFirstPage -> edges[1], null
                            | token -> failwith $"Unexpected continuation token {token}."

                        let row = Grace.Server.ManifestContributionAccounting.ExactRelationshipDocument()
                        row.id <- edge.ItemId
                        row.PartitionKey <- edge.PartitionKey

                        { new Microsoft.Azure.Cosmos.FeedIterator<'T>() with
                            override _.HasMoreResults = true

                            override _.ReadNextAsync(cancellationToken: CancellationToken) =
                                pageRequests.Add(if isNull continuationToken then "first" else continuationToken)

                                if interrupting.Value && isNull next then
                                    if interruption = "canceled" then
                                        // Only the request's own token stops this read.
                                        caller.Cancel()
                                    else
                                        raise (TimeoutException "The second page failed.")

                                if cancellationToken.IsCancellationRequested then
                                    Task.FromCanceled<Microsoft.Azure.Cosmos.FeedResponse<'T>> cancellationToken
                                else
                                    Task.FromResult(
                                        new RecordingCosmosFeedResponse<'T>([| unbox<'T> (box row) |], next) :> Microsoft.Azure.Cosmos.FeedResponse<'T>
                                    )
                        }

                    override _.ReadItemAsync<'T>
                        (
                            id: string,
                            _partitionKey: Microsoft.Azure.Cosmos.PartitionKey,
                            _requestOptions: Microsoft.Azure.Cosmos.ItemRequestOptions,
                            _cancellationToken: CancellationToken
                        ) : Task<Microsoft.Azure.Cosmos.ItemResponse<'T>> =
                        if id = edges[0].ItemId then
                            Task.FromResult Unchecked.defaultof<_>
                        else
                            failwith $"Diagnosis read an unexpected edge: {id}."
                }

            // Both requests send these same parameters.
            let parameters = DiagnoseManifestContributionParameters()
            parameters.RepositoryId <- $"{repositoryId:D}"
            parameters.DirectoryVersionId <- $"{directoryVersionId:D}"
            parameters.MaxRelationships <- 10

            let! error, _, interruptedBody = attemptDiagnoseHandler factory.Value container recentResults parameters caller.Token

            Assert.That(interruptedBody, Is.Empty, "An interrupted diagnosis must not write a report.")

            match error with
            | Some (:? TimeoutException) when interruption = "failed" -> ()
            | Some (:? OperationCanceledException) when interruption = "canceled" -> ()
            | other -> Assert.Fail($"The interruption must leave the handler as an error, but got {other}.")

            Assert.That(pageRequests, Is.EqualTo [ "first"; afterFirstPage ], "The interruption must come after the first page.")
            Assert.That(comparisonReads, Is.Empty, "A partial enumeration must not be compared with the counter.")

            interrupting.Value <- false
            pageRequests.Clear()

            let! status, body = runDiagnoseHandler factory.Value container recentResults parameters
            Assert.That(status, Is.EqualTo 200, body)
            Assert.That(pageRequests, Is.EqualTo [ "first"; afterFirstPage ], "A fresh request must start without a continuation token.")

            let report = JsonSerializer.Deserialize<ManifestContributionDiagnosisReport>(body, Constants.JsonSerializerOptions)
            let evidence = Array.exactlyOne report.CountEvidence

            Assert.That(
                report.ObservedRelationships,
                Is.EquivalentTo(
                    [|
                        directoryVersionId
                        otherDirectoryVersionId
                    |]
                    |> Array.map (manifestRelationship >> relationshipIdentity)
                )
            )

            Assert.That(evidence.StoredCount, Is.EqualTo(Some 3L))
            Assert.That(evidence.RebuiltCount, Is.EqualTo(Some 3L), "Two DirectoryVersions and one Library holder.")
            Assert.That(evidence.Completeness, Is.EqualTo "Complete")
            Assert.That(report.EvidenceGaps, Is.Empty)
            Assert.That(report.RepairTargets, Is.Empty)
            Assert.That(report.Outcome, Is.EqualTo DiagnosisOutcome.VerifiedComplete)

            Assert.That(
                comparisonReads,
                Is.EqualTo [ "counter Get"
                             "workflow Get" ]
            )

            Assert.That(recentResultWrites.Value, Is.Zero, "Diagnosis must not write a recent result.")
            Assert.That(counterDocument.Writes, Is.Zero)
            Assert.That(counterDocument.Document, Is.EqualTo(Some(box storedCounter)), "The pending meter change must still be stored.")
        }

    /// Verifies ephemeral Redis absence is explicit and does not remove durable actor evidence.
    [<Test>]
    member _.OperationDiagnosisKeepsDurableEvidenceWhenRedisIsAbsent() =
        task {
            let source = directoryVersionDto directoryVersionId

            let operationId = RepositoryContentCounterOperationId $"directory-version:{directoryVersionId:N}:{storagePoolId}:{manifestAddress}:add"

            let deps =
                dependencies
                    (Map.ofList [ directoryVersionId, source ])
                    (fun () -> { Relationships = Array.empty; ContinuationToken = None })
                    (fun _ -> ExactRelationshipPresence.Absent)
                    None
                    0L

            let! report =
                diagnoseWith deps "2026-07-27T00:00:00Z" "diagnosis-test" CancellationToken.None (readBound 10) (DiagnosisSelector.OperationId operationId)

            Assert.That(report.Outcome, Is.EqualTo(DiagnosisOutcome.IncompleteRetain))
            Assert.That(report.RedisEvidence, Does.Contain("AbsentOrUnavailable"))

            Assert.That(
                report.ActorFacts
                |> Array.map (fun fact -> fact.ActorType),
                Does.Contain("DirectoryVersion")
            )

            Assert.That(
                report.ActorFacts
                |> Array.map (fun fact -> fact.ActorType),
                Does.Contain("RepositoryContentCounter")
            )

            Assert.That(
                report.ActorFacts
                |> Array.map (fun fact -> fact.ActorType),
                Does.Contain("ManifestContributionWorkflow")
            )
        }
