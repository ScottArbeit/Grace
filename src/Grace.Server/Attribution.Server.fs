namespace Grace.Server

open Grace.Server.Security
open Grace.Shared
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Review
open Grace.Types.Validation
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

    /// Record the creator before converting the Artifact to its command representation.
    let createArtifact principal (artifact: ArtifactMetadata) =
        let attributed = { artifact with CreatedBy = UserId(recordedActor principal) }
        ArtifactCommand.Create(ArtifactCreated.FromMetadata attributed)

    /// Credit the creator of the ValidationSet.
    let createValidationSet principal (validationSet: ValidationSetDto) =
        ValidationSetCommand.Create { validationSet with CreatedBy = UserId(recordedActor principal) }

    /// Record the caller on whose behalf the result was submitted.
    let recordValidationResult principal (result: ValidationResultDto) =
        ValidationResultCommand.Record { result with OnBehalfOf = [ UserId(recordedActor principal) ] }

    /// Keep the resolver distinct from the principal in the event metadata.
    let resolveFinding principal findingId resolutionState note =
        ReviewCommand.ResolveFinding(findingId, resolutionState, UserId(recordedActor principal), note)
