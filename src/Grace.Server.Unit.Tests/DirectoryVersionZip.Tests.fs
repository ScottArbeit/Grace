namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.IO.Compression
open System.Threading.Tasks

/// Runs the ZIP producer against in-memory source and publication streams.
[<TestFixture>]
type DirectoryVersionZipTests() =
    /// Builds a file whose stored bytes are its UTF-8 path.
    let file path = FileVersion.CreateWithHashes path (String.replicate 64 "a") (String.replicate 64 "b") "" true (int64 (String.length path))

    /// Rebuilds the root, optionally retaining the child from an earlier publication.
    let build (published: Collections.Generic.Dictionary<Guid, byte []>) (child: Guid) (root: Guid) missing reverse =
        let openFile (source: FileVersion) =
            let path = source.RelativePath

            if path = missing then
                Task.FromResult None
            elif missing = "offline" then
                Task.FromException<Stream option>(IOException("offline"))
            else
                Task.FromResult(Some(new MemoryStream(Text.Encoding.UTF8.GetBytes(path)) :> Stream))

        let openChild id = Task.FromResult(new MemoryStream(published[id]) :> Stream)

        let publish id (stream: Stream) _ =
            task {
                use output = new MemoryStream()
                do! stream.CopyToAsync(output)
                published[id] <- output.ToArray()
            }

        let files prefix =
            let values =
                [
                    file (prefix + "z")
                    file (prefix + "A")
                ]

            if reverse then List.rev values else values

        task {
            if not (published.ContainsKey child) then
                do! DirectoryVersion.buildZip child [] (files "nested/") openChild openFile (publish child)

            do! DirectoryVersion.buildZip root [ child ] (files "") openChild openFile (publish root)
        }

    /// Reads every entry so an empty or truncated archive cannot pass by matching itself.
    let check (bytes: byte []) =
        use input = new MemoryStream(bytes)
        use zip = new ZipArchive(input, ZipArchiveMode.Read)

        Assert.That(
            zip.Entries
            |> Seq.map (fun entry -> entry.FullName)
            |> Seq.toList,
            Is.EqualTo([ "nested/A"; "nested/z"; "A"; "z" ])
        )

        for entry in zip.Entries do
            Assert.That(entry.LastWriteTime.DateTime, Is.EqualTo(DateTime(1980, 1, 1)))
            Assert.That(entry.Comment, Is.EqualTo((file entry.FullName).GetObjectFileName))
            Assert.That(entry.CompressedLength, Is.EqualTo(entry.Length))
            use content = new StreamReader(entry.Open())
            Assert.That(content.ReadToEnd(), Is.EqualTo(entry.FullName))

    /// Covers both a root-only expiry and expiry of the complete tree.
    [<Test>]
    member _.RebuildNestedZip() =
        task {
            let published = Collections.Generic.Dictionary<Guid, byte []>()
            let child, root = Guid.NewGuid(), Guid.NewGuid()
            do! build published child root "" false
            let first = published[root]
            check first
            published.Remove root |> ignore
            do! build published child root "" true
            Assert.That(published[root], Is.EqualTo(first))
            published.Clear()
            do! build published child root "" true
            Assert.That(published[root], Is.EqualTo(first))
        }

    /// Child IDs deliberately disagree with path order. A parent must copy each child in physical order.
    [<Test>]
    member _.RebuildMultipleChildrenInArchiveOrder() =
        task {
            let published = Collections.Generic.Dictionary<Guid, byte []>()

            let ids =
                Array.init 4 (fun _ -> Guid.NewGuid())
                |> Array.sort

            let left, right, parent, root = ids[0], ids[1], ids[2], ids[3]
            let openChild id = Task.FromResult(new MemoryStream(published[id]) :> Stream)
            let openFile (source: FileVersion) = Task.FromResult(Some(new MemoryStream(Text.Encoding.UTF8.GetBytes(source.RelativePath)) :> Stream))

            let build id children files =
                let publish (stream: Stream) _ =
                    task {
                        use output = new MemoryStream()
                        do! stream.CopyToAsync(output)
                        published[id] <- output.ToArray()
                    }

                DirectoryVersion.buildZip id children files openChild openFile publish

            let rebuild children =
                task {
                    do! build left [] [ file "folder/z/item" ]
                    do! build right [] [ file "folder/a/item" ]
                    do! build parent children [ file "folder/b" ]
                    do! build root [ parent ] []
                }

            do! rebuild [ right; left ]
            let first = published[root]
            use input = new MemoryStream(first)
            use zip = new ZipArchive(input, ZipArchiveMode.Read)

            Assert.That(
                zip.Entries
                |> Seq.map (fun entry -> entry.FullName)
                |> Seq.toList,
                Is.EqualTo(
                    [
                        "folder/z/item"
                        "folder/a/item"
                        "folder/b"
                    ]
                )
            )

            published.Remove root |> ignore
            do! build root [ parent ] []
            Assert.That(published[root], Is.EqualTo(first))
            published.Clear()
            do! rebuild [ left; right ]
            Assert.That(published[root], Is.EqualTo(first))
        }

    /// A failed source must never publish its containing ZIP or root. A fresh retry can succeed.
    [<TestCase("z")>]
    [<TestCase("nested/z")>]
    [<TestCase("offline")>]
    member _.FailedSourceRetry(missing: string) =
        task {
            let published = Collections.Generic.Dictionary<Guid, byte []>()
            let child, root = Guid.NewGuid(), Guid.NewGuid()
            let mutable failure = None

            try
                do! build published child root missing true
            with
            | ex -> failure <- Some ex

            Assert.That(published.ContainsKey root, Is.False)
            if missing <> "z" then Assert.That(published.ContainsKey child, Is.False)

            match failure with
            | Some (:? FileNotFoundException) when missing <> "offline" -> ()
            | Some (:? IOException as ex) when missing = "offline" -> Assert.That(ex.Message, Is.EqualTo("offline"))
            | _ -> Assert.Fail("Expected the source failure.")

            do! build published child root "" true
            check published[root]
        }
