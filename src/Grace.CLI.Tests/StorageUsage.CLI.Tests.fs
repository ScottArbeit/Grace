namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Parameters.Repository
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Usage
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json.Nodes
open System.Threading

/// Covers `grace repository usage` output and the SDK's refusal of name selectors.
[<Parallelizable(ParallelScope.All)>]
type StorageUsageCliTests() =

    /// A partial answer prints every class, says which are not counted yet, and says it is not a total.
    [<Test>]
    member _.``usage table lists every class and states partial coverage``() =
        let usage =
            RepositoryStorageUsage.Create
                UsageScope.Empty
                (Instant.FromUnixTimeSeconds 0L)
                [
                    StorageContentClass.ManifestBackedFiles, 1234567L
                ]

        let rows, coverage = Repository.storageUsageLines usage

        Assert.That(
            rows,
            Is.EqualTo [ "Manifest-backed files", "1,234,567"
                         "Whole files", "not counted yet"
                         "Work item text", "not counted yet"
                         "Artifacts", "not counted yet" ]
        )

        Assert.That(coverage, Is.EqualTo "Coverage: partial (1 of 4 content classes counted). This is not a total.")

    /// Zero is a reading, printed as a number.
    [<Test>]
    member _.``zero bytes print as a number``() =
        let usage =
            RepositoryStorageUsage.Create
                UsageScope.Empty
                (Instant.FromUnixTimeSeconds 0L)
                [
                    StorageContentClass.ManifestBackedFiles, 0L
                ]

        let rows, _ = Repository.storageUsageLines usage
        Assert.That(snd rows.Head, Is.EqualTo "0")

    /// The SDK rejects names and missing IDs before calling the server, rather than sending selectors it would ignore.
    [<Test>]
    member _.``sdk rejects name selectors and missing ids without calling the server``() =
        task {
            let ids () =
                GetRepositoryParameters(
                    OwnerId = string (Guid.NewGuid()),
                    OrganizationId = string (Guid.NewGuid()),
                    RepositoryId = string (Guid.NewGuid()),
                    CorrelationId = "usage-sdk-test"
                )

            let named = ids ()
            named.RepositoryName <- "named"
            let missing = ids ()
            missing.OrganizationId <- ""

            for parameters in [ named; missing ] do
                match! Grace.SDK.Usage.GetStorage(parameters) with
                | Error error -> Assert.That(error.Error, Does.Contain "need explicit owner, organization, and repository GUIDs")
                | Ok _ -> Assert.Fail "Expected the SDK to reject the request locally."
        }

/// Runs the registered `grace repository usage` command through the real SDK against loopback responses whose bodies
/// match what `GET /usage/storage` sends. The server's own tests cover which response each caller gets.
[<NonParallelizable>]
type StorageUsageCommandTests() =
    let ownerId = Guid.NewGuid()
    let organizationId = Guid.NewGuid()
    let repositoryId = Guid.NewGuid()
    let correlationId = "usage-command-test"

    /// Answers every request with one response, and returns the exit code, the JSON printed, and the request lines received.
    let runUsage (status: string) (contentType: string) (body: string) =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()
        use stop = new CancellationTokenSource()
        let requests = ResizeArray<string>()

        let server =
            task {
                try
                    while true do
                        use! client = listener.AcceptTcpClientAsync stop.Token
                        use stream = client.GetStream()
                        use reader = new StreamReader(stream, Encoding.ASCII)
                        let! requestLine = reader.ReadLineAsync stop.Token
                        requests.Add requestLine
                        let mutable header = requestLine

                        while not (String.IsNullOrEmpty header) do
                            let! next = reader.ReadLineAsync stop.Token
                            header <- next

                        let content = Encoding.UTF8.GetBytes body

                        let head = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n"

                        do! stream.WriteAsync(ReadOnlyMemory(Array.append (Encoding.ASCII.GetBytes head) content), stop.Token)
                with
                | :? OperationCanceledException when stop.IsCancellationRequested -> ()
            }

        let port = (listener.LocalEndpoint :?> IPEndPoint).Port
        let savedServer = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceServerUri
        let savedToken = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceToken
        let savedOut = Console.Out
        use output = new StringWriter()

        try
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, $"http://127.0.0.1:{port}")

            // An earlier test may have installed the CLI's token provider, so a made-up token keeps real credentials out.
            Environment.SetEnvironmentVariable(
                Constants.EnvironmentVariables.GraceToken,
                Grace.Types.PersonalAccessToken.formatToken "usage" (Guid.NewGuid()) (Array.zeroCreate 32)
            )

            Console.SetOut output

            let exitCode =
                GraceCommand
                    .fullRootCommand
                    .Value
                    .Parse(
                        [|
                            "repository"
                            "usage"
                            "--owner-id"
                            string ownerId
                            "--organization-id"
                            string organizationId
                            "--repository-id"
                            string repositoryId
                            "--correlation-id"
                            correlationId
                            "--output"
                            "Json"
                        |]
                    )
                    .Invoke()

            exitCode, output.ToString(), List.ofSeq requests
        finally
            Console.SetOut savedOut
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, savedServer)
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, savedToken)
            stop.Cancel()
            server.GetAwaiter().GetResult()

    /// Requires one GET that names the three IDs and nothing else.
    let assertOneRead (requests: string list) =
        Assert.That(requests, Has.Length.EqualTo 1)
        let parts = requests.Head.Split(' ')
        let target = parts[ 1 ].Split('?')
        Assert.That(parts[0], Is.EqualTo "GET")
        Assert.That(target[0], Is.EqualTo "/usage/storage")

        Assert.That(
            target[ 1 ].Split('&'),
            Is.EquivalentTo [ $"OwnerId={ownerId}"
                              $"OrganizationId={organizationId}"
                              $"RepositoryId={repositoryId}" ]
        )

    /// A permitted caller receives the server's reading unchanged: when it was measured, that it is partial, zero as a
    /// number, and no number for classes that are not counted. The envelope's EventTime differs from MeasuredAt.
    [<Test>]
    member _.``a reading keeps its measurement time and coverage through the SDK and CLI``() =
        let reading =
            sprintf
                """{
                "Scope":{"OwnerId":"%O","OrganizationId":"%O","RepositoryId":"%O"},
                "MeasuredAt":"2026-11-28T18:04:11.1234567Z",
                "Coverage":"partial",
                "ContentClasses":[
                    {"ContentClass":"manifestBackedFiles","Counted":true,"RetainedLogicalBytes":0},
                    {"ContentClass":"wholeFiles","Counted":false,"RetainedLogicalBytes":null},
                    {"ContentClass":"workItemText","Counted":false,"RetainedLogicalBytes":null},
                    {"ContentClass":"artifactPayloads","Counted":false,"RetainedLogicalBytes":null}
                ]
            }"""
                ownerId
                organizationId
                repositoryId

        let body = sprintf """{"ReturnValue":%s,"EventTime":"2026-11-28T18:04:12Z","CorrelationId":"%s","Properties":{}}""" reading correlationId
        let exitCode, output, requests = runUsage "200 OK" "application/json" body
        Assert.That(exitCode, Is.Zero, output)
        assertOneRead requests
        let printed = JsonNode.Parse output
        Assert.That(JsonNode.DeepEquals(printed["ReturnValue"], JsonNode.Parse reading), Is.True, output)
        Assert.That(printed[ "CorrelationId" ].GetValue<string>(), Is.EqualTo correlationId)

    /// A denial and an expired deadline fail the command with the server's own message, so a caller can tell a refusal
    /// from a read worth retrying. The entry denial is plain text and the deadline is a GraceError. Neither prints usage.
    [<TestCase("403 Forbidden", "Forbidden.")>]
    [<TestCase("503 Service Unavailable", "Permission could not be checked in time. Retry the request.")>]
    member _.``a denial and an expired deadline keep their messages through the SDK and CLI``(status: string, message: string) =
        let contentType, body =
            if status.StartsWith "403" then
                "text/plain; charset=utf-8", message
            else
                "application/json", serialize (GraceError.Create message correlationId)

        let exitCode, output, requests = runUsage status contentType body
        Assert.That(exitCode, Is.Not.Zero, output)
        assertOneRead requests
        let printed = JsonNode.Parse(output).AsObject()
        Assert.That(printed[ "Error" ].GetValue<string>(), Is.EqualTo message)
        Assert.That(printed[ "CorrelationId" ].GetValue<string>(), Is.EqualTo correlationId)
        Assert.That(printed.ContainsKey "ReturnValue", Is.False, output)
