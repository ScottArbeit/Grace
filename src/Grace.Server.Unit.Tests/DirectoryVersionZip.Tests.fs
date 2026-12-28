namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.IO.Compression
open System.Threading
open System.Threading.Tasks

/// Runs the ZIP producer against in-memory source and publication streams.
[<TestFixture>]
type DirectoryVersionZipTests() =
    /// Builds a file whose stored bytes are its UTF-8 path.
    let file path = FileVersion.CreateWithHashes path (String.replicate 64 "a") (String.replicate 64 "b") "" true (int64 (String.length path))

    /// Reads every source before its turn, so these builds take their bytes from the read-ahead path.
    let readAll openChild openFile source (_: CancellationToken) =
        task {
            match source with
            | Choice1Of2 child ->
                let! stream = openChild child
                return Some stream
            | Choice2Of2 file -> return! openFile file
        }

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
                do! DirectoryVersion.buildZip child [] (files "nested/") (readAll openChild openFile) openChild openFile (publish child)

            do! DirectoryVersion.buildZip root [ child ] (files "") (readAll openChild openFile) openChild openFile (publish root)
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

                DirectoryVersion.buildZip id children files (readAll openChild openFile) openChild openFile publish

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

    /// Later reads finish first and the middle one was not held. Entries must still follow path order.
    [<Test>]
    member _.ReadsOverlapAndKeepOrder() =
        task {
            let content (source: FileVersion) = new MemoryStream(Text.Encoding.UTF8.GetBytes source.RelativePath) :> Stream
            let first = TaskCompletionSource<Stream option>()

            // The first file only arrives once the last one was asked for, so one-at-a-time reading never finishes.
            let readAhead source _ =
                match source with
                | Choice2Of2 (source: FileVersion) when source.RelativePath = "a" -> first.Task
                | Choice2Of2 source when source.RelativePath = "b" -> Task.FromResult None
                | Choice2Of2 source ->
                    first.TrySetResult(Some(content (file "a")))
                    |> ignore

                    Task.FromResult(Some(content source))
                | Choice1Of2 _ -> failwith "unexpected child"

            let mutable published = Array.empty

            let publish (stream: Stream) _ =
                task {
                    use output = new MemoryStream()
                    do! stream.CopyToAsync output
                    published <- output.ToArray()
                }

            let openFile source = Task.FromResult(Some(content source))

            let build =
                DirectoryVersion.buildZip (Guid.NewGuid()) [] [ file "c"; file "a"; file "b" ] readAhead (fun _ -> failwith "unexpected child") openFile publish

            do! build.WaitAsync(TimeSpan.FromSeconds 30.0)
            use zip = new ZipArchive(new MemoryStream(published), ZipArchiveMode.Read)

            let entries =
                [
                    for entry in zip.Entries do
                        use reader = new StreamReader(entry.Open())
                        entry.FullName, reader.ReadToEnd()
                ]

            Assert.That(entries, Is.EqualTo([ "a", "a"; "b", "b"; "c", "c" ]))
        }

    /// One failed read must stop the build, publish nothing, and give back what other reads hold or are still fetching.
    [<Test>]
    member _.FailedReadAheadReleasesOtherReads() =
        task {
            let mutable opened = 0
            let mutable closed = 0

            let held () =
                Interlocked.Increment &opened |> ignore

                { new MemoryStream([| 1uy |]) with
                    override _.Dispose(disposing) =
                        Interlocked.Increment &closed |> ignore
                        base.Dispose disposing
                }
                :> Stream

            let readAhead source (token: CancellationToken) =
                task {
                    match source with
                    | Choice2Of2 (source: FileVersion) when source.RelativePath = "b" -> return raise (IOException "offline")
                    | Choice2Of2 source when source.RelativePath = "d" ->
                        do! Task.Delay(Timeout.Infinite, token)
                        return None
                    | _ -> return Some(held ())
                }

            let mutable failure = null

            let build =
                DirectoryVersion.buildZip
                    (Guid.NewGuid())
                    []
                    [
                        file "a"
                        file "b"
                        file "c"
                        file "d"
                    ]
                    readAhead
                    (fun _ -> failwith "unexpected child")
                    (fun _ -> failwith "unexpected open")
                    (fun _ _ -> failwith "unexpected publish")

            try
                do! build.WaitAsync(TimeSpan.FromSeconds 30.0)
            with
            | ex -> failure <- ex.Message

            Assert.That(failure, Is.EqualTo "offline")
            Assert.That(opened, Is.EqualTo 2)
            Assert.That(closed, Is.EqualTo opened)
        }
