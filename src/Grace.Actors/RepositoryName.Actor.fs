namespace Grace.Actors

open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Types.Common
open Grace.Shared.Utilities
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System.Threading.Tasks

/// Groups Orleans actor helpers for repository name keys, proxies, state, or workflow transitions.
module RepositoryName =

    /// Implements the Orleans grain for repository name actor.
    type RepositoryNameActor() =
        inherit Grain()

        let log = loggerFactory.CreateLogger("RepositoryName.Actor")

        let mutable cachedRepositoryId: RepositoryId option = None

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime "In-memory only"

            Task.CompletedTask

        interface IRepositoryNameActor with
            /// Returns the repository id recorded in this RepositoryName actor state.
            member this.GetRepositoryId correlationId = cachedRepositoryId |> returnTask

            /// Stores set repository id data in the RepositoryName actor state.
            member this.SetRepositoryId (repositoryId: RepositoryId) correlationId =
                cachedRepositoryId <- Some repositoryId

                Task.CompletedTask

            /// Forgets the repository id this RepositoryName actor holds.
            member this.ClearRepositoryId correlationId =
                cachedRepositoryId <- None
                Task.CompletedTask
