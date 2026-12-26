namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Actors.Services
open Grace.Shared
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.ManifestContributionAccounting
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

// Ways whole-file retention could be wrong, listed before the code was written (Issue #1364, decision 1364C):
//
//  1. A stored DirectoryVersion that no Reference retains starts a count.
//  2. A second DirectoryVersion, a repeated delivery, or the same content with another IsBinary counts a file again.
//  3. Releasing one of two DirectoryVersions, or a reclaim that a Reference still blocks, ends the count.
//  4. The last release never ends the count, ends it twice, or records the time of a retry.
//  5. One Repository's DirectoryVersion holds another Repository's file.
//  6. A manifest-backed file is counted here as well as by its manifest.
//  7. A stop before or after any storage call loses or repeats a change after redelivery.
//  8. A DirectoryVersion saved, retained or marked deleted while another is released is missed, or leaks a count.
//  9. The release query still shows the released DirectoryVersion as unmarked, so it holds its own files forever.
// 10. A file outside its DirectoryVersion's RelativePath isn't counted, isn't held, or starts a count that nothing ends.
// 11. A root saved as "." doesn't see one saved as "/".
// 12. A missing length counts as zero bytes, or a release subtracts bytes that were never added.
// 13. An unreadable or failed page reads as "no other DirectoryVersion holds this file".
// 14. A holder is missed because a RelativePath is spelled with other casing, or doesn't share the released one's turn.
// 15. A file is never counted because its own directory and its DirectoryVersion are spelled with different casing.
// 16. Two spellings of one file, which are two stored objects, share a count, so one of them is never released.
// 17. DirectoryVersions at two RelativePaths list one file but don't take turns, so a release ends a count that an
//     overlapping retain relied on.
// 18. A stop between two turns of one DirectoryVersion loses or repeats a change, or a later turn trusts an earlier turn's
//     look at the deletion mark.
// 19. An ordinary DirectoryVersion needs more storage calls than before, or one file listed twice is counted twice.
// 20. The stored JSON has no RelativeDirectory for the release query to match.

/// Stops a modeled process at one storage call.
exception private Stopped

/// In-memory storage that counts each call and can stop, or run other work, at any of them.
type private RetentionStore() =
    let directoryVersions = Dictionary<DirectoryVersionId, DirectoryVersionDto>()
    /// The roots a Reference still retains.
    let references = HashSet<DirectoryVersionId>()
    let states = Dictionary<struct (RepositoryId * string), WholeFileRetention.State>()
    /// The caller's own copy of each DirectoryVersion, whose file list never changes.
    let loaded = Dictionary<DirectoryVersionId, DirectoryVersion>()
    /// The turns in use, each with the work waiting for it.
    let turns = Dictionary<string, Queue<TaskCompletionSource>>()
    let mutable steps = 0

    /// Whether a RelativeDirectory names the root.
    let isRoot path = path = "" || path = "/" || path = "."

    /// Whether a DirectoryVersion lists a file at this RelativeDirectory. It works from the file's path alone, so it doesn't
    /// repeat a mistake in the code under test.
    let listsFileAt (relativeDirectory: string) (directoryVersion: DirectoryVersion) =
        directoryVersion.Files
        |> Seq.exists (fun file ->
            let path = $"{file.RelativePath}"
            let own = path.Substring(0, max 0 (path.LastIndexOf '/'))

            (isRoot own && isRoot relativeDirectory)
            || String.Equals(own, relativeDirectory, StringComparison.OrdinalIgnoreCase))

    /// Runs work alone in one turn. Waiting work resumes in order on the thread that ends the turn, so every run is the same.
    let inTurn key (work: unit -> Task) =
        task {
            match turns.TryGetValue key with
            | true, waiting ->
                let turn = TaskCompletionSource()
                waiting.Enqueue turn
                do! turn.Task
            | _ -> turns[key] <- Queue()

            try
                do! work ()
            finally
                match turns[ key ].TryDequeue() with
                | true, next -> next.SetResult()
                | _ -> turns.Remove key |> ignore
        }

    /// Runs work in each turn that a DirectoryVersion needs, one after another.
    let inEachTurn (directoryVersion: DirectoryVersion) (work: RelativePath -> Task) =
        task {
            for path in WholeFileRetention.turnPaths directoryVersion do
                do! inTurn (WholeFileRetention.turnKey directoryVersion.RepositoryId path) (fun () -> work path)
        }
        :> Task

    member val Now = Instant.FromUtc(2026, 12, 25, 0, 0) with get, set
    member val Reads = 0 with get, set
    member val Queries = 0 with get, set
    member val Writes = 0 with get, set
    /// The storage call to stop at, and whether its effect is stored first.
    member val StopAt: (int * bool) option = None with get, set
    /// The storage call to run other work before.
    member val RunAt: (int * (unit -> unit)) option = None with get, set
    /// A DirectoryVersion whose deletion mark the release query doesn't show yet.
    member val StaleInQuery: DirectoryVersionId option = None with get, set

    member _.Steps = steps
    member _.DirectoryVersions = directoryVersions
    member _.States = states

    /// Clears the counts and injected faults before one operation.
    member this.Begin() =
        steps <- 0
        this.Reads <- 0
        this.Queries <- 0
        this.Writes <- 0
        this.StopAt <- None
        this.RunAt <- None

    /// Runs one storage call.
    member private this.Call(effect: unit -> 'T) =
        let step = steps
        steps <- steps + 1

        match this.RunAt with
        | Some (at, work) when at = step -> work ()
        | _ -> ()

        if this.StopAt = Some(step, false) then raise Stopped
        let result = effect ()
        if this.StopAt = Some(step, true) then raise Stopped
        Task.FromResult result

    /// The storage effects given to the code under test.
    member this.Dependencies: WholeFileRetention.Dependencies =
        {
            ReadDirectoryVersion =
                fun repositoryId directoryVersionId _ ->
                    this.Reads <- this.Reads + 1

                    this.Call (fun () ->
                        match directoryVersions.TryGetValue directoryVersionId with
                        | true, dto when dto.DirectoryVersion.RepositoryId = repositoryId -> Some dto
                        | _ -> None)
            VisitStoredDirectoryVersions =
                fun repositoryId relativeDirectory visit _ ->
                    this.Queries <- this.Queries + 1

                    task {
                        let! rows =
                            this.Call (fun () ->
                                directoryVersions.Values
                                |> Seq.filter (fun dto ->
                                    dto.DirectoryVersion.RepositoryId = repositoryId
                                    && listsFileAt relativeDirectory dto.DirectoryVersion)
                                |> Seq.map (fun dto ->
                                    if this.StaleInQuery = Some dto.DirectoryVersion.DirectoryVersionId then
                                        { dto with DeletedAt = None }
                                    else
                                        dto)
                                |> Seq.toArray)

                        rows
                        |> Array.chunkBySize 1
                        |> Array.forall visit
                        |> ignore
                    }
            ReadState =
                fun repositoryId key _ ->
                    this.Reads <- this.Reads + 1

                    this.Call (fun () ->
                        match states.TryGetValue(struct (repositoryId, key)) with
                        | true, state -> state
                        | _ -> WholeFileRetention.State.Default)
            WriteState =
                fun repositoryId key state _ ->
                    this.Writes <- this.Writes + 1
                    this.Call(fun () -> states[struct (repositoryId, key)] <- state)
            GetCurrentInstant = fun () -> this.Now
        }

    /// Stores a DirectoryVersion, as Save does.
    member _.Save (repositoryId: RepositoryId) (path: string) (files: FileVersion list) =
        let id = Guid.NewGuid()

        let directoryVersion =
            DirectoryVersion.CreateWithHashes
                id
                Guid.Empty
                Guid.Empty
                repositoryId
                (RelativePath path)
                (Sha256Hash "sha")
                (Blake3Hash "blake3")
                (List<DirectoryVersionId>())
                (List<FileVersion>(files))
                (files |> List.sumBy (fun file -> file.Size))

        loaded[id] <- directoryVersion
        directoryVersions[id] <- { DirectoryVersionDto.Default with DirectoryVersion = directoryVersion }
        id

    /// Records that a Reference retains this root, without counting its files yet.
    member _.Reference id = references.Add id |> ignore

    /// Counts the files of a retained root.
    member this.Retain(repositoryId, id) =
        inEachTurn loaded[id] (fun path -> WholeFileRetention.retainWith this.Dependencies repositoryId id path CancellationToken.None)

    /// Releases the files of a DirectoryVersion as this copy of it describes them.
    member this.ReleaseFiles(dto: DirectoryVersionDto) =
        inEachTurn dto.DirectoryVersion (fun path -> WholeFileRetention.releaseWith this.Dependencies dto path CancellationToken.None)

    /// Removes the Reference, as its physical deletion does.
    member _.DeleteReference id = references.Remove id |> ignore

    /// Sets the mark that reclaim saves before it releases anything.
    member this.Mark id = directoryVersions[id] <- { directoryVersions[id] with DeletedAt = Some this.Now }

    /// Delivers one reclaim through the real reclaim code, then releases the files and clears the DirectoryVersion.
    member this.Reclaim(id: DirectoryVersionId) =
        task {
            match directoryVersions.TryGetValue id with
            | false, _ -> ()
            | true, dto ->
                let unused () = failwith "These DirectoryVersions have no outgoing relationships."

                let dependencies: DirectoryVersion.PhysicalDeletionDependencies =
                    {
                        EnumerateIncoming =
                            fun repositoryId rootId _ ->
                                Task.FromResult [| if references.Contains rootId then
                                                       ExactRelationship.ReferenceRoot
                                                           { RepositoryId = repositoryId; RootDirectoryVersionId = rootId; ReferenceId = rootId } |]
                        Verify = fun _ _ -> Task.FromResult ExactRelationshipPresence.Absent
                        EnsureAbsent = fun _ _ -> unused ()
                        ReleaseManifest = fun _ _ _ _ -> unused ()
                        ConfirmManifestRelease = fun _ _ _ -> Task.CompletedTask
                        BatchLimit = 100
                    }

                let! outcome =
                    DirectoryVersion.reclaimWith
                        dependencies
                        (fun () -> this.Call(fun () -> this.Mark id) :> Task)
                        (fun _ -> Task.CompletedTask)
                        dto
                        (EventMetadata.New "whole-file-retention" "unit-test")
                        0
                        CancellationToken.None

                if outcome.Disposition = DirectoryVersion.ReadyToClear then
                    do! this.ReleaseFiles directoryVersions[id]
                    let! _ = this.Call(fun () -> directoryVersions.Remove id)
                    ()
        }

    /// Every change recorded for a Repository, in the order it happened.
    member _.Changes repositoryId =
        states
        |> Seq.filter (fun pair ->
            let struct (owner, _) = pair.Key
            owner = repositoryId)
        |> Seq.collect (fun pair -> pair.Value.PendingChanges)
        |> Seq.sortBy (fun change -> change.RecordedAt)
        |> Seq.toList

    /// The bytes a Repository's recorded changes add up to.
    member this.Bytes repositoryId =
        this.Changes repositoryId
        |> List.sumBy (fun change -> change.LogicalBytesDelta)

/// Covers when a Repository starts and stops counting a stored whole file.
[<Parallelizable(ParallelScope.All)>]
type WholeFileRetentionTests() =
    let repositoryId = Guid.Parse "13640000-0000-4000-8000-000000000001"
    let otherRepositoryId = Guid.Parse "13640000-0000-4000-8000-000000000002"

    /// A 100-byte whole file whose content is named by `content`.
    let wholeFile (path: string) (content: string) =
        let hash = ContentAddress.computeBlake3Hex (Text.Encoding.UTF8.GetBytes content)
        FileVersion.CreateWithHashes (RelativePath path) (Sha256Hash hash) (Blake3Hash hash) String.Empty true 100L

    let shared () = wholeFile "shared.bin" "shared"

    /// Saves a root DirectoryVersion with these files and retains it through a Reference.
    let retained (store: RetentionStore) repositoryId files =
        task {
            let id = store.Save repositoryId "." files
            store.Reference id
            do! store.Retain(repositoryId, id)
            return id
        }

    /// Deletes the Reference and delivers the reclaim of its root.
    let release (store: RetentionStore) id =
        task {
            store.DeleteReference id
            do! store.Reclaim id
        }

    /// The Issue's example. Failures 1 to 5.
    [<Test>]
    member _.CountsOnceFromTheFirstRetainedDirectoryVersionToTheLastPhysicalRelease() =
        task {
            let store = RetentionStore()
            let start = store.Now
            let first = store.Save repositoryId "." [ shared () ]
            Assert.That(store.Bytes repositoryId, Is.Zero, "A stored DirectoryVersion alone counts nothing.")

            store.Reference first
            do! store.Retain(repositoryId, first)
            do! store.Retain(repositoryId, first)
            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)

            // IsBinary isn't part of the stored object's key, so this is the same Blob.
            let otherIsBinary = shared ()
            otherIsBinary.IsBinary <- false
            let! second = retained store repositoryId [ otherIsBinary ]
            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)

            let! elsewhere = retained store otherRepositoryId [ shared () ]
            Assert.That(store.Bytes otherRepositoryId, Is.EqualTo 100L)

            // A reclaim delivered while a Reference still reaches the root changes nothing.
            store.Now <- start.Plus(Duration.FromHours 6)
            do! store.Reclaim second
            do! release store first
            do! store.Reclaim first
            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)

            store.Now <- start.Plus(Duration.FromHours 12)
            let lastRelease = store.Now
            let stored = store.DirectoryVersions[second]
            do! release store second
            store.Now <- start.Plus(Duration.FromHours 18)
            do! store.Reclaim second
            do! store.ReleaseFiles { stored with DeletedAt = Some lastRelease }

            let changes =
                store.Changes repositoryId
                |> List.map (fun change -> change.Revision, change.LogicalBytesDelta, change.RecordedAt)

            Assert.That(
                changes,
                Is.EqualTo [ (1L, 100L, start)
                             (2L, -100L, lastRelease) ]
            )

            Assert.That(store.Bytes otherRepositoryId, Is.EqualTo 100L)
            do! release store elsewhere
            Assert.That(store.Bytes otherRepositoryId, Is.Zero)

            // Retaining it again continues the revisions, so no change repeats an earlier change's identity.
            let! _ = retained store repositoryId [ shared () ]
            Assert.That((store.Changes repositoryId |> List.last).Revision, Is.EqualTo 3L)
        }

    /// The calls that a 100-file DirectoryVersion adds, with one file changed in the second. Each starts from storage. In an
    /// ordinary DirectoryVersion every file is at its own RelativePath. Each further RelativeDirectory costs one read to
    /// retain and one query to release. Failure 19.
    [<TestCase("src", 1)>]
    [<TestCase(".", 1)>]
    [<TestCase(".", 10)>]
    member _.UnchangedFilesNeedNoWriteAndOneQueryCoversEachRelativeDirectory(path: string, relativeDirectories: int) =
        task {
            let store = RetentionStore()

            let files version =
                [
                    for index in 0..99 do
                        let prefix =
                            if relativeDirectories > 1 then $"other{index % relativeDirectories}/"
                            elif path = "." then ""
                            else $"{path}/"

                        wholeFile $"{prefix}file{index:D3}.txt" (if index = 0 then $"{version}" else "same")
                ]

            let first, second = store.Save repositoryId path (files 1), store.Save repositoryId path (files 2)

            let calls (operation: unit -> Task) =
                task {
                    store.Begin()
                    do! operation ()
                    return store.Reads, store.Queries, store.Writes
                }

            let retain id () = store.Retain(repositoryId, id)

            let releaseFiles id () =
                store.Mark id
                store.ReleaseFiles store.DirectoryVersions[id]

            let! firstHolder = calls (retain first)
            let! secondHolder = calls (retain second)
            let! again = calls (retain second)
            let! oneRelease = calls (releaseFiles first)
            let! lastRelease = calls (releaseFiles second)

            // Each turn of a retain reads the DirectoryVersion once, then one state per file.
            let actual =
                [
                    firstHolder
                    secondHolder
                    again
                    oneRelease
                    lastRelease
                ]

            let expected =
                if relativeDirectories = 1 then
                    [
                        (101, 0, 100)
                        (101, 0, 1)
                        (101, 0, 0)
                        (1, 1, 1)
                        (100, 1, 100)
                    ]
                else
                    [
                        (110, 0, 100)
                        (110, 0, 1)
                        (110, 0, 0)
                        (1, 10, 1)
                        (100, 10, 100)
                    ]

            Assert.That(actual, Is.EqualTo expected)
            Assert.That(store.Bytes repositoryId, Is.Zero)
        }

    /// Decision 1364C: an abandoned upload's DirectoryVersion keeps a count that a Reference started, but starts none.
    [<Test>]
    member _.AbandonedUploadKeepsAnExistingCountUntilItIsDeleted() =
        task {
            let store = RetentionStore()
            let! holder = retained store repositoryId [ shared () ]

            let abandoned =
                store.Save
                    repositoryId
                    "."
                    [
                        shared ()
                        wholeFile "only-abandoned.bin" "x"
                    ]

            do! release store holder
            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)
            do! store.Reclaim abandoned
            Assert.That(store.Bytes repositoryId, Is.Zero)
            Assert.That(store.Changes repositoryId, Has.Length.EqualTo 2)
        }

    /// Failure 6.
    [<Test>]
    member _.ManifestBackedFileIsNotCounted() =
        task {
            let store = RetentionStore()
            let manifestBacked = shared ()

            manifestBacked.ContentReference <-
                FileContentReference.FileManifest(
                    FileManifest.Create(ManifestAddress "manifest", ChunkingSuiteId "suite", FileContentHash "hash", 100L, StoragePoolId "pool", [])
                )

            let! holder = retained store repositoryId [ manifestBacked ]
            Assert.That(store.States, Is.Empty)

            // It doesn't hold the whole file stored under the same path and hashes either.
            let! whole = retained store repositoryId [ shared () ]
            do! release store whole
            Assert.That(store.Bytes repositoryId, Is.Zero)
            store.Mark holder
            do! store.ReleaseFiles store.DirectoryVersions[holder]
            Assert.That(store.Changes repositoryId, Has.Length.EqualTo 2)
        }

    /// Failures 10 and 11: every DirectoryVersion that lists a file counts and holds it, wherever that DirectoryVersion is.
    [<Test>]
    member _.EveryDirectoryVersionThatListsAFileHoldsIt() =
        task {
            let store = RetentionStore()

            let retainAt path file =
                task {
                    let id = store.Save repositoryId path [ file ]
                    store.Reference id
                    do! store.Retain(repositoryId, id)
                    return id
                }

            let! atSource = retainAt "src" (wholeFile "src/shared.bin" "shared")
            let! atRoot = retainAt "." (shared ())
            Assert.That(store.Bytes repositoryId, Is.EqualTo 200L, "The same content at two paths is two Blobs.")

            // A root that lists a file at `src` shares that file's count.
            let! released = retainAt "." (wholeFile "src/shared.bin" "shared")
            do! release store released
            Assert.That(store.Bytes repositoryId, Is.EqualTo 200L)
            let! outside = retainAt "." (wholeFile "src/shared.bin" "shared")
            let! outsideOnly = retainAt "." (wholeFile "src/outside-only.bin" "outside")
            Assert.That(store.Bytes repositoryId, Is.EqualTo 300L, "A file that only the root lists starts its own count.")
            do! release store atSource
            Assert.That(store.Bytes repositoryId, Is.EqualTo 300L, "The root still holds the file that `src` released.")

            let! slashRoot = retainAt "/" (shared ())
            do! release store atRoot
            Assert.That(store.Bytes repositoryId, Is.EqualTo 300L, "A root saved as '/' holds the same file.")
            do! release store slashRoot
            Assert.That(store.Bytes repositoryId, Is.EqualTo 200L)

            let! leadingSlash = retainAt "/" (wholeFile "/shared.bin" "shared")
            Assert.That(store.Bytes repositoryId, Is.EqualTo 300L)
            do! release store leadingSlash
            Assert.That(store.Bytes repositoryId, Is.EqualTo 200L)

            do! release store outside
            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)
            do! release store outsideOnly
            Assert.That(store.Bytes repositoryId, Is.Zero)
        }

    /// Failures 6, 10, 16 and 19 in one DirectoryVersion: files at three RelativeDirectories, one listed twice, one path in
    /// two casings and one file backed by a manifest.
    [<Test>]
    member _.MixedRelativeDirectoriesCountEachStorageKeyOnce([<Values>] mixedReleasedFirst: bool) =
        task {
            let store = RetentionStore()
            let manifestBacked = wholeFile "manifest/large.bin" "large"

            manifestBacked.ContentReference <-
                FileContentReference.FileManifest(
                    FileManifest.Create(ManifestAddress "manifest", ChunkingSuiteId "suite", FileContentHash "hash", 100L, StoragePoolId "pool", [])
                )

            let counted =
                [
                    wholeFile "Docs/a.txt" "a"
                    wholeFile "docs/a.txt" "a"
                    wholeFile "src/shared.bin" "shared"
                    wholeFile "root.txt" "root"
                ]

            let mixed =
                store.Save
                    repositoryId
                    "."
                    (counted
                     @ [
                         wholeFile "docs/a.txt" "a"
                         manifestBacked
                     ])

            let source = store.Save repositoryId "SRC" [ wholeFile "src/shared.bin" "shared" ]

            Assert.That(
                WholeFileRetention.turnPaths store.DirectoryVersions[mixed].DirectoryVersion
                |> List.map string,
                Is.EqualTo [ "Docs"; "src"; "." ],
                "One turn for each RelativeDirectory, with its first spelling."
            )

            store.Reference mixed
            store.Reference source
            do! store.Retain(repositoryId, mixed)
            Assert.That((store.Reads, store.Writes), Is.EqualTo((3 + 4, 4)), "Three turns and four storage keys.")
            do! store.Retain(repositoryId, source)
            do! store.Retain(repositoryId, mixed)

            let storedKeys =
                store.States.Keys
                |> Seq.map (fun struct (_, key) -> key)
                |> Set.ofSeq

            let expectedKeys =
                counted
                |> List.map StorageKeys.wholeFileContentObjectKey
                |> Set.ofList

            Assert.That((storedKeys = expectedKeys), Is.True)
            Assert.That(store.Bytes repositoryId, Is.EqualTo 400L)

            let first, last, left = if mixedReleasedFirst then mixed, source, 100L else source, mixed, 400L
            // Reclaim itself would reject this made-up manifest, so only the release of the files runs here.
            let releaseFiles id =
                store.Mark id
                store.ReleaseFiles store.DirectoryVersions[id]

            do! releaseFiles first
            Assert.That(store.Bytes repositoryId, Is.EqualTo left)
            do! releaseFiles last
            Assert.That(store.Bytes repositoryId, Is.Zero)
            Assert.That(store.Changes repositoryId, Has.Length.EqualTo 8, "One start and one end for each storage key.")
        }

    /// Failures 17 and 18: another DirectoryVersion's work begins before every storage call of a retain or a release, waits
    /// for the turns it needs, and finishes when it gets them. The two are at different RelativePaths and share one file.
    [<Test>]
    member _.OverlappingWorkOnOneFileAtTwoRelativePathsTakesTurns([<Values>] sourceFirst: bool) =
        task {
            let sharedFile () = wholeFile "src/shared.bin" "shared"

            let several () =
                [
                    wholeFile "docs/a.txt" "a"
                    sharedFile ()
                    wholeFile "root.txt" "root"
                ]

            for case in 0..4 do
                let mutable at = 0
                let mutable ran = true

                while ran do
                    let store = RetentionStore()

                    let save source =
                        let id =
                            if source then
                                store.Save repositoryId "src" [ sharedFile () ]
                            else
                                store.Save repositoryId "." (several ())

                        store.Reference id
                        id

                    let bytes source = if source then 100L else 300L
                    let first = save sourceFirst
                    let mutable second = Guid.Empty

                    let saveAndRetainSecond () =
                        second <- save (not sourceFirst)
                        store.Retain(repositoryId, second)

                    let releaseSecond () = release store second :> Task
                    let retainFirst () = store.Retain(repositoryId, first)
                    let releaseFirst () = release store first :> Task

                    /// Runs `work`, with `other` beginning before its storage call `at`.
                    let overlap (work: unit -> Task) (other: unit -> Task) =
                        task {
                            let mutable begun = Task.CompletedTask
                            store.Begin()
                            ran <- false

                            store.RunAt <-
                                Some(
                                    at,
                                    fun () ->
                                        ran <- true
                                        begun <- other ()
                                )

                            do! work ()
                            store.RunAt <- None
                            do! if ran then begun else other ()
                        }

                    let! expected =
                        task {
                            match case with
                            | 0 ->
                                do! overlap retainFirst saveAndRetainSecond
                                return 300L
                            | 1 ->
                                do! retainFirst ()
                                do! overlap releaseFirst saveAndRetainSecond
                                return bytes (not sourceFirst)
                            | 2 ->
                                do! retainFirst ()
                                second <- save (not sourceFirst)
                                do! overlap (fun () -> store.Retain(repositoryId, second)) releaseFirst
                                return bytes (not sourceFirst)
                            | 3 ->
                                do! retainFirst ()
                                do! saveAndRetainSecond ()
                                do! overlap releaseFirst releaseSecond
                                return 0L
                            | _ ->
                                // A late retain of the DirectoryVersion being released.
                                do! retainFirst ()
                                do! overlap releaseFirst retainFirst
                                return 0L
                        }

                    Assert.That(store.Bytes repositoryId, Is.EqualTo expected, $"Case {case}, call {at}.")

                    // Whatever is left can still be released, and nothing stays counted.
                    for id in Seq.toArray store.DirectoryVersions.Keys do
                        do! release store id

                    Assert.That(store.Bytes repositoryId, Is.Zero, $"Case {case}, call {at}, at the end.")
                    at <- at + 1

                Assert.That(at, Is.GreaterThan 1, $"Case {case} never ran the other work.")
        }

    /// Failures 14 and 15, decision 1364R2B: RelativePaths match as they do in PromotionSetActor, which can put a file
    /// spelled one way under a DirectoryVersion spelled another.
    [<Test>]
    member _.HolderIsFoundWhenItsRelativePathDiffersOnlyByCase() =
        task {
            for firstPath, secondPath in
                [
                    "Fiction/Drafts", "fiction/DRAFTS"
                    "fiction/drafts", "Fiction/Drafts"
                    "Fiction/École", "fiction/éCOLE"
                ] do
                let store = RetentionStore()
                let file () = wholeFile $"{firstPath}/Story.txt" "story"
                let first = store.Save repositoryId firstPath [ file () ]
                let second = store.Save repositoryId secondPath [ file () ]

                Assert.That(
                    WholeFileRetention.turnKey repositoryId secondPath,
                    Is.EqualTo(WholeFileRetention.turnKey repositoryId firstPath),
                    "Both spellings must wait for the same turn."
                )

                // The second DirectoryVersion alone starts the count, though its spelling differs from the file's.
                store.Reference second
                do! store.Retain(repositoryId, second)
                Assert.That(store.Bytes repositoryId, Is.EqualTo 100L, secondPath)

                store.Reference first
                do! store.Retain(repositoryId, first)
                Assert.That(store.Bytes repositoryId, Is.EqualTo 100L, "The same stored object is counted once.")

                do! release store first
                Assert.That(store.Bytes repositoryId, Is.EqualTo 100L, $"{secondPath} still holds the file.")
                do! release store second
                Assert.That(store.Bytes repositoryId, Is.Zero)
                Assert.That(store.Changes repositoryId, Has.Length.EqualTo 2)
        }

    /// Failure 16: a storage key keeps the file's own spelling, so each spelling is a stored object with its own count.
    [<Test>]
    member _.EachSpellingOfAStorageKeyIsCountedAndReleasedSeparately() =
        task {
            let store = RetentionStore()
            let upper, lower = wholeFile "Fiction/Story.txt" "story", wholeFile "fiction/story.txt" "story"
            let first = store.Save repositoryId "Fiction" [ upper ]
            let second = store.Save repositoryId "fiction" [ lower ]

            for id in [ first; second ] do
                store.Reference id
                do! store.Retain(repositoryId, id)

            let storedKeys =
                store.States.Keys
                |> Seq.map (fun struct (_, key) -> key)
                |> Set.ofSeq

            let expectedKeys =
                [ upper; lower ]
                |> List.map StorageKeys.wholeFileContentObjectKey
                |> Set.ofList

            Assert.That((storedKeys = expectedKeys), Is.True, "Each key keeps its original spelling.")
            Assert.That(store.Bytes repositoryId, Is.EqualTo 200L)
            do! release store first
            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)
            do! release store second
            Assert.That(store.Bytes repositoryId, Is.Zero)
        }

    /// Failures 7 and 18: stop before and after every storage call, optionally let the other DirectoryVersion's work run, then
    /// deliver again.
    [<Test>]
    member _.RedeliveryAfterAStopAtAnyStorageCallRecordsEachChangeOnce
        (
            [<Values>] afterEffect: bool,
            [<Values>] otherRunsFirst: bool,
            [<Values>] severalTurns: bool
        ) =
        task {
            // With several turns, neither DirectoryVersion is at the RelativeDirectory of both files.
            let firstPath, sharedPath, secondPath =
                if severalTurns then
                    "src", "src/shared.bin", "docs/second.bin"
                else
                    ".", "shared.bin", "second.bin"

            let files () =
                [
                    wholeFile sharedPath "shared"
                    wholeFile secondPath "second"
                ]

            for phase in 0..3 do
                let mutable at = 0
                let mutable stopped = true

                while stopped do
                    let store = RetentionStore()
                    let first, second = store.Save repositoryId firstPath (files ()), store.Save repositoryId "." (files ())
                    store.Reference first
                    store.Reference second

                    let phases: (unit -> Task) array =
                        [|
                            fun () -> store.Retain(repositoryId, first)
                            fun () -> store.Retain(repositoryId, second)
                            fun () -> release store first
                            fun () -> release store second
                        |]

                    for earlier in 0 .. phase - 1 do
                        do! phases[earlier]()

                    store.Begin()
                    store.StopAt <- Some(at, afterEffect)

                    try
                        do! phases[phase]()
                        stopped <- false
                    with
                    | Stopped -> ()

                    store.Begin()

                    // The other DirectoryVersion's next piece of work, where the phases allow it to overtake.
                    if otherRunsFirst && (phase = 0 || phase = 2) then do! phases[phase + 1]()
                    do! phases[phase]()

                    let expected = if phase < 2 || (phase = 2 && not otherRunsFirst) then 200L else 0L
                    Assert.That(store.Bytes repositoryId, Is.EqualTo expected, $"Phase {phase}, call {at}.")

                    for later in phase + 1 .. 3 do
                        do! phases[later]()

                    Assert.That(store.Bytes repositoryId, Is.Zero, $"Phase {phase}, call {at}, at the end.")
                    Assert.That(store.Changes repositoryId, Has.Length.EqualTo 4, $"Phase {phase}, call {at}: one start and one end per file.")
                    at <- at + 1

                Assert.That(at, Is.GreaterThan 1, "The phase made no storage call to stop at.")
        }

    /// Failure 8: work that doesn't wait for the turn (Save, and reclaim's deletion mark) lands before every storage
    /// call of a retain or a release. The work that does need the turn follows it.
    [<Test>]
    member _.SaveOrDeletionMarkDuringATurnIsNeitherMissedNorLeaked() =
        task {
            for case in 0..2 do
                let mutable at = 0
                let mutable ran = true

                while ran do
                    let store = RetentionStore()
                    let first = store.Save repositoryId "." [ shared () ]
                    store.Reference first
                    let mutable second = Guid.Empty
                    ran <- false

                    let saveSecond () =
                        second <- store.Save repositoryId "." [ shared () ]
                        store.Reference second

                    let markSecond () =
                        store.DeleteReference second
                        store.Mark second

                    /// Sets the work that runs before storage call `at`.
                    let during work =
                        store.Begin()

                        store.RunAt <-
                            Some(
                                at,
                                fun () ->
                                    ran <- true
                                    work ()
                            )

                    match case with
                    | 0 ->
                        // The DirectoryVersion being retained is marked deleted. Its release needs this turn, so it follows.
                        second <- first
                        during markSecond
                        do! store.Retain(repositoryId, first)
                        store.RunAt <- None
                        if ran then do! store.Reclaim first else do! release store first
                        Assert.That(store.Bytes repositoryId, Is.Zero, $"Case {case}, call {at}.")
                    | 1 ->
                        // A new DirectoryVersion with the file is saved while the only other one is released.
                        do! store.Retain(repositoryId, first)
                        during saveSecond
                        do! release store first
                        store.RunAt <- None
                        if not ran then saveSecond ()
                        do! store.Retain(repositoryId, second)
                        Assert.That(store.Bytes repositoryId, Is.EqualTo 100L, $"Case {case}, call {at}.")
                        do! release store second
                        Assert.That(store.Bytes repositoryId, Is.Zero, $"Case {case}, call {at}, at the end.")
                    | _ ->
                        // The other holder is marked deleted during the release. Between them they end the count once.
                        do! store.Retain(repositoryId, first)
                        saveSecond ()
                        do! store.Retain(repositoryId, second)
                        during markSecond
                        do! release store first
                        store.RunAt <- None
                        if ran then do! store.Reclaim second else do! release store second
                        Assert.That(store.Bytes repositoryId, Is.Zero, $"Case {case}, call {at}.")
                        Assert.That(store.Changes repositoryId, Has.Length.EqualTo 2)

                    at <- at + 1

                Assert.That(at, Is.GreaterThan 1, $"Case {case} never ran the other work.")
        }

    /// Failure 8: a retain delivered late gets its turn before or after the release, or after the clear. The mark is all
    /// that stops it from starting a count between the release and the clear, which nothing would then end.
    [<Test>]
    member _.LateRetainDuringAReclaimLeavesNoCount() =
        task {
            let reclaim (retainBefore: int option) =
                task {
                    let store = RetentionStore()
                    let id = store.Save repositoryId "." [ shared () ]
                    do! store.Retain(repositoryId, id)
                    store.Begin()

                    store.RunAt <-
                        retainBefore
                        |> Option.map (fun call ->
                            call,
                            fun () ->
                                store
                                    .Retain(repositoryId, id)
                                    .GetAwaiter()
                                    .GetResult())

                    do! store.Reclaim id
                    if retainBefore.IsNone then do! store.Retain(repositoryId, id)
                    Assert.That(store.Bytes repositoryId, Is.Zero, $"Retain before call {retainBefore}.")
                    Assert.That(store.Changes repositoryId, Has.Length.EqualTo 2)
                    return store
                }

            // Reclaim's calls outside the turn: it marks the DirectoryVersion first and clears it last.
            let! whole = reclaim None
            let clear = 4
            Assert.That(whole.Steps, Is.EqualTo(clear + 2), "Mark, query, read, write, clear, then the late retain's read.")
            let! _ = reclaim (Some 0)
            let! _ = reclaim (Some clear)
            ()
        }

    /// Failure 9.
    [<Test>]
    member _.ReleasedDirectoryVersionNeverHoldsItsOwnFiles() =
        task {
            let store = RetentionStore()
            let! only = retained store repositoryId [ shared () ]
            store.StaleInQuery <- Some only
            do! release store only
            Assert.That(store.Bytes repositoryId, Is.Zero)
        }

    /// A DirectoryVersion that isn't marked deleted can still be reached, so releasing it is refused.
    [<Test>]
    member _.UnmarkedDirectoryVersionCannotBeReleased() =
        task {
            let store = RetentionStore()
            let! only = retained store repositoryId [ shared () ]

            Assert.ThrowsAsync<ArgumentException>(fun () -> store.ReleaseFiles store.DirectoryVersions[only])
            |> ignore

            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)
        }

    /// Failure 12. Save rejects a wrong length today, so this covers a document stored some other way.
    [<Test>]
    member _.MissingLengthIsAGapAndNeverSubtractsUncountedBytes() =
        task {
            let withoutLength () =
                let file = shared ()
                file.Size <- 0L
                file

            let store = RetentionStore()
            let! first = retained store repositoryId [ withoutLength () ]
            Assert.That((Seq.exactlyOne store.States).Value.Retention, Is.EqualTo WholeFileRetention.RetainedWithoutLength)
            do! release store first
            Assert.That(store.Changes repositoryId, Is.Empty)

            // A later DirectoryVersion with the length closes the gap from then on.
            let! gap = retained store repositoryId [ withoutLength () ]
            let! verified = retained store repositoryId [ shared () ]
            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)
            do! release store gap
            do! release store verified
            Assert.That(store.Bytes repositoryId, Is.Zero)

            // The last release has no length for bytes that were counted. It fails and leaves the count for a retry.
            let! counted = retained store repositoryId [ shared () ]
            let! last = retained store repositoryId [ withoutLength () ]
            do! release store counted
            store.DeleteReference last

            Assert.ThrowsAsync<InvalidOperationException>(fun () -> store.Reclaim last :> Task)
            |> ignore

            Assert.That(store.Bytes repositoryId, Is.EqualTo 100L)
            Assert.That(store.DirectoryVersions.ContainsKey last, Is.True)

            // An empty file really has zero bytes.
            let empty = wholeFile "empty.bin" String.Empty
            empty.Size <- 0L
            let emptyStore = RetentionStore()
            let! id = retained emptyStore repositoryId [ empty ]
            Assert.That((Seq.exactlyOne emptyStore.States).Value.Retention, Is.EqualTo WholeFileRetention.Retained)
            do! release emptyStore id
            Assert.That(emptyStore.Bytes repositoryId, Is.Zero)
        }

    /// Failures 11 and 13, through the Cosmos reader. The container returns fixed pages and evaluates no query.
    [<Test>]
    member _.StoredDirectoryVersionQueryReadsEveryPageItNeedsAndFailsOnAnUnreadableOne() =
        task {
            let store = RetentionStore()
            let metadata = EventMetadata.New "whole-file-query" "unit-test"

            let row events =
                let value = DirectoryVersionEventValue()

                value.State <-
                    events
                    |> List.map (fun event -> { Event = event; Metadata = metadata })
                    |> List.toArray

                box value

            let created () =
                DirectoryVersionEventType.Created
                    store.DirectoryVersions[store.Save repositoryId "." [ shared () ]]
                        .DirectoryVersion

            let pages =
                [
                    Ok [| row [ created ()
                                DirectoryVersionEventType.LogicalDeleted "Reclaimed." ] |]
                    Ok Array.empty
                    Ok [| row [ created () ] |]
                    Ok [| row [ created () ] |]
                ]

            let visit pages relativePath visitor =
                task {
                    let container = RecordingCosmosContainer(fun _ -> pages)
                    do! WholeFileRetention.visitStoredDirectoryVersions container repositoryId relativePath visitor CancellationToken.None
                    return container
                }

            let seen = List<bool>()

            let! container =
                visit pages "." (fun rows ->
                    rows
                    |> Array.iter (fun row -> seen.Add row.DeletedAt.IsSome)

                    seen.Count < 2)

            Assert.That(seen, Is.EqualTo [ true; false ], "A deletion mark reaches the visitor, and an empty page doesn't end the read.")
            Assert.That(container.PagesRead, Is.EqualTo 3, "No page is read after the visitor has its answer.")

            let parameters (container: RecordingCosmosContainer) =
                container.Received[ 0 ].GetQueryParameters()
                |> Seq.map (fun struct (_, value) -> $"{value}")
                |> Set.ofSeq

            Assert.That(Set.isSubset (set [ "."; "/"; ""; $"{repositoryId}" ]) (parameters container), Is.True)
            let! nested = visit [] "src" (fun _ -> true)
            Assert.That(parameters nested |> Set.contains "src", Is.True)
            Assert.That(parameters nested |> Set.contains ".", Is.False)

            for unreadable in
                [
                    Error(TimeoutException() :> exn)
                    Ok [| row [] |]
                ] do
                Assert.CatchAsync(fun () -> visit [ unreadable ] "." (fun _ -> true) :> Task)
                |> ignore

            Assert.ThrowsAsync<InvalidOperationException> (fun () ->
                WholeFileRetention.visitStoredDirectoryVersions null repositoryId "." (fun _ -> true) CancellationToken.None)
            |> ignore
        }

    /// Failure 20: the release query reads RelativeDirectory from the JSON that Grace's Cosmos client writes. That JSON is
    /// checked here with made-up files. No query is evaluated.
    [<Test>]
    member _.StoredCreatedEventHasTheRelativeDirectoryThatTheReleaseQueryReads() =
        let store = RetentionStore()

        let id =
            store.Save
                repositoryId
                "."
                [
                    wholeFile "Src/École/a.txt" "a"
                    wholeFile "root.txt" "b"
                    wholeFile "/slash.txt" "c"
                ]

        let events =
            [|
                {
                    Event = DirectoryVersionEventType.Created store.DirectoryVersions[id].DirectoryVersion
                    Metadata = EventMetadata.New "whole-file-json" "unit-test"
                }
            |]

        let serializer =
            Microsoft
                .Azure
                .Cosmos
                .CosmosClientOptions(
                    UseSystemTextJsonSerializerWithOptions = Constants.JsonSerializerOptions
                )
                .Serializer

        use stream = serializer.ToStream events
        use document = Text.Json.JsonDocument.Parse stream

        let stored =
            document
                .RootElement[ 0 ]
                .GetProperty("Event")
                .GetProperty("created")
                .GetProperty("Files")
                .EnumerateArray()
            |> Seq.map (fun file -> file.GetProperty("RelativeDirectory").GetString())
            |> Seq.toList

        Assert.That(stored, Is.EqualTo [ "Src/École"; "."; "" ])
