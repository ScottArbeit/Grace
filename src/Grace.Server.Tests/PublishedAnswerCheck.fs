namespace Grace.Server.Tests

open Grace.Authorization.Tests
open Grace.Server
open System
open System.Net.Http

/// Fails a request to an /owner or /cache route when the running server's answer doesn't match the published OpenAPI
/// description, so every hosted test that calls one of these routes also checks the schemas generated for it (Issue #1758).
type PublishedAnswerCheck(inner: HttpMessageHandler) =
    inherit DelegatingHandler(inner)

    /// The checked-in description, read once.
    static let document = lazy (PublishedSchema.load "Grace.OpenAPI.yaml")

    /// Sends the request, then compares the answer. Reading the body here buffers it, so the test can still read it.
    override _.SendAsync(request, cancellationToken) =
        let answer = ``base``.SendAsync(request, cancellationToken)

        task {
            let! response = answer
            let path = request.RequestUri.AbsolutePath

            if PublishedApi.isGenerated path then
                let! body = response.Content.ReadAsStringAsync cancellationToken

                let mediaType =
                    match response.Content.Headers.ContentType with
                    | null -> "no content type"
                    | contentType -> contentType.MediaType

                match PublishedSchema.answerDifferences document.Value request.Method.Method path (int response.StatusCode) mediaType body with
                | [] -> ()
                | found ->
                    let found = String.Join(Environment.NewLine, found)

                    invalidOp
                        $"{request.Method} {path} answered {int response.StatusCode}, and its published description doesn't match:{Environment.NewLine}{found}"

            return response
        }
