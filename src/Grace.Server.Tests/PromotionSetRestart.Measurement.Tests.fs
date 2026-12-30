namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Parameters.PromotionSet
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types
open Grace.Types.Common
open Grace.Types.PromotionSet
open NUnit.Framework
open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks

/// Runs only in the isolated copy prepared by scripts/tests/PromotionSetRestart.ps1.
module private ApplyRestart =
    /// Each marker belongs to one build and one PromotionSet or Reference.
    let folder () =
        let path = Environment.GetEnvironmentVariable "GRACE_34_PROBE"

        if not (IO.Directory.Exists path) then
            invalidOp "Run scripts/tests/PromotionSetRestart.ps1 -Hosted."

        path

    /// Read completed Reference writes, including duplicates against the same ID.
    let writes id = IO.Directory.GetFiles(folder (), $"{id}.*.ref")

    /// Count every completed write in this isolated process group, regardless of correlation ID.
    let writeCounts () =
        [
            for kind in [ "branch"; "set"; "queue"; "ref" ] -> kind, IO.Directory.GetFiles(folder (), $"*.{kind}").Length
        ]

    /// Compare the full ordered event payload, excluding the request-specific response envelope.
    let eventList (body: string) =
        use document = JsonDocument.Parse body
        document.RootElement.GetProperty("ReturnValue").Clone()

    /// Derive the v3 chain from the original computation, before the first Apply request.
    let expectedIds (computed: PromotionSetDto) (initial: Guid) =
        (initial, computed.Steps)
        ||> List.scan (fun parent step ->
            let parts =
                [
                    "grace.promotion-set.reference.v3"
                    string parent
                    string computed.PromotionSetId
                    string step.StepId
                    string step.AppliedDirectoryVersionId
                    string step.Order
                    if step.Order = 2 then "true" else "false"
                ]

            let seed = parts |> List.map (fun s -> $"{s.Length}:{s}") |> String.concat "|"
            let bytes = Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes seed)
            bytes[6] <- (bytes[6] &&& 15uy) ||| 80uy
            bytes[8] <- (bytes[8] &&& 63uy) ||| 128uy
            Guid(bytes[..15]))
        |> List.tail

    /// Stop at a confirmed step or lose a completed response. A timer can only fail the test.
    let interrupt stage repositoryId branchId initialId initialRoot (computed: PromotionSetDto) =
        task {
            let setId = string computed.PromotionSetId
            let key = IO.Path.Combine(folder (), $"{setId}.{stage}")
            let ids = expectedIds computed initialId
            let committed = stage = "ack"
            let count = if stage = "1" then 1 else 3
            TestContext.Out.WriteLine($"stage={stage} expected={ids} root={computed.Steps[2].AppliedDirectoryVersionId}")

            /// Use a fresh correlation ID on every attempt against the same set.
            let apply () =
                let p = ApplyPromotionSetParameters()
                p.OwnerId <- ownerId
                p.OrganizationId <- organizationId
                p.RepositoryId <- repositoryId
                p.PromotionSetId <- setId
                p.CorrelationId <- generateCorrelationId ()
                PromotionSetIntegrationHelpers.postAsync "/promotion-set/apply" (createJsonContent p)

            /// A returned HTTP status, even an error, is not a lost acknowledgement.
            let requireLoss (request: Task<HttpResponseMessage>) =
                task {
                    try
                        use! response = request.WaitAsync(TimeSpan.FromSeconds 30.)
                        let! body = response.Content.ReadAsStringAsync()
                        Assert.Fail($"Unexpected HTTP {response.StatusCode} {body}")
                    with :? HttpRequestException as error ->
                        TestContext.Out.WriteLine($"HTTP connection lost {error.HttpRequestError}")
                }

            IO.File.WriteAllText(key, setId)
            let pending = apply ()
            let clock = Diagnostics.Stopwatch.StartNew()

            while not (IO.File.Exists(key + ".hit")) && clock.Elapsed < TimeSpan.FromSeconds 60. do
                do! Task.Delay 50

            Assert.That(IO.File.Exists(key + ".hit"), Is.True, "Apply did not reach the selected interruption")
            let hit = IO.File.ReadAllText(key + ".hit").Split(' ')
            TestContext.Out.WriteLine($"stage={stage} process={hit[0]} observed={hit[1]}")

            if committed then
                Assert.That(hit[1], Is.EqualTo("aborted"))
                do! requireLoss pending
            else
                Assert.That(hit[1], Is.EqualTo(string ids[count - 1]))
                Assert.That(pending.IsCompleted, Is.False)

            // A suspended Apply owns the PromotionSet turn. Its marker records the in-turn status.
            let! warm = BranchServerTestHelpers.getBranchAsync repositoryId branchId

            let! warmStatus =
                task {
                    if committed then
                        let! dto = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
                        Assert.That(dto.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
                        return string dto.Status
                    else
                        Assert.That(hit[2], Is.EqualTo(string PromotionSetStatus.Running))
                        return hit[2]
                }

            TestContext.Out.WriteLine($"before restart status={warmStatus} branch={warm.LatestPromotion.ReferenceId} root={warm.LatestPromotion.DirectoryId}")
            Assert.That(warm.LatestPromotion.ReferenceId, Is.EqualTo(if committed then ids[2] else initialId))
            Assert.That(warm.LatestPromotion.DirectoryId, Is.EqualTo(if committed then computed.Steps[2].AppliedDirectoryVersionId else initialRoot))

            /// Record completed Created sends for each step separately from state writes.
            let observe phase =
                let counts = writeCounts ()

                let sends =
                    ids
                    |> List.map (fun id -> IO.Directory.GetFiles(folder (), $"{id}.*.sent").Length)

                TestContext.Out.WriteLine($"{phase} writes={counts} CreatedSends={sends}")
                counts, sends

            let expectedSends = List.init 3 (fun index -> if index < count then 1 else 0)
            let _, warmSends = observe "before restart"
            Assert.That(warmSends, Is.EqualTo(expectedSends))

            let! restart = AspireTestHost.restartGraceServerWithEvidenceAsync HostState.Value $"Apply {stage}"
            TestContext.Out.WriteLine($"restart={restart}")

            if not committed then
                do! requireLoss pending

            let! cold = PromotionSetIntegrationHelpers.getPromotionSetAsync repositoryId setId branchId
            let pid = IO.File.ReadAllText(IO.Path.Combine(folder (), $"{setId}.active"))
            let! branch = BranchServerTestHelpers.getBranchAsync repositoryId branchId

            TestContext.Out.WriteLine(
                $"cold process={pid} status={cold.Status} branch={branch.LatestPromotion.ReferenceId} root={branch.LatestPromotion.DirectoryId}"
            )

            Assert.That(pid, Is.Not.EqualTo(hit[0]))
            Assert.That(cold.Steps, Is.EqualTo(computed.Steps))

            if committed then
                Assert.That(cold.Status, Is.EqualTo(PromotionSetStatus.Succeeded))
            else
                Assert.That(cold.Status, Is.Not.EqualTo(PromotionSetStatus.Succeeded))

            Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo(if committed then ids[2] else initialId))
            Assert.That(branch.LatestPromotion.DirectoryId, Is.EqualTo(if committed then computed.Steps[2].AppliedDirectoryVersionId else initialRoot))

            for i, id in List.indexed ids do
                Assert.That((writes id).Length, Is.EqualTo(if i < count then 1 else 0), string id)

                if i < count then
                    let! saved = BranchServerTestHelpers.getReferenceAsync repositoryId computed.TargetBranchId id
                    Assert.That(saved.ReferenceId, Is.EqualTo(id))
                    Assert.That(saved.DirectoryId, Is.EqualTo(computed.Steps[i].AppliedDirectoryVersionId))

            let! prior = PromotionSetIntegrationHelpers.getEventsAsync repositoryId setId
            let beforeRetry, priorSends = observe "before retry"
            Assert.That(priorSends, Is.EqualTo(expectedSends))
            let timer = Diagnostics.Stopwatch.StartNew()
            use! retry = apply ()
            let! body = retry.Content.ReadAsStringAsync()
            TestContext.Out.WriteLine($"retry={retry.StatusCode} ms={timer.ElapsedMilliseconds}")
            let! events = PromotionSetIntegrationHelpers.getEventsAsync repositoryId setId
            let afterRetry, finalSends = observe "after retry"
            let! finalBranch = BranchServerTestHelpers.getBranchAsync repositoryId branchId

            /// Compare the current Promotion and its root without relying on sequence object identity.
            let assertUnchanged () =
                Assert.That(finalBranch.LatestPromotion.ReferenceId, Is.EqualTo(branch.LatestPromotion.ReferenceId))
                Assert.That(finalBranch.LatestPromotion.DirectoryId, Is.EqualTo(branch.LatestPromotion.DirectoryId))

            // A refused plain Apply must leave the Branch unchanged. Still require HTTP 200 below.
            if retry.StatusCode <> HttpStatusCode.OK then
                assertUnchanged ()
                Assert.That(finalSends, Is.EqualTo(priorSends))
                Assert.That(afterRetry, Is.EqualTo(beforeRetry))

            Assert.That(retry.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            Assert.That(finalBranch.LatestPromotion.ReferenceId, Is.EqualTo(ids[2]))

            if committed then
                // The HTTP response was dropped after success. No storage acknowledgement was lost.
                assertUnchanged ()
                Assert.That(finalSends, Is.EqualTo(priorSends))
                Assert.That(JsonElement.DeepEquals(eventList prior, eventList events), Is.True, "Retry changed PromotionSet events")
                Assert.That(afterRetry, Is.EqualTo(beforeRetry), "Retry changed isolated write counts")
                use doc = JsonDocument.Parse body
                Assert.That(doc.RootElement.GetProperty("Properties").GetProperty("ReferenceId").GetGuid(), Is.EqualTo(ids[2]))
            else
                // Retrying Create republishes the saved Created event for each existing Reference.
                Assert.That(finalSends, Is.EqualTo(priorSends |> List.map ((+) 1)))

            let! history = BranchServerTestHelpers.getBranchReferencesAsync repositoryId branchId

            let members =
                history
                |> Array.filter (fun r ->
                    r.Links
                    |> Seq.contains (ReferenceLinkType.IncludedInPromotionSet computed.PromotionSetId))

            Assert.That(members |> Array.map _.ReferenceId, Is.EquivalentTo(ids))

            for i, id in List.indexed ids do
                Assert.That((writes id).Length, Is.EqualTo(1), string id)
                let saved = members |> Array.find (fun r -> r.ReferenceId = id)
                Assert.That(saved.DirectoryId, Is.EqualTo(computed.Steps[i].AppliedDirectoryVersionId))

            use log = JsonDocument.Parse events

            // ApplyStarted is a string. Applied carries the terminal ReferenceId.
            let applied =
                log.RootElement.GetProperty("ReturnValue").EnumerateArray()
                |> Seq.choose (fun e ->
                    match e.GetProperty("Event").Deserialize<PromotionSetEventType>(Constants.JsonSerializerOptions) with
                    | Applied referenceId -> Some referenceId
                    | _ -> Option.None)
                |> Seq.exactlyOne

            Assert.That(applied, Is.EqualTo(ids[2]))
        }

    /// Sample one Commit without a historical baseline or a provider byte measurement.
    let commitSample () =
        task {
            let repositoryId = repositoryIds[0]
            let! branch = PromotionBaseHelpers.createBranchAsync repositoryId "CommitControl"
            do! BranchServerTestHelpers.enableCommitAsync repositoryId branch
            let! file = BranchServerTestHelpers.uploadTextFileAsync repositoryId "commit.txt" (string (Guid.NewGuid()))
            let! root = BranchServerTestHelpers.saveRootWithFilesAsync repositoryId [ file ]
            let before = writeCounts ()
            let! id = BranchServerTestHelpers.createRootReferenceAsync repositoryId "/branch/commit" branch root
            let after = writeCounts ()
            let record = writes id |> Array.exactlyOne |> IO.File.ReadAllText
            let fields = record.Split(' ')

            TestContext.Out.WriteLine(
                $"Single Commit sample (no baseline) id={id} writesBefore={before} writesAfter={after} ReferenceStateJsonBytes={fields[1]}"
            )

            Assert.That(fields[2], Is.EqualTo("Commit"))
            Assert.That(Int32.Parse(fields[1]), Is.Positive)
            Assert.That(List.find (fst >> (=) "branch") after, Is.EqualTo(List.find (fst >> (=) "branch") before))
        }

/// Run one explicit measurement at a time with the disposable server build.
[<NonParallelizable>]
type PromotionSetRestartMeasurements() =
    /// Measure non-Promotion state writes without a restart.
    [<Test; Explicit("Use scripts/tests/PromotionSetRestart.ps1 -Hosted")>]
    member _.ApplyRestartCommitSample() = ApplyRestart.commitSample ()

    /// Interrupt before creating the second Reference.
    [<Test; Explicit("Use scripts/tests/PromotionSetRestart.ps1 -Hosted")>]
    member _.ApplyRestartAfterFirst() = PromotionSetRouteIntegrationTests.ThreeInputs(ApplyRestart.interrupt "1")

    /// Interrupt before publishing the terminal Reference.
    [<Test; Explicit("Use scripts/tests/PromotionSetRestart.ps1 -Hosted")>]
    member _.ApplyRestartAfterTerminal() = PromotionSetRouteIntegrationTests.ThreeInputs(ApplyRestart.interrupt "3")

    /// Abort the successful response and retry after restarting Grace.Server.
    [<Test; Explicit("Use scripts/tests/PromotionSetRestart.ps1 -Hosted")>]
    member _.ApplyRestartLostResponse() = PromotionSetRouteIntegrationTests.ThreeInputs(ApplyRestart.interrupt "ack")
