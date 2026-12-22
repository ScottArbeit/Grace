namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.PromotionSet
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Groups promotion set command coverage for the CLI test project.
[<NonParallelizable>]
module PromotionSetCommandTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()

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

    /// Verifies that promotion set create rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set create rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "create"
                                    "--promotion-set"
                                    "not-a-guid"
                                    "--target-branch-id"
                                    (Guid.NewGuid().ToString()) |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set create rejects invalid target branch id.
    [<Test>]
    let ``promotion-set create rejects invalid target branch id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "create"
                                    "--target-branch-id"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set get rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set get rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "get"
                                    "--promotion-set"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set get events rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set get-events rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "get-events"
                                    "--promotion-set"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set update input promotions rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set update-input-promotions rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "update-input-promotions"
                                    "--promotion-set"
                                    "not-a-guid"
                                    "--promotion-pointers-file"
                                    "pointers.json" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set update input promotions rejects missing pointers file.
    [<Test>]
    let ``promotion-set update-input-promotions rejects missing pointers file`` () =
        let missingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.json")

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "update-input-promotions"
                                    "--promotion-set"
                                    (Guid.NewGuid().ToString())
                                    "--promotion-pointers-file"
                                    missingFile |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set update input promotions rejects malformed pointers file.
    [<Test>]
    let ``promotion-set update-input-promotions rejects malformed pointers file`` () =
        let tempFile = Path.GetTempFileName()

        try
            File.WriteAllText(tempFile, "this is not json")

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    withIdsAndSilent [| "promotion-set"
                                        "update-input-promotions"
                                        "--promotion-set"
                                        (Guid.NewGuid().ToString())
                                        "--promotion-pointers-file"
                                        tempFile |]
                )

            let exitCode = parseResult.Invoke()
            exitCode |> should equal -1
        finally
            if File.Exists tempFile then File.Delete tempFile

    /// Verifies that promotion set recompute rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set recompute rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "recompute"
                                    "--promotion-set"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set apply rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set apply rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "apply"
                                    "--promotion-set"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set delete rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set delete rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "delete"
                                    "--promotion-set"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set conflicts show rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set conflicts show rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "conflicts"
                                    "show"
                                    "--promotion-set"
                                    "not-a-guid" |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set conflicts resolve rejects invalid step id.
    [<Test>]
    let ``promotion-set conflicts resolve rejects invalid step id`` () =
        let tempFile = Path.GetTempFileName()

        try
            File.WriteAllText(tempFile, "[]")

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    withIdsAndSilent [| "promotion-set"
                                        "conflicts"
                                        "resolve"
                                        "--promotion-set"
                                        (Guid.NewGuid().ToString())
                                        "--step"
                                        "not-a-guid"
                                        "--blocked-correlation-id"
                                        "blocked"
                                        "--decisions-file"
                                        tempFile |]
                )

            let exitCode = parseResult.Invoke()
            exitCode |> should equal -1
        finally
            if File.Exists tempFile then File.Delete tempFile

    /// Verifies that promotion set conflicts resolve rejects missing decisions file.
    [<Test>]
    let ``promotion-set conflicts resolve rejects missing decisions file`` () =
        let missingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.json")

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent [| "promotion-set"
                                    "conflicts"
                                    "resolve"
                                    "--promotion-set"
                                    (Guid.NewGuid().ToString())
                                    "--step"
                                    (Guid.NewGuid().ToString())
                                    "--blocked-correlation-id"
                                    "blocked"
                                    "--decisions-file"
                                    missingFile |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set conflicts resolve rejects malformed decisions file.
    [<Test>]
    let ``promotion-set conflicts resolve rejects malformed decisions file`` () =
        let tempFile = Path.GetTempFileName()

        try
            File.WriteAllText(tempFile, "this is not json")

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    withIdsAndSilent [| "promotion-set"
                                        "conflicts"
                                        "resolve"
                                        "--promotion-set"
                                        (Guid.NewGuid().ToString())
                                        "--step"
                                        (Guid.NewGuid().ToString())
                                        "--blocked-correlation-id"
                                        "blocked"
                                        "--decisions-file"
                                        tempFile |]
                )

            let exitCode = parseResult.Invoke()
            exitCode |> should equal -1
        finally
            if File.Exists tempFile then File.Delete tempFile

    /// Sets ansi console output needed by the conflicts show scenarios.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Runs conflicts show against a supplied PromotionSet and returns exit code, output, and artifact lookup count.
    let private runConflictsShow (outputFormat: string) (promotionSet: PromotionSetDto) =
        let mutable artifactLookups = 0

        let getPromotionSet _ _ _ = Task.FromResult(Ok(GraceReturnValue.Create promotionSet "corr"))

        let getArtifactDownloadUri _ (artifactId: ArtifactId) =
            artifactLookups <- artifactLookups + 1

            Task.FromResult(
                Ok(GraceReturnValue.Create { ArtifactId = artifactId; DownloadUri = UriWithSharedAccessSignature "https://example.invalid/report" } "corr")
            )

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds [| "promotion-set"
                           "conflicts"
                           "show"
                           "--promotion-set"
                           promotionSet.PromotionSetId.ToString()
                           "--output"
                           outputFormat |]
            )

        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            // Keep identifiers on one line so table cells can be matched.
            AnsiConsole.Console.Profile.Width <- 400

            let exitCode =
                (PromotionSetCommand.showConflictsWith getPromotionSet getArtifactDownloadUri parseResult)
                    .GetAwaiter()
                    .GetResult()

            exitCode, writer.ToString(), artifactLookups
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

    /// A continuation must use the first block even when the step and computation counter repeat.
    [<Test>]
    let ``conflicts show all follows the saved block and returns every path as JSON`` () =
        let id, step = Guid.NewGuid(), Guid.NewGuid()
        let dto = { PromotionSetDto.Default with PromotionSetId = id; Status = PromotionSetStatus.Blocked }
        let calls = ResizeArray<ConflictInspectionRequest>()

        let read _ _ (request: ConflictInspectionRequest) =
            calls.Add request

            let entry =
                {
                    RelativePath = string request.Offset
                    Kind = "modify/modify"
                    IsBinary = Some true
                    BaseSha256 = Option.None
                    AccumulatedSha256 = Option.None
                    IncomingSha256 = Option.None
                    Proposed = Option.None
                    Accepted = Option.None
                    Analysis = Option.None
                }

            let page =
                {
                    PromotionSetId = id
                    StepId = step
                    Order = 3
                    BlockedCorrelationId = "blocked"
                    Reason = "binary"
                    ReportStatus = "Not saved"
                    TotalCount = 2
                    AvailableCount = 2
                    ReturnedCount = 1
                    Complete = true
                    NextOffset = (if request.Offset = 0 then Some 1 else Option.None)
                    Recovery = Option.None
                    Entries = [ entry ]
                }

            Task.FromResult(
                Ok(
                    (GraceReturnValue.Create dto "corr")
                        .enhance ("ConflictInspection", JsonSerializer.SerializeToElement(page, Grace.Shared.Constants.JsonSerializerOptions))
                )
            )

        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds [| "promotion-set"
                           "conflicts"
                           "show"
                           "--promotion-set"
                           string id
                           "--all"
                           "--output"
                           "Json" |]
            )

        use writer = new StringWriter()
        let original = Console.Out

        try
            Console.SetOut writer
            setAnsiConsoleOutput writer

            let code =
                PromotionSetCommand.showConflictsWith read (fun _ _ -> failwith "unexpected Artifact lookup") parsed
                |> Async.AwaitTask
                |> Async.RunSynchronously

            Assert.That(code, Is.Zero)
            Assert.That(calls.Count, Is.EqualTo 2)
            Assert.That(calls[1].BlockedCorrelationId, Is.EqualTo "blocked")
            use json = JsonDocument.Parse(writer.ToString())

            let page =
                json
                    .RootElement
                    .GetProperty("ReturnValue")
                    .GetProperty("ConflictInspection")

            Assert.That(page.GetProperty("Entries").GetArrayLength(), Is.EqualTo 2)
        finally
            Console.SetOut original
            setAnsiConsoleOutput original

    /// Builds a step with the supplied conflict state.
    let private step order conflictStatus artifactId =
        {
            StepId = Guid.NewGuid()
            Order = order
            OriginalPromotion = { BranchId = Guid.NewGuid(); ReferenceId = Guid.NewGuid(); DirectoryVersionId = Guid.NewGuid() }
            OriginalBasePromotionReferenceId = Guid.NewGuid()
            OriginalBaseDirectoryVersionId = Guid.NewGuid()
            ComputedAgainstBaseDirectoryVersionId = Guid.NewGuid()
            AppliedDirectoryVersionId = Guid.NewGuid()
            ConflictSummaryArtifactId = artifactId
            ConflictStatus = conflictStatus
        }

    /// Builds a blocked PromotionSet whose saved steps carry no conflict rows, as the first blocked computation leaves it.
    let private blockedPromotionSet (reason: string option) =
        { PromotionSetDto.Default with
            PromotionSetId = Guid.NewGuid()
            Steps =
                [
                    step 0 StepConflictStatus.NoConflicts Option.None
                    step 1 StepConflictStatus.NoConflicts Option.None
                ]
            Status = PromotionSetStatus.Blocked
            StepsComputationStatus = StepsComputationStatus.ComputeFailed
            StepsComputationAttempt = 0
            StepsComputationError = reason
        }

    /// Verifies that a blocked PromotionSet shows its escaped blocking reason instead of claiming no conflicts.
    [<Test>]
    let ``conflicts show explains a blocked PromotionSet instead of reporting no conflicts`` () =
        let reason = $"Conflict detected at step {Guid.NewGuid()}, and repository policy is [NoConflicts]."
        let exitCode, output, artifactLookups = runConflictsShow "Normal" (blockedPromotionSet (Option.Some reason))

        exitCode |> should equal 0
        output |> should contain reason

        output
        |> should not' (contain "No conflicts found on the current PromotionSet steps.")

        artifactLookups |> should equal 0

    /// Verifies that a blocked PromotionSet without a recorded reason says the details are unavailable.
    [<Test>]
    let ``conflicts show says blocking details are unavailable when no reason is recorded`` () =
        let exitCode, output, artifactLookups = runConflictsShow "Normal" (blockedPromotionSet Option.None)

        exitCode |> should equal 0
        output |> should contain "details are unavailable"

        output
        |> should not' (contain "No conflicts found on the current PromotionSet steps.")

        artifactLookups |> should equal 0

    /// Verifies that conflict rows shown for a blocked PromotionSet carry a warning that they may be stale.
    [<Test>]
    let ``conflicts show warns that rows for a blocked PromotionSet may not match the blocking computation`` () =
        let artifactId = Guid.NewGuid()

        let promotionSet =
            { blockedPromotionSet (Option.Some "Binary file conflicts require manual override and cannot be auto-merged.") with
                Steps =
                    [
                        step 0 StepConflictStatus.NoConflicts Option.None
                        step 1 StepConflictStatus.BlockedPendingReview (Option.Some artifactId)
                    ]
                StepsComputationAttempt = 1
            }

        let exitCode, output, artifactLookups = runConflictsShow "Normal" promotionSet

        exitCode |> should equal 0
        output |> should contain (artifactId.ToString())

        output
        |> should contain "may not match the computation that blocked"

        artifactLookups |> should equal 1

    /// Verifies that a computed PromotionSet without conflicts keeps the existing no-conflicts message.
    [<Test>]
    let ``conflicts show keeps the no-conflicts message for a computed PromotionSet`` () =
        let promotionSet =
            { PromotionSetDto.Default with
                PromotionSetId = Guid.NewGuid()
                Steps =
                    [
                        step 0 StepConflictStatus.NoConflicts Option.None
                    ]
                Status = PromotionSetStatus.Ready
                StepsComputationStatus = StepsComputationStatus.Computed
                StepsComputationAttempt = 1
            }

        let exitCode, output, artifactLookups = runConflictsShow "Normal" promotionSet

        exitCode |> should equal 0

        output
        |> should contain "No conflicts found on the current PromotionSet steps."

        output |> should not' (contain "blocked")
        artifactLookups |> should equal 0

    /// Verifies that JSON output for a blocked PromotionSet keeps its existing shape and adds no console text.
    [<Test>]
    let ``conflicts show keeps the JSON result shape for a blocked PromotionSet`` () =
        let reason = "Conflict detected at step 1, and repository policy is NoConflicts."
        let promotionSet = blockedPromotionSet (Option.Some reason)
        let exitCode, output, artifactLookups = runConflictsShow "Json" promotionSet

        exitCode |> should equal 0
        artifactLookups |> should equal 0
        output |> should not' (contain reason)

        use document = JsonDocument.Parse(output)

        let returnValue = document.RootElement.GetProperty("ReturnValue")

        returnValue.EnumerateObject()
        |> Seq.map (fun property -> property.Name)
        |> Seq.toList
        |> should
            equal
            [
                "PromotionSetId"
                "Status"
                "StepsComputationStatus"
                "StepsComputationAttempt"
                "ConflictedSteps"
            ]

        returnValue.GetProperty("Status").GetString()
        |> should equal "Blocked"

        returnValue
            .GetProperty("ConflictedSteps")
            .GetArrayLength()
        |> should equal 0
