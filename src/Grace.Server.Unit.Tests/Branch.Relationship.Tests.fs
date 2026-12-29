namespace Grace.Server.Tests

open Grace.Actors.BranchRelationships
open Grace.Shared.Constants
open Grace.Types.Branch
open NUnit.Framework
open System
open System.Threading.Tasks
open Orleans.Runtime
open Grace.Types.Common
open Grace.Types.Visibility

/// Give the in-process actor tests a current view of the same documents their Branch turns write.
module internal BranchTestStore =
    /// Resolve an existing document, or the empty document awaiting its initial Create.
    let create (find: Guid -> StoredGrainDocument<ResizeArray<BranchEvent>>) (keys: Guid list) =
        let snapshot repository id =
            let document = find id
            document.EnforceEtag <- true
            let state = document.Activate()
            let events = state.State.ToArray()
            let row = fold repository id state.Etag events

            let fence original =
                if original <> document.CurrentEtag then invalidOp "Lost version."
                document.Version <- document.Version + 1L
                Task.FromResult document.CurrentEtag

            row, events, fence

        { new IStore with
            member _.Read(repository, id) = Task.FromResult(snapshot repository id)

            member _.Children(repository, id) =
                keys
                |> List.choose (fun key ->
                    let row, _, _ = snapshot repository key
                    if not row.Deleted && row.Parent = id then Some key else None)
                |> Task.FromResult
        }

/// Plan against the relationships visible after each completed command.
module BranchRelationshipTests =
    /// Only the locally configured emulator may omit the write-region strategy.
    [<Test>]
    let gatewayRequiresConfiguredLocalEmulator () =
        let gateway = Microsoft.Azure.Cosmos.ConnectionMode.Gateway
        let loopback = Uri("https://127.0.0.1:8081")
        Assert.That((strategy gateway true loopback).HasValue, Is.False)

        for configured, endpoint in
            [
                false, loopback
                true, Uri("https://localhost.example.org")
            ] do
            Assert.Throws<UnsupportedGateway>(fun () -> strategy gateway configured endpoint |> ignore)
            |> ignore

        let direct = strategy Microsoft.Azure.Cosmos.ConnectionMode.Direct true loopback
        Assert.That(direct.Value, Is.EqualTo(Microsoft.Azure.Cosmos.ReadConsistencyStrategy.LastCommittedSingleWriteRegion))

    let private root, a, b, c = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

    /// Give each Branch a concrete storage version.
    let private live id parent = { Id = id; Parent = parent; Deleted = false; Version = string id }

    /// Count current point reads and logical child queries.
    let private run (rows: Row list) id command =
        let mutable reads = 0
        let mutable queries = 0

        let read key =
            reads <- reads + 1
            Task.FromResult(rows |> List.find (fun row -> row.Id = key))

        let children key =
            queries <- queries + 1

            rows
            |> List.choose (fun row -> if not row.Deleted && row.Parent = key then Some row.Id else None)
            |> Task.FromResult

        let steps =
            (plan read children id command)
                .GetAwaiter()
                .GetResult()

        steps
        |> List.map (fun (row, change) -> row.Id, change),
        reads,
        queries

    let private moved =
        [
            live root DefaultParentBranchId
            live a root
            live b root
            live c b
        ]

    let private delete force = BranchCommand.DeleteLogical(force, "delete", false, None)

    /// A completed state check must not advise repeating an impossible command.
    [<Test>]
    let permanentRefusalsAndUncertainFailures () =
        let deleted = { live b root with Deleted = true }

        for rows, command in
            [
                [ deleted ], delete false
                [ deleted ], BranchCommand.UpdateParentBranch a
                moved, BranchCommand.Undelete
                [ live b Guid.Empty ], delete true
            ] do
            let failure = Assert.Throws<Refused>(fun () -> run rows b command |> ignore)
            let error = failureResult "request" failure
            Assert.That(error.Properties.ContainsKey("IsRetryable"), Is.False)

        let transient = failureResult "request" (TimeoutException("private"))
        Assert.That(string transient.Properties["IsRetryable"], Is.EqualTo("true"))
        Assert.That(transient.Error, Does.Not.Contain("private"))

    /// A child error may carry a private name or a storage exception. Neither belongs in the parent response.
    [<Test>]
    let childFailuresExposeOnlyKnownClassifications () =
        let privateError = GraceError.Create "hidden child" "child"
        privateError.Properties[ "BranchName" ] <- "hidden child"
        let reason, generic = childFailure "parent" false privateError
        Assert.That(string reason, Is.EqualTo("FailedWhileApplyingEvent"))
        Assert.That(generic.Error, Does.Not.Contain("hidden child"))
        Assert.That(generic.Properties.ContainsKey("BranchName"), Is.False)
        let duplicate = failureResult "child" DuplicateOperation
        let _, refused = childFailure "parent" false duplicate
        Assert.That(refused.Properties.ContainsKey("IsRetryable"), Is.False)
        let _, uncertain = childFailure "parent" true duplicate
        Assert.That(string uncertain.Properties["IsRetryable"], Is.EqualTo("true"))

    /// After C moves from A to B only deleting B can delete C.
    [<Test>]
    let deleteUsesCurrentParent () =
        for force in [ false; true ] do
            let steps, reads, queries = run moved a (delete force)
            Assert.That(steps |> List.map fst, Is.EqualTo([ a ]))
            Assert.That((reads, queries), Is.EqualTo((1, 1)))

        Assert.Throws<HasChildren>(fun () -> run moved b (delete false) |> ignore)
        |> ignore

        let steps, _, queries = run moved b (delete true)
        Assert.That(steps |> List.map fst, Is.EqualTo([ c; b ]))
        Assert.That(queries, Is.EqualTo(2))

    /// HTTP callers can supply both flags. Force deletes C before B even when A is named for reassignment.
    [<Test>]
    let forceTakesPrecedenceOverReassignment () =
        let command = BranchCommand.DeleteLogical(true, "delete", true, Some a)
        let steps, _, _ = run moved b command

        match steps with
        | [ (child, BranchCommand.DeleteLogical (true, _, false, None)); (parent, BranchCommand.DeleteLogical (true, _, _, _)) ] ->
            Assert.That((child, parent), Is.EqualTo((c, b)))
        | _ -> Assert.Fail($"Expected forced deletion of C then B. Got {steps}.")

    /// Retry after moving D. A new child has arrived since the interruption.
    [<Test>]
    let retryReplansMembership () =
        let change = BranchCommand.DeleteLogical(false, "delete", true, Some a)
        let d = Guid.NewGuid()
        let steps, reads, queries = run (live d b :: moved) b change
        Assert.That(steps |> List.map fst, Is.EqualTo([ d; c; b ]))
        Assert.That((reads, queries), Is.EqualTo((5, 1)))
        let e = Guid.NewGuid()
        let retry, _, _ = run (live d a :: live e b :: moved) b change
        Assert.That(retry |> List.map fst, Is.EqualTo([ e; c; b ]))

    /// Reject both self parenting and the second opposing move.
    [<Test>]
    let cannotCloseCycle () =
        for parent in
            [
                b
                c
                Guid.Empty
                DefaultParentBranchId
            ] do
            Assert.Throws<InvalidParent> (fun () ->
                run moved b (BranchCommand.UpdateParentBranch parent)
                |> ignore)
            |> ignore

    /// A deleted parent prevents restore but an administrator can move a live orphan.
    [<Test>]
    let repairRequiresLiveDestination () =
        let rows =
            [
                live root DefaultParentBranchId
                { live b root with Deleted = true }
                live a root
            ]

        Assert.Throws<InvalidParent> (fun () ->
            run ({ live c b with Deleted = true } :: rows) c BranchCommand.Undelete
            |> ignore)
        |> ignore

        let steps, _, _ = run (live c b :: rows) c (BranchCommand.UpdateParentBranch a)
        Assert.That(steps.Length, Is.EqualTo(1))

    /// A failed descendant query prevents even the first force write.
    [<Test>]
    let incompleteTraversalFails () =
        let read id = Task.FromResult(moved |> List.find (fun row -> row.Id = id))

        let children id =
            if id = b then
                Task.FromResult [ c ]
            else
                Task.FromException<Guid list>(TimeoutException())

        Assert.Throws<TimeoutException> (fun () ->
            (plan read children b (delete true))
                .GetAwaiter()
                .GetResult()
            |> ignore)
        |> ignore

    /// Losing the recovery reply requires a winner read for both create and replace.
    [<TestCase(null)>]
    [<TestCase("original")>]
    let lostRecoveryReply (version: string) =
        let mutable reads = 0
        let mutable writes = 0

        let read () =
            reads <- reads + 1
            Task.FromResult(if reads = 1 then version else "winner")

        let fence (original: string) =
            writes <- writes + 1
            Assert.That(original, Is.EqualTo(version))
            Task.FromException<string>(TimeoutException())

        let winner =
            (settle version read fence)
                .GetAwaiter()
                .GetResult()

        Assert.That((winner, reads, writes), Is.EqualTo(("winner", 2, 1)))

    /// Whichever conditional write wins must exclude the other, including on first Create.
    [<TestCase(true, true)>]
    [<TestCase(true, false)>]
    [<TestCase(false, true)>]
    [<TestCase(false, false)>]
    let delayedWriteCannotAdoptWinningVersion absent originalFirst =
        let expected = if absent then null else "before"
        let mutable version = expected

        let attempt condition next =
            if condition <> version then invalidOp "Conflict"
            version <- next

        let delayed () = attempt expected "event"

        let recover condition =
            if originalFirst then delayed ()
            attempt condition "unchanged"
            Task.FromResult version

        let winner =
            (settle expected (fun () -> Task.FromResult version) recover)
                .GetAwaiter()
                .GetResult()

        if originalFirst then
            Assert.That(winner, Is.EqualTo("event"))
        else
            Assert.Throws<InvalidOperationException>(fun () -> delayed ())
            |> ignore

            Assert.That(winner, Is.EqualTo("unchanged"))

    /// A point read of a changed version needs no recovery write. An unchanged second read must stop.
    [<Test>]
    let recoveryNeedsAConfirmedWinner () =
        let mutable attempts = 0

        let fence (_: string) =
            attempts <- attempts + 1
            Task.FromException<string>(TimeoutException())

        let resolve version =
            (settle "before" (fun () -> Task.FromResult version) fence)
                .GetAwaiter()
                .GetResult()

        Assert.That(resolve "after", Is.EqualTo("after"))
        Assert.That(attempts, Is.Zero)

        Assert.Throws<InvalidOperationException>(fun () -> resolve "before" |> ignore)
        |> ignore

        Assert.That(attempts, Is.EqualTo(1))

    /// Never treat an empty first page or an exception after a match as a complete search.
    [<Test>]
    let readEveryRangeOrFail () =
        let run first second =
            let mutable calls = 0

            let next () =
                calls <- calls + 1
                if calls = 1 then Task.FromResult((first, Some "next")) else second

            (pages next).GetAwaiter().GetResult()

        Assert.That(run [||] (Task.FromResult(([| c |], None))), Is.EqualTo([ c ]))

        Assert.Throws<TimeoutException> (fun () ->
            run [| c |] (Task.FromException<Guid array * string option>(TimeoutException()))
            |> ignore)
        |> ignore

        Assert.Throws<InvalidOperationException> (fun () ->
            run [| c |] (Task.FromResult(([||], Some "next")))
            |> ignore)
        |> ignore

    /// Verify the serialized storage field through a move, unrelated write, deletion, restore and physical clear.
    [<Test>]
    let storageProjectionPreservesCreation () =
        let repo = Guid.NewGuid()
        let grain = GrainId.Create(GrainType.Create("branch"), GrainIdKeyExtensions.CreateGuidKey(c))
        let events = ResizeArray<BranchEvent>()

        let append event =
            let metadata = EventMetadata.New "index" "admin"

            if events.Count = 0 then
                metadata.Properties[ "basedOnReferenceDto" ] <- Grace.Shared.Utilities.serialize Grace.Types.Reference.ReferenceDto.Default

            events.Add({ Event = event; Metadata = metadata })
            envelope repo grain "document" events

        let created =
            Created(c, "child", a, Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), repo, [], ResourceVisibility.Private, ResourceOwnership.RepositoryOwned, "")

        let first = append created
        let row, saved = inspect repo c ("first", first)
        Assert.That(row.Parent, Is.EqualTo a)
        let history = first["State"]
        let entry = history[0]
        Assert.That(string entry["Revision"], Is.EqualTo "1")
        events.Clear()
        events.AddRange saved
        let moved = append (ParentBranchUpdated b)
        let setting = append (EnabledSave true)
        let deleted = append (LogicalDeleted(false, "delete", false, None))
        let restored = append Undeleted
        let cleared = envelope repo grain "document" null

        /// Compare the stored Created event independently of subsequent events.
        let creation (document: System.Text.Json.Nodes.JsonObject) =
            let history = document["State"]
            history[ 0 ].ToJsonString()

        Assert.That(string first["liveParentBranchId"], Is.EqualTo(string a))

        for doc in [ moved; setting; restored ] do
            Assert.That(string doc["liveParentBranchId"], Is.EqualTo(string b))
            Assert.That(creation doc, Is.EqualTo(creation first))
            let current, history = inspect repo c ("current", doc)
            let replay = Array.fold (fun dto event -> BranchDto.UpdateDto event dto) BranchDto.Default history
            Assert.That(current.Parent, Is.EqualTo replay.ParentBranchId)
            Assert.That(current.Deleted, Is.EqualTo replay.DeletedAt.IsSome)

        Assert.That(
            deleted.ContainsKey("liveParentBranchId")
            && isNull deleted["liveParentBranchId"],
            Is.True
        )

        Assert.That(cleared.ContainsKey("liveParentBranchId"), Is.False)
        Assert.That(isNull cleared["State"], Is.True)
        restored.Remove("liveParentBranchId") |> ignore

        Assert.Throws<InvalidOperationException>(fun () -> inspect repo c ("version", restored) |> ignore)
        |> ignore
