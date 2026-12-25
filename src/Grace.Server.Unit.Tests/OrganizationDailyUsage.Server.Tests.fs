namespace Grace.Server.Unit.Tests

open Grace.Server
open Grace.Server.Security
open Grace.Types.Authorization
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open System
open System.Threading
open System.Threading.Tasks

/// Exercises the daily Organization total with the real permission evaluator and synthetic daily results.
///
/// The ways it could fail: a narrower role sees the total, a sibling Organization's bytes are added or its repeated
/// results fail the read, a missing result counts as zero or a partial sum is returned, a repeated result counts twice,
/// a denied caller learns that an Organization exists, a caller revoked during the read gets the total, or a failed read
/// looks like a decision.
[<Parallelizable(ParallelScope.All)>]
type OrganizationDailyUsageTests() =
    let ownerId = Guid.Parse("1f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9b01")
    let organizationId = Guid.Parse("1f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9b02")
    let siblingOrganizationId = Guid.Parse("1f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9b03")
    let otherOwnerId = Guid.Parse("1f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9b04")
    let repositoryA = Guid.Parse("1f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9b05")
    let repositoryB = Guid.Parse("1f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9b06")
    let siblingRepository = Guid.Parse("1f8b8f7e-5d7f-4d0c-a1b4-0c5f1c4a9b07")
    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "organization-daily-usage-test" }

    let bothRepositories = Some(set [ repositoryA; repositoryB ])

    /// 100 bytes for a full UTC day is 8,640,000 byte-seconds. 40 bytes for ten seconds is 400 byte-seconds.
    let byteSeconds (count: bigint) = count * 1000000000I
    let fullDay = repositoryA, byteSeconds 8640000I
    let tenSeconds = repositoryB, byteSeconds 400I
    let bothDays = [ fullDay; tenSeconds ]
    let expectedTotal = OrganizationDailyUsage.Total(OrganizationDailyUsage.Known(byteSeconds 8640400I))
    let unknownTotal = OrganizationDailyUsage.Total OrganizationDailyUsage.Unknown

    /// Bind each role to the scope where the role catalog allows it.
    let grantFor role =
        match role with
        | "None" -> None
        | "SiblingOrganizationAdmin" -> Some(Scope.Organization(ownerId, siblingOrganizationId), "OrganizationAdmin")
        | "OtherOwnerAdmin" -> Some(Scope.Owner otherOwnerId, "OwnerAdmin")
        | _ ->
            match Grace.Shared.Authorization.RoleCatalog.tryGetSingleScopeKind role with
            | Some "system" -> Some(Scope.System, role)
            | Some "owner" -> Some(Scope.Owner ownerId, role)
            | Some "organization" -> Some(Scope.Organization(ownerId, organizationId), role)
            | Some "repository" -> Some(Scope.Repository(ownerId, organizationId, repositoryA), role)
            | _ -> invalidArg (nameof role) role

    /// Read one synthetic day. Returns the outcome, the steps that ran in order, and the reported failures.
    let read (role: string) (scenario: string) recordedOwnerId repositories verified =
        task {
            use deadline = new CancellationTokenSource()
            let steps = Collections.Generic.List<string>()
            let failures = Collections.Generic.List<exn>()
            let mutable revoked = false

            /// Supply fresh assignments on each permission check.
            let assignments (scope, _) =
                task {
                    if scenario = "first-check-fails"
                       || (scenario = "last-check-fails" && steps.Count > 0) then
                        raise (TimeoutException "assignment lookup failed")

                    return
                        match grantFor role with
                        | Some (grantScope, roleId) when grantScope = scope && not revoked ->
                            [
                                {
                                    Principal = principal
                                    Scope = scope
                                    RoleId = roleId
                                    Source = "test"
                                    SourceDetail = None
                                    CreatedAt = Instant.FromUnixTimeSeconds 0L
                                }
                            ]
                        | _ -> []
                }

            let evaluator = GracePermissionEvaluator(assignments, (fun _ -> Task.FromResult [])) :> IGracePermissionEvaluator

            let check () =
                let operation, resource = OrganizationDailyUsage.permission ownerId organizationId
                evaluator.CheckAsync([ principal ], Set.empty, operation, resource)

            let lookupOwner (_: CancellationToken) : Task<OwnerId option> =
                task {
                    steps.Add "owner"
                    if scenario = "revoke-during-lookup" then revoked <- true
                    return recordedOwnerId
                }

            let listRepositories (_: CancellationToken) : Task<Set<RepositoryId> option> =
                task {
                    steps.Add "repositories"
                    return repositories
                }

            let readVerified (_: Set<RepositoryId>) (_: CancellationToken) : Task<(RepositoryId * bigint) list> =
                task {
                    steps.Add "usage"
                    if scenario = "revoke-during-read" then revoked <- true
                    if scenario = "read-fails" then failwith "daily results failed"
                    if scenario = "deadline" then deadline.Cancel()
                    return verified
                }

            let! outcome = OrganizationDailyUsage.readWith failures.Add check lookupOwner listRepositories readVerified ownerId deadline.Token
            return outcome, List.ofSeq steps, List.ofSeq failures
        }

    let everyStep = [ "owner"; "repositories"; "usage" ]

    /// OrganizationAdmin and the wider administrators that include it get the exact sum.
    [<TestCase("OrganizationAdmin")>]
    [<TestCase("OwnerAdmin")>]
    [<TestCase("SystemAdmin")>]
    [<TestCase("SystemOperator")>]
    member _.``administrators of the Organization read its daily total``(role: string) =
        task {
            let! outcome, steps, failures = read role "success" (Some ownerId) bothRepositories bothDays
            Assert.That(outcome, Is.EqualTo expectedTotal)
            Assert.That(steps, Is.EqualTo everyStep)
            Assert.That(failures, Is.Empty)
        }

    /// Every other role is refused before any read, so it cannot tell an existing Organization from a missing one.
    [<TestCase("None")>]
    [<TestCase("RepositoryAdmin")>]
    [<TestCase("OrganizationContributor")>]
    [<TestCase("OrganizationReader")>]
    [<TestCase("OwnerContributor")>]
    [<TestCase("OwnerReader")>]
    [<TestCase("SystemReader")>]
    [<TestCase("SiblingOrganizationAdmin")>]
    [<TestCase("OtherOwnerAdmin")>]
    member _.``other callers are refused before anything is read``(role: string) =
        task {
            let! existing, existingSteps, _ = read role "success" (Some ownerId) bothRepositories bothDays
            let! missing, missingSteps, _ = read role "success" None None []
            Assert.That(existing, Is.EqualTo OrganizationDailyUsage.Forbidden)
            Assert.That(missing, Is.EqualTo existing)
            Assert.That(existingSteps, Is.Empty)
            Assert.That(missingSteps, Is.Empty)
        }

    /// A missing Organization and one recorded under another Owner give the same answer, without reading usage.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.``an Organization outside the Owner is not found``(recordedElsewhere: bool) =
        task {
            let recordedOwnerId = if recordedElsewhere then Some otherOwnerId else None
            let! outcome, steps, _ = read "OwnerAdmin" "success" recordedOwnerId bothRepositories bothDays
            Assert.That(outcome, Is.EqualTo OrganizationDailyUsage.NotFound)
            Assert.That(steps, Is.EqualTo [ "owner" ])
        }

    /// One Repository without a verified result makes the whole total unknown. No partial sum is returned.
    [<Test>]
    member _.``a Repository without a verified result makes the total unknown``() =
        task {
            let! outcome, _, failures = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories [ fullDay ]
            Assert.That(outcome, Is.EqualTo unknownTotal)
            Assert.That(failures, Is.Empty)
        }

    /// When Grace cannot say which Repositories belong in the day, no set of results can complete it.
    [<Test>]
    member _.``an unestablished Repository list makes the total unknown``() =
        task {
            let! outcome, steps, _ = read "OrganizationAdmin" "success" (Some ownerId) None bothDays
            Assert.That(outcome, Is.EqualTo unknownTotal)
            Assert.That(steps, Is.EqualTo [ "owner"; "repositories" ])
        }

    /// Verified zero is a known result, unlike a missing one.
    [<Test>]
    member _.``verified zero stays distinct from unknown``() =
        task {
            let zero =
                [
                    repositoryA, 0I
                    repositoryB, 0I
                ]

            let! outcome, _, _ = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories zero
            Assert.That(outcome, Is.EqualTo(OrganizationDailyUsage.Total(OrganizationDailyUsage.Known 0I)))
        }

    /// A result for a sibling Organization's Repository neither adds bytes nor completes the total.
    [<Test>]
    member _.``results outside the Organization are not counted``() =
        task {
            let sibling = siblingRepository, 9_999I
            let! complete, _, _ = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories (sibling :: bothDays)
            let! incomplete, _, _ = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories [ fullDay; sibling ]
            Assert.That(complete, Is.EqualTo expectedTotal)
            Assert.That(incomplete, Is.EqualTo unknownTotal)
        }

    /// Repeated results for a sibling Organization's Repository must not make this Organization's total unavailable.
    [<Test>]
    member _.``repeated results outside the Organization are ignored``() =
        task {
            let repeated =
                [
                    siblingRepository, 9_999I
                    siblingRepository, 1I
                ]

            let! complete, _, completeFailures = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories (repeated @ bothDays)
            let! incomplete, _, incompleteFailures = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories (fullDay :: repeated)
            Assert.That(complete, Is.EqualTo expectedTotal)
            Assert.That(completeFailures, Is.Empty)
            Assert.That(incomplete, Is.EqualTo unknownTotal)
            Assert.That(incompleteFailures, Is.Empty)
        }

    /// The largest Repository days exceed 64 bits, so the sum must stay exact beyond them.
    [<Test>]
    member _.``totals beyond 64 bits stay exact``() =
        task {
            let largestDay = byteSeconds (bigint Int64.MaxValue * 86400I)

            let days =
                [
                    repositoryA, largestDay
                    repositoryB, 1I
                ]

            let! outcome, _, _ = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories days
            let expected = bigint.Parse "796899343984252629724800000000001"
            Assert.That(outcome, Is.EqualTo(OrganizationDailyUsage.Total(OrganizationDailyUsage.Known expected)))
        }

    /// Two results for one Repository and day break the one-row rule, so the read fails instead of choosing or adding.
    [<Test>]
    member _.``a repeated Repository result is unavailable``() =
        task {
            let! outcome, _, failures = read "OrganizationAdmin" "success" (Some ownerId) bothRepositories (fullDay :: bothDays)
            Assert.That(outcome, Is.EqualTo OrganizationDailyUsage.Unavailable)
            Assert.That(failures, Has.Length.EqualTo 1)
        }

    /// A caller who loses the role during the read gets neither the total nor a not-found answer.
    [<TestCase("revoke-during-lookup", false)>]
    [<TestCase("revoke-during-read", true)>]
    member _.``permission is checked again after the reads``(scenario: string, exists: bool) =
        task {
            let recordedOwnerId = if exists then Some ownerId else None
            let! outcome, steps, _ = read "OrganizationAdmin" scenario recordedOwnerId bothRepositories bothDays
            Assert.That(outcome, Is.EqualTo OrganizationDailyUsage.Forbidden)
            Assert.That(steps, Is.EqualTo(if exists then everyStep else [ "owner" ]))
        }

    /// A check or read that could not finish is retryable. It is never a denial, a missing Organization or an unknown day.
    [<TestCase("first-check-fails", 0)>]
    [<TestCase("last-check-fails", 3)>]
    [<TestCase("read-fails", 3)>]
    [<TestCase("deadline", 3)>]
    member _.``a check or read that cannot finish is unavailable``(scenario: string, expectedSteps: int) =
        task {
            let! outcome, steps, failures = read "OrganizationAdmin" scenario (Some ownerId) bothRepositories bothDays
            Assert.That(outcome, Is.EqualTo OrganizationDailyUsage.Unavailable)
            Assert.That(steps, Has.Length.EqualTo expectedSteps)
            Assert.That(failures, Has.Length.EqualTo 1)
        }
