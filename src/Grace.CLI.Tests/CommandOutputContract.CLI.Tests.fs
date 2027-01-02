namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.CommandOutputContract
open Grace.Shared
open Grace.Types.Common
open NUnit.Framework
open System
open System.CommandLine
open System.IO
open System.Text.Json

/// Groups command output contract registry coverage for the CLI test project.
[<TestFixture>]
[<NonParallelizable>]
module CommandOutputContractRegistryTests =

    let private placeholderGuid = "11111111-1111-1111-1111-111111111111"

    /// Builds an option placeholder token used when auditing command help output.
    let private optionPlaceholder optionName =
        match optionName with
        | "--after" -> "+15m"
        | "--allows-large-files"
        | "--anonymous-access"
        | "--enabled"
        | "--record-saves" -> "true"
        | "--branch-name"
        | "--display-name"
        | "--name"
        | "--new-name"
        | "--organization-name"
        | "--owner-name"
        | "--repository-name" -> "example"
        | "--candidate" -> "candidate-1"
        | "--checkpoint-days"
        | "--diff-cache-days"
        | "--directory-version-cache-days"
        | "--logical-delete-days"
        | "--save-days" -> "30"
        | "--blake3-hash"
        | "--blake3-hash-1"
        | "--blake3-hash-2"
        | "--sha256-hash"
        | "--sha256-hash-1"
        | "--sha256-hash-2" -> "abcd1234"
        | "--claim" -> "user:user-1"
        | "--conflict-resolution-policy" -> "NoConflicts"
        | "--default-server-api-version" -> "Latest"
        | "--delete-reason"
        | "--description"
        | "--message"
        | "--reason"
        | "--required-responder"
        | "--text"
        | "--title" -> "example text"
        | "--dir-perm" -> "Read"
        | "--event" -> "promotion-set.applied"
        | "--expected-version" -> placeholderGuid
        | "--fire-at" -> "2026-01-01T00:00:00Z"
        | "--format" -> "json"
        | "--gate" -> "build"
        | "--operation" -> "RepositoryRead"
        | "--organization-type"
        | "--owner-type"
        | "--visibility" -> "Public"
        | "--output-file" -> "output.json"
        | "--path" -> "src"
        | "--principal-id" -> "user-1"
        | "--principal-type" -> "User"
        | "--promotion-mode" -> "IndividualOnly"
        | "--resource"
        | "--scope" -> "repository"
        | "--role" -> "RepositoryReader"
        | "--search-visibility" -> "Visible"
        | "--status" -> "Active"
        | "--steps-computation-attempt" -> "1"
        | "--type" -> "summary"
        | "--url" -> "https://example.test/webhook"
        | name when name.EndsWith("-file", StringComparison.OrdinalIgnoreCase) -> "input.txt"
        | name when name.EndsWith("-id", StringComparison.OrdinalIgnoreCase) -> placeholderGuid
        | name when name.EndsWith("-type", StringComparison.OrdinalIgnoreCase) -> "Maintenance"
        | _ -> "example"

    /// Builds an argument placeholder token used when auditing command help output.
    let private argumentPlaceholder argumentName =
        match argumentName with
        | "action" -> "read"
        | "resource" -> "repo"
        | "query" -> "example"
        | name when name.Contains("number", StringComparison.OrdinalIgnoreCase) -> "123"
        | name when name.Contains("work", StringComparison.OrdinalIgnoreCase) -> "123"
        | name when name.Contains("file", StringComparison.OrdinalIgnoreCase) -> "input.txt"
        | name when name.Contains("id", StringComparison.OrdinalIgnoreCase) -> placeholderGuid
        | _ -> "example"

    /// Finds command used by the test scenario.
    let private findCommand (commandPath: string list) =
        /// Tracks current changes so this scenario can assert the resulting side effect explicitly.
        let mutable current: Command = GraceCommand.fullRootCommand.Value :> Command

        for commandName in commandPath do
            current <-
                current.Subcommands
                |> Seq.find (fun subcommand ->
                    subcommand.Name.Equals(commandName, StringComparison.Ordinal)
                    || subcommand.Aliases.Contains(commandName))

        current

    /// Builds audit placeholder args test data used to exercise CLI command Output Contract behavior.
    let private auditPlaceholderArgs (entry: CommandContractEntry) =
        let command = findCommand entry.Identity.CommandPath

        [|
            for option in command.Options do
                if option.Required then
                    yield option.Name
                    yield optionPlaceholder option.Name

            for argument in command.Arguments do
                yield argumentPlaceholder argument.Name
        |]

    /// Builds audit parse args test data used to exercise CLI command Output Contract behavior.
    let private auditParseArgs (entry: CommandContractEntry) =
        let commandPath = entry.Identity.CommandPath |> List.toArray

        [|
            yield "--output"
            yield "Json"
            yield! commandPath
            yield! auditPlaceholderArgs entry
        |]

    /// Captures stdout produced by the action.
    let private captureStdout action =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            let exitCode = action ()
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)

    /// Parses json document for test assertions.
    let private parseJsonDocument (output: string) =
        output.TrimStart().StartsWith("{", StringComparison.Ordinal)
        |> should equal true

        JsonDocument.Parse(output)

    /// Asserts that one json object stdout matches the expected contract.
    let private assertOneJsonObjectStdout (output: string) =
        let ansiCsiPrefix = string (char 0x1B) + "["

        output.Contains(ansiCsiPrefix, StringComparison.Ordinal) |> should equal false

        output |> should not' (contain "[red]")
        output |> should not' (contain "Elapsed:")

        output |> should not' (contain "Exception in isOutputFormat")

        use document = parseJsonDocument output

        document.RootElement.ValueKind |> should equal JsonValueKind.Object

    /// Captures the introspection response in process without reading user configuration or writing history.
    let private introspect args =
        let history: GraceCommand.InvocationHistory =
            { PreloadUserConfiguration = (fun () -> None); RecordInvocation = (fun _ _ -> Assert.Fail("Introspection must not record an invocation.")) }

        captureStdout (fun () -> GraceCommand.runWithHistory history args)

    /// Exercises both documents for each setting without supplying a value to store.
    let private settingIntrospectionCases =
        [
            for group, command, _ in BooleanSettingParsingTests.settings do
                for kind in [ "schema"; "examples" ] do
                    TestCaseData(group, command, kind)
        ]

    /// System.CommandLine translates the missing option error into Spanish. Neither document needs that option.
    [<SetUICulture("es-ES")>]
    [<TestCaseSource(nameof settingIntrospectionCases)>]
    let ``setting introspection needs no boolean`` (group: string, command: string, kind: string) =
        let exitCode, output = introspect [| group; command; $"--{kind}" |]

        Assert.That(exitCode, Is.Zero, output)
        use document = parseJsonDocument output
        let root = document.RootElement
        Assert.That(root.GetProperty("Kind").GetString(), Is.EqualTo(kind))

        Assert.That(root.GetProperty("Command").GetProperty("Id").GetString(), Is.EqualTo($"{group}.{command}"))

    /// Reading a Diff contract does not require a version or Tag to compare.
    [<SetUICulture("es-ES")>]
    [<TestCase("blake3", "schema")>]
    [<TestCase("blake3", "examples")>]
    [<TestCase("directoryid", "schema")>]
    [<TestCase("directoryid", "examples")>]
    [<TestCase("sha", "schema")>]
    [<TestCase("sha", "examples")>]
    [<TestCase("tag", "schema")>]
    [<TestCase("tag", "examples")>]
    let ``diff introspection needs no comparison options`` (command: string, kind: string) =
        let exitCode, output = introspect [| "diff"; command; $"--{kind}" |]
        Assert.That(exitCode, Is.Zero, output)
        use document = parseJsonDocument output
        let root = document.RootElement
        Assert.That(root.GetProperty("Kind").GetString(), Is.EqualTo(kind))
        Assert.That(root.GetProperty("Command").GetProperty("Id").GetString(), Is.EqualTo($"diff.{command}"))

    /// Ordinary comparisons still require both BLAKE3 hashes.
    [<Test>]
    let ``diff blake3 requires both hashes for execution`` () =
        let result = GraceCommand.fullRootCommand.Value.Parse([| "diff"; "blake3" |])
        let messages = result.Errors |> Seq.map (fun error -> error.Message) |> String.concat "\n"
        Assert.That(messages, Does.Contain("--blake3-hash-1"))
        Assert.That(messages, Does.Contain("--blake3-hash-2"))

    /// These commands must describe their current support without running a Branch operation or replaying history.
    [<TestCase("branch", "rebase")>]
    [<TestCase("branch", "status")>]
    [<TestCase("branch", "switch")>]
    [<TestCase("history", "run")>]
    let ``Branch and History introspection needs no execution arguments`` (group: string, verb: string) =
        for kind in [ "schema"; "examples" ] do
            let code, output = introspect [| group; verb; $"--{kind}" |]
            Assert.That(code, Is.Zero, output)
            use document = parseJsonDocument output
            let root = document.RootElement
            Assert.That(root.GetProperty("Kind").GetString(), Is.EqualTo(kind))
            Assert.That(root.GetProperty("Command").GetProperty("Id").GetString(), Is.EqualTo($"{group}.{verb}"))

            if kind = "schema" then
                Assert.That(root.GetProperty("Schema").GetProperty("Status").GetString(), Is.Not.Empty)
            else
                Assert.That(root.GetProperty("Examples").GetArrayLength(), Is.Positive)

    /// Bad input and unrelated required options still block introspection.
    [<TestCase("diff", "blake3", "--schema", "--blake3-hash-1=invalid", "--blake3-hash-1")>]
    [<TestCase("diff", "blake3", "--examples", "--blake3-hash-2", "--blake3-hash-2")>]
    [<TestCase("diff", "directoryid", "--schema", "--directory-version-id-1=invalid", "invalid")>]
    [<TestCase("diff", "sha", "--examples", "--sha256-hash-1", "--sha256-hash-1")>]
    [<TestCase("diff", "tag", "--schema", "--tag", "--tag")>]
    [<TestCase("diff", "tag", "--examples", "--unknown", "--unknown")>]
    [<TestCase("branch", "enable-save", "--schema", "--enabled=invalid", "invalid")>]
    [<TestCase("repository", "set-record-saves", "--examples", "--record-saves=invalid", "invalid")>]
    [<TestCase("repository", "set-anonymous-access", "--schema", "--anonymous-access", "--anonymous-access")>]
    [<TestCase("branch", "enable-save", "--examples", "--unknown", "--unknown")>]
    [<TestCase("repository", "set-visibility", "--schema", "", "--visibility")>]
    let ``introspection reports other parse errors`` (group: string, command: string, mode: string, extra: string, expected: string) =
        let args =
            [|
                group
                command
                mode
                if extra <> "" then
                    extra
            |]

        let exitCode, output = introspect args
        Assert.That(exitCode, Is.EqualTo(-1), output)
        use document = parseJsonDocument output

        Assert.That(document.RootElement.GetProperty("Error").GetString(), Does.Contain(expected))

    /// Lists the dotted IDs of commands whose JSON output matches the predicate.
    let private commandIdsWith predicate =
        CommandOutputContract.entries
        |> List.filter (fun entry -> predicate entry.JsonOutput)
        |> List.map (fun entry -> entry.Identity.CommandId)

    /// Verifies that commands shipping without a stable JSON success envelope are named explicitly.
    [<Test>]
    let ``migration-required commands are an explicit list`` () =
        commandIdsWith (fun jsonOutput -> jsonOutput = MigrationRequired)
        |> List.sort
        |> should
            equal
            [
                "branch.rebase"
                "branch.status"
                "branch.switch"
                "diff.directoryid"
                "diff.sha"
                "history.run"
                "update"
            ]

        for entry in
            CommandOutputContract.entries
            |> List.filter (fun entry -> entry.JsonOutput = MigrationRequired) do
            entry.SupportsSelect |> should equal false

            entry.ReturnValueContract.Status |> should equal MetadataIncomplete

            let schemaDocument = CommandOutputContract.introspectionDocument Schema entry

            schemaDocument.Support.JsonOutput |> should equal "MigrationRequired"

            schemaDocument.Support.Select |> should equal false

            match schemaDocument.Schema with
            | Some schema ->
                schema.Status |> should equal "metadata-incomplete"

                schema.Envelope |> should contain "not yet a stable GraceReturnValue<T>"
            | None -> Assert.Fail($"Expected schema metadata for {entry.Identity.CommandId}.")

            let examplesDocument = CommandOutputContract.introspectionDocument Examples entry

            examplesDocument.Examples[0].Name |> should equal "metadata-incomplete"

    /// Verifies that watch is the only command whose JSON envelope depends on how it is invoked.
    [<Test>]
    let ``watch is the only conditional JSON command`` () =
        commandIdsWith (fun jsonOutput ->
            match jsonOutput with
            | Conditional _ -> true
            | _ -> false)
        |> should equal [ "watch" ]

    /// Verifies that registry metadata is consumable without invoking handlers.
    [<Test>]
    let ``registry metadata is consumable without invoking handlers`` () =
        let identity = CommandOutputContract.commandIdentity [] "connect"

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            entry.Identity.CommandId |> should equal "connect"
            entry.JsonOutput |> should equal Supported
            entry.SupportsSelect |> should equal true

            entry.ReturnValueContract.Status |> should equal SchemaReady

            let document = CommandOutputContract.introspectionDocument Schema entry

            document.Support.JsonOutput |> should equal "Supported"

            document.Support.Select |> should equal true
        | None -> Assert.Fail("connect should have a registry entry.")

    /// Verifies that `--select` may read every property in each command's example. The serializer writes the example, so this
    /// catches a field the schema check would refuse even though the command returns it.
    [<Test>]
    let ``every property in a command example can be selected`` () =
        /// Lists the path to every property that can be reached without passing through an array.
        let rec propertyPaths path (element: JsonElement) =
            [
                if element.ValueKind = JsonValueKind.Object then
                    for property in element.EnumerateObject() do
                        let propertyPath = path @ [ property.Name ]
                        yield propertyPath
                        yield! propertyPaths propertyPath property.Value
            ]

        let checkedPaths =
            [
                for entry in CommandOutputContract.entries do
                    if entry.SupportsSelect then
                        let example = JsonSerializer.SerializeToElement(entry.ReturnValueContract.Example, Constants.JsonSerializerOptions)

                        for path in propertyPaths [] example do
                            yield entry.Identity.CommandId, String.Join(".", path), CommandOutputContract.returnValueAllowsPath entry path
            ]

        checkedPaths |> should not' (be Empty)

        checkedPaths
        |> List.filter (fun (_, _, allowed) -> not allowed)
        |> should be Empty

    /// Verifies that the work item status change has only its explicit registry identity.
    [<Test>]
    let ``workitem set-status registry entry is the only status change identity`` () =
        let identity = CommandOutputContract.commandIdentity [ "workitem" ] "set-status"
        let oldIdentity = CommandOutputContract.commandIdentity [ "workitem" ] "status"

        CommandOutputContract.tryFind oldIdentity |> should equal None

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            entry.JsonOutput |> should equal Supported
            entry.SupportsSelect |> should equal true

            entry.ReturnValueContract.Name |> should equal "string"
        | None -> Assert.Fail("workitem.set-status should have a registry entry.")

    /// Verifies that attachment creation has one canonical registry identity and no removed attach rows.
    [<Test>]
    let ``workitem attachments add is the only attachment creation registry identity`` () =
        let identity = CommandOutputContract.commandIdentity [ "workitem"; "attachments" ] "add"

        for oldCommand in [ "summary"; "prompt"; "notes" ] do
            CommandOutputContract.commandIdentity [ "workitem"; "attach" ] oldCommand
            |> CommandOutputContract.tryFind
            |> should equal None

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            entry.JsonOutput |> should equal Supported

            entry.ReturnValueContract.Name |> should equal "AttachmentResult"
        | None -> Assert.Fail("workitem.attachments.add should have a registry entry.")

    /// Verifies that recoverable attachment deletion replaces bulk type-unlink registry identities.
    [<Test>]
    let ``workitem attachment deletion registry is specific and recoverable`` () =
        for oldCommand in [ "summary"; "prompt"; "notes" ] do
            CommandOutputContract.commandIdentity [ "workitem"; "links"; "remove" ] oldCommand
            |> CommandOutputContract.tryFind
            |> should equal None

        let deleteEntry =
            CommandOutputContract.commandIdentity [ "workitem"; "attachments" ] "delete"
            |> CommandOutputContract.tryFind

        let undeleteEntry =
            CommandOutputContract.commandIdentity [ "workitem"; "attachments" ] "undelete"
            |> CommandOutputContract.tryFind

        deleteEntry.IsSome |> should equal true
        undeleteEntry.IsSome |> should equal true

        deleteEntry.Value.ReturnValueContract.Name
        |> should equal "ArtifactDeletionResult"

        undeleteEntry.Value.ReturnValueContract.Name |> should equal "string"

    /// Verifies that every supported entry has a parser-valid path with the recursive json option and central envelope behavior.
    [<Test>]
    let ``every supported entry has recursive json option and central envelope behavior`` () =
        let supportedEntries =
            CommandOutputContract.entries
            |> List.filter (fun entry -> entry.JsonOutput = Supported)

        supportedEntries |> should not' (be Empty)

        let parserInvalidEntries =
            supportedEntries
            |> List.choose (fun entry ->
                let parseResult = GraceCommand.fullRootCommand.Value.Parse(auditParseArgs entry)

                if parseResult.Errors.Count = 0 then
                    None
                else
                    let errors = parseResult.Errors |> Seq.map (fun error -> error.Message) |> String.concat "; "

                    Some $"{entry.Identity.CommandId}: {errors}")

        if not parserInvalidEntries.IsEmpty then
            parserInvalidEntries
            |> String.concat Environment.NewLine
            |> fun errors -> Assert.Fail($"Expected parser-valid audit paths for supported entries:{Environment.NewLine}{errors}")

        for entry in supportedEntries do
            let parseResult = GraceCommand.fullRootCommand.Value.Parse(auditParseArgs entry)

            parseResult.Errors.Count |> should equal 0

            Common.json parseResult |> should equal true

            let successValue = GraceReturnValue.Create $"success:{entry.Identity.CommandId}" $"corr-success-{entry.Identity.CommandId}"

            /// Verifies the successful command path returns the expected process status.
            let successExitCode, successOutput = captureStdout (fun () -> Common.renderOutput parseResult (Ok successValue))

            successExitCode |> should equal 0
            assertOneJsonObjectStdout successOutput

            use successDocument = parseJsonDocument successOutput
            let successRoot = successDocument.RootElement

            successRoot.GetProperty("ReturnValue").GetString()
            |> should equal $"success:{entry.Identity.CommandId}"

            successRoot.GetProperty("CorrelationId").GetString()
            |> should equal $"corr-success-{entry.Identity.CommandId}"

            let error = GraceError.Create $"error:{entry.Identity.CommandId}" $"corr-error-{entry.Identity.CommandId}"

            /// Verifies the failing command path returns the expected process status.
            let errorExitCode, errorOutput = captureStdout (fun () -> Common.renderOutput parseResult (Error error))

            errorExitCode |> should equal -1
            assertOneJsonObjectStdout errorOutput

            use errorDocument = parseJsonDocument errorOutput
            let errorRoot = errorDocument.RootElement

            errorRoot.GetProperty("Error").GetString()
            |> should equal $"error:{entry.Identity.CommandId}"

            errorRoot.GetProperty("CorrelationId").GetString()
            |> should equal $"corr-error-{entry.Identity.CommandId}"

    /// Compare each Reference command's advertised schema with the JSON written for a comparison and a failed lookup.
    [<TestCase("checkpoint")>]
    [<TestCase("commit")>]
    [<TestCase("promotion")>]
    [<TestCase("save")>]
    [<TestCase("tag")>]
    let ``Reference comparisons describe and render DiffDto and GraceError`` (verb: string) =
        let entry =
            CommandOutputContract.commandIdentity [ "diff" ] verb
            |> CommandOutputContract.tryFind
            |> Option.get

        let parsed = GraceCommand.fullRootCommand.Value.Parse(auditParseArgs entry)
        Assert.That(parsed.Errors, Is.Empty)

        let schema = (CommandOutputContract.introspectionDocument Schema entry).Schema.Value
        use successSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)
        let result = successSchema.RootElement.GetProperty("properties").GetProperty("ReturnValue")
        Assert.That(result.GetProperty("title").GetString(), Is.EqualTo("DiffDto"))
        Assert.That(result.GetProperty("properties").GetProperty("HasDifferences").GetProperty("type").GetString(), Is.EqualTo("boolean"))

        let change = FileSystemDifference.Create DifferenceType.Delete FileSystemEntryType.File "removed.txt"
        let diff = { Grace.Types.Diff.DiffDto.Default with HasDifferences = true; Differences = ResizeArray [ change ] }
        let success = GraceReturnValue.Create diff "diff-success"
        let successCode, output = captureStdout (fun () -> Common.renderOutput parsed (Ok success))
        Assert.That(successCode, Is.Zero, output)
        use document = parseJsonDocument output
        Assert.That(document.RootElement.GetProperty("ReturnValue").GetProperty("HasDifferences").GetBoolean(), Is.True)

        /// Read the document through the CLI without supplying comparison options.
        let read (kind: string) =
            let code, output = introspect [| "diff"; verb; $"--{kind}" |]
            Assert.That(code, Is.Zero, output)
            use document = parseJsonDocument output
            let root = document.RootElement
            Assert.That(root.GetProperty("Kind").GetString(), Is.EqualTo(kind))
            Assert.That(root.GetProperty("Command").GetProperty("Id").GetString(), Is.EqualTo($"diff.{verb}"))
            root.Clone()

        let bareSchema = (read "schema").GetProperty("Schema")
        let examples = (read "examples").GetProperty("Examples")
        Assert.That(examples.GetArrayLength(), Is.EqualTo(2))
        let bareResult = bareSchema.GetProperty("SuccessSchema").GetProperty("properties").GetProperty("ReturnValue")
        let fields (element: JsonElement) = element.EnumerateObject() |> Seq.map _.Name |> Seq.sort |> Seq.toList
        let properties = bareResult.GetProperty("properties")

        for envelope in [ examples[0].GetProperty("Document"); document.RootElement ] do
            let payload = envelope.GetProperty("ReturnValue")
            fields payload |> should equal (fields properties)
            Assert.That(payload.GetProperty("HasDifferences").GetBoolean(), Is.True)
            let differences = payload.GetProperty("Differences")
            Assert.That(differences.GetArrayLength(), Is.Positive, $"Expected a file change for diff {verb}.")
            let item = differences[0]
            let itemSchema = properties.GetProperty("Differences").GetProperty("items").GetProperty("properties")
            fields item |> should equal (fields itemSchema)
            Assert.That(item.GetProperty("RelativePath").GetString(), Is.Not.Empty)

            for name in [ "DifferenceType"; "FileSystemEntryType" ] do
                let allowed =
                    itemSchema.GetProperty(name).GetProperty("enum").EnumerateArray()
                    |> Seq.map _.GetString()

                Assert.That(allowed, Does.Contain(item.GetProperty(name).GetString()))

            payload.GetProperty("FileDiffs").GetArrayLength() |> ignore

        let removed = document.RootElement.GetProperty("ReturnValue").GetProperty("Differences")[0]
        Assert.That(removed.GetProperty("RelativePath").GetString(), Is.EqualTo(change.RelativePath))

        Assert.That(examples[1].GetProperty("Document").GetProperty("Error").GetString(), Is.Not.Empty)

        use errorSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.ErrorSchema)
        Assert.That(errorSchema.RootElement.GetProperty("properties").GetProperty("Error").GetProperty("type").GetString(), Is.EqualTo("string"))
        let error = GraceError.Create "Reference lookup failed." "diff-failure"
        let failureCode, failure = captureStdout (fun () -> Common.renderOutput parsed (Error error))
        Assert.That(failureCode, Is.EqualTo(-1), failure)
        use failureDocument = parseJsonDocument failure
        Assert.That(failureDocument.RootElement.GetProperty("Error").GetString(), Is.EqualTo(error.Error))

    /// Verifies that representative local dto envelopes use shared serializer contract.
    [<Test>]
    let ``representative local dto envelopes use shared serializer contract`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json"; "maintenance"; "stats" |])

        parseResult.Errors.Count |> should equal 0

        let dto: Common.LocalOutputDto.MaintenanceStatsDto =
            { DirectoryCount = 3; FileCount = 5; TotalFileSize = 89L; RootSha256Hash = Some "0123456789abcdef"; RootBlake3Hash = Some "af1349b9f5f9a1a6" }

        /// Verifies that the CLI command Output Contract scenario exits with the expected process status.
        let exitCode, output =
            captureStdout (fun () ->
                GraceReturnValue.Create dto "corr-local-dto"
                |> Ok
                |> Common.renderOutput parseResult)

        exitCode |> should equal 0
        assertOneJsonObjectStdout output

        use document = parseJsonDocument output
        let root = document.RootElement
        let returnValue = root.GetProperty("ReturnValue")

        returnValue.GetProperty("DirectoryCount").GetInt32() |> should equal 3

        returnValue.GetProperty("FileCount").GetInt32() |> should equal 5

        returnValue.GetProperty("TotalFileSize").GetInt64() |> should equal 89L

        returnValue.GetProperty("RootSha256Hash").GetString()
        |> should equal "0123456789abcdef"

        returnValue.GetProperty("RootBlake3Hash").GetString()
        |> should equal "af1349b9f5f9a1a6"

        /// Tracks camel Case Return Value changes so this scenario can assert the resulting side effect explicitly.
        let mutable camelCaseReturnValue = Unchecked.defaultof<JsonElement>

        root.TryGetProperty("returnValue", &camelCaseReturnValue) |> should equal false

        Constants.JsonSerializerOptions.PropertyNamingPolicy |> should equal null

    /// Verifies that maintenance list contents local dto serializes explicit dual hash fields.
    [<Test>]
    let ``maintenance list contents local dto serializes explicit dual hash fields`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json"; "maintenance"; "list-contents" |])

        parseResult.Errors.Count |> should equal 0

        let dto: Common.LocalOutputDto.MaintenanceListContentsDto =
            {
                Summary = { DirectoryCount = 1; FileCount = 1; TotalFileSize = 12L; RootSha256Hash = Some "root-sha256"; RootBlake3Hash = Some "root-blake3" }
                Directories =
                    [|
                        {
                            RelativePath = "."
                            DirectoryVersionId = Guid.Parse placeholderGuid
                            Sha256Hash = "directory-sha256"
                            Blake3Hash = "directory-blake3"
                            Size = 12L
                            LastWriteTimeUtc = DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc)
                            Files =
                                [|
                                    {
                                        RelativePath = "README.md"
                                        FileName = "README.md"
                                        Sha256Hash = "file-sha256"
                                        Blake3Hash = "file-blake3"
                                        Size = 12L
                                        LastWriteTimeUtc = DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc)
                                    }
                                |]
                        }
                    |]
            }

        /// Verifies that the CLI command Output Contract scenario exits with the expected process status.
        let exitCode, output =
            captureStdout (fun () ->
                GraceReturnValue.Create dto "corr-local-list-contents-dto"
                |> Ok
                |> Common.renderOutput parseResult)

        exitCode |> should equal 0
        assertOneJsonObjectStdout output

        use document = parseJsonDocument output

        let summary = document.RootElement.GetProperty("ReturnValue").GetProperty("Summary")

        summary.GetProperty("RootSha256Hash").GetString() |> should equal "root-sha256"

        summary.GetProperty("RootBlake3Hash").GetString() |> should equal "root-blake3"

        let directory = document.RootElement.GetProperty("ReturnValue").GetProperty("Directories")[0]

        directory.GetProperty("Sha256Hash").GetString()
        |> should equal "directory-sha256"

        directory.GetProperty("Blake3Hash").GetString()
        |> should equal "directory-blake3"

        let file = directory.GetProperty("Files")[0]

        file.GetProperty("Sha256Hash").GetString() |> should equal "file-sha256"

        file.GetProperty("Blake3Hash").GetString() |> should equal "file-blake3"

    /// Verifies that watch json mode is registered as conditional check status output.
    [<Test>]
    let ``watch json mode is registered as conditional check status output`` () =
        let identity = CommandOutputContract.commandIdentity [] "watch"

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            match entry.JsonOutput with
            | Conditional condition -> condition |> should contain "watch --check"
            | other -> Assert.Fail($"Expected watch to be registered as Conditional JSON output, got {other}.")

            entry.SupportsSelect |> should equal true

            entry.ReturnValueContract.Status |> should equal SchemaReady

            let schemaDocument = CommandOutputContract.introspectionDocument Schema entry

            match schemaDocument.Schema with
            | Some schema ->
                schema.Status |> should equal "schema-ready"

                schema.Envelope |> should contain "status envelope for status checks"

                schema.Envelope |> should contain "unavailable modes with nonzero exit codes"

                schema.Envelope
                |> should not' (contain "GraceError on unsupported or failed modes")

                schema.ReturnValueContract |> should equal "WatchCheckStatusDto"

                use successSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)

                let watchStatusSchema = successSchema.RootElement.GetProperty("properties").GetProperty("ReturnValue")

                let requiredFields =
                    watchStatusSchema.GetProperty("required").EnumerateArray()
                    |> Seq.map (fun field -> field.GetString())
                    |> Set.ofSeq

                requiredFields |> should not' (contain "UpdatedAt")

                requiredFields |> should not' (contain "RootDirectoryId")
            | None -> Assert.Fail("watch schema introspection should include the conditional status schema document.")
        | None -> Assert.Fail("watch should have a registry entry.")

    /// Verifies that schema ready registry entries describe success and error envelopes.
    [<Test>]
    let ``schema ready registry entries describe success and error envelopes`` () =
        let identity = CommandOutputContract.commandIdentity [ "authenticate" ] "logout"

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            let document = CommandOutputContract.introspectionDocument Schema entry

            document.Kind |> should equal "schema"

            document.Command.Id |> should equal "authenticate.logout"

            match document.Schema with
            | Some schema ->
                schema.Status |> should equal "schema-ready"

                schema.ReturnValueContract |> should equal "string"

                use successSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)
                let successRoot = successSchema.RootElement

                successRoot.GetProperty("title").GetString()
                |> should equal "GraceReturnValue<string>"

                let properties = successRoot.GetProperty("properties")

                properties.GetProperty("ReturnValue").GetProperty("type").GetString()
                |> should equal "string"

                properties.GetProperty("ReturnValue").ValueKind
                |> should equal JsonValueKind.Object

                properties.GetProperty("EventTime").GetProperty("type").GetString()
                |> should equal "string"

                properties.GetProperty("CorrelationId").GetProperty("type").GetString()
                |> should equal "string"

                properties.GetProperty("Properties").GetProperty("type").GetString()
                |> should equal "array"

                use errorSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.ErrorSchema)

                errorSchema.RootElement.GetProperty("title").GetString()
                |> should equal "GraceError"

                errorSchema.RootElement.GetProperty("properties").GetProperty("Error").GetProperty("type").GetString()
                |> should equal "string"
            | None -> Assert.Fail("Schema introspection should include a schema document.")
        | None -> Assert.Fail("authenticate.logout should have a registry entry.")

    /// Verifies that maintenance registry entries expose schema ready local dto metadata.
    [<Test>]
    let ``maintenance registry entries expose schema ready local dto metadata`` () =
        let cases =
            [
                CommandOutputContract.commandIdentity [ "maintenance" ] "check-ignore-entries", "MaintenanceIgnoreEntriesDto"
                CommandOutputContract.commandIdentity [ "maintenance" ] "clear-journal", "MaintenanceClearJournalDto"
                CommandOutputContract.commandIdentity [ "maintenance" ] "list-contents", "MaintenanceListContentsDto"
                CommandOutputContract.commandIdentity [ "maintenance" ] "scan", "MaintenanceScanDto"
                CommandOutputContract.commandIdentity [ "maintenance" ] "show-journal", "MaintenanceShowJournalDto"
                CommandOutputContract.commandIdentity [ "maintenance" ] "stats", "MaintenanceStatsDto"
                CommandOutputContract.commandIdentity [ "maintenance" ] "update-index", "MaintenanceStatsDto"
            ]

        for identity, expectedContract in cases do
            match CommandOutputContract.tryFind identity with
            | Some entry ->
                entry.ReturnValueContract.Status |> should equal SchemaReady

                let schemaDocument = CommandOutputContract.introspectionDocument Schema entry

                match schemaDocument.Schema with
                | Some schema ->
                    schema.Status |> should equal "schema-ready"

                    schema.ReturnValueContract |> should equal expectedContract

                    use successSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)

                    let returnValueSchema = successSchema.RootElement.GetProperty("properties").GetProperty("ReturnValue")

                    returnValueSchema.GetProperty("title").GetString()
                    |> should equal expectedContract
                | None -> Assert.Fail($"Expected schema document for {identity.CommandId}.")

                let examplesDocument = CommandOutputContract.introspectionDocument Examples entry

                examplesDocument.Examples[0].Name |> should equal "success-envelope-shape"
            | None -> Assert.Fail($"{identity.CommandId} should have a registry entry.")

    /// Verifies that doctor registry entry exposes schema ready local dto metadata.
    [<Test>]
    let ``doctor registry entry exposes schema ready local dto metadata`` () =
        let identity = CommandOutputContract.commandIdentity [] "doctor"

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            entry.ReturnValueContract.Status |> should equal SchemaReady

            entry.JsonOutput |> should equal Supported

            let schemaDocument = CommandOutputContract.introspectionDocument Schema entry

            match schemaDocument.Schema with
            | Some schema ->
                schema.Status |> should equal "schema-ready"

                schema.ReturnValueContract |> should equal "DoctorReportDto"

                use successSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)

                let returnValueSchema = successSchema.RootElement.GetProperty("properties").GetProperty("ReturnValue")

                returnValueSchema.GetProperty("title").GetString()
                |> should equal "DoctorReportDto"
            | None -> Assert.Fail("Expected schema document for doctor.")

            let examplesDocument = CommandOutputContract.introspectionDocument Examples entry

            examplesDocument.Examples[0].Name |> should equal "success-envelope-shape"
        | None -> Assert.Fail("doctor should have a registry entry.")

    /// Verifies that every success-envelope command exposes type-derived nested metadata.
    [<Test>]
    let ``every success envelope has schema ready ReturnValue metadata`` () =
        let eligibleEntries =
            CommandOutputContract.entries
            |> List.filter (fun entry -> entry.JsonOutput <> MigrationRequired)

        eligibleEntries |> should not' (be Empty)

        for entry in eligibleEntries do
            entry.ReturnValueContract.Status |> should equal SchemaReady

            entry.SupportsSelect |> should equal true

            let schemaDocument = CommandOutputContract.introspectionDocument Schema entry

            match schemaDocument.Schema with
            | Some schema -> schema.Status |> should equal "schema-ready"
            | None -> Assert.Fail($"Expected schema metadata for {entry.Identity.CommandId}.")

            let examplesDocument = CommandOutputContract.introspectionDocument Examples entry
            examplesDocument.Examples.Length |> should equal 2

            examplesDocument.Examples[0].Name |> should equal "success-envelope-shape"

    /// Requires every synchronization entrypoint to expose pause independently of participation and progress.
    [<TestCase("enable"); TestCase("run"); TestCase("pause"); TestCase("resume"); TestCase("status")>]
    let ``library synchronization schema exposes independent pause setting`` verb =
        let entry =
            CommandOutputContract.commandIdentity [ "library"; "sync" ] verb
            |> CommandOutputContract.tryFind
            |> Option.get

        let document = CommandOutputContract.introspectionDocument Schema entry
        use success = JsonDocument.Parse(Grace.Shared.Utilities.serialize document.Schema.Value.SuccessSchema)

        let properties = success.RootElement.GetProperty("properties").GetProperty("ReturnValue").GetProperty("properties")

        Assert.That(properties.GetProperty("Paused").GetProperty("type").GetString(), Is.EqualTo("boolean"))

        Assert.That(properties.GetProperty("Enabled").GetProperty("type").GetString(), Is.EqualTo("boolean"))

        Assert.That(properties.GetProperty("State").GetProperty("type").GetString(), Is.EqualTo("string"))

    /// Keeps rename introspection tied to the retained operation result emitted by the actual command.
    [<Test>]
    let ``library rename schema describes the retained operation outcome`` () =
        let entry =
            CommandOutputContract.commandIdentity [ "library" ] "rename"
            |> CommandOutputContract.tryFind
            |> Option.get

        let document = CommandOutputContract.introspectionDocument Schema entry
        let schema = document.Schema |> Option.get
        use success = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)

        let result = success.RootElement.GetProperty("properties").GetProperty("ReturnValue")

        result.GetProperty("title").GetString() |> should equal "RenameOutput"

        let properties = result.GetProperty("properties")

        properties.EnumerateObject()
        |> Seq.map (fun property -> property.Name)
        |> Seq.toList
        |> should
            equal
            [
                "OperationId"
                "SourcePath"
                "TargetPath"
                "Outcome"
                "ReasonCode"
                "Diagnostic"
            ]

        properties.GetProperty("OperationId").GetProperty("format").GetString()
        |> should equal "uuid"

        properties.GetProperty("Outcome").GetProperty("type").GetString()
        |> should equal "string"

    /// Verifies that refs keeps its current tuple and nested DTO serialization shape.
    [<Test>]
    let ``refs schema and example retain the BranchDto ReferenceDto tuple`` () =
        let identity = CommandOutputContract.commandIdentity [ "branch" ] "get-references"

        let entry = CommandOutputContract.tryFind identity |> Option.get

        let schemaDocument = CommandOutputContract.introspectionDocument Schema entry
        let schema = schemaDocument.Schema |> Option.get
        use successSchema = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)

        let returnValueSchema = successSchema.RootElement.GetProperty("properties").GetProperty("ReturnValue")

        returnValueSchema.GetProperty("type").GetString() |> should equal "array"

        let tupleItems = returnValueSchema.GetProperty("prefixItems")
        tupleItems.GetArrayLength() |> should equal 2

        let mutable branchIdSchema = Unchecked.defaultof<JsonElement>

        tupleItems[0].GetProperty("properties").TryGetProperty("BranchId", &branchIdSchema)
        |> should equal true

        tupleItems[1].GetProperty("type").GetString() |> should equal "array"

        let mutable referenceIdSchema = Unchecked.defaultof<JsonElement>

        tupleItems[1].GetProperty("items").GetProperty("properties").TryGetProperty("ReferenceId", &referenceIdSchema)
        |> should equal true

        let examplesDocument = CommandOutputContract.introspectionDocument Examples entry
        use successExample = JsonDocument.Parse(Grace.Shared.Utilities.serialize examplesDocument.Examples[0].Document)
        let returnValue = successExample.RootElement.GetProperty("ReturnValue")

        returnValue.ValueKind |> should equal JsonValueKind.Array

        returnValue.GetArrayLength() |> should equal 2

        returnValue[0].GetProperty("BranchId").ValueKind
        |> should equal JsonValueKind.String

        returnValue[1].ValueKind |> should equal JsonValueKind.Array

    /// Verifies representative record, collection, scalar, union, and option result shapes.
    [<Test>]
    let ``derived contracts cover representative serializer shapes`` () =
        let returnValueSchema groupPath commandName =
            let identity = CommandOutputContract.commandIdentity groupPath commandName

            let entry = CommandOutputContract.tryFind identity |> Option.get

            let schema = (CommandOutputContract.introspectionDocument Schema entry).Schema |> Option.get

            let document = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)

            document, document.RootElement.GetProperty("properties").GetProperty("ReturnValue")

        let recordDocument, recordSchema = returnValueSchema [ "repository" ] "get"
        use _recordDocument = recordDocument
        let mutable repositoryIdSchema = Unchecked.defaultof<JsonElement>

        recordSchema.GetProperty("properties").TryGetProperty("RepositoryId", &repositoryIdSchema)
        |> should equal true

        let collectionDocument, collectionSchema = returnValueSchema [ "webhook" ] "list"
        use _collectionDocument = collectionDocument

        collectionSchema.GetProperty("type").GetString() |> should equal "array"

        let listDocument, listSchema = returnValueSchema [ "authenticate"; "token" ] "list"
        use _listDocument = listDocument

        listSchema.GetProperty("type").GetString() |> should equal "array"

        let scalarDocument, scalarSchema = returnValueSchema [ "branch" ] "get-recursive-size"
        use _scalarDocument = scalarDocument

        let scalarTypes =
            scalarSchema.GetProperty("type").EnumerateArray()
            |> Seq.map (fun typeName -> typeName.GetString())
            |> Set.ofSeq

        scalarTypes |> should contain "integer"

        let diffEntry =
            CommandOutputContract.tryFind (CommandOutputContract.commandIdentity [ "diff" ] "blake3")
            |> Option.get

        let diffExample = (CommandOutputContract.introspectionDocument Examples diffEntry).Examples[0]

        use diffDocument = JsonDocument.Parse(Grace.Shared.Utilities.serialize diffExample.Document)

        diffDocument.RootElement.GetProperty("ReturnValue").ValueKind
        |> should equal JsonValueKind.Object

        let unionDocument, unionSchema = returnValueSchema [ "authorize" ] "check"
        use _unionDocument = unionDocument

        unionSchema.GetProperty("anyOf").GetArrayLength() |> should equal 2

        let optionDocument, optionSchema = returnValueSchema [ "review" ] "open"
        use _optionDocument = optionDocument

        optionSchema.GetProperty("anyOf").EnumerateArray()
        |> Seq.exists (fun branch ->
            let mutable typeSchema = Unchecked.defaultof<JsonElement>

            branch.TryGetProperty("type", &typeSchema) && typeSchema.GetString() = "null")
        |> should equal true

    /// Verifies that examples for schema ready commands parse as grace envelopes.
    [<Test>]
    let ``examples for schema ready commands parse as Grace envelopes`` () =
        let identity = CommandOutputContract.commandIdentity [ "authenticate" ] "logout"

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            let document = CommandOutputContract.introspectionDocument Examples entry

            document.Examples.Length |> should equal 2

            document.Examples[0].Name |> should equal "success-envelope-shape"

            document.Examples[1].Name |> should equal "error-envelope-shape"

            use success = JsonDocument.Parse(Grace.Shared.Utilities.serialize document.Examples[0].Document)
            let successRoot = success.RootElement

            successRoot.GetProperty("ReturnValue").GetString() |> should equal "example"

            let successProperties = successRoot.GetProperty("Properties")

            successProperties.ValueKind |> should equal JsonValueKind.Array

            successProperties[0].GetProperty("Key").GetString()
            |> should equal "cli.contractVersion"

            use error = JsonDocument.Parse(Grace.Shared.Utilities.serialize document.Examples[1].Document)
            let errorRoot = error.RootElement

            errorRoot.GetProperty("Error").GetString() |> should equal "error message"

            errorRoot.GetProperty("CorrelationId").GetString()
            |> should equal "correlation-id"
        | None -> Assert.Fail("authenticate.logout should have a registry entry.")

    /// Verifies that maintenance show journal schemas include every journal row property.
    [<Test>]
    let ``maintenance show journal schema includes quarantine reason`` () =
        let identity = CommandOutputContract.commandIdentity [ "maintenance" ] "show-journal"

        match CommandOutputContract.tryFind identity with
        | Some entry ->
            let document = CommandOutputContract.introspectionDocument Schema entry
            let schema = document.Schema |> Option.get
            use success = JsonDocument.Parse(Grace.Shared.Utilities.serialize schema.SuccessSchema)

            let rowSchema =
                success.RootElement
                    .GetProperty("properties")
                    .GetProperty("ReturnValue")
                    .GetProperty("properties")
                    .GetProperty("Rows")
                    .GetProperty("items")
                    .GetProperty("properties")

            let mutable quarantineReasonSchema = Unchecked.defaultof<JsonElement>

            rowSchema.TryGetProperty("QuarantineReason", &quarantineReasonSchema)
            |> should equal true
        | None -> Assert.Fail("maintenance.show-journal should have a registry entry.")

    /// Checks the wording and JSON identity of every registered schema and example document.
    [<Test>]
    let ``all registry schema and example documents serialize as json`` () =
        for entry in CommandOutputContract.entries do
            for kind in [ Schema; Examples ] do
                let document = CommandOutputContract.introspectionDocument kind entry
                let json = Grace.Shared.Utilities.serialize document
                GeneratedOutputAssertions.assertWording $"{entry.Identity.CommandId} --{kind.ToString().ToLowerInvariant()}" json
                use parsed = JsonDocument.Parse(json)

                parsed.RootElement.ValueKind |> should equal JsonValueKind.Object

                parsed.RootElement.GetProperty("Command").GetProperty("Id").GetString()
                |> should equal entry.Identity.CommandId

/// Exercise Get actions with synthetic SDK responses, including output written before renderOutput.
[<NonParallelizable>]
module GetCommandOutputTests =
    open Grace.CLI.Command
    open Spectre.Console
    open System.Threading
    open System.Threading.Tasks

    /// Capture plain and formatted output together and restore both consoles on failure.
    let private capture action =
        // The shared progress display keeps the original console. Check it inside the fake SDK call.
        Common.progress |> ignore
        use writer = new StringWriter()
        let stdout = Console.Out
        let console = AnsiConsole.Console

        let settings =
            AnsiConsoleSettings(
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Out = AnsiConsoleOutput(writer),
                Enrichment = ProfileEnrichment(UseDefaultEnrichers = false)
            )

        try
            Console.SetOut(writer)
            let redirected = AnsiConsole.Create(settings)
            redirected.Profile.Width <- 500
            AnsiConsole.Console <- redirected
            let code = action ()
            code, writer.ToString()
        finally
            AnsiConsole.Console <- console
            Console.SetOut(stdout)

    /// A second object, progress text, or a diagnostic must make the complete stdout document invalid.
    let private checkOutput (output: string) (field: string) format selected failed =
        let expected = if failed then "synthetic-failure" else "synthetic-item"

        match format, selected with
        | "Silent", false -> output |> should equal ""
        | "Json", _
        | _, true ->
            use document = System.Text.Json.JsonDocument.Parse(output)
            let root = document.RootElement

            if failed then
                root.GetProperty("Error").GetString() |> should equal expected
            elif selected then
                root.GetString() |> should equal expected
            else
                root.GetProperty("ReturnValue").GetProperty(field).GetString()
                |> should equal expected

            if failed || not selected then
                root.GetProperty("CorrelationId").GetString() |> should equal "get-test"
        | _ ->
            // Verbose prints the error message and then the serialized GraceError.
            let occurrences = if failed && format = "Verbose" then 2 else 1

            System.Text.RegularExpressions.Regex.Matches(output, expected).Count
            |> should equal occurrences

            output |> should not' (contain "newConfig:")

    /// Exercise both the progress and direct SDK paths without dispatching a network request.
    [<TestCase("owner", "OwnerName")>]
    [<TestCase("organization", "OrganizationName")>]
    [<TestCase("repository", "RepositoryName")>]
    let ``get handlers print exactly the requested result or error`` (command: string) (field: string) =
        for mode in
            [
                "Json"
                "Silent"
                "Minimal"
                "Normal"
                "Verbose"
                "NormalSelect"
                "VerboseSelect"
            ] do
            let selected = mode.EndsWith("Select", StringComparison.Ordinal)
            let format = mode.Replace("Select", "")

            let parsed =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        command
                        "get"
                        "--owner-id"
                        Guid.NewGuid().ToString()
                        if command <> "owner" then
                            "--organization-id"
                            Guid.NewGuid().ToString()
                        if command = "repository" then
                            "--repository-id"
                            Guid.NewGuid().ToString()
                        "--output"
                        format
                        if selected then
                            "--select"
                            field
                    |]
                )

            parsed.Errors.Count |> should equal 0

            for failed in [ false; true ] do
                let mutable calls = 0
                let mutable progressShown = false

                /// Record whether Spectre started progress even when it writes to the original console.
                let respond dto =
                    calls <- calls + 1
                    progressShown <- Environment.StackTrace.Contains("Spectre.Console.Progress", StringComparison.Ordinal)

                    if failed then
                        Task.FromResult(Error(GraceError.Create "synthetic-failure" "get-test"))
                    else
                        Task.FromResult(Ok(GraceReturnValue.Create dto "get-test"))

                let handler: System.CommandLine.Invocation.AsynchronousCommandLineAction =
                    match command with
                    | "owner" -> Owner.Get(fun _ -> respond { Grace.Types.Owner.OwnerDto.Default with OwnerName = "synthetic-item" })
                    | "organization" ->
                        Organization.Get(fun _ -> respond { Grace.Types.Organization.OrganizationDto.Default with OrganizationName = "synthetic-item" })
                    | _ -> Repository.Get(fun _ -> respond { Grace.Types.Repository.RepositoryDto.Default with RepositoryName = "synthetic-item" })

                let code, output = capture (fun () -> handler.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())
                calls |> should equal 1

                progressShown
                |> should equal (not selected && (format = "Normal" || format = "Verbose"))

                code |> should equal (if failed then -1 else 0)
                checkOutput output field format selected failed

    /// A successful Show must not prepend the WorkItem to a projection or print it twice.
    [<TestCase("Json", false)>]
    [<TestCase("Silent", false)>]
    [<TestCase("Minimal", false)>]
    [<TestCase("Normal", false)>]
    [<TestCase("Verbose", false)>]
    [<TestCase("Normal", true)>]
    [<TestCase("Verbose", true)>]
    let ``workitem show prints only the requested result`` (format: string) (selected: bool) =
        let id = Guid.NewGuid()

        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "workitem"
                    "show"
                    id.ToString()
                    "--owner-id"
                    Guid.NewGuid().ToString()
                    "--organization-id"
                    Guid.NewGuid().ToString()
                    "--repository-id"
                    Guid.NewGuid().ToString()
                    "--output"
                    format
                    if selected then
                        "--select"
                        "Title"
                |]
            )

        parsed.Errors.Count |> should equal 0
        let requests = ResizeArray<string>()

        /// Return a fabricated WorkItem for the parsed request without calling the SDK.
        let getWorkItem (parameters: Grace.Shared.Parameters.WorkItem.GetWorkItemParameters) =
            requests.Add(parameters.WorkItemId)
            let dto = { Grace.Types.WorkItem.WorkItemDto.Default with WorkItemId = id; Title = "synthetic-item" }
            Task.FromResult(Ok(GraceReturnValue.Create dto "get-test"))

        let code, output =
            capture (fun () ->
                let result = (WorkItemCommand.showHandlerWith getWorkItem parsed).GetAwaiter().GetResult()
                Common.renderOutput parsed result)

        requests |> Seq.toList |> should equal [ id.ToString() ]
        code |> should equal 0
        // Show writes the object only in Normal and Verbose. Minimal success has no output.
        if format = "Minimal" then
            output |> should equal String.Empty
        else
            checkOutput output "Title" format selected false

    /// Exercise Branch output through the real parser without contacting a server.
    let private branchParse (command: string) (format: string) selected events =
        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "branch"
                    command
                    for option in [ "--owner-id"; "--organization-id"; "--repository-id"; "--branch-id" ] do
                        option
                        Guid.NewGuid().ToString()
                    "--output"
                    format
                    if selected then
                        "--select"
                        "BranchName"
                    if events then
                        "-e"
                |]
            )

        Assert.That(parsed.Errors, Is.Empty)
        parsed

    /// Events are still requested when specified, but only human output includes event text.
    [<TestCase("Json", true)>]
    [<TestCase("Json", false)>]
    [<TestCase("Silent", false)>]
    [<TestCase("Normal", true)>]
    [<TestCase("Verbose", true)>]
    [<TestCase("Normal", false)>]
    [<TestCase("Verbose", false)>]
    [<TestCase("Minimal", false)>]
    let ``branch get prints only the requested result`` (format: string) (selected: bool) =
        for events in [ false; true ] do
            let parsed = branchParse "get" format selected events
            let dto = { Grace.Types.Branch.BranchDto.Default with BranchName = "synthetic-item" }
            let mutable calls = 0
            let mutable eventCalls = 0

            let action =
                Branch.Get(
                    (fun _ ->
                        calls <- calls + 1
                        Task.FromResult(Ok(GraceReturnValue.Create dto "get-test"))),
                    (fun _ ->
                        eventCalls <- eventCalls + 1
                        Task.FromResult(Ok(GraceReturnValue.Create (Seq.singleton "synthetic-event") "get-test")))
                )

            let code, output = capture (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())
            code |> should equal 0
            calls |> should equal 1
            eventCalls |> should equal (if events then 1 else 0)
            checkOutput output "BranchName" format selected false

            output.Contains("synthetic-event")
            |> should equal (events && not selected && format <> "Silent" && format <> "Json")

    /// Even an empty list previously printed counts and a missing-root diagnostic before JSON.
    [<TestCase("Json")>]
    [<TestCase("Silent")>]
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    [<TestCase("Minimal")>]
    let ``branch list contents keeps summaries out of machine output`` (format: string) =
        let parsed = branchParse "list-contents" format false false
        let mutable calls = 0

        let action =
            Branch.ListContents(fun _ ->
                calls <- calls + 1
                Task.FromResult(Ok(GraceReturnValue.Create Seq.empty<Grace.Types.DirectoryVersion.DirectoryVersionDto> "list-test")))

        let code, output = capture (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())
        calls |> should equal 1
        code |> should equal 0

        match format with
        | "Json" ->
            use document = JsonDocument.Parse(output)

            document.RootElement.GetProperty("ReturnValue").GetArrayLength()
            |> should equal 0

            document.RootElement.GetProperty("CorrelationId").GetString()
            |> should equal "list-test"
        | "Silent" -> output |> should equal ""
        | _ -> output |> should contain "Number of directories: 0"

    /// Return a root and a populated child in SDK order so table sorting cannot silently change the JSON.
    [<TestCase("Json")>]
    [<TestCase("Silent")>]
    let ``branch list contents preserves populated directory and file responses without display text`` (format: string) =
        let parsed = branchParse "list-contents" format false false
        let file = FileVersion(RelativePath = "src/[sample].fs", Size = 123L)
        let child = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = "src", Size = file.Size)
        child.Files.Add(file)
        let root = DirectoryVersion(DirectoryVersionId = Guid.NewGuid(), RelativePath = Constants.RootDirectoryPath)
        root.Directories.Add(child.DirectoryVersionId)

        let entries =
            [|
                { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = child; RecursiveSize = file.Size }
                { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = root; RecursiveSize = file.Size }
            |]

        let reply = GraceReturnValue.Create (entries :> seq<_>) "populated-list"
        let expected = JsonSerializer.SerializeToElement(entries, Constants.JsonSerializerOptions)
        let mutable calls = 0
        let mutable progressShown = false

        let action =
            Branch.ListContents(fun _ ->
                calls <- calls + 1
                progressShown <- Environment.StackTrace.Contains("Spectre.Console.Progress", StringComparison.Ordinal)
                Task.FromResult(Ok reply))

        let code, output = capture (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())
        code |> should equal 0
        calls |> should equal 1
        progressShown |> should equal false

        if format = "Silent" then
            output |> should equal String.Empty
        else
            // Parse all of stdout. A summary, file row or second document must fail this check.
            use document = JsonDocument.Parse(output)
            let envelope = document.RootElement
            envelope.EnumerateObject() |> Seq.length |> should equal 4

            envelope.GetProperty("CorrelationId").GetString()
            |> should equal "populated-list"

            envelope.GetProperty("EventTime").GetRawText()
            |> should equal (Grace.Shared.Utilities.serialize reply.EventTime)

            envelope.GetProperty("Properties").GetArrayLength() |> should equal 0
            let values = envelope.GetProperty("ReturnValue")
            JsonElement.DeepEquals(values, expected) |> should equal true
            let directory = values[0].GetProperty("DirectoryVersion")
            directory.GetProperty("RelativePath").GetString() |> should equal "src"
            let files = directory.GetProperty("Files")
            let actualFile = files[0]

            actualFile.GetProperty("RelativePath").GetString()
            |> should equal "src/[sample].fs"

            actualFile.GetProperty("Size").GetInt64() |> should equal 123L

            let children = values[1].GetProperty("DirectoryVersion").GetProperty("Directories")
            children[0].GetGuid() |> should equal child.DirectoryVersionId

    /// An injected server error must reach stdout only through the command's renderer.
    [<TestCase("Json")>]
    [<TestCase("Silent")>]
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    let ``fabricated command failures render once`` (format: string) =
        let mutable calls = 0

        /// Count requests so an early parser or validation error cannot satisfy the assertions.
        let fail _ =
            calls <- calls + 1
            Task.FromResult(Error(GraceError.Create "synthetic-failure" "get-test"))

        for command in [ "get"; "list-contents" ] do
            let parsed = branchParse command format false false

            let handler: System.CommandLine.Invocation.AsynchronousCommandLineAction =
                if command = "get" then
                    Branch.Get(fail, fun _ -> failwith "Unexpected events request")
                else
                    Branch.ListContents(fail)

            let code, output = capture (fun () -> handler.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())
            code |> should equal -1
            checkOutput output "" format false true

        for command in [ "show"; "create" ] do
            let parsed =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "workitem"
                        command
                        if command = "show" then
                            Guid.NewGuid().ToString()
                        else
                            "--title"
                            "Synthetic WorkItem"
                        for option in [ "--owner-id"; "--organization-id"; "--repository-id" ] do
                            option
                            Guid.NewGuid().ToString()
                        "--output"
                        format
                    |]
                )

            Assert.That(parsed.Errors, Is.Empty)

            let code, output =
                capture (fun () ->
                    if command = "show" then
                        Common.renderOutput parsed ((WorkItemCommand.showHandlerWith fail parsed).GetAwaiter().GetResult())
                    else
                        Common.renderOutput parsed ((WorkItemCommand.createHandlerWith fail parsed).GetAwaiter().GetResult()))

            code |> should equal -1
            checkOutput output "" format false true

        calls |> should equal 4

    /// Exercise the Reminder action without contacting a server.
    [<TestCase("Json", false)>]
    [<TestCase("Silent", false)>]
    [<TestCase("Normal", false)>]
    [<TestCase("Minimal", false)>]
    [<TestCase("Verbose", false)>]
    [<TestCase("Normal", true)>]
    [<TestCase("Verbose", true)>]
    let ``fabricated reminder get renders only the requested result`` (format: string) selected =
        let id = Guid.NewGuid()

        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "admin"
                    "reminder"
                    "get"
                    "--reminder-id"
                    string id
                    for option in [ "--owner-id"; "--organization-id"; "--repository-id" ] do
                        option
                        Guid.NewGuid().ToString()
                    "--output"
                    format
                    if selected then
                        "--select"
                        "ActorName"
                |]
            )

        Assert.That(parsed.Errors, Is.Empty)

        for failed in [ false; true ] do
            let mutable requested = ""

            let action =
                Admin.Reminder.Get(fun parameters ->
                    requested <- parameters.ReminderId

                    if failed then
                        Task.FromResult(Error(GraceError.Create "synthetic-failure" "get-test"))
                    else
                        let dto = { Grace.Types.Reminder.ReminderDto.Default with ReminderId = id; ActorName = "synthetic-item" }
                        Task.FromResult(Ok(GraceReturnValue.Create dto "get-test")))

            let code, output = capture (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())
            requested |> should equal (string id)
            code |> should equal (if failed then -1 else 0)
            checkOutput output "ActorName" format selected failed

    /// Selecting the name must not print the token or the rest of the human summary.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    let ``fabricated token creation projects only the requested name`` (format: string) =
        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "authenticate"
                    "token"
                    "create"
                    "--name"
                    "test"
                    "--output"
                    format
                    "--select"
                    "Summary.Name"
                |]
            )

        Assert.That(parsed.Errors, Is.Empty)

        let created: Grace.Types.PersonalAccessToken.PersonalAccessTokenCreated =
            {
                Token = "synthetic-private-value"
                Summary =
                    {
                        TokenId = Guid.NewGuid()
                        Name = "synthetic-item"
                        CreatedAt = NodaTime.Instant.FromUnixTimeSeconds(1L)
                        ExpiresAt = None
                        LastUsedAt = None
                        RevokedAt = None
                    }
            }

        let code, output = capture (fun () -> Auth.renderCreatedToken parsed (GraceReturnValue.Create created "get-test"))
        code |> should equal 0
        checkOutput output "Name" format true false
