namespace Grace.SDK

open Grace.SDK.Common
open Grace.Shared.Parameters.PromotionSet
open Grace.Types.PromotionSet
open System.Collections.Generic

/// SDK entry point for promotion-set creation, recomputation, conflict resolution, and apply flows.
type PromotionSet() =
    /// Opens a promotion set from selected input promotions for server-side review and application.
    static member public Create(parameters: CreatePromotionSetParameters) =
        postServer<CreatePromotionSetParameters, string>(parameters |> ensureCorrelationIdIsSet, "promotion-set/create")

    /// Gets a promotion set by ID.
    static member public Get(parameters: GetPromotionSetParameters) =
        postServer<GetPromotionSetParameters, PromotionSetDto>(parameters |> ensureCorrelationIdIsSet, "promotion-set/get")

    /// Gets promotion set events by ID.
    static member public GetEvents(parameters: GetPromotionSetEventsParameters) =
        postServer<GetPromotionSetEventsParameters, IReadOnlyList<PromotionSetEvent>>(parameters |> ensureCorrelationIdIsSet, "promotion-set/get-events")

    /// Updates the input promotion pointers for a promotion set.
    static member public UpdateInputPromotions(parameters: UpdatePromotionSetInputPromotionsParameters) =
        postServer<UpdatePromotionSetInputPromotionsParameters, string>(parameters |> ensureCorrelationIdIsSet, "promotion-set/update-input-promotions")

    /// Requests server-side step recomputation for a promotion set.
    static member public Recompute(parameters: RecomputePromotionSetParameters) =
        postServerWithExtraTime<RecomputePromotionSetParameters, string>
            (System.TimeSpan.FromMinutes 6.)
            (parameters |> ensureCorrelationIdIsSet, "promotion-set/recompute")

    /// Read restart evidence without starting computation.
    static member public RecomputeStatus(parameters: RecomputeStatusParameters) =
        postServer<RecomputeStatusParameters, RecomputeStatusDto>(parameters |> ensureCorrelationIdIsSet, "promotion-set/recompute-status")

    /// Restart the explicitly inspected attempt.
    static member public RestartRecompute(parameters: RestartRecomputeParameters) =
        postServerWithExtraTime<RestartRecomputeParameters, string>
            (System.TimeSpan.FromMinutes 6.)
            (parameters |> ensureCorrelationIdIsSet, "promotion-set/restart-recompute")

    /// Applies a promotion set.
    static member public Apply(parameters: ApplyPromotionSetParameters) =
        postServerWithExtraTime<ApplyPromotionSetParameters, string>
            (System.TimeSpan.FromMinutes 7.)
            (parameters |> ensureCorrelationIdIsSet, "promotion-set/apply")

    /// Resolves blocked promotion set conflicts.
    static member public ResolveConflicts(parameters: ResolvePromotionSetConflictsParameters) =
        postServer<ResolvePromotionSetConflictsParameters, string>(
            parameters |> ensureCorrelationIdIsSet,
            $"promotion-set/{parameters.PromotionSetId}/resolve-conflicts"
        )

    /// Logically deletes a promotion set.
    static member public Delete(parameters: DeletePromotionSetParameters) =
        postServer<DeletePromotionSetParameters, string>(parameters |> ensureCorrelationIdIsSet, "promotion-set/delete")
