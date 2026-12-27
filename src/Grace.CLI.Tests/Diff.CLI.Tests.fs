namespace Grace.CLI.Tests

open DiffPlex.DiffBuilder.Model
open Grace.CLI
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Diff
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading.Tasks

/// Runs the registered `grace diff blake3` command through the real SDK against one saved loopback response.
[<NonParallelizable>]
type DiffCommandTests() =

    /// Answers one request with the diff, and returns the exit code and everything the command printed.
    let runDiff (diff: DiffDto) =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()

        let server =
            task {
                use! client = listener.AcceptTcpClientAsync()
                use stream = client.GetStream()
                let received = StringBuilder()
                let buffer = Array.zeroCreate<byte> 65536
                let! firstRead = stream.ReadAsync buffer
                let mutable read = firstRead

                // Read the whole request before answering. The body is JSON, so it ends with a closing brace.
                while read > 0 do
                    received.Append(Encoding.UTF8.GetString(buffer, 0, read))
                    |> ignore

                    let request = received.ToString().TrimEnd('\r', '\n', '0')

                    if
                        request.Contains("\r\n\r\n")
                        && request.EndsWith('}')
                    then
                        read <- 0
                    else
                        let! nextRead = stream.ReadAsync buffer
                        read <- nextRead

                let content = Encoding.UTF8.GetBytes(serialize (GraceReturnValue.Create diff "diff-command-test"))

                let head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n"

                do! stream.WriteAsync(ReadOnlyMemory(Array.append (Encoding.ASCII.GetBytes head) content))
            }

        let port = (listener.LocalEndpoint :?> IPEndPoint).Port
        let savedServer = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceServerUri
        let savedToken = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceToken
        let savedOut = Console.Out
        let savedConsole = AnsiConsole.Console
        use output = new StringWriter()

        try
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, $"http://127.0.0.1:{port}")

            Environment.SetEnvironmentVariable(
                Constants.EnvironmentVariables.GraceToken,
                Grace.Types.PersonalAccessToken.formatToken "diff" (Guid.NewGuid()) (Array.zeroCreate 32)
            )

            Console.SetOut output
            // Without the default enrichers, Spectre does not turn colour back on when it detects GitHub Actions.
            let settings =
                AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))

            AnsiConsole.Console <- AnsiConsole.Create settings

            let exitCode =
                GraceCommand
                    .fullRootCommand
                    .Value
                    .Parse(
                        [|
                            "diff"
                            "blake3"
                            "--owner-id"
                            string (Guid.NewGuid())
                            "--organization-id"
                            string (Guid.NewGuid())
                            "--repository-id"
                            string (Guid.NewGuid())
                            "--blake3-hash-1"
                            String.replicate 64 "a"
                            "--blake3-hash-2"
                            String.replicate 64 "b"
                        |]
                    )
                    .Invoke()

            Assert.That(server.Wait(TimeSpan.FromSeconds 10.0), Is.True)
            exitCode, output.ToString()
        finally
            Console.SetOut savedOut
            AnsiConsole.Console <- savedConsole
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, savedServer)
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, savedToken)

    /// Builds a diff of one changed text file from its path and inline lines.
    let oneFile (path: string) (lines: DiffPiece []) =
        let now = getCurrentInstant ()
        let hash = Sha256Hash(String.replicate 64 "c")

        { DiffDto.Default with
            HasDifferences = true
            Differences = List [ FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File path ]
            FileDiffs = List [ FileDiff.Create path hash now hash now false (List [ lines ]) (List()) (List()) ]
        }

    /// A BLAKE3 failure keeps literal brackets in the message and returns the existing exit code for each output mode.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    [<TestCase("Json")>]
    member _.``BLAKE3 errors preserve literal brackets``(mode: string) =
        let command = System.CommandLine.Command("blake3")
        command.Options.Add(Common.Options.output)
        let parseResult = command.Parse([| "--output"; mode |])
        let error = GraceError.Create "Cannot read app/[id].tsx [red]draft[/] [[copy]]." "diff-error-test"
        let savedOut = Console.Out
        let savedConsole = AnsiConsole.Console
        use output = new StringWriter()

        try
            Console.SetOut output

            let settings =
                AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))

            AnsiConsole.Console <- AnsiConsole.Create settings
            AnsiConsole.Console.Profile.Width <- 512
            let exitCode = Command.Diff.renderBlake3Error parseResult error
            let text = output.ToString()

            if mode = "Json" then
                Assert.That(exitCode, Is.EqualTo(-1))
                Assert.That(text.TrimEnd(), Is.EqualTo(serialize error))
            else
                Assert.That(exitCode, Is.EqualTo(1))
                Assert.That(text, Does.Contain $"Failed to get diff by BLAKE3 hash. {error.Error}")
                Assert.That(text.Contains(error.CorrelationId), Is.EqualTo((mode = "Verbose")))
        finally
            AnsiConsole.Console <- savedConsole
            Console.SetOut savedOut

    /// Other people write the files in a diff, so nothing in their text or paths may reach the terminal as a command.
    [<Test>]
    member _.``control characters in a file and its path are printed as visible text``() =
        let diff =
            oneFile
                "src/\u001b[2Jname.fs"
                [|
                    DiffPiece("one\u001b]0;title\u0007two\u009b2Jthree\u007f\rfour\tfive", ChangeType.Inserted, Nullable 7)
                |]

        let exitCode, output = runDiff diff
        Assert.That(exitCode, Is.Zero, output)
        Assert.That(output, Does.Contain "+     7: one^[]0;title^Gtwo<U+009B>2Jthree^?^Mfour\tfive")
        Assert.That(output, Does.Contain "Change src/^[[2Jname.fs")

        let controls =
            output
            |> Seq.filter (fun character ->
                Char.IsControl character
                && not ("\r\n\t".Contains character))

        Assert.That(controls, Is.Empty)

    /// Square brackets are ordinary characters in both source text and file names such as `[id].tsx`.
    [<Test>]
    member _.``square brackets in a path and in file text are printed as they are``() =
        let diff =
            oneFile
                "src/pages/[id].tsx"
                [|
                    DiffPiece("let a = b[0] // [red]not a style[/]", ChangeType.Deleted, Nullable())
                |]

        let exitCode, output = runDiff diff
        Assert.That(exitCode, Is.Zero, output)
        Assert.That(output, Does.Contain "Change src/pages/[id].tsx")
        Assert.That(output, Does.Contain "-        let a = b[0] // [red]not a style[/]")

    /// A saved or piped diff keeps every character of a line that is wider than the console.
    [<Test>]
    member _.``a line wider than the console is printed whole``() =
        let text = String.replicate 60 "word   "

        let exitCode, output =
            runDiff (
                oneFile
                    "src/a.fs"
                    [|
                        DiffPiece(text, ChangeType.Unchanged, Nullable 123)
                    |]
            )

        Assert.That(exitCode, Is.Zero, output)
        Assert.That(output, Does.Contain $"    123: {text}{Environment.NewLine}")
