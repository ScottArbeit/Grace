namespace Grace.Server.Tests

open Grace.Actors
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Reference
open Grace.Types.Common
open Grace.Types.Visibility
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Covers services Effective Promotion behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ServicesEffectivePromotionTests() =

    /// Constructs promotion Reference fixtures used by the server unit services Effective Promotion assertions.
    let createPromotionReference createdAt isDeleted hasTerminalLink =
        let links: ReferenceLinkType seq =
            if hasTerminalLink then
                [
                    ReferenceLinkType.PromotionSetTerminal(Guid.NewGuid())
                ]
            else
                [
                    ReferenceLinkType.IncludedInPromotionSet(Guid.NewGuid())
                ]

        { ReferenceDto.Default with
            ReferenceId = Guid.NewGuid()
            BranchId = Guid.NewGuid()
            DirectoryId = Guid.NewGuid()
            ReferenceType = ReferenceType.Promotion
            CreatedAt = createdAt
            Links = links
            DeletedAt = if isDeleted then Some(createdAt + Duration.FromMinutes(1.0)) else Option.None
        }

    /// Constructs terminal promotion Reference fixtures with durable visibility facts for actor authority assertions.
    let createVisiblePromotionReference createdAt visibility ownership creatorUserId =
        { createPromotionReference createdAt false true with Visibility = visibility; Ownership = ownership; CreatorUserId = creatorUserId }

    /// Constructs direct branch promotion Reference fixtures without PromotionSet workflow links.
    let createDirectPromotionReference createdAt visibility ownership creatorUserId =
        { createPromotionReference createdAt false false with Visibility = visibility; Ownership = ownership; CreatorUserId = creatorUserId; Links = [] }

    /// Constructs PromotionSet fixtures with durable visibility facts for actor authority assertions.
    let promotionSet visibility ownership creatorUserId =
        { Grace.Types.PromotionSet.PromotionSetDto.Default with
            PromotionSetId = Guid.NewGuid()
            RepositoryId = Guid.NewGuid()
            TargetBranchId = Guid.NewGuid()
            Visibility = visibility
            Ownership = ownership
            CreatorUserId = creatorUserId
        }

    let ownerId = Guid.Parse("11111111-cccc-4444-8888-111111111111")
    let organizationId = Guid.Parse("22222222-cccc-4444-8888-222222222222")
    let repositoryId = Guid.Parse("33333333-cccc-4444-8888-333333333333")
    let branchId = Guid.Parse("44444444-cccc-4444-8888-444444444444")
    let directoryVersionId = Guid.Parse("55555555-cccc-4444-8888-555555555555")
    let referenceId = Guid.Parse("66666666-cccc-4444-8888-666666666666")
    let fullSha256Hash = Sha256Hash "abcdef0123456789"
    let prefixSha256Hash = Sha256Hash "abcdef"
    let blake3Hash = Blake3Hash "root-blake3"
    let correlationId = "services-reference-projection-tests"

    /// Builds root Directory Version With Hashes test data for the server unit services Effective Promotion scenarios in this file.
    let rootDirectoryVersionWithHashes sha256Hash blake3Hash =
        DirectoryVersion.CreateWithHashes
            directoryVersionId
            ownerId
            organizationId
            repositoryId
            (RelativePath ".")
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>())
            (List<FileVersion>())
            0L

    /// Builds child Directory Version With Hashes test data for the server unit services Effective Promotion scenarios in this file.
    let childDirectoryVersionWithHashes sha256Hash blake3Hash =
        DirectoryVersion.CreateWithHashes
            directoryVersionId
            ownerId
            organizationId
            repositoryId
            (RelativePath "child")
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>())
            (List<FileVersion>())
            0L

    /// Builds legacy Created Reference Event test data for the server unit services Effective Promotion scenarios in this file.
    let legacyCreatedReferenceEvent storedSha256Hash =
        {
            Event =
                ReferenceEventType.Created(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    directoryVersionId,
                    storedSha256Hash,
                    Blake3Hash String.Empty,
                    ReferenceType.Commit,
                    ReferenceText "legacy projection commit",
                    Seq.empty,
                    System.Text.Json.Serialization.Skippable.Skip
                )
            Metadata =
                {
                    Timestamp = Instant.FromUtc(2026, 6, 11, 9, 0)
                    CorrelationId = correlationId
                    Principal = "services-projection-test"
                    ClientType = Option.None
                    Properties = Dictionary<string, string>()
                }
        }

    /// The query still sees the first Assign after the receiving Branch records a second one.
    [<Test>]
    member _.PromotionSetUsesNewerPrivateBranchPromotionWhenQueryLags() =
        task {
            let workflow = promotionSet ResourceVisibility.Public ResourceOwnership.RepositoryOwned None

            /// Creates an Assign on the receiving Branch with its own root.
            let assigned time =
                { createDirectPromotionReference time ResourceVisibility.Private ResourceOwnership.RepositoryOwned None with
                    RepositoryId = workflow.RepositoryId
                    BranchId = workflow.TargetBranchId
                }

            let earlier = assigned (Instant.FromUnixTimeSeconds 100L)
            let latest = assigned (earlier.CreatedAt + Duration.FromSeconds 1.0)
            let queried = Services.tryGetLatestEffectivePromotionReferenceForPromotionSet workflow [ earlier ]
            Assert.That(queried, Is.EqualTo(Some earlier))
            let found = Option.get queried
            let! selected = PromotionSet.selectCurrentPromotion workflow found latest (fun _ -> Task.FromResult latest)
            Assert.That(selected, Is.EqualTo(Some(latest.ReferenceId, latest.DirectoryId, latest.CreatedAt)))

            let hidden = { latest with Ownership = ResourceOwnership.ContributorOwned; CreatorUserId = Some "other" }
            let deleted = { latest with DeletedAt = Some latest.CreatedAt }

            for candidate in [ hidden; deleted ] do
                for queriedBase in [ found; ReferenceDto.Default ] do
                    let! visible = PromotionSet.selectCurrentPromotion workflow queriedBase latest (fun _ -> Task.FromResult candidate)
                    Assert.That(visible.IsNone, Is.True, "An unusable newer installed Promotion must stop publication.")

            let! current = PromotionSet.selectCurrentPromotion workflow latest earlier (fun _ -> Task.FromResult earlier)
            Assert.That(current, Is.EqualTo(Some(latest.ReferenceId, latest.DirectoryId, latest.CreatedAt)))
        }

    /// Verifies that latest effective promotion falls back from deleted terminals to direct promotion references.
    [<Test>]
    member _.LatestEffectivePromotionIgnoresDeletedTerminalReferencesAndSelectsDirectPromotion() =
        let createdAt = Instant.FromUtc(2026, 2, 21, 10, 0)

        let deletedLatestTerminal = createPromotionReference (createdAt + Duration.FromMinutes(3.0)) true true
        let latestIntermediate = createPromotionReference (createdAt + Duration.FromMinutes(2.0)) false false
        let previousTerminal = createPromotionReference (createdAt + Duration.FromMinutes(1.0)) false true

        let selected =
            Services.tryGetLatestEffectivePromotionReference (
                [
                    deletedLatestTerminal
                    latestIntermediate
                    previousTerminal
                ]
            )

        Assert.That(selected, Is.EqualTo(Some previousTerminal))

    /// Verifies that direct promotion references remain effective branch promotions.
    [<Test>]
    member _.LatestEffectivePromotionAllowsDirectPromotionReference() =
        let createdAt = Instant.FromUtc(2026, 2, 21, 12, 0)
        let nonTerminal = createDirectPromotionReference createdAt ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None

        let selected = Services.tryGetLatestEffectivePromotionReference ([ nonTerminal ])

        Assert.That(selected, Is.EqualTo(Some nonTerminal))

    /// Verifies that public branch recompute can fall back from hidden terminal tips to older direct promotions.
    [<Test>]
    member _.LatestEffectivePromotionFallsBackFromHiddenTerminalToDirectPromotion() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 10, 30)

        let hiddenTerminal =
            createVisiblePromotionReference
                (createdAt + Duration.FromMinutes(2.0))
                ResourceVisibility.Private
                ResourceOwnership.ContributorOwned
                (Some(UserId "creator-a"))

        let directPromotion =
            createDirectPromotionReference (createdAt + Duration.FromMinutes(1.0)) ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None

        let selected =
            [ hiddenTerminal; directPromotion ]
            |> Seq.filter Services.terminalPromotionCanPublishBranchAuthority
            |> Services.tryGetLatestEffectivePromotionReference

        Assert.That(selected, Is.EqualTo(Some directPromotion))

    /// Verifies that public branch recompute skips publishable PromotionSet intermediate steps.
    [<Test>]
    member _.LatestEffectivePromotionSkipsPromotionSetIntermediateSteps() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 10, 45)

        let publicIntermediate =
            { createVisiblePromotionReference (createdAt + Duration.FromMinutes(2.0)) ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None with
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet(Guid.NewGuid())
                    ]
            }

        let directPromotion =
            createDirectPromotionReference (createdAt + Duration.FromMinutes(1.0)) ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None

        let selected =
            [ publicIntermediate; directPromotion ]
            |> Seq.filter Services.terminalPromotionCanPublishBranchAuthority
            |> Services.tryGetLatestEffectivePromotionReference

        let intermediateOnly = Services.tryGetLatestEffectivePromotionReference [ publicIntermediate ]

        Assert.That(Services.isEffectivePromotionBaseCandidate publicIntermediate, Is.False)
        Assert.That(intermediateOnly, Is.EqualTo(Option.None))
        Assert.That(selected, Is.EqualTo(Some directPromotion))

    /// Verifies that hidden and intermediate candidates do not stop fallback to an older terminal promotion.
    [<Test>]
    member _.LatestEffectivePromotionScansPastHiddenAndIntermediateCandidatesToTerminal() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 10, 50)

        let hiddenTerminal =
            createVisiblePromotionReference
                (createdAt + Duration.FromMinutes(3.0))
                ResourceVisibility.Private
                ResourceOwnership.ContributorOwned
                (Some(UserId "creator-a"))

        let publicIntermediate =
            { createVisiblePromotionReference (createdAt + Duration.FromMinutes(2.0)) ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None with
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet(Guid.NewGuid())
                    ]
            }

        let publicTerminal =
            createVisiblePromotionReference (createdAt + Duration.FromMinutes(1.0)) ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None

        let selected =
            [
                hiddenTerminal
                publicIntermediate
                publicTerminal
            ]
            |> Seq.filter Services.terminalPromotionCanPublishBranchAuthority
            |> Services.tryGetLatestEffectivePromotionReference

        Assert.That(selected, Is.EqualTo(Some publicTerminal))

    /// Verifies that public PromotionSet base selection skips hidden private terminal references.
    [<Test>]
    member _.LatestPromotionForPublicPromotionSetSkipsPrivateTerminalReference() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 9, 0)
        let publicWorkflow = promotionSet ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None

        let privateTerminal =
            createVisiblePromotionReference
                (createdAt + Duration.FromMinutes(2.0))
                ResourceVisibility.Private
                ResourceOwnership.ContributorOwned
                (Some(UserId "creator-a"))

        let publicTerminal =
            createVisiblePromotionReference (createdAt + Duration.FromMinutes(1.0)) ResourceVisibility.Public ResourceOwnership.RepositoryOwned Option.None

        let selected = Services.tryGetLatestEffectivePromotionReferenceForPromotionSet publicWorkflow [ privateTerminal; publicTerminal ]

        Assert.That(selected, Is.EqualTo(Some publicTerminal))

    /// Verifies that branch base selection keeps repository-owned terminal authority available for default branches.
    [<Test>]
    member _.BranchAuthorityAllowsRepositoryOwnedTerminalReference() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 9, 15)

        let repositoryOwnedTerminal = createVisiblePromotionReference createdAt ResourceVisibility.Private ResourceOwnership.RepositoryOwned Option.None

        Assert.That(Services.terminalPromotionCanPublishBranchAuthority repositoryOwnedTerminal, Is.True)

    /// Verifies that branch base selection still rejects private contributor-owned terminal authority.
    [<Test>]
    member _.BranchAuthorityRejectsPrivateContributorOwnedTerminalReference() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 9, 20)

        let privateContributorTerminal =
            createVisiblePromotionReference createdAt ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(UserId "creator-a"))

        Assert.That(Services.terminalPromotionCanPublishBranchAuthority privateContributorTerminal, Is.False)

    /// Verifies that private PromotionSet base selection can share private terminal authority inside the same contributor audience.
    [<Test>]
    member _.LatestPromotionForPrivatePromotionSetAllowsSameContributorPrivateTerminalReference() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 9, 30)
        let creator = Some(UserId "creator-a")
        let privateWorkflow = promotionSet ResourceVisibility.Private ResourceOwnership.ContributorOwned creator
        let privateTerminal = createVisiblePromotionReference createdAt ResourceVisibility.Private ResourceOwnership.ContributorOwned creator

        let selected = Services.tryGetLatestEffectivePromotionReferenceForPromotionSet privateWorkflow [ privateTerminal ]

        Assert.That(selected, Is.EqualTo(Some privateTerminal))

    /// Verifies that private PromotionSet base selection rejects hidden terminal authority from a different contributor audience.
    [<Test>]
    member _.LatestPromotionForPrivatePromotionSetRejectsDifferentContributorPrivateTerminalReference() =
        let createdAt = Instant.FromUtc(2026, 7, 8, 10, 0)
        let privateWorkflow = promotionSet ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(UserId "creator-a"))

        let otherPrivateTerminal =
            createVisiblePromotionReference createdAt ResourceVisibility.Private ResourceOwnership.ContributorOwned (Some(UserId "creator-b"))

        let selected = Services.tryGetLatestEffectivePromotionReferenceForPromotionSet privateWorkflow [ otherPrivateTerminal ]

        Assert.That(selected, Is.EqualTo(Option.None))

    /// Verifies that latest Reference Selection Ignores Deleted References.
    [<Test>]
    member _.LatestReferenceSelectionIgnoresDeletedReferences() =
        let createdAt = Instant.FromUtc(2026, 2, 21, 14, 0)
        let deletedLatest = createPromotionReference (createdAt + Duration.FromMinutes(2.0)) true true
        let previousActive = createPromotionReference (createdAt + Duration.FromMinutes(1.0)) false false

        let selected = Services.tryGetLatestNotDeletedReference ([ deletedLatest; previousActive ])

        Assert.That(selected, Is.EqualTo(Some previousActive))

    /// Verifies that direct Reference projection rejects a Created event without BLAKE3.
    [<Test>]
    member _.DirectReferenceProjectionRejectsCreatedEventWithoutBlake3() =
        Assert.ThrowsAsync<ArgumentException>(Func<Task>(fun () -> Services.projectReferenceEvents [| legacyCreatedReferenceEvent prefixSha256Hash |] :> Task))
        :> Task
