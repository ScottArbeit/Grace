namespace Grace.Actors

open Grace.Shared
open Microsoft.Extensions.DependencyInjection
open Orleans
open Orleans.Runtime
open Orleans.Storage
open System
open System.Threading
open System.Threading.Tasks

/// Lets a hosted test lose the acknowledgement of a storage meter write that storage committed, so the meter's sweep is
/// tried against that order through the real save and usage routes (#1181). It applies only while GRACE_TESTING is "1",
/// only to the one repository a test names, and only once per server process. The meter asks only for a write that
/// replaces its stored document and applies a change, where the activation's stale ETag and an applied change its
/// counter has not released yet are what a real lost acknowledgement leaves behind.
module LostStorageAcknowledgement =

    /// Names the test-only setting that picks the repository whose storage meter write may lose its acknowledgement.
    [<Literal>]
    let RepositoryIdVariable = "GRACE_TEST_LOST_STORAGE_ACKNOWLEDGEMENT_REPOSITORY_ID"

    /// The text the meter logs once storage has committed the write whose acknowledgement is lost, so a hosted test can
    /// confirm the fault fired whichever caller started the sweep.
    [<Literal>]
    let CommittedMarker = "Lost storage acknowledgement: storage committed the storage meter write"

    /// Returns the repository a hosted test named, if any.
    let private faultRepositoryId =
        lazy
            (if Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceTesting) = "1" then
                 match Guid.TryParse(Environment.GetEnvironmentVariable RepositoryIdVariable) with
                 | true, repositoryId -> Some repositoryId
                 | _ -> None
             else
                 None)

    /// Becomes 1 once this process has used its one lost acknowledgement.
    let private used = [| 0 |]

    /// Reports whether this write for the repository should lose its acknowledgement, and claims the one fault, so the
    /// retry that follows writes normally.
    let shouldLose (repositoryId: Guid) =
        faultRepositoryId.Value = Some repositoryId
        && Interlocked.Exchange(&used[0], 1) = 0

    /// Commits the activation's current state through the same storage provider in a separate call, reports the commit,
    /// then throws. Storage now holds the state under an ETag the activation never learned, which is what a write whose
    /// response was lost leaves behind.
    let commitAndLose<'T>
        (services: IServiceProvider)
        (storageName: string)
        (stateName: string)
        (grainId: GrainId)
        (state: IPersistentState<'T>)
        (onCommitted: unit -> unit)
        : Task
        =
        task {
            let storage = services.GetRequiredKeyedService<IGrainStorage>(storageName)
            do! storage.WriteStateAsync(stateName, grainId, GrainState<'T>(state.State, state.Etag))
            onCommitted ()
            return raise (TimeoutException "Test fault: storage committed the write and its acknowledgement was lost.")
        }
