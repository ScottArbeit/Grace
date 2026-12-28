namespace Grace.Actors

open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Threading.Tasks

/// Groups Orleans actor helpers for owner name keys, proxies, state, or workflow transitions.
module OwnerName =

    /// Implements the Orleans grain for owner name actor.
    type OwnerNameActor() =
        inherit Grain()

        let log = loggerFactory.CreateLogger("OwnerName.Actor")

        let mutable cachedOwnerId: OwnerId option = None

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime "In-memory only"

            Task.CompletedTask

        interface IOwnerNameActor with
            /// Removes or invalidates clear owner id data from the OwnerName actor state.
            member this.ClearOwnerId correlationId =
                cachedOwnerId <- None

                Task.CompletedTask

            /// Returns owner id data from the OwnerName actor state or related storage.
            member this.GetOwnerId(correlationId) = cachedOwnerId |> returnTask

            /// Stores set owner id data in the OwnerName actor state.
            member this.SetOwnerId (ownerId: OwnerId) correlationId =
                cachedOwnerId <- Some ownerId

                Task.CompletedTask
