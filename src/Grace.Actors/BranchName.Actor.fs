namespace Grace.Actors

open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Shared.Utilities
open Microsoft.Extensions.Logging
open Orleans
open Orleans.Runtime
open System
open System.Threading.Tasks

/// Groups Orleans actor helpers for branch name keys, proxies, state, or workflow transitions.
module BranchName =

    //let log = loggerFactory.CreateLogger("BranchName.Actor")

    /// Implements the Orleans grain for branch name actor.
    type BranchNameActor() =
        inherit Grain()

        let log = loggerFactory.CreateLogger("BranchName.Actor")

        let mutable cachedBranchId: Guid option = None

        override this.OnActivateAsync(ct) =
            let activateStartTime = getCurrentInstant ()

            logActorActivation log this.IdentityString activateStartTime "In-memory only"

            Task.CompletedTask

        interface IBranchNameActor with
            /// Returns the branch id mapped to this repository-local branch name.
            member this.GetBranchId correlationId = Task.FromResult(cachedBranchId)

            /// Stores the branch id mapped to this repository-local branch name.
            member this.SetBranchId branchId correlationId =
                cachedBranchId <- Some branchId
                Task.CompletedTask

            /// A replacement Branch may already own this name.
            member this.ClearBranchId branchId correlationId =
                if cachedBranchId = Some branchId then cachedBranchId <- None
                Task.CompletedTask
