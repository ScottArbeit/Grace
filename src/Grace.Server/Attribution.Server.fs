namespace Grace.Server

open Grace.Server.Security
open Grace.Shared
open System
open System.Security.Claims

/// Selects the actor recorded in creation and resolution metadata.
module internal Attribution =
    /// Preserve a supplied name, then use the mapped Grace user ID before falling back to system work.
    let recordedActor (principal: ClaimsPrincipal) =
        if isNull principal then
            Constants.GraceSystemUser
        elif
            not (isNull principal.Identity)
            && not (String.IsNullOrWhiteSpace principal.Identity.Name)
        then
            principal.Identity.Name
        else
            PrincipalMapper.tryGetUserId principal
            |> Option.defaultValue Constants.GraceSystemUser
