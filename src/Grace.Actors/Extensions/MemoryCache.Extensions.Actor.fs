namespace Grace.Actors.Extensions

open Grace.Shared.Constants
open Grace.Types.Common
open Orleans.Runtime
open Microsoft.Extensions.Caching.Memory
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Grace.Shared
open Grace.Shared.Validation

/// Groups Orleans actor helpers for memory cache keys, proxies, state, or workflow transitions.
module MemoryCache =
    [<Literal>]
    let ownerIdPrefix = "OwI"

    [<Literal>]
    let organizationIdPrefix = "OrI"

    [<Literal>]
    let repositoryIdPrefix = "ReI"

    [<Literal>]
    let branchIdPrefix = "BrI"

    [<Literal>]
    let ownerNamePrefix = "OwN"

    [<Literal>]
    let organizationNamePrefix = "OrN"

    [<Literal>]
    let repositoryNamePrefix = "ReN"

    [<Literal>]
    let branchNamePrefix = "BrN"

    [<Literal>]
    let correlationIdPrefix = "CoI"

    [<Literal>]
    let orleansContextPrefix = "Orl"

    /// Normalizes an organization, repository or branch name for use in a cache or name-actor key. Storage compares these names
    ///   ignoring case (STRINGEQUALS with ignoreCase), and Grace names are ASCII, so every spelling that storage treats as
    ///   the same name gets the same key.
    let normalizeNameForKey (name: string) = if isNull name then name else name.ToLowerInvariant()

    /// The cache key for an organization name within an owner.
    let organizationNameKey (ownerId: OwnerId) (organizationName: string) = $"{organizationNamePrefix}:{ownerId}:{normalizeNameForKey organizationName}"

    /// The cache key for a repository name within an owner and organization.
    let repositoryNameKey (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryName: string) =
        $"{repositoryNamePrefix}:{ownerId}:{organizationId}:{normalizeNameForKey repositoryName}"

    /// Matches the case-insensitive Branch lookup within one repository.
    let branchNameKey (repositoryId: string) (branchName: string) = $"{branchNamePrefix}:{normalizeNameForKey repositoryId}-{normalizeNameForKey branchName}"

    /// Wraps microsoft records exchanged by actor queries or projections.
    type Microsoft.Extensions.Caching.Memory.IMemoryCache with

        /// Get a value from MemoryCache, if it exists.
        member this.GetFromCache<'T>(key: string) =
            let mutable value = Unchecked.defaultof<'T>
            if this.TryGetValue(key, &value) then Some value else None

        /// Create a new entry in MemoryCache with a default expiration time.
        member this.CreateWithDefaultExpirationTime (key: string) value =
            use newCacheEntry = this.CreateEntry(key, Value = value, AbsoluteExpiration = DateTimeOffset.UtcNow.Add MemoryCache.DefaultExpirationTime)
            //Utilities.logToConsole $"In CreateWithDefaultExpirationTime: {key}: {value}"
            ()

        /// Create a new entry in MemoryCache to link an ActorId with a CorrelationId.
        member this.CreateCorrelationIdEntry (identityString: string) (correlationId: CorrelationId) =
            use newCacheEntry =
                this.CreateEntry($"{correlationIdPrefix}:{identityString}", Value = correlationId, AbsoluteExpiration = DateTimeOffset.UtcNow.AddSeconds 5)

            ()

        /// Check if we have an entry in MemoryCache for an ActorId, and return the CorrelationId if we have it.
        member this.GetCorrelationIdEntry(identityString: string) = this.GetFromCache<string> $"{correlationIdPrefix}:{identityString}"

        /// Create a new entry in MemoryCache to confirm that an OwnerId exists.
        member this.CreateOwnerIdEntry (ownerId: OwnerId) (value: string) = this.CreateWithDefaultExpirationTime $"{ownerIdPrefix}:{ownerId}" value

        /// Check if we have an entry in MemoryCache for an OwnerId.
        member this.GetOwnerIdEntry(ownerId: OwnerId) = this.GetFromCache<string> $"{ownerIdPrefix}:{ownerId}"

        /// Remove an entry in MemoryCache for an OwnerId.
        member this.RemoveOwnerIdEntry(ownerId: OwnerId) = this.Remove($"{ownerIdPrefix}:{ownerId}")


        /// Create a new entry in MemoryCache to confirm that an OwnerId has been deleted.
        member this.CreateDeletedOwnerIdEntry (ownerId: OwnerId) (value: string) =
            this.CreateWithDefaultExpirationTime $"{ownerIdPrefix}:{ownerId}:Deleted" value

        /// Check if we have an entry in MemoryCache for a deleted OwnerId.
        member this.GetDeletedOwnerIdEntry(ownerId: OwnerId) = this.GetFromCache<string> $"{ownerIdPrefix}:{ownerId}:Deleted"

        /// Remove an entry in MemoryCache for a deleted OwnerId.
        member this.RemoveDeletedOwnerIdEntry(ownerId: OwnerId) = this.Remove($"{ownerIdPrefix}:{ownerId}:Deleted")


        /// Create a new entry in MemoryCache to confirm that an OrganizationId exists.
        member this.CreateOrganizationIdEntry (organizationId: OrganizationId) (value: string) =
            this.CreateWithDefaultExpirationTime $"{organizationIdPrefix}:{organizationId}" value

        /// Check if we have an entry in MemoryCache for an OrganizationId.
        member this.GetOrganizationIdEntry(organizationId: OrganizationId) = this.GetFromCache<string> $"{organizationIdPrefix}:{organizationId}"

        /// Remove an entry in MemoryCache for an OrganizationId.
        member this.RemoveOrganizationIdEntry(organizationId: OrganizationId) = this.Remove($"{organizationIdPrefix}:{organizationId}")


        /// Create a new entry in MemoryCache to confirm that an OrganizationId has been deleted.
        member this.CreateDeletedOrganizationIdEntry (organizationId: OrganizationId) (value: string) =
            this.CreateWithDefaultExpirationTime $"{organizationIdPrefix}:{organizationId}:Deleted" value

        /// Check if we have an entry in MemoryCache for a deleted OrganizationId.
        member this.GetDeletedOrganizationIdEntry(organizationId: OrganizationId) = this.GetFromCache<string> $"{organizationIdPrefix}:{organizationId}:Deleted"

        /// Remove an entry in MemoryCache for a deleted OrganizationId.
        member this.RemoveDeletedOrganizationIdEntry(organizationId: OrganizationId) = this.Remove($"{organizationIdPrefix}:{organizationId}:Deleted")


        /// Create a new entry in MemoryCache to confirm that a RepositoryId exists under the owner and organization Grace
        ///   recorded for it. The key holds all three, so an entry never answers for another organization.
        member this.CreateRepositoryIdEntry (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: RepositoryId) (value: string) =
            this.CreateWithDefaultExpirationTime $"{repositoryIdPrefix}:{ownerId}:{organizationId}:{repositoryId}" value

        /// Check if we have an entry in MemoryCache for a RepositoryId under this owner and organization.
        member this.GetRepositoryIdEntry (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: RepositoryId) =
            this.GetFromCache<string> $"{repositoryIdPrefix}:{ownerId}:{organizationId}:{repositoryId}"


        /// Create a new entry in MemoryCache to confirm that a RepositoryId has been deleted.
        member this.CreateDeletedRepositoryIdEntry (repositoryId: RepositoryId) (value: string) =
            this.CreateWithDefaultExpirationTime $"{repositoryIdPrefix}:{repositoryId}:Deleted" value

        /// Check if we have an entry in MemoryCache for a deleted RepositoryId.
        member this.GetDeletedRepositoryIdEntry(repositoryId: RepositoryId) = this.GetFromCache<string> $"{repositoryIdPrefix}:{repositoryId}:Deleted"

        /// Remove an entry in MemoryCache for a deleted RepositoryId.
        member this.RemoveDeletedRepositoryIdEntry(repositoryId: RepositoryId) = this.Remove($"{repositoryIdPrefix}:{repositoryId}:Deleted")


        /// Create a new entry in MemoryCache to confirm that a BranchId exists.
        member this.CreateBranchIdEntry (branchId: BranchId) (value: string) = this.CreateWithDefaultExpirationTime $"{branchIdPrefix}:{branchId}" value

        /// Check if we have an entry in MemoryCache for a BranchId.
        member this.GetBranchIdEntry(branchId: BranchId) = this.GetFromCache<string> $"{branchIdPrefix}:{branchId}"

        /// Remove an entry in MemoryCache for a BranchId.
        member this.RemoveBranchIdEntry(branchId: BranchId) = this.Remove($"{branchIdPrefix}:{branchId}")


        /// Create a new entry in MemoryCache to confirm that a BranchId has been deleted.
        member this.CreateDeletedBranchIdEntry (branchId: BranchId) (value: string) =
            this.CreateWithDefaultExpirationTime $"{branchIdPrefix}:{branchId}:Deleted" value

        /// Check if we have an entry in MemoryCache for a deleted BranchId.
        member this.GetDeletedBranchIdEntry(branchId: BranchId) = this.GetFromCache<string> $"{branchIdPrefix}:{branchId}:Deleted"

        /// Remove an entry in MemoryCache for a deleted BranchId.
        member this.RemoveDeletedBranchIdEntry(branchId: BranchId) = this.Remove($"{branchIdPrefix}:{branchId}:Deleted")


        /// Create a new entry in MemoryCache to link an OwnerName with an OwnerId.
        member this.CreateOwnerNameEntry (ownerName: OwnerName) (ownerId: OwnerId) =
            this.CreateWithDefaultExpirationTime $"{ownerNamePrefix}:{ownerName}" ownerId

        /// Check if we have an entry in MemoryCache for an OwnerName, and return the OwnerId if we have it.
        member this.GetOwnerNameEntry(ownerName: string) = this.GetFromCache<OwnerId> $"{ownerNamePrefix}:{ownerName}"

        /// Remove an entry in MemoryCache for an OwnerName.
        member this.RemoveOwnerNameEntry(ownerName: string) = this.Remove($"{ownerNamePrefix}:{ownerName}")


        /// Create a new entry in MemoryCache to link an OrganizationName within an owner with an OrganizationId.
        ///   Names are unique only within an owner, so the key holds the owner too.
        member this.CreateOrganizationNameEntry (ownerId: OwnerId) (organizationName: OrganizationName) (organizationId: OrganizationId) =
            this.CreateWithDefaultExpirationTime (organizationNameKey ownerId organizationName) organizationId

        /// Check if we have an entry in MemoryCache for an OrganizationName within an owner, and return the OrganizationId if we have it.
        member this.GetOrganizationNameEntry (ownerId: OwnerId) (organizationName: string) =
            this.GetFromCache<OrganizationId>(organizationNameKey ownerId organizationName)

        /// Remove an entry in MemoryCache for an OrganizationName within an owner.
        member this.RemoveOrganizationNameEntry (ownerId: OwnerId) (organizationName: string) = this.Remove(organizationNameKey ownerId organizationName)


        /// Create a new entry in MemoryCache to link a RepositoryName within an owner and organization with a RepositoryId.
        ///   Names are unique only within an organization, so the key holds the owner and organization too.
        member this.CreateRepositoryNameEntry
            (ownerId: OwnerId)
            (organizationId: OrganizationId)
            (repositoryName: RepositoryName)
            (repositoryId: RepositoryId)
            =
            this.CreateWithDefaultExpirationTime (repositoryNameKey ownerId organizationId repositoryName) repositoryId

        /// Check if we have an entry in MemoryCache for a RepositoryName within an owner and organization, and return the
        ///   RepositoryId if we have it.
        member this.GetRepositoryNameEntry (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryName: string) =
            this.GetFromCache<RepositoryId>(repositoryNameKey ownerId organizationId repositoryName)

        /// Remove an entry in MemoryCache for a RepositoryName within an owner and organization.
        member this.RemoveRepositoryNameEntry (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryName: string) =
            this.Remove(repositoryNameKey ownerId organizationId repositoryName)


        /// Create a new entry in MemoryCache to link a BranchName with a BranchId.
        member this.CreateBranchNameEntry(repositoryId: string, branchName: string, branchId: BranchId) =
            this.CreateWithDefaultExpirationTime (branchNameKey repositoryId branchName) branchId

        /// Create a new entry in MemoryCache to link a BranchName with a BranchId.
        member this.CreateBranchNameEntry(repositoryId: RepositoryId, branchName: string, branchId: BranchId) =
            this.CreateWithDefaultExpirationTime (branchNameKey (string repositoryId) branchName) branchId

        /// Check if we have an entry in MemoryCache for a BranchName, and return the BranchId if we have it.
        member this.GetBranchNameEntry(repositoryId: string, branchName: string) = this.GetFromCache<BranchId>(branchNameKey repositoryId branchName)

        /// Check if we have an entry in MemoryCache for a BranchName, and return the BranchId if we have it.
        member this.GetBranchNameEntry(repositoryId: RepositoryId, branchName: string) =
            this.GetFromCache<BranchId>(branchNameKey (string repositoryId) branchName)

        /// Remove an entry in MemoryCache for a BranchName.
        member this.RemoveBranchNameEntry(repositoryId: string, branchName: string) = this.Remove(branchNameKey repositoryId branchName)

        /// Remove an entry in MemoryCache for a BranchName.
        member this.RemoveBranchNameEntry(repositoryId: RepositoryId, branchName: string) = this.Remove(branchNameKey (string repositoryId) branchName)


        /// Create a new entry in MemoryCache to store the current thread count information.
        member this.CreateThreadCountEntry(threadInfo: string) =
            use newCacheEntry = this.CreateEntry("ThreadCounts", Value = threadInfo, AbsoluteExpiration = DateTimeOffset.UtcNow.AddSeconds 6)
            ()

        /// Check if we have an entry in MemoryCache for the current ThreadCount.
        member this.GetThreadCountEntry() = this.GetFromCache<string> "ThreadCounts"

        /// Create a new entry in MemoryCache to store context information for an Orleans grain.
        member this.CreateOrleansContextEntry(grainId: GrainId, orleansContext: Dictionary<string, obj>) =
            use newCacheEntry =
                this.CreateEntry($"{orleansContextPrefix}:{grainId}", Value = orleansContext, AbsoluteExpiration = DateTimeOffset.UtcNow.AddSeconds 60)

            ()

        /// Check if we have an entry in MemoryCache for the Orleans context, and return the value if we have it.
        member this.GetOrleansContextEntry(grainId: GrainId) =
            this.GetFromCache<Dictionary<string, obj>> $"{orleansContextPrefix}:{grainId}"
            |> Option.bind (fun orleansContext -> Some(orleansContext :> IReadOnlyDictionary<string, obj>))

    /// Orders publishing a Repository's deleted state in this process's cache against forgetting it (#1220). A lookup
    ///   reads the generation before it asks the Repository actor, and publishes the answer only if no Forget ran since,
    ///   so an answer read before a committed delete or undelete never reaches the cache after that change cleared it.
    ///   The check and the write are one step under the lock, as are the bump and the removal, so a reader never sees an
    ///   earlier answer. This covers this process's cache only: a caller still returns the answer it received, and other
    ///   processes keep their own entries until they expire.
    type internal DeletedStateGeneration() =
        let gate = obj ()
        let mutable generation = 0L

        /// The current generation, read before asking the Repository actor.
        member internal _.Read() = lock gate (fun () -> generation)

        /// Bumps the generation and removes the Repository's cached deleted state, as one step.
        member internal _.Forget(cache: IMemoryCache, repositoryId: RepositoryId) =
            lock gate (fun () ->
                generation <- generation + 1L
                cache.RemoveDeletedRepositoryIdEntry repositoryId)

        /// Caches the Repository's deleted state only if no Forget ran since `observed` was read, as one step. Returns
        ///   whether it wrote.
        member internal _.TryPublish(cache: IMemoryCache, repositoryId: RepositoryId, observed: int64, value: string) =
            lock gate (fun () ->
                if generation = observed then
                    cache.CreateDeletedRepositoryIdEntry repositoryId value
                    true
                else
                    false)

    /// This process's generation for Repository deleted-state entries.
    let internal deletedRepositoryGeneration = DeletedStateGeneration()

    /// Lists the organization-name entries, as (owner, name), that an organization event makes stale: the created name,
    ///   which may be cached as missing; the old and new names on a rename; and the current name on a delete.
    let staleOrganizationNameEntries
        (ownerId: OwnerId)
        (currentName: OrganizationName)
        (eventType: Grace.Types.Organization.OrganizationEventType)
        : (OwnerId * OrganizationName) list
        =
        match eventType with
        | Grace.Types.Organization.OrganizationEventType.Created (_, organizationName, createdOwnerId) -> [ createdOwnerId, organizationName ]
        | Grace.Types.Organization.OrganizationEventType.NameSet newName ->
            [
                ownerId, currentName
                ownerId, newName
            ]
        | Grace.Types.Organization.OrganizationEventType.LogicalDeleted _
        | Grace.Types.Organization.OrganizationEventType.PhysicalDeleted -> [ ownerId, currentName ]
        | _ -> []

    /// Lists the repository-name entries, as (owner, organization, name), that a repository event makes stale: the created
    ///   name, which may be cached as missing; the old and new names on a rename; and the current name on a delete.
    let staleRepositoryNameEntries
        (ownerId: OwnerId)
        (organizationId: OrganizationId)
        (currentName: RepositoryName)
        (eventType: Grace.Types.Repository.RepositoryEventType)
        : (OwnerId * OrganizationId * RepositoryName) list
        =
        match eventType with
        | Grace.Types.Repository.RepositoryEventType.Created (repositoryName, _, createdOwnerId, createdOrganizationId, _) ->
            [
                createdOwnerId, createdOrganizationId, repositoryName
            ]
        | Grace.Types.Repository.RepositoryEventType.NameSet newName ->
            [
                ownerId, organizationId, currentName
                ownerId, organizationId, newName
            ]
        | Grace.Types.Repository.RepositoryEventType.LogicalDeleted _
        | Grace.Types.Repository.RepositoryEventType.PhysicalDeleted -> [ ownerId, organizationId, currentName ]
        | _ -> []

    /// Removes the cached organization names that this organization event makes stale.
    let forgetStaleOrganizationNames (memoryCache: IMemoryCache) ownerId currentName eventType =
        for (entryOwnerId, organizationName) in staleOrganizationNameEntries ownerId currentName eventType do
            memoryCache.RemoveOrganizationNameEntry entryOwnerId organizationName

    /// Removes the cached repository names that this repository event makes stale.
    let forgetStaleRepositoryNames (memoryCache: IMemoryCache) ownerId organizationId currentName eventType =
        for (entryOwnerId, entryOrganizationId, repositoryName) in staleRepositoryNameEntries ownerId organizationId currentName eventType do
            memoryCache.RemoveRepositoryNameEntry entryOwnerId entryOrganizationId repositoryName

    /// Lists the names a physical deletion must release: the name the resource was created with, which the storage lookup
    ///   still matches, and its current name, once each regardless of case.
    let namesReleasedByPhysicalDeletion (createdName: string option) (currentName: string) =
        [
            yield! Option.toList createdName
            currentName
        ]
        |> List.filter (fun name -> not (String.IsNullOrEmpty name))
        |> List.distinctBy normalizeNameForKey

    /// Returns the name an organization was created with, from its stored events.
    let createdOrganizationName (events: Grace.Types.Organization.OrganizationEvent seq) =
        events
        |> Seq.tryPick (fun organizationEvent ->
            match organizationEvent.Event with
            | Grace.Types.Organization.OrganizationEventType.Created (_, organizationName, _) -> Some organizationName
            | _ -> None)

    /// Returns the name a repository was created with, from its stored events.
    let createdRepositoryName (events: Grace.Types.Repository.RepositoryEvent seq) =
        events
        |> Seq.tryPick (fun repositoryEvent ->
            match repositoryEvent.Event with
            | Grace.Types.Repository.RepositoryEventType.Created (repositoryName, _, _, _, _) -> Some repositoryName
            | _ -> None)

    /// One key's semaphore in a NameGate, with the number of callers holding or waiting for it.
    [<AllowNullLiteral>]
    type NameGateEntry() =
        member val Semaphore = new SemaphoreSlim(1, 1)
        member val Users = 0 with get, set

    /// Serializes, within this process, a by-name lookup (from its storage read through publishing what it found) with
    ///   a physical deletion's release of that name. Keys are normalized scoped name keys. An entry lives only while a
    ///   caller holds or waits for it, so the gate holds no entry for an idle name.
    type NameGate() =
        let sync = obj ()
        let entries = Dictionary<string, NameGateEntry>(StringComparer.Ordinal)

        /// Counts this key's caller, creating its entry if it has none.
        let enter key =
            lock sync (fun () ->
                let entry =
                    match entries.TryGetValue key with
                    | true, entry -> entry
                    | _ ->
                        let entry = NameGateEntry()
                        entries[key] <- entry
                        entry

                entry.Users <- entry.Users + 1
                entry)

        /// Releases this key's semaphore and drops its entry once no caller holds or waits for it.
        let leave key (entry: NameGateEntry) =
            entry.Semaphore.Release() |> ignore

            lock sync (fun () ->
                entry.Users <- entry.Users - 1

                if entry.Users = 0 then
                    entries.Remove key |> ignore
                    entry.Semaphore.Dispose())

        /// The number of keys held or waited for.
        member _.Count = lock sync (fun () -> entries.Count)

        /// Waits for every key, in ordinal order so two callers that need overlapping keys can't deadlock, and returns
        ///   a handle that releases them all.
        member _.AcquireAsync(keys: string seq) : Task<IDisposable> =
            task {
                let ordered =
                    keys
                    |> Seq.distinct
                    |> Seq.sortWith (fun first second -> String.CompareOrdinal(first, second))
                    |> Seq.toList

                let held = List<string * NameGateEntry>()

                for key in ordered do
                    let entry = enter key
                    do! entry.Semaphore.WaitAsync()
                    held.Add((key, entry))

                let released = ref 0

                return
                    { new IDisposable with
                        member _.Dispose() =
                            if Interlocked.Exchange(&released.contents, 1) = 0 then
                                for index in held.Count - 1 .. -1 .. 0 do
                                    let key, entry = held[index]
                                    leave key entry
                    }
            }

    /// The process-wide gate for organization, repository and branch names.
    let nameLookupGate = NameGate()

    /// Runs a by-name lookup, from its storage read through publishing what it found, while holding the name's gate.
    let lookupUnderNameGate (gate: NameGate) (keys: string list) (lookup: unit -> Task<'T>) =
        task {
            use! _held = gate.AcquireAsync keys
            return! lookup ()
        }

    /// Physically erases a named resource: while holding every name's gate, clears each name's mappings, then erases
    ///   storage. If a clear fails, storage is left as it was, so a retry still finds the history it needs.
    let releaseNamesThenErase (gate: NameGate) (names: 'Name list) (keyOf: 'Name -> string) (clear: 'Name -> Task) (erase: unit -> Task) =
        task {
            use! _held = gate.AcquireAsync(names |> List.map keyOf)

            for name in names do
                do! clear name

            do! erase ()
        }
