namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.SDK
open Grace.Shared
open Grace.Types.Policy
open Grace.Types.PromotionSet
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks

/// Groups review command coverage for the CLI test project.
[<NonParallelizable>]
module ReviewCommandTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()

    let private graceIds =
        { GraceIds.Default with
            OwnerId = ownerId
            OwnerIdString = ownerId.ToString()
            OrganizationId = organizationId
            OrganizationIdString = organizationId.ToString()
            RepositoryId = repositoryId
            RepositoryIdString = repositoryId.ToString()
            CorrelationId = "corr-review"
        }

    /// Runs the supplied action with ids applied.
    let private withIds (args: string array) =
        Array.append
            args
            [|
                "--owner-id"
                ownerId.ToString()
                "--organization-id"
                organizationId.ToString()
                "--repository-id"
                repositoryId.ToString()
            |]

    /// Runs the supplied action with ids and silent applied.
    let private withIdsAndSilent (args: string array) =
        args
        |> Array.append [| "--output"; "Silent" |]
        |> withIds

    /// Invokes the parsed CLI command for test scenarios.
    let private invokeWithCapturedConsole (parseResult: System.CommandLine.ParseResult) =
        use standardOutWriter = new StringWriter()
        use standardErrorWriter = new StringWriter()
        let originalOut = Console.Out
        let originalError = Console.Error

        try
            Console.SetOut(standardOutWriter)
            Console.SetError(standardErrorWriter)
            let exitCode = parseResult.Invoke()
            exitCode, standardOutWriter.ToString(), standardErrorWriter.ToString()
        finally
            Console.SetOut(originalOut)
            Console.SetError(originalError)

    /// Parses checkpoint for test assertions.
    let private parseCheckpoint (promotionSetId: Guid) (extraArgs: string array) =
        let baseArgs =
            [|
                "review"
                "checkpoint"
                "--promotion-set"
                promotionSetId.ToString()
                "--reference-id"
                Guid.NewGuid().ToString()
            |]

        GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent (Array.append baseArgs extraArgs))

    /// Verifies that review open rejects invalid promotion set id.
    [<Test>]
    let ``review open rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "review"
                                    "open"
                                    "--promotion-set"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that review checkpoint rejects invalid reference id.
    [<Test>]
    let ``review checkpoint rejects invalid reference id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "review"
                                    "checkpoint"
                                    "--promotion-set"
                                    Guid.NewGuid().ToString()
                                    "--reference-id"
                                    "not-a-guid"
                                    "--policy-snapshot-id"
                                    "snapshot" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that review resolve requires resolution state.
    [<Test>]
    let ``review resolve requires resolution state`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "review"
                                    "resolve"
                                    "--promotion-set"
                                    Guid.NewGuid().ToString()
                                    "--finding-id"
                                    Guid.NewGuid().ToString() |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that review resolve rejects approve and request changes together.
    [<Test>]
    let ``review resolve rejects approve and request changes together`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "review"
                                    "resolve"
                                    "--promotion-set"
                                    Guid.NewGuid().ToString()
                                    "--finding-id"
                                    Guid.NewGuid().ToString()
                                    "--approve"
                                    "--request-changes" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that review delta command is unavailable.
    [<Test>]
    let ``review delta command is unavailable`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "review"; "delta" |])

        Assert.That(parseResult.Errors.Count, Is.GreaterThan(0))

        let hasDeltaError =
            parseResult.Errors
            |> Seq.exists (fun error -> error.Message.Contains("Unrecognized command or argument 'delta'", StringComparison.OrdinalIgnoreCase))

        Assert.That(hasDeltaError, Is.True)

    /// Verifies that review checkpoint uses explicit policy snapshot when provided.
    [<Test>]
    let ``review checkpoint uses explicit policy snapshot when provided`` () =
        let promotionSetId = Guid.NewGuid()

        let parseResult =
            parseCheckpoint
                promotionSetId
                [|
                    "--policy-snapshot-id"
                    "snapshot-explicit"
                |]

        let promotionSet = { PromotionSetDto.Default with PromotionSetId = promotionSetId; TargetBranchId = Guid.NewGuid() }

        /// Tracks get Promotion Set Called changes so this scenario can assert the resulting side effect explicitly.
        let mutable getPromotionSetCalled = false
        /// Tracks policy Called changes so this scenario can assert the resulting side effect explicitly.
        let mutable policyCalled = false

        /// Gets promotion set needed by the test scenario.
        let getPromotionSet (_: Parameters.PromotionSet.GetPromotionSetParameters) =
            getPromotionSetCalled <- true
            Task.FromResult(Ok(GraceReturnValue.Create promotionSet graceIds.CorrelationId))

        /// Gets policy needed by the test scenario.
        let getPolicy (_: Parameters.Policy.GetPolicyParameters) =
            policyCalled <- true

            Task.FromResult(
                Ok(GraceReturnValue.Create (Some { PolicySnapshot.Default with PolicySnapshotId = PolicySnapshotId "snapshot-policy" }) graceIds.CorrelationId)
            )

        let result =
            ReviewCommand.resolvePolicySnapshotIdWith getPromotionSet getPolicy parseResult graceIds promotionSetId
            |> Async.AwaitTask
            |> Async.RunSynchronously

        match result with
        | Ok snapshotId -> snapshotId |> should equal "snapshot-explicit"
        | Error error -> Assert.Fail error.Error

        Assert.That(getPromotionSetCalled, Is.False)
        Assert.That(policyCalled, Is.False)

    /// Verifies that review checkpoint falls back to policy snapshot when promotion set snapshot is missing.
    [<Test>]
    let ``review checkpoint falls back to policy snapshot when promotion set snapshot is missing`` () =
        let promotionSetId = Guid.NewGuid()
        let targetBranchId = Guid.NewGuid()
        let parseResult = parseCheckpoint promotionSetId [||]

        let promotionSet = { PromotionSetDto.Default with PromotionSetId = promotionSetId; TargetBranchId = targetBranchId }

        /// Gets promotion set needed by the test scenario.
        let getPromotionSet (_: Parameters.PromotionSet.GetPromotionSetParameters) =
            Task.FromResult(Ok(GraceReturnValue.Create promotionSet graceIds.CorrelationId))

        let policySnapshot = { PolicySnapshot.Default with PolicySnapshotId = PolicySnapshotId "snapshot-policy"; TargetBranchId = targetBranchId }

        /// Gets policy needed by the test scenario.
        let getPolicy (_: Parameters.Policy.GetPolicyParameters) = Task.FromResult(Ok(GraceReturnValue.Create (Some policySnapshot) graceIds.CorrelationId))

        let result =
            ReviewCommand.resolvePolicySnapshotIdWith getPromotionSet getPolicy parseResult graceIds promotionSetId
            |> Async.AwaitTask
            |> Async.RunSynchronously

        match result with
        | Ok snapshotId -> snapshotId |> should equal "snapshot-policy"
        | Error error -> Assert.Fail error.Error

    /// Verifies that candidate get rejects invalid candidate id.
    [<Test>]
    let ``candidate get rejects invalid candidate id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "candidate"
                                    "get"
                                    "--candidate"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that candidate required actions rejects invalid candidate id.
    [<Test>]
    let ``candidate required actions rejects invalid candidate id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "candidate"
                                    "required-actions"
                                    "--candidate"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that candidate gate rerun requires gate option.
    [<Test>]
    let ``candidate gate rerun requires gate option`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "candidate"
                                    "gate"
                                    "rerun"
                                    "--candidate"
                                    Guid.NewGuid().ToString() |]
            )

        Assert.That(parseResult.Errors.Count, Is.GreaterThan(0))
        /// Verifies that the CLI review scenario exits with the expected process status.
        let exitCode, _, standardError = invokeWithCapturedConsole parseResult
        exitCode |> should equal 1

        standardError
        |> should contain "Option '--gate' is required."

    /// Verifies that candidate parser normalizes guid candidate id.
    [<Test>]
    let ``candidate parser normalizes guid candidate id`` () =
        let candidateId = Guid.NewGuid()

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "candidate"
                                    "get"
                                    "--candidate"
                                    $"  {candidateId.ToString().ToUpperInvariant()}  " |]
            )

        let parsed = CandidateCommand.tryParseCandidateId (parseResult.GetValue("--candidate")) parseResult

        match parsed with
        | Ok canonical -> canonical |> should equal (candidateId.ToString())
        | Error error -> Assert.Fail error.Error

    /// Builds a deterministic report section for test scenarios fixture for the CLI review assertions.
    let private createReportSection (section: string) (title: string) (sourceState: string) (entries: (string * string list) list) =
        let reportSection = ReviewReportSection()
        reportSection.Section <- section
        reportSection.Title <- title
        reportSection.SourceState <- sourceState

        reportSection.Entries <-
            entries
            |> List.map (fun (key, values) ->
                let entry = ReviewReportEntry()
                entry.Key <- key
                entry.Values <- values
                entry)

        reportSection

    /// Builds a deterministic sample review report for test scenarios fixture for the CLI review assertions.
    let private createSampleReviewReport () =
        let report = ReviewReportResult()
        report.ReviewReportSchemaVersion <- ReviewReportSchema.Version
        report.SectionOrder <- ReviewReportSections.Ordered

        report.Sections <-
            [
                createReportSection
                    ReviewReportSections.BlockingReasonsAndNextActions
                    "Blocking reasons and next actions"
                    "Inferred"
                    [
                        "Blockers",
                        [
                            "High|review-notes-and-checkpoint|Review findings require resolution before candidate promotion can continue."
                        ]
                        "NextActions",
                        [
                            "grace review open --promotion-set 00000000-0000-0000-0000-000000000001"
                        ]
                    ]
                createReportSection
                    ReviewReportSections.CandidateAndPromotionSet
                    "Candidate and PromotionSet identity or status"
                    "Authoritative"
                    [
                        "CandidateId",
                        [
                            "00000000-0000-0000-0000-000000000001"
                        ]
                        "PromotionSetId",
                        [
                            "00000000-0000-0000-0000-000000000001"
                        ]
                    ]
                createReportSection
                    ReviewReportSections.QueueAndRequiredActions
                    "Queue state and required actions"
                    "Authoritative"
                    [
                        "QueueState", [ "Ready" ]
                        "RequiredActions",
                        [
                            "ResolveFindings"
                            "RetryComputation"
                        ]
                    ]
            ]

        report

    /// Verifies that review report export requires format and output file.
    [<Test>]
    let ``review report export requires format and output file`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "review"
                                    "report"
                                    "export"
                                    "--candidate"
                                    Guid.NewGuid().ToString() |]
            )

        Assert.That(parseResult.Errors.Count, Is.GreaterThan(0))
        /// Verifies that the CLI review scenario exits with the expected process status.
        let exitCode, _, standardError = invokeWithCapturedConsole parseResult
        exitCode |> should equal 1

        standardError
        |> should contain "Option '--format' is required."

        standardError
        |> should contain "Option '--output-file' is required."

    /// Verifies that review report json serialization includes schema version.
    [<Test>]
    let ``review report json serialization includes schema version`` () =
        let report = createSampleReviewReport ()
        let json = ReviewCommand.serializeReviewReportJson report
        Assert.That(json, Does.Contain("\"ReviewReportSchemaVersion\": \"1.0\""))

    /// Verifies that review report normalization enforces section order.
    [<Test>]
    let ``review report normalization enforces section order`` () =
        let report = createSampleReviewReport ()
        let normalized = ReviewCommand.normalizeReviewReportForOutput report

        normalized.Sections
        |> List.map (fun section -> section.Section)
        |> should
            equal
            [
                ReviewReportSections.CandidateAndPromotionSet
                ReviewReportSections.QueueAndRequiredActions
                ReviewReportSections.BlockingReasonsAndNextActions
            ]

    /// Verifies that review report markdown rendering is deterministic.
    [<Test>]
    let ``review report markdown rendering is deterministic`` () =
        let report = createSampleReviewReport ()
        let first = ReviewCommand.renderReviewReportMarkdown report
        let second = ReviewCommand.renderReviewReportMarkdown report
        first |> should equal second

    /// Verifies that both export formats keep the server's ranking, using values whose alphabetical order differs from it.
    [<Test>]
    let ``review report output keeps server value order`` () =
        let blockers =
            [
                "Medium|queue-and-required-actions|Target branch queue is paused."
                "Low|validation-and-gate-outcomes|Validation summary is unavailable for this candidate."
                "Low|blocking-reasons-and-next-actions|Review notes are not available for this candidate."
            ]

        let nextActions =
            [
                "grace queue resume --branch b"
                "grace promotion-set conflicts show --promotion-set p"
            ]

        let requiredActions =
            [
                "ResumeQueue"
                "ConfirmValidationSummary"
            ]

        let report = ReviewReportResult()

        report.Sections <-
            [
                createReportSection
                    ReviewReportSections.QueueAndRequiredActions
                    "Queue state and required actions"
                    "Authoritative"
                    [ "RequiredActions", requiredActions ]
                createReportSection
                    ReviewReportSections.BlockingReasonsAndNextActions
                    "Blocking reasons and next actions"
                    "Inferred"
                    [
                        "Blockers", blockers
                        "NextActions", nextActions
                    ]
            ]

        let expected = requiredActions @ blockers @ nextActions

        let markdownValues =
            (ReviewCommand.renderReviewReportMarkdown report)
                .Split('\n')
            |> Array.filter (fun line -> line.StartsWith("  - ", StringComparison.Ordinal))
            |> Array.map (fun line -> line.Substring(4).TrimEnd())
            |> Array.toList

        markdownValues |> should equal expected

        let exported = Utilities.deserialize<ReviewReportResult> (ReviewCommand.serializeReviewReportJson report)

        exported.Sections
        |> List.collect (fun section -> section.Entries)
        |> List.collect (fun entry -> entry.Values)
        |> should equal expected

    /// Verifies that report show JSON contains the same report as the JSON export when the server's sections and entries aren't sorted.
    [<Test>]
    let ``review report show json matches json export`` () =
        let report = createSampleReviewReport ()

        let queueSection =
            createReportSection
                ReviewReportSections.QueueAndRequiredActions
                "Queue state and required actions"
                "Authoritative"
                [
                    "QueueState", [ "Paused" ]
                    "RunningPromotionSetId", [ "NotAvailable" ]
                    "RequiredActions",
                    [
                        "ResumeQueue"
                        "ConfirmValidationSummary"
                    ]
                ]

        queueSection.Diagnostics <-
            [
                "Second diagnostic"
                "First diagnostic"
            ]

        report.Sections <-
            queueSection
            :: (report.Sections
                |> List.filter (fun section ->
                    section.Section
                    <> ReviewReportSections.QueueAndRequiredActions))

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds [| "--output"
                           "Json"
                           "review"
                           "report"
                           "show"
                           "--candidate"
                           Guid.NewGuid().ToString() |]
            )

        use standardOutWriter = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(standardOutWriter)

            Ok(GraceReturnValue.Create report "corr-review")
            |> ReviewCommand.completeReportShow parseResult
            |> Common.renderOutput parseResult
            |> should equal 0
        finally
            Console.SetOut(originalOut)

        use shown = JsonDocument.Parse(standardOutWriter.ToString())
        use exported = JsonDocument.Parse(ReviewCommand.serializeReviewReportJson report)

        shown
            .RootElement
            .GetProperty("ReturnValue")
            .GetRawText()
        |> JsonNode.Parse
        |> fun node -> node.ToJsonString()
        |> should
            equal
            (JsonNode
                .Parse(exported.RootElement.GetRawText())
                .ToJsonString())
