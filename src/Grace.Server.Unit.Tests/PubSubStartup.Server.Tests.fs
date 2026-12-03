namespace Grace.Server.Tests

open Grace.Server
open Grace.Shared
open Grace.Shared.Constants
open Grace.Types.Common
open Microsoft.Extensions.Configuration
open NUnit.Framework
open System
open System.IO

/// Covers Grace Server's Service Bus startup settings without booting Aspire or Service Bus.
[<NonParallelizable>]
type PubSubStartupTests() =

    /// Lists the Service Bus settings these tests change, so each test can restore them.
    let serviceBusKeys =
        [|
            Constants.EnvironmentVariables.GracePubSubSystem
            Constants.EnvironmentVariables.DebugEnvironment
            Constants.EnvironmentVariables.AzureStorageAccountName
            Constants.EnvironmentVariables.AzureStorageKey
            Constants.EnvironmentVariables.AzureServiceBusConnectionString
            Constants.EnvironmentVariables.AzureServiceBusNamespace
            Constants.EnvironmentVariables.AzureServiceBusTopic
            Constants.EnvironmentVariables.AzureServiceBusSubscription
        |]

    /// Runs an assertion with the given Service Bus settings, then restores every changed process value.
    let withServiceBusSettings (values: (string * string) list) assertion =
        let previous =
            serviceBusKeys
            |> Array.map (fun key -> key, Environment.GetEnvironmentVariable key)

        try
            serviceBusKeys
            |> Array.iter (fun key -> Environment.SetEnvironmentVariable(key, null))

            values
            |> List.iter (fun (key, value) -> Environment.SetEnvironmentVariable(key, value))

            assertion ()
        finally
            previous
            |> Array.iter (fun (key, value) -> Environment.SetEnvironmentVariable(key, value))

    /// Marks every secret part of the synthetic connection string; the pub-sub startup step must never write it.
    let syntheticMarker = "SYNTHETIC-1199-MARKER"

    /// A synthetic Service Bus connection string whose key name and key both carry the marker.
    let syntheticConnectionString =
        $"Endpoint=sb://grace-1199-synthetic.servicebus.windows.net/;SharedAccessKeyName={syntheticMarker}-NAME;SharedAccessKey={syntheticMarker}-KEY"

    /// Runs Grace Server's configuration and pub-sub startup steps on their own, returning what they wrote to the
    /// console and the settings they return, then restores the previous configuration. Grace.Server.Tests runs these
    /// steps through Grace.Server's real startup in a child process.
    let captureStartupStepOutput () =
        let previousOut = Console.Out
        let previousConfiguration = ApplicationContext.Configuration()
        use writer = new StringWriter()

        try
            Console.SetOut writer

            ApplicationContext.setConfiguration (
                ConfigurationBuilder()
                    .AddEnvironmentVariables()
                    .Build()
            )

            let settings = ApplicationContext.loadPubSubSettings ()
            writer.ToString(), settings
        finally
            Console.SetOut previousOut
            ApplicationContext.setConfiguration previousConfiguration

    /// Checks one projected field: the marker's absence first, as a boolean, so a failure never prints it, then the
    /// exact safe text. Cases are named by their position only.
    let assertProjected (describe: string -> string) (cases: (string * string) list) =
        for index, (value, expected) in List.indexed cases do
            let shown = describe value
            Assert.That(shown.Contains(syntheticMarker), Is.False, $"Case {index} shows the marker.")
            Assert.That(shown, Is.EqualTo(expected), $"Case {index}.")

    /// Verifies the pub-sub startup step, with DebugLocal Service Bus settings, writes a summary of the operational
    /// fields and never the connection string, while the settings it returns for clients keep it unchanged.
    [<Test>]
    member _.PubSubStartupStepSummarizesServiceBusWithoutTheConnectionString() =
        withServiceBusSettings
            [
                Constants.EnvironmentVariables.GracePubSubSystem, nameof GracePubSubSystem.AzureServiceBus
                Constants.EnvironmentVariables.DebugEnvironment, "Local"
                Constants.EnvironmentVariables.AzureServiceBusConnectionString, syntheticConnectionString
                Constants.EnvironmentVariables.AzureServiceBusNamespace, "grace-1199-synthetic"
                Constants.EnvironmentVariables.AzureServiceBusTopic, "graceeventstream"
                Constants.EnvironmentVariables.AzureServiceBusSubscription, "grace-server"
            ]
            (fun () ->
                let output, settings = captureStartupStepOutput ()
                let serviceBus = settings.AzureServiceBus.Value

                let authentication =
                    if serviceBus.UseManagedIdentity then
                        "managed identity"
                    else
                        "connection string"

                // Booleans, so a failure never prints the synthetic connection string.
                Assert.That(output.Contains(syntheticMarker), Is.False, "The startup step wrote the marker.")
                Assert.That(output.Contains("SharedAccessKey"), Is.False, "The startup step wrote a connection-string key.")

                Assert.That(
                    output,
                    Does.Contain(
                        $"Grace pub-sub: provider AzureServiceBus; namespace grace-1199-synthetic.servicebus.windows.net; topic graceeventstream; subscription grace-server; authentication {authentication}."
                    )
                )

                Assert.That(serviceBus.ConnectionString, Is.EqualTo(syntheticConnectionString))
                Assert.That(serviceBus.FullyQualifiedNamespace, Is.EqualTo("grace-1199-synthetic.servicebus.windows.net")))

    /// Verifies the startup summary names each operational field and the authentication mode, and nothing else.
    [<Test>]
    member _.StartupSummaryListsOnlyOperationalFields() =
        let serviceBus =
            {
                ConnectionString = syntheticConnectionString
                FullyQualifiedNamespace = "grace-1199-synthetic.servicebus.windows.net"
                TopicName = "graceeventstream"
                SubscriptionName = "grace-server"
                UseManagedIdentity = false
            }

        let describe serviceBus = ApplicationContext.describePubSubSettings { System = GracePubSubSystem.AzureServiceBus; AzureServiceBus = Some serviceBus }

        // Checked first, so a failing equality below never prints the synthetic connection string.
        Assert.That((describe serviceBus).Contains(syntheticMarker), Is.False, "The summary shows the marker.")

        Assert.That(
            describe serviceBus,
            Is.EqualTo(
                "Grace pub-sub: provider AzureServiceBus; namespace grace-1199-synthetic.servicebus.windows.net; topic graceeventstream; subscription grace-server; authentication connection string."
            )
        )

        Assert.That(
            describe { serviceBus with ConnectionString = String.Empty; UseManagedIdentity = true },
            Is.EqualTo(
                "Grace pub-sub: provider AzureServiceBus; namespace grace-1199-synthetic.servicebus.windows.net; topic graceeventstream; subscription grace-server; authentication managed identity."
            )
        )

        Assert.That(ApplicationContext.describePubSubSettings GracePubSubSettings.Empty, Is.EqualTo("Grace pub-sub: provider UnknownPubSubProvider."))

    /// Verifies the summary shows a Service Bus namespace as its host and optional port only. User information, plain or
    /// escaped, and path, query, and fragment are dropped; Unicode hosts are spelled in ASCII and IPv6 zones dropped. A
    /// value with a control character, an encoded delimiter in its host, a host that isn't a plain DNS name or IP
    /// address, or a port outside 1 to 65535 shows a fixed placeholder, as do empty, blank, and null values.
    [<Test>]
    member _.StartupSummaryShowsOnlyTheNamespaceHostAndPort() =
        let hidden = "<not a host name>"
        let m = syntheticMarker

        assertProjected
            ApplicationContext.describeServiceBusNamespace
            [
                "grace-1199-synthetic.servicebus.windows.net", "grace-1199-synthetic.servicebus.windows.net"
                "Grace-1199-Synthetic.ServiceBus.Windows.Net", "grace-1199-synthetic.servicebus.windows.net"
                "127.0.0.1:5672", "127.0.0.1:5672"
                "localhost:5672", "localhost:5672"
                "[::1]:5672", "[::1]:5672"
                "例え.jp", "xn--r8jz45g.jp"
                $"grace1199:{m}-PASS@127.0.0.1:5672", "127.0.0.1:5672"
                $"{m}-USER@grace-1199-synthetic.servicebus.windows.net", "grace-1199-synthetic.servicebus.windows.net"
                $"grace1199%%3A{m}-PASS@127.0.0.1:5672", "127.0.0.1:5672"
                $"grace1199:{m}%%2F%%40@127.0.0.1:5672", "127.0.0.1:5672"
                $"127.0.0.1:5672/{m}-PATH", "127.0.0.1:5672"
                $"127.0.0.1:5672/?{m}-QUERY=1", "127.0.0.1:5672"
                $"127.0.0.1:5672/#{m}-FRAGMENT", "127.0.0.1:5672"
                $"[fe80::1%%25{m}]:5672", "[fe80::1]:5672"
                $"127.0.0.1%%2F{m}", hidden
                $"127.0.0.1%%40{m}", hidden
                $"{m}%%2Ehost.example", hidden
                $"127.0.0.1:5672\n{m}", hidden
                $"127.0.0.1:5672\r\n{m}", hidden
                "127.0.0.1:5672\t", hidden
                $"127.0.0.1\u0000{m}", hidden
                $"grace1199:{m}\n@127.0.0.1", hidden
                $"grace1199:{m}-PASS@", hidden
                $"{m} PASS", hidden
                $"{m};SharedAccessKey=PASS", hidden
                "grace_1199.example", hidden
                "127.0.0.1:0", hidden
                "127.0.0.1:65536", hidden
                "127.0.0.1:99999", hidden
                "127.0.0.1:+1", hidden
                "127.0.0.1: 80", hidden
                String('a', 300) + ".example", hidden
                "   ", hidden
                String.Empty, hidden
                null, hidden
            ]

    /// Verifies the summary shows a topic only when it meets Azure's topic naming rule: 1 to 260 ASCII letters, digits,
    /// periods, hyphens, underscores, and slashes, starting and ending with a letter or digit. Anything else, including
    /// connection-string fragments, control characters, encoded text, and empty or null values, shows a placeholder.
    [<Test>]
    member _.StartupSummaryShowsOnlyAValidTopicName() =
        let hidden = "<not a valid topic name>"
        let m = syntheticMarker

        assertProjected
            ApplicationContext.describeServiceBusTopic
            [
                "graceeventstream", "graceeventstream"
                "grace-test-0123abcd", "grace-test-0123abcd"
                "grace_events.v1/orders", "grace_events.v1/orders"
                "a", "a"
                String('t', 260), String('t', 260)
                String('t', 261), hidden
                "-grace", hidden
                "grace.", hidden
                "/grace", hidden
                $"grace;SharedAccessKey={m}", hidden
                $"grace\n{m}", hidden
                $"grace\t{m}", hidden
                $"grace {m}", hidden
                $"grace%%3B{m}", hidden
                $"grace@{m}", hidden
                "grâce", hidden
                String.Empty, hidden
                null, hidden
            ]

    /// Verifies the summary shows a subscription only when it meets Azure's subscription naming rule: 1 to 50 ASCII
    /// letters, digits, periods, hyphens, and underscores, starting and ending with a letter or digit. Slashes,
    /// connection-string fragments, control characters, and empty or null values show a placeholder.
    [<Test>]
    member _.StartupSummaryShowsOnlyAValidSubscriptionName() =
        let hidden = "<not a valid subscription name>"
        let m = syntheticMarker

        assertProjected
            ApplicationContext.describeServiceBusSubscription
            [
                "grace-server", "grace-server"
                "grace_server.tests", "grace_server.tests"
                String('s', 50), String('s', 50)
                String('s', 51), hidden
                "grace/server", hidden
                "_grace", hidden
                $"grace-server;SharedAccessKey={m}", hidden
                $"grace-server\t{m}", hidden
                $"grace-server\r\n{m}", hidden
                String.Empty, hidden
                null, hidden
            ]

    /// Verifies the pub-sub startup step, given an Endpoint with user information, path, query, and fragment and a topic
    /// and subscription that carry connection-string fragments, writes only the namespace host and fixed placeholders,
    /// while the settings it returns for clients keep every value exactly as configured.
    [<Test>]
    member _.PubSubStartupStepProjectsHazardousSettingsWithoutChangingThem() =
        let m = syntheticMarker
        let rawNamespace = $"grace1199:{m}-PASS@grace-1199-synthetic.servicebus.windows.net/{m}-PATH?{m}-QUERY=1#{m}-FRAGMENT"

        let connectionString = $"Endpoint=sb://{rawNamespace};SharedAccessKeyName={m}-NAME;SharedAccessKey={m}-KEY"

        let topic = $"graceeventstream;SharedAccessKey={m}-TOPIC"
        let subscription = $"grace-server\n{m}-SUBSCRIPTION"

        withServiceBusSettings
            [
                Constants.EnvironmentVariables.GracePubSubSystem, nameof GracePubSubSystem.AzureServiceBus
                Constants.EnvironmentVariables.DebugEnvironment, "Local"
                Constants.EnvironmentVariables.AzureServiceBusConnectionString, connectionString
                Constants.EnvironmentVariables.AzureServiceBusTopic, topic
                Constants.EnvironmentVariables.AzureServiceBusSubscription, subscription
            ]
            (fun () ->
                let output, settings = captureStartupStepOutput ()
                let serviceBus = settings.AzureServiceBus.Value

                // Booleans, so a failure never prints the synthetic values.
                Assert.That(output.Contains(m), Is.False, "The startup step wrote the marker.")
                Assert.That(output.Contains("grace1199"), Is.False, "The startup step wrote the Endpoint's user information.")

                let authentication =
                    if serviceBus.UseManagedIdentity then
                        "managed identity"
                    else
                        "connection string"

                Assert.That(
                    output.Contains(
                        $"Grace pub-sub: provider AzureServiceBus; namespace grace-1199-synthetic.servicebus.windows.net; topic <not a valid topic name>; subscription <not a valid subscription name>; authentication {authentication}."
                    ),
                    Is.True,
                    "The startup step wrote the projected summary."
                )

                Assert.That(serviceBus.ConnectionString = connectionString, Is.True, "The client connection string changed.")
                Assert.That(serviceBus.FullyQualifiedNamespace = rawNamespace, Is.True, "The namespace setting changed.")
                Assert.That(serviceBus.TopicName = topic, Is.True, "The topic setting changed.")
                Assert.That(serviceBus.SubscriptionName = subscription, Is.True, "The subscription setting changed."))

    /// Verifies Grace Server accepts Service Bus with only the Grace event topic and subscription configured.
    [<Test>]
    member _.StartupValidationAcceptsServiceBusWithOnlyGraceEventSettings() =
        withServiceBusSettings
            [
                Constants.EnvironmentVariables.GracePubSubSystem, nameof GracePubSubSystem.AzureServiceBus
                Constants.EnvironmentVariables.DebugEnvironment, "Local"
                Constants.EnvironmentVariables.AzureStorageKey, "Zm9v"
                Constants.EnvironmentVariables.AzureServiceBusConnectionString,
                "Endpoint=sb://localhost/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE"
                Constants.EnvironmentVariables.AzureServiceBusNamespace, "sbemulatorns"
                Constants.EnvironmentVariables.AzureServiceBusTopic, "graceeventstream"
                Constants.EnvironmentVariables.AzureServiceBusSubscription, "grace-server"
            ]
            (fun () ->
                let settings = ApplicationContext.configurePubSubSettings ()

                Assert.That(settings.AzureServiceBus.IsSome, Is.True)
                Assert.That(settings.AzureServiceBus.Value.TopicName, Is.EqualTo("graceeventstream"))
                Assert.That(settings.AzureServiceBus.Value.SubscriptionName, Is.EqualTo("grace-server")))

    /// Verifies that DebugAzure Service Bus can use a connection string without a separate namespace setting.
    [<Test>]
    member _.StartupValidationAcceptsConnectionStringOnlyServiceBusNamespace() =
        let connectionString = "Endpoint=sb://grace-debug.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE"

        withServiceBusSettings
            [
                Constants.EnvironmentVariables.GracePubSubSystem, nameof GracePubSubSystem.AzureServiceBus
                Constants.EnvironmentVariables.DebugEnvironment, "Azure"
                Constants.EnvironmentVariables.AzureStorageAccountName, "gracedebug"
                Constants.EnvironmentVariables.AzureStorageKey, "Zm9v"
                Constants.EnvironmentVariables.AzureServiceBusConnectionString, connectionString
                Constants.EnvironmentVariables.AzureServiceBusTopic, "graceeventstream"
                Constants.EnvironmentVariables.AzureServiceBusSubscription, "grace-server"
            ]
            (fun () ->
                let settings = ApplicationContext.configurePubSubSettings ()

                Assert.That(settings.AzureServiceBus.IsSome, Is.True)
                Assert.That(settings.AzureServiceBus.Value.ConnectionString, Is.EqualTo(connectionString))
                Assert.That(settings.AzureServiceBus.Value.FullyQualifiedNamespace, Is.EqualTo("grace-debug.servicebus.windows.net")))

    /// Verifies that the GraceEvent publisher keeps the event stream topic and event metadata shape.
    [<Test>]
    member _.GraceEventPublisherUsesEventTopicAndMetadata() =
        let servicesSource = File.ReadAllText(Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Actors", "Services.Actor.fs")))

        Assert.That(servicesSource, Does.Contain("CreateSender(pubSubSettings.AzureServiceBus.Value.TopicName)"))
        Assert.That(servicesSource, Does.Contain("message.Subject <- \"GraceEvent\""))
        Assert.That(servicesSource, Does.Contain("message.ApplicationProperties[ \"graceEventType\" ] <- getDiscriminatedUnionFullName graceEvent"))
