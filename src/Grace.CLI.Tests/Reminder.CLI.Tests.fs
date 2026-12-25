namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared.Parameters.Reminder
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Covers how the reminder commands parse their options, and what create sends and prints. No test sends a request.
[<NonParallelizable>]
module ReminderCommandTests =
    let private ownerId = Guid.NewGuid().ToString()
    let private organizationId = Guid.NewGuid().ToString()
    let private repositoryId = Guid.NewGuid().ToString()
    let private actorId = Guid.NewGuid().ToString()
    let private fireAt = "2030-01-02T03:04:05Z"

    /// The text Grace Server returns after it creates a Reminder.
    let private confirmation = $"Reminder created with ID: {Guid.NewGuid()}."

    /// Parses a reminder command with every scope ID given, so nothing falls back to a Grace configuration file.
    let private parse (arguments: string list) =
        [ "admin"; "reminder" ]
        @ arguments
          @ [
              "--owner-id"
              ownerId
              "--organization-id"
              organizationId
              "--repository-id"
              repositoryId
          ]
        |> List.toArray
        |> GraceCommand.fullRootCommand.Value.Parse

    /// The create options that take a value and must be given.
    let private requiredCreateOptions =
        [
            "--actor-name", "Branch"
            "--actor-id", actorId
            "--reminder-type", "Maintenance"
            "--fire-at", fireAt
        ]

    /// Builds create arguments from option and value pairs.
    let private createArguments options =
        "create"
        :: (options
            |> List.collect (fun (name, value) -> [ name; value ]))

    /// Runs create with a made-up answer in place of the request. Returns the exit code, stdout and the parameters sent.
    let private runCreate (extraArguments: string list) (answer: GraceResult<string>) =
        let parseResult =
            parse (
                createArguments requiredCreateOptions
                @ extraArguments
            )

        parseResult.Errors.Count |> should equal 0
        let sent = ResizeArray<CreateReminderParameters>()

        /// Records the parameters and gives the made-up answer.
        let send parameters =
            sent.Add parameters
            Task.FromResult answer

        // Spectre binds the shared progress display to the console in use when Common loads, so load it before redirecting.
        Common.progress |> ignore
        let originalOut = Console.Out
        let originalAnsiConsole = AnsiConsole.Console
        use writer = new StringWriter()

        try
            Console.SetOut(writer)
            let console = AnsiConsole.Create(AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput(writer)))
            console.Profile.Width <- 500
            AnsiConsole.Console <- console

            let exitCode =
                (Admin.Reminder.createHandlerWith send parseResult)
                    .GetAwaiter()
                    .GetResult()

            sent.Count |> should equal 1
            exitCode, writer.ToString(), sent[0]
        finally
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalAnsiConsole

    let private created: GraceResult<string> = Ok(GraceReturnValue.Create confirmation "reminder-output")
    let private rejected: GraceResult<string> = Error(GraceError.Create "The server said no." "reminder-output")

    /// Counts how many times a piece of text appears in the output.
    let private occurrences (text: string) (output: string) = output.Split(text).Length - 1

    /// Verifies that create sends every value given on the command line.
    [<Test>]
    let ``reminder create sends the values it was given`` () =
        let exitCode, _, parameters =
            runCreate
                [
                    "--state-json"
                    "{\"Sample\":1}"
                    "--output"
                    "Silent"
                ]
                created

        exitCode |> should equal 0
        parameters.ActorName |> should equal "Branch"
        parameters.ActorId |> should equal actorId

        parameters.ReminderType
        |> should equal "Maintenance"

        parameters.FireAt |> should equal fireAt

        parameters.StateJson
        |> should equal "{\"Sample\":1}"

        parameters.OwnerId |> should equal ownerId

        parameters.OrganizationId
        |> should equal organizationId

        parameters.RepositoryId
        |> should equal repositoryId

    /// Verifies that leaving out the optional state sends an empty string.
    [<Test>]
    let ``reminder create sends empty state when none is given`` () =
        let _, _, parameters = runCreate [ "--output"; "Silent" ] created

        parameters.StateJson |> should equal String.Empty

    /// Verifies that Normal output shows the server's confirmation, which holds the ReminderId, exactly once.
    /// Verbose output isn't run here, because it looks for a configuration file in every directory above the test.
    [<Test>]
    let ``reminder create prints the confirmation once`` () =
        let exitCode, stdout, _ = runCreate [ "--output"; "Normal" ] created
        exitCode |> should equal 0
        occurrences confirmation stdout |> should equal 1

    /// Verifies that quiet output stays empty and JSON output is one document holding the confirmation.
    [<Test>]
    let ``reminder create keeps Minimal, Silent and JSON output free of extra text`` () =
        for output in [ "Minimal"; "Silent" ] do
            let exitCode, stdout, _ = runCreate [ "--output"; output ] created
            exitCode |> should equal 0
            stdout |> should equal String.Empty

        let exitCode, stdout, _ = runCreate [ "--output"; "Json" ] created
        exitCode |> should equal 0
        use json = JsonDocument.Parse(stdout)

        json
            .RootElement
            .GetProperty("ReturnValue")
            .GetString()
        |> should equal confirmation

    /// Verifies that a rejected request prints its error and no confirmation.
    [<Test>]
    let ``reminder create prints only the error when the server rejects it`` () =
        let exitCode, stdout, _ = runCreate [ "--output"; "Normal" ] rejected
        exitCode |> should equal -1

        occurrences "The server said no." stdout
        |> should equal 1

        occurrences "Reminder created" stdout
        |> should equal 0

    /// Verifies that create stops at parsing and names the option when a required one is left out.
    [<Test>]
    let ``reminder create requires each option`` ([<Values("--actor-name", "--actor-id", "--reminder-type", "--fire-at")>] missing: string) =
        let parseResult =
            requiredCreateOptions
            |> List.filter (fun (name, _) -> name <> missing)
            |> createArguments
            |> parse

        parseResult.Errors.Count |> should equal 1

        parseResult.Errors[0].Message
        |> should contain missing

    /// Verifies that list parses without its filters, and reads them when they are given.
    [<Test>]
    let ``reminder list filters stay optional`` () =
        let unfiltered = parse [ "list" ]
        unfiltered.Errors.Count |> should equal 0

        unfiltered.GetValue<string>("--actor-name")
        |> should be Null

        unfiltered.GetValue<string>("--reminder-type")
        |> should be Null

        let filtered =
            parse [ "list"
                    "--actor-name"
                    "Branch"
                    "--reminder-type"
                    "Maintenance" ]

        filtered.Errors.Count |> should equal 0

        filtered.GetValue<string>("--actor-name")
        |> should equal "Branch"

        filtered.GetValue<string>("--reminder-type")
        |> should equal "Maintenance"
