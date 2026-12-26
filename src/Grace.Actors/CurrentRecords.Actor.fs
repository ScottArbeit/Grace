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

/// Finds stored Branches by the values they hold now, after every event. A search reads every Branch in the Repository and decides
/// in F#, so callers never name a stored event field.
[<RequireQualifiedAccess>]
module CurrentRecords =

    /// One stored record as Cosmos returns it. State is null or empty after its grain cleared it. The type stays public, because
    /// the Cosmos serializer skips an internal type's State and then every record looks empty.
    type StoredEvents<'Event>() =
        /// Stores the grain's events, oldest first.
        member val public State: 'Event array = Array.empty with get, set

    /// Raised when the Branches of a Repository couldn't all be read. There is no partial answer.
    exception BranchSearchFailed of cause: exn

    /// Reads a Repository's Branches, logically deleted ones included, or raises BranchSearchFailed. A Branch's latest References
    /// can be out of date here, so use only its own fields, such as its parent.
    let private readBranches (repositoryId: RepositoryId) =
        task {
            match actorStateStorageProvider with
            | AzureCosmosDb ->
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

                let branches = List<BranchDto>()
                let mutable requestCharge = 0.0

                try
                    use iterator = cosmosContainer.GetItemQueryIterator<StoredEvents<BranchEvent>>(query)

                    while iterator.HasMoreResults do
                        let! page = iterator.ReadNextAsync()
                        requestCharge <- requestCharge + page.RequestCharge

                        for record in page.Resource do
                            if
                                not (isNull record.State)
                                && record.State.Length > 0
                            then
                                branches.Add(
                                    record.State
                                    |> Array.fold (fun branch event -> BranchDto.UpdateDto event branch) BranchDto.Default
                                )
                with
                | ex -> raise (BranchSearchFailed ex)

                if not (isNull Activity.Current) then
                    Activity.Current.SetTag("totalRequestCharge", $"{requestCharge}")
                    |> ignore

                return branches
            | storageProvider -> return invalidOp $"Can't search stored records with actor state storage provider {storageProvider}."
        }

    /// Finds the live Branches whose recorded parent is this one now, wherever they were created. The Branch itself is left
    /// out, because asking its own busy grain would wait forever.
    let findChildBranchIds (repositoryId: RepositoryId) (parentBranchId: BranchId) =
        task {
            let! branches = readBranches repositoryId

            return
                branches.ToArray()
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

    /// Decides whether this Branch's parents lead back to it through live Branches, as moves could store before Grace refused
    /// them. A forced delete would follow such a loop back to this Branch's busy grain. A Branch that is its own parent isn't one,
    /// because `findChildBranchIds` leaves the Branch itself out.
    let isInLiveParentLoop (repositoryId: RepositoryId) (branchId: BranchId) (parentBranchId: BranchId) =
        task {
            if parentBranchId = branchId then
                return false
            else
                let! branches = readBranches repositoryId
                let parents = Dictionary<BranchId, BranchId>()

                for branch in branches do
                    if branch.DeletedAt.IsNone then
                        parents[branch.BranchId] <- branch.ParentBranchId

                return leadsTo parents branchId parentBranchId Set.empty
        }

    /// Decides whether `candidateId` is this Branch or is anywhere under it. Such a Branch can't become its parent. It reads
    /// storage instead of asking grains, because a grain on the way up can be waiting for this same command.
    let isBranchOrDescendant (repositoryId: RepositoryId) (branchId: BranchId) (candidateId: BranchId) =
        task {
            if candidateId = branchId then
                return true
            else
                let! branches = readBranches repositoryId
                let parents = Dictionary<BranchId, BranchId>()

                for branch in branches do
                    parents[branch.BranchId] <- branch.ParentBranchId

                return leadsTo parents branchId candidateId Set.empty
        }
