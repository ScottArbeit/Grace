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
