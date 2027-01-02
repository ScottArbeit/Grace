namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.SDK
open Grace.Shared
open NUnit.Framework
open System

/// Checks the parent columns using only the Branches returned in one listing.
[<TestFixture>]
module RepositoryBranchTableTests =
    open Grace.Types.Branch
    open Grace.Types.Reference

    /// A count limit can omit a parent while leaving other families in the same result.
    [<Test>]
    let ``get-branches keeps rows with missing parents and compares available promotions`` () =
        let promotion = { ReferenceDto.Default with ReferenceId = Guid.NewGuid() }

        let root = { BranchDto.Default with BranchId = Guid.NewGuid(); BranchName = "main"; LatestPromotion = promotion }

        let child = { BranchDto.Default with BranchId = Guid.NewGuid(); BranchName = "current"; ParentBranchId = root.BranchId; BasedOn = promotion }

        let truncated = { child with BranchId = Guid.NewGuid(); BranchName = "partial"; ParentBranchId = Guid.NewGuid() }
        let behind = { child with BranchId = Guid.NewGuid(); BranchName = "behind"; BasedOn = ReferenceDto.Default }

        let rows =
            Command.Repository.branchTableRows
                [
                    { behind with UpdatedAt = Some(NodaTime.Instant.FromUtc(2026, 1, 3, 0, 0)) }
                    { truncated with UpdatedAt = Some(NodaTime.Instant.FromUtc(2026, 1, 1, 0, 0)) }
                    { root with UpdatedAt = Some(NodaTime.Instant.FromUtc(2026, 1, 4, 0, 0)) }
                    { child with UpdatedAt = Some(NodaTime.Instant.FromUtc(2026, 1, 2, 0, 0)) }
                ]
            |> Seq.map (fun (branch, parentName, latest) -> branch.BranchName, parentName, latest)
            |> Seq.toList

        let expected =
            [
                "partial", "unknown", None
                "current", "main", Some true
                "behind", "main", Some false
                "main", "root", Some false
            ]

        Assert.That(rows, Is.EqualTo(box expected))

/// Groups command parsing coverage for the CLI test project.
[<TestFixture>]
[<NonParallelizable>]
module CommandParsingTests =
    /// Parses a Repository policy without invoking the command.
    let private parseThreshold (threshold: string) =
        GraceCommand.fullRootCommand.Value.Parse(
            [|
                "repository"
                "set-conflict-resolution-policy"
                "--conflict-resolution-policy"
                "ConflictsAllowed"
                if threshold <> "" then
                    $"--confidence-threshold={threshold}"
            |]
        )

    /// A decimal comma must retain its fractional value.
    [<Test; SetCulture("de-DE")>]
    let ``repository reads localized confidence threshold`` () =
        let result = parseThreshold "0,1"
        result.Errors.Count |> should equal 0
        result.GetValue<float32>("--confidence-threshold") |> should equal 0.1f

    /// The German grouping separator must not change a fraction into a whole number.
    [<Test; SetCulture("de-DE")>]
    let ``repository rejects grouped confidence threshold`` () =
        let result = parseThreshold "0.1"
        result.Errors.Count |> should equal 1
        result.Errors[0].Message |> should contain "confidence threshold"

    /// Checks the parsed value at both bounds, inside the range, and when omitted.
    [<SetCulture("en-US")>]
    [<TestCase("0", 0.0f)>]
    [<TestCase("0.45", 0.45f)>]
    [<TestCase("1", 1.0f)>]
    [<TestCase("", 0.8f)>]
    let ``repository preserves valid confidence thresholds`` (threshold: string, expected: float32) =
        let result = parseThreshold threshold
        result.Errors.Count |> should equal 0
        result.GetValue<float32>("--confidence-threshold") |> should equal expected

    /// Checks that invalid thresholds produce a single parser diagnostic.
    [<SetCulture("en-US")>]
    [<TestCase("0,1")>]
    [<TestCase("-0.1")>]
    [<TestCase("1.1")>]
    [<TestCase("NaN")>]
    [<TestCase("Infinity")>]
    [<TestCase("-Infinity")>]
    let ``repository rejects invalid confidence thresholds`` (threshold: string) =
        let result = parseThreshold threshold

        result.Errors.Count |> should equal 1
        result.Errors[0].Message |> should contain "confidence threshold"

    /// Parses arguments after applying the selected platform output-value policy.
    let private parseWithOutputPolicy isCaseInsensitive args =
        GraceCommand.normalizeOutputArguments args isCaseInsensitive
        |> GraceCommand.fullRootCommand.Value.Parse

    /// Verifies that direct lowercase verbose output selects the existing Verbose behavior.
    [<Test>]
    let ``direct lowercase verbose output selects Verbose behavior`` () =
        let parseResult = parseWithOutputPolicy true [| "branch"; "get"; "--output"; "verbose" |]

        parseResult.Errors.Count |> should equal 0
        parseResult |> Common.verbose |> should equal true

    /// Verifies that unknown output values retain native canonical parser diagnostics.
    [<Test>]
    let ``unknown output value retains native parser error`` () =
        let parseResult = parseWithOutputPolicy true [| "branch"; "get"; "--output=Jsonish" |]

        parseResult.Errors.Count |> should equal 1

        parseResult.Errors[0].Message |> should contain "Jsonish"

        parseResult.Errors[0].Message |> should contain "Normal"

        parseResult.Errors[0].Message |> should contain "Verbose"

    /// Use a case-sensitive option even on Windows, where the shared root accepts mixed-case output values.
    [<Test>]
    let ``case-sensitive output policy retains exact-case parser behavior`` () =
        let root = System.CommandLine.RootCommand()
        root.Options.Add(Common.Options.createOutputOption false)

        let parseResult =
            GraceCommand.normalizeOutputArguments [| "--output"; "verbose" |] false
            |> root.Parse

        parseResult.Errors.Count |> should equal 1

        parseResult.Errors[0].Message |> should contain "verbose"

    /// Runs the supplied action with environment variable applied.
    let private withEnvironmentVariable (name: string) (value: string option) (action: unit -> unit) =
        let original = Environment.GetEnvironmentVariable(name)

        try
            Environment.SetEnvironmentVariable(name, value |> Option.toObj)
            action ()
        finally
            Environment.SetEnvironmentVariable(name, original)

    /// Verifies that SDK POST requests can resolve Grace Server without repository configuration.
    [<Test>]
    let ``SDK server URI prefers GRACE_SERVER_URI`` () =
        withEnvironmentVariable Constants.EnvironmentVariables.GraceServerUri (Some "https://grace.example.test") (fun () ->
            Grace.SDK.Common.resolveGraceServerUri ()
            |> should equal "https://grace.example.test")

    /// Verifies that resolve invocation source prefers explicit source over environment.
    [<Test>]
    let ``resolveInvocationSource prefers explicit source over environment`` () =
        withEnvironmentVariable Common.SourceEnvironmentVariableName (Some "env-source") (fun () ->
            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--source"; "explicit-source"; "history"; "show" |])

            parseResult.Errors.Count |> should equal 0

            Common.resolveInvocationSource parseResult
            |> should equal (Some "explicit-source"))

    /// Verifies that resolve invocation source falls back to environment.
    [<Test>]
    let ``resolveInvocationSource falls back to environment`` () =
        withEnvironmentVariable Common.SourceEnvironmentVariableName (Some "env-source") (fun () ->
            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "history"; "show" |])
            parseResult.Errors.Count |> should equal 0

            Common.resolveInvocationSource parseResult |> should equal (Some "env-source"))

    /// Verifies that history show accepts source filter option.
    [<Test>]
    let ``history show accepts source filter option`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "history"; "show"; "--source"; "codex" |])

        parseResult.Errors.Count |> should equal 0

    /// Builds grant role args test data used to exercise CLI program behavior.
    let private grantRoleArgs roleId =
        [|
            "authorize"
            "grant-role"
            "--principal-type"
            "User"
            "--principal-id"
            "user-1"
            "--role"
            roleId
        |]

    /// Builds revoke role args test data used to exercise CLI program behavior.
    let private revokeRoleArgs roleId =
        [|
            "authorize"
            "revoke-role"
            "--principal-type"
            "User"
            "--principal-id"
            "user-1"
            "--role"
            roleId
        |]

    /// Builds revoke role args with scope test data used to exercise CLI program behavior.
    let private revokeRoleArgsWithScope roleId scopeArgs = Array.append (revokeRoleArgs roleId) scopeArgs

    /// Verifies that authorize role commands accept canonical role ids.
    [<TestCase("RepositoryReader")>]
    [<TestCase("repositoryreader")>]
    let ``authorize role commands accept canonical role ids`` roleId =
        let grantParseResult = GraceCommand.fullRootCommand.Value.Parse(grantRoleArgs roleId)
        grantParseResult.Errors.Count |> should equal 0

        let revokeParseResult = GraceCommand.fullRootCommand.Value.Parse(revokeRoleArgs roleId)
        revokeParseResult.Errors.Count |> should equal 0

    /// Verifies that authorize grant role rejects stale short role ids.
    [<TestCase("OrgAdmin")>]
    [<TestCase("rEpOaDmIn")>]
    [<TestCase("ApprovalResponder")>]
    let ``authorize grant role rejects stale short role ids`` roleId =
        let grantParseResult = GraceCommand.fullRootCommand.Value.Parse(grantRoleArgs roleId)
        grantParseResult.Errors.Count |> should equal 1

    /// Verifies that authorize revoke role allows stale role ids when explicit scope is supplied.
    [<TestCase("OrgAdmin")>]
    [<TestCase("ApprovalResponder")>]
    let ``authorize revoke role allows stale role ids when explicit scope is supplied`` roleId =
        let repositoryId = Guid.NewGuid()

        let revokeParseResult = GraceCommand.fullRootCommand.Value.Parse(revokeRoleArgsWithScope roleId [| "--repository-id"; repositoryId.ToString() |])

        revokeParseResult.Errors.Count |> should equal 0

        match Command.Access.deriveScopeKindForRevoke revokeParseResult roleId with
        | Ok scopeKind -> scopeKind |> should equal "repository"
        | Error error -> Assert.Fail($"Expected stale role revoke scope derivation to succeed, but got {error}.")

    /// Verifies that authorize revoke role rejects stale role ids without explicit scope.
    [<TestCase("OrgAdmin")>]
    [<TestCase("ApprovalResponder")>]
    let ``authorize revoke role rejects stale role ids without explicit scope`` roleId =
        let revokeParseResult = GraceCommand.fullRootCommand.Value.Parse(revokeRoleArgs roleId)
        revokeParseResult.Errors.Count |> should equal 0

        match Command.Access.deriveScopeKindForRevoke revokeParseResult roleId with
        | Ok scopeKind -> Assert.Fail($"Expected stale role revoke without explicit scope to fail, but got {scopeKind}.")
        | Error error -> error.Error |> should contain "explicit scope"

    /// Verifies that authorize grant no longer accepts explicit scope option.
    [<Test>]
    let ``authorize grant no longer accepts explicit scope option`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| yield! grantRoleArgs "RepositoryReader"; "--scope"; "repo" |])

        parseResult.Errors.Count |> should be (greaterThan 0)

    /// Verifies that authenticate command group accepts authn alias.
    [<Test>]
    let ``authenticate command group accepts authn alias`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authn"; "status" |])
        parseResult.Errors.Count |> should equal 0

    /// Verifies that authorize command group accepts authz alias.
    [<Test>]
    let ``authorize command group accepts authz alias`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(grantRoleArgs "RepositoryReader" |> Array.updateAt 0 "authz")

        parseResult.Errors.Count |> should equal 0

    /// Verifies that authorize can command parses user oriented repo and path checks.
    [<Test>]
    let ``authorize can command parses user oriented repo and path checks`` () =
        let readRepo = GraceCommand.fullRootCommand.Value.Parse([| "authz"; "can"; "read"; "repo" |])
        readRepo.Errors.Count |> should equal 0

        let pathRead = GraceCommand.fullRootCommand.Value.Parse([| "authz"; "can"; "read"; "path"; "--path"; "src/Grace.CLI/Program.CLI.fs" |])

        pathRead.Errors.Count |> should equal 0

    /// Verifies that old auth and access command groups are not accepted.
    [<TestCase("auth", "status")>]
    [<TestCase("access", "list-roles")>]
    let ``old auth and access command groups are not accepted`` commandGroup commandName =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| commandGroup; commandName |])

        parseResult.Errors.Count |> should be (greaterThan 0)


namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Types.Common
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading

/// Groups help does not read config coverage for the CLI test project.
[<NonParallelizable>]
module HelpDoesNotReadConfigTests =
    /// Sets ansi console output needed by the test scenario.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Runs with captured output for test scenarios.
    let private runWithCapturedOutput (args: string array) =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            let exitCode = TestUserDirectory.runMain args
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

    /// Runs with captured stdout and stderr for test scenarios.
    let private runWithCapturedStdoutAndStderr (args: string array) =
        use standardOutWriter = new StringWriter()
        use standardErrorWriter = new StringWriter()
        let originalOut = Console.Out
        let originalError = Console.Error

        try
            Console.SetOut(standardOutWriter)
            Console.SetError(standardErrorWriter)
            setAnsiConsoleOutput standardOutWriter
            let exitCode = TestUserDirectory.runMain args
            exitCode, standardOutWriter.ToString(), standardErrorWriter.ToString()
        finally
            Console.SetOut(originalOut)
            Console.SetError(originalError)
            setAnsiConsoleOutput originalOut

    /// Parses json output for test assertions.
    let private parseJsonOutput (output: string) =
        output.TrimStart().StartsWith("{", StringComparison.Ordinal)
        |> should equal true

        JsonDocument.Parse(output)

    /// Asserts that json error output matches the expected contract.
    let private assertJsonErrorOutput (standardOut: string) =
        use document = parseJsonOutput standardOut
        let rootElement = document.RootElement
        let error = rootElement.GetProperty("Error").GetString()

        error |> should not' (equal String.Empty)

        standardOut |> should not' (contain "Exception in isOutputFormat")

        standardOut |> should not' (contain "graceconfig.json is not found")

        standardOut |> should not' (contain "Elapsed:")

        error

    /// Asserts that grace envelope matches the expected contract.
    let private assertGraceEnvelope (output: string) =
        use document = parseJsonOutput output
        let rootElement = document.RootElement

        rootElement.GetProperty("ReturnValue").ValueKind
        |> should equal JsonValueKind.Object

        rootElement.GetProperty("EventTime").ValueKind
        |> should equal JsonValueKind.String

        rootElement.GetProperty("CorrelationId").ValueKind
        |> should equal JsonValueKind.String

        rootElement.GetProperty("Properties").ValueKind
        |> should equal JsonValueKind.Array

        rootElement.Clone()

    /// Asserts that grace error envelope on clean streams matches the expected contract.
    let private assertGraceErrorEnvelopeOnCleanStreams (standardOut: string) (standardError: string) =
        standardError |> should equal String.Empty
        let error = assertJsonErrorOutput standardOut

        standardOut.TrimStart().StartsWith("{", StringComparison.Ordinal)
        |> should equal true

        error

    /// Runs the supplied action with file backup applied.
    let private withFileBackup (path: string) (action: unit -> unit) =
        let directory = Path.GetDirectoryName(path)

        if not (String.IsNullOrWhiteSpace(directory)) then
            Directory.CreateDirectory(directory) |> ignore

        let backupPath = Path.Combine(Path.GetTempPath(), $"grace-cli-test-backup-{Guid.NewGuid():N}")
        let existed = File.Exists(path)

        if existed then
            File.Copy(path, backupPath, true)

        try
            action ()
        finally
            if existed then
                File.Copy(backupPath, path, true)
                File.Delete(backupPath)
            elif File.Exists(path) then
                File.Delete(path)

    /// Captures plain stdout and stderr even when GitHub Actions enables ANSI colors.
    let private captureStdoutAndStderr (action: unit -> unit) =
        use standardOutWriter = new StringWriter()
        use standardErrorWriter = new StringWriter()
        let originalOut = Console.Out
        let originalError = Console.Error
        let originalConsole = AnsiConsole.Console

        try
            Console.SetOut(standardOutWriter)
            Console.SetError(standardErrorWriter)
            let settings = AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput(standardOutWriter))
            settings.Enrichment <- ProfileEnrichment(UseDefaultEnrichers = false)
            AnsiConsole.Console <- AnsiConsole.Create(settings)
            action ()
            standardOutWriter.ToString(), standardErrorWriter.ToString()
        finally
            Console.SetOut(originalOut)
            Console.SetError(originalError)
            AnsiConsole.Console <- originalConsole

    /// Captures output produced by the action.
    let private captureOutput (action: unit -> unit) =
        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, _ = captureStdoutAndStderr action
        standardOut


    /// Runs the supplied action with temp dir applied.
    let private withTempDir (action: string -> unit) =
        let tempDir = Path.Combine(Path.GetTempPath(), $"grace-cli-tests-{Guid.NewGuid():N}")
        Directory.CreateDirectory(tempDir) |> ignore
        let originalDir = Environment.CurrentDirectory

        try
            Environment.CurrentDirectory <- tempDir
            resetConfiguration ()
            action tempDir
        finally
            Environment.CurrentDirectory <- originalDir
            resetConfiguration ()

            if Directory.Exists(tempDir) then
                try
                    Directory.Delete(tempDir, true)
                with _ ->
                    ()

    /// Writes invalid config needed by the test scenario.
    let private writeInvalidConfig (root: string) =
        let graceDir = Path.Combine(root, ".grace")
        Directory.CreateDirectory(graceDir) |> ignore
        File.WriteAllText(Path.Combine(graceDir, "graceconfig.json"), "not json")

    /// Writes valid config needed by the test scenario.
    let private writeValidConfig (root: string) (ownerId: Guid) (orgId: Guid) (repoId: Guid) (branchId: Guid) =
        let graceDir = Path.Combine(root, ".grace")
        Directory.CreateDirectory(graceDir) |> ignore
        let config = GraceConfiguration()
        config.OwnerId <- ownerId
        config.OrganizationId <- orgId
        config.RepositoryId <- repoId
        config.BranchId <- branchId
        let json = serialize config
        File.WriteAllText(Path.Combine(graceDir, "graceconfig.json"), json)

    /// Writes valid config with deterministic ids needed by the test scenario.
    let private writeValidConfigWithDeterministicIds (root: string) =
        writeValidConfig
            root
            (Guid.Parse("11111111-1111-1111-1111-111111111111"))
            (Guid.Parse("22222222-2222-2222-2222-222222222222"))
            (Guid.Parse("33333333-3333-3333-3333-333333333333"))
            (Guid.Parse("44444444-4444-4444-4444-444444444444"))

    /// Verifies that authz show explicit repository scope does not include configured branch.
    [<Test>]
    let ``authz show explicit repository scope does not include configured branch`` () =
        withTempDir (fun root ->
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let configuredRepositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let configuredBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let requestedRepositoryId = Guid.Parse("55555555-5555-5555-5555-555555555555")

            writeValidConfig root ownerId organizationId configuredRepositoryId configuredBranchId

            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authz"; "show"; "--repository-id"; requestedRepositoryId.ToString() |])

            parseResult.Errors.Count |> should equal 0

            let graceIds = Access.normalizeShowRoleAssignmentIds parseResult

            graceIds.OwnerId |> should equal ownerId

            graceIds.OrganizationId |> should equal organizationId

            graceIds.RepositoryId |> should equal requestedRepositoryId

            graceIds.RepositoryIdString |> should equal (requestedRepositoryId.ToString())

            graceIds.BranchId |> should equal BranchId.Empty

            graceIds.BranchIdString |> should equal String.Empty

            graceIds.HasBranch |> should equal false)

    /// Verifies that authz show explicit owner scope does not include configured child ids.
    [<Test>]
    let ``authz show explicit owner scope does not include configured child ids`` () =
        withTempDir (fun root ->
            let configuredOwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let configuredOrganizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let configuredRepositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let configuredBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let requestedOwnerId = Guid.Parse("66666666-6666-6666-6666-666666666666")

            writeValidConfig root configuredOwnerId configuredOrganizationId configuredRepositoryId configuredBranchId

            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authz"; "show"; "--owner-id"; requestedOwnerId.ToString() |])

            parseResult.Errors.Count |> should equal 0

            let graceIds = Access.normalizeShowRoleAssignmentIds parseResult

            graceIds.OwnerId |> should equal requestedOwnerId

            graceIds.OrganizationId |> should equal OrganizationId.Empty

            graceIds.RepositoryId |> should equal RepositoryId.Empty

            graceIds.BranchId |> should equal BranchId.Empty
            graceIds.HasOrganization |> should equal false
            graceIds.HasRepository |> should equal false
            graceIds.HasBranch |> should equal false)

    /// Verifies that a system permission preflight does not require repository-local Grace configuration.
    [<Test>]
    let ``authz check system scope does not require graceconfig`` () =
        withTempDir (fun _ ->
            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authorize"; "check"; "--resource"; "system"; "--operation"; "SystemAdmin" |])

            parseResult.Errors.Count |> should equal 0

            let graceIds = Command.Access.normalizeCheckPermissionIds parseResult "system"

            graceIds.HasOwner |> should equal false
            graceIds.HasOrganization |> should equal false
            graceIds.HasRepository |> should equal false
            graceIds.HasBranch |> should equal false)

    /// Verifies that authorize revoke role rejects stale role ids with only configured scope.
    [<Test>]
    let ``authorize revoke role rejects stale role ids with only configured scope`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let roleId = "OrgAdmin"

            let revokeParseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "authorize"
                        "revoke-role"
                        "--principal-type"
                        "User"
                        "--principal-id"
                        "user-1"
                        "--role"
                        roleId
                    |]
                )

            revokeParseResult.Errors.Count |> should equal 0

            match Command.Access.deriveScopeKindForRevoke revokeParseResult roleId with
            | Ok scopeKind -> Assert.Fail($"Expected stale role revoke with only configured scope to fail, but got {scopeKind}.")
            | Error error -> error.Error |> should contain "explicit scope")

    /// Verifies that authz can explicit owner scope does not include configured child ids.
    [<Test>]
    let ``authz can explicit owner scope does not include configured child ids`` () =
        withTempDir (fun root ->
            let configuredOwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let configuredOrganizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let configuredRepositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let configuredBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let requestedOwnerId = Guid.Parse("66666666-6666-6666-6666-666666666666")

            writeValidConfig root configuredOwnerId configuredOrganizationId configuredRepositoryId configuredBranchId

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "authz"
                        "can"
                        "read"
                        "branch"
                        "--owner-id"
                        requestedOwnerId.ToString()
                    |]
                )

            parseResult.Errors.Count |> should equal 0

            let graceIds = Command.Access.normalizeCanPermissionIds parseResult

            graceIds.OwnerId |> should equal requestedOwnerId

            graceIds.OrganizationId |> should equal OrganizationId.Empty

            graceIds.RepositoryId |> should equal RepositoryId.Empty

            graceIds.BranchId |> should equal BranchId.Empty
            graceIds.HasOrganization |> should equal false
            graceIds.HasRepository |> should equal false
            graceIds.HasBranch |> should equal false)

    /// Verifies that authz can explicit organization scope does not include configured repository or branch.
    [<Test>]
    let ``authz can explicit organization scope does not include configured repository or branch`` () =
        withTempDir (fun root ->
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let configuredOrganizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let configuredRepositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let configuredBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let requestedOrganizationId = Guid.Parse("77777777-7777-7777-7777-777777777777")

            writeValidConfig root ownerId configuredOrganizationId configuredRepositoryId configuredBranchId

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "authz"
                        "can"
                        "read"
                        "branch"
                        "--organization-id"
                        requestedOrganizationId.ToString()
                    |]
                )

            parseResult.Errors.Count |> should equal 0

            let graceIds = Command.Access.normalizeCanPermissionIds parseResult

            graceIds.OwnerId |> should equal ownerId

            graceIds.OrganizationId |> should equal requestedOrganizationId

            graceIds.RepositoryId |> should equal RepositoryId.Empty

            graceIds.BranchId |> should equal BranchId.Empty
            graceIds.HasRepository |> should equal false
            graceIds.HasBranch |> should equal false)

    /// Verifies that authz can explicit repository scope does not include configured branch.
    [<Test>]
    let ``authz can explicit repository scope does not include configured branch`` () =
        withTempDir (fun root ->
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let configuredRepositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let configuredBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let requestedRepositoryId = Guid.Parse("55555555-5555-5555-5555-555555555555")

            writeValidConfig root ownerId organizationId configuredRepositoryId configuredBranchId

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "authz"
                        "can"
                        "read"
                        "branch"
                        "--repository-id"
                        requestedRepositoryId.ToString()
                    |]
                )

            parseResult.Errors.Count |> should equal 0

            let graceIds = Command.Access.normalizeCanPermissionIds parseResult

            graceIds.OwnerId |> should equal ownerId

            graceIds.OrganizationId |> should equal organizationId

            graceIds.RepositoryId |> should equal requestedRepositoryId

            graceIds.BranchId |> should equal BranchId.Empty
            graceIds.HasBranch |> should equal false)

    /// Verifies that authz can explicit branch scope keeps configured parent ids.
    [<Test>]
    let ``authz can explicit branch scope keeps configured parent ids`` () =
        withTempDir (fun root ->
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let configuredBranchId = Guid.Parse("44444444-4444-4444-4444-444444444444")
            let requestedBranchId = Guid.Parse("88888888-8888-8888-8888-888888888888")

            writeValidConfig root ownerId organizationId repositoryId configuredBranchId

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "authz"
                        "can"
                        "read"
                        "branch"
                        "--branch-id"
                        requestedBranchId.ToString()
                    |]
                )

            parseResult.Errors.Count |> should equal 0

            let graceIds = Command.Access.normalizeCanPermissionIds parseResult

            graceIds.OwnerId |> should equal ownerId

            graceIds.OrganizationId |> should equal organizationId

            graceIds.RepositoryId |> should equal repositoryId

            graceIds.BranchId |> should equal requestedBranchId)

    /// Verifies that authz can config only branch scope keeps configured branch id.
    [<Test>]
    let ``authz can config-only branch scope keeps configured branch id`` () =
        withTempDir (fun root ->
            let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
            let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
            let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
            let branchId = Guid.Parse("44444444-4444-4444-4444-444444444444")

            writeValidConfig root ownerId organizationId repositoryId branchId

            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authz"; "can"; "read"; "branch" |])

            parseResult.Errors.Count |> should equal 0

            let graceIds = Command.Access.normalizeCanPermissionIds parseResult

            graceIds.OwnerId |> should equal ownerId

            graceIds.OrganizationId |> should equal organizationId

            graceIds.RepositoryId |> should equal repositoryId
            graceIds.BranchId |> should equal branchId)

    /// Adds lifecycle headers to the test fixture.
    let private addLifecycleHeaders
        (response: HttpResponseMessage)
        (status: string)
        (unsupportedAfter: string)
        (minimumVersion: string)
        (recommendedVersion: string option)
        (updateUrl: string)
        =
        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleStatusHeaderKey, status)
        |> ignore

        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleUnsupportedAfterHeaderKey, unsupportedAfter)
        |> ignore

        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleMinimumVersionHeaderKey, minimumVersion)
        |> ignore

        match recommendedVersion with
        | Some value ->
            response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleRecommendedVersionHeaderKey, value)
            |> ignore
        | None -> ()

        response.Headers.TryAddWithoutValidation(Constants.SdkLifecycleUpdateUrlHeaderKey, updateUrl)
        |> ignore

    /// Builds lifecycle properties test data used to exercise CLI program behavior.
    let private lifecycleProperties status =
        use response = new HttpResponseMessage(HttpStatusCode.OK)

        addLifecycleHeaders response status "2026-12-01" "0.1.0" (Some "0.2.0") "https://github.com/ScottArbeit/Grace/releases"

        match ClientIdentity.parseLifecycleDiagnostics response with
        | Some diagnostics -> ClientIdentity.lifecycleDiagnosticsToProperties diagnostics
        | None -> Dictionary<string, obj>()

    /// Verifies that help works with invalid config.
    [<Test>]
    let ``help works with invalid config`` () =
        withTempDir (fun root ->
            writeInvalidConfig root

            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, _ = runWithCapturedOutput [| "authorize"; "grant-role"; "-h" |]

            exitCode |> should equal 0)

    /// Verifies that help shows symbolic defaults.
    [<Test>]
    let ``help shows symbolic defaults`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "authorize"; "grant-role"; "-h" |]

            exitCode |> should equal 0

            output |> should contain "[default: current OwnerId]"

            output |> should contain "[default: current OrganizationId]"

            output |> should contain "[default: current RepositoryId]"

            output |> should contain "[default: current BranchId]"

            output |> should contain "[default: new NanoId]")

    /// Verifies that create help rewrites empty guid defaults.
    [<Test>]
    let ``create help rewrites empty guid defaults`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "repository"; "create"; "-h" |]

            exitCode |> should equal 0

            output |> should contain "[default: current OwnerId]"

            output |> should contain "[default: current OrganizationId]"

            output |> should contain "[default: new Guid]"

            output |> should not' (contain "00000000-0000-0000-0000-0000000000000"))

    /// Verifies that schema emits registry derived json without requiring config.
    [<Test>]
    let ``schema emits registry-derived json without requiring config`` () =
        withTempDir (fun root ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "repository"; "init"; "--schema" |]

            exitCode |> should equal 0

            use document = JsonDocument.Parse(output)
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal "schema"

            rootElement.GetProperty("ContractVersion").GetString()
            |> should equal "cli-json-v1"

            rootElement.GetProperty("Command").GetProperty("Id").GetString()
            |> should equal "repository.init"

            rootElement.GetProperty("Support").GetProperty("JsonOutput").GetString()
            |> should equal "Supported"

            rootElement.GetProperty("Support").GetProperty("Select").GetBoolean()
            |> should equal true

            /// Captures whether the retired audit-era registry block is still emitted.
            let mutable registry = Unchecked.defaultof<JsonElement>

            rootElement.TryGetProperty("Registry", &registry) |> should equal false

            rootElement.GetProperty("Schema").GetProperty("Status").GetString()
            |> should equal "schema-ready"

            rootElement.GetProperty("Schema").GetProperty("SuccessSchema").GetProperty("properties").GetProperty("ReturnValue").ValueKind
            |> should equal JsonValueKind.Object

            Directory.Exists(Path.Combine(root, ".grace")) |> should equal false)

    /// Verifies that schema reports migration-required commands as lacking a stable envelope and --select support.
    [<Test>]
    let ``schema reports migration-required command support`` () =
        withTempDir (fun _ ->
            let exitCode, output = runWithCapturedOutput [| "branch"; "switch"; "--schema" |]

            exitCode |> should equal 0

            use document = JsonDocument.Parse(output)
            let support = document.RootElement.GetProperty("Support")

            support.GetProperty("JsonOutput").GetString()
            |> should equal "MigrationRequired"

            support.GetProperty("Select").GetBoolean() |> should equal false

            document.RootElement.GetProperty("Schema").GetProperty("Status").GetString()
            |> should equal "metadata-incomplete")

    /// Verifies that schema reports watch as conditional JSON output that still accepts --select.
    [<Test>]
    let ``schema reports watch as conditional JSON output`` () =
        withTempDir (fun _ ->
            let exitCode, output = runWithCapturedOutput [| "watch"; "--schema" |]

            exitCode |> should equal 0

            use document = JsonDocument.Parse(output)
            let support = document.RootElement.GetProperty("Support")

            support.GetProperty("JsonOutput").GetString() |> should equal "Conditional"

            support.GetProperty("Select").GetBoolean() |> should equal true)

    /// Verifies that examples emit registry derived json and ignore output mode.
    [<Test>]
    let ``examples emit registry-derived json and ignore output mode`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "authenticate"; "logout"; "--examples" |]

            exitCode |> should equal 0

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal "examples"

            rootElement.GetProperty("Command").GetProperty("Id").GetString()
            |> should equal "authenticate.logout"

            let examples = rootElement.GetProperty("Examples")
            examples.GetArrayLength() |> should equal 2

            examples[0].GetProperty("Document").GetProperty("ReturnValue").GetString()
            |> should equal "example")

    /// Verifies that root login alias preserves preceding global options for schema introspection.
    [<Test>]
    let ``root login alias preserves preceding global options for schema introspection`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "login"; "--schema" |]

            exitCode |> should equal 0

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal "schema"

            rootElement.GetProperty("Command").GetProperty("Id").GetString()
            |> should equal "authenticate.login")

    /// Verifies that root logout alias preserves preceding global options for examples introspection.
    [<Test>]
    let ``root logout alias preserves preceding global options for examples introspection`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "logout"; "--examples" |]

            exitCode |> should equal 0

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal "examples"

            rootElement.GetProperty("Command").GetProperty("Id").GetString()
            |> should equal "authenticate.logout")

    /// Verifies that examples for existing DTO results emit a successful Grace envelope.
    [<Test>]
    let ``examples for DTO results emit type-derived success envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "workitem"; "show"; "--examples" |]

            exitCode |> should equal 0

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal "examples"

            let examples = rootElement.GetProperty("Examples")

            examples[0].GetProperty("Name").GetString()
            |> should equal "success-envelope-shape"

            examples[0].GetProperty("Document").GetProperty("ReturnValue").GetProperty("WorkItemId").ValueKind
            |> should equal JsonValueKind.String

            examples[0].GetProperty("Document").GetProperty("Properties").ValueKind
            |> should equal JsonValueKind.Array)

    /// Verifies that nested command schema resolves full command id.
    [<Test>]
    let ``nested command schema resolves full command id`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output =
                runWithCapturedOutput
                    [|
                        "workitem"
                        "attachments"
                        "add"
                        "42"
                        "--type"
                        "summary"
                        "--text"
                        "content"
                        "--schema"
                    |]

            exitCode |> should equal 0

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal "schema"

            rootElement.GetProperty("Command").GetProperty("Id").GetString()
            |> should equal "workitem.attachments.add")

    /// Verifies that introspection options read from a response file describe the command instead of running its handler.
    /// The parser takes the option after `--source` as its value, and that must not run the handler either.
    [<TestCase("--schema", "schema")>]
    [<TestCase("--examples", "examples")>]
    [<TestCase("--source\n--schema", "schema")>]
    [<TestCase("--source\n--examples", "examples")>]
    let ``response file introspection describes alias list instead of running it`` (responseFileText: string, expectedKind: string) =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "introspection.rsp")
            File.WriteAllText(responseFile, responseFileText)

            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "alias"; "list"; $"@{responseFile}" |]

            standardOut |> should not' (contain "Grace command")

            exitCode |> should equal 0
            standardError |> should equal String.Empty

            use document = parseJsonOutput standardOut
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal expectedKind

            rootElement.GetProperty("Command").GetProperty("Id").GetString()
            |> should equal "alias.list")

    /// Verifies that a value attached to an introspection option stays an ordinary parser error.
    [<TestCase("--schema=true", "true")>]
    [<TestCase("--examples=false", "false")>]
    let ``attached introspection value keeps the parser error`` (argument: string, rejectedValue: string) =
        withTempDir (fun _ ->
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "alias"; "list"; argument |]

            exitCode |> should equal 1

            standardError.Trim()
            |> should equal $"Unrecognized command or argument '{rejectedValue}'."

            standardOut |> should contain "alias list [options]")

    /// Verifies that `--` in a response file still ends the options, so a later `--schema` is an unmatched argument.
    [<Test>]
    let ``response file schema after terminator keeps the parser error`` () =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "terminated.rsp")
            File.WriteAllText(responseFile, "--\n--schema")

            let exitCode, standardOut, _ = runWithCapturedStdoutAndStderr [| "alias"; "list"; $"@{responseFile}" |]

            exitCode |> should equal 1

            standardOut |> should contain "alias list [options]")

    /// Verifies that `--schema` never runs the handler when the preceding option is missing its value.
    [<Test>]
    let ``schema after source without a value describes alias list instead of running it`` () =
        withTempDir (fun _ ->
            let exitCode, output = runWithCapturedOutput [| "alias"; "list"; "--source"; "--schema" |]

            output |> should not' (contain "Grace command")

            exitCode |> should equal 0

            use document = parseJsonOutput output

            document.RootElement.GetProperty("Kind").GetString() |> should equal "schema")

    /// Verifies that set-status machine-readable introspection resolves the renamed command without runtime setup.
    [<TestCase("--schema", "schema")>]
    [<TestCase("--examples", "examples")>]
    let ``workitem set-status introspection is inert and uses the renamed identity`` (introspectionOption: string, expectedKind: string) =
        withTempDir (fun root ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "workitem"; "set-status"; "42"; "--status"; "Done"; introspectionOption |]

            exitCode |> should equal 0

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Kind").GetString() |> should equal expectedKind

            rootElement.GetProperty("Command").GetProperty("Id").GetString()
            |> should equal "workitem.set-status"

            Directory.Exists(Path.Combine(root, ".grace")) |> should equal false)

    /// Verifies that attachment help and machine-readable introspection never execute the mutation handler.
    [<TestCase("--help")>]
    [<TestCase("--schema")>]
    [<TestCase("--examples")>]
    let ``workitem attachments add help schema and examples are inert`` (introspectionOption: string) =
        withTempDir (fun root ->
            let args =
                if introspectionOption = "--help" then
                    [| "workitem"; "attachments"; "add"; introspectionOption |]
                else
                    [|
                        "workitem"
                        "attachments"
                        "add"
                        "42"
                        "--type"
                        "summary"
                        "--text"
                        "content"
                        introspectionOption
                    |]

            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, _ = runWithCapturedOutput args
            exitCode |> should equal 0

            Directory.Exists(Path.Combine(root, ".grace")) |> should equal false)

    /// Verifies that parser rejection stops attachment creation before local or remote setup begins.
    [<Test>]
    let ``workitem attachments add parse failure is inert`` () =
        withTempDir (fun root ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, _, _ =
                runWithCapturedStdoutAndStderr
                    [|
                        "workitem"
                        "attachments"
                        "add"
                        "42"
                        "--type"
                        "binary"
                        "--text"
                        "content"
                    |]

            exitCode |> should not' (equal 0)

            Directory.Exists(Path.Combine(root, ".grace")) |> should equal false)

    /// Runs `grace --version` and asserts that it reports the running build without touching repository configuration.
    let private assertVersionReportsRunningBuild (configurationFile: string option) =
        let configurationBefore = configurationFile |> Option.map File.ReadAllBytes

        let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--version" |]

        exitCode |> should equal 0
        standardError |> should equal String.Empty

        standardOut.Trim() |> should equal (BuildInfo.current().InformationalVersion)

        match configurationFile, configurationBefore with
        | Some path, Some before -> File.ReadAllBytes(path) |> should equal before
        | _ -> ()

    /// Verifies that `grace --version` reports the running build outside a Repository.
    [<Test>]
    let ``version reports running build without graceconfig`` () =
        withTempDir (fun root ->
            assertVersionReportsRunningBuild None

            Directory.Exists(Path.Combine(root, ".grace")) |> should equal false)

    /// Verifies that `grace --version` reports the running build in a configured Repository.
    [<Test>]
    let ``version reports running build with valid graceconfig`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root
            assertVersionReportsRunningBuild (Some(Path.Combine(root, ".grace", "graceconfig.json"))))

    /// Verifies that `grace --version` reports the running build beside a malformed graceconfig.json.
    [<Test>]
    let ``version reports running build with malformed graceconfig`` () =
        withTempDir (fun root ->
            writeInvalidConfig root
            assertVersionReportsRunningBuild (Some(Path.Combine(root, ".grace", "graceconfig.json"))))

    /// Verifies that root help still advertises `--version`.
    [<Test>]
    let ``root help advertises version option`` () =
        withTempDir (fun _ ->
            let exitCode, standardOut, _ = runWithCapturedStdoutAndStderr [| "--help" |]

            exitCode |> should equal 0
            standardOut |> should contain "--version")

    /// Verifies that a command needing repository configuration still reports missing graceconfig.json.
    [<Test>]
    let ``command needing graceconfig still reports missing configuration`` () =
        withTempDir (fun root ->
            let exitCode, standardOut, _ = runWithCapturedStdoutAndStderr [| "agent"; "work"; "status" |]

            exitCode |> should equal -1
            standardOut |> should contain "graceconfig.json"

            Directory.Exists(Path.Combine(root, ".grace")) |> should equal false)

    /// Matches the start of the refusal from `grace update` in a developer or CI build. Tests run in either kind of build.
    /// Console output wraps, so human-readable tests match only this part.
    let private updateRefusalPattern = @"Grace can't update a (developer|CI) build\."

    /// Verifies that `grace update` and `grace update --check` name the kind of build and fail outside a Repository, inside
    /// one, and beside a malformed graceconfig.json.
    [<TestCase("Normal", "none", false)>]
    [<TestCase("Minimal", "none", false)>]
    [<TestCase("Verbose", "none", false)>]
    [<TestCase("Normal", "valid", false)>]
    [<TestCase("Normal", "malformed", false)>]
    [<TestCase("Normal", "none", true)>]
    [<TestCase("Minimal", "none", true)>]
    [<TestCase("Verbose", "none", true)>]
    [<TestCase("Normal", "valid", true)>]
    [<TestCase("Normal", "malformed", true)>]
    let ``update reports that it is unavailable and fails`` (outputFormat: string, configuration: string, check: bool) =
        withTempDir (fun root ->
            match configuration with
            | "valid" -> writeValidConfigWithDeterministicIds root
            | "malformed" -> writeInvalidConfig root
            | _ -> ()

            let exitCode, standardOut, _ =
                runWithCapturedStdoutAndStderr
                    [|
                        "update"
                        if check then
                            "--check"
                        "--output"
                        outputFormat
                    |]

            exitCode |> should equal -1

            Regex.IsMatch(standardOut, updateRefusalPattern) |> should equal true

            Directory.Exists(Path.Combine(root, ".grace"))
            |> should equal (configuration <> "none"))

    /// Verifies that a failed `grace update` or `grace update --check` writes one JSON error to stdout and nothing to stderr.
    [<TestCase("none", false)>]
    [<TestCase("valid", false)>]
    [<TestCase("malformed", false)>]
    [<TestCase("none", true)>]
    [<TestCase("valid", true)>]
    [<TestCase("malformed", true)>]
    let ``update json failure is one error document on stdout`` (configuration: string, check: bool) =
        withTempDir (fun root ->
            match configuration with
            | "valid" -> writeValidConfigWithDeterministicIds root
            | "malformed" -> writeInvalidConfig root
            | _ -> ()

            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "update"
                        if check then
                            "--check"
                    |]

            exitCode |> should equal -1

            let error = assertGraceErrorEnvelopeOnCleanStreams standardOut standardError

            Regex.IsMatch(error, "^" + updateRefusalPattern) |> should equal true

            error
            |> should endWith "Grace didn't check for updates, and this installation was not changed.")

    /// Verifies that the refusal names the kind of build recorded in the version, using sample versions of each kind.
    [<TestCase("0.2.0-dev.local", "Grace can't update a developer build. This copy of Grace (0.2.0-dev.local) is not a release.")>]
    [<TestCase("0.2.0-dev.local+abcdef1", "Grace can't update a developer build. This copy of Grace (0.2.0-dev.local+abcdef1) is not a release.")>]
    [<TestCase("0.2.0-ci.1234+abcdef1", "Grace can't update a CI build. This copy of Grace (0.2.0-ci.1234+abcdef1) is not a release.")>]
    [<TestCase("0.2.0", "Grace can't update itself in this release.")>]
    [<TestCase("0.2.0+abcdef1", "Grace can't update itself in this release.")>]
    [<TestCase("unknown", "Grace can't update itself in this release.")>]
    let ``update refusal names the kind of build`` (informationalVersion: string, expectedStart: string) =
        GraceCommand.describeUpdateUnavailable informationalVersion
        |> should startWith expectedStart

    /// Verifies that asking about `grace update` or `grace update --check` succeeds without running it.
    [<TestCase("--help", false)>]
    [<TestCase("--schema", false)>]
    [<TestCase("--examples", false)>]
    [<TestCase("--help", true)>]
    [<TestCase("--schema", true)>]
    [<TestCase("--examples", true)>]
    let ``update help and introspection do not run the command`` (option: string, check: bool) =
        withTempDir (fun _ ->
            let exitCode, standardOut, _ =
                runWithCapturedStdoutAndStderr
                    [|
                        "update"
                        if check then
                            "--check"
                        option
                    |]

            exitCode |> should equal 0

            Regex.IsMatch(standardOut, updateRefusalPattern) |> should equal false)

    /// Verifies that only the top-level `update` runs without repository configuration, not other commands named update.
    [<Test>]
    let ``webhook update still requires graceconfig`` () =
        withTempDir (fun _ ->
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "webhook"
                        "update"
                        "--webhook"
                        "11111111-1111-1111-1111-111111111111"
                        "--event"
                        "promotion-set.applied"
                        "--url"
                        "https://example.test/webhook"
                    |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            use document = parseJsonOutput standardOut

            document.RootElement.GetProperty("Error").GetString()
            |> should contain "graceconfig.json")

    /// Verifies that root output json is honored for nested commands before config errors.
    [<Test>]
    let ``root output json is honored for nested commands before config errors`` () =
        let cases =
            [
                [| "agent"; "work"; "status" |]
                [| "approval"; "policy"; "list" |]
                [|
                    "webhook"
                    "delivery"
                    "show"
                    "--delivery"
                    "11111111-1111-1111-1111-111111111111"
                |]
                [|
                    "workitem"
                    "attachments"
                    "add"
                    "123"
                    "--type"
                    "summary"
                    "--text"
                    "summary text"
                |]
            ]

        for commandArgs in cases do
            withTempDir (fun _ ->
                let args = Array.append [| "--output"; "Json" |] commandArgs
                /// Verifies that the CLI program scenario exits with the expected process status.
                let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr args

                exitCode |> should equal -1
                standardError |> should equal String.Empty

                use document = parseJsonOutput standardOut
                let rootElement = document.RootElement

                rootElement.GetProperty("Error").GetString()
                |> should contain "graceconfig.json"

                standardOut |> should not' (contain "Elapsed:")

                standardOut |> should not' (contain "Grace Version Control System"))

    /// Verifies that root schema emits json parse error envelope.
    [<Test>]
    let ``root schema emits json parse error envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "--schema" |]

            exitCode |> should equal -1

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Error").GetString()
            |> should equal "Required command was not provided."

            rootElement.GetProperty("CorrelationId").GetString()
            |> should not' (equal String.Empty))

    /// Verifies that schema and examples together emit json error envelope.
    [<Test>]
    let ``schema and examples together emit json error envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "repository"; "init"; "--schema"; "--examples" |]

            exitCode |> should equal -1

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Error").GetString()
            |> should equal "--schema and --examples cannot be used together.")

    /// Verifies that schema with unknown option emits json parse error envelope.
    [<Test>]
    let ``schema with unknown option emits json parse error envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "repository"; "init"; "--schema"; "--definitely-not-an-option" |]

            exitCode |> should equal -1

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Error").GetString()
            |> should contain "Unrecognized command or argument")

    /// Verifies that schema with invalid output emits json parse error envelope.
    [<Test>]
    let ``schema with invalid output emits json parse error envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput [| "--output"; "Bogus"; "repository"; "init"; "--schema" |]

            exitCode |> should equal -1

            use document = parseJsonOutput output
            let rootElement = document.RootElement

            rootElement.GetProperty("Error").GetString() |> should contain "Bogus")

    /// File names and URLs must remain copyable in the message and in Verbose details.
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    [<TestCase("Verbose")>]
    let ``renderOutput preserves percent escapes and literal brackets in ordinary errors`` (mode: string) =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; mode |])
        let message = "Cannot read [red]my%20file[/] at https://example.test/a%2Fb"
        let error = GraceError.Create message "corr-file"

        error.enhance ("Path", "docs/[id]/part%231") |> ignore

        let output =
            captureOutput (fun () ->
                AnsiConsole.Profile.Width <- 160

                Common.renderOutput parseResult (Error error) |> should equal -1)

        use lines = new StringReader(Regex.Replace(output, @"\x1b\[[0-9;]*m", String.Empty))
        lines.ReadLine() |> should equal message

        if mode = "Verbose" then
            let details = lines.ReadToEnd()
            details |> should contain message
            details |> should contain "docs/[id]/part%231"

    /// The SDK supplies either a serialized ExceptionResponse or its formatted text. Verbose also prints the original input.
    [<TestCase("Normal", true)>]
    [<TestCase("Minimal", false)>]
    [<TestCase("Verbose", true)>]
    [<TestCase("Verbose", false)>]
    let ``renderOutput preserves literal percent escapes in exception messages and stack traces`` (mode: string, serialized: bool) =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; mode |])
        let message = "Message: Cannot read [id]/my%20file\n\nStack trace:\n   at Sample.Read() in my%20file:line 7\n"
        let response: ExceptionResponse = { ``exception`` = message; innerException = "Missing part%2F2" }
        let formatted = $"Exception: {message}\n\nInner exception: {response.innerException}\n"
        let input = if serialized then serialize response else formatted
        let error = GraceError.Create input "corr-stack"

        let output =
            captureOutput (fun () ->
                AnsiConsole.Profile.Width <- 160

                Common.renderOutput parseResult (Error error) |> should equal -1)

        let text = Regex.Replace(output, @"\x1b\[[0-9;]*m", String.Empty)
        let expected = if mode = "Verbose" then $"{formatted}\n\n{input}" else formatted

        text.ReplaceLineEndings("\n").TrimEnd()
        |> should equal (expected.ReplaceLineEndings("\n").TrimEnd())

    /// Fabricated failures exercise the SDK error mapping and CLI renderer without a storage request.
    [<TestCase("Json")>]
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    [<TestCase("Verbose")>]
    let ``storage download failures expose only safe reasons`` (mode: string) =
        let parsed = GraceCommand.fullRootCommand.Value.Parse([| "--output"; mode |])
        let detail = @"private-provider https://example.invalid/private-object?sig=fake-secret C:\private-path\file"
        let provider status = Azure.RequestFailedException(status, detail, "private-code", Exception("private-inner")) :> exn

        let cases: (exn * string) list =
            [
                provider 401, "AccessDenied"
                provider 403, "AccessDenied"
                provider 404, "NotFound"
                provider 408, "Timeout"
                provider 429, "Throttled"
                provider 504, "Timeout"
                provider 503, "Provider"
                Azure.RequestFailedException(0, detail, "private-code", HttpRequestException(detail)), "Network"
                Tasks.TaskCanceledException(detail, TimeoutException(detail)), "Timeout"
                AggregateException(detail, [| HttpRequestException(detail) :> exn; HttpRequestException(detail) :> exn |]), "Network"
                AggregateException(detail, [| Tasks.TaskCanceledException(detail, TimeoutException(detail)) :> exn |]), "Timeout"
                AggregateException(detail), "Unknown"
                TimeoutException(detail), "Timeout"
                OperationCanceledException(detail), "CanceledOrTimedOut"
                AggregateException(
                    detail,
                    [|
                        Tasks.TaskCanceledException(detail, Tasks.TaskCanceledException(detail)) :> exn
                    |]
                ),
                "CanceledOrTimedOut"
                HttpRequestException(detail), "Network"
                UnauthorizedAccessException(detail), "AccessDenied"
                InvalidDataException(detail), "InvalidData"
                IOException(detail), "IO"
                Exception(detail), "Unknown"
            ]

        let message = Grace.Shared.Validation.Errors.StorageError.getErrorMessage Grace.Shared.Validation.Errors.StorageError.ObjectStorageException

        let file = FileVersion(RelativePath = "private-object", Blake3Hash = String.replicate 64 "a")

        for failure, reason in cases do
            let stdout, stderr =
                captureStdoutAndStderr (fun () ->
                    AnsiConsole.Profile.Width <- 400
                    let transfer () = Tasks.Task.FromException<GraceResult<string>>(failure)
                    let pending = Grace.SDK.Storage.downloadWithTransfer file "download-correlation" transfer
                    Common.renderOutput parsed (pending.GetAwaiter().GetResult()) |> should equal -1)

            stderr |> should equal String.Empty

            for marker in [ "private-"; "example.invalid"; "fake-secret" ] do
                stdout |> should not' (contain marker)

            match mode with
            | "Json" ->
                use document = parseJsonOutput stdout
                let root = document.RootElement
                root.GetProperty("Error").GetString() |> should equal message

                root.GetProperty("CorrelationId").GetString()
                |> should equal "download-correlation"

                root.GetProperty("Properties").GetProperty("FailureReason").GetString()
                |> should equal reason
            | "Silent" -> stdout |> should equal String.Empty
            | "Verbose" ->
                stdout |> should contain reason
                stdout |> should contain "download-correlation"
            | _ -> stdout.Trim() |> should equal message

    /// Verifies that render output json success writes one stdout document and no stderr.
    [<Test>]
    let ``renderOutput json success writes one stdout document and no stderr`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json" |])
        let returnValue = GraceReturnValue.Create {| Value = "ok" |} "corr-json-success"

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Ok returnValue) |> should equal 0)

        standardError |> should equal String.Empty

        use document = parseJsonOutput standardOut
        let rootElement = document.RootElement

        rootElement.GetProperty("ReturnValue").GetProperty("Value").GetString()
        |> should equal "ok"

        rootElement.GetProperty("CorrelationId").GetString()
        |> should equal "corr-json-success"

        standardOut |> should not' (contain "Elapsed:")

    /// Verifies that alias list json emits grace envelope.
    [<Test>]
    let ``alias list json emits Grace envelope`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "alias"; "list" |]

        exitCode |> should equal 0

        let rootElement = assertGraceEnvelope output
        let returnValue = rootElement.GetProperty("ReturnValue")

        returnValue.GetProperty("Count").GetInt32() |> should be (greaterThan 0)

        returnValue.GetProperty("Aliases").ValueKind |> should equal JsonValueKind.Array

        output |> should not' (contain "Grace command")

    /// Verifies that history show json emits grace envelope.
    [<Test>]
    let ``history show json emits Grace envelope`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "history"; "show"; "--limit"; "0" |]

        exitCode |> should equal 0

        let rootElement = assertGraceEnvelope output
        let returnValue = rootElement.GetProperty("ReturnValue")

        returnValue.GetProperty("Entries").ValueKind |> should equal JsonValueKind.Array

        returnValue.GetProperty("Count").GetInt32()
        |> should be (greaterThanOrEqualTo 0)

    /// Verifies that history show json select failure returns nonzero error envelope.
    [<Test>]
    let ``history show json select failure returns nonzero error envelope`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, standardOut, standardError =
            runWithCapturedStdoutAndStderr
                [|
                    "--output"
                    "Json"
                    "history"
                    "show"
                    "--limit"
                    "0"
                    "--select"
                    "NonExistent"
                |]

        exitCode |> should equal -1

        let error = assertGraceErrorEnvelopeOnCleanStreams standardOut standardError

        error |> should contain "--select path 'NonExistent' was not found"

    /// Verifies that history search json emits grace envelope.
    [<Test>]
    let ``history search json emits Grace envelope`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "history"; "search"; "workitem"; "--limit"; "0" |]

        exitCode |> should equal 0

        let rootElement = assertGraceEnvelope output

        rootElement.GetProperty("ReturnValue").GetProperty("Entries").ValueKind
        |> should equal JsonValueKind.Array

    /// Verifies that history search json select failure returns nonzero error envelope.
    [<Test>]
    let ``history search json select failure returns nonzero error envelope`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, standardOut, standardError =
            runWithCapturedStdoutAndStderr
                [|
                    "--output"
                    "Json"
                    "history"
                    "search"
                    "workitem"
                    "--limit"
                    "0"
                    "--select"
                    "NonExistent"
                |]

        exitCode |> should equal -1

        let error = assertGraceErrorEnvelopeOnCleanStreams standardOut standardError

        error |> should contain "--select path 'NonExistent' was not found"

    /// Verifies that history validation error json emits grace error envelope.
    [<Test>]
    let ``history validation error json emits Grace error envelope`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "history"; "show"; "--limit"; "-1" |]

        exitCode |> should equal -1

        use document = parseJsonOutput output

        document.RootElement.GetProperty("Error").GetString()
        |> should equal "Limit must be positive."

    /// A typo must leave the original bytes intact and produce one JSON error naming the file.
    [<TestCase("on")>]
    [<TestCase("off")>]
    let ``history reports a user configuration typo without replacing settings`` (command: string) =
        withTempDir (fun root ->
            TestUserDirectory.using root (fun () ->
                let path = Path.Combine(root, "userconfig.json")
                UserConfiguration.getUserConfigurationPath () |> should equal path
                let original = System.Text.Encoding.UTF8.GetBytes("""{"History":{"MaxEntries":37, "Enabled":flase}}""")
                File.WriteAllBytes(path, original)
                let correlation = "history-read-example"

                let exitCode, stdout, stderr = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "history"; command; "--correlation-id"; correlation |]

                File.ReadAllBytes(path) |> should equal original
                exitCode |> should not' (equal 0)
                assertGraceErrorEnvelopeOnCleanStreams stdout stderr |> should contain path
                use document = parseJsonOutput stdout

                document.RootElement.GetProperty("CorrelationId").GetString()
                |> should equal correlation

                document.RootElement.TryGetProperty("ReturnValue") |> fst |> should equal false))

    /// Each command must create the missing file with the requested setting and return one JSON success.
    [<TestCase("on", true)>]
    [<TestCase("off", false)>]
    let ``history creates missing user configuration and reports the saved setting`` (command: string, enabled: bool) =
        withTempDir (fun root ->
            TestUserDirectory.using root (fun () ->
                let path = Path.Combine(root, "userconfig.json")
                UserConfiguration.getUserConfigurationPath () |> should equal path
                File.Exists(path) |> should equal false

                let correlation = "history-first-use"

                let exitCode, stdout, stderr = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "history"; command; "--correlation-id"; correlation |]

                exitCode |> should equal 0
                stderr |> should equal String.Empty
                let response = assertGraceEnvelope stdout
                response.GetProperty("CorrelationId").GetString() |> should equal correlation
                use saved = JsonDocument.Parse(File.ReadAllText(path))

                saved.RootElement.GetProperty("History").GetProperty("Enabled").GetBoolean()
                |> should equal enabled))

    /// Turning recording on and off must preserve unlimited history and entries older than the default 90 days.
    [<Test>]
    let ``history on and off preserve zero limits and old entries through later commands`` () =
        withTempDir (fun root ->
            TestUserDirectory.using root (fun () ->
                let configPath = UserConfiguration.getUserConfigurationPath ()
                let historyPath = HistoryStorage.getHistoryFilePath ()
                configPath |> should equal (Path.Combine(root, "userconfig.json"))
                historyPath |> should equal (Path.Combine(root, "history.jsonl"))

                HistoryStorage.getHistoryLockPath ()
                |> should equal (Path.Combine(root, "history.lock"))

                File.WriteAllText(configPath, """{"History":{"Enabled":false,"RetentionDays":0,"MaxEntries":0,"MaxFileBytes":0}}""")

                let old: HistoryStorage.HistoryEntry =
                    {
                        id = Guid.NewGuid()
                        timestampUtc = (getCurrentInstant ()).Minus(NodaTime.Duration.FromDays(120.0))
                        argvOriginal = [| "branch"; "status" |]
                        argvNormalized = [| "branch"; "status" |]
                        commandLine = "branch status"
                        cwd = root
                        repoRoot = None
                        repoName = None
                        repoBranch = None
                        graceVersion = "0.1"
                        exitCode = 0
                        durationMs = 10L
                        parseSucceeded = true
                        redactions = []
                        source = None
                    }

                let options = JsonSerializerOptions(Constants.JsonSerializerOptions, WriteIndented = false)
                File.WriteAllLines(historyPath, [| JsonSerializer.Serialize(old, options) |])

                /// Check the command result and reload the settings from disk after each save.
                let toggle command enabled =
                    let exitCode, output = runWithCapturedOutput [| "--output"; "Json"; "history"; command |]
                    exitCode |> should equal 0
                    assertGraceEnvelope output |> ignore
                    let saved = UserConfiguration.loadUserConfiguration ()
                    saved.WasCorrupt |> should equal false
                    let history = saved.Configuration.History
                    history.Enabled |> should equal enabled

                    (history.RetentionDays, history.MaxEntries, history.MaxFileBytes)
                    |> should equal (0, 0, 0L)

                /// Help runs locally and still goes through invocation recording.
                let runHelp args =
                    let exitCode, _ = runWithCapturedOutput args
                    exitCode |> should equal 0

                /// Read the saved lines directly so missing recordings cannot pass the retention check.
                let readEntries () =
                    File.ReadAllLines(historyPath)
                    |> Array.map (fun line -> JsonSerializer.Deserialize<HistoryStorage.HistoryEntry>(line, options))

                let branchHelp = [| "branch"; "--help" |]
                let repositoryHelp = [| "repository"; "--help" |]
                toggle "on" true
                runHelp branchHelp
                runHelp repositoryHelp
                let entries = readEntries ()
                entries |> Array.map (fun entry -> entry.id) |> should contain old.id

                entries
                |> Array.map (fun entry -> entry.argvOriginal)
                |> should equal [| old.argvOriginal; branchHelp; repositoryHelp |]

                toggle "off" false
                runHelp branchHelp
                readEntries () |> should equal entries))

    /// Verifies that history on off and delete json emit grace envelopes.
    [<Test>]
    let ``history on off and delete json emit Grace envelopes`` () =
        let userConfigPath = UserConfiguration.getUserConfigurationPath ()
        let historyPath = HistoryStorage.getHistoryFilePath ()

        withFileBackup userConfigPath (fun () ->
            withFileBackup historyPath (fun () ->
                /// Builds on exit code test data used to exercise CLI program behavior.
                let onExitCode, onOutput = runWithCapturedOutput [| "--output"; "Json"; "history"; "on" |]

                onExitCode |> should equal 0
                assertGraceEnvelope onOutput |> ignore

                /// Builds off exit code test data used to exercise CLI program behavior.
                let offExitCode, offOutput = runWithCapturedOutput [| "--output"; "Json"; "history"; "off" |]

                offExitCode |> should equal 0
                assertGraceEnvelope offOutput |> ignore

                File.WriteAllText(historyPath, String.Empty)

                /// Builds delete exit code test data used to exercise CLI program behavior.
                let deleteExitCode, deleteOutput = runWithCapturedOutput [| "--output"; "Json"; "history"; "delete" |]

                deleteExitCode |> should equal 0
                assertGraceEnvelope deleteOutput |> ignore))

    /// Verifies that connect json validation error emits clean grace envelope.
    [<Test>]
    let ``connect json validation error emits clean Grace envelope`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr [| "--output"; "Json"; "connect"; "owner/repository"; "--owner-name"; "owner" |]

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "Repository shortcut must be in the form")

    /// Verifies that directory version get zip file json validation error emits clean grace envelope.
    [<Test>]
    let ``directory version get zip file json validation error emits clean Grace envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "directory-version"
                        "get-zip-file"
                        "--directory-version-id"
                        $"{Guid.Empty}"
                    |]

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "graceconfig.json")

    /// Verifies that repository init no output dto renders absent observability as null.
    [<Test>]
    let ``repository init no output DTO renders absent observability as null`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json"; "repository"; "init"; "--no-output" |])

        let output: Common.LocalOutputDto.RepositoryInitDto =
            { Message = "Initialized repository."; DirectoryCount = None; FileCount = None; TotalFileSize = None; RootSha256Hash = None; RootBlake3Hash = None }

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError =
            captureStdoutAndStderr (fun () ->
                Common.renderOutput parseResult (Ok(GraceReturnValue.Create output "corr-repository-init"))
                |> should equal 0)

        standardError |> should equal String.Empty

        let rootElement = assertGraceEnvelope standardOut
        let returnValue = rootElement.GetProperty("ReturnValue")

        returnValue.GetProperty("Message").GetString()
        |> should equal "Initialized repository."

        returnValue.GetProperty("DirectoryCount").ValueKind
        |> should equal JsonValueKind.Null

        returnValue.GetProperty("FileCount").ValueKind
        |> should equal JsonValueKind.Null

        returnValue.GetProperty("TotalFileSize").ValueKind
        |> should equal JsonValueKind.Null

        returnValue.GetProperty("RootSha256Hash").ValueKind
        |> should equal JsonValueKind.Null

        returnValue.GetProperty("RootBlake3Hash").ValueKind
        |> should equal JsonValueKind.Null

    // Distinct per-algorithm values so each assertion proves which algorithm a line or field shows.
    let private initRootBlake3Hash = "b1a2e3c4" + String.replicate 56 "b"
    let private initRootSha256Hash = "5e6a2f1d" + String.replicate 56 "5"

    /// Builds the local status that repository init renders: a root and one child directory holding one file.
    let private initGraceStatus () =
        let rootDirectoryVersion = LocalDirectoryVersion()
        rootDirectoryVersion.DirectoryVersionId <- Guid.NewGuid()
        rootDirectoryVersion.RelativePath <- Constants.RootDirectoryPath
        rootDirectoryVersion.Sha256Hash <- initRootSha256Hash
        rootDirectoryVersion.Blake3Hash <- initRootBlake3Hash

        let childDirectoryVersion = LocalDirectoryVersion()
        childDirectoryVersion.DirectoryVersionId <- Guid.NewGuid()
        childDirectoryVersion.RelativePath <- "src"
        childDirectoryVersion.Sha256Hash <- String.replicate 64 "c"
        childDirectoryVersion.Blake3Hash <- String.replicate 64 "d"

        childDirectoryVersion.Files.Add(
            LocalFileVersion.CreateWithHashes
                "src/a.txt"
                (String.replicate 64 "e")
                (String.replicate 64 "f")
                false
                12L
                NodaTime.Instant.MinValue
                false
                DateTime.UtcNow
        )

        let index = GraceIndex()
        index[rootDirectoryVersion.DirectoryVersionId] <- rootDirectoryVersion
        index[childDirectoryVersion.DirectoryVersionId] <- childDirectoryVersion
        { GraceStatus.Default with Index = index }

    /// Returns the single root hash line without ANSI styling, so assertions pin its exact text and hash length.
    let private rootHashLine (output: string) =
        Text.RegularExpressions.Regex.Replace(output, @"\x1b\[[0-9;]*m", String.Empty).Split('\n')
        |> Array.map (fun line -> line.Trim())
        |> Array.filter (fun line -> line.Contains("Root BLAKE3 version hash:", StringComparison.Ordinal))
        |> Array.exactlyOne

    /// Captures repository init human summary output for the supplied init arguments.
    let private captureInitSummary (extraArgs: string array) =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(Array.append [| "repository"; "init" |] extraArgs)

        parseResult.Errors.Count |> should equal 0

        let output = Command.Repository.toInitOutput (initGraceStatus ())

        captureOutput (fun () -> Command.Repository.writeInitSummary (Common.HashOptions.bindVersionHashDisplayMode parseResult) output)

    /// Verifies that repository init JSON carries both full root hashes under explicit algorithm field names.
    [<Test>]
    let ``repository init JSON carries full BLAKE3 and SHA-256 root hashes`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json"; "repository"; "init" |])

        let output = Command.Repository.toInitOutput (initGraceStatus ())

        let standardOut, standardError =
            captureStdoutAndStderr (fun () ->
                Common.renderOutput parseResult (Ok(GraceReturnValue.Create output "corr-repository-init"))
                |> should equal 0)

        standardError |> should equal String.Empty

        let returnValue = (assertGraceEnvelope standardOut).GetProperty("ReturnValue")

        returnValue.GetProperty("RootBlake3Hash").GetString()
        |> should equal initRootBlake3Hash

        returnValue.GetProperty("RootSha256Hash").GetString()
        |> should equal initRootSha256Hash

        returnValue.GetProperty("DirectoryCount").GetInt32() |> should equal 2

        returnValue.GetProperty("FileCount").GetInt32() |> should equal 1

        returnValue.GetProperty("TotalFileSize").GetInt64() |> should equal 12L

    /// Verifies that repository init human output shows the BLAKE3 root hash by default and never SHA-256.
    [<Test>]
    let ``repository init human output shows BLAKE3 root hash by default`` () =
        let standardOut = captureInitSummary Array.empty

        rootHashLine standardOut
        |> should equal $"Root BLAKE3 version hash: {initRootBlake3Hash.Substring(0, 8)}"

        standardOut |> should not' (contain "SHA-256")

        standardOut |> should not' (contain (initRootSha256Hash.Substring(0, 8)))

        standardOut |> should contain "Number of directories scanned: 2."

        standardOut |> should contain "Number of files scanned: 1; total file size: 12."

    /// Verifies that repository init shows SHA-256 only when --show-sha256 opts in, and full values with --full-hashes.
    [<Test>]
    let ``repository init shows SHA-256 root hash only with show-sha256`` () =
        captureInitSummary [| "--show-sha256" |]
        |> rootHashLine
        |> should equal $"Root BLAKE3 version hash: {initRootBlake3Hash.Substring(0, 8)} (SHA-256 {initRootSha256Hash.Substring(0, 8)})"

        // Full hashes can wrap; drop ANSI styling and whitespace so the assertion does not depend on console width.
        let fullOutput = Text.RegularExpressions.Regex.Replace(captureInitSummary [| "--show-sha256"; "--full-hashes" |], @"\x1b\[[0-9;]*m|\s", String.Empty)

        fullOutput
        |> should contain $"RootBLAKE3versionhash:{initRootBlake3Hash}(SHA-256{initRootSha256Hash})"

    /// Verifies that review report show json validation error emits clean grace envelope.
    [<Test>]
    let ``review report show json validation error emits clean Grace envelope`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "review"
                        "report"
                        "show"
                        "--candidate"
                        "not-a-guid"
                    |]

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "CandidateId must be a valid non-empty Guid")

    /// Verifies that review report export json validation error emits clean grace envelope.
    [<Test>]
    let ``review report export json validation error emits clean Grace envelope`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "review"
                        "report"
                        "export"
                        "--candidate"
                        "not-a-guid"
                        "--format"
                        "markdown"
                        "--output-file"
                        "report.md"
                    |]

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "CandidateId must be a valid non-empty Guid")

    /// Verifies that workitem attachments download json validation error emits clean grace envelope.
    [<Test>]
    let ``workitem attachments download json validation error emits clean Grace envelope`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "workitem"
                        "attachments"
                        "download"
                        "not-a-work-item"
                        "--artifact-id"
                        $"{Guid.Empty}"
                        "--output-file"
                        "attachment.bin"
                    |]

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "work item ID is invalid")

    /// Verifies that select option makes command json oriented.
    [<Test>]
    let ``select option makes command json-oriented`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authenticate"; "logout"; "--select"; "Value" |])

        parseResult.Errors.Count |> should equal 0

        Common.json parseResult |> should equal true

        Common.tryGetSelect parseResult |> should equal (Some "Value")

    /// Verifies that render output select writes selected scalar json only.
    [<Test>]
    let ``renderOutput select writes selected scalar json only`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--select"; "Value" |])
        let returnValue = GraceReturnValue.Create {| Value = "ok"; Other = "hidden" |} "corr-select-success"

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Ok returnValue) |> should equal 0)

        standardError |> should equal String.Empty
        standardOut.Trim() |> should equal "\"ok\""

    /// Verifies that render output select success suppresses lifecycle warnings.
    [<Test>]
    let ``renderOutput select success suppresses lifecycle warnings`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--select"; "Value" |])
        let returnValue = GraceReturnValue.Create {| Value = "ok" |} "corr-select-lifecycle-success"

        returnValue.enhance (lifecycleProperties "deprecated") |> ignore

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Ok returnValue) |> should equal 0)

        standardError |> should equal String.Empty
        standardOut.Trim() |> should equal "\"ok\""

        standardOut |> should not' (contain "This Grace client version is deprecated.")

    /// Verifies that render output select writes selected object and collection json.
    [<Test>]
    let ``renderOutput select writes selected object and collection json`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--select"; "Container.Items" |])

        let returnValue = GraceReturnValue.Create {| Container = {| Items = [| {| Name = "one" |}; {| Name = "two" |} |] |} |} "corr-select-collection"

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Ok returnValue) |> should equal 0)

        standardError |> should equal String.Empty

        use document = JsonDocument.Parse(standardOut)
        let rootElement = document.RootElement

        rootElement.ValueKind |> should equal JsonValueKind.Array

        rootElement.GetArrayLength() |> should equal 2

        rootElement[1].GetProperty("Name").GetString() |> should equal "two"

    /// Verifies that render output select writes null json.
    [<Test>]
    let ``renderOutput select writes null json`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--select"; "Value" |])
        let returnValue = GraceReturnValue.Create {| Value = (null: string) |} "corr-select-null"

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Ok returnValue) |> should equal 0)

        standardError |> should equal String.Empty
        standardOut.Trim() |> should equal "null"

    /// Verifies that render output select missing property emits json error.
    [<Test>]
    let ``renderOutput select missing property emits json error`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--select"; "Missing" |])
        let returnValue = GraceReturnValue.Create {| Value = "ok" |} "corr-select-missing"

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Ok returnValue) |> should equal -1)

        standardError |> should equal String.Empty

        use document = parseJsonOutput standardOut
        let rootElement = document.RootElement

        rootElement.GetProperty("Error").GetString()
        |> should contain "was not found in ReturnValue"

        rootElement.GetProperty("CorrelationId").GetString()
        |> should equal "corr-select-missing"

    /// Verifies that render output select scalar traversal emits json error.
    [<Test>]
    let ``renderOutput select scalar traversal emits json error`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--select"; "Value.Name" |])
        let returnValue = GraceReturnValue.Create {| Value = "ok" |} "corr-select-scalar"

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Ok returnValue) |> should equal -1)

        standardError |> should equal String.Empty

        assertJsonErrorOutput standardOut |> should contain "cannot read 'Name'"

    /// Verifies that render output select leaves error envelope unprojected.
    [<Test>]
    let ``renderOutput select leaves error envelope unprojected`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--select"; "Value" |])
        let error = GraceError.Create "original failure" "corr-select-error"

        error.enhance (lifecycleProperties "unsupported") |> ignore

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Error error) |> should equal -1)

        standardError |> should equal String.Empty

        use document = parseJsonOutput standardOut
        let rootElement = document.RootElement

        rootElement.GetProperty("Error").GetString() |> should equal "original failure"

        standardOut
        |> should not' (contain "This Grace client version is no longer supported.")

        /// Tracks return Value changes so this scenario can assert the resulting side effect explicitly.
        let mutable returnValue = Unchecked.defaultof<JsonElement>

        rootElement.TryGetProperty("ReturnValue", &returnValue) |> should equal false

    /// Verifies that invalid select grammar does not invoke command.
    [<Test>]
    let ``invalid select grammar does not invoke command`` () =
        withTempDir (fun root ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "connect"; "--select"; "Value[0]" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut
            |> should contain "predicates, wildcards, functions, and expressions are not supported"

            File.Exists(Path.Combine(root, ".grace", "graceconfig.json"))
            |> should equal false)

    /// Verifies that valid select on unsupported command is json error without invoking command.
    [<Test>]
    let ``valid select on unsupported command is json error without invoking command`` () =
        withTempDir (fun root ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "history"; "run"; "--select"; "Value" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut
            |> should contain "does not support --select in this release"

            File.Exists(Path.Combine(root, ".grace", "graceconfig.json"))
            |> should equal false)

    /// Gives the action a function that replaces the handler of every leaf command below a command. Every original handler is
    /// put back when the action ends, even if it throws. Each module builds its commands once per process, so a handler left
    /// in place would also run in later tests.
    let private withReplacedHandlers (handler: CommandLine.ParseResult -> int) (action: (CommandLine.Command -> unit) -> 'T) =
        let originals = Stack<_>()

        /// Saves and replaces the handler of every leaf command below the given command.
        let rec replaceHandlers (command: CommandLine.Command) =
            if command.Subcommands.Count = 0 then
                originals.Push(struct (command, command.Action))
                command.SetAction(fun (parseResult: CommandLine.ParseResult) -> handler parseResult)
            else
                command.Subcommands |> Seq.iter replaceHandlers

        try
            action replaceHandlers
        finally
            // The newest entry goes first, so a command replaced twice ends with its original handler.
            for struct (command, original) in originals do
                command.Action <- original

    /// Verifies that the original handlers come back after the action returns or throws. The commands exist only in this test.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``replaced handlers are restored`` (throws: bool) =
        let root = CommandLine.RootCommand()
        let group = CommandLine.Command("group")
        let withHandler = CommandLine.Command("with-handler")
        let withoutHandler = CommandLine.Command("without-handler")
        withHandler.SetAction(fun (_: CommandLine.ParseResult) -> 11)
        group.Subcommands.Add withHandler
        group.Subcommands.Add withoutHandler
        root.Subcommands.Add group
        let original = withHandler.Action

        /// Runs a command from this test's own tree and returns its exit code.
        let invoke (name: string) = root.Parse([| "group"; name |]).Invoke()

        /// Replaces the handlers twice, checks that the replacements run, and then throws if asked to.
        let replaceAndInvoke () =
            withReplacedHandlers (fun _ -> 22) (fun replaceHandlers ->
                replaceHandlers root
                replaceHandlers root
                invoke "with-handler" |> should equal 22
                invoke "without-handler" |> should equal 22

                if throws then
                    invalidOp "made-up failure")

        if throws then
            Assert.Throws<InvalidOperationException>(fun () -> replaceAndInvoke ())
            |> ignore
        else
            replaceAndInvoke ()

        Assert.That(withHandler.Action, Is.SameAs original)
        Assert.That(withoutHandler.Action, Is.Null)
        invoke "with-handler" |> should equal 11

    /// Replaces every leaf handler, keeps history in memory and captures both streams and the number of calls.
    let private runWithContract findContract (handler: CommandLine.ParseResult -> int) (args: string array) =
        let mutable handlerCalls = 0

        /// Count the call before the fake handler runs so a thrown exception still counts.
        let fakeHandler parseResult =
            handlerCalls <- handlerCalls + 1
            handler parseResult

        /// Builds the real command tree for the requested top-level command, then replaces its handlers.
        let buildCommands replaceHandlers topLevelToken =
            // Each test names a top-level command, so only that command's handlers need replacing.
            topLevelToken |> Option.isSome |> should equal true

            let rootCommand = GraceCommand.buildRootCommand topLevelToken
            replaceHandlers rootCommand
            rootCommand

        let history: GraceCommand.InvocationHistory = { PreloadUserConfiguration = (fun () -> None); RecordInvocation = (fun _ _ -> ()) }
        let mutable exitCode = 0

        let standardOut, standardError =
            withReplacedHandlers fakeHandler (fun replaceHandlers ->
                captureStdoutAndStderr (fun () -> exitCode <- GraceCommand.runWithCommands findContract (buildCommands replaceHandlers) history args))

        exitCode, standardOut, standardError, handlerCalls

    /// Counts calls with the registered output contract.
    let private runWithCountingHandler handler args = runWithContract CommandOutputContract.tryFind handler args

    /// Renders a synthetic result using the supplied contract.
    let private runWithFakeContract findContract (result: GraceResult<'T>) args =
        runWithContract findContract (fun parseResult -> Common.renderOutput parseResult result) args

    /// Checks exact precedence and refuses collisions before invoking the handler, including across union alternatives.
    [<TestCase("Name", 1, "First")>]
    [<TestCase("name", 1, "Second")>]
    [<TestCase("NAME", 0, "is ambiguous")>]
    [<TestCase("other.Missing", 0, "was not found")>]
    [<TestCase("oThEr", 1, "MiXeD")>]
    [<TestCase("Nested.Sub", 1, "Open")>]
    let ``select resolves declared names before dispatch`` (selector: string) (calls: int) (expected: string) =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            /// Replaces only the output schema for this invocation.
            let findContract identity =
                let entry = CommandOutputContract.tryFind identity |> Option.get

                let schema =
                    JsonElement.Parse(
                        """{"anyOf":[
                            {"properties":{"Name":{},"Other":{"type":"string"}},"additionalProperties":true},
                            {"properties":{"name":{},"Nested":{"type":"string"}}},
                            {"const":"Empty"}
                        ]}"""
                    )

                let original = entry.ReturnValueContract

                let contract =
                    CommandOutputContract.ReturnValueContract(
                        lazy original.Name,
                        lazy original.Provenance,
                        original.Status,
                        lazy (box schema),
                        lazy original.Example,
                        original.Notes
                    )

                Some { entry with ReturnValueContract = contract }

            let result =
                dict
                    [
                        "Name", box "First"
                        "name", box "Second"
                        "Other", box "MiXeD"
                        "Nested", box {| Sub = "Open" |}
                    ]

            let code, output, errors, actual =
                runWithFakeContract findContract (Ok(GraceReturnValue.Create result "corr-select")) [| "branch"; "get"; "--select"; selector |]

            actual |> should equal calls

            if calls = 0 then
                code |> should equal -1

                assertGraceErrorEnvelopeOnCleanStreams output errors
                |> should contain $"'{selector}' {expected}"
            else
                code |> should equal 0
                errors |> should equal String.Empty
                output.Trim() |> should equal $"\"{expected}\"")

    /// Renders the supplied result in place of the command's handler.
    let private runWithFakeHandlers (result: GraceResult<'T>) (args: string array) =
        runWithCountingHandler (fun parseResult -> Common.renderOutput parseResult result) args

    /// Only the response file specifies the output format. An unknown option must stop dispatch.
    [<TestCase("Json")>]
    [<TestCase("Normal")>]
    let ``response file output controls parse error streams`` (format: string) =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "output.rsp")
            let invalidOption = "--unknown-display-option"
            File.WriteAllLines(responseFile, [| "--output"; format; invalidOption |])

            let exitCode, standardOut, standardError, handlerCalls =
                runWithFakeHandlers (Ok(GraceReturnValue.Create "unused" "corr-fake-handler")) [| "alias"; "list"; $"@{responseFile}" |]

            handlerCalls |> should equal 0

            if format = "Json" then
                exitCode |> should equal -1

                assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
                |> should contain invalidOption
            else
                exitCode |> should equal 1
                standardError |> should contain invalidOption
                standardOut |> should contain "alias list [options]")

    /// Selection requests JSON even if another option fails to parse. A separator ends option parsing.
    [<TestCase("--select\nCount", true)>]
    [<TestCase("--select=Count", true)>]
    [<TestCase("--select:Count", true)>]
    [<TestCase("--select", true)>]
    [<TestCase("--\n--select\nCount", false)>]
    let ``response file selection controls parse error streams`` (contents: string) (expectJson: bool) =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "selection.rsp")
            File.WriteAllText(responseFile, contents)
            let invalidOption = "--unknown-display-option"

            let exitCode, standardOut, standardError, handlerCalls =
                runWithCountingHandler (fun _ -> 0) [| "alias"; "list"; invalidOption; $"@{responseFile}" |]

            handlerCalls |> should equal 0

            if expectJson then
                assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
                |> should contain invalidOption

                exitCode |> should equal -1
            else
                exitCode |> should equal 1
                standardError |> should contain invalidOption
                standardOut |> should contain "alias list [options]")

    /// After parsing succeeds, errors outside the command handler must honor the response file's output mode.
    [<TestCase("--select Count", true)>]
    [<TestCase("--output Normal", false)>]
    let ``response file selection controls errors after parsing`` (contents: string) (expectJson: bool) =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "selection.rsp")
            File.WriteAllText(responseFile, contents)
            let args = [| "alias"; "list"; $"@{responseFile}" |]
            let parsed = (GraceCommand.buildRootCommand (Some "alias")).Parse(args)
            parsed.Errors.Count |> should equal 0
            GraceCommand.requestsJsonErrors Set.empty args parsed |> should equal expectJson)

    /// A failure outside dispatch must not add exception details to a response-file selection.
    [<TestCase("Count")>]
    [<TestCase("-oJson")>]
    let ``response file selection reports an ordinary failure after parsing`` (selection: string) =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "selection.rsp")
            File.WriteAllLines(responseFile, [| "--select"; selection |])

            let args =
                [|
                    "alias"
                    "list"
                    $"@{responseFile}"
                    "--source"
                    "-oJson"
                    "--correlation-id"
                    "corr-selection"
                |]

            let expanded =
                [|
                    "alias"
                    "list"
                    "--select"
                    selection
                    "--source"
                    "-oJson"
                    "--correlation-id"
                    "corr-selection"
                |]

            let parsed = (GraceCommand.buildRootCommand (Some "alias")).Parse(args)
            parsed.Errors.Count |> should equal 0
            let failure = InvalidOperationException("Synthetic list failure")
            let mutable exitCode = 0

            let standardOut, standardError =
                captureStdoutAndStderr (fun () -> exitCode <- GraceCommand.reportException (Set.ofList [ 2; 3 ]) expanded parsed failure)

            exitCode |> should equal -1
            standardError |> should equal String.Empty
            use document = parseJsonOutput standardOut
            let error = document.RootElement
            error.GetProperty("Error").GetString() |> should equal "The command failed."
            error.GetProperty("CorrelationId").GetString() |> should equal "corr-selection"
            standardOut |> should not' (contain failure.Message))

    /// A selector that names an unknown field fails validation before dispatch.
    [<Test>]
    let ``response file selection reports an unknown field before dispatch`` () =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "selection.rsp")
            File.WriteAllLines(responseFile, [| "--select"; "MissingField" |])

            let exitCode, standardOut, standardError, handlerCalls = runWithCountingHandler (fun _ -> 0) [| "alias"; "list"; $"@{responseFile}" |]

            handlerCalls |> should equal 0
            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "--select path 'MissingField' was not found in ReturnValue.")

    /// A successful selection from a response file emits only the selected JSON value.
    [<Test>]
    let ``response file selection projects a successful result`` () =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "selection.rsp")
            File.WriteAllLines(responseFile, [| "--select"; "Count" |])
            let result: Common.LocalOutputDto.AliasListDto = { Aliases = [||]; Count = 0 }

            let exitCode, standardOut, standardError, handlerCalls =
                runWithFakeHandlers (Ok(GraceReturnValue.Create result "corr-alias-list")) [| "alias"; "list"; $"@{responseFile}" |]

            handlerCalls |> should equal 1
            exitCode |> should equal 0
            standardError |> should equal String.Empty
            standardOut.Trim() |> should equal "0")

    /// `-oJson` after `--source` is the source text. The handler receives it, and errors keep the Normal format.
    [<Test>]
    let ``option text that looks like Json output leaves errors in Normal format`` () =
        withTempDir (fun _ ->
            let mutable received = None

            /// Keeps the text the command would have used.
            let handler (parseResult: CommandLine.ParseResult) =
                received <- Some(parseResult.GetValue(Common.Options.source))
                0

            let args = [| "alias"; "list"; "--source"; "-oJson" |]
            let exitCode, _, standardError, handlerCalls = runWithCountingHandler handler args
            handlerCalls |> should equal 1
            exitCode |> should equal 0
            standardError |> should equal String.Empty
            received |> should equal (Some "-oJson")

            let exitCode, standardOut, standardError, handlerCalls = runWithCountingHandler handler [| yield! args; "--bogus" |]
            handlerCalls |> should equal 0
            exitCode |> should equal 1
            standardError |> should contain "--bogus"
            standardOut |> should contain "alias list [options]")

    /// Option names in a response file follow the same rule as typed ones: Windows ignores their case, and values stay as
    /// written. The command itself can come from an earlier response file.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``response file option names follow the platform's case rule`` (commandFromFile: bool) =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            /// Writes one argument on each line and returns the argument that reads the file.
            let responseFile (name: string) (lines: string array) =
                let path = Path.Combine(root, name)
                File.WriteAllLines(path, lines)
                $"@{path}"

            let command =
                if commandFromFile then
                    [| responseFile "command.rsp" [| "branch"; "get" |] |]
                else
                    [| "branch"; "get" |]

            let options = responseFile "options.rsp" [| "--Output"; "Json"; "--Branch-Name"; "--Force"; "--SOURCE=Fix:Login" |]
            let mutable received = None

            /// Keeps the values the command would have used.
            let handler (parseResult: CommandLine.ParseResult) =
                received <-
                    Some(
                        parseResult.GetValue(Common.Options.output),
                        Services.getValueByName<string> parseResult OptionName.BranchName,
                        parseResult.GetValue(Common.Options.source)
                    )

                0

            let _, _, _, handlerCalls = runWithCountingHandler handler [| yield! command; options |]
            let _, standardOut, standardError, errorCalls = runWithCountingHandler handler [| yield! command; options; "--bogus" |]
            errorCalls |> should equal 0

            if OperatingSystem.IsWindows() then
                handlerCalls |> should equal 1
                received |> should equal (Some("Json", "--Force", "Fix:Login"))

                assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
                |> should contain "--bogus"
            else
                handlerCalls |> should equal 0
                standardError |> should contain "--Output")

    /// A value that is exactly an option's name keeps its case when it comes from a response file, whether the option that
    /// takes it is in the file or typed before it. The option after it still works.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``response file text that names an option keeps its case`` (sourceIsTyped: bool) =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "value.rsp")
            let mutable received = None

            /// Keeps the values the command would have used.
            let handler (parseResult: CommandLine.ParseResult) =
                received <- Some(parseResult.GetValue(Common.Options.source), parseResult.GetValue(Common.Options.output))
                0

            let typed, lines =
                if sourceIsTyped then
                    [| "--source" |], [| "--Output"; "--output"; "Json" |]
                else
                    Array.empty, [| "--source"; "--Output"; "--output"; "Json" |]

            File.WriteAllLines(responseFile, lines)

            let exitCode, _, standardError, handlerCalls = runWithCountingHandler handler [| "alias"; "list"; yield! typed; $"@{responseFile}" |]
            handlerCalls |> should equal 1
            exitCode |> should equal 0
            standardError |> should equal String.Empty
            received |> should equal (Some("--Output", "Json")))

    /// A response file can end with an option whose value is typed after the file. That text reaches the handler as typed,
    /// and it doesn't ask for JSON.
    [<Test>]
    let ``text typed after a response file can be the value of its last option`` () =
        withTempDir (fun root ->
            let path = Path.Combine(root, "source.rsp")
            File.WriteAllLines(path, [| "--source" |])
            let mutable received = None

            /// Keeps the values the command would have used.
            let handler (parseResult: CommandLine.ParseResult) =
                received <- Some(parseResult.GetValue(Common.Options.source), parseResult.GetValue(Common.Options.output))
                0

            let run (arguments: string array) = runWithCountingHandler handler [| "alias"; "list"; $"@{path}"; yield! arguments |]

            let exitCode, _, standardError, handlerCalls = run [| "--Output"; "--output"; "Json" |]
            handlerCalls |> should equal 1
            exitCode |> should equal 0
            standardError |> should equal String.Empty
            received |> should equal (Some("--Output", "Json"))

            let exitCode, standardOut, standardError, handlerCalls = run [| "-oJson"; "--bogus" |]
            handlerCalls |> should equal 0
            exitCode |> should equal 1
            standardError |> should contain "--bogus"
            standardOut |> should contain "alias list [options]")

    /// An exception before the handler prints as text when the only `-oJson` is the message, even when a response file names
    /// the command or the message option. The malformed configuration raises the exception, so no handler runs.
    [<TestCase("branch|save", "", "-m|-oJson")>]
    [<TestCase("-m", "branch|save", "-oJson")>]
    let ``an exception before the handler ignores message text beside a response file`` (contents: string) (before: string) (after: string) =
        withTempDir (fun root ->
            writeInvalidConfig root
            let path = Path.Combine(root, "arguments.rsp")
            File.WriteAllLines(path, contents.Split('|'))
            let typed = before.Split('|', StringSplitOptions.RemoveEmptyEntries)

            let exitCode, standardOut, _, handlerCalls = runWithCountingHandler (fun _ -> 0) [| yield! typed; $"@{path}"; yield! after.Split('|') |]

            handlerCalls |> should equal 0
            exitCode |> should equal -1
            standardOut |> should not' (contain "\"Error\""))

    /// Typed option names follow the platform's case rule when the command itself comes from a response file.
    [<Test>]
    let ``typed option names work after a command from a response file`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root
            let path = Path.Combine(root, "command.rsp")
            File.WriteAllLines(path, [| "branch"; "get" |])
            let mutable received = None

            /// Keeps the branch name the command would have used.
            let handler (parseResult: CommandLine.ParseResult) =
                received <- Some(Services.getValueByName<string> parseResult OptionName.BranchName)
                0

            let _, _, standardError, handlerCalls = runWithCountingHandler handler [| $"@{path}"; "--Branch-Name"; "--Force" |]

            if OperatingSystem.IsWindows() then
                handlerCalls |> should equal 1
                received |> should equal (Some "--Force")
            else
                handlerCalls |> should equal 0
                standardError |> should contain "--Branch-Name")

    /// A response file that can't be read is still reported, in the format another file or the typed arguments ask for.
    [<Test>]
    let ``an unreadable response file is reported in the requested format`` () =
        withTempDir (fun root ->
            let path = Path.Combine(root, "output.rsp")
            File.WriteAllLines(path, [| "--output"; "Json" |])

            for arguments in [ [| "@missing.rsp"; $"@{path}" |]; [| "@missing.rsp"; "--output"; "Json" |] ] do
                let _, standardOut, standardError, handlerCalls = runWithCountingHandler (fun _ -> 0) [| "alias"; "list"; yield! arguments |]
                handlerCalls |> should equal 0

                assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
                |> should contain "missing.rsp"

            // The parser skips the file, so `-oJson` here is the text of `--source`, not a request for JSON.
            for arguments in [ [| "@missing.rsp" |]; [| "--source"; "@missing.rsp"; "-oJson" |] ] do
                let exitCode, _, standardError, handlerCalls = runWithCountingHandler (fun _ -> 0) [| "alias"; "list"; yield! arguments |]
                handlerCalls |> should equal 0
                exitCode |> should equal 1
                standardError |> should contain "missing.rsp"

            // Windows still accepts the names in the file it could read, so they add no errors of their own.
            if OperatingSystem.IsWindows() then
                File.WriteAllLines(path, [| "--Source"; "text" |])
                let _, _, standardError, _ = runWithCountingHandler (fun _ -> 0) [| "alias"; "list"; "@missing.rsp"; $"@{path}" |]
                standardError |> should contain "missing.rsp"
                standardError |> should not' (contain "--Source"))

    /// Text after `--` in a response file isn't an option name, so it keeps its case and doesn't ask for JSON.
    [<Test>]
    let ``response file text after the separator is unchanged`` () =
        withTempDir (fun root ->
            let responseFile = Path.Combine(root, "text.rsp")
            File.WriteAllLines(responseFile, [| "--"; "--Output"; "Json" |])
            let exitCode, _, standardError, handlerCalls = runWithCountingHandler (fun _ -> 0) [| "alias"; "list"; $"@{responseFile}" |]
            handlerCalls |> should equal 0
            exitCode |> should equal 1
            standardError |> should contain "'--Output'")

    /// Run the same throwing handler with the parser's usual settings for every output mode.
    [<TestCase("--output", "Json", true, true)>]
    [<TestCase("--output", "Json", false, true)>]
    [<TestCase("--select", "Count", true, true)>]
    [<TestCase("--output", "Normal", true, false)>]
    [<TestCase("--output", "Minimal", false, false)>]
    [<TestCase("--output", "Silent", false, false)>]
    [<TestCase("--output", "Verbose", false, false)>]
    let ``handler exception follows the parsed output mode`` (optionName: string) (value: string) (response: bool) (expectJson: bool) =
        withTempDir (fun root ->
            let args =
                if response then
                    let responseFile = Path.Combine(root, "output.rsp")
                    File.WriteAllLines(responseFile, [| optionName; value |])
                    [| "alias"; "list"; $"@{responseFile}" |]
                else
                    [| "alias"; "list"; optionName; value |]

            let message = "Synthetic list failure"
            let correlationId = "corr-alias-list"
            let invocation = Array.append args [| "--correlation-id"; correlationId |]
            let exitCode, standardOut, standardError, handlerCalls = runWithCountingHandler (fun _ -> invalidOp message) invocation
            handlerCalls |> should equal 1

            if expectJson then
                standardError |> should equal String.Empty
                use document = parseJsonOutput standardOut
                let error = document.RootElement
                error.GetProperty("Error").GetString() |> should equal "The command failed."
                error.GetProperty("CorrelationId").GetString() |> should equal correlationId

                exitCode |> should equal -1
                standardOut |> should not' (contain message)
            else
                exitCode |> should equal 1
                standardOut |> should equal String.Empty
                standardError |> should contain message)

    /// Every way to write the output option picks the same error output, whether it is typed or read from a response file.
    [<Test>]
    let ``each output form controls parse errors and handler exceptions``
        ([<Values("--output {0}", "--output={0}", "--output:{0}", "-o {0}", "-o={0}", "-o:{0}", "-o{0}")>] form: string)
        ([<Values("Json", "Normal")>] value: string)
        ([<Values>] response: bool)
        =
        withTempDir (fun root ->
            let output = form.Replace("{0}", value).Split(' ')

            let outputArgs =
                if response then
                    let responseFile = Path.Combine(root, "output.rsp")
                    File.WriteAllLines(responseFile, output)
                    [| $"@{responseFile}" |]
                else
                    output

            let args = [| "alias"; "list"; yield! outputArgs; "--correlation-id"; "corr-output-form" |]
            let message = "Synthetic list failure"
            let invalidOption = "--unknown-display-option"

            /// Runs the arguments with a handler that always fails.
            let run = runWithCountingHandler (fun _ -> invalidOp message)

            /// Reads the only JSON error on stdout, and checks its correlation ID.
            let readOnlyError standardOut standardError =
                standardError |> should equal String.Empty
                use document = parseJsonOutput standardOut

                document.RootElement.GetProperty("CorrelationId").GetString()
                |> should equal "corr-output-form"

                document.RootElement.GetProperty("Error").GetString()

            let parseExit, parseOut, parseError, parseCalls = run [| yield! args; invalidOption |]
            let handlerExit, handlerOut, handlerError, handlerCalls = run args
            parseCalls |> should equal 0
            handlerCalls |> should equal 1

            if value = "Json" then
                parseExit |> should equal -1
                readOnlyError parseOut parseError |> should contain invalidOption
                handlerExit |> should equal -1

                readOnlyError handlerOut handlerError |> should equal "The command failed."
            else
                parseExit |> should equal 1
                parseError |> should contain invalidOption
                parseOut |> should contain "alias list [options]"
                handlerExit |> should equal 1
                handlerOut |> should equal String.Empty
                handlerError |> should contain message)

    /// Runs the public command from Issue #1747 as a separate process, so this covers grace.dll's own entry point. The
    /// arguments don't parse, so the command never contacts a server.
    [<Test>]
    let ``grace branch get prints parse errors in the requested format`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            /// Runs `grace branch get --bogus` with these arguments added.
            let run (arguments: string array) =
                let startInfo = Diagnostics.ProcessStartInfo("dotnet", WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true)

                for argument in
                    [|
                        Path.Combine(AppContext.BaseDirectory, "grace.dll")
                        "branch"
                        "get"
                        "--bogus"
                        yield! arguments
                    |] do
                    startInfo.ArgumentList.Add(argument)

                TestUserDirectory.addTo startInfo
                use cli = Diagnostics.Process.Start(startInfo)
                let standardOut = cli.StandardOutput.ReadToEndAsync()
                let standardError = cli.StandardError.ReadToEndAsync()
                let command = String.Join(' ', arguments)

                if not (cli.WaitForExit(TimeSpan.FromSeconds(60.0))) then
                    cli.Kill(true)
                    Assert.Fail($"grace branch get --bogus {command} did not exit within 60 seconds.")

                let output, error = standardOut.GetAwaiter().GetResult(), standardError.GetAwaiter().GetResult()
                TestContext.Out.WriteLine($"> grace branch get --bogus {command}\nexit code {cli.ExitCode}\nstdout: {output.Trim()}\nstderr: {error.Trim()}\n")
                cli.ExitCode, output, error

            File.WriteAllLines(Path.Combine(root, "output.rsp"), [| "--output"; "Json" |])

            for arguments in
                [
                    [| "--output"; "Json" |]
                    [| "--output=Json" |]
                    [| "--output:Json" |]
                    [| "-o"; "Json" |]
                    [| "-o=Json" |]
                    [| "-o:Json" |]
                    [| "-oJson" |]
                    [| "@output.rsp" |]
                ] do
                let exitCode, standardOut, standardError = run arguments
                exitCode |> should not' (equal 0)

                assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
                |> should contain "--bogus"

            for arguments in [ [| "--output"; "Normal" |]; [| "--"; "--output"; "Json" |] ] do
                let exitCode, standardOut, standardError = run arguments
                exitCode |> should equal 1
                standardError |> should contain "--bogus"
                standardOut |> should contain "branch get [options]")

    /// Text given to an option reaches the handler exactly as typed. `--source` is an ordinary text option on every command.
    [<TestCase("--source|--Force now works on Windows", "--Force now works on Windows")>]
    [<TestCase("--source|--Force", "--Force")>]
    [<TestCase("--source|--Output", "--Output")>]
    [<TestCase("--source|--Help", "--Help")>]
    [<TestCase("--source:Fix Login", "Fix Login")>]
    [<TestCase("--source:Fix=Login", "Fix=Login")>]
    [<TestCase("--source=Fix:Login", "Fix:Login")>]
    let ``option text reaches the handler as typed`` (option: string) (expected: string) =
        withTempDir (fun _ ->
            let mutable received = None

            /// Keeps the text the command would have used.
            let handler (parseResult: CommandLine.ParseResult) =
                received <- Some(parseResult.GetValue(Common.Options.source))
                0

            let exitCode, _, standardError, handlerCalls = runWithCountingHandler handler [| "alias"; "list"; yield! option.Split('|') |]
            handlerCalls |> should equal 1
            exitCode |> should equal 0
            standardError |> should equal String.Empty
            received |> should equal (Some expected))

    /// Runs a command whose arguments can include a response file. Each `|` separates two arguments, and `@` is replaced by a
    /// file that holds the given lines.
    let private runWithResponseFile handler root (contents: string) (typed: string) =
        let path = Path.Combine(root, "arguments.rsp")
        File.WriteAllLines(path, contents.Split('|'))

        typed.Split('|')
        |> Array.map (fun arg -> if arg = "@" then $"@{path}" else arg)
        |> runWithCountingHandler handler

    /// Help text given to an option is that option's value. The command runs as it does with any other text, so an exception in
    /// it still follows the JSON rule.
    [<TestCase("", "--source|-h", "-h")>]
    [<TestCase("", "--source|--help", "--help")>]
    [<TestCase("", "--source|/?", "/?")>]
    [<TestCase("--source", "@|--Help", "--Help")>]
    [<TestCase("--source", "@|-h", "-h")>]
    [<TestCase("--source|-h", "@", "-h")>]
    let ``option text that looks like help follows the Json error rule`` (contents: string) (typed: string) (expected: string) =
        withTempDir (fun root ->
            let mutable received = None

            /// Keeps the text the command would have used, then fails.
            let handler (parseResult: CommandLine.ParseResult) =
                received <- Some(parseResult.GetValue(Common.Options.source))
                invalidOp "Synthetic list failure"

            let _, standardOut, standardError, handlerCalls = runWithResponseFile handler root contents $"alias|list|--output|Json|{typed}"

            handlerCalls |> should equal 1
            received |> should equal (Some expected)

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should equal "The command failed.")

    /// An option's value that looks like help doesn't skip the configuration check, so the command doesn't run without a
    /// repository.
    [<TestCase("", "commit|-m|-h")>]
    [<TestCase("", "commit|--message|--help")>]
    [<TestCase("-m", "commit|@|--Help")>]
    [<TestCase("", "commit|-m|text|-o|-h")>]
    let ``a message that looks like help still needs a repository configuration`` (contents: string) (typed: string) =
        withTempDir (fun root ->
            let exitCode, _, _, handlerCalls = runWithResponseFile (fun _ -> 0) root contents typed
            handlerCalls |> should equal 0
            exitCode |> should equal -1)

    /// A real request for help still prints help without running the command, even beside a message that looks like help. So does
    /// help text that the parser took as a value, when the arguments have a parse error.
    [<TestCase("", "commit|-h", 0)>]
    [<TestCase("", "commit|-m|text|--help", 0)>]
    [<TestCase("", "commit|-m|-h|--help", 0)>]
    [<TestCase("-m", "commit|@|-h|-h", 0)>]
    [<TestCase("--help", "commit|@", 0)>]
    [<TestCase("", "repository|set-allows-large-files|--allows-large-files|--help", 1)>]
    [<TestCase("", "branch|get-commits|--max-count|--help", 1)>]
    [<TestCase("", "commit|-m|-h|--bogus", 1)>]
    let ``a request for help never runs the command`` (contents: string) (typed: string) (expectedExitCode: int) =
        withTempDir (fun root ->
            let exitCode, standardOut, _, handlerCalls = runWithResponseFile (fun _ -> 0) root contents typed
            handlerCalls |> should equal 0
            exitCode |> should equal expectedExitCode
            standardOut |> should contain "Usage:")

    /// The value of a `--select` in a response file never becomes the value of an `-o` typed before the file.
    [<Test>]
    let ``a response file selection does not complete a typed output option`` () =
        withTempDir (fun root ->
            let exitCode, _, standardError, handlerCalls = runWithResponseFile (fun _ -> 0) root "--select|Json" "alias|list|-o|@"
            handlerCalls |> should equal 0
            exitCode |> should equal 1
            standardError |> should contain "'Json'")

    /// System.CommandLine returns 1 without a diagnostic when the handler observes cancellation.
    [<TestCase("Json")>]
    [<TestCase("Normal")>]
    let ``handler cancellation keeps the parser behavior`` (format: string) =
        withTempDir (fun _ ->
            /// Cancel before the fake operation produces any output.
            let cancel _ =
                CancellationToken(true).ThrowIfCancellationRequested()
                0

            let exitCode, standardOut, standardError, handlerCalls = runWithCountingHandler cancel [| "alias"; "list"; "--output"; format |]
            handlerCalls |> should equal 1
            exitCode |> should equal 1
            standardOut |> should equal String.Empty
            standardError |> should equal String.Empty)

    /// Verifies that a field missing from the command's declared result is refused before the command's handler runs.
    [<TestCase("branch commit -m x", "NoSuchField")>]
    [<TestCase("authenticate token create --name x", "NoSuchField")>]
    [<TestCase("authenticate token create --name x", "Summary.NoSuchField")>]
    [<TestCase("authenticate token create --name x", "sUmMaRy.NoSuchField")>]
    [<TestCase("branch get", "BranchName.NoSuchField")>]
    [<TestCase("branch get-commits", "BranchId")>]
    [<TestCase("config write", "NoSuchField")>]
    let ``unknown select field is refused before the command runs`` (command: string) (selector: string) =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let args = [| yield! command.Split(' '); "--select"; selector |]

            let exitCode, standardOut, standardError, handlerCalls = runWithFakeHandlers (Ok(GraceReturnValue.Create "done" "corr-fake-handler")) args

            handlerCalls |> should equal 0
            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain $"--select path '{selector}' was not found in ReturnValue.")

    /// Verifies that a declared field still runs the command once and prints only that field.
    [<TestCase("BranchName", "\"root\"")>]
    [<TestCase("bRaNcHnAmE", "\"root\"")>]
    [<TestCase("latestPROMOTION.cLass", "\"ReferenceDto\"")>]
    [<TestCase("LatestPromotion.Class", "\"ReferenceDto\"")>]
    let ``declared select field runs the command once and prints the field`` (selector: string) (expected: string) =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let exitCode, standardOut, standardError, handlerCalls =
                runWithFakeHandlers
                    (Ok(GraceReturnValue.Create Grace.Types.Branch.BranchDto.Default "corr-fake-handler"))
                    [| "branch"; "get"; "--select"; selector |]

            handlerCalls |> should equal 1
            exitCode |> should equal 0
            standardError |> should equal String.Empty
            standardOut.Trim() |> should equal expected)

    /// Verifies that JSON output without a selection still runs the command once and prints the whole envelope.
    [<Test>]
    let ``json output without select runs the command once`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let exitCode, standardOut, _, handlerCalls =
                runWithFakeHandlers
                    (Ok(GraceReturnValue.Create Grace.Types.Branch.BranchDto.Default "corr-fake-handler"))
                    [| "branch"; "get"; "--output"; "Json" |]

            handlerCalls |> should equal 1
            exitCode |> should equal 0

            (assertGraceEnvelope standardOut).GetProperty("ReturnValue").GetProperty("BranchName").GetString()
            |> should equal "root")

    /// Verifies that render output json error writes grace error envelope with shared field names.
    [<Test>]
    let ``renderOutput json error writes GraceError envelope with shared field names`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "--output"; "Json" |])
        let error = GraceError.Create "Cannot read [id]/my%20file" "corr-json-error"

        /// Builds standard out test data used to exercise CLI program behavior.
        let standardOut, standardError = captureStdoutAndStderr (fun () -> Common.renderOutput parseResult (Error error) |> should equal -1)

        standardError |> should equal String.Empty

        use document = parseJsonOutput standardOut
        let rootElement = document.RootElement

        rootElement.GetProperty("Error").GetString()
        |> should equal "Cannot read [id]/my%20file"

        rootElement.GetProperty("CorrelationId").GetString()
        |> should equal "corr-json-error"

        /// Tracks camel Case Correlation Id changes so this scenario can assert the resulting side effect explicitly.
        let mutable camelCaseCorrelationId = Unchecked.defaultof<JsonElement>

        rootElement.TryGetProperty("correlationId", &camelCaseCorrelationId)
        |> should equal false

        Constants.JsonSerializerOptions.PropertyNamingPolicy |> should equal null

    /// Verifies that quiet configuration lookup reports a missing repository without creating configuration files.
    [<Test>]
    let ``configuration lookup reports missing config without creating files`` () =
        withTempDir (fun root ->
            match tryCurrent () with
            | Error(ConfigurationFileNotFound message) -> message |> should contain "graceconfig.json"
            | Error(ConfigurationFileMalformed _) -> failwith "Expected a missing configuration result."
            | Ok _ -> failwith "Expected configuration lookup to fail in an empty directory."

            File.Exists(Path.Combine(root, ".grace", "graceconfig.json"))
            |> should equal false)

    /// Verifies that agent bootstrap remains config-independent through the public CLI entry point.
    [<Test>]
    let ``agent bootstrap succeeds without config through program entry point`` () =
        withTempDir (fun root ->
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "agent"
                        "bootstrap"
                        "--agent-id"
                        "11111111-1111-1111-1111-111111111111"
                        "--display-name"
                        "Codex"
                        "--output"
                        "Silent"
                    |]

            exitCode |> should equal 0
            standardOut |> should equal String.Empty
            standardError |> should equal String.Empty

            File.Exists(Path.Combine(root, ".grace", "agent-session-state.json"))
            |> should equal true

            File.Exists(Path.Combine(root, ".grace", "graceconfig.json"))
            |> should equal false)

    /// Verifies that missing config in json equals mode emits one error document on stdout.
    [<Test>]
    let ``missing config in json equals mode emits one error document on stdout`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output=Json"; "branch"; "get" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut |> should contain "graceconfig.json")

    /// Verifies that the status alias accepts direct lowercase verbose output and selects human-readable verbose mode.
    [<Test>]
    let ``status accepts direct lowercase verbose output`` () =
        withTempDir (fun _ ->
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "status"; "--output"; "verbose" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            if Environment.OSVersion.Platform = PlatformID.Win32NT then
                standardOut |> should contain "graceconfig.json"
                standardOut |> should contain "Elapsed:"

                standardOut |> should not' (contain "Argument 'verbose' not recognized")
            else
                standardOut |> should contain "Argument 'verbose' not recognized"

                standardOut |> should contain "'Verbose'")

    /// Verifies that missing config in mixed case json equals mode emits one error document on stdout.
    [<Test>]
    let ``missing config in mixed-case json equals mode emits one error document on stdout`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--OUTPUT=Json"; "branch"; "get" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut |> should contain "graceconfig.json")

    /// Verifies that earlier non json output token does not mask later json intent.
    [<Test>]
    let ``earlier non-json output token does not mask later json intent`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Normal"; "--output=Json"; "branch"; "get" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut |> ignore)

    /// Verifies that malformed split output option does not mask later long json intent.
    [<Test>]
    let ``malformed split output option does not mask later long json intent`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "--output"; "Json"; "branch"; "get" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut |> ignore)

    /// Verifies that malformed split output option does not mask later short json intent.
    [<Test>]
    let ``malformed split output option does not mask later short json intent`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "-o"; "-o"; "Json"; "branch"; "get" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut |> ignore)

    /// Verifies that parse error in json mode emits one error document on stdout.
    [<Test>]
    let ``parse error in json mode emits one error document on stdout`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr [| "--output"; "Json"; "repository"; "init"; "--definitely-not-an-option" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            use document = parseJsonOutput standardOut
            let rootElement = document.RootElement

            rootElement.GetProperty("Error").GetString()
            |> should contain "Unrecognized command or argument")

    /// Verifies that parse error in json equals mode emits one error document on stdout.
    [<Test>]
    let ``parse error in json equals mode emits one error document on stdout`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output=Json"; "repository"; "init"; "--definitely-not-an-option" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut
            |> should contain "Unrecognized command or argument")

    /// Verifies that short equals json output spelling emits json error envelope.
    [<Test>]
    let ``short equals json output spelling emits json error envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "-o=Json"; "repository"; "init"; "--definitely-not-an-option" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            assertJsonErrorOutput standardOut |> ignore)

    /// Verifies that lowercase json selects the JSON error envelope on case-insensitive platforms.
    [<Test>]
    let ``lowercase json value selects json error envelope`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "json"; "repository"; "init" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            if Environment.OSVersion.Platform = PlatformID.Win32NT then
                assertJsonErrorOutput standardOut |> should contain "graceconfig.json"
            else
                let error = assertJsonErrorOutput standardOut

                error |> should contain "Argument 'json' not recognized"

                error |> should contain "'Json'")

    /// Verifies that catch all exception in json mode emits one error document on stdout.
    [<Test>]
    let ``catch all exception in json mode emits one error document on stdout`` () =
        withTempDir (fun root ->
            writeInvalidConfig root

            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "authorize"; "list-roles" |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            use document = parseJsonOutput standardOut
            let rootElement = document.RootElement

            rootElement.GetProperty("Error").GetString() |> should not' (equal String.Empty)

            rootElement.GetProperty("Exception").ValueKind
            |> should equal JsonValueKind.Object

            rootElement.GetProperty("CorrelationId").GetString()
            |> should not' (equal String.Empty)

            standardOut |> should not' (contain "Exception:"))

    /// Verifies that a failed configuration write throws without emitting helper diagnostics to stdout.
    [<Test>]
    let ``configuration writer failure throws without stdout diagnostics`` () =
        withTempDir (fun root ->
            let configurationPath = Path.Combine(root, "configuration-target")

            Directory.CreateDirectory(configurationPath) |> ignore

            let mutable capturedException: exn option = None

            let standardOut =
                captureOutput (fun () ->
                    try
                        saveConfigFile configurationPath (GraceConfiguration())
                    with ex ->
                        capturedException <- Some ex)

            match capturedException with
            | Some(:? UnauthorizedAccessException) -> ()
            | Some ex -> Assert.Fail($"Expected a configuration write access failure, got {ex.GetType().FullName}.")
            | None -> Assert.Fail("Expected configuration write to throw.")

            standardOut |> should equal String.Empty)

    /// Verifies that a failed configuration write does not publish the proposed configuration to the process cache.
    [<Test>]
    let ``configuration update failure preserves current cache`` () =
        if Environment.OSVersion.Platform <> PlatformID.Win32NT then
            Assert.Ignore("This focused file-sharing failure injection is specific to the supported Windows filesystem.")

        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let proposedConfiguration = Current()
            let originalOwnerName = proposedConfiguration.OwnerName
            proposedConfiguration.OwnerName <- OwnerName "proposed-owner"

            let configurationPath = Path.Combine(proposedConfiguration.ConfigurationDirectory, Constants.GraceConfigFileName)
            use readLock = new FileStream(configurationPath, FileMode.Open, FileAccess.Read, FileShare.Read)
            let mutable capturedException: exn option = None

            try
                updateConfiguration proposedConfiguration
            with ex ->
                capturedException <- Some ex

            capturedException |> Option.isSome |> should equal true

            Current().OwnerName |> should equal originalOwnerName)

    /// Verifies that a direct configuration-write failure remains one JSON error document without stack text.
    [<Test>]
    let ``config write json failure emits one structured error without stack text`` () =
        withTempDir (fun root ->
            let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
            let configurationPath = Path.Combine(graceDirectory, Constants.GraceConfigFileName)

            Directory.CreateDirectory(graceDirectory) |> ignore

            Directory.CreateDirectory(configurationPath) |> ignore

            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "config"; "write"; "--directory"; root |]

            exitCode |> should equal -1
            standardError |> should equal String.Empty

            let error = assertJsonErrorOutput standardOut
            error |> should not' (equal String.Empty)

            standardOut |> should not' (contain "Stack trace:")

            standardOut |> should not' (contain "Exception:")
            standardOut |> should not' (contain "at Grace."))

    /// Creates a working directory below root whose .grace holds this configuration text, a local state database, and a cached object.
    let private createWorkingCopyForConfigWrite (root: string) (configurationText: string) =
        let workingCopy = Path.Combine(root, "working-copy")
        let graceDirectory = Path.Combine(workingCopy, Constants.GraceConfigDirectory)
        let objectDirectory = Path.Combine(graceDirectory, Constants.GraceObjectsDirectory)

        Directory.CreateDirectory(objectDirectory) |> ignore

        File.WriteAllText(Path.Combine(graceDirectory, Constants.GraceConfigFileName), configurationText)
        // Neither file is valid UTF-8, so reading or rewriting one as text would change its bytes.
        File.WriteAllBytes(Path.Combine(graceDirectory, Constants.GraceLocalStateDbFileName), [| 0uy; 255uy; 13uy; 10uy; 128uy |])
        File.WriteAllBytes(Path.Combine(objectDirectory, "only-copy.bin"), [| 254uy; 0uy; 10uy; 192uy |])
        workingCopy

    /// Reads the bytes of every file below a directory as hexadecimal text, so a test can show that a command changed, added, and deleted nothing.
    let private readAllFiles (directory: string) =
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
        |> Array.map (fun path -> Path.GetRelativePath(directory, path), Convert.ToHexString(File.ReadAllBytes path))
        |> Array.sortBy fst

    /// Verifies that overwriting an unconnected configuration restores the defaults and keeps every other file in .grace.
    [<Test>]
    let ``config write overwrite replaces only an unconnected configuration file`` () =
        withTempDir (fun root ->
            let configuration = GraceConfiguration(ServerUri = "http://example.invalid:1234")
            let workingCopy = createWorkingCopyForConfigWrite root (serialize configuration)
            let configurationName = Path.Combine(Constants.GraceConfigDirectory, Constants.GraceConfigFileName)
            let before = readAllFiles workingCopy

            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "config"
                        "write"
                        "--overwrite"
                        "--directory"
                        workingCopy
                    |]

            Assert.That(exitCode, Is.Zero, standardOut + standardError)

            let after = readAllFiles workingCopy
            let exceptConfiguration = Array.filter (fun (name, _) -> name <> configurationName)

            after |> Array.map fst |> should equal (before |> Array.map fst)

            exceptConfiguration after |> should equal (exceptConfiguration before)

            let written = deserialize<GraceConfiguration>(File.ReadAllText(Path.Combine(workingCopy, configurationName)))

            written.ServerUri |> should equal "http://127.0.0.1:5000")

    /// Verifies that overwriting a connected configuration is refused, whether the file names the Repository by id or by name.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``config write overwrite refuses a connected working copy`` (identifiedById: bool) =
        withTempDir (fun root ->
            let configuration =
                if identifiedById then
                    GraceConfiguration(RepositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333"))
                else
                    GraceConfiguration(RepositoryName = "connected-repository")

            let workingCopy = createWorkingCopyForConfigWrite root (serialize configuration)
            let before = readAllFiles workingCopy

            let exitCode, standardOut, standardError =
                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "config"
                        "write"
                        "--overwrite"
                        "--directory"
                        workingCopy
                    |]

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "is connected to a Repository"

            readAllFiles workingCopy |> should equal before)

    /// Verifies that overwriting an unreadable configuration is refused with a Grace error, from inside the directory and through --directory.
    [<TestCase("not json", true)>]
    [<TestCase("not json", false)>]
    [<TestCase("null", true)>]
    [<TestCase("null", false)>]
    [<TestCase("", true)>]
    [<TestCase("", false)>]
    let ``config write overwrite refuses an unreadable configuration`` (configurationText: string) (runInside: bool) =
        withTempDir (fun root ->
            let workingCopy = createWorkingCopyForConfigWrite root configurationText
            let before = readAllFiles workingCopy

            let directoryArguments =
                if runInside then
                    Environment.CurrentDirectory <- workingCopy
                    Array.empty
                else
                    [| "--directory"; workingCopy |]

            let run outputFormat =
                runWithCapturedStdoutAndStderr (Array.append [| "--output"; outputFormat; "config"; "write"; "--overwrite" |] directoryArguments)

            let jsonExitCode, jsonOutput, jsonError = run "Json"
            jsonExitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams jsonOutput jsonError
            |> should contain "can't read the file"

            let humanExitCode, humanOutput, humanError = run "Normal"
            humanExitCode |> should equal -1

            humanOutput |> should contain "Grace did not overwrite"

            humanOutput + humanError |> should not' (contain "InvalidOperationException")

            readAllFiles workingCopy |> should equal before)

    /// Verifies that a failed replacement keeps the old configuration and every other file, and leaves no temporary file.
    [<Test>]
    let ``config write overwrite failure keeps the old configuration`` () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Only Windows refuses to replace a file that another process has open.")

        withTempDir (fun root ->
            let configuration = GraceConfiguration(ServerUri = "http://example.invalid:1234")
            let workingCopy = createWorkingCopyForConfigWrite root (serialize configuration)
            let before = readAllFiles workingCopy
            let configurationPath = Path.Combine(workingCopy, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

            let exitCode, standardOut, standardError =
                // Grace can still read the file, so the command gets as far as replacing it.
                use _ = new FileStream(configurationPath, FileMode.Open, FileAccess.Read, FileShare.Read)

                runWithCapturedStdoutAndStderr
                    [|
                        "--output"
                        "Json"
                        "config"
                        "write"
                        "--overwrite"
                        "--directory"
                        workingCopy
                    |]

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should not' (contain "Grace did not overwrite")

            standardOut |> should not' (contain "at Grace.")
            readAllFiles workingCopy |> should equal before)

    /// Verifies that an existing configuration is left alone when --overwrite is not given.
    [<Test>]
    let ``config write without overwrite leaves an existing configuration alone`` () =
        withTempDir (fun root ->
            let configuration = GraceConfiguration(ServerUri = "http://example.invalid:1234")
            let workingCopy = createWorkingCopyForConfigWrite root (serialize configuration)
            let before = readAllFiles workingCopy

            let exitCode, standardOut, standardError = runWithCapturedStdoutAndStderr [| "--output"; "Json"; "config"; "write"; "--directory"; workingCopy |]

            Assert.That(exitCode, Is.Zero, standardOut + standardError)
            readAllFiles workingCopy |> should equal before)

    /// Builds the JSON-mode arguments for `grace config write`.
    let private configWriteArguments overwrite directoryArguments =
        Array.concat
            [
                [| "--output"; "Json"; "config"; "write" |]
                (if overwrite then [| "--overwrite" |] else Array.empty)
                directoryArguments
            ]

    /// Verifies that a filtered working directory is refused by the configuration in the requested directory, not the current one.
    /// The configuration names no Repository, so only its FilteredReferenceId shows that the directory is filtered.
    [<TestCase("inside", true)>]
    [<TestCase("inside", false)>]
    [<TestCase("outside", true)>]
    [<TestCase("outside", false)>]
    [<TestCase("subdirectory", true)>]
    [<TestCase("subdirectory", false)>]
    let ``config write refuses a filtered directory without a Repository`` (place: string) (overwrite: bool) =
        withTempDir (fun root ->
            let configuration = GraceConfiguration(FilteredReferenceId = Guid.Parse("66666666-6666-6666-6666-666666666666"))
            let workingCopy = createWorkingCopyForConfigWrite root (serialize configuration)
            let nested = Path.Combine(workingCopy, "nested")
            Directory.CreateDirectory(nested) |> ignore
            let before = readAllFiles workingCopy

            let directoryArguments =
                match place with
                | "inside" ->
                    Environment.CurrentDirectory <- workingCopy
                    Array.empty
                | "outside" -> [| "--directory"; workingCopy |]
                | _ -> [| "--directory"; nested |]

            let exitCode, standardOut, standardError =
                configWriteArguments overwrite directoryArguments
                |> runWithCapturedStdoutAndStderr

            exitCode |> should equal -1

            assertGraceErrorEnvelopeOnCleanStreams standardOut standardError
            |> should contain "filtered working directory is read-only"

            readAllFiles workingCopy |> should equal before)

    /// Verifies that running inside a filtered working directory does not stop a write to an unrelated directory.
    [<Test>]
    let ``config write from a filtered directory can write another directory`` () =
        withTempDir (fun root ->
            let configuration = GraceConfiguration(FilteredReferenceId = Guid.Parse("66666666-6666-6666-6666-666666666666"))
            let filtered = createWorkingCopyForConfigWrite root (serialize configuration)
            let other = Path.Combine(root, "other")
            Directory.CreateDirectory(other) |> ignore
            let before = readAllFiles filtered
            Environment.CurrentDirectory <- filtered

            let exitCode, standardOut, standardError =
                configWriteArguments false [| "--directory"; other |]
                |> runWithCapturedStdoutAndStderr

            Assert.That(exitCode, Is.Zero, standardOut + standardError)

            File.Exists(Path.Combine(other, Constants.GraceConfigDirectory, Constants.GraceConfigFileName))
            |> should equal true

            readAllFiles filtered |> should equal before)

    /// Verifies that writing a missing configuration adds only that file beside existing local state and cached objects.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``config write keeps local state and objects when the configuration is missing`` (overwrite: bool) =
        withTempDir (fun root ->
            let workingCopy = createWorkingCopyForConfigWrite root "{}"
            let configurationName = Path.Combine(Constants.GraceConfigDirectory, Constants.GraceConfigFileName)
            File.Delete(Path.Combine(workingCopy, configurationName))
            let before = readAllFiles workingCopy

            let exitCode, standardOut, standardError =
                configWriteArguments overwrite [| "--directory"; workingCopy |]
                |> runWithCapturedStdoutAndStderr

            Assert.That(exitCode, Is.Zero, standardOut + standardError)

            let written, others =
                readAllFiles workingCopy
                |> Array.partition (fun (name, _) -> name = configurationName)

            written.Length |> should equal 1
            others |> should equal before)

    /// Verifies that an overwrite waits for a running Connect, then refuses the configuration that Connect saved.
    /// The command runs on this thread until it first waits, so it has already tried the lease when its task is returned.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``config write overwrite waits for Connect and keeps what it saved`` (configurationExists: bool) =
        withTempDir (fun root ->
            let workingCopy = createWorkingCopyForConfigWrite root (serialize (GraceConfiguration()))
            let configurationPath = Path.Combine(workingCopy, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

            if not configurationExists then
                File.Delete(configurationPath)

            let parseResult = GraceCommand.fullRootCommand.Value.Parse(configWriteArguments true [| "--directory"; workingCopy |])

            let connectLease = (WorkingDirectoryUpdateCoordination.Lease.acquireConnect workingCopy CancellationToken.None).GetAwaiter().GetResult()

            let write, connected =
                try
                    let write = Config.writeDefaultConfiguration ignore parseResult workingCopy true CancellationToken.None
                    write.IsCompleted |> should equal false

                    GraceConfiguration(RepositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333"))
                    |> saveConfigFile configurationPath

                    write, readAllFiles workingCopy
                finally
                    WorkingDirectoryUpdateCoordination.Lease.dispose connectLease

            match write.GetAwaiter().GetResult() with
            | Ok() -> Assert.Fail("The overwrite replaced a configuration that Connect had just saved.")
            | Error error -> error.Error |> should contain "is connected to a Repository"

            readAllFiles workingCopy |> should equal connected)

    /// Verifies that a Connect that starts after the overwrite's checks waits until the new configuration is in place.
    [<Test>]
    let ``Connect waits until config write overwrite has replaced the configuration`` () =
        withTempDir (fun root ->
            let workingCopy = createWorkingCopyForConfigWrite root (serialize (GraceConfiguration(ServerUri = "http://example.invalid:1234")))
            let configurationPath = Path.Combine(workingCopy, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)
            let parseResult = GraceCommand.fullRootCommand.Value.Parse(configWriteArguments true [| "--directory"; workingCopy |])
            let connect = ref None

            /// Starts a Connect's wait for its lease. The first attempt finishes before the task is returned.
            let startConnect () =
                let waiting = WorkingDirectoryUpdateCoordination.Lease.acquireConnect workingCopy CancellationToken.None
                connect.Value <- Some(waiting, waiting.IsCompleted)

            let write = Config.writeDefaultConfiguration startConnect parseResult workingCopy true CancellationToken.None

            match write.GetAwaiter().GetResult() with
            | Ok() -> ()
            | Error error -> Assert.Fail(error.Error)

            match connect.Value with
            | None -> Assert.Fail("The overwrite never reached its save.")
            | Some(waiting, acquiredDuringWrite) ->
                use _ = waiting.GetAwaiter().GetResult()
                acquiredDuringWrite |> should equal false

                let written = deserialize<GraceConfiguration>(File.ReadAllText configurationPath)

                written.ServerUri |> should equal "http://127.0.0.1:5000")

    /// Verifies that missing config in human mode remains human oriented.
    [<Test>]
    let ``missing config in human mode remains human oriented`` () =
        withTempDir (fun _ ->
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, standardOut, _ = runWithCapturedStdoutAndStderr [| "branch"; "get" |]

            exitCode |> should equal -1

            standardOut.TrimStart().StartsWith("{", StringComparison.Ordinal)
            |> should equal false

            standardOut |> should contain "graceconfig.json")

    /// Verifies that verbose parse result shows resolved ids.
    [<Test>]
    let ``verbose parse result shows resolved ids`` () =
        withTempDir (fun root ->
            let ownerId = Guid.NewGuid()
            let orgId = Guid.NewGuid()
            let repoId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            writeValidConfig root ownerId orgId repoId branchId

            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authorize"; "grant-role" |])

            let output = captureOutput (fun () -> Common.printParseResult parseResult)

            output |> should contain "Resolved values:"
            output |> should contain $"{ownerId}"
            output |> should contain $"{orgId}"
            output |> should contain $"{repoId}"
            output |> should contain $"{branchId}")

    /// Verifies that verbose parse output shows the exact implicit or explicit correlation ID used by the command.
    [<Test>]
    let ``verbose parse result shows effective correlation id`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let implicitParseResult = GraceCommand.fullRootCommand.Value.Parse([| "branch"; "status"; "--output"; "Verbose" |])

            implicitParseResult.Errors.Count |> should equal 0

            let implicitCorrelationId = Common.getCorrelationId implicitParseResult
            let implicitOutput = captureOutput (fun () -> Common.printParseResult implicitParseResult)

            implicitOutput |> should contain $"--correlation-id <{implicitCorrelationId}>"

            implicitOutput |> should contain $"--correlation-id: {implicitCorrelationId}"

            implicitOutput |> should not' (contain "--correlation-id <>")

            let explicitCorrelationId = "verbose-correlation-id"

            let explicitParseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "branch"
                        "status"
                        "--correlation-id"
                        explicitCorrelationId
                        "--output"
                        "Verbose"
                    |]
                )

            explicitParseResult.Errors.Count |> should equal 0

            let explicitOutput = captureOutput (fun () -> Common.printParseResult explicitParseResult)

            explicitOutput |> should contain $"--correlation-id <{explicitCorrelationId}>"

            explicitOutput |> should contain $"--correlation-id: {explicitCorrelationId}")

    /// Checks the entire output so an extra diagnostic before the error also fails the test.
    let private assertCreateRefusal format message (action: unit -> int) =
        let stdout, stderr = captureStdoutAndStderr (fun () -> action () |> should equal -1)
        stderr |> should equal String.Empty

        match format with
        | "Json" ->
            use document = parseJsonOutput stdout
            let error = document.RootElement

            error.GetProperty("Error").GetString() |> should equal message

            error.GetProperty("CorrelationId").GetString()
            |> should equal "server-correlation"

            let properties = error.GetProperty("Properties")

            properties.GetProperty("ServerProperty").GetString()
            |> should equal "server value"

            properties.GetProperty("StatusCode").GetString() |> should equal "BadRequest"
        | _ -> stdout.Trim() |> should equal message

    /// Runs the Repository action and SDK with an in-memory POST and no configuration update.
    let private checkRepositoryCreate (format: string) succeeds (selector: string) =
        let repositoryId = "33333333-3333-3333-3333-333333333333"

        let parseResult =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "repository"
                    "create"
                    "--owner-id"
                    "11111111-1111-1111-1111-111111111111"
                    "--organization-id"
                    "22222222-2222-2222-2222-222222222222"
                    "--repository-id"
                    repositoryId
                    "--repository-name"
                    "sample-repo"
                    "--do-not-switch"
                    "--output"
                    format
                    if selector <> "" then
                        "--select"
                        selector
                |]
            )

        parseResult.Errors.Count |> should equal 0
        let message = "The repository name is already in use."

        let status, body =
            if succeeds then
                let reply = (GraceReturnValue.Create "ok" "server-correlation").enhance("ServerProperty", "server value")
                let created = Grace.Types.Repository.CreateRepositoryResult.FromSuccess (Guid.Parse repositoryId) "sample-repo" reply
                created.EventTime |> should equal reply.EventTime
                created.Properties["ServerProperty"] |> should equal (box "server value")
                HttpStatusCode.OK, serialize created
            else
                let error = (GraceError.Create message "server-correlation").enhance("ServerProperty", "server value")

                HttpStatusCode.BadRequest, serialize error

        use response = new HttpResponseMessage(status, Content = new StringContent(body))
        let mutable calls = 0

        /// Returns the SDK result without sending a request.
        let post (_, route) =
            calls <- calls + 1
            Grace.SDK.Common.readPostResponse<Grace.Types.Repository.CreateRepositoryResult> "client-correlation" route NodaTime.Duration.Zero response

        let command = Grace.CLI.Command.Repository.Create(fun parameters -> Grace.SDK.Repository.CreateWith(parameters, post))

        /// Invokes only the create action with explicit IDs and no configuration update.
        let invoke () = command.InvokeAsync(parseResult, CancellationToken.None).GetAwaiter().GetResult()

        if succeeds then
            let stdout, stderr = captureStdoutAndStderr (fun () -> invoke () |> should equal 0)
            stderr |> should equal String.Empty

            match format with
            | _ when selector <> "" ->
                use document = JsonDocument.Parse(stdout)
                let expected = if selector = "RepositoryId" then repositoryId else "sample-repo"
                document.RootElement.GetString() |> should equal expected
            | "Json" ->
                use document = parseJsonOutput stdout
                let result = document.RootElement
                let value = result.GetProperty("ReturnValue")

                value.GetProperty("RepositoryId").GetGuid()
                |> should equal (Guid.Parse repositoryId)

                value.GetProperty("RepositoryName").GetString() |> should equal "sample-repo"
                value.GetProperty("Message").GetString() |> should equal "ok"

                result.GetProperty("CorrelationId").GetString()
                |> should equal "server-correlation"
            | "Silent"
            | "Minimal" -> stdout |> should equal String.Empty
            | _ ->
                let diagnostic = $"Creating repository: RepositoryId: {repositoryId}; RepositoryName: sample-repo."
                stdout.Split(diagnostic, StringSplitOptions.None).Length |> should equal 2
        else
            assertCreateRefusal format message invoke

        calls |> should equal 1

    /// Only human output includes the successful Repository diagnostic.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    [<TestCase("Json")>]
    [<TestCase("Silent")>]
    [<TestCase("Minimal")>]
    let ``repository create success respects output mode`` format = checkRepositoryCreate format true ""

    /// Both fields are selectable through the command contract and the ordinary SDK response.
    [<TestCase("Normal", "RepositoryId")>]
    [<TestCase("Normal", "RepositoryName")>]
    [<TestCase("Verbose", "RepositoryId")>]
    [<TestCase("Verbose", "RepositoryName")>]
    let ``repository create projects a single field`` (format: string) (field: string) =
        let identity = CommandOutputContract.commandIdentity [ "repository" ] "create"
        let entry = CommandOutputContract.tryFind identity |> Option.get
        entry.SupportsSelect |> should equal true
        CommandOutputContract.returnValueAllowsPath entry [ field ] |> should equal true
        checkRepositoryCreate format true field

    /// A refusal still emits just the server error.
    [<TestCase("Normal")>]
    [<TestCase("Json")>]
    let ``repository create refusal prints only the error`` format = checkRepositoryCreate format false ""

    /// Renders a fabricated SDK error without invoking the command or sending a request.
    [<TestCase("Normal")>]
    [<TestCase("Json")>]
    let ``pending approval response renders a table or structured JSON`` (format: string) =
        task {
            let requestId = Guid.NewGuid()

            let summary =
                { Grace.Types.Webhooks.PromotionSetApprovalSummary.NotRequired (Guid.NewGuid()) (Guid.NewGuid()) 1 with
                    State = Grace.Types.Webhooks.PromotionSetApprovalState.Pending
                    ApprovalRequestId = Some requestId
                    RequiredResponder = Some "maintainer"
                }

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "promotion-set"
                        "apply"
                        "--promotion-set"
                        string summary.PromotionSetId
                        "--output"
                        format
                    |]
                )

            parseResult.Errors.Count |> should equal 0
            let error = GraceError.Create "Approval is required." "server-correlation"
            error.Properties["ApprovalSummary"] <- summary
            use response = new HttpResponseMessage(HttpStatusCode.BadRequest, Content = new StringContent(serialize error))
            let! result = Grace.SDK.Common.readPostResponse<string> "client-correlation" "promotion-set/apply" NodaTime.Duration.Zero response

            let pending =
                match result with
                | Ok _ -> failwith "Expected the pending approval error."
                | Error received ->
                    PromotionSetCommand.tryApprovalSummaryFromProperties received.Properties
                    |> Option.defaultWith (fun () -> failwith "Missing approval summary.")

            let stdout, stderr =
                captureStdoutAndStderr (fun () ->
                    AnsiConsole.Profile.Width <- 140
                    ApprovalCommand.renderPendingApproval parseResult pending
                    Common.renderOutput parseResult result |> should equal -1)

            stderr |> should equal String.Empty

            if format = "Json" then
                use document = JsonDocument.Parse(stdout)
                let value = document.RootElement.GetProperty("Properties").GetProperty("ApprovalSummary")
                value.ValueKind |> should equal JsonValueKind.Object
                let rendered = deserialize<Grace.Types.Webhooks.PromotionSetApprovalSummary>(value.GetRawText())

                rendered.State
                |> should equal Grace.Types.Webhooks.PromotionSetApprovalState.Pending

                value.GetProperty("ApprovalRequestId").GetGuid() |> should equal requestId
                value.GetProperty("RequiredResponder").GetString() |> should equal "maintainer"
            else
                /// Checks each value on its own row so the command cannot supply a missing request ID.
                let assertRow (label: string) (value: string) =
                    let row = stdout.Split('\n') |> Array.find (fun line -> line.Contains(label))

                    row.Split([| '│'; '|' |], StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries)
                    |> should equal [| label; value |]

                assertRow "ApprovalState" "Pending"
                assertRow "ApprovalRequestId" (string requestId)
                assertRow "RequiredResponder" "maintainer"
                assertRow "NextCommand" $"grace approval request approve --request {requestId}"
        }

    /// Reads a synthetic refusal without invoking authentication.
    let private readTokenError response =
        Grace.SDK.PersonalAccessToken.readPostError<string> "client-correlation" "authenticate/token/create" NodaTime.Duration.Zero response

    /// Passes a refused token creation from the SDK to the CLI renderer.
    [<TestCase("Normal")>]
    [<TestCase("Json")>]
    let ``token create reports a refusal once in the requested format`` (format: string) =
        task {
            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "authenticate"
                        "token"
                        "create"
                        "--name"
                        "already-used"
                        "--output"
                        format
                    |]
                )

            parseResult.Errors.Count |> should equal 0
            let message = "Token name already exists."

            let error = (GraceError.Create message "server-correlation").enhance("ServerProperty", "server value")

            use response = new HttpResponseMessage(HttpStatusCode.BadRequest, Content = new StringContent(serialize error))

            let! result = readTokenError response
            assertCreateRefusal format message (fun () -> Common.renderOutput parseResult result)
        }

    /// A token endpoint can return plain text on a 400. A 404 must still hide even a structured response body.
    [<Test>]
    let ``token errors keep plain text for 400 and hide the body for 404`` () =
        task {
            use badRequest = new HttpResponseMessage(HttpStatusCode.BadRequest, Content = new StringContent("Invalid request."))
            let body = serialize (GraceError.Create "Unexpected body" "server-correlation")
            use notFound = new HttpResponseMessage(HttpStatusCode.NotFound, Content = new StringContent(body))

            match! readTokenError badRequest with
            | Error error -> error.Error |> should equal "Invalid request."
            | Ok _ -> Assert.Fail("Expected a refused request.")

            match! readTokenError notFound with
            | Error error ->
                error.Error
                |> should equal "Server endpoint authenticate/token/create not found."

                error.CorrelationId |> should equal "client-correlation"
            | Ok _ -> Assert.Fail("Expected a missing endpoint.")
        }

    /// Verifies that verbose create output describes deferred hierarchy identities instead of the empty parser sentinel.
    [<Test>]
    let ``verbose repository create describes implicit hierarchy identities symbolically`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "repository"
                        "create"
                        "--repository-name"
                        "truthful-identities"
                        "--output"
                        "Verbose"
                    |]
                )

            parseResult.Errors.Count |> should equal 0

            let graceIds = Common.resolveCreateGraceIdsWith (fun () -> Guid.Parse("99999999-9999-9999-9999-999999999999")) OptionName.RepositoryId parseResult

            let output = captureOutput (fun () -> Common.printParseResultWithResolvedValues parseResult (Some graceIds))

            output |> should contain "owner-id: current OwnerId"

            output |> should contain "organization-id: current OrganizationId"

            output |> should contain "repository-id: new Guid"

            output |> should not' (contain "00000000-0000-0000-0000-000000000000"))

    /// Verifies that every hierarchy create request reuses the exact ID shown in resolved verbose output.
    [<Test>]
    let ``hierarchy create requests reuse their single resolved identity`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root
            let createdId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")

            let cases =
                [
                    [| "owner"; "create"; "--owner-name"; "owner-name"; "--output"; "Verbose" |],
                    OptionName.OwnerId,
                    "OwnerId",
                    (fun _ graceIds -> (Grace.CLI.Command.Owner.buildCreateParameters graceIds).OwnerId)
                    [|
                        "organization"
                        "create"
                        "--organization-name"
                        "organization-name"
                        "--output"
                        "Verbose"
                    |],
                    OptionName.OrganizationId,
                    "OrganizationId",
                    (fun _ graceIds -> (Grace.CLI.Command.Organization.buildCreateParameters graceIds).OrganizationId)
                    [|
                        "repository"
                        "create"
                        "--repository-name"
                        "repository-name"
                        "--output"
                        "Verbose"
                    |],
                    OptionName.RepositoryId,
                    "RepositoryId",
                    (fun _ graceIds -> (Grace.CLI.Command.Repository.buildCreateParameters graceIds).RepositoryId)
                    [| "branch"; "create"; "--branch-name"; "branch-name"; "--output"; "Verbose" |],
                    OptionName.BranchId,
                    "BranchId",
                    (fun parseResult graceIds -> (Grace.CLI.Command.Branch.buildCreateParameters parseResult graceIds String.Empty String.Empty).BranchId)
                ]

            for args, createdIdOptionName, resolvedLabel, requestId in cases do
                let parseResult = GraceCommand.fullRootCommand.Value.Parse(args)
                parseResult.Errors.Count |> should equal 0
                let mutable generatedCount = 0

                let graceIds =
                    Common.resolveCreateGraceIdsWith
                        (fun () ->
                            generatedCount <- generatedCount + 1
                            createdId)
                        createdIdOptionName
                        parseResult

                generatedCount |> should equal 1

                let output = captureOutput (fun () -> Common.printParseResultWithResolvedValues parseResult (Some graceIds))

                output |> should contain $"{resolvedLabel}: {createdId}"

                requestId parseResult graceIds |> should equal (createdId.ToString())

                output |> should contain $"{createdIdOptionName}: new Guid"

                output |> should not' (contain $"{resolvedLabel}: {Guid.Empty}"))

    /// Verifies that an explicit create ID remains unchanged and bypasses ID generation.
    [<Test>]
    let ``explicit repository create identity is displayed and sent unchanged`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root
            let explicitId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "repository"
                        "create"
                        "--repository-name"
                        "explicit-identity"
                        "--repository-id"
                        explicitId.ToString()
                        "--output"
                        "Verbose"
                    |]
                )

            parseResult.Errors.Count |> should equal 0

            let graceIds =
                Common.resolveCreateGraceIdsWith
                    (fun () ->
                        Assert.Fail("Explicit identity must not generate a replacement GUID.")
                        Guid.Empty)
                    OptionName.RepositoryId
                    parseResult

            let parameters = Grace.CLI.Command.Repository.buildCreateParameters graceIds
            let output = captureOutput (fun () -> Common.printParseResultWithResolvedValues parseResult (Some graceIds))

            parameters.RepositoryId |> should equal (explicitId.ToString())

            output |> should contain $"--repository-id: {explicitId}"

            output |> should contain $"RepositoryId: {explicitId}"

            output |> should not' (contain "--repository-id: new Guid"))

    /// Verifies that omitted non-hierarchy GUID inputs are described as absent rather than as semantic zero GUIDs.
    [<Test>]
    let ``verbose output describes unrelated omitted guid inputs as not supplied`` () =
        withTempDir (fun root ->
            writeValidConfigWithDeterministicIds root

            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "branch"; "create"; "--branch-name"; "child" |])

            parseResult.Errors.Count |> should equal 0

            let graceIds = Common.resolveCreateGraceIdsWith (fun () -> Guid.NewGuid()) OptionName.BranchId parseResult
            let output = captureOutput (fun () -> Common.printParseResultWithResolvedValues parseResult (Some graceIds))

            output |> should contain "--parent-branch-id: not supplied"

            output |> should not' (contain $"--parent-branch-id: {Guid.Empty}"))

    /// Verifies that get normalized ids and names falls back to config ids.
    [<Test>]
    let ``getNormalizedIdsAndNames falls back to config ids`` () =
        withTempDir (fun root ->
            let ownerId = Guid.NewGuid()
            let orgId = Guid.NewGuid()
            let repoId = Guid.NewGuid()
            let branchId = Guid.NewGuid()
            writeValidConfig root ownerId orgId repoId branchId

            let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "authorize"; "grant-role" |])
            let graceIds = Services.getNormalizedIdsAndNames parseResult

            graceIds.OwnerId |> should equal ownerId
            graceIds.OrganizationId |> should equal orgId
            graceIds.RepositoryId |> should equal repoId
            graceIds.BranchId |> should equal branchId)


namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.Shared.Client
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Concurrent
open System.CommandLine
open System.IO
open System.Text.RegularExpressions

/// Checks wording shared by generated help, schemas and examples.
module internal GeneratedOutputAssertions =
    /// Identifies the command and document that contain a forbidden substring.
    let assertWording (source: string) (output: string) =
        Assert.That(String.IsNullOrWhiteSpace(output), Is.False, $"{source} produced no output.")

        for term in [ "inert"; "scaffold"; "stub" ] do
            Assert.That(output.Contains(term, StringComparison.OrdinalIgnoreCase), Is.False, $"{source} contains '{term}'.")

/// Groups root help grouping coverage for the CLI test project.
[<NonParallelizable>]
module RootHelpGroupingTests =
    /// Exercises private behavior.
    type private GroupedHelpExpectation = { Args: string array; Headings: string list }

    let private groupedHelpExpectations =
        [
            { Args = [| "repo"; "-h" |]; Headings = [ "Create and initialize:"; "Inspect:"; "Configuration:"; "Lifecycle:" ] }
            {
                Args = [| "branch"; "-h" |]
                Headings =
                    [
                        "Create and contribute:"
                        "Promotion workflow:"
                        "Inspect:"
                        "Settings:"
                        "Lifecycle:"
                    ]
            }
            { Args = [| "owner"; "-h" |]; Headings = [ "Create and inspect:"; "Settings:"; "Lifecycle:" ] }
            { Args = [| "org"; "-h" |]; Headings = [ "Create and inspect:"; "Settings:"; "Lifecycle:" ] }
            { Args = [| "workitem"; "-h" |]; Headings = [ "Create and update:"; "Link and attach:" ] }
        ]

    /// Sets ansi console output needed by the test scenario.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Runs the CLI with captured output and the given in-memory history, never the user's own configuration or history.
    let private runWithHistoryAndCapturedOutput (invocationHistory: GraceCommand.InvocationHistory) (args: string array) =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            let exitCode = GraceCommand.runWithHistory invocationHistory args
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

    /// Runs the CLI with captured output, reading no user configuration and recording no history.
    let private runWithCapturedOutput (args: string array) =
        runWithHistoryAndCapturedOutput { PreloadUserConfiguration = (fun () -> None); RecordInvocation = (fun _ _ -> ()) } args

    /// Builds slice between test data used to exercise CLI program behavior.
    let private sliceBetween (text: string) (startText: string) (endText: string) =
        let startIndex = text.IndexOf(startText, StringComparison.Ordinal)
        let endIndex = text.IndexOf(endText, StringComparison.Ordinal)

        if startIndex >= 0 && endIndex > startIndex then
            text.Substring(startIndex, endIndex - startIndex)
        else
            text

    /// Verifies that root help groups commands.
    [<Test>]
    let ``root help groups commands`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [||]
        exitCode |> should equal 0

        output |> should contain "Getting started:"
        output |> should contain "Day-to-day development:"
        output |> should contain "Review and promotion:"

        output |> should contain "Administration and authorization:"

        output |> should contain "Local utilities:"

        let gettingStarted = sliceBetween output "Getting started:" "Day-to-day development:"

        gettingStarted |> should contain "authenticate"
        gettingStarted |> should contain "connect"
        gettingStarted |> should contain "config"

        gettingStarted |> should not' (contain $"{Environment.NewLine}    auth ")

        gettingStarted |> should not' (contain "branch")

        let dayToDay = sliceBetween output "Day-to-day development:" "Review and promotion:"

        dayToDay |> should contain "branch"
        dayToDay |> should contain "diff"
        dayToDay |> should contain "directory-version"
        dayToDay |> should contain "watch"
        dayToDay |> should not' (contain "work")

        let reviewAndPromotion = sliceBetween output "Review and promotion:" "Administration and authorization:"

        reviewAndPromotion |> should contain "workitem"
        reviewAndPromotion |> should contain "review"
        reviewAndPromotion |> should contain "candidate"
        reviewAndPromotion |> should contain "queue"
        reviewAndPromotion |> should contain "agent"
        reviewAndPromotion |> should contain "approval"
        reviewAndPromotion |> should contain "webhook"

        reviewAndPromotion |> should contain "promotion-set"

        let administration = sliceBetween output "Administration and authorization:" "Local utilities:"

        administration |> should contain "authorize"

        administration |> should not' (contain $"{Environment.NewLine}    access ")

    /// Verifies that subcommand help is not grouped.
    [<Test>]
    let ``subcommand help is not grouped`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [| "branch"; "-h" |]

        exitCode |> should equal 0
        output |> should not' (contain "Getting started:")

        output |> should not' (contain "Day-to-day development:")

        output |> should not' (contain "Review and promotion:")

        output |> should not' (contain "Administration and authorization:")

        output |> should not' (contain "Local utilities:")

    /// Verifies that selected command helps are grouped.
    [<Test>]
    let ``selected command helps are grouped`` () =
        for expectation in groupedHelpExpectations do
            /// Verifies that the CLI program scenario exits with the expected process status.
            let exitCode, output = runWithCapturedOutput expectation.Args
            exitCode |> should equal 0

            for heading in expectation.Headings do
                output |> should contain heading

    /// Verifies that help reaches user configuration and history only through the history supplied by the caller.
    [<Test>]
    let ``help uses only the supplied user configuration and history`` () =
        let preloaded: HistoryStorage.PreloadedUserConfiguration =
            {
                Stamp = None
                LoadResult = { Configuration = UserConfiguration.UserConfiguration(); WasCorrupt = false; ErrorMessage = None; CreatedNew = false }
            }

        let preloads = ConcurrentQueue<unit>()
        let recorded = ResizeArray<HistoryStorage.PreloadedUserConfiguration option * HistoryStorage.RecordInput>()

        let invocationHistory: GraceCommand.InvocationHistory =
            {
                PreloadUserConfiguration =
                    (fun () ->
                        preloads.Enqueue(())
                        Some preloaded)
                RecordInvocation = (fun configuration input -> recorded.Add((configuration, input)))
            }

        let args = [| "workitem"; "attachments"; "--help" |]

        let exitCode, output = runWithHistoryAndCapturedOutput invocationHistory args

        exitCode |> should equal 0

        output |> should contain "workitem attachments [command] [options]"

        preloads.Count |> should equal 1
        recorded.Count |> should equal 1

        let configuration, input = recorded[0]

        obj.ReferenceEquals(configuration.Value, preloaded) |> should equal true

        input.argvOriginal |> should equal args
        input.exitCode |> should equal 0
        input.parseSucceeded |> should equal true

    /// Checks the wording of every help page and the subcommand list of each group.
    [<Test>]
    let ``every command group help lists its own subcommands`` () =
        /// Includes the root, every intermediate group and every leaf.
        let rec commands (path: string list) (command: Command) =
            [
                yield path, command

                for subcommand in command.Subcommands do
                    yield! commands (path @ [ subcommand.Name ]) subcommand
            ]

        /// Reads the command names listed under a help page's Commands heading, whether or not they are in sections.
        let listedCommandNames (output: string) =
            let commandsIndex = output.LastIndexOf("Commands:", StringComparison.Ordinal)

            commandsIndex |> should be (greaterThanOrEqualTo 0)

            Regex.Matches(output.Substring(commandsIndex), "^(?:  |    )([a-z][a-z0-9-]*)", RegexOptions.Multiline)
            |> Seq.map (fun commandLine -> commandLine.Groups[1].Value)
            |> Seq.sort
            |> Seq.toList

        let mismatches =
            [
                for path, command in commands [] GraceCommand.fullRootCommand.Value do
                    let commandPath = String.Join(" ", "grace" :: path)

                    let exitCode, output = runWithCapturedOutput [| yield! path; "--help" |]

                    Assert.That(exitCode, Is.EqualTo(0), $"{commandPath} --help failed.")
                    GeneratedOutputAssertions.assertWording $"{commandPath} --help" output

                    if command.Subcommands.Count > 0 then
                        let expected =
                            command.Subcommands
                            |> Seq.map (fun subcommand -> subcommand.Name)
                            |> Seq.sort
                            |> Seq.toList

                        let listed = listedCommandNames output

                        if listed <> expected then
                            yield $"""{commandPath} lists [{String.Join(", ", listed)}] instead of [{String.Join(", ", expected)}]"""
            ]

        Assert.That(mismatches, Is.Empty, String.Join(Environment.NewLine, mismatches))

    /// Check each option's own rendered description, including wrapped continuation lines.
    [<Test>]
    let ``branch create help explains the default for both parent options`` () =
        let exitCode, output = runWithCapturedOutput [| "branch"; "create"; "--help" |]
        Assert.That(exitCode, Is.Zero, output)
        let options = Regex.Split(output, @"(?m)^[ \t]+(?=(?:-\w, )?--)")

        for flag in [ "--parent-branch-name"; "--parent-branch-id" ] do
            let option =
                options
                |> Array.find (fun text -> text.StartsWith(flag, StringComparison.Ordinal))

            let description = Regex.Replace(option, @"\s+", " ")
            Assert.That(description, Does.Contain("current Branch if it accepts Promotions").And.Contain("otherwise its parent"), flag)

    /// Verifies that work item help exposes only the explicit status mutation verb in its update group.
    [<Test>]
    let ``workitem help groups set-status without the old status command`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [| "workitem"; "-h" |]

        exitCode |> should equal 0

        let createAndUpdate = sliceBetween output "Create and update:" "Link and attach:"
        createAndUpdate |> should contain "set-status"

        createAndUpdate |> should not' (contain $"{Environment.NewLine}    status ")

    /// Verifies that grouped work-item help exposes only the canonical attachment command tree.
    [<Test>]
    let ``workitem help groups attachments without the old attach command`` () =
        /// Verifies that the CLI program scenario exits with the expected process status.
        let exitCode, output = runWithCapturedOutput [| "workitem"; "-h" |]

        exitCode |> should equal 0

        let linkAndAttach = output.Substring(output.IndexOf("Link and attach:", StringComparison.Ordinal))
        linkAndAttach |> should contain "attachments"

        linkAndAttach |> should not' (contain $"{Environment.NewLine}    attach ")


namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.Types.Common
open NUnit.Framework
open System

/// Groups client identity coverage for the CLI test project.
[<NonParallelizable>]
module ClientIdentityTests =

    /// Verifies that configure sdk client identity stamps cli client type with assembly file version.
    [<Test>]
    let ``configureSdkClientIdentity stamps CLI client type with assembly file version`` () =
        Grace.SDK.ClientIdentity.clear ()

        try
            Services.configureSdkClientIdentity ()

            match Grace.SDK.ClientIdentity.tryGetConfiguredClientType () with
            | Some(ClientType.CLI version) ->
                String.IsNullOrWhiteSpace version |> should equal false

                version |> should equal (Services.getCliAssemblyFileVersion ())
            | other -> Assert.Fail($"Expected CLI client identity, got {other}.")
        finally
            Grace.SDK.ClientIdentity.clear ()

namespace Grace.CLI.Tests

open FsUnit
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Types.Common
open NUnit.Framework
open System

/// Checks the local switch after repository create using only in-memory values.
module RepositoryCreateConfigurationTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private branchId = Guid.NewGuid()

    /// Includes names that the server ignores when resolving a parent by ID.
    let private request () =
        Parameters.Repository.CreateRepositoryParameters(
            OwnerId = string ownerId,
            OwnerName = "OwnerB",
            OrganizationId = string organizationId,
            OrganizationName = "OrganizationB",
            RepositoryId = string repositoryId,
            RepositoryName = "RepoB"
        )

    /// Supplies the properties returned when the Repository and its initial Branch were created.
    let private response () =
        (GraceReturnValue.Create "ok" "test")
            .enhance(nameof OwnerId, ownerId)
            .enhance(nameof OrganizationId, organizationId)
            .enhance(nameof RepositoryId, repositoryId)
            .enhance(nameof RepositoryName, "RepoB")
            .enhance(nameof BranchId, branchId)
            .enhance(nameof BranchName, "main")

    /// Starts in a different Organization under another Owner.
    let private current () =
        GraceConfiguration(OwnerId = Guid.NewGuid(), OwnerName = "OwnerA", OrganizationId = Guid.NewGuid(), OrganizationName = "OrganizationA")

    /// Captures the single configuration passed to the writer.
    let private switch configuration parameters =
        let saved = ResizeArray<GraceConfiguration>()

        Grace.CLI.Command.Repository.saveCreatedRepository false (fun () -> configuration) saved.Add parameters (response ())
        |> should equal (Ok(): Result<unit, string>)

        saved.Count |> should equal 1
        saved[0]

    /// A switch by ID drops both stale names and unchecked request names.
    [<Test>]
    let ``repository create saves both changed parents with the Repository and Branch`` () =
        let saved = switch (current ()) (request ())
        saved.OwnerId |> should equal ownerId
        saved.OwnerName |> should equal String.Empty

        saved.OrganizationId |> should equal organizationId

        saved.OrganizationName |> should equal String.Empty

        saved.RepositoryId |> should equal repositoryId
        saved.RepositoryName |> should equal "RepoB"
        saved.BranchId |> should equal branchId
        saved.BranchName |> should equal "main"
        saved.DefaultBranchName |> should equal "main"

        saved.ObjectStorageProvider
        |> should equal ObjectStorageProvider.AzureBlobStorage

    /// Creating in another Organization can leave the Owner unchanged.
    [<Test>]
    let ``repository create keeps the configured Owner name when only the Organization changes`` () =
        let configuration = current ()
        configuration.OwnerId <- ownerId
        let saved = switch configuration (request ())
        saved.OwnerName |> should equal "OwnerA"

        saved.OrganizationId |> should equal organizationId

        saved.OrganizationName |> should equal String.Empty

    /// Names supplied alongside unchanged IDs must not replace the configured names.
    [<Test>]
    let ``repository create keeps both configured names when neither parent changes`` () =
        let configuration = current ()
        configuration.OwnerId <- ownerId
        configuration.OrganizationId <- organizationId
        let saved = switch configuration (request ())
        saved.OwnerId |> should equal ownerId
        saved.OwnerName |> should equal "OwnerA"

        saved.OrganizationId |> should equal organizationId

        saved.OrganizationName |> should equal "OrganizationA"

        saved.RepositoryId |> should equal repositoryId
        saved.BranchId |> should equal branchId

    /// Name-only requests identify the parents by the supplied names.
    [<Test>]
    let ``repository create saves names used to resolve changed parents`` () =
        let parameters = request ()
        parameters.OwnerId <- String.Empty
        parameters.OrganizationId <- String.Empty
        let saved = switch (current ()) parameters
        saved.OwnerName |> should equal "OwnerB"

        saved.OrganizationName |> should equal "OrganizationB"

    /// Refuse an incomplete or inconsistent response before touching the shared configuration.
    [<TestCase("OwnerId", "invalid")>]
    [<TestCase("OrganizationId", "00000000-0000-0000-0000-000000000000")>]
    [<TestCase("RepositoryId", "11111111-1111-1111-1111-111111111111")>]
    [<TestCase("BranchId", "")>]
    [<TestCase("OwnerId", "11111111-1111-1111-1111-111111111111")>]
    [<TestCase("OrganizationId", "11111111-1111-1111-1111-111111111111")>]
    [<TestCase("OrganizationId", null)>]
    [<TestCase("BranchName", null)>]
    [<TestCase("RepositoryName", "")>]
    let ``repository create rejects unusable identities before switching`` (key: string) (value: string) =
        let returned = response ()

        if isNull value then
            returned.Properties.Remove(key) |> ignore
        else
            returned.Properties[key] <- value

        match Grace.CLI.Command.Repository.saveCreatedRepository false (fun () -> failwith "read") (fun _ -> failwith "write") (request ()) returned with
        | Error message -> message |> should haveSubstring key
        | Ok() -> Assert.Fail("Expected the switch to fail.")

    /// The caller can opt out even if the response has no configuration properties.
    [<Test>]
    let ``repository create do-not-switch skips the configuration update`` () =
        let returned = GraceReturnValue.Create "ok" "test"

        Grace.CLI.Command.Repository.saveCreatedRepository true (fun () -> failwith "read") (fun _ -> failwith "write") (request ()) returned
        |> should equal (Ok(): Result<unit, string>)
