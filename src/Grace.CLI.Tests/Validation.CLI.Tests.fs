namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Types.Automation
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Validation
open NUnit.Framework
open System
open System.Threading.Tasks

/// Covers validation-set create and validation-result record with fake services. Nothing here contacts a server.
[<NonParallelizable>]
module ValidationCommandTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private mainBranchId = Guid.NewGuid()

    /// Parses a command line that names the Repository by ID, so no local configuration is read.
    let private parse (args: string list) =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    yield! args
                    "--owner-id"
                    string ownerId
                    "--organization-id"
                    string organizationId
                    "--repository-id"
                    string repositoryId
                    "--output"
                    "Silent"
                    "--correlation-id"
                    "corr"
                |]
            )

        parseResult.Errors.Count |> should equal 0
        parseResult

    /// Runs validation-set create against a Repository whose only Branch name is main.
    /// Returns the result, the names looked up, and the requests sent.
    let private runCreate args =
        let lookups = ResizeArray<Parameters.Branch.GetBranchParameters>()
        let requests = ResizeArray<Parameters.Validation.CreateValidationSetParameters>()

        /// Finds main and refuses every other name as the server does.
        let getBranch (parameters: Parameters.Branch.GetBranchParameters) =
            lookups.Add parameters

            if parameters.BranchName = "main" then
                Task.FromResult(Ok(GraceReturnValue.Create { BranchDto.Default with BranchId = mainBranchId } "corr"))
            else
                Task.FromResult(Error(GraceError.Create "The branch does not exist." "corr"))

        /// Records the request and accepts it.
        let create parameters =
            requests.Add parameters
            Task.FromResult(Ok(GraceReturnValue.Create "Validation set command succeeded." "corr"))

        let result =
            (ValidationCommand.createValidationSetWith getBranch create (parse ([ "validation-set"; "create" ] @ args)))
                .GetAwaiter()
                .GetResult()

        result, List.ofSeq lookups, List.ofSeq requests

    /// Runs validation-result record and returns the result and the requests sent.
    let private runRecord args =
        let requests = ResizeArray<Parameters.Validation.RecordValidationResultParameters>()

        /// Records the request and accepts it.
        let record parameters =
            requests.Add parameters
            Task.FromResult(Ok(GraceReturnValue.Create ValidationResultDto.Default "corr"))

        let result =
            (ValidationCommand.recordValidationResultWith record (parse ([ "validation-result"; "record" ] @ args)))
                .GetAwaiter()
                .GetResult()

        result, List.ofSeq requests

    let private testsOnSteps =
        [
            "--event-type"
            "PromotionSetStepsUpdated"
            "--validation-name"
            "tests"
            "--validation-version"
            "1.0"
        ]

    /// Lists valid record options, with one option's value replaced.
    let private recordArgs replacedOption replacement =
        [
            "--promotion-set-id", string mainBranchId
            "--steps-computation-attempt", "3"
            "--validation-name", "tests"
            "--validation-version", "1.0"
            "--status", "Pass"
        ]
        |> List.collect (fun (name, value) ->
            [
                name
                (if name = replacedOption then replacement else value)
            ])

    /// Decision 1922A: the CLI turns a Branch name into the BranchId that it sends.
    [<Test>]
    let ``validation-set create sends the BranchId of the named Branch`` () =
        match
            runCreate
                (
                    testsOnSteps
                    @ [ "--branch"; "main"; "--required" ]
                )
            with
        | Ok _, [ lookup ], [ request ] ->
            lookup.BranchName |> should equal "main"

            lookup.RepositoryId
            |> should equal (string repositoryId)

            request.TargetBranchId
            |> should equal (string mainBranchId)

            request.RepositoryId
            |> should equal (string repositoryId)

            Guid.Parse request.ValidationSetId
            |> should not' (equal Guid.Empty)

            request.Rules
            |> should
                equal
                [
                    {
                        EventTypes =
                            [
                                AutomationEventType.PromotionSetStepsUpdated
                            ]
                        BranchNameGlob = "*"
                    }
                ]

            // Synchronous would let Grace Server record the Pass itself, so the requirement would never block Apply.
            request.Validations
            |> should
                equal
                [
                    { Name = "tests"; Version = "1.0"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
                ]
        | result -> Assert.Fail($"Expected one lookup and one request, but got {result}.")

    /// A BranchId needs no lookup, and a validation is optional unless --required is given.
    [<Test>]
    let ``validation-set create sends a BranchId without a lookup`` () =
        let branchId = Guid.NewGuid()

        match
            runCreate
                (
                    testsOnSteps
                    @ [
                        "--branch"
                        string branchId
                        "--branch-name-pattern"
                        "release/*"
                    ]
                )
            with
        | Ok _, [], [ request ] ->
            request.TargetBranchId
            |> should equal (string branchId)

            request.Rules.Head.BranchNameGlob
            |> should equal "release/*"

            request.Validations.Head.RequiredForApply
            |> should equal false
        | result -> Assert.Fail($"Expected one request and no lookup, but got {result}.")

    /// A Branch name the server doesn't know must return the server's message and create nothing.
    [<Test>]
    let ``validation-set create sends nothing when the Branch lookup fails`` () =
        match runCreate (testsOnSteps @ [ "--branch"; "missing" ]) with
        | Error error, [ _ ], [] ->
            error.Error
            |> should equal "The branch does not exist."
        | result -> Assert.Fail($"Expected the lookup error and no request, but got {result}.")

    /// An empty script variable must not select the current Branch.
    [<Test>]
    let ``validation-set create refuses a blank Branch`` () =
        match runCreate (testsOnSteps @ [ "--branch"; "" ]) with
        | Error _, [], [] -> ()
        | result -> Assert.Fail($"Expected an error before any call, but got {result}.")

    /// A misspelled event type is refused before the Branch lookup, with the allowed names.
    [<Test>]
    let ``validation-set create refuses an unknown event type`` () =
        match
            runCreate [ "--event-type"
                        "Maintenance"
                        "--validation-name"
                        "tests"
                        "--validation-version"
                        "1.0"
                        "--branch"
                        "main" ]
            with
        | Error error, [], [] ->
            error.Error
            |> should contain "PromotionSetStepsUpdated"
        | result -> Assert.Fail($"Expected an error before any call, but got {result}.")

    /// Every status reaches the server under its own name, whatever case the caller typed.
    [<TestCase("Pass", "Pass")>]
    [<TestCase("fail", "Fail")>]
    [<TestCase("BLOCK", "Block")>]
    [<TestCase("Skipped", "Skipped")>]
    let ``validation-result record sends the result`` (typed: string, sent: string) =
        let validationSetId = Guid.NewGuid()

        match
            runRecord
                (
                    recordArgs "--status" typed
                    @ [
                        "--validation-set-id"
                        string validationSetId
                        "--summary"
                        "12 passed"
                    ]
                )
            with
        | Ok _, [ request ] ->
            request.Status |> should equal sent

            request.ValidationSetId
            |> should equal (string validationSetId)

            request.PromotionSetId
            |> should equal (string mainBranchId)

            request.StepsComputationAttempt |> should equal 3
            request.ValidationName |> should equal "tests"
            request.ValidationVersion |> should equal "1.0"
            request.Summary |> should equal "12 passed"

            request.RepositoryId
            |> should equal (string repositoryId)
        | result -> Assert.Fail($"Expected one request, but got {result}.")

    /// A bad value is refused before anything is sent.
    [<TestCase("--status", "Passed", "Pass, Fail, Block, Skipped")>]
    [<TestCase("--promotion-set-id", "not-a-guid", "promotion set ID is invalid")>]
    [<TestCase("--steps-computation-attempt", "0", "greater than zero")>]
    [<TestCase("--validation-name", "", "ValidationName is required")>]
    [<TestCase("--validation-version", " ", "ValidationVersion is required")>]
    let ``validation-result record refuses a bad value`` (optionName: string, value: string, message: string) =
        match runRecord (recordArgs optionName value) with
        | Error error, [] -> error.Error |> should contain message
        | result -> Assert.Fail($"Expected an error and no request, but got {result}.")

    /// The ValidationSetId is optional, but a value that isn't a Guid is refused.
    [<Test>]
    let ``validation-result record checks an optional ValidationSetId`` () =
        match runRecord (recordArgs "" "") with
        | Ok _, [ request ] -> request.ValidationSetId |> should equal ""
        | result -> Assert.Fail($"Expected one request, but got {result}.")

        match
            runRecord
                (
                    recordArgs "" ""
                    @ [ "--validation-set-id"; "not-a-guid" ]
                )
            with
        | Error error, [] ->
            error.Error
            |> should contain "validation set ID is invalid"
        | result -> Assert.Fail($"Expected an error and no request, but got {result}.")
