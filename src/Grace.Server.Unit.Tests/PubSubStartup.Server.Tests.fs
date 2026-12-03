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

    /// Marks every secret part of the synthetic connection string; startup output must never contain it.
    let syntheticMarker = "SYNTHETIC-1199-MARKER"

    /// A synthetic Service Bus connection string whose key name and key both carry the marker.
    let syntheticConnectionString =
        $"Endpoint=sb://grace-1199-synthetic.servicebus.windows.net/;SharedAccessKeyName={syntheticMarker}-NAME;SharedAccessKey={syntheticMarker}-KEY"

    /// Runs Grace Server's configuration and pub-sub startup steps, returning everything they wrote to the console and
    /// the settings startup installs, then restores the previous configuration.
    let captureStartupOutput () =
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

    /// Verifies the DebugLocal startup output summarizes Service Bus by its operational fields and never shows the
    /// connection string, while the settings startup installs for clients keep it unchanged.
    [<Test>]
    member _.DebugLocalStartupOutputSummarizesServiceBusWithoutTheConnectionString() =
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
                let output, settings = captureStartupOutput ()
                let serviceBus = settings.AzureServiceBus.Value

                let authentication =
                    if serviceBus.UseManagedIdentity then
                        "managed identity"
                    else
                        "connection string"

                Assert.That(output, Does.Not.Contain(syntheticMarker))
                Assert.That(output, Does.Not.Contain("SharedAccessKey"))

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
