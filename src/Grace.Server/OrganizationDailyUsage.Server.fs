namespace Grace.Server

open Grace.Server.Security
open Grace.Types.Authorization
open Grace.Types.Common
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

/// Reads the storage an Organization used on one UTC day, for a caller who administers that Organization (Issue #1366).
///
/// No route calls this yet. Issue #1362 supplies the daily Repository results and the public response.
module internal OrganizationDailyUsage =

    /// An Organization's byte-time for one UTC day. `Unknown` carries no partial sum, so it cannot pass for a total.
    type DailyTotal =
        /// Exact byte-nanoseconds, because Grace records each storage change to the nanosecond.
        | Known of byteNanoseconds: bigint
        | Unknown

    /// The answer the read produced, before a route writes it to a response.
    type Outcome =
        | Total of DailyTotal
        | Forbidden
        | NotFound
        | Unavailable

    /// OwnerAdmin, SystemAdmin and SystemOperator include OrganizationAdmin. RepositoryAdmin does not, so it cannot use
    /// this total to work out what sibling Repositories store.
    let permission (ownerId: OwnerId) (organizationId: OrganizationId) = Operation.OrganizationAdmin, Resource.Organization(ownerId, organizationId)

    /// Adds the verified results of every Repository in the Organization. One Repository without a verified result makes
    /// the total unknown. Results for other Repositories are ignored, even when repeated. A second result for one of the
    /// Organization's own Repositories raises.
    let total (repositories: Set<RepositoryId>) (verified: (RepositoryId * bigint) list) =
        let byRepository = Dictionary<RepositoryId, bigint>()

        for repositoryId, byteNanoseconds in verified do
            if repositories.Contains repositoryId then
                byRepository.Add(repositoryId, byteNanoseconds)

        if repositories
           |> Set.forall byRepository.ContainsKey then
            repositories
            |> Seq.sumBy (fun repositoryId -> byRepository[repositoryId])
            |> Known
        else
            Unknown

    /// Checks permission before any read and again before answering, so a denied or revoked caller learns nothing.
    ///
    /// The caller binds the reads to one Organization and UTC day. `listRepositories` returns None when Grace cannot
    /// establish which Repositories belong in that day. `readVerified` returns only results whose coverage of the whole
    /// day is verified, including verified zeros. Any failure is reported to `reportFailure` and is retryable.
    let readWith
        (reportFailure: exn -> unit)
        (check: unit -> Task<PermissionEvaluation>)
        (lookupOwner: CancellationToken -> Task<OwnerId option>)
        (listRepositories: CancellationToken -> Task<Set<RepositoryId> option>)
        (readVerified: Set<RepositoryId> -> CancellationToken -> Task<(RepositoryId * bigint) list>)
        (ownerId: OwnerId)
        (token: CancellationToken)
        =
        task {
            /// Only a decision made before the deadline counts. A check that could not run fails the read.
            let allowed () =
                task {
                    let! evaluation = (check ()).WaitAsync(token)
                    token.ThrowIfCancellationRequested()

                    match evaluation with
                    | Decided (Allowed _) -> return true
                    | Decided (Denied _) -> return false
                    | CouldNotEvaluate ex -> return raise ex
                }

            /// Produces the answer for a caller whose first check passed.
            let read () =
                task {
                    let! recordedOwnerId = lookupOwner token

                    if recordedOwnerId <> Some ownerId then
                        return NotFound
                    else
                        match! listRepositories token with
                        | None -> return Total Unknown
                        | Some repositories ->
                            let! verified = readVerified repositories token
                            return Total(total repositories verified)
                }

            try
                match! allowed () with
                | false -> return Forbidden
                | true ->
                    let! outcome = read ()
                    let! stillAllowed = allowed ()
                    return if stillAllowed then outcome else Forbidden
            with
            | ex ->
                reportFailure ex
                return Unavailable
        }
