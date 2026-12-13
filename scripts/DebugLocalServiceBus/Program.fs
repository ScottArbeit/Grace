// Creates and deletes an isolated DebugLocal stack's Service Bus topic with the Azure SDK, the same operations and
// options the hosted test harness uses (src/Grace.Server.Tests/AspireTestHost.fs). It reads the test namespace's
// connection string, the launcher's GRACE_TEST_SERVICEBUS_CONNECTION_STRING, from the first line of its standard input,
// starts no other process, and never prints the string or anything derived from its key. The launcher builds it before
// it hands it the string.
//
//   <connection string> | DebugLocalServiceBus describe
//   <connection string> | DebugLocalServiceBus create <topic>
//   <connection string> | DebugLocalServiceBus delete <topic> <namespace the topic was created in>
//
// Exit codes: 0 done, 2 bad setting or arguments, 3 the namespace differs from the one the topic was created in,
// 4 Service Bus refused or failed the request.
module DebugLocalServiceBus

open System
open System.Threading
open Azure.Messaging.ServiceBus
open Azure.Messaging.ServiceBus.Administration

let setting = "GRACE_TEST_SERVICEBUS_CONNECTION_STRING"
let subscription = "grace-server"
let lifetime = TimeSpan.FromHours 1.0
let lockDuration = TimeSpan.FromMinutes 1.0

let fail (code: int) (message: string) =
    eprintfn "%s" message
    exit code

/// Reads the test namespace's connection string and checks it the way the hosted harness does.
let readConnection () =
    let connection = stdin.ReadLine()

    if String.IsNullOrWhiteSpace connection then
        fail
            2
            $"Isolated DebugLocal needs {setting}: a Manage connection string for the Azure Service Bus test namespace."

    let properties =
        try
            ServiceBusConnectionStringProperties.Parse connection
        with
        | :? ArgumentException
        | :? FormatException -> fail 2 $"{setting} is not a valid Service Bus connection string."

    if
        isNull properties.Endpoint
        || not (properties.Endpoint.Host.EndsWith(".servicebus.windows.net", StringComparison.OrdinalIgnoreCase))
        || not (String.IsNullOrEmpty properties.EntityPath)
        || connection.Contains("UseDevelopmentEmulator=true", StringComparison.OrdinalIgnoreCase)
    then
        fail 2 $"{setting} must identify an Azure Service Bus namespace."

    connection, properties.Endpoint.Host.ToLowerInvariant()

/// Describes a Service Bus failure by kind and status only, so no service text reaches a log.
let describeFailure (ex: exn) =
    match ex with
    | :? ServiceBusException as sb -> $"{sb.GetType().Name} ({sb.Reason})"
    | :? Azure.RequestFailedException as rf -> $"{rf.GetType().Name} (HTTP {rf.Status})"
    | _ -> ex.GetType().Name

let topicOptions (topic: string) =
    CreateTopicOptions(topic, AutoDeleteOnIdle = lifetime, DefaultMessageTimeToLive = lifetime)

let subscriptionOptions (topic: string) =
    CreateSubscriptionOptions(topic, subscription, LockDuration = lockDuration, DefaultMessageTimeToLive = lifetime)

let isTopicName (topic: string) =
    topic.StartsWith("grace-test-", StringComparison.Ordinal)
    && topic.Length = "grace-test-".Length + 32
    && topic.Substring("grace-test-".Length)
       |> Seq.forall (fun c -> Char.IsAsciiHexDigitLower c || Char.IsAsciiDigit c)

[<EntryPoint>]
let main args =
    match args with
    | [| "describe" |] ->
        let _, ns = readConnection ()
        let topic = topicOptions "grace-test-00000000000000000000000000000000"
        let sub = subscriptionOptions topic.Name
        printfn "namespace=%s" ns
        printfn "topic.AutoDeleteOnIdle=%O" topic.AutoDeleteOnIdle
        printfn "topic.DefaultMessageTimeToLive=%O" topic.DefaultMessageTimeToLive
        printfn "subscription.Name=%s" sub.SubscriptionName
        printfn "subscription.LockDuration=%O" sub.LockDuration
        printfn "subscription.DefaultMessageTimeToLive=%O" sub.DefaultMessageTimeToLive

    | [| "create"; topic |] when isTopicName topic ->
        let connection, ns = readConnection ()
        use timeout = new CancellationTokenSource(TimeSpan.FromMinutes 1.0)
        let admin = ServiceBusAdministrationClient(connection)

        try
            admin
                .CreateTopicAsync(topicOptions topic, timeout.Token)
                .GetAwaiter()
                .GetResult()
            |> ignore

            admin
                .CreateSubscriptionAsync(subscriptionOptions topic, timeout.Token)
                .GetAwaiter()
                .GetResult()
            |> ignore
        with
        | ex -> fail 4 $"Creating topic {topic} in {ns} failed: {describeFailure ex}."

        printfn "namespace=%s" ns

    | [| "delete"; topic; expectedNamespace |] when isTopicName topic ->
        let connection, ns = readConnection ()

        if not (ns.Equals(expectedNamespace, StringComparison.OrdinalIgnoreCase)) then
            fail 3 $"Topic {topic} was created in {expectedNamespace}, but {setting} names {ns}; nothing was deleted."

        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
        let admin = ServiceBusAdministrationClient(connection)

        try
            admin
                .DeleteTopicAsync(topic, timeout.Token)
                .GetAwaiter()
                .GetResult()
            |> ignore

            printfn "deleted"
        with
        | :? ServiceBusException as ex when ex.Reason = ServiceBusFailureReason.MessagingEntityNotFound ->
            printfn "absent"
        | :? Azure.RequestFailedException as ex when ex.Status = 404 -> printfn "absent"
        | ex -> fail 4 $"Deleting topic {topic} in {ns} failed: {describeFailure ex}."

    | _ -> fail 2 "Usage: describe | create <grace-test-topic> | delete <grace-test-topic> <namespace>"

    0
