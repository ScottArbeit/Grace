namespace Grace.Server

open Grace.Server.Security
open Grace.Server.Services
open Grace.Types.Common
open Microsoft.AspNetCore.Http

/// Handle caught query failures that would otherwise be invisible to the outer middleware.
module internal QueryFailure =
    /// Record only the matched route and exception type for a 500. Visibility failures already have their own 503 log.
    let answer fallback (ex: exn) (error: GraceError) (context: HttpContext) =
        task {
            let! response = AuthorizationMiddleware.serverErrorOrUnavailableVisibilityCheck ex error context

            if context.Response.StatusCode = StatusCodes.Status500InternalServerError then
                let route = Middleware.ValidateIdsDecisions.endpointPath (context.GetEndpoint()) fallback
                do! logRequestFailure context route (ex.GetType().Name)

            return response
        }
