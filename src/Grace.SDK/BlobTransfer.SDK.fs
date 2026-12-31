namespace Grace.SDK

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Grace.Shared.Utilities

/// Tracks inactivity separately for each Blob request, including Azure retries and range recovery.
module internal BlobTransfer =
    /// Only completed body I/O extends the time available for this attempt.
    type Deadline(clock: TimeProvider, interval: TimeSpan, caller: CancellationToken) =
        let source = new CancellationTokenSource(interval, clock)
        let registration = caller.Register(fun () -> source.Cancel())
        let token = source.Token
        /// Cancel pending I/O on idle expiry or caller cancellation.
        member _.Token = token

        /// Ignore empty operations, including zero-length stream probes.
        member _.Progress(count) =
            if count > 0 then
                source.CancelAfter(interval)

        /// Caller cancellation takes precedence over an idle timeout.
        member _.Expired = token.IsCancellationRequested && not caller.IsCancellationRequested
        /// Report idle time separately from a caller cancellation.
        member _.Timeout = TimeoutException($"No Blob transfer progress for {interval}.")

        /// Release the timer at EOF even when Azure retains the response.
        member _.Stop() =
            registration.Dispose()
            source.Dispose()

        interface IDisposable with
            member this.Dispose() = this.Stop()

    /// The response owns its stream and deadline. The request borrows the socket's write stream.
    type ProgressStream(inner: Stream, deadline: Deadline, response: HttpContent option) =
        inherit Stream()
        override _.CanRead = inner.CanRead
        override _.CanWrite = inner.CanWrite
        override _.CanSeek = false
        override _.Length = raise (NotSupportedException())

        override _.Position
            with get () = raise (NotSupportedException())
            and set _ = raise (NotSupportedException())

        override _.SetLength _ = raise (NotSupportedException())
        override _.Seek(_, _) = raise (NotSupportedException())
        override _.Flush() = inner.Flush()
        override _.FlushAsync(token) = inner.FlushAsync(token)

        override _.ReadAsync(buffer: Memory<byte>, token) =
            ValueTask<int>(
                backgroundTask {
                    use linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token)

                    try
                        let! count = inner.ReadAsync(buffer, linked.Token)

                        if count = 0 && not buffer.IsEmpty then
                            deadline.Stop()
                        else
                            deadline.Progress(count)

                        return count
                    with _ when deadline.Expired && not token.IsCancellationRequested ->
                        return raise (IOException("Blob read timed out.", deadline.Timeout))
                }
            )

        override this.ReadAsync(bytes, offset, count, token) = this.ReadAsync(Memory<byte>(bytes, offset, count), token).AsTask()
        override this.Read(bytes, offset, count) = this.ReadAsync(bytes, offset, count, CancellationToken.None).GetAwaiter().GetResult()

        override _.WriteAsync(buffer: ReadOnlyMemory<byte>, token) =
            ValueTask(
                backgroundTask {
                    use linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token)
                    // A buffered upload may arrive in a single write. Observe completed chunks without adding requests.
                    let mutable remaining = buffer

                    while not remaining.IsEmpty do
                        let size = min remaining.Length 65536
                        do! inner.WriteAsync(remaining.Slice(0, size), linked.Token)
                        deadline.Progress(size)
                        remaining <- remaining.Slice(size)
                }
                :> Task
            )

        override this.WriteAsync(bytes, offset, count, token) = this.WriteAsync(ReadOnlyMemory<byte>(bytes, offset, count), token).AsTask()
        override this.Write(bytes, offset, count) = this.WriteAsync(bytes, offset, count, CancellationToken.None).GetAwaiter().GetResult()

        override _.Dispose(disposing) =
            if disposing then
                response
                |> Option.iter (fun content ->
                    deadline.Stop()
                    content.Dispose())

            base.Dispose(disposing)

    /// Preserve Azure's content headers and length without buffering or taking ownership of its request.
    type private Upload(content: HttpContent, deadline: Deadline) =
        inherit HttpContent()

        do
            for header in content.Headers do
                base.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore

        override _.TryComputeLength(length) =
            let size = content.Headers.ContentLength
            length <- size.GetValueOrDefault()
            size.HasValue

        override _.SerializeToStreamAsync(stream, context) =
            task {
                use output = new ProgressStream(stream, deadline, None)
                do! content.CopyToAsync(output, context, deadline.Token)
            }
            :> Task

    /// The shared handler owns the connection pool. Azure owns retry delays between calls to SendAsync.
    type private Handler(clock, inner: HttpMessageHandler, interval) =
        inherit HttpMessageHandler()
        let sender = new HttpMessageInvoker(inner, false)

        override _.Dispose(disposing) =
            if disposing then
                sender.Dispose()

            base.Dispose(disposing)

        override _.SendAsync(request, caller) =
            task {
                let deadline = new Deadline(clock, interval, caller)
                let mutable reading = false

                try
                    try
                        let original = request.Content
                        use upload = if isNull original then null else new Upload(original, deadline) :> HttpContent

                        let! response =
                            task {
                                try
                                    if not (isNull upload) then
                                        request.Content <- upload

                                    return! sender.SendAsync(request, deadline.Token)
                                finally
                                    request.Content <- original
                            }

                        try
                            let content = response.Content

                            if
                                request.Method <> HttpMethod.Head
                                && content.Headers.ContentLength <> Nullable 0L
                            then
                                let! stream = content.ReadAsStreamAsync(deadline.Token)
                                let wrapped = new StreamContent(new ProgressStream(stream, deadline, Some content))

                                for header in content.Headers do
                                    wrapped.Headers.TryAddWithoutValidation(header.Key, header.Value) |> ignore

                                response.Content <- wrapped
                                reading <- true

                            return response
                        with ex ->
                            response.Dispose()
                            return raise ex
                    with _ when deadline.Expired ->
                        return raise (HttpRequestException("Blob request timed out.", deadline.Timeout))
                finally
                    if not reading then
                        deadline.Stop()
            }

    /// Use the same idle interval for whole-file uploads and ContentBlock downloads.
    let idleTimeout = TimeSpan.FromSeconds 60.

    /// Reuse Grace's tracing and correlation headers without changing ordinary Grace requests.
    let createClientWithClock clock handler interval correlationId =
        use defaults = getHttpClient correlationId

        let client =
            new HttpClient(new Handler(clock, handler, interval), Timeout = Timeout.InfiniteTimeSpan, DefaultRequestVersion = defaults.DefaultRequestVersion)

        for header in defaults.DefaultRequestHeaders do
            client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value)
            |> ignore

        client

    /// Measure Blob inactivity with the system clock outside tests.
    let createClient handler interval correlationId = createClientWithClock TimeProvider.System handler interval correlationId
