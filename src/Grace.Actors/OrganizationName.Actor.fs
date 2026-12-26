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

/// Groups Orleans actor helpers for organization name keys, proxies, state, or workflow transitions.
module OrganizationName =

    /// Implements the Orleans grain for organization name actor.
    type OrganizationNameActor() =
        inherit Grain()

        let log = loggerFactory.CreateLogger("OrganizationName.Actor")

        let mutable cachedOrganizationId: OrganizationId option = None

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime "In-memory only"

            Task.CompletedTask

        interface IOrganizationNameActor with
            /// Returns organization id data from the OrganizationName actor state or related storage.
            member this.GetOrganizationId correlationId = cachedOrganizationId |> returnTask

            /// Stores set organization id data in the OrganizationName actor state.
            member this.SetOrganizationId (organizationId: OrganizationId) correlationId =
                if organizationId <> Guid.Empty then cachedOrganizationId <- Some organizationId

                Task.CompletedTask

            /// Forgets the organization id this OrganizationName actor holds.
            member this.ClearOrganizationId correlationId =
                cachedOrganizationId <- None
                Task.CompletedTask
