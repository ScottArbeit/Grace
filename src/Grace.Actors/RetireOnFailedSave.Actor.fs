namespace Grace.Actors

open Grace.Actors.Constants
open Microsoft.Extensions.DependencyInjection
open Orleans
open Orleans.Runtime
open Orleans.Storage
open Polly
open System
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks

/// Retires an actor whose state did not save, so no later call is answered from a change storage may not hold (#1674).
module RetireOnFailedSave =

    /// These actors stay active after a failed write, because each one finds out what storage holds by itself.
    /// DirectoryVersion and Reference keep the original ETag, so a lagging read can't undo a saved delete (#1401).
    /// DedupeBlockWindows and RepositoryStorageMeter hold unsaved work and save it again from a grain timer.
    /// None of them checks a failed clear, so a failed clear retires them too.
    let private resolvesOwnFailedWrite stateName =
        match stateName with
        | StateName.DirectoryVersion
        | StateName.Reference
        | StateName.DedupeBlockWindows
        | StateName.RepositoryStorageMeter -> true
        | _ -> false

    /// These actors' saves are tried again before they fail, so a short storage error doesn't fail a permission change.
    let private retriesSaves stateName =
        match stateName with
        | StateName.AccessControl
        | StateName.RepositoryPermission -> true
        | _ -> false

    /// Saves through `inner`. A failed write or clear retires the calling actor before the failure reaches it, so its next
    /// message starts a new activation from what storage holds. `retryDelays` are the waits between the tries of a
    /// permission change. The actor retires only when the last try fails.
    type RetireOnFailedSaveStorage(inner: IGrainStorage, grainContexts: IGrainContextAccessor, retryDelays: TimeSpan seq) =

        /// Tries a save again unless storage answered that its document changed. That happens when an earlier try was saved
        /// but its reply was lost, and the same ETag can't be saved again.
        let retry =
            Policy
                .Handle<Exception>(fun ex -> not (ex :? InconsistentStateException))
                .WaitAndRetryAsync(retryDelays)

        /// Runs one write or clear. A failure retires the actor unless `staysActive`.
        let saveOrRetire stateName staysActive (save: unit -> Task) : Task =
            // Read before the first await, while the call still runs on the actor's scheduler.
            let grain = grainContexts.GrainContext

            task {
                try
                    if retriesSaves stateName then do! retry.ExecuteAsync save else do! save ()
                with
                | ex ->
                    // The reason carries no exception. With one, Orleans rejects the calls already waiting for this actor
                    // instead of passing them to the new activation.
                    if not staysActive then
                        grain.Deactivate(DeactivationReason(DeactivationReasonCode.ApplicationRequested, "A state save failed."), CancellationToken.None)

                    ExceptionDispatchInfo.Throw ex
            }

        // Only the overloads without a CancellationToken: no actor passes one, and Orleans' defaults for the others call these.
        interface IGrainStorage with
            /// Reads through the inner storage.
            member _.ReadStateAsync<'T>(stateName: string, grainId: GrainId, grainState: IGrainState<'T>) : Task =
                inner.ReadStateAsync(stateName, grainId, grainState)

            /// Writes through the inner storage and retires the actor if that fails, unless the actor resolves that itself.
            member _.WriteStateAsync<'T>(stateName: string, grainId: GrainId, grainState: IGrainState<'T>) : Task =
                saveOrRetire stateName (resolvesOwnFailedWrite stateName) (fun () -> inner.WriteStateAsync(stateName, grainId, grainState))

            /// Clears through the inner storage and retires the actor if that fails.
            member _.ClearStateAsync<'T>(stateName: string, grainId: GrainId, grainState: IGrainState<'T>) : Task =
                saveOrRetire stateName false (fun () -> inner.ClearStateAsync(stateName, grainId, grainState))

    /// Registers the storage actors reach as `name`, wrapped around the storage `createInner` returns.
    let addStorage (services: IServiceCollection) (name: string) (retryDelays: TimeSpan seq) (createInner: IServiceProvider -> IGrainStorage) =
        services.AddKeyedSingleton<IGrainStorage>(
            name,
            Func<IServiceProvider, obj, IGrainStorage> (fun provider _ ->
                RetireOnFailedSaveStorage(createInner provider, provider.GetRequiredService<IGrainContextAccessor>(), retryDelays))
        )
        |> ignore
