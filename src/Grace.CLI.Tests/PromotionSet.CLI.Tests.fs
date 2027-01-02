namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Artifact
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.PromotionSet
open Grace.Types.Queue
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
    let private withIdsAndSilent (args: string array) = args |> Array.append [| "--output"; "Silent" |] |> withIds

    /// Verifies that promotion set create rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set create rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent
                    [|
                        "promotion-set"
                        "create"
                        "--promotion-set"
                        "not-a-guid"
                        "--target-branch-id"
                        (Guid.NewGuid().ToString())
                    |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set create rejects invalid target branch id.
    [<Test>]
    let ``promotion-set create rejects invalid target branch id`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent [| "promotion-set"; "create"; "--target-branch-id"; "not-a-guid" |])

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set get rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set get rejects invalid promotion set id`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent [| "promotion-set"; "get"; "--promotion-set"; "not-a-guid" |])

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set get events rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set get-events rejects invalid promotion set id`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent [| "promotion-set"; "get-events"; "--promotion-set"; "not-a-guid" |])

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set update input promotions rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set update-input-promotions rejects invalid promotion set id`` () =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent
                    [|
                        "promotion-set"
                        "update-input-promotions"
                        "--promotion-set"
                        "not-a-guid"
                        "--promotion-pointers-file"
                        "pointers.json"
                    |]
            )

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set update input promotions rejects missing pointers file.
    [<Test>]
    let ``promotion-set update-input-promotions rejects missing pointers file`` () =
        let missingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.json")

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent
                    [|
                        "promotion-set"
                        "update-input-promotions"
                        "--promotion-set"
                        (Guid.NewGuid().ToString())
                        "--promotion-pointers-file"
                        missingFile
                    |]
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
                    withIdsAndSilent
                        [|
                            "promotion-set"
                            "update-input-promotions"
                            "--promotion-set"
                            (Guid.NewGuid().ToString())
                            "--promotion-pointers-file"
                            tempFile
                        |]
                )

            let exitCode = parseResult.Invoke()
            exitCode |> should equal -1
        finally
            if File.Exists tempFile then
                File.Delete tempFile

    /// Verifies that promotion set recompute rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set recompute rejects invalid promotion set id`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent [| "promotion-set"; "recompute"; "--promotion-set"; "not-a-guid" |])

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set apply rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set apply rejects invalid promotion set id`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent [| "promotion-set"; "apply"; "--promotion-set"; "not-a-guid" |])

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set delete rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set delete rejects invalid promotion set id`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent [| "promotion-set"; "delete"; "--promotion-set"; "not-a-guid" |])

        let exitCode = parseResult.Invoke()
        exitCode |> should equal -1

    /// Verifies that promotion set conflicts show rejects invalid promotion set id.
    [<Test>]
    let ``promotion-set conflicts show rejects invalid promotion set id`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIdsAndSilent [| "promotion-set"; "conflicts"; "show"; "--promotion-set"; "not-a-guid" |])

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
                    withIdsAndSilent
                        [|
                            "promotion-set"
                            "conflicts"
                            "resolve"
                            "--promotion-set"
                            (Guid.NewGuid().ToString())
                            "--step"
                            "not-a-guid"
                            "--blocked-correlation-id"
                            "blocked"
                            "--decisions-file"
                            tempFile
                        |]
                )

            let exitCode = parseResult.Invoke()
            exitCode |> should equal -1
        finally
            if File.Exists tempFile then
                File.Delete tempFile

    /// Verifies that promotion set conflicts resolve rejects missing decisions file.
    [<Test>]
    let ``promotion-set conflicts resolve rejects missing decisions file`` () =
        let missingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.json")

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIdsAndSilent
                    [|
                        "promotion-set"
                        "conflicts"
                        "resolve"
                        "--promotion-set"
                        (Guid.NewGuid().ToString())
                        "--step"
                        (Guid.NewGuid().ToString())
                        "--blocked-correlation-id"
                        "blocked"
                        "--decisions-file"
                        missingFile
                    |]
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
                    withIdsAndSilent
                        [|
                            "promotion-set"
                            "conflicts"
                            "resolve"
                            "--promotion-set"
                            (Guid.NewGuid().ToString())
                            "--step"
                            (Guid.NewGuid().ToString())
                            "--blocked-correlation-id"
                            "blocked"
                            "--decisions-file"
                            tempFile
                        |]
                )

            let exitCode = parseResult.Invoke()
            exitCode |> should equal -1
        finally
            if File.Exists tempFile then
                File.Delete tempFile

    /// Runs the action in a temporary connected working directory with the supplied current Branch.
    let private withCurrentBranch (branchId: BranchId) (action: unit -> unit) =
        let tempDir = Path.Combine(Path.GetTempPath(), $"grace-promotion-set-tests-{Guid.NewGuid():N}")
        let graceDir = Path.Combine(tempDir, Constants.GraceConfigDirectory)
        let originalDir = Environment.CurrentDirectory
        Directory.CreateDirectory(graceDir) |> ignore

        try
            GraceConfiguration(
                OwnerId = ownerId,
                OrganizationId = organizationId,
                RepositoryId = repositoryId,
                RepositoryName = "current-repository",
                BranchId = branchId,
                BranchName = "current-branch"
            )
            |> saveConfigFile (Path.Combine(graceDir, Constants.GraceConfigFileName))

            Environment.CurrentDirectory <- tempDir
            resetConfiguration ()
            action ()
        finally
            Environment.CurrentDirectory <- originalDir
            resetConfiguration ()
            Directory.Delete(tempDir, true)

    /// Runs list with fake services and returns its result, the queue requests, and the Branch lookups.
    let private runList (args: string array) =
        let queueRequests = ResizeArray<Parameters.Queue.QueueStatusParameters>()
        let branchLookups = ResizeArray<Parameters.Branch.GetBranchParameters>()
        let namedBranchId = Guid.Parse("11111111-1111-1111-1111-111111111111")

        /// Finds every named Branch under one fixed ID.
        let getBranch parameters =
            branchLookups.Add parameters
            Task.FromResult(Ok(GraceReturnValue.Create { BranchDto.Default with BranchId = namedBranchId } "corr"))

        /// Returns a queue that holds one PromotionSet whose ID is the requested Branch ID.
        let getQueueStatus (parameters: Parameters.Queue.QueueStatusParameters) =
            queueRequests.Add parameters
            let branchId = Guid.Parse parameters.TargetBranchId
            Task.FromResult(Ok(GraceReturnValue.Create { PromotionQueue.Default with TargetBranchId = branchId; PromotionSetIds = [ branchId ] } "corr"))

        /// Returns the requested PromotionSet.
        let getPromotionSet (parameters: Parameters.PromotionSet.GetPromotionSetParameters) =
            Task.FromResult(Ok(GraceReturnValue.Create { PromotionSetDto.Default with PromotionSetId = Guid.Parse parameters.PromotionSetId } "corr"))

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(Array.append [| "promotion-set"; "list"; "--output"; "Silent"; "--correlation-id"; "corr" |] args)

        parseResult.Errors.Count |> should equal 0

        let result = (PromotionSetCommand.listPromotionSetsWith getBranch getQueueStatus getPromotionSet parseResult).GetAwaiter().GetResult()

        result, List.ofSeq queueRequests, List.ofSeq branchLookups

    /// Requires a refusal that asks for --branch before anything is sent.
    let private assertBranchRequired (args: string array) =
        match runList args with
        | Error error, [], [] ->
            error.Error |> should contain "A Branch is required"

            error.Error |> should contain "--branch"
        | result -> Assert.Fail($"Expected a request for --branch before any service call, but got {result}.")

    /// Omitting --branch must send the same requests and return the same PromotionSets as naming the current Branch.
    [<Test>]
    let ``promotion-set list defaults to the current Branch`` () =
        let currentBranchId = Guid.NewGuid()

        withCurrentBranch currentBranchId (fun () ->
            for repository in [ [||]; [| "--repository-id"; string repositoryId |] ] do
                match runList repository, runList (Array.append repository [| "--branch"; string currentBranchId |]) with
                | (Ok omitted, [ omittedRequest ], []), (Ok explicitBranch, [ explicitRequest ], []) ->
                    omittedRequest.TargetBranchId |> should equal (string currentBranchId)

                    omittedRequest.RepositoryId |> should equal (string repositoryId)

                    serialize omittedRequest |> should equal (serialize explicitRequest)

                    serialize omitted.ReturnValue
                    |> should equal (serialize explicitBranch.ReturnValue)
                | results -> Assert.Fail($"Expected both lists to succeed, but got {results}."))

    /// A Branch ID or name on the command line still wins over the current Branch, in any Repository.
    [<Test>]
    let ``promotion-set list keeps an explicit Branch ID or name`` () =
        withCurrentBranch (Guid.NewGuid()) (fun () ->
            let otherRepositoryId = string (Guid.NewGuid())
            let explicitBranchId = string (Guid.NewGuid())

            match runList [| "--repository-id"; otherRepositoryId; "--branch"; explicitBranchId |] with
            | Ok _, [ request ], [] ->
                request.TargetBranchId |> should equal explicitBranchId

                request.RepositoryId |> should equal otherRepositoryId
            | result -> Assert.Fail($"Expected the explicit Branch ID to be used without a lookup, but got {result}.")

            match runList [| "--repository-id"; otherRepositoryId; "--branch"; "release" |] with
            | Ok _, [ request ], [ lookup ] ->
                lookup.BranchName |> should equal "release"

                lookup.RepositoryId |> should equal otherRepositoryId

                request.TargetBranchId |> should equal "11111111-1111-1111-1111-111111111111"
            | result -> Assert.Fail($"Expected the Branch name to be looked up, but got {result}."))

    /// The current Branch belongs only to the current RepositoryId, and a name alone can't show that the ID matches.
    [<Test>]
    let ``promotion-set list requires a Branch when the Repository is not known to be current`` () =
        withCurrentBranch (Guid.NewGuid()) (fun () ->
            assertBranchRequired [| "--repository-id"; string (Guid.NewGuid()) |]

            assertBranchRequired [| "--repository-name"; "other-repository" |])

    /// A connected working directory without a Branch has no default to use.
    [<Test>]
    let ``promotion-set list requires a Branch when none is configured`` () = withCurrentBranch Guid.Empty (fun () -> assertBranchRequired [||])

    /// The help must say what happens when --branch is omitted.
    [<Test>]
    let ``promotion-set list help documents the current Branch default`` () =
        let command = GraceCommand.fullRootCommand.Value.Parse([| "promotion-set"; "list" |]).CommandResult.Command

        let branchOption = command.Options |> Seq.find (fun option -> option.Name = "--branch")

        branchOption.Description |> should contain "[default: current branch]"

    /// Sets ansi console output needed by the conflicts show scenarios.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Runs conflicts show against a supplied PromotionSet and returns exit code, output, and artifact lookup count.
    /// `stepsOutOfDate` is the server's answer. The SDK delivers it as a JsonElement.
    let private runConflictsShowWith (stepsOutOfDate: bool option) (outputFormat: string) (promotionSet: PromotionSetDto) =
        let mutable artifactLookups = 0

        let getPromotionSet _ _ _ =
            let response = GraceReturnValue.Create promotionSet "corr"

            stepsOutOfDate
            |> Option.iter (fun value ->
                response.enhance ("StepsOutOfDate", JsonSerializer.SerializeToElement value)
                |> ignore)

            Task.FromResult(Ok response)

        let getArtifactDownloadUri _ (artifactId: ArtifactId) =
            artifactLookups <- artifactLookups + 1

            Task.FromResult(
                Ok(GraceReturnValue.Create { ArtifactId = artifactId; DownloadUri = UriWithSharedAccessSignature "https://example.invalid/report" } "corr")
            )

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds
                    [|
                        "promotion-set"
                        "conflicts"
                        "show"
                        "--promotion-set"
                        promotionSet.PromotionSetId.ToString()
                        "--output"
                        outputFormat
                    |]
            )

        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            // Keep identifiers on one line so table cells can be matched.
            AnsiConsole.Console.Profile.Width <- 400

            let exitCode = (PromotionSetCommand.showConflictsWith getPromotionSet getArtifactDownloadUri parseResult).GetAwaiter().GetResult()

            exitCode, writer.ToString(), artifactLookups
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

    /// Runs conflicts show for a PromotionSet whose steps are current.
    let private runConflictsShow = runConflictsShowWith (Some false)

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

    /// A complete path list can come from reconstruction even when the report cannot be read.
    [<TestCase("Not saved"); TestCase("Unavailable"); TestCase("Available")>]
    let ``conflicts show all preserves the blocked step and report status across pages`` (status: string) =
        let blocked = blockedPromotionSet (Some "binary")
        let last = step 2 StepConflictStatus.NoConflicts Option.None
        let dto = { blocked with Steps = blocked.Steps @ [ last ] }
        let id = dto.PromotionSetId
        let calls = ResizeArray<ConflictInspectionRequest>()

        let read _ _ (request: ConflictInspectionRequest) =
            calls.Add request

            let entry =
                {
                    RelativePath = string request.Offset
                    Kind = "modify/modify"
                    IsBinary = Some true
                    BaseSha256 = Option.None
                    AccumulatedPath = Some "src/b.fs"
                    IncomingPath = if request.Offset = 0 then Some "Src/b.fs" else Option.None
                    AccumulatedSha256 = Option.None
                    IncomingSha256 = Option.None
                    Proposed = Option.None
                    Accepted = Option.None
                    Analysis = Option.None
                }

            let page =
                {
                    PromotionSetId = id
                    StepId = last.StepId
                    Order = 3
                    BlockedCorrelationId = "blocked"
                    Reason = "binary"
                    ReportStatus = status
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
                        .enhance("ConflictInspection", JsonSerializer.SerializeToElement(page, Grace.Shared.Constants.JsonSerializerOptions))
                )
            )

        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds
                    [|
                        "promotion-set"
                        "conflicts"
                        "show"
                        "--promotion-set"
                        string id
                        "--all"
                        "--output"
                        "Json"
                    |]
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

            let page = json.RootElement.GetProperty("ReturnValue").GetProperty("ConflictInspection")

            Assert.That(page.GetProperty("ReportStatus").GetString(), Is.EqualTo status)
            Assert.That(page.GetProperty("StepId").GetGuid(), Is.EqualTo last.StepId)
            Assert.That(page.GetProperty("Order").GetInt32(), Is.EqualTo 3)
            Assert.That(page.GetProperty("Entries").GetArrayLength(), Is.EqualTo 2)
            let first = page.GetProperty("Entries")[0]
            Assert.That(first.GetProperty("AccumulatedPath").GetString(), Is.EqualTo "src/b.fs")
            Assert.That(first.GetProperty("IncomingPath").GetString(), Is.EqualTo "Src/b.fs")

            let textRequest =
                GraceCommand.fullRootCommand.Value.Parse(
                    withIds
                        [|
                            "promotion-set"
                            "conflicts"
                            "show"
                            "--promotion-set"
                            string id
                            "--all"
                        |]
                )

            writer.GetStringBuilder().Clear() |> ignore

            let textCode =
                PromotionSetCommand.showConflictsWith read (fun _ _ -> failwith "unexpected Artifact lookup") textRequest
                |> Async.AwaitTask
                |> Async.RunSynchronously

            Assert.That(textCode, Is.Zero)
            Assert.That(writer.ToString(), Does.Contain($"Step 3 of 3 ({last.StepId})"))
            Assert.That(writer.ToString(), Does.Contain($"Conflict report {status}."))
            Assert.That(writer.ToString(), Does.Contain("Accumulated  src/b.fs"))
            Assert.That(writer.ToString(), Does.Contain("Incoming     Src/b.fs"))
            Assert.That(writer.ToString(), Does.Contain("Incoming     (absent)"))
        finally
            Console.SetOut original
            setAnsiConsoleOutput original

    /// A reviewer must be able to distinguish an unrepresentable character from a literal question mark.
    [<Test>]
    let ``proposal preview escapes only text the console cannot display safely`` () =
        let text = "λ\r\n?"
        let label, preview = PromotionSetCommand.proposalPreview Text.Encoding.ASCII text
        Assert.That(label, Does.Contain "JSON")
        Assert.That(JsonSerializer.Deserialize<string>(preview), Is.EqualTo text)
        Assert.That(preview |> Seq.forall Char.IsAscii, Is.True)
        Assert.That(PromotionSetCommand.proposalPreview Text.Encoding.UTF8 text, Is.EqualTo(("Proposed text:", text)))
        Assert.That(PromotionSetCommand.proposalPreview Text.Encoding.ASCII "?", Is.EqualTo(("Proposed text:", "?")))

    /// Single-path inspection shows the saved proposal without interpreting file text as markup.
    [<Test>]
    let ``conflicts show distinguishes text empty file deletion and missing proposal`` () =
        let id = Guid.NewGuid()
        let dto = { PromotionSetDto.Default with PromotionSetId = id; Status = PromotionSetStatus.Blocked }

        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                withIds
                    [|
                        "promotion-set"
                        "conflicts"
                        "show"
                        "--promotion-set"
                        string id
                        "--path"
                        "a"
                    |]
            )

        for proposal, expected in
            [
                Some(ConflictProposal.Text "[green]reviewed"), "[green]reviewed"
                Some(ConflictProposal.Text ""), "keep an empty file"
                Some ConflictProposal.Delete, "delete this file"
                Option.None, "No saved proposal"
            ] do
            let read _ _ (request: ConflictInspectionRequest) =
                Assert.That(request.Path, Is.EqualTo "a")

                let outcome =
                    {
                        ModelResolution = "reason"
                        Confidence = 0.1
                        Accepted = Option.None
                        Proposal = System.Text.Json.Serialization.Skippable.ofOption proposal
                    }

                let analysis =
                    { FilePath = "a"; OriginalHunks = []; ProposedResolution = Some outcome; ResolutionMethod = ConflictResolutionMethod.ModelSuggested }

                let entry =
                    {
                        RelativePath = "a"
                        Kind = "modify/modify"
                        IsBinary = Some false
                        BaseSha256 = Option.None
                        AccumulatedPath = Option.None
                        IncomingPath = Option.None
                        AccumulatedSha256 = Option.None
                        IncomingSha256 = Option.None
                        Proposed = Some proposal.IsSome
                        Accepted = Option.None
                        Analysis = Some analysis
                    }

                let page =
                    {
                        PromotionSetId = id
                        StepId = Guid.NewGuid()
                        Order = 1
                        BlockedCorrelationId = "blocked"
                        Reason = "review"
                        ReportStatus = "Available"
                        TotalCount = 1
                        AvailableCount = 1
                        ReturnedCount = 1
                        Complete = true
                        NextOffset = Option.None
                        Recovery = Option.None
                        Entries = [ entry ]
                    }

                Task.FromResult(
                    Ok(
                        (GraceReturnValue.Create dto "corr")
                            .enhance("ConflictInspection", JsonSerializer.SerializeToElement(page, Grace.Shared.Constants.JsonSerializerOptions))
                    )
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
                Assert.That(writer.ToString(), Does.Contain expected)
            finally
                Console.SetOut original
                setAnsiConsoleOutput original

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

        output |> should contain "may not match the computation that blocked"

        artifactLookups |> should equal 1

    /// Verifies that a computed PromotionSet without conflicts keeps the existing no-conflicts message.
    [<Test>]
    let ``conflicts show keeps the no-conflicts message for a computed PromotionSet`` () =
        let promotionSet =
            { PromotionSetDto.Default with
                PromotionSetId = Guid.NewGuid()
                Steps = [ step 0 StepConflictStatus.NoConflicts Option.None ]
                Status = PromotionSetStatus.Ready
                StepsComputationStatus = StepsComputationStatus.Computed
                StepsComputationAttempt = 1
            }

        let exitCode, output, artifactLookups = runConflictsShow "Normal" promotionSet

        exitCode |> should equal 0

        output |> should contain "No conflicts found on the current PromotionSet steps."

        output |> should not' (contain "blocked")
        artifactLookups |> should equal 0

    /// A computed PromotionSet with one step and no conflicts.
    let private computedPromotionSet =
        { PromotionSetDto.Default with
            PromotionSetId = Guid.NewGuid()
            Steps = [ step 0 StepConflictStatus.NoConflicts Option.None ]
            StepsComputationStatus = StepsComputationStatus.Computed
            StepsComputationAttempt = 1
        }

    /// Out-of-date or unchecked steps must not be described as current.
    [<TestCase(true, "These steps are out of date.")>]
    [<TestCase(false, "Grace couldn't check whether these steps are out of date.")>]
    let ``conflicts show does not call steps current when they are out of date or unchecked`` (isOutOfDate: bool, expected: string) =
        let answer = if isOutOfDate then Some true else Option.None
        let exitCode, output, _ = runConflictsShowWith answer "Normal" computedPromotionSet
        exitCode |> should equal 0
        output |> should contain expected
        output |> should contain "No conflicts found on the saved PromotionSet steps."
        output |> should not' (contain "on the current PromotionSet steps")

    /// A failed computation leaves the earlier steps in place, so only an answer from the server makes them current.
    [<Test>]
    let ``conflicts show calls steps saved after a failed computation`` () =
        let failed = { computedPromotionSet with Status = PromotionSetStatus.Failed; StepsComputationStatus = StepsComputationStatus.ComputeFailed }
        let exitCode, output, _ = runConflictsShowWith Option.None "Normal" failed
        exitCode |> should equal 0
        output |> should contain "No conflicts found on the saved PromotionSet steps."

    /// The list marks only the sets that are out of date, and its result stays the same.
    [<Test>]
    let ``promotion-set list marks out-of-date sets in the table only`` () =
        let items =
            [ Some true; Some false; Option.None ]
            |> List.map (fun answer -> { computedPromotionSet with PromotionSetId = Guid.NewGuid(); Status = PromotionSetStatus.Ready }, answer)

        let queue = { PromotionQueue.Default with TargetBranchId = Guid.NewGuid(); PromotionSetIds = items |> List.map (fun (set, _) -> set.PromotionSetId) }

        /// Returns each PromotionSet with the server's answer.
        let getPromotionSet (parameters: Parameters.PromotionSet.GetPromotionSetParameters) =
            let set, answer =
                items
                |> List.find (fun (set, _) -> string set.PromotionSetId = parameters.PromotionSetId)

            let response = GraceReturnValue.Create set "corr"

            answer
            |> Option.iter (fun value ->
                response.enhance ("StepsOutOfDate", JsonSerializer.SerializeToElement value)
                |> ignore)

            Task.FromResult(Ok response)

        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIds [| "promotion-set"; "list"; "--branch"; string queue.TargetBranchId |])

        use writer = new StringWriter()
        let originalOut = Console.Out

        let result =
            try
                setAnsiConsoleOutput writer
                AnsiConsole.Console.Profile.Width <- 400

                (PromotionSetCommand.listPromotionSetsWith
                    (fun _ -> failwith "unexpected Branch lookup")
                    (fun _ -> Task.FromResult(Ok(GraceReturnValue.Create queue "corr")))
                    getPromotionSet
                    parseResult)
                    .GetAwaiter()
                    .GetResult()
            finally
                setAnsiConsoleOutput originalOut

        match result with
        | Error error -> Assert.Fail error.Error
        | Ok value ->
            let expected: (PromotionSetDto * Grace.Types.Webhooks.PromotionSetApprovalSummary option) list =
                items |> List.map (fun (set, _) -> set, Option.None)

            serialize value.ReturnValue |> should equal (serialize expected)
            value.Properties.Count |> should equal 0

        let lines = writer.ToString().Split('\n')

        for set, answer in items do
            let row = lines |> Array.find (fun line -> line.Contains(string set.PromotionSetId))

            Assert.That(row.Contains "Ready (out of date)", Is.EqualTo((answer = Some true)), row)

    /// promotion-set get says when the computed steps can't be trusted as current, and stays quiet otherwise.
    [<Test>]
    let ``promotion-set get warns about out-of-date and unchecked steps only`` () =
        let applied = { computedPromotionSet with Status = PromotionSetStatus.Succeeded }

        for promotionSet, answer, expected in
            [
                computedPromotionSet, Some true, Some "These steps are out of date."
                computedPromotionSet, Option.None, Some "Grace couldn't check whether these steps are out of date."
                computedPromotionSet, Some false, Option.None
                applied, Option.None, Option.None
            ] do
            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    withIds
                        [|
                            "promotion-set"
                            "get"
                            "--promotion-set"
                            string promotionSet.PromotionSetId
                        |]
                )

            let response = GraceReturnValue.Create promotionSet "corr"

            answer
            |> Option.iter (fun value ->
                response.enhance ("StepsOutOfDate", JsonSerializer.SerializeToElement value)
                |> ignore)

            use writer = new StringWriter()
            let originalOut = Console.Out

            try
                setAnsiConsoleOutput writer
                AnsiConsole.Console.Profile.Width <- 400
                PromotionSetCommand.renderPromotionSetWithApprovalSummary parseResult promotionSet response.Properties
            finally
                setAnsiConsoleOutput originalOut

            match expected with
            | Some warning -> writer.ToString() |> should contain warning
            | Option.None -> writer.ToString() |> should not' (contain "out of date")

    /// Scripts read the answer from the return value Properties. A missing answer stays missing.
    [<Test>]
    let ``conflicts show passes the out-of-date answer to JSON output`` () =
        for answer in [ Some true; Some false; Option.None ] do
            let _, output, _ = runConflictsShowWith answer "Json" computedPromotionSet
            use document = JsonDocument.Parse output

            let actual =
                document.RootElement.GetProperty("Properties").EnumerateArray()
                |> Seq.tryFind (fun item -> item.GetProperty("Key").GetString() = "StepsOutOfDate")
                |> Option.map (fun item -> item.GetProperty("Value").GetBoolean())

            actual |> should equal answer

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

        returnValue.GetProperty("Status").GetString() |> should equal "Blocked"

        returnValue.GetProperty("ConflictedSteps").GetArrayLength() |> should equal 0
