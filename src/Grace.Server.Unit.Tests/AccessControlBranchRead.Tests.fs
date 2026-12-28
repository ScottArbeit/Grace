namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Types.Authorization
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Net
open System.Threading

/// Covers Issue #1410: a page of the Branch grant query that fails, is throttled or is cancelled is an error to the
/// caller of `readBranchIdsForPrincipalsWith`, even after an earlier page succeeded. The read never returns an empty or
/// partial set of BranchIds in its place. Pages come from a scripted Cosmos container, so each fault is deterministic.
[<Parallelizable(ParallelScope.All)>]
type AccessControlBranchReadTests() =

    let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
    let firstBranchId, secondBranchId = Guid.NewGuid(), Guid.NewGuid()

    let principals =
        [
            { PrincipalType = PrincipalType.User; PrincipalId = string (Guid.NewGuid()) }
        ]

    /// The scope key a Branch-scope AccessControl item stores in `PartitionKey3`.
    let branchScope branchId = box (AccessControl.getScopeKey (Scope.Branch(ownerId, organizationId, repositoryId, branchId)))

    let firstPage = Ok [| branchScope firstBranchId |]
    let secondPage = Ok [| branchScope secondBranchId |]

    /// The error Cosmos DB raises for a page after a throttled request exhausts the client's retries.
    let throttled () = Error(CosmosException("Request rate is large.", HttpStatusCode.TooManyRequests, 3200, "test", 1.0) :> exn)

    /// The error Cosmos DB raises for a page when the service cannot answer.
    let unavailable () = Error(CosmosException("Service unavailable.", HttpStatusCode.ServiceUnavailable, 0, "test", 0.0) :> exn)

    /// The error a page read raises when the caller's token is cancelled while the read is in flight.
    let cancelled () = Error(OperationCanceledException("The page read was cancelled.") :> exn)

    /// Runs the read against the given pages and returns its outcome and the number of pages it read.
    let readAsync pages =
        task {
            let container = RecordingCosmosContainer(fun _ -> pages)

            try
                let! branchIds =
                    Services.readBranchIdsForPrincipalsWith container (QueryRequestOptions(MaxItemCount = 1)) repositoryId principals CancellationToken.None

                return Ok branchIds, container.PagesRead
            with
            | ex -> return Error ex, container.PagesRead
        }

    /// Asserts that the read raised the expected error at the expected page and returned no BranchIds.
    let assertFailedAt (expectedPage: int) (matches: exn -> bool) (outcome: Result<Set<Guid>, exn>, pagesRead: int) =
        match outcome with
        | Ok branchIds -> Assert.Fail($"The read returned {branchIds} instead of an error.")
        | Error ex -> Assert.That(matches ex, Is.True, $"Unexpected error: {ex}")

        Assert.That(pagesRead, Is.EqualTo(expectedPage))

    let isStatus status (ex: exn) =
        match ex with
        | :? CosmosException as cosmos -> cosmos.StatusCode = status
        | _ -> false

    let isCancellation (ex: exn) = ex :? OperationCanceledException

    /// Shows the scripted pages reach the read, so each failure case below fails on the page it names.
    [<Test>]
    member _.``Every successful page contributes its BranchIds``() =
        task {
            let! outcome, pagesRead = readAsync [ firstPage; secondPage ]

            Assert.That(
                outcome,
                Is.EqualTo(
                    Ok(
                        Set.ofList [ firstBranchId
                                     secondBranchId ]
                    ): Result<Set<Guid>, exn>
                )
            )

            Assert.That(pagesRead, Is.EqualTo(2))
        }

    [<Test>]
    member _.``A throttled first page is an error, not an empty set``() =
        task {
            let! result = readAsync [ throttled (); firstPage ]
            assertFailedAt 1 (isStatus HttpStatusCode.TooManyRequests) result
        }

    [<Test>]
    member _.``A throttled page after a successful page is an error, not a partial set``() =
        task {
            let! result =
                readAsync [ firstPage
                            throttled ()
                            secondPage ]

            assertFailedAt 2 (isStatus HttpStatusCode.TooManyRequests) result
        }

    [<Test>]
    member _.``A failed page after a successful page is an error, not a partial set``() =
        task {
            let! result =
                readAsync [ firstPage
                            unavailable ()
                            secondPage ]

            assertFailedAt 2 (isStatus HttpStatusCode.ServiceUnavailable) result
        }

    [<Test>]
    member _.``A cancelled page after a successful page is an error, not a partial set``() =
        task {
            let! result =
                readAsync [ firstPage
                            cancelled ()
                            secondPage ]

            assertFailedAt 2 isCancellation result
        }
