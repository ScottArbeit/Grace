namespace Grace.Server.Unit.Tests

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Grace.Actors.Services
open Grace.Server.Branch
open Grace.Types.Common
open Grace.Types.Reference
open NUnit.Framework

/// Exercises recursive-size selection with in-memory DirectoryVersions.
type RecursiveSizeSelectionTests() =
    /// Creates a node with the given children.
    let node sha blake children =
        let dv = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), Sha256Hash = sha, Blake3Hash = blake)
        dv.Directories.AddRange children
        dv

    /// A visible owner ends the Reference read immediately. A full locator also ends the hash scan.
    [<TestCase("sha", 0, 1, 1)>]
    [<TestCase("blake", 1, 1, 2)>]
    [<TestCase("prefix", 0, 2, 2)>]
    [<TestCase("hidden", 2, 0, 4)>]
    [<TestCase("pairMiss", 0, 0, 0)>]
    [<TestCase("miss", 0, 0, 0)>]
    member _.FindsFirstEligibleOwner(mode: string, hidden: int, expected: int, checks: int) =
        task {
            let sha = String.replicate 64 "a"
            let blake = String.replicate 64 "b"
            let first = node sha blake []
            let second = node (sha.Substring(0, 63) + "c") (blake.Substring(0, 63) + "d") []
            let full = mode = "sha" || mode = "blake"
            let mutable pages = 0
            let mutable inspected = 0
            let mutable expansions = 0
            let mutable queries = 0

            /// Simulate a repeated row and a continuation page.
            let scan _ _ (visit: DirectoryVersion array -> Task<bool>) =
                task {
                    pages <- pages + 1
                    let! stop = visit [| first; first |]

                    if not stop then
                        pages <- pages + 1
                        let! _ = visit [| second |]
                        ()
                }

            /// A candidate with no eligible owner must exhaust its ancestors.
            let parents _ =
                expansions <- expansions + 1
                Task.FromResult [||]

            /// Each candidate has two possible owners on the selected Branch.
            let references (ids: Guid array) (visit: ReferenceDto array -> Task<bool>) =
                task {
                    queries <- queries + 1

                    let rows =
                        ids
                        |> Array.collect (fun id -> Array.init 2 (fun _ -> { ReferenceDto.Default with DirectoryId = id; ReferenceId = Guid.NewGuid() }))

                    return! visit rows
                }

            /// Reject the requested number of owners before accepting one.
            let accept _ _ =
                inspected <- inspected + 1
                Task.FromResult(hidden < 2 && inspected > hidden)

            let s =
                match mode with
                | "sha" -> sha
                | "blake" -> ""
                | "miss" -> "fff"
                | _ -> "aaa"

            let b =
                match mode with
                | "blake" -> blake
                | "pairMiss" -> "fff"
                | "sha" -> "bbb"
                | _ -> ""

            let! result = nestedHashReferences s b scan parents references accept (DirectoryVersionReachabilityWork()) CancellationToken.None
            Assert.That(result.Length, Is.EqualTo(expected))
            Assert.That(result |> Array.map _.DirectoryId, Is.Unique)
            Assert.That(inspected, Is.EqualTo(checks))
            Assert.That(queries, Is.EqualTo(if checks = 0 then 0 else 1))
            Assert.That(expansions, Is.EqualTo(if hidden = 2 then 2 else 0))
            Assert.That(pages, Is.EqualTo(if full then 1 else 2))
        }

    /// Only the last owning root qualifies, even when it falls in a partial batch.
    [<TestCase(32, 2)>]
    [<TestCase(33, 3)>]
    [<TestCase(65, 4)>]
    member _.SharedMatchAcrossRootBatches(rootCount: int, expectedQueries: int) =
        task {
            let branchId = Guid.NewGuid()
            let child = node "abc1" "def1" []
            let roots = Array.init rootCount (fun i -> node $"1{i:D3}" $"2{i:D3}" [ child.DirectoryVersionId ])

            let owners =
                roots
                |> Array.map (fun root ->
                    { ReferenceDto.Default with BranchId = branchId; ReferenceId = Guid.NewGuid(); DirectoryId = root.DirectoryVersionId })

            let parentReads = List<Guid array>()
            let referenceReads = List<Guid array>()
            let mutable hashReads = 0
            let work = DirectoryVersionReachabilityWork()

            /// Only the shared child matches the SHA-256 prefix.
            let scan (field: string) (prefix: string) (visit: DirectoryVersion array -> Task<bool>) =
                task {
                    hashReads <- hashReads + 1
                    Assert.That(field, Is.EqualTo("Sha256Hash"))

                    let! _ =
                        Array.append roots [| child |]
                        |> Array.filter (fun dv -> dv.Sha256Hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        |> visit

                    return ()
                }

            /// Follow the child links and record each parent query.
            let parents ids =
                parentReads.Add ids

                roots
                |> Array.filter (fun root -> root.Directories |> Seq.exists (fun id -> Array.contains id ids))
                |> Array.map _.DirectoryVersionId
                |> Task.FromResult

            /// Return the selected Branch's References for the requested roots.
            let references ids visit =
                referenceReads.Add ids

                owners
                |> Array.filter (fun row -> row.BranchId = branchId && Array.contains row.DirectoryId ids)
                |> visit

            let accept _ (row: ReferenceDto) = Task.FromResult(row.ReferenceId = owners[rootCount - 1].ReferenceId)
            let! result = nestedHashReferences "abc" "" scan parents references accept work CancellationToken.None
            Assert.That(result |> Array.map _.ReferenceId, Is.EqualTo([| owners[rootCount - 1].ReferenceId |]))
            Assert.That(hashReads, Is.EqualTo(1))
            Assert.That(work.DirectoryVersionsVisited, Is.EqualTo(rootCount + 1))
            let expectedIds = Array.append [| child.DirectoryVersionId |] (roots |> Array.map _.DirectoryVersionId)

            Assert.That(parentReads.Count, Is.EqualTo(expectedQueries - 1))
            Assert.That(referenceReads.Count, Is.EqualTo(expectedQueries))

            for reads in [ parentReads; referenceReads ] do
                let expectedIds =
                    if obj.ReferenceEquals(reads, parentReads) then
                        expectedIds[0 .. (expectedQueries - 2) * 32]
                    else
                        expectedIds

                Assert.That(reads |> Seq.collect id |> Seq.toArray, Is.EquivalentTo(expectedIds))

                for batch in reads do
                    Assert.That(batch.Length, Is.InRange(1, 32))
        }

    /// One shared root probe per group must still confirm every matching child in the shared listing.
    [<TestCase(2, true)>]
    [<TestCase(33, true)>]
    [<TestCase(33, false)>]
    member _.SharedAncestorPreservesEveryCandidate(count: int, owned: bool) =
        task {
            let children = Array.init count (fun i -> node $"abc{i:D3}" $"def{i:D3}" [])
            let root = node "1234" "5678" (children |> Array.map _.DirectoryVersionId)
            let owner = { ReferenceDto.Default with DirectoryId = root.DirectoryVersionId; ReferenceId = Guid.NewGuid() }
            let confirmed = List<Guid>()
            let mutable parentQueries = 0
            let mutable referenceQueries = 0

            /// Supply distinct prefix candidates in one page.
            let scan _ _ (visit: DirectoryVersion array -> Task<bool>) =
                task {
                    let! stop = visit children
                    Assert.That(stop, Is.False)
                }

            /// All matching children belong to the same root.
            let parents ids =
                parentQueries <- parentQueries + 1

                Task.FromResult(
                    if Array.exists root.Directories.Contains ids then
                        [| root.DirectoryVersionId |]
                    else
                        [||]
                )

            /// Only the shared root can have a Reference.
            let references ids visit =
                referenceQueries <- referenceQueries + 1

                visit (
                    if owned && Array.contains root.DirectoryVersionId ids then
                        [| owner |]
                    else
                        [||]
                )

            /// Check the actual child ID for each candidate.
            let accept (dv: DirectoryVersion) (row: ReferenceDto) =
                confirmed.Add dv.DirectoryVersionId

                Task.FromResult(
                    row.ReferenceId = owner.ReferenceId
                    && root.Directories.Contains dv.DirectoryVersionId
                )

            let! result = nestedHashReferences "abc" "" scan parents references accept (DirectoryVersionReachabilityWork()) CancellationToken.None
            let groups = if count = 33 then 2 else 1
            Assert.That(result.Length, Is.EqualTo(if owned then count else 0))
            Assert.That(confirmed, Is.EquivalentTo(if owned then children |> Array.map _.DirectoryVersionId else [||]))
            Assert.That(parentQueries, Is.EqualTo(if owned then count else count + groups))
            Assert.That(referenceQueries, Is.EqualTo(2 * groups))
        }

    /// An unowned sibling must not cause further reads of a confirmed candidate's other roots.
    [<Test>]
    member _.UnownedCandidateDoesNotExtendAnotherSearch() =
        task {
            let first = node "abc1" "def1" []
            let second = node "abc2" "def2" []
            let roots = Array.init 33 (fun i -> node $"1{i:D3}" $"2{i:D3}" [ first.DirectoryVersionId ])
            let other = node "4321" "5678" [ second.DirectoryVersionId ]
            let inspected = List<Guid>()

            /// Both children match the prefix.
            let scan _ _ (visit: DirectoryVersion array -> Task<bool>) =
                task {
                    let! _ = visit [| first; second |]
                    return ()
                }

            /// Only the first child has parents with References on this Branch.
            let parents ids =
                Array.append roots [| other |]
                |> Array.filter (fun root -> Array.exists root.Directories.Contains ids)
                |> Array.map _.DirectoryVersionId
                |> Task.FromResult

            /// Offer every Reference on the requested roots.
            let references ids visit =
                roots
                |> Array.choose (fun root ->
                    if Array.contains root.DirectoryVersionId ids then
                        Some { ReferenceDto.Default with DirectoryId = root.DirectoryVersionId }
                    else
                        None)
                |> visit

            /// Record every listing the selector requests.
            let accept (dv: DirectoryVersion) (row: ReferenceDto) =
                inspected.Add row.DirectoryId
                Task.FromResult(dv.DirectoryVersionId = first.DirectoryVersionId)

            let! result = nestedHashReferences "abc" "" scan parents references accept (DirectoryVersionReachabilityWork()) CancellationToken.None
            Assert.That(result.Length, Is.EqualTo 1)
            Assert.That(inspected, Is.EqualTo([| result[0].DirectoryId |]))
        }

    /// A partial result must never survive a failed or cancelled parent read.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.InterruptedWalk(cancel: bool) =
        use source = new CancellationTokenSource()
        let root = node "abc1" "def1" []

        /// Supply one candidate before the interruption.
        let scan _ _ (visit: DirectoryVersion array -> Task<bool>) =
            task {
                let! _ = visit [| root |]
                return ()
            }

        /// Interrupt the walk after finding a Reference.
        let parents _ =
            if cancel then
                source.Cancel()
                Task.FromResult [||]
            else
                Task.FromException<Guid array>(InvalidOperationException("read failed"))

        /// Return a Reference for the matching root.
        let references _ visit = visit [| { ReferenceDto.Default with DirectoryId = root.DirectoryVersionId } |]

        task {
            try
                let! _ =
                    nestedHashReferences "abc1" "" scan parents references (fun _ _ -> Task.FromResult false) (DirectoryVersionReachabilityWork()) source.Token

                Assert.Fail("The walk returned a partial result.")
            with
            | :? OperationCanceledException when cancel && source.IsCancellationRequested -> ()
            | :? InvalidOperationException as error when not cancel -> Assert.That(error.Message, Is.EqualTo("read failed"))
        }
