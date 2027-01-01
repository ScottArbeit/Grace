namespace Grace.CLI.Tests

open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Helpers for tests in which GRACE_SERVER_URI names one server and graceconfig.json names another.
module ServerSelection =

    /// Runs the action with the address of a server that no command may contact, then fails if one did.
    /// The server closes every connection at once, so a command that uses it fails quickly.
    let withUncontactedServer (action: string -> unit) =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()
        use stop = new CancellationTokenSource()
        let contacts = ref 0

        let server =
            task {
                try
                    while true do
                        use! _client = listener.AcceptTcpClientAsync stop.Token
                        Interlocked.Increment contacts |> ignore
                with :? OperationCanceledException ->
                    ()
            }

        let mutable failure: exn = null

        try
            action $"http://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}"
        with ex ->
            failure <- ex

        stop.Cancel()
        server.GetAwaiter().GetResult()

        // A connection can still be queued when the loop stops.
        while listener.Pending() do
            use _client = listener.AcceptTcpClient()
            Interlocked.Increment contacts |> ignore

        Assert.That(contacts.Value, Is.Zero, $"A command contacted the server in graceconfig.json instead of GRACE_SERVER_URI. {failure}")

        if not (isNull failure) then
            Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw()

    /// Rewrites graceconfig.json so that it names the given server.
    let configureServer (root: string) (uri: string) =
        let configuration = Current()
        configuration.ServerUri <- uri
        saveConfigFile (Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) configuration

    /// Prepares the real CLI to run as its own process, with a made-up token and GRACE_SERVER_URI set for that process only.
    let startInfo (root: string) (environmentUri: string) (arguments: string list) =
        let startInfo =
            ProcessStartInfo("dotnet", WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

        for argument in Path.Combine(AppContext.BaseDirectory, "grace.dll") :: arguments do
            startInfo.ArgumentList.Add argument

        startInfo.Environment[Constants.EnvironmentVariables.GraceToken] <-
            Grace.Types.PersonalAccessToken.formatToken "server-selection" (Guid.NewGuid()) (Array.zeroCreate 32)

        startInfo.Environment[Constants.EnvironmentVariables.GraceServerUri] <- environmentUri
        // A proxy on the developer's computer must not receive requests for the stand-in servers.
        startInfo.Environment["NO_PROXY"] <- "127.0.0.1"
        TestUserDirectory.addTo startInfo
        startInfo

    /// Starts an HttpListener on a free loopback port and returns it with its address. HttpListener can't bind port 0, so this
    /// tries up to 20 random ports until one binds, instead of choosing a port and releasing it first.
    let startListener () =
        let rec attempt remaining =
            let uri = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}"
            let listener = new HttpListener()
            listener.Prefixes.Add(uri + "/")

            try
                listener.Start()
                listener, uri
            with :? HttpListenerException when remaining > 1 ->
                listener.Close()
                attempt (remaining - 1)

        attempt 20

    /// Ends each SignalR JSON message.
    let private recordSeparator = "\u001e"

    /// Sends one SignalR message over Server-Sent Events.
    let private sendEvent (events: HttpListenerResponse) (message: string) =
        task {
            do! events.OutputStream.WriteAsync(ReadOnlyMemory(Encoding.UTF8.GetBytes $"data: {message}{recordSeparator}\r\n\r\n"))
            do! events.OutputStream.FlushAsync()
        }

    /// Stands in for Grace Server and its notification hub. After the SignalR handshake the hub sends one server message.
    let serveNotifications (listener: HttpListener) (repositoryId: RepositoryId) (requests: ConcurrentQueue<string>) (message: string) =
        task {
            let mutable events: HttpListenerResponse = null

            try
                while listener.IsListening do
                    let! context = listener.GetContextAsync()
                    let route = context.Request.Url.AbsolutePath
                    requests.Enqueue $"{context.Request.HttpMethod} {route}"
                    use reader = new StreamReader(context.Request.InputStream)
                    let! body = reader.ReadToEndAsync()

                    if route = "/notifications" && context.Request.HttpMethod = "GET" then
                        events <- context.Response
                        events.ContentType <- "text/event-stream"
                        events.SendChunked <- true
                        do! events.OutputStream.WriteAsync(ReadOnlyMemory(Encoding.UTF8.GetBytes ":\r\n\r\n"))
                        do! events.OutputStream.FlushAsync()
                    else
                        let answer =
                            match route.ToLowerInvariant() with
                            | "/notifications/negotiate" ->
                                """{"negotiateVersion":1,"connectionId":"watch","connectionToken":"watch","availableTransports":[{"transport":"ServerSentEvents","transferFormats":["Text"]}]}"""
                            | "/notifications" -> String.Empty
                            | "/libraries/catalog/get" ->
                                serialize (
                                    GraceReturnValue.Create
                                        (Grace.Types.Library.LibraryCatalogDto.CreateInitial(repositoryId, getCurrentInstant (), "test"))
                                        "server-selection"
                                )
                            | _ -> null

                        // Watch keeps running when it can't read its Branch, which this test doesn't need.
                        if isNull answer then
                            context.Response.StatusCode <- 404

                        context.Response.ContentType <- "application/json"
                        context.Response.Close(Encoding.UTF8.GetBytes(string answer), true)

                        if route = "/notifications" then
                            for text in body.Split(recordSeparator, StringSplitOptions.RemoveEmptyEntries) do
                                use call = JsonDocument.Parse text

                                match call.RootElement.TryGetProperty "protocol", call.RootElement.TryGetProperty "invocationId" with
                                | (true, _), _ ->
                                    do! sendEvent events "{}"
                                    do! sendEvent events $$"""{"type":1,"target":"ServerToClientMessage","arguments":["{{message}}"]}"""
                                | _, (true, id) -> do! sendEvent events $$"""{"type":3,"invocationId":"{{id.GetString()}}"}"""
                                | _ -> ()
            with
            // Stopping the listener or Watch ends the conversation.
            | :? HttpListenerException
            | :? ObjectDisposedException -> ()
        }
