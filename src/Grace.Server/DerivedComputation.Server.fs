namespace Grace.Server

open Grace.Server.ApplicationContext
open Grace.Shared.Utilities
open Grace.Types.Policy
open Microsoft.Extensions.Logging

/// Contains Grace Server derived computation behavior and supporting helpers.
module DerivedComputation =

    let log = loggerFactory.CreateLogger("DerivedComputation.Server")

    /// Coordinates handle policy event processing for Grace Server.
    let handlePolicyEvent (policyEvent: PolicyEvent) =
        task {
            match policyEvent.Event with
            | SnapshotCreated snapshot ->
                log.LogInformation(
                    "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Policy snapshot created: {policySnapshotId}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    policyEvent.Metadata.CorrelationId,
                    snapshot.PolicySnapshotId
                )
            | Acknowledged (policySnapshotId, _, _) ->
                log.LogInformation(
                    "{CurrentInstant}: Node: {hostName}; CorrelationId: {correlationId}; Policy snapshot acknowledged: {policySnapshotId}.",
                    getCurrentInstantExtended (),
                    getMachineName,
                    policyEvent.Metadata.CorrelationId,
                    policySnapshotId
                )
        }
