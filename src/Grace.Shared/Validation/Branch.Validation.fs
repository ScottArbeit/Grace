namespace Grace.Shared.Validation

open Grace.Shared.Validation.Errors
open Grace.Types.Common
open System

/// Contains Branch helpers.
module Branch =

    /// Gives the BranchPromotionMode with the requested name, in any letter case.
    ///
    /// Any other value, including null and an empty string, is refused. It never falls back to a default, so a typo can't
    /// change a Branch. The comparison is ordinal so the server's culture can't change which names match.
    let toPromotionMode (promotionMode: string) : Result<BranchPromotionMode, BranchError> =
        /// Checks the requested name against one mode's name.
        let isNamed modeName = String.Equals(promotionMode, modeName, StringComparison.OrdinalIgnoreCase)

        if isNamed (nameof BranchPromotionMode.IndividualOnly) then
            Ok BranchPromotionMode.IndividualOnly
        elif isNamed (nameof BranchPromotionMode.GroupOnly) then
            Ok BranchPromotionMode.GroupOnly
        elif isNamed (nameof BranchPromotionMode.Hybrid) then
            Ok BranchPromotionMode.Hybrid
        else
            Error BranchError.InvalidPromotionMode
