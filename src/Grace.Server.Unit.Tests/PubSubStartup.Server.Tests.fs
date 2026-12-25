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

    /// The summary's fixed namespace text for connection-string authentication.
    let namespaceNotShown = "<not shown for connection-string authentication>"

    /// The namespace text the summary shows for settings returned by the startup step: the host for managed identity,
    /// or the fixed text for connection-string authentication. The process decides the mode once, when Grace's Azure
    /// environment is first read, so these tests expect whichever mode the step returned.
    let expectedNamespace (serviceBus: AzureServiceBusPubSubSettings) (host: string) = if serviceBus.UseManagedIdentity then host else namespaceNotShown

    /// Describes Service Bus settings with Grace's pub-sub summary.
    let describeServiceBus (serviceBus: AzureServiceBusPubSubSettings) =
        ApplicationContext.describePubSubSettings { System = GracePubSubSystem.AzureServiceBus; AzureServiceBus = Some serviceBus }

    /// Runs a description and returns its text, or the exception's type name only, so a test can assert that nothing
    /// threw without ever printing an exception message or the value that caused it.
    let attempt (describe: unit -> string) =
        try
            Ok(describe ())
        with
        | error -> Error(error.GetType().Name)

    /// Hosts that parse as a URI but that the IDN mapping rejects when the host is read, each carrying the marker:
    /// U+FF20 FULLWIDTH COMMERCIAL AT, U+FE6B SMALL COMMERCIAL AT, U+FF0F FULLWIDTH SOLIDUS, and U+2100 ACCOUNT OF.
    let idnRejectedNamespaces =
        [
            $"grace1199＠{syntheticMarker}.servicebus.windows.net"
            $"{syntheticMarker}＠127.0.0.1:5672"
            $"grace1199﹫{syntheticMarker}.servicebus.windows.net"
            $"grace1199／{syntheticMarker}.servicebus.windows.net"
            $"grace1199℀{syntheticMarker}.servicebus.windows.net"
        ]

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

                let shownNamespace = expectedNamespace serviceBus "grace-1199-synthetic.servicebus.windows.net"

                Assert.That(
                    output,
                    Does.Contain(
                        $"Grace pub-sub: provider AzureServiceBus; namespace {shownNamespace}; topic graceeventstream; subscription grace-server; authentication {authentication}."
                    )
                )

                Assert.That(serviceBus.ConnectionString, Is.EqualTo(syntheticConnectionString))
                Assert.That(serviceBus.FullyQualifiedNamespace, Is.EqualTo("grace-1199-synthetic.servicebus.windows.net")))

    /// Verifies the startup summary names each operational field and the authentication mode, and nothing else. The
    /// namespace shows its host for managed identity and fixed text for connection-string authentication.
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

        // Checked first, so a failing equality below never prints the synthetic connection string.
        Assert.That(
            (describeServiceBus serviceBus)
                .Contains(syntheticMarker),
            Is.False,
            "The summary shows the marker."
        )

        Assert.That(
            describeServiceBus serviceBus,
            Is.EqualTo(
                $"Grace pub-sub: provider AzureServiceBus; namespace {namespaceNotShown}; topic graceeventstream; subscription grace-server; authentication connection string."
            )
        )

        Assert.That(
            describeServiceBus { serviceBus with ConnectionString = String.Empty; UseManagedIdentity = true },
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

                let shownNamespace = expectedNamespace serviceBus "grace-1199-synthetic.servicebus.windows.net"

                Assert.That(
                    output.Contains(
                        $"Grace pub-sub: provider AzureServiceBus; namespace {shownNamespace}; topic <not a valid topic name>; subscription <not a valid subscription name>; authentication {authentication}."
                    ),
                    Is.True,
                    "The startup step wrote the projected summary."
                )

                Assert.That(serviceBus.ConnectionString = connectionString, Is.True, "The client connection string changed.")
                Assert.That(serviceBus.FullyQualifiedNamespace = rawNamespace, Is.True, "The namespace setting changed.")
                Assert.That(serviceBus.TopicName = topic, Is.True, "The topic setting changed.")
                Assert.That(serviceBus.SubscriptionName = subscription, Is.True, "The subscription setting changed."))

    /// Verifies a namespace that parses as a URI but whose host the IDN mapping rejects when it is read shows the fixed
    /// placeholder without throwing, on its own and in the managed-identity summary, and that the connection-string
    /// summary never reads it.
    [<Test>]
    member _.StartupSummaryShowsThePlaceholderForAHostTheIdnMappingRejectsWithoutThrowing() =
        let hidden = "<not a host name>"

        for index, value in List.indexed idnRejectedNamespaces do
            let serviceBus =
                {
                    ConnectionString = $"Endpoint=sb://{value}/;SharedAccessKeyName={syntheticMarker}-NAME;SharedAccessKey={syntheticMarker}-KEY"
                    FullyQualifiedNamespace = value
                    TopicName = "graceeventstream"
                    SubscriptionName = "grace-server"
                    UseManagedIdentity = false
                }

            let cases =
                [
                    "namespace", (fun () -> ApplicationContext.describeServiceBusNamespace value), hidden
                    "managed identity",
                    (fun () -> describeServiceBus { serviceBus with ConnectionString = String.Empty; UseManagedIdentity = true }),
                    $"Grace pub-sub: provider AzureServiceBus; namespace {hidden}; topic graceeventstream; subscription grace-server; authentication managed identity."
                    "connection string",
                    (fun () -> describeServiceBus serviceBus),
                    $"Grace pub-sub: provider AzureServiceBus; namespace {namespaceNotShown}; topic graceeventstream; subscription grace-server; authentication connection string."
                ]

            for name, describe, expected in cases do
                match attempt describe with
                | Error errorType -> Assert.Fail($"Case {index}, {name}: the description threw {errorType}.")
                | Ok shown ->
                    Assert.That(shown.Contains(syntheticMarker), Is.False, $"Case {index}, {name}: the description shows the marker.")
                    Assert.That(shown, Is.EqualTo(expected), $"Case {index}, {name}.")

    /// Verifies the connection-string summary shows the same fixed namespace text whatever the connection string holds,
    /// including the duplicate, reordered, differently cased, padded, and malformed Endpoint segments the Azure SDK
    /// resolves or rejects, while the namespace setting carries a DNS name with the marker that a projection would show.
    [<Test>]
    member _.ConnectionStringSummaryShowsNoNamespaceWhateverTheConnectionStringHolds() =
        let m = syntheticMarker
        let firstHost = $"{m}-first.servicebus.windows.net"
        let safeHost = "grace-1199-synthetic.servicebus.windows.net"
        let keys = $"SharedAccessKeyName={m}-NAME;SharedAccessKey={m}-KEY"

        let connectionStrings =
            [
                $"Endpoint=sb://{firstHost}/;Endpoint=sb://{safeHost}/;{keys}"
                $"Endpoint=sb://{safeHost}/;Endpoint=sb://{firstHost}/;{keys}"
                $"Endpoint=sb://{firstHost}/;{keys};Endpoint=sb://{safeHost}/"
                $"endpoint=sb://{firstHost}/;ENDPOINT=sb://{safeHost}/;{keys}"
                $" Endpoint = sb://{firstHost}/ ;Endpoint=sb://{safeHost}/;{keys}"
                $"Endpoint=sb://{firstHost}/;Endpoint=;{keys}"
                $"Endpoint=sb://{firstHost}/;Endpoint=sb://{m}\t.example/;{keys}"
                $"Endpoint=sb://grace1199＠{m}.servicebus.windows.net/;{keys}"
                $"Endpoint=sb://grace1199:{m}-PASS@{safeHost}/{m}-PATH?{m}-QUERY=1;{keys}"
                $"Endpoint=sb://{safeHost}/;EntityPath={m}-ENTITY;{keys}"
                keys
                $"{m}-GARBAGE"
                String.Empty
                null
            ]

        for index, connectionString in List.indexed connectionStrings do
            let serviceBus =
                {
                    ConnectionString = connectionString
                    FullyQualifiedNamespace = firstHost
                    TopicName = "graceeventstream"
                    SubscriptionName = "grace-server"
                    UseManagedIdentity = false
                }

            match attempt (fun () -> describeServiceBus serviceBus) with
            | Error errorType -> Assert.Fail($"Case {index}: the summary threw {errorType}.")
            | Ok shown ->
                Assert.That(
                    shown.IndexOf(m, StringComparison.OrdinalIgnoreCase)
                    >= 0,
                    Is.False,
                    $"Case {index}: the summary shows the marker."
                )

                Assert.That(
                    shown,
                    Is.EqualTo(
                        $"Grace pub-sub: provider AzureServiceBus; namespace {namespaceNotShown}; topic graceeventstream; subscription grace-server; authentication connection string."
                    ),
                    $"Case {index}."
                )

    /// Verifies why the connection-string summary shows no namespace: given duplicate Endpoint segments, the Azure SDK
    /// the clients and the hosted fixture's check use connects to the last one and accepts it, while Grace's namespace
    /// setting keeps the first. The startup step returns every setting unchanged and its summary shows neither host.
    [<Test>]
    member _.ConnectionStringClientsUseTheLastEndpointWhileTheNamespaceSettingKeepsTheFirst() =
        let m = syntheticMarker
        let firstHost = $"{m}-first.servicebus.windows.net"
        let safeHost = "grace-1199-synthetic.servicebus.windows.net"

        let connectionString = $"Endpoint=sb://{firstHost}/;Endpoint=sb://{safeHost}/;SharedAccessKeyName={m}-NAME;SharedAccessKey={m}-KEY"

        // The hosted fixture's check: the SDK's Endpoint host is an Azure Service Bus name and no entity path is set.
        let properties = Azure.Messaging.ServiceBus.ServiceBusConnectionStringProperties.Parse(connectionString)
        Assert.That(properties.Endpoint.Host = safeHost, Is.True, "The SDK did not resolve the last Endpoint.")
        Assert.That(properties.Endpoint.Host.EndsWith(".servicebus.windows.net", StringComparison.OrdinalIgnoreCase), Is.True)
        Assert.That(String.IsNullOrEmpty(properties.EntityPath), Is.True)

        withServiceBusSettings
            [
                Constants.EnvironmentVariables.GracePubSubSystem, nameof GracePubSubSystem.AzureServiceBus
                Constants.EnvironmentVariables.DebugEnvironment, "Local"
                Constants.EnvironmentVariables.AzureServiceBusConnectionString, connectionString
                Constants.EnvironmentVariables.AzureServiceBusTopic, "graceeventstream"
                Constants.EnvironmentVariables.AzureServiceBusSubscription, "grace-server"
            ]
            (fun () ->
                let output, settings = captureStartupStepOutput ()
                let serviceBus = settings.AzureServiceBus.Value

                // Booleans, so a failure never prints the synthetic values.
                Assert.That(serviceBus.ConnectionString = connectionString, Is.True, "The client connection string changed.")
                Assert.That(serviceBus.FullyQualifiedNamespace = firstHost, Is.True, "The namespace setting no longer keeps the first Endpoint.")
                Assert.That(serviceBus.TopicName = "graceeventstream", Is.True, "The topic setting changed.")
                Assert.That(serviceBus.SubscriptionName = "grace-server", Is.True, "The subscription setting changed.")

                // A process started with a Service Bus connection string always authenticates with it. This test process
                // settled its mode when it first read Grace's Azure environment, so the step's own output is checked
                // only when it settled on connection-string authentication; the contained startup tests check a fresh
                // Grace.Server process.
                let summary = describeServiceBus { serviceBus with UseManagedIdentity = false }

                let texts =
                    if serviceBus.UseManagedIdentity then
                        [ "summary", summary ]
                    else
                        [
                            "summary", summary
                            "startup step output", output
                        ]

                for name, text in texts do
                    Assert.That(
                        text.IndexOf(m, StringComparison.OrdinalIgnoreCase)
                        >= 0,
                        Is.False,
                        $"The {name} shows the marker."
                    )

                Assert.That(summary.Contains(safeHost), Is.False, "The summary shows the SDK's Endpoint host.")

                Assert.That(
                    summary,
                    Is.EqualTo(
                        $"Grace pub-sub: provider AzureServiceBus; namespace {namespaceNotShown}; topic graceeventstream; subscription grace-server; authentication connection string."
                    )
                ))

    /// Verifies the pub-sub startup step returns and logs UnknownPubSubProvider, without Service Bus settings, when no
    /// provider is set.
    [<Test>]
    member _.StartupUsesUnknownPubSubProviderWhenTheProviderIsUnset() =
        withServiceBusSettings [] (fun () ->
            let output, settings = captureStartupStepOutput ()

            Assert.That(settings, Is.EqualTo(GracePubSubSettings.Empty))
            Assert.That(output, Does.Contain("Grace pub-sub: provider UnknownPubSubProvider.")))

    /// Verifies a provider name Grace doesn't recognize has the same result as an unset provider.
    [<TestCase("")>]
    [<TestCase("SyntheticProvider")>]
    member _.StartupUsesUnknownPubSubProviderWhenTheProviderIsNotRecognized(provider: string) =
        withServiceBusSettings
            [
                Constants.EnvironmentVariables.GracePubSubSystem, provider
            ]
            (fun () ->
                let output, settings = captureStartupStepOutput ()

                Assert.That(settings, Is.EqualTo(GracePubSubSettings.Empty))
                Assert.That(output, Does.Contain("Grace pub-sub: provider UnknownPubSubProvider.")))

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
