namespace Grace.SDK

open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Services
open Grace.Types.Automation
open Grace.Types.Common
open Grace.Shared.Parameters.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation
open NodaTime
open Polly
open System
open System.Diagnostics
open System.Net
open System.Net.Http
open System.Net.Http.Json
open System.Net.Security
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Microsoft.Extensions.Caching.Memory

// Supresses the warning for using AllowNoEncryption in Debug builds.
#nowarn "0044"

/// Shared Grace Server HTTP helpers used by endpoint-specific SDK modules.
module Common =

    /// Resolves Grace Server from the process environment before falling back to repository configuration.
    let internal resolveGraceServerUri () = ServerAddress.resolveGraceServerUri ()

    /// <summary>
    /// Sends GET commands to Grace Server.
    /// </summary>
    /// <param name="parameters">Values to use when sending the GET command.</param>
    /// <param name="route">The route to use when sending the GET command.</param>
    /// <returns>A Task containing the result of the GET command.</returns>
    /// <typeparam name="'T">The type of the parameters to use when sending the GET command.</typeparam>
    /// <typeparam name="'U">The type of the result of the command.</typeparam>
    let getServer<'T, 'U when 'T :> CommonParameters> (parameters: 'T, route: string) =
        task {
            try
                //checkMemoryCache ()
                use httpClient = ClientIdentity.getHttpClient parameters.CorrelationId
                do! Auth.addAuthorizationHeader httpClient
                let startTime = getCurrentInstant ()

                let serverUri = Uri($"{resolveGraceServerUri ()}/{route}")

                let! response = Constants.DefaultAsyncRetryPolicy.ExecuteAsync(fun _ -> httpClient.GetAsync(new Uri($"{serverUri}")))

                let endTime = getCurrentInstant ()

                if response.IsSuccessStatusCode then
                    let! graceReturn = response.Content.ReadFromJsonAsync<GraceReturnValue<'U>>(Constants.JsonSerializerOptions)

                    return
                        Ok graceReturn
                        |> enhance "ServerResponseTime" $"{(endTime - startTime).TotalMilliseconds:F3} ms"
                        |> ClientIdentity.enhanceWithLifecycleDiagnostics response
                else
                    let! graceError = ResponseErrors.fromResponse parameters.CorrelationId route response

                    return
                        Error graceError
                        |> enhance "ServerResponseTime" $"{(endTime - startTime).TotalMilliseconds:F3} ms"
                        |> ClientIdentity.enhanceWithLifecycleDiagnostics response
            with ex ->
                let exceptionResponse = Utilities.ExceptionResponse.Create ex
                return Error(GraceError.Create (serialize exceptionResponse) parameters.CorrelationId)
        }

    /// Turns Grace Server's answer to a POST into a GraceResult, keeping the server's own message for a refused command.
    let internal readPostResponse<'U> (correlationId: string) (route: string) (elapsed: Duration) (response: HttpResponseMessage) : Task<GraceResult<'U>> =
        task {
            if response.IsSuccessStatusCode then
                let! graceReturnValue = response.Content.ReadFromJsonAsync<GraceReturnValue<'U>>(Constants.JsonSerializerOptions)
                //let! blah = response.Content.ReadAsStringAsync()
                //logToConsole $"blah: {blah}"
                //let graceReturnValue = JsonSerializer.Deserialize<GraceReturnValue<'U>>(blah, Constants.JsonSerializerOptions)

                return
                    Ok graceReturnValue
                    |> enhance "ServerResponseTime" $"{elapsed.TotalMilliseconds:F3} ms"
                    |> ClientIdentity.enhanceWithLifecycleDiagnostics response
            else if response.StatusCode = HttpStatusCode.NotFound then
                let! responseBody = response.Content.ReadAsStringAsync()

                return
                    Error(ResponseErrors.fromNotFoundBody correlationId route responseBody)
                    |> ClientIdentity.enhanceWithLifecycleDiagnostics response
            else
                let! graceError = ResponseErrors.fromResponse correlationId route response

                return
                    Error graceError
                    |> enhance "ServerResponseTime" $"{elapsed.TotalMilliseconds:F3} ms"
                    |> enhance "StatusCode" $"{response.StatusCode}"
                    |> ClientIdentity.enhanceWithLifecycleDiagnostics response
        }

    /// Keeps dropped replies distinct from unrelated SDK errors without parsing exception text.
    let internal postException route correlationId (ex: Exception) =
        let error = GraceError.Create (string (Utilities.ExceptionResponse.Create ex)) correlationId

        if
            route = "directory/SaveDirectoryVersions"
            || route = "directory/GetDirectoryVersionsRecursive"
        then
            let transient =
                match ex with
                | :? HttpRequestException as request ->
                    match request.HttpRequestError with
                    | HttpRequestError.NameResolutionError
                    | HttpRequestError.ConnectionError
                    | HttpRequestError.ResponseEnded -> true
                    | HttpRequestError.Unknown -> request.InnerException :? IO.IOException
                    | _ -> false
                | :? TaskCanceledException -> ex.InnerException :? TimeoutException
                | _ -> false

            if transient then
                error.enhance ("TransportFailure", "true") |> ignore

        error

    /// <summary>
    /// Sends POST commands to Grace Server, waiting longer than usual for the response.
    /// </summary>
    /// <param name="extraTime">Time to wait beyond the client's normal timeout, for a command whose work grows with its input.</param>
    /// <param name="parameters">Values to use when sending the POST command.</param>
    /// <param name="route">The route to use when sending the POST command.</param>
    /// <returns>A Task containing the result of the POST command.</returns>
    /// <typeparam name="'T">The type of the parameters to use when sending the POST command.</typeparam>
    /// <typeparam name="'U">The type of the result of the command.</typeparam>
    let internal postServerWithExtraTime<'T, 'U when 'T :> CommonParameters> (extraTime: TimeSpan) (parameters: 'T, route: string) : (Task<GraceResult<'U>>) =
        task {
            try
                //checkMemoryCache ()
                use httpClient = ClientIdentity.getHttpClient parameters.CorrelationId
                httpClient.Timeout <- httpClient.Timeout + extraTime
                do! Auth.addAuthorizationHeader httpClient
                let serverUriWithRoute = Uri($"{resolveGraceServerUri ()}/{route}")
                let startTime = getCurrentInstant ()
                let! response = httpClient.PostAsync(serverUriWithRoute, createJsonContent parameters)

                let endTime = getCurrentInstant ()

                return! readPostResponse<'U> parameters.CorrelationId route (endTime - startTime) response
            with ex ->
                return Error(postException route parameters.CorrelationId ex)
        }

    /// <summary>
    /// Sends POST commands to Grace Server.
    /// </summary>
    /// <param name="parameters">Values to use when sending the POST command.</param>
    /// <param name="route">The route to use when sending the POST command.</param>
    /// <returns>A Task containing the result of the POST command.</returns>
    /// <typeparam name="'T">The type of the parameters to use when sending the POST command.</typeparam>
    /// <typeparam name="'U">The type of the result of the command.</typeparam>
    let postServer<'T, 'U when 'T :> CommonParameters> (parameters: 'T, route: string) : (Task<GraceResult<'U>>) =
        postServerWithExtraTime<'T, 'U> TimeSpan.Zero (parameters, route)

    /// Ensures that the CorrelationId is set in the parameters for calling Grace Server. If it hasn't already been set, one will be created.
    let ensureCorrelationIdIsSet<'T when 'T :> CommonParameters> (parameters: 'T) =
        parameters.CorrelationId <- (Utilities.ensureNonEmptyCorrelationId parameters.CorrelationId)
        parameters

/// Agent session lifecycle API methods.
type AgentSession() =
    /// Starts an agent session for a work item.
    static member public Start(parameters: StartAgentSessionParameters) =
        Common.postServer<StartAgentSessionParameters, AgentSessionOperationResult>(parameters |> Common.ensureCorrelationIdIsSet, "agent/session/start")

    /// Stops an active agent session.
    static member public Stop(parameters: StopAgentSessionParameters) =
        Common.postServer<StopAgentSessionParameters, AgentSessionOperationResult>(parameters |> Common.ensureCorrelationIdIsSet, "agent/session/stop")

    /// Gets status for a specific or current agent session.
    static member public Status(parameters: GetAgentSessionStatusParameters) =
        Common.postServer<GetAgentSessionStatusParameters, AgentSessionOperationResult>(parameters |> Common.ensureCorrelationIdIsSet, "agent/session/status")

    /// Gets the active agent session for the current context.
    static member public Active(parameters: GetActiveAgentSessionParameters) =
        Common.postServer<GetActiveAgentSessionParameters, AgentSessionOperationResult>(parameters |> Common.ensureCorrelationIdIsSet, "agent/session/active")

    /// Lists active agent sessions for the current context.
    static member public ListActive(parameters: ListActiveAgentSessionsParameters) =
        Common.postServer<ListActiveAgentSessionsParameters, AgentSessionListResult>(parameters |> Common.ensureCorrelationIdIsSet, "agent/session/listActive")

    /// Alias for Start, named to match CLI `agent work start`.
    static member public StartWork(parameters: StartAgentSessionParameters) = AgentSession.Start(parameters)

    /// Alias for Stop, named to match CLI `agent work stop`.
    static member public StopWork(parameters: StopAgentSessionParameters) = AgentSession.Stop(parameters)

    /// Alias for Status, named to match CLI `agent work status`.
    static member public GetWorkStatus(parameters: GetAgentSessionStatusParameters) = AgentSession.Status(parameters)
