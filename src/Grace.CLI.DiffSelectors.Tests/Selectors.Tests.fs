namespace DiffSelectors.Tests

open Grace.CLI.Command
open Grace.SDK.Synthetic
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.CommandLine.Invocation
open System.IO
open System.Threading

/// Exercises the linked handlers with in-memory working files, Watch status and SDK replies.
[<NonParallelizable>]
module Selectors =
    let private command = Grace.CLI.Common.addOutputOptions Diff.Build
    let private firstHash = String.replicate 64 "a"
    let private secondHash = String.replicate 64 "b"
    let private firstId = Guid.NewGuid()
    let private secondId = Guid.NewGuid()
    let private newestTag = [| "tag"; "--tag"; "v2" |]

    let private twoHashes = [| "sha"; "--sha256-hash-1"; firstHash; "--sha256-hash-2"; secondHash |]

    let private twoBlake3Hashes = [| "blake3"; "--blake3-hash-1"; firstHash; "--blake3-hash-2"; secondHash |]

    let private oneId = [| "directoryid"; "--directory-version-id-1"; string firstId |]

    let private twoIds =
        [|
            "directoryid"
            "--directory-version-id-1"
            string firstId
            "--directory-version-id-2"
            string secondId
        |]

    let mutable private pageStore: FileDiffPages.Store option = None

    /// Dispatches only the action compiled into this test assembly. No Grace entry point is loaded.
    let private runWithOutput json reject (arguments: string array) =
        jsonOutput <- json
        requests.Clear()
        tagRequests.Clear()
        fileReads.Clear()
        fileRoutes.Clear()
        downloads.Clear()
        workingTreeAccesses <- 0
        rejectDiff <- reject
        rejectCursor <- reject && Array.contains "--cursor" arguments

        let parsed =
            match pageStore with
            | Some store -> (LocalFileDiff.buildWith store id).Parse arguments[1..]
            | None when arguments[0] = "file" ->
                let store = { FileDiffPages.defaults with ApplicationData = fun () -> Path.Combine(Path.GetTempPath(), "selector-" + string fileRepo) }
                (LocalFileDiff.buildWith store id).Parse arguments[1..]
            | None -> command.Parse arguments

        Assert.That(parsed.Errors, Is.Empty)
        let action = parsed.CommandResult.Command.Action :?> AsynchronousCommandLineAction
        Assert.That(action.GetType().Assembly, Is.EqualTo(typeof<Request>.Assembly))
        let saved = AnsiConsole.Console
        let previous = Console.Out
        use output = new StringWriter()

        try
            Console.SetOut output

            AnsiConsole.Console <-
                AnsiConsole.Create(
                    AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))
                )

            // The stand-in writes JSON through Spectre. Keep it from wrapping inside an error string.
            AnsiConsole.Profile.Width <- 4096

            let code = action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult()

            code, output.ToString()
        finally
            Console.SetOut previous
            AnsiConsole.Console <- saved

    /// A deferred text pair and a binary pair must not open content or hide the ordinary edit.
    [<TestCase(true, false); TestCase(false, true); TestCase(true, true)>]
    let ``mixed Diff preserves file identities and reports deferred lines in both outputs`` oldManifest newManifest =
        task {
            let oldDate = NodaTime.Instant.FromUnixTimeSeconds 1L
            let newDate = NodaTime.Instant.FromUnixTimeSeconds 2L
            let reads = ResizeArray<string>()

            /// Supply a manifest marker without creating or storing any blocks.
            let version path hash date manifest binary =
                let file = FileVersion(RelativePath = path, Sha256Hash = hash, CreatedAt = date, IsBinary = binary)

                if manifest then
                    file.ContentReference <- FileContentReference.FileManifest FileManifest.Default

                file

            /// Record every content request, including unexpected ones.
            let read (file: FileVersion) =
                reads.Add file.RelativePath
                let text = if file.Sha256Hash = firstHash then "timeout 30" else "timeout 60"
                System.Threading.Tasks.Task.FromResult(new MemoryStream(System.Text.Encoding.UTF8.GetBytes text) :> Stream)

            /// Pass the newer DirectoryVersion first to exercise chronological ordering.
            let comparePair path left right binary =
                Grace.Shared.Diff.compareFileVersions
                    read
                    newDate
                    (version path secondHash newDate right binary)
                    oldDate
                    (version path firstHash oldDate left false)

            let! deferred = comparePair "catalog.csv" oldManifest newManifest false
            let! ordinary = comparePair "settings.txt" false false false
            let! binary = comparePair "picture.bin" true false true
            Assert.That(reads, Is.EqualTo([| "settings.txt"; "settings.txt" |]))
            Assert.That((deferred.FileSha1, deferred.CreatedAt1, deferred.FileSha2, deferred.CreatedAt2), Is.EqualTo((firstHash, oldDate, secondHash, newDate)))
            Assert.That(deferred.InlineDiff, Is.Empty)
            Assert.That(deferred.SideBySideOld, Is.Empty)
            Assert.That(deferred.SideBySideNew, Is.Empty)

            try
                comparisonFiles.AddRange [| deferred; ordinary; binary |]
                let code, output = runWithOutput false false newestTag
                Assert.That(code, Is.Zero, output)

                for expected in [ "catalog.csv"; "grace diff file"; "Binary file."; "timeout 30"; "timeout 60" ] do
                    Assert.That(output, Does.Contain expected)

                let status, json = runWithOutput true false newestTag
                Assert.That(status, Is.Zero, json)
                use doc = System.Text.Json.JsonDocument.Parse json
                let files = doc.RootElement.GetProperty("ReturnValue").GetProperty("FileDiffs")

                for i, isBinary, isDeferred in [ 0, false, true; 1, false, false; 2, true, false ] do
                    Assert.That(files[i].GetProperty("IsBinary").GetBoolean(), Is.EqualTo isBinary)
                    Assert.That(files[i].GetProperty("IsLineDiffDeferred").GetBoolean(), Is.EqualTo isDeferred)

                Assert.That(files[1].GetProperty("InlineDiff").GetRawText(), Does.Contain "timeout 60")
            finally
                comparisonFiles.Clear()
        }

    /// Exercise the linked file action against verified and corrupt synthetic cache entries.
    [<Test>]
    let ``file pins both requests and preserves old deletion positions without repairing the cache`` () =
        let args =
            [|
                "file"
                "--path"
                "a.txt"
                "--from-reference-id"
                string v2.ReferenceId
                "--to-reference-id"
                string v1.ReferenceId
                "--from-branch-name"
                "MaIn"
            |]

        cachePath <- Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())
        let cache = new FileStream(cachePath, FileMode.CreateNew, FileAccess.Write)

        use cleanup =
            { new IDisposable with
                member _.Dispose() =
                    cache.Dispose()
                    File.Delete(cachePath)
            }

        cache.Write(fileBytes[v2.ReferenceId])
        cache.Dispose()
        let code, output = runWithOutput false false args
        Assert.That(code, Is.Zero, output)
        Assert.That(output, Does.Contain("Deleted 2: old"))
        Assert.That(output, Does.Contain(string fileBranch))
        Assert.That(fileReads |> Seq.toList, Is.EqualTo([ v2.ReferenceId; v1.ReferenceId; v2.ReferenceId; v1.ReferenceId ]))
        Assert.That(fileRoutes[0], Is.EqualTo(("", "MaIn")))
        Assert.That(fileRoutes[1], Is.EqualTo((string fileBranch, "")))
        Assert.That(downloads |> Seq.toList, Is.EqualTo([ v1.ReferenceId ]))
        Assert.That(workingTreeAccesses, Is.Zero)
        Assert.That(requests, Is.Empty)
        let jsonCode, json = runWithOutput true false args
        Assert.That(jsonCode, Is.Zero, json)
        Assert.That(json, Does.Contain("FromBranchId"))
        Assert.That(json, Does.Contain("DiffPlex"))
        let denied, message = runWithOutput true true args
        Assert.That(denied, Is.Not.Zero)
        Assert.That(message, Does.Not.Contain("old"))
        Assert.That(File.ReadAllBytes(cache.Name), Is.EqualTo(fileBytes[v2.ReferenceId]))

    /// Different bytes must never disappear behind a text comparison.
    [<Test>]
    let ``file distinguishes BOM whitespace and invalid text and realigns a shifted suffix`` () =
        let args =
            [|
                "file"
                "--path"
                "a.txt"
                "--from-reference-id"
                string v2.ReferenceId
                "--to-reference-id"
                string v1.ReferenceId
            |]

        let original = fileBytes[v2.ReferenceId]
        cachePath <- Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())

        try
            for text in [ "\uFEFFsame\nnew"; "  same\r\nnew" ] do
                fileBytes[v2.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes(text)
                let code, output = runWithOutput false false args
                Assert.That(code, Is.Zero, output)
                Assert.That(output, Does.Contain("Bytes differ"))
                Assert.That(output, Does.Not.Contain("No differences"))

            fileBytes[v2.ReferenceId] <- [| 0xffuy |]
            let failed, error = runWithOutput true false args
            Assert.That(failed, Is.Not.Zero)
            Assert.That(error, Does.Contain("decode"))
            fileBytes[v2.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes(String('x', 5000) + "\nsame\nnew")
            let shifted, text = runWithOutput false false args
            Assert.That(shifted, Is.Zero, text)
            Assert.That(text, Does.Contain("= old 2 new 1+0 [LF] same"))
            Assert.That(text, Does.Contain("= old 3 new 2+0 [] new"))
            Assert.That(downloads.Count, Is.EqualTo(2))
        finally
            fileBytes[v2.ReferenceId] <- original

    /// Run both sides through the linked command with isolated bytes.
    let private compareText before after =
        let savedOld, savedNew = fileBytes[v2.ReferenceId], fileBytes[v1.ReferenceId]
        let bytes (s: string) = System.Text.Encoding.UTF8.GetBytes s

        try
            fileBytes[v2.ReferenceId] <- bytes before
            fileBytes[v1.ReferenceId] <- bytes after
            cachePath <- Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())

            let code, output =
                runWithOutput
                    false
                    false
                    [|
                        "file"
                        "--path"
                        "a.txt"
                        "--from-reference-id"
                        string v2.ReferenceId
                        "--to-reference-id"
                        string v1.ReferenceId
                    |]

            Assert.That(code, Is.Zero)
            output
        finally
            fileBytes[v2.ReferenceId] <- savedOld
            fileBytes[v1.ReferenceId] <- savedNew

    /// An identical file should produce a summary even when a line spans two fragments.
    [<Test>]
    let ``identical fragmented text prints a summary without echoing the file`` () =
        let line = "identical line " + String('x', 4096)
        let output = compareText line line
        Assert.That(output, Does.Contain("No differences"))
        Assert.That(output, Does.Not.Contain("identical line"))

    [<Test>]
    let ``inline spacing and deletions preserve both positions across repeated context and gaps`` () =
        let text = compareText "a\nremove\nb\nc\nx = 1\nd\ne\nf\ng\nh\nlast" "a\nb\nc\nx  = 1\nd\ne\nf\ng\nh"

        for expected in
            [
                "Deleted 2: remove"
                "Unchanged old 3 new 2: b"
                "Deleted 5: x = 1"
                "Inserted 4: x  = 1"
                "Unchanged old 10 new 9: h"
                "Deleted 11: last"
            ] do
            Assert.That(text, Does.Contain(expected))

    [<Test>]
    let ``seventeen inserted lines preserve the entire shifted suffix including a long Unicode line`` () =
        let lines = Array.init 50000 (fun i -> $"line {i + 1}")
        lines[123] <- String('x', 4095) + "😀" + String('y', 90000)
        let inserted = Array.init 17 (fun i -> $"extra {i}")
        let before = String.concat "\r\n" lines
        let after = String.concat "\r\n" (Array.concat [ lines[..9]; inserted; lines[10..] ])
        let text = compareText before after
        let rows = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)

        let count (marker: string) =
            rows
            |> Array.filter (fun row -> row.StartsWith(marker, StringComparison.Ordinal))
            |> Array.length

        Assert.That(count "- ", Is.Zero)
        Assert.That(count "+ ", Is.EqualTo(17))
        Assert.That(text, Does.Contain("= old 124 new 141+4095 [] 😀"))
        Assert.That(text, Does.Contain("= old 50000 new 50017+0 [] line 50000"))
        Assert.That(downloads.Count, Is.EqualTo(2))

    [<Test>]
    let ``full tree compares through synthetic configuration in silent and verbose modes`` () =
        try
            fullTree <- true
            quiet <- true
            treeReads.Clear()
            Assert.That(compareText "left" "right", Is.Empty)
            Assert.That(treeReads.Count, Is.EqualTo(2))
            quiet <- false
            diagnostics <- true
            let text = compareText "left" "right"
            Assert.That(text, Does.Contain("FromBranchId"))
            Assert.That(text, Does.Contain("ToBranchId"))
        finally
            fullTree <- false
            quiet <- false
            diagnostics <- false

    /// A profile can be redirected. Grace's own storage components must never redirect writes.
    [<Test>]
    let ``linked application data is allowed but linked Grace storage is refused`` () =
        let root = Directory.CreateTempSubdirectory("diff-link-")

        try
            let target = root.CreateSubdirectory("target")
            let link = Path.Combine(root.FullName, "redirect")

            try
                Directory.CreateSymbolicLink(link, target.FullName) |> ignore
            with :? UnauthorizedAccessException when OperatingSystem.IsWindows() ->
                Assert.Ignore("Creating test symlinks requires Windows Developer Mode or symlink privileges.")

            let parent = Path.Combine(link, "local")
            let store = { FileDiffPages.defaults with ApplicationData = fun () -> parent }
            FileDiffPages.prepare store
            let grace = Path.Combine(parent, "Grace")
            Directory.Move(grace, Path.Combine(parent, "original"))
            Directory.CreateSymbolicLink(grace, Path.Combine(parent, "original")) |> ignore
            let error = Assert.Throws<InvalidOperationException>(fun () -> FileDiffPages.prepare store)
            Assert.That(error.Message, Does.Contain("linked"))
            Assert.That(error.Message, Does.Not.Contain(root.FullName))
        finally
            root.Delete(true)

    /// Cleanup failures must not make nonstored comparisons depend on a writable page store.
    [<Test>]
    let ``only cursors and large JSON require storage before downloading`` () =
        let original = fileBytes[v2.ReferenceId]

        let args =
            [|
                "file"
                "--path"
                "a.txt"
                "--from-reference-id"
                string v2.ReferenceId
                "--to-reference-id"
                string v1.ReferenceId
            |]

        try
            pageStore <- Some { FileDiffPages.defaults with ApplicationData = fun () -> "" }

            for json in [ true; false ] do
                let status, output = runWithOutput json false args
                Assert.That(status, Is.Zero, output)
                Assert.That(output, Does.Contain("old"))

            fileBytes[v2.ReferenceId] <- Array.create 280000 97uy
            Assert.That(fst (runWithOutput false false args), Is.Zero)

            for request in [ args; Array.append args [| "--cursor"; "absent" |] ] do
                let unavailable, diagnostic = runWithOutput true false request
                Assert.That(unavailable, Is.Not.Zero)
                Assert.That(diagnostic, Does.Contain("storage"))
                Assert.That(downloads, Is.Empty)
        finally
            fileBytes[v2.ReferenceId] <- original
            pageStore <- None

    [<Test>]
    let ``temporary pages preserve order verify access and remove only owned results`` () =
        let root = Directory.CreateTempSubdirectory("diff-test-")
        let original = fileBytes[v2.ReferenceId]
        let mutable now = DateTime.UtcNow
        let store = { FileDiffPages.defaults with ApplicationData = (fun () -> root.FullName); Clock = fun () -> now }

        let args =
            [|
                "file"
                "--path"
                "a.txt"
                "--from-reference-id"
                string v2.ReferenceId
                "--to-reference-id"
                string v1.ReferenceId
            |]

        let run cursor =
            let parameters = if cursor = "" then args else Array.append args [| "--cursor"; cursor |]
            runWithOutput true false parameters

        let page cursor =
            let code, json = run cursor
            Assert.That(code, Is.Zero, json)
            Assert.That(System.Text.Encoding.UTF8.GetByteCount json, Is.LessThan(524288))
            use doc = System.Text.Json.JsonDocument.Parse(json)
            doc.RootElement.GetProperty("ReturnValue").GetProperty("Page").Clone()

        let storage = Path.Combine(root.FullName, "Grace", "Temporary", "file-diff-1625")
        let owned () = Directory.GetFiles(storage, "*.gdiff") |> Array.length

        try
            pageStore <- Some store
            FileDiffPages.prepare store
            let unrelated = Path.Combine(storage, "unrelated.gdiff")
            File.WriteAllText(unrelated, "keep")
            let text = String('a', 4095) + "😀" + String('z', 280000)
            fileBytes[v2.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes text
            cachePath <- Path.Combine(root.FullName, "absent")
            let first = page ""
            let cursor = first.GetProperty("NextCursor").GetString()
            Assert.That(owned (), Is.EqualTo(2))
            Assert.That(fst (run (cursor + "x")), Is.Not.Zero)
            let changed = fileBytes[v2.ReferenceId]
            fileBytes[v2.ReferenceId] <- original
            Assert.That(fst (run cursor), Is.Not.Zero)
            Assert.That(downloads, Is.Empty)
            fileBytes[v2.ReferenceId] <- changed
            let retry = Array.append args [| "--cursor"; cursor |]
            let reversed = Array.copy retry
            reversed[4] <- args[6]
            reversed[6] <- args[4]
            Assert.That(fst (runWithOutput true false reversed), Is.Not.Zero)
            Assert.That(downloads, Is.Empty)
            let denied, error = runWithOutput true true retry
            Assert.That(owned (), Is.EqualTo(2))
            Assert.That(downloads, Is.Empty)
            Assert.That(fileReads.Count, Is.EqualTo(1))
            Assert.That(denied, Is.Not.Zero)
            Assert.That(error, Does.Not.Contain("zzzz"))
            let other = System.Text.StringBuilder()
            let restored = System.Text.StringBuilder()
            let mutable current = first
            let mutable finished = false

            while not finished do
                for row in current.GetProperty("Rows").EnumerateArray() do
                    for side, buffer in [ "Old", restored; "New", other ] do
                        let part = row.GetProperty(side)

                        if part.ValueKind <> System.Text.Json.JsonValueKind.Null then
                            buffer.Append(part.GetProperty("Text").GetString()).Append(part.GetProperty("Ending").GetString())
                            |> ignore

                            if side = "Old" then
                                Assert.That(
                                    part.GetProperty("Offset").GetInt64()
                                    + int64 (part.GetProperty("Text").GetString().Length),
                                    Is.EqualTo(int64 restored.Length)
                                )

                finished <- current.GetProperty("Complete").GetBoolean()

                if not finished then
                    current <- page (current.GetProperty("NextCursor").GetString())
                    Assert.That(downloads, Is.Empty)
                    Assert.That(fileReads.Count, Is.EqualTo(2))

            Assert.That(restored.ToString(), Is.EqualTo(text))
            Assert.That(other.ToString(), Is.EqualTo("same\nnew"))
            Assert.That(owned (), Is.EqualTo(1))
            Assert.That(fst (run cursor), Is.Not.Zero)
            let expiry = (page "").GetProperty("NextCursor").GetString()
            now <- now.AddMinutes(25.)
            page expiry |> ignore
            now <- now.AddMinutes(25.)
            page expiry |> ignore
            now <- now.AddMinutes(31.)
            fileBytes[v2.ReferenceId] <- original
            Assert.That(fst (runWithOutput false false args), Is.Zero)
            Assert.That(owned (), Is.EqualTo(1))
            fileBytes[v2.ReferenceId] <- changed
            Assert.That(fst (run expiry), Is.Not.Zero)
            Assert.That(owned (), Is.EqualTo(1))

            for limited in [ { store with PerResult = 4096L }; { store with Aggregate = 4096L } ] do
                pageStore <- Some limited
                Assert.That(fst (run ""), Is.Not.Zero)
                Assert.That(owned (), Is.EqualTo(1))

            pageStore <- Some store

            let common =
                String('x', 4095)
                + "😀"
                + String('y', 90000)
                + "\r\n"
                + String.replicate 50000 "same\n"

            let oldNew = fileBytes[v1.ReferenceId]

            try
                fileBytes[v2.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes(common + "old\nlast")
                fileBytes[v1.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes("insert\n" + common + "new\nlast")
                let result = page ""
                Assert.That(result.GetProperty("Complete").GetBoolean(), Is.True)
                let rows = result.GetProperty("Rows")
                Assert.That(rows.GetArrayLength(), Is.EqualTo(4))
                let range = rows[1].GetProperty("Unchanged")
                Assert.That(range.GetProperty("OldStart").GetInt64(), Is.EqualTo(1L))
                Assert.That(range.GetProperty("NewStart").GetInt64(), Is.EqualTo(2L))
                Assert.That(range.GetProperty("Count").GetInt64(), Is.EqualTo(50001L))
                Assert.That(rows[2].GetProperty("Old").GetProperty("Text").GetString(), Is.EqualTo("old"))
                Assert.That(rows[2].GetProperty("New").GetProperty("Line").GetInt64(), Is.EqualTo(50003L))
                Assert.That(rows[3].GetProperty("Unchanged").GetProperty("OldStart").GetInt64(), Is.EqualTo(50003L))
                let prefix = String('\u0001', 80000)
                fileBytes[v2.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes(prefix + "A")
                fileBytes[v1.ReferenceId] <- System.Text.Encoding.UTF8.GetBytes(prefix + "B")
                let escaped = page ""
                Assert.That(escaped.GetProperty("Complete").GetBoolean(), Is.False)
                let escapedRows = escaped.GetProperty("Rows")
                Assert.That(escapedRows[0].GetProperty("Old").GetProperty("Text").GetString(), Is.EqualTo(prefix.Substring(0, 4096)))
            finally
                fileBytes[v1.ReferenceId] <- oldNew

            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("keep"))
        finally
            fileBytes[v2.ReferenceId] <- original
            pageStore <- None
            root.Delete(true)

    [<Test>]
    let ``concurrent compute and output release the gate and reservations expire on crash`` () =
        let root = Directory.CreateTempSubdirectory("diff-race-")
        let mutable now = DateTime.UtcNow
        let store = { FileDiffPages.defaults with ApplicationData = (fun () -> root.FullName); Clock = (fun () -> now); PerResult = 1024L; Aggregate = 2048L }
        let key = Array.zeroCreate<byte> 32
        let record = System.Text.Encoding.UTF8.GetBytes("[{}]")
        let create () = FileDiffPages.create store key [ record; record ] CancellationToken.None

        try
            let mutable nested = ""

            let slow =
                seq {
                    let contender = System.Threading.Tasks.Task.Run(fun () -> create ())
                    Assert.That(contender.Wait(TimeSpan.FromSeconds 4.), Is.True)
                    nested <- contender.Result
                    // One active reservation and one stored result leave less than 900 bytes.
                    Assert.Throws<InvalidOperationException>(fun () ->
                        FileDiffPages.create store key [ Array.zeroCreate 900 ] CancellationToken.None
                        |> ignore)
                    |> ignore

                    yield record
                    yield record
                }

            let first = FileDiffPages.create store key slow CancellationToken.None
            let read token = FileDiffPages.read store key token (fun _ -> 0)
            Assert.That(FileDiffPages.read store key first (fun _ -> read nested), Is.Zero)

            for _ in 1..57 do
                now <- now.AddMinutes(25.)
                Assert.That(read first, Is.Zero)

            now <- now.AddMinutes(16.)

            Assert.Throws<InvalidOperationException>(fun () -> read first |> ignore)
            |> ignore

            let interrupted =
                seq {
                    yield record
                    failwith "interrupted"
                }

            Assert.Catch(fun () -> FileDiffPages.create store key interrupted CancellationToken.None |> ignore)
            |> ignore

            let completed = create ()
            let storage = Path.Combine(root.FullName, "Grace", "Temporary", "file-diff-1625")
            let file = Path.Combine(storage, completed.Split('.')[0] + ".gdiff")
            let orphan = Path.ChangeExtension(file, "pending")
            File.Move(file, orphan)
            // A producer may die after writing its ownership marker, before the expiry or length.
            do
                use partial = File.OpenWrite orphan
                partial.SetLength(int64 ("GraceFileDiff1625v2".Length + 16))

            FileDiffPages.prepare store
            Assert.That(File.Exists orphan, Is.False)
            use busy = File.Open(Path.Combine(storage, ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            let error = Assert.Throws<InvalidOperationException>(fun () -> FileDiffPages.prepare store)
            Assert.That(error.Message, Does.Contain("busy"))
        finally
            root.Delete(true)

    /// Exercise the default human-readable output.
    let private run reject arguments = runWithOutput false reject arguments

    /// Limit the selected output mode to one invocation, including checks of the filtered working copy guard.
    let private runQuiet mode reject (arguments: string array) =
        let invocation = Array.append arguments [| "--output"; mode |]
        jsonOutput <- false

        if arguments[0] = "directoryid" then
            let singleId = arguments = oneId
            Assert.That(Diff.directoryIdUsesWorkingTree (command.Parse invocation), Is.EqualTo singleId)

        run reject invocation

    /// Restore the original Save and status after each Watch-stopped comparison.
    let private withoutWatch edited compare =
        watchRunning <- false
        editPending <- Some edited

        try
            compare ()
        finally
            watchRunning <- true
            editPending <- None
            rejectLookup <- false
            rejectCapture <- false
            rejectSave <- false
            rejectRead <- false
            latestSave <- Some recordedRootId
            statusRoot <- recordedRootId

    /// An interrupted Rebase must stop Diff before the previous Save lookup or any upload.
    [<TestCase("save", true)>]
    [<TestCase("save", false)>]
    [<TestCase("sha", false)>]
    [<TestCase("directoryid", false)>]
    let ``refused capture leaves the working copy and previous Save alone`` (verb: string, json: bool) =
        withoutWatch true (fun () ->
            rejectCapture <- true

            let arguments =
                match verb with
                | "sha" -> twoHashes[0..2]
                | "directoryid" -> oneId
                | _ -> [| verb |]

            let code, output = runWithOutput json false arguments
            Assert.That(code, Is.EqualTo(-1), output)
            Assert.That(requests, Is.Empty)
            Assert.That(editPending, Is.EqualTo(Some true))

            if json then
                use document = System.Text.Json.JsonDocument.Parse output
                let error = document.RootElement.GetProperty("Error")
                Assert.That(error.GetString(), Is.EqualTo("capture refused"))
            else
                Assert.That(output, Does.Contain "capture refused"))

    /// The first comparison shows the edit, then the new Save becomes the baseline.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``diff save shows the edit once and does not save it twice`` (json: bool) =
        withoutWatch true (fun () ->
            let code, output = runWithOutput json false [| "save" |]
            Assert.That(code, Is.Zero, output)

            use scope = Assert.EnterMultipleScope()
            Assert.That(requests, Does.Contain(ById(recordedRootId, rootId)), output)

            if json then
                use document = System.Text.Json.JsonDocument.Parse output
                let value = document.RootElement.GetProperty("ReturnValue")
                Assert.That(value.GetProperty("HasDifferences").GetBoolean(), Is.True)
                Assert.That(value.GetRawText(), Does.Contain "from-diff.txt")
            else
                Assert.That(output, Does.Contain "Change from-diff.txt")

            Assert.That(
                requests.ToArray(),
                Is.EqualTo
                    [|
                        ReadSave
                        UploadFiles
                        UploadDirectories
                        CreateSave rootId
                        ById(recordedRootId, rootId)
                    |],
                output
            )

            let again, unchanged = run false [| "save" |]
            Assert.That(again, Is.Zero, unchanged)

            Assert.That(requests.ToArray(), Is.EqualTo [| ReadSave; ById(rootId, rootId) |])

            Assert.That(unchanged, Does.Contain "No differences found."))

    /// A clean scan needs no new Save.
    [<Test>]
    let ``diff save leaves an unchanged working tree alone`` () =
        withoutWatch false (fun () ->
            let code, output = run false [| "save" |]
            Assert.That(code, Is.Zero, output)

            Assert.That(requests.ToArray(), Is.EqualTo [| ReadSave; ById(recordedRootId, recordedRootId) |])

            Assert.That(output, Does.Contain "No differences found."))

    /// The other Reference comparisons still use their own roots after saving edits.
    [<TestCase("commit")>]
    [<TestCase("checkpoint")>]
    [<TestCase("promotion")>]
    let ``an implicit Save does not change other Reference comparisons`` (verb: string) =
        withoutWatch true (fun () ->
            let expected =
                match verb with
                | "commit" -> commitId
                | "checkpoint" -> checkpointId
                | "promotion" -> promotionId
                | _ -> invalidArg "verb" verb

            let code, output = run false [| verb |]
            Assert.That(code, Is.Zero, output)

            Assert.That(requests.ToArray(), Is.EqualTo [| UploadFiles; UploadDirectories; CreateSave rootId; ById(expected, rootId) |])

            Assert.That(output, Does.Contain "Change from-diff.txt"))

    /// Each refusal returns one JSON error and stops before the next operation.
    [<TestCase("lookup", "Save lookup rejected")>]
    [<TestCase("empty", "No matching references were found.")>]
    [<TestCase("save", "Save refused")>]
    [<TestCase("diff", "comparison rejected")>]
    let ``diff save stops at the first failure`` (step: string, message: string) =
        withoutWatch true (fun () ->
            rejectLookup <- step = "lookup"

            if step = "empty" then
                latestSave <- None

            rejectSave <- step = "save"
            let code, output = runWithOutput true (step = "diff") [| "save" |]
            Assert.That(code, Is.EqualTo(-1), output)
            use document = System.Text.Json.JsonDocument.Parse output

            Assert.That(document.RootElement.GetProperty("Error").GetString(), Does.Contain message)

            let expected =
                [|
                    ReadSave
                    if step = "save" || step = "diff" then
                        UploadFiles
                        UploadDirectories
                        CreateSave rootId
                    if step = "diff" then
                        ById(recordedRootId, rootId)
                |]

            Assert.That(requests.ToArray(), Is.EqualTo expected))

    /// A newer v1 wins even when the caller supplies the older Tag's spelling V1.
    [<TestCase("v1")>]
    [<TestCase("V1")>]
    let ``JSON selects the newest exact match and returns the server diff`` (name: string) =
        let code, output = runWithOutput true false [| "tag"; "--tag"; name |]
        Assert.That(tagRequests.ToArray(), Is.EqualTo [| (name, 1) |])
        Assert.That(requests.ToArray(), Is.EqualTo [| ById(v1.DirectoryId, rootId) |])
        Assert.That(code, Is.Zero, output)
        use document = System.Text.Json.JsonDocument.Parse output

        Assert.That(document.RootElement.GetProperty("ReturnValue").GetRawText(), Does.Contain "from-diff.txt")

    /// A prefix cannot select a Tag or submit a comparison.
    [<Test>]
    let ``JSON reports a missing Tag for a prefix`` () =
        let code, output = runWithOutput true false [| "tag"; "--tag"; "V" |]
        Assert.That(tagRequests.ToArray(), Is.EqualTo [| ("V", 1) |])
        Assert.That(requests, Is.Empty)
        Assert.That(code, Is.EqualTo(-1), output)
        use document = System.Text.Json.JsonDocument.Parse output

        Assert.That(document.RootElement.GetProperty("Error").GetString(), Does.Contain "No Tag named 'V'")

    /// A success must send precisely one comparison and print the reply from that comparison.
    let private expectDiff arguments (expected: Request) =
        let code, output = run false arguments
        Assert.That(requests.ToArray(), Is.EqualTo [| expected |])
        Assert.That(code, Is.Zero, output)
        Assert.That(output, Does.Contain "Change from-diff.txt")

    /// The renderer receives the Tag envelope once. The stand-in stops before projecting HasDifferences.
    [<TestCase("Minimal", false)>]
    [<TestCase("Minimal", true)>]
    [<TestCase("Silent", false)>]
    [<TestCase("Silent", true)>]
    let ``select keeps Tag results on the JSON path even in quiet modes`` (mode: string, reject: bool) =
        let arguments = [| "tag"; "--tag"; "V1"; "--output"; mode; "--select"; "HasDifferences" |]
        let code, output = run reject arguments
        Assert.That(tagRequests.ToArray(), Is.EqualTo [| ("V1", 1) |])
        Assert.That(requests.ToArray(), Is.EqualTo [| ById(v1.DirectoryId, rootId) |])
        use document = System.Text.Json.JsonDocument.Parse output

        if reject then
            Assert.That(code, Is.EqualTo(-1), output)
            Assert.That(document.RootElement.GetProperty("Error").GetString(), Does.Contain "comparison rejected")
        else
            Assert.That(code, Is.Zero, output)
            let value = document.RootElement.GetProperty("ReturnValue")
            Assert.That(value.GetProperty("HasDifferences").GetBoolean(), Is.True)

    /// A projection must not enable working copy capture or comparisons that plain JSON skips.
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    let ``select preserves JSON behavior for SHA and DirectoryVersion comparisons`` (mode: string) =
        for arguments in [ [| "sha"; "--sha256-hash-1"; firstHash |]; twoHashes; oneId; twoIds ] do
            let baseline = runWithOutput true false arguments
            let expectedRequests = requests.ToArray()
            let expectedAccesses = workingTreeAccesses
            let invocation = Array.append arguments [| "--output"; mode; "--select"; "HasDifferences" |]
            let actual = run false invocation
            Assert.That(actual, Is.EqualTo baseline)
            Assert.That(requests.ToArray(), Is.EqualTo expectedRequests)
            Assert.That(workingTreeAccesses, Is.EqualTo expectedAccesses)

            if arguments = oneId then
                Assert.That(Diff.directoryIdUsesWorkingTree (command.Parse invocation), Is.False)

    /// Both modes must send the selected operands even when the server rejects the request.
    [<TestCase("Minimal", false)>]
    [<TestCase("Minimal", true)>]
    [<TestCase("Silent", false)>]
    [<TestCase("Silent", true)>]
    let ``quiet comparisons preserve selectors and report the server outcome`` (mode: string, reject: bool) =
        let cases =
            [|
                [| "tag"; "--tag"; "V1" |], ById(v1.DirectoryId, rootId)
                [| "sha"; "--sha256-hash-1"; firstHash |], BySha(firstHash, rootHash)
                twoHashes, BySha(firstHash, secondHash)
                twoBlake3Hashes, ByBlake3(firstHash, secondHash)
                oneId, ById(firstId, rootId)
                twoIds, ById(firstId, secondId)
            |]

        for arguments, expected in cases do
            let code, output = runQuiet mode reject arguments
            Assert.That(requests.ToArray(), Is.EqualTo [| expected |], output)
            Assert.That(code <> 0, Is.EqualTo reject, output)

            if arguments[0] = "tag" then
                Assert.That(tagRequests.ToArray(), Is.EqualTo [| ("V1", 1) |])

            if arguments = twoIds || arguments = twoBlake3Hashes then
                Assert.That(workingTreeAccesses, Is.Zero)

            if mode = "Silent" then Assert.That(output, Is.Empty)
            elif reject then Assert.That(output.Trim(), Is.EqualTo "comparison rejected")
            else Assert.That(output, Does.Contain "Change from-diff.txt")

    /// An unknown Tag must not fall back to the newest Tag.
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    let ``quiet comparisons report missing Tags without submitting a diff`` (mode: string) =
        let code, output = runQuiet mode false [| "tag"; "--tag"; "missing" |]
        Assert.That(code, Is.Not.Zero, output)
        Assert.That(tagRequests.ToArray(), Is.EqualTo [| ("missing", 1) |])
        Assert.That(requests, Is.Empty)

        if mode = "Silent" then
            Assert.That(output, Is.Empty)
        else
            Assert.That(output, Does.Contain "No Tag named 'missing'")

    /// A failed capture must not compare against a stale root or print in Silent mode.
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    let ``quiet comparisons stop before saving an unreadable edit`` (mode: string) =
        withoutWatch true (fun () ->
            rejectRead <- true

            for arguments in [ newestTag; [| "sha"; "--sha256-hash-1"; firstHash |]; oneId ] do
                let code, output = runQuiet mode false arguments
                Assert.That(code, Is.Not.Zero, output)
                Assert.That(requests, Is.Empty)
                Assert.That(statusRoot, Is.EqualTo recordedRootId)

                if mode = "Silent" then
                    Assert.That(output, Is.Empty)
                else
                    Assert.That(output, Does.Contain "Unreadable edit"))

    /// A successful comparison with the current root must report that nothing changed.
    [<TestCase("tag")>]
    [<TestCase("sha")>]
    [<TestCase("directoryid")>]
    let ``selecting the current root reports no differences`` (verb: string) =
        let arguments, expected =
            match verb with
            | "tag" -> [| "tag"; "--tag"; "Current" |], ById(rootId, rootId)
            | "sha" -> [| "sha"; "--sha256-hash-1"; rootHash |], BySha(rootHash, rootHash)
            | "directoryid" -> [| "directoryid"; "--directory-version-id-1"; string rootId |], ById(rootId, rootId)
            | _ -> invalidArg "verb" verb

        let code, output = run false arguments
        Assert.That(code, Is.Zero, output)
        Assert.That(requests.ToArray(), Is.EqualTo [| expected |], output)
        Assert.That(output, Does.Contain "No differences found.")
        Assert.That(output, Does.Not.Contain "from-diff.txt")

        if verb = "tag" then
            Assert.That(tagRequests.ToArray(), Is.EqualTo [| ("Current", 1) |])

    /// v2 was created after v1 on the same Branch.
    [<Test>]
    let ``the named Tag supplies the first DirectoryVersion even when a newer Tag exists`` () =
        expectDiff [| "tag"; "--tag"; "v1" |] (ById(v1.DirectoryId, rootId))

    /// The newest Tag is also a valid explicit choice.
    [<Test>]
    let ``the newest Tag can be selected by name`` () = expectDiff newestTag (ById(v2.DirectoryId, rootId))

    /// An unknown name cannot silently select the newest Tag.
    [<Test>]
    let ``a missing Tag reports an error without requesting a diff`` () =
        let code, output = run false [| "tag"; "--tag"; "missing" |]
        use scope = Assert.EnterMultipleScope()
        Assert.That(requests, Is.Empty)
        Assert.That(code, Is.Not.Zero, output)
        Assert.That(output, Does.Contain("tag").IgnoreCase)
        Assert.That(output, Does.Not.Contain "from-diff.txt")

    /// Only an omitted second hash selects the current root.
    [<Test>]
    let ``one SHA-256 hash compares with the current root`` () = expectDiff [| "sha"; "--sha256-hash-1"; firstHash |] (BySha(firstHash, rootHash))

    /// The hashes must stay in the order the caller supplied.
    [<Test>]
    let ``two SHA-256 hashes compare the named versions`` () =
        withoutWatch true (fun () ->
            rejectCapture <- true
            expectDiff twoHashes (BySha(firstHash, secondHash))
            Assert.That(workingTreeAccesses, Is.Zero))

    /// BLAKE3 has its own SDK operation.
    [<Test>]
    let ``two BLAKE3 hashes compare the named versions`` () = expectDiff twoBlake3Hashes (ByBlake3(firstHash, secondHash))

    /// With one ID, the second ID comes from Watch.
    [<Test>]
    let ``one DirectoryVersion compares with the current root`` () = expectDiff oneId (ById(firstId, rootId))

    /// Filtered working copies must refuse commands that can save, while explicit pairs remain read-only.
    [<Test>]
    let ``only a single DirectoryVersion or SHA needs a writable working copy`` () =
        let savedOutput = jsonOutput
        let oneHash = Diff.Build.Parse twoHashes[0..2]
        let bothHashes = Diff.Build.Parse twoHashes

        try
            jsonOutput <- false
            Assert.That(Diff.shaUsesWorkingTree oneHash, Is.True)
            Assert.That(Diff.shaUsesWorkingTree bothHashes, Is.False)
            Assert.That(Diff.directoryIdUsesWorkingTree (Diff.Build.Parse oneId), Is.True)
            Assert.That(Diff.directoryIdUsesWorkingTree (Diff.Build.Parse twoIds), Is.False)
            jsonOutput <- true
            Assert.That(Diff.shaUsesWorkingTree oneHash, Is.False)
            Assert.That(Diff.shaUsesWorkingTree bothHashes, Is.False)
            Assert.That(Diff.directoryIdUsesWorkingTree (Diff.Build.Parse oneId), Is.False)
        finally
            jsonOutput <- savedOutput

    /// An explicit pair must not acquire a lease, resolve a write Branch or inspect pending edits.
    [<Test>]
    let ``two DirectoryVersions compare the named versions`` () =
        withoutWatch true (fun () ->
            expectDiff twoIds (ById(firstId, secondId))
            Assert.That(workingTreeAccesses, Is.Zero)
            Assert.That(editPending, Is.EqualTo(Some true)))

    /// A clean scan can reuse the recorded root without a Save.
    [<Test>]
    let ``one DirectoryVersion reuses the clean root when Watch is stopped`` () =
        withoutWatch false (fun () -> expectDiff oneId (ById(firstId, recordedRootId)))

    /// An edit changes only the second operand. Repeating the comparison needs no further Save.
    [<Test>]
    let ``one DirectoryVersion includes an unsaved edit when Watch is stopped`` () =
        withoutWatch true (fun () ->
            let code, output = run false oneId
            Assert.That(code, Is.Zero, output)

            Assert.That(requests.ToArray(), Is.EqualTo [| UploadFiles; UploadDirectories; CreateSave rootId; ById(firstId, rootId) |], output)

            Assert.That(output, Does.Contain "Change from-diff.txt")
            Assert.That(statusRoot, Is.EqualTo rootId)
            expectDiff oneId (ById(firstId, rootId)))

    /// A failed scan cannot silently omit an edit from a Save or a comparison.
    [<Test>]
    let ``one DirectoryVersion stops before uploading an unreadable edit`` () =
        withoutWatch true (fun () ->
            rejectRead <- true
            let code, output = run false oneId
            Assert.That(code, Is.Not.Zero, output)
            Assert.That(output, Does.Contain "Unreadable edit")
            Assert.That(requests, Is.Empty)
            Assert.That(statusRoot, Is.EqualTo recordedRootId))

    /// A rejected Save cannot leave a comparison against the stale root or advance Grace Status.
    [<Test>]
    let ``one DirectoryVersion stops when the Save fails`` () =
        withoutWatch true (fun () ->
            rejectSave <- true
            let code, output = run false oneId

            Assert.That(requests.ToArray(), Is.EqualTo [| UploadFiles; UploadDirectories; CreateSave rootId |])

            Assert.That(code, Is.Not.Zero, output)
            Assert.That(output, Does.Contain "Save refused")
            Assert.That(statusRoot, Is.EqualTo recordedRootId))

    /// Check that a request reached the rejecting stand-in before checking the exit code.
    [<TestCase("tag")>]
    [<TestCase("sha")>]
    [<TestCase("blake3")>]
    [<TestCase("directoryid")>]
    [<TestCase("single-id")>]
    let ``a rejected comparison returns an error`` (verb: string) =
        let arguments, expected =
            match verb with
            | "tag" -> newestTag, ById(v2.DirectoryId, rootId)
            | "directoryid" -> twoIds, ById(firstId, secondId)
            | "single-id" -> oneId, ById(firstId, rootId)
            | "sha" -> twoHashes, BySha(firstHash, secondHash)
            | "blake3" -> twoBlake3Hashes, ByBlake3(firstHash, secondHash)
            | _ -> invalidArg "verb" verb

        let code, output = run true arguments
        Assert.That(requests.ToArray(), Is.EqualTo [| expected |])
        Assert.That(code, Is.Not.Zero, output)
        Assert.That(output, Does.Contain "comparison rejected")
