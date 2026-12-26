namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Checks what `grace directory-version get-zip-file` prints, using a stand-in for the server's answer.
[<NonParallelizable>]
module DirectoryVersionZipOutputTests =

    /// A made-up URL that leads nowhere. It is longer than a console line and has escaped characters, because wrapping or
    /// unescaping a signed URL breaks it.
    let private exampleUrl =
        "https://storage.invalid/example/Grace-ZipFiles/00000000-0000-0000-0000-000000000000.zip?example=not%20a%20real%20signature%2Bfor%2Ftests%3D"

    /// The message in the stand-in server error.
    let private errorMessage = "Synthetic zip failure"

    let private success: GraceResult<UriWithSharedAccessSignature> = Ok(GraceReturnValue.Create (Uri(exampleUrl)) "zip-output-test")
    let private failure: GraceResult<UriWithSharedAccessSignature> = Error(GraceError.Create errorMessage "zip-output-test")

    /// Runs the registered command with the chosen answer. Returns its exit code and everything it printed.
    let private run (outputFormat: string) (extraArgs: string array) answer =
        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "--output"
                    outputFormat
                    "directory-version"
                    "get-zip-file"
                    "--directory-version-id"
                    Guid.NewGuid().ToString()
                    "--owner-id"
                    Guid.NewGuid().ToString()
                    "--organization-id"
                    Guid.NewGuid().ToString()
                    "--repository-id"
                    Guid.NewGuid().ToString()
                    yield! extraArgs
                |]
            )

        parseResult.Errors.Count |> should equal 0

        // The shared progress display keeps the console it was created with, so create it before redirecting output.
        Common.progress |> ignore

        use writer = new StringWriter()
        let originalOut = Console.Out
        let originalAnsiConsole = AnsiConsole.Console
        let originalSend = DirectoryVersion.sendGetZipFile
        let settings = AnsiConsoleSettings(Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = AnsiConsoleOutput(writer))
        let mutable calls = 0

        try
            DirectoryVersion.sendGetZipFile <-
                fun _ ->
                    calls <- calls + 1
                    Task.FromResult answer

            Console.SetOut(writer)
            AnsiConsole.Console <- AnsiConsole.Create(settings)
            let exitCode = parseResult.Invoke()
            calls |> should equal 1
            exitCode, writer.ToString()
        finally
            DirectoryVersion.sendGetZipFile <- originalSend
            Console.SetOut(originalOut)
            AnsiConsole.Console <- originalAnsiConsole

    /// Verifies that a script can read the exact URL from Minimal output.
    [<Test>]
    let ``Minimal output is the exact download URL on one line`` () =
        let exitCode, output = run "Minimal" [||] success
        exitCode |> should equal 0

        output
        |> should equal (exampleUrl + Environment.NewLine)

    /// Verifies that the user sees a server error exactly once.
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    let ``server error is printed once`` (outputFormat: string) =
        let exitCode, output = run outputFormat [||] failure
        exitCode |> should equal -1
        Assert.That(output.Split(errorMessage).Length - 1, Is.EqualTo(1), output)

    /// Verifies that the Minimal URL line doesn't leak into JSON output, including --select with Minimal.
    /// A URL has no fields to select, so --select answers with a JSON error.
    [<TestCase("Json", "", 0)>]
    [<TestCase("Minimal", "ReturnValue", -1)>]
    let ``machine-readable output stays one JSON document`` (outputFormat: string, select: string, expectedExitCode: int) =
        let extraArgs = if select = "" then [||] else [| "--select"; select |]
        let exitCode, output = run outputFormat extraArgs success
        exitCode |> should equal expectedExitCode
        use document = JsonDocument.Parse(output)

        document.RootElement.ValueKind
        |> should not' (equal JsonValueKind.Undefined)

    /// Verifies that Silent output stays empty for both answers.
    [<Test>]
    let ``Silent output prints nothing`` () =
        run "Silent" [||] success |> should equal (0, "")
        run "Silent" [||] failure |> should equal (-1, "")
