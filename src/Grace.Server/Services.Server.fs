namespace Grace.Server

open Giraffe
open Grace.Actors
open Grace.Actors.Constants
open Grace.Actors.Extensions
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.ApplicationContext
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Parameters.Common
open Grace.Shared.Resources.Text
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Logging
open NodaTime
open Orleans
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Linq
open System.Net
open System.Threading.Tasks
open System.Text
open System.Text.Json

/// Contains Grace Server services behavior and supporting helpers.
module Services =

    let log = ApplicationContext.loggerFactory.CreateLogger("Server.Services")

    /// Defines the type of all server queries in Grace.
    ///
    /// Takes an HttpContext, the MaxCount of results to return, and the GrainProxy to use for the query, and returns a Task containing the return value.
    type QueryResult<'T, 'U when 'T :> IGrain> = HttpContext -> int -> 'T -> Task<'U>

    /// Gets the CorrelationId from HttpContext.Items.
    let getCorrelationId (context: HttpContext) = (context.Items[Constants.CorrelationId] :?> CorrelationId)

    /// Gets the GraceIds record from HttpContext.Items.
    let getGraceIds (context: HttpContext) =
        if context.Items.ContainsKey(nameof GraceIds) then
            context.Items[nameof GraceIds] :?> GraceIds
        else
            GraceIds.Default

    /// Gets try get header data needed by the server flow.
    let private tryGetHeader (context: HttpContext) headerName =
        match context.Request.Headers.TryGetValue headerName with
        | true, values when
            values.Count > 0
            && not (String.IsNullOrWhiteSpace values[0])
            ->
            Some(values[ 0 ].ToString())
        | _ -> None

    /// Derives CLI client metadata from request headers so emitted Grace events can identify their caller.
    let private tryCreateClientType (context: HttpContext) =
        match tryGetHeader context Constants.ClientTypeHeaderKey, tryGetHeader context Constants.ClientVersionHeaderKey with
        | Some clientType, Some clientVersion when clientType.Equals("CLI", StringComparison.OrdinalIgnoreCase) -> Some(ClientType.CLI clientVersion)
        | _ -> None

    /// Extracts the authenticated principal for event metadata, using `http` when no identity is attached.
    let private getPrincipalName (context: HttpContext) =
        if isNull context.User.Identity
           || String.IsNullOrWhiteSpace context.User.Identity.Name then
            "http"
        else
            context.User.Identity.Name

    /// Creates common metadata for Grace events.
    let createMetadata (context: HttpContext) : EventMetadata =
        let metadata =
            {
                Timestamp = getCurrentInstant ()
                CorrelationId =
                    context
                        .Items[ Constants.CorrelationId ]
                        .ToString()
                Principal = getPrincipalName context
                ClientType = tryCreateClientType context
                Properties = new Dictionary<string, string>()
            }

        let graceIds = getGraceIds context

        if graceIds.RepositoryId <> RepositoryId.Empty then
            metadata.Properties[ nameof RepositoryId ] <- $"{graceIds.RepositoryId}"

        metadata

    /// Binds and validates a JSON request body before handlers forward parameters to actors.
    let parse<'T when 'T :> CommonParameters> (context: HttpContext) =
        task {
            let! parameters = context.BindJsonAsync<'T>()

            if String.IsNullOrEmpty(parameters.CorrelationId) then
                parameters.CorrelationId <- getCorrelationId context

            return parameters
        }

    /// Parses the incoming request body into the provided type.
    let deserializeToType (requestBodyType: Type) (context: HttpContext) =
        task {
            try
                let! parameters = JsonSerializer.DeserializeAsync(context.Request.Body, requestBodyType, Constants.JsonSerializerOptions)

                if not <| isNull parameters then return Some parameters else return None
            with
            | ex -> return None
        }

    /// Adds common attributes to the current OpenTelemetry activity, and returns the result.
    let returnResult<'T> (statusCode: int) (result: 'T) (context: HttpContext) =
        task {
            try
                Activity
                    .Current
                    .AddTag("correlation_id", getCorrelationId context)
                    .AddTag("http.status_code", statusCode)
                |> ignore

                context.SetStatusCode(statusCode)

                //log.LogDebug("{CurrentInstant}: In returnResult: StatusCode: {statusCode}; result: {result}", getCurrentInstantExtended(), statusCode, serialize result)
                return! context.WriteJsonAsync(result) // .WriteJsonAsync() uses Grace's JsonSerializerOptions.
            with
            | ex -> return! context.WriteJsonAsync(GraceError.CreateWithException ex String.Empty (getCorrelationId context))
        }

    /// Adds common attributes to the current OpenTelemetry activity, and returns a 404 Not found status.
    let result404NotFound (context: HttpContext) =
        task {
            Activity
                .Current
                .AddTag("correlation_id", getCorrelationId context)
                .AddTag("http.status_code", StatusCodes.Status404NotFound)
            |> ignore

            context.SetStatusCode(StatusCodes.Status404NotFound)
            return Some context
        }

    /// Adds common attributes to the current OpenTelemetry activity, and returns the result with a 200 Ok status.
    let result200Ok<'T> = returnResult<'T> StatusCodes.Status200OK

    /// Adds common attributes to the current OpenTelemetry activity, and returns the result with a 400 Bad request status.
    let result400BadRequest<'T> = returnResult<'T> StatusCodes.Status400BadRequest

    // /// Adds common attributes to the current OpenTelemetry activity, and returns the result with a 404 Not found status.
    // let result404NotFound<'T> = returnResult<'T> StatusCodes.Status404NotFound

    /// Adds common attributes to the current OpenTelemetry activity, and returns the result with a 500 Internal server error status.
    let result500ServerError<'T> = returnResult<'T> StatusCodes.Status500InternalServerError

    /// Names the kind of failure from a fixed list. The exception's own text and type name are never returned.
    let internal failureCategory (ex: exn) =
        /// Separates the storage answers an operator handles differently.
        let storage status =
            match status with
            | StatusCodes.Status408RequestTimeout
            | StatusCodes.Status504GatewayTimeout -> "Timeout"
            | StatusCodes.Status429TooManyRequests -> "StorageThrottled"
            | _ -> "Storage"

        match ex with
        | :? TimeoutException -> "Timeout"
        | :? OperationCanceledException -> "Canceled"
        | :? Microsoft.Azure.Cosmos.CosmosException as ex -> storage (int ex.StatusCode)
        | :? Azure.RequestFailedException as ex -> storage ex.Status
        | :? JsonException -> "InvalidJson"
        | :? ArgumentException -> "InvalidArgument"
        | :? InvalidOperationException -> "InvalidOperation"
        | _ -> "Unexpected"

    /// The matched route's pattern, which comes from Grace's source. The request path can hold what a caller typed.
    let private failureRoute (context: HttpContext) =
        match context.GetEndpoint() with
        | :? Microsoft.AspNetCore.Routing.RouteEndpoint as endpoint when not (String.IsNullOrEmpty endpoint.RoutePattern.RawText) ->
            endpoint.RoutePattern.RawText
        | _ -> "unmatched"

    /// The correlation ID, or `omitted`. A caller can send any header text, so only a short identifier is logged.
    let private failureCorrelationId (context: HttpContext) =
        let correlationId = getCorrelationId context

        /// The characters Grace's own correlation IDs and common trace IDs use.
        let allowed character =
            Char.IsAsciiLetterOrDigit character
            || "-_.~".Contains character

        if not (String.IsNullOrEmpty correlationId)
           && correlationId.Length <= 64
           && Seq.forall allowed correlationId then
            correlationId
        else
            "omitted"

    /// The logger for failed requests. Resolved per call, so entries go to the logger factory in use at the time.
    let private failureLogger () = ApplicationContext.loggerFactory.CreateLogger("RequestFailure.Server")

    /// Logs that a request failed: the category, route and correlation ID, each bounded, and nothing from the exception.
    /// For catches that don't log the exception themselves.
    let logFailureSummary (context: HttpContext) (ex: exn) =
        failureLogger()
            .LogError(
                "Request failed. Category: {Category}; Route: {Route}; CorrelationId: {CorrelationId}.",
                failureCategory ex,
                failureRoute context,
                failureCorrelationId context
            )

    /// Logs an exception that escaped a handler, with its route and correlation ID. The hosted tests' `ApplyFailure`
    /// looks for the fixed text at the end of the message.
    let logEscapedException (context: HttpContext) (ex: exn) =
        failureLogger()
            .LogError(
                ex,
                "Route: {Route}; CorrelationId: {CorrelationId}; An unhandled exception escaped the request handler.",
                failureRoute context,
                failureCorrelationId context
            )

    /// Answers 500 with `graceError` after logging the failure's summary. For catches that don't log it themselves.
    let loggedServerError (ex: exn) (graceError: GraceError) (context: HttpContext) =
        logFailureSummary context ex
        result500ServerError graceError context

    /// Returns the first of the paths that the repository's current Library catalog owns. A save or reference checks
    /// every path it holds, so this reads the catalog once and judges the paths in memory. A request with no paths
    /// can't hold a Library path, so it doesn't read the catalog at all.
    let tryFindLibraryPath (repositoryId: RepositoryId) correlationId (relativePaths: string seq) =
        task {
            if Seq.isEmpty relativePaths then
                return None
            else
                let actor = ActorProxy.RepositoryLibrary.CreateActorProxy repositoryId correlationId
                let! catalog = actor.GetCatalog correlationId
                return Grace.Shared.Validation.Library.tryFindOwnedPath catalog relativePaths
        }

    /// Reads the repository's current Library catalog once for a new Reference. Returns the first of the paths the
    /// catalog owns, and the Library anchor (committed cursor and catalog version) from that same read, so the
    /// Reference records the Library state it was created against at no extra read.
    let tryFindLibraryPathAndAnchor (repositoryId: RepositoryId) correlationId (relativePaths: string seq) =
        task {
            let actor = ActorProxy.RepositoryLibrary.CreateActorProxy repositoryId correlationId
            let! anchoredCatalog = actor.GetAnchoredCatalog correlationId
            return Grace.Shared.Validation.Library.tryFindOwnedPath anchoredCatalog.Catalog relativePaths, anchoredCatalog.Anchor
        }

    /// Pauses one GRACE_TESTING request at a named point until a hosted test releases it, so the test can change state
    /// mid-request. Only a request carrying `headerName` with the port the test host injected is paused; every other
    /// request, and every request outside GRACE_TESTING, passes through at no cost beyond reading two values.
    let enterRequestTestGate (context: HttpContext) (headerName: string) (readyMessage: string) =
        task {
            match Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTestDescriptionClearPreAppendPort),
                  context.Request.Headers.TryGetValue(headerName)
                with
            | configuredPort, (true, requestedPort) when
                String.Equals(Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting), "1", StringComparison.Ordinal)
                && not (String.IsNullOrWhiteSpace configuredPort)
                && String.Equals(configuredPort, string requestedPort, StringComparison.Ordinal)
                ->
                match Int32.TryParse configuredPort with
                | true, port when port > 0 && port <= 65535 ->
                    use client = new Sockets.TcpClient(Sockets.AddressFamily.InterNetwork)
                    use timeout = new Threading.CancellationTokenSource(TimeSpan.FromSeconds(20.0))
                    do! client.ConnectAsync("127.0.0.1", port, timeout.Token)
                    use stream = client.GetStream()
                    use reader = new IO.StreamReader(stream, Encoding.UTF8, false, 1024, true)
                    use writer = new IO.StreamWriter(stream, Encoding.UTF8, 1024, true)
                    do! writer.WriteLineAsync(readyMessage.AsMemory(), timeout.Token)
                    do! writer.FlushAsync(timeout.Token)
                    let! release = reader.ReadLineAsync(timeout.Token)

                    if release <> "release" then
                        invalidOp "The request test gate received an invalid release."
                | _ -> ()
            | _ -> ()
        }
