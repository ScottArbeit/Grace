namespace Grace.Server

open Grace.Server.Security
open Grace.Server.Services
open Grace.Types.Common
open Microsoft.AspNetCore.Http

/// Handle caught query failures that would otherwise be invisible to the outer middleware.
module internal QueryFailure =
    /// Hash scans leave logging to this handler. Visibility failures already have their own 503 log.
    let answer fallback (ex: exn) (error: GraceError) (context: HttpContext) =
        task {
            match ex with
            | :? Grace.Actors.Services.HashScanUnavailableException as scan ->
                let route = Middleware.ValidateIdsDecisions.endpointPath (context.GetEndpoint()) fallback
                do! logRequestFailureWithStatus StatusCodes.Status503ServiceUnavailable context route (scan.InnerException.GetType().Name)
                return! returnResult StatusCodes.Status503ServiceUnavailable (GraceError.Create scan.Message (getCorrelationId context)) context
            | _ ->
                let! response = AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex error context

                if context.Response.StatusCode = StatusCodes.Status500InternalServerError then
                    let route = Middleware.ValidateIdsDecisions.endpointPath (context.GetEndpoint()) fallback
                    do! logRequestFailure context route (ex.GetType().Name)

                return response
        }
