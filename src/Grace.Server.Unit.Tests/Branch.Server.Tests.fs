namespace Grace.Server.Tests

open Grace.Actors.Branch
open Grace.Shared.Parameters.Branch
open Grace.Shared.Constants
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Repository
open Grace.Types.Visibility
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text
open System.Threading
open System.Threading.Tasks
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Orleans.Storage

/// Exercises the listing with synthetic Cosmos pages and normalized Branch reads.
type RecentBranchTests() =
    /// Compare each prefix with an exhaustive sort, including a hidden prefix and a skewed Reference history.
    [<TestCase(1, false)>]
    [<TestCase(1, true)>]
    [<TestCase(30, false)>]
    [<TestCase(30, true)>]
    [<TestCase(1000, false)>]
    [<TestCase(1000, true)>]
    member _.OrdersVisibleBranches(limit: int, includeDeleted: bool) =
        task {
            let id i = Guid(i, 0s, 0s, Array.zeroCreate 8)
            let at i = Instant.FromUnixTimeSeconds(int64 i)

            let eligible =
                [|
                    for i in 1..5000 do
                        if includeDeleted || i % 5 <> 0 then yield id i, at (i / 2)
                |]

            let visible =
                eligible
                |> Array.filter (fun (_, t) -> t < at 2490 && t >= at 2000)

            let latest branchId =
                if branchId = id 4001 then at 8000 + Duration.FromMilliseconds(100L)
                elif branchId = id 4002 then at 8000 + Duration.FromMilliseconds(110L)
                else at 1

            let expected =
                visible
                |> Array.sortBy (fun (key, time) -> (Instant.MaxValue - max time (latest key)), key)
                |> Array.truncate limit
                |> Array.map fst

            let pages =
                [|
                    yield
                        [|
                            id 5000, at 10000
                            id 4003, at 9000
                        |]
                    yield Array.empty
                    yield [| id 4001, latest (id 4001) |]
                    yield [| id 4002, latest (id 4002) |]
                    for i in 1..100 do
                        yield Array.create 100 (id 4002, at (8000 - i))
                    yield [| id 1, at 2 |]
                    yield [| id 2, at 1 |]
                |]

            for pass in 1..2 do
                let mutable reads = 0
                let calls = HashSet<Guid>()

                let read () =
                    reads <- reads + 1
                    Task.FromResult(pages[reads - 1], reads < pages.Length)

                let resolve key =
                    Assert.That(calls.Add key, Is.True)

                    visible
                    |> Array.tryFind (fst >> (=) key)
                    |> Option.map (fun (_, eventTime) ->
                        { BranchDto.Default with
                            BranchId = key
                            // Simulate a warm projection and a fresh replay with different transient update times.
                            UpdatedAt = Some(if pass = 1 then latest key else eventTime)
                            LatestReference = { ReferenceDto.Default with BranchId = key; ReferenceId = key; CreatedAt = latest key }
                        })
                    |> Task.FromResult

                let timer = Stopwatch.StartNew()
                let! result = Grace.Actors.Services.selectRecentBranches limit eligible read resolve
                timer.Stop()
                Assert.That(result |> Array.map (fun b -> b.BranchId), Is.EqualTo(expected))

                let displayed =
                    result
                    |> Array.map (fun b -> BranchDto.LastActivity(defaultArg b.UpdatedAt b.CreatedAt, b))

                let times = dict visible

                Assert.That(
                    displayed,
                    Is.EqualTo(
                        expected
                        |> Array.map (fun key -> max times[key] (latest key))
                    )
                )

                if limit <= 30 then Assert.That(calls.Count, Is.LessThan(60))
                if limit = 1 then Assert.That(reads, Is.EqualTo(5))

                TestContext.WriteLine(
                    $"pass={pass} limit={limit} deleted={includeDeleted} baselineActors={eligible.Length} actors={calls.Count} pages={reads} rows={pages |> Seq.take reads |> Seq.sumBy Array.length} ms={timer.ElapsedMilliseconds}"
                )
        }

    /// All eligible Branches fit, so even a long history on one Branch needs no Repository Reference pages.
    [<TestCase(30)>]
    [<TestCase(1000)>]
    member _.AllFit(count: int) =
        task {
            let events = Array.init count (fun i -> Guid(i + 1, 0s, 0s, Array.zeroCreate 8), Instant.FromUnixTimeSeconds(int64 i))
            let mutable pages = 0

            let read () =
                pages <- pages + 1
                Task.FromResult(Array.create 100 (fst events[0], Instant.FromUnixTimeSeconds(5000L)), pages < 100)

            let resolve key =
                let latest =
                    if key = fst events[0] then
                        { ReferenceDto.Default with BranchId = key; ReferenceId = key; CreatedAt = Instant.FromUnixTimeSeconds(5000L) }
                    else
                        ReferenceDto.Default

                Task.FromResult(Some { BranchDto.Default with BranchId = key; LatestReference = latest })

            let! result = Grace.Actors.Services.selectRecentBranches 1000 events read resolve
            TestContext.WriteLine($"eligible={count} limit=1000 pages={pages}")
            Assert.That(pages, Is.Zero)
            Assert.That(result |> Array.map (fun b -> b.BranchId), Is.EqualTo(Array.append [| fst events[0] |] (events[1..] |> Array.rev |> Array.map fst)))
        }

    /// A failed continuation must not turn a partial second into a successful listing.
    [<Test>]
    member _.RejectsIncompleteRead() =
        let key = Guid.NewGuid()
        let mutable first = true

        let read () =
            if not first then raise (IOException("continuation failed"))
            first <- false

            Task.FromResult(
                [|
                    key, Instant.FromUnixTimeSeconds(1)
                |],
                true
            )

        Assert.ThrowsAsync<IOException> (fun () ->
            Grace.Actors.Services.selectRecentBranches
                1
                [|
                    key, Instant.FromUnixTimeSeconds(0)
                    Guid.NewGuid(), Instant.FromUnixTimeSeconds(0)
                |]
                read
                (fun _ -> Task.FromResult None)
            :> Task)
        |> ignore

/// Simulates durable Branch state with a bounded number of definite write failures.
type private ScriptedBranchEventState(initialDurableEvents: seq<BranchEvent>, failedWrites: int, failedReads: int) =
    let mutable durableEvents = List<BranchEvent>(initialDurableEvents)
    let mutable activationEvents = List<BranchEvent>(durableEvents)
    let mutable remainingFailedWrites = failedWrites
    let mutable remainingFailedReads = failedReads
    let mutable writeCount = 0

    member _.WriteCount = writeCount

    member _.CreateReactivatedState() = ScriptedBranchEventState(durableEvents, 0, 0)

    interface IPersistentState<List<BranchEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = durableEvents.Count > 0

        member _.ReadStateAsync() =
            if remainingFailedReads > 0 then
                remainingFailedReads <- remainingFailedReads - 1
                Task.FromException(InvalidOperationException("simulated Branch reload failure"))
            else
                activationEvents <- List<BranchEvent>(durableEvents)
                Task.CompletedTask

        member _.WriteStateAsync() =
            writeCount <- writeCount + 1

            if remainingFailedWrites > 0 then
                remainingFailedWrites <- remainingFailedWrites - 1
                Task.FromException(InvalidOperationException("simulated Branch persistence failure"))
            else
                durableEvents <- List<BranchEvent>(activationEvents)
                Task.CompletedTask

        member _.ClearStateAsync() =
            durableEvents.Clear()
            activationEvents.Clear()
            Task.CompletedTask

/// Simulates a Branch write that commits durably before returning an unknown failure outcome.
type private UnknownOutcomeBranchEventState(initialDurableEvents: seq<BranchEvent>) =
    let mutable durableEvents = List<BranchEvent>(initialDurableEvents)
    let mutable activationEvents = List<BranchEvent>(durableEvents)
    let mutable firstWrite = true

    member _.CreateReactivatedState() = UnknownOutcomeBranchEventState(durableEvents)

    interface IPersistentState<List<BranchEvent>> with
        member _.State
            with get () = activationEvents
            and set value = activationEvents <- value

        member _.Etag = null
        member _.RecordExists = durableEvents.Count > 0

        member _.ReadStateAsync() =
            activationEvents <- List<BranchEvent>(durableEvents)
            Task.CompletedTask

        member _.WriteStateAsync() =
            durableEvents <- List<BranchEvent>(activationEvents)

            if firstWrite then
                firstWrite <- false
                Task.FromException(InvalidOperationException("simulated unknown Branch write outcome"))
            else
                Task.CompletedTask

        member _.ClearStateAsync() =
            durableEvents.Clear()
            activationEvents.Clear()
            Task.CompletedTask

/// Covers branch Server Validation behavior in no-Aspire server unit tests.
[<Parallelizable(ParallelScope.All)>]
type BranchServerValidationTests() =

    /// Constructs parameters fixtures used by the server unit branch assertions.
    let createParameters directoryVersionId sha256Hash blake3Hash =
        let parameters = CreateReferenceParameters()
        parameters.DirectoryVersionId <- directoryVersionId
        parameters.Sha256Hash <- sha256Hash
        parameters.Blake3Hash <- blake3Hash
        parameters.Message <- "reference message"
        parameters

    /// Only ContributorOwned work may request Private visibility in a Public Repository.
    [<Test>]
    member _.PublicRepositoryRefusesPrivateRepositoryOwnedBranch() =
        let resolve = Grace.Server.Branch.resolveBranchVisibility

        for ownership in
            [
                ""
                " RepositoryOwned "
                "repositoryowned"
            ] do
            Assert.That(
                resolve RepositoryType.Public ownership " private "
                |> Result.isError,
                Is.True
            )

            Assert.That(
                resolve RepositoryType.Public ownership "",
                Is.EqualTo(Ok(ResourceVisibility.Public, ResourceOwnership.RepositoryOwned): Result<_, string>)
            )

            Assert.That(
                resolve RepositoryType.Private ownership "Private",
                Is.EqualTo(Ok(ResourceVisibility.Private, ResourceOwnership.RepositoryOwned): Result<_, string>)
            )

        Assert.That(
            resolve RepositoryType.Public "ContributorOwned" "Private",
            Is.EqualTo(Ok(ResourceVisibility.Private, ResourceOwnership.ContributorOwned): Result<_, string>)
        )

    /// Verifies that reference root locator validation rejects empty locator before command resolution.
    [<Test>]
    member _.``reference root locator validation rejects empty locator before command resolution``() =
        let parameters = createParameters DirectoryVersionId.Empty (Sha256Hash String.Empty) (Blake3Hash String.Empty)

        let result =
            (Grace.Server.Branch.validateReferenceRootLocator parameters)
                .Result

        match result with
        | Ok _ -> Assert.Fail("Expected an empty reference root locator to be rejected.")
        | Error error -> Assert.That(error, Is.EqualTo(BranchError.EitherDirectoryVersionIdOrSha256HashRequired))

    /// Verifies that reference root locator validation accepts Blake3-only locator.
    [<Test>]
    member _.``reference root locator validation accepts Blake3-only locator``() =
        let parameters =
            createParameters DirectoryVersionId.Empty (Sha256Hash String.Empty) (Blake3Hash "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f")

        let result =
            (Grace.Server.Branch.validateReferenceRootLocator parameters)
                .Result

        Assert.That(Result.isOk result, Is.True)

    /// Verifies that reference root locator validation accepts legacy directory version id locator.
    [<Test>]
    member _.``reference root locator validation accepts legacy directory version id locator``() =
        let parameters = createParameters (Guid.NewGuid()) (Sha256Hash String.Empty) (Blake3Hash String.Empty)

        let result =
            (Grace.Server.Branch.validateReferenceRootLocator parameters)
                .Result

        Assert.That(Result.isOk result, Is.True)

    /// Verifies every public Reference producer uses the same missing-identity validation result.
    [<Test>]
    member _.``all reference producer parameters require a stable reference id``() =
        let parameterIdentities =
            [|
                CreateBranchParameters().ReferenceId
                AssignParameters().ReferenceId
                RebaseParameters().ReferenceId
                CreateReferenceParameters().ReferenceId
                CommitReferenceParameters().ReferenceId
            |]

        for parameterIdentity in parameterIdentities do
            match (Grace.Server.Branch.validateReferenceId parameterIdentity)
                .Result
                with
            | Error error -> Assert.That(error, Is.EqualTo(BranchError.InvalidReferenceId))
            | Ok _ -> Assert.Fail("Expected an empty ReferenceId to be rejected for every producer parameter family.")

        Assert.That(
            (Grace.Server.Branch.validateReferenceId (Guid.NewGuid()))
                .Result
            |> Result.isOk,
            Is.True
        )

/// Covers deterministic identities used by durable orchestration producers.
[<Parallelizable(ParallelScope.All)>]
type ReferenceProducerIdentityTests() =

    /// Verifies repository initialization derives stable, role-separated child identities.
    [<Test>]
    member _.RepositoryInitialWorkflowIdentitiesAreStableAndRoleSeparated() =
        let repositoryId = Guid.Parse("11111111-7300-4000-8000-111111111111")
        let branchId = Grace.Actors.Repository.buildInitialWorkflowId "branch" repositoryId

        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "branch" repositoryId, Is.EqualTo(branchId))
        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "promotion-reference" repositoryId, Is.Not.EqualTo(branchId))
        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "rebase-reference" repositoryId, Is.Not.EqualTo(branchId))
        Assert.That(Grace.Actors.Repository.buildInitialWorkflowId "directory-version" repositoryId, Is.Not.EqualTo(branchId))

    /// Verifies Repository Create replay uses immutable creation facts after mutable Repository settings change.
    [<Test>]
    member _.RepositoryCreateRetryUsesImmutableCreationFacts() =
        let repositoryId = Guid.Parse("22222222-7300-4000-8000-222222222222")
        let ownerId = Guid.Parse("33333333-7300-4000-8000-333333333333")
        let organizationId = Guid.Parse("44444444-7300-4000-8000-444444444444")
        let repositoryName = RepositoryName "stable-reference-retry"
        let provider = ObjectStorageProvider.AzureBlobStorage

        let created = RepositoryEventType.Created(repositoryName, repositoryId, ownerId, organizationId, provider)

        let historyAfterMutation =
            [
                created
                RepositoryEventType.NameSet(RepositoryName "renamed-after-create")
                RepositoryEventType.ObjectStorageProviderSet ObjectStorageProvider.AWSS3
            ]

        let exact = RepositoryCommand.Create(repositoryName, repositoryId, ownerId, organizationId, provider)
        let renamed = RepositoryCommand.Create(RepositoryName "renamed-before-retry", repositoryId, ownerId, organizationId, provider)
        let changedProvider = RepositoryCommand.Create(repositoryName, repositoryId, ownerId, organizationId, ObjectStorageProvider.AWSS3)

        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationEvent created exact, Is.True)
        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationHistory historyAfterMutation exact, Is.True)
        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationHistory historyAfterMutation renamed, Is.False)
        Assert.That(Grace.Actors.Repository.createCommandMatchesCreationHistory historyAfterMutation changedProvider, Is.False)

    /// Verifies Repository bootstrap accepts a persisted exact empty root while rejecting conflicting deterministic reuse.
    [<Test>]
    member _.RepositoryInitialDirectoryRetryRequiresExactImmutableData() =
        let directoryId = Guid.Parse("55555555-7300-4000-8000-555555555555")

        let expected =
            Grace.Types.Common.DirectoryVersion.CreateWithHashes
                directoryId
                (Guid.Parse("66666666-7300-4000-8000-666666666666"))
                (Guid.Parse("77777777-7300-4000-8000-777777777777"))
                (Guid.Parse("88888888-7300-4000-8000-888888888888"))
                RootDirectoryPath
                (Sha256Hash "empty-sha")
                (Blake3Hash "empty-blake3")
                (Collections.Generic.List<DirectoryVersionId>())
                (Collections.Generic.List<FileVersion>())
                0L

        let persisted =
            Grace.Types.Common.DirectoryVersion.CreateWithHashes
                expected.DirectoryVersionId
                expected.OwnerId
                expected.OrganizationId
                expected.RepositoryId
                expected.RelativePath
                expected.Sha256Hash
                expected.Blake3Hash
                (Collections.Generic.List<DirectoryVersionId>())
                (Collections.Generic.List<FileVersion>())
                expected.Size

        Assert.That(Grace.Actors.Repository.initialDirectoryMatches expected persisted, Is.True)

        persisted.Blake3Hash <- Blake3Hash "conflicting"
        Assert.That(Grace.Actors.Repository.initialDirectoryMatches expected persisted, Is.False)

/// Covers Branch aggregate retry decisions for caller-owned Reference identities.
[<Parallelizable(ParallelScope.All)>]
type BranchActorReferenceRetryTests() =

    let ownerId = Guid.Parse("11111111-7291-4000-8000-111111111111")
    let organizationId = Guid.Parse("22222222-7291-4000-8000-222222222222")
    let repositoryId = Guid.Parse("33333333-7291-4000-8000-333333333333")
    let branchId = Guid.Parse("44444444-7291-4000-8000-444444444444")
    let referenceId = Guid.Parse("55555555-7291-4000-8000-555555555555")
    let directoryVersionId = Guid.Parse("66666666-7291-4000-8000-666666666666")
    let sha256Hash = Sha256Hash "commit-sha256"
    let blake3Hash = Blake3Hash "commit-blake3"
    let referenceText = ReferenceText "idempotent commit"
    let earlier = Instant.FromUtc(2026, 7, 24, 12, 0)
    let later = Instant.FromUtc(2026, 7, 24, 12, 1)

    /// Builds the durable Commit Reference produced before an HTTP outcome becomes unknown.
    let persistedCommitAt referenceIdentity timestamp =
        { ReferenceDto.Default with
            ReferenceId = referenceIdentity
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = directoryVersionId
            Sha256Hash = sha256Hash
            Blake3Hash = blake3Hash
            ReferenceType = ReferenceType.Commit
            ReferenceText = referenceText
            CreatedAt = timestamp
            UpdatedAt = Some timestamp
        }

    /// Builds the durable Commit Reference produced before an HTTP outcome becomes unknown.
    let persistedCommit () = persistedCommitAt referenceId earlier

    /// Builds a Branch projection with explicit latest Reference slots.
    let branchProjection latestReference latestCommit =
        { BranchDto.Default with LatestReference = latestReference; LatestCommit = latestCommit; ShouldRecomputeLatestReferences = false }

    /// Builds the Reference Create command used by the Commit witness.
    let referenceCommand (text: string) =
        ReferenceCommand.Create(
            referenceId,
            ownerId,
            organizationId,
            repositoryId,
            branchId,
            directoryVersionId,
            sha256Hash,
            blake3Hash,
            ReferenceType.Commit,
            ReferenceText text,
            List.empty,
            None
        )

    /// A Branch that owns the References the slot tests build.
    let owningBranch = { BranchDto.Default with RepositoryId = repositoryId; BranchId = branchId }

    /// Builds a Save on the owning Branch with the given identity and creation time.
    let saveAt (identity: string) timestamp =
        { persistedCommitAt (Guid.Parse(identity)) timestamp with ReferenceType = ReferenceType.Save; CreatedAt = timestamp }

    /// Fails a test whose rebuild reads a PromotionSet it has no reason to read.
    let noPromotionSetRead (promotionSetId: PromotionSetId) : Task<Grace.Types.PromotionSet.PromotionSetStatus * ReferenceId option> =
        failwith $"Unexpected read of PromotionSet {promotionSetId}."

    /// Runs the production recomputation selection with the durable Branch, projectable Promotion, query result, a
    /// PromotionSet reader, and a recording durable-Reference reader.
    let projectWithOutcomes
        readPromotionSetOutcome
        (durableBranch: BranchDto)
        (promotion: ReferenceDto option)
        (branch: BranchDto)
        (referenceTypes: ReferenceType array)
        (queried: (ReferenceType * ReferenceDto) list)
        (durable: ReferenceDto list)
        =
        task {
            let queriedReferences = Dictionary<ReferenceType, ReferenceDto>()

            for referenceType, referenceDto in queried do
                queriedReferences[referenceType] <- referenceDto

            let reads = List<ReferenceId>()

            let readReference referenceId =
                reads.Add(referenceId)

                durable
                |> List.tryFind (fun referenceDto -> referenceDto.ReferenceId = referenceId)
                |> Option.defaultValue ReferenceDto.Default
                |> Task.FromResult

            let! projected, _ =
                projectLatestReferences branch durableBranch ReferenceId.Empty referenceTypes queriedReferences promotion readPromotionSetOutcome readReference

            return projected, reads
        }

    /// Runs the production recomputation selection for a Branch whose rebuild reads no PromotionSet.
    let projectWith durableBranch promotion branch referenceTypes queried durable =
        projectWithOutcomes noPromotionSetRead durableBranch promotion branch referenceTypes queried durable

    /// The parent Branch whose Promotions the Rebase tests' Rebases name as their base.
    let parentBranchId = Guid.Parse("4a4a4a4a-1189-4000-8000-4a4a4a4a4a4a")

    /// Builds a Reference of the given type at the given number of seconds after `earlier`.
    let referenceAt (identity: string) referenceType (seconds: int64) =
        let at = earlier.Plus(Duration.FromSeconds seconds)
        { persistedCommitAt (Guid.Parse(identity)) at with ReferenceType = referenceType; CreatedAt = at }

    /// Builds a Promotion on the parent Branch, which a Rebase on this Branch can name as its base.
    let parentPromotionAt identity seconds = { referenceAt identity ReferenceType.Promotion seconds with BranchId = parentBranchId }

    /// Builds a Rebase on this Branch onto the given base, naming it the way the Branch actor's Rebase does.
    let rebaseAt identity (target: ReferenceDto) seconds =
        { referenceAt identity ReferenceType.Rebase seconds with
            Links =
                [
                    ReferenceLinkType.BasedOn target.ReferenceId
                ]
        }

    let firstBase = parentPromotionAt "b0b0b0b0-1189-4000-8000-b0b0b0b0b0b0" 1L
    let secondBase = parentPromotionAt "b1b1b1b1-1189-4000-8000-b1b1b1b1b1b1" 3L
    let firstRebase = rebaseAt "c0c0c0c0-1189-4000-8000-c0c0c0c0c0c0" firstBase 2L
    let secondRebase = rebaseAt "c1c1c1c1-1189-4000-8000-c1c1c1c1c1c1" secondBase 4L

    /// The Branch as created on `firstBase`, which is all its durable Branch events say about its base.
    let createdOnFirstBase = { owningBranch with BasedOn = firstBase }

    /// Recomputes a Branch that reads Rebases, with `currentRebase` the Rebase that last set its base in this activation
    /// (only its ID is passed; the reader supplies what's stored at that ID), `queriedRebase` what the latest-Reference
    /// query returns, and a recording reader over `durable`.
    let projectRebase (branch: BranchDto) (currentRebase: ReferenceDto) (promotion: ReferenceDto option) (queriedRebase: ReferenceDto) durable =
        task {
            let queriedReferences = Dictionary<ReferenceType, ReferenceDto>()
            queriedReferences[ReferenceType.Rebase] <- queriedRebase
            let reads = List<ReferenceId>()

            let readReference referenceId =
                reads.Add(referenceId)

                durable
                |> List.tryFind (fun (referenceDto: ReferenceDto) -> referenceDto.ReferenceId = referenceId)
                |> Option.defaultValue ReferenceDto.Default
                |> Task.FromResult

            let! projected, _ =
                projectLatestReferences
                    branch
                    createdOnFirstBase
                    currentRebase.ReferenceId
                    [| ReferenceType.Rebase |]
                    queriedReferences
                    promotion
                    noPromotionSetRead
                    readReference

            return projected, List.ofSeq reads
        }

    /// Verifies an exact retry with the original correlation repairs an absent projection without a durable Branch transition.
    [<Test>]
    member _.SameCorrelationRetryAfterUnknownOutcomeRecoversProjectionOnly() =
        let durableCommit = persistedCommit ()
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) (Some durableCommit)
        let recovered, changed = reconcileReferenceProjection (branchProjection ReferenceDto.Default ReferenceDto.Default) durableCommit

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldRejectDuplicateCorrelation true disposition, Is.False)
        Assert.That(shouldApplyReferenceEvent disposition, Is.False)
        Assert.That(changed, Is.True)
        Assert.That(recovered.LatestCommit, Is.EqualTo(durableCommit))
        Assert.That(recovered.LatestReference, Is.EqualTo(durableCommit))
        Assert.That(recovered.ShouldRecomputeLatestReferences, Is.True)
        Assert.That(shouldPersistAndPublishBranchEvent (Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)), Is.False)

    /// A Save, a Commit and a Checkpoint write only their Reference: the Branch neither persists nor publishes them.
    [<Test>]
    member _.ReferenceTransitionsWriteNoBranchEvent() =
        let durableCommit = persistedCommit ()
        let committed = Committed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
        let checkpointed = Checkpointed(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)
        let saved = Saved(durableCommit, directoryVersionId, sha256Hash, blake3Hash, referenceText)

        for branchEventType in [ committed; checkpointed; saved ] do
            Assert.That(shouldPersistAndPublishBranchEvent branchEventType, Is.False)

    /// A Save sent again with the same ReferenceId is a matching retry: no Branch write, and replay returns it once
    /// even when both the query and the Branch's latest Save slot hold it.
    [<Test>]
    member _.MatchingRetryWritesNoBranchEventAndReplaysOnce() =
        let durableSave = { persistedCommit () with ReferenceType = ReferenceType.Save; CreatedAt = later }

        let saveCommand =
            ReferenceCommand.Create(
                referenceId,
                ownerId,
                organizationId,
                repositoryId,
                branchId,
                directoryVersionId,
                sha256Hash,
                blake3Hash,
                ReferenceType.Save,
                referenceText,
                List.empty,
                None
            )

        let disposition = classifyReferenceOperation saveCommand (Some durableSave)
        let saved = Saved(durableSave, directoryVersionId, sha256Hash, blake3Hash, referenceText)

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldApplyReferenceEvent disposition, Is.False)
        Assert.That(shouldPersistAndPublishBranchEvent saved, Is.False)

        let cursor = Grace.Server.Branch.referenceEventCursor earlier

        match
            Grace.Server.Branch.replayReferenceEventsAfterCursor
                repositoryId
                branchId
                repositoryId
                branchId
                cursor
                [ durableSave, "durable-save" ]
                [ durableSave ]
            with
        | Error failure -> Assert.Fail($"Expected replay success, got {failure}.")
        | Ok replay ->
            Assert.That(
                replay.Events
                |> Array.map (fun replayEvent -> replayEvent.Reference.ReferenceId),
                Is.EqualTo([| referenceId |])
            )

            Assert.That(replay.ScannedThroughCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor later))

    /// A failed Branch write reloads durable evidence, and the eventual write survives reactivation exactly once.
    [<Test>]
    member _.BranchWriteFailureReloadsDurableStateAndSurvivesReactivation() =
        task {
            let branchEvent =
                ({ Event = BranchEventType.NameSet(BranchName "renamed"); Metadata = EventMetadata.New "rename-write" GraceSystemUser }: BranchEvent)

            let state = ScriptedBranchEventState(Seq.empty, 1, 0)
            let persistentState = state :> IPersistentState<List<BranchEvent>>

            match! persistBranchEventWithDurableRecovery persistentState branchEvent with
            | BranchEventPersistenceOutcome.Persisted -> Assert.Fail("The forced first write must not report durable success.")
            | BranchEventPersistenceOutcome.FailedRecovered error -> Assert.That(error.Message, Is.EqualTo("simulated Branch persistence failure"))
            | BranchEventPersistenceOutcome.FailedUnrecoverable _ -> Assert.Fail("The durable reload should succeed in this witness.")

            Assert.That(persistentState.State, Is.Empty, "Failed activation-only mutation must be replaced by durable state.")

            match! persistBranchEventWithDurableRecovery persistentState branchEvent with
            | BranchEventPersistenceOutcome.Persisted -> ()
            | outcome -> Assert.Fail($"The eventual successful write returned {outcome}.")

            Assert.That(state.WriteCount, Is.EqualTo(2))
            Assert.That(persistentState.State, Has.Count.EqualTo(1))

            let reactivated = state.CreateReactivatedState() :> IPersistentState<List<BranchEvent>>
            Assert.That(reactivated.State, Has.Count.EqualTo(1))
        }

    /// A failed write plus failed durable reload is never admitted as success and requires actor deactivation.
    [<Test>]
    member _.BranchWriteReloadFailureRequiresDeactivation() =
        task {
            let branchEvent =
                ({ Event = BranchEventType.NameSet(BranchName "renamed"); Metadata = EventMetadata.New "rename-reload" GraceSystemUser }: BranchEvent)

            let state = ScriptedBranchEventState(Seq.empty, 1, 1) :> IPersistentState<List<BranchEvent>>

            match! persistBranchEventWithDurableRecovery state branchEvent with
            | BranchEventPersistenceOutcome.FailedUnrecoverable (writeError, reloadError) as outcome ->
                Assert.That(writeError.Message, Is.EqualTo("simulated Branch persistence failure"))
                Assert.That(reloadError.Message, Is.EqualTo("simulated Branch reload failure"))
                Assert.That(branchPersistenceRequiresDeactivation outcome, Is.True)
            | outcome -> Assert.Fail($"Expected an unrecoverable persistence outcome, got {outcome}.")
        }

    /// An unknown write outcome reloads the committed event, so the activation matches durable state.
    [<Test>]
    member _.BranchUnknownWriteOutcomeUsesReloadedDurableEvidence() =
        task {
            let branchEvent =
                ({ Event = BranchEventType.NameSet(BranchName "renamed"); Metadata = EventMetadata.New "rename-unknown" GraceSystemUser }: BranchEvent)

            let scriptedState = UnknownOutcomeBranchEventState(Seq.empty)
            let state = scriptedState :> IPersistentState<List<BranchEvent>>

            match! persistBranchEventWithDurableRecovery state branchEvent with
            | BranchEventPersistenceOutcome.FailedRecovered error -> Assert.That(error.Message, Is.EqualTo("simulated unknown Branch write outcome"))
            | outcome -> Assert.Fail($"Expected a recovered unknown write outcome, got {outcome}.")

            Assert.That(state.State, Has.Count.EqualTo(1))

            let reactivated = scriptedState.CreateReactivatedState() :> IPersistentState<List<BranchEvent>>
            Assert.That(reactivated.State, Has.Count.EqualTo(1))
        }

    /// Verifies a fresh-correlation retry against a completed projection is a projection no-op.
    [<Test>]
    member _.FreshCorrelationRetryAfterCompletedCommitIsProjectionNoOp() =
        let durableCommit = persistedCommit ()
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) (Some durableCommit)
        let current = branchProjection durableCommit durableCommit
        let recovered, changed = reconcileReferenceProjection current durableCommit

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldRejectDuplicateCorrelation false disposition, Is.False)
        Assert.That(shouldApplyReferenceEvent disposition, Is.False)
        Assert.That(changed, Is.False)
        Assert.That(recovered, Is.EqualTo(current))

    /// Verifies a fresh-correlation retry advances stale projection slots from the newer durable Commit.
    [<Test>]
    member _.FreshCorrelationRetryRecoversStaleProjection() =
        let durableCommit = persistedCommitAt referenceId later
        let staleCommit = persistedCommitAt (Guid.Parse("77777777-7291-4000-8000-777777777777")) earlier
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) (Some durableCommit)
        let recovered, changed = reconcileReferenceProjection (branchProjection staleCommit staleCommit) durableCommit

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldRejectDuplicateCorrelation false disposition, Is.False)
        Assert.That(changed, Is.True)
        Assert.That(recovered.LatestCommit, Is.EqualTo(durableCommit))
        Assert.That(recovered.LatestReference, Is.EqualTo(durableCommit))
        Assert.That(recovered.ShouldRecomputeLatestReferences, Is.True)

    /// Verifies a late retry cannot replace newer latest Commit or Reference projections.
    [<Test>]
    member _.LateOlderRetryPreservesNewerProjection() =
        let olderCommit = persistedCommit ()
        let newerCommit = persistedCommitAt (Guid.Parse("77777777-7291-4000-8000-777777777777")) later
        let current = branchProjection newerCommit newerCommit
        let recovered, changed = reconcileReferenceProjection current olderCommit

        Assert.That(changed, Is.False)
        Assert.That(recovered.LatestCommit, Is.EqualTo(newerCommit))
        Assert.That(recovered.LatestReference, Is.EqualTo(newerCommit))
        Assert.That(recovered.ShouldRecomputeLatestReferences, Is.False)

    /// A Commit is revealed after a Save was made, so it has the later UpdatedAt. Both ways the Branch chooses its latest
    /// Reference, an exact retry of the Commit and a rebuild, go by creation instead (#1521): the newer one wins, and the
    /// higher ReferenceId wins when both were created at the same instant. The retry still refreshes the Commit slot.
    [<TestCase("10000000-1521-4000-8000-000000000001", 60, false);
      TestCase("f0000000-1521-4000-8000-000000000001", 60, false);
      TestCase("10000000-1521-4000-8000-000000000001", 0, false);
      TestCase("f0000000-1521-4000-8000-000000000001", 0, true)>]
    member _.RevealingACommitDoesNotChangeWhichReferenceIsLatest(commitIdentity: string, saveSecondsLater: int, commitIsLatest: bool) =
        task {
            let privateCommit = persistedCommitAt (Guid.Parse commitIdentity) earlier
            let save = saveAt "80000000-1521-4000-8000-000000000001" (earlier.Plus(Duration.FromSeconds(int64 saveSecondsLater)))
            let revealedCommit = { privateCommit with Visibility = ResourceVisibility.Public; UpdatedAt = Some(later.Plus(Duration.FromHours 1)) }
            let expected = if commitIsLatest then revealedCommit else save

            for latestBefore in [ save; privateCommit ] do
                let current = { branchProjection latestBefore privateCommit with LatestSave = save }
                let afterCommitRetry, _ = reconcileReferenceProjection current revealedCommit
                let afterBothRetries, _ = reconcileReferenceProjection afterCommitRetry save

                Assert.That(afterBothRetries.LatestReference, Is.EqualTo expected, $"Retries starting from the {latestBefore.ReferenceType}.")
                Assert.That(afterCommitRetry.LatestCommit, Is.EqualTo revealedCommit)
                Assert.That(afterBothRetries.LatestSave, Is.EqualTo save)

            for referenceTypes in
                [
                    [|
                        ReferenceType.Commit
                        ReferenceType.Save
                    |]
                    [|
                        ReferenceType.Save
                        ReferenceType.Commit
                    |]
                ] do
                let! rebuilt, reads =
                    projectWith
                        BranchDto.Default
                        None
                        owningBranch
                        referenceTypes
                        [
                            ReferenceType.Commit, revealedCommit
                            ReferenceType.Save, save
                        ]
                        []

                Assert.That(rebuilt.LatestReference, Is.EqualTo expected, $"Rebuild reading {referenceTypes[0]} first.")
                Assert.That((rebuilt.LatestCommit, rebuilt.LatestSave), Is.EqualTo((revealedCommit, save)))
                Assert.That(reads, Is.Empty)
        }

    /// When the Branch's latest Reference is itself revealed, an exact retry replaces the Branch's Private copy with the
    /// stored Public one and asks for a rebuild. A Tag has no slot of its own, so only LatestReference can show this.
    [<Test>]
    member _.RetryRefreshesTheLatestReferencesOwnCopy() =
        let privateTag = { persistedCommitAt referenceId earlier with ReferenceType = ReferenceType.Tag }
        let revealedTag = { privateTag with Visibility = ResourceVisibility.Public; UpdatedAt = Some later }
        let recovered, changed = reconcileReferenceProjection (branchProjection privateTag ReferenceDto.Default) revealedTag

        Assert.That(recovered.LatestReference, Is.EqualTo revealedTag)
        Assert.That((changed, recovered.ShouldRecomputeLatestReferences), Is.EqualTo((true, true)))

        let repeated, changedAgain = reconcileReferenceProjection { recovered with ShouldRecomputeLatestReferences = false } revealedTag
        Assert.That(repeated.LatestReference, Is.EqualTo revealedTag)
        Assert.That(changedAgain, Is.False)

    /// The latest Reference an active Branch already knows can be missing from what a rebuild reads: the query hasn't
    /// caught up, and the slot of its type names another Reference, or its type has no slot. The rebuild reads that one
    /// Reference and keeps it as latest, with its stored state. The slots still hold what they held before (#1521).
    [<TestCase("slot moved to an older Commit");
      TestCase("Tag");
      TestCase("Tag with nothing else");
      TestCase("Tag created with the Commit");
      TestCase("Save created with the queried Save");
      TestCase("ordinary Promotion");
      TestCase("PromotionSet Promotion")>]
    member _.RebuildKeepsTheKnownLatestReferenceTheQueryOmits(scenario: string) =
        task {
            let low = "10000000-1521-4000-8000-000000000001"
            let high = "80000000-1521-4000-8000-000000000001"
            let promotionSetId = Guid.Parse "aaaaaaaa-1521-4000-8000-000000000001"
            let commit = persistedCommitAt (Guid.Parse low) earlier
            let olderPromotion = { referenceAt low ReferenceType.Promotion 0L with Visibility = ResourceVisibility.Public }
            let olderSave = saveAt low earlier

            let types =
                [
                    ReferenceType.Commit
                    ReferenceType.Tag
                ]

            // Each scenario gives the known latest Reference, the Branch's slots, the types read, what the query returns, and
            // the newest projectable Promotion the rebuild found.
            let known, slots, referenceTypes, queried, promotion =
                match scenario with
                | "slot moved to an older Commit" ->
                    referenceAt high ReferenceType.Commit 60L, { owningBranch with LatestCommit = commit }, types, [ ReferenceType.Commit, commit ], None
                | "Tag" -> referenceAt high ReferenceType.Tag 60L, { owningBranch with LatestCommit = commit }, types, [ ReferenceType.Commit, commit ], None
                | "Tag with nothing else" -> referenceAt high ReferenceType.Tag 60L, owningBranch, types, [], None
                | "Tag created with the Commit" ->
                    referenceAt high ReferenceType.Tag 0L, { owningBranch with LatestCommit = commit }, types, [ ReferenceType.Commit, commit ], None
                | "Save created with the queried Save" ->
                    let known = saveAt high earlier
                    known, { owningBranch with LatestSave = known }, [ ReferenceType.Save ], [ ReferenceType.Save, olderSave ], None
                | "ordinary Promotion" ->
                    referenceAt high ReferenceType.Promotion 60L, { owningBranch with LatestPromotion = olderPromotion }, types, [], Some olderPromotion
                | _ ->
                    { referenceAt high ReferenceType.Promotion 60L with
                        Visibility = ResourceVisibility.Public
                        Links =
                            [
                                ReferenceLinkType.IncludedInPromotionSet promotionSetId
                                ReferenceLinkType.PromotionSetTerminal promotionSetId
                            ]
                    },
                    { owningBranch with LatestPromotion = olderPromotion },
                    types,
                    [],
                    Some olderPromotion

            let outcomeReads = List<PromotionSetId>()

            let readOutcome promotionSetId =
                outcomeReads.Add promotionSetId
                Task.FromResult((Grace.Types.PromotionSet.PromotionSetStatus.Succeeded, Some known.ReferenceId))

            let stored = { known with Visibility = ResourceVisibility.Public; UpdatedAt = Some(later.Plus(Duration.FromHours 1)) }

            let rebuild latest =
                projectWithOutcomes
                    readOutcome
                    createdOnFirstBase
                    promotion
                    { slots with LatestReference = latest }
                    (List.toArray referenceTypes)
                    queried
                    [ stored ]

            let! rebuilt, reads = rebuild known
            let expectedOutcomeReads = if scenario = "PromotionSet Promotion" then [ promotionSetId ] else []

            Assert.That(rebuilt.LatestReference, Is.EqualTo stored)
            Assert.That(reads, Is.EqualTo [ known.ReferenceId ], "One Reference is read once.")
            Assert.That(outcomeReads, Is.EqualTo expectedOutcomeReads)

            // Everything else is what the same rebuild gives a Branch that doesn't know this latest Reference.
            let! withoutKnown, _ = rebuild ReferenceDto.Default
            Assert.That({ rebuilt with LatestReference = withoutKnown.LatestReference }, Is.EqualTo withoutKnown)
        }

    /// The known latest Reference is kept only while its stored state still allows it. Otherwise the rebuild's own pick
    /// stands: the queried Commit, or the durable base when nothing was found.
    [<TestCase("deleted", true);
      TestCase("no longer stored", true);
      TestCase("another ReferenceId", true);
      TestCase("another Branch", true);
      TestCase("another Repository", true);
      TestCase("another type", true);
      TestCase("PromotionSet step", true);
      TestCase("failed PromotionSet", true);
      TestCase("private contributor PromotionSet Promotion", true);
      TestCase("type no longer read", false);
      TestCase("older than the pick", false);
      TestCase("created with the pick and a lower ReferenceId", false);
      TestCase("the pick itself", false);
      TestCase("Promotion the Promotion lookup already refused", false);
      TestCase("the parent's Promotion", false)>]
    member _.RebuildDoesNotKeepAKnownLatestReferenceThatCannotBeLatest(scenario: string, isRead: bool) =
        task {
            let promotionSetId = Guid.Parse "aaaaaaaa-1521-4000-8000-000000000001"
            let commit = referenceAt "80000000-1521-4000-8000-000000000001" ReferenceType.Commit 30L
            let knownId = "f0000000-1521-4000-8000-000000000001"
            let tag = referenceAt knownId ReferenceType.Tag 60L

            let setPromotion links =
                { referenceAt knownId ReferenceType.Promotion 60L with
                    Visibility = ResourceVisibility.Public
                    Links =
                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        :: links
                }

            let terminal = setPromotion [ ReferenceLinkType.PromotionSetTerminal promotionSetId ]
            let step = setPromotion []
            let elsewhere = Guid.Parse "bbbbbbbb-1521-4000-8000-000000000001"
            let privateTerminal = { terminal with Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned }

            let known, stored =
                match scenario with
                | "deleted" -> tag, { tag with DeletedAt = Some later }
                | "no longer stored" -> tag, ReferenceDto.Default
                | "another ReferenceId" -> tag, { tag with ReferenceId = elsewhere }
                | "another Branch" -> tag, { tag with BranchId = elsewhere }
                | "another Repository" -> tag, { tag with RepositoryId = elsewhere }
                | "another type" -> tag, { tag with ReferenceType = ReferenceType.Commit }
                | "PromotionSet step" -> step, step
                | "failed PromotionSet"
                | "Promotion the Promotion lookup already refused" -> terminal, terminal
                | "private contributor PromotionSet Promotion" -> privateTerminal, privateTerminal
                | "type no longer read" ->
                    let external = { tag with ReferenceType = ReferenceType.External }
                    external, external
                | "older than the pick" ->
                    let older = referenceAt knownId ReferenceType.Tag 0L
                    older, older
                | "created with the pick and a lower ReferenceId" ->
                    let tied = referenceAt "10000000-1521-4000-8000-000000000001" ReferenceType.Tag 30L
                    tied, tied
                | "the pick itself" -> commit, commit
                | _ -> secondBase, secondBase

            let branch =
                { owningBranch with
                    LatestReference = known
                    LatestCommit = commit
                    LatestPromotion =
                        if scenario = "Promotion the Promotion lookup already refused" then
                            known
                        else
                            ReferenceDto.Default
                }

            // Only the failed PromotionSet refuses its Promotion. The others are refused by a rule of their own.
            let status =
                if scenario = "failed PromotionSet" then
                    Grace.Types.PromotionSet.PromotionSetStatus.Failed
                else
                    Grace.Types.PromotionSet.PromotionSetStatus.Succeeded

            let readOutcome _ = Task.FromResult((status, Some known.ReferenceId))

            for picked in [ Some commit; None ] do
                // Only the durable base is older than a known Reference that the queried Commit beats, so those need the Commit.
                let needsTheCommit =
                    known.ReferenceType <> ReferenceType.Promotion
                    && not isRead
                    && scenario <> "type no longer read"

                if picked.IsSome || not needsTheCommit then
                    let reads = List<ReferenceId>()

                    let readReference referenceId =
                        reads.Add referenceId
                        Task.FromResult stored

                    let queried = Dictionary<ReferenceType, ReferenceDto>()

                    picked
                    |> Option.iter (fun reference -> queried[ReferenceType.Commit] <- reference)

                    let! rebuilt, _ =
                        projectLatestReferences
                            { branch with LatestCommit = picked |> Option.defaultValue ReferenceDto.Default }
                            createdOnFirstBase
                            ReferenceId.Empty
                            [|
                                ReferenceType.Commit
                                ReferenceType.Tag
                            |]
                            queried
                            None
                            readOutcome
                            readReference

                    Assert.That(rebuilt.LatestReference, Is.EqualTo(picked |> Option.defaultValue firstBase), $"Pick: {picked.IsSome}")
                    Assert.That(rebuilt.BasedOn, Is.EqualTo firstBase)
                    Assert.That(reads, Is.EqualTo(if isRead then [ known.ReferenceId ] else []))
        }

    /// A latest Save that expired is judged once for its slot and once as the known latest Reference, from a single read.
    [<Test>]
    member _.RebuildReadsAnExpiredLatestSaveOnce() =
        task {
            let expired = saveAt "80000000-1521-4000-8000-000000000001" later
            let branch = { owningBranch with LatestSave = expired; LatestReference = expired }

            let! rebuilt, reads =
                projectWith
                    createdOnFirstBase
                    None
                    branch
                    [| ReferenceType.Save |]
                    []
                    [
                        { expired with DeletedAt = Some later }
                    ]

            Assert.That((rebuilt.LatestSave, rebuilt.LatestReference), Is.EqualTo((ReferenceDto.Default, firstBase)))
            Assert.That(reads, Is.EqualTo [ expired.ReferenceId ])
        }

    /// Verifies stable Reference reuse with different Commit data remains rejected.
    [<Test>]
    member _.SameReferenceIdWithDifferentCommitDataIsRejected() =
        let disposition = classifyReferenceOperation (referenceCommand "different commit") (Some(persistedCommit ()))

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.ConflictingReference))
        Assert.That(shouldApplyReferenceEvent disposition, Is.False)

    /// Verifies duplicate correlation handling remains strict for a new Commit identity.
    [<Test>]
    member _.NewReferenceStillRejectsDuplicateCorrelation() =
        let disposition = classifyReferenceOperation (referenceCommand (string referenceText)) None

        Assert.That(disposition, Is.EqualTo(ReferenceOperationDisposition.NewReference))
        Assert.That(shouldRejectDuplicateCorrelation true disposition, Is.True)
        Assert.That(shouldApplyReferenceEvent disposition, Is.True)

    /// Verifies operation classification never uses ReferenceType as a reliability category.
    [<Test>]
    member _.ReferenceOperationClassificationIsTypeNeutral() =
        let referenceTypes =
            [
                ReferenceType.Promotion
                ReferenceType.Commit
                ReferenceType.Checkpoint
                ReferenceType.Save
                ReferenceType.Tag
                ReferenceType.External
                ReferenceType.Rebase
            ]

        for referenceType in referenceTypes do
            let stored =
                { ReferenceDto.Default with
                    ReferenceId = referenceId
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    DirectoryId = directoryVersionId
                    Sha256Hash = sha256Hash
                    Blake3Hash = blake3Hash
                    ReferenceType = referenceType
                    ReferenceText = referenceText
                    UpdatedAt = Some earlier
                }

            let command =
                ReferenceCommand.Create(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    directoryVersionId,
                    sha256Hash,
                    blake3Hash,
                    referenceType,
                    referenceText,
                    List.empty,
                    None
                )

            Assert.That(
                classifyReferenceOperation command (Some stored),
                Is.EqualTo(ReferenceOperationDisposition.MatchingRetry),
                $"Expected {referenceType} to use the same matching-retry rule."
            )

            Assert.That(
                classifyReferenceOperation command None,
                Is.EqualTo(ReferenceOperationDisposition.NewReference),
                $"Expected {referenceType} to use the same new-operation rule."
            )

    /// Verifies a Rebase projection event cannot replace the caller-owned operation Reference identity in response metadata.
    [<Test>]
    member _.RebaseResponseMetadataPreservesOperationReferenceId() =
        let operationReferenceId = Guid.Parse("77777777-7300-4000-8000-777777777777")
        let basedOnReferenceId = Guid.Parse("88888888-7300-4000-8000-888888888888")
        let properties = Dictionary<string, string>()
        properties[nameof ReferenceId] <- $"{operationReferenceId}"

        applyReferenceIdMetadata properties basedOnReferenceId

        Assert.That(properties[nameof ReferenceId], Is.EqualTo($"{operationReferenceId}"))

        let initiallyEmptyProperties = Dictionary<string, string>()
        applyReferenceIdMetadata initiallyEmptyProperties basedOnReferenceId

        Assert.That(initiallyEmptyProperties[nameof ReferenceId], Is.EqualTo($"{basedOnReferenceId}"))

    /// The latest-by-type read never includes Promotion, whatever the permissions: the rebuild's paged Promotion lookup
    /// alone finds the Promotion, so historical Promotions stay visible after Assign and Promotion are disabled
    /// (BranchProjectionRebuildTests.RebuildFindsAPromotionAfterPromotionPermissionsAreDisabled).
    [<Test>]
    member _.LatestByTypeReadLeavesPromotionToThePagedLookup() =
        let assignOnly = { BranchDto.Default with AssignEnabled = true }
        let promotionOnly = { BranchDto.Default with PromotionEnabled = true }
        let both = { assignOnly with PromotionEnabled = true }
        let bothDisabled = BranchDto.Default

        for branch in
            [
                assignOnly
                promotionOnly
                both
                bothDisabled
            ] do
            Assert.That(
                projectionReconstructionReferenceTypes [] branch,
                Does.Not.Contain(ReferenceType.Promotion),
                "The paged Promotion lookup, not the latest-by-type read, finds the Promotion."
            )

    /// Verifies an exact Rebase retry repairs both latest Reference and BasedOn projections, and that a later Promotion
    /// keeps the base.
    [<Test>]
    member _.ExactRebaseRetryRecoversProjectionWithoutReplacingANewerBase() =
        let basedOnReference = { persistedCommitAt (Guid.Parse("88888888-7291-4000-8000-888888888888")) earlier with ReferenceType = ReferenceType.Promotion }

        let rebaseReference =
            { persistedCommitAt referenceId earlier with
                ReferenceType = ReferenceType.Rebase
                Links =
                    [
                        ReferenceLinkType.BasedOn basedOnReference.ReferenceId
                    ]
            }

        let retryCommand =
            ReferenceCommand.Create(
                rebaseReference.ReferenceId,
                rebaseReference.OwnerId,
                rebaseReference.OrganizationId,
                rebaseReference.RepositoryId,
                rebaseReference.BranchId,
                rebaseReference.DirectoryId,
                rebaseReference.Sha256Hash,
                rebaseReference.Blake3Hash,
                ReferenceType.Rebase,
                rebaseReference.ReferenceText,
                rebaseReference.Links,
                None
            )

        let retryDisposition = classifyReferenceOperation retryCommand (Some rebaseReference)

        let recovered, latestRebase =
            reconcileRebaseRetry (branchProjection ReferenceDto.Default ReferenceDto.Default) ReferenceDto.Default rebaseReference basedOnReference

        Assert.That(retryDisposition, Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
        Assert.That(shouldApplyReferenceEvent retryDisposition, Is.False, "An accepted-but-response-lost retry must not add another durable Rebase transition.")
        Assert.That(recovered.LatestReference, Is.EqualTo(rebaseReference))
        Assert.That(recovered.BasedOn, Is.EqualTo(basedOnReference))
        Assert.That(latestRebase, Is.EqualTo(rebaseReference))

        let newerPromotion =
            { persistedCommitAt (Guid.Parse("99999999-7291-4000-8000-999999999999")) later with ReferenceType = ReferenceType.Promotion; CreatedAt = later }

        let current = { branchProjection newerPromotion ReferenceDto.Default with BasedOn = newerPromotion; LatestPromotion = newerPromotion }
        let lateRecovery, _ = reconcileRebaseRetry current ReferenceDto.Default rebaseReference basedOnReference

        Assert.That(lateRecovery.BasedOn, Is.EqualTo(newerPromotion))

    /// Verifies failed and nonterminal PromotionSet References cannot affect the public Branch projection.
    [<Test>]
    member _.PromotionSetProjectionRequiresSucceededTerminalOutput() =
        let promotionSetId = Guid.Parse("aaaaaaa1-7300-4000-8000-aaaaaaaaaaa1")

        let ordinaryPromotion = { persistedCommitAt (Guid.Parse("bbbbbbb1-7300-4000-8000-bbbbbbbbbbb1")) earlier with ReferenceType = ReferenceType.Promotion }

        let nonterminalPromotion =
            { ordinaryPromotion with
                ReferenceId = Guid.Parse("ccccccc1-7300-4000-8000-ccccccccccc1")
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                    ]
            }

        let terminalPromotion =
            { nonterminalPromotion with
                ReferenceId = Guid.Parse("ddddddd1-7300-4000-8000-ddddddddddd1")
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        ReferenceLinkType.PromotionSetTerminal promotionSetId
                    ]
            }

        Assert.That(canProjectPromotionReference Option.None Option.None ordinaryPromotion, Is.True)

        Assert.That(
            canProjectPromotionReference
                (Some Grace.Types.PromotionSet.PromotionSetStatus.Succeeded)
                (Some nonterminalPromotion.ReferenceId)
                nonterminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference (Some Grace.Types.PromotionSet.PromotionSetStatus.Failed) (Some terminalPromotion.ReferenceId) terminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference (Some Grace.Types.PromotionSet.PromotionSetStatus.Running) (Some terminalPromotion.ReferenceId) terminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference
                (Some Grace.Types.PromotionSet.PromotionSetStatus.Succeeded)
                (Some(Guid.Parse("eeeeeee1-7300-4000-8000-eeeeeeeeeee1")))
                terminalPromotion,
            Is.False
        )

        Assert.That(
            canProjectPromotionReference (Some Grace.Types.PromotionSet.PromotionSetStatus.Succeeded) (Some terminalPromotion.ReferenceId) terminalPromotion,
            Is.True
        )

    /// Verifies Branch Create retry comparison remains anchored to immutable durable creation facts.
    [<Test>]
    member _.BranchCreateRetryUsesImmutableCreationFacts() =
        let parentBranchId = Guid.Parse("10101010-7300-4000-8000-101010101010")
        let basedOn = Guid.Parse("20202020-7300-4000-8000-202020202020")
        let createReferenceId = Guid.Parse("30303030-7300-4000-8000-303030303030")
        let branchName = BranchName "immutable-create"

        let permissions =
            [
                ReferenceType.Promotion
                ReferenceType.Commit
            ]

        let visibility = ResourceVisibility.Public
        let ownership = ResourceOwnership.RepositoryOwned
        let creatorUserId = UserId "immutable-create-creator"

        let created =
            BranchEventType.Created(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                ownerId,
                organizationId,
                repositoryId,
                permissions,
                visibility,
                ownership,
                creatorUserId
            )

        let exact =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                List.rev permissions,
                visibility,
                ownership,
                creatorUserId
            )

        let conflicting =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                Guid.Parse("40404040-7300-4000-8000-404040404040"),
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                permissions,
                visibility,
                ownership,
                creatorUserId
            )

        let conflictingPermissions =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                [ ReferenceType.Promotion ],
                visibility,
                ownership,
                creatorUserId
            )

        /// Builds a create command that matches the durable creation except for one visibility fact.
        let createWithVisibilityFacts commandVisibility commandOwnership commandCreatorUserId =
            BranchCommand.Create(
                branchId,
                branchName,
                parentBranchId,
                basedOn,
                createReferenceId,
                ownerId,
                organizationId,
                repositoryId,
                permissions,
                commandVisibility,
                commandOwnership,
                commandCreatorUserId
            )

        let conflictingVisibility = createWithVisibilityFacts ResourceVisibility.Private ownership creatorUserId
        let conflictingOwnership = createWithVisibilityFacts visibility ResourceOwnership.ContributorOwned creatorUserId
        let conflictingCreator = createWithVisibilityFacts visibility ownership (UserId "different-creator")

        Assert.That(createCommandMatchesCreationEvent created exact, Is.True)
        Assert.That(createCommandMatchesCreationEvent created conflicting, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingPermissions, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingVisibility, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingOwnership, Is.False)
        Assert.That(createCommandMatchesCreationEvent created conflictingCreator, Is.False)

    /// Hidden and deleted duplicates cannot hide an older visible Tag. Exact time ties can cross pages.
    [<Test>]
    member _.NamedTagSelectsNewestVisibleExactMatch() =
        let tag = { referenceAt "11111111-7300-4000-8000-505050505050" ReferenceType.Tag 1L with ReferenceText = "Release" }
        let winner = { tag with ReferenceId = Guid.Parse("22222222-7300-4000-8000-505050505050"); ReferenceText = "reLEASE" }
        let hidden = { tag with ReferenceId = Guid.NewGuid(); CreatedAt = later }
        let deleted = { hidden with ReferenceId = Guid.NewGuid(); DeletedAt = Some later }
        let other = { hidden with ReferenceId = Guid.NewGuid(); ReferenceText = "Release-candidate" }
        let older = { tag with ReferenceId = Guid.NewGuid(); CreatedAt = earlier }

        let lookup name =
            let pages =
                Queue<ReferenceDto array>(
                    [
                        [| other; deleted; hidden |]
                        [| tag |]
                        [| winner; older |]
                    ]
                )

            let source: Grace.Actors.Services.ReferencePageSource =
                { HasMoreResults = (fun () -> pages.Count > 0); ReadNextAsync = (fun () -> Task.FromResult(pages.Dequeue())) }

            let visible (reference: ReferenceDto) = Task.FromResult(reference.ReferenceId <> hidden.ReferenceId)

            (Grace.Actors.Services.findNewestNamedTagAsync name visible source)
                .GetAwaiter()
                .GetResult()

        Assert.That(lookup "Release", Is.EqualTo(Some winner))
        Assert.That(lookup "rEleASe", Is.EqualTo(Some winner))
        Assert.That(lookup "Rele", Is.EqualTo(None))
        Assert.That(lookup "lease", Is.EqualTo(None))

    /// Verifies the newest projectable Promotion or Rebase transition exclusively chooses public BasedOn.
    [<Test>]
    member _.NewestBaseChangingTransitionWins() =
        let durableBase = { persistedCommitAt (Guid.Parse("50505050-7300-4000-8000-505050505050")) earlier with CreatedAt = earlier }

        let olderPromotion =
            { persistedCommitAt (Guid.Parse("60606060-7300-4000-8000-606060606060")) earlier with ReferenceType = ReferenceType.Promotion; CreatedAt = earlier }

        let rebaseTransition =
            { persistedCommitAt (Guid.Parse("70707070-7300-4000-8000-707070707070")) later with ReferenceType = ReferenceType.Rebase; CreatedAt = later }

        let rebaseTarget =
            { persistedCommitAt (Guid.Parse("80808080-7300-4000-8000-808080808080")) earlier with ReferenceType = ReferenceType.Promotion; CreatedAt = earlier }

        let newerPromotion = { olderPromotion with ReferenceId = Guid.Parse("81818181-7300-4000-8000-818181818181"); CreatedAt = later }
        let olderRebaseTransition = { rebaseTransition with ReferenceId = Guid.Parse("82828282-7300-4000-8000-828282828282"); CreatedAt = earlier }
        let tiedPromotion = { newerPromotion with ReferenceId = Guid.Parse("83838383-7300-4000-8000-838383838383") }

        Assert.That(selectBasedOnProjection durableBase (Some(rebaseTransition, rebaseTarget)) (Some olderPromotion), Is.EqualTo(rebaseTarget))
        Assert.That(selectBasedOnProjection durableBase (Some(olderRebaseTransition, rebaseTarget)) (Some newerPromotion), Is.EqualTo(newerPromotion))
        Assert.That(selectBasedOnProjection durableBase (Some(rebaseTransition, rebaseTarget)) (Some tiedPromotion), Is.EqualTo(tiedPromotion))
        Assert.That(selectBasedOnProjection durableBase None None, Is.EqualTo(durableBase))

    /// Verifies a just-created durable Promotion remains a recomputation candidate before storage queries catch up.
    [<Test>]
    member _.CurrentDurablePromotionBridgesQueryVisibilityLag() =
        let currentPromotion =
            { persistedCommitAt (Guid.Parse("90909090-7300-4000-8000-909090909090")) later with ReferenceType = ReferenceType.Promotion; CreatedAt = later }

        let staleQueryCopy =
            { currentPromotion with
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet(Guid.Parse("91919191-7300-4000-8000-919191919191"))
                    ]
            }

        let pages = Queue<ReferenceDto array>([ [| staleQueryCopy |] ])

        let source: Grace.Actors.Services.ReferencePageSource =
            { HasMoreResults = (fun () -> pages.Count > 0); ReadNextAsync = (fun () -> Task.FromResult(pages.Dequeue())) }

        let search qualifies = Grace.Actors.Services.findNewestQualifyingReferenceWithAsync qualifies source
        let noPromotionSet (_: PromotionSetId) = failwith "The durable Promotion belongs to no PromotionSet."

        let rebuilt =
            (findProjectablePromotionFromBranchReads search (fun () -> Task.FromResult(Some currentPromotion)) noPromotionSet)
                .GetAwaiter()
                .GetResult()

        Assert.That(rebuilt, Is.EqualTo(Some currentPromotion))

    /// The Branch actor's own projection takes a succeeded PromotionSet's terminal Promotion only when it can publish
    /// branch authority (#638), from the query or from the durable slot. Main's shared rule, which Connect selection
    /// uses, still accepts the same Promotion.
    [<Test>]
    member _.ActorProjectionSkipsTerminalPromotionThatCannotPublishBranchAuthority() =
        let promotionSetId = Guid.Parse("92929292-7300-4000-8000-929292929292")

        let terminalPromotion =
            { persistedCommitAt (Guid.Parse("93939393-7300-4000-8000-939393939393")) later with
                ReferenceType = ReferenceType.Promotion
                CreatedAt = later
                Links =
                    [
                        ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        ReferenceLinkType.PromotionSetTerminal promotionSetId
                    ]
            }

        let privateTerminal = { terminalPromotion with Visibility = ResourceVisibility.Private; Ownership = ResourceOwnership.ContributorOwned }

        let publicTerminal = { terminalPromotion with Visibility = ResourceVisibility.Public; Ownership = ResourceOwnership.RepositoryOwned }

        let succeeded (readId: PromotionSetId) =
            Assert.That(readId, Is.EqualTo(promotionSetId))
            Task.FromResult(Grace.Types.PromotionSet.PromotionSetStatus.Succeeded, Some terminalPromotion.ReferenceId)

        /// Rebuilds through the given finder with one query page and the given durable slot.
        let rebuild finder (queried: ReferenceDto) (durable: ReferenceDto option) =
            let pages = Queue<ReferenceDto array>([ [| queried |] ])

            let source: Grace.Actors.Services.ReferencePageSource =
                { HasMoreResults = (fun () -> pages.Count > 0); ReadNextAsync = (fun () -> Task.FromResult(pages.Dequeue())) }

            let search qualifies = Grace.Actors.Services.findNewestQualifyingReferenceWithAsync qualifies source

            let rebuilt: Task<ReferenceDto option> = finder search (fun () -> Task.FromResult durable) succeeded
            rebuilt.GetAwaiter().GetResult()

        Assert.That(rebuild findAuthoritativeProjectablePromotionFromBranchReads privateTerminal None, Is.EqualTo(None))
        Assert.That(rebuild findAuthoritativeProjectablePromotionFromBranchReads privateTerminal (Some privateTerminal), Is.EqualTo(None))
        Assert.That(rebuild findAuthoritativeProjectablePromotionFromBranchReads publicTerminal None, Is.EqualTo(Some publicTerminal))
        Assert.That(rebuild findProjectablePromotionFromBranchReads privateTerminal None, Is.EqualTo(Some privateTerminal))

    /// A Save just applied to the Branch stays its LatestSave while the latest-Reference query still returns an older
    /// Save, so a Branch read right after a save never moves LatestSave backward (#1180).
    [<Test>]
    member _.CurrentDurableSaveBridgesQueryVisibilityLag() =
        let olderSave = saveAt "a0a0a0a0-7300-4000-8000-a0a0a0a0a0a0" earlier
        let newerSave = saveAt "a1a1a1a1-7300-4000-8000-a1a1a1a1a1a1" later

        Assert.That(shouldReadDurableTypedSlot newerSave (Some olderSave), Is.True)
        Assert.That(selectTypedSlotReference owningBranch ReferenceType.Save (Some olderSave) newerSave, Is.EqualTo(Some newerSave))
        Assert.That(selectTypedSlotReference owningBranch ReferenceType.Save None newerSave, Is.EqualTo(Some newerSave))

    /// Once the query returns the slot's own Reference, recomputation reads nothing more; an empty slot reads nothing.
    [<Test>]
    member _.TypedSlotReadsDurableReferenceOnlyWhenQueryDisagrees() =
        let save = saveAt "a2a2a2a2-7300-4000-8000-a2a2a2a2a2a2" later

        Assert.That(shouldReadDurableTypedSlot save (Some save), Is.False)
        Assert.That(shouldReadDurableTypedSlot ReferenceDto.Default (Some save), Is.False)
        Assert.That(shouldReadDurableTypedSlot ReferenceDto.Default None, Is.False)
        Assert.That(shouldReadDurableTypedSlot save None, Is.True)

    /// A slot whose durable Reference was deleted, no longer exists, or is older than the query's pick yields to the query.
    [<Test>]
    member _.TypedSlotYieldsToQueryWhenDurableReferenceCannotWin() =
        let olderSave = saveAt "a3a3a3a3-7300-4000-8000-a3a3a3a3a3a3" earlier
        let newerSave = saveAt "a4a4a4a4-7300-4000-8000-a4a4a4a4a4a4" later
        let deletedNewerSave = { newerSave with DeletedAt = Some later }
        let select = selectTypedSlotReference owningBranch ReferenceType.Save

        Assert.That(select (Some olderSave) deletedNewerSave, Is.EqualTo(Some olderSave))
        Assert.That(select (Some olderSave) ReferenceDto.Default, Is.EqualTo(Some olderSave))
        Assert.That(select (Some newerSave) olderSave, Is.EqualTo(Some newerSave))
        Assert.That(select None deletedNewerSave, Is.EqualTo(None))

    /// On a CreatedAt tie between two different Saves, the query's pick stays; the slot's Reference must be strictly newer.
    [<Test>]
    member _.TypedSlotTieOnCreatedAtKeepsQueryPick() =
        let queriedSave = saveAt "a9a9a9a9-7300-4000-8000-a9a9a9a9a9a9" later
        let slotSave = saveAt "aaaaaaaa-7300-4000-8000-aaaaaaaaaaaa" later

        Assert.That(selectTypedSlotReference owningBranch ReferenceType.Save (Some queriedSave) slotSave, Is.EqualTo(Some queriedSave))

    /// A Reference read at the slot's ID wins only when it belongs to this Branch's repository and Branch and has the
    /// slot's type; otherwise it counts as unusable, like a deleted or missing one.
    [<Test>]
    member _.TypedSlotRejectsDurableReferenceFromAnotherBranchRepositoryOrType() =
        let olderSave = saveAt "abababab-7300-4000-8000-abababababab" earlier
        let newerSave = saveAt "acacacac-7300-4000-8000-acacacacacac" later
        let select = selectTypedSlotReference owningBranch ReferenceType.Save

        Assert.That(select (Some olderSave) { newerSave with BranchId = Guid.NewGuid() }, Is.EqualTo(Some olderSave))
        Assert.That(select (Some olderSave) { newerSave with RepositoryId = Guid.NewGuid() }, Is.EqualTo(Some olderSave))
        Assert.That(select (Some olderSave) { newerSave with ReferenceType = ReferenceType.Checkpoint }, Is.EqualTo(Some olderSave))
        Assert.That(select None { newerSave with BranchId = Guid.NewGuid() }, Is.EqualTo(None))

    /// Recomputation keeps the Branch's newer Save, read from its durable Reference, when the query still returns an
    /// older Save: LatestSave and LatestReference stay on it, and the other queried types stay as the query returned
    /// them (#1180).
    [<Test>]
    member _.RecomputationKeepsNewerDurableSaveOverLaggingQuery() =
        task {
            let olderSave = saveAt "a5a5a5a5-7300-4000-8000-a5a5a5a5a5a5" earlier
            let newerSave = saveAt "a6a6a6a6-7300-4000-8000-a6a6a6a6a6a6" later
            let commit = { persistedCommit () with CreatedAt = earlier }
            let branch = { owningBranch with LatestSave = newerSave; LatestCommit = commit; SaveEnabled = true; CommitEnabled = true }

            let! projected, reads =
                projectWith
                    BranchDto.Default
                    None
                    branch
                    [|
                        ReferenceType.Commit
                        ReferenceType.Save
                    |]
                    [
                        ReferenceType.Save, olderSave
                        ReferenceType.Commit, commit
                    ]
                    [ newerSave ]

            Assert.That(projected.LatestSave, Is.EqualTo(newerSave))
            Assert.That(projected.LatestReference, Is.EqualTo(newerSave))
            Assert.That(projected.LatestCommit, Is.EqualTo(commit))
            Assert.That(projected.ShouldRecomputeLatestReferences, Is.False)
            Assert.That(reads, Is.EqualTo([ newerSave.ReferenceId ]))
        }

    /// When the slot's ID resolves to another Branch's newer Reference, recomputation keeps the query's Save.
    [<Test>]
    member _.RecomputationIgnoresSlotReferenceFromAnotherBranch() =
        task {
            let olderSave = saveAt "adadadad-7300-4000-8000-adadadadadad" earlier
            let foreignSave = { saveAt "aeaeaeae-7300-4000-8000-aeaeaeaeaeae" later with BranchId = Guid.NewGuid() }
            let branch = { owningBranch with LatestSave = foreignSave; SaveEnabled = true }

            let! projected, reads = projectWith BranchDto.Default None branch [| ReferenceType.Save |] [ ReferenceType.Save, olderSave ] [ foreignSave ]

            Assert.That(reads, Is.EqualTo([ foreignSave.ReferenceId ]))
            Assert.That(projected.LatestSave, Is.EqualTo(olderSave))
            Assert.That(projected.LatestReference, Is.EqualTo(olderSave))
        }

    /// After a second Rebase, a query that still returns the first Rebase doesn't move BasedOn back to the first base:
    /// the Branch's own newer Rebase is read and wins (#1189). Transition order decides, not base age, so a newer Rebase
    /// back onto an older base also stays.
    [<Test>]
    member _.RecomputationKeepsNewerRebaseOverLaggingQuery() =
        task {
            let rebasedTwice = { createdOnFirstBase with BasedOn = secondBase }

            let durable =
                [
                    firstBase
                    secondBase
                    firstRebase
                    secondRebase
                ]

            let! projected, reads = projectRebase rebasedTwice secondRebase None firstRebase durable

            Assert.That(projected.BasedOn, Is.EqualTo(secondBase))
            Assert.That(projected.ShouldRecomputeLatestReferences, Is.False)

            Assert.That(
                reads,
                Is.EqualTo(
                    [
                        secondRebase.ReferenceId
                        secondBase.ReferenceId
                    ]
                )
            )

            let onSecondBase = rebaseAt "c2c2c2c2-1189-4000-8000-c2c2c2c2c2c2" secondBase 2L
            let backOntoFirstBase = rebaseAt "c3c3c3c3-1189-4000-8000-c3c3c3c3c3c3" firstBase 4L
            let movedBack = { createdOnFirstBase with BasedOn = firstBase }

            let! projected, _ = projectRebase movedBack backOntoFirstBase None onSecondBase (durable @ [ onSecondBase; backOntoFirstBase ])

            Assert.That(projected.BasedOn, Is.EqualTo(firstBase))
        }

    /// When the query returns the Rebase that set the Branch's base, recomputation reads only that Rebase's base, as it
    /// did before #1189; an activation that hasn't rebased reads the same.
    [<Test>]
    member _.RecomputationReadsNoRebaseWhenQueryAgrees() =
        task {
            let rebasedTwice = { createdOnFirstBase with BasedOn = secondBase }

            let durable =
                [
                    firstBase
                    secondBase
                    firstRebase
                    secondRebase
                ]

            let! projected, reads = projectRebase rebasedTwice secondRebase None secondRebase durable
            Assert.That(projected.BasedOn, Is.EqualTo(secondBase))
            Assert.That(reads, Is.EqualTo([ secondBase.ReferenceId ]))

            let! projected, reads = projectRebase createdOnFirstBase ReferenceDto.Default None secondRebase durable
            Assert.That(projected.BasedOn, Is.EqualTo(secondBase))
            Assert.That(reads, Is.EqualTo([ secondBase.ReferenceId ]))
        }

    /// A queried Rebase newer than the activation's own wins, and so does any queried Rebase when the activation's Rebase
    /// is deleted, missing, or belongs to another Branch or repository.
    [<Test>]
    member _.RecomputationTakesQueriedRebaseWhenTheActivationsRebaseCannotWin() =
        task {
            let durable =
                [
                    firstBase
                    secondBase
                    firstRebase
                    secondRebase
                ]

            let! projected, reads = projectRebase createdOnFirstBase firstRebase None secondRebase durable
            Assert.That(projected.BasedOn, Is.EqualTo(secondBase))

            Assert.That(
                reads,
                Is.EqualTo(
                    [
                        firstRebase.ReferenceId
                        secondBase.ReferenceId
                    ]
                )
            )

            let unusable =
                [
                    { secondRebase with DeletedAt = Some later }
                    { secondRebase with BranchId = Guid.NewGuid() }
                    { secondRebase with RepositoryId = Guid.NewGuid() }
                    { secondRebase with ReferenceType = ReferenceType.Save }
                ]

            for currentRebase in unusable do
                let! projected, _ = projectRebase createdOnFirstBase currentRebase None firstRebase [ firstBase; secondBase; currentRebase ]
                Assert.That(projected.BasedOn, Is.EqualTo(firstBase), $"%A{currentRebase}")

            let! projected, _ = projectRebase createdOnFirstBase secondRebase None firstRebase [ firstBase; secondBase ]
            Assert.That(projected.BasedOn, Is.EqualTo(firstBase), "A Rebase that no longer exists yields to the query.")
        }

    /// The Rebase the activation keeps over a lagging query still competes with the Branch's newest projectable Promotion
    /// by transition time: a Promotion between the two Rebases loses to the second, and a Promotion after it wins.
    [<Test>]
    member _.KeptRebaseCompetesWithPublicPromotionByTransitionTime() =
        task {
            let rebasedTwice = { createdOnFirstBase with BasedOn = secondBase }
            let promotionBetween = referenceAt "d0d0d0d0-1189-4000-8000-d0d0d0d0d0d0" ReferenceType.Promotion 3L
            let promotionAfter = referenceAt "d1d1d1d1-1189-4000-8000-d1d1d1d1d1d1" ReferenceType.Promotion 5L

            let durable =
                [
                    firstBase
                    secondBase
                    firstRebase
                    secondRebase
                ]

            let! projected, _ = projectRebase rebasedTwice secondRebase (Some promotionBetween) firstRebase durable
            Assert.That(projected.BasedOn, Is.EqualTo(secondBase))
            Assert.That(projected.LatestPromotion, Is.EqualTo(promotionBetween))

            let! projected, _ = projectRebase rebasedTwice secondRebase (Some promotionAfter) firstRebase durable
            Assert.That(projected.BasedOn, Is.EqualTo(promotionAfter))
            Assert.That(projected.LatestPromotion, Is.EqualTo(promotionAfter))
        }

    /// Two Rebases, then an exact retry of the first after its response was lost: the retry neither becomes the
    /// activation's latest known Rebase nor reconciles, so BasedOn stays on the second base, and so does a later recompute
    /// whose query still returns the first Rebase (#1189).
    [<Test>]
    member _.ExactRetryOfAnOlderRebaseKeepsTheNewerBase() =
        task {
            let durable =
                [
                    firstBase
                    secondBase
                    firstRebase
                    secondRebase
                ]

            let afterFirst = currentRebaseAfterRebaseWrite ReferenceDto.Default firstRebase (Some ReferenceOperationDisposition.NewReference)
            let afterSecond = currentRebaseAfterRebaseWrite afterFirst secondRebase (Some ReferenceOperationDisposition.NewReference)
            let afterRetry = currentRebaseAfterRebaseWrite afterSecond firstRebase (Some ReferenceOperationDisposition.MatchingRetry)

            Assert.That(afterRetry, Is.EqualTo(secondRebase))

            // Rebased never advances LatestReference, so the Branch still names its creation base there.
            let rebasedTwice = { createdOnFirstBase with BasedOn = secondBase; LatestReference = firstBase }
            let reconciled, latestRebase = reconcileRebaseRetry rebasedTwice afterRetry firstRebase firstBase

            Assert.That(reconciled, Is.EqualTo(rebasedTwice))
            Assert.That(latestRebase, Is.EqualTo(secondRebase))

            let! projected, _ = projectRebase reconciled latestRebase None firstRebase durable

            Assert.That(projected.BasedOn, Is.EqualTo(secondBase))
        }

    /// Decision 33A for an exact Rebase retry. Only a new Rebase Reference becomes the activation's latest known Rebase
    /// on write. A retry that isn't older than that Rebase becomes it and competes for BasedOn with the latest Promotion
    /// by transition time; a newer Save doesn't decide the base and stays LatestReference.
    [<Test>]
    member _.RebaseRetryComparesWithTheLatestKnownRebaseAndALaterPromotion() =
        for disposition in
            [
                Some ReferenceOperationDisposition.MatchingRetry
                Some ReferenceOperationDisposition.ConflictingReference
                None
            ] do
            Assert.That(currentRebaseAfterRebaseWrite firstRebase secondRebase disposition, Is.EqualTo(firstRebase))

        Assert.That(currentRebaseAfterRebaseWrite firstRebase secondRebase (Some ReferenceOperationDisposition.NewReference), Is.EqualTo(secondRebase))

        let onFirstBase = { createdOnFirstBase with LatestReference = firstBase }

        for known, description in
            [
                ReferenceDto.Default, "No Rebase in this activation."
                secondRebase, "The retried Rebase is the activation's."
                firstRebase, "The activation's Rebase is older."
            ] do
            let reconciled, latestRebase = reconcileRebaseRetry onFirstBase known secondRebase secondBase
            Assert.That((reconciled.BasedOn, latestRebase), Is.EqualTo((secondBase, secondRebase)), description)

        let newerSave = saveAt "a9a9a9a9-1189-4000-8000-a9a9a9a9a9a9" (secondRebase.CreatedAt.Plus(Duration.FromSeconds 1L))
        let reconciled, _ = reconcileRebaseRetry { onFirstBase with LatestReference = newerSave; LatestSave = newerSave } firstRebase secondRebase secondBase
        Assert.That((reconciled.BasedOn, reconciled.LatestReference), Is.EqualTo((secondBase, newerSave)), "A newer Save doesn't decide the base.")

        let laterPromotion = parentPromotionAt "e9e9e9e9-1189-4000-8000-e9e9e9e9e9e9" 5L
        let promoted = { onFirstBase with BasedOn = laterPromotion; LatestPromotion = laterPromotion }
        let reconciled, latestRebase = reconcileRebaseRetry promoted firstRebase secondRebase secondBase
        Assert.That((reconciled.BasedOn, latestRebase), Is.EqualTo((laterPromotion, secondRebase)), "A later Promotion keeps the base.")

        let earlierPromotion = parentPromotionAt "e8e8e8e8-1189-4000-8000-e8e8e8e8e8e8" 3L

        let reconciled, _ =
            reconcileRebaseRetry { promoted with BasedOn = earlierPromotion; LatestPromotion = earlierPromotion } firstRebase secondRebase secondBase

        Assert.That(reconciled.BasedOn, Is.EqualTo(secondBase), "The retried Rebase is newer than the Promotion.")

    /// When the query already returns each slot's own Reference, or a type wasn't queried, recomputation reads no durable
    /// Reference and projects the query result.
    [<Test>]
    member _.RecomputationReadsNothingWhenQueryAgreesWithSlots() =
        task {
            let save = saveAt "a7a7a7a7-7300-4000-8000-a7a7a7a7a7a7" later

            let unqueriedCheckpoint =
                { persistedCommitAt (Guid.Parse("a8a8a8a8-7300-4000-8000-a8a8a8a8a8a8")) later with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = later
                }

            let branch = { owningBranch with LatestSave = save; LatestCheckpoint = unqueriedCheckpoint; SaveEnabled = true }

            let! projected, reads = projectWith BranchDto.Default None branch [| ReferenceType.Save |] [ ReferenceType.Save, save ] []

            Assert.That(reads, Is.Empty)
            Assert.That(projected.LatestSave, Is.EqualTo(save))
            Assert.That(projected.LatestCheckpoint, Is.EqualTo(unqueriedCheckpoint))
        }

    /// A Save, Checkpoint, and Commit the Branch still names, but whose References expired and were deleted, leave
    /// their slots empty after recomputation, so `/branch/get` stops advertising References that no longer exist. The
    /// durable Branch still names them too, as folding its Saved, Checkpointed, and Committed events does. With every
    /// typed slot empty and no Promotion, LatestReference and BasedOn fall back to the durable BasedOn (#1190).
    [<Test>]
    member _.RecomputationClearsTypedSlotsWhoseReferencesNoLongerExist() =
        task {
            let expiredSave = saveAt "b0b0b0b0-7300-4000-8000-b0b0b0b0b0b0" earlier

            let expiredCheckpoint =
                { persistedCommitAt (Guid.Parse("b1b1b1b1-7300-4000-8000-b1b1b1b1b1b1")) earlier with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = earlier
                }

            let expiredCommit = { persistedCommitAt (Guid.Parse("b2b2b2b2-7300-4000-8000-b2b2b2b2b2b2")) earlier with CreatedAt = earlier }

            let durableBase =
                { persistedCommitAt (Guid.Parse("b3b3b3b3-7300-4000-8000-b3b3b3b3b3b3")) earlier with
                    ReferenceType = ReferenceType.Promotion
                    CreatedAt = earlier
                }

            let branch =
                { owningBranch with
                    LatestSave = expiredSave
                    LatestCheckpoint = expiredCheckpoint
                    LatestCommit = expiredCommit
                    LatestReference = expiredSave
                    BasedOn = durableBase
                }

            let! projected, reads =
                projectWith
                    branch
                    None
                    branch
                    [|
                        ReferenceType.Promotion
                        ReferenceType.Commit
                        ReferenceType.Checkpoint
                        ReferenceType.Save
                    |]
                    []
                    []

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(ReferenceDto.Default), "LatestSave still names an expired Save.")
                Assert.That(projected.LatestCheckpoint, Is.EqualTo(ReferenceDto.Default), "LatestCheckpoint still names an expired Checkpoint.")
                Assert.That(projected.LatestCommit, Is.EqualTo(ReferenceDto.Default), "LatestCommit still names an expired Commit.")
                Assert.That(projected.LatestReference, Is.EqualTo(durableBase))
                Assert.That(projected.BasedOn, Is.EqualTo(durableBase))
                Assert.That(projected.LatestPromotion, Is.EqualTo(ReferenceDto.Default))
                Assert.That(projected.ShouldRecomputeLatestReferences, Is.False)

                Assert.That(
                    reads,
                    Is.EquivalentTo(
                        [
                            expiredSave.ReferenceId
                            expiredCheckpoint.ReferenceId
                            expiredCommit.ReferenceId
                        ]
                    )
                ))
        }

    /// While the query hasn't caught up with any typed Reference, a Save, Checkpoint, and Commit that still exist keep
    /// their slots, and LatestReference is the newest of them (#1186's behavior with #1190's clearing in place).
    [<Test>]
    member _.RecomputationKeepsLiveTypedSlotsWhileQueryLags() =
        task {
            let middle = Instant.FromUtc(2026, 7, 24, 12, 0, 30)
            let liveSave = saveAt "b4b4b4b4-7300-4000-8000-b4b4b4b4b4b4" later

            let liveCheckpoint =
                { persistedCommitAt (Guid.Parse("b5b5b5b5-7300-4000-8000-b5b5b5b5b5b5")) middle with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = middle
                }

            let liveCommit = { persistedCommitAt (Guid.Parse("b6b6b6b6-7300-4000-8000-b6b6b6b6b6b6")) earlier with CreatedAt = earlier }

            let branch = { owningBranch with LatestSave = liveSave; LatestCheckpoint = liveCheckpoint; LatestCommit = liveCommit }

            let! projected, _ =
                projectWith
                    owningBranch
                    None
                    branch
                    [|
                        ReferenceType.Commit
                        ReferenceType.Checkpoint
                        ReferenceType.Save
                    |]
                    []
                    [ liveSave; liveCheckpoint; liveCommit ]

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(liveSave))
                Assert.That(projected.LatestCheckpoint, Is.EqualTo(liveCheckpoint))
                Assert.That(projected.LatestCommit, Is.EqualTo(liveCommit))
                Assert.That(projected.LatestReference, Is.EqualTo(liveSave)))
        }

    /// Clearing expired typed slots leaves the Promotion rules alone: the projectable Promotion is LatestPromotion and
    /// BasedOn, and it becomes LatestReference when no typed Reference remains (#1190).
    [<Test>]
    member _.RecomputationClearingExpiredSlotsKeepsPromotionRules() =
        task {
            let expiredSave = saveAt "b7b7b7b7-7300-4000-8000-b7b7b7b7b7b7" earlier

            let durableBase =
                { persistedCommitAt (Guid.Parse("b8b8b8b8-7300-4000-8000-b8b8b8b8b8b8")) earlier with
                    ReferenceType = ReferenceType.Promotion
                    CreatedAt = earlier
                }

            let promotion =
                { persistedCommitAt (Guid.Parse("b9b9b9b9-7300-4000-8000-b9b9b9b9b9b9")) later with ReferenceType = ReferenceType.Promotion; CreatedAt = later }

            let branch = { owningBranch with LatestSave = expiredSave; LatestReference = expiredSave; BasedOn = durableBase }

            let! projected, _ =
                projectWith
                    branch
                    (Some promotion)
                    branch
                    [|
                        ReferenceType.Promotion
                        ReferenceType.Save
                    |]
                    [ ReferenceType.Promotion, promotion ]
                    []

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(ReferenceDto.Default))
                Assert.That(projected.LatestPromotion, Is.EqualTo(promotion))
                Assert.That(projected.BasedOn, Is.EqualTo(promotion))
                Assert.That(projected.LatestReference, Is.EqualTo(promotion)))
        }

    /// Saves, Checkpoints, and Commits made before their type was disabled still leave their slots once their
    /// References expire: the production type selector includes every typed slot the Branch names (#1190).
    [<Test>]
    member _.RecomputationClearsExpiredSlotsOfTypesDisabledAfterUse() =
        task {
            let expiredSave = saveAt "c0c0c0c0-7300-4000-8000-c0c0c0c0c0c0" earlier

            let expiredCheckpoint =
                { persistedCommitAt (Guid.Parse("c1c1c1c1-7300-4000-8000-c1c1c1c1c1c1")) earlier with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = earlier
                }

            let expiredCommit = { persistedCommitAt (Guid.Parse("c2c2c2c2-7300-4000-8000-c2c2c2c2c2c2")) earlier with CreatedAt = earlier }

            let durableBase =
                { persistedCommitAt (Guid.Parse("c3c3c3c3-7300-4000-8000-c3c3c3c3c3c3")) earlier with
                    ReferenceType = ReferenceType.Promotion
                    CreatedAt = earlier
                }

            let disable branchEventType branch =
                BranchDto.UpdateDto ({ Event = branchEventType; Metadata = EventMetadata.New "disable-after-use" GraceSystemUser }: BranchEvent) branch

            let branch =
                { owningBranch with
                    SaveEnabled = true
                    CheckpointEnabled = true
                    CommitEnabled = true
                    LatestSave = expiredSave
                    LatestCheckpoint = expiredCheckpoint
                    LatestCommit = expiredCommit
                    LatestReference = expiredSave
                    BasedOn = durableBase
                }
                |> disable (EnabledSave false)
                |> disable (EnabledCheckpoint false)
                |> disable (EnabledCommit false)

            let! projected, reads = projectWith branch None branch (projectionReconstructionReferenceTypes [] branch) [] []

            Assert.Multiple (fun () ->
                Assert.That(projected.LatestSave, Is.EqualTo(ReferenceDto.Default), "LatestSave still names an expired Save after Saves were disabled.")

                Assert.That(
                    projected.LatestCheckpoint,
                    Is.EqualTo(ReferenceDto.Default),
                    "LatestCheckpoint still names an expired Checkpoint after Checkpoints were disabled."
                )

                Assert.That(projected.LatestCommit, Is.EqualTo(ReferenceDto.Default), "LatestCommit still names an expired Commit after Commits were disabled.")
                Assert.That(projected.LatestReference, Is.EqualTo(durableBase))
                Assert.That(projected.BasedOn, Is.EqualTo(durableBase))
                Assert.That(BranchDto.IsValidPublicProjection projected, Is.True)

                Assert.That(
                    reads,
                    Is.EquivalentTo(
                        [
                            expiredSave.ReferenceId
                            expiredCheckpoint.ReferenceId
                            expiredCommit.ReferenceId
                        ]
                    )
                ))
        }

    /// Disabling a type never erases a Save, Checkpoint, or Commit that still exists (#1190). A disabled type whose slot
    /// is empty is read only when the Branch's durable history once enabled it; a type the history never enabled is
    /// left out of recomputation.
    [<Test>]
    member _.DisabledTypesKeepLiveSlotsAndSkipEmptyOnes() =
        task {
            let liveSave = saveAt "c4c4c4c4-7300-4000-8000-c4c4c4c4c4c4" later

            let liveCheckpoint =
                { persistedCommitAt (Guid.Parse("c5c5c5c5-7300-4000-8000-c5c5c5c5c5c5")) earlier with
                    ReferenceType = ReferenceType.Checkpoint
                    CreatedAt = earlier
                }

            let liveCommit = { persistedCommitAt (Guid.Parse("c6c6c6c6-7300-4000-8000-c6c6c6c6c6c6")) earlier with CreatedAt = earlier }

            let disabledWithLiveSlots = { owningBranch with LatestSave = liveSave; LatestCheckpoint = liveCheckpoint; LatestCommit = liveCommit }

            let! projected, _ =
                projectWith
                    disabledWithLiveSlots
                    None
                    disabledWithLiveSlots
                    (projectionReconstructionReferenceTypes [] disabledWithLiveSlots)
                    []
                    [ liveSave; liveCheckpoint; liveCommit ]

            let emptyDisabledTypes = projectionReconstructionReferenceTypes [] owningBranch

            let historyEvent branchEventType = ({ Event = branchEventType; Metadata = EventMetadata.New "enabled-then-disabled" GraceSystemUser }: BranchEvent)

            let enabledThenDisabled =
                [
                    historyEvent (EnabledSave true)
                    historyEvent (EnabledCheckpoint true)
                    historyEvent (EnabledCommit true)
                    historyEvent (EnabledSave false)
                    historyEvent (EnabledCheckpoint false)
                    historyEvent (EnabledCommit false)
                ]

            let onceEnabledTypes = projectionReconstructionReferenceTypes enabledThenDisabled owningBranch

            Assert.Multiple (fun () ->
                Assert.That(onceEnabledTypes, Does.Contain(ReferenceType.Save))
                Assert.That(onceEnabledTypes, Does.Contain(ReferenceType.Checkpoint))
                Assert.That(onceEnabledTypes, Does.Contain(ReferenceType.Commit))
                Assert.That(projected.LatestSave, Is.EqualTo(liveSave))
                Assert.That(projected.LatestCheckpoint, Is.EqualTo(liveCheckpoint))
                Assert.That(projected.LatestCommit, Is.EqualTo(liveCommit))
                Assert.That(emptyDisabledTypes, Does.Not.Contain(ReferenceType.Save))
                Assert.That(emptyDisabledTypes, Does.Not.Contain(ReferenceType.Checkpoint))
                Assert.That(emptyDisabledTypes, Does.Not.Contain(ReferenceType.Commit)))
        }

/// Proves Connect and missing-cursor boundaries are read from References, ordered by their creation time.
[<Parallelizable(ParallelScope.All)>]
type ReferenceMaterializationBoundarySelectionTests() =
    let repositoryId = Guid.Parse("11111111-8020-4000-8000-111111111111")
    let branchId = Guid.Parse("22222222-8020-4000-8000-222222222222")
    let otherBranchId = Guid.Parse("99999999-8020-4000-8000-999999999999")

    /// Builds a live Reference on the test branch created at the given second, with a distinct root.
    let reference seconds referenceType =
        { ReferenceDto.Default with
            ReferenceId = Guid.NewGuid()
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = Guid.NewGuid()
            Sha256Hash = Sha256Hash $"sha-{seconds}"
            Blake3Hash = Blake3Hash $"blake3-{seconds}"
            ReferenceType = referenceType
            CreatedAt = Instant.FromUnixTimeSeconds(seconds)
        }

    /// The cursor that names a Reference's creation time.
    let cursorOf (referenceDto: ReferenceDto) = Grace.Server.Branch.referenceEventCursor referenceDto.CreatedAt

    let select parameters selected latestPromotion newestRebase =
        Grace.Server.Branch.trySelectReferenceMaterializationBoundary repositoryId branchId parameters selected latestPromotion newestRebase

    /// Serves newest-first Promotion pages the way the paged Promotion query does, counting each page read.
    let promotionPages (pageReads: int ref) (pages: ReferenceDto array list) : Grace.Actors.Services.ReferencePageSource =
        let remaining = Queue<ReferenceDto array>(pages)

        {
            HasMoreResults = fun () -> remaining.Count > 0
            ReadNextAsync =
                fun () ->
                    pageReads.Value <- pageReads.Value + 1
                    Task.FromResult(remaining.Dequeue())
        }

    /// Splits newest-first Promotions into pages of the size the paged Promotion query reads.
    let inPromotionPages (newestFirst: ReferenceDto array) =
        newestFirst
        |> Array.chunkBySize Grace.Actors.Services.promotionPageSize
        |> Array.toList

    /// Runs the explicit Promotion selector over newest-first pages, counting page reads and PromotionSet reads.
    let selectPromotionType (newestFirst: ReferenceDto array) (outcome: PromotionSetId -> Grace.Types.PromotionSet.PromotionSetStatus * ReferenceId option) =
        task {
            let pageReads = ref 0
            let promotionSetReads = ref 0

            let readPromotionSetOutcome promotionSetId =
                promotionSetReads.Value <- promotionSetReads.Value + 1
                Task.FromResult(outcome promotionSetId)

            let! latest = Grace.Actors.Branch.findLatestProjectablePromotionIn readPromotionSetOutcome (promotionPages pageReads (inPromotionPages newestFirst))

            let parameters = GetReferenceMaterializationBoundaryParameters()
            parameters.ReferenceType <- "Promotion"

            return select parameters (latest |> Option.toArray) ReferenceDto.Default None, pageReads.Value, promotionSetReads.Value
        }

    /// A PromotionSet's step Promotions, newest first, created one second apart after the given second. Every step links
    /// to the set; only the newest, the last step, names the set as terminal.
    let promotionSetSteps (promotionSetId: PromotionSetId) (afterSecond: int64) (count: int) =
        [|
            for step in count .. -1 .. 1 do
                let links =
                    if step = count then
                        [
                            ReferenceLinkType.IncludedInPromotionSet promotionSetId
                            ReferenceLinkType.PromotionSetTerminal promotionSetId
                        ]
                    else
                        [
                            ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        ]

                { reference (afterSecond + int64 step) ReferenceType.Promotion with Links = links }
        |]

    /// Resolves a missing cursor with the given root matches, Branch slots and latest Reference.
    let resolve (root: ReferenceDto) rootMatches slots latestReference =
        let parameters = ResolveReferenceEventBoundaryParameters()
        parameters.DirectoryVersionId <- root.DirectoryId
        parameters.Sha256Hash <- root.Sha256Hash
        parameters.Blake3Hash <- root.Blake3Hash
        Grace.Server.Branch.tryResolveReferenceEventBoundary repositoryId branchId parameters rootMatches slots latestReference

    /// The newest Reference of the requested type wins, and its creation time is the cursor.
    [<Test>]
    member _.ReferenceTypeSelectionUsesNewestCreatedAt() =
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.ReferenceType <- "Save"
        let older = reference 100L ReferenceType.Save
        let newer = reference 200L ReferenceType.Save

        let result = select parameters [ newer; older ] ReferenceDto.Default None

        Assert.That(result.Value.DirectoryId, Is.EqualTo(newer.DirectoryId))
        Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf newer))

    /// A PromotionSet wrote its intermediate step's Promotion and its terminal step's Promotion, then failed before it
    /// recorded Applied. Neither step is offered for materialization: the explicit Promotion selector falls back
    /// to the older ordinary Promotion, and selecting either step by ID or by root finds no boundary. Once a set has
    /// succeeded and recorded its terminal output, that output is selected.
    [<Test>]
    member _.UnfinishedPromotionSetStepsAreNeverMaterialized() =
        task {
            let promotionSetId = Guid.Parse("77777777-8020-4000-8000-777777777777")
            let ordinary = reference 100L ReferenceType.Promotion

            let intermediate =
                { reference 200L ReferenceType.Promotion with
                    Links =
                        [
                            ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        ]
                }

            let terminal =
                { reference 300L ReferenceType.Promotion with
                    Links =
                        [
                            ReferenceLinkType.IncludedInPromotionSet promotionSetId
                            ReferenceLinkType.PromotionSetTerminal promotionSetId
                        ]
                }

            let failedSet (_: PromotionSetId) = Task.FromResult(Grace.Types.PromotionSet.PromotionSetStatus.Failed, None)

            let succeededSet (_: PromotionSetId) = Task.FromResult(Grace.Types.PromotionSet.PromotionSetStatus.Succeeded, Some terminal.ReferenceId)

            let materialize readPromotionSetOutcome (parameters: GetReferenceMaterializationBoundaryParameters) candidates =
                task {
                    let! kept =
                        if parameters.ReferenceType = "Promotion" then
                            task {
                                let! latest =
                                    Grace.Actors.Branch.findLatestProjectablePromotionIn readPromotionSetOutcome (promotionPages (ref 0) [ candidates ])

                                return latest |> Option.toArray
                            }
                        else
                            Grace.Server.Branch.keepMaterializableSelection readPromotionSetOutcome candidates

                    return select parameters kept ReferenceDto.Default None
                }

            let byType () =
                let parameters = GetReferenceMaterializationBoundaryParameters()
                parameters.ReferenceType <- "Promotion"
                parameters

            let byId (referenceDto: ReferenceDto) =
                let parameters = GetReferenceMaterializationBoundaryParameters()
                parameters.ReferenceId <- string referenceDto.ReferenceId
                parameters

            let byRoot (referenceDto: ReferenceDto) =
                let parameters = GetReferenceMaterializationBoundaryParameters()
                parameters.DirectoryVersionId <- referenceDto.DirectoryId
                parameters

            let newestFirst = [| terminal; intermediate; ordinary |]

            let! typed = materialize failedSet (byType ()) newestFirst
            let! intermediateById = materialize failedSet (byId intermediate) [| intermediate |]
            let! terminalById = materialize failedSet (byId terminal) [| terminal |]
            let! intermediateByRoot = materialize failedSet (byRoot intermediate) [| intermediate |]
            let! terminalByRoot = materialize failedSet (byRoot terminal) [| terminal |]
            let! succeeded = materialize succeededSet (byType ()) newestFirst

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        typed
                        |> Option.map (fun boundary -> boundary.DirectoryId),
                        Is.EqualTo(Some ordinary.DirectoryId)
                    )

                    Assert.That(intermediateById, Is.EqualTo(None))
                    Assert.That(terminalById, Is.EqualTo(None))
                    Assert.That(intermediateByRoot, Is.EqualTo(None))
                    Assert.That(terminalByRoot, Is.EqualTo(None))

                    Assert.That(
                        succeeded
                        |> Option.map (fun boundary -> boundary.DirectoryId),
                        Is.EqualTo(Some terminal.DirectoryId)
                    ))
            )
        }

    /// A PromotionSet wrote 500 step Promotions and then failed. Its steps fill more than the first page, so the explicit
    /// Promotion selector keeps paging until it reaches the older ordinary Promotion, reading the failed set once, for its
    /// terminal-linked step.
    [<Test>]
    member _.FailedLargePromotionSetDoesNotHideAnOlderOrdinaryPromotion() =
        task {
            let failedSetId = Guid.Parse("77777777-8020-4000-8000-777777777701")
            let ordinary = reference 100L ReferenceType.Promotion
            let newestFirst = Array.append (promotionSetSteps failedSetId 100L 500) [| ordinary |]

            let! boundary, pageReads, promotionSetReads = selectPromotionType newestFirst (fun _ -> Grace.Types.PromotionSet.PromotionSetStatus.Failed, None)

            Assert.That(newestFirst.Length, Is.GreaterThan(Grace.Actors.Services.promotionPageSize), "The failed set's steps fill the first page.")

            Assert.That(
                boundary
                |> Option.map (fun boundary -> boundary.DirectoryId),
                Is.EqualTo(Some ordinary.DirectoryId)
            )

            Assert.That(boundary.Value.EventCursor, Is.EqualTo(cursorOf ordinary))
            Assert.That(pageReads, Is.EqualTo(6), "501 Promotions at 100 per page: the ordinary Promotion is on page 6.")
            Assert.That(promotionSetReads, Is.EqualTo(1), "Only the terminal-linked step needs its PromotionSet read.")
        }

    /// On a branch with only ordinary Promotions, the explicit Promotion selector reads one page and no PromotionSet, however
    /// many pages the branch's Promotion history fills.
    [<Test>]
    member _.OrdinaryPromotionSelectionReadsOnePageAndNoPromotionSet() =
        task {
            let newestFirst =
                [|
                    for count in 0L .. 249L -> reference (250L - count) ReferenceType.Promotion
                |]

            let! boundary, pageReads, promotionSetReads = selectPromotionType newestFirst (fun _ -> failwith "Ordinary Promotions belong to no PromotionSet.")

            Assert.That(
                boundary
                |> Option.map (fun boundary -> boundary.DirectoryId),
                Is.EqualTo(Some newestFirst[0].DirectoryId)
            )

            Assert.That(pageReads, Is.EqualTo(1))
            Assert.That(promotionSetReads, Is.EqualTo(0))
        }

    /// A PromotionSet succeeded and recorded its terminal step. The explicit Promotion selector offers that step after one
    /// page and one PromotionSet read, and never an intermediate step.
    [<Test>]
    member _.SucceededTerminalPromotionSelectionReadsOnePageAndOnePromotionSet() =
        task {
            let succeededSetId = Guid.Parse("77777777-8020-4000-8000-777777777702")
            let steps = promotionSetSteps succeededSetId 150L 5
            let terminal = steps[0]

            let ordinaryHistory =
                [|
                    for count in 0L .. 149L -> reference (150L - count) ReferenceType.Promotion
                |]

            let! boundary, pageReads, promotionSetReads =
                selectPromotionType (Array.append steps ordinaryHistory) (fun _ ->
                    Grace.Types.PromotionSet.PromotionSetStatus.Succeeded, Some terminal.ReferenceId)

            Assert.That(
                boundary
                |> Option.map (fun boundary -> boundary.DirectoryId),
                Is.EqualTo(Some terminal.DirectoryId)
            )

            Assert.That(pageReads, Is.EqualTo(1))
            Assert.That(promotionSetReads, Is.EqualTo(1))
        }

    /// A root that no live Reference on this branch carries has no boundary.
    [<Test>]
    member _.UnknownDirectorySelectionHasNoBoundary() =
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.DirectoryVersionId <- Guid.Parse("66666666-8020-4000-8000-666666666666")

        let result = select parameters [ reference 100L ReferenceType.Commit ] ReferenceDto.Default None

        Assert.That(result, Is.EqualTo(None))

    /// Selection by root takes the newest live Reference with that root; a deleted one can't supply a boundary.
    [<Test>]
    member _.DirectorySelectionUsesNewestLiveReferenceWithRoot() =
        let older = reference 100L ReferenceType.Save
        let newer = { reference 200L ReferenceType.Commit with DirectoryId = older.DirectoryId }
        let deletedNewest = { reference 300L ReferenceType.Save with DirectoryId = older.DirectoryId; DeletedAt = Some(Instant.FromUnixTimeSeconds 400L) }
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.DirectoryVersionId <- older.DirectoryId

        let result = select parameters [ deletedNewest; older; newer ] ReferenceDto.Default None

        Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf newer))

    /// The default boundary is the later of the branch's latest Promotion and its newest Rebase, with its own cursor. On
    /// equal creation times the Promotion wins. With only one of them, that one; with neither, none.
    [<Test>]
    member _.DefaultSelectionUsesTheLaterOfPromotionAndRebase() =
        let parameters = GetReferenceMaterializationBoundaryParameters()
        let olderPromotion = reference 100L ReferenceType.Promotion
        let rebase = reference 200L ReferenceType.Rebase
        let newerPromotion = reference 300L ReferenceType.Promotion
        let tiedPromotion = reference 200L ReferenceType.Promotion

        let selected latestPromotion newestRebase =
            select parameters [] latestPromotion newestRebase
            |> Option.map (fun boundary -> boundary.DirectoryId, boundary.EventCursor)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(selected olderPromotion (Some rebase), Is.EqualTo(Some(rebase.DirectoryId, cursorOf rebase)), "A newer Rebase wins.")

                Assert.That(
                    selected newerPromotion (Some rebase),
                    Is.EqualTo(Some(newerPromotion.DirectoryId, cursorOf newerPromotion)),
                    "A newer Promotion wins."
                )

                Assert.That(
                    selected tiedPromotion (Some rebase),
                    Is.EqualTo(Some(tiedPromotion.DirectoryId, cursorOf tiedPromotion)),
                    "A tie goes to the Promotion."
                )

                Assert.That(selected olderPromotion None, Is.EqualTo(Some(olderPromotion.DirectoryId, cursorOf olderPromotion)), "Only a Promotion.")
                Assert.That(selected ReferenceDto.Default (Some rebase), Is.EqualTo(Some(rebase.DirectoryId, cursorOf rebase)), "Only a Rebase.")
                Assert.That(selected ReferenceDto.Default None, Is.EqualTo(None), "Neither."))
        )

    /// The explicit selectors ignore the default's Promotion and Rebase inputs: a Promotion type selection keeps the
    /// selected Promotion even when a newer Rebase is supplied.
    [<Test>]
    member _.ExplicitSelectionIgnoresTheDefaultPrecedence() =
        let promotion = reference 100L ReferenceType.Promotion
        let rebase = reference 200L ReferenceType.Rebase
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.ReferenceType <- "Promotion"

        let result = select parameters [ promotion ] promotion (Some rebase)

        Assert.That(result.Value.DirectoryId, Is.EqualTo(promotion.DirectoryId))
        Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf promotion))

    /// A Reference on this branch selected by ID supplies its own root and cursor.
    [<Test>]
    member _.ReferenceIdOnThisBranchSuppliesItsOwnCursor() =
        let save = reference 100L ReferenceType.Save
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.ReferenceId <- $"{save.ReferenceId}"

        let result = select parameters [ save ] ReferenceDto.Default None

        Assert.That(result.Value.DirectoryId, Is.EqualTo(save.DirectoryId))
        Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf save))

    /// A Reference on another branch is accepted only as the base this branch's newest Rebase names, and the Rebase
    /// supplies the cursor.
    [<Test>]
    member _.ReferenceIdOnAnotherBranchNeedsTheNewestRebaseToNameIt() =
        let parentPromotion = { reference 100L ReferenceType.Promotion with BranchId = otherBranchId }
        let parameters = GetReferenceMaterializationBoundaryParameters()
        parameters.ReferenceId <- $"{parentPromotion.ReferenceId}"

        let rebaseOnto basedOn =
            { reference 200L ReferenceType.Rebase with DirectoryId = parentPromotion.DirectoryId; Links = [ ReferenceLinkType.BasedOn basedOn ] }

        let named = rebaseOnto parentPromotion.ReferenceId
        let accepted = select parameters [ parentPromotion ] ReferenceDto.Default (Some named)
        let otherBase = select parameters [ parentPromotion ] ReferenceDto.Default (Some(rebaseOnto (Guid.NewGuid())))
        let noRebase = select parameters [ parentPromotion ] ReferenceDto.Default None

        Assert.That(accepted.Value.DirectoryId, Is.EqualTo(parentPromotion.DirectoryId))
        Assert.That(accepted.Value.BranchId, Is.EqualTo(branchId))
        Assert.That(accepted.Value.EventCursor, Is.EqualTo(cursorOf named))
        Assert.That(otherBase, Is.EqualTo(None))
        Assert.That(noRebase, Is.EqualTo(None))

    /// A stale Reference cache cannot override the durable DirectoryVersion hashes in the Connect materialization boundary.
    [<Test>]
    member _.MaterializationBoundaryUsesCanonicalDurableDirectoryVersionHashes() =
        let selected = reference 800L ReferenceType.Promotion

        let staleBoundary = select (GetReferenceMaterializationBoundaryParameters()) [] selected None

        let canonicalDirectoryVersion =
            DirectoryVersion.CreateWithHashes
                selected.DirectoryId
                (Guid.Parse("33333333-8020-4000-8000-333333333333"))
                (Guid.Parse("44444444-8020-4000-8000-444444444444"))
                repositoryId
                RootDirectoryPath
                (Sha256Hash "canonical-sha256")
                (Blake3Hash "canonical-blake3")
                (List<DirectoryVersionId>())
                (List<FileVersion>())
                0L

        let result =
            staleBoundary
            |> Option.bind (fun boundary -> Grace.Server.Branch.tryCreateCanonicalReferenceMaterializationBoundary boundary canonicalDirectoryVersion)

        Assert.That(result.IsSome, Is.True)
        Assert.That(staleBoundary.Value.Sha256Hash, Is.Not.EqualTo(canonicalDirectoryVersion.Sha256Hash))
        Assert.That(staleBoundary.Value.Blake3Hash, Is.Not.EqualTo(canonicalDirectoryVersion.Blake3Hash))
        Assert.That(result.Value.RepositoryId, Is.EqualTo(repositoryId))
        Assert.That(result.Value.BranchId, Is.EqualTo(branchId))
        Assert.That(result.Value.DirectoryId, Is.EqualTo(canonicalDirectoryVersion.DirectoryVersionId))
        Assert.That(result.Value.Sha256Hash, Is.EqualTo(canonicalDirectoryVersion.Sha256Hash))
        Assert.That(result.Value.Blake3Hash, Is.EqualTo(canonicalDirectoryVersion.Blake3Hash))
        Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf selected))

    /// A boundary cannot be returned when the durable DirectoryVersion violates the selected root contract.
    [<Test>]
    member _.MaterializationBoundaryRejectsInvalidDurableDirectoryVersion() =
        let selected = reference 900L ReferenceType.Promotion

        let selectedBoundary = select (GetReferenceMaterializationBoundaryParameters()) [] selected None

        let invalidCases =
            [|
                "mismatched directory identity", (fun (directoryVersion: DirectoryVersion) -> directoryVersion.DirectoryVersionId <- Guid.NewGuid())
                "mismatched repository", (fun directoryVersion -> directoryVersion.RepositoryId <- Guid.NewGuid())
                "empty directory identity", (fun directoryVersion -> directoryVersion.DirectoryVersionId <- DirectoryVersionId.Empty)
                "non-root path", (fun directoryVersion -> directoryVersion.RelativePath <- "src")
                "empty SHA-256", (fun directoryVersion -> directoryVersion.Sha256Hash <- Sha256Hash String.Empty)
                "empty BLAKE3", (fun directoryVersion -> directoryVersion.Blake3Hash <- Blake3Hash String.Empty)
            |]

        for caseName, invalidate in invalidCases do
            let directoryVersion =
                DirectoryVersion.CreateWithHashes
                    selected.DirectoryId
                    (Guid.Parse("33333333-8020-4000-8000-333333333333"))
                    (Guid.Parse("44444444-8020-4000-8000-444444444444"))
                    repositoryId
                    RootDirectoryPath
                    (Sha256Hash "durable-sha256")
                    (Blake3Hash "durable-blake3")
                    (List<DirectoryVersionId>())
                    (List<FileVersion>())
                    0L

            invalidate directoryVersion

            let result =
                selectedBoundary
                |> Option.bind (fun boundary -> Grace.Server.Branch.tryCreateCanonicalReferenceMaterializationBoundary boundary directoryVersion)

            Assert.That(result, Is.EqualTo(None), caseName)


    /// The newest eligible Reference with exactly the local root supplies the cursor.
    [<Test>]
    member _.MissingCursorResolutionUsesNewestExactEligibleRoot() =
        let matching = reference 300L ReferenceType.Save
        let laterDuplicate = { matching with ReferenceId = Guid.NewGuid(); CreatedAt = Instant.FromUnixTimeSeconds 400L }
        let latest = reference 500L ReferenceType.Save

        let result = resolve matching [ matching; laterDuplicate ] [] latest

        Assert.That(result.Value.DirectoryId, Is.EqualTo(matching.DirectoryId))
        Assert.That(result.Value.Sha256Hash, Is.EqualTo(matching.Sha256Hash))
        Assert.That(result.Value.Blake3Hash, Is.EqualTo(matching.Blake3Hash))
        Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf laterDuplicate))

    /// A Branch slot matches the local root when the query hasn't caught up on it yet.
    [<Test>]
    member _.MissingCursorResolutionMatchesABranchSlotTheQueryMissed() =
        let justSaved = reference 300L ReferenceType.Save
        let result = resolve justSaved [] [ justSaved ] justSaved
        Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf justSaved))

    /// An exact root carried only by an ineligible Reference, a deleted one, or one on another branch, and an unmatched
    /// root, all take the Branch's latest Reference: the client is treated as caught up.
    [<Test>]
    member _.MissingCursorResolutionUsesLatestReferenceWithoutAnExactEligibleMatch() =
        let latest = reference 900L ReferenceType.Save

        let cases =
            [
                "Tag", reference 200L ReferenceType.Tag
                "Promotion", reference 200L ReferenceType.Promotion
                "Rebase", reference 200L ReferenceType.Rebase
                "deleted Save", { reference 200L ReferenceType.Save with DeletedAt = Some(Instant.FromUnixTimeSeconds 300L) }
                "Save on another branch", { reference 200L ReferenceType.Save with BranchId = otherBranchId }
            ]

        for caseName, root in cases do
            let result = resolve root [ root ] [] latest
            Assert.That(result.Value.EventCursor, Is.EqualTo(cursorOf latest), caseName)

        let unmatched = resolve (reference 700L ReferenceType.Save) [] [] latest
        Assert.That(unmatched.Value.EventCursor, Is.EqualTo(cursorOf latest))

    /// A branch with no Reference at all can't invent a cursor.
    [<Test>]
    member _.MissingCursorResolutionWithoutAnyReferenceIsUnresolved() =
        let root = reference 200L ReferenceType.Save
        Assert.That(resolve root [ root ] [] ReferenceDto.Default, Is.EqualTo(None))

/// Proves Watch replay reads References from a query that may lag, merged with the Branch's latest slots.
[<Parallelizable(ParallelScope.All)>]
type ReferenceEventReplayTests() =
    let repositoryId = Guid.Parse("11111111-8030-4000-8000-111111111111")
    let branchId = Guid.Parse("22222222-8030-4000-8000-222222222222")
    let start = Instant.FromUtc(2026, 12, 4, 10, 0)

    /// Builds a Reference on the test branch created `milliseconds` after the start of the test history.
    let referenceAt (milliseconds: int64) referenceType =
        { ReferenceDto.Default with
            ReferenceId = Guid.NewGuid()
            OwnerId = Guid.Parse("33333333-8030-4000-8000-333333333333")
            OrganizationId = Guid.Parse("44444444-8030-4000-8000-444444444444")
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = Guid.NewGuid()
            Sha256Hash = Sha256Hash $"sha-{milliseconds}"
            Blake3Hash = Blake3Hash $"blake3-{milliseconds}"
            ReferenceType = referenceType
            ReferenceText = ReferenceText $"reference-{milliseconds}"
            CreatedAt = start.Plus(Duration.FromMilliseconds milliseconds)
        }

    let cursorAt (milliseconds: int64) = Grace.Server.Branch.referenceEventCursor (start.Plus(Duration.FromMilliseconds milliseconds))

    /// The CorrelationId the query reads from a Reference's Created event metadata.
    let createdCorrelationId (referenceDto: ReferenceDto) = $"created-{referenceDto.ReferenceId}"

    /// Pairs each queried Reference with its Created event's CorrelationId, as the replay query returns it.
    let asQueried (references: ReferenceDto seq) =
        references
        |> Seq.map (fun referenceDto -> referenceDto, createdCorrelationId referenceDto)

    let replay cursor (queried: ReferenceDto seq) slots =
        Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId branchId cursor (asQueried queried) slots

    let replayedIds result =
        match result with
        | Ok (replay: ReferenceReplayDto) ->
            replay.Events
            |> Array.map (fun replayEvent -> replayEvent.Reference.ReferenceId)
        | Error failure ->
            Assert.Fail($"Expected replay success, got {failure}.")
            Array.empty

    /// Each replayed Reference carries the CorrelationId of the request that created it, read from its Created event's
    /// metadata in the same query rows; a Reference only a Branch slot supplies has none.
    [<Test>]
    member _.ReplayedReferencesCarryTheirCreatedCorrelationId() =
        let save = referenceAt 1200L ReferenceType.Save
        let commit = referenceAt 1400L ReferenceType.Commit
        let slotOnlyCheckpoint = referenceAt 1600L ReferenceType.Checkpoint

        match replay (cursorAt 1000L) [ commit; save ] [ save; slotOnlyCheckpoint ] with
        | Ok replayed ->
            Assert.That(
                replayed.Events
                |> Array.map (fun replayEvent -> replayEvent.Reference.ReferenceId, replayEvent.Reference.CorrelationId),
                Is.EqualTo(
                    [|
                        save.ReferenceId, createdCorrelationId save
                        commit.ReferenceId, createdCorrelationId commit
                        slotOnlyCheckpoint.ReferenceId, String.Empty
                    |]
                )
            )
        | Error failure -> Assert.Fail($"Expected replay success, got {failure}.")

    /// Eligible References created after the cursor replay oldest first; ineligible types and older ones don't.
    [<Test>]
    member _.EligibleReferencesReplayInCreationOrderAfterTheCursor() =
        let beforeCursor = referenceAt 100L ReferenceType.Save
        let tag = referenceAt 1100L ReferenceType.Tag
        let save = referenceAt 1200L ReferenceType.Save
        let promotion = referenceAt 1300L ReferenceType.Promotion
        let commit = referenceAt 1400L ReferenceType.Commit
        let checkpoint = referenceAt 2500L ReferenceType.Checkpoint

        let result =
            replay
                (cursorAt 1000L)
                [
                    checkpoint
                    promotion
                    commit
                    tag
                    save
                    beforeCursor
                ]
                []

        Assert.That(
            replayedIds result,
            Is.EqualTo(
                [|
                    save.ReferenceId
                    commit.ReferenceId
                    checkpoint.ReferenceId
                |]
            )
        )

        match result with
        | Ok replay ->
            Assert.That(replay.Events[0].EventCursor, Is.EqualTo(cursorAt 1200L))
            Assert.That(replay.Events[0].Reference.DirectoryId, Is.EqualTo(save.DirectoryId))
            Assert.That(replay.Events[0].Reference.ReferenceType, Is.EqualTo(ReferenceType.Save))
            Assert.That(replay.ScannedThroughCursor, Is.EqualTo(cursorAt 2500L))
        | Error _ -> ()

    /// A logically deleted Reference between the cursor and the newest one is left out, and the later ones still replay,
    /// even when a Branch slot still holds a copy from before the deletion.
    [<Test>]
    member _.LogicallyDeletedReferenceBetweenCursorAndNewestIsLeftOut() =
        let first = referenceAt 1000L ReferenceType.Save
        let deleted = referenceAt 2000L ReferenceType.Commit
        let deletedAsQueried = { deleted with DeletedAt = Some(start.Plus(Duration.FromSeconds 5L)) }
        let newest = referenceAt 3000L ReferenceType.Save

        let result = replay (cursorAt 0L) [ first; deletedAsQueried; newest ] [ newest; deleted ]

        Assert.That(
            replayedIds result,
            Is.EqualTo(
                [|
                    first.ReferenceId
                    newest.ReferenceId
                |]
            )
        )

    /// A Branch slot supplies the newest Reference when the query hasn't caught up on it yet.
    [<Test>]
    member _.BranchSlotFillsALaggingQuery() =
        let older = referenceAt 1000L ReferenceType.Save
        let newest = referenceAt 2000L ReferenceType.Save

        let result = replay (cursorAt 0L) [ older ] [ newest ]

        Assert.That(
            replayedIds result,
            Is.EqualTo(
                [|
                    older.ReferenceId
                    newest.ReferenceId
                |]
            )
        )

    /// Nothing after the cursor keeps the input cursor, so a client's cursor never moves back; a cursor newer than every
    /// Reference is valid and returns nothing.
    [<Test>]
    member _.EmptyIntervalKeepsTheInputCursor() =
        let save = referenceAt 1000L ReferenceType.Save

        for cursor in [ cursorAt 1000L; cursorAt 999_000L ] do
            match replay cursor [ save ] [ save ] with
            | Ok replay ->
                Assert.That(replay.Events, Is.Empty)
                Assert.That(replay.ScannedThroughCursor, Is.EqualTo(cursor))
            | Error failure -> Assert.Fail($"Expected replay success, got {failure}.")

    /// Stored timestamps drop trailing zeros, so string order inside one second differs from time order: `…:00Z` sorts
    /// after `…:00.1Z`. Replay sorts on the parsed time, and the query's lower bound covers the cursor's whole second.
    [<Test>]
    member _.SameSecondReferencesSortOnParsedTime() =
        let onTheSecond = referenceAt 60_000L ReferenceType.Save
        let tenthAfter = referenceAt 60_100L ReferenceType.Commit
        let onTheSecondText = NodaTime.Text.InstantPattern.ExtendedIso.Format onTheSecond.CreatedAt
        let tenthAfterText = NodaTime.Text.InstantPattern.ExtendedIso.Format tenthAfter.CreatedAt

        Assert.That(String.CompareOrdinal(onTheSecondText, tenthAfterText), Is.GreaterThan(0), "String order inverts time order here.")

        let result = replay (cursorAt 59_000L) [ tenthAfter; onTheSecond ] []

        Assert.That(
            replayedIds result,
            Is.EqualTo(
                [|
                    onTheSecond.ReferenceId
                    tenthAfter.ReferenceId
                |]
            )
        )

        let lowerBound = Grace.Server.Branch.referenceReplayQueryLowerBound tenthAfter.CreatedAt
        Assert.That(String.CompareOrdinal(onTheSecondText, lowerBound), Is.GreaterThanOrEqualTo(0))
        Assert.That(String.CompareOrdinal(tenthAfterText, lowerBound), Is.GreaterThanOrEqualTo(0))

    /// Cursor syntax and version are rejected without a partial replay; Branch-event-list cursors aren't translated.
    [<TestCase("not-a-cursor", ReferenceReplayCursorFailure.Malformed)>]
    [<TestCase("reference-v1:not-a-time", ReferenceReplayCursorFailure.Malformed)>]
    [<TestCase("reference-v2:2026-12-04T10:00:00Z", ReferenceReplayCursorFailure.UnsupportedVersion)>]
    [<TestCase("branch-event-v1:0", ReferenceReplayCursorFailure.UnsupportedVersion)>]
    member _.InvalidCursorIsTyped(cursor, expectedFailure: int) =
        match replay cursor [ referenceAt 1000L ReferenceType.Save ] [] with
        | Ok _ -> Assert.Fail("Expected cursor rejection.")
        | Error failure -> Assert.That(failure, Is.EqualTo(enum<ReferenceReplayCursorFailure> expectedFailure))

    /// Cursor scope is validated separately from its opaque position token.
    [<Test>]
    member _.CrossScopeCursorIsTyped() =
        let save = [ referenceAt 1000L ReferenceType.Save ]

        let crossRepository =
            Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId (Guid.NewGuid()) branchId (cursorAt 0L) (asQueried save) []

        let crossBranch =
            Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId (Guid.NewGuid()) (cursorAt 0L) (asQueried save) []

        match crossRepository with
        | Ok _ -> Assert.Fail("Expected repository-scoped cursor rejection.")
        | Error failure -> Assert.That(failure, Is.EqualTo(ReferenceReplayCursorFailure.RepositoryMismatch))

        match crossBranch with
        | Ok _ -> Assert.Fail("Expected branch-scoped cursor rejection.")
        | Error failure -> Assert.That(failure, Is.EqualTo(ReferenceReplayCursorFailure.BranchMismatch))

    /// For any serial history, any lagging prefix the query returns, and replays at any point, a client that applies
    /// what replay returns ends on the newest eligible root and its cursor never moves back. The Branch's latest slots
    /// are current, as they are in the activation that created the References (see the #1197 witness).
    [<Test>]
    member _.ReplayAtAnyPointWithALaggingQueryEndsOnTheNewestRoot() =
        let kinds =
            [|
                ReferenceType.Save
                ReferenceType.Commit
                ReferenceType.Checkpoint
                ReferenceType.Promotion
                ReferenceType.Tag
            |]

        let eligible referenceType =
            referenceType = ReferenceType.Save
            || referenceType = ReferenceType.Commit
            || referenceType = ReferenceType.Checkpoint

        let parseCursor cursor =
            match Grace.Server.Branch.tryParseReferenceEventCursor cursor with
            | Ok instant -> instant
            | Error failure -> failwith $"Replay returned an unparseable cursor {cursor}: {failure}"

        let property (kindCodes: byte list) (replayPoints: (byte * byte) list) (finalLag: byte) =
            // Serial creation: 350 ms apart, so some References share a second and some timestamps end in whole seconds.
            let history =
                kindCodes
                |> List.mapi (fun index code -> referenceAt (int64 index * 350L) kinds[int code % kinds.Length])
                |> List.toArray

            let slotsAfter count =
                history
                |> Array.truncate count
                |> Array.filter (fun referenceDto -> eligible referenceDto.ReferenceType)
                |> Array.groupBy (fun referenceDto -> referenceDto.ReferenceType)
                |> Array.map (fun (_, references) ->
                    references
                    |> Array.maxBy (fun referenceDto -> referenceDto.CreatedAt))

            let mutable cursor = cursorAt -1000L
            let mutable applied: ReferenceDto list = []
            let mutable ok = true

            let replayAt created lag =
                let queried =
                    history
                    |> Array.truncate (created - (lag % (created + 1)))

                match replay cursor queried (slotsAfter created) with
                | Error _ -> ok <- false
                | Ok result ->
                    if parseCursor result.ScannedThroughCursor < parseCursor cursor then ok <- false

                    for replayEvent in result.Events do
                        let referenceDto =
                            history
                            |> Array.find (fun candidate -> candidate.ReferenceId = replayEvent.Reference.ReferenceId)

                        match applied with
                        | last :: _ when referenceDto.CreatedAt <= last.CreatedAt -> ok <- false
                        | _ -> ()

                        applied <- referenceDto :: applied

                    cursor <- result.ScannedThroughCursor

            replayPoints
            |> List.map (fun (point, lag) -> int point % (history.Length + 1), int lag)
            |> List.sortBy fst
            |> List.iter (fun (created, lag) -> replayAt created lag)

            replayAt history.Length (int finalLag)

            let newestEligible =
                history
                |> Array.filter (fun referenceDto -> eligible referenceDto.ReferenceType)
                |> Array.tryLast

            let endsOnNewest =
                match newestEligible, applied with
                | None, [] -> true
                | Some newest, last :: _ -> last.ReferenceId = newest.ReferenceId
                | _ -> false

            ok && endsOnNewest

        FsCheck.Check.One(FsCheck.Config.QuickThrowOnFailure.WithMaxTest(1000), property)

/// Wraps Library test storage so a proof can fail every write of one record type, as a crash or a lost storage call
/// would at that step of a Library turn, and can count the storage reads and writes a call makes.
type private FailingLibraryStorage(inner: IGrainStorage) =
    member val FailWritesOf: string option = None with get, set

    /// Every storage read and write since the log was last cleared, as "read <record type>" or "write <record type>".
    member val Calls = List<string>()

    interface IGrainStorage with
        member this.ReadStateAsync<'T>(grainType, grainId, state: Orleans.IGrainState<'T>) =
            this.Calls.Add $"read {grainType}"
            inner.ReadStateAsync(grainType, grainId, state)

        member this.WriteStateAsync<'T>(grainType, grainId, state: Orleans.IGrainState<'T>) =
            this.Calls.Add $"write {grainType}"

            if this.FailWritesOf = Some grainType then
                Task.FromException(InvalidOperationException($"Simulated {grainType} write failure."))
            else
                inner.WriteStateAsync(grainType, grainId, state)

        member _.ClearStateAsync<'T>(grainType, grainId, state: Orleans.IGrainState<'T>) = inner.ClearStateAsync(grainType, grainId, state)

/// A Branch grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedBranchActor =
    inherit Grace.Actors.Interfaces.IBranchActor
    inherit Orleans.IGrainBase

/// Supplies the scope identity used by the permission evaluator.
type IGatedAccessControlActor =
    inherit Grace.Actors.Interfaces.IAccessControlActor
    inherit Orleans.IGrainBase

/// Supplies the Repository identity used to load path rules.
type IGatedRepositoryPermissionActor =
    inherit Grace.Actors.Interfaces.IRepositoryPermissionActor
    inherit Orleans.IGrainBase

/// One page of Cosmos query results.
type CosmosQueryPage<'T>(items: 'T array) =
    inherit Microsoft.Azure.Cosmos.FeedResponse<'T>()
    override _.ContinuationToken = null
    override _.Count = items.Length
    override _.IndexMetrics = String.Empty
    override _.GetEnumerator() = (items :> seq<'T>).GetEnumerator()
    override _.Headers = Microsoft.Azure.Cosmos.Headers()
    override _.Resource = items :> seq<'T>
    override _.StatusCode = Net.HttpStatusCode.OK
    override _.Diagnostics = null

/// A Cosmos query that returns its results in one page.
type CosmosQueryPages<'T>(items: 'T array) =
    inherit Microsoft.Azure.Cosmos.FeedIterator<'T>()
    let mutable served = false
    override _.HasMoreResults = not served

    override _.ReadNextAsync(_cancellationToken) =
        served <- true
        Task.FromResult(CosmosQueryPage<'T>(items) :> Microsoft.Azure.Cosmos.FeedResponse<'T>)

/// The results a query-only Cosmos container returns, and the query text it received.
type CosmosQueryResults() =
    /// The items every query returns.
    static member val Items: obj array = Array.empty with get, set

    /// The text of each query received, in order.
    static member val Queries = List<string>()

    /// Answers one query with the stored items.
    static member Query<'T>(query: Microsoft.Azure.Cosmos.QueryDefinition) : Microsoft.Azure.Cosmos.FeedIterator<'T> =
        CosmosQueryResults.Queries.Add query.QueryText
        new CosmosQueryPages<'T>(CosmosQueryResults.Items |> Array.map unbox<'T>) :> Microsoft.Azure.Cosmos.FeedIterator<'T>

/// Builds a Cosmos container that answers item queries by QueryDefinition from CosmosQueryResults, so a server route that
/// queries stored grain state directly can run in process. Every other Container member throws NotSupportedException.
/// Container has dozens of abstract members, so the subclass is generated rather than written out.
module CosmosQueryContainer =
    open System.Reflection.Emit

    /// Replaces a method's own generic parameters in a type with the override's.
    let rec private substitute (overrideParameters: Type array) (parameterType: Type) : Type =
        if parameterType.IsGenericMethodParameter then
            overrideParameters[parameterType.GenericParameterPosition]
        elif parameterType.IsArray then
            (substitute overrideParameters (parameterType.GetElementType()))
                .MakeArrayType()
        elif parameterType.IsGenericType then
            parameterType
                .GetGenericTypeDefinition()
                .MakeGenericType(
                    parameterType.GetGenericArguments()
                    |> Array.map (substitute overrideParameters)
                )
        else
            parameterType

    let private containerType =
        lazy
            (let container = typeof<Microsoft.Azure.Cosmos.Container>
             let name = AssemblyName("Grace.Server.Unit.Tests.CosmosQueryContainer")
             let assembly = AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run)

             let typeBuilder =
                 assembly
                     .DefineDynamicModule(name.Name)
                     .DefineType("QueryOnlyContainer", TypeAttributes.Public ||| TypeAttributes.Sealed, container)

             let baseConstructor = container.GetConstructor(BindingFlags.Instance ||| BindingFlags.NonPublic, null, Type.EmptyTypes, null)
             let constructor = typeBuilder.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes)
             let constructorIl = constructor.GetILGenerator()
             constructorIl.Emit(OpCodes.Ldarg_0)
             constructorIl.Emit(OpCodes.Call, baseConstructor)
             constructorIl.Emit(OpCodes.Ret)

             let notSupported = typeof<NotSupportedException>.GetConstructor ([| typeof<string> |])
             let query = typeof<CosmosQueryResults>.GetMethod ("Query")

             for abstractMethod in
                 container.GetMethods(BindingFlags.Instance ||| BindingFlags.Public)
                 |> Array.filter (fun methodInfo -> methodInfo.IsAbstract) do
                 let methodBuilder =
                     typeBuilder.DefineMethod(
                         abstractMethod.Name,
                         MethodAttributes.Public
                         ||| MethodAttributes.Virtual
                         ||| MethodAttributes.HideBySig,
                         abstractMethod.CallingConvention
                     )

                 let overrideParameters =
                     if abstractMethod.IsGenericMethodDefinition then
                         methodBuilder.DefineGenericParameters(
                             abstractMethod.GetGenericArguments()
                             |> Array.map (fun parameter -> parameter.Name)
                         )
                         |> Array.map (fun parameter -> parameter :> Type)
                     else
                         Array.empty

                 let parameters = abstractMethod.GetParameters()
                 methodBuilder.SetReturnType(substitute overrideParameters abstractMethod.ReturnType)

                 methodBuilder.SetParameters(
                     parameters
                     |> Array.map (fun parameter -> substitute overrideParameters parameter.ParameterType)
                 )

                 let il = methodBuilder.GetILGenerator()

                 if abstractMethod.Name = "GetItemQueryIterator"
                    && parameters[0].ParameterType = typeof<Microsoft.Azure.Cosmos.QueryDefinition> then
                     il.Emit(OpCodes.Ldarg_1)
                     il.Emit(OpCodes.Call, query.MakeGenericMethod(overrideParameters))
                     il.Emit(OpCodes.Ret)
                 else
                     il.Emit(OpCodes.Ldstr, $"The query-only Cosmos container doesn't support {abstractMethod.Name}.")
                     il.Emit(OpCodes.Newobj, notSupported)
                     il.Emit(OpCodes.Throw)

                 typeBuilder.DefineMethodOverride(methodBuilder, abstractMethod)

             typeBuilder.CreateType())

    /// Creates a container whose item queries return CosmosQueryResults.Items.
    let create () = Activator.CreateInstance(containerType.Value) :?> Microsoft.Azure.Cosmos.Container

/// #1114 proof of the Library anchor's read and restart behavior. The anchor names only committed Library state, comes
/// back unchanged from durable state after either actor restarts, and adds no new way for Reference creation to fail.
[<NonParallelizable>]
type ReferenceLibraryAnchorProofTests() =

    // Server and Library code read Azure settings once per process; Local mode needs none, as other server unit tests use.
    do Environment.SetEnvironmentVariable(Grace.Shared.Constants.EnvironmentVariables.DebugEnvironment, "Local")

    let repositoryId = Guid.Parse("c3d0a1b4-5e6f-4a7b-8c9d-0e1f2a3b4c5d")
    let ownerId = Guid.Parse("d4e1b2c5-6f70-4b8c-9dae-1f2a3b4c5d6e")
    let organizationId = Guid.Parse("e5f2c3d6-7081-4c9d-aebf-2a3b4c5d6e7f")
    let branchId = Guid.Parse("f6031d4e-8192-4dae-bfc0-3b4c5d6e7f80")
    let referenceId = Guid.Parse("07142e5f-92a3-4ebf-80d1-4c5d6e7f8091")
    let directoryVersionId = Guid.Parse("18253f60-a3b4-4fc0-91e2-5d6e7f8091a2")
    let sha256Hash = Sha256Hash "anchor-proof-sha256"
    let blake3Hash = Blake3Hash "anchor-proof-blake3"
    let timestamp = Instant.FromUtc(2026, 12, 6, 9, 0)
    let controlType = "Grace.Library.Control.v2"
    let changeType = "Grace.Library.Change.v2"

    /// The anchor a Created event stores when its creation path read the Library catalog.
    let anchoredWith (anchor: Grace.Types.Library.LibraryAnchor) = System.Text.Json.Serialization.Include anchor

    let authorization: Grace.Types.Library.LibraryWriteAuthorization =
        { OwnerId = Guid.Empty; OrganizationId = Guid.Empty; Principals = Array.empty; EffectiveClaims = Array.empty }

    /// The catalog a repository has after its one Library, "Library", was added.
    let catalog: Grace.Types.Library.LibraryCatalogDto =
        {
            RepositoryId = repositoryId
            Version = Guid.Parse("29364071-b4c5-4fd1-a2f3-6e7f8091a2b3")
            Libraries = [| "Library" |]
            CreatedAt = timestamp
            CreatedBy = "user:test"
            PreviousVersion = None
        }

    /// Durable Library state with that catalog and no accepted change yet.
    let seededStorage () =
        let storage = LibraryMemoryTestStorage()

        storage.Store(
            controlType,
            repositoryId.ToString("D"),
            ({ SchemaVersion = 1; Catalog = catalog; CommittedCursor = 0L; Pending = None; ItemRecordCount = 0; SlotRecordCount = 0 }: Grace.Types.Library.LibraryControlDocument)
        )

        FailingLibraryStorage(storage), storage

    /// Activates a fresh RepositoryLibraryActor over durable storage, as Orleans does for a first call or after a restart.
    let activate (storage: IGrainStorage) =
        task {
            let services = ServiceCollection()

            for storageName in
                [|
                    Grace.Actors.LibraryRecords.ControlStorageName
                    Grace.Actors.LibraryRecords.ChangesStorageName
                    Grace.Actors.LibraryRecords.CurrentStorageName
                    Grace.Actors.LibraryRecords.ReceiptsStorageName
                    Grace.Actors.LibraryRecords.BaselinesStorageName
                |] do
                services.AddKeyedSingleton<IGrainStorage>(storageName, storage)
                |> ignore

            let provider = services.BuildServiceProvider()

            let authorize =
                Func<RepositoryId, Grace.Types.Library.LibraryWriteAuthorization, CancellationToken, Task<Grace.Types.Authorization.PermissionCheckResult>>
                    (fun _ _ _ -> Task.FromResult(Grace.Types.Authorization.Allowed "test"))

            let actor = Grace.Actors.RepositoryLibraryActor(provider, null, authorize, Array.create 32 7uy)
            let context = DispatchProxy.Create<IGrainContext, LibraryTestGrainContextProxy>()

            (context :?> LibraryTestGrainContextProxy).GrainId <- GrainId.Create(
                GrainType.Create("Grace.RepositoryLibraryActor"),
                GrainIdKeyExtensions.CreateGuidKey(repositoryId)
            )

            typeof<Orleans.Grain>
                .GetProperty(
                    "GrainContext",
                    BindingFlags.Instance
                    ||| BindingFlags.Public
                    ||| BindingFlags.NonPublic
                )
                .SetValue(actor, context)

            do! actor.OnActivateAsync(CancellationToken.None)
            return actor :> Grace.Actors.Interfaces.IRepositoryLibraryActor
        }

    /// Creates one folder at the Library root: one Library change.
    let createFolder (name: string) =
        Grace.Types.Library.LibraryChangeCommand.CreateDirectory(
            Guid.NewGuid(),
            $"create-{name}",
            { Kind = "root"; LibraryPath = Some "Library"; ItemId = None },
            name
        )

    /// Reads the durable control record back.
    let durableControl (storage: LibraryMemoryTestStorage) =
        storage
            .TryGet<Grace.Types.Library.LibraryControlDocument>(
                controlType,
                repositoryId.ToString("D")
            )
            .Value

    /// Runs a call that must fail, and returns its exception.
    let failureOf (call: unit -> Task<'T>) =
        task {
            try
                let! value = call ()
                return failwith $"Expected the call to fail, but it returned {value}."
            with
            | ex -> return ex
        }

    /// Runs a Save request through the real Branch command pipeline, with the given Library read standing in for the
    /// catalog read. Returns the status, the response body, and whether a Branch command was built.
    let saveThroughPipeline (readLibrary: string seq -> Task<string option * Grace.Types.Library.LibraryAnchor>) =
        task {
            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity("anchor-failure-proof")).Start()

            try
                use services =
                    ServiceCollection()
                        .AddGiraffe()
                        .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                        .BuildServiceProvider()

                let parameters = CreateReferenceParameters()
                parameters.OwnerId <- string ownerId
                parameters.OrganizationId <- string organizationId
                parameters.RepositoryId <- string repositoryId
                parameters.BranchId <- string branchId
                parameters.ReferenceId <- referenceId
                parameters.DirectoryVersionId <- directoryVersionId
                parameters.Message <- "anchored save"
                parameters.CorrelationId <- "anchor-failure-proof"

                let context = DefaultHttpContext()
                context.RequestServices <- services
                context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-failure-proof"
                context.Items[ "Command" ] <- "Save"

                context.Items[ nameof GraceIds ] <-
                    { GraceIds.Default with
                        OwnerId = ownerId
                        OwnerIdString = string ownerId
                        OrganizationId = organizationId
                        OrganizationIdString = string organizationId
                        RepositoryId = repositoryId
                        RepositoryIdString = string repositoryId
                        BranchId = branchId
                        BranchIdString = string branchId
                        HasOwner = true
                        HasOrganization = true
                        HasRepository = true
                        HasBranch = true
                    }

                context.Request.ContentType <- "application/json"
                context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
                use response = new MemoryStream()
                context.Response.Body <- response

                let root =
                    DirectoryVersion.CreateWithHashes
                        directoryVersionId
                        ownerId
                        organizationId
                        repositoryId
                        RootDirectoryPath
                        sha256Hash
                        blake3Hash
                        (List<DirectoryVersionId>())
                        (List<FileVersion>())
                        0L

                let mutable built = false

                let command (_: CreateReferenceParameters) =
                    task {
                        let! branchCommand =
                            Grace.Server.Branch.libraryCheckedReferenceCommand
                                context
                                readLibrary
                                BranchCommand.Save
                                referenceId
                                root
                                [ "."; "Library/notes.txt" ]
                                (ReferenceText "anchored save")
                                "anchor-failure-proof"

                        built <- true
                        return branchCommand
                    }
                    |> ValueTask<BranchCommand>

                let! _ = Grace.Server.Branch.processCommand context (fun (_: CreateReferenceParameters) -> [||]) command
                return context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()), built
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
        }

    /// (a) A Library change whose turn stopped after its decision was saved isn't committed. While it can't be finished,
    /// the anchored read fails rather than naming it; once it is finished, the read names it, and only then.
    [<Test>]
    member _.AnchorNamesASavedLibraryChangeOnlyAfterItIsCommitted() =
        task {
            let storage, memory = seededStorage ()
            let! actor = activate storage

            storage.FailWritesOf <- Some changeType
            let! submitFailure = failureOf (fun () -> actor.Submit (createFolder "photos") "user:test" authorization "corr-crash-after-reserve")
            let saved = durableControl memory

            let! readFailure = failureOf (fun () -> actor.GetAnchoredCatalog "anchor-while-unfinished")
            let stillSaved = durableControl memory

            storage.FailWritesOf <- None
            let! anchored = actor.GetAnchoredCatalog "anchor-after-finish"
            let committed = durableControl memory

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(submitFailure.Message, Does.Contain("Simulated Grace.Library.Change.v2 write failure."))
                    Assert.That(saved.Pending.IsSome, Is.True, "The decision was saved before the journal write failed.")
                    Assert.That(saved.CommittedCursor, Is.EqualTo(0L))

                    Assert.That(
                        readFailure.Message,
                        Does.Contain("Simulated Grace.Library.Change.v2 write failure."),
                        "The read never names the unfinished change."
                    )

                    Assert.That(stillSaved.CommittedCursor, Is.EqualTo(0L))
                    Assert.That(committed.Pending.IsNone, Is.True)
                    Assert.That(committed.CommittedCursor, Is.EqualTo(1L))
                    Assert.That(anchored.Anchor, Is.EqualTo({ CommittedCursor = 1L; CatalogVersion = catalog.Version }: Grace.Types.Library.LibraryAnchor)))
            )
        }

    /// (a) A Library change that fails before its decision is saved, or is rejected, never moves the anchor, even in the
    /// activation that decided it.
    [<Test>]
    member _.AnchorIgnoresLibraryChangesThatNeverCommitted() =
        task {
            let storage, memory = seededStorage ()
            let! actor = activate storage

            storage.FailWritesOf <- Some controlType
            let! reserveFailure = failureOf (fun () -> actor.Submit (createFolder "photos") "user:test" authorization "corr-reserve-fails")
            storage.FailWritesOf <- None

            let missingItem = Guid.NewGuid()

            let deleteMissing =
                Grace.Types.Library.LibraryChangeCommand.Delete(
                    Guid.NewGuid(),
                    "delete-missing",
                    missingItem,
                    { ItemId = missingItem; ExpectedNamespaceVersion = Guid.NewGuid() },
                    None
                )

            let! rejected = actor.Submit deleteMissing "user:test" authorization "corr-rejected"
            let! anchored = actor.GetAnchoredCatalog "anchor-after-failures"

            let outcome =
                match rejected with
                | Ok receipt -> receipt.Outcome
                | Error reason -> reason

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(reserveFailure.Message, Does.Contain("Simulated Grace.Library.Control.v2 write failure."))
                    Assert.That(outcome, Is.EqualTo(Grace.Types.Library.OutcomeKind.Rejected), $"{rejected}")

                    Assert.That(
                        durableControl memory,
                        Is.EqualTo(
                            ({ SchemaVersion = 1; Catalog = catalog; CommittedCursor = 0L; Pending = None; ItemRecordCount = 0; SlotRecordCount = 0 }: Grace.Types.Library.LibraryControlDocument)
                        )
                    )

                    Assert.That(anchored.Anchor, Is.EqualTo({ CommittedCursor = 0L; CatalogVersion = catalog.Version }: Grace.Types.Library.LibraryAnchor)))
            )
        }

    /// (b) After the Library actor restarts, a fresh activation reads the same committed cursor and catalog version from
    /// durable state, not a reset cursor or an empty catalog version.
    [<Test>]
    member _.AnchorAfterLibraryRestartIsTheDurableCommittedState() =
        task {
            let storage, _ = seededStorage ()
            let! first = activate storage
            let! created = first.Submit (createFolder "photos") "user:test" authorization "corr-before-restart"

            let! added = first.ChangeCatalog true catalog.Version "Second" (Guid.NewGuid()) "add-second" "user:test" authorization true "corr-add-second"

            let! beforeRestart = first.GetAnchoredCatalog "anchor-before-restart"
            let! restarted = activate storage
            let! afterRestart = restarted.GetAnchoredCatalog "anchor-after-restart"

            let addedVersion =
                match added with
                | Ok result -> result.LibraryCatalog.Version
                | Error reason -> failwith $"Adding a Library failed: {reason}"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(created |> Result.isOk, Is.True, $"{created}")
                    Assert.That(beforeRestart.Anchor, Is.EqualTo({ CommittedCursor = 1L; CatalogVersion = addedVersion }: Grace.Types.Library.LibraryAnchor))
                    Assert.That(afterRestart.Anchor, Is.EqualTo(beforeRestart.Anchor))
                    Assert.That(afterRestart.Anchor.CommittedCursor, Is.Not.EqualTo(0L))
                    Assert.That(afterRestart.Anchor.CatalogVersion, Is.Not.EqualTo(Guid.Empty)))
            )
        }

    /// (c) A Reference that reactivates loads its stored Created event with the anchor it was created with, and a retry
    /// that read a later anchor is still an exact retry, so the first anchor is the one kept. The anchor stays internal:
    /// the replayed Reference and the stored Branch event that embeds it carry no anchor. Each replay folds the stored
    /// events the way the actor's activation does, after the JSON round trip that grain storage takes.
    [<Test>]
    member _.ReferenceAndBranchRestartKeepTheFirstRecordedAnchor() =
        let first: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 3L; CatalogVersion = Guid.Parse("3a475182-c5d6-4fe2-b304-7f8091a2b3c4") }
        let later: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 5L; CatalogVersion = Guid.Parse("4b586293-d6e7-4f03-8415-8091a2b3c4d5") }

        let created: ReferenceEvent =
            {
                Event =
                    ReferenceEventType.Created(
                        referenceId,
                        ownerId,
                        organizationId,
                        repositoryId,
                        branchId,
                        directoryVersionId,
                        sha256Hash,
                        blake3Hash,
                        ReferenceType.Save,
                        ReferenceText "anchored save",
                        [],
                        anchoredWith first
                    )
                Metadata = EventMetadata.New "anchor-reference-created" "user:test"
            }

        let storedReferenceJson = Grace.Shared.Utilities.serialize (List<ReferenceEvent>([ created ]))
        let storedReferenceEvents = Grace.Shared.Utilities.deserialize<List<ReferenceEvent>> storedReferenceJson

        let storedAnchor =
            match storedReferenceEvents[0].Event with
            | ReferenceEventType.Created (_, _, _, _, _, _, _, _, _, _, _, libraryAnchor) -> box libraryAnchor
            | other -> failwith $"Expected a Created event, got {other}."

        let replayedReference =
            storedReferenceEvents
            |> Seq.fold (fun referenceDto referenceEvent -> ReferenceDto.UpdateDto referenceEvent referenceDto) ReferenceDto.Default

        let retry =
            ReferenceCommand.Create(
                referenceId,
                ownerId,
                organizationId,
                repositoryId,
                branchId,
                directoryVersionId,
                sha256Hash,
                blake3Hash,
                ReferenceType.Save,
                ReferenceText "anchored save",
                [],
                Some later
            )

        let saved: BranchEvent =
            {
                Event = Saved(replayedReference, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "anchored save")
                Metadata = EventMetadata.New "anchor-branch-saved" GraceSystemUser
            }

        let storedBranchJson = Grace.Shared.Utilities.serialize (List<BranchEvent>([ saved ]))
        let storedBranchEvents = Grace.Shared.Utilities.deserialize<List<BranchEvent>> storedBranchJson

        let replayedBranch =
            storedBranchEvents
            |> Seq.fold (fun branchDto branchEvent -> branchDto |> BranchDto.UpdateDto branchEvent) BranchDto.Default

        Assert.Multiple(
            Action (fun () ->
                Assert.That(storedAnchor, Is.EqualTo(anchoredWith first))
                Assert.That(storedReferenceJson, Does.Contain("\"CommittedCursor\": 3"))
                Assert.That(classifyReferenceOperation retry (Some replayedReference), Is.EqualTo(ReferenceOperationDisposition.MatchingRetry))
                Assert.That(Grace.Shared.Utilities.serialize replayedReference, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                Assert.That(storedBranchJson, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                Assert.That(replayedBranch.LatestSave.ReferenceId, Is.EqualTo(referenceId))
                Assert.That(replayedBranch.LatestReference.ReferenceId, Is.EqualTo(referenceId)))
        )

    /// (d) A catalog read that fails fails the Save exactly as before: the request answers 500 with the read's own
    /// error, and no Branch command is built, so no Reference is written.
    [<Test>]
    member _.FailedCatalogReadFailsTheSaveBeforeAnyReferenceWrite() =
        task {
            let! status, body, built =
                saveThroughPipeline (fun _ ->
                    Task.FromException<string option * Grace.Types.Library.LibraryAnchor>(InvalidOperationException("Library catalog is not initialized.")))

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(status, Is.EqualTo(StatusCodes.Status500InternalServerError), body)
                    Assert.That(body, Does.Contain("Library catalog is not initialized."))
                    Assert.That(built, Is.False, "No Branch command, so no Reference."))
            )
        }

    /// (d) A root holding a Library-owned path is rejected exactly as before: 400 with the same policy message, and the
    /// Branch command is never sent, so no Reference is written.
    [<Test>]
    member _.LibraryOwnedPathRejectsTheSaveWithTheSameErrorAndNoReference() =
        task {
            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 2L; CatalogVersion = catalog.Version }
            let! status, body, built = saveThroughPipeline (fun _ -> Task.FromResult((Some "Library/notes.txt", anchor)))
            let error = Grace.Shared.Utilities.deserialize<GraceError> body

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(status, Is.EqualTo(StatusCodes.Status400BadRequest), body)

                    Assert.That(
                        error.Error,
                        Is.EqualTo("Path 'Library/notes.txt' belongs to the current Library policy and cannot be referenced as version-controlled content.")
                    )

                    Assert.That(built, Is.True, "The command is built, as on main, but the rejection stops it before the Branch actor."))
            )
        }

    /// (iii) The `/branch/getReference` body, written by the result writer that route uses, has exactly the Reference
    /// fields it had before anchors, even for a Reference whose Created event recorded an anchor.
    /// Those fields include the visibility fields #638 adds to ReferenceDto.
    [<Test>]
    member _.GetReferenceBodyCarriesNoLibraryAnchor() =
        task {
            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 9L; CatalogVersion = catalog.Version }

            let created: ReferenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            referenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            branchId,
                            directoryVersionId,
                            sha256Hash,
                            blake3Hash,
                            ReferenceType.Save,
                            ReferenceText "anchored save",
                            [],
                            anchoredWith anchor
                        )
                    Metadata = EventMetadata.New "anchor-get-reference" "user:test"
                }

            let referenceDto = ReferenceDto.UpdateDto created ReferenceDto.Default

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            use activity = (new Activity("anchor-get-reference")).Start()
            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-get-reference"
            use response = new MemoryStream()
            context.Response.Body <- response

            let! _ = Grace.Server.Services.result200Ok (GraceReturnValue.Create referenceDto "anchor-get-reference") context
            let body = Encoding.UTF8.GetString(response.ToArray())
            use json = System.Text.Json.JsonDocument.Parse(body)

            let returnedFields =
                json
                    .RootElement
                    .GetProperty("ReturnValue")
                    .EnumerateObject()
                |> Seq.map (fun property -> property.Name)
                |> Seq.toList

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK))

                    Assert.That(
                        returnedFields,
                        Is.EqualTo(
                            [
                                "Class"
                                "ReferenceId"
                                "OwnerId"
                                "OrganizationId"
                                "RepositoryId"
                                "BranchId"
                                "DirectoryId"
                                "Sha256Hash"
                                "Blake3Hash"
                                "ReferenceType"
                                "ReferenceText"
                                "Links"
                                "Visibility"
                                "Ownership"
                                "CreatorUserId"
                                "LastRevealOperationId"
                                "RevealedBy"
                                "RevealedAt"
                                "RevealReason"
                                "CreatedBy"
                                "CreatedAt"
                                "UpdatedAt"
                                "DeletedAt"
                                "DeleteReason"
                            ]
                        )
                    )

                    Assert.That(body, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                    Assert.That(body, Does.Not.Contain("CommittedCursor").IgnoreCase))
            )
        }

    /// (iv) The anchored read is the catalog read a save already made, not an extra one. Through the server's Library
    /// read, it replaces the one GetCatalog call with one GetAnchoredCatalog call and makes no other Library call. On an
    /// active Library grain with no pending decision, it costs exactly one control-record read and no write, the same
    /// as GetCatalog. Activation reads are outside this claim: the log is cleared after activation. So is the repair a
    /// saved pending decision triggers, which (a) proves. The server's Library read goes through the process-wide grain
    /// factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnchoredReadReplacesTheOneCatalogReadWithNoOtherLibraryCallOrWrite() =
        task {
            let calls = List<string>()

            let anchoredCatalog: Grace.Types.Library.LibraryAnchoredCatalogDto =
                { Catalog = catalog; Anchor = { CommittedCursor = 4L; CatalogVersion = catalog.Version } }

            let library =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryLibraryActor> (fun methodInfo _ ->
                    calls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "GetCatalog" -> box (Task.FromResult catalog)
                    | "GetAnchoredCatalog" -> box (Task.FromResult anchoredCatalog)
                    | name -> failwith $"Unexpected Library call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryLibraryActor> then
                        box library
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let paths =
                [
                    "."
                    "src/app.fs"
                    "Library/notes.txt"
                ]

            let observed = ref None

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let! mainPath = Grace.Server.Services.tryFindLibraryPath repositoryId "count-main-read" paths
                        let mainCalls = List.ofSeq calls
                        calls.Clear()
                        let! anchoredPath, anchoredAnchor = Grace.Server.Services.tryFindLibraryPathAndAnchor repositoryId "count-anchored-read" paths
                        observed.Value <- Some(mainPath, mainCalls, anchoredPath, anchoredAnchor, List.ofSeq calls)
                    }
                    :> Task)

            let mainPath, mainCalls, anchoredPath, anchoredAnchor, anchoredCalls = observed.Value.Value

            let storage, memory = seededStorage ()
            let! actor = activate storage
            let controlBefore = durableControl memory

            storage.Calls.Clear()
            let! _ = actor.GetCatalog "count-catalog-io"
            let catalogIo = List.ofSeq storage.Calls

            storage.Calls.Clear()
            let! anchored = actor.GetAnchoredCatalog "count-anchored-io"
            let anchoredIo = List.ofSeq storage.Calls

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(List.toArray mainCalls, Is.EqualTo([| "GetCatalog" |]))
                    Assert.That(List.toArray anchoredCalls, Is.EqualTo([| "GetAnchoredCatalog" |]))
                    Assert.That(anchoredPath, Is.EqualTo(mainPath))
                    Assert.That(anchoredPath, Is.EqualTo(Some "Library/notes.txt"))
                    Assert.That(anchoredAnchor, Is.EqualTo(anchoredCatalog.Anchor))
                    Assert.That(List.toArray anchoredIo, Is.EqualTo([| $"read {controlType}" |]), "Exactly one control-record read and no write.")
                    Assert.That(List.toArray catalogIo, Is.EqualTo([| $"read {controlType}" |]), "GetCatalog costs the same.")
                    Assert.That(durableControl memory, Is.EqualTo(controlBefore))
                    Assert.That(anchored.Anchor, Is.EqualTo({ CommittedCursor = 0L; CatalogVersion = catalog.Version }: Grace.Types.Library.LibraryAnchor)))
            )
        }

    /// (c) through the real caller, the Reference actor's handler. A Save's Create command stores a Created event that
    /// carries the command's anchor, in the grain document grain storage writes. Its reply is then treated as lost: a
    /// fresh activation over that stored document receives the retry, which read a later anchor, and stores nothing,
    /// so the Reference keeps its first anchor. A Create from a path that never read the catalog stores no anchor field.
    /// Reference creation resolves its root through the process-wide grain factory, so this runs in the grain test
    /// process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferenceActorStoresTheCreateAnchorAndARestartedRetryKeepsIt() =
        task {
            let first: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 3L; CatalogVersion = catalog.Version }
            let later: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 5L; CatalogVersion = Guid.Parse("4b586293-d6e7-4f03-8415-8091a2b3c4d5") }

            let root =
                DirectoryVersion.CreateWithHashes
                    directoryVersionId
                    ownerId
                    organizationId
                    repositoryId
                    RootDirectoryPath
                    sha256Hash
                    blake3Hash
                    (List<DirectoryVersionId>())
                    (List<FileVersion>())
                    0L

            let directoryGrainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId))

            let directoryVersion =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    let rootDto = { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }

                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult rootDto)
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let directoryTurns = SimulatedGrainTurns("directoryversion", TimeSpan.FromSeconds 30.0)

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns directoryGrainId directoryVersion)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let exactRelationships =
                ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore> (fun methodInfo _ ->
                    failwith $"Unexpected exact relationship call {methodInfo.Name}.")

            let referenceDocument () =
                StoredGrainDocument<List<ReferenceEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<ReferenceEvent>> (unbox<string> document)),
                    (fun () -> List<ReferenceEvent>())
                )

            /// Starts one activation of the real Reference grain over a stored document, as Orleans does after a restart.
            let activateReference (document: StoredGrainDocument<List<ReferenceEvent>>) =
                let grain = Grace.Actors.Reference.ReferenceActor(document.Activate(), exactRelationships)

                ActorTestHarness.attachGrain
                    grain
                    (GrainId.Create(GrainType.Create("referenceactor"), GrainIdKeyExtensions.CreateGuidKey(referenceId)))
                    factory
                    ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain :> Grace.Actors.Interfaces.IReferenceActor

            let create libraryAnchor =
                ReferenceCommand.Create(
                    referenceId,
                    ownerId,
                    organizationId,
                    repositoryId,
                    branchId,
                    directoryVersionId,
                    sha256Hash,
                    blake3Hash,
                    ReferenceType.Save,
                    ReferenceText "anchored save",
                    [],
                    libraryAnchor
                )

            /// The stored document's events, read back as Cosmos grain storage loads them.
            let storedAnchors (document: StoredGrainDocument<List<ReferenceEvent>>) =
                ActorTestHarness.fromCosmosGrainDocument<List<ReferenceEvent>> (unbox<string> document.Document.Value)
                |> Seq.map (fun referenceEvent ->
                    match referenceEvent.Event with
                    | ReferenceEventType.Created (_, _, _, _, _, _, _, _, _, _, _, libraryAnchor) -> box libraryAnchor
                    | other -> box other)
                |> Seq.toList

            let anchoredDocument = referenceDocument ()
            let unanchoredDocument = referenceDocument ()
            let observed = ref None

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let! created = (activateReference anchoredDocument).Handle (create (Some first)) (EventMetadata.New "anchor-create" "user:test")
                        let afterCreate = storedAnchors anchoredDocument

                        let! retried = (activateReference anchoredDocument).Handle (create (Some later)) (EventMetadata.New "anchor-create-retry" "user:test")

                        let afterRetry = storedAnchors anchoredDocument
                        let! unanchored = (activateReference unanchoredDocument).Handle (create None) (EventMetadata.New "anchor-create-unanchored" "user:test")
                        observed.Value <- Some(created, afterCreate, retried, afterRetry, unanchored)
                    }
                    :> Task)

            let created, afterCreate, retried, afterRetry, unanchored = observed.Value.Value

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(created |> Result.isOk, Is.True, $"{created}")
                    Assert.That(List.toArray afterCreate, Is.EqualTo([| box (anchoredWith first) |]), "The stored Created event carries the command's anchor.")
                    Assert.That(retried |> Result.isOk, Is.True, $"{retried}")
                    Assert.That(List.toArray afterRetry, Is.EqualTo([| box (anchoredWith first) |]), "The retry stored nothing; the first anchor stays.")
                    Assert.That(anchoredDocument.Writes, Is.EqualTo(1))
                    Assert.That(unanchored |> Result.isOk, Is.True, $"{unanchored}")

                    Assert.That(
                        storedAnchors unanchoredDocument,
                        Is.EqualTo(
                            [
                                box
                                    System.Text.Json.Serialization.Skippable<Grace.Types.Library.LibraryAnchor>
                                        .Skip
                            ]
                        )
                    )

                    Assert.That(unbox<string> unanchoredDocument.Document.Value, Does.Not.Contain("LibraryAnchor").IgnoreCase))
            )
        }

    /// (iv) end to end: the Save handler itself, from its validations through the Branch command it sends, reads the
    /// Library once. A Save request goes through the real Branch.Save handler with the real Library grain over durable
    /// storage. Across the whole request, the Library receives exactly one call, GetAnchoredCatalog, and its storage
    /// sees exactly one control-record read and no write. The Branch command the handler sends carries the anchor from
    /// that one read. Activation reads are outside this claim: the logs are cleared after the Library grain activates.
    /// The handler reaches grains through the process-wide grain factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SaveHandlerReadsTheLibraryOnceAndSendsThatAnchor() =
        task {
            let storage, memory = seededStorage ()
            let! realLibrary = activate storage
            let controlBefore = durableControl memory
            let libraryCalls = List<string>()

            /// The real Library grain, with each call it receives logged by name.
            let library =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryLibraryActor> (fun methodInfo arguments ->
                    libraryCalls.Add methodInfo.Name

                    try
                        methodInfo.Invoke(realLibrary, arguments)
                    with
                    | :? TargetInvocationException as ex when not (isNull ex.InnerException) -> raise ex.InnerException)

            let root =
                DirectoryVersion.CreateWithHashes
                    directoryVersionId
                    ownerId
                    organizationId
                    repositoryId
                    RootDirectoryPath
                    sha256Hash
                    blake3Hash
                    (List<DirectoryVersionId>())
                    (List<FileVersion>())
                    0L

            let directoryVersion =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root })
                    | "GetRecursiveDirectoryVersions" ->
                        box (Task.FromResult(Orleans.Concurrency.Immutable Array.empty<Grace.Types.DirectoryVersion.DirectoryVersionDto>))
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let sentCommands = List<BranchCommand>()

            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult true)
                    | "Get" -> box (Task.FromResult { BranchDto.Default with RepositoryId = repositoryId; BranchId = branchId; SaveEnabled = true })
                    | "HandleWithDirectoryPermissions" ->
                        sentCommands.Add(arguments[0] :?> BranchCommand)
                        box (Task.FromResult(Ok(GraceReturnValue.Create "saved" "anchor-save-handler"): GraceResult<string>))
                    | name -> failwith $"Unexpected Branch call {name}.")

            let directoryTurns = SimulatedGrainTurns("directoryversion", TimeSpan.FromSeconds 30.0)
            let branchTurns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)
            let directoryGrainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId))
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))

            let assignment: Grace.Types.Authorization.RoleAssignment =
                {
                    Principal = { PrincipalType = Grace.Types.Authorization.PrincipalType.User; PrincipalId = "anchor-writer" }
                    Scope = Grace.Types.Authorization.Scope.Repository(ownerId, organizationId, repositoryId)
                    RoleId = "RepositoryContributor"
                    Source = "test"
                    SourceDetail = None
                    CreatedAt = Grace.Shared.Utilities.getCurrentInstant ()
                }

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IAccessControlActor> then
                        let actor =
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IAccessControlActor> (fun _ _ -> box (Task.FromResult [ assignment ]))

                        box (
                            ActorTestHarness.turnGated<IGatedAccessControlActor>
                                (SimulatedGrainTurns("access", TimeSpan.FromSeconds 30.0))
                                (GrainId.Create(GrainType.Create("access"), string key))
                                actor
                        )
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryPermissionActor> then
                        let actor =
                            ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryPermissionActor> (fun _ _ ->
                                box (Task.FromResult List.empty<PathPermission>))

                        box (
                            ActorTestHarness.turnGated<IGatedRepositoryPermissionActor>
                                (SimulatedGrainTurns("paths", TimeSpan.FromSeconds 30.0))
                                (GrainId.Create(GrainType.Create("paths"), string key))
                                actor
                        )
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryLibraryActor> then
                        box library
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns directoryGrainId directoryVersion)
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> branchTurns branchGrainId branch)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity("anchor-save-handler")).Start()

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .BuildServiceProvider()

            let parameters = CreateReferenceParameters()
            parameters.BranchId <- string branchId
            parameters.ReferenceId <- referenceId
            parameters.DirectoryVersionId <- directoryVersionId
            parameters.Message <- "anchored save"
            parameters.CorrelationId <- "anchor-save-handler"

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-save-handler"

            context.User <-
                System.Security.Claims.ClaimsPrincipal(
                    System.Security.Claims.ClaimsIdentity(
                        [
                            System.Security.Claims.Claim("grace_user_id", "anchor-writer")
                        ],
                        "test"
                    )
                )

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            storage.Calls.Clear()

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! _ = Grace.Server.Branch.Save (fun context -> Task.FromResult(Some context)) context
                            ()
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory

            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 0L; CatalogVersion = catalog.Version }

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(200), Encoding.UTF8.GetString(response.ToArray()))
                    Assert.That(String.Join(" | ", libraryCalls), Is.EqualTo("GetAnchoredCatalog"), "The Save handler makes exactly one Library call.")

                    Assert.That(
                        String.Join(" | ", storage.Calls),
                        Is.EqualTo($"read {controlType}"),
                        "Across the Save handler, the Library reads its control record once and writes nothing."
                    )

                    Assert.That(
                        sentCommands.ToArray(),
                        Is.EqualTo(
                            [|
                                BranchCommand.Save(referenceId, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "anchored save", Some anchor)
                            |]
                        ),
                        "The Branch command carries the anchor from that one read."
                    )

                    Assert.That(durableControl memory, Is.EqualTo(controlBefore)))
            )
        }

    /// The hosted anchor test reads saved References through /branch/getReferences. This runs that route's real handler
    /// and query in process, over stored Reference state whose Created event carries a LibraryAnchor, and decodes the
    /// body the way the hosted test does: as Grace's ReferenceDto list. The body carries no anchor. The route queries
    /// stored grain state directly, so a query-only Cosmos container stands in for storage. The route reaches the Branch
    /// grain through the process-wide grain factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferenceListRouteBodyDecodesAsReferencesWithNoLibraryAnchor() =
        task {
            let anchor: Grace.Types.Library.LibraryAnchor = { CommittedCursor = 6L; CatalogVersion = catalog.Version }

            let created: ReferenceEvent =
                {
                    Event =
                        ReferenceEventType.Created(
                            referenceId,
                            ownerId,
                            organizationId,
                            repositoryId,
                            branchId,
                            directoryVersionId,
                            sha256Hash,
                            blake3Hash,
                            ReferenceType.Save,
                            ReferenceText "anchored save",
                            [],
                            anchoredWith anchor
                        )
                    Metadata = EventMetadata.New "anchor-reference-list" "user:test"
                }

            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { BranchDto.Default with RepositoryId = repositoryId; BranchId = branchId })
                    | name -> failwith $"Unexpected Branch call {name}.")

            let branchTurns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> branchTurns branchGrainId branch)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // #638's branch and Reference visibility checks ask whether the caller administers the branch; this caller does
            // not. The Reference carries no inherited visibility, so it stays public and the route still returns it.
            let evaluator =
                { new Grace.Server.Security.IGracePermissionEvaluator with
                    member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route check in direct handler."
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected caller visibility check in direct handler."
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."

                    member _.CheckAsync(_, _, _, _) =
                        Task.FromResult(Grace.Server.Security.Decided(Grace.Types.Authorization.Denied "The test caller has no branch administration."))
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "anchor-reference-list"

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            let parameters = GetReferencesParameters()
            parameters.BranchId <- string branchId
            parameters.CorrelationId <- "anchor-reference-list"
            let route = Grace.Server.Branch.GetReferences

            let decode body =
                (Grace.Shared.Utilities.deserialize<GraceReturnValue<ReferenceDto array>> body)
                    .ReturnValue

            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            CosmosQueryResults.Queries.Clear()

            CosmosQueryResults.Items <-
                [|
                    box (Grace.Actors.Services.ReferenceEventValue(State = [| created |]))
                |]

            use activity = (new Activity("anchor-reference-list")).Start()

            try
                // Storage settings are process-wide, so they change only while this test holds the actor context.
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
                            let previousContainer = Grace.Actors.Context.cosmosContainer

                            try
                                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                                Grace.Actors.Context.setCosmosContainer (CosmosQueryContainer.create ())
                                let! _ = route (fun context -> Task.FromResult(Some context)) context
                                ()
                            finally
                                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                                Grace.Actors.Context.setCosmosContainer previousContainer
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory
                CosmosQueryResults.Items <- Array.empty

            let body = Encoding.UTF8.GetString(response.ToArray())

            let references, decodeError =
                try
                    decode body, String.Empty
                with
                | ex -> Array.empty, $"{ex.GetType().FullName}: {ex.Message}"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(200), body)
                    Assert.That(CosmosQueryResults.Queries.Count, Is.EqualTo(1), "The route queried stored Reference state once.")
                    Assert.That(decodeError, Is.Empty, $"The route body decodes as GraceReturnValue<ReferenceDto array>. Body: {body}")

                    Assert.That(
                        references
                        |> Array.map (fun reference ->
                            reference.ReferenceId, reference.BranchId, reference.DirectoryId, reference.ReferenceType, string reference.ReferenceText),
                        Is.EqualTo(
                            [|
                                referenceId, branchId, directoryVersionId, ReferenceType.Save, "anchored save"
                            |]
                        ),
                        "The decoded list holds the stored Reference."
                    )

                    Assert.That(body, Does.Not.Contain("LibraryAnchor").IgnoreCase)
                    Assert.That(body, Does.Not.Contain("CommittedCursor").IgnoreCase))
            )
        }

/// Stored Reference rows for the Reference queries, served by a recording Cosmos container that Grace.Actors reads for
/// the length of one grain test.
module RecordedReferenceStorage =

    /// One Reference document's c.State projection, serialized and read back with Grace's JsonSerializerOptions, the
    /// options the Cosmos client uses. Its Created event is recorded at the Reference's CreatedAt, and a deleted Reference
    /// has its deletion event too.
    let storedRow (referenceDto: ReferenceDto) =
        let created: ReferenceEvent =
            {
                Event =
                    ReferenceEventType.Created(
                        referenceDto.ReferenceId,
                        referenceDto.OwnerId,
                        referenceDto.OrganizationId,
                        referenceDto.RepositoryId,
                        referenceDto.BranchId,
                        referenceDto.DirectoryId,
                        referenceDto.Sha256Hash,
                        referenceDto.Blake3Hash,
                        referenceDto.ReferenceType,
                        referenceDto.ReferenceText,
                        referenceDto.Links,
                        System.Text.Json.Serialization.Skippable.Skip
                    )
                Metadata =
                    {
                        Timestamp = referenceDto.CreatedAt
                        CorrelationId = "recorded-reference-storage"
                        Principal = "recorded-reference-storage"
                        ClientType = None
                        Properties = Dictionary<string, string>()
                    }
            }

        let deleted =
            referenceDto.DeletedAt
            |> Option.map (fun deletedAt ->
                ({ Event = ReferenceEventType.LogicalDeleted(false, "recorded-reference-storage"); Metadata = { created.Metadata with Timestamp = deletedAt } }: ReferenceEvent))
            |> Option.toArray

        let json = System.Text.Json.JsonSerializer.Serialize({| State = Array.append [| created |] deleted |}, JsonSerializerOptions)
        System.Text.Json.JsonSerializer.Deserialize<Grace.Actors.Services.ReferenceEventValue>(json, JsonSerializerOptions)

    /// The Reference types a query asks for, in parameter order: its @referenceType, or its @referenceType0, 1, and so on.
    let queriedTypes (queryDefinition: Microsoft.Azure.Cosmos.QueryDefinition) =
        queryDefinition.GetQueryParameters()
        |> Seq.choose (fun struct (name, value) ->
            if name.StartsWith("@referenceType", StringComparison.Ordinal) then
                Some $"{value}"
            else
                None)
        |> Seq.toArray

    /// Answers a Reference query with the stored References of its types, in descending order of their stored timestamp text
    /// as Cosmos sorts them, up to its @maxCount when it has one, in pages of the query's MaxItemCount (100 when it sets
    /// none). Every stored Reference is on the queried branch. This evaluates no query text.
    let answer
        (references: ReferenceDto array)
        (queryDefinition: Microsoft.Azure.Cosmos.QueryDefinition)
        (options: Microsoft.Azure.Cosmos.QueryRequestOptions)
        =
        let referenceTypes = queriedTypes queryDefinition

        let pageSize =
            if not (isNull options)
               && options.MaxItemCount.HasValue
               && options.MaxItemCount.Value > 0 then
                options.MaxItemCount.Value
            else
                100

        let maxCount =
            queryDefinition.GetQueryParameters()
            |> Seq.tryPick (fun struct (name, value) -> if name = "@maxCount" then Some(unbox<int> value) else None)
            |> Option.defaultValue Int32.MaxValue

        let storedTimestamp (referenceDto: ReferenceDto) =
            System
                .Text
                .Json
                .JsonSerializer
                .Serialize(referenceDto.CreatedAt, JsonSerializerOptions)
                .Trim('"')

        let rows =
            references
            |> Array.filter (fun referenceDto ->
                referenceTypes
                |> Array.contains (Grace.Shared.Utilities.getDiscriminatedUnionCaseName referenceDto.ReferenceType))
            |> Array.sortWith (fun left right -> String.CompareOrdinal(storedTimestamp right, storedTimestamp left))
            |> Array.truncate maxCount
            |> Array.map (fun referenceDto -> box (storedRow referenceDto))

        if rows.Length = 0 then
            [ Array.empty<obj> ]
        else
            rows |> Array.chunkBySize pageSize |> Array.toList

    /// Runs body while Grace.Actors reads Cosmos through a recording container over the stored References, then restores
    /// the process's storage settings. Returns body's result and the container.
    let withStoredReferences (references: ReferenceDto array) (body: unit -> Task<'T>) =
        task {
            let container = Grace.Server.Unit.Tests.RecordingReferenceContainer(answer references)
            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container
                let! result = body ()
                return result, container
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
        }

    /// One recorded Reference query: the Reference types it asked for, joined by "+" in parameter order, the page size
    /// it was opened with (0 when it set none), and how many pages were read from it.
    type QueryRead = { ReferenceType: string; PageSize: int; Pages: int }

    /// The recorded Reference queries, in the order they were opened.
    let queriesRead (container: Grace.Server.Unit.Tests.RecordingReferenceContainer) =
        Array.zip3 container.Received container.ReceivedOptions container.PagesRead
        |> Array.map (fun (queryDefinition, options, pages) ->
            let referenceType = String.Join("+", queriedTypes queryDefinition)

            let pageSize =
                if
                    not (isNull options)
                    && options.MaxItemCount.HasValue
                then
                    options.MaxItemCount.Value
                else
                    0

            { ReferenceType = referenceType; PageSize = pageSize; Pages = pages })

/// Proves the Watch replay query's rows carry the CorrelationId of the request that created each Reference.
type ReferenceReplayQueryProjectionTests() =

    /// A stored Reference row projects to its Reference and its Created event's CorrelationId, with no further read.
    [<Test>]
    member _.ReplayRowsProjectTheCreatedCorrelationId() =
        task {
            let save =
                { ReferenceDto.Default with
                    ReferenceId = Guid.NewGuid()
                    RepositoryId = Guid.NewGuid()
                    BranchId = Guid.NewGuid()
                    DirectoryId = Guid.NewGuid()
                    Sha256Hash = Sha256Hash "replay-row-sha256"
                    Blake3Hash = Blake3Hash "replay-row-blake3"
                    ReferenceType = ReferenceType.Save
                    CreatedAt = Instant.FromUtc(2026, 12, 7, 12, 0, 0)
                }

            let row = RecordedReferenceStorage.storedRow save
            let created = row.State[0]
            row.State[ 0 ] <- { created with Metadata = { created.Metadata with CorrelationId = "save-request" } }

            let! referenceDto, createdCorrelationId = Grace.Actors.Services.projectReferenceWithCreatedCorrelationId row.State

            Assert.That(referenceDto.ReferenceId, Is.EqualTo(save.ReferenceId))
            Assert.That(createdCorrelationId, Is.EqualTo("save-request"))
        }

/// A Reference grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedReferenceActor =
    inherit Grace.Actors.Interfaces.IReferenceActor
    inherit Orleans.IGrainBase

/// A PromotionSet grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedPromotionSetActor =
    inherit Grace.Actors.Interfaces.IPromotionSetActor
    inherit Orleans.IGrainBase

/// Drives the real Branch grain's Get after reactivation: its durable history is Created alone, so Get rebuilds the
/// projection from Reference queries, which read stored rows through a recording Cosmos container.
[<NonParallelizable>]
type BranchProjectionRebuildTests() =
    let repositoryId = Guid.Parse("11111111-1197-4000-8000-0000000000b2")
    let ownerId = Guid.Parse("22222222-1197-4000-8000-0000000000b2")
    let organizationId = Guid.Parse("33333333-1197-4000-8000-0000000000b2")
    let branchId = Guid.Parse("44444444-1197-4000-8000-0000000000b2")
    let start = Instant.FromUtc(2026, 12, 7, 12, 0, 0)
    let correlationId = "branch-projection-rebuild-1197"

    /// A Promotion on this branch created the given number of seconds after the start, with its own root.
    let promotion (seconds: int64) links =
        { ReferenceDto.Default with
            ReferenceId = Guid.NewGuid()
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = Guid.NewGuid()
            Sha256Hash = Sha256Hash $"rebuild-sha256-{seconds}"
            Blake3Hash = Blake3Hash $"rebuild-blake3-{seconds}"
            ReferenceType = ReferenceType.Promotion
            ReferenceText = ReferenceText $"promotion {seconds}"
            Links = links
            CreatedAt = start.Plus(Duration.FromSeconds seconds)
        }

    /// A PromotionSet's step Promotions created one second apart after the given second; when terminal, the newest step
    /// names the set as terminal.
    let promotionSetSteps (promotionSetId: PromotionSetId) (afterSecond: int64) (count: int) terminal =
        [|
            for step in 1..count do
                let links =
                    if terminal && step = count then
                        [
                            ReferenceLinkType.IncludedInPromotionSet promotionSetId
                            ReferenceLinkType.PromotionSetTerminal promotionSetId
                        ]
                    else
                        [
                            ReferenceLinkType.IncludedInPromotionSet promotionSetId
                        ]

                promotion (afterSecond + int64 step) links
        |]

    /// The permissions a new repository's main branch gets.
    let mainPermissions =
        [|
            ReferenceType.Promotion
            ReferenceType.Tag
            ReferenceType.External
        |]

    /// The main branch's stored Created event: no base, and the given permissions.
    let createdEvent (permissions: ReferenceType array) =
        let metadata = EventMetadata.New "branch-projection-rebuild-created" GraceSystemUser
        metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize ReferenceDto.Default

        ({
             Event =
                 BranchEventType.Created(
                     branchId,
                     BranchName InitialBranchName,
                     DefaultParentBranchId,
                     ReferenceId.Empty,
                     ownerId,
                     organizationId,
                     repositoryId,
                     permissions,
                     ResourceVisibility.Public,
                     ResourceOwnership.RepositoryOwned,
                     UserId String.Empty
                 )
             Metadata = metadata
         }: BranchEvent)

    /// Activates the real Branch grain over a stored history of Created with the given permissions, then the given
    /// non-Reference Branch events, and calls Get once, with the stored References behind the Reference queries.
    /// PromotionSet grains answer with the given outcome and count their calls.
    let getAfterReactivationWith
        (permissions: ReferenceType array)
        (laterEvents: BranchEventType list)
        (references: ReferenceDto array)
        (promotionSetOutcome: PromotionSetId -> Grace.Types.PromotionSet.PromotionSetDto * ReferenceId option)
        =
        task {
            let branchDocument =
                StoredGrainDocument<List<BranchEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> document)),
                    (fun () -> List<BranchEvent>())
                )

            let storedEvents =
                createdEvent permissions
                :: (laterEvents
                    |> List.map (fun eventType ->
                        ({ Event = eventType; Metadata = EventMetadata.New "branch-projection-rebuild-later" GraceSystemUser }: BranchEvent)))

            branchDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<BranchEvent>(storedEvents))))
            let promotionSetCalls = ref 0

            let promotionSetGrain (promotionSetId: PromotionSetId) =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IPromotionSetActor> (fun methodInfo _ ->
                    let dto, terminalReferenceId = promotionSetOutcome promotionSetId
                    promotionSetCalls.Value <- promotionSetCalls.Value + 1

                    match methodInfo.Name with
                    | "GetOutcome" ->
                        box (
                            Task.FromResult(
                                Some
                                    {
                                        Grace.Actors.Interfaces.PromotionSetOutcome.CommittedStatus = dto.Status
                                        Grace.Actors.Interfaces.PromotionSetOutcome.AppliedReferenceId = terminalReferenceId
                                        Grace.Actors.Interfaces.PromotionSetOutcome.CommitPending = false
                                    }
                            )
                        )
                    | name -> failwith $"Unexpected PromotionSet call {name}.")

            let promotionSetTurns = SimulatedGrainTurns("promotionset", TimeSpan.FromSeconds 30.0)
            let referenceTurns = SimulatedGrainTurns("referenceactor", TimeSpan.FromSeconds 30.0)

            /// A Reference grain. One that isn't stored on this branch answers as a live Promotion elsewhere, as a Rebase's base is.
            let referenceGrain (referenceId: ReferenceId) =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        references
                        |> Array.tryFind (fun referenceDto -> referenceDto.ReferenceId = referenceId)
                        |> Option.defaultValue { promotion 0L [] with ReferenceId = referenceId; BranchId = Guid.NewGuid() }
                        |> Task.FromResult
                        |> box
                    | name -> failwith $"Unexpected Reference call {name}.")

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IPromotionSetActor> then
                        let promotionSetId = unbox<Guid> key
                        let grainId = GrainId.Create(GrainType.Create("promotionset"), GrainIdKeyExtensions.CreateGuidKey(promotionSetId))
                        box (ActorTestHarness.turnGated<IGatedPromotionSetActor> promotionSetTurns grainId (promotionSetGrain promotionSetId))
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        let referenceId = unbox<Guid> key
                        let grainId = GrainId.Create(GrainType.Create("referenceactor"), GrainIdKeyExtensions.CreateGuidKey(referenceId))
                        box (ActorTestHarness.turnGated<IGatedReferenceActor> referenceTurns grainId (referenceGrain referenceId))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let! (outcome: Result<BranchDto, exn>), container =
                RecordedReferenceStorage.withStoredReferences references (fun () ->
                    task {
                        let observed = ref (Error(exn "Branch.Get did not run."))

                        do!
                            ActorTestHarness.withActorContext factory (fun () ->
                                task {
                                    let grain = Grace.Actors.Branch.BranchActor(branchDocument.Activate())

                                    ActorTestHarness.attachGrain
                                        grain
                                        (GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId)))
                                        factory
                                        ignore

                                    do! grain.OnActivateAsync CancellationToken.None

                                    try
                                        let! branchDto =
                                            (grain :> Grace.Actors.Interfaces.IBranchActor)
                                                .Get correlationId

                                        observed.Value <- Ok branchDto
                                    with
                                    | ex -> observed.Value <- Error ex
                                }
                                :> Task)

                        return observed.Value
                    })

            return outcome, RecordedReferenceStorage.queriesRead container, promotionSetCalls.Value, branchDocument.Writes
        }

    /// getAfterReactivationWith for a main branch with a new repository's permissions.
    let getAfterReactivation references promotionSetOutcome = getAfterReactivationWith mainPermissions [] references promotionSetOutcome

    /// The Promotion queries a rebuild opened: exactly one, the paged Promotion query.
    let onlyThePagedPromotionQuery pages : RecordedReferenceStorage.QueryRead array =
        [|
            { ReferenceType = "Promotion"; PageSize = Grace.Actors.Services.promotionPageSize; Pages = pages }
        |]

    let promotionQueries (queries: RecordedReferenceStorage.QueryRead array) =
        queries
        |> Array.filter (fun query -> query.ReferenceType = "Promotion")


    /// The initial ordinary Promotion, then a PromotionSet that wrote 500 step Promotions and failed before it wrote a
    /// terminal. Get after reactivation pages past every step to the initial Promotion, reading no PromotionSet: no step
    /// is terminal-linked. Without the paged rebuild, the 500 newest steps hide the initial Promotion, the projection has
    /// no base, and Get refuses to return it.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RebuildAfterAFailedLargePromotionSetFindsTheOlderOrdinaryPromotion() =
        task {
            let initial = promotion 0L []
            let steps = promotionSetSteps (Guid.Parse("77777777-1197-4000-8000-0000000000b2")) 0L 500 false

            let! outcome, queries, promotionSetCalls, writes =
                getAfterReactivation (Array.append [| initial |] steps) (fun _ -> failwith "No step names its PromotionSet as terminal.")

            match outcome with
            | Ok branchDto ->
                Assert.That(branchDto.LatestPromotion.ReferenceId, Is.EqualTo(initial.ReferenceId), $"Queries read: {queries}")
                Assert.That(branchDto.BasedOn.ReferenceId, Is.EqualTo(initial.ReferenceId))
            | Error ex -> Assert.Fail($"Branch.Get failed after reactivation: {ex.Message}. Queries read: %A{queries}")

            Assert.That(promotionQueries queries, Is.EqualTo(onlyThePagedPromotionQuery 6), $"501 Promotions at 100 per page: %A{queries}")
            Assert.That(promotionSetCalls, Is.EqualTo(0))
            Assert.That(writes, Is.EqualTo(0), "Get writes no Branch history.")
        }

    /// A branch whose 250 Promotions are all ordinary. Get after reactivation finds the newest in one page of the paged
    /// Promotion query and reads no PromotionSet; nothing reads the rest of the history.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RebuildOnAnOrdinaryBranchReadsOnePromotionPage() =
        task {
            let promotions =
                [|
                    for second in 1L .. 250L -> promotion second []
                |]

            let newest = promotions[promotions.Length - 1]

            let! outcome, queries, promotionSetCalls, _ = getAfterReactivation promotions (fun _ -> failwith "Ordinary Promotions belong to no PromotionSet.")

            match outcome with
            | Ok branchDto -> Assert.That(branchDto.LatestPromotion.ReferenceId, Is.EqualTo(newest.ReferenceId))
            | Error ex -> Assert.Fail($"Branch.Get failed after reactivation: {ex.Message}.")

            Assert.That(promotionQueries queries, Is.EqualTo(onlyThePagedPromotionQuery 1), $"Exactly one Promotion query, one page: %A{queries}")

            Assert.That(queries |> Array.map (fun query -> query.Pages), Has.All.EqualTo(1), $"Every rebuild query reads one page: %A{queries}")

            Assert.That(promotionSetCalls, Is.EqualTo(0))
        }

    /// A latest-Promotion read returns the newest Promotion that qualifies wherever it sits: on the first page, on either
    /// side of the first page's end, or many pages on, including when a whole second of Promotions spans that end.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LatestReadFindsTheNewestQualifyingPromotionOnAnyPage() =
        task {
            // Three Promotions in each second, a tenth of a second apart, newest first.
            let newestFirst =
                [|
                    for index in 0..149 ->
                        let created = promotion (int64 (index / 3)) []
                        { created with CreatedAt = created.CreatedAt.Plus(Duration.FromMilliseconds(int64 (index % 3) * 100L)) }
                |]
                |> Array.rev

            let positions =
                [|
                    yield! [| 0..32 |]
                    yield! [| 98..102 |]
                    149
                |]

            for position in positions do
                let expected = newestFirst[position]

                let! latest, _ =
                    RecordedReferenceStorage.withStoredReferences newestFirst (fun () ->
                        Grace.Actors.Services.getLatestPromotionByPredicate repositoryId branchId (fun referenceDto ->
                            referenceDto.CreatedAt <= expected.CreatedAt))

                Assert.That(
                    latest
                    |> Option.map (fun referenceDto -> referenceDto.ReferenceId),
                    Is.EqualTo(Some expected.ReferenceId),
                    $"Newest qualifying Promotion at position {position}"
                )

            let! none, _ =
                RecordedReferenceStorage.withStoredReferences newestFirst (fun () ->
                    Grace.Actors.Services.getLatestPromotionByPredicate repositoryId branchId (fun _ -> false))

            Assert.That(none.IsNone, Is.True, "No Promotion qualifies.")
        }

    /// A main branch whose permissions are all off, with auto-rebase disabled and empty Commit, Checkpoint and Save slots,
    /// still has historical Promotions. Its latest-by-type read has no type to read, so it opens no query; Get after
    /// reactivation finds the newest Promotion through the paged Promotion query, which runs whatever the permissions.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RebuildFindsAPromotionAfterPromotionPermissionsAreDisabled() =
        task {
            let promotions =
                [|
                    for second in 1L .. 3L -> promotion second []
                |]

            let! outcome, queries, _, _ =
                getAfterReactivationWith
                    [||]
                    [
                        BranchEventType.EnabledAutoRebase false
                    ]
                    promotions
                    (fun _ -> failwith "Ordinary Promotions belong to no PromotionSet.")

            match outcome with
            | Ok branchDto ->
                Assert.That(branchDto.AutoRebaseEnabled, Is.False)
                Assert.That(branchDto.LatestPromotion.ReferenceId, Is.EqualTo(promotions[2].ReferenceId))
            | Error ex -> Assert.Fail($"Branch.Get failed after reactivation: {ex}. Queries read: %A{queries}")

            Assert.That(queries, Is.EqualTo(onlyThePagedPromotionQuery 1), $"One Promotion query and no latest-by-type query: %A{queries}")
        }

    /// A main branch promoted, saved, committed, and checkpointed, then had those types disabled. Its stored events don't
    /// seed the slots, so Get after reactivation reads the once-enabled types and keeps the live Reference a warm
    /// activation still names: one query for all three types together, plus the paged Promotion query.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RebuildKeepsLiveTypedReferencesAfterTheirTypesAreDisabled() =
        task {
            let typed referenceType seconds =
                { promotion seconds [] with ReferenceType = referenceType; ReferenceText = ReferenceText $"{referenceType} {seconds}" }

            let basePromotion = promotion 0L []
            let save = typed ReferenceType.Save 1L
            let commit = typed ReferenceType.Commit 2L
            let checkpoint = typed ReferenceType.Checkpoint 3L

            let! outcome, queries, _, _ =
                getAfterReactivationWith
                    [|
                        ReferenceType.Promotion
                        ReferenceType.Save
                        ReferenceType.Commit
                        ReferenceType.Checkpoint
                    |]
                    [
                        BranchEventType.EnabledSave false
                        BranchEventType.EnabledCommit false
                        BranchEventType.EnabledCheckpoint false
                        BranchEventType.EnabledAutoRebase false
                    ]
                    [|
                        basePromotion
                        save
                        commit
                        checkpoint
                    |]
                    (fun _ -> failwith "Ordinary Promotions belong to no PromotionSet.")

            match outcome with
            | Ok branchDto ->
                Assert.Multiple (fun () ->
                    Assert.That(
                        branchDto.SaveEnabled
                        || branchDto.CommitEnabled
                        || branchDto.CheckpointEnabled,
                        Is.False
                    )

                    Assert.That(branchDto.LatestSave.ReferenceId, Is.EqualTo(save.ReferenceId), "LatestSave lost its live Save.")
                    Assert.That(branchDto.LatestCommit.ReferenceId, Is.EqualTo(commit.ReferenceId), "LatestCommit lost its live Commit.")
                    Assert.That(branchDto.LatestCheckpoint.ReferenceId, Is.EqualTo(checkpoint.ReferenceId), "LatestCheckpoint lost its live Checkpoint."))
            | Error ex -> Assert.Fail($"Branch.Get failed after reactivation: {ex}. Queries read: %A{queries}")

            let typedQueries =
                queries
                |> Array.filter (fun query -> query.ReferenceType <> "Promotion")
                |> Array.map (fun query -> query.ReferenceType, query.Pages)

            Assert.That(typedQueries, Is.EqualTo([| "Commit+Checkpoint+Save", 1 |]), $"At most one extra query, for all three types: %A{queries}")
            Assert.That(promotionQueries queries, Is.EqualTo(onlyThePagedPromotionQuery 1), $"%A{queries}")
            Assert.That(queries.Length, Is.EqualTo(2), $"%A{queries}")
        }

    /// Get after reactivation answers with the newest live Reference of each type, whatever order the types were created in
    /// and however many newer References hide one of them. Each history mixes types unevenly, puts several References in the
    /// same second with fractions whose stored text sorts out of time order, and deletes some, including long newest runs.
    /// The expected answer comes from the whole history, not from any query.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RebuildNamesTheNewestLiveReferenceOfEachTypeInAnyHistory() =
        task {
            let types =
                [|
                    ReferenceType.Save
                    ReferenceType.Commit
                    ReferenceType.Checkpoint
                    ReferenceType.Tag
                    ReferenceType.External
                    ReferenceType.Rebase
                |]

            for seed in 1..150 do
                let random = Random(seed)
                let count = random.Next(0, 90)
                // A low exponent spreads the types evenly. A high one leaves some with a single old Reference or none.
                let skew = 1.0 + random.NextDouble() * 5.0
                let perSecond = random.Next(1, 8)
                let deletedNewest = if random.Next 3 = 0 then random.Next(0, count + 1) else 0
                let basePromotion = promotion 0L []

                let history =
                    [|
                        for index in 1..count do
                            let referenceType =
                                types[int (
                                    Math.Pow(random.NextDouble(), skew)
                                    * float types.Length
                                )]

                            let created = promotion (int64 (1 + index / perSecond)) []

                            let deleted = index > count - deletedNewest || random.Next 6 = 0

                            { created with
                                ReferenceType = referenceType
                                CreatedAt = created.CreatedAt.Plus(Duration.FromMilliseconds(int64 (random.Next 10) * 100L))
                                DeletedAt = if deleted then Some created.CreatedAt else None
                                Links =
                                    if referenceType = ReferenceType.Rebase then
                                        [
                                            ReferenceLinkType.BasedOn(Guid.NewGuid())
                                        ]
                                    else
                                        []
                            }
                    |]

                /// The newest live Reference among these, by creation time and then ReferenceId.
                let newest references =
                    references
                    |> Array.filter (fun (referenceDto: ReferenceDto) -> referenceDto.DeletedAt.IsNone)
                    |> Array.sortBy (fun referenceDto -> referenceDto.CreatedAt, referenceDto.ReferenceId)
                    |> Array.tryLast

                let newestId references =
                    newest references
                    |> Option.map (fun referenceDto -> referenceDto.ReferenceId)
                    |> Option.defaultValue ReferenceId.Empty

                let ofType referenceType =
                    history
                    |> Array.filter (fun referenceDto -> referenceDto.ReferenceType = referenceType)

                let expectedBase =
                    match newest (ofType ReferenceType.Rebase) with
                    | Some rebase ->
                        rebase.Links
                        |> Seq.pick (fun link ->
                            match link with
                            | ReferenceLinkType.BasedOn referenceId -> Some referenceId
                            | _ -> None)
                    | None -> basePromotion.ReferenceId

                let! outcome, queries, _, _ =
                    getAfterReactivationWith
                        [|
                            ReferenceType.Promotion
                            ReferenceType.Commit
                            ReferenceType.Checkpoint
                            ReferenceType.Save
                            ReferenceType.Tag
                            ReferenceType.External
                        |]
                        []
                        (Array.append [| basePromotion |] history)
                        (fun _ -> failwith "Ordinary Promotions belong to no PromotionSet.")

                match outcome with
                | Error ex -> Assert.Fail($"Seed {seed}: Branch.Get failed after reactivation: {ex}. Queries read: %A{queries}")
                | Ok branchDto ->
                    let answered =
                        [
                            branchDto.LatestSave.ReferenceId
                            branchDto.LatestCommit.ReferenceId
                            branchDto.LatestCheckpoint.ReferenceId
                            branchDto.LatestPromotion.ReferenceId
                            branchDto.LatestReference.ReferenceId
                            branchDto.BasedOn.ReferenceId
                        ]

                    let expected =
                        [
                            newestId (ofType ReferenceType.Save)
                            newestId (ofType ReferenceType.Commit)
                            newestId (ofType ReferenceType.Checkpoint)
                            basePromotion.ReferenceId
                            newestId (Array.append [| basePromotion |] history)
                            expectedBase
                        ]

                    Assert.That(
                        answered,
                        Is.EqualTo expected,
                        $"Seed {seed}, {count} References: Save, Commit, Checkpoint, Promotion, latest, base. Queries read: %A{queries}"
                    )
        }

    /// A Branch with few References answers Get after reactivation from two queries: one for its newest References of
    /// every type, and one for its Promotions. Types with no Reference add none, because the first query returned everything.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RebuildOfAShortHistoryOpensTwoQueries() =
        task {
            let save = { promotion 1L [] with ReferenceType = ReferenceType.Save }

            let! outcome, queries, _, _ =
                getAfterReactivationWith
                    [|
                        ReferenceType.Promotion
                        ReferenceType.Commit
                        ReferenceType.Checkpoint
                        ReferenceType.Save
                        ReferenceType.Tag
                    |]
                    []
                    [| promotion 0L []; save |]
                    (fun _ -> failwith "Ordinary Promotions belong to no PromotionSet.")

            match outcome with
            | Ok branchDto -> Assert.That(branchDto.LatestReference.ReferenceId, Is.EqualTo(save.ReferenceId))
            | Error ex -> Assert.Fail($"Branch.Get failed after reactivation: {ex}.")

            Assert.That(queries.Length, Is.EqualTo(2), $"%A{queries}")
        }

    /// A PromotionSet succeeded and recorded its terminal step, the branch's newest Promotion, over older ordinary
    /// Promotions. Get after reactivation projects the terminal step, reading the set once (Get and GetEvents).
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RebuildProjectsASucceededTerminalPromotion() =
        task {
            let promotionSetId = Guid.Parse("77777777-1197-4000-8000-0000000000b3")

            let ordinary =
                [|
                    for second in 1L .. 150L -> promotion second []
                |]

            let steps = promotionSetSteps promotionSetId 150L 5 true
            let terminal = steps[steps.Length - 1]

            let succeeded =
                { Grace.Types.PromotionSet.PromotionSetDto.Default with
                    PromotionSetId = promotionSetId
                    Status = Grace.Types.PromotionSet.PromotionSetStatus.Succeeded
                }

            let! outcome, queries, promotionSetCalls, _ = getAfterReactivation (Array.append ordinary steps) (fun _ -> succeeded, Some terminal.ReferenceId)

            match outcome with
            | Ok branchDto -> Assert.That(branchDto.LatestPromotion.ReferenceId, Is.EqualTo(terminal.ReferenceId))
            | Error ex -> Assert.Fail($"Branch.Get failed after reactivation: {ex.Message}. Queries read: %A{queries}")

            Assert.That(promotionQueries queries, Is.EqualTo(onlyThePagedPromotionQuery 1), $"%A{queries}")
            Assert.That(promotionSetCalls, Is.EqualTo(1), "Read status and terminal together.")
        }

/// #1191 through the real connect boundary route. A new repository's main branch keeps only Created in its durable
/// Branch stream, because the Reference actor records the initial Promotion. Default Connect selects that Promotion only
/// when the Branch's latest Promotion is the one Repository creation recorded, the same Branch read shows nothing
/// replayable, and its durable root is empty. The route reaches the Branch and
/// DirectoryVersion grains through the process-wide grain factory, so these run in the grain test process.
[<NonParallelizable>]
type FreshRepositoryDefaultConnectTests() =
    let repositoryId = Guid.Parse("11111111-1191-4000-8000-0000000000f1")
    let ownerId = Guid.Parse("22222222-1191-4000-8000-0000000000f1")
    let organizationId = Guid.Parse("33333333-1191-4000-8000-0000000000f1")
    let branchId = Grace.Actors.Repository.buildInitialWorkflowId "branch" repositoryId
    let emptyRootId = Grace.Actors.Repository.buildInitialWorkflowId "directory-version" repositoryId
    let laterRootId = Guid.Parse("55555555-1191-4000-8000-0000000000f1")
    let savedRootId = Guid.Parse("66666666-1191-4000-8000-0000000000f1")
    let noOrderedBoundary = "The selected root has no ordered Reference event boundary in this branch."
    let start = Instant.FromUtc(2026, 12, 7, 12, 0, 0)

    /// A durable root DirectoryVersion with the given files.
    let root directoryVersionId (sha256Hash: string) (blake3Hash: string) (files: FileVersion list) =
        DirectoryVersion.CreateWithHashes
            directoryVersionId
            ownerId
            organizationId
            repositoryId
            RootDirectoryPath
            (Sha256Hash sha256Hash)
            (Blake3Hash blake3Hash)
            (List<DirectoryVersionId>())
            (List<FileVersion>(files))
            0L

    let oneFile (name: string) =
        [
            FileVersion.CreateWithHashes (RelativePath name) (Sha256Hash $"{name}-sha256") (Blake3Hash $"{name}-blake3") String.Empty false 1L
        ]

    let emptyRoot = root emptyRootId "empty-root-sha256" "empty-root-blake3" []
    let laterRoot = root laterRootId "later-root-sha256" "later-root-blake3" (oneFile "later.txt")
    let savedRoot = root savedRootId "saved-root-sha256" "saved-root-blake3" (oneFile "saved.txt")

    /// A Reference on this branch, created the given number of seconds after the start, whose root and hashes are the
    /// given DirectoryVersion's.
    let reference referenceId referenceType (directoryVersion: DirectoryVersion) (seconds: int64) =
        { ReferenceDto.Default with
            ReferenceId = referenceId
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = directoryVersion.DirectoryVersionId
            Sha256Hash = directoryVersion.Sha256Hash
            Blake3Hash = directoryVersion.Blake3Hash
            ReferenceType = referenceType
            CreatedAt = start.Plus(Duration.FromSeconds seconds)
        }

    let initialPromotion = reference (Grace.Actors.Repository.buildInitialWorkflowId "promotion-reference" repositoryId) ReferenceType.Promotion emptyRoot 0L

    let save = reference (Guid.Parse("99999999-1191-4000-8000-0000000000f1")) ReferenceType.Save savedRoot 1L
    let laterPromotion = reference (Guid.Parse("44444444-1191-4000-8000-0000000000f1")) ReferenceType.Promotion laterRoot 2L

    let created =
        BranchEventType.Created(
            branchId,
            BranchName InitialBranchName,
            DefaultParentBranchId,
            ReferenceId.Empty,
            ownerId,
            organizationId,
            repositoryId,
            [|
                ReferenceType.Promotion
                ReferenceType.Tag
                ReferenceType.External
            |],
            ResourceVisibility.Private,
            ResourceOwnership.RepositoryOwned,
            UserId String.Empty
        )

    let promoted (referenceDto: ReferenceDto) =
        BranchEventType.Promoted(referenceDto, referenceDto.DirectoryId, referenceDto.Sha256Hash, referenceDto.Blake3Hash, referenceDto.ReferenceText)

    let saved (referenceDto: ReferenceDto) =
        BranchEventType.Saved(referenceDto, referenceDto.DirectoryId, referenceDto.Sha256Hash, referenceDto.Blake3Hash, referenceDto.ReferenceText)

    let branchEvent eventType =
        let metadata = EventMetadata.New "fresh-connect-1191" GraceSystemUser

        // Branch.Actor.ApplyEvent records the BasedOn Reference on Created before the event is applied or persisted.
        match eventType with
        | BranchEventType.Created _ -> metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize ReferenceDto.Default
        | _ -> ()

        ({ Event = eventType; Metadata = metadata }: BranchEvent)

    /// The Branch projection after every emitted event is applied in grain order.
    let projection (emitted: BranchEventType list) =
        emitted
        |> List.fold (fun dto eventType -> BranchDto.UpdateDto (branchEvent eventType) dto) BranchDto.Default

    let defaultParameters () = GetReferenceMaterializationBoundaryParameters()

    /// Runs the real GetReferenceMaterializationBoundary handler over these Branch and DirectoryVersion grains, as the
    /// signed-in caller when one is given, and returns the status, the body, and how many times the route read the
    /// Branch. Reading the Branch's events fails the test. The caller holds no RepositoryAdmin and no Branch-scope role.
    let runRouteAs
        (caller: string option)
        (parameters: GetReferenceMaterializationBoundaryParameters)
        (branchGet: unit -> Task<BranchDto>)
        (roots: DirectoryVersion list)
        =
        task {
            let branchGets = ref 0

            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        branchGets.Value <- branchGets.Value + 1
                        box (branchGet ())
                    | name -> failwith $"Unexpected Branch call {name}.")

            let directoryVersion (directoryVersionId: DirectoryVersionId) =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IDirectoryVersionActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" ->
                        let dto =
                            match roots
                                  |> List.tryFind (fun root -> root.DirectoryVersionId = directoryVersionId)
                                with
                            | Some root -> { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root }
                            | None -> Grace.Types.DirectoryVersion.DirectoryVersionDto.Default

                        box (Task.FromResult dto)
                    | name -> failwith $"Unexpected DirectoryVersion call {name}.")

            let branchTurns = SimulatedGrainTurns("branch", TimeSpan.FromSeconds 30.0)
            let directoryTurns = SimulatedGrainTurns("directoryversion", TimeSpan.FromSeconds 30.0)
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> branchTurns branchGrainId branch)
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IDirectoryVersionActor> then
                        let directoryVersionId = unbox<Guid> key
                        let grainId = GrainId.Create(GrainType.Create("directoryversion"), GrainIdKeyExtensions.CreateGuidKey(directoryVersionId))
                        box (ActorTestHarness.turnGated<IGatedDirectoryVersionActor> directoryTurns grainId (directoryVersion directoryVersionId))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            let evaluator =
                { new Grace.Server.Security.IGracePermissionEvaluator with
                    member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route check in the direct handler."
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected caller visibility check in the direct handler."
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."

                    member _.CheckAsync(_, _, _, _) =
                        Task.FromResult(Grace.Server.Security.Decided(Grace.Types.Authorization.Denied "The test caller has no Repository administration."))
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(evaluator)
                    .AddSingleton<Grace.Server.Security.IBranchScopeRoleReader>(
                        { new Grace.Server.Security.IBranchScopeRoleReader with
                            member _.ReadCandidatesAsync(_, _, _) = Task.FromResult Set.empty
                            member _.ReadAssignmentsAsync(_, _) = Task.FromResult []
                        }
                    )
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- "fresh-connect-1191"

            caller
            |> Option.iter (fun userId ->
                context.User <-
                    System.Security.Claims.ClaimsPrincipal(
                        System.Security.Claims.ClaimsIdentity(
                            [
                                System.Security.Claims.Claim(Grace.Server.Security.PrincipalMapper.GraceUserIdClaim, userId)
                            ],
                            "test"
                        )
                    ))

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            parameters.BranchId <- string branchId
            parameters.CorrelationId <- "fresh-connect-1191"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity("fresh-connect-1191")).Start()

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! _ = Grace.Server.Branch.GetReferenceMaterializationBoundary (fun context -> Task.FromResult(Some context)) context
                            ()
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory

            return context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()), branchGets.Value
        }

    /// Runs the route with no signed-in caller.
    let runRoute parameters branchGet roots = runRouteAs None parameters branchGet roots

    let decodeBoundary body =
        (Grace.Shared.Utilities.deserialize<GraceReturnValue<ReferenceMaterializationBoundaryDto>> body)
            .ReturnValue

    let parentBranchId = Guid.Parse("88888888-1191-4000-8000-0000000000f1")

    /// A Promotion on the parent branch, which a Rebase on this branch can name as its base.
    let parentPromotion (referenceId: ReferenceId) (directoryVersion: DirectoryVersion) (seconds: int64) =
        { reference referenceId ReferenceType.Promotion directoryVersion seconds with BranchId = parentBranchId }

    let parentPromotion1 = parentPromotion (Guid.Parse("88888888-1191-4000-8000-0000000000a1")) savedRoot 1L
    let parentPromotion2 = parentPromotion (Guid.Parse("88888888-1191-4000-8000-0000000000a2")) emptyRoot 3L

    /// A Rebase on this branch onto the given base, created the given number of seconds after the start. Like the Branch
    /// actor's Rebase, it carries its base's root and names its base.
    let rebaseOnto (target: ReferenceDto) (seconds: int64) =
        { reference (Guid.NewGuid()) ReferenceType.Rebase emptyRoot seconds with
            DirectoryId = target.DirectoryId
            Sha256Hash = target.Sha256Hash
            Blake3Hash = target.Blake3Hash
            Links =
                [
                    ReferenceLinkType.BasedOn target.ReferenceId
                ]
        }

    /// A Rebased transition, carrying its base the way Branch.Actor.ApplyEvent records it before applying the event.
    let rebased (target: ReferenceDto) =
        let branchEvent = branchEvent (BranchEventType.Rebased target.ReferenceId)
        branchEvent.Metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize target
        branchEvent

    /// The Branch projection after these Branch events are applied in grain order.
    let applied (events: BranchEvent list) =
        events
        |> List.fold (fun dto event -> BranchDto.UpdateDto event dto) BranchDto.Default

    /// Rebuilds a reactivated Branch the way Get does: from its durable Created-only state, the newest Reference of each
    /// reconstructed type, and the newest projectable Promotion. A Rebase's base is read by its ID.
    let rebuilt (events: BranchEvent list) (newest: ReferenceDto list) (latestPromotion: ReferenceDto) (bases: ReferenceDto list) =
        let durable = applied events
        let referenceTypes = Grace.Actors.Branch.projectionReconstructionReferenceTypes events durable

        let queried =
            newest
            |> List.filter (fun referenceDto ->
                referenceTypes
                |> Array.contains referenceDto.ReferenceType)
            |> List.map (fun referenceDto -> referenceDto.ReferenceType, referenceDto)
            |> readOnlyDict

        let readReference (referenceId: ReferenceId) =
            bases
            |> List.tryFind (fun referenceDto -> referenceDto.ReferenceId = referenceId)
            |> Option.defaultValue ReferenceDto.Default
            |> Task.FromResult

        (Grace.Actors.Branch.projectLatestReferences
            durable
            durable
            ReferenceId.Empty
            referenceTypes
            queried
            (Some latestPromotion)
            (fun promotionSetId -> failwith $"Unexpected read of PromotionSet {promotionSetId}.")
            readReference)
            .GetAwaiter()
            .GetResult()
        |> fst

    /// Default Connect through the real route after real Branch transitions: the Branch projection the transitions
    /// leave, over stored References. Default Connect reads the Branch once and opens one Rebase query, then offers the
    /// later of the latest Promotion and the newest Rebase, with its own cursor; on a tie the Promotion wins. Each case
    /// also records whether the Branch's own fields (BasedOn naming LatestPromotion) would have claimed no Rebase is newer;
    /// the rebase onto the Branch's own latest Promotion and the rebuild without auto-rebase show they can claim that
    /// wrongly, so the Rebase query always runs.
    [<TestCase("promote-then-rebase")>]
    [<TestCase("rebase-then-promote")>]
    [<TestCase("rebase-onto-parents-newer-promotion")>]
    [<TestCase("rebase-with-no-own-promotion")>]
    [<TestCase("initial-empty-base")>]
    [<TestCase("reactivation-rebuild")>]
    [<TestCase("reactivation-rebuild-without-auto-rebase")>]
    [<TestCase("undelete")>]
    [<TestCase("equal-created-at-rebase-applied-last")>]
    [<TestCase("equal-created-at-promotion-applied-last")>]
    [<TestCase("rebase-onto-own-latest-promotion")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DefaultConnectOffersTheLaterOfPromotionAndRebase(transition: string) =
        task {
            let createdEvent = branchEvent created
            let promotedEvent referenceDto = branchEvent (promoted referenceDto)

            // The projection the transition leaves, the stored References, the expected boundary Reference, and whether
            // BasedOn names LatestPromotion.
            let projectionAfter, stored, (expected: ReferenceDto), basedOnNamesLatestPromotion =
                match transition with
                | "promote-then-rebase" ->
                    let rebase = rebaseOnto parentPromotion1 3L

                    applied [ createdEvent
                              promotedEvent initialPromotion
                              promotedEvent laterPromotion
                              rebased parentPromotion1 ],
                    [
                        initialPromotion
                        laterPromotion
                        rebase
                    ],
                    rebase,
                    false
                | "rebase-then-promote" ->
                    let rebase = rebaseOnto parentPromotion1 1L

                    applied [ createdEvent
                              promotedEvent initialPromotion
                              rebased parentPromotion1
                              promotedEvent laterPromotion ],
                    [
                        initialPromotion
                        rebase
                        laterPromotion
                    ],
                    laterPromotion,
                    true
                | "rebase-onto-parents-newer-promotion" ->
                    let olderRebase = rebaseOnto parentPromotion1 1L
                    let newerRebase = rebaseOnto parentPromotion2 4L

                    applied [ createdEvent
                              promotedEvent initialPromotion
                              rebased parentPromotion1
                              promotedEvent laterPromotion
                              rebased parentPromotion2 ],
                    [
                        initialPromotion
                        olderRebase
                        laterPromotion
                        newerRebase
                    ],
                    newerRebase,
                    false
                | "rebase-with-no-own-promotion" ->
                    let rebase = rebaseOnto parentPromotion1 1L

                    applied [ createdEvent
                              rebased parentPromotion1 ],
                    [ rebase ],
                    rebase,
                    false
                | "initial-empty-base" ->
                    applied [ createdEvent
                              promotedEvent initialPromotion ],
                    [ initialPromotion ],
                    initialPromotion,
                    true
                | "reactivation-rebuild" ->
                    let rebase = rebaseOnto parentPromotion1 3L

                    rebuilt [ createdEvent ] [ laterPromotion; rebase ] laterPromotion [ parentPromotion1 ],
                    [
                        initialPromotion
                        laterPromotion
                        rebase
                    ],
                    rebase,
                    false
                | "reactivation-rebuild-without-auto-rebase" ->
                    let rebase = rebaseOnto parentPromotion1 3L

                    rebuilt
                        [
                            createdEvent
                            branchEvent (BranchEventType.EnabledAutoRebase false)
                        ]
                        [ laterPromotion; rebase ]
                        laterPromotion
                        [ parentPromotion1 ],
                    [
                        initialPromotion
                        laterPromotion
                        rebase
                    ],
                    rebase,
                    true
                | "undelete" ->
                    let rebase = rebaseOnto parentPromotion1 3L

                    applied [ createdEvent
                              promotedEvent initialPromotion
                              promotedEvent laterPromotion
                              rebased parentPromotion1
                              branchEvent (BranchEventType.LogicalDeleted(false, "test", false, None))
                              branchEvent BranchEventType.Undeleted ],
                    [
                        initialPromotion
                        laterPromotion
                        rebase
                    ],
                    rebase,
                    false
                | "equal-created-at-rebase-applied-last" ->
                    let rebase = rebaseOnto parentPromotion1 2L

                    applied [ createdEvent
                              promotedEvent initialPromotion
                              promotedEvent laterPromotion
                              rebased parentPromotion1 ],
                    [
                        initialPromotion
                        laterPromotion
                        rebase
                    ],
                    laterPromotion,
                    false
                | "equal-created-at-promotion-applied-last" ->
                    let rebase = rebaseOnto parentPromotion1 2L

                    applied [ createdEvent
                              promotedEvent initialPromotion
                              rebased parentPromotion1
                              promotedEvent laterPromotion ],
                    [
                        initialPromotion
                        rebase
                        laterPromotion
                    ],
                    laterPromotion,
                    true
                | "rebase-onto-own-latest-promotion" ->
                    let rebase = rebaseOnto laterPromotion 3L

                    applied [ createdEvent
                              promotedEvent initialPromotion
                              promotedEvent laterPromotion
                              rebased laterPromotion ],
                    [
                        initialPromotion
                        laterPromotion
                        rebase
                    ],
                    rebase,
                    true
                | other -> failwith $"Unknown transition {other}."

            let! (status, body, branchGets), container =
                RecordedReferenceStorage.withStoredReferences (List.toArray stored) (fun () ->
                    runRoute (defaultParameters ()) (fun () -> Task.FromResult projectionAfter) [ emptyRoot; laterRoot; savedRoot ])

            let queries = RecordedReferenceStorage.queriesRead container

            TestContext.Out.WriteLine(
                $"{transition}: BasedOn names LatestPromotion = {projectionAfter.BasedOn.ReferenceId = projectionAfter.LatestPromotion.ReferenceId
                                                                 && projectionAfter.LatestPromotion.ReferenceId
                                                                    <> ReferenceId.Empty}; offered {expected.ReferenceType}; queries %A{queries}"
            )

            Assert.That(status, Is.EqualTo(200), body)
            let boundary = decodeBoundary body

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        projectionAfter.LatestPromotion.ReferenceId
                        <> ReferenceId.Empty
                        && projectionAfter.BasedOn.ReferenceId = projectionAfter.LatestPromotion.ReferenceId,
                        Is.EqualTo(basedOnNamesLatestPromotion),
                        "Whether BasedOn names LatestPromotion after this transition."
                    )

                    Assert.That(boundary.DirectoryId, Is.EqualTo(expected.DirectoryId), $"{transition} offers the {expected.ReferenceType}.")
                    Assert.That(boundary.EventCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor expected.CreatedAt))
                    Assert.That(branchGets, Is.EqualTo(1))

                    Assert.That(
                        queries,
                        Is.EqualTo(
                            [|
                                ({ ReferenceType = "Rebase"; PageSize = 10; Pages = 1 }: RecordedReferenceStorage.QueryRead)
                            |]
                        ),
                        "Default Connect opens exactly one Rebase query and no other query."
                    ))
            )
        }

    /// The original HTTP 500 symptom through the full default Connect path. The real main Branch grain reactivates over a
    /// Created-only history, behind the initial Promotion and 500 newer steps of a PromotionSet that failed before
    /// writing a terminal. The route's Branch read runs the grain's Get, which rebuilds the projection with the paged
    /// Promotion query, so Connect offers the initial Promotion instead of failing on a Branch with no base.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DefaultConnectReachesTheReactivatedBranchBehindAFailedLargePromotionSet() =
        task {
            let failedSetId = Guid.Parse("77777777-1191-4000-8000-0000000000f3")

            let steps =
                [|
                    for step in 1..500 ->
                        { reference (Guid.NewGuid()) ReferenceType.Promotion laterRoot (int64 step) with
                            Links =
                                [
                                    ReferenceLinkType.IncludedInPromotionSet failedSetId
                                ]
                        }
                |]

            let branchDocument =
                StoredGrainDocument<List<BranchEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> document)),
                    (fun () -> List<BranchEvent>())
                )

            branchDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<BranchEvent>([ branchEvent created ]))))

            let reactivatedFactory =
                ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"The reactivated Branch makes no {grainInterface.Name} call here.")

            /// Reactivates the real Branch grain over its stored Created-only history and runs its Get.
            let reactivatedGet () =
                task {
                    let grain = Grace.Actors.Branch.BranchActor(branchDocument.Activate())

                    ActorTestHarness.attachGrain
                        grain
                        (GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId)))
                        reactivatedFactory
                        ignore

                    do! grain.OnActivateAsync CancellationToken.None

                    return!
                        (grain :> Grace.Actors.Interfaces.IBranchActor)
                            .Get "fresh-connect-1191"
                }

            let! (status, body, branchGets), container =
                RecordedReferenceStorage.withStoredReferences (Array.append [| initialPromotion |] steps) (fun () ->
                    runRoute (defaultParameters ()) reactivatedGet [ emptyRoot; laterRoot ])

            let queries = RecordedReferenceStorage.queriesRead container

            Assert.That(status, Is.EqualTo(200), $"{body} Queries: %A{queries}")
            let boundary = decodeBoundary body
            Assert.That(boundary.DirectoryId, Is.EqualTo(emptyRootId))
            Assert.That(boundary.EventCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor initialPromotion.CreatedAt))
            Assert.That(branchGets, Is.EqualTo(1))
            Assert.That(branchDocument.Writes, Is.EqualTo(0), "Neither the rebuild nor Connect writes Branch history.")

            Assert.That(
                queries
                |> Array.filter (fun query -> query.ReferenceType = "Promotion"),
                Is.EqualTo(
                    [|
                        ({ ReferenceType = "Promotion"; PageSize = Grace.Actors.Services.promotionPageSize; Pages = 6 }: RecordedReferenceStorage.QueryRead)
                    |]
                ),
                $"One paged Promotion query: %A{queries}"
            )

            Assert.That(
                queries
                |> Array.map (fun query -> query.ReferenceType)
                |> Array.filter (fun referenceType -> referenceType <> "Promotion"),
                Is.EqualTo([| "Tag+External+Rebase"; "Rebase" |]),
                $"The rebuild's one read of its other types, then default Connect's Rebase query: %A{queries}"
            )
        }

    /// The explicit Promotion selector is unchanged by the default's precedence: with a Rebase newer than every
    /// Promotion, it still offers the newest Promotion, reads the Branch once to authorize the caller (decision 37A),
    /// and opens no Rebase query.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExplicitPromotionSelectionIgnoresANewerRebase() =
        task {
            let rebase = rebaseOnto parentPromotion1 3L
            let parameters = GetReferenceMaterializationBoundaryParameters()
            parameters.ReferenceType <- "Promotion"

            let live =
                projection [ created
                             promoted initialPromotion
                             promoted laterPromotion ]

            let! (status, body, branchGets), container =
                RecordedReferenceStorage.withStoredReferences
                    [|
                        initialPromotion
                        laterPromotion
                        rebase
                    |]
                    (fun () -> runRoute parameters (fun () -> Task.FromResult live) [ emptyRoot; laterRoot; savedRoot ])

            Assert.That(status, Is.EqualTo(200), body)
            let boundary = decodeBoundary body
            Assert.That(boundary.DirectoryId, Is.EqualTo(laterRootId))
            Assert.That(boundary.EventCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor laterPromotion.CreatedAt))
            Assert.That(branchGets, Is.EqualTo(1))

            Assert.That(
                RecordedReferenceStorage.queriesRead container
                |> Array.map (fun query -> query.ReferenceType),
                Is.EqualTo([| "Promotion" |])
            )
        }

    /// A new repository's main branch: Repository creation records the initial Promotion on its Reference, and the
    /// Branch's Promotion slot names it. Default Connect gets the empty root with that Promotion's creation cursor from
    /// one Branch read and no Branch history, and replay accepts the cursor with nothing to send.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FreshRepositoryDefaultConnectRouteSelectsTheInitialPromotion() =
        task {
            let live =
                projection [ created
                             promoted initialPromotion ]

            let! status, body, branchGets = runRoute (defaultParameters ()) (fun () -> Task.FromResult live) [ emptyRoot ]

            Assert.That(BranchDto.IsValidPublicProjection live, Is.True, "The live Branch can return its projection.")
            Assert.That(status, Is.EqualTo(200), body)
            Assert.That(branchGets, Is.EqualTo(1))

            let boundary = decodeBoundary body
            Assert.That(boundary.RepositoryId, Is.EqualTo(repositoryId))
            Assert.That(boundary.BranchId, Is.EqualTo(branchId))
            Assert.That(boundary.DirectoryId, Is.EqualTo(emptyRootId))
            Assert.That(boundary.Sha256Hash, Is.EqualTo(emptyRoot.Sha256Hash))
            Assert.That(boundary.Blake3Hash, Is.EqualTo(emptyRoot.Blake3Hash))
            Assert.That(boundary.EventCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor initialPromotion.CreatedAt))

            match Grace.Server.Branch.replayReferenceEventsAfterCursor repositoryId branchId repositoryId branchId boundary.EventCursor [] [] with
            | Ok replay ->
                Assert.That(replay.Events, Is.Empty)
                Assert.That(replay.ScannedThroughCursor, Is.EqualTo(boundary.EventCursor))
            | Error failure -> Assert.Fail($"The fresh-connect cursor was rejected: {failure}.")
        }

    /// A Save and then a later Promotion land before Connect reads the Branch. Default Connect takes the later Promotion
    /// with its own creation cursor, so Watch never replays the older Save over the root the client materialized.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.DefaultConnectAfterASaveAndALaterPromotionNeverReplaysTheSave() =
        task {
            let atGet =
                projection [ created
                             promoted initialPromotion
                             saved save
                             promoted laterPromotion ]

            let! status, body, branchGets = runRoute (defaultParameters ()) (fun () -> Task.FromResult atGet) [ emptyRoot; laterRoot; savedRoot ]

            Assert.That(status, Is.EqualTo(200), body)
            Assert.That(branchGets, Is.EqualTo(1))

            let boundary = decodeBoundary body
            Assert.That(boundary.DirectoryId, Is.EqualTo(laterRootId))
            Assert.That(boundary.EventCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor laterPromotion.CreatedAt))

            match
                Grace.Server.Branch.replayReferenceEventsAfterCursor
                    repositoryId
                    branchId
                    repositoryId
                    branchId
                    boundary.EventCursor
                    [ save, "connect-save" ]
                    [ atGet.LatestSave ]
                with
            | Ok replay -> Assert.That(replay.Events, Is.Empty)
            | Error failure -> Assert.Fail($"The later Promotion's cursor was rejected: {failure}.")
        }

    /// The explicit Promotion selector through the real route, over stored rows: the initial Promotion, then 500 steps of
    /// a PromotionSet that failed before writing a terminal. The route opens one Promotion query, newest first, in
    /// 100-row pages from the Repository and Reference prefix, with no TOP; it reads all six pages to reach the initial Promotion
    /// and offers it, after one Branch read that authorizes the caller (decision 37A).
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExplicitPromotionRoutePagesOneBoundedPartitionQuery() =
        task {
            let failedSetId = Guid.Parse("77777777-1191-4000-8000-0000000000f2")

            let steps =
                [|
                    for step in 1..500 ->
                        { reference (Guid.NewGuid()) ReferenceType.Promotion laterRoot (int64 step) with
                            Links =
                                [
                                    ReferenceLinkType.IncludedInPromotionSet failedSetId
                                ]
                        }
                |]

            let parameters = GetReferenceMaterializationBoundaryParameters()
            parameters.ReferenceType <- "Promotion"

            let live =
                projection [ created
                             promoted initialPromotion ]

            let! (status, body, branchGets), container =
                RecordedReferenceStorage.withStoredReferences (Array.append [| initialPromotion |] steps) (fun () ->
                    runRoute parameters (fun () -> Task.FromResult live) [ emptyRoot ])

            let queries = RecordedReferenceStorage.queriesRead container

            Assert.That(status, Is.EqualTo(200), body)
            Assert.That(branchGets, Is.EqualTo(1))
            let boundary = decodeBoundary body
            Assert.That(boundary.DirectoryId, Is.EqualTo(emptyRootId))
            Assert.That(boundary.EventCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor initialPromotion.CreatedAt))

            Assert.That(
                queries,
                Is.EqualTo(
                    [|
                        ({ ReferenceType = "Promotion"; PageSize = Grace.Actors.Services.promotionPageSize; Pages = 6 }: RecordedReferenceStorage.QueryRead)
                    |]
                )
            )

            Assert.That(container.Received[0].QueryText, Does.Not.Match(@"\bTOP\b"), "The paged Promotion query never caps its rows.")

            let parameters =
                container.Received[ 0 ].GetQueryParameters()
                |> Seq.map (fun struct (name, value) -> name, string value)
                |> Map.ofSeq

            Assert.That(parameters["@partitionKey"], Is.EqualTo(string repositoryId))
            Assert.That(parameters["@grainType"], Is.EqualTo(Grace.Actors.Constants.StateName.Reference))
        }

    /// An explicit selector on a contributor-owned private Branch (decision 37A). An outside reader with no Repository
    /// administration and no Branch-scope role gets the answer a missing Branch gets, after one Branch read and before
    /// any Reference query. The Branch's creator gets the newest Promotion, as an authorized selection always has.
    [<TestCase("outside-reader")>]
    [<TestCase("creator")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExplicitSelectorAuthorizesTheCallerAgainstTheBranchBeforeSelecting(caller: string) =
        task {
            let creatorUserId = "creator-1313"

            let contributorCreated =
                BranchEventType.Created(
                    branchId,
                    BranchName "contributor-1313",
                    DefaultParentBranchId,
                    ReferenceId.Empty,
                    ownerId,
                    organizationId,
                    repositoryId,
                    [| ReferenceType.Promotion |],
                    ResourceVisibility.Private,
                    ResourceOwnership.ContributorOwned,
                    UserId creatorUserId
                )

            let live =
                projection [ contributorCreated
                             promoted initialPromotion
                             promoted laterPromotion ]

            let parameters = GetReferenceMaterializationBoundaryParameters()
            parameters.ReferenceType <- "Promotion"
            let callerUserId = if caller = "creator" then creatorUserId else "outsider-1313"

            let! (status, body, branchGets), container =
                RecordedReferenceStorage.withStoredReferences [| initialPromotion; laterPromotion |] (fun () ->
                    runRouteAs (Some callerUserId) parameters (fun () -> Task.FromResult live) [ emptyRoot; laterRoot ])

            let queries = RecordedReferenceStorage.queriesRead container
            Assert.That(branchGets, Is.EqualTo(1))

            if caller = "creator" then
                Assert.That(status, Is.EqualTo(200), body)
                let boundary = decodeBoundary body
                Assert.That(boundary.DirectoryId, Is.EqualTo(laterRootId))
                Assert.That(boundary.EventCursor, Is.EqualTo(Grace.Server.Branch.referenceEventCursor laterPromotion.CreatedAt))

                Assert.That(
                    queries
                    |> Array.map (fun query -> query.ReferenceType),
                    Is.EqualTo([| "Promotion" |])
                )
            else
                Assert.That(status, Is.EqualTo(404), body)

                Assert.That(
                    (Grace.Shared.Utilities.deserialize<GraceError> body)
                        .Error,
                    Is.EqualTo(Grace.Server.Security.EntityNotFound.Message)
                )

                Assert.That(queries, Is.Empty, "No Reference is selected for a caller who can't observe the Branch.")
        }

    /// A reactivated main branch whose Promotion query found nothing folds to a projection Branch.Get refuses to return.
    /// The route answers "no boundary", not a server error.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.IncompleteBranchProjectionGivesNoBoundary() =
        task {
            let incomplete = projection [ created ]

            let refuse () =
                Task.FromException<BranchDto>(InvalidOperationException($"Branch '{branchId}' cannot be returned with incomplete or mismatched References."))

            let! status, body, branchGets = runRoute (defaultParameters ()) refuse [ emptyRoot ]

            Assert.That(BranchDto.IsValidPublicProjection incomplete, Is.False, "Branch.Get refuses this projection.")
            Assert.That(status, Is.EqualTo(400), body)
            Assert.That(body, Does.Contain(noOrderedBoundary))
            Assert.That(branchGets, Is.EqualTo(1))
        }

/// Drives the real Branch grain through its normal command entry point with an exact Save retry.
[<NonParallelizable>]
type BranchExactSaveRetryTests() =
    let repositoryId = Guid.Parse("11111111-1197-4000-8000-0000000000a1")
    let ownerId = Guid.Parse("22222222-1197-4000-8000-0000000000a1")
    let organizationId = Guid.Parse("33333333-1197-4000-8000-0000000000a1")
    let branchId = Guid.Parse("44444444-1197-4000-8000-0000000000a1")
    let saveReferenceId = Guid.Parse("55555555-1197-4000-8000-0000000000a1")
    let directoryVersionId = Guid.Parse("66666666-1197-4000-8000-0000000000a1")
    let sha256Hash = Sha256Hash "exact-retry-sha256"
    let blake3Hash = Blake3Hash "exact-retry-blake3"
    let correlationId = "exact-save-retry-1197"

    /// The Promotion the branch is based on, created before the Save.
    let basedOn =
        { ReferenceDto.Default with
            ReferenceId = Guid.Parse("77777777-1197-4000-8000-0000000000a1")
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = Guid.Parse("88888888-1197-4000-8000-0000000000a1")
            Sha256Hash = Sha256Hash "based-on-sha256"
            Blake3Hash = Blake3Hash "based-on-blake3"
            ReferenceType = ReferenceType.Promotion
            CreatedAt = Instant.FromUtc(2026, 12, 7, 12, 0, 0)
        }

    /// The Branch's stored Created event, which names its base the way Branch.Actor.ApplyEvent records it.
    let createdEvent () =
        let metadata = EventMetadata.New "exact-save-retry-created" GraceSystemUser
        metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize basedOn

        ({
             Event =
                 BranchEventType.Created(
                     branchId,
                     BranchName "exact-retry",
                     DefaultParentBranchId,
                     basedOn.ReferenceId,
                     ownerId,
                     organizationId,
                     repositoryId,
                     [| ReferenceType.Save |],
                     ResourceVisibility.Public,
                     ResourceOwnership.RepositoryOwned,
                     UserId String.Empty
                 )
             Metadata = metadata
         }: BranchEvent)

    let save () = BranchCommand.Save(saveReferenceId, directoryVersionId, sha256Hash, blake3Hash, ReferenceText "exact retry", None)

    /// Two identical Save requests reach the real Branch grain's Handle with the same ReferenceId and correlation. Both
    /// succeed, the Branch's stored history isn't written or changed, and replay from the Branch's base returns the
    /// Save exactly once, from the query and the Branch's Save slot together.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ExactSaveRetryThroughHandleWritesNoBranchHistoryAndReplaysOnce() =
        task {
            let branchDocument =
                StoredGrainDocument<List<BranchEvent>>(
                    (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                    (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> document)),
                    (fun () -> List<BranchEvent>())
                )

            branchDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<BranchEvent>([ createdEvent () ]))))
            let storedBefore = unbox<string> branchDocument.Document.Value

            // Reference Created publication needs Service Bus, which the grain test process doesn't have, so a recording
            // Reference grain stands in. It stores the first Create and answers a repeated Create with what it stored.
            let references = Dictionary<ReferenceId, ReferenceDto>()
            references[basedOn.ReferenceId] <- basedOn

            let referenceGrain (referenceId: ReferenceId) =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Exists" -> box (Task.FromResult(references.ContainsKey referenceId))
                    | "Get" ->
                        match references.TryGetValue referenceId with
                        | true, referenceDto -> box (Task.FromResult referenceDto)
                        | _ -> box (Task.FromResult ReferenceDto.Default)
                    | "Handle" ->
                        match arguments[0] :?> ReferenceCommand with
                        | ReferenceCommand.Create (createdId,
                                                   createdOwnerId,
                                                   createdOrganizationId,
                                                   createdRepositoryId,
                                                   createdBranchId,
                                                   directoryId,
                                                   createdSha256Hash,
                                                   createdBlake3Hash,
                                                   referenceType,
                                                   referenceText,
                                                   links,
                                                   _) ->
                            if not (references.ContainsKey createdId) then
                                references[createdId] <- { ReferenceDto.Default with
                                                             ReferenceId = createdId
                                                             OwnerId = createdOwnerId
                                                             OrganizationId = createdOrganizationId
                                                             RepositoryId = createdRepositoryId
                                                             BranchId = createdBranchId
                                                             DirectoryId = directoryId
                                                             Sha256Hash = createdSha256Hash
                                                             Blake3Hash = createdBlake3Hash
                                                             ReferenceType = referenceType
                                                             ReferenceText = referenceText
                                                             Links = links
                                                             CreatedAt = basedOn.CreatedAt.Plus(Duration.FromSeconds 1L)
                                                             UpdatedAt = Some(basedOn.CreatedAt.Plus(Duration.FromSeconds 1L))
                                                         }

                            box (Task.FromResult(Ok(GraceReturnValue.Create references[createdId] correlationId): GraceResult<ReferenceDto>))
                        | other -> failwith $"Unexpected Reference command {other}."
                    | name -> failwith $"Unexpected Reference call {name}.")

            let referenceTurns = SimulatedGrainTurns("referenceactor", TimeSpan.FromSeconds 30.0)

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        let referenceId = unbox<Guid> key
                        let grainId = GrainId.Create(GrainType.Create("referenceactor"), GrainIdKeyExtensions.CreateGuidKey(referenceId))
                        box (ActorTestHarness.turnGated<IGatedReferenceActor> referenceTurns grainId (referenceGrain referenceId))
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            /// Starts one activation of the real Branch grain over its stored document, as Orleans does.
            let activateBranch () =
                let grain = Grace.Actors.Branch.BranchActor(branchDocument.Activate())

                ActorTestHarness.attachGrain grain (GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))) factory ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain :> Grace.Actors.Interfaces.IBranchActor

            let observed = ref None

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let branch = activateBranch ()
                        let! first = branch.Handle (save ()) (EventMetadata.New correlationId "user:test")
                        let! retry = branch.Handle (save ()) (EventMetadata.New correlationId "user:test")
                        let! afterRetry = branch.Get correlationId
                        observed.Value <- Some(first, retry, afterRetry)
                    }
                    :> Task)

            let first, retry, afterRetry = observed.Value.Value

            let replay =
                Grace.Server.Branch.replayReferenceEventsAfterCursor
                    repositoryId
                    branchId
                    repositoryId
                    branchId
                    (Grace.Server.Branch.referenceEventCursor basedOn.CreatedAt)
                    [
                        references[saveReferenceId], "retried-save"
                    ]
                    [
                        afterRetry.LatestSave
                        afterRetry.LatestCommit
                        afterRetry.LatestCheckpoint
                    ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(first |> Result.isOk, Is.True, $"{first}")
                    Assert.That(retry |> Result.isOk, Is.True, $"{retry}")

                    // Both results name the Save's Reference and its Branch, and no Branch event, since neither wrote one.
                    for result in [ first; retry ] do
                        match result with
                        | Ok returnValue ->
                            Assert.That(
                                returnValue.Properties
                                |> Seq.map (fun property -> $"{property.Key}={property.Value}")
                                |> Seq.sort
                                |> Seq.toArray,
                                Is.EqualTo(
                                    [|
                                        $"{nameof BranchId}={branchId}"
                                        $"{nameof BranchName}=exact-retry"
                                        $"{nameof ParentBranchId}={DefaultParentBranchId}"
                                        $"{nameof ReferenceId}={saveReferenceId}"
                                        $"{nameof RepositoryId}={repositoryId}"
                                    |]
                                )
                            )
                        | Error _ -> ()

                    Assert.That(branchDocument.Writes, Is.EqualTo(0), "Neither Save writes the Branch's stored history.")
                    Assert.That(unbox<string> branchDocument.Document.Value, Is.EqualTo(storedBefore))
                    Assert.That(afterRetry.LatestSave.ReferenceId, Is.EqualTo(saveReferenceId))

                    match replay with
                    | Ok replayed ->
                        Assert.That(
                            replayed.Events
                            |> Array.map (fun replayEvent -> replayEvent.Reference.ReferenceId),
                            Is.EqualTo([| saveReferenceId |])
                        )
                    | Error failure -> Assert.Fail($"Expected replay success, got {failure}."))
            )
        }

/// One Branch's stored history, Reference grains and latest-Reference query for driving the real Branch grain across
/// turns and activations (#1189). The Branch was created on `creationBase` with Save and Promotion enabled and then
/// enabled auto-rebase, so recomputation reads Rebases. Each Reference the grain creates is one second newer than the
/// last. A Rebase named in `LoseResponseOf` is stored but its caller sees a failure, as when a response is lost. The
/// query returns every stored Reference except those `HiddenFromQuery` names, as when it hasn't caught up.
type RebaseRetryWorld(repositoryId: RepositoryId, branchId: BranchId, creationBase: ReferenceDto, parentReferences: ReferenceDto list) =
    let references = Dictionary<ReferenceId, ReferenceDto>()
    let loseResponseOf = HashSet<ReferenceId>()
    let hiddenFromQuery = HashSet<ReferenceId>()
    let mutable clock = creationBase.CreatedAt.Plus(Duration.FromMinutes 1L)

    let branchDocument =
        StoredGrainDocument<List<BranchEvent>>(
            (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
            (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<BranchEvent>> (unbox<string> document)),
            (fun () -> List<BranchEvent>())
        )

    do
        for referenceDto in creationBase :: parentReferences do
            references[referenceDto.ReferenceId] <- referenceDto

        let createdMetadata = EventMetadata.New "rebase-retry-created" GraceSystemUser
        createdMetadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize creationBase

        let created: BranchEvent =
            {
                Event =
                    BranchEventType.Created(
                        branchId,
                        BranchName "rebase-retry",
                        creationBase.BranchId,
                        creationBase.ReferenceId,
                        creationBase.OwnerId,
                        creationBase.OrganizationId,
                        repositoryId,
                        [|
                            ReferenceType.Promotion
                            ReferenceType.Save
                        |],
                        ResourceVisibility.Public,
                        ResourceOwnership.RepositoryOwned,
                        UserId String.Empty
                    )
                Metadata = createdMetadata
            }

        let autoRebase: BranchEvent =
            { Event = BranchEventType.EnabledAutoRebase true; Metadata = EventMetadata.New "rebase-retry-auto-rebase" GraceSystemUser }

        branchDocument.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<BranchEvent>([ created; autoRebase ]))))

    /// Stores a Create the first time, one second after the previous one, and answers a repeat with what it stored.
    let create referenceCommand =
        match referenceCommand with
        | ReferenceCommand.Create (createdId,
                                   createdOwnerId,
                                   createdOrganizationId,
                                   createdRepositoryId,
                                   createdBranchId,
                                   directoryId,
                                   createdSha256Hash,
                                   createdBlake3Hash,
                                   referenceType,
                                   referenceText,
                                   links,
                                   _) ->
            if not (references.ContainsKey createdId) then
                clock <- clock.Plus(Duration.FromSeconds 1L)

                references[createdId] <- { ReferenceDto.Default with
                                             ReferenceId = createdId
                                             OwnerId = createdOwnerId
                                             OrganizationId = createdOrganizationId
                                             RepositoryId = createdRepositoryId
                                             BranchId = createdBranchId
                                             DirectoryId = directoryId
                                             Sha256Hash = createdSha256Hash
                                             Blake3Hash = createdBlake3Hash
                                             ReferenceType = referenceType
                                             ReferenceText = referenceText
                                             Links = links
                                             CreatedAt = clock
                                             UpdatedAt = Some clock
                                         }

                createdId, true
            else
                createdId, false
        | other -> failwith $"Unexpected Reference command {other}."

    let referenceTurns = SimulatedGrainTurns("referenceactor", TimeSpan.FromSeconds 30.0)

    /// A recording Reference grain over the stored References. Reference publication needs Service Bus, which the grain
    /// test process doesn't have.
    let referenceGrain (referenceId: ReferenceId) =
        ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo arguments ->
            match methodInfo.Name with
            | "Exists" -> box (Task.FromResult(references.ContainsKey referenceId))
            | "Get" ->
                match references.TryGetValue referenceId with
                | true, referenceDto -> box (Task.FromResult referenceDto)
                | _ -> box (Task.FromResult ReferenceDto.Default)
            | "Handle" ->
                let createdId, isNew = create (arguments[0] :?> ReferenceCommand)

                if isNew && loseResponseOf.Contains createdId then
                    box (Task.FromException<GraceResult<ReferenceDto>>(TimeoutException "The Reference was stored but its response was lost."))
                else
                    box (Task.FromResult(Ok(GraceReturnValue.Create references[createdId] "rebase-retry"): GraceResult<ReferenceDto>))
            | name -> failwith $"Unexpected Reference call {name}.")

    let grainFactory =
        ActorTestHarness.grainFactory (fun grainInterface key ->
            if grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                let referenceId = unbox<Guid> key
                let grainId = GrainId.Create(GrainType.Create("referenceactor"), GrainIdKeyExtensions.CreateGuidKey(referenceId))
                box (ActorTestHarness.turnGated<IGatedReferenceActor> referenceTurns grainId (referenceGrain referenceId))
            else
                failwith $"Unexpected grain {grainInterface.Name}.")

    /// Rebases whose Create is stored but whose caller sees a failure.
    member _.LoseResponseOf = loseResponseOf

    /// References the latest-Reference query doesn't return yet.
    member _.HiddenFromQuery = hiddenFromQuery

    /// The Reference stored under an ID.
    member _.Reference referenceId = references[referenceId]

    /// How many times the Branch's stored history was written.
    member _.BranchWrites = branchDocument.Writes

    /// Runs `body` with the actor context and the latest-Reference query pointed at this world. `activate` starts a
    /// new activation of the real Branch grain over its stored history, as Orleans does after deactivation.
    member _.Run(body: (unit -> Grace.Actors.Interfaces.IBranchActor) -> Task) =
        task {

            let activate () =
                let grain = Grace.Actors.Branch.BranchActor(branchDocument.Activate())

                ActorTestHarness.attachGrain
                    grain
                    (GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId)))
                    grainFactory
                    ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain :> Grace.Actors.Interfaces.IBranchActor

            let container =
                Grace.Server.Unit.Tests.RecordingReferenceContainer (fun queryDefinition options ->
                    let visible =
                        references.Values
                        |> Seq.filter (fun referenceDto ->
                            referenceDto.BranchId = branchId
                            && not (hiddenFromQuery.Contains referenceDto.ReferenceId))
                        |> Seq.toArray

                    RecordedReferenceStorage.answer visible queryDefinition options)

            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container
                do! ActorTestHarness.withActorContext grainFactory (fun () -> body activate)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer
        }

/// Drives the real Branch grain's Handle and Get through Rebases, exact Rebase retries, a Save and a Promotion, across
/// turns and activations, while the latest-Reference query lags (#1189, Decision 33A). A retried Rebase is compared with
/// the latest Rebase the activation knows; a later Promotion keeps the base; a newer Save doesn't decide it.
[<NonParallelizable>]
type BranchRebaseRetryAcrossTurnsTests() =
    let repositoryId = Guid.Parse("11111111-1189-4000-8000-0000000033a0")
    let ownerId = Guid.Parse("22222222-1189-4000-8000-0000000033a0")
    let organizationId = Guid.Parse("33333333-1189-4000-8000-0000000033a0")
    let branchId = Guid.Parse("44444444-1189-4000-8000-0000000033a0")
    let parentBranchId = Guid.Parse("55555555-1189-4000-8000-0000000033a0")
    let start = Instant.FromUtc(2026, 12, 20, 12, 0, 0)

    let firstRebaseId = Guid.Parse("c1c1c1c1-1189-4000-8000-0000000033a0")
    let secondRebaseId = Guid.Parse("c2c2c2c2-1189-4000-8000-0000000033a0")
    let saveId = Guid.Parse("d1d1d1d1-1189-4000-8000-0000000033a0")
    let promotionId = Guid.Parse("e1e1e1e1-1189-4000-8000-0000000033a0")

    /// A Promotion on the parent Branch that this Branch can be created or rebased on.
    let parentPromotion (identity: string) (seconds: int64) =
        let at = start.Plus(Duration.FromSeconds seconds)

        { ReferenceDto.Default with
            ReferenceId = Guid.Parse identity
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = parentBranchId
            DirectoryId = Guid.Parse identity
            Sha256Hash = Sha256Hash $"parent-sha256-{seconds}"
            Blake3Hash = Blake3Hash $"parent-blake3-{seconds}"
            ReferenceType = ReferenceType.Promotion
            ReferenceText = ReferenceText $"parent promotion {seconds}"
            CreatedAt = at
            UpdatedAt = Some at
        }

    let creationBase = parentPromotion "b0b0b0b0-1189-4000-8000-0000000033a0" 0L
    let firstBase = parentPromotion "b1b1b1b1-1189-4000-8000-0000000033a0" 1L
    let secondBase = parentPromotion "b2b2b2b2-1189-4000-8000-0000000033a0" 2L

    let newWorld () = RebaseRetryWorld(repositoryId, branchId, creationBase, [ firstBase; secondBase ])

    let metadata (correlationId: string) = EventMetadata.New correlationId "user:test"

    let rebase referenceId (target: ReferenceDto) = BranchCommand.Rebase(referenceId, target.ReferenceId)

    let save () =
        BranchCommand.Save(
            saveId,
            Guid.Parse("d2d2d2d2-1189-4000-8000-0000000033a0"),
            Sha256Hash "save-sha256",
            Blake3Hash "save-blake3",
            ReferenceText "save",
            None
        )

    let promote () =
        BranchCommand.Promote(
            promotionId,
            Guid.Parse("e2e2e2e2-1189-4000-8000-0000000033a0"),
            Sha256Hash "promotion-sha256",
            Blake3Hash "promotion-blake3",
            ReferenceText "promotion",
            None,
            ReferenceId.Empty
        )

    /// Handles a command and fails the test unless the outcome is the expected one.
    let handle (branch: Grace.Actors.Interfaces.IBranchActor) command (correlationId: string) (expectOk: bool) =
        task {
            let! result = branch.Handle command (metadata correlationId)
            Assert.That(Result.isOk result, Is.EqualTo(expectOk), $"{correlationId}: {result}")
        }

    /// Rebases onto the first base, then onto the second, whose Rebase is stored but whose response is lost, so this
    /// activation still has the first Rebase's base. Then `between` runs and a Get recomputes, so the next Get returns
    /// what the exact retry of the second Rebase decided rather than another recomputation. Returns the Get before the
    /// retry and the Get after it.
    let rebaseLoseSecondThenRetry (world: RebaseRetryWorld) (branch: Grace.Actors.Interfaces.IBranchActor) (between: unit -> Task) =
        task {
            world.LoseResponseOf.Add secondRebaseId |> ignore
            do! handle branch (rebase firstRebaseId firstBase) "rebase-first" true
            do! handle branch (rebase secondRebaseId secondBase) "rebase-second" false
            do! between ()
            let! beforeRetry = branch.Get "get-before-retry"
            do! handle branch (rebase secondRebaseId secondBase) "rebase-second-retry" true
            let! afterRetry = branch.Get "get-after-retry"
            return beforeRetry, afterRetry
        }

    /// A Save made after the second Rebase records work and doesn't decide the base: the exact retry of the second
    /// Rebase, newer than the first Rebase the Branch knows, moves BasedOn to the second base while the query still
    /// returns the first Rebase.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.NewerSaveDoesNotStopTheRetriedRebaseFromSettingTheBase() =
        task {
            let world = newWorld ()
            world.HiddenFromQuery.Add secondRebaseId |> ignore
            let observed = ref (BranchDto.Default, BranchDto.Default)

            do!
                world.Run (fun activate ->
                    task {
                        let branch = activate ()
                        let! observedGets = rebaseLoseSecondThenRetry world branch (fun () -> handle branch (save ()) "save-after-second-rebase" true)
                        observed.Value <- observedGets
                    })

            let beforeRetry, afterRetry = observed.Value
            Assert.That(beforeRetry.BasedOn.ReferenceId, Is.EqualTo(firstBase.ReferenceId))
            Assert.That(beforeRetry.LatestReference.ReferenceId, Is.EqualTo(saveId))
            Assert.That(world.Reference(saveId).CreatedAt, Is.GreaterThan(world.Reference(secondRebaseId).CreatedAt))
            Assert.That(afterRetry.LatestSave.ReferenceId, Is.EqualTo(saveId))
            Assert.That(afterRetry.BasedOn.ReferenceId, Is.EqualTo(secondBase.ReferenceId), "The newer Save decided the Branch base.")
            Assert.That(world.BranchWrites, Is.EqualTo(0), "Rebase, Save and the retry write no Branch history.")
        }

    /// Control: a Promotion made after the second Rebase takes precedence, so the exact retry of the second Rebase leaves
    /// BasedOn on the Promotion.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.LaterPromotionKeepsTheBaseOverTheRetriedRebase() =
        task {
            let world = newWorld ()
            world.HiddenFromQuery.Add secondRebaseId |> ignore
            let observed = ref (BranchDto.Default, BranchDto.Default)

            do!
                world.Run (fun activate ->
                    task {
                        let branch = activate ()
                        let! observedGets = rebaseLoseSecondThenRetry world branch (fun () -> handle branch (promote ()) "promote-after-second-rebase" true)
                        observed.Value <- observedGets
                    })

            let beforeRetry, afterRetry = observed.Value
            Assert.That(beforeRetry.BasedOn.ReferenceId, Is.EqualTo(promotionId))
            Assert.That(world.Reference(promotionId).CreatedAt, Is.GreaterThan(world.Reference(secondRebaseId).CreatedAt))
            Assert.That(afterRetry.LatestPromotion.ReferenceId, Is.EqualTo(promotionId))
            Assert.That(afterRetry.BasedOn.ReferenceId, Is.EqualTo(promotionId), "The retried Rebase replaced a later Promotion as the base.")
        }

    /// After reactivation, the first Get learns the second Rebase from the query, so an exact retry of the older first
    /// Rebase doesn't move BasedOn back. The Get after the retry doesn't recompute, so it shows what the retry decided.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetryOfAnOlderRebaseAfterReactivationKeepsTheBaseTheQueryRestored() =
        task {
            let world = newWorld ()
            let observed = ref (BranchDto.Default, BranchDto.Default)

            do!
                world.Run (fun activate ->
                    task {
                        let first = activate ()
                        do! handle first (rebase firstRebaseId firstBase) "rebase-first" true
                        do! handle first (rebase secondRebaseId secondBase) "rebase-second" true

                        let reactivated = activate ()
                        let! restored = reactivated.Get "get-after-reactivation"
                        do! handle reactivated (rebase firstRebaseId firstBase) "rebase-first-retry" true
                        let! afterRetry = reactivated.Get "get-after-retry"
                        observed.Value <- (restored, afterRetry)
                    })

            let restored, afterRetry = observed.Value
            Assert.That(restored.BasedOn.ReferenceId, Is.EqualTo(secondBase.ReferenceId))
            Assert.That(afterRetry.BasedOn.ReferenceId, Is.EqualTo(secondBase.ReferenceId), "The older Rebase's retry moved BasedOn back.")
        }

    /// The limit of what survives reactivation. A new activation knows no Rebase until a Get reads the query. When an
    /// exact retry of the older first Rebase arrives before that, and the query hasn't caught up with the second Rebase,
    /// nothing the activation holds names the second Rebase, so BasedOn is the first base. A Get after the query catches
    /// up restores the second base. Closing that window needs saved state, which Decision 33A rules out.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.RetryOfAnOlderRebaseBeforeAnyGetAfterReactivationWaitsForTheQuery() =
        task {
            let world = newWorld ()
            let observed = ref (BranchDto.Default, BranchDto.Default)

            do!
                world.Run (fun activate ->
                    task {
                        let first = activate ()
                        do! handle first (rebase firstRebaseId firstBase) "rebase-first" true
                        do! handle first (rebase secondRebaseId secondBase) "rebase-second" true

                        let reactivated = activate ()
                        world.HiddenFromQuery.Add secondRebaseId |> ignore
                        do! handle reactivated (rebase firstRebaseId firstBase) "rebase-first-retry" true
                        let! whileLagging = reactivated.Get "get-while-query-lags"
                        world.HiddenFromQuery.Clear()
                        do! reactivated.MarkForRecompute "mark-after-query-catches-up"
                        let! caughtUp = reactivated.Get "get-after-query-catches-up"
                        observed.Value <- (whileLagging, caughtUp)
                    })

            let whileLagging, caughtUp = observed.Value
            Assert.That(whileLagging.BasedOn.ReferenceId, Is.EqualTo(firstBase.ReferenceId), "The documented limit changed; update this test and the PR.")
            Assert.That(caughtUp.BasedOn.ReferenceId, Is.EqualTo(secondBase.ReferenceId))
        }

/// Covers the `/branch/getReference` route: an authorized request answers the documented `GraceReturnValue` holding one
/// completed `ReferenceDto` that the SDK decodes.
[<NonParallelizable>]
type BranchGetReferenceRouteTests() =
    let ownerId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000001")
    let organizationId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000002")
    let repositoryId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000003")
    let branchId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000004")
    let referenceId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000005")
    let directoryVersionId = Guid.Parse("a1b2c3d4-1261-4000-8000-000000000006")
    let correlationId = "get-reference-route"

    /// Runs the real `GetReference` handler over a Reference grain that returns one stored Reference. The route reaches
    /// the Branch and Reference grains through the process-wide grain factory, so this runs in the grain test process.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.GetReferenceRouteBodyDecodesAsTheRequestedReference() =
        task {
            let stored =
                { ReferenceDto.Default with
                    ReferenceId = referenceId
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = branchId
                    DirectoryId = directoryVersionId
                    Sha256Hash = Sha256Hash "get-reference-sha256"
                    Blake3Hash = Blake3Hash "get-reference-blake3"
                    ReferenceType = ReferenceType.Commit
                    ReferenceText = ReferenceText "get reference"
                    CreatedAt = Instant.FromUtc(2026, 12, 6, 12, 0)
                }

            let referenceCalls = List<string>()

            let reference =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo _ ->
                    referenceCalls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult stored)
                    | name -> failwith $"Unexpected Reference call {name}.")

            let branchCalls = List<string>()

            // #638 reads the requested branch to check it is observable, then the Reference's own branch to check the
            // Reference is.
            let branch =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IBranchActor> (fun methodInfo _ ->
                    branchCalls.Add methodInfo.Name

                    match methodInfo.Name with
                    | "Get" ->
                        box (
                            Task.FromResult
                                { BranchDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; BranchId = branchId }
                        )
                    | name -> failwith $"Unexpected Branch call {name}.")

            let turns = SimulatedGrainTurns("get-reference", TimeSpan.FromSeconds 30.0)
            let branchGrainId = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId))
            let referenceGrainId = GrainId.Create(GrainType.Create("reference"), GrainIdKeyExtensions.CreateGuidKey(referenceId))

            let factory =
                ActorTestHarness.grainFactory (fun grainInterface _ ->
                    if grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor> then
                        box (ActorTestHarness.turnGated<IGatedBranchActor> turns branchGrainId branch)
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        box (ActorTestHarness.turnGated<IGatedReferenceActor> turns referenceGrainId reference)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            // #638's branch and Reference visibility checks ask whether the caller administers the branch; this caller does
            // not. The branch is repository-owned and the Reference carries no inherited visibility, so the route still returns it.
            let evaluator =
                { new Grace.Server.Security.IGracePermissionEvaluator with
                    member _.CheckForRouteAsync(_, _, _, _) = failwith "Unexpected route check in direct handler."
                    member _.CheckWithCallerVisibilityAsync(_, _, _, _, _) = failwith "Unexpected caller visibility check in direct handler."
                    member _.ReadScopeAssignmentsAsync(_, _) = failwith "Unexpected shared assignment read."

                    member _.CheckAsync(_, _, _, _) =
                        Task.FromResult(Grace.Server.Security.Decided(Grace.Types.Authorization.Denied "The test caller has no branch administration."))
                }

            use services =
                ServiceCollection()
                    .AddGiraffe()
                    .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                    .AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(evaluator)
                    .BuildServiceProvider()

            let context = DefaultHttpContext()
            context.RequestServices <- services
            context.Items[ Grace.Shared.Constants.CorrelationId ] <- correlationId

            context.Items[ nameof GraceIds ] <-
                { GraceIds.Default with
                    OwnerId = ownerId
                    OwnerIdString = string ownerId
                    OrganizationId = organizationId
                    OrganizationIdString = string organizationId
                    RepositoryId = repositoryId
                    RepositoryIdString = string repositoryId
                    BranchId = branchId
                    BranchIdString = string branchId
                    HasOwner = true
                    HasOrganization = true
                    HasRepository = true
                    HasBranch = true
                }

            let parameters = GetReferenceParameters()
            parameters.BranchId <- string branchId
            parameters.ReferenceId <- string referenceId
            parameters.CorrelationId <- correlationId

            context.Request.Method <- "POST"
            context.Request.ContentType <- "application/json"
            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(Grace.Shared.Utilities.serialize parameters))
            use response = new MemoryStream()
            context.Response.Body <- response

            let previousLoggerFactory = Grace.Server.ApplicationContext.loggerFactory
            Grace.Server.ApplicationContext.loggerFactory <- Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
            use activity = (new Activity(correlationId)).Start()

            try
                do!
                    ActorTestHarness.withActorContext factory (fun () ->
                        task {
                            let! _ = Grace.Server.Branch.GetReference (fun context -> Task.FromResult(Some context)) context
                            ()
                        }
                        :> Task)
            finally
                Grace.Server.ApplicationContext.loggerFactory <- previousLoggerFactory

            let body = Encoding.UTF8.GetString(response.ToArray())

            // The SDK's `Branch.GetReference` reads a success body as `GraceReturnValue<ReferenceDto>` with these options.
            let decoded, decodeError =
                try
                    Some(System.Text.Json.JsonSerializer.Deserialize<GraceReturnValue<ReferenceDto>>(body, Grace.Shared.Constants.JsonSerializerOptions)),
                    String.Empty
                with
                | ex -> None, $"{ex.GetType().FullName}: {ex.Message}"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK), body)
                    Assert.That(decodeError, Is.Empty, $"The body decodes as GraceReturnValue<ReferenceDto>. Body: {body}")
                    Assert.That(List.toArray (List.ofSeq referenceCalls), Is.EqualTo([| "Get" |]), "The route makes one Reference actor call.")

                    Assert.That(
                        List.toArray (List.ofSeq branchCalls),
                        Is.EqualTo([| "Get"; "Get" |]),
                        "#638 reads the requested branch, then the Reference's branch."
                    )

                    match decoded with
                    | Some returnValue ->
                        let returned = returnValue.ReturnValue

                        Assert.That(
                            (returned.ReferenceId,
                             returned.OwnerId,
                             returned.OrganizationId,
                             returned.RepositoryId,
                             returned.BranchId,
                             returned.DirectoryId,
                             returned.ReferenceType,
                             string returned.ReferenceText,
                             returned.CreatedAt),
                            Is.EqualTo(
                                (referenceId,
                                 ownerId,
                                 organizationId,
                                 repositoryId,
                                 branchId,
                                 directoryVersionId,
                                 ReferenceType.Commit,
                                 "get reference",
                                 stored.CreatedAt)
                            ),
                            $"The ReturnValue is the requested Reference. Body: {body}"
                        )
                    | None -> ())
            )
        }

/// A Repository grain reference that Orleans can identify, for a turn-simulating test double.
type IGatedRepositoryActor =
    inherit Grace.Actors.Interfaces.IRepositoryActor
    inherit Orleans.IGrainBase

/// Stored grain documents for the branch-delete cascade tests.
module BranchDeleteCascadeStorage =

    /// A stored document holding the given events, as Cosmos grain storage holds them.
    let storedDocument<'E> (events: 'E list) =
        let document =
            StoredGrainDocument<List<'E>>(
                (fun events -> box (ActorTestHarness.toCosmosGrainDocument events)),
                (fun document -> ActorTestHarness.fromCosmosGrainDocument<List<'E>> (unbox<string> document)),
                (fun () -> List<'E>())
            )

        document.Document <- Some(box (ActorTestHarness.toCosmosGrainDocument (List<'E>(events))))
        document

    /// The events a stored document holds now.
    let storedEvents<'E> (document: StoredGrainDocument<List<'E>>) =
        ActorTestHarness.fromCosmosGrainDocument<List<'E>> (unbox<string> document.Document.Value)
        |> Seq.toList

    /// One step of a Branch delete cascade, run against real grains over stored documents.
    type CascadeStep =
        /// Sends a command to the Branch grain's Handle, as the Branch routes do, with the given CorrelationId.
        | Command of BranchId * BranchCommand * CorrelationId
        /// Sends a command to the Reference grain's Handle with the given CorrelationId, independently of its Branch.
        | CommandReference of ReferenceId * ReferenceCommand * CorrelationId
        /// Hands the Branch's last stored LogicalDeleted event to the subscriber, as Service Bus delivers what it published.
        | Deliver of BranchId
        /// Hands the Branch's last stored Undeleted event to the subscriber, as Service Bus delivers what it published.
        | DeliverUndeleted of BranchId
        /// Hands the given Branch event to the subscriber, as Service Bus would deliver it.
        | DeliverEvent of BranchEvent
        /// Delivers a physical-deletion reminder to the Branch it names, as the reminder service does.
        | RemindBranch of BranchId * Grace.Types.Reminder.ReminderDto
        /// Delivers a physical-deletion reminder to the given Reference, as the reminder service does.
        | RemindReference of ReferenceId * Grace.Types.Reminder.ReminderDto

    /// What a cascade run answered.
    type CascadeRun =
        {
            /// Each step's answer, in order. A delivery that throws answers Error, so Service Bus would redeliver it.
            Answers: Result<string, string> array
            /// The reminders the grains stored.
            Reminders: Grace.Types.Reminder.ReminderDto array
            /// Physical deletion reaches name release before clearing the Branch document.
            BranchNameLookups: int
        }

/// Drives the real Branch grain's logical delete through its child-branch cascade, and the subscriber's Reference
/// cascade that its LogicalDeleted event starts (#1405). Branches and References are real grains over stored documents.
/// The coordinator reads the same Branch documents the actors write. A recording container lists References.
[<NonParallelizable>]
type BranchDeleteReferenceCascadeTests() =
    let repositoryId = Guid.Parse("11111111-1158-4000-8000-0000000000c1")
    let ownerId = Guid.Parse("22222222-1158-4000-8000-0000000000c1")
    let organizationId = Guid.Parse("33333333-1158-4000-8000-0000000000c1")
    let featureBranchId = Guid.Parse("44444444-1158-4000-8000-0000000000c1")
    let mainBranchId = Guid.Parse("55555555-1158-4000-8000-0000000000c1")
    let childBranchId = Guid.Parse("66666666-1158-4000-8000-0000000000c1")
    let start = Instant.FromUtc(2026, 12, 11, 12, 0, 0)

    /// A Save on the given branch created the given number of seconds after the start, with its own root.
    let save (branchId: BranchId) (seconds: int64) =
        { ReferenceDto.Default with
            ReferenceId = Guid.NewGuid()
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = branchId
            DirectoryId = Guid.NewGuid()
            Sha256Hash = Sha256Hash $"cascade-sha256-{seconds}"
            Blake3Hash = Blake3Hash $"cascade-blake3-{seconds}"
            ReferenceType = ReferenceType.Save
            ReferenceText = ReferenceText $"save {seconds}"
            CreatedAt = start.Plus(Duration.FromSeconds seconds)
        }

    /// A branch's stored Created event.
    let branchCreated (branchId: BranchId) (branchName: string) (parentBranchId: BranchId) =
        let metadata = EventMetadata.New $"branch-delete-cascade-created-{branchName}" GraceSystemUser

        let basedOn =
            { ReferenceDto.Default with
                ReferenceId = Guid.NewGuid()
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = parentBranchId
                DirectoryId = Guid.NewGuid()
                Sha256Hash = Sha256Hash $"based-on-sha256-{branchName}"
                Blake3Hash = Blake3Hash $"based-on-blake3-{branchName}"
                ReferenceType = ReferenceType.Promotion
                ReferenceText = ReferenceText $"based on for {branchName}"
                CreatedAt = start
            }

        metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize basedOn

        ({
             Event =
                 BranchEventType.Created(
                     branchId,
                     BranchName branchName,
                     parentBranchId,
                     basedOn.ReferenceId,
                     ownerId,
                     organizationId,
                     repositoryId,
                     [| ReferenceType.Save |],
                     ResourceVisibility.Public,
                     ResourceOwnership.RepositoryOwned,
                     UserId String.Empty
                 )
             Metadata = metadata
         }: BranchEvent)

    /// The stored Reference document for a Save: its Created event alone.
    let referenceDocument (referenceDto: ReferenceDto) =
        BranchDeleteCascadeStorage.storedDocument<ReferenceEvent>
            [
                (RecordedReferenceStorage.storedRow referenceDto)
                    .State[0]
            ]

    /// Whether a stored history has more logical deletes than undeletes.
    let isLogicallyDeleted (branchEvents: BranchEvent list) =
        let count predicate =
            branchEvents
            |> List.filter predicate
            |> List.length

        count (fun branchEvent ->
            match branchEvent.Event with
            | BranchEventType.LogicalDeleted _ -> true
            | _ -> false) > count (fun branchEvent ->
            match branchEvent.Event with
            | BranchEventType.Undeleted -> true
            | _ -> false)

    /// The Cosmos row for a stored Reference document: every event it holds now.
    let referenceRow (document: StoredGrainDocument<List<ReferenceEvent>>) =
        let json =
            System.Text.Json.JsonSerializer.Serialize(
                {|
                    State =
                        BranchDeleteCascadeStorage.storedEvents document
                        |> List.toArray
                |},
                JsonSerializerOptions
            )

        System.Text.Json.JsonSerializer.Deserialize<Grace.Actors.Services.ReferenceEventValue>(json, JsonSerializerOptions)

    /// Return the stored References matching this Branch and the requested types, newest first.
    let answer
        (references: (ReferenceDto * StoredGrainDocument<List<ReferenceEvent>>) list)
        (listed: ReferenceDto -> StoredGrainDocument<List<ReferenceEvent>> -> obj)
        (queryDefinition: Microsoft.Azure.Cosmos.QueryDefinition)
        _
        =
        let parameters =
            queryDefinition.GetQueryParameters()
            |> Seq.map (fun struct (name, value) -> name, $"{value}")
            |> Seq.toList

        let parameter name =
            parameters
            |> List.tryFind (fun (parameterName, _) -> parameterName = name)
            |> Option.map snd

        let referenceTypes =
            parameters
            |> List.filter (fun (name, _) -> name.StartsWith("@referenceType", StringComparison.Ordinal))
            |> List.map snd

        match parameter "@grainType" with
        | Some grainType when grainType = Grace.Actors.Constants.StateName.Reference ->
            [
                references
                |> List.filter (fun (referenceDto, _) ->
                    parameter "@branchId" = Some $"{referenceDto.BranchId}"
                    && (referenceTypes.IsEmpty
                        || referenceTypes
                           |> List.contains (Grace.Shared.Utilities.getDiscriminatedUnionCaseName referenceDto.ReferenceType)))
                |> List.sortByDescending (fun (referenceDto, _) -> referenceDto.CreatedAt)
                |> List.map (fun (referenceDto, document) -> listed referenceDto document)
                |> List.toArray
            ]
        | _ -> [ Array.empty<obj> ]


    /// Runs the given steps, in order, against the real grains over the stored documents. Each step starts fresh
    /// activations, as a message after a restart would. A Reference listed in `listedAs` is listed with that row instead
    /// of what its document holds now, as a listing that hasn't caught up with a committed write would show it.
    let runSteps
        (days: string)
        (branches: (BranchId * StoredGrainDocument<List<BranchEvent>>) list)
        (references: (ReferenceDto * StoredGrainDocument<List<ReferenceEvent>>) list)
        (listedAs: (ReferenceId * obj) list)
        (steps: BranchDeleteCascadeStorage.CascadeStep list)
        =
        task {
            let gate = obj ()
            let reminders = List<Grace.Types.Reminder.ReminderDto>()
            let factory = ref Unchecked.defaultof<Orleans.IGrainFactory>
            let branchNameLookups = ref 0

            let exactRelationships =
                ActorTestHarness.dispatchProxy<Grace.Actors.IExactRelationshipStore> (fun methodInfo _ ->
                    failwith $"Unexpected exact relationship call {methodInfo.Name}.")

            let reminderGrain =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReminderActor> (fun methodInfo arguments ->
                    match methodInfo.Name with
                    | "Create" ->
                        lock gate (fun () -> reminders.Add(unbox<Grace.Types.Reminder.ReminderDto> arguments[0]))
                        box Task.CompletedTask
                    | name -> failwith $"Unexpected Reminder call {name}.")

            let repositoryGrain =
                ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IRepositoryActor> (fun methodInfo _ ->
                    match methodInfo.Name with
                    | "Get" -> box (Task.FromResult { RepositoryDto.Default with RepositoryId = repositoryId; LogicalDeleteDays = 1.0f })
                    | name -> failwith $"Unexpected Repository call {name}.")

            let reminderTurns = SimulatedGrainTurns("reminder", TimeSpan.FromSeconds 30.0)
            let repositoryTurns = SimulatedGrainTurns("repository", TimeSpan.FromSeconds 30.0)

            /// Activates the real Branch grain over its stored document.
            let activateBranch (branchId: BranchId) =
                let _, document =
                    branches
                    |> List.find (fun (id, _) -> id = branchId)

                let grain = Grace.Actors.Branch.BranchActor(document.Activate())

                ActorTestHarness.attachGrain
                    grain
                    (GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(branchId)))
                    factory.Value
                    ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain

            /// Activates the real Reference grain over its stored document.
            let activateReference (referenceId: ReferenceId) =
                let _, document =
                    references
                    |> List.find (fun (referenceDto, _) -> referenceDto.ReferenceId = referenceId)

                let grain = Grace.Actors.Reference.ReferenceActor(document.Activate(), exactRelationships)

                ActorTestHarness.attachGrain
                    grain
                    (GrainId.Create(GrainType.Create("reference"), GrainIdKeyExtensions.CreateGuidKey(referenceId)))
                    factory.Value
                    ignore

                (grain.OnActivateAsync CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

                grain

            let root =
                BranchDeleteCascadeStorage.storedDocument<BranchEvent>
                    [
                        branchCreated mainBranchId "main" DefaultParentBranchId
                    ]

            let find id = if id = mainBranchId then root else branches |> List.find (fst >> (=) id) |> snd
            let store = BranchTestStore.create find (List.map fst branches)

            let coordinator =
                lazy
                    (let grain = Grace.Actors.BranchRelationships.Coordinator(store)
                     let id = GrainId.Create(GrainType.Create("coordinator"), GrainIdKeyExtensions.CreateGuidKey(repositoryId))
                     ActorTestHarness.attachGrain grain id factory.Value ignore
                     grain)

            factory.Value <-
                ActorTestHarness.grainFactory (fun grainInterface key ->
                    if grainInterface = typeof<Grace.Actors.BranchRelationships.ICoordinator> then
                        box coordinator.Value
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchActor>
                         || grainInterface = typeof<Grace.Actors.BranchRelationships.IStep> then
                        box (activateBranch (unbox<Guid> key))
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IBranchNameActor> then
                        lock gate (fun () -> branchNameLookups.Value <- branchNameLookups.Value + 1)
                        failwith "Branch name release unavailable."
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                        box (activateReference (unbox<Guid> key))
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IReminderActor> then
                        let grainId = GrainId.Create(GrainType.Create("reminder"), GrainIdKeyExtensions.CreateGuidKey(unbox<Guid> key))
                        box (ActorTestHarness.turnGated<IGatedReminderActor> reminderTurns grainId reminderGrain)
                    elif grainInterface = typeof<Grace.Actors.Interfaces.IRepositoryActor> then
                        let grainId = GrainId.Create(GrainType.Create("repository"), GrainIdKeyExtensions.CreateGuidKey(unbox<Guid> key))
                        box (ActorTestHarness.turnGated<IGatedRepositoryActor> repositoryTurns grainId repositoryGrain)
                    else
                        failwith $"Unexpected grain {grainInterface.Name}.")

            /// Lists a Reference with the row the test gave it, or with what its document holds now.
            let listed (referenceDto: ReferenceDto) document =
                match listedAs
                      |> List.tryFind (fun (referenceId, _) -> referenceId = referenceDto.ReferenceId)
                    with
                | Some (_, row) -> row
                | None -> box (referenceRow document)

            let container = Grace.Server.Unit.Tests.RecordingReferenceContainer(answer references listed)
            let previousProvider = Grace.Actors.Context.actorStateStorageProvider
            let previousContainer = Grace.Actors.Context.cosmosContainer
            let answers = List<Result<string, string>>()

            /// Hands one Branch event to the subscriber as Service Bus carries it: serialized, then read back.
            let deliver (branchEvent: BranchEvent) =
                task {
                    let payload =
                        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Grace.Types.Events.GraceEvent.BranchEvent branchEvent, JsonSerializerOptions)

                    match System.Text.Json.JsonSerializer.Deserialize<Grace.Types.Events.GraceEvent>(ReadOnlySpan<byte>(payload), JsonSerializerOptions) with
                    | Grace.Types.Events.GraceEvent.BranchEvent delivered ->
                        try
                            do! Grace.Server.Notification.Subscriber.reconcileReferencesOfBranch delivered
                            return Ok "Ok"
                        with
                        | ex -> return Error ex.Message
                    | other -> return Error $"The payload read back as {other}."
                }

            /// Delivers a reminder to a grain, as the reminder service does: an error or a throw keeps the reminder.
            let remind (grain: Grace.Actors.Interfaces.IGraceReminderWithGuidKey) reminder =
                task {
                    try
                        match! grain.ReceiveReminderAsync reminder with
                        | Ok () -> return Ok "Ok"
                        | Error graceError -> return Error $"{graceError}"
                    with
                    | ex -> return Error ex.Message
                }

            try
                Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                Grace.Actors.Context.setCosmosContainer container

                do!
                    ActorTestHarness.withActorContext factory.Value (fun () ->
                        task {
                            for step in steps do
                                RequestContext.Set(nameof RepositoryId, repositoryId)

                                match step with
                                | BranchDeleteCascadeStorage.Command (branchId, command, correlationId) ->
                                    let grain = activateBranch branchId
                                    let metadata = EventMetadata.New correlationId "user:test"
                                    metadata.Properties[ "RepositoryLogicalDeleteDays" ] <- days

                                    let! answered =
                                        (grain :> Grace.Actors.Interfaces.IBranchActor)
                                            .Handle
                                            command
                                            metadata

                                    answers.Add(
                                        match answered with
                                        | Ok _ -> Ok "Ok"
                                        | Error graceError -> Error $"{graceError}"
                                    )
                                | BranchDeleteCascadeStorage.CommandReference (referenceId, command, correlationId) ->
                                    let grain = activateReference referenceId

                                    let! answered =
                                        (grain :> Grace.Actors.Interfaces.IReferenceActor)
                                            .Handle
                                            command
                                            (EventMetadata.New correlationId "user:test")

                                    answers.Add(
                                        match answered with
                                        | Ok _ -> Ok "Ok"
                                        | Error graceError -> Error $"{graceError}"
                                    )
                                | BranchDeleteCascadeStorage.Deliver branchId ->
                                    let _, document =
                                        branches
                                        |> List.find (fun (id, _) -> id = branchId)

                                    let deletion =
                                        BranchDeleteCascadeStorage.storedEvents document
                                        |> List.findBack (fun branchEvent ->
                                            match branchEvent.Event with
                                            | BranchEventType.LogicalDeleted _ -> true
                                            | _ -> false)

                                    let! answered = deliver deletion
                                    answers.Add answered
                                | BranchDeleteCascadeStorage.DeliverUndeleted branchId ->
                                    let _, document =
                                        branches
                                        |> List.find (fun (id, _) -> id = branchId)

                                    let undelete =
                                        BranchDeleteCascadeStorage.storedEvents document
                                        |> List.findBack (fun branchEvent ->
                                            match branchEvent.Event with
                                            | BranchEventType.Undeleted -> true
                                            | _ -> false)

                                    let! answered = deliver undelete
                                    answers.Add answered
                                | BranchDeleteCascadeStorage.DeliverEvent branchEvent ->
                                    let! answered = deliver branchEvent
                                    answers.Add answered
                                | BranchDeleteCascadeStorage.RemindBranch (branchId, reminder) ->
                                    let grain = activateBranch branchId
                                    let! answered = remind (grain :> Grace.Actors.Interfaces.IGraceReminderWithGuidKey) reminder
                                    answers.Add answered
                                | BranchDeleteCascadeStorage.RemindReference (referenceId, reminder) ->
                                    let grain = activateReference referenceId
                                    let! answered = remind (grain :> Grace.Actors.Interfaces.IGraceReminderWithGuidKey) reminder
                                    answers.Add answered
                        }
                        :> Task)
            finally
                Grace.Actors.Context.setActorStateStorageProvider previousProvider
                Grace.Actors.Context.setCosmosContainer previousContainer

            let run: BranchDeleteCascadeStorage.CascadeRun =
                { Answers = answers.ToArray(); Reminders = lock gate (fun () -> reminders.ToArray()); BranchNameLookups = branchNameLookups.Value }

            return run
        }

    /// The branches whose physical deletion the given reminders schedule.
    let branchDeletionsScheduled (reminders: Grace.Types.Reminder.ReminderDto array) =
        reminders
        |> Array.choose (fun reminder ->
            match reminder.State with
            | Grace.Types.Reminder.ReminderState.BranchPhysicalDeletion deletion -> Some deletion.BranchId
            | _ -> None)

    /// What a step that succeeded answers.
    let answeredOk: Result<string, string> = Ok "Ok"

    /// The coordinator asks for redelivery without exposing the name release exception.
    let assertBranchEraseBlocked (run: BranchDeleteCascadeStorage.CascadeRun) index =
        Assert.That(run.BranchNameLookups, Is.EqualTo(1))

        match run.Answers[index] with
        | Error message ->
            Assert.That(message, Does.Contain "IsRetryable: true")
            Assert.That(message, Does.Not.Contain "Branch name release unavailable.")
        | Ok _ -> Assert.Fail("The reminder succeeded despite the failed name release.")

    /// How many logical deletes a stored Reference document holds.
    let referenceDeletes (document: StoredGrainDocument<List<ReferenceEvent>>) =
        BranchDeleteCascadeStorage.storedEvents document
        |> List.filter (fun referenceEvent ->
            match referenceEvent.Event with
            | ReferenceEventType.LogicalDeleted _ -> true
            | _ -> false)
        |> List.length

    /// Makes the next `count` writes of a stored document fail before they reach storage.
    let failWrites (count: int) (document: StoredGrainDocument<'T>) =
        let remaining = ref count

        document.BeforeCommit <-
            fun _ ->
                if remaining.Value > 0 then
                    remaining.Value <- remaining.Value - 1
                    raise (IOException "The storage write failed.")

    /// The reminders the given reminders store for References' physical deletion.
    let referenceDeletionsScheduled (reminders: Grace.Types.Reminder.ReminderDto array) =
        reminders
        |> Array.filter (fun reminder ->
            match reminder.State with
            | Grace.Types.Reminder.ReminderState.ReferencePhysicalDeletion _ -> true
            | _ -> false)

    /// The CorrelationIds of the logical deletes a stored Reference document holds.
    let referenceDeleteCorrelations (document: StoredGrainDocument<List<ReferenceEvent>>) =
        BranchDeleteCascadeStorage.storedEvents document
        |> List.choose (fun referenceEvent ->
            match referenceEvent.Event with
            | ReferenceEventType.LogicalDeleted _ -> Some referenceEvent.Metadata.CorrelationId
            | _ -> None)

    /// The feature branch's stored document, holding only its Created event.
    let featureBranchDocument () =
        BranchDeleteCascadeStorage.storedDocument<BranchEvent>
            [
                branchCreated featureBranchId "feature" mainBranchId
            ]

    /// The branch's last stored LogicalDeleted event.
    let lastDeletion (document: StoredGrainDocument<List<BranchEvent>>) =
        BranchDeleteCascadeStorage.storedEvents document
        |> List.findBack (fun branchEvent ->
            match branchEvent.Event with
            | BranchEventType.LogicalDeleted _ -> true
            | _ -> false)

    /// The physical-deletion reminder a Branch delete with the given CorrelationId stored.
    let branchReminder (reminders: Grace.Types.Reminder.ReminderDto array) (correlationId: CorrelationId) =
        reminders
        |> Array.find (fun reminder ->
            match reminder.State with
            | Grace.Types.Reminder.ReminderState.BranchPhysicalDeletion deletion -> deletion.CorrelationId = correlationId
            | _ -> false)

    /// The physical-deletion reminder a Reference delete with the given CorrelationId stored for the given Reference.
    let referenceReminder (reminders: Grace.Types.Reminder.ReminderDto array) (referenceDto: ReferenceDto) (correlationId: CorrelationId) =
        reminders
        |> Array.find (fun reminder ->
            match reminder.State with
            | Grace.Types.Reminder.ReminderState.ReferencePhysicalDeletion deletion ->
                deletion.CorrelationId = correlationId
                && deletion.DirectoryVersionId = referenceDto.DirectoryId
            | _ -> false)

    /// A Reference event with the given CorrelationId.
    let referenceEvent (correlationId: CorrelationId) (eventType: ReferenceEventType) : ReferenceEvent =
        { Event = eventType; Metadata = EventMetadata.New correlationId "user:test" }

    /// The stored Reference document for a Save, holding its Created event followed by the given events.
    let referenceDocumentWith (referenceDto: ReferenceDto) (events: ReferenceEvent list) =
        BranchDeleteCascadeStorage.storedDocument<ReferenceEvent> (
            (RecordedReferenceStorage.storedRow referenceDto)
                .State[0]
            :: events
        )

    /// The delete-related events a stored Reference document holds, as (event, CorrelationId), in order.
    let referenceDeletionHistory (document: StoredGrainDocument<List<ReferenceEvent>>) =
        BranchDeleteCascadeStorage.storedEvents document
        |> List.choose (fun referenceEvent ->
            match referenceEvent.Event with
            | ReferenceEventType.LogicalDeleted _ -> Some("deleted", referenceEvent.Metadata.CorrelationId)
            | ReferenceEventType.Undeleted -> Some("undeleted", referenceEvent.Metadata.CorrelationId)
            | _ -> None)

    /// The feature branch's Undeleted event as its undelete records it.
    let undeletedEvent (correlationId: CorrelationId) : BranchEvent =
        let metadata = EventMetadata.New correlationId "user:test"
        metadata.Properties[ "RepositoryId" ] <- $"{repositoryId}"
        metadata.Properties[ "BranchId" ] <- $"{featureBranchId}"
        { Event = BranchEventType.Undeleted; Metadata = metadata }

    /// #1405 order: the Branch delete stores the Branch as logically deleted and answers Ok while every Reference is still
    /// live. Delivering its event deletes each Reference once, with the delete's CorrelationId and the configured
    /// retention, even when two decimal places would make that retention zero.
    [<TestCase("0.0049", 0.0049f);
      TestCase("1.234", 1.234f);
      TestCase("1E-05", 0.00001f);
      TestCase("1.00", 1.0f);
      TestCase("0", 0.0f);
      Category(ActorTestHarness.InProcessGrains);
      Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ABranchDeleteIsStoredBeforeItsEventDeletesTheReferences(days: string, expectedDays: single) =
        task {
            let first = save featureBranchId 1L
            let second = save featureBranchId 2L
            let firstDocument = referenceDocument first
            let secondDocument = referenceDocument second
            let branch = featureBranchDocument ()
            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let references =
                [
                    first, firstDocument
                    second, secondDocument
                ]

            let! deleted =
                runSteps
                    days
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-order")
                    ]

            // What the caller sees when the delete answers: the Branch is deleted, and its References are still live.
            Assert.Multiple(
                Action (fun () ->
                    Assert.That(deleted.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(branch.Writes, Is.EqualTo(1))
                    Assert.That(isLogicallyDeleted (BranchDeleteCascadeStorage.storedEvents branch), Is.True)

                    Assert.That(
                        referenceDeletes firstDocument
                        + referenceDeletes secondDocument,
                        Is.Zero,
                        "No Reference is deleted before the event."
                    )

                    Assert.That(branchDeletionsScheduled deleted.Reminders, Is.EqualTo([| featureBranchId |]))
                    Assert.That(referenceDeletionsScheduled deleted.Reminders, Is.Empty))
            )

            let started = Grace.Shared.Utilities.getCurrentInstant ()

            let! delivered =
                runSteps
                    days
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            let delay = Duration.FromDays(float expectedDays)
            let scheduled = referenceDeletionsScheduled delivered.Reminders

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(delivered.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(referenceDeleteCorrelations firstDocument, Is.EqualTo([ "branch-delete-order" ]))
                    Assert.That(referenceDeleteCorrelations secondDocument, Is.EqualTo([ "branch-delete-order" ]))
                    Assert.That(scheduled, Has.Length.EqualTo(2))

                    for reminder in scheduled do
                        Assert.That(reminder.ReminderTime, Is.InRange(started.Plus(delay), reminder.CreatedAt.Plus(delay))))
            )
        }

    /// #1405 resume: a Reference delete's write fails, and so does the Reference's own rewrite when the subscriber asks
    /// whether it is deleted, so the delivery fails and Service Bus redelivers it. The Branch delete already answered Ok
    /// and nobody retries it. The redelivery deletes only the Reference that failed, and the one deleted the first time
    /// gets no second delete and no second reminder.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARedeliveryFinishesTheReferencesAFailedDeliveryLeft() =
        task {
            let failing = save featureBranchId 1L
            let deleting = save featureBranchId 2L
            let failingDocument = referenceDocument failing
            let deletingDocument = referenceDocument deleting
            failWrites 2 failingDocument
            let branch = featureBranchDocument ()
            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let references =
                [
                    failing, failingDocument
                    deleting, deletingDocument
                ]

            let! deleted =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-retry")
                    ]

            let! failed =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            let! redelivered =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(deleted.Answers, Is.EqualTo([| answeredOk |]), "The Branch delete answers before any Reference is deleted.")
                    Assert.That(Result.isError failed.Answers[0], Is.True, "A delivery that left a Reference live fails, so it is redelivered.")
                    Assert.That(redelivered.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(branch.Writes, Is.EqualTo(1))
                    Assert.That(referenceDeletes failingDocument, Is.EqualTo(1))
                    Assert.That(referenceDeletes deletingDocument, Is.EqualTo(1))

                    Assert.That(
                        referenceDeletionsScheduled failed.Reminders,
                        Has.Length.EqualTo(2),
                        "Each Reference delete stores its reminder before its write."
                    )

                    Assert.That(referenceDeletionsScheduled redelivered.Reminders, Has.Length.EqualTo(1), "Only the Reference that failed is deleted again."))
            )
        }

    /// #1401 partial delete: the Branch is stored as deleted, then one Reference's delete fails while another's commits.
    /// This checks what is stored right after that failure, before the event is redelivered and with no caller retry: the
    /// Branch stays deleted, only the failed Reference is live, and the delivery fails so that it is redelivered. The
    /// Branch's physical-deletion reminder then keeps the Branch while that Reference still needs the delete. With no
    /// failed write, the same steps delete both References and the reminder starts to erase the Branch.
    [<TestCase(0); TestCase(2); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedReferenceDeleteLeavesTheBranchDeletedAndOnlyThatReferenceLive(failedWrites: int) =
        task {
            let failing = save featureBranchId 1L
            let healthy = save featureBranchId 2L
            let failingDocument = referenceDocument failing
            let healthyDocument = referenceDocument healthy

            // Two failures stop the Reference's write and its own single rewrite. A third attempt would succeed and leave
            // the Reference deleted, so finding it live also shows that one delivery tries no more than that.
            failWrites failedWrites failingDocument
            let branch = featureBranchDocument ()
            let cascadeFails = failedWrites > 0

            /// Runs steps over the same stored documents, with no recovery period, so the Branch's reminder is due at once.
            let run =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [
                        failing, failingDocument
                        healthy, healthyDocument
                    ]
                    []

            let! deleted =
                run [ BranchDeleteCascadeStorage.Command(
                          featureBranchId,
                          BranchCommand.DeleteLogical(false, "test delete", false, None),
                          "branch-delete-partial"
                      ) ]

            let! delivered = run [ BranchDeleteCascadeStorage.Deliver featureBranchId ]

            // What is stored as soon as the delivery ends, before anything else runs.
            let branchDeleted = isLogicallyDeleted (BranchDeleteCascadeStorage.storedEvents branch)
            let branchDeletedBy = (lastDeletion branch).Metadata.CorrelationId
            let failingHistory = referenceDeletionHistory failingDocument
            let healthyHistory = referenceDeletionHistory healthyDocument

            let! reminded = run [ BranchDeleteCascadeStorage.RemindBranch(featureBranchId, branchReminder deleted.Reminders "branch-delete-partial") ]

            let deletedOnce = [ "deleted", "branch-delete-partial" ]
            let expectedFailing = if cascadeFails then [] else deletedOnce

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(deleted.Answers, Is.EqualTo([| answeredOk |]), "The Branch delete answers before any Reference is deleted.")
                    Assert.That(Result.isError delivered.Answers[0], Is.EqualTo cascadeFails, "Only a delivery that left a Reference live fails.")
                    Assert.That(branchDeleted, Is.True, "The Branch is stored as deleted when the delivery ends.")
                    Assert.That(branchDeletedBy, Is.EqualTo "branch-delete-partial")
                    Assert.That(failingHistory, Is.EqualTo expectedFailing, "The failed Reference stays live.")
                    Assert.That(healthyHistory, Is.EqualTo deletedOnce, "The other Reference's delete isn't rolled back.")
                    Assert.That(branch.ClearAttempts, Is.Zero)
                    Assert.That(referenceDeletionHistory failingDocument, Is.EqualTo expectedFailing, "The reminder doesn't delete the Reference itself.")
                    Assert.That(referenceDeletionHistory healthyDocument, Is.EqualTo deletedOnce)

                    if cascadeFails then
                        Assert.That(reminded.BranchNameLookups, Is.Zero)

                        match reminded.Answers[0] with
                        | Error message -> Assert.That(message, Does.Contain "1 of its References still need its delete", "The reminder keeps the Branch.")
                        | Ok _ -> Assert.Fail("The reminder succeeded with a pending Reference.")
                    else
                        assertBranchEraseBlocked reminded 0)
            )
        }

    /// #1405: a Reference delete's write fails once. When the subscriber asks whether it is deleted, the Reference's own
    /// recovery rewrites the event it meant to store, so the delivery completes with each Reference deleted once.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AReferenceWriteThatItsRecoveryCompletesFinishesTheDelivery() =
        task {
            let failing = save featureBranchId 1L
            let failingDocument = referenceDocument failing
            failWrites 1 failingDocument
            let branch = featureBranchDocument ()

            let! run =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ failing, failingDocument ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(
                            featureBranchId,
                            BranchCommand.DeleteLogical(false, "test delete", false, None),
                            "branch-delete-heal"
                        )
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            Assert.That(run.Answers, Is.EqualTo([| answeredOk; answeredOk |]))
            Assert.That(referenceDeleteCorrelations failingDocument, Is.EqualTo([ "branch-delete-heal" ]))
            Assert.That(referenceDeletionsScheduled run.Reminders, Has.Length.EqualTo(1))
        }

    /// #1405 duplicates: Service Bus delivers the event again after every Reference delete committed, once with a listing
    /// that has caught up and once with a listing that still shows the References live. Neither writes, schedules, nor
    /// fails.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADuplicateDeliveryChangesNothing() =
        task {
            let first = save featureBranchId 1L
            let second = save featureBranchId 2L
            let firstDocument = referenceDocument first
            let secondDocument = referenceDocument second

            let staleRows =
                [
                    first.ReferenceId, box (referenceRow firstDocument)
                    second.ReferenceId, box (referenceRow secondDocument)
                ]

            let branch = featureBranchDocument ()

            let references =
                [
                    first, firstDocument
                    second, secondDocument
                ]

            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let! _ =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-duplicate")
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            let writesBefore = firstDocument.Writes + secondDocument.Writes

            let! caughtUp =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            let! stale =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    staleRows
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(caughtUp.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(stale.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(firstDocument.Writes + secondDocument.Writes, Is.EqualTo(writesBefore))
                    Assert.That(caughtUp.Reminders, Is.Empty)
                    Assert.That(stale.Reminders, Is.Empty)
                    Assert.That(referenceDeleteCorrelations firstDocument, Is.EqualTo([ "branch-delete-duplicate" ]))
                    Assert.That(referenceDeleteCorrelations secondDocument, Is.EqualTo([ "branch-delete-duplicate" ])))
            )
        }

    /// #1405: an event that doesn't name its Branch can't say which References to delete. Its delivery fails, so Service
    /// Bus dead-letters it after its retries, and no Reference is deleted.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnEventWithoutItsBranchFailsAndDeletesNothing() =
        task {
            let reference = save featureBranchId 1L
            let document = referenceDocument reference
            let metadata = EventMetadata.New "branch-delete-unnamed" "user:test"
            metadata.Properties[ "RepositoryId" ] <- $"{repositoryId}"

            let unnamed: BranchEvent = { Event = BranchEventType.LogicalDeleted(false, "test delete", false, None); Metadata = metadata }

            let! run =
                runSteps
                    "1.00"
                    [
                        featureBranchId, featureBranchDocument ()
                    ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverEvent unnamed
                    ]

            Assert.That(Result.isError run.Answers[0], Is.True)
            Assert.That(referenceDeletes document, Is.Zero)
        }

    /// #1405: a Branch delete whose LogicalDeleted write fails has already stored its physical-deletion reminder. The
    /// reminder answers Ok, so it is cleared, and erases nothing; the Branch and its References stay live.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.APhysicalDeletionReminderFromAFailedDeleteErasesNothing() =
        task {
            let reference = save featureBranchId 1L
            let document = referenceDocument reference
            let branch = featureBranchDocument ()
            failWrites 1 branch
            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let! run =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-unwritten")
                    ]

            let! reminded =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.RemindBranch(featureBranchId, branchReminder run.Reminders "branch-delete-unwritten")
                    ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Result.isError run.Answers[0], Is.True, "The delete's write failed.")
                    Assert.That(branchDeletionsScheduled run.Reminders, Is.EqualTo([| featureBranchId |]), "The reminder was stored before the write.")
                    Assert.That(reminded.Answers, Is.EqualTo([| answeredOk |]), "The reminder is answered, so it is cleared.")
                    Assert.That(branch.ClearAttempts, Is.Zero, "The Branch isn't erased.")
                    Assert.That(isLogicallyDeleted (BranchDeleteCascadeStorage.storedEvents branch), Is.False)
                    Assert.That(referenceDeletes document, Is.Zero))
            )
        }

    /// #1405: with no recovery period, the Branch can be erased before its event is delivered. The subscriber finds no
    /// history and still deletes the References with what the event carries. An Undeleted event delivered that late
    /// restores nothing.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ReferencesAreDeletedAfterTheirBranchWasErased() =
        task {
            let reference = save featureBranchId 1L
            let document = referenceDocument reference
            let branch = featureBranchDocument ()
            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let! _ =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-erased")
                    ]

            let deletion = lastDeletion branch

            // The physical-deletion reminder erased the Branch's record.
            branch.Document <- None

            let! run =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverEvent deletion
                    ]

            let writes = document.Writes

            let! late =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverEvent(undeletedEvent "branch-undelete-erased")
                    ]

            Assert.That(run.Answers, Is.EqualTo([| answeredOk |]))
            Assert.That(referenceDeleteCorrelations document, Is.EqualTo([ "branch-delete-erased" ]))
            Assert.That(late.Answers, Is.EqualTo([| answeredOk |]))
            Assert.That(document.Writes, Is.EqualTo(writes), "An Undeleted event for an erased Branch restores nothing.")
        }

    /// A refused move leaves independent siblings free to move in either order. A forced delete must stop instead.
    [<TestCase(true, false)>]
    [<TestCase(false, false)>]
    [<TestCase(true, true)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ChildRefusalKeepsParentLiveAndAllowsOnlySiblingMoves(refusalFirst: bool, force: bool) =
        task {
            let parent = featureBranchDocument ()
            let siblingId = Guid.NewGuid()
            let correlation = "refused-child"
            let created = branchCreated childBranchId "child" featureBranchId

            // Only this child has more than three events including the delete's CorrelationId.
            let refusing =
                BranchDeleteCascadeStorage.storedDocument<BranchEvent>
                    [
                        created
                        { Event = BranchEventType.EnabledCheckpoint true; Metadata = EventMetadata.New "checkpoint" GraceSystemUser }
                        { Event = BranchEventType.EnabledTag true; Metadata = EventMetadata.New "tag" GraceSystemUser }
                        { Event = BranchEventType.EnabledTag false; Metadata = EventMetadata.New correlation GraceSystemUser }
                    ]

            let sibling =
                BranchDeleteCascadeStorage.storedDocument<BranchEvent>
                    [
                        branchCreated siblingId "sibling" featureBranchId
                    ]

            let children =
                [
                    childBranchId, refusing
                    siblingId, sibling
                ]

            let ordered = if refusalFirst then children else List.rev children
            let command = BranchCommand.DeleteLogical(force, "delete", true, Some mainBranchId)

            let! result =
                runSteps
                    "1.00"
                    ((featureBranchId, parent) :: ordered)
                    []
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, command, correlation)
                    ]

            match result.Answers[0] with
            | Error message -> Assert.That(message, Does.Contain(BranchError.getErrorMessage BranchError.DuplicateCorrelationId))
            | Ok _ -> Assert.Fail("The parent delete succeeded despite the child's refusal.")

            Assert.That(parent.Writes, Is.Zero)
            Assert.That(refusing.Writes, Is.Zero)
            Assert.That(result.Reminders, Is.Empty)

            if force then
                Assert.That(sibling.Writes, Is.Zero)
            else
                Assert.That(sibling.Writes, Is.EqualTo(1))

                let moved =
                    BranchDeleteCascadeStorage.storedEvents sibling
                    |> List.last

                Assert.That(moved.Event, Is.EqualTo(BranchEventType.ParentBranchUpdated mainBranchId))
        }

    /// Reject the parent command before dispatching any child delete.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InvalidForceDeleteLeavesChildrenUntouched() =
        task {
            let parent = featureBranchDocument ()

            let child =
                BranchDeleteCascadeStorage.storedDocument<BranchEvent>
                    [
                        branchCreated childBranchId "child" featureBranchId
                    ]

            let command = BranchCommand.DeleteLogical(true, null, false, None)

            let! result =
                runSteps
                    "1.00"
                    [
                        featureBranchId, parent
                        childBranchId, child
                    ]
                    []
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, command, "invalid-force")
                    ]

            Assert.That(Result.isError result.Answers[0], Is.True)
            Assert.That(child.Writes, Is.Zero)
            Assert.That(parent.Writes, Is.Zero)
            Assert.That(result.Reminders, Is.Empty)
        }

    /// #1405 forced children: a forced parent delete fails while a child's LogicalDeleted write fails, and the parent
    /// records nothing. Retrying the same request deletes the child and then the parent. Neither delete touches a
    /// Reference; each Branch's own event deletes only that Branch's References.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AForcedParentDeleteFailsWhileAChildDeleteFailsAndEachEventDeletesItsOwnReferences() =
        task {
            let parentSave = save featureBranchId 1L
            let childSave = save childBranchId 2L
            let parentSaveDocument = referenceDocument parentSave
            let childSaveDocument = referenceDocument childSave
            let featureDocument = featureBranchDocument ()

            let childDocument =
                BranchDeleteCascadeStorage.storedDocument<BranchEvent>
                    [
                        branchCreated childBranchId "child" featureBranchId
                    ]

            failWrites 1 childDocument
            let delete = BranchCommand.DeleteLogical(true, "test delete", false, None)

            let branches =
                [
                    featureBranchId, featureDocument
                    childBranchId, childDocument
                ]

            let references =
                [
                    parentSave, parentSaveDocument
                    childSave, childSaveDocument
                ]

            let! deletes =
                runSteps
                    "1.00"
                    branches
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "forced-parent-delete")
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "forced-parent-delete")
                    ]

            Assert.Multiple(
                Action (fun () ->
                    match deletes.Answers[0] with
                    | Error message -> Assert.That(message, Does.Not.Contain($"{childBranchId}"))
                    | Ok _ -> Assert.Fail("The forced parent delete succeeded while its child's delete failed.")

                    Assert.That(deletes.Answers[1], Is.EqualTo(answeredOk))
                    Assert.That(featureDocument.Writes, Is.EqualTo(1), "Only the retry records the parent's logical delete.")
                    Assert.That(childDocument.Writes, Is.EqualTo(1), "Only the retry records the child's logical delete.")

                    Assert.That(
                        referenceDeletes parentSaveDocument
                        + referenceDeletes childSaveDocument,
                        Is.Zero
                    )

                    Assert.That(
                        branchDeletionsScheduled deletes.Reminders
                        |> Array.distinct,
                        Is.EquivalentTo([| childBranchId; featureBranchId |])
                    ))
            )

            let! child =
                runSteps
                    "1.00"
                    branches
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver childBranchId
                    ]

            Assert.That(child.Answers, Is.EqualTo([| answeredOk |]))
            Assert.That(referenceDeletes childSaveDocument, Is.EqualTo(1))
            Assert.That(referenceDeletes parentSaveDocument, Is.Zero, "The child's event deletes only the child's References.")

            let! parent =
                runSteps
                    "1.00"
                    branches
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            Assert.That(parent.Answers, Is.EqualTo([| answeredOk |]))
            Assert.That(referenceDeletes parentSaveDocument, Is.EqualTo(1))
            Assert.That(referenceDeletes childSaveDocument, Is.EqualTo(1))
        }

    /// #1405 undelete: a Branch undelete restores the References its delete's event deleted, with the undelete's
    /// CorrelationId. A Reference deleted on its own, before the Branch delete or after its cascade, stays deleted.
    /// Delivering either event again changes nothing.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUndeleteRestoresOnlyTheReferencesItsBranchDeleteDeleted() =
        task {
            let cascaded = save featureBranchId 1L
            let deletedBefore = save featureBranchId 2L
            let deletedAfter = save featureBranchId 3L
            let cascadedDocument = referenceDocument cascaded

            let deletedBeforeDocument =
                referenceDocumentWith
                    deletedBefore
                    [
                        referenceEvent "reference-delete-before" (ReferenceEventType.LogicalDeleted(false, "own"))
                    ]

            let deletedAfterDocument =
                referenceDocumentWith
                    deletedAfter
                    [
                        referenceEvent "branch-delete-restore" (ReferenceEventType.LogicalDeleted(true, "cascade"))
                        referenceEvent "reference-delete-after" (ReferenceEventType.LogicalDeleted(false, "own"))
                    ]

            let branch = featureBranchDocument ()

            let references =
                [
                    cascaded, cascadedDocument
                    deletedBefore, deletedBeforeDocument
                    deletedAfter, deletedAfterDocument
                ]

            let! _ =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Command(
                            featureBranchId,
                            BranchCommand.DeleteLogical(false, "test delete", false, None),
                            "branch-delete-restore"
                        )
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                        BranchDeleteCascadeStorage.Command(featureBranchId, BranchCommand.Undelete, "branch-undelete-restore")
                    ]

            let writesBefore =
                cascadedDocument.Writes
                + deletedBeforeDocument.Writes
                + deletedAfterDocument.Writes

            let! restored =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                    ]

            let restoreWrites =
                cascadedDocument.Writes
                + deletedBeforeDocument.Writes
                + deletedAfterDocument.Writes
                - writesBefore

            let! duplicates =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(restored.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(duplicates.Answers, Is.EqualTo([| answeredOk; answeredOk |]))
                    Assert.That(isLogicallyDeleted (BranchDeleteCascadeStorage.storedEvents branch), Is.False)

                    Assert.That(
                        referenceDeletionHistory cascadedDocument,
                        Is.EqualTo(
                            [
                                "deleted", "branch-delete-restore"
                                "undeleted", "branch-undelete-restore"
                            ]
                        )
                    )

                    Assert.That(deletedBeforeDocument.Writes, Is.Zero, "A Reference deleted before the Branch delete stays deleted.")
                    Assert.That(deletedAfterDocument.Writes, Is.Zero, "A Reference deleted again on its own stays deleted.")
                    Assert.That(restoreWrites, Is.EqualTo(1))
                    Assert.That(duplicates.Reminders, Is.Empty))
            )
        }

    /// #1442 recovery: an Undeleted delivery restores one Reference and fails on another, and the restored one is then
    /// deleted on its own. The redelivery restores only the Reference that failed. Later duplicates write and schedule
    /// nothing, even when the listing still shows the Branch's delete as current. The undone Branch delete's reminders
    /// erase nothing, and each independent delete's reminder still goes on to erase.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUndeleteRedeliveryRestoresOnlyWhatFailedAndKeepsIndependentDeletes() =
        task {
            let failing = save featureBranchId 1L
            let deletedAfterRestore = save featureBranchId 2L
            let deletedBefore = save featureBranchId 3L
            let failingDocument = referenceDocument failing
            let deletedAfterRestoreDocument = referenceDocument deletedAfterRestore
            let deletedBeforeDocument = referenceDocument deletedBefore
            let branch = featureBranchDocument ()
            let deleteAlone = ReferenceCommand.DeleteLogical(false, "own")

            let references =
                [
                    failing, failingDocument
                    deletedAfterRestore, deletedAfterRestoreDocument
                    deletedBefore, deletedBeforeDocument
                ]

            let run = runSteps "1.00" [ featureBranchId, branch ] references

            let writes () =
                failingDocument.Writes
                + deletedAfterRestoreDocument.Writes
                + deletedBeforeDocument.Writes

            let! deleted =
                run [] [
                    BranchDeleteCascadeStorage.CommandReference(deletedBefore.ReferenceId, deleteAlone, "reference-delete-before-branch")
                    BranchDeleteCascadeStorage.Command(featureBranchId, BranchCommand.DeleteLogical(false, "test delete", false, None), "branch-delete-partial")
                    BranchDeleteCascadeStorage.Deliver featureBranchId
                    BranchDeleteCascadeStorage.Command(featureBranchId, BranchCommand.Undelete, "branch-undelete-partial")
                ]

            // What a listing that hasn't caught up shows later: the Branch's delete is still this Reference's latest one.
            let staleRow = box (referenceRow deletedAfterRestoreDocument)

            // The restore's write fails, and so does the Reference's own rewrite when the subscriber asks about it.
            failWrites 2 failingDocument

            let! failed =
                run [] [
                    BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                ]

            let afterFailure = referenceDeletionHistory failingDocument, referenceDeletionHistory deletedAfterRestoreDocument

            let! deletedAgain =
                run [] [
                    BranchDeleteCascadeStorage.CommandReference(deletedAfterRestore.ReferenceId, deleteAlone, "reference-delete-after-restore")
                ]

            let writesBeforeRedelivery = writes ()

            let! redelivered =
                run [] [
                    BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                ]

            let redeliveryWrites = writes () - writesBeforeRedelivery

            let! stale =
                run [
                        deletedAfterRestore.ReferenceId, staleRow
                    ] [
                    BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                ]

            let! duplicate =
                run [] [
                    BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                ]

            let duplicateWrites =
                writes ()
                - writesBeforeRedelivery
                - redeliveryWrites

            let reminders = Array.append deleted.Reminders deletedAgain.Reminders

            /// Delivers the reminder that the delete with the given CorrelationId stored for the Reference.
            let remind (reference: ReferenceDto) correlationId =
                BranchDeleteCascadeStorage.RemindReference(reference.ReferenceId, referenceReminder reminders reference correlationId)

            let! undoneReminders =
                run [] [
                    remind failing "branch-delete-partial"
                    remind deletedAfterRestore "branch-delete-partial"
                ]

            let! independentReminders =
                run [] [
                    remind deletedAfterRestore "reference-delete-after-restore"
                    remind deletedBefore "reference-delete-before-branch"
                ]

            let restored =
                [
                    "deleted", "branch-delete-partial"
                    "undeleted", "branch-undelete-partial"
                ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(deleted.Answers, Is.All.EqualTo(answeredOk))
                    Assert.That(deletedAgain.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(Result.isError failed.Answers[0], Is.True, "A delivery that left a Reference deleted fails, so it is redelivered.")

                    Assert.That(
                        afterFailure,
                        Is.EqualTo(([ "deleted", "branch-delete-partial" ], restored)),
                        "The failed delivery restored only one of the two."
                    )

                    Assert.That(redelivered.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(redeliveryWrites, Is.EqualTo(1), "Only the Reference that failed is written again.")
                    Assert.That(duplicate.Answers, Is.EqualTo([| answeredOk |]))
                    Assert.That(duplicateWrites, Is.Zero, "Duplicates store no event, so they publish none.")

                    Assert.That(
                        Array.concat [ failed.Reminders
                                       redelivered.Reminders
                                       stale.Reminders
                                       duplicate.Reminders ],
                        Is.Empty,
                        "No Undeleted delivery schedules a reminder."
                    )

                    Assert.That(referenceDeletionHistory failingDocument, Is.EqualTo(restored))

                    Assert.That(
                        referenceDeletionHistory deletedAfterRestoreDocument,
                        Is.EqualTo(
                            restored
                            @ [
                                "deleted", "reference-delete-after-restore"
                            ]
                        ),
                        "A Reference deleted on its own after its restore stays deleted."
                    )

                    Assert.That(
                        referenceDeletionHistory deletedBeforeDocument,
                        Is.EqualTo(
                            [
                                "deleted", "reference-delete-before-branch"
                            ]
                        ),
                        "A Reference deleted on its own before the Branch delete stays deleted."
                    )

                    Assert.That(undoneReminders.Answers, Is.EqualTo([| answeredOk; answeredOk |]), "The undone Branch delete's reminders are cleared.")

                    // An independent delete's reminder isn't skipped: it goes on to erase, and reaches an erase
                    // dependency this harness doesn't provide.
                    Assert.That(
                        independentReminders.Answers,
                        Is.All.EqualTo(Result<string, string>.Error "Unexpected exact relationship call EnsureAbsentAsync.")
                    ))
            )
        }

    /// #1405 undelete: Service Bus delivers the Branch delete's event only after the undelete, or delivers the undelete's
    /// event first. Neither deletes a Reference, and the delete's own physical-deletion reminder erases nothing.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ADeleteDeliveredAfterItsUndeleteDeletesNothing() =
        task {
            let reference = save featureBranchId 1L
            let document = referenceDocument reference
            let branch = featureBranchDocument ()

            let! commands =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(
                            featureBranchId,
                            BranchCommand.DeleteLogical(false, "test delete", false, None),
                            "branch-delete-late"
                        )
                        BranchDeleteCascadeStorage.Command(featureBranchId, BranchCommand.Undelete, "branch-undelete-early")
                    ]

            let! run =
                runSteps
                    "0"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                        BranchDeleteCascadeStorage.RemindBranch(featureBranchId, branchReminder commands.Reminders "branch-delete-late")
                    ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(commands.Answers, Is.EqualTo([| answeredOk; answeredOk |]))
                    Assert.That(run.Answers, Is.EqualTo([| answeredOk; answeredOk; answeredOk |]))
                    Assert.That(document.Writes, Is.Zero, "No Reference is deleted.")
                    Assert.That(branch.ClearAttempts, Is.Zero, "The undone delete's reminder doesn't erase the Branch.")
                    Assert.That(isLogicallyDeleted (BranchDeleteCascadeStorage.storedEvents branch), Is.False))
            )
        }

    /// #1405 undelete, then delete again: the undelete's event is never delivered before the second delete's event. That
    /// delivery stores the undelete on the References, then deletes them again with the second delete's CorrelationId
    /// and retention. The undelete's late
    /// event changes nothing, and the first delete's Branch and Reference reminders erase nothing; the second delete's
    /// reminders go on to erase.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ASecondDeleteRestartsRetentionAndTheFirstDeletesRemindersEraseNothing() =
        task {
            let reference = save featureBranchId 1L
            let document = referenceDocument reference
            let branch = featureBranchDocument ()
            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let! first =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-first")
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                        BranchDeleteCascadeStorage.Command(featureBranchId, BranchCommand.Undelete, "branch-undelete-lost")
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-second")
                    ]

            let started = Grace.Shared.Utilities.getCurrentInstant ()

            let! second =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            let writesAfterSecond = document.Writes
            let reminders = Array.append first.Reminders second.Reminders

            let! late =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                        BranchDeleteCascadeStorage.RemindReference(reference.ReferenceId, referenceReminder reminders reference "branch-delete-first")
                        BranchDeleteCascadeStorage.RemindBranch(featureBranchId, branchReminder reminders "branch-delete-first")
                    ]

            let lateWrites = document.Writes - writesAfterSecond
            let lateClears = branch.ClearAttempts + document.ClearAttempts

            let! current =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.RemindReference(reference.ReferenceId, referenceReminder reminders reference "branch-delete-second")
                        BranchDeleteCascadeStorage.RemindBranch(featureBranchId, branchReminder reminders "branch-delete-second")
                    ]

            let secondReminder = referenceReminder reminders reference "branch-delete-second"

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(
                        first.Answers,
                        Is.EqualTo(
                            [|
                                answeredOk
                                answeredOk
                                answeredOk
                                answeredOk
                            |]
                        )
                    )

                    Assert.That(second.Answers, Is.EqualTo([| answeredOk |]))

                    Assert.That(
                        referenceDeletionHistory document,
                        Is.EqualTo(
                            [
                                "deleted", "branch-delete-first"
                                "undeleted", "branch-undelete-lost"
                                "deleted", "branch-delete-second"
                            ]
                        )
                    )

                    Assert.That(
                        secondReminder.ReminderTime,
                        Is.InRange(started.Plus(Duration.FromDays 1.0), secondReminder.CreatedAt.Plus(Duration.FromDays 1.0)),
                        "The second delete's retention starts at its own delivery."
                    )

                    Assert.That(late.Answers, Is.EqualTo([| answeredOk; answeredOk; answeredOk |]))
                    Assert.That(lateWrites, Is.Zero, "The late undelete restores nothing while the second delete is current.")
                    Assert.That(lateClears, Is.Zero, "The first delete's reminders erase nothing.")
                    Assert.That(late.BranchNameLookups, Is.Zero)

                    // The second delete's reminders aren't kept: each goes on to erase, and reaches an erase dependency
                    // this harness doesn't provide.
                    Assert.That(current.Answers[0], Is.EqualTo(Result<string, string>.Error "Unexpected exact relationship call EnsureAbsentAsync."))
                    assertBranchEraseBlocked current 1)
            )
        }

    /// #1405 race: an Undeleted delivery reads the Branch live and the Reference deleted by the undone delete, and plans
    /// to restore it. Before its undelete reaches the Reference, the Branch is deleted again and that delete's delivery
    /// deletes the Reference again. The stale undelete then arrives. The Reference must end deleted by the second
    /// delete, after the stale delivery's failure and every redelivery.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AStaleRestoreArrivingAfterASecondDeleteLeavesTheReferenceDeleted() =
        task {
            let reference = save featureBranchId 1L
            let document = referenceDocument reference
            let branch = featureBranchDocument ()
            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let! _ =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-before-race")
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                        BranchDeleteCascadeStorage.Command(featureBranchId, BranchCommand.Undelete, "branch-undelete-stale")
                    ]

            // What the Undeleted delivery reads before it pauses: the Branch live, the Reference deleted by the first delete.
            let liveBranch = branch.Document
            let staleRow = box (referenceRow document)

            let! second =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-after-race")
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            let currentBranch = branch.Document

            // The paused delivery resumes with what it read; the Branch's second delete is already stored by then.
            branch.Document <- liveBranch
            document.BeforeCommit <- fun _ -> branch.Document <- currentBranch

            let! stale =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    [ reference.ReferenceId, staleRow ]
                    [
                        BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                    ]

            document.BeforeCommit <- ignore
            branch.Document <- currentBranch

            let! redelivered =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.DeliverUndeleted featureBranchId
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(second.Answers, Is.EqualTo([| answeredOk; answeredOk |]))
                    Assert.That(Result.isError stale.Answers[0], Is.True, "The stale delivery fails, so it is redelivered.")
                    Assert.That(redelivered.Answers, Is.EqualTo([| answeredOk; answeredOk |]))
                    Assert.That(isLogicallyDeleted (BranchDeleteCascadeStorage.storedEvents branch), Is.True)

                    Assert.That(
                        referenceDeletionHistory document,
                        Is.EqualTo(
                            [
                                "deleted", "branch-delete-before-race"
                                "undeleted", "branch-undelete-stale"
                                "deleted", "branch-delete-after-race"
                            ]
                        ),
                        "The Reference ends deleted by the second delete."
                    ))
            )
        }

    /// #1405 race: when the second delete's delivery can't store the undone delete's undelete on a Reference (its write
    /// fails, and so does the Reference's own rewrite), the delivery fails before it deletes that Reference with the second
    /// delete, and its redelivery stores the undelete and then the delete, in order.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ARedeleteWhoseUndeleteFailsWaitsForTheRedelivery() =
        task {
            let reference = save featureBranchId 1L
            let document = referenceDocument reference
            let branch = featureBranchDocument ()
            let delete = BranchCommand.DeleteLogical(false, "test delete", false, None)

            let! _ =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-undone")
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                        BranchDeleteCascadeStorage.Command(featureBranchId, BranchCommand.Undelete, "branch-undelete-unstored")
                        BranchDeleteCascadeStorage.Command(featureBranchId, delete, "branch-delete-current")
                    ]

            // The undelete's write fails, and so does the Reference's own rewrite when the subscriber asks about it.
            failWrites 2 document

            let! run =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    [ reference, document ]
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            Assert.That(Result.isError run.Answers[0], Is.True, "The delivery that couldn't store the undelete fails.")
            Assert.That(run.Answers[1], Is.EqualTo(answeredOk))

            Assert.That(
                referenceDeletionHistory document,
                Is.EqualTo(
                    [
                        "deleted", "branch-delete-undone"
                        "undeleted", "branch-undelete-unstored"
                        "deleted", "branch-delete-current"
                    ]
                )
            )
        }

    /// #1405 undelete during a delivery: the Branch is undeleted while its delete's event is deleting the References. The
    /// delivery sees the Branch changed and fails, and its redelivery restores every Reference the delete deleted.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUndeleteDuringADeliveryFailsItAndTheRedeliveryRestores() =
        task {
            let first = save featureBranchId 1L
            let second = save featureBranchId 2L
            let firstDocument = referenceDocument first
            let secondDocument = referenceDocument second
            let branch = featureBranchDocument ()

            let references =
                [
                    first, firstDocument
                    second, secondDocument
                ]

            let! _ =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Command(
                            featureBranchId,
                            BranchCommand.DeleteLogical(false, "test delete", false, None),
                            "branch-delete-raced"
                        )
                    ]

            // Another node stores the Branch's undelete while the delivery deletes the first Reference.
            let undeleted = ref false

            firstDocument.BeforeCommit <-
                fun _ ->
                    if not undeleted.Value then
                        undeleted.Value <- true

                        branch.Document <-
                            Some(
                                box (
                                    ActorTestHarness.toCosmosGrainDocument (
                                        List<BranchEvent>(
                                            BranchDeleteCascadeStorage.storedEvents branch
                                            @ [
                                                undeletedEvent "branch-undelete-raced"
                                            ]
                                        )
                                    )
                                )
                            )

            let! run =
                runSteps
                    "1.00"
                    [ featureBranchId, branch ]
                    references
                    []
                    [
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                        BranchDeleteCascadeStorage.Deliver featureBranchId
                    ]

            let raced =
                [
                    "deleted", "branch-delete-raced"
                    "undeleted", "branch-undelete-raced"
                ]

            Assert.Multiple(
                Action (fun () ->
                    Assert.That(Result.isError run.Answers[0], Is.True, "The delivery that raced the undelete fails, so it is redelivered.")
                    Assert.That(run.Answers[1], Is.EqualTo(answeredOk))
                    Assert.That(referenceDeletionHistory firstDocument, Is.EqualTo(raced))
                    Assert.That(referenceDeletionHistory secondDocument, Is.EqualTo(raced)))
            )
        }
