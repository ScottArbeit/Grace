namespace Grace.Actors

open Microsoft.Extensions.DependencyInjection
open Orleans
open Orleans.Runtime
open Orleans.Storage
open System
open System.Collections.Concurrent
open System.Threading.Tasks

/// Lets a hosted test lose the acknowledgement of a grain state write that storage committed, so the content counter
/// and the storage meter are tried against that order through the real save and usage routes (#1181). It applies only
/// while GRACE_TESTING is "1", only to the one repository a test names, and only once per state. Callers ask only for
/// a write that replaces a stored document: a first write carries no ETag, so storage takes its retry unconditionally
/// and a lost acknowledgement there leaves nothing stale.
module LostStorageAcknowledgement =

    /// Names the test-only setting that picks the repository whose counter and meter writes may lose their
    /// acknowledgement.
    [<Literal>]
    let RepositoryIdVariable = "GRACE_TEST_LOST_STORAGE_ACKNOWLEDGEMENT_REPOSITORY_ID"

    /// Returns the repository a hosted test named, if any.
    let private faultRepositoryId =
        lazy
            (if Environment.GetEnvironmentVariable("GRACE_TESTING") = "1" then
                 match Guid.TryParse(Environment.GetEnvironmentVariable RepositoryIdVariable) with
                 | true, repositoryId -> Some repositoryId
                 | _ -> None
             else
                 None)

    /// The states whose one lost acknowledgement this process has already used.
    let private used = ConcurrentDictionary<string, unit>()

    /// Reports whether this write of `stateName` for the repository should lose its acknowledgement, and claims the one
    /// fault for that state, so the retry that follows writes normally.
    let shouldLose (repositoryId: Guid) (stateName: string) =
        faultRepositoryId.Value = Some repositoryId
        && used.TryAdd(stateName, ())

    /// Commits the activation's current state through the same storage provider in a separate call, then throws. Storage
    /// now holds the state under an ETag the activation never learned, which is what a write whose response was lost
    /// leaves behind.
    let commitAndLose<'T> (services: IServiceProvider) (storageName: string) (stateName: string) (grainId: GrainId) (state: IPersistentState<'T>) : Task =
        task {
            let storage = services.GetRequiredKeyedService<IGrainStorage>(storageName)
            do! storage.WriteStateAsync(stateName, grainId, GrainState<'T>(state.State, state.Etag))
            return raise (TimeoutException "Test fault: storage committed the write and its acknowledgement was lost.")
        }
