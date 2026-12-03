namespace Grace.Server.TestDiagnostics

open Grace.Server
open Grace.Server.Tests
open Grace.Shared
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO

/// Covers what the hosted test path shows from Grace.Server startup, using synthetic connection strings only. Grace.Server
/// runs in its own process during a hosted run, so these tests run its pub-sub startup step here with the environment
/// AspireTestHost injects, then pass that output through the fixture's startup and failure diagnostics.
[<TestFixture>]
[<NonParallelizable>]
type StartupSummaryDiagnosticsTests() =

    /// Marks every secret part of the synthetic connection strings; hosted output must never contain it.
    let marker = "SYNTHETIC-1199-MARKER"

    /// The synthetic Service Bus connection string a hosted run injects, with the marker in its key name and key.
    let serviceBusConnectionString =
        $"Endpoint=sb://grace-1199-synthetic.servicebus.windows.net/;SharedAccessKeyName={marker}-NAME;SharedAccessKey={marker}-KEY"

    /// The Service Bus settings AspireTestHost gives Grace.Server: its own connection string, an empty namespace, a
    /// per-run topic, and the server subscription.
    let serviceBusSettings =
        [
            Constants.EnvironmentVariables.GracePubSubSystem, nameof GracePubSubSystem.AzureServiceBus
            Constants.EnvironmentVariables.AzureServiceBusConnectionString, serviceBusConnectionString
            Constants.EnvironmentVariables.AzureServiceBusNamespace, String.Empty
            Constants.EnvironmentVariables.AzureServiceBusTopic, "grace-test-1199"
            Constants.EnvironmentVariables.AzureServiceBusSubscription, "grace-server"
        ]

    /// The Grace.Server resource environment of a hosted run, with a marker in every connection string's key.
    let hostedEnvironment (logDirectory: string) =
        [
            yield! serviceBusSettings
            Constants.EnvironmentVariables.DebugEnvironment, "Local"
            Constants.EnvironmentVariables.GraceLogDirectory, logDirectory
            Constants.EnvironmentVariables.AzureStorageConnectionString,
            $"DefaultEndpointsProtocol=http;AccountName=gracevcsdevelopment;AccountKey={marker}-STORAGE;BlobEndpoint=http://127.0.0.1:10000/gracevcsdevelopment;"
            Constants.EnvironmentVariables.AzureCosmosDBConnectionString, $"AccountEndpoint=https://127.0.0.1:8081/;AccountKey={marker}-COSMOS;"
        ]
        |> Map.ofList

    /// The startup summary Grace.Server should write for the hosted Service Bus settings.
    let expectedSummaryPrefix =
        "Grace pub-sub: provider AzureServiceBus; namespace grace-1199-synthetic.servicebus.windows.net; topic grace-test-1199; subscription grace-server; authentication "

    /// The process settings Grace.Server's pub-sub startup step reads here: the hosted Service Bus settings, plus the
    /// DebugLocal mode the hosted AppHost uses, which Grace's Azure settings need when this test initializes them.
    let serverProcessSettings =
        [
            yield! serviceBusSettings
            Constants.EnvironmentVariables.DebugEnvironment, "Local"
        ]

    /// Runs Grace.Server's pub-sub startup step with the hosted Service Bus settings and returns its console output,
    /// then restores the process environment and console it changed.
    let captureServerStartupOutput () =
        let previousEnvironment =
            serverProcessSettings
            |> List.map (fun (key, _) -> key, Environment.GetEnvironmentVariable key)

        try
            serverProcessSettings
            |> List.iter (fun (key, value) -> Environment.SetEnvironmentVariable(key, value))

            let previousOut = Console.Out
            use writer = new StringWriter()

            try
                Console.SetOut writer
                let settings = ApplicationContext.loadPubSubSettings ()
                Assert.That(settings.AzureServiceBus.Value.ConnectionString, Is.EqualTo(serviceBusConnectionString))
                writer.ToString()
            finally
                Console.SetOut previousOut
        finally
            previousEnvironment
            |> List.iter (fun (key, value) -> Environment.SetEnvironmentVariable(key, value))

    /// Splits captured console output into the lines Aspire would record for the resource.
    let toLines (output: string) =
        output.Split([| "\r\n"; "\n" |], StringSplitOptions.RemoveEmptyEntries)
        |> List.ofArray

    /// Runs an assertion with a temporary Grace.Server log directory, then deletes it.
    let withLogDirectory assertion =
        let logDirectory = Path.Combine(Path.GetTempPath(), $"grace-1199-{Guid.NewGuid():N}")
        Directory.CreateDirectory(logDirectory) |> ignore

        try
            assertion logDirectory
        finally
            Directory.Delete(logDirectory, true)

    /// Verifies the complete hosted startup output, the fixture's environment lines plus Grace.Server's own startup
    /// output, keeps the useful Service Bus fields and never shows a connection string's secrets.
    [<Test>]
    member _.HostedStartupOutputSummarizesServiceBusWithoutConnectionStringSecrets() =
        withLogDirectory (fun logDirectory ->
            let env = hostedEnvironment logDirectory
            let serverOutput = captureServerStartupOutput ()

            let output =
                String.Join(Environment.NewLine, AspireTestHost.FixtureDiagnostics.describeStartupEnvironment env)
                + Environment.NewLine
                + serverOutput

            Assert.That(output, Does.Not.Contain(marker))
            Assert.That(output, Does.Contain("ServiceBusEndpoint: sb://grace-1199-synthetic.servicebus.windows.net"))
            Assert.That(output, Does.Contain("AccountKey=***"))
            Assert.That(serverOutput, Does.Contain(expectedSummaryPrefix)))

    /// Verifies the failure raised when Grace.Server never reports healthy carries its startup summary in the resource
    /// log tail and the log file tail, and never a connection string's secrets.
    [<Test>]
    member _.HostedStartupFailureTailKeepsTheSummaryWithoutConnectionStringSecrets() =
        withLogDirectory (fun logDirectory ->
            let env = hostedEnvironment logDirectory
            let serverOutput = captureServerStartupOutput ()
            File.WriteAllText(Path.Combine(logDirectory, "grace-server.log"), serverOutput)

            let failure = AspireTestHost.FixtureDiagnostics.formatStartupFailure "State=Running; Health=Unhealthy" env (toLines serverOutput)

            Assert.That(failure, Does.Not.Contain(marker))
            Assert.That(failure, Does.Contain("Last grace-server logs:"))
            Assert.That(failure, Does.Contain("Latest Grace.Server log:"))
            Assert.That(failure, Does.Contain("ServiceBusEndpoint=sb://grace-1199-synthetic.servicebus.windows.net"))

            let summaryCount = failure.Split(expectedSummaryPrefix).Length - 1

            Assert.That(summaryCount, Is.EqualTo(2), "The summary appears in both the resource log tail and the log file tail."))
