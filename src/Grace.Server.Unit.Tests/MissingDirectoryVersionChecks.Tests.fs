namespace Grace.Server.Tests

open Grace.Actors
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open NUnit.Framework
open System

/// Proves the server's traversal check names each DirectoryVersion a recursive traversal declares but does not hold, or
/// holds condemned.
[<Parallelizable(ParallelScope.All)>]
type MissingDirectoryVersionChecksTests() =
    /// Builds one DirectoryVersion state read for traversal tests.
    member private _.Dto(id: DirectoryVersionId, path: string, children: DirectoryVersionId list, condemned: bool) =
        let directoryVersion =
            DirectoryVersion.CreateWithHashes
                id
                Guid.Empty
                Guid.Empty
                Guid.Empty
                (RelativePath path)
                (Sha256Hash "sha256")
                (Blake3Hash "blake3")
                (System.Collections.Generic.List<DirectoryVersionId>(children))
                (System.Collections.Generic.List<FileVersion>())
                0L

        { DirectoryVersionDto.Default with
            DirectoryVersion = directoryVersion
            DeletedAt = if condemned then Some(NodaTime.Instant.FromUnixTimeSeconds 1L) else None
        }

    /// F1: a traversal that lost a grandchild under a present, unchanged parent names the grandchild.
    [<Test>]
    member this.``a traversal missing a grandchild under a present parent names the grandchild``() =
        let rootId, childId, grandchildId, siblingId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let root = this.Dto(rootId, ".", [ childId; siblingId ], false)
        let child = this.Dto(childId, "a", [ grandchildId ], false)
        let sibling = this.Dto(siblingId, "c", [], false)

        Assert.That(MissingDirectoryVersionChecks.inTraversal root.DirectoryVersion [ root; child; sibling ], Is.EqualTo([| grandchildId |]))

    /// A condemned DirectoryVersion in the traversal counts as missing.
    [<Test>]
    member this.``a traversal holding a condemned child names it``() =
        let rootId, childId = Guid.NewGuid(), Guid.NewGuid()
        let root = this.Dto(rootId, ".", [ childId ], false)
        let child = this.Dto(childId, "a", [], true)

        Assert.That(MissingDirectoryVersionChecks.inTraversal root.DirectoryVersion [ root; child ], Is.EqualTo([| childId |]))

    /// A complete traversal names nothing, whether or not it lists the root itself.
    [<Test>]
    member this.``a complete traversal names nothing``() =
        let rootId, childId = Guid.NewGuid(), Guid.NewGuid()
        let root = this.Dto(rootId, ".", [ childId ], false)
        let child = this.Dto(childId, "a", [], false)

        Assert.That(MissingDirectoryVersionChecks.inTraversal root.DirectoryVersion [ root; child ], Is.Empty)
        Assert.That(MissingDirectoryVersionChecks.inTraversal root.DirectoryVersion [ child ], Is.Empty)
