namespace Grace.Actors

open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Types
open Grace.Types.Branch
open Grace.Types.Common
open Microsoft.Azure.Cosmos
open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading.Tasks

/// Finds stored records by the values they hold now, after every event. A search reads each record in a scope that no event
/// changes and decides in F#, so callers never name a stored event field. A read that fails raises.
[<RequireQualifiedAccess>]
module CurrentRecords =

    /// One stored record as Cosmos returns it. State is null or empty after its grain cleared it. The type stays public, because
    /// the Cosmos serializer skips an internal type's State and then every record looks empty.
    type StoredEvents<'Event>() =
        /// Stores the grain's events, oldest first.
        member val public State: 'Event array = Array.empty with get, set

    /// Reads every record a query selects, or raises. There is no partial answer.
    let private readAll<'Event, 'Dto> (query: QueryDefinition) (update: 'Event -> 'Dto -> 'Dto) (initial: 'Dto) : Task<'Dto array> =
        task {
            match actorStateStorageProvider with
            | AzureCosmosDb ->
                let records = List<'Dto>()
                let mutable requestCharge = 0.0
                use iterator = cosmosContainer.GetItemQueryIterator<StoredEvents<'Event>>(query)

                while iterator.HasMoreResults do
                    let! page = iterator.ReadNextAsync()
                    requestCharge <- requestCharge + page.RequestCharge

                    for record in page.Resource do
                        if
                            not (isNull record.State)
                            && record.State.Length > 0
                        then
                            records.Add(
                                record.State
                                |> Array.fold (fun dto event -> update event dto) initial
                            )

                if not (isNull Activity.Current) then
                    Activity.Current.SetTag("totalRequestCharge", $"{requestCharge}")
                    |> ignore

                return records.ToArray()
            | storageProvider -> return invalidOp $"Can't search stored records with actor state storage provider {storageProvider}."
        }

    /// Reads a Repository's Branches, logically deleted ones included. A Branch's latest References can be out of date here, so
    /// use only its own fields, such as its parent.
    let private readBranches (repositoryId: RepositoryId) =
        let query =
            QueryDefinition(
                """
                SELECT c.State
                FROM c
                WHERE c.PartitionKey = @partitionKey
                    AND c.PartitionKey2 = @grainType
                """
            )
                .WithParameter("@partitionKey", repositoryId)
                .WithParameter("@grainType", StateName.Branch)

        readAll query BranchDto.UpdateDto BranchDto.Default

    /// Finds the live Branches whose recorded parent is this one now, wherever they were created. The Branch itself is left
    /// out, because asking its own busy grain would wait forever.
    let findChildBranchIds (repositoryId: RepositoryId) (parentBranchId: BranchId) =
        task {
            let! branches = readBranches repositoryId

            return
                branches
                |> Array.filter (fun branch ->
                    branch.ParentBranchId = parentBranchId
                    && branch.BranchId <> parentBranchId
                    && branch.DeletedAt.IsNone)
                |> Array.map (fun branch -> branch.BranchId)
        }

    /// Follows parents upward from `current`, and decides whether they lead to `branchId`. `visited` ends the walk at a loop that
    /// was stored before Grace refused them.
    let rec private leadsTo (parents: Dictionary<BranchId, BranchId>) branchId current visited =
        if current = branchId then
            true
        elif Set.contains current visited then
            false
        else
            match parents.TryGetValue current with
            | true, parentId -> leadsTo parents branchId parentId (Set.add current visited)
            | _ -> false

    /// Decides whether `candidateId` is this Branch or is anywhere under it. Such a Branch can't become its parent. It reads
    /// storage instead of asking grains, because a grain on the way up can be waiting for this same command.
    let isBranchOrDescendant (repositoryId: RepositoryId) (branchId: BranchId) (candidateId: BranchId) =
        task {
            let! branches = readBranches repositoryId
            let parents = Dictionary<BranchId, BranchId>()

            for branch in branches do
                parents[branch.BranchId] <- branch.ParentBranchId

            return leadsTo parents branchId candidateId Set.empty
        }
