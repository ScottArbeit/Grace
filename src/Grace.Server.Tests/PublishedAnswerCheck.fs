namespace Grace.Server.Tests

open Grace.Authorization.Tests
open Grace.Server
open System
open System.Net.Http

/// Fails a request to a route with generated schemas when the running server's answer doesn't match the published OpenAPI
/// description, so a hosted test that calls one of these routes also checks the schemas generated for it (Issue #1758).
type PublishedAnswerCheck(inner: HttpMessageHandler) =
    inherit DelegatingHandler(inner)

    /// The checked-in description, read once.
    static let document = lazy (PublishedSchema.load "Grace.OpenAPI.yaml")

    /// Save the original bytes only in a private directory supplied for this run. Never replace an earlier answer.
    static member SaveForSdkDecoders(fileName: string, response: HttpResponseMessage) =
        task {
            match Environment.GetEnvironmentVariable "GRACE_SDK_RESPONSE_DIRECTORY" with
            | null
            | "" -> ()
            | directory ->
                let! bytes = response.Content.ReadAsByteArrayAsync()
                use stream = IO.File.Open(IO.Path.Combine(directory, fileName), IO.FileMode.CreateNew, IO.FileAccess.Write)
                stream.Write(bytes)
        }

    /// Creates a client for the shared server whose answers are checked.
    static member CreateClient(baseAddress: Uri) = new HttpClient(new PublishedAnswerCheck(new SocketsHttpHandler()), BaseAddress = baseAddress)

    /// Sends the request, then compares the answer. Reading the body here buffers it, so the test can still read it.
    override _.SendAsync(request, cancellationToken) =
        let answer = ``base``.SendAsync(request, cancellationToken)

        task {
            let! response = answer
            let path = request.RequestUri.AbsolutePath

            if PublishedApi.isGenerated path then
                let mutable isAccepted = false

                try
                    let! body = response.Content.ReadAsStringAsync cancellationToken

                    let mediaType =
                        match response.Content.Headers.ContentType with
                        | null -> "no content type"
                        | contentType -> contentType.MediaType

                    match PublishedSchema.answerDifferences document.Value request.Method.Method path (int response.StatusCode) mediaType body with
                    | [] -> isAccepted <- true
                    | found ->
                        let found = String.Join(Environment.NewLine, found)

                        invalidOp
                            $"{request.Method} {path} answered {int response.StatusCode}, and its published description doesn't match:{Environment.NewLine}{found}"
                finally
                    // The caller never receives a response this check refused.
                    if not isAccepted then
                        response.Dispose()

            return response
        }
