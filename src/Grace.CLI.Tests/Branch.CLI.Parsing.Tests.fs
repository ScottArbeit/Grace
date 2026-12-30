namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Types.Common
open NUnit.Framework
open System

/// Groups branch command parsing coverage for the CLI test project.
[<Parallelizable(ParallelScope.All)>]
module BranchCommandParsingTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private branchId = Guid.NewGuid()
    let private referenceId = Guid.NewGuid()
    let private sha256Hash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
    let private blake3Hash = "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adcd1e8c76d9a8885f16a39f"
    let private shortestHashPrefix = "ab"
    let private shortHashPrefix = "abc1234"
    let private uppercaseSha256Hash = "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855"

    /// Runs the supplied action with ids applied.
    let private withIds (args: string array) =
        Array.append
            args
            [|
                "--owner-id"
                ownerId.ToString()
                "--organization-id"
                organizationId.ToString()
                "--repository-id"
                repositoryId.ToString()
                "--branch-id"
                branchId.ToString()
            |]

    /// Runs the supplied action with repository ids applied.
    let private withRepositoryIds (args: string array) =
        Array.append
            args
            [|
                "--owner-id"
                ownerId.ToString()
                "--organization-id"
                organizationId.ToString()
                "--repository-id"
                repositoryId.ToString()
            |]

    /// Asserts that parses matches the expected contract.
    let private assertParses args =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIds args)
        parseResult.Errors.Count |> should equal 0
        parseResult

    /// Asserts that does not parse matches the expected contract.
    let private assertDoesNotParse args =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIds args)
        Assert.That(parseResult.Errors.Count, Is.GreaterThan(0))
        parseResult

    /// Asserts that repository command parses matches the expected contract.
    let private assertRepositoryCommandParses args =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withRepositoryIds args)
        parseResult.Errors.Count |> should equal 0
        parseResult

    /// Asserts that repository command does not parse matches the expected contract.
    let private assertRepositoryCommandDoesNotParse args =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withRepositoryIds args)
        Assert.That(parseResult.Errors.Count, Is.GreaterThan(0))
        parseResult

    /// Verifies that branch annotate parses v1 options.
    [<Test>]
    let ``branch annotate parses V1 options`` () =
        assertParses [| "branch"
                        "annotate"
                        "--path"
                        "src/App.fs"
                        "--reference-id"
                        referenceId.ToString()
                        "-L"
                        "10,12"
                        "--reference-types"
                        "Commit, Promotion"
                        "--show"
                        "both"
                        "--max-references"
                        "250" |]
        |> ignore

    /// Verifies that branch annotate requires path.
    [<Test>]
    let ``branch annotate requires path`` () =
        assertDoesNotParse [| "branch"
                              "annotate"
                              "--reference-id"
                              referenceId.ToString() |]
        |> ignore

    /// Verifies that branch annotate show accepts v1 human modes.
    [<TestCase("last-changed")>]
    [<TestCase("introduced")>]
    [<TestCase("both")>]
    let ``branch annotate show accepts V1 human modes`` showMode =
        assertParses [| "branch"
                        "annotate"
                        "--path"
                        "src/App.fs"
                        "--show"
                        showMode |]
        |> ignore

    /// Verifies that branch annotate rejects unsupported show mode.
    [<Test>]
    let ``branch annotate rejects unsupported show mode`` () =
        assertDoesNotParse [| "branch"
                              "annotate"
                              "--path"
                              "src/App.fs"
                              "--show"
                              "source" |]
        |> ignore

    /// Verifies that branch create parses implemented visibility and ownership values.
    [<Test>]
    let ``branch create parses visibility and ownership options`` () =
        assertParses [| "branch"
                        "create"
                        "--branch-name"
                        "feature/private-work"
                        "--visibility"
                        "Private"
                        "--ownership"
                        "ContributorOwned" |]
        |> ignore

    /// Verifies that branch create rejects deferred visibility values.
    [<Test>]
    let ``branch create rejects unsupported visibility option`` () =
        assertDoesNotParse [| "branch"
                              "create"
                              "--branch-name"
                              "feature/private-work"
                              "--visibility"
                              "SecurityEmbargoed" |]
        |> ignore

    /// Verifies that branch create rejects unsupported ownership values.
    [<Test>]
    let ``branch create rejects unsupported ownership option`` () =
        assertDoesNotParse [| "branch"
                              "create"
                              "--branch-name"
                              "feature/private-work"
                              "--ownership"
                              "Contributor:alice" |]
        |> ignore

    /// Verifies that branch version locator commands parse display hash modes independently from lookup.
    [<TestCase("switch")>]
    [<TestCase("list-contents")>]
    [<TestCase("get-recursive-size")>]
    let ``branch version locator commands parse display hash modes independently from lookup`` commandName =
        let parseResult =
            assertParses [| "branch"
                            commandName
                            "--blake3-hash"
                            blake3Hash
                            "--full-hashes"
                            "--show-sha256"
                            "--output"
                            "Json" |]

        Common.HashOptions.getSha256CompatibilityHashPrefix parseResult
        |> should equal String.Empty

        Common.HashOptions.getBlake3HashPrefix parseResult
        |> should equal blake3Hash

        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult
        displayMode.FullHashes |> should equal true
        displayMode.ShowSha256 |> should equal true

        displayMode.UsedDeprecatedFullSha
        |> should equal false

    /// Verifies that branch version locator commands bind deprecated full sha as compatibility display mode.
    [<Test>]
    let ``branch version locator commands bind deprecated full sha as compatibility display mode`` () =
        let parseResult =
            assertParses [| "branch"
                            "list-contents"
                            "--sha256-hash"
                            sha256Hash
                            "--full-sha" |]

        Common.HashOptions.getSha256CompatibilityHashPrefix parseResult
        |> should equal sha256Hash

        Common.HashOptions.getBlake3HashPrefix parseResult
        |> should equal String.Empty

        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult
        displayMode.FullHashes |> should equal true
        displayMode.ShowSha256 |> should equal true

        displayMode.UsedDeprecatedFullSha
        |> should equal true

    /// Verifies that branch version hash lookup accepts shortest prefix and exact full hash with normalization.
    [<Test>]
    let ``branch version hash lookup accepts shortest prefix and exact full hash with normalization`` () =
        let prefixResult =
            assertParses [| "branch"
                            "switch"
                            "--blake3-hash"
                            shortestHashPrefix |]

        Common.HashOptions.getSha256CompatibilityHashPrefix prefixResult
        |> should equal String.Empty

        Common.HashOptions.getBlake3HashPrefix prefixResult
        |> should equal shortestHashPrefix

        let fullResult =
            assertParses [| "branch"
                            "switch"
                            "--sha256-hash"
                            uppercaseSha256Hash |]

        Common.HashOptions.getSha256CompatibilityHashPrefix fullResult
        |> should equal sha256Hash

        Common.HashOptions.getBlake3HashPrefix fullResult
        |> should equal String.Empty

    /// Verifies that branch version hash lookup accepts server valid short prefixes.
    [<TestCase("--sha256-hash", "ab", TestName = "branch version hash accepts 2-character SHA-256 prefix")>]
    [<TestCase("--sha256-hash", "abc1234", TestName = "branch version hash accepts 7-character SHA-256 prefix")>]
    [<TestCase("--blake3-hash", "ab", TestName = "branch version hash accepts 2-character BLAKE3 prefix")>]
    [<TestCase("--blake3-hash", "abc1234", TestName = "branch version hash accepts 7-character BLAKE3 prefix")>]
    let ``branch version hash lookup accepts server-valid short prefixes`` optionName value =
        assertParses [| "branch"
                        "switch"
                        optionName
                        value |]
        |> ignore

    /// Verifies that branch version hash lookup rejects malformed values.
    [<TestCase("--sha256-hash", "a", TestName = "branch version hash rejects too short SHA-256 prefix")>]
    [<TestCase("--sha256-hash", "not-a-hex-hash", TestName = "branch version hash rejects malformed SHA-256 prefix")>]
    [<TestCase("--blake3-hash", "a", TestName = "branch version hash rejects too short BLAKE3 prefix")>]
    [<TestCase("--blake3-hash", "xyz12345", TestName = "branch version hash rejects malformed BLAKE3 prefix")>]
    let ``branch version hash lookup rejects malformed values`` optionName value =
        assertDoesNotParse [| "branch"
                              "switch"
                              optionName
                              value |]
        |> ignore

    /// Verifies that branch version hash lookup rejects overlong values.
    [<Test>]
    let ``branch version hash lookup rejects overlong values`` () =
        assertDoesNotParse [| "branch"
                              "switch"
                              "--blake3-hash"
                              String.replicate 65 "a" |]
        |> ignore

    /// Verifies that branch version hash lookup rejects generic hash option.
    [<Test>]
    let ``branch version hash lookup rejects generic hash option`` () =
        assertDoesNotParse [| "branch"
                              "switch"
                              "--hash"
                              sha256Hash |]
        |> ignore

    /// Verifies that branch assign parses blake3 hash option.
    [<Test>]
    let ``branch assign parses BLAKE3 hash option`` () =
        assertParses [| "branch"
                        "assign"
                        "--blake3-hash"
                        blake3Hash |]
        |> ignore

    /// Checks the request sent to the SDK, including the empty default when the caller omits the message.
    [<TestCase("-m", "Release 5")>]
    [<TestCase("--message", "Ready for review")>]
    [<TestCase("", "")>]
    let ``branch assign includes the optional message in the request`` (option: string) (message: string) =
        let parseResult =
            assertParses [| "branch"
                            "assign"
                            "--blake3-hash"
                            blake3Hash
                            "--reference-id"
                            referenceId.ToString()
                            if option <> "" then
                                option
                                message |]

        match Branch.buildAssignParameters parseResult with
        | Error error -> Assert.Fail(error.Error)
        | Ok parameters ->
            parameters.ReferenceId |> should equal referenceId
            parameters.Blake3Hash |> should equal blake3Hash
            parameters.Message |> should equal message

    /// Checks that a SHA-256 hash alone selects the version when Assign has no message.
    [<Test>]
    let ``branch assign keeps the SHA-256 hash and sends empty text without a message`` () =
        let parseResult = assertParses [| "branch"; "assign"; "--sha256-hash"; sha256Hash |]

        match Branch.buildAssignParameters parseResult with
        | Error error -> Assert.Fail(error.Error)
        | Ok parameters ->
            parameters.Sha256Hash |> should equal sha256Hash
            parameters.Blake3Hash |> should equal String.Empty
            parameters.DirectoryVersionId |> should equal Guid.Empty
            parameters.Message |> should equal String.Empty

    /// Parses one Branch command with a message, without running the command.
    let private parseWithMessage commandName message =
        assertParses [| "branch"
                        commandName
                        "--message"
                        message
                        "--correlation-id"
                        "message-validation" |]

    /// Asserts that validation refuses the parsed message with the expected text.
    let private assertMessageRefused expected parseResult =
        match Branch.CommonValidations parseResult with
        | Ok _ -> Assert.Fail("Expected validation to refuse the message.")
        | Error error -> error.Error |> should equal expected

    /// Asserts that validation accepts the parsed message.
    let private assertMessageAccepted parseResult =
        match Branch.CommonValidations parseResult with
        | Ok _ -> ()
        | Error error -> Assert.Fail(error.Error)

    /// Verifies that commands with an optional message pass validation when it is left out.
    [<TestCase("save")>]
    [<TestCase("checkpoint")>]
    [<TestCase("assign")>]
    let ``branch commands with an optional message accept leaving it out`` commandName =
        assertParses [| "branch"; commandName |]
        |> assertMessageAccepted

    /// Verifies that promote refuses to run without a message.
    [<Test>]
    let ``branch promote refuses to run without a message`` () =
        let parseResult =
            assertParses [| "branch"
                            "promote"
                            "--correlation-id"
                            "message-validation" |]

        match Branch.requireMessage parseResult with
        | Ok _ -> Assert.Fail("Expected promote to refuse a missing message.")
        | Error error ->
            error.Error
            |> should equal "A message is required for this reference."

    /// Verifies that promote runs with a message.
    [<Test>]
    let ``branch promote accepts a supplied message`` () =
        match Branch.requireMessage (parseWithMessage "promote" "Release 5") with
        | Ok _ -> ()
        | Error error -> Assert.Fail(error.Error)

    /// Verifies that promote's schema and examples can be requested without a message.
    [<TestCase("--schema")>]
    [<TestCase("--examples")>]
    let ``branch promote introspection parses without a message`` introspectionOption =
        assertParses [| "branch"
                        "promote"
                        introspectionOption |]
        |> ignore

    /// Verifies that commands requiring a message stop at the parser when it is left out.
    [<TestCase("commit")>]
    [<TestCase("tag")>]
    [<TestCase("create-external")>]
    let ``branch commands that require a message refuse leaving it out`` commandName =
        let parseResult =
            assertDoesNotParse [| "branch"
                                  commandName |]

        parseResult.Errors
        |> Seq.map (fun error -> error.Message)
        |> should contain "Option '--message' is required."

    /// Verifies that a message supplied as blank text is refused, even where the message is optional.
    [<Test>]
    let ``branch commands refuse a message supplied as blank text``
        ([<Values("save", "checkpoint", "assign", "promote", "commit", "tag", "create-external")>] commandName: string)
        ([<Values("", "   ")>] message: string)
        =
        parseWithMessage commandName message
        |> assertMessageRefused "A message is required for this reference."

    /// Verifies the 2048-character limit, which doesn't count surrounding whitespace.
    [<TestCase("save")>]
    [<TestCase("checkpoint")>]
    [<TestCase("assign")>]
    [<TestCase("promote")>]
    [<TestCase("commit")>]
    [<TestCase("tag")>]
    [<TestCase("create-external")>]
    let ``branch commands accept 2048 message characters and refuse 2049`` commandName =
        let longest = String('a', 2048)

        parseWithMessage commandName longest
        |> assertMessageAccepted

        parseWithMessage commandName $"  {longest}  "
        |> assertMessageAccepted

        parseWithMessage commandName $"{longest}a"
        |> assertMessageRefused "The provided string is longer than allowed."

    /// Verifies that a message left out stays empty and that supplied text is still cleaned.
    [<TestCase("", "")>]
    [<TestCase("  first line  \r\nsecond line  ", "first line\nsecond line")>]
    let ``branch message cleaning returns the text to store`` (message: string) (expected: string) =
        match Branch.validateAndCleanMessage message "message-validation" with
        | Ok cleaned -> cleaned |> should equal expected
        | Error error -> Assert.Fail(error.Error)

    /// Verifies that message cleaning still refuses control characters.
    [<Test>]
    let ``branch message cleaning refuses control characters`` () =
        match Branch.validateAndCleanMessage "first\u0001second" "message-validation" with
        | Ok _ -> Assert.Fail("Expected the control character to be refused.")
        | Error error ->
            error.Error
            |> should equal "Message contains disallowed control characters."

    /// Verifies every public Branch Reference producer accepts and preserves an explicit retry identity.
    [<Test>]
    let ``branch reference producers preserve explicit reference identity`` () =
        let producerArguments =
            [|
                [|
                    "branch"
                    "create"
                    "--branch-name"
                    "stable-reference"
                |]
                [| "branch"; "assign" |]
                [| "branch"; "promote" |]
                [|
                    "branch"
                    "commit"
                    "--message"
                    "commit"
                |]
                [| "branch"; "checkpoint" |]
                [| "branch"; "save" |]
                [|
                    "branch"
                    "tag"
                    "--message"
                    "tag"
                |]
                [|
                    "branch"
                    "create-external"
                    "--message"
                    "external"
                |]
                [| "branch"; "rebase" |]
            |]

        for producerArgs in producerArguments do
            let parseResult =
                Array.append
                    producerArgs
                    [|
                        "--reference-id"
                        referenceId.ToString()
                    |]
                |> assertParses

            parseResult.GetValue<Guid>("--reference-id")
            |> should equal referenceId

    /// Verifies the branch command allocates a non-empty identity when callers omit the retry option.
    [<Test>]
    let ``branch reference producer helper allocates non-empty identity by default`` () =
        let branchParseResult = assertParses [| "branch"; "save" |]

        Branch.getOrCreateReferenceId branchParseResult
        |> should not' (equal Guid.Empty)

    /// Verifies that branch switch keeps branch name precedence options available beside blake3 locator.
    [<Test>]
    let ``branch switch keeps branch name precedence options available beside BLAKE3 locator`` () =
        assertParses [| "branch"
                        "switch"
                        "--to-branch-name"
                        "af1349b9"
                        "--blake3-hash"
                        blake3Hash |]
        |> ignore

    /// Verifies that branch switch preserves sha 256 and blake3 locator evidence.
    [<Test>]
    let ``branch switch preserves SHA-256 and BLAKE3 locator evidence`` () =
        let parseResult =
            assertParses [| "branch"
                            "switch"
                            "--sha256-hash"
                            sha256Hash
                            "--blake3-hash"
                            blake3Hash |]

        parseResult.GetValue<string>("--sha256-hash")
        |> should equal sha256Hash

        parseResult.GetValue<string>("--blake3-hash")
        |> should equal blake3Hash

        Branch.switchHashLocatorEvidence sha256Hash blake3Hash
        |> should equal (sha256Hash, blake3Hash)

        Common.HashOptions.getSha256CompatibilityHashPrefix parseResult
        |> should equal sha256Hash

        Common.HashOptions.getBlake3HashPrefix parseResult
        |> should equal blake3Hash

    /// Verifies that branch switch hash locator evidence supports single hash forms.
    [<Test>]
    let ``branch switch hash locator evidence supports single-hash forms`` () =
        Branch.switchHashLocatorEvidence sha256Hash String.Empty
        |> should equal (sha256Hash, String.Empty)

        Branch.switchHashLocatorEvidence String.Empty blake3Hash
        |> should equal (String.Empty, blake3Hash)

    /// Verifies that only one unambiguous hash selector enters the DirectoryVersion tracer.
    [<TestCase(true, false, false, false, true)>]
    [<TestCase(false, true, false, false, true)>]
    [<TestCase(true, false, true, false, false)>]
    [<TestCase(true, false, false, true, false)>]
    [<TestCase(true, true, false, false, false)>]
    let ``branch switch isolates hash-only tracer routing`` hasSha256 hasBlake3 hasBranch hasReference expected =
        let sha256 = if hasSha256 then sha256Hash else String.Empty
        let blake3 = if hasBlake3 then blake3Hash else String.Empty

        Branch.classifyHashSelectedSwitch sha256 blake3 hasBranch hasReference
        |> Result.map id
        |> Result.defaultValue false
        |> should equal expected

    /// Verifies lease-wait cancellation projects truthfully through the public human and JSON outcome fields.
    [<Test>]
    let ``branch hash switch projects cancellation as Rejected with nonzero exit`` () =
        let failure =
            WorkingDirectoryUpdateContracts.Failure.create "The operation was canceled."
            |> Result.defaultWith invalidOp

        Branch.projectHashSwitchOutcome (WorkingDirectoryUpdateContracts.Outcome.Rejected failure)
        |> should equal ("Rejected", "The operation was canceled.", -1)

    /// Verifies that branch switch conflict comparison includes blake3 when both files have it.
    [<Test>]
    let ``branch switch conflict comparison includes BLAKE3 when both files have it`` () =
        let sharedSha256 = Sha256Hash "same-sha256"

        let first =
            LocalFileVersion.CreateWithHashes
                (RelativePath "src/conflict.txt")
                sharedSha256
                (Blake3Hash(String.replicate 64 "a"))
                false
                12L
                (NodaTime.Instant.FromUtc(2026, 6, 22, 12, 0))
                true
                DateTime.UtcNow

        let second =
            LocalFileVersion.CreateWithHashes
                (RelativePath "src/conflict.txt")
                sharedSha256
                (Blake3Hash(String.replicate 64 "b"))
                false
                12L
                (NodaTime.Instant.FromUtc(2026, 6, 22, 12, 1))
                true
                DateTime.UtcNow

        let matching =
            LocalFileVersion.CreateWithHashes
                (RelativePath "src/conflict.txt")
                sharedSha256
                (Blake3Hash(String.replicate 64 "a"))
                false
                12L
                (NodaTime.Instant.FromUtc(2026, 6, 22, 12, 2))
                true
                DateTime.UtcNow

        Branch.fileContentHashesMatch first second
        |> should equal false

        Branch.fileContentHashesMatch first matching
        |> should equal true

    /// Verifies that diff hash commands parse validated sha 256 and blake3 prefixes.
    [<Test>]
    let ``diff hash commands parse validated SHA-256 and BLAKE3 prefixes`` () =
        assertRepositoryCommandParses [| "diff"
                                         "sha"
                                         "--sha256-hash-1"
                                         shortHashPrefix
                                         "--sha256-hash-2"
                                         sha256Hash |]
        |> ignore

        assertRepositoryCommandParses [| "diff"
                                         "blake3"
                                         "--blake3-hash-1"
                                         shortHashPrefix
                                         "--blake3-hash-2"
                                         blake3Hash |]
        |> ignore

    /// Verifies that diff hash commands reject malformed blake3 prefixes during parse.
    [<Test>]
    let ``diff hash commands reject malformed BLAKE3 prefixes during parse`` () =
        assertRepositoryCommandDoesNotParse [| "diff"
                                               "blake3"
                                               "--blake3-hash-1"
                                               "not-blake3"
                                               "--blake3-hash-2"
                                               blake3Hash |]
        |> ignore

    /// Verifies that directory version zip command rejects malformed sha 256 prefix during parse.
    [<Test>]
    let ``directory version zip command rejects malformed SHA-256 prefix during parse`` () =
        assertRepositoryCommandDoesNotParse [| "directory-version"
                                               "get-zip-file"
                                               "--directory-version-id"
                                               Guid.NewGuid().ToString()
                                               "--sha256-hash"
                                               "not-sha" |]
        |> ignore

    /// Verifies that forbidden branch annotate v1 options are unavailable.
    [<Test>]
    let ``forbidden branch annotate V1 options are unavailable`` () =
        for forbiddenOption in
            [|
                "--current-branch-only"
                "--ignore-whitespace"
                "--no-save"
                "--force-save"
            |] do
            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    withIds [| "branch"
                               "annotate"
                               "--path"
                               "src/App.fs"
                               forbiddenOption |]
                )

            Assert.That(parseResult.Errors.Count, Is.GreaterThan(0), forbiddenOption)
