namespace Grace.Server.Tests

open Grace.Actors
open Grace.Types.Common
open Grace.Types.Reference
open NUnit.Framework
open System
open System.Threading.Tasks

/// Covers hash Candidate behavior in no-Aspire server unit tests.
type HashCandidate =
    {
        RepositoryId: RepositoryId
        ReferenceId: ReferenceId
        DirectoryVersionId: DirectoryVersionId
        Sha256Hash: Sha256Hash
        Blake3Hash: Blake3Hash
    }

/// Covers services Version Hash Prefix Resolution behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type ServicesVersionHashPrefixResolutionTests() =
    let repositoryId = Guid.Parse("11111111-3530-4444-8888-111111111111")
    let otherRepositoryId = Guid.Parse("22222222-3530-4444-8888-222222222222")
    let sharedDirectoryVersionId = Guid.Parse("33333333-3530-4444-8888-333333333333")

    /// Builds candidate test data for the server unit services Version Hash Prefix Resolution scenarios in this file.
    let candidate index repositoryId directoryVersionId (sha256Hash: string) (blake3Hash: string) =
        {
            RepositoryId = repositoryId
            ReferenceId = Guid.Parse($"44444444-3530-4444-8888-00000000000{index}")
            DirectoryVersionId = directoryVersionId
            Sha256Hash = Sha256Hash sha256Hash
            Blake3Hash = Blake3Hash blake3Hash
        }

    let uniqueSha256 = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789"
    let ambiguousSha256 = "abffff0123456789abcdef0123456789abcdef0123456789abcdef0123456789"
    let unrelatedSha256 = "cdffff0123456789abcdef0123456789abcdef0123456789abcdef0123456789"
    let uniqueBlake3 = "ba5eba11abcdef0123456789abcdef0123456789abcdef0123456789abcdef01"
    let ambiguousBlake3 = "ba5e9999abcdef0123456789abcdef0123456789abcdef0123456789abcdef01"
    let unrelatedBlake3 = "cd5e9999abcdef0123456789abcdef0123456789abcdef0123456789abcdef01"

    /// A root DirectoryVersion candidate with the given hashes.
    let rootCandidate (sha256Hash: string) (blake3Hash: string) =
        DirectoryVersion(
            DirectoryVersionId = Guid.NewGuid(),
            RepositoryId = repositoryId,
            RelativePath = RelativePath ".",
            Sha256Hash = Sha256Hash sha256Hash,
            Blake3Hash = Blake3Hash blake3Hash
        )

    /// A Reference pointing to a DirectoryVersion, deleted when `deleted` is true.
    let referenceTo (directoryVersion: DirectoryVersion) deleted =
        { ReferenceDto.Default with
            ReferenceId = Guid.NewGuid()
            RepositoryId = repositoryId
            DirectoryId = directoryVersion.DirectoryVersionId
            Sha256Hash = directoryVersion.Sha256Hash
            Blake3Hash = directoryVersion.Blake3Hash
            DeletedAt = if deleted then Some(NodaTime.Instant.FromUnixTimeSeconds 1L) else None
        }

    /// Runs the live-Reference rule over `resolution` with a Reference query that answers `references` in one page, and
    /// returns the result with how many times the query was opened.
    let preferWithRequested
        (sha256Hash: string)
        (blake3Hash: string)
        (references: ReferenceDto list)
        (resolution: Services.VersionHashPrefixResolution<DirectoryVersion>)
        =
        let mutable opened = 0

        let openQuery (_: DirectoryVersion array) : Services.ReferencePageSource =
            opened <- opened + 1
            let mutable read = false

            {
                HasMoreResults = fun () -> not read
                ReadNextAsync =
                    fun () ->
                        read <- true
                        Task.FromResult(references |> List.toArray)
            }

        let result =
            (Services.preferUniqueLiveReferenceTarget openQuery (Sha256Hash sha256Hash) (Blake3Hash blake3Hash) resolution)
                .GetAwaiter()
                .GetResult()

        result, opened

    /// Runs the live-Reference rule for a lookup that asked for the exact full pair `uniqueSha256` and `uniqueBlake3`.
    let preferWith references resolution = preferWithRequested uniqueSha256 uniqueBlake3 references resolution

    /// Verifies that sha256 Prefix Resolution Returns No Matches For Zero Scoped Candidates.
    [<Test>]
    member _.Sha256PrefixResolutionReturnsNoMatchesForZeroScopedCandidates() =
        let resolution =
            [
                candidate 1 repositoryId (Guid.NewGuid()) unrelatedSha256 "ab-only-in-blake3"
            ]
            |> Services.resolveScopedVersionHashPrefix "ab" (fun candidate -> candidate.Sha256Hash)

        match resolution with
        | Services.NoMatches -> Assert.Pass()
        | _ -> Assert.Fail($"Expected zero matches, got {resolution}.")

    /// Verifies that sha256 Prefix Resolution Returns Unique Match For One Scoped Candidate.
    [<Test>]
    member _.Sha256PrefixResolutionReturnsUniqueMatchForOneScopedCandidate() =
        let expected = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 "blake3-value"

        let resolution =
            [
                expected
                candidate 2 repositoryId (Guid.NewGuid()) unrelatedSha256 "ab-only-in-blake3"
            ]
            |> Services.resolveScopedVersionHashPrefix "abc" (fun candidate -> candidate.Sha256Hash)

        match resolution with
        | Services.UniqueMatch actual -> Assert.That(actual.ReferenceId, Is.EqualTo(expected.ReferenceId))
        | _ -> Assert.Fail($"Expected one match, got {resolution}.")

    /// Verifies that sha256 Prefix Resolution Returns Ambiguous Matches Instead Of First Match.
    [<Test>]
    member _.Sha256PrefixResolutionReturnsAmbiguousMatchesInsteadOfFirstMatch() =
        let first = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 "first-blake3"
        let second = candidate 2 repositoryId (Guid.NewGuid()) ambiguousSha256 "second-blake3"

        let resolution =
            [
                first
                second
                candidate 3 repositoryId (Guid.NewGuid()) "ab11110123456789abcdef0123456789abcdef0123456789abcdef0123456789" "third-blake3"
            ]
            |> Services.resolveScopedVersionHashPrefix "ab" (fun candidate -> candidate.Sha256Hash)

        match resolution with
        | Services.AmbiguousMatches matches ->
            Assert.That(matches, Has.Length.EqualTo(Services.maxVersionHashPrefixResolutionMatches))

            Assert.That(
                matches
                |> Array.map (fun candidate -> candidate.ReferenceId),
                Does.Contain(first.ReferenceId)
            )

            Assert.That(
                matches
                |> Array.map (fun candidate -> candidate.ReferenceId),
                Does.Contain(second.ReferenceId)
            )
        | _ -> Assert.Fail($"Expected ambiguous matches, got {resolution}.")

    /// Verifies that option Compatibility Wrapper Only Returns Unique Matches.
    [<Test>]
    member _.OptionCompatibilityWrapperOnlyReturnsUniqueMatches() =
        let first = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 "first-blake3"
        let second = candidate 2 repositoryId (Guid.NewGuid()) ambiguousSha256 "second-blake3"

        let uniqueResult = Services.tryGetUniqueVersionHashPrefixMatch (Services.UniqueMatch first)

        let zeroResult = Services.tryGetUniqueVersionHashPrefixMatch Services.NoMatches

        let ambiguousResult =
            Services.tryGetUniqueVersionHashPrefixMatch (
                Services.AmbiguousMatches [| first
                                             second |]
            )

        Assert.That(uniqueResult, Is.EqualTo(Some first))
        Assert.That(zeroResult, Is.EqualTo(None))
        Assert.That(ambiguousResult, Is.EqualTo(None))

    /// Verifies that exact Sha256 Resolution Still Rejects Multiple Version Graph Objects.
    [<Test>]
    member _.ExactSha256ResolutionStillRejectsMultipleVersionGraphObjects() =
        let first = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 "first-blake3"
        let second = candidate 2 repositoryId (Guid.NewGuid()) uniqueSha256 "second-blake3"

        let resolution =
            [ first; second ]
            |> Services.resolveScopedVersionHashPrefix uniqueSha256 (fun candidate -> candidate.Sha256Hash)

        match resolution with
        | Services.AmbiguousMatches matches -> Assert.That(matches, Has.Length.EqualTo(2))
        | _ -> Assert.Fail($"Expected exact-hash ambiguity, got {resolution}.")

    /// Verifies that two Character Sha256 Prefix Uses Same Unique Rule Within Repository Scope.
    [<Test>]
    member _.TwoCharacterSha256PrefixUsesSameUniqueRuleWithinRepositoryScope() =
        let expected = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 "first-blake3"
        let samePrefixOtherRepository = candidate 2 otherRepositoryId (Guid.NewGuid()) ambiguousSha256 "other-repository-blake3"

        let scopedCandidates =
            [ expected; samePrefixOtherRepository ]
            |> List.filter (fun candidate -> candidate.RepositoryId = repositoryId)

        let resolution =
            scopedCandidates
            |> Services.resolveScopedVersionHashPrefix "ab" (fun candidate -> candidate.Sha256Hash)

        match resolution with
        | Services.UniqueMatch actual -> Assert.That(actual.ReferenceId, Is.EqualTo(expected.ReferenceId))
        | _ -> Assert.Fail($"Expected repository-scoped unique match, got {resolution}.")

    /// Verifies that reference Scope Treats Multiple References To One Root As Ambiguous References.
    [<Test>]
    member _.ReferenceScopeTreatsMultipleReferencesToOneRootAsAmbiguousReferences() =
        let first = candidate 1 repositoryId sharedDirectoryVersionId uniqueSha256 "first-blake3"
        let second = candidate 2 repositoryId sharedDirectoryVersionId ambiguousSha256 "second-blake3"

        let resolution =
            [ first; second ]
            |> Services.resolveScopedVersionHashPrefix "ab" (fun candidate -> candidate.Sha256Hash)

        match resolution with
        | Services.AmbiguousMatches matches ->
            Assert.That(matches, Has.Length.EqualTo(2))

            Assert.That(
                matches
                |> Array.map (fun candidate -> candidate.DirectoryVersionId)
                |> Array.distinct,
                Has.Length.EqualTo(1)
            )
        | _ -> Assert.Fail($"Expected reference-scope ambiguity, got {resolution}.")

    /// Verifies that sha256 Resolution Does Not Mix Blake3 Namespace Matches.
    [<Test>]
    member _.Sha256ResolutionDoesNotMixBlake3NamespaceMatches() =
        let shaOnly = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 "cd-blake3"
        let blake3Only = candidate 2 repositoryId (Guid.NewGuid()) unrelatedSha256 "ab-blake3"

        let resolution =
            [ shaOnly; blake3Only ]
            |> Services.resolveScopedVersionHashPrefix "ab" (fun candidate -> candidate.Sha256Hash)

        match resolution with
        | Services.UniqueMatch actual -> Assert.That(actual.ReferenceId, Is.EqualTo(shaOnly.ReferenceId))
        | _ -> Assert.Fail($"Expected SHA-256-only match, got {resolution}.")

    /// Verifies that blake3 Prefix Resolution Returns No Matches For Zero Scoped Candidates.
    [<Test>]
    member _.Blake3PrefixResolutionReturnsNoMatchesForZeroScopedCandidates() =
        let resolution =
            [
                candidate 1 repositoryId (Guid.NewGuid()) "ba-only-in-sha256" unrelatedBlake3
            ]
            |> Services.resolveScopedVersionHashPrefix "ba" (fun candidate -> candidate.Blake3Hash)

        match resolution with
        | Services.NoMatches -> Assert.Pass()
        | _ -> Assert.Fail($"Expected zero BLAKE3 matches, got {resolution}.")

    /// Verifies that blake3 Full Hash And Unique Prefix Resolve Same Directory Version As Sha256.
    [<Test>]
    member _.Blake3FullHashAndUniquePrefixResolveSameDirectoryVersionAsSha256() =
        let expected = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 uniqueBlake3

        let candidates =
            [
                expected
                candidate 2 repositoryId (Guid.NewGuid()) unrelatedSha256 unrelatedBlake3
            ]

        let shaResolution =
            candidates
            |> Services.resolveScopedVersionHashPrefix uniqueSha256 (fun candidate -> candidate.Sha256Hash)

        let blake3FullResolution =
            candidates
            |> Services.resolveScopedVersionHashPrefix uniqueBlake3 (fun candidate -> candidate.Blake3Hash)

        let blake3PrefixResolution =
            candidates
            |> Services.resolveScopedVersionHashPrefix "ba5eba" (fun candidate -> candidate.Blake3Hash)

        match shaResolution, blake3FullResolution, blake3PrefixResolution with
        | Services.UniqueMatch shaMatch, Services.UniqueMatch blake3FullMatch, Services.UniqueMatch blake3PrefixMatch ->
            Assert.That(blake3FullMatch.DirectoryVersionId, Is.EqualTo(shaMatch.DirectoryVersionId))
            Assert.That(blake3PrefixMatch.DirectoryVersionId, Is.EqualTo(shaMatch.DirectoryVersionId))
        | _ ->
            Assert.Fail(
                $"Expected SHA-256, full BLAKE3, and prefix BLAKE3 unique matches; got {shaResolution}, {blake3FullResolution}, {blake3PrefixResolution}."
            )

    /// Verifies that blake3 Prefix Resolution Returns Ambiguous Matches Instead Of First Match.
    [<Test>]
    member _.Blake3PrefixResolutionReturnsAmbiguousMatchesInsteadOfFirstMatch() =
        let first = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 uniqueBlake3
        let second = candidate 2 repositoryId (Guid.NewGuid()) ambiguousSha256 ambiguousBlake3

        let resolution =
            [
                first
                second
                candidate 3 repositoryId (Guid.NewGuid()) unrelatedSha256 "ba5e1111abcdef0123456789abcdef0123456789abcdef0123456789abcdef01"
            ]
            |> Services.resolveScopedVersionHashPrefix "ba5e" (fun candidate -> candidate.Blake3Hash)

        match resolution with
        | Services.AmbiguousMatches matches ->
            Assert.That(matches, Has.Length.EqualTo(Services.maxVersionHashPrefixResolutionMatches))

            Assert.That(
                matches
                |> Array.map (fun candidate -> candidate.DirectoryVersionId),
                Does.Contain(first.DirectoryVersionId)
            )

            Assert.That(
                matches
                |> Array.map (fun candidate -> candidate.DirectoryVersionId),
                Does.Contain(second.DirectoryVersionId)
            )
        | _ -> Assert.Fail($"Expected ambiguous BLAKE3 matches, got {resolution}.")

    /// Verifies that two Character Blake3 Prefix Uses Repository Scope.
    [<Test>]
    member _.TwoCharacterBlake3PrefixUsesRepositoryScope() =
        let expected = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 uniqueBlake3
        let samePrefixOtherRepository = candidate 2 otherRepositoryId (Guid.NewGuid()) ambiguousSha256 ambiguousBlake3

        let scopedCandidates =
            [ expected; samePrefixOtherRepository ]
            |> List.filter (fun candidate -> candidate.RepositoryId = repositoryId)

        let resolution =
            scopedCandidates
            |> Services.resolveScopedVersionHashPrefix "ba" (fun candidate -> candidate.Blake3Hash)

        match resolution with
        | Services.UniqueMatch actual -> Assert.That(actual.DirectoryVersionId, Is.EqualTo(expected.DirectoryVersionId))
        | _ -> Assert.Fail($"Expected repository-scoped BLAKE3 unique match, got {resolution}.")

    /// Verifies that legacy Directory Version Without Blake3 Hash Cannot Satisfy Blake3 Lookup.
    [<Test>]
    member _.LegacyDirectoryVersionWithoutBlake3HashCannotSatisfyBlake3Lookup() =
        let resolution =
            [
                candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 String.Empty
                candidate 2 repositoryId (Guid.NewGuid()) unrelatedSha256 unrelatedBlake3
            ]
            |> Services.resolveScopedVersionHashPrefix "ba" (fun candidate -> candidate.Blake3Hash)

        match resolution with
        | Services.NoMatches -> Assert.Pass()
        | _ -> Assert.Fail($"Expected missing legacy BLAKE3 hash to be ignored, got {resolution}.")

    /// Verifies that blake3 Resolution Does Not Mix Sha256 Namespace Matches.
    [<Test>]
    member _.Blake3ResolutionDoesNotMixSha256NamespaceMatches() =
        let shaOnly = candidate 1 repositoryId (Guid.NewGuid()) "ba5eba11abcdef0123456789abcdef0123456789abcdef0123456789abcdef01" unrelatedBlake3
        let blake3Only = candidate 2 repositoryId (Guid.NewGuid()) unrelatedSha256 uniqueBlake3

        let resolution =
            [ shaOnly; blake3Only ]
            |> Services.resolveScopedVersionHashPrefix "ba5eba" (fun candidate -> candidate.Blake3Hash)

        match resolution with
        | Services.UniqueMatch actual -> Assert.That(actual.ReferenceId, Is.EqualTo(blake3Only.ReferenceId))
        | _ -> Assert.Fail($"Expected BLAKE3-only match, got {resolution}.")

    /// Verifies that paired Hash Resolution Filters Ambiguous Blake3 Prefix By Sha256 Prefix.
    [<Test>]
    member _.PairedHashResolutionFiltersAmbiguousBlake3PrefixBySha256Prefix() =
        let expected = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 uniqueBlake3
        let sameBlake3Prefix = candidate 2 repositoryId (Guid.NewGuid()) ambiguousSha256 ambiguousBlake3

        let resolution =
            [ expected; sameBlake3Prefix ]
            |> Services.resolveScopedVersionHashPrefixes uniqueSha256 (fun candidate -> candidate.Sha256Hash) "ba5e" (fun candidate -> candidate.Blake3Hash)

        match resolution with
        | Services.UniqueMatch actual -> Assert.That(actual.DirectoryVersionId, Is.EqualTo(expected.DirectoryVersionId))
        | _ -> Assert.Fail($"Expected paired hashes to select the SHA-matching BLAKE3 candidate, got {resolution}.")

    /// Verifies that paired Hash Resolution Keeps Ambiguity When Both Prefixes Match Multiple Versions.
    [<Test>]
    member _.PairedHashResolutionKeepsAmbiguityWhenBothPrefixesMatchMultipleVersions() =
        let first = candidate 1 repositoryId (Guid.NewGuid()) uniqueSha256 uniqueBlake3
        let second = candidate 2 repositoryId (Guid.NewGuid()) uniqueSha256 ambiguousBlake3

        let resolution =
            [ first; second ]
            |> Services.resolveScopedVersionHashPrefixes uniqueSha256 (fun candidate -> candidate.Sha256Hash) "ba5e" (fun candidate -> candidate.Blake3Hash)

        match resolution with
        | Services.AmbiguousMatches matches -> Assert.That(matches, Has.Length.EqualTo(2))
        | _ -> Assert.Fail($"Expected paired hashes to preserve true ambiguity, got {resolution}.")

    /// Two roots with the same full hash pair, one of them the target of a live Reference: that one is chosen.
    [<Test>]
    member _.SameHashRootsPreferTheOneALiveReferencePointsTo() =
        let refused = rootCandidate uniqueSha256 uniqueBlake3
        let recovered = rootCandidate uniqueSha256 uniqueBlake3

        let result, opened =
            preferWith
                [ referenceTo recovered false ]
                (Services.AmbiguousMatches [| refused
                                              recovered |])

        Assert.That(opened, Is.EqualTo(1))

        match result with
        | Services.UniqueMatch chosen -> Assert.That(chosen.DirectoryVersionId, Is.EqualTo(recovered.DirectoryVersionId))
        | _ -> Assert.Fail($"Expected the live Reference target, got {result}.")

    /// Several live References to the same candidate count as one target, so it is still chosen.
    [<Test>]
    member _.SameHashRootsPreferATargetSeveralLiveReferencesShare() =
        let first = rootCandidate uniqueSha256 uniqueBlake3
        let second = rootCandidate uniqueSha256 uniqueBlake3

        let result, _ =
            preferWith
                [
                    referenceTo second false
                    referenceTo second false
                    referenceTo second false
                ]
                (Services.AmbiguousMatches [| first
                                              second |])

        match result with
        | Services.UniqueMatch chosen -> Assert.That(chosen.DirectoryVersionId, Is.EqualTo(second.DirectoryVersionId))
        | _ -> Assert.Fail($"Expected the shared live Reference target, got {result}.")

    /// Same-hash roots that no live Reference points to keep the ambiguity; a deleted Reference is not live.
    [<Test>]
    member _.SameHashRootsWithoutALiveReferenceStayAmbiguous() =
        let first = rootCandidate uniqueSha256 uniqueBlake3
        let second = rootCandidate uniqueSha256 uniqueBlake3

        let ambiguous =
            Services.AmbiguousMatches [| first
                                         second |]

        let result, opened = preferWith [ referenceTo second true ] ambiguous

        Assert.That(opened, Is.EqualTo(1))
        Assert.That(result, Is.EqualTo(ambiguous))

    /// Two distinct same-hash candidates, each a live Reference target, keep the ambiguity.
    [<Test>]
    member _.SameHashRootsWithTwoLiveTargetsStayAmbiguous() =
        let first = rootCandidate uniqueSha256 uniqueBlake3
        let second = rootCandidate uniqueSha256 uniqueBlake3

        let ambiguous =
            Services.AmbiguousMatches [| first
                                         second |]

        let result, _ =
            preferWith
                [
                    referenceTo first false
                    referenceTo second false
                ]
                ambiguous

        Assert.That(result, Is.EqualTo(ambiguous))

    /// A single live target that is not among the lookup's candidates keeps the ambiguity rather than reading it.
    [<Test>]
    member _.SameHashRootsWithALiveTargetOutsideTheCandidatesStayAmbiguous() =
        let first = rootCandidate uniqueSha256 uniqueBlake3
        let second = rootCandidate uniqueSha256 uniqueBlake3
        let third = rootCandidate uniqueSha256 uniqueBlake3

        let ambiguous =
            Services.AmbiguousMatches [| first
                                         second |]

        let result, _ = preferWith [ referenceTo third false ] ambiguous

        Assert.That(result, Is.EqualTo(ambiguous))

    /// Candidates whose full hash pairs differ are ordinary prefix ambiguity: unchanged, and no Reference query runs.
    [<Test>]
    member _.DifferentHashPairsKeepTheirAmbiguityWithoutAReferenceQuery() =
        let first = rootCandidate uniqueSha256 uniqueBlake3
        let second = rootCandidate uniqueSha256 ambiguousBlake3

        let ambiguous =
            Services.AmbiguousMatches [| first
                                         second |]

        let result, opened = preferWith [ referenceTo first false ] ambiguous

        Assert.That(opened, Is.EqualTo(0))
        Assert.That(result, Is.EqualTo(ambiguous))

    /// A single match and no match are returned unchanged without a Reference query.
    [<Test>]
    member _.UniqueAndEmptyLookupsMakeNoReferenceQuery() =
        let only = rootCandidate uniqueSha256 uniqueBlake3

        let uniqueResult, uniqueOpened = preferWith [ referenceTo only false ] (Services.UniqueMatch only)
        let emptyResult, emptyOpened = preferWith [] Services.NoMatches

        Assert.That(uniqueOpened, Is.EqualTo(0))
        Assert.That(emptyOpened, Is.EqualTo(0))
        Assert.That(uniqueResult, Is.EqualTo(Services.UniqueMatch only))
        Assert.That(emptyResult, Is.EqualTo(Services.NoMatches: Services.VersionHashPrefixResolution<DirectoryVersion>))

    /// A prefix lookup can return same-pair candidates while its TOP read leaves out one with a different full pair, so
    /// it keeps the ambiguity and runs no Reference query even when one candidate is a live target.
    [<Test>]
    member _.PrefixLookupsKeepTheirAmbiguityWithoutAReferenceQuery() =
        let olderRecovery = rootCandidate uniqueSha256 uniqueBlake3
        let newerRecovery = rootCandidate uniqueSha256 uniqueBlake3

        let ambiguous =
            Services.AmbiguousMatches [| newerRecovery
                                         olderRecovery |]

        let result, opened = preferWithRequested "ab" "ba" [ referenceTo newerRecovery false ] ambiguous

        Assert.That(opened, Is.EqualTo(0))
        Assert.That(result, Is.EqualTo(ambiguous))

        let blake3PrefixResult, blake3PrefixOpened = preferWithRequested uniqueSha256 "ba5e" [ referenceTo newerRecovery false ] ambiguous

        Assert.That(blake3PrefixOpened, Is.EqualTo(0))
        Assert.That(blake3PrefixResult, Is.EqualTo(ambiguous))
