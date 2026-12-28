namespace Grace.Server.Tests

open Grace.Actors
open Grace.Actors.Extensions.MemoryCache
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Reference
open NodaTime
open NUnit.Framework
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Mirrors only the Cosmos fields that participate in the append example.
type BranchDocument() =
    member val PartitionKey = "" with get, set
    member val PartitionKey2 = "" with get, set
    member val PartitionKey3 = "" with get, set
    member val State = List<BranchEvent>() with get, set

/// An alternative domain model used only by the v1 contract examples.
type private Audience =
    | EligibleBeforeCutoff
    | CopyOnly of Guid

/// These literals are independent of both Grace serializers and of the current domain field names.
[<NonParallelizable>]
type BranchStorageTests() =
    let source = Guid.Parse "11111111-1111-4111-8111-111111111111"
    let branch = Guid.Parse "22222222-2222-4222-8222-222222222222"

    let metadata =
        """{"Timestamp":"2026-01-02T03:04:05Z","CorrelationId":"test","Principal":"user:test","ClientType":null,"Properties":{"BranchId":"22222222-2222-4222-8222-222222222222","RepositoryId":"33333333-3333-4333-8333-333333333333"}}"""

    /// Wraps an independently written case in the stored event envelope.
    let entry payload =
        """{"Revision":1,"Event":"""
        + payload
        + ""","Metadata":"""
        + metadata
        + "}"

    let all = entry """{"revealed":{"operationId":"op","revealAllReferences":true,"sourceReferenceId":null}}"""
    let one = entry """{"revealed":{"operationId":"op","revealAllReferences":false,"sourceReferenceId":"11111111-1111-4111-8111-111111111111"}}"""
    let disabled = entry """{"enabledSave":false}"""
    // Created stores the initial Reference as a JSON string inside Properties. The reducer reads it on replay.
    let initialReference =
        """{"Class":"ReferenceDto","ReferenceId":"00000000-0000-0000-0000-000000000000","OwnerId":"00000000-0000-0000-0000-000000000000","OrganizationId":"00000000-0000-0000-0000-000000000000","RepositoryId":"00000000-0000-0000-0000-000000000000","BranchId":"00000000-0000-0000-0000-000000000000","DirectoryId":"00000000-0000-0000-0000-000000000000","Sha256Hash":"","Blake3Hash":"","ReferenceType":"save","ReferenceText":"","Links":[],"Visibility":"private","Ownership":"repositoryOwned","CreatedAt":"2026-01-01T00:00:00Z","DeleteReason":""}"""

    let created =
        entry
            """{"created":{"branchId":"22222222-2222-4222-8222-222222222222","branchName":"demo","parentBranchId":"00000000-0000-0000-0000-000000000000","basedOn":"00000000-0000-0000-0000-000000000000","ownerId":"44444444-4444-4444-8444-444444444444","organizationId":"55555555-5555-4555-8555-555555555555","repositoryId":"33333333-3333-4333-8333-333333333333","initialPermissions":["save"],"visibility":"private","ownership":"repositoryOwned","creatorUserId":"user:test"}}"""

        |> fun json ->
            json.Replace(
                "\"Properties\":{",
                "\"Properties\":{\"basedOnReferenceDto\":"
                + JsonSerializer.Serialize(initialReference)
                + ","
            )

    /// Write synthetic storage JSON independently of Grace. Distinct IDs and times expose reordered events.
    let history (settings: string list) =
        let entries = created :: one :: settings

        entries
        |> List.mapi (fun index json ->
            json
                .Replace("\"CorrelationId\":\"test\"", $"\"CorrelationId\":\"change-{index}\"")
                .Replace("03:04:05Z", $"03:04:0{index}.000Z")
            |> JsonElement.Parse)
        |> List.toArray

    /// The first writer knows only the Boolean representation of EnabledSave.
    let saveV1 enabled = entry (if enabled then """{"enabledSave":true}""" else """{"enabledSave":false}""")

    /// Reads a single event through the same options used for a Cosmos document.
    let read (json: string) = JsonSerializer.Deserialize<BranchEvent>(json, BranchStorage.options)

    /// A new record forces the writer to encode the values instead of replaying the original entry.
    let fresh (saved: BranchEvent) : BranchEvent = { Event = saved.Event; Metadata = saved.Metadata }

    /// Maps the replacement union to v1 without exposing it to production code.
    let encode audience =
        let choice, id =
            match audience with
            | EligibleBeforeCutoff -> true, None
            | CopyOnly id -> false, Some id

        let saved: BranchEvent = { Event = BranchEventType.Revealed("op", choice, id); Metadata = (read all).Metadata }
        JsonSerializer.SerializeToElement(saved, BranchStorage.options)

    /// Only the synthetic writer can emit a record (v2) or a named mode (v3).
    let versioned (revision: int) payload =
        (entry payload)
            .Replace("\"Revision\":1", $"\"Revision\":{revision}")

    /// Project newer settings onto the Boolean understood by the shipped reducer. Keep the stored JSON separate.
    let decodeSetting v3Only (saved: JsonElement) =
        let revision = saved.GetProperty("Revision").GetInt32()
        let payload = saved.GetProperty("Event")

        match payload.TryGetProperty "enabledSave" with
        | true, _ when v3Only && revision <> 3 -> raise (JsonException("This reader requires v3 EnabledSave."))
        | true, body when revision = 2 || revision = 3 ->
            let enabled =
                if revision = 2 then
                    body.GetProperty("enabled").GetBoolean()
                else
                    match body.GetProperty("mode").GetString() with
                    | "enabled" -> true
                    | "disabled" -> false
                    | _ -> raise (JsonException("Unknown EnabledSave mode."))

            JsonSerializer.Serialize({| Revision = 1; Event = {| enabledSave = enabled |}; Metadata = saved.GetProperty "Metadata" |})
            |> read
        | _ -> read (saved.GetRawText())

    /// Load every event before replacing State. Reuse the production writer for v1 and retain newer JSON verbatim.
    let appendSetting replace enabled (before: JsonElement array) =
        let prior =
            before
            |> Array.map (fun saved ->
                let event = decodeSetting false saved

                if saved.GetProperty("Revision").GetInt32() = 1 then
                    JsonSerializer.SerializeToElement(event, BranchStorage.options)
                else
                    saved)

        let mode = if enabled then "enabled" else "disabled"
        let added = versioned 3 (JsonSerializer.Serialize({| enabledSave = {| mode = mode |} |}))

        Array.append prior [| JsonElement.Parse added |]
        |> JsonSerializer.Serialize
        |> fun (json: string) -> JsonSerializer.Deserialize<JsonElement array>(json)
        |> replace

    /// Compare every earlier value at its original index, including the nested initial Reference string.
    let preservesHistory (before: JsonElement array) (after: JsonElement array) =
        after.Length = before.Length + 1
        && Array.forall2 (fun old saved -> JsonElement.DeepEquals(old, saved)) before after[.. before.Length - 1]

    /// Use the real Branch serializer and actor. The store and both message senders stay in memory.
    let withSaveHistory settings (run: _ -> _ -> _ -> Task<unit>) =
        let factory = ActorTestHarness.grainFactory (fun _ _ -> failwith "Unexpected grain.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let stored =
                    StoredGrainDocument<List<BranchEvent>>(
                        (fun events -> box (JsonSerializer.Serialize(events, BranchStorage.options))),
                        (fun value -> JsonSerializer.Deserialize<List<BranchEvent>>(unbox<string> value, BranchStorage.options)),
                        (fun () -> List<BranchEvent>())
                    )

                stored.EnforceEtag <- true
                stored.Document <- Some(box (JsonSerializer.Serialize(history settings)))

                /// Load a separate copy and version on each activation.
                let activate onDeactivate =
                    task {
                        let grain = Grace.Actors.Branch.BranchActor(stored.Activate())
                        let id = GrainId.Create(GrainType.Create "branch", GrainIdKeyExtensions.CreateGuidKey branch)
                        ActorTestHarness.attachGrain grain id factory onDeactivate
                        do! grain.OnActivateAsync(CancellationToken.None)
                        return grain :> Grace.Actors.Interfaces.IBranchActor
                    }

                let sender = RecordingServiceBusSender(0)
                let restore = ServiceBusPublishers.redirect sender

                try
                    do! run stored activate sender
                finally
                    restore ()
            })

    /// Exercise the Branch command and publisher with two independent views of one in-memory v1 document.
    [<TestCase(true); TestCase(false); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EnableSaveRejectsStaleReplacementAndReplaysWithoutPublishing(enabled: bool) =
        withSaveHistory [ saveV1 true ] (fun stored activate sender ->
            task {
                let! winner = activate ignore
                let! stale = activate ignore
                let! changed = winner.Handle (BranchCommand.EnableSave false) (EventMetadata.New "winner" "user:test")
                Assert.That(Result.isOk changed, Is.True)
                Assert.That(sender.Accepted, Has.Length.EqualTo 1)
                let committed = stored.Document
                let! rejected = stale.Handle (BranchCommand.EnableSave enabled) (EventMetadata.New "stale" "user:test")

                match rejected with
                | Error error -> Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.FailedWhileApplyingEvent))
                | Ok _ -> Assert.Fail("The winning setting belongs to a different request.")

                Assert.That(stored.RejectedWrites, Is.EqualTo 1)
                Assert.That(stored.Document, Is.EqualTo committed)
                let! reloaded = stale.GetEvents "reload"
                Assert.That(reloaded[3].Metadata.CorrelationId, Is.EqualTo "winner")
                let! replay = activate ignore
                let! events = replay.GetEvents "replay"
                Assert.That(events.Count, Is.EqualTo 4)

                Assert.That(
                    (Services.foldPersistedBranchEvents events)
                        .SaveEnabled,
                    Is.False
                )

                Assert.That(stored.Writes, Is.EqualTo 1)

                match Seq.exactlyOne sender.Accepted with
                | Grace.Types.Events.GraceEvent.BranchEvent saved ->
                    Assert.That(saved.Event, Is.EqualTo(BranchEventType.EnabledSave false))
                    Assert.That(saved.Metadata.CorrelationId, Is.EqualTo "winner")
                | _ -> Assert.Fail("Expected the winning EnabledSave event.")
            })

    /// The Branch stream writer raises a CosmosException. Orleans can wrap it before the actor sees it.
    [<TestCase(Net.HttpStatusCode.PreconditionFailed, false, false)>]
    [<TestCase(Net.HttpStatusCode.PreconditionFailed, true, false)>]
    [<TestCase(Net.HttpStatusCode.PreconditionFailed, true, true)>]
    [<TestCase(Net.HttpStatusCode.Conflict, true, false)>]
    [<TestCase(Net.HttpStatusCode.NotFound, true, false)>]
    [<TestCase(Net.HttpStatusCode.BadRequest, true, false)>]
    [<TestCase(Net.HttpStatusCode.Unauthorized, true, false)>]
    [<TestCase(Net.HttpStatusCode.Forbidden, true, false)>]
    [<TestCase(Net.HttpStatusCode.RequestEntityTooLarge, true, false)>]
    [<TestCase(Net.HttpStatusCode.TooManyRequests, true, false)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EnableSaveReportsCosmosRefusal(status: Net.HttpStatusCode, wrapped: bool, failReload: bool) =
        withSaveHistory [] (fun stored activate sender ->
            task {
                let mutable retired = false
                let! actor = activate (fun () -> retired <- true)
                let refusal = Microsoft.Azure.Cosmos.CosmosException("Write refused", status, 0, "test", 0.0)
                let mutable attempts = 0

                stored.BeforeCommit <-
                    fun _ ->
                        attempts <- attempts + 1
                        if wrapped then raise (OrleansException("Storage failure", refusal))
                        raise refusal

                if failReload then
                    stored.BeforeRead <- fun () -> raise (TimeoutException("Reload unavailable."))

                let! result = actor.Handle (BranchCommand.EnableSave false) (EventMetadata.New "refused" "user:test")

                match result with
                | Error error ->
                    Assert.That(error.CorrelationId, Is.EqualTo "refused")
                    Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.FailedWhileApplyingEvent))
                | Ok _ -> Assert.Fail("Cosmos refused the write.")

                if failReload then Assert.That(retired, Is.True)
                Assert.That(attempts, Is.EqualTo 1)
                Assert.That(stored.Writes, Is.Zero)
                Assert.That(sender.Accepted, Is.Empty)
            })

    /// The original call confirms its append on reload. An ordinary duplicate still fails without another send.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EnableSaveConfirmsLostReplyAndPublishesOnceBeforeRejectingDuplicate(cosmosTimeout: bool) =
        withSaveHistory [ saveV1 true ] (fun stored activate sender ->
            task {
                let! first = activate ignore
                let mutable reloads = 0
                stored.BeforeRead <- fun () -> reloads <- reloads + 1

                stored.AfterCommit <-
                    fun _ ->
                        if cosmosTimeout then
                            let timeout = Microsoft.Azure.Cosmos.CosmosException("Lost reply", Net.HttpStatusCode.RequestTimeout, 0, "test", 0.0)
                            raise (OrleansException("Storage failure", timeout))

                        raise (TimeoutException("Lost write reply."))

                /// Repeat the same setting request with its original correlation ID.
                let change actor =
                    (actor: Grace.Actors.Interfaces.IBranchActor)
                        .Handle
                        (BranchCommand.EnableSave false)
                        (EventMetadata.New "lost" "user:test")

                let! result = change first

                match result with
                | Ok response -> Assert.That(response.CorrelationId, Is.EqualTo "lost")
                | Error error -> Assert.Fail(error.Error)

                Assert.That(reloads, Is.EqualTo 1)
                Assert.That(stored.Writes, Is.EqualTo 1)

                match Seq.exactlyOne sender.Accepted with
                | Grace.Types.Events.GraceEvent.BranchEvent saved ->
                    Assert.That(saved.Metadata.CorrelationId, Is.EqualTo "lost")
                    Assert.That(saved.Event, Is.EqualTo(BranchEventType.EnabledSave false))
                | _ -> Assert.Fail("Expected the confirmed EnabledSave event.")

                stored.AfterCommit <- ignore
                let! replay = activate ignore
                let! events = replay.GetEvents "verify"
                Assert.That(events.Count, Is.EqualTo 4)
                Assert.That(events[3].Metadata.CorrelationId, Is.EqualTo "lost")
                Assert.That(events[3].Event, Is.EqualTo(BranchEventType.EnabledSave false))
                let! retry = change replay

                match retry with
                | Error error -> Assert.That(error.Error, Is.EqualTo(BranchError.getErrorMessage BranchError.DuplicateCorrelationId))
                | Ok _ -> Assert.Fail("The current actor rejects this retry as a duplicate.")

                Assert.That(stored.Writes, Is.EqualTo 1, "A retry after a committed EnableSave must not append a second setting.")
                Assert.That(sender.Accepted, Has.Length.EqualTo 1)
            })

    /// A lagging reload can show the requested setting from an earlier write without confirming this append.
    [<TestCase(false); TestCase(true); Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EnableSaveDoesNotConfirmAnEarlierSettingAfterLostReply(unavailable: bool) =
        withSaveHistory [ saveV1 false ] (fun stored activate sender ->
            task {
                let! actor = activate ignore
                stored.StaleReads <- 1

                stored.AfterCommit <-
                    fun _ ->
                        if unavailable then
                            let failure = Microsoft.Azure.Cosmos.CosmosException("Unavailable", Net.HttpStatusCode.ServiceUnavailable, 0, "test", 0.0)
                            raise (OrleansException("Storage failure", failure))

                        raise (TimeoutException("Lost write reply."))

                let! result = actor.Handle (BranchCommand.EnableSave false) (EventMetadata.New "missing" "user:test")

                match result with
                | Error error ->
                    Assert.That(error.CorrelationId, Is.EqualTo "missing")
                    Assert.That(error.Error, Does.Contain "Do not resend")
                | Ok _ -> Assert.Fail("The reload did not contain the attempted append.")

                Assert.That(stored.StaleReads, Is.Zero)
                Assert.That(stored.Writes, Is.EqualTo 1)
                Assert.That(stored.RejectedWrites, Is.Zero)
                Assert.That(sender.Accepted, Is.Empty)
            })

    /// Another request can append the same setting at the expected position without confirming this write.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EnableSaveDoesNotConfirmAnotherCorrelationIdAfterLostReply() =
        withSaveHistory [] (fun stored activate sender ->
            task {
                let! actor = activate ignore

                stored.AfterCommit <-
                    fun events ->
                        let competing = List<BranchEvent>(events)
                        let appended = competing[2]
                        competing[2] <- { appended with Metadata = { appended.Metadata with CorrelationId = "other" } }
                        stored.Document <- Some(box (JsonSerializer.Serialize(competing, BranchStorage.options)))
                        raise (TimeoutException("Lost write reply."))

                let! result = actor.Handle (BranchCommand.EnableSave false) (EventMetadata.New "attempt" "user:test")

                match result with
                | Error error ->
                    Assert.That(error.CorrelationId, Is.EqualTo "attempt")
                    Assert.That(error.Error, Does.Contain "could not confirm")
                    Assert.That(error.Error, Does.Contain "Do not resend")
                | Ok _ -> Assert.Fail("The reloaded setting belongs to another request.")

                let! reloaded = actor.GetEvents "verify"
                Assert.That(reloaded.Count, Is.EqualTo 3)
                Assert.That(reloaded[2].Event, Is.EqualTo(BranchEventType.EnabledSave false))
                Assert.That(reloaded[2].Metadata.CorrelationId, Is.EqualTo "other")
                Assert.That(stored.Writes, Is.EqualTo 1)
                Assert.That(stored.RejectedWrites, Is.Zero)
                Assert.That(sender.Accepted, Is.Empty)
            })

    /// A failed reload leaves the actor unable to tell whether its write committed. It must retire without resending.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.EnableSaveRetiresAfterLostReplyAndFailedReload() =
        withSaveHistory [] (fun stored activate sender ->
            task {
                let mutable retired = false
                let! actor = activate (fun () -> retired <- true)
                let mutable reads = 0
                stored.AfterCommit <- fun _ -> raise (TimeoutException("Lost write reply."))

                stored.BeforeRead <-
                    fun () ->
                        reads <- reads + 1
                        raise (TimeoutException("Reload unavailable."))

                let! result = actor.Handle (BranchCommand.EnableSave false) (EventMetadata.New "unresolved" "user:test")

                match result with
                | Error error ->
                    Assert.That(error.CorrelationId, Is.EqualTo "unresolved")
                    Assert.That(error.Error, Does.Contain "Do not resend")
                    Assert.That(error.Error, Does.Contain "decide")
                | Ok _ -> Assert.Fail("A failed reload cannot confirm the write.")

                Assert.That(reads, Is.EqualTo 1)
                Assert.That(retired, Is.True)
                Assert.That(stored.Writes, Is.EqualTo 1)
                Assert.That(stored.RejectedWrites, Is.Zero)
                Assert.That(sender.Accepted, Is.Empty)
            })

    [<Test>]
    member _.BaselineReaderReplaysIndependentBooleanChanges() =
        let saved = history [ saveV1 false; saveV1 true ]

        let events =
            saved
            |> Array.map (fun json -> read (json.GetRawText()))

        Assert.That(
            (Services.foldPersistedBranchEvents events[..2])
                .SaveEnabled,
            Is.False
        )

        Assert.That(
            (Services.foldPersistedBranchEvents events)
                .SaveEnabled,
            Is.True
        )

    [<Test>]
    member _.CompatibleReaderPreservesEachHistoryAcrossAnOppositeChange() =
        let v1 = saveV1 true
        let v2 = versioned 2 """{"enabledSave":{"enabled":false}}"""
        let v3 = versioned 3 """{"enabledSave":{"mode":"enabled"}}"""

        for settings, expected in
            [
                [ saveV1 false ], [ false ]
                [ v2 ], [ false ]
                [
                    versioned 2 """{"enabledSave":{"enabled":true}}"""
                ],
                [ true ]
                [ v3 ], [ true ]
                [
                    versioned 3 """{"enabledSave":{"mode":"disabled"}}"""
                ],
                [ false ]
                [ v1; v2; v3 ], [ true; false; true ]
            ] do
            let before = history settings
            let changes = ResizeArray<JsonElement array>()
            let loaded = before |> Array.map (decodeSetting false)
            let reveal = loaded[1]

            Assert.That(reveal.Event, Is.EqualTo(BranchEventType.Revealed("op", false, Some source)))
            Assert.That(reveal.Metadata.Timestamp, Is.EqualTo(Instant.FromUtc(2026, 1, 2, 3, 4, 1)))

            for index, enabled in List.indexed expected do
                let dto = Services.foldPersistedBranchEvents loaded[.. index + 2]
                Assert.That(dto.BranchId, Is.EqualTo branch)
                Assert.That(dto.SaveEnabled, Is.EqualTo enabled)

            let requested = not (List.last expected)
            appendSetting changes.Add requested before
            let after = Seq.exactlyOne changes
            Assert.That(preservesHistory before after, Is.True)
            let added = Array.last after
            Assert.That(added.GetProperty("Revision").GetInt32(), Is.EqualTo 3)
            Assert.That((decodeSetting true added).Event, Is.EqualTo(BranchEventType.EnabledSave requested))

            let reread =
                after
                |> Array.map (decodeSetting false)
                |> Services.foldPersistedBranchEvents

            Assert.That(reread.SaveEnabled, Is.EqualTo requested)

    [<Test>]
    member _.IncompatibleReadersAndLossyReplacementAreDetected() =
        let before = history [ saveV1 true ]
        let error = Assert.Throws<JsonException>(fun () -> decodeSetting true before[2] |> ignore)
        Assert.That(error.Message, Does.Contain "requires v3")

        for revision, body in
            [
                2, """{"enabledSave":{"enabled":false}}"""
                3, """{"enabledSave":{"mode":"enabled"}}"""
            ] do
            let rejected = Assert.Throws<JsonException>(fun () -> read (versioned revision body) |> ignore)
            Assert.That(rejected.Message, Does.Contain $"revision {revision}")

        let changes = ResizeArray<JsonElement array>()
        appendSetting changes.Add false before
        let after = Seq.exactlyOne changes
        let lost = System.Text.Json.Nodes.JsonNode.Parse(after[ 1 ].GetRawText())

        Assert.That(
            (lost["Event"]["revealed"])
                .AsObject()
                .Remove("sourceReferenceId"),
            Is.True
        )

        after[1] <- JsonElement.Parse(lost.ToJsonString())
        Assert.That(preservesHistory before after, Is.False)

    [<Test>]
    member _.UnknownModePreventsReplacementEvenWhenFollowedByAKnownSetting() =
        let before =
            history [ versioned 3 """{"enabledSave":{"mode":"future"}}"""
                      saveV1 true ]

        let changes = ResizeArray<JsonElement array>()
        let error = Assert.Throws<JsonException>(fun () -> appendSetting changes.Add false before)
        Assert.That(error.Message, Does.Contain "Unknown EnabledSave mode")
        Assert.That(changes, Is.Empty)

    [<Test>]
    member _.RejectUnreadableValuesBeforeTheStoreOrPublisherReceivesThem() =
        let saved = read disabled
        let badName = { saved with Event = BranchEventType.NameSet null }
        let badReason = { saved with Event = BranchEventType.LogicalDeleted(false, null, false, None) }

        let badCreator =
            { (read created) with
                Event =
                    BranchEventType.Created(
                        branch,
                        "demo",
                        Guid.Empty,
                        Guid.Empty,
                        branch,
                        branch,
                        branch,
                        [],
                        Grace.Types.Visibility.ResourceVisibility.Private,
                        Grace.Types.Visibility.ResourceOwnership.RepositoryOwned,
                        null
                    )
            }

        for invalid in
            [
                badName
                badReason
                badCreator
                { saved with Metadata = { saved.Metadata with Principal = null } }
                { saved with Metadata = { saved.Metadata with CorrelationId = null } }
                { saved with Metadata = { saved.Metadata with ClientType = Some(ClientType.CLI null) } }
            ] do
            Assert.Throws<JsonException>(fun () -> BranchStorage.prepare invalid)
            |> ignore

            Assert.Throws<JsonException> (fun () ->
                JsonSerializer.Serialize(invalid, BranchStorage.options)
                |> ignore)
            |> ignore

    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CosmosStoresVersionedEventsAndPublicationKeepsItsOwnShape() =
        let factory = ActorTestHarness.grainFactory (fun _ _ -> failwith "Unexpected grain.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let deleted =
                    entry """{"logicalDeleted":{"force":false,"DeleteReason":"cleanup","reassignedChildBranches":false,"childrenReassignedTo":null}}"""
                    |> fun json -> json.Replace("\"ClientType\":null", "\"ClientType\":\"1.2.3\"")

                let saved = read deleted |> fresh
                Assert.That(saved.Event, Is.EqualTo(BranchEventType.LogicalDeleted(false, "cleanup", false, None)))
                Assert.That(saved.Metadata.ClientType, Is.EqualTo(Some(ClientType.CLI "1.2.3")))

                let serializer =
                    (Grace.Server.ActorStorage.clientOptions ())
                        .Serializer

                let history =
                    List<BranchEvent>(
                        [
                            read created |> fresh
                            read all |> fresh
                            saved
                        ]
                    )

                let raw = ActorTestHarness.toCosmosGrainDocumentWith serializer history
                let state = (JsonElement.Parse raw).GetProperty "State"
                Assert.That(JsonElement.DeepEquals(state[1], JsonElement.Parse all), Is.True)
                Assert.That(JsonElement.DeepEquals(state[2], JsonElement.Parse deleted), Is.True)

                let nested =
                    state[0]
                        .GetProperty("Metadata")
                        .GetProperty("Properties")
                        .GetProperty("basedOnReferenceDto")
                        .GetString()

                Assert.That(JsonElement.DeepEquals(JsonElement.Parse nested, JsonElement.Parse initialReference), Is.True)
                let loaded = ActorTestHarness.fromCosmosGrainDocumentWith<List<BranchEvent>> serializer raw

                Assert.That(
                    (Services.foldPersistedBranchEvents loaded)
                        .DeletedAt
                        .IsSome,
                    Is.True
                )

                // Capture the actual publisher's bytes. The external contract still uses the shared domain serializer.
                let sent = ResizeArray<JsonElement>()

                let sender =
                    { new Azure.Messaging.ServiceBus.ServiceBusSender() with
                        override _.SendMessageAsync(message: Azure.Messaging.ServiceBus.ServiceBusMessage, _: CancellationToken) =
                            sent.Add(JsonElement.Parse(message.Body.ToString()))
                            System.Threading.Tasks.Task.CompletedTask
                    }

                let restore = ServiceBusPublishers.redirect sender

                try
                    let message = Grace.Types.Events.GraceEvent.BranchEvent loaded[2]
                    let! accepted = Services.tryPublishGraceEvent message loaded[2].Metadata
                    Assert.That(accepted, Is.True)

                    let expected =
                        JsonElement.Parse(
                            """{"branchEvent":{"Event":{"logicalDeleted":{"force":false,"DeleteReason":"cleanup","reassignedChildBranches":false,"childrenReassignedTo":null}},"Metadata":"""
                            + metadata.Replace("\"ClientType\":null", "\"ClientType\":\"1.2.3\"")
                            + "}}"
                        )

                    let published = sent |> Seq.exactlyOne
                    Assert.That(JsonElement.DeepEquals(published, expected), Is.True)

                    Assert.That(
                        published
                            .GetProperty("branchEvent")
                            .TryGetProperty("Revision")
                        |> fst,
                        Is.False
                    )
                finally
                    restore ()
            })

    [<Test>]
    member _.AssignMessageIsOptionalButCannotBeNull() =
        let parameters = Grace.Shared.Parameters.Branch.AssignParameters()

        Assert.That(
            (Grace.Server.Branch.validateAssignMessage parameters)
                .Result
            |> Result.isOk,
            Is.True
        )

        parameters.Message <- null

        match (Grace.Server.Branch.validateAssignMessage parameters)
            .Result
            with
        | Error error -> Assert.That(error, Is.EqualTo Grace.Shared.Validation.Errors.BranchError.StringIsTooLong)
        | Ok _ -> Assert.Fail("Assign accepted a null ReferenceText.")

    [<TestCase(true, TestName = "ForceDeleteRejectsNullReasonBeforeEffects")>]
    [<TestCase(false, TestName = "ChildCreateRejectsNullParentReferenceFieldBeforeEffects")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.InvalidBranchCommandHasNoEffects(deleting: bool) =
        let repository = Guid.Parse "33333333-3333-4333-8333-333333333333"
        let parent = Guid.NewGuid()
        let referenceId = Guid.NewGuid()

        let parentReference =
            { ReferenceDto.Default with
                ReferenceId = source
                RepositoryId = repository
                BranchId = parent
                DirectoryId = Guid.NewGuid()
                ReferenceType = ReferenceType.Promotion
                Sha256Hash = String('a', 64)
                Blake3Hash = String('b', 64)
                ReferenceText = "promotion"
                DeleteReason = null
            }

        let mutable reads = 0
        let mutable reminderCalls = 0
        let mutable referenceWrites = 0
        let unexpected = ResizeArray<string>()

        let factory =
            ActorTestHarness.grainFactory (fun kind key ->
                if kind = typeof<Grace.Actors.Interfaces.IReferenceActor> then
                    ActorTestHarness.dispatchProxy<Grace.Actors.Interfaces.IReferenceActor> (fun methodInfo _ ->
                        match methodInfo.Name with
                        | "Get" when unbox<Guid> key = source ->
                            reads <- reads + 1
                            box (Task.FromResult parentReference)
                        | "Exists" -> box (Task.FromResult false)
                        | name ->
                            referenceWrites <- referenceWrites + 1
                            failwith $"Unexpected Reference call {name}.")
                    |> box
                else
                    if kind = typeof<Grace.Actors.Interfaces.IReminderActor> then
                        reminderCalls <- reminderCalls + 1

                    unexpected.Add kind.Name
                    failwith $"Unexpected grain {kind.Name}.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let stored =
                    StoredGrainDocument<List<BranchEvent>>(
                        (fun events -> box (List<BranchEvent>(events))),
                        (fun value -> List<BranchEvent>(unbox<List<BranchEvent>> value)),
                        (fun () -> List<BranchEvent>())
                    )

                if deleting then
                    stored.Document <- Some(box (List<BranchEvent>([ read created ])))

                let mutable attempts = 0
                stored.BeforeCommit <- fun _ -> attempts <- attempts + 1
                let state = stored.Activate()
                let grain = Grace.Actors.Branch.BranchActor(state)
                let id = GrainId.Create(GrainType.Create "branchactor", GrainIdKeyExtensions.CreateGuidKey branch)
                ActorTestHarness.attachGrain grain id factory ignore
                do! grain.OnActivateAsync CancellationToken.None

                let command =
                    if deleting then
                        BranchCommand.DeleteLogical(true, null, false, None)
                    else
                        BranchCommand.Create(
                            branch,
                            "child",
                            parent,
                            source,
                            referenceId,
                            Guid.NewGuid(),
                            Guid.NewGuid(),
                            repository,
                            [ ReferenceType.Save ],
                            Grace.Types.Visibility.ResourceVisibility.Private,
                            Grace.Types.Visibility.ResourceOwnership.RepositoryOwned,
                            "user:test"
                        )

                let sender = RecordingServiceBusSender(0)
                let mutable sends = 0

                let previous = RequestContext.Get(nameof RepositoryId)
                RequestContext.Set(nameof RepositoryId, repository)

                sender.Refuse <-
                    fun _ ->
                        sends <- sends + 1
                        false

                let restore = ServiceBusPublishers.redirect sender

                try
                    let! result, uncertain =
                        (grain :> BranchRelationships.IStep)
                            .Apply(repository, state.Etag, command, EventMetadata.New "invalid" "user:test", None)

                    Assert.That(uncertain, Is.False)

                    match result with
                    | Ok _ -> Assert.Fail("Branch accepted an unreadable event.")
                    | Error error ->
                        if deleting then
                            Assert.That(error.Exception.Message, Does.Contain "Null Branch command field")
                        else
                            Assert.That(error.Error, Is.EqualTo "Invalid initial Branch Reference.")

                    Assert.That(reads, Is.EqualTo(if deleting then 0 else 1))
                    Assert.That(attempts, Is.Zero)
                    Assert.That(stored.Writes, Is.Zero)
                    Assert.That(stored.ClearAttempts, Is.Zero)
                    Assert.That(state.State.Count, Is.EqualTo(if deleting then 1 else 0))
                    Assert.That(referenceWrites, Is.Zero)

                    Assert.That(
                        (Grace.Shared.Utilities.memoryCache.GetBranchNameEntry(repository, "child"))
                            .IsNone,
                        Is.True
                    )

                    Assert.That(reminderCalls, Is.Zero)
                    Assert.That(unexpected, Is.Empty)
                    Assert.That(sends, Is.Zero)
                    Assert.That(sender.Accepted, Is.Empty)
                finally
                    restore ()

                    if isNull previous then
                        RequestContext.Remove(nameof RepositoryId)
                        |> ignore
                    else
                        RequestContext.Set(nameof RepositoryId, previous)

                    Grace.Shared.Utilities.memoryCache.RemoveBranchNameEntry(repository, "child")
            })

    [<Test>]
    member _.CreatedRequiresAnUnambiguousStoredReference() =
        for invalid in
            [
                initialReference.Replace("\"Class\":\"ReferenceDto\",", "")
                initialReference.Replace("\"Class\":", "\"Class\":\"duplicate\",\"Class\":")
                initialReference.Replace("\"Class\":", "\"future\":0,\"Class\":")
                initialReference.Replace("\"ReferenceDto\"", "null")
                "null"
            ] do
            let json = created.Replace(JsonSerializer.Serialize(initialReference), JsonSerializer.Serialize(invalid))

            Assert.Throws<JsonException>(fun () -> read json |> ignore)
            |> ignore

        Assert.Throws<JsonException> (fun () ->
            read (created.Replace("basedOnReferenceDto", "missing"))
            |> ignore)
        |> ignore

    [<Test>]
    member _.RevealKeepsItsMeaningAcrossDomainRefactoring() =
        for audience, expected in
            [
                EligibleBeforeCutoff, all
                CopyOnly source, one
            ] do
            let saved = read expected

            let decoded =
                match saved.Event with
                | BranchEventType.Revealed ("op", true, None) -> EligibleBeforeCutoff
                | BranchEventType.Revealed ("op", false, Some id) -> CopyOnly id
                | _ -> failwith "Ambiguous Reveal."

            Assert.That(decoded, Is.EqualTo audience)
            Assert.That(JsonElement.DeepEquals(encode audience, JsonElement.Parse expected), Is.True)

        let cutoff = (read all).Metadata.Timestamp
        Assert.That(cutoff, Is.EqualTo(Instant.FromUtc(2026, 1, 2, 3, 4, 5)))

        /// Ask the production Reveal selection code about a private Save on either side of the cutoff.
        let eligible time =
            let metadata = { (read all).Metadata with Timestamp = time }
            metadata.Properties[ "InheritedVisibility" ] <- "Private"

            let event =
                ReferenceEventType.Created(
                    source,
                    branch,
                    branch,
                    branch,
                    branch,
                    branch,
                    Sha256Hash "sha",
                    Blake3Hash "b3",
                    ReferenceType.Save,
                    ReferenceText "save",
                    [],
                    System.Text.Json.Serialization.Skippable.Skip
                )

            Grace.Actors.Types.BranchRevealHistory.tryGetEligibleReferenceId
                cutoff
                [|
                    { Event = event; Metadata = metadata }
                |]

        Assert.That(eligible (cutoff - Duration.Epsilon), Is.EqualTo(Some source))
        Assert.That((eligible cutoff).IsNone, Is.True)

        Assert.Throws<JsonException>(fun () -> encode (CopyOnly Guid.Empty) |> ignore)
        |> ignore

        for choice, id in [ true, Some source; false, None ] do
            let invalid: BranchEvent = { Event = BranchEventType.Revealed("op", choice, id); Metadata = (read all).Metadata }

            Assert.Throws<JsonException> (fun () ->
                JsonSerializer.Serialize(invalid, BranchStorage.options)
                |> ignore)
            |> ignore

    [<Test>]
    member _.RejectAmbiguousOrIncompleteEvents() =
        let invalid =
            [
                all.Replace("\"Revision\":1,", "")
                all.Replace("\"Revision\":1", "\"Revision\":2")
                all.Replace("\"Revision\":1", "\"Revision\":null")
                all.Replace("\"Revision\":1", "\"Revision\":0")
                all.Replace("\"Revision\":1", "\"Revision\":1,\"Revision\":1")
                all.Replace("\"Revision\":1", "\"Revision\":\"1\"")
                all.Replace("\"Event\":", "\"future\":1,\"Event\":")
                all.Replace("\"Event\":", "\"Event\":{},\"Event\":")
                all.Replace("revealed", "unknown")
                all.Replace("\"revealed\":", "\"enabledSave\":false,\"revealed\":")
                all.Replace("\"operationId\":\"op\",", "")
                all.Replace("\"revealAllReferences\":true,", "")
                all.Replace("true", "\"true\"")
                all.Replace("true", "null")
                all.Replace(",\"sourceReferenceId\":null", "")
                all
                    .Replace(",\"sourceReferenceId\":null", "")
                    .Replace("\"Revision\":1,", "")
                all.Replace("\"sourceReferenceId\":null", "\"sourceReferenceId\":null,\"sourceReferenceId\":null")
                all.Replace("\"operationId\"", "\"unknown\":0,\"operationId\"")
                all.Replace("true", "false")
                one.Replace("false", "true")
                one.Replace(string source, string Guid.Empty)
                one.Replace(string source, "invalid")
                all.Replace("\"op\"", "\"\"")
                all.Replace("\"Principal\":\"user:test\",", "")
                all.Replace("\"ClientType\":null,", "")
                all.Replace("\"Timestamp\":", "\"Timestamp\":null,\"Timestamp\":")
                all.Replace("\"Principal\":", "\"Principal\":null,\"Principal\":")
                all.Replace("\"Principal\":", "\"Other\":0,\"Principal\":")
                all.Replace("\"BranchId\":", "\"BranchId\":\"x\",\"BranchId\":")
                disabled.Replace("false", "null")
                disabled.Replace("false", "\"false\"")
                created.Replace("\"branchName\":\"demo\",", "")
                "null"
            ]

        for json in invalid do
            Assert.Throws<JsonException>((fun () -> read json |> ignore), json)
            |> ignore

    [<Test>]
    member _.AppendPreservesDocumentAndQueryPaths() =
        use client = Grace.Shared.Utilities.getHttpClient "test"

        Assert.That(
            client.DefaultRequestHeaders.GetValues("X-Api-Version")
            |> Seq.exactlyOne,
            Is.EqualTo "2023-10-01"
        )

        let prior = one.Replace("05Z", "05.000Z")

        let json =
            """{"PartitionKey":"33333333-3333-4333-8333-333333333333","PartitionKey2":"Branch","PartitionKey3":"22222222222242228222222222222222","State":["""
            + created
            + ","
            + prior
            + "]}"

        let before = JsonElement.Parse json
        let document = JsonSerializer.Deserialize<BranchDocument>(json, BranchStorage.options)
        document.State.Add { Event = BranchEventType.EnabledSave false; Metadata = (read all).Metadata }
        let after = JsonSerializer.SerializeToElement(document, BranchStorage.options)

        for key in
            [
                "PartitionKey"
                "PartitionKey2"
                "PartitionKey3"
            ] do
            Assert.That(after.GetProperty(key).GetString(), Is.EqualTo(before.GetProperty(key).GetString()))

        let state = after.GetProperty "State"
        Assert.That(state.GetArrayLength(), Is.EqualTo 3)

        let originalState = before.GetProperty "State"

        for index in 0..1 do
            Assert.That(JsonElement.DeepEquals(state[index], originalState[index]), Is.True)

        Assert.That(
            state[0]
                .GetProperty("Event")
                .GetProperty("created")
                .GetProperty("branchId")
                .GetGuid(),
            Is.EqualTo branch
        )

        Assert.That(
            state[1]
                .GetProperty("Event")
                .GetProperty("revealed")
                .GetProperty("sourceReferenceId")
                .GetGuid(),
            Is.EqualTo source
        )

        Assert.That(JsonElement.DeepEquals(state[2], JsonElement.Parse disabled), Is.True)
        let events = JsonSerializer.Deserialize<BranchEvent array>(state, BranchStorage.options)

        let replayed =
            events
            |> Array.fold (fun dto event -> BranchDto.UpdateDto event dto) BranchDto.Default

        Assert.That(replayed.SaveEnabled, Is.False)

    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.FutureRevisionStopsActivationBeforeWriteOrPublication() =
        let factory = ActorTestHarness.grainFactory (fun _ _ -> failwith "Unexpected grain.")

        ActorTestHarness.withActorContext factory (fun () ->
            task {
                let stored =
                    StoredGrainDocument<List<BranchEvent>>(
                        (fun events -> box (JsonSerializer.Serialize(events, BranchStorage.options))),
                        (fun value -> JsonSerializer.Deserialize<List<BranchEvent>>(unbox<string> value, BranchStorage.options)),
                        (fun () -> List<BranchEvent>())
                    )

                stored.Document <-
                    Some(
                        box (
                            "["
                            + created
                            + ","
                            + one
                            + ","
                            + disabled.Replace("\"Revision\":1", "\"Revision\":99")
                            + "]"
                        )
                    )

                let sender = RecordingServiceBusSender(0)
                let restore = ServiceBusPublishers.redirect sender

                try
                    /// An unsupported event must abort this operation while loading the saved list.
                    let activateAndSave () =
                        let grain = Grace.Actors.Branch.BranchActor(stored.Activate())
                        let id = GrainId.Create(GrainType.Create "branch", GrainIdKeyExtensions.CreateGuidKey branch)
                        ActorTestHarness.attachGrain grain id factory ignore

                        grain
                            .OnActivateAsync(CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()

                        let handled =
                            (grain :> Grace.Actors.Interfaces.IBranchActor)
                                .Handle
                                (BranchCommand.EnableSave true)
                                (EventMetadata.New "test" "user:test")

                        handled.GetAwaiter().GetResult() |> ignore

                    let error = Assert.Throws<JsonException>(fun () -> activateAndSave ())
                    Assert.That(error.Message, Does.Contain "99")
                    Assert.That(stored.Writes, Is.Zero)
                    Assert.That(sender.Accepted, Is.Empty)
                finally
                    restore ()
            })
