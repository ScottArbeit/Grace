namespace Grace.Server.Tests

open Grace.Actors.Extensions.MemoryCache
open Grace.Server
open Grace.Server.Middleware
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open Grace.Types.Repository
open NodaTime
open NUnit.Framework
open System
open System.Threading.Tasks

/// Proves #1155 without hosting Grace: `POST /repository/get` answers from its one read of the Repository record, and
/// a record that is gone, or recorded under another owner or organization, gets the missing-repository answer that
/// ValidateIds gives, whatever the server's caches still say.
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
    let readOnce (scope: GraceIds) (requestedRepositoryId: string) (record: RepositoryDto) =
        task {
            let mutable reads = 0

            let read () =
                reads <- reads + 1
                Task.FromResult record

            let! result = Repository.readRepositoryForRequest scope requestedRepositoryId "correlation-1155" read
            return result, reads
        }

    /// Requires the missing-repository answer ValidateIds gives for `requestedRepositoryId`.
    let assertMissing (result: Result<RepositoryDto, GraceError>) (requestedRepositoryId: string) (expected: RepositoryError) =
        match result with
        | Ok repository -> Assert.Fail($"A gone or foreign record must not be answered; got {serialize repository}.")
        | Error error ->
            let validateIds =
                GraceError.Create
                    (ValidateIdsDecisions.notFoundErrorMessage ValidateIdsDecisions.EntityKind.Repository requestedRepositoryId)
                    "correlation-1155"

            Assert.That(error.Error, Is.EqualTo(RepositoryError.getErrorMessage expected))
            Assert.That(error.Error, Is.EqualTo validateIds.Error, "The same message ValidateIds gives.")
            Assert.That(error.CorrelationId, Is.EqualTo validateIds.CorrelationId)
            Assert.That(error.Properties, Is.Empty, "ValidateIds adds no properties to its missing-repository answer.")

    /// A record in the request's owner and organization is the answer, from one read.
    [<Test>]
    member _.``a record in the request's scope is answered from one read``() =
        task {
            let scope = newScope ()
            let record = recordedUnder scope scope.OwnerId scope.OrganizationId
            let! result, reads = readOnce scope scope.RepositoryIdString record

            Assert.That(result, Is.EqualTo(Ok record: Result<RepositoryDto, GraceError>))
            Assert.That(reads, Is.EqualTo 1, "A warm POST /repository/get makes exactly one Repository grain call.")
        }

    /// A logically deleted record still exists, so the route still answers with it; only a gone record changes.
    [<Test>]
    member _.``a logically deleted record in the request's scope is still answered``() =
        task {
            let scope = newScope ()

            let record =
                { recordedUnder scope scope.OwnerId scope.OrganizationId with DeletedAt = Some(Instant.FromUtc(2026, 12, 4, 1, 0)); DeleteReason = "logical" }

            let! result, reads = readOnce scope scope.RepositoryIdString record

            Assert.That(result, Is.EqualTo(Ok record: Result<RepositoryDto, GraceError>))
            Assert.That(reads, Is.EqualTo 1)
        }

    /// A physically deleted record reads as the default RepositoryDto; a request by ID gets the missing-ID answer.
    [<Test>]
    member _.``a gone record named by ID answers like a missing repository ID``() =
        task {
            let scope = newScope ()
            let! result, reads = readOnce scope scope.RepositoryIdString RepositoryDto.Default

            assertMissing result scope.RepositoryIdString RepositoryError.RepositoryIdDoesNotExist
            Assert.That(reads, Is.EqualTo 1, "The check adds no read.")
        }

    /// A request that named the repository by name sends no ID, and gets the missing-name answer.
    [<Test>]
    member _.``a gone record named by name answers like a missing repository name``() =
        task {
            let scope = newScope ()
            let! result, reads = readOnce scope String.Empty RepositoryDto.Default

            assertMissing result String.Empty RepositoryError.RepositoryDoesNotExist
            Assert.That(reads, Is.EqualTo 1, "The check adds no read.")
        }

    /// After a physical deletion, a new repository can reuse the ID in another organization. A stale cache entry for
    /// the old one can't make the new one answer for the old organization.
    [<Test>]
    member _.``a record that reused the ID in another organization answers like a missing repository``() =
        task {
            let scope = newScope ()
            let record = recordedUnder scope scope.OwnerId (Guid.NewGuid())
            let! result, _ = readOnce scope scope.RepositoryIdString record

            assertMissing result scope.RepositoryIdString RepositoryError.RepositoryIdDoesNotExist
        }

    /// The same holds for a new repository with the ID under another owner.
    [<Test>]
    member _.``a record that reused the ID under another owner answers like a missing repository``() =
        task {
            let scope = newScope ()
            let record = recordedUnder scope (Guid.NewGuid()) scope.OrganizationId
            let! result, _ = readOnce scope scope.RepositoryIdString record

            assertMissing result scope.RepositoryIdString RepositoryError.RepositoryIdDoesNotExist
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

/// Proves that a request by name is answered only by a record created with that name, ignoring case: the test a cold
/// by-name lookup applies to a repository's first event (#1155). A renamed repository keeps its created name's access.
[<Parallelizable(ParallelScope.All)>]
type RepositoryCreatedNameCheck() =

    /// The first event of a repository created with `name`.
    let created (name: string) = Created(RepositoryName name, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ObjectStorageProvider.AzureBlobStorage)

    /// Runs the check the Repository grain applies before answering a request by name.
    let matches (events: RepositoryEventType list) (name: string) = Grace.Actors.Repository.createdWithName events name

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

    /// After a rename, the current name doesn't answer by name, as it doesn't today through the cold lookup.
    [<Test>]
    member _.``a renamed repository does not match its current name``() =
        Assert.That(
            matches
                [
                    created "alpha-repo"
                    NameSet(RepositoryName "beta-repo")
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

    /// Only the first event counts, as the cold lookup reads only `State[0]`.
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
