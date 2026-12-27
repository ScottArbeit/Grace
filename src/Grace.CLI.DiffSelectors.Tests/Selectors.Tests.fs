namespace DiffSelectors.Tests

open Grace.CLI.Command
open Grace.SDK.Synthetic
open NUnit.Framework
open Spectre.Console
open System
open System.CommandLine.Invocation
open System.IO
open System.Threading

/// Exercises the linked handlers with a clean Watch root and in-memory SDK replies.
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
    let ``two SHA-256 hashes compare the named versions`` () = expectDiff twoHashes (BySha(firstHash, secondHash))

    /// BLAKE3 has its own SDK operation.
    [<Test>]
    let ``two BLAKE3 hashes compare the named versions`` () = expectDiff twoBlake3Hashes (ByBlake3(firstHash, secondHash))

    /// With one ID, the second ID comes from Watch.
    [<Test>]
    let ``one DirectoryVersion compares with the current root`` () =
        expectDiff
            [|
                "directoryid"
                "--directory-version-id-1"
                string firstId
            |]
            (ById(firstId, rootId))

    /// Supplying both IDs must bypass the default for the second ID.
    [<Test>]
    let ``two DirectoryVersions compare the named versions`` () = expectDiff twoIds (ById(firstId, secondId))

    /// Without Watch, the recorded Branch root is available without uploading or saving.
    [<Test>]
    let ``one DirectoryVersion uses the recorded root when Watch is stopped`` () =
        watchRunning <- false

        try
            expectDiff
                [|
                    "directoryid"
                    "--directory-version-id-1"
                    string firstId
                |]
                (ById(firstId, recordedRootId))
        finally
            watchRunning <- true

    /// Check that a request reached the rejecting stand-in before checking the exit code.
    [<TestCase("tag")>]
    [<TestCase("sha")>]
    [<TestCase("blake3")>]
    [<TestCase("directoryid")>]
    let ``a rejected comparison returns an error`` (verb: string) =
        let arguments, expected =
            match verb with
            | "tag" -> newestTag, ById(v2.DirectoryId, rootId)
            | "directoryid" -> twoIds, ById(firstId, secondId)
            | "sha" -> twoHashes, BySha(firstHash, secondHash)
            | "blake3" -> twoBlake3Hashes, ByBlake3(firstHash, secondHash)
            | _ -> invalidArg "verb" verb

        let code, output = run true arguments
        Assert.That(requests.ToArray(), Is.EqualTo [| expected |])
        Assert.That(code, Is.Not.Zero, output)
        Assert.That(output, Does.Contain "comparison rejected")
