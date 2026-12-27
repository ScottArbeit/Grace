namespace DiffSelectors.Tests

open Grace.CLI.Command
open Grace.SDK.Synthetic
open NUnit.Framework
open Spectre.Console
open System
open System.CommandLine.Invocation
open System.IO
open System.Threading

/// Exercises the linked handlers with in-memory working files, Watch status and SDK replies.
[<NonParallelizable>]
module Selectors =
    let private firstHash = String.replicate 64 "a"
    let private secondHash = String.replicate 64 "b"
    let private firstId = Guid.NewGuid()
    let private secondId = Guid.NewGuid()
    let private newestTag = [| "tag"; "--tag"; "v2" |]

    let private twoHashes =
        [|
            "sha"
            "--sha256-hash-1"
            firstHash
            "--sha256-hash-2"
            secondHash
        |]

    let private twoBlake3Hashes =
        [|
            "blake3"
            "--blake3-hash-1"
            firstHash
            "--blake3-hash-2"
            secondHash
        |]

    let private oneId =
        [|
            "directoryid"
            "--directory-version-id-1"
            string firstId
        |]

    let private twoIds =
        [|
            "directoryid"
            "--directory-version-id-1"
            string firstId
            "--directory-version-id-2"
            string secondId
        |]

    /// Dispatches only the action compiled into this test assembly. No Grace entry point is loaded.
    let private runWithOutput json reject (arguments: string array) =
        jsonOutput <- json
        requests.Clear()
        workingTreeAccesses <- 0
        rejectDiff <- reject
        let parsed = Diff.Build.Parse arguments
        Assert.That(parsed.Errors, Is.Empty)
        let action = parsed.CommandResult.Command.Action :?> AsynchronousCommandLineAction
        Assert.That(action.GetType().Assembly, Is.EqualTo(typeof<Request>.Assembly))
        let saved = AnsiConsole.Console
        use output = new StringWriter()

        try
            AnsiConsole.Console <-
                AnsiConsole.Create(
                    AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))
                )

            // The stand-in writes JSON through Spectre. Keep it from wrapping inside an error string.
            AnsiConsole.Profile.Width <- 4096

            let code =
                action
                    .InvokeAsync(parsed, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

            code, output.ToString()
        finally
            AnsiConsole.Console <- saved

    /// Exercise the default human-readable output.
    let private run reject arguments = runWithOutput false reject arguments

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
                Is.EqualTo [| ReadSave
                              UploadFiles
                              UploadDirectories
                              CreateSave rootId
                              ById(recordedRootId, rootId) |],
                output
            )

            let again, unchanged = run false [| "save" |]
            Assert.That(again, Is.Zero, unchanged)

            Assert.That(
                requests.ToArray(),
                Is.EqualTo [| ReadSave
                              ById(rootId, rootId) |]
            )

            Assert.That(unchanged, Does.Contain "No differences found."))

    /// A clean scan needs no new Save.
    [<Test>]
    let ``diff save leaves an unchanged working tree alone`` () =
        withoutWatch false (fun () ->
            let code, output = run false [| "save" |]
            Assert.That(code, Is.Zero, output)

            Assert.That(
                requests.ToArray(),
                Is.EqualTo [| ReadSave
                              ById(recordedRootId, recordedRootId) |]
            )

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

            Assert.That(
                requests.ToArray(),
                Is.EqualTo [| UploadFiles
                              UploadDirectories
                              CreateSave rootId
                              ById(expected, rootId) |]
            )

            Assert.That(output, Does.Contain "Change from-diff.txt"))

    /// Each refusal returns one JSON error and stops before the next operation.
    [<TestCase("lookup", "Save lookup rejected")>]
    [<TestCase("empty", "No matching references were found.")>]
    [<TestCase("save", "Save refused")>]
    [<TestCase("diff", "comparison rejected")>]
    let ``diff save stops at the first failure`` (step: string, message: string) =
        withoutWatch true (fun () ->
            rejectLookup <- step = "lookup"
            if step = "empty" then latestSave <- None
            rejectSave <- step = "save"
            let code, output = runWithOutput true (step = "diff") [| "save" |]
            Assert.That(code, Is.EqualTo(-1), output)
            use document = System.Text.Json.JsonDocument.Parse output

            Assert.That(
                document
                    .RootElement
                    .GetProperty("Error")
                    .GetString(),
                Does.Contain message
            )

            let expected =
                [|
                    ReadSave
                    if step = "save" || step = "diff" then
                        UploadFiles
                        UploadDirectories
                        CreateSave rootId
                    if step = "diff" then ById(recordedRootId, rootId)
                |]

            Assert.That(requests.ToArray(), Is.EqualTo expected))

    /// Reusing a Tag name selects its most recent occurrence, even in JSON output.
    [<Test>]
    let ``JSON selects the newest exact match and returns the server diff`` () =
        let code, output = runWithOutput true false [| "tag"; "--tag"; "v1" |]
        Assert.That(requests.ToArray(), Is.EqualTo [| ById(v1.DirectoryId, rootId) |])
        Assert.That(code, Is.Zero, output)
        use document = System.Text.Json.JsonDocument.Parse output

        Assert.That(
            document
                .RootElement
                .GetProperty("ReturnValue")
                .GetRawText(),
            Does.Contain "from-diff.txt"
        )

    /// A different spelling must return one error without submitting a comparison.
    [<Test>]
    let ``JSON reports a missing case-sensitive Tag`` () =
        let code, output = runWithOutput true false [| "tag"; "--tag"; "V1" |]
        Assert.That(requests, Is.Empty)
        Assert.That(code, Is.EqualTo(-1), output)
        use document = System.Text.Json.JsonDocument.Parse output

        Assert.That(
            document
                .RootElement
                .GetProperty("Error")
                .GetString(),
            Does.Contain "V1"
        )

    /// A success must send precisely one comparison and print the reply from that comparison.
    let private expectDiff arguments (expected: Request) =
        let code, output = run false arguments
        Assert.That(requests.ToArray(), Is.EqualTo [| expected |])
        Assert.That(code, Is.Zero, output)
        Assert.That(output, Does.Contain "Change from-diff.txt")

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
    let ``one SHA-256 hash compares with the current root`` () =
        expectDiff
            [|
                "sha"
                "--sha256-hash-1"
                firstHash
            |]
            (BySha(firstHash, rootHash))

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

            Assert.That(
                requests.ToArray(),
                Is.EqualTo [| UploadFiles
                              UploadDirectories
                              CreateSave rootId
                              ById(firstId, rootId) |],
                output
            )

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

            Assert.That(
                requests.ToArray(),
                Is.EqualTo [| UploadFiles
                              UploadDirectories
                              CreateSave rootId |]
            )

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
