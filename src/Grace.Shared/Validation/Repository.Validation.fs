namespace Grace.Shared.Validation

open Grace.Shared
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open System

/// Contains repository helpers.
module Repository =

    /// Checks that the visibility value provided exists in the RepositoryVisibility type.
    let visibilityIsValid (visibility: string) (error: RepositoryError) =
        match Utilities.discriminatedUnionFromString<RepositoryType> (visibility) with
        | Some visibility -> Ok() |> returnValueTask
        | None -> Error error |> returnValueTask

    /// Checks that the number of days is between 0.0 and 65536.0.
    let daysIsValid (days: single) (error: RepositoryError) =
        if days < 0.0f || days >= 65536.0f then
            Error error |> returnValueTask
        else
            Ok() |> returnValueTask

    /// Builds the policy a Repository stores from the requested policy name and confidence threshold.
    ///
    /// ConflictsAllowed needs a threshold from 0.0 to 1.0. NaN fails both comparisons, so it's refused too. NoConflicts
    /// ignores the threshold.
    let toConflictResolutionPolicy (policyName: string) (confidenceThreshold: float32) : Result<ConflictResolutionPolicy, RepositoryError> =
        match Utilities.discriminatedUnionFromString<ConflictResolutionPolicy> policyName with
        | Some (ConflictResolutionPolicy.NoConflicts _ as policy) -> Ok policy
        | Some (ConflictResolutionPolicy.ConflictsAllowed _) when
            confidenceThreshold >= 0.0f
            && confidenceThreshold <= 1.0f
            ->
            Ok(ConflictResolutionPolicy.ConflictsAllowed confidenceThreshold)
        | Some (ConflictResolutionPolicy.ConflictsAllowed _)
        | None -> Error InvalidConflictResolutionPolicy
