namespace Grace.Server.Tests

open Grace.Actors.Extensions.MemoryCache
open Grace.Server
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Repository
open NodaTime
open NUnit.Framework
open System
open System.Threading.Tasks

/// Checks the two Repository ID lookups without starting a server or reading stored data.
type RepositoryLookupTests() =

    /// The caller supplies IDs. Only the separate Branch listing takes a result limit.
    [<Test>]
    member _.``lookup requests omit MaxCount and the Branch listing keeps it``() =
        let ids = [| Guid.NewGuid() |]
        let branches = Grace.Shared.Parameters.Repository.GetBranchesByBranchIdParameters(BranchIds = ids, IncludeDeleted = true)
        let references = Grace.Shared.Parameters.Repository.GetReferencesByReferenceIdParameters(ReferenceIds = ids)
        let listing = Grace.Shared.Parameters.Repository.GetBranchesParameters(MaxCount = 12)

        Assert.That(serialize branches, Does.Not.Contain "MaxCount")
        Assert.That(serialize references, Does.Not.Contain "MaxCount")
        Assert.That(serialize listing, Does.Contain "MaxCount")

    /// Repeated IDs count toward the limit and keep their positions in the query input.
    [<TestCase(1)>]
    [<TestCase(1000)>]
    member _.``lookup keeps every listed ID in order``(count: int) =
        let first, second = Guid.NewGuid(), Guid.NewGuid()
        let ids = Array.init count (fun index -> if index = 1 then second else first)

        match Repository.validateLookupIds ids Grace.Shared.Validation.Errors.RepositoryError.ReferenceIdsAreRequired with
        | Ok accepted -> Assert.That(accepted, Is.EqualTo<Guid array>(ids))
        | Error message -> Assert.Fail message

    /// Repeated IDs count toward the limit, and the error tells the caller how many IDs to send.
    [<Test>]
    member _.``lookup rejects 1001 entries even when every ID is the same``() =
        let ids = Array.create 1001 (Guid.NewGuid())

        match Repository.validateLookupIds ids Grace.Shared.Validation.Errors.RepositoryError.BranchIdsAreRequired with
        | Error message -> Assert.That(message, Is.EqualTo("Provide at most 1000 IDs per lookup."))
        | Ok _ -> Assert.Fail "The lookup accepted 1001 repeated IDs."

    /// A missing or empty list cannot reach a lookup.
    [<Test>]
    member _.``lookup requires a nonempty list``() =
        for ids in [ null; Seq.empty<Guid> ] do
            let result = Repository.validateLookupIds ids Grace.Shared.Validation.Errors.RepositoryError.BranchIdsAreRequired
            Assert.That(Result.isError result, Is.True)

/// Proves #1155 without hosting Grace: `POST /repository/get` answers from its one read of the Repository record, and
/// a record that is gone, or recorded under another owner or organization, gets no answer from the record, so the route
/// gives the not-found answer ValidateIds gives a missing repository (#1117), whatever the server's caches still say.
[<NonParallelizable>]
type RepositoryGetRecordCheck() =

    /// Builds the IDs ValidateIds would accept for a request naming a new repository by ID.
    let newScope () =
        let ownerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let repositoryId = Guid.NewGuid()

        { GraceIds.Default with
            OwnerId = ownerId
            OwnerIdString = $"{ownerId}"
            OrganizationId = organizationId
            OrganizationIdString = $"{organizationId}"
            RepositoryId = repositoryId
            RepositoryIdString = $"{repositoryId}"
            HasOwner = true
            HasOrganization = true
            HasRepository = true
        }

    /// A stored record for the repository the scope names, recorded under `ownerId` and `organizationId`.
    let recordedUnder (scope: GraceIds) ownerId organizationId =
        { RepositoryDto.Default with
            RepositoryId = scope.RepositoryId
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryName = RepositoryName "recorded"
            UpdatedAt = Some(Instant.FromUtc(2026, 12, 4, 0, 0))
        }

    /// Runs the route's check over `record`, counting how many times it reads the record.
    let readOnce (scope: GraceIds) (record: RepositoryDto) =
        task {
            let mutable reads = 0

            let read () =
                reads <- reads + 1
                Task.FromResult record

            let! result = Repository.readRepositoryForRequest scope read
            return result, reads
        }

    /// Requires that the record doesn't answer, so the route answers as for a missing repository.
    let assertMissing (result: RepositoryDto option) =
        match result with
        | Some repository -> Assert.Fail($"A gone or foreign record must not be answered; got {serialize repository}.")
        | None -> ()

    /// A record in the request's owner and organization is the answer, from one read.
    [<Test>]
    member _.``a record in the request's scope is answered from one read``() =
        task {
            let scope = newScope ()
            let record = recordedUnder scope scope.OwnerId scope.OrganizationId
            let! result, reads = readOnce scope record

            Assert.That(result, Is.EqualTo(Some record))
            Assert.That(reads, Is.EqualTo 1, "A warm POST /repository/get makes exactly one Repository grain call.")
        }

    /// A logically deleted record still exists, so the route still answers with it; only a gone record changes.
    [<Test>]
    member _.``a logically deleted record in the request's scope is still answered``() =
        task {
            let scope = newScope ()

            let record =
                { recordedUnder scope scope.OwnerId scope.OrganizationId with DeletedAt = Some(Instant.FromUtc(2026, 12, 4, 1, 0)); DeleteReason = "logical" }

            let! result, reads = readOnce scope record

            Assert.That(result, Is.EqualTo(Some record))
            Assert.That(reads, Is.EqualTo 1)
        }

    /// A physically deleted record reads as the default RepositoryDto, and answers like a missing repository.
    [<Test>]
    member _.``a gone record answers like a missing repository``() =
        task {
            let scope = newScope ()
            let! result, reads = readOnce scope RepositoryDto.Default

            assertMissing result
            Assert.That(reads, Is.EqualTo 1, "The check adds no read.")
        }

    /// After a physical deletion, a new repository can reuse the ID in another organization. A stale cache entry for
    /// the old one can't make the new one answer for the old organization.
    [<Test>]
    member _.``a record that reused the ID in another organization answers like a missing repository``() =
        task {
            let scope = newScope ()
            let record = recordedUnder scope scope.OwnerId (Guid.NewGuid())
            let! result, _ = readOnce scope record

            assertMissing result
        }

    /// The same holds for a new repository with the ID under another owner.
    [<Test>]
    member _.``a record that reused the ID under another owner answers like a missing repository``() =
        task {
            let scope = newScope ()
            let record = recordedUnder scope (Guid.NewGuid()) scope.OrganizationId
            let! result, _ = readOnce scope record

            assertMissing result
        }

    /// A warm existence check answers from the server's cache alone. This process has no Orleans client, so any grain
    /// call on the cache-hit path throws here.
    [<Test>]
    member _.``a warm repository existence check makes no grain call``() =
        task {
            let scope = newScope ()
            memoryCache.CreateRepositoryIdEntry scope.OwnerId scope.OrganizationId scope.RepositoryId Grace.Shared.Constants.MemoryCache.Exists

            let! resolved =
                Grace.Actors.Services.resolveRepositoryId scope.OwnerId scope.OrganizationId scope.RepositoryIdString String.Empty "correlation-1155"

            Assert.That(resolved, Is.EqualTo(Some scope.RepositoryId))
        }

/// Checks the record selected by the name resolver against its current and created names.
[<Parallelizable(ParallelScope.All)>]
type RepositoryCreatedNameCheck() =

    /// The first event of a repository created with `name`.
    let created (name: string) = Created(RepositoryName name, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ObjectStorageProvider.AzureBlobStorage)

    /// Runs the check the Repository grain applies before answering a request by name.
    let matches (events: RepositoryEventType list) (name: string) =
        let metadata = EventMetadata.New "repository-name" "test"

        let current =
            events
            |> List.fold (fun dto event -> RepositoryDto.UpdateDto { Event = event; Metadata = metadata } dto) RepositoryDto.Default

        Grace.Actors.Repository.matchesName events current.RepositoryName name

    /// The created name answers.
    [<Test>]
    member _.``the created name matches``() = Assert.That(matches [ created "alpha-repo" ] "alpha-repo", Is.True)

    /// A case-only variant of the created name answers, as the cold lookup's case-insensitive comparison does.
    [<Test>]
    member _.``a case-only variant of the created name matches``() = Assert.That(matches [ created "alpha-repo" ] "ALPHA-Repo", Is.True)

    /// After a rename, the created (old) name still answers, as it does today through the cold lookup.
    [<Test>]
    member _.``a renamed repository still matches its created name``() =
        Assert.That(
            matches
                [
                    created "alpha-repo"
                    NameSet(RepositoryName "beta-repo")
                ]
                "alpha-repo",
            Is.True
        )

    /// The current name also answers, including when the caller uses a different case.
    [<Test>]
    member _.``a renamed repository matches its current name``() =
        Assert.That(
            matches
                [
                    created "alpha-repo"
                    NameSet(RepositoryName "beta-repo")
                ]
                "BETA-repo",
            Is.True
        )

    /// Only the created and current names can answer after successive renames.
    [<Test>]
    member _.``a renamed repository does not match an intermediate name``() =
        Assert.That(
            matches
                [
                    created "alpha-repo"
                    NameSet "beta-repo"
                    NameSet "gamma-repo"
                ]
                "beta-repo",
            Is.False
        )

    /// A repository that reuses an erased repository's ID under another name doesn't answer for the erased name.
    [<Test>]
    member _.``a repository created with another name does not match``() = Assert.That(matches [ created "new-repo" ] "old-repo", Is.False)

    /// A record with no events, such as an erased one, never matches.
    [<Test>]
    member _.``a record with no events does not match``() = Assert.That(matches [] "old-repo", Is.False)

    /// A current name alone cannot establish that this record was created.
    [<Test>]
    member _.``a history that does not start with Created does not match``() =
        Assert.That(
            matches
                [
                    NameSet(RepositoryName "old-repo")
                    created "old-repo"
                ]
                "old-repo",
            Is.False
        )
