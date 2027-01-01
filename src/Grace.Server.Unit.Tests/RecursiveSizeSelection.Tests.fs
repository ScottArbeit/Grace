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

    /// Check both roots of a shared subtree, overlapping prefixes and a miss.
    [<TestCase("ABC", "", 2)>]
    [<TestCase("", "DEF", 1)>]
    [<TestCase("abc", "def", 1)>]
    [<TestCase("abc", "999", 0)>]
    [<TestCase("000", "", 0)>]
    [<TestCase("3456", "", 1)>]
    member _.SelectMatchingPaths(sha: string, blake: string, hits: int) =
        task {
            let first = node "abc1" "def1" []
            let second = node "abc2" "bbb2" []
            let shared = node "1234" "2345" [ first.DirectoryVersionId; second.DirectoryVersionId ]
            let left = node "3456" "4567" [ shared.DirectoryVersionId ]
            let right = node "5678" "6789" [ shared.DirectoryVersionId ]
            let unrelated = node "7777" "8888" []
            let tree = [| first; second; shared; left; right; unrelated |]
            let visited = List<Guid>()
            let work = DirectoryVersionReachabilityWork()

            /// Supply two pages with a repeated candidate.
            let scan field (prefix: string) (visit: DirectoryVersion array -> Task<bool>) =
                task {
                    for page in [| [| first |]; tree |] do
                        let rows =
                            page
                            |> Array.filter (fun dv ->
                                let hash = if field = "Sha256Hash" then dv.Sha256Hash else dv.Blake3Hash
                                hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

                        let! stop = visit rows
                        Assert.That(stop, Is.False)
                }

            /// Return every parent that contains a requested child.
            let parents (ids: Guid array) =
                visited.AddRange ids

                tree
                |> Array.filter (fun dv -> dv.Directories |> Seq.exists (fun id -> Array.contains id ids))
                |> Array.map _.DirectoryVersionId
                |> Task.FromResult

            /// Only the two roots and the unrelated tree have References.
            let references ids =
                [| left; right; unrelated |]
                |> Array.filter (fun dv -> Array.contains dv.DirectoryVersionId ids)
                |> Array.map (fun dv -> { ReferenceDto.Default with DirectoryId = dv.DirectoryVersionId })
                |> Task.FromResult

            let! result = nestedHashReferences sha blake scan parents references work CancellationToken.None

            let expected =
                if hits = 0 then [||]
                elif sha = "3456" then [| left.DirectoryVersionId |]
                else [| left.DirectoryVersionId; right.DirectoryVersionId |]

            Assert.That(result |> Array.map _.DirectoryId, Is.EquivalentTo(expected))
            Assert.That(visited.Count, Is.EqualTo(if hits = 0 || sha = "3456" then hits else hits + 3))
            Assert.That(visited, Is.Unique)
            Assert.That(work.DirectoryVersionsVisited, Is.EqualTo(visited.Count))
        }

    /// Every Save on one Branch contains the same nested match, including the last partial batch.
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

            /// Return the selected Branch's Saves for the requested roots.
            let references ids =
                referenceReads.Add ids

                owners
                |> Array.filter (fun row -> row.BranchId = branchId && Array.contains row.DirectoryId ids)
                |> Task.FromResult

            let! result = nestedHashReferences "abc" "" scan parents references work CancellationToken.None
            Assert.That(result |> Array.map _.ReferenceId, Is.EquivalentTo(owners |> Array.map _.ReferenceId))
            Assert.That(hashReads, Is.EqualTo(1))
            Assert.That(work.DirectoryVersionsVisited, Is.EqualTo(rootCount + 1))
            let expectedIds = Array.append [| child.DirectoryVersionId |] (roots |> Array.map _.DirectoryVersionId)

            for reads in [ parentReads; referenceReads ] do
                Assert.That(reads.Count, Is.EqualTo(expectedQueries))
                Assert.That(reads |> Seq.collect id |> Seq.toArray, Is.EquivalentTo(expectedIds))

                for batch in reads do
                    Assert.That(batch.Length, Is.InRange(1, 32))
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
        let references _ = Task.FromResult [| { ReferenceDto.Default with DirectoryId = root.DirectoryVersionId } |]

        task {
            try
                let! _ = nestedHashReferences "abc1" "" scan parents references (DirectoryVersionReachabilityWork()) source.Token
                Assert.Fail("The walk returned a partial result.")
            with
            | :? OperationCanceledException when cancel && source.IsCancellationRequested -> ()
            | :? InvalidOperationException as error when not cancel -> Assert.That(error.Message, Is.EqualTo("read failed"))
        }
