namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Types.Automation
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Validation
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Covers validation-set and validation-result with fake services. Nothing here contacts a server.
[<NonParallelizable>]
module ValidationCommandTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private mainBranchId = Guid.NewGuid()

    /// Parses a command line that names the Repository by ID, so no local configuration is read.
    let private parseWithOutput (output: string) (args: string list) =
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
                    output
                    "--correlation-id"
                    "corr"
                |]
            )

        parseResult.Errors.Count |> should equal 0
        parseResult

    /// Parses a command line in the Silent output mode.
    let private parse args = parseWithOutput "Silent" args

    /// Runs an action and returns everything it wrote to standard output, directly or through Spectre.Console.
    let private captureOutput (action: unit -> unit) =
        use writer = new StringWriter()
        let originalOut = Console.Out
        let originalAnsiConsole = AnsiConsole.Console

        try
            Console.SetOut writer
            // Keep GitHub Actions from inserting color codes between the label and its value.
            let settings =
                AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput writer, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))

            AnsiConsole.Console <- AnsiConsole.Create settings
            action ()
            writer.ToString()
        finally
            Console.SetOut originalOut
            AnsiConsole.Console <- originalAnsiConsole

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

        let result = (ValidationCommand.createValidationSetWith getBranch create (parse ([ "validation-set"; "create" ] @ args))).GetAwaiter().GetResult()

        result, List.ofSeq lookups, List.ofSeq requests

    /// Captures both the command's text and the standard output renderer.
    let private render parsed run =
        let mutable code = Int32.MinValue

        let output = captureOutput (fun () -> code <- Common.renderOutput parsed (run ()))

        code, output

    /// A named Branch selects one Repository and the JSON preserves every validation in the set.
    [<TestCase("Json", false)>]
    [<TestCase("Verbose", true)>]
    let ``validation-set list returns the selected Branch definitions`` (mode: string, select: bool) =
        let args =
            [
                "validation-set"
                "list"
                "--branch"
                "main"
            ]

        let parsed = parseWithOutput mode (if select then args @ [ "--select"; "ValidationSets" ] else args)
        let id = Guid.NewGuid()
        let required = { Name = "tests"; Version = "2"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
        let optional = { required with Name = "lint"; RequiredForApply = false }
        let item = { ValidationSetDto.Default with ValidationSetId = id; TargetBranchId = mainBranchId; Validations = [ required; optional ] }
        let requests = ResizeArray<Parameters.Validation.ListValidationSetsParameters>()

        /// Resolves only the requested Branch name.
        let lookup (p: Parameters.Branch.GetBranchParameters) =
            p.BranchName |> should equal "main"
            Task.FromResult(Ok(GraceReturnValue.Create { BranchDto.Default with BranchId = mainBranchId } "corr"))

        /// Records which Branch the CLI requested.
        let list p =
            requests.Add p
            Task.FromResult(Ok(GraceReturnValue.Create [ item ] "corr"))

        let code, output =
            render parsed (fun () ->
                (ValidationCommand.listValidationSetsWith lookup list parsed)
                    .GetAwaiter()
                    .GetResult())

        code |> should equal 0
        requests.Count |> should equal 1

        requests[0].TargetBranchId
        |> should equal (string mainBranchId)

        requests[0].RepositoryId
        |> should equal (string repositoryId)

        use document = System.Text.Json.JsonDocument.Parse(output)
        let root = document.RootElement

        let sets =
            if select then
                root
            else
                root
                    .GetProperty("ReturnValue")
                    .GetProperty("ValidationSets")

        sets[ 0 ].GetProperty("ValidationSetId").GetGuid()
        |> should equal id

        let definitions = sets[ 0 ].GetProperty("Validations")

        definitions[ 0 ].GetProperty("Name").GetString()
        |> should equal "tests"

        definitions[0]
            .GetProperty("Version")
            .GetString()
        |> should equal "2"

        definitions[0]
            .GetProperty("RequiredForApply")
            .GetBoolean()
        |> should equal true

        definitions[1]
            .GetProperty("RequiredForApply")
            .GetBoolean()
        |> should equal false

    /// An explicit Branch ID goes directly to list. A refusal must not look like an empty result.
    [<Test>]
    let ``validation-set list reports a refusal without success text`` () =
        let parsed =
            parseWithOutput
                "Normal"
                [
                    "validation-set"
                    "list"
                    "--branch"
                    string mainBranchId
                ]

        /// Refuses access to the selected Branch's sets.
        let refuse (parameters: Parameters.Validation.ListValidationSetsParameters) =
            parameters.TargetBranchId
            |> should equal (string mainBranchId)

            Task.FromResult(Error(GraceError.Create "access denied" "corr"))

        let code, output =
            render parsed (fun () ->
                (ValidationCommand.listValidationSetsWith (fun _ -> failwith "Unexpected lookup.") refuse parsed)
                    .GetAwaiter()
                    .GetResult())

        code |> should not' (equal 0)
        output |> should contain "access denied"

        output
        |> should not' (contain "No validation sets.")

    /// Neither a blank Branch nor the empty Guid may trigger a name lookup.
    [<TestCase("")>]
    [<TestCase("00000000-0000-0000-0000-000000000000")>]
    let ``validation-set list refuses an empty Branch before any call`` (branch: string) =
        let parsed =
            parse [ "validation-set"
                    "list"
                    "--branch"
                    branch ]

        let mutable calls = 0

        /// Counts calls even if the handler catches the exception.
        let unexpected _ =
            calls <- calls + 1
            failwith "Unexpected request."

        let result =
            (ValidationCommand.listValidationSetsWith unexpected unexpected parsed)
                .GetAwaiter()
                .GetResult()

        Result.isError result |> should equal true
        calls |> should equal 0

    /// Normal output identifies the set and tells people which validations are required.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``validation-set list describes populated and empty results in Normal output`` (hasSets: bool) =
        let parsed =
            parseWithOutput
                "Normal"
                [
                    "validation-set"
                    "list"
                    "--branch"
                    string mainBranchId
                ]

        let id = Guid.NewGuid()
        let required = { Name = "tests"; Version = "2"; ExecutionMode = ValidationExecutionMode.AsyncCallback; RequiredForApply = true }
        let optional = { required with Name = "lint"; Version = "3"; RequiredForApply = false }
        let item = { ValidationSetDto.Default with ValidationSetId = id; TargetBranchId = mainBranchId; Validations = [ required; optional ] }

        /// Returns the selected Branch's sets without contacting Grace Server.
        let list _ = Task.FromResult(Ok(GraceReturnValue.Create (if hasSets then [ item ] else []) "corr"))

        let code, output =
            render parsed (fun () ->
                (ValidationCommand.listValidationSetsWith (fun _ -> failwith "Unexpected lookup.") list parsed)
                    .GetAwaiter()
                    .GetResult())

        code |> should equal 0

        if hasSets then
            output |> should contain (string id)
            output |> should contain "tests 2 (required)"
            output |> should contain "lint 3 (optional)"

            output
            |> should not' (contain "No validation sets.")
        else
            output |> should contain "No validation sets."

    /// Omitting --branch uses the configured Branch in the selected Repository without a name lookup.
    [<Test>]
    let ``validation-set list defaults to the current Branch`` () =
        let directory = Directory.CreateTempSubdirectory("grace-validation-list-")
        let originalDirectory = Environment.CurrentDirectory
        let branchId = Guid.NewGuid()
        let requests = ResizeArray<Parameters.Validation.ListValidationSetsParameters>()

        /// Records the request that would have gone to Grace Server.
        let list parameters =
            requests.Add parameters
            Task.FromResult(Ok(GraceReturnValue.Create [] "corr"))

        try
            let config = directory.CreateSubdirectory(Constants.GraceConfigDirectory)

            GraceConfiguration(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId, BranchId = branchId, BranchName = "current")
            |> saveConfigFile (Path.Combine(config.FullName, Constants.GraceConfigFileName))

            Environment.CurrentDirectory <- directory.FullName
            resetConfiguration ()
            let parsed = parse [ "validation-set"; "list" ]

            let result =
                (ValidationCommand.listValidationSetsWith (fun _ -> failwith "Unexpected lookup.") list parsed)
                    .GetAwaiter()
                    .GetResult()

            Result.isOk result |> should equal true
            requests.Count |> should equal 1

            requests[0].RepositoryId
            |> should equal (string repositoryId)

            requests[0].TargetBranchId
            |> should equal (string branchId)
        finally
            Environment.CurrentDirectory <- originalDirectory
            resetConfiguration ()
            directory.Delete(true)

    /// Scripts can select the same array in the success schema and example.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``validation-set list publishes a selectable ValidationSets array`` (schema: bool) =
        let entry =
            CommandOutputContract.commandIdentity [ "validation-set" ] "list"
            |> CommandOutputContract.tryFind
            |> Option.get

        entry.SupportsSelect |> should equal true

        let kind =
            if schema then
                CommandOutputContract.IntrospectionKind.Schema
            else
                CommandOutputContract.IntrospectionKind.Examples

        let json =
            CommandOutputContract.introspectionDocument kind entry
            |> Utilities.serialize

        use document = JsonDocument.Parse(json)
        let root = document.RootElement

        if schema then
            root
                .GetProperty("Schema")
                .GetProperty("SuccessSchema")
                .GetProperty("properties")
                .GetProperty("ReturnValue")
                .GetProperty("properties")
                .GetProperty("ValidationSets")
                .GetProperty("type")
                .GetString()
            |> should equal "array"
        else
            let success =
                root.GetProperty("Examples").EnumerateArray()
                |> Seq.find (fun example -> example.GetProperty("Name").GetString() = "success-envelope-shape")

            success.GetProperty("Document").GetProperty(
                "ReturnValue"
            )
                .GetProperty(
                "ValidationSets"
            )
                .ValueKind
            |> should equal JsonValueKind.Array

    /// Runs validation-result record and returns the result and the requests sent.
    let private runRecord args =
        let requests = ResizeArray<Parameters.Validation.RecordValidationResultParameters>()

        /// Records the request and accepts it.
        let record parameters =
            requests.Add parameters
            Task.FromResult(Ok(GraceReturnValue.Create ValidationResultDto.Default "corr"))

        let result = (ValidationCommand.recordValidationResultWith record (parse ([ "validation-result"; "record" ] @ args))).GetAwaiter().GetResult()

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
        |> List.collect (fun (name, value) -> [ name; (if name = replacedOption then replacement else value) ])

    /// Decision 1922A: the CLI turns a Branch name into the BranchId that it sends.
    [<Test>]
    let ``validation-set create sends the BranchId of the named Branch`` () =
        match runCreate (testsOnSteps @ [ "--branch"; "main"; "--required" ]) with
        | Ok _, [ lookup ], [ request ] ->
            lookup.BranchName |> should equal "main"

            lookup.RepositoryId |> should equal (string repositoryId)

            request.TargetBranchId |> should equal (string mainBranchId)

            request.RepositoryId |> should equal (string repositoryId)

            Guid.Parse request.ValidationSetId |> should not' (equal Guid.Empty)

            request.Rules
            |> should
                equal
                [
                    { EventTypes = [ AutomationEventType.PromotionSetStepsUpdated ]; BranchNameGlob = "*" }
                ]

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
            runCreate (
                testsOnSteps
                @ [ "--branch"; string branchId; "--branch-name-pattern"; "release/*" ]
            )
        with
        | Ok _, [], [ request ] ->
            request.TargetBranchId |> should equal (string branchId)

            request.Rules.Head.BranchNameGlob |> should equal "release/*"

            request.Validations.Head.RequiredForApply |> should equal false
        | result -> Assert.Fail($"Expected one request and no lookup, but got {result}.")

    /// A Branch name the server doesn't know must return the server's message and create nothing.
    [<Test>]
    let ``validation-set create sends nothing when the Branch lookup fails`` () =
        match runCreate (testsOnSteps @ [ "--branch"; "missing" ]) with
        | Error error, [ _ ], [] -> error.Error |> should equal "The branch does not exist."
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
            runCreate
                [
                    "--event-type"
                    "Maintenance"
                    "--validation-name"
                    "tests"
                    "--validation-version"
                    "1.0"
                    "--branch"
                    "main"
                ]
        with
        | Error error, [], [] -> error.Error |> should contain "PromotionSetStepsUpdated"
        | result -> Assert.Fail($"Expected an error before any call, but got {result}.")

    /// Every status reaches the server under its own name, whatever case the caller typed.
    [<TestCase("Pass", "Pass")>]
    [<TestCase("fail", "Fail")>]
    [<TestCase("BLOCK", "Block")>]
    [<TestCase("Skipped", "Skipped")>]
    let ``validation-result record sends the result`` (typed: string, sent: string) =
        let validationSetId = Guid.NewGuid()

        match
            runRecord (
                recordArgs "--status" typed
                @ [ "--validation-set-id"; string validationSetId; "--summary"; "12 passed" ]
            )
        with
        | Ok _, [ request ] ->
            request.Status |> should equal sent

            request.ValidationSetId |> should equal (string validationSetId)

            request.PromotionSetId |> should equal (string mainBranchId)

            request.StepsComputationAttempt |> should equal 3
            request.ValidationName |> should equal "tests"
            request.ValidationVersion |> should equal "1.0"
            request.Summary |> should equal "12 passed"

            request.RepositoryId |> should equal (string repositoryId)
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

        match runRecord (recordArgs "" "" @ [ "--validation-set-id"; "not-a-guid" ]) with
        | Error error, [] -> error.Error |> should contain "validation set ID is invalid"
        | result -> Assert.Fail($"Expected an error and no request, but got {result}.")

    /// Runs validation-set create with a fake service and renders the result in the requested output mode.
    /// Returns the exit code, what was written, and the ValidationSetId that was sent.
    let private createOutputWith response mode extraArgs =
        let parseResult =
            [ "validation-set"; "create" ]
            @ testsOnSteps
            @ [ "--branch"; string mainBranchId ]
            @ extraArgs
            |> parseWithOutput mode

        let mutable sentId = String.Empty
        let mutable exitCode = Int32.MinValue

        /// Captures the generated ID before returning the supplied service response.
        let create (parameters: Parameters.Validation.CreateValidationSetParameters) =
            sentId <- parameters.ValidationSetId
            Task.FromResult response

        let output =
            captureOutput (fun () ->
                let result =
                    (ValidationCommand.createValidationSetWith (fun _ -> failwith "A BranchId needs no lookup.") create parseResult).GetAwaiter().GetResult()

                exitCode <- Common.renderOutput parseResult result)

        exitCode, output, sentId

    /// Passes the status on the command line and renders the supplied service response.
    let private recordOutputWith response mode status extraArgs =
        let parseResult =
            [ "validation-result"; "record" ] @ recordArgs "--status" status @ extraArgs
            |> parseWithOutput mode

        let mutable exitCode = Int32.MinValue

        let output =
            captureOutput (fun () ->
                let result = (ValidationCommand.recordValidationResultWith (fun _ -> Task.FromResult response) parseResult).GetAwaiter().GetResult()

                exitCode <- Common.renderOutput parseResult result)

        exitCode, output

    /// Supplies the success text and envelope property used by the create output checks.
    let private createOutput mode extraArgs =
        let response = (GraceReturnValue.Create "Validation set command succeeded." "corr").enhance("Path", "/validation-set/create")
        createOutputWith (Ok response) mode extraArgs

    /// Supplies a successful record response with the validation name used by selection.
    let private recordOutput mode status extraArgs =
        let response = GraceReturnValue.Create { ValidationResultDto.Default with ValidationName = "tests" } "corr"
        recordOutputWith (Ok response) mode status extraArgs

    /// A service refusal must reach the caller after the BranchId has been resolved.
    [<Test>]
    let ``validation-set create prints the service refusal and returns an error`` () =
        let message = "Cannot create validation set [tests]."
        let exitCode, output, _ = createOutputWith (Error(GraceError.Create message "corr")) "Normal" []
        (exitCode, output.TrimEnd()) |> should equal (-1, message)

    /// A refused request must not look like a successfully recorded result.
    [<Test>]
    let ``validation-result record prints the service refusal and returns an error`` () =
        let message = "Cannot record result for [tests] version 1%20beta."
        let exitCode, output = recordOutputWith (Error(GraceError.Create message "corr")) "Normal" "Pass" []
        (exitCode, output.TrimEnd()) |> should equal (-1, message)

    /// Normal output identifies the created ValidationSet by the ID sent to the fake service.
    [<Test>]
    let ``validation-set create shows the created ID in Normal output`` () =
        let exitCode, output, sentId = createOutput "Normal" []
        exitCode |> should equal 0
        Guid.Parse sentId |> should not' (equal Guid.Empty)
        output |> should contain $"Created validation set {sentId}"

    /// Normal output spells each status as users see it, regardless of input case.
    [<TestCase("pass", "Pass")>]
    [<TestCase("fail", "Fail")>]
    [<TestCase("BLOCK", "Block")>]
    [<TestCase("skipped", "Skipped")>]
    let ``validation-result record shows the status in Normal output`` (typed: string, expected: string) =
        let exitCode, output = recordOutput "Normal" typed []
        exitCode |> should equal 0
        output |> should contain $"Recorded {expected} for validation tests 1.0"

    /// Preserves the Verbose create arguments for the selection and envelope checks.
    let private createVerboseOutput = createOutput "Verbose"

    /// Uses the original Pass result for Verbose output checks.
    let private recordVerboseOutput = recordOutput "Verbose" "Pass"

    /// A script that creates a validation set needs its ID, and must get only that value even in the Verbose output mode.
    [<Test>]
    let ``validation-set create writes only the selected JSON for Verbose with select`` () =
        let exitCode, output, sentId = createVerboseOutput [ "--select"; "ValidationSetId" ]

        output |> should equal ($"\"{sentId}\"" + Environment.NewLine)

        exitCode |> should equal 0

    /// Without --select, the Verbose output still has the options, the created ID, and the server's envelope.
    [<Test>]
    let ``validation-set create keeps its Verbose output without select`` () =
        let exitCode, output, sentId = createVerboseOutput []

        for expected in
            [
                "Parameter values:"
                "Created validation set"
                sentId
                "CorrelationId: \"corr\""
                "/validation-set/create"
            ] do
            output |> should contain expected

        exitCode |> should equal 0

    /// --schema must describe the ReturnValue that --select reads.
    [<Test>]
    let ``validation-set create declares ValidationSetId in its schema`` () =
        match
            CommandOutputContract.commandIdentity [ "validation-set" ] "create"
            |> CommandOutputContract.tryFind
        with
        | Some entry ->
            entry.SupportsSelect |> should equal true

            CommandOutputContract.introspectionDocument CommandOutputContract.IntrospectionKind.Schema entry
            |> Utilities.serialize
            |> should contain "ValidationSetId"
        | None -> Assert.Fail("validation-set create has no output contract.")

    /// A script that reads --select output must get only the selected value, even in the Verbose output mode.
    [<Test>]
    let ``validation-result record writes only the selected JSON for Verbose with select`` () =
        let exitCode, output = recordVerboseOutput [ "--select"; "ValidationName" ]

        output |> should equal ("\"tests\"" + Environment.NewLine)

        exitCode |> should equal 0

        recordVerboseOutput [] |> snd |> should contain "Parameter values:"
