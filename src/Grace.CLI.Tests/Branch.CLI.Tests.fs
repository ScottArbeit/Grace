namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Branch
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Annotation
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Grace.Types.Library
open Grace.Types.Reference
open NodaTime
open NUnit.Framework
open Spectre.Console
open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups branch command coverage for the CLI test project.
[<NonParallelizable>]
module BranchCommandTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private branchId = Guid.NewGuid()
    let private targetReferenceId = Guid.NewGuid()
    let private correlationId = "branch-annotate-tests"

    /// Proves both supported Reference-only admissions enter the shared WDU transaction.
    [<Test>]
    let ``reference-only route selects WDU admission for both Save modes`` () =
        Branch.referenceOnlySwitchRoute false
        |> should equal Branch.ReferenceWithoutSave

        Branch.referenceOnlySwitchRoute true |> should equal Branch.ReferenceWithSave

    /// A second Branch read can disable Save after Switch has bound an exact Reference.
    [<TestCase(true, false)>]
    [<TestCase(false, false)>]
    [<TestCase(true, true)>]
    let ``second Branch read preserves the selection and uses the current Save setting`` (byBranch: bool, stillEnabled: bool) =
        let first = { BranchDto.Default with BranchId = branchId; SaveEnabled = true }
        let second = { first with SaveEnabled = stillEnabled }
        let destinationId = BranchId.NewGuid()

        let reference =
            { ReferenceDto.Default with
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = destinationId
                ReferenceId = targetReferenceId
                DirectoryId = DirectoryVersionId.NewGuid()
            }

        let destination =
            { BranchDto.Default with
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = destinationId
                BranchName = "other"
                LatestReference = reference
            }

        let selected: Branch.ReferenceSwitchTarget =
            if byBranch then
                Branch.tryCreateBranchSelectorReferenceTarget ownerId organizationId repositoryId BranchId.Empty "other" destination
                |> Result.defaultWith invalidOp
            else
                { ReferenceId = targetReferenceId; SelectedBranchId = None }

        Branch.referenceOnlySwitchRoute first.SaveEnabled
        |> should equal Branch.ReferenceWithSave

        let result = Branch.runSwitchAfterBranchRead (Some selected) second Some (fun () -> None)

        if stillEnabled then
            result |> should equal (None: Branch.ReferenceSwitchTarget option)
        else
            Assert.That(result.IsSome, Is.True, "Switch continued into the incremental updater after Save was disabled.")
            let actual = Option.get result

            actual.ReferenceId |> should equal targetReferenceId

            actual.SelectedBranchId
            |> should equal (if byBranch then Some destinationId else None)

    /// Proves initial and resumed Reference output share one stable JSON field set.
    [<Test>]
    let ``reference switch output serializes one stable shape`` () =
        let directoryVersionId = Guid.Parse("11111111-1111-4111-8111-111111111111")
        let output = Branch.referenceSwitchOutput "FinalizationIncomplete" "repair" branchId directoryVersionId
        use document = JsonDocument.Parse(serialize output)

        let properties =
            document.RootElement.EnumerateObject()
            |> Seq.map (fun property -> property.Name)
            |> Set.ofSeq

        properties
        |> should equal (set [ "Outcome"; "Message"; "BranchId"; "DirectoryVersionId" ])

        document.RootElement.GetProperty("Outcome").GetString()
        |> should equal "FinalizationIncomplete"

        document.RootElement.GetProperty("Message").GetString() |> should equal "repair"

        document.RootElement.GetProperty("BranchId").GetGuid() |> should equal branchId

        document.RootElement.GetProperty("DirectoryVersionId").GetGuid()
        |> should equal directoryVersionId

    /// Proves every public switch outcome preserves its exit classification and classified message.
    [<Test>]
    let ``hash switch outcome projects all public cases`` () =
        let target =
            WorkingDirectoryUpdateContracts.Target.create
                repositoryId
                branchId
                (Guid.NewGuid())
                (Sha256Hash(String.replicate 64 "a"))
                (Blake3Hash(String.replicate 64 "b"))
            |> Result.defaultWith failwith

        let operation =
            WorkingDirectoryUpdateContracts.Operation.branchSwitchWithSelection branchId WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion target
            |> Result.defaultWith failwith

        let updated =
            WorkingDirectoryUpdateContracts.Receipt.create target operation true
            |> Result.defaultWith failwith

        let unchanged =
            WorkingDirectoryUpdateContracts.Receipt.create target operation false
            |> Result.defaultWith failwith

        let failure =
            WorkingDirectoryUpdateContracts.Failure.create "classified failure"
            |> Result.defaultWith failwith

        [
            WorkingDirectoryUpdateContracts.Outcome.Updated updated, "Updated", 0
            WorkingDirectoryUpdateContracts.Outcome.Unchanged unchanged, "Unchanged", 0
            WorkingDirectoryUpdateContracts.Outcome.Rejected failure, "Rejected", -1
            WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure, "UpdateIncomplete", -1
            WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(updated, failure), "FinalizationIncomplete", -1
        ]
        |> List.iter (fun (outcome, name, exitCode) ->
            let actualName, message, actualExitCode = Branch.projectHashSwitchOutcome outcome
            actualName |> should equal name
            actualExitCode |> should equal exitCode

            if exitCode <> 0 then
                message |> should equal "classified failure")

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
                "--correlation-id"
                correlationId
            |]

    /// Parses representative arguments through the production CLI parser for CLI branch assertions.
    let private parse args = GraceCommand.fullRootCommand.Value.Parse(withIds args)

    /// Sets ansi console output needed by the test scenario.
    let private setAnsiConsoleOutput (writer: TextWriter) =
        let settings = AnsiConsoleSettings()
        settings.Out <- AnsiConsoleOutput(writer)
        AnsiConsole.Console <- AnsiConsole.Create(settings)

    /// Captures output produced by the action.
    let private captureOutput (action: unit -> int) =
        use writer = new StringWriter()
        let originalOut = Console.Out

        try
            Console.SetOut(writer)
            setAnsiConsoleOutput writer
            let exitCode = action ()
            exitCode, writer.ToString()
        finally
            Console.SetOut(originalOut)
            setAnsiConsoleOutput originalOut

    let private targetReferenceResult =
        {
            TargetReferenceId = targetReferenceId
            RootDirectoryId = Guid.NewGuid()
            RootDirectorySha256Hash = Sha256Hash "root-sha"
            RootDirectoryBlake3Hash = Blake3Hash "root-blake3"
            Source = ExplicitReference
            CreatedSaveMessage = None
        }

    /// Verifies an accepted-but-response-lost Promote retry reuses one distinct child Rebase identity.
    [<Test>]
    let ``promote retry derives the same child rebase identity`` () =
        let promotionReferenceId = Guid.Parse("11111111-7301-4000-8000-111111111111")
        let firstAttempt = Branch.buildPromotionRebaseReferenceId promotionReferenceId
        let responseLostRetry = Branch.buildPromotionRebaseReferenceId promotionReferenceId
        let otherPromotion = Branch.buildPromotionRebaseReferenceId (Guid.Parse("22222222-7301-4000-8000-222222222222"))

        firstAttempt |> should equal responseLostRetry

        firstAttempt |> should not' (equal promotionReferenceId)

        firstAttempt |> should not' (equal otherPromotion)

    /// Verifies status accepts the specific parentless result without weakening unrelated SDK failures.
    [<Test>]
    let ``branch status maps only parentless result to no-parent rendering input`` () =
        let realParent = { Grace.Types.Branch.BranchDto.Default with BranchId = Guid.NewGuid(); BranchName = BranchName "main" }

        let parentlessError = GraceError.Create (BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist) correlationId

        let unrelatedError = GraceError.Create "Parent branch lookup failed." correlationId

        match Branch.classifyParentBranchForStatus (Ok(GraceReturnValue.Create realParent correlationId)) with
        | Ok actualParent -> actualParent |> should equal realParent
        | Error error -> Assert.Fail($"Expected real parent branch status input, got: {error.Error}")

        match Branch.classifyParentBranchForStatus (Error parentlessError) with
        | Ok parentBranch -> parentBranch |> should equal Grace.Types.Branch.BranchDto.Default
        | Error error -> Assert.Fail($"Expected parentless branch status input, got: {error.Error}")

        match Branch.classifyParentBranchForStatus (Error unrelatedError) with
        | Ok _ -> Assert.Fail("Expected unrelated parent branch SDK error to remain fatal.")
        | Error error -> error |> should equal unrelatedError

    /// Verifies canonical typed-slot sentinels remain absent after JSON round-tripping while concrete References stay eligible for lookup.
    [<Test>]
    let ``concrete reference ids exclude JSON round-tripped typed sentinels`` () =
        let concreteReferenceId = Guid.NewGuid()
        let roundTrippedSentinel = deserialize<ReferenceDto>(serialize ReferenceDto.Default)
        let concreteReference = { ReferenceDto.Default with ReferenceId = concreteReferenceId }

        Common.concreteReferenceIds [ roundTrippedSentinel; concreteReference ]
        |> should equal [ concreteReferenceId ]

    /// Points the process at a new temporary repository whose saved identity is the current branch for switch tests.
    let private enterTempBranchSwitchRepo (tempDir: string) =
        let graceDir = Path.Combine(tempDir, Constants.GraceConfigDirectory)
        Directory.CreateDirectory(graceDir) |> ignore
        File.WriteAllText(Path.Combine(graceDir, Constants.GraceConfigFileName), "{}")
        Environment.CurrentDirectory <- tempDir
        Services.parseResult <- GraceCommand.fullRootCommand.Value.Parse(Array.empty<string>)
        resetConfiguration ()

        let configuration = Current()
        configuration.RepositoryId <- repositoryId
        configuration.RepositoryName <- "branch-switch-repository"
        configuration.BranchId <- branchId
        configuration.BranchName <- "branch-switch-current"
        configuration.RootDirectory <- tempDir
        saveConfigFile (Path.Combine(configuration.ConfigurationDirectory, Constants.GraceConfigFileName)) configuration
        resetConfiguration ()

    /// Restores the process directory, parse result, and configuration replaced for a branch switch test, then deletes its repository.
    let private exitTempBranchSwitchRepo (tempDir: string) (originalDir: string) originalParseResult =
        resetConfiguration ()
        Services.parseResult <- originalParseResult
        Environment.CurrentDirectory <- originalDir
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()

        if Directory.Exists(tempDir) then
            Directory.Delete(tempDir, true)

    /// Creates the unique temporary repository root used by one branch switch test.
    let private newTempBranchSwitchRepoPath () = Path.Combine(Path.GetTempPath(), $"grace-branch-switch-tests-{Guid.NewGuid():N}")

    /// Runs the supplied action with a temporary current repository identity for branch switch preflight tests.
    let private withTempBranchSwitchRepo (action: unit -> unit) =
        let tempDir = newTempBranchSwitchRepoPath ()
        let originalDir = Environment.CurrentDirectory
        let originalParseResult = Services.parseResult

        try
            enterTempBranchSwitchRepo tempDir
            action ()
        finally
            exitTempBranchSwitchRepo tempDir originalDir originalParseResult

    /// Runs Branch status against fake server replies. The named Branch ("current", "parent" or "neither") gets a failed
    /// Reference read, and every other Reference read succeeds with no References.
    let private runBranchStatus output failingBranch =
        let result = ref (0, String.Empty)

        withTempBranchSwitchRepo (fun () ->
            let parentBranchId = Guid.NewGuid()

            let currentBranch =
                { Grace.Types.Branch.BranchDto.Default with BranchId = branchId; BranchName = BranchName "feature"; ParentBranchId = parentBranchId }

            let parentBranch = { Grace.Types.Branch.BranchDto.Default with BranchId = parentBranchId; BranchName = BranchName "main" }

            /// Replies to one Reference read according to which Branch it asks about.
            let getReferences (parameters: GetReferencesParameters) =
                let requestedBranch = if parameters.BranchId = string parentBranchId then "parent" else "current"

                if requestedBranch = failingBranch then
                    Task.FromResult(Error(GraceError.Create $"Could not read [{requestedBranch}] References." correlationId))
                else
                    Task.FromResult(Ok(GraceReturnValue.Create Array.empty<ReferenceDto> correlationId))

            let parseResult = parse [| "branch"; "status"; "--output"; output |]

            parseResult.Errors.Count |> should equal 0

            result.Value <-
                captureOutput (fun () ->
                    (Branch.showBranchStatusWith
                        (fun _ -> Task.FromResult(Ok(GraceReturnValue.Create currentBranch correlationId)))
                        (fun _ -> Task.FromResult(Ok(GraceReturnValue.Create parentBranch correlationId)))
                        getReferences
                        parseResult)
                        .GetAwaiter()
                        .GetResult()))

        result.Value

    /// Verifies a failed Reference read for either Branch prints the server's error, shows no status, and returns an error code.
    [<TestCase("current")>]
    [<TestCase("parent")>]
    let ``branch status reports a failed Reference read`` failingBranch =
        let exitCode, output = runBranchStatus "Normal" failingBranch

        Assert.Multiple(fun () ->
            Assert.That(exitCode, Is.EqualTo(-1))
            Assert.That(output, Does.Contain($"Could not read [{failingBranch}] References."))
            Assert.That(output, Does.Not.Contain("Most recent references")))

    /// Verifies JSON output for a failed Reference read is only the GraceError.
    [<TestCase("current")>]
    [<TestCase("parent")>]
    let ``branch status writes a failed Reference read as a JSON error`` failingBranch =
        let exitCode, output = runBranchStatus "Json" failingBranch
        Assert.That(exitCode, Is.EqualTo(-1))
        use document = JsonDocument.Parse(output)

        Assert.That(document.RootElement.GetProperty("Error").GetString(), Is.EqualTo($"Could not read [{failingBranch}] References."))

    /// Verifies Branches that really have no References still show their status and succeed.
    [<Test>]
    let ``branch status succeeds when both Branches have no References`` () =
        let exitCode, output = runBranchStatus "Normal" "neither"

        Assert.Multiple(fun () ->
            Assert.That(exitCode, Is.EqualTo(0))
            Assert.That(output, Does.Contain("feature"))
            Assert.That(output, Does.Contain("main"))
            Assert.That(output, Does.Contain("Most recent references")))

    /// Awaits an asynchronous branch switch test inside the temporary repository and restores process state only after it completes.
    let private withTempBranchSwitchRepoAsync (action: unit -> Task) =
        task {
            let tempDir = newTempBranchSwitchRepoPath ()
            let originalDir = Environment.CurrentDirectory
            let originalParseResult = Services.parseResult

            try
                enterTempBranchSwitchRepo tempDir
                do! action ()
            finally
                exitTempBranchSwitchRepo tempDir originalDir originalParseResult
        }

    /// Runs the Rebase action and records which Branch reaches the status read and Reference creation.
    let private runRebaseAction (selectors: string array) =
        let parsed = GraceCommand.fullRootCommand.Value.Parse(Array.append [| "branch"; "rebase"; "--output"; "Json" |] selectors)

        Assert.That(parsed.Errors, Is.Empty)
        let calls = ResizeArray<GraceIds>()

        let action =
            Branch.Rebase(fun ids _ ->
                calls.Add ids
                Task.FromResult 0)

        let exitCode, output = captureOutput (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())

        exitCode, output, calls

    /// Give the temporary Repository distinct Owner and Organization selectors for Rebase.
    let private rebaseConfiguration () =
        let current = Current()
        current.OwnerId <- ownerId
        current.OwnerName <- "owner"
        current.OrganizationId <- organizationId
        current.OrganizationName <- "organization"
        current

    /// Parse both recovery forms without running the normal Rebase or contacting a server.
    [<Test>]
    let ``explicit abandon selects recovery and rejects a supplied ReferenceId`` () =
        withTempBranchSwitchRepo (fun () ->
            rebaseConfiguration () |> ignore
            let code, output, calls = runRebaseAction [| "--abandon" |]
            Assert.That(calls, Is.Empty)
            Assert.That(code, Is.EqualTo(-1))

            Assert.That(output, Does.Contain("Cannot abandon Rebase").Or.Contain("No unfinished Rebase"))

            let invalid, error, invoked = runRebaseAction [| "--abandon"; "--reference-id"; string (Guid.NewGuid()) |]

            Assert.That(invoked, Is.Empty)
            Assert.That(invalid, Is.EqualTo(-1))
            Assert.That(error, Does.Contain("Use --abandon without --reference-id")))

    /// A refused Rebase must leave even an existing Watch marker alone.
    [<TestCase("id")>]
    [<TestCase("name")>]
    [<TestCase("conflicting name")>]
    [<TestCase("conflicting id")>]
    [<TestCase("--owner-id")>]
    [<TestCase("--owner-name")>]
    [<TestCase("--organization-id")>]
    [<TestCase("--organization-name")>]
    [<TestCase("--repository-id")>]
    [<TestCase("--repository-name")>]
    [<TestCase("conflicting repository name")>]
    let ``rebase refuses another Branch before changing files or creating References`` selection =
        withTempBranchSwitchRepo (fun () ->
            let current = rebaseConfiguration ()
            let otherId = string (Guid.NewGuid())

            let selectors =
                match selection with
                | "id" -> [| "--branch-id"; otherId |]
                | "name" -> [| "--branch-name"; "other" |]
                | "conflicting name" -> [| "-i"; string current.BranchId; "-b"; "other" |]
                | "conflicting id" -> [| "-i"; otherId; "-b"; current.BranchName |]
                | "conflicting repository name" -> [| "-r"; string current.RepositoryId; "-n"; "other"; "-b"; current.BranchName |]
                | option ->
                    let value = if option.EndsWith("-id", StringComparison.Ordinal) then otherId else "other"

                    [| option; value; "--branch-name"; current.BranchName |]

            let marker = updateInProgressFileName ()
            File.WriteAllText(marker, "already in progress")

            try
                let exitCode, output, calls = runRebaseAction selectors

                Assert.Multiple(fun () ->
                    Assert.That(exitCode, Is.Not.Zero)
                    Assert.That(output, Does.Contain("configured Branch"))
                    Assert.That(calls, Is.Empty)

                    Assert.That(File.Exists(marker) && File.ReadAllText(marker) = "already in progress", Is.True))
            finally
                File.Delete(marker))

    /// The default Branch and explicit selectors for it must all use its configured ID for the Save and Rebase.
    [<Test>]
    let ``rebase passes the configured Branch ID to the handler for matching selectors`` () =
        withTempBranchSwitchRepo (fun () ->
            let current = rebaseConfiguration ()

            for selectors in
                [
                    [||]
                    [| "--branch-id"; string current.BranchId |]
                    [| "--branch-name"; current.BranchName |]
                    [|
                        "--owner-id"
                        string current.OwnerId
                        "--organization-id"
                        string current.OrganizationId
                        "--repository-id"
                        string current.RepositoryId
                        "--branch-name"
                        current.BranchName
                    |]
                    [|
                        "--owner-name"
                        current.OwnerName.ToUpperInvariant()
                        "--organization-name"
                        current.OrganizationName.ToUpperInvariant()
                        "--repository-name"
                        current.RepositoryName.ToUpperInvariant()
                        "--branch-name"
                        current.BranchName
                    |]
                ] do
                let exitCode, output, calls = runRebaseAction selectors
                Assert.That(exitCode, Is.Zero, output)
                Assert.That(calls, Has.Count.EqualTo(1))
                Assert.That(calls[0].BranchId, Is.EqualTo(current.BranchId))
                Assert.That(calls[0].BranchIdString, Is.EqualTo(string current.BranchId)))

    /// Computes stable content hashes for the binary files served by the Save switch loopback fixture.
    let private switchFixtureHashes (bytes: byte array) =
        Sha256Hash(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()), Blake3Hash(ContentAddress.computeBlake3Hex bytes)

    /// Creates one DirectoryVersion that holds the given children and one file, with both hashes covering all of them.
    let private switchFixtureDirectoryVersion
        (configuration: GraceConfiguration)
        (directoryId: DirectoryVersionId)
        (directoryPath: string)
        (children: LocalDirectoryVersion array)
        (relativePath: string)
        (bytes: byte array)
        =
        let sha256, blake3 = switchFixtureHashes bytes

        let file =
            LocalFileVersion.CreateWithHashes (RelativePath relativePath) sha256 blake3 true (int64 bytes.Length) (getCurrentInstant ()) true DateTime.UtcNow

        let entries =
            [|
                for child in children do
                    Services.DirectoryVersionPreimageEntry.Directory child.RelativePath child.Size child.Blake3Hash child.Sha256Hash

                Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash
            |]

        LocalDirectoryVersion.CreateWithHashes
            directoryId
            configuration.OwnerId
            configuration.OrganizationId
            configuration.RepositoryId
            (RelativePath directoryPath)
            (Services.computeSha256ForDirectoryEntries (RelativePath directoryPath) entries)
            (Services.computeBlake3ForDirectory (RelativePath directoryPath) entries)
            (List<DirectoryVersionId>(children |> Seq.map (fun child -> child.DirectoryVersionId)))
            (List<LocalFileVersion>([| file |]))
            file.Size
            DateTime.UtcNow

    /// Supplies only the output format needed by the merge, without running a Grace command.
    let private mergeSwitchStatus status (fetched: LocalDirectoryVersion array) =
        let previous = Services.parseResult

        try
            Services.parseResult <- System.CommandLine.RootCommand().Parse(Array.empty<string>)

            fetched
            |> Array.map (fun directory -> { DirectoryVersionDto.Default with DirectoryVersion = directory.ToDirectoryVersion })
            |> updateGraceStatusWithNewDirectoryVersionsFromServer status
        finally
            Services.parseResult <- previous

    /// Checks the exact index in both directions when Switch requests only the DirectoryVersions missing locally.
    [<TestCase("nested", "shared")>]
    [<TestCase("nested", "root")>]
    [<TestCase("single", "shared")>]
    [<TestCase("shared", "nested")>]
    [<TestCase("nested", "nested")>]
    [<TestCase("nested", "shorter")>]
    let ``incremental switch keeps only the selected tree`` (fromVersion: string, toVersion: string) =
        let configuration = GraceConfiguration(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId)

        let directory path children =
            let file = if path = Constants.RootDirectoryPath then "file.bin" else $"{path}/file.bin"
            switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) path children file [| 1uy |]

        let shared = directory "kept/shared" Array.empty
        let kept = directory "kept" [| shared |]
        let deepest = directory "a/b/c" Array.empty
        let middle = directory "a/b" [| deepest |]
        let top = directory "a" [| middle |]
        let replacement = directory "a" Array.empty
        let extra = directory "extra" Array.empty

        let versions =
            dict
                [
                    "nested", [| directory "." [| top; kept |]; top; middle; deepest; kept; shared |]
                    "shared", [| directory "." [| kept |]; kept; shared |]
                    "root", [| directory "." Array.empty |]
                    "single", [| directory "." [| extra; kept |]; extra; kept; shared |]
                    "shorter", [| directory "." [| replacement; kept |]; replacement; kept; shared |]
                ]

        let original = versions[fromVersion]

        let initial =
            Branch.selectedReferenceTargetStatus GraceStatus.Default original
            |> Result.defaultWith invalidOp

        let switch (current: GraceStatus) (selected: LocalDirectoryVersion array) =
            let missing =
                selected
                |> Array.filter (fun directory -> not (current.Index.ContainsKey directory.DirectoryVersionId))

            let actual = mergeSwitchStatus current missing

            let expectedIds = selected |> Array.map (fun directory -> directory.DirectoryVersionId)

            Assert.That(actual.Index.Keys, Is.EquivalentTo(expectedIds))

            actual.RootDirectoryId |> should equal selected[0].DirectoryVersionId

            actual.LastSuccessfulDirectoryVersionUpload
            |> should equal current.LastSuccessfulDirectoryVersionUpload

            actual.LastSuccessfulFileUpload |> should equal current.LastSuccessfulFileUpload

            LocalStateDb.validateCompleteStatusTree actual
            |> should equal (Ok(): Result<unit, string>)

            actual

        let selected = switch initial versions[toVersion]
        switch selected original |> ignore

    /// Creates one complete root-only local status used before the Save switch updates its tracked file.
    let private switchFixtureStatus (configuration: GraceConfiguration) (directoryId: DirectoryVersionId) (relativePath: string) (bytes: byte array) =
        let root = switchFixtureDirectoryVersion configuration directoryId Constants.RootDirectoryPath Array.empty relativePath bytes

        let index = GraceIndex()
        index[root.DirectoryVersionId] <- root

        { GraceStatus.Default with
            Index = index
            RootDirectoryId = root.DirectoryVersionId
            RootDirectorySha256Hash = root.Sha256Hash
            RootDirectoryBlake3Hash = root.Blake3Hash
        },
        root

    /// A fetched root cannot stand in for a child missing from both the response and the local index.
    [<Test>]
    let ``incremental switch refuses a missing child`` () =
        let configuration = GraceConfiguration(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId)
        let directory = switchFixtureDirectoryVersion configuration
        let child = directory (DirectoryVersionId.NewGuid()) "a" Array.empty "a/file.bin" [| 1uy |]
        let root = directory (DirectoryVersionId.NewGuid()) "." [| child |] "file.bin" [| 2uy |]
        let initial, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "old.bin" [| 3uy |]
        let error = Assert.Throws<InvalidOperationException>(fun () -> mergeSwitchStatus initial [| root |] |> ignore)
        Assert.That(error.Message, Does.Contain(string child.DirectoryVersionId))

    /// A local child with the requested ID must still match the hashes in the fetched root.
    [<Test>]
    let ``incremental switch rejects inconsistent shared content before preparing files`` () =
        let configuration = GraceConfiguration(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId)
        let directory = switchFixtureDirectoryVersion configuration
        let child = directory (DirectoryVersionId.NewGuid()) "kept" Array.empty "kept/file.bin" [| 1uy |]
        let oldRoot = directory (DirectoryVersionId.NewGuid()) "." [| child |] "old.bin" [| 2uy |]

        let current =
            Branch.selectedReferenceTargetStatus GraceStatus.Default [| oldRoot; child |]
            |> Result.defaultWith invalidOp

        let differentChild = directory child.DirectoryVersionId "kept" Array.empty "kept/file.bin" [| 3uy |]
        let root = directory (DirectoryVersionId.NewGuid()) "." [| differentChild |] "new.bin" [| 4uy |]
        let error = Assert.Throws<InvalidOperationException>(fun () -> mergeSwitchStatus current [| root |] |> ignore)
        Assert.That(error.Message, Does.Contain("does not match its complete child graph"))

    /// A recursive response must include shared descendants even when the old index contains them.
    [<Test>]
    let ``selected tree rejects a missing shared subtree before preparing files`` () =
        let configuration = GraceConfiguration(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId)
        let directory path children file = switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) path children file [| 1uy |]
        let child = directory "kept/shared" Array.empty "kept/shared/file.bin"
        let kept = directory "kept" [| child |] "kept/file.bin"
        let oldRoot = directory "." [| kept |] "old.bin"
        let root = directory "." [| kept |] "new.bin"

        let current =
            Branch.selectedReferenceTargetStatus GraceStatus.Default [| oldRoot; kept; child |]
            |> Result.defaultWith invalidOp

        let dto (value: LocalDirectoryVersion) = { DirectoryVersionDto.Default with DirectoryVersion = value.ToDirectoryVersion }

        match Branch.validatedSelectedTreeStatus current [| dto root |] with
        | Ok _ -> Assert.Fail("Switch accepted a root without its shared subtree.")
        | Error message -> Assert.That(message, Does.Contain(string kept.DirectoryVersionId))

        let complete =
            Branch.validatedSelectedTreeStatus current [| dto root; dto kept; dto child |]
            |> Result.defaultWith invalidOp

        Assert.That(complete.Index.Keys, Is.EquivalentTo([| root.DirectoryVersionId; kept.DirectoryVersionId; child.DirectoryVersionId |]))

    /// Filter locally without publishing a new root or disturbing ordinary siblings.
    [<Test>]
    let ``Switch projects the visible tree locally and keeps the original identity for Diff`` () =
        let configuration = GraceConfiguration(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId)
        let directory path children file = switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) path children file [| 1uy |]
        let library = directory "src/lib" Array.empty "src/lib/private"
        let sibling = directory "src/other" Array.empty "src/other/file"
        let parent = directory "src" [| library; sibling |] "src/file"
        let root = directory "." [| parent |] "file"

        let incoming =
            Branch.selectedReferenceTargetStatus GraceStatus.Default [| root; parent; library; sibling |]
            |> Result.defaultWith invalidOp

        use _empty = Services.beginLibraryPolicy Array.empty
        Assert.That((Services.excludeSwitchLibraries incoming).RootDirectoryId, Is.EqualTo root.DirectoryVersionId)
        use _policy = Services.beginLibraryPolicy [| "src/lib" |]
        let selected = Services.excludeSwitchLibraries incoming
        Assert.That(selected.Index.ContainsKey library.DirectoryVersionId, Is.False)
        Assert.That(selected.Index.ContainsKey sibling.DirectoryVersionId, Is.True)
        Assert.That(selected.RootDirectoryId, Is.Not.EqualTo root.DirectoryVersionId)
        Assert.That(incoming.Index.Count, Is.EqualTo 4)
        // A later root edit reuses the local src directory. Its ordinary sibling is already on the server.
        let batch = List<LocalDirectoryVersion>([ selected.Index[selected.RootDirectoryId] ])
        Services.includeFilteredAncestors [| "src/lib" |] selected batch
        Assert.That(batch |> Seq.map _.RelativePath, Is.EquivalentTo [| "."; "src" |])

        Grace.CLI.LocalStateDb.validateCompleteStatusTree selected
        |> Result.defaultWith invalidOp

    /// Serves the switch control-plane and direct binary Azure Blob exchanges through one loopback listener.
    /// GetVersion names the selected tree, whose first entry is its root, and `unreadableIds`; the recursive read leaves those out and still answers 200, as
    /// the server does for a directory it could not read.
    let private withSwitchResponses
        libraries
        (protectionScenario: string)
        (saveCursor: string option)
        (resolvedBoundary: ReferenceMaterializationBoundaryDto option)
        (downloadResponse: string -> int * byte array)
        (branchAtRead: int -> BranchDto)
        (selectedReference: ReferenceDto)
        (selectedDirectories: LocalDirectoryVersion array)
        (unreadableIds: DirectoryVersionId array)
        (editedBytes: byte array)
        (totalBytes: int)
        (beforeTargetBlobRead: unit -> unit)
        (action: string -> ResizeArray<string> -> ResizeArray<string> -> ResizeArray<byte array> -> unit)
        =
        use listener = new TcpListener(IPAddress.Loopback, 0)
        use cancellation = new CancellationTokenSource()
        listener.Start()
        let port = (listener.LocalEndpoint :?> IPEndPoint).Port
        let baseUri = $"http://127.0.0.1:{port}"
        let requests = ResizeArray<string>()
        let headers = ResizeArray<string>()
        let bodies = ResizeArray<byte array>()
        let mutable branchGetCount = 0

        /// Decodes one complete HTTP chunked body so binary Blob uploads can be asserted as their original bytes.
        let decodeChunkedBody (bytes: byte array) =
            use decoded = new MemoryStream()
            let mutable offset = 0
            let mutable complete = false

            while not complete do
                let lineEnd =
                    bytes
                    |> Array.skip offset
                    |> Array.pairwise
                    |> Array.tryFindIndex (fun (first, second) -> first = byte '\r' && second = byte '\n')
                    |> Option.map (fun index -> offset + index)
                    |> Option.defaultWith (fun () -> invalidOp "Save switch loopback chunk header ended early.")

                let size =
                    Encoding.ASCII.GetString(bytes, offset, lineEnd - offset)
                    |> fun value -> value.Split(';')[0]
                    |> fun value -> Convert.ToInt32(value, 16)

                offset <- lineEnd + 2

                if size = 0 then
                    complete <- true
                else
                    if bytes.Length < offset + size + 2 then
                        invalidOp "Save switch loopback chunk payload ended early."

                    decoded.Write(bytes, offset, size)
                    offset <- offset + size + 2

            decoded.ToArray()

        /// Decompresses the direct Blob upload payload so the fixture verifies the original staged file bytes.
        let decodeGzipBody (bytes: byte array) =
            use compressed = new MemoryStream(bytes)
            use gzip = new GZipStream(compressed, CompressionMode.Decompress)
            use decoded = new MemoryStream()
            gzip.CopyTo(decoded)
            decoded.ToArray()

        /// Reads one complete HTTP request, including Content-Length or chunked binary bodies.
        let readRequest (stream: NetworkStream) =
            use buffer = new MemoryStream()
            let scratch = Array.zeroCreate<byte> 8192
            let mutable headerEnd = -1
            let mutable contentLength = 0
            let mutable chunked = false

            let completeBody () =
                if headerEnd < 0 then
                    false
                elif chunked then
                    let bytes = buffer.ToArray()

                    try
                        decodeChunkedBody bytes[headerEnd..] |> ignore
                        true
                    with _ ->
                        false
                else
                    buffer.Length >= int64 (headerEnd + contentLength)

            while not (completeBody ()) do
                let read = stream.Read(scratch, 0, scratch.Length)

                if read = 0 then
                    invalidOp "Save switch loopback request ended early."

                buffer.Write(scratch, 0, read)
                let bytes = buffer.ToArray()
                let text = Encoding.ASCII.GetString(bytes)
                let terminator = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)

                if terminator >= 0 then
                    headerEnd <- terminator + 4

                    contentLength <-
                        text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                        |> Array.tryPick (fun header ->
                            if header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) then
                                Some(Int32.Parse(header.Substring(15).Trim()))
                            else
                                None)
                        |> Option.defaultValue 0

                    chunked <- text.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)

            let bytes = buffer.ToArray()
            let header = Encoding.ASCII.GetString(bytes, 0, headerEnd)
            let line = header.Substring(0, header.IndexOf("\r\n", StringComparison.Ordinal))

            let body =
                if contentLength = 0 then
                    if chunked then decodeChunkedBody bytes[headerEnd..] else Array.empty<byte>
                else
                    bytes[headerEnd .. (headerEnd + contentLength - 1)]

            line, header, body

        /// Writes one close-delimited loopback response with the Azure headers required by direct blob clients.
        let writeResponse (stream: NetworkStream) status contentType (body: byte array) =
            let range =
                if status = 206 then
                    $"Content-Range: bytes 0-{body.Length - 1}/{totalBytes}\r\n"
                else
                    ""

            let headers =
                $"HTTP/1.1 {status}\r\n{range}Content-Type: {contentType}\r\nx-ms-request-id: fixture\r\nx-ms-version: 2023-11-03\r\nx-ms-request-server-encrypted: true\r\nETag: \"fixture\"\r\nLast-Modified: Tue, 01 Jan 2030 00:00:00 GMT\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"

            let headerBytes = Encoding.ASCII.GetBytes(headers)
            stream.Write(headerBytes, 0, headerBytes.Length)

            if body.Length > 0 then
                stream.Write(body, 0, body.Length)

        /// Produces a typed Grace return envelope for one SDK route response.
        let envelope value =
            serialize (GraceReturnValue.Create value correlationId)
            |> Encoding.UTF8.GetBytes

        let server =
            Task.Run(fun () ->
                try
                    while not cancellation.IsCancellationRequested do
                        use client = listener.AcceptTcpClient()
                        use stream = client.GetStream()
                        let line, header, requestBody = readRequest stream

                        let body =
                            if line.Contains(" /fixture-container/save-object?sig=fake ") then
                                decodeGzipBody requestBody
                            else
                                requestBody

                        requests.Add(line)
                        headers.Add(header)
                        bodies.Add(body)

                        let response =
                            if line.Contains(" /fixture-container/save-object?sig=fake ") then
                                201, "application/octet-stream", Array.empty<byte>
                            elif line.Contains(" /fixture-container/target-object?sig=fake ") then
                                beforeTargetBlobRead ()
                                let status, bytes = downloadResponse header
                                status, "application/octet-stream", bytes
                            elif line.StartsWith("GET /healthz ", StringComparison.Ordinal) then
                                200, "text/plain", Encoding.UTF8.GetBytes("Healthy")
                            elif line.Contains("/branch/Get ") then
                                branchGetCount <- branchGetCount + 1
                                let branch = branchAtRead branchGetCount
                                let result = GraceReturnValue.Create branch correlationId
                                let request = deserialize<GetBranchParameters>(Encoding.UTF8.GetString body)
                                let latest = branch.LatestReference

                                let observed =
                                    match protectionScenario with
                                    | "day old" -> latest.CreatedAt + Duration.FromDays(1)
                                    | "future" -> latest.CreatedAt - Duration.FromSeconds(1L)
                                    | _ -> latest.CreatedAt + Duration.FromHours(2)

                                if
                                    request.IncludeSwitchSaveProtection
                                    && not (List.contains protectionScenario [ ""; "Save"; "Checkpoint"; "unconfirmed Commit" ])
                                then
                                    let id =
                                        if protectionScenario = "wrong evidence" then
                                            Guid.NewGuid()
                                        else
                                            latest.ReferenceId

                                    result.Properties.Add("SwitchSaveProtectedReferenceId", string id)

                                200, "application/json", serialize { result with EventTime = observed } |> Encoding.UTF8.GetBytes
                            elif line.Contains("/libraries/catalog/get ") then
                                let catalog = LibraryCatalogDto.CreateInitial(repositoryId, getCurrentInstant (), "principal")
                                200, "application/json", envelope { catalog with Libraries = libraries }
                            elif line.Contains("/directory/GetDirectoryVersionsRecursive ") then
                                let namesSelectedRoot =
                                    Encoding.UTF8.GetString(body).Contains($"{selectedDirectories[0].DirectoryVersionId}", StringComparison.OrdinalIgnoreCase)

                                let graph =
                                    if
                                        namesSelectedRoot
                                        && not (Array.contains selectedDirectories[0].DirectoryVersionId unreadableIds)
                                    then
                                        selectedDirectories
                                        |> Array.map (fun directory -> { DirectoryVersionDto.Default with DirectoryVersion = directory.ToDirectoryVersion })
                                    else
                                        Array.empty

                                200, "application/json", envelope graph
                            elif line.Contains("/storage/getUploadMetadataForFiles ") then
                                let sha256, blake3 = switchFixtureHashes editedBytes

                                let uploadMetadata: Grace.Shared.Parameters.Storage.UploadMetadata =
                                    {
                                        RelativePath = RelativePath "tracked.bin"
                                        BlobUriWithSasToken = Uri($"{baseUri}/fixture-container/save-object?sig=fake")
                                        Sha256Hash = sha256
                                        Blake3Hash = blake3
                                        ContentReference = FileContentReference.WholeFileContent
                                    }

                                200, "application/json", envelope (List<Grace.Shared.Parameters.Storage.UploadMetadata>([| uploadMetadata |]))
                            elif line.Contains("/directory/SaveDirectoryVersions ") then
                                200, "application/json", envelope "saved"
                            elif line.Contains("/branch/Save ") then
                                let saved = GraceReturnValue.Create "saved-reference" correlationId

                                saveCursor
                                |> Option.iter (fun cursor -> saved.Properties.Add("ReferenceEventCursor", cursor))

                                200, "application/json", serialize saved |> Encoding.UTF8.GetBytes
                            elif
                                line.Contains("/branch/ResolveReferenceEventBoundary ")
                                && resolvedBoundary.IsSome
                            then
                                200, "application/json", envelope resolvedBoundary.Value
                            elif line.Contains("/branch/GetReference ") then
                                200, "application/json", envelope selectedReference
                            elif line.Contains("/branch/GetVersion ") then
                                200,
                                "application/json",
                                (let ids =
                                    Array.append (selectedDirectories |> Array.map (fun directory -> directory.DirectoryVersionId)) unreadableIds
                                    |> Array.distinct

                                 let version = GraceReturnValue.Create ids correlationId

                                 if not (Array.isEmpty ids) then
                                     version.enhance (nameof ReferenceId, selectedReference.ReferenceId) |> ignore

                                 version |> serialize |> Encoding.UTF8.GetBytes)
                            elif line.Contains("/branch/GetReferences ") then
                                200, "application/json", envelope Array.empty<ReferenceDto>
                            elif line.Contains("/branch/GetSaves ", StringComparison.OrdinalIgnoreCase) then
                                200, "application/json", envelope [| selectedReference |]
                            elif line.Contains("/diff/GetDiff ", StringComparison.OrdinalIgnoreCase) then
                                let comparison = deserialize<Grace.Shared.Parameters.Diff.GetDiffParameters>(Encoding.UTF8.GetString body)

                                if
                                    comparison.DirectoryVersionId1 = selectedReference.DirectoryId
                                    && comparison.DirectoryVersionId2 = selectedReference.DirectoryId
                                then
                                    200, "application/json", envelope Grace.Types.Diff.DiffDto.Default
                                else
                                    400, "application/json", Encoding.UTF8.GetBytes(serialize (GraceError.Create "Expected the selected root." correlationId))
                            elif line.Contains("/storage/getDownloadUri ") then
                                200, "text/plain", Encoding.UTF8.GetBytes($"{baseUri}/fixture-container/target-object?sig=fake")
                            else
                                404, "text/plain", Encoding.UTF8.GetBytes(line)

                        let status, contentType, payload = response
                        // The interrupted reader has already closed the connection.
                        if status <> 0 then
                            writeResponse stream status contentType payload
                with :? SocketException ->
                    ())

        try
            action baseUri requests headers bodies
        finally
            cancellation.Cancel()
            listener.Stop()
            server.Wait(TimeSpan.FromSeconds(5.0)) |> ignore

    /// Serve the complete file in one response for ordinary Switch tests.
    let private withSwitchLoopback libraries branchAtRead selectedReference directories unreadable edited (targetBytes: byte array) =
        withSwitchResponses libraries "" None None (fun _ -> 200, targetBytes) branchAtRead selectedReference directories unreadable edited targetBytes.Length

    /// Run a separate CLI process for each command, with only a disposable profile and a fabricated loopback credential.
    let private runSwitchProcess (configuration: GraceConfiguration) (uri: string) (arguments: string array) =
        let start =
            Diagnostics.ProcessStartInfo(
                "dotnet",
                WorkingDirectory = configuration.RootDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        TestUserDirectory.addTo start
        start.Environment[Constants.EnvironmentVariables.GraceServerUri] <- uri

        start.Environment[Constants.EnvironmentVariables.GraceToken] <-
            Grace.Types.PersonalAccessToken.formatToken "switch" (Guid.NewGuid()) (Array.zeroCreate 32)

        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "grace.dll"))

        for arg in arguments do
            start.ArgumentList.Add arg

        use child = Diagnostics.Process.Start start
        let output = child.StandardOutput.ReadToEndAsync()
        let error = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit(60000)) then
            child.Kill(true)
            Assert.Fail($"CLI timed out: {String.Join(' ', arguments)}")

        Assert.That(child.ExitCode, Is.Zero, output.Result + error.Result)
        output.Result

    /// Run the three read-only scans against the same tracked edit, changing only the Repository's Library catalog.
    let private checkCliScans hasLibrary =
        let root = Directory.CreateTempSubdirectory("grace-scans-").FullName
        let originalDir = Environment.CurrentDirectory
        let originalParseResult = Services.parseResult

        try
            enterTempBranchSwitchRepo root
            let config = Current()
            config.OwnerId <- ownerId
            config.OrganizationId <- organizationId
            let child = switchFixtureDirectoryVersion config (Guid.NewGuid()) "vendor" [||] "vendor/private.bin" [| 1uy |]
            let parent = switchFixtureDirectoryVersion config (Guid.NewGuid()) "." [| child |] "tracked.bin" [| 2uy |]

            let status =
                Branch.selectedReferenceTargetStatus GraceStatus.Default [| parent; child |]
                |> Result.defaultWith invalidOp

            (LocalStateDb.replaceStatusSnapshot config.GraceStatusFile status).GetAwaiter().GetResult()
            |> ignore

            let ordinary = Path.Combine(root, "tracked.bin")
            File.WriteAllBytes(ordinary, [| 2uy |])
            File.SetLastWriteTimeUtc(ordinary, parent.Files[0].LastWriteTimeUtc)
            let vendor = Directory.CreateDirectory(Path.Combine(root, "vendor"))
            let file = Path.Combine(vendor.FullName, "private.bin")
            let edit = [| 3uy; 4uy; 5uy |]
            File.WriteAllBytes(file, edit)
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1.0))
            let timestamp = File.GetLastWriteTimeUtc file
            let libraries = if hasLibrary then [| "vendor" |] else [||]

            withSwitchLoopback libraries (fun _ -> BranchDto.Default) ReferenceDto.Default [||] [||] [||] [||] ignore (fun uri requests _ _ ->
                config.ServerUri <- uri
                let path = Path.Combine(config.ConfigurationDirectory, Constants.GraceConfigFileName)
                saveConfigFile path config

                /// Require each fresh CLI process to load its own catalog and leave the file intact.
                let read arguments =
                    let first = requests.Count
                    let output = runSwitchProcess config uri (Array.append arguments [| "--output"; "Json" |])

                    let routes =
                        requests
                        |> Seq.skip first
                        |> Seq.map (fun line -> line.Split(' ')[1])
                        |> Seq.toArray

                    TestContext.Out.WriteLine($"{String.Join(' ', arguments)} {String.Join(' ', routes)}")
                    Assert.That(routes |> Array.filter ((=) "/libraries/catalog/get"), Has.Length.EqualTo 1)
                    Assert.That(routes, Is.SubsetOf [| "/healthz"; "/libraries/catalog/get"; "/authenticate/oidc/config" |])
                    Assert.That(File.ReadAllBytes file, Is.EqualTo edit)
                    Assert.That(File.GetLastWriteTimeUtc file, Is.EqualTo timestamp)
                    use document = JsonDocument.Parse output
                    document.RootElement.GetProperty("ReturnValue").Clone()

                let scan = read [| "maintenance"; "scan" |]

                let paths =
                    scan.GetProperty("Differences").EnumerateArray()
                    |> Seq.map (fun item -> item.GetProperty("RelativePath").GetString())
                    |> Seq.toArray

                Assert.That(paths, Is.EqualTo(if hasLibrary then [||] else [| "vendor/private.bin" |]))

                let report = read [| "doctor"; "--check"; "working-tree.scan" |]
                let check = report.GetProperty("Checks").EnumerateArray() |> Seq.exactlyOne
                Assert.That(check.GetProperty("Id").GetString(), Is.EqualTo "working-tree.scan")
                let summary = check.GetProperty("Summary").GetString()

                Assert.That(
                    summary,
                    Does.Contain(
                        if hasLibrary then
                            "Working tree matches"
                        else
                            "1 total, 0 added, 1 changed, 0 deleted"
                    )
                )

                // Branch status scans locally for a filtered working copy.
                config.FilteredReferenceId <- Guid.NewGuid()
                saveConfigFile path config
                let branch = read [| "branch"; "status" |]
                Assert.That(branch.GetString(), Is.EqualTo(if hasLibrary then "No differences" else "vendor/private.bin")))
        finally
            resetConfiguration ()
            Services.parseResult <- originalParseResult
            Environment.CurrentDirectory <- originalDir
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()

    /// The catalog excludes an edited file even though the previous local snapshot tracks it.
    [<Test>]
    let ``CLI scans omit a tracked Library edit`` () = checkCliScans true

    /// A Repository with no Libraries still reports the same edit through all three commands.
    [<Test>]
    let ``CLI scans report a tracked edit without Libraries`` () = checkCliScans false

    /// A tracked Library file has local edits and different incoming bytes. Only the ordinary file may change.
    [<TestCase("--sha256-hash")>]
    [<TestCase("--blake3-hash")>]
    [<TestCase("--reference-id")>]
    [<TestCase("--to-branch-name")>]
    [<TestCase("--to-branch-id")>]
    let ``CLI switches a visible tree and compares the original root after a Library edit`` (selector: string) =
        withTempBranchSwitchRepo (fun () ->
            let config = Current()
            config.OwnerId <- ownerId
            config.OrganizationId <- organizationId
            config.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            let ordinary = Path.Combine(config.RootDirectory, "tracked.bin")
            let library = Path.Combine(config.RootDirectory, "vendor", "private.bin")
            Directory.CreateDirectory(Path.GetDirectoryName library) |> ignore
            let old, incoming, local = [| 1uy |], [| 2uy; 3uy |], [| 4uy; 5uy; 6uy |]

            let tree bytes libraryBytes =
                let child = switchFixtureDirectoryVersion config (Guid.NewGuid()) "vendor" [||] "vendor/private.bin" libraryBytes
                let root = switchFixtureDirectoryVersion config (Guid.NewGuid()) "." [| child |] "tracked.bin" bytes
                [| root; child |]

            let previous =
                Branch.selectedReferenceTargetStatus GraceStatus.Default (tree old [| 7uy |])
                |> Result.defaultWith invalidOp

            let selected = tree incoming [| 8uy; 8uy |]
            File.WriteAllBytes(ordinary, old)
            File.WriteAllBytes(library, local)
            let timestamp = File.GetLastWriteTimeUtc library

            (LocalStateDb.replaceStatusSnapshot config.GraceStatusFile previous).GetAwaiter().GetResult()
            |> ignore

            let cache = Services.getLocalObjectCachePathForFileVersion selected[0].Files[0].ToFileVersion
            Directory.CreateDirectory(Path.GetDirectoryName cache) |> ignore
            File.WriteAllBytes(cache, incoming)
            let byBranch = selector = "--to-branch-name" || selector = "--to-branch-id"
            let destination = if byBranch then Guid.NewGuid() else branchId

            let reference =
                { ReferenceDto.Default with
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = destination
                    ReferenceId = Guid.NewGuid()
                    DirectoryId = selected[0].DirectoryVersionId
                    Sha256Hash = selected[0].Sha256Hash
                    Blake3Hash = selected[0].Blake3Hash
                }

            let branch =
                { BranchDto.Default with
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = destination
                    BranchName = (if byBranch then "destination" else config.BranchName)
                    LatestReference = reference
                    SaveEnabled = false
                }

            let branchAtRead n =
                if byBranch && n = 2 then
                    { branch with BranchId = branchId; BranchName = config.BranchName; LatestReference = ReferenceDto.Default }
                else
                    branch

            let value =
                match selector with
                | "--sha256-hash" -> string reference.Sha256Hash
                | "--blake3-hash" -> string reference.Blake3Hash
                | "--reference-id" -> string reference.ReferenceId
                | "--to-branch-id" -> string destination
                | _ -> string branch.BranchName

            withSwitchLoopback [| "vendor" |] branchAtRead reference selected [||] [||] incoming ignore (fun uri requests _ bodies ->
                config.ServerUri <- uri
                saveConfigFile (Path.Combine(config.ConfigurationDirectory, Constants.GraceConfigFileName)) config
                runSwitchProcess config uri [| "branch"; "switch"; selector; value |] |> ignore

                /// Check the actual SDK selection independently of the successful fabricated reply.
                let payloads route =
                    Seq.zip requests bodies
                    |> Seq.choose (fun (line, body) ->
                        if line.Contains(route + " ", StringComparison.OrdinalIgnoreCase) then
                            Some(Encoding.UTF8.GetString body)
                        else
                            None)

                if byBranch then
                    let lookup = payloads "/branch/get" |> Seq.head |> deserialize<GetBranchParameters>

                    if selector = "--to-branch-name" then
                        Assert.That(lookup.BranchName, Is.EqualTo value)
                        Assert.That(lookup.BranchId, Is.Empty)
                    else
                        Assert.That(lookup.BranchId, Is.EqualTo value)

                let version =
                    payloads "/branch/getversion"
                    |> Seq.exactlyOne
                    |> deserialize<GetBranchVersionParameters>

                Assert.That(version.RepositoryId, Is.EqualTo(string repositoryId))
                Assert.That(version.BranchId, Is.EqualTo(string destination))

                match selector with
                | "--sha256-hash" -> Assert.That(version.Sha256Hash, Is.EqualTo value)
                | "--blake3-hash" -> Assert.That(version.Blake3Hash, Is.EqualTo value)
                | _ ->
                    let lookup =
                        payloads "/branch/getreference"
                        |> Seq.exactlyOne
                        |> deserialize<GetReferenceParameters>

                    Assert.That(lookup.ReferenceId, Is.EqualTo(string reference.ReferenceId))
                    Assert.That(version.ReferenceId, Is.EqualTo(string reference.ReferenceId))

                resetConfiguration ()
                Assert.That((Current()).BranchId, Is.EqualTo destination)
                Assert.That(File.ReadAllBytes ordinary, Is.EqualTo incoming)
                Assert.That(File.ReadAllBytes library, Is.EqualTo local)
                Assert.That(File.GetLastWriteTimeUtc library, Is.EqualTo timestamp)
                let status = (LocalStateDb.readStatusSnapshot config.GraceStatusFile).GetAwaiter().GetResult()
                Assert.That(status.Index.Count, Is.EqualTo 1)
                Assert.That(status.Index[status.RootDirectoryId].Files |> Seq.map _.RelativePath, Is.EqualTo [| "tracked.bin" |])
                let expected = Some(reference.ReferenceId, reference.DirectoryId, reference.Sha256Hash, reference.Blake3Hash)
                Assert.That(LocalStateDb.readSwitchSource config.GraceStatusFile status.RootDirectoryId, Is.EqualTo expected)
                File.WriteAllBytes(library, [| 9uy |])
                let output = runSwitchProcess config uri [| "diff"; "save"; "--output"; "Json" |]
                use document = JsonDocument.Parse output
                Assert.That(document.RootElement.GetProperty("ReturnValue").GetProperty("HasDifferences").GetBoolean(), Is.False)
                Assert.That(output, Does.Not.Contain "private.bin")
                Assert.That(File.ReadAllBytes library, Is.EqualTo [| 9uy |])

                let routes =
                    requests
                    |> Seq.map (fun line -> (line.Split(' ')[1]).ToLowerInvariant())
                    |> Seq.toArray

                Assert.That(routes |> Array.filter ((=) "/diff/getdiff"), Has.Length.EqualTo 1)
                Assert.That(routes |> Array.filter ((=) "/libraries/catalog/get"), Has.Length.EqualTo 2)

                let reads =
                    set
                        [
                            "/authenticate/oidc/config"
                            "/branch/get"
                            "/branch/getversion"
                            "/branch/getreference"
                            "/directory/getdirectoryversionsrecursive"
                            "/libraries/catalog/get"
                            "/branch/getsaves"
                            "/diff/getdiff"
                        ]

                Assert.That(routes |> Array.filter (reads.Contains >> not), Is.Empty)
                TestContext.Out.WriteLine(String.Join(" ", routes))))

    /// Save-enabled switches read the current Branch twice before resolving the selected Branch.
    let private withSaveSwitchLoopback currentBranch selectedBranch =
        withSwitchLoopback Array.empty (fun read -> if read < 3 then currentBranch else selectedBranch)

    /// Identifies the platform-specific OIDC discovery request that precedes SDK route calls on Linux.
    let private oidcDiscoveryRequest = "GET /authenticate/oidc/config HTTP/1.1"

    /// The upload supplies the only tracked file's reference, so only the selected tree needs a recursive read.
    let private saveSwitchOperationSequence =
        [
            "POST /branch/Get HTTP/1.1"
            "POST /branch/Get HTTP/1.1"
            "POST /libraries/catalog/get HTTP/1.1"
            "POST /storage/getUploadMetadataForFiles HTTP/1.1"
            "PUT /fixture-container/save-object?sig=fake HTTP/1.1"
            "POST /directory/SaveDirectoryVersions HTTP/1.1"
            "POST /branch/Save HTTP/1.1"
            "POST /branch/GetReference HTTP/1.1"
            "POST /branch/Get HTTP/1.1"
            "POST /branch/GetVersion HTTP/1.1"
            "POST /directory/GetDirectoryVersionsRecursive HTTP/1.1"
            "POST /storage/getDownloadUri HTTP/1.1"
            "GET /fixture-container/target-object?sig=fake HTTP/1.1"
        ]

    /// Verify the selected root and retain the original request indices when excluding OIDC discovery.
    let private saveSwitchOperationEntries (requests: ResizeArray<string>) (bodies: ResizeArray<byte array>) (selectedRootId: DirectoryVersionId) =
        let readIndex =
            requests
            |> Seq.indexed
            |> Seq.filter (fun (_, request) -> request = "POST /directory/GetDirectoryVersionsRecursive HTTP/1.1")
            |> Seq.exactlyOne
            |> fst

        let read = deserialize<Grace.Shared.Parameters.DirectoryVersion.GetParameters>(Encoding.UTF8.GetString(bodies[readIndex]))
        let requestedRootId = Guid.Parse(read.DirectoryVersionId)
        requestedRootId |> should equal selectedRootId

        requests
        |> Seq.filter (fun request -> request.StartsWith("GET /authenticate/oidc/", StringComparison.Ordinal))
        |> Seq.iter (fun request -> request |> should equal oidcDiscoveryRequest)

        requests
        |> Seq.indexed
        |> Seq.filter (fun (_, request) -> request <> oidcDiscoveryRequest)
        |> Seq.toArray

    /// Runs a Reference-only switch through the built action and checks which route receives control.
    let private runReferenceOnlySwitchRoute route expectedHandler sentinelExitCode =
        withTempBranchSwitchRepo (fun () ->
            let calls = ResizeArray<string>()
            let mutable resolvedParameters: GetBranchParameters option = None

            let operations: Branch.SwitchTestOperations =
                {
                    ResumePending =
                        fun _ ->
                            calls.Add("resume")
                            Task.FromResult None
                    ResolveReferenceRoute =
                        fun parameters ->
                            calls.Add("resolve")
                            resolvedParameters <- Some parameters
                            Task.FromResult(Ok(Some route))
                    ResolveBranchSelector = fun _ -> Task.FromResult(Ok { ReferenceId = targetReferenceId; SelectedBranchId = Some branchId })
                    RunReferenceWithoutSave =
                        fun _ _ _ ->
                            calls.Add("reference-without-save")
                            Task.FromResult sentinelExitCode
                    RunReferenceWithSave =
                        fun _ _ _ ->
                            calls.Add("reference-with-save")
                            Task.FromResult sentinelExitCode
                    RunLegacy =
                        fun _ _ ->
                            calls.Add("legacy")
                            Task.FromResult sentinelExitCode
                }

            let action = Branch.Switch.CreateForTests operations

            let parseResult = parse [| "branch"; "switch"; "--reference-id"; (Guid.NewGuid()).ToString() |]

            let actualExitCode = action.InvokeAsync(parseResult, System.Threading.CancellationToken.None).GetAwaiter().GetResult()

            actualExitCode |> should equal sentinelExitCode

            match resolvedParameters with
            | Some parameters ->
                parameters.RepositoryId |> should equal (repositoryId.ToString())

                parameters.BranchId |> should equal (branchId.ToString())
            | None -> Assert.Fail("Expected a Reference-only switch to resolve the current Branch.")

            calls |> Seq.toList |> should equal [ "resume"; "resolve"; expectedHandler ])

    /// Verifies a no-Save current Branch resumes finalization before using the WDU Reference route.
    [<Test>]
    let ``Reference-only switch resumes before routing to WDU when Save is disabled`` () =
        runReferenceOnlySwitchRoute Branch.ReferenceWithoutSave "reference-without-save" 8711

    /// Verifies a Save-enabled current Branch resumes finalization before using the WDU Save admission route.
    [<Test>]
    let ``Reference-only switch resumes before routing to WDU when Save is enabled`` () =
        runReferenceOnlySwitchRoute Branch.ReferenceWithSave "reference-with-save" 8712

    /// Runs one Branch selector through the built action and verifies its immutable Reference-selected handoff.
    let private runBranchSelectorSwitch args route selectedBranchId expectedRequestBranchId expectedBranchName expectedHandler =
        withTempBranchSwitchRepo (fun () ->
            let calls = ResizeArray<string>()
            let exactReferenceId = ReferenceId.NewGuid()

            let operations: Branch.SwitchTestOperations =
                {
                    ResumePending =
                        fun _ ->
                            calls.Add("resume")
                            Task.FromResult None
                    ResolveReferenceRoute =
                        fun _ ->
                            calls.Add("resolve")
                            Task.FromResult(Ok(Some route))
                    ResolveBranchSelector =
                        fun parameters ->
                            calls.Add("branch-selector")

                            parameters.BranchId |> should equal expectedRequestBranchId

                            parameters.BranchName |> should equal expectedBranchName

                            Task.FromResult(Ok { ReferenceId = exactReferenceId; SelectedBranchId = Some selectedBranchId })
                    RunReferenceWithoutSave =
                        fun target _ _ ->
                            calls.Add("reference-without-save")

                            target.ReferenceId |> should equal exactReferenceId

                            Task.FromResult 1025
                    RunReferenceWithSave =
                        fun target _ _ ->
                            calls.Add("reference-with-save")

                            target.ReferenceId |> should equal exactReferenceId

                            Task.FromResult 1025
                    RunLegacy =
                        fun _ _ ->
                            calls.Add("legacy")
                            Task.FromResult 1025
                }

            let action = Branch.Switch.CreateForTests operations

            let exitCode = action.InvokeAsync(parse (Array.append [| "branch"; "switch" |] args), CancellationToken.None).GetAwaiter().GetResult()

            exitCode |> should equal 1025

            calls
            |> Seq.toList
            |> should equal [ "resume"; "branch-selector"; "resolve"; expectedHandler ])

    /// Verifies that a Branch ID selector reaches the no-Save Reference-selected WDU route.
    [<Test; Category("Issue1025")>]
    let ``Branch ID switch routes through no-Save WDU Reference path`` () =
        let requestedBranchId = BranchId.NewGuid()

        runBranchSelectorSwitch
            [| "--to-branch-id"; requestedBranchId.ToString() |]
            Branch.ReferenceWithoutSave
            requestedBranchId
            (requestedBranchId.ToString())
            String.Empty
            "reference-without-save"

    /// Verifies that a Branch name selector reaches the Save-enabled Reference-selected WDU route.
    [<Test; Category("Issue1025")>]
    let ``Branch name switch routes through Save-enabled WDU Reference path`` () =
        let selectedBranchId = BranchId.NewGuid()
        let branchName = "selected-by-name"

        runBranchSelectorSwitch [| "--to-branch-name"; branchName |] Branch.ReferenceWithSave selectedBranchId String.Empty branchName "reference-with-save"

    /// Verifies that Branch ID suppresses Branch name when both public selectors are supplied.
    [<Test; Category("Issue1025")>]
    let ``Branch switch gives ID precedence over name`` () =
        let requestedBranchId = BranchId.NewGuid()

        runBranchSelectorSwitch
            [|
                "--to-branch-id"
                requestedBranchId.ToString()
                "--to-branch-name"
                "ignored-name"
            |]
            Branch.ReferenceWithoutSave
            requestedBranchId
            (requestedBranchId.ToString())
            String.Empty
            "reference-without-save"

    /// Verifies that a Branch selector combined with a Reference is rejected after pending completion and before routing effects.
    [<TestCase(true); TestCase(false); Category("Issue1025")>]
    let ``Branch switch rejects Branch plus Reference selectors before routing`` useBranchId =
        withTempBranchSwitchRepo (fun () ->
            let calls = ResizeArray<string>()

            let operations: Branch.SwitchTestOperations =
                {
                    ResumePending =
                        fun _ ->
                            calls.Add("resume")
                            Task.FromResult None
                    ResolveReferenceRoute =
                        fun _ ->
                            calls.Add("resolve")
                            Task.FromResult(Ok(Some Branch.ReferenceWithoutSave))
                    ResolveBranchSelector =
                        fun _ ->
                            calls.Add("branch-selector")
                            Task.FromResult(Ok { ReferenceId = ReferenceId.NewGuid(); SelectedBranchId = Some(BranchId.NewGuid()) })
                    RunReferenceWithoutSave =
                        fun _ _ _ ->
                            calls.Add("reference-without-save")
                            Task.FromResult 0
                    RunReferenceWithSave =
                        fun _ _ _ ->
                            calls.Add("reference-with-save")
                            Task.FromResult 0
                    RunLegacy =
                        fun _ _ ->
                            calls.Add("legacy")
                            Task.FromResult 0
                }

            let branchSelector =
                if useBranchId then
                    [| "--to-branch-id"; (BranchId.NewGuid()).ToString() |]
                else
                    [| "--to-branch-name"; "ambiguous-branch" |]

            let arguments =
                Array.concat
                    [
                        [| "branch"; "switch" |]
                        branchSelector
                        [| "--reference-id"; (ReferenceId.NewGuid()).ToString() |]
                    ]

            let exitCode = Branch.Switch.CreateForTests(operations).InvokeAsync(parse arguments, CancellationToken.None).GetAwaiter().GetResult()

            exitCode |> should equal -1
            calls |> Seq.toList |> should equal [ "resume" ])

    /// Creates a valid selected Branch response for exact latest-Reference validation tests.
    let private branchSelectorDto selectedBranchId (selectedBranchName: string) referenceId rootDirectoryId =
        let latestReference =
            { ReferenceDto.Default with
                ReferenceId = referenceId
                OwnerId = ownerId
                OrganizationId = organizationId
                RepositoryId = repositoryId
                BranchId = selectedBranchId
                DirectoryId = rootDirectoryId
            }

        { BranchDto.Default with
            OwnerId = ownerId
            OrganizationId = organizationId
            RepositoryId = repositoryId
            BranchId = selectedBranchId
            BranchName = BranchName selectedBranchName
            LatestReference = latestReference
        }

    /// Verifies that post-resolution Branch-name validation accepts the server's case-insensitive match.
    [<Test; Category("Issue1025")>]
    let ``Branch selector accepts a stored name that differs only by case`` () =
        let selectedBranchId = BranchId.NewGuid()
        let referenceId = ReferenceId.NewGuid()
        let selectedBranch = branchSelectorDto selectedBranchId "Feature" referenceId (DirectoryVersionId.NewGuid())

        match Branch.tryCreateBranchSelectorReferenceTarget ownerId organizationId repositoryId BranchId.Empty "feature" selectedBranch with
        | Ok target ->
            target.ReferenceId |> should equal referenceId

            target.SelectedBranchId |> should equal (Some selectedBranchId)
        | Error error -> Assert.Fail($"Expected a case-insensitive Branch-name match, but received: {error}")

    /// Verifies that post-resolution Branch-name validation still rejects a genuinely different name.
    [<Test; Category("Issue1025")>]
    let ``Branch selector rejects a genuinely different stored name`` () =
        let selectedBranch = branchSelectorDto (BranchId.NewGuid()) "Feature" (ReferenceId.NewGuid()) (DirectoryVersionId.NewGuid())

        match Branch.tryCreateBranchSelectorReferenceTarget ownerId organizationId repositoryId BranchId.Empty "different" selectedBranch with
        | Error error ->
            error
            |> should equal "The selected Branch response does not match the requested Branch name."
        | Ok _ -> Assert.Fail("Expected a genuinely different Branch name to be rejected.")

    /// Verifies that an absent latest Reference is rejected before target retrieval can begin.
    [<Test; Category("Issue1025")>]
    let ``Branch selector rejects missing latest Reference`` () =
        let selectedBranchId = BranchId.NewGuid()

        match
            Branch.tryCreateBranchSelectorReferenceTarget
                ownerId
                organizationId
                repositoryId
                selectedBranchId
                String.Empty
                { BranchDto.Default with OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId; BranchId = selectedBranchId }
        with
        | Error _ -> ()
        | Ok _ -> Assert.Fail("Expected an empty latest Reference to be rejected.")

    /// Verifies that latest Reference ownership cannot differ from its selected Branch.
    [<Test; Category("Issue1025")>]
    let ``Branch selector rejects mismatched latest Reference`` () =
        let selectedBranchId = BranchId.NewGuid()
        let selectedBranch = branchSelectorDto selectedBranchId "selected" (ReferenceId.NewGuid()) (DirectoryVersionId.NewGuid())

        match
            Branch.tryCreateBranchSelectorReferenceTarget
                ownerId
                organizationId
                repositoryId
                selectedBranchId
                String.Empty
                { selectedBranch with LatestReference = { selectedBranch.LatestReference with RepositoryId = RepositoryId.NewGuid() } }
        with
        | Error _ -> ()
        | Ok _ -> Assert.Fail("Expected a mismatched latest Reference to be rejected.")

    /// Verifies that empty or wrong-root target graphs are rejected before content preparation.
    [<Test; Category("Issue1025")>]
    let ``Exact Reference rejects incomplete target graph root`` () =
        let expectedRoot = DirectoryVersionId.NewGuid()
        let reference = { ReferenceDto.Default with DirectoryId = expectedRoot }

        match Branch.tryValidateReferenceTargetGraphRoot reference Array.empty with
        | Error _ -> ()
        | Ok _ -> Assert.Fail("Expected an empty graph to be rejected.")

        match Branch.tryValidateReferenceTargetGraphRoot reference [| DirectoryVersionId.NewGuid() |] with
        | Error _ -> ()
        | Ok _ -> Assert.Fail("Expected a mismatched graph root to be rejected.")

    /// Verifies that selector resolution failure cannot reach either WDU route or legacy mutation.
    [<Test; Category("Issue1025")>]
    let ``Branch selector resolution failure has no mutation or publication`` () =
        withTempBranchSwitchRepo (fun () ->
            let calls = ResizeArray<string>()

            let operations: Branch.SwitchTestOperations =
                {
                    ResumePending =
                        fun _ ->
                            calls.Add("resume")
                            Task.FromResult None
                    ResolveReferenceRoute =
                        fun _ ->
                            calls.Add("resolve")
                            Task.FromResult(Ok(Some Branch.ReferenceWithoutSave))
                    ResolveBranchSelector =
                        fun _ ->
                            calls.Add("branch-selector")
                            Task.FromResult(Error(GraceError.Create "invalid latest Reference" correlationId))
                    RunReferenceWithoutSave =
                        fun _ _ _ ->
                            calls.Add("reference-without-save")
                            Task.FromResult 0
                    RunReferenceWithSave =
                        fun _ _ _ ->
                            calls.Add("reference-with-save")
                            Task.FromResult 0
                    RunLegacy =
                        fun _ _ ->
                            calls.Add("legacy")
                            Task.FromResult 0
                }

            let exitCode =
                Branch.Switch
                    .CreateForTests(operations)
                    .InvokeAsync(parse [| "branch"; "switch"; "--to-branch-name"; "invalid" |], CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

            exitCode |> should equal -1

            calls |> Seq.toList |> should equal [ "resume"; "branch-selector" ])

    /// Verifies that an exact replay completes before selectors, mutation, or publication are evaluated.
    [<Test; Category("Issue1025")>]
    let ``Branch selector exact replay bypasses all routing`` () =
        withTempBranchSwitchRepo (fun () ->
            let target =
                WorkingDirectoryUpdateContracts.Target.create
                    repositoryId
                    branchId
                    (DirectoryVersionId.NewGuid())
                    (Sha256Hash(String.replicate 64 "a"))
                    (Blake3Hash(String.replicate 64 "b"))
                |> Result.defaultWith failwith

            let operation =
                WorkingDirectoryUpdateContracts.Operation.branchSwitchWithSelection
                    branchId
                    (WorkingDirectoryUpdateContracts.BranchSelection.Reference targetReferenceId)
                    target
                |> Result.defaultWith failwith

            let receipt =
                WorkingDirectoryUpdateContracts.Receipt.create target operation false
                |> Result.defaultWith failwith

            let calls = ResizeArray<string>()

            let operations: Branch.SwitchTestOperations =
                {
                    ResumePending =
                        fun _ ->
                            calls.Add("resume")
                            Task.FromResult(Some(WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt))
                    ResolveReferenceRoute =
                        fun _ ->
                            calls.Add("resolve")
                            Task.FromResult(Ok None)
                    ResolveBranchSelector =
                        fun _ ->
                            calls.Add("branch-selector")
                            Task.FromResult(Error(GraceError.Create "unexpected" correlationId))
                    RunReferenceWithoutSave =
                        fun _ _ _ ->
                            calls.Add("reference-without-save")
                            Task.FromResult -1
                    RunReferenceWithSave =
                        fun _ _ _ ->
                            calls.Add("reference-with-save")
                            Task.FromResult -1
                    RunLegacy =
                        fun _ _ ->
                            calls.Add("legacy")
                            Task.FromResult -1
                }

            let exitCode =
                Branch.Switch
                    .CreateForTests(operations)
                    .InvokeAsync(parse [| "branch"; "switch"; "--to-branch-id"; (BranchId.NewGuid()).ToString() |], CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()

            exitCode |> should equal 0
            calls |> Seq.toList |> should equal [ "resume" ])

    /// Proves the public Save-enabled Reference command persists its edit, prepares the selected graph, and completes through WDU.
    [<Test>]
    let ``Save Reference switch command persists rereads and applies selected target`` () =
        withTempBranchSwitchRepo (fun () ->
            use _catalog = Services.beginLibraryCatalog Services.readLibraryCatalog
            let configuration = Current()
            let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
            let initialBytes = [| 1uy; 2uy; 3uy |]
            let editedBytes = [| 4uy; 5uy; 6uy |]
            let targetBytes = [| 7uy; 8uy; 9uy |]
            let initialStatus, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" initialBytes
            let selectedStatus, selectedRoot = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "selected.bin" targetBytes

            let selectedBranch =
                { BranchDto.Default with BranchId = BranchId.NewGuid(); BranchName = BranchName "selected"; RepositoryId = configuration.RepositoryId }

            let selectedReference =
                { ReferenceDto.Default with
                    ReferenceId = targetReferenceId
                    BranchId = selectedBranch.BranchId
                    DirectoryId = selectedRoot.DirectoryVersionId
                }

            try
                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"), editedBytes)

                LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile initialStatus
                |> fun task -> task.GetAwaiter().GetResult() |> ignore

                let watchStatus =
                    {
                        UpdatedAt = getCurrentInstant ()
                        IsStartupClaim = false
                        RepositoryId = configuration.RepositoryId
                        RepositoryName = RepositoryName configuration.RepositoryName
                        BranchId = configuration.BranchId
                        BranchName = BranchName configuration.BranchName
                        ConfigurationVersionId = configuration.ConfigurationVersionId
                        RootDirectory = configuration.RootDirectory
                        HasPendingWatchWork = false
                        IsWorkingTreeClean = true
                        RootDirectoryId = initialStatus.RootDirectoryId
                        RootDirectorySha256Hash = initialStatus.RootDirectorySha256Hash
                        RootDirectoryBlake3Hash = initialStatus.RootDirectoryBlake3Hash
                        LastFileUploadInstant = Instant.MinValue
                        LastDirectoryVersionInstant = Instant.MinValue
                        DirectoryIds = HashSet<DirectoryVersionId>(initialStatus.Index.Keys)
                    }

                let watchStatusFile = Services.IpcFileName()

                Directory.CreateDirectory(Path.GetDirectoryName(watchStatusFile)) |> ignore

                File.WriteAllText(watchStatusFile, serialize watchStatus)
                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                let editedSha256, editedBlake3 = switchFixtureHashes editedBytes

                let editedFile =
                    LocalFileVersion.CreateWithHashes
                        (RelativePath "tracked.bin")
                        editedSha256
                        editedBlake3
                        true
                        (int64 editedBytes.Length)
                        (getCurrentInstant ())
                        true
                        DateTime.UtcNow

                let editedCachePath = Services.getLocalObjectCachePathForFileVersion editedFile.ToFileVersion

                Directory.CreateDirectory(Path.GetDirectoryName(editedCachePath)) |> ignore

                File.WriteAllBytes(editedCachePath, editedBytes)
                File.Exists(editedCachePath) |> should equal true

                withSaveSwitchLoopback
                    { BranchDto.Default with
                        BranchId = configuration.BranchId
                        BranchName = BranchName configuration.BranchName
                        RepositoryId = configuration.RepositoryId
                        SaveEnabled = true
                    }
                    selectedBranch
                    selectedReference
                    [| selectedRoot |]
                    Array.empty
                    editedBytes
                    targetBytes
                    (fun () -> ())
                    (fun serverUri requests headers bodies ->
                        configuration.ServerUri <- serverUri
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, serverUri)

                        let action = new Branch.Switch()

                        let exitCode, output =
                            captureOutput (fun () ->
                                action
                                    .InvokeAsync(parse [| "branch"; "switch"; "--reference-id"; targetReferenceId.ToString() |], CancellationToken.None)
                                    .GetAwaiter()
                                    .GetResult())

                        if exitCode <> 0 then
                            Assert.Fail($"{output}{Environment.NewLine}{String.Join(Environment.NewLine, requests)}")

                        output |> should contain "Uploading 1 file(s)"

                        File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "selected.bin"))
                        |> should equal targetBytes

                        File.Exists(Path.Combine(configuration.RootDirectory, "tracked.bin"))
                        |> should equal false

                        Current().BranchId |> should equal selectedBranch.BranchId

                        let committedStatus =
                            LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                            |> fun task -> task.GetAwaiter().GetResult()

                        committedStatus.RootDirectoryId |> should equal selectedRoot.DirectoryVersionId

                        committedStatus.Index.Keys
                        |> Set.ofSeq
                        |> should equal (set [ selectedRoot.DirectoryVersionId ])

                        LocalStateDb.readLocalStatusRevision configuration.GraceStatusFile
                        |> fun task -> task.GetAwaiter().GetResult()
                        |> should be (greaterThan 0L)

                        let operationEntries = saveSwitchOperationEntries requests bodies selectedRoot.DirectoryVersionId

                        let branchGetIndex =
                            operationEntries
                            |> Array.find (fun (_, request) -> request = "POST /branch/Get HTTP/1.1")
                            |> fst

                        let uploadIndex =
                            operationEntries
                            |> Array.find (fun (_, request) -> request = "PUT /fixture-container/save-object?sig=fake HTTP/1.1")
                            |> fst

                        let saveDirectoryVersionsIndex =
                            operationEntries
                            |> Array.find (fun (_, request) -> request = "POST /directory/SaveDirectoryVersions HTTP/1.1")
                            |> fst

                        headers[branchGetIndex]
                        |> should contain "X-Correlation-Id: branch-annotate-tests"

                        headers[branchGetIndex] |> should contain "X-Api-Version: 2023-10-01"

                        headers[uploadIndex] |> should contain $"x-ms-meta-Sha256Hash: {editedSha256}"

                        Encoding.UTF8.GetString(bodies[saveDirectoryVersionsIndex])
                        |> should contain $"{editedSha256}"

                        bodies[uploadIndex] |> should equal editedBytes

                        let actualOperations = operationEntries |> Array.map snd |> Array.toList

                        if actualOperations <> saveSwitchOperationSequence then
                            Assert.Fail(
                                $"Expected operations:{Environment.NewLine}{String.concat Environment.NewLine saveSwitchOperationSequence}{Environment.NewLine}Actual operations:{Environment.NewLine}{String.concat Environment.NewLine actualOperations}"
                            ))
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri))

    /// A failed download names its file, and a file name can look like Spectre markup. The user must still see the real error.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    let ``Save Reference switch names a bracketed file whose download fails`` (outputFormat: string) =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
            let currentBytes = [| 1uy; 2uy; 3uy |]
            let selectedBytes = [| 7uy; 8uy; 9uy |]
            let currentStatus, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" currentBytes
            let _, selectedRoot = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "[draft].bin" selectedBytes

            let branch =
                { BranchDto.Default with
                    BranchId = configuration.BranchId
                    BranchName = BranchName configuration.BranchName
                    RepositoryId = configuration.RepositoryId
                    SaveEnabled = true
                }

            let selectedReference =
                { ReferenceDto.Default with ReferenceId = targetReferenceId; BranchId = branch.BranchId; DirectoryId = selectedRoot.DirectoryVersionId }

            try
                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"), currentBytes)

                LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile currentStatus
                |> fun task -> task.GetAwaiter().GetResult() |> ignore

                let watchStatus =
                    {
                        UpdatedAt = getCurrentInstant ()
                        IsStartupClaim = false
                        RepositoryId = configuration.RepositoryId
                        RepositoryName = RepositoryName configuration.RepositoryName
                        BranchId = configuration.BranchId
                        BranchName = BranchName configuration.BranchName
                        ConfigurationVersionId = configuration.ConfigurationVersionId
                        RootDirectory = configuration.RootDirectory
                        HasPendingWatchWork = false
                        IsWorkingTreeClean = true
                        RootDirectoryId = currentStatus.RootDirectoryId
                        RootDirectorySha256Hash = currentStatus.RootDirectorySha256Hash
                        RootDirectoryBlake3Hash = currentStatus.RootDirectoryBlake3Hash
                        LastFileUploadInstant = Instant.MinValue
                        LastDirectoryVersionInstant = Instant.MinValue
                        DirectoryIds = HashSet<DirectoryVersionId>(currentStatus.Index.Keys)
                    }

                let watchStatusFile = Services.IpcFileName()

                Directory.CreateDirectory(Path.GetDirectoryName(watchStatusFile)) |> ignore

                File.WriteAllText(watchStatusFile, serialize watchStatus)
                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                // A directory with the cached file's name makes saving the download fail.
                selectedRoot.Files[0].ToFileVersion
                |> Services.getLocalObjectCachePathForFileVersion
                |> Directory.CreateDirectory
                |> ignore

                withSaveSwitchLoopback
                    branch
                    branch
                    selectedReference
                    [| selectedRoot |]
                    Array.empty
                    Array.empty
                    selectedBytes
                    (fun () -> ())
                    (fun serverUri _ _ _ ->
                        configuration.ServerUri <- serverUri
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, serverUri)

                        let exitCode, output =
                            captureOutput (fun () ->
                                (new Branch.Switch())
                                    .InvokeAsync(
                                        parse
                                            [|
                                                "branch"
                                                "switch"
                                                "--reference-id"
                                                targetReferenceId.ToString()
                                                "--output"
                                                outputFormat
                                            |],
                                        CancellationToken.None
                                    )
                                    .GetAwaiter()
                                    .GetResult())

                        exitCode |> should equal -1

                        output
                        |> should contain "Some files could not be downloaded from object storage."

                        output |> should contain "[draft].bin"

                        File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"))
                        |> should equal currentBytes)
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri))

    /// Proves a switch refuses a target tree the server returned with a directory missing, and changes nothing locally. The
    /// recursive read answers 200 when it could not read a child, or with an empty list when it could not read anything.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``Reference switch command refuses an incomplete target tree without changing local state`` (rootIsUnreadable: bool) =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
            let branchIdBefore = configuration.BranchId
            let currentBytes = [| 1uy; 2uy; 3uy |]
            let currentStatus, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" currentBytes

            let selectedChild =
                switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) "child" Array.empty "child/nested.bin" [| 4uy; 5uy |]

            let selectedRoot =
                switchFixtureDirectoryVersion
                    configuration
                    (DirectoryVersionId.NewGuid())
                    Constants.RootDirectoryPath
                    [| selectedChild |]
                    "selected.bin"
                    [| 7uy; 8uy; 9uy |]

            let branch =
                { BranchDto.Default with
                    BranchId = configuration.BranchId
                    BranchName = BranchName configuration.BranchName
                    RepositoryId = configuration.RepositoryId
                }

            let selectedReference =
                { ReferenceDto.Default with ReferenceId = targetReferenceId; BranchId = branch.BranchId; DirectoryId = selectedRoot.DirectoryVersionId }

            let unreadableIds =
                [|
                    if rootIsUnreadable then
                        selectedRoot.DirectoryVersionId
                    selectedChild.DirectoryVersionId
                |]

            try
                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"), currentBytes)

                LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile currentStatus
                |> fun task -> task.GetAwaiter().GetResult() |> ignore

                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                withSaveSwitchLoopback
                    branch
                    branch
                    selectedReference
                    [| selectedRoot |]
                    unreadableIds
                    Array.empty
                    [| 7uy; 8uy; 9uy |]
                    (fun () -> ())
                    (fun serverUri requests _ _ ->
                        configuration.ServerUri <- serverUri
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, serverUri)

                        let exitCode, output =
                            captureOutput (fun () ->
                                (new Branch.Switch())
                                    .InvokeAsync(parse [| "branch"; "switch"; "--reference-id"; targetReferenceId.ToString() |], CancellationToken.None)
                                    .GetAwaiter()
                                    .GetResult())

                        exitCode |> should not' (equal 0)

                        output
                        |> should contain "The server did not return the complete selected DirectoryVersion graph."

                        File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"))
                        |> should equal currentBytes

                        File.Exists(Path.Combine(configuration.RootDirectory, "selected.bin"))
                        |> should equal false

                        Directory.Exists(Path.Combine(configuration.RootDirectory, "child"))
                        |> should equal false

                        let statusAfter =
                            LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                            |> fun task -> task.GetAwaiter().GetResult()

                        statusAfter.RootDirectoryId |> should equal currentStatus.RootDirectoryId

                        Current().BranchId |> should equal branchIdBefore

                        requests
                        |> Seq.exists (fun request -> request.Contains "/storage/")
                        |> should equal false)
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri))

    /// Fill both cache entries through the normal download path, then let a separate Switch process consume them.
    [<Test>]
    let SwitchReusesWholeAndManifestDownloads () =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            let original = [| 1uy; 2uy; 3uy |]
            let status, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" original
            let tracked = Path.Combine(configuration.RootDirectory, "tracked.bin")
            File.WriteAllBytes(tracked, original)

            (LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status).GetAwaiter().GetResult()
            |> ignore

            let whole = [| 7uy; 8uy; 9uy |]
            let binary = Array.init 220000 (fun i -> byte (i % 251))
            let child = switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) "added" Array.empty "added/data.bin" binary
            let root = switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) Constants.RootDirectoryPath [| child |] "tracked.bin" whole
            let policy = { ManifestEligibilityPolicy.Default with ThresholdBytes = 1024L; BinaryScanBytes = 16 }
            let plan = Grace.SDK.LocalPlanner.analyzeBytes { Grace.SDK.LocalPlanner.Options.Default with EligibilityPolicy = policy } binary

            let blocks =
                plan.Blocks
                |> Array.map (fun block -> ContentBlock.Create(block.Address, block.Offset, block.Size))
                |> List.ofArray

            let manifest = FileManifest.Create(plan.ManifestAddress.Value, plan.ChunkingSuiteId, plan.FileContentHash, plan.ExpectedSize, blocks)
            let version = child.Files[0].ToFileVersion
            version.ContentReference <- FileContentReference.FileManifest manifest
            let wholePath = root.Files[0].FullObjectPath

            /// Supply the completed whole file without contacting storage.
            let downloadWhole _ _ id =
                Directory.CreateDirectory(Path.GetDirectoryName wholePath) |> ignore
                File.WriteAllBytes(wholePath, whole)
                Task.FromResult(Ok(GraceReturnValue.Create "downloaded" id))

            /// Supply the assembled manifest through the CLI's staging stream.
            let downloadManifest (request: Grace.SDK.ManifestDownload.ManifestDownloadRequest) =
                request.OutputStream.Value.Write(binary, 0, binary.Length)

                let result: Grace.SDK.ManifestDownload.ManifestDownloadResult =
                    {
                        FileVersion = request.FileVersion
                        Manifest = Some manifest
                        BytesWritten = binary.LongLength
                        DownloadedBlockCount = manifest.Blocks.Count
                        UsedManifestDownload = true
                    }

                Task.FromResult(Ok(GraceReturnValue.Create result request.CorrelationId))

            let files =
                [|
                    objectStorageDownloadFileFromLocal root.Files[0]
                    objectStorageDownloadFileFromFileVersion version
                |]

            let fill =
                downloadFilesFromObjectStorageWithClients
                    downloadManifest
                    downloadWhole
                    (Grace.Shared.Parameters.Storage.GetDownloadUriParameters())
                    files
                    correlationId

            match fill.GetAwaiter().GetResult() with
            | Error error -> Assert.Fail error
            | Ok() -> ()

            Assert.That(File.ReadAllBytes wholePath, Is.EqualTo whole)
            Assert.That(File.ReadAllBytes child.Files[0].FullObjectPath, Is.EqualTo binary)

            let branch =
                { BranchDto.Default with BranchId = configuration.BranchId; BranchName = configuration.BranchName; RepositoryId = configuration.RepositoryId }

            let selected = { ReferenceDto.Default with ReferenceId = ReferenceId.NewGuid(); DirectoryId = root.DirectoryVersionId }

            withSaveSwitchLoopback branch branch selected [| root; child |] Array.empty Array.empty whole ignore (fun uri requests _ _ ->
                configuration.ServerUri <- uri
                saveConfigFile (Path.Combine(configuration.ConfigurationDirectory, Constants.GraceConfigFileName)) configuration

                let start =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        WorkingDirectory = configuration.RootDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                TestUserDirectory.addTo start
                start.Environment[Constants.EnvironmentVariables.GraceServerUri] <- uri
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "grace.dll"))

                for arg in
                    withIds
                        [|
                            "branch"
                            "switch"
                            "--blake3-hash"
                            string root.Blake3Hash
                            "--output"
                            "Json"
                        |] do
                    start.ArgumentList.Add(arg)

                use processHandle = Diagnostics.Process.Start(start)
                let stdout = processHandle.StandardOutput.ReadToEndAsync()
                let stderr = processHandle.StandardError.ReadToEndAsync()

                if not (processHandle.WaitForExit(60000)) then
                    processHandle.Kill(true)
                    Assert.Fail("Switch timed out.")

                Assert.That(processHandle.ExitCode, Is.Zero, stdout.Result + stderr.Result)
                Assert.That(requests, Does.Contain "POST /branch/GetVersion HTTP/1.1")

                for line in requests do
                    Assert.That(line, Does.Not.Contain("/storage/").IgnoreCase)
                    Assert.That(line, Does.Not.Contain("/fixture-container/").IgnoreCase)

                Assert.That(File.ReadAllBytes tracked, Is.EqualTo whole)
                Assert.That(File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "added", "data.bin")), Is.EqualTo binary)))

    /// A missing hash must stop before a recursive read or any local or remote change.
    [<TestCase("--sha256-hash", "Normal")>]
    [<TestCase("--sha256-hash", "Json")>]
    [<TestCase("--blake3-hash", "Normal")>]
    [<TestCase("--blake3-hash", "Json")>]
    let ``Hash switch reports a missing version without changing the working tree`` (selector: string, format: string) =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            let bytes = [| 1uy; 2uy; 3uy |]
            let status, root = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" bytes
            let path = Path.Combine(configuration.RootDirectory, "tracked.bin")
            File.WriteAllBytes(path, bytes)

            LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status
            |> fun work -> work.GetAwaiter().GetResult() |> ignore

            let revision () = (LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile).GetAwaiter().GetResult()
            let before = revision ()

            let branch =
                { BranchDto.Default with
                    BranchId = configuration.BranchId
                    BranchName = BranchName configuration.BranchName
                    RepositoryId = configuration.RepositoryId
                }

            withSaveSwitchLoopback branch branch ReferenceDto.Default Array.empty Array.empty Array.empty Array.empty ignore (fun uri requests _ _ ->
                configuration.ServerUri <- uri
                saveConfigFile (Path.Combine(configuration.ConfigurationDirectory, Constants.GraceConfigFileName)) configuration

                let start =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        WorkingDirectory = configuration.RootDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                TestUserDirectory.addTo start
                start.Environment[Constants.EnvironmentVariables.GraceServerUri] <- uri
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "grace.dll"))

                for arg in withIds [| "branch"; "switch"; selector; String.replicate 64 "a"; "--output"; format |] do
                    start.ArgumentList.Add(arg)

                use child = Diagnostics.Process.Start(start)
                let stdout = child.StandardOutput.ReadToEndAsync()
                let stderr = child.StandardError.ReadToEndAsync()

                if not (child.WaitForExit(30000)) then
                    child.Kill(true)
                    Assert.Fail("Branch switch timed out.")

                let output = stdout.Result
                Assert.That(child.ExitCode, Is.EqualTo(if OperatingSystem.IsWindows() then -1 else 255), output + stderr.Result)

                requests
                |> Seq.filter ((<>) oidcDiscoveryRequest)
                |> Seq.toList
                |> should equal [ "POST /branch/Get HTTP/1.1"; "POST /branch/GetVersion HTTP/1.1" ]

                File.ReadAllBytes(path) |> should equal bytes
                revision () |> should equal before
                let after = (LocalStateDb.readStatusSnapshot configuration.GraceStatusFile).GetAwaiter().GetResult()
                after.RootDirectoryId |> should equal root.DirectoryVersionId

                let expected = "Branch switch could not resolve a visible reference for file downloads from the selected directory version."

                if format = "Json" then
                    use json = JsonDocument.Parse(output)
                    Assert.That(json.RootElement.GetProperty("Error").GetString(), Is.EqualTo expected)
                    Assert.That(json.RootElement.GetProperty("CorrelationId").GetString(), Is.EqualTo correlationId)
                else
                    let plain = System.Text.RegularExpressions.Regex.Replace(output, @"\x1b\[[0-9;]*m", String.Empty)
                    Assert.That(System.Text.RegularExpressions.Regex.Replace(plain, @"\s+", " "), Does.Contain expected)

                Assert.That(output + stderr.Result, Does.Not.Contain("Stack trace"))))

    /// A valid destination needs uncached bytes. Switch must name the unsupported provider before transferring or applying anything.
    [<TestCase("Unknown")>]
    [<TestCase("AWSS3")>]
    [<TestCase("GoogleCloudStorage")>]
    let SwitchRefusesUnsupportedDownload (provider: string) =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()

            configuration.ObjectStorageProvider <-
                match provider with
                | "AWSS3" -> ObjectStorageProvider.AWSS3
                | "GoogleCloudStorage" -> ObjectStorageProvider.GoogleCloudStorage
                | _ -> ObjectStorageProvider.Unknown

            let original = [| 1uy; 2uy; 3uy |]
            let requested = [| 7uy; 8uy; 9uy |]
            let status, root = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" original
            let _, destination = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" requested
            let path = Path.Combine(configuration.RootDirectory, "tracked.bin")
            File.WriteAllBytes(path, original)

            (LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status).GetAwaiter().GetResult()
            |> ignore

            /// Compare all working files, excluding the CLI's private database and logs.
            let workingFiles () =
                Directory.GetFiles(configuration.RootDirectory, "*", SearchOption.AllDirectories)
                |> Array.map (fun file -> Path.GetRelativePath(configuration.RootDirectory, file))
                |> Array.filter (fun file ->
                    not (file.StartsWith(Constants.GraceConfigDirectory + string Path.DirectorySeparatorChar, StringComparison.Ordinal)))

            /// A missing object directory and an empty one both contain no cached files.
            let cachedFiles () =
                if Directory.Exists configuration.ObjectDirectory then
                    Directory.GetFiles(configuration.ObjectDirectory, "*", SearchOption.AllDirectories)
                else
                    Array.empty

            let branch =
                { BranchDto.Default with BranchId = configuration.BranchId; BranchName = configuration.BranchName; RepositoryId = configuration.RepositoryId }

            let selected = { ReferenceDto.Default with ReferenceId = ReferenceId.NewGuid(); DirectoryId = destination.DirectoryVersionId }

            withSaveSwitchLoopback branch branch selected [| destination |] Array.empty Array.empty requested ignore (fun uri requests _ _ ->
                configuration.ServerUri <- uri
                let configPath = Path.Combine(configuration.ConfigurationDirectory, Constants.GraceConfigFileName)
                saveConfigFile configPath configuration
                let configBytes = File.ReadAllBytes configPath
                /// Read the saved revision without updating the database.
                let revision () = (LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile).GetAwaiter().GetResult()
                let before = revision ()
                Assert.That(cachedFiles (), Is.Empty)
                Assert.That(workingFiles (), Is.EqualTo [| "tracked.bin" |])

                let start =
                    Diagnostics.ProcessStartInfo(
                        "dotnet",
                        WorkingDirectory = configuration.RootDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                TestUserDirectory.addTo start
                start.Environment[Constants.EnvironmentVariables.GraceServerUri] <- uri
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "grace.dll"))

                for arg in
                    withIds
                        [|
                            "branch"
                            "switch"
                            "--blake3-hash"
                            string destination.Blake3Hash
                            "--output"
                            "Json"
                        |] do
                    start.ArgumentList.Add(arg)

                use child = Diagnostics.Process.Start(start)
                let stdout = child.StandardOutput.ReadToEndAsync()
                let stderr = child.StandardError.ReadToEndAsync()

                if not (child.WaitForExit(60000)) then
                    child.Kill(true)
                    Assert.Fail("Switch timed out.")

                Assert.That(child.ExitCode, Is.Not.Zero, stdout.Result + stderr.Result)
                use json = JsonDocument.Parse(stdout.Result)
                let error = json.RootElement.GetProperty("Error").GetString()
                Assert.That(error, Does.Contain $"Grace cannot transfer files with object storage provider {provider}.")
                Assert.That(error, Does.Contain "tracked.bin")
                Assert.That(requests, Does.Contain "POST /directory/GetDirectoryVersionsRecursive HTTP/1.1")

                let metadata =
                    [
                        oidcDiscoveryRequest
                        "POST /branch/Get HTTP/1.1"
                        "POST /branch/GetVersion HTTP/1.1"
                        "POST /directory/GetDirectoryVersionsRecursive HTTP/1.1"
                        "POST /libraries/catalog/get HTTP/1.1"
                    ]

                for line in requests do
                    Assert.That(metadata, Does.Contain line)

                Assert.That(workingFiles (), Is.EqualTo [| "tracked.bin" |])
                Assert.That(File.ReadAllBytes path, Is.EqualTo original)
                Assert.That(cachedFiles (), Is.Empty)
                Assert.That(File.ReadAllBytes configPath, Is.EqualTo configBytes)
                Assert.That(revision (), Is.EqualTo before)
                let after = (LocalStateDb.readStatusSnapshot configuration.GraceStatusFile).GetAwaiter().GetResult()
                Assert.That(after.RootDirectoryId, Is.EqualTo root.DirectoryVersionId)
                Assert.That(after.RootDirectoryBlake3Hash, Is.EqualTo root.Blake3Hash)

                TestContext.Out.WriteLine(
                    $"{provider}: exit {child.ExitCode}, metadata requests {requests.Count}, transfers 0, working files and status unchanged."
                )))

    /// Proves a hash switch replaces changed directories, keeps unchanged ones, adds new ones, and removes the rest,
    /// and that normal output does not list each directory it processed.
    [<TestCase("--sha256-hash")>]
    [<TestCase("--blake3-hash")>]
    let ``Hash switch command applies changed added and removed directories without verbose lines`` (selector: string) =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
            let oldBytes = [| 1uy; 2uy; 3uy |]
            let targetBytes = [| 7uy; 8uy; 9uy |]

            let directory path children bytes =
                let file = if path = Constants.RootDirectoryPath then "file.bin" else $"{path}/file.bin"
                switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) path children file bytes

            let kept = directory "kept" Array.empty oldBytes
            let changed = directory "changed" Array.empty oldBytes
            let removed = directory "removed" Array.empty oldBytes
            let initialRoot = directory Constants.RootDirectoryPath [| changed; kept; removed |] oldBytes

            let changedTarget = directory "changed" Array.empty targetBytes
            let addedChild = directory "added/child" Array.empty targetBytes
            let added = directory "added" [| addedChild |] targetBytes
            let targetRoot = directory Constants.RootDirectoryPath [| added; changedTarget; kept |] oldBytes

            let initialDirectories = [ initialRoot; kept; changed; removed ]

            let targetDirectories = [| targetRoot; kept; changedTarget; added; addedChild |]

            let initialIndex = GraceIndex()

            for directory in initialDirectories do
                initialIndex[directory.DirectoryVersionId] <- directory

            let initialStatus =
                { GraceStatus.Default with
                    Index = initialIndex
                    RootDirectoryId = initialRoot.DirectoryVersionId
                    RootDirectorySha256Hash = initialRoot.Sha256Hash
                    RootDirectoryBlake3Hash = initialRoot.Blake3Hash
                }

            let onDisk relativePath = Path.Combine(configuration.RootDirectory, relativePath)

            try
                for file in initialDirectories |> Seq.collect (fun directory -> directory.Files) do
                    let cachePath = Services.getLocalObjectCachePathForFileVersion file.ToFileVersion

                    for path in [ onDisk file.RelativePath; cachePath ] do
                        Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore

                        File.WriteAllBytes(path, oldBytes)

                LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile initialStatus
                |> fun task -> task.GetAwaiter().GetResult() |> ignore

                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                let currentBranch =
                    { BranchDto.Default with
                        BranchId = configuration.BranchId
                        BranchName = BranchName configuration.BranchName
                        RepositoryId = configuration.RepositoryId
                    }

                let selected = { ReferenceDto.Default with ReferenceId = ReferenceId.NewGuid(); DirectoryId = targetRoot.DirectoryVersionId }

                let hash =
                    if selector = "--sha256-hash" then
                        string targetRoot.Sha256Hash
                    else
                        string targetRoot.Blake3Hash

                withSaveSwitchLoopback
                    currentBranch
                    currentBranch
                    selected
                    targetDirectories
                    Array.empty
                    Array.empty<byte>
                    targetBytes
                    (fun () -> ())
                    (fun serverUri requests _ bodies ->
                        configuration.ServerUri <- serverUri
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, serverUri)

                        let exitCode, output =
                            captureOutput (fun () ->
                                (new Branch.Switch())
                                    .InvokeAsync(parse [| "branch"; "switch"; selector; hash |], CancellationToken.None)
                                    .GetAwaiter()
                                    .GetResult())

                        if exitCode <> 0 then
                            Assert.Fail($"{output}{Environment.NewLine}{String.Join(Environment.NewLine, requests)}")

                        requests
                        |> Seq.exists (fun line -> line.Contains("/branch/GetReferences "))
                        |> should equal false

                        let downloads =
                            Seq.zip requests bodies
                            |> Seq.filter (fun (line, _) -> line.Contains("/storage/getDownloadUri "))
                            |> Seq.toArray

                        Assert.That(downloads, Is.Not.Empty)

                        for _, body in downloads do
                            use request = System.Text.Json.JsonDocument.Parse(Encoding.UTF8.GetString(body))

                            Assert.That(request.RootElement.GetProperty("ReferenceId").GetGuid(), Is.EqualTo selected.ReferenceId)

                        File.ReadAllBytes(onDisk "kept/file.bin") |> should equal oldBytes

                        File.ReadAllBytes(onDisk "changed/file.bin") |> should equal targetBytes

                        File.ReadAllBytes(onDisk "added/child/file.bin") |> should equal targetBytes

                        Directory.Exists(onDisk "removed") |> should equal false

                        let committedStatus =
                            LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                            |> fun task -> task.GetAwaiter().GetResult()

                        committedStatus.RootDirectoryId |> should equal targetRoot.DirectoryVersionId

                        committedStatus.Index.Keys
                        |> Set.ofSeq
                        |> should
                            equal
                            (targetDirectories
                             |> Seq.map (fun directory -> directory.DirectoryVersionId)
                             |> Set.ofSeq)

                        output |> should not' (contain "Processing new DirectoryVersion"))
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri))

    /// Publish the clean tree Watch last observed for the Branch and saved configuration in effect now.
    let internal writeSwitchWatchSnapshot (status: GraceStatus) =
        let current = Current()

        let snapshot =
            { GraceWatchStatus.Default with
                UpdatedAt = getCurrentInstant ()
                RepositoryId = current.RepositoryId
                RepositoryName = current.RepositoryName
                BranchId = current.BranchId
                BranchName = current.BranchName
                ConfigurationVersionId = current.ConfigurationVersionId
                RootDirectory = current.RootDirectory
                RootDirectoryId = status.RootDirectoryId
                RootDirectorySha256Hash = status.RootDirectorySha256Hash
                RootDirectoryBlake3Hash = status.RootDirectoryBlake3Hash
                DirectoryIds = HashSet<DirectoryVersionId>(status.Index.Keys)
            }

        let path = Services.IpcFileName()

        Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore

        File.WriteAllText(path, serialize snapshot)

    /// A Branch-name switch must save ordinary edits without linking the previous status's Library subtree.
    [<Test>]
    let ``Save before Branch name switch drops stale Library entries and preserves local bytes`` () =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            let originalUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
            let original = [| 1uy |]
            let edit = [| 2uy; 3uy |]
            let incoming = [| 4uy |]
            let directory path children file = switchFixtureDirectoryVersion configuration (Guid.NewGuid()) path children file original

            let library = directory "library" Array.empty "library/local.txt"
            let root = directory Constants.RootDirectoryPath [| library |] "tracked.bin"
            let index = GraceIndex()
            index[root.DirectoryVersionId] <- root
            index[library.DirectoryVersionId] <- library

            let previous =
                { GraceStatus.Default with
                    Index = index
                    RootDirectoryId = root.DirectoryVersionId
                    RootDirectorySha256Hash = root.Sha256Hash
                    RootDirectoryBlake3Hash = root.Blake3Hash
                }

            let _, selected = switchFixtureStatus configuration (Guid.NewGuid()) "selected.bin" incoming

            let reference =
                { ReferenceDto.Default with
                    OwnerId = configuration.OwnerId
                    OrganizationId = configuration.OrganizationId
                    RepositoryId = configuration.RepositoryId
                    BranchId = Guid.NewGuid()
                    ReferenceId = targetReferenceId
                    DirectoryId = selected.DirectoryVersionId
                }

            let destination =
                { BranchDto.Default with
                    OwnerId = configuration.OwnerId
                    OrganizationId = configuration.OrganizationId
                    RepositoryId = configuration.RepositoryId
                    BranchId = reference.BranchId
                    BranchName = "selected"
                    LatestReference = reference
                }

            let source =
                { destination with
                    BranchId = configuration.BranchId
                    BranchName = configuration.BranchName
                    SaveEnabled = true
                    LatestReference = ReferenceDto.Default
                }

            let local = Path.Combine(configuration.RootDirectory, "library", "local.txt")
            let watch = Services.IpcFileName()

            try
                Directory.CreateDirectory(Path.GetDirectoryName local) |> ignore

                File.WriteAllText(local, "Library edit")
                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"), edit)
                let _, edited = switchFixtureStatus configuration (Guid.NewGuid()) "tracked.bin" edit
                let cache = Services.getLocalObjectCachePathForFileVersion edited.Files[0].ToFileVersion

                Directory.CreateDirectory(Path.GetDirectoryName cache) |> ignore

                File.WriteAllBytes(cache, edit)

                LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile previous
                |> fun task -> task.GetAwaiter().GetResult() |> ignore

                writeSwitchWatchSnapshot previous

                withSwitchLoopback
                    [| "library" |]
                    (fun read -> if read = 2 || read = 3 then source else destination)
                    reference
                    [| selected |]
                    Array.empty
                    edit
                    incoming
                    ignore
                    (fun uri requests _ bodies ->
                        use _catalog = Services.beginLibraryCatalog Services.readLibraryCatalog
                        configuration.ServerUri <- uri
                        configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, uri)

                        let args = parse [| "branch"; "switch"; "--to-branch-name"; "selected" |]

                        let code, output = captureOutput (fun () -> (new Branch.Switch()).InvokeAsync(args, CancellationToken.None).GetAwaiter().GetResult())

                        Assert.That(code, Is.Zero, output)

                        let body route =
                            let i = requests |> Seq.findIndex (fun request -> request = $"POST /{route} HTTP/1.1")

                            Encoding.UTF8.GetString(bodies[i])

                        let save = deserialize<Grace.Shared.Parameters.Branch.CreateReferenceParameters>(body "branch/Save")

                        let batch =
                            deserialize<Grace.Shared.Parameters.DirectoryVersion.SaveDirectoryVersionsParameters>(body "directory/SaveDirectoryVersions")

                        let saved =
                            batch.DirectoryVersions
                            |> Seq.find (fun version -> version.DirectoryVersionId = save.DirectoryVersionId)

                        saved.Directories |> should be Empty

                        saved.Files
                        |> Seq.map (fun file -> file.RelativePath)
                        |> Seq.toList
                        |> should equal [ "tracked.bin" ]

                        File.ReadAllText(local) |> should equal "Library edit"

                        File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "selected.bin"))
                        |> should equal incoming)
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalUri)
                File.Delete(watch))

    /// Check the actual Save destinations and Watch cursor through the command with cached content.
    [<TestCase("both", true, true)>]
    [<TestCase("source mismatch", false, true)>]
    [<TestCase("destination mismatch", true, false)>]
    [<TestCase("neither", false, false)>]
    [<TestCase("same Branch", true, true)>]
    [<TestCase("missing", true, true)>]
    [<TestCase("stale", true, true)>]
    [<TestCase("older cursor", true, true)>]
    [<TestCase("newer cursor", true, true)>]
    [<TestCase("expired Save", true, false)>]
    [<TestCase("arrival cursor equal", true, false)>]
    [<TestCase("arrival cursor older", true, false)>]
    [<TestCase("arrival cursor missing", true, false)>]
    [<TestCase("arrival cursor malformed", true, false)>]
    [<TestCase("wrong reply", true, true)>]
    [<TestCase("moved", true, false)>]
    [<TestCase("explicit", false, false)>]
    [<TestCase("edit", false, true)>]
    [<TestCase("Save", false, false)>]
    [<TestCase("Checkpoint", false, false)>]
    [<TestCase("protected Save", true, true)>]
    [<TestCase("protected Checkpoint", true, true)>]
    [<TestCase("unconfirmed Commit", false, false)>]
    [<TestCase("wrong evidence", false, false)>]
    [<TestCase("day old", false, false)>]
    [<TestCase("future", false, false)>]
    [<TestCase("Promotion", false, false)>]
    [<TestCase("Rebase", false, false)>]
    [<TestCase("deleted", false, false)>]
    [<TestCase("recompute", false, false)>]
    [<TestCase("sha", false, false)>]
    [<TestCase("directory", false, true)>]
    let ``Switch skips only protected latest References on each Branch`` (scenario: string, skipFirst: bool, skipSecond: bool) =
        withTempBranchSwitchRepo (fun () ->
            let config = Current()
            config.OwnerId <- ownerId
            config.OrganizationId <- organizationId
            saveConfigFile (Path.Combine(config.ConfigurationDirectory, Constants.GraceConfigFileName)) config
            let bytes = Encoding.UTF8.GetBytes("unchanged")
            let root = switchFixtureDirectoryVersion config (DirectoryVersionId.NewGuid()) Constants.RootDirectoryPath Array.empty "tracked.bin" bytes
            let created = Instant.FromUtc(2025, 1, 1, 0, 0)
            let edited = Encoding.UTF8.GetBytes("edited on the first Branch")
            let explicitSelection = scenario = "explicit"
            let needsResolution = List.contains scenario [ "missing"; "stale"; "older cursor"; "wrong reply" ]
            let wrongReply = scenario = "wrong reply"
            let rejectedCursor = scenario.StartsWith("arrival cursor", StringComparison.Ordinal)
            let expired = scenario = "expired Save" || rejectedCursor

            let saveCursor =
                match scenario with
                | "arrival cursor equal" -> Some(ReferenceCursor.encode (created + Duration.FromDays(1)))
                | "arrival cursor older" -> Some(ReferenceCursor.encode created)
                | "arrival cursor missing" -> None
                | "arrival cursor malformed" -> Some "unrecognized"
                | _ -> Some(ReferenceCursor.encode (created + Duration.FromDays(2)))

            let otherBytes = Encoding.UTF8.GetBytes("content on the other Branch")

            let otherRoot =
                if expired || wrongReply || scenario = "missing" || scenario = "stale" then
                    let directory =
                        switchFixtureDirectoryVersion config (DirectoryVersionId.NewGuid()) Constants.RootDirectoryPath Array.empty "tracked.bin" otherBytes

                    let path = getLocalObjectCachePathForFileVersion directory.Files[0].ToFileVersion
                    Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore
                    File.WriteAllBytes(path, otherBytes)
                    directory
                else
                    root

            let index = GraceIndex()
            index[root.DirectoryVersionId] <- root

            let status =
                { GraceStatus.Default with
                    Index = index
                    RootDirectoryId = root.DirectoryVersionId
                    RootDirectorySha256Hash = root.Sha256Hash
                    RootDirectoryBlake3Hash = root.Blake3Hash
                }

            for path in
                [
                    Path.Combine(config.RootDirectory, "tracked.bin")
                    getLocalObjectCachePathForFileVersion root.Files[0].ToFileVersion
                ] do
                Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore
                File.WriteAllBytes(path, bytes)

            LocalStateDb.replaceStatusSnapshot config.GraceStatusFile status
            |> fun work -> work.GetAwaiter().GetResult() |> ignore

            /// Give the two Branches independent history, even when their trees are identical.
            let initialize id name mismatched =
                let boundary =
                    { ReferenceMaterializationBoundaryDto.Default with
                        RepositoryId = repositoryId
                        BranchId = id
                        DirectoryId = root.DirectoryVersionId
                        Sha256Hash = root.Sha256Hash
                        Blake3Hash = root.Blake3Hash
                        EventCursor = ReferenceCursor.encode created
                    }

                let other = id <> config.BranchId

                if not (other && (scenario = "missing" || wrongReply)) then
                    LocalStateDb.establishRemoteReferenceBoundaryIfAbsent config.GraceStatusFile status boundary CancellationToken.None
                    |> fun work -> work.GetAwaiter().GetResult() |> ignore

                    if other && (needsResolution || scenario = "newer cursor" || expired) then
                        let prior =
                            { boundary with
                                DirectoryId =
                                    if scenario = "stale" then
                                        DirectoryVersionId.NewGuid()
                                    else
                                        root.DirectoryVersionId
                                EventCursor =
                                    ReferenceCursor.encode (
                                        created
                                        + Duration.FromDays(if scenario = "newer cursor" || expired then 1 else -1)
                                    )
                            }

                        LocalStateDb.advanceRemoteReferenceBoundaryCursor config.GraceStatusFile boundary prior CancellationToken.None
                        |> fun work -> work.GetAwaiter().GetResult() |> ignore

                let recorded = if other then otherRoot else root

                let reference =
                    { ReferenceDto.Default with
                        OwnerId = ownerId
                        OrganizationId = organizationId
                        RepositoryId = repositoryId
                        BranchId = id
                        ReferenceId = ReferenceId.NewGuid()
                        DirectoryId =
                            if scenario = "directory" && not other then
                                DirectoryVersionId.NewGuid()
                            else
                                recorded.DirectoryVersionId
                        Sha256Hash =
                            if scenario = "sha" then
                                Sha256Hash(String.replicate 64 "b")
                            else
                                recorded.Sha256Hash
                        Blake3Hash = if mismatched then Blake3Hash(String.replicate 64 "a") else recorded.Blake3Hash
                        ReferenceType =
                            match scenario with
                            | "protected Save"
                            | "wrong evidence"
                            | "day old"
                            | "future"
                            | "Save" -> ReferenceType.Save
                            | "protected Checkpoint"
                            | "Checkpoint" -> ReferenceType.Checkpoint
                            | "Promotion" -> ReferenceType.Promotion
                            | "Rebase" -> ReferenceType.Rebase
                            | _ -> ReferenceType.Commit
                        DeletedAt = if scenario = "deleted" then Some created else None
                        CreatedAt = created
                    }

                { BranchDto.Default with
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    BranchId = id
                    BranchName = name
                    SaveEnabled = true
                    ShouldRecomputeLatestReferences = scenario = "recompute"
                    LatestReference = reference
                }

            let first = initialize config.BranchId config.BranchName (scenario = "source mismatch" || scenario = "neither")

            let second =
                if scenario = "same Branch" then
                    first
                else
                    initialize (BranchId.NewGuid()) "other" (scenario = "destination mismatch" || scenario = "neither")

            if scenario = "edit" then
                File.WriteAllBytes(Path.Combine(config.RootDirectory, "tracked.bin"), edited)
                let _, editedRoot = switchFixtureStatus config (DirectoryVersionId.NewGuid()) "tracked.bin" edited
                File.WriteAllBytes(getLocalObjectCachePathForFileVersion editedRoot.Files[0].ToFileVersion, edited)

            let variable = Constants.EnvironmentVariables.GraceServerUri
            let original = Environment.GetEnvironmentVariable(variable)

            try
                for source, destination, skipBefore, skipAfter in
                    [
                        first, second, skipFirst, skipSecond
                        if
                            not expired
                            && not (List.contains scenario [ "edit"; "moved"; "directory"; "wrong reply"; "same Branch" ])
                        then
                            second, first, skipSecond, skipFirst
                    ] do
                    let branchAtRead read =
                        let position = if explicitSelection then read + 1 else read

                        if position = 2 || position = 3 then
                            source
                        elif position = 4 && scenario = "moved" then
                            { destination with LatestReference = { destination.LatestReference with ReferenceId = ReferenceId.NewGuid() } }
                        else
                            destination

                    let resolve = needsResolution && destination.BranchId = second.BranchId
                    let selected = if destination.BranchId = second.BranchId then otherRoot else root

                    let before =
                        LocalStateDb.readStatusSnapshot config.GraceStatusFile
                        |> fun work -> work.GetAwaiter().GetResult()

                    let reply =
                        { ReferenceMaterializationBoundaryDto.Default with
                            RepositoryId = repositoryId
                            BranchId = if wrongReply then source.BranchId else destination.BranchId
                            DirectoryId = selected.DirectoryVersionId
                            Sha256Hash = selected.Sha256Hash
                            Blake3Hash = selected.Blake3Hash
                            EventCursor = ReferenceCursor.encode created
                        }

                    let expectedRoot = if wrongReply then root else selected

                    withSwitchResponses
                        Array.empty
                        scenario
                        saveCursor
                        (Some reply)
                        (fun _ -> 200, bytes)
                        branchAtRead
                        destination.LatestReference
                        [| selected |]
                        Array.empty
                        edited
                        bytes.Length
                        ignore
                        (fun uri requests _ bodies ->
                            Current().ServerUri <- uri
                            Current().ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                            // A refused Switch leaves the saved configuration untouched. Watch must see the same loopback settings.
                            saveConfigFile (Path.Combine(config.ConfigurationDirectory, Constants.GraceConfigFileName)) (Current())
                            writeSwitchWatchSnapshot before
                            Environment.SetEnvironmentVariable(variable, uri)

                            let selector, value =
                                if explicitSelection then
                                    "--reference-id", string destination.LatestReference.ReferenceId
                                else
                                    "--to-branch-name", destination.BranchName

                            let code, output =
                                captureOutput (fun () ->
                                    use _catalog = Services.beginLibraryCatalog Services.readLibraryCatalog

                                    (new Branch.Switch())
                                        .InvokeAsync(parse [| "branch"; "switch"; selector; value |], CancellationToken.None)
                                        .GetAwaiter()
                                        .GetResult())

                            if wrongReply || rejectedCursor then
                                Assert.That(code, Is.Not.Zero, output)
                            else
                                Assert.That(code, Is.Zero, output)

                            let saves =
                                requests
                                |> Seq.indexed
                                |> Seq.choose (fun (i, line) ->
                                    if line.Contains("/branch/Save ") then
                                        let saved = deserialize<CreateReferenceParameters>(Encoding.UTF8.GetString bodies[i])

                                        if scenario = "edit" then
                                            saved.DirectoryVersionId |> should not' (equal root.DirectoryVersionId)
                                            saved.Sha256Hash |> should not' (equal root.Sha256Hash)
                                            Assert.That(i, Is.LessThan(requests |> Seq.findIndex (fun r -> r.Contains("/branch/GetReference "))))

                                        Some saved.BranchId
                                    else
                                        None)
                                |> Seq.toList

                            let expected =
                                [
                                    if not skipBefore then
                                        string source.BranchId
                                    if not skipAfter then
                                        string destination.BranchId
                                ]

                            saves |> should equal expected

                            let protectionRequests =
                                requests
                                |> Seq.indexed
                                |> Seq.choose (fun (i, line) ->
                                    if line.Contains("/branch/Get ") then
                                        let request = deserialize<GetBranchParameters>(Encoding.UTF8.GetString bodies[i])
                                        if request.IncludeSwitchSaveProtection then Some request.BranchId else None
                                    else
                                        None)
                                |> Seq.toList

                            protectionRequests
                            |> should
                                equal
                                (if explicitSelection then
                                     []
                                 else
                                     [ string source.BranchId; string destination.BranchId ])

                            let resolutions =
                                requests
                                |> Seq.filter (fun line -> line.Contains("/branch/ResolveReferenceEventBoundary "))
                                |> Seq.length

                            resolutions |> should equal (if resolve then 1 else 0)

                            if scenario <> "edit" && not wrongReply then
                                requests
                                |> Seq.filter ((<>) oidcDiscoveryRequest)
                                |> Seq.length
                                |> should equal ((if explicitSelection then 7 else 8) + expected.Length + resolutions)

                            Current().BranchId
                            |> should equal (if wrongReply then source.BranchId else destination.BranchId)

                            let installed =
                                LocalStateDb.readStatusSnapshot config.GraceStatusFile
                                |> fun work -> work.GetAwaiter().GetResult()

                            installed.RootDirectoryId |> should equal expectedRoot.DirectoryVersionId

                            File.ReadAllBytes(Path.Combine(config.RootDirectory, "tracked.bin"))
                            |> should
                                equal
                                (if expectedRoot.DirectoryVersionId = root.DirectoryVersionId then
                                     bytes
                                 else
                                     otherBytes)

                            let actual =
                                LocalStateDb.readRemoteReferenceBoundary config.GraceStatusFile repositoryId destination.BranchId
                                |> fun work -> work.GetAwaiter().GetResult()

                            if rejectedCursor then
                                // The files have switched, but the server has not supplied a safe position for replay.
                                actual.Value.DirectoryId |> should equal root.DirectoryVersionId
                                actual.Value.Sha256Hash |> should equal root.Sha256Hash
                                actual.Value.Blake3Hash |> should equal root.Blake3Hash

                                actual.Value.EventCursor
                                |> should equal (ReferenceCursor.encode (created + Duration.FromDays(1)))
                            elif wrongReply then
                                Assert.That(actual.IsNone, Is.True)
                            else
                                let expectedCursor =
                                    if expired then
                                        created + Duration.FromDays(2)
                                    elif scenario = "newer cursor" && destination.BranchId = second.BranchId then
                                        created + Duration.FromDays(1)
                                    else
                                        created

                                actual.Value.EventCursor |> should equal (ReferenceCursor.encode expectedCursor)
                                actual.Value.DirectoryId |> should equal expectedRoot.DirectoryVersionId

                            File.Delete(Services.IpcFileName())

                            let doctorCode, report =
                                captureOutput (fun () ->
                                    TestUserDirectory.runMain
                                        [|
                                            "--output"
                                            "Json"
                                            "doctor"
                                            "--check"
                                            "state.db.integrity-check,working-tree.scan"
                                            "--select"
                                            "Checks"
                                        |])

                            Assert.That(doctorCode, Is.Zero, report)
                            use checks = JsonDocument.Parse(report)
                            checks.RootElement.GetArrayLength() |> should equal 2

                            for check in checks.RootElement.EnumerateArray() do
                                Assert.That(check.GetProperty("Status").GetString(), Is.EqualTo("Ok"), report))

                    try
                        let start () =
                            Watch.recoverInitializedLocalStateBeforeWatchRuntimeForTests CancellationToken.None
                            |> fun work -> work.GetAwaiter().GetResult()

                        if rejectedCursor then
                            let failure = Assert.Throws<InvalidOperationException>(fun () -> start () |> ignore)
                            failure.Message |> should contain "matching initialized remote-event boundary"
                        else
                            (start ()).RootDirectoryId |> should equal expectedRoot.DirectoryVersionId
                    finally
                        File.Delete(Services.IpcFileName())
                        Services.releaseGraceWatchLock ()
            finally
                Environment.SetEnvironmentVariable(variable, original))

    /// Checks both directions on disk and in SQLite. A switch that loses Save must protect edits just like a switch that started without Save.
    [<TestCase("--sha256-hash", false, false)>]
    [<TestCase("--blake3-hash", false, false)>]
    [<TestCase("--reference-id", false, false)>]
    [<TestCase("--to-branch-name", false, false)>]
    [<TestCase("--reference-id", true, false)>]
    [<TestCase("--to-branch-name", true, false)>]
    [<TestCase("--to-branch-name", false, true)>]
    [<TestCase("--to-branch-name", true, true)>]
    let ``Branch switch removes and restores nested directories the selected version does not have`` (selector: string, disableSave: bool, edited: bool) =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)

            /// Give each file distinct contents so restoring another file's bytes fails the check.
            let bytesFor (relativePath: string) = Encoding.UTF8.GetBytes(relativePath)

            let directory path children =
                let file = if path = Constants.RootDirectoryPath then "file.bin" else $"{path}/file.bin"
                switchFixtureDirectoryVersion configuration (DirectoryVersionId.NewGuid()) path children file (bytesFor file)

            let originalId, originalName = configuration.BranchId, configuration.BranchName
            let byName = selector = "--to-branch-name"
            let otherId, otherName = if byName then BranchId.NewGuid(), "smaller" else originalId, originalName
            let shared = directory "kept/shared" Array.empty
            let kept = directory "kept" [| shared |]
            let deepest = directory "a/b/c" Array.empty
            let middle = directory "a/b" [| deepest |]
            let top = directory "a" [| middle |]

            let nestedTree =
                [|
                    directory Constants.RootDirectoryPath [| top; kept |]
                    top
                    middle
                    deepest
                    kept
                    shared
                |]

            let smallerTree = [| directory Constants.RootDirectoryPath [| kept |]; kept; shared |]

            let initialIndex = GraceIndex()

            for directoryVersion in nestedTree do
                initialIndex[directoryVersion.DirectoryVersionId] <- directoryVersion

            let initialStatus =
                { GraceStatus.Default with
                    Index = initialIndex
                    RootDirectoryId = nestedTree[0].DirectoryVersionId
                    RootDirectorySha256Hash = nestedTree[0].Sha256Hash
                    RootDirectoryBlake3Hash = nestedTree[0].Blake3Hash
                }

            let onDisk relativePath = Path.Combine(configuration.RootDirectory, relativePath)

            let libraries = [| "kept/library"; "a/b/library" |]

            let libraryFiles = libraries |> Array.map (fun path -> onDisk (path + "/private.txt"))

            /// Switches to one tree with the selector under test, then checks the saved status and the shared file.
            let switchTo destinationId destinationName (tree: LocalDirectoryVersion array) =
                let sourceId = Current().BranchId

                let reference =
                    { ReferenceDto.Default with
                        ReferenceId = ReferenceId.NewGuid()
                        OwnerId = configuration.OwnerId
                        OrganizationId = configuration.OrganizationId
                        RepositoryId = configuration.RepositoryId
                        BranchId = destinationId
                        DirectoryId = tree[0].DirectoryVersionId
                    }

                let branch =
                    { BranchDto.Default with
                        OwnerId = configuration.OwnerId
                        OrganizationId = configuration.OrganizationId
                        RepositoryId = configuration.RepositoryId
                        BranchId = destinationId
                        BranchName = destinationName
                        LatestReference = reference
                    }

                // Name resolution reads the destination before the two current Branch reads.
                let firstCurrentRead = if byName then 2 else 1

                let branchAtRead read =
                    if read = firstCurrentRead || (disableSave && read = firstCurrentRead + 1) then
                        { BranchDto.Default with
                            OwnerId = configuration.OwnerId
                            OrganizationId = configuration.OrganizationId
                            RepositoryId = configuration.RepositoryId
                            BranchId = sourceId
                            BranchName = if sourceId = originalId then originalName else otherName
                            SaveEnabled = disableSave && read = firstCurrentRead
                        }
                    else
                        branch

                let selectorValue =
                    match selector with
                    | "--sha256-hash" -> $"{tree[0].Sha256Hash}"
                    | "--blake3-hash" -> $"{tree[0].Blake3Hash}"
                    | "--reference-id" -> $"{reference.ReferenceId}"
                    | _ -> $"{branch.BranchName}"

                withSwitchLoopback libraries branchAtRead reference tree Array.empty Array.empty Array.empty (fun () -> ()) (fun serverUri requests _ bodies ->
                    use _catalog = Services.beginLibraryCatalog Services.readLibraryCatalog
                    Current().ServerUri <- serverUri
                    Current().ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                    Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, serverUri)

                    let exitCode, output =
                        captureOutput (fun () ->
                            (new Branch.Switch())
                                .InvokeAsync(parse [| "branch"; "switch"; selector; selectorValue |], CancellationToken.None)
                                .GetAwaiter()
                                .GetResult())

                    if edited then
                        exitCode |> should not' (equal 0)
                        output |> should contain "a/b/c/file.bin"
                    elif exitCode <> 0 then
                        Assert.Fail($"{output}{Environment.NewLine}{String.Join(Environment.NewLine, requests)}")

                    /// Read the selector before later lookups use the resolved Branch or Reference.
                    let firstBody (route: string) =
                        let index = requests |> Seq.findIndex (fun line -> line.Contains(route))
                        Encoding.UTF8.GetString(bodies[index])

                    match selector with
                    | "--to-branch-name" ->
                        let request = firstBody "/branch/Get " |> deserialize<GetBranchParameters>
                        request.BranchName |> should equal destinationName
                        request.BranchId |> should equal String.Empty
                    | "--reference-id" ->
                        let request = firstBody "/branch/GetReference " |> deserialize<GetReferenceParameters>
                        request.ReferenceId |> should equal (string reference.ReferenceId)
                    | _ ->
                        let request = firstBody "/branch/GetVersion " |> deserialize<GetBranchVersionParameters>

                        request.Sha256Hash
                        |> should equal (if selector = "--sha256-hash" then tree[0].Sha256Hash else String.Empty)

                        request.Blake3Hash
                        |> should equal (if selector = "--blake3-hash" then tree[0].Blake3Hash else String.Empty)

                        request.ReferenceId |> should equal String.Empty

                    // Both selectors resolve to the same kind of Reference before GetVersion reads the tree.
                    if not edited && (byName || selector = "--reference-id") then
                        let request = firstBody "/branch/GetVersion " |> deserialize<GetBranchVersionParameters>
                        request.BranchId |> should equal (string destinationId)
                        request.ReferenceId |> should equal (string reference.ReferenceId)
                        request.Sha256Hash |> should equal String.Empty
                        request.Blake3Hash |> should equal String.Empty

                    if disableSave then
                        requests
                        |> Seq.filter (fun line -> line.Contains("/branch/Get "))
                        |> Seq.length
                        |> should equal (firstCurrentRead + 2)

                        requests
                        |> Seq.exists (fun line -> line.Contains("/branch/Save "))
                        |> should equal false

                        requests
                        |> Seq.exists (fun line -> line.Contains("/directory/GetDirectoryVersionsRecursive "))
                        |> should equal true)

                let expected = if edited then nestedTree else tree

                Current().BranchId |> should equal (if edited then sourceId else destinationId)

                let savedStatus =
                    LocalStateDb.readStatusSnapshot configuration.GraceStatusFile
                    |> fun task -> task.GetAwaiter().GetResult()

                savedStatus.RootDirectoryId |> should equal expected[0].DirectoryVersionId

                savedStatus.Index.Keys
                |> Set.ofSeq
                |> should
                    equal
                    (expected
                     |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)
                     |> Set.ofSeq)

                for path in [ "file.bin"; "kept/file.bin"; "kept/shared/file.bin" ] do
                    File.ReadAllBytes(onDisk path) |> should equal (bytesFor path)

                savedStatus

            let watchPath = Services.IpcFileName()

            try
                for file in nestedTree |> Seq.collect (fun directoryVersion -> directoryVersion.Files) do
                    for path in
                        [
                            onDisk file.RelativePath
                            Services.getLocalObjectCachePathForFileVersion file.ToFileVersion
                        ] do
                        Directory.CreateDirectory(Path.GetDirectoryName(path)) |> ignore

                        File.WriteAllBytes(path, bytesFor file.RelativePath)

                LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile initialStatus
                |> fun task -> task.GetAwaiter().GetResult() |> ignore

                // Save starts enabled, so Switch checks Watch before it can see the second Branch response.
                // Edit after the snapshot so the working-tree check must catch the change itself.
                if disableSave then
                    writeSwitchWatchSnapshot initialStatus

                let edit = [| 9uy; 8uy; 7uy |]

                if edited then
                    File.WriteAllBytes(onDisk "a/b/c/file.bin", edit)

                for file in libraryFiles do
                    Directory.CreateDirectory(Path.GetDirectoryName(file)) |> ignore

                    File.WriteAllText(file, "Library content")

                let smallerStatus = switchTo otherId otherName smallerTree

                for file in libraryFiles do
                    File.ReadAllText(file) |> should equal "Library content"

                if not edited then
                    File.Exists(onDisk "a/file.bin") |> should equal false

                    File.Exists(onDisk "a/b/file.bin") |> should equal false

                    Directory.Exists(onDisk "a/b/c") |> should equal false



                    if disableSave then
                        writeSwitchWatchSnapshot smallerStatus

                    switchTo originalId originalName nestedTree |> ignore

                    for file in libraryFiles do
                        File.ReadAllText(file) |> should equal "Library content"

                for path in [ "a/file.bin"; "a/b/file.bin"; "a/b/c/file.bin" ] do
                    File.ReadAllBytes(onDisk path)
                    |> should equal (if edited && path = "a/b/c/file.bin" then edit else bytesFor path)
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri)

                if disableSave then
                    File.Delete(watchPath))

    /// Proves a post-Save local-status drift aborts the public Reference command before it mutates the selected target.
    [<Test>]
    let ``Save Reference switch command rejects drift before target mutation`` () =
        withTempBranchSwitchRepo (fun () ->
            use _catalog = Services.beginLibraryCatalog Services.readLibraryCatalog
            let configuration = Current()
            let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)
            let initialBytes = [| 1uy; 2uy; 3uy |]
            let editedBytes = [| 4uy; 5uy; 6uy |]
            let targetBytes = [| 7uy; 8uy; 9uy |]
            let initialStatus, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "tracked.bin" initialBytes
            let driftStatus, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "drift.bin" [| 10uy; 11uy; 12uy |]
            let _, selectedRoot = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) "selected.bin" targetBytes

            let selectedBranch =
                { BranchDto.Default with BranchId = BranchId.NewGuid(); BranchName = BranchName "selected"; RepositoryId = configuration.RepositoryId }

            let selectedReference =
                { ReferenceDto.Default with
                    ReferenceId = targetReferenceId
                    BranchId = selectedBranch.BranchId
                    DirectoryId = selectedRoot.DirectoryVersionId
                }

            try
                File.WriteAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"), editedBytes)

                LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile initialStatus
                |> fun task -> task.GetAwaiter().GetResult() |> ignore

                let watchStatus =
                    {
                        UpdatedAt = getCurrentInstant ()
                        IsStartupClaim = false
                        RepositoryId = configuration.RepositoryId
                        RepositoryName = RepositoryName configuration.RepositoryName
                        BranchId = configuration.BranchId
                        BranchName = BranchName configuration.BranchName
                        ConfigurationVersionId = configuration.ConfigurationVersionId
                        RootDirectory = configuration.RootDirectory
                        HasPendingWatchWork = false
                        IsWorkingTreeClean = true
                        RootDirectoryId = initialStatus.RootDirectoryId
                        RootDirectorySha256Hash = initialStatus.RootDirectorySha256Hash
                        RootDirectoryBlake3Hash = initialStatus.RootDirectoryBlake3Hash
                        LastFileUploadInstant = Instant.MinValue
                        LastDirectoryVersionInstant = Instant.MinValue
                        DirectoryIds = HashSet<DirectoryVersionId>(initialStatus.Index.Keys)
                    }

                let watchStatusFile = Services.IpcFileName()

                Directory.CreateDirectory(Path.GetDirectoryName(watchStatusFile)) |> ignore

                File.WriteAllText(watchStatusFile, serialize watchStatus)
                configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage

                let editedSha256, editedBlake3 = switchFixtureHashes editedBytes

                let editedFile =
                    LocalFileVersion.CreateWithHashes
                        (RelativePath "tracked.bin")
                        editedSha256
                        editedBlake3
                        true
                        (int64 editedBytes.Length)
                        (getCurrentInstant ())
                        true
                        DateTime.UtcNow

                let editedCachePath = Services.getLocalObjectCachePathForFileVersion editedFile.ToFileVersion

                Directory.CreateDirectory(Path.GetDirectoryName(editedCachePath)) |> ignore

                File.WriteAllBytes(editedCachePath, editedBytes)

                withSaveSwitchLoopback
                    { BranchDto.Default with
                        BranchId = configuration.BranchId
                        BranchName = BranchName configuration.BranchName
                        RepositoryId = configuration.RepositoryId
                        SaveEnabled = true
                    }
                    selectedBranch
                    selectedReference
                    [| selectedRoot |]
                    Array.empty
                    editedBytes
                    targetBytes
                    (fun () ->
                        LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile driftStatus
                        |> fun task -> task.GetAwaiter().GetResult() |> ignore)
                    (fun serverUri requests _ bodies ->
                        configuration.ServerUri <- serverUri
                        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, serverUri)

                        let exitCode, output =
                            captureOutput (fun () ->
                                (new Branch.Switch())
                                    .InvokeAsync(parse [| "branch"; "switch"; "--reference-id"; targetReferenceId.ToString() |], CancellationToken.None)
                                    .GetAwaiter()
                                    .GetResult())

                        exitCode |> should not' (equal 0)

                        output
                        |> should contain "Local status changed while the selected Reference was being prepared."

                        File.Exists(Path.Combine(configuration.RootDirectory, "selected.bin"))
                        |> should equal false

                        File.ReadAllBytes(Path.Combine(configuration.RootDirectory, "tracked.bin"))
                        |> should equal editedBytes

                        Current().BranchId |> should equal configuration.BranchId

                        LocalStateDb.readPendingWorkingDirectoryUpdateFinalization configuration.GraceStatusFile
                        |> fun task -> task.GetAwaiter().GetResult()
                        |> should equal None

                        let operationEntries = saveSwitchOperationEntries requests bodies selectedRoot.DirectoryVersionId

                        let uploadIndex =
                            operationEntries
                            |> Array.find (fun (_, request) -> request = "PUT /fixture-container/save-object?sig=fake HTTP/1.1")
                            |> fst

                        let actualOperations = operationEntries |> Array.map snd |> Array.toList

                        if actualOperations <> saveSwitchOperationSequence then
                            Assert.Fail(
                                $"Expected operations:{Environment.NewLine}{String.concat Environment.NewLine saveSwitchOperationSequence}{Environment.NewLine}Actual operations:{Environment.NewLine}{String.concat Environment.NewLine actualOperations}"
                            )

                        bodies[uploadIndex] |> should equal editedBytes)
            finally
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri))

    /// Builds a trusted Watch IPC inspection snapshot for branch switch preflight tests.
    let private branchSwitchWatchStatus () : GraceWatchStatus =
        let current = Current()
        let rootDirectoryId = Guid.NewGuid()

        {
            UpdatedAt = getCurrentInstant ()
            IsStartupClaim = false
            RepositoryId = current.RepositoryId
            RepositoryName = RepositoryName current.RepositoryName
            BranchId = current.BranchId
            BranchName = BranchName current.BranchName
            ConfigurationVersionId = current.ConfigurationVersionId
            RootDirectory = current.RootDirectory
            HasPendingWatchWork = false
            IsWorkingTreeClean = true
            RootDirectoryId = rootDirectoryId
            RootDirectorySha256Hash = Sha256Hash "branch-switch-watch-root"
            RootDirectoryBlake3Hash = Blake3Hash "branch-switch-watch-root-blake3"
            LastFileUploadInstant = Instant.MinValue
            LastDirectoryVersionInstant = Instant.MinValue
            DirectoryIds = HashSet<DirectoryVersionId>([| rootDirectoryId |])
        }

    /// Wraps a status snapshot in the inspection shape consumed by branch switch preflight.
    let private branchSwitchWatchInspection persistedMode status =
        { Exists = true; Status = Some status; PersistedMode = persistedMode; SafetyFlags = status.SafetyFlags; ReadError = None; WatchIsRunning = true }

    /// Builds clean durable journal evidence for branch switch preflight tests.
    let private cleanPendingJournalSummary () : LocalStateDb.WatchJournalPendingWorkSummary =
        { DbPath = Current().GraceStatusFile; AppliedThroughSequence = 0L; PendingRowCount = 0L }

    /// Writes a Watch IPC status snapshot for branch switch preflight tests.
    let private writeBranchSwitchWatchStatus (fileName: string) status =
        Directory.CreateDirectory(Path.GetDirectoryName(fileName)) |> ignore

        File.WriteAllText(fileName, serialize status)

    /// Runs branch switch preflight with injected side effects and reports which effects occurred.
    let private runBranchSwitchPreflight markerExists inspection =
        let mutable inspected = false

        let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
            {
                UpdateMarkerExists = fun () -> markerExists
                InspectWatchStatus =
                    fun () ->
                        inspected <- true
                        Task.FromResult inspection
                ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
            }

        let result = (Branch.runBranchSwitchWatchCleanPreflight operations correlationId).GetAwaiter().GetResult()

        result, inspected

    /// Verifies that update marker names include repository and root identity before branch-name scoping.
    [<Test>]
    let ``branch switch update marker path is scoped by repository root and branch identity`` () =
        withTempBranchSwitchRepo (fun () ->
            let current = Current()
            let originalRepositoryName = current.RepositoryName
            let originalBranchName = current.BranchName
            let currentMarkerFile = Services.updateInProgressFileName ()
            let legacyBranchOnlyMarkerFile = Path.Combine(Path.GetTempPath(), "Grace", originalBranchName, Constants.UpdateInProgressFileName)
            let foreignRoot = Path.Combine(Path.GetTempPath(), $"grace-branch-switch-foreign-{Guid.NewGuid():N}")

            let foreignMarkerFile =
                Services.updateInProgressFileNameForIdentity (Guid.NewGuid()) originalRepositoryName foreignRoot (Guid.NewGuid()) originalBranchName

            try
                Directory.CreateDirectory(Path.GetDirectoryName(foreignMarkerFile)) |> ignore

                File.WriteAllText(foreignMarkerFile, "foreign repository marker")

                foreignMarkerFile |> should not' (equal currentMarkerFile)

                currentMarkerFile |> should not' (equal legacyBranchOnlyMarkerFile)

                File.Exists(foreignMarkerFile) |> should equal true

                File.Exists(currentMarkerFile) |> should equal false

                let result, inspected =
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ())
                    |> runBranchSwitchPreflight (File.Exists(currentMarkerFile))

                match result with
                | Ok _ -> ()
                | Error error -> Assert.Fail($"Expected unrelated repository marker to allow branch switch preflight, got: {error.Error}")

                inspected |> should equal true

                File.Exists(currentMarkerFile) |> should equal false

            finally
                if File.Exists(foreignMarkerFile) then
                    File.Delete(foreignMarkerFile)

                if Directory.Exists(foreignRoot) then
                    Directory.Delete(foreignRoot, true))

    /// Verifies that branch switch accepts matching IDs even when display names in Watch status are stale.
    [<Test>]
    let ``branch switch Watch preflight allows healthy clean status with stale display names`` () =
        withTempBranchSwitchRepo (fun () ->
            let status =
                { branchSwitchWatchStatus () with
                    RepositoryName = RepositoryName "stale-repository-display-name"
                    BranchName = BranchName "stale-branch-display-name"
                }

            let updateMarkerFile = Services.updateInProgressFileName ()

            let result, inspected =
                branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) status
                |> runBranchSwitchPreflight false

            match result with
            | Ok _ -> ()
            | Error error -> Assert.Fail($"Expected healthy Watch status to allow branch switch, got: {error.Error}")

            inspected |> should equal true

            File.Exists(updateMarkerFile) |> should equal false)

    /// Verifies that successful branch switch mutation creates the marker only after the second Watch-clean preflight.
    [<Test>]
    let ``branch switch working tree update creates marker after mutation boundary preflight`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"
            let mutable inspected = false
            let mutable inspectionCount = 0
            let mutable markerSeenByPostMarkerInspection = false
            let mutable operationRan = false
            let mutable markerSeenByOperation = false
            let mutationFile = Path.Combine(Current().RootDirectory, "grace-owned-mutation.txt")

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true
                            inspectionCount <- inspectionCount + 1

                            if inspectionCount = 1 then
                                File.Exists(updateMarkerFile) |> should equal false
                            else
                                markerSeenByPostMarkerInspection <- File.Exists(updateMarkerFile)

                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let result =
                (Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                    task {
                        operationRan <- true
                        markerSeenByOperation <- File.Exists(updateMarkerFile)
                        File.WriteAllText(mutationFile, "Grace-owned branch switch write")
                    }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Ok _ -> ()
            | Error error -> Assert.Fail($"Expected mutation-boundary preflight to allow branch switch, got: {error.Error}")

            inspected |> should equal true
            inspectionCount |> should equal 2

            markerSeenByPostMarkerInspection |> should equal true

            operationRan |> should equal true
            markerSeenByOperation |> should equal true

            File.Exists(mutationFile) |> should equal true

            File.Exists(updateMarkerFile) |> should equal false)

    /// Verifies that durable rows appended after clean preflight still block mutation once the update marker exists.
    [<Test>]
    let ``branch switch working tree update rechecks durable rows after marker creation`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"
            let mutationFile = Path.Combine(Current().RootDirectory, "must-not-be-written-after-marker.txt")
            let mutable inspected = false
            let mutable inspectionCount = 0
            let mutable journalReadCount = 0
            let mutable markerSeenByPostMarkerJournalRead = false
            let mutable markerSeenByPostMarkerInspection = false
            let mutable operationRan = false

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true
                            inspectionCount <- inspectionCount + 1

                            if inspectionCount = 1 then
                                File.Exists(updateMarkerFile) |> should equal false
                            else
                                markerSeenByPostMarkerInspection <- File.Exists(updateMarkerFile)

                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary =
                        fun () ->
                            journalReadCount <- journalReadCount + 1

                            if journalReadCount = 1 then
                                Task.FromResult(cleanPendingJournalSummary ())
                            else
                                markerSeenByPostMarkerJournalRead <- File.Exists(updateMarkerFile)

                                Task.FromResult(
                                    { DbPath = Current().GraceStatusFile; AppliedThroughSequence = 7L; PendingRowCount = 1L }
                                    : LocalStateDb.WatchJournalPendingWorkSummary
                                )
                }

            let result =
                (Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                    task {
                        operationRan <- true
                        File.WriteAllText(mutationFile, "must not be written")
                    }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Error error ->
                error.Error |> should contain "Branch switch refused before mutation"

                error.Error |> should contain "after update marker creation"

                error.Error |> should contain "unresolved durable journal rows"
            | Ok _ -> Assert.Fail("Expected post-marker durable journal evidence to refuse branch switch.")

            inspected |> should equal true
            inspectionCount |> should equal 2

            markerSeenByPostMarkerInspection |> should equal true

            journalReadCount |> should equal 2

            markerSeenByPostMarkerJournalRead |> should equal true

            operationRan |> should equal false

            File.Exists(mutationFile) |> should equal false

            File.Exists(updateMarkerFile) |> should equal false)

    /// Verifies a local Watch queue or dirty IPC state that appears after the first preflight blocks mutation under this invocation's marker.
    [<Test>]
    let ``branch switch working tree update rechecks full Watch status after owned marker creation`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"
            let mutationFile = Path.Combine(Current().RootDirectory, "must-not-be-written-after-dirty-ipc.txt")
            let mutable inspectionCount = 0
            let mutable markerSeenByPostMarkerInspection = false
            let mutable operationRan = false
            let dirtyStatus = { branchSwitchWatchStatus () with HasPendingWatchWork = true; IsWorkingTreeClean = false }

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspectionCount <- inspectionCount + 1

                            if inspectionCount = 2 then
                                markerSeenByPostMarkerInspection <- File.Exists(updateMarkerFile)
                                Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) dirtyStatus)
                            else
                                Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let result =
                (Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                    task {
                        operationRan <- true
                        File.WriteAllText(mutationFile, "must not be written")
                    }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Error error -> error.Error |> should contain "dirty working tree"
            | Ok _ -> Assert.Fail("Expected post-marker dirty Watch status to refuse branch switch.")

            inspectionCount |> should equal 2

            markerSeenByPostMarkerInspection |> should equal true

            operationRan |> should equal false
            File.Exists(mutationFile) |> should equal false

            File.Exists(updateMarkerFile) |> should equal false)

    /// Verifies a marker replaced by another Grace command after creation is rejected before the second Watch-clean inspection.
    [<Test>]
    let ``branch switch working tree update refuses foreign marker after owned marker creation`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"
            let mutable markerChecks = 0
            let mutable inspected = false
            let mutable operationRan = false

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists =
                        fun () ->
                            markerChecks <- markerChecks + 1

                            if markerChecks = 2 then
                                File.WriteAllText(updateMarkerFile, "foreign Grace update marker")

                            File.Exists(updateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true
                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let result =
                (Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                    task { operationRan <- true }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Error error -> error.Error |> should contain "update marker already exists"
            | Ok _ -> Assert.Fail("Expected replaced foreign marker to refuse branch switch.")

            markerChecks |> should equal 2
            inspected |> should equal true
            operationRan |> should equal false

            File.ReadAllText(updateMarkerFile) |> should equal "foreign Grace update marker"

            File.Delete(updateMarkerFile))

    /// Verifies that the switch workflow lease serializes precomputation without creating the Watch suppression marker.
    [<Test>]
    let ``branch switch workflow lease serializes before precompute without update marker`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let switchLeaseFile = Branch.branchSwitchWorkflowLeaseFileName updateMarkerFile
            let mutable inspectionCount = 0
            let mutable workflowRan = false
            let mutable leaseSeenByWorkflow = false
            let mutable markerSeenByWorkflow = false

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspectionCount <- inspectionCount + 1

                            File.Exists(updateMarkerFile) |> should equal false

                            File.Exists(switchLeaseFile) |> should equal true

                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let result =
                (Branch.runBranchSwitchWorkflowWithLease operations correlationId switchLeaseFile (fun () ->
                    task {
                        workflowRan <- true
                        leaseSeenByWorkflow <- File.Exists(switchLeaseFile)
                        markerSeenByWorkflow <- File.Exists(updateMarkerFile)
                        return "computed"
                    }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Ok value -> value |> should equal "computed"
            | Error error -> Assert.Fail($"Expected branch switch lease to allow workflow, got: {error.Error}")

            inspectionCount |> should equal 2
            workflowRan |> should equal true
            leaseSeenByWorkflow |> should equal true
            markerSeenByWorkflow |> should equal false

            File.Exists(switchLeaseFile) |> should equal false

            File.Exists(updateMarkerFile) |> should equal false)

    /// Verifies that an existing switch workflow lease refuses before Watch inspection and state precomputation.
    [<Test>]
    let ``branch switch workflow lease refuses competing switch before precompute`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let switchLeaseFile = Branch.branchSwitchWorkflowLeaseFileName updateMarkerFile
            let mutable inspected = false
            let mutable workflowRan = false

            Directory.CreateDirectory(Path.GetDirectoryName(switchLeaseFile)) |> ignore

            File.WriteAllText(switchLeaseFile, "competing switch workflow")

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true
                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let result =
                (Branch.runBranchSwitchWorkflowWithLease operations correlationId switchLeaseFile (fun () ->
                    task {
                        workflowRan <- true
                        return ()
                    }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Error error ->
                error.Error
                |> should contain "Branch switch refused before state precomputation"
            | Ok _ -> Assert.Fail("Expected competing switch workflow lease to refuse before precompute.")

            inspected |> should equal false
            workflowRan |> should equal false

            File.ReadAllText(switchLeaseFile) |> should equal "competing switch workflow"

            File.Delete(switchLeaseFile))

    /// Verifies that switch workflow leases serialize the same worktree even after branch identity changes.
    [<Test>]
    let ``branch switch workflow lease is independent of mutable branch identity`` () =
        withTempBranchSwitchRepo (fun () ->
            let current = Current()
            let sourceUpdateMarkerFile = Services.updateInProgressFileName ()
            let targetBranchId = Guid.NewGuid()
            let targetBranchName = "branch-switch-target"

            let targetUpdateMarkerFile =
                Services.updateInProgressFileNameForIdentity current.RepositoryId current.RepositoryName current.RootDirectory targetBranchId targetBranchName

            let sourceSwitchLeaseFile = Branch.branchSwitchWorkflowLeaseFileName sourceUpdateMarkerFile
            let targetSwitchLeaseFile = Branch.branchSwitchWorkflowLeaseFileName targetUpdateMarkerFile

            targetSwitchLeaseFile |> should equal sourceSwitchLeaseFile

            let sourceSwitchLeaseText = $"`grace switch` workflow lease. Lease: {Guid.NewGuid():N}"
            let mutable inspected = false
            let mutable workflowRan = false

            Directory.CreateDirectory(Path.GetDirectoryName(sourceSwitchLeaseFile))
            |> ignore

            File.WriteAllText(sourceSwitchLeaseFile, sourceSwitchLeaseText)

            current.BranchId <- targetBranchId
            current.BranchName <- targetBranchName

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> File.Exists(targetUpdateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true
                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let result =
                (Branch.runBranchSwitchWorkflowWithLease operations correlationId targetSwitchLeaseFile (fun () ->
                    task {
                        workflowRan <- true
                        return ()
                    }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Error error ->
                error.Error
                |> should contain "Branch switch refused before state precomputation"
            | Ok _ -> Assert.Fail("Expected same-worktree switch workflow lease to refuse after branch identity changes.")

            inspected |> should equal false
            workflowRan |> should equal false

            File.ReadAllText(sourceSwitchLeaseFile) |> should equal sourceSwitchLeaseText

            File.Delete(sourceSwitchLeaseFile))

    /// Verifies that branch identity is moved before object-cache refresh can fail.
    [<Test>]
    let ``branch switch local state updates config before cache refresh failure`` () =
        withTempBranchSwitchRepoAsync (fun () ->
            task {
                let targetBranchId = Guid.NewGuid()
                let targetBranchName = "branch-switch-target"

                let operation =
                    Func<Task>(fun () ->
                        Branch.applyBranchSwitchLocalState
                            (fun () -> Task.CompletedTask)
                            (fun () ->
                                let configuration = Current()
                                configuration.BranchId <- targetBranchId
                                configuration.BranchName <- targetBranchName
                                updateConfiguration configuration)
                            (fun () -> task { raise (IOException("simulated object cache refresh failure")) })
                        :> Task)

                let! _ = Assert.ThrowsAsync<IOException>(operation)

                resetConfiguration ()
                let configuration = Current()

                configuration.BranchId |> should equal targetBranchId

                configuration.BranchName |> should equal targetBranchName
            })

    /// Verifies that a Branch switch configuration write failure leaves the persisted branch identity current in this process.
    [<Test>]
    let ``branch switch configuration update failure preserves current cache`` () =
        if Environment.OSVersion.Platform <> PlatformID.Win32NT then
            Assert.Ignore("This focused file-sharing failure injection is specific to the supported Windows filesystem.")

        withTempBranchSwitchRepoAsync (fun () ->
            task {
                let persistedConfiguration = Current()

                updateConfiguration persistedConfiguration
                resetConfiguration ()

                let targetBranchId = Guid.NewGuid()
                let targetBranchName = "branch-switch-proposed"
                let configurationPath = Path.Combine(Current().ConfigurationDirectory, Constants.GraceConfigFileName)
                use readLock = new FileStream(configurationPath, FileMode.Open, FileAccess.Read, FileShare.Read)

                let operation =
                    Func<Task>(fun () ->
                        Branch.applyBranchSwitchLocalState
                            (fun () -> Task.CompletedTask)
                            (fun () ->
                                let configuration = Current()
                                configuration.BranchId <- targetBranchId
                                configuration.BranchName <- targetBranchName
                                updateConfiguration configuration)
                            (fun () -> Task.CompletedTask)
                        :> Task)

                let! _ = Assert.ThrowsAsync<IOException>(operation)

                resetConfiguration ()

                let currentConfiguration = Current()

                currentConfiguration.BranchId |> should equal branchId

                currentConfiguration.BranchName |> should equal "branch-switch-current"
            })

    /// Verifies that a second Watch-clean preflight failure prevents marker creation and working tree mutation.
    [<Test>]
    let ``branch switch working tree update refuses dirty mutation boundary before marker or rewrite`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"
            let dirtyStatus = { branchSwitchWatchStatus () with HasPendingWatchWork = true; IsWorkingTreeClean = false }
            let mutationFile = Path.Combine(Current().RootDirectory, "must-not-be-written.txt")
            let mutable inspected = false
            let mutable operationRan = false

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true

                            File.Exists(updateMarkerFile) |> should equal false

                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) dirtyStatus)
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let result =
                (Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                    task {
                        operationRan <- true
                        File.WriteAllText(mutationFile, "must not be written")
                    }))
                    .GetAwaiter()
                    .GetResult()

            match result with
            | Error error ->
                error.Error |> should contain "Branch switch refused before mutation"

                error.Error |> should contain "dirty working tree"
            | Ok _ -> Assert.Fail("Expected dirty mutation-boundary Watch status to refuse branch switch.")

            inspected |> should equal true
            operationRan |> should equal false

            File.Exists(mutationFile) |> should equal false

            File.Exists(updateMarkerFile) |> should equal false)

    /// Verifies that partial mutation failure removes the working-tree marker created by this invocation.
    [<Test>]
    let ``branch switch working tree update removes owned marker when operation fails`` () =
        withTempBranchSwitchRepoAsync (fun () ->
            task {
                let updateMarkerFile = Services.updateInProgressFileName ()
                let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"

                let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                    {
                        UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                        InspectWatchStatus =
                            fun () -> Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                        ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                    }

                let operation =
                    Func<Task>(fun () ->
                        task {
                            let! _ =
                                Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                                    task { raise (InvalidOperationException("simulated partial mutation failure")) })

                            return ()
                        }
                        :> Task)

                let! _ = Assert.ThrowsAsync<InvalidOperationException>(operation)

                File.Exists(updateMarkerFile) |> should equal false

                File.Exists(updateMarkerFile + ".completed") |> should equal false
            })

    /// Verifies that a raced marker creation failure does not run mutation work.
    [<Test>]
    let ``branch switch working tree update refuses raced marker before rewrite`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()
            let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"
            let mutable operationRan = false

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists =
                        fun () ->
                            if not (File.Exists(updateMarkerFile)) then
                                Directory.CreateDirectory(Path.GetDirectoryName(updateMarkerFile)) |> ignore

                                File.WriteAllText(updateMarkerFile, "competing marker")

                            false
                    InspectWatchStatus =
                        fun () -> Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                }

            let updateTask =
                Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                    task { operationRan <- true })

            let result = updateTask.GetAwaiter().GetResult()

            match result with
            | Error error ->
                error.Error
                |> should contain "update marker appeared while preflight was running"
            | Ok _ -> Assert.Fail("Expected raced marker creation to refuse branch switch.")

            operationRan |> should equal false

            File.Exists(updateMarkerFile) |> should equal true

            File.ReadAllText(updateMarkerFile) |> should equal "competing marker"

            File.Delete(updateMarkerFile))

    /// Verifies that cancellation removes the working-tree marker when this invocation created it.
    [<Test>]
    let ``branch switch working tree update removes owned marker when operation cancels`` () =
        withTempBranchSwitchRepoAsync (fun () ->
            task {
                let updateMarkerFile = Services.updateInProgressFileName ()
                let markerText = "`grace switch` is in progress."

                let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                    {
                        UpdateMarkerExists = fun () -> File.Exists(updateMarkerFile)
                        InspectWatchStatus =
                            fun () -> Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                        ReadPendingJournalSummary = fun () -> Task.FromResult(cleanPendingJournalSummary ())
                    }

                let operation =
                    Func<Task>(fun () ->
                        task {
                            let! _ =
                                Branch.runBranchSwitchWorkingTreeUpdateWithMarker operations correlationId updateMarkerFile markerText (fun () ->
                                    task { raise (OperationCanceledException("simulated cancellation")) })

                            return ()
                        }
                        :> Task)

                let! _ = Assert.ThrowsAsync<OperationCanceledException>(operation)

                File.Exists(updateMarkerFile) |> should equal false
            })

    /// Verifies that same-branch Watch IPC from another checkout does not override the current repository snapshot.
    [<Test>]
    let ``branch switch Watch preflight reads repository scoped IPC for current checkout`` () =
        withTempBranchSwitchRepo (fun () ->
            let current = Current()
            let currentIpcFile = Services.IpcFileName()
            let foreignRoot = Path.Combine(Path.GetTempPath(), $"grace-branch-switch-foreign-ipc-{Guid.NewGuid():N}")

            let foreignIpcFile = Services.IpcFileNameForRootDirectory foreignRoot

            try
                let foreignStatus =
                    { branchSwitchWatchStatus () with
                        RepositoryId = Guid.NewGuid()
                        BranchId = Guid.NewGuid()
                        RootDirectory = foreignRoot
                        HasPendingWatchWork = true
                        IsWorkingTreeClean = false
                    }

                writeBranchSwitchWatchStatus foreignIpcFile foreignStatus
                writeBranchSwitchWatchStatus currentIpcFile (branchSwitchWatchStatus ())

                let inspection = Services.inspectGraceWatchStatus().GetAwaiter().GetResult()

                inspection.HasCurrentRepositoryIdentity |> should equal true

                inspection.IsUsable |> should equal true

                let result, inspected = runBranchSwitchPreflight false inspection

                match result with
                | Ok _ -> ()
                | Error error -> Assert.Fail($"Expected current repository Watch IPC to allow branch switch, got: {error.Error}")

                inspected |> should equal true

                File.Exists(Services.updateInProgressFileName ()) |> should equal false
            finally
                if File.Exists(currentIpcFile) then
                    File.Delete(currentIpcFile)

                if File.Exists(foreignIpcFile) then
                    File.Delete(foreignIpcFile))

    /// Verifies that a pre-existing same-repository update marker refuses before Watch inspection or marker mutation.
    [<Test>]
    let ``branch switch Watch preflight refuses existing same repository update marker before inspection`` () =
        withTempBranchSwitchRepo (fun () ->
            let updateMarkerFile = Services.updateInProgressFileName ()

            Directory.CreateDirectory(Path.GetDirectoryName(updateMarkerFile)) |> ignore

            File.WriteAllText(updateMarkerFile, "same repository marker")

            let result, inspected =
                branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ())
                |> runBranchSwitchPreflight (File.Exists(updateMarkerFile))

            match result with
            | Error error ->
                error.Error |> should contain "Branch switch refused before mutation"

                error.Error |> should contain "update marker already exists"
            | Ok _ -> Assert.Fail("Expected existing update marker to refuse branch switch.")

            inspected |> should equal false)

    /// Verifies that marker write failures remove the partial file created by this preflight.
    [<Test>]
    let ``branch switch update marker creation removes partial marker after write failure`` () =
        withTempBranchSwitchRepoAsync (fun () ->
            task {
                let updateMarkerFile = Services.updateInProgressFileName ()
                let markerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"
                let partialText = markerText.Substring(0, 16)

                let operation =
                    Func<Task>(fun () ->
                        Branch.createBranchSwitchUpdateMarkerWithWriter
                            (fun writer _ ->
                                task {
                                    do! writer.WriteAsync(partialText)
                                    do! writer.FlushAsync()
                                    raise (IOException("simulated marker flush failure"))
                                })
                            updateMarkerFile
                            markerText
                        :> Task)

                let! _ = Assert.ThrowsAsync<IOException>(operation)

                File.Exists(updateMarkerFile) |> should equal false
            })

    /// Verifies that current-repository untrusted Watch IPC still refuses before marker creation.
    [<Test>]
    let ``branch switch Watch preflight refuses dirty current repository IPC before marker creation`` () =
        withTempBranchSwitchRepo (fun () ->
            let currentIpcFile = Services.IpcFileName()

            try
                let dirtyStatus = { branchSwitchWatchStatus () with HasPendingWatchWork = true; IsWorkingTreeClean = false }

                writeBranchSwitchWatchStatus currentIpcFile dirtyStatus

                let inspection = Services.inspectGraceWatchStatus().GetAwaiter().GetResult()

                let result, inspected = runBranchSwitchPreflight false inspection

                match result with
                | Error error ->
                    error.Error |> should contain "Branch switch refused before mutation"

                    error.Error |> should contain "dirty working tree"
                | Ok _ -> Assert.Fail("Expected dirty current-repository Watch IPC to refuse branch switch.")

                inspected |> should equal true
            finally
                if File.Exists(currentIpcFile) then
                    File.Delete(currentIpcFile))

    /// Verifies durable journal evidence blocks branch switch even before Watch republishes dirty IPC.
    [<Test>]
    let ``branch switch Watch preflight refuses durable pending rows after clean IPC`` () =
        withTempBranchSwitchRepo (fun () ->
            let mutable inspected = false
            let mutable inspectedJournal = false

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> false
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true
                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary =
                        fun () ->
                            inspectedJournal <- true

                            Task.FromResult(
                                { DbPath = Current().GraceStatusFile; AppliedThroughSequence = 7L; PendingRowCount = 2L }
                                : LocalStateDb.WatchJournalPendingWorkSummary
                            )
                }

            let result = (Branch.runBranchSwitchWatchCleanPreflight operations correlationId).GetAwaiter().GetResult()

            match result with
            | Error error ->
                error.Error |> should contain "Branch switch refused before mutation"

                error.Error |> should contain "unresolved durable journal rows"
            | Ok _ -> Assert.Fail("Expected durable pending journal evidence to refuse branch switch.")

            inspected |> should equal true
            inspectedJournal |> should equal true)

    /// Verifies branch switch treats a missing local-state DB as uninspectable durable evidence, not zero pending rows.
    [<Test>]
    let ``branch switch Watch preflight refuses missing local-state database after clean IPC`` () =
        withTempBranchSwitchRepo (fun () ->
            let mutable inspected = false
            let mutable inspectedJournal = false
            let localStatePath = Current().GraceStatusFile

            if File.Exists(localStatePath) then
                File.Delete(localStatePath)

            let operations: Branch.BranchSwitchWatchCleanPreflightOperations =
                {
                    UpdateMarkerExists = fun () -> false
                    InspectWatchStatus =
                        fun () ->
                            inspected <- true
                            Task.FromResult(branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) (branchSwitchWatchStatus ()))
                    ReadPendingJournalSummary =
                        fun () ->
                            inspectedJournal <- true
                            LocalStateDb.readWatchJournalPendingWorkSummaryForTransitionCheck localStatePath
                }

            let result = (Branch.runBranchSwitchWatchCleanPreflight operations correlationId).GetAwaiter().GetResult()

            match result with
            | Error error ->
                error.Error |> should contain "Branch switch refused before mutation"

                error.Error
                |> should contain "durable journal pending-work evidence could not be inspected"

                error.Error |> should contain "local-state database is missing"
            | Ok _ -> Assert.Fail("Expected missing durable journal evidence to refuse branch switch.")

            inspected |> should equal true
            inspectedJournal |> should equal true)

    /// Verifies that untrusted Watch states refuse before branch switch marker creation.
    [<Test>]
    let ``branch switch Watch preflight refuses untrusted Watch states before marker creation`` () =
        withTempBranchSwitchRepo (fun () ->
            let current = Current()
            let healthyStatus = branchSwitchWatchStatus ()

            let missingStatus: GraceWatchStatusInspection =
                {
                    Exists = false
                    Status = None
                    PersistedMode = None
                    SafetyFlags = [| "missingStatus"; "requiresExplicitResync" |]
                    ReadError = None
                    WatchIsRunning = false
                }

            let unreadableStatus: GraceWatchStatusInspection =
                {
                    Exists = true
                    Status = None
                    PersistedMode = None
                    SafetyFlags = [| "unreadableStatus"; "requiresExplicitResync" |]
                    ReadError = Some "The Grace Watch status file exists but could not be read."
                    WatchIsRunning = true
                }

            let staleStatus = { healthyStatus with UpdatedAt = getCurrentInstant().Minus(Duration.FromMinutes(10.0)) }

            let crossRootStatus = { healthyStatus with RootDirectory = Path.Combine(Path.GetTempPath(), $"other-root-{Guid.NewGuid():N}") }

            let crossRepositoryStatus = { healthyStatus with RepositoryId = Guid.NewGuid(); RepositoryName = RepositoryName current.RepositoryName }

            let crossBranchStatus = { healthyStatus with BranchId = Guid.NewGuid(); BranchName = BranchName current.BranchName }

            let legacyNonAuthoritativeStatus =
                { healthyStatus with
                    RepositoryId = RepositoryId.Empty
                    RepositoryName = RepositoryName String.Empty
                    BranchId = BranchId.Empty
                    BranchName = BranchName String.Empty
                    RootDirectory = String.Empty
                }

            let resynchronizingStatus = { healthyStatus with DirectoryIds = HashSet<DirectoryVersionId>() }

            let pendingStatus = { healthyStatus with HasPendingWatchWork = true }

            let dirtyStatus = { healthyStatus with IsWorkingTreeClean = false }

            let startupStatus = { healthyStatus with IsStartupClaim = true }

            let cases =
                [|
                    "missing Watch status", missingStatus, "status file is missing"
                    "unreadable Watch status", unreadableStatus, "could not be read"
                    "stale Watch heartbeat", branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) staleStatus, "heartbeat is stale"
                    "cross-root Watch status",
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) crossRootStatus,
                    "does not match the current repository root"
                    "cross-repository Watch status",
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) crossRepositoryStatus,
                    "persisted IDs are authoritative"
                    "cross-branch Watch status",
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) crossBranchStatus,
                    "persisted IDs are authoritative"
                    "legacy non-authoritative Watch status",
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) legacyNonAuthoritativeStatus,
                    "legacy non-authoritative identity"
                    "suspended Watch mode",
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.Suspended) healthyStatus,
                    "requires healthy/current incremental mode"
                    "resynchronizing Watch status",
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) resynchronizingStatus,
                    "resynchronizing"
                    "pending local observations",
                    branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) pendingStatus,
                    "pending local observations"
                    "dirty Watch status", branchSwitchWatchInspection (Some GraceWatchRuntimeMode.HealthyIncremental) dirtyStatus, "dirty working tree"
                    "startup Watch claim", branchSwitchWatchInspection (Some GraceWatchRuntimeMode.StartingUp) startupStatus, "still starting"
                |]

            for name, inspection, expectedReason in cases do
                let result, inspected = runBranchSwitchPreflight false inspection

                match result with
                | Error error ->
                    error.Error |> should contain "Branch switch refused before mutation"

                    error.Error |> should contain expectedReason
                | Ok _ -> Assert.Fail($"Expected {name} to refuse branch switch.")

                inspected |> should equal true)

    let private sampleAnnotation =
        let lastChangedReferenceId = Guid.NewGuid()
        let introducedReferenceId = Guid.NewGuid()

        BranchAnnotationDto.Create(
            { StartLine = 7; EndLine = 9 },
            targetReferenceId,
            "src/App.fs",
            [| ReferenceType.Commit; ReferenceType.Promotion |],
            250,
            true,
            [|
                { LineNumber = 7; Text = "let one = 1" }
                { LineNumber = 8; Text = "let two = 2" }
                { LineNumber = 9; Text = "let three = 3" }
            |],
            [|
                { BoundaryId = "boundary-1"; LineRange = { StartLine = 9; EndLine = 9 }; SourceRowIds = [| "row-3" |]; BoundaryKind = "TraversalBudgetReached" }
            |],
            [|
                { SpanId = "span-1"; BoundaryId = String.Empty; LineRange = { StartLine = 7; EndLine = 8 }; SourceRowIds = [| "row-1"; "row-2" |] }
                { SpanId = "span-2"; BoundaryId = "boundary-1"; LineRange = { StartLine = 9; EndLine = 9 }; SourceRowIds = [| "row-3" |] }
            |],
            [|
                { SourceRowId = "row-1"; SourceReferenceId = "source-last"; Path = "src/App.fs"; LineRange = { StartLine = 5; EndLine = 6 } }
                { SourceRowId = "row-2"; SourceReferenceId = "source-introduced"; Path = "src/App.fs"; LineRange = { StartLine = 1; EndLine = 2 } }
                { SourceRowId = "row-3"; SourceReferenceId = "source-boundary"; Path = "src/App.fs"; LineRange = { StartLine = 9; EndLine = 9 } }
            |],
            [|
                { AnnotationSourceReference.Default with
                    SourceReferenceId = "source-last"
                    ReferenceId = lastChangedReferenceId
                    ReferenceType = "Commit"
                    ReferenceText = "Change line constants"
                    CreatedBy = Some "alice"
                }
                { AnnotationSourceReference.Default with
                    SourceReferenceId = "source-introduced"
                    ReferenceId = introducedReferenceId
                    ReferenceType = "Promotion"
                    ReferenceText = "Introduce file"
                    CreatedBy = Some "bob"
                }
                { AnnotationSourceReference.Default with
                    SourceReferenceId = "source-boundary"
                    ReferenceId = lastChangedReferenceId
                    ReferenceType = "Commit"
                    ReferenceText = "Boundary row"
                    CreatedBy = None
                }
            |]
        )

    let private directorySha256Hash = Sha256Hash "111122223333444455556666777788889999aaaabbbbccccddddeeeeffff0000"

    let private directoryBlake3Hash = Blake3Hash "9999888877776666555544443333222211110000ffffeeeeddddccccbbbbaaaa"

    let private fileSha256Hash = Sha256Hash "aaaabbbbccccddddeeeeffff0000111122223333444455556666777788889999"

    let private fileBlake3Hash = Blake3Hash "bbbbccccddddeeeeffff0000111122223333444455556666777788889999aaaa"

    /// Builds reference metadata with the supplied identity for branch-switch download authority tests.
    let private referenceDto referenceId = { ReferenceDto.Default with ReferenceId = referenceId }

    /// Run the built Switch in the disposable profile. Each attempt starts with the same configuration and cache.
    let private runDownloadSwitch (configuration: GraceConfiguration) uri (destination: LocalDirectoryVersion) started =
        let start =
            Diagnostics.ProcessStartInfo(
                "dotnet",
                WorkingDirectory = configuration.RootDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        TestUserDirectory.addTo start
        start.Environment[Constants.EnvironmentVariables.GraceServerUri] <- uri
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "grace.dll"))

        for arg in
            withIds
                [|
                    "branch"
                    "switch"
                    "--blake3-hash"
                    string destination.Blake3Hash
                    "--output"
                    "Json"
                |] do
            start.ArgumentList.Add(arg)

        use child = Diagnostics.Process.Start start
        let stdout = child.StandardOutput.ReadToEndAsync()
        let stderr = child.StandardError.ReadToEndAsync()
        started child

        if not (child.WaitForExit(60000)) then
            child.Kill()
            child.WaitForExit()
            Assert.Fail "Download Switch timed out."

        child.ExitCode, stdout.Result + stderr.Result

    /// A block client can supply a manifest before Switch reads the completed file. Hash Switch itself requests whole files.
    let internal checkDownloadRetry interrupt (name: string) (payload: byte array) (manifestFetch: (LocalFileVersion -> Result<unit, string>) option) =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            configuration.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
            let original = Encoding.UTF8.GetBytes "original"
            let status, _ = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) name original
            let _, destination = switchFixtureStatus configuration (DirectoryVersionId.NewGuid()) name payload
            let isText = Path.GetExtension name = ".txt"
            destination.Files[0] <- { destination.Files[0] with IsBinary = not isText }
            let file = destination.Files[0]
            let path = Path.Combine(configuration.RootDirectory, name)
            File.WriteAllBytes(path, original)

            (LocalStateDb.replaceStatusSnapshot configuration.GraceStatusFile status).GetAwaiter().GetResult()
            |> ignore

            let branch =
                { BranchDto.Default with BranchId = configuration.BranchId; BranchName = configuration.BranchName; RepositoryId = configuration.RepositoryId }

            let selected = { ReferenceDto.Default with ReferenceId = ReferenceId.NewGuid(); DirectoryId = destination.DirectoryVersionId }

            let wire =
                if isText then
                    use compressed = new MemoryStream()
                    use gzip = new GZipStream(compressed, CompressionLevel.Fastest, true)
                    gzip.Write(payload, 0, payload.Length)
                    gzip.Dispose()
                    compressed.ToArray()
                else
                    payload

            let firstLength = 4 * 1024 * 1024

            if manifestFetch.IsNone then
                Assert.That(wire.Length, Is.GreaterThan firstLength)

            let mutable retry = false
            let writer = TaskCompletionSource<Diagnostics.Process>()
            let mutable rangeRequests = 0
            let mutable nextRange = false
            let mutable unpublished = false

            /// Stop only this test's Switch while it waits for range two, or return the canned error.
            let response (header: string) =
                if retry then
                    200, wire
                else
                    rangeRequests <- rangeRequests + 1

                    if rangeRequests = 1 then
                        206, wire[.. firstLength - 1]
                    else
                        nextRange <- header.Contains($"bytes={firstLength}-", StringComparison.OrdinalIgnoreCase)
                        unpublished <- File.ReadAllBytes path = original

                        if interrupt then
                            // The SDK may request range two before its parallel writer has persisted range one.
                            let hasStagedBytes () =
                                Directory.GetFiles(Path.GetDirectoryName file.FullObjectPath)
                                |> Array.exists (fun p -> p <> file.FullObjectPath && FileInfo(p).Length >= int64 firstLength)

                            SpinWait.SpinUntil(Func<bool>(hasStagedBytes), 5000) |> ignore
                            writer.Task.Result.Kill()
                            0, Array.empty
                        else
                            unpublished <- unpublished && not (File.Exists file.FullObjectPath)
                            404, Array.empty

            withSwitchResponses
                Array.empty
                ""
                None
                None
                response
                (fun _ -> branch)
                selected
                [| destination |]
                Array.empty
                Array.empty
                wire.Length
                ignore
                (fun uri requests _ _ ->
                    configuration.ServerUri <- uri
                    saveConfigFile (Path.Combine(configuration.ConfigurationDirectory, Constants.GraceConfigFileName)) configuration
                    let revision () = (LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile).GetAwaiter().GetResult()
                    let before = revision ()
                    let damaged = Array.copy payload
                    damaged[0] <- damaged[0] ^^^ 1uy

                    if interrupt then
                        Directory.CreateDirectory(Path.GetDirectoryName file.FullObjectPath) |> ignore
                        File.WriteAllBytes(file.FullObjectPath, damaged)
                    else
                        Assert.That(File.Exists file.FullObjectPath, Is.False)

                    match manifestFetch with
                    | Some fetch ->
                        match fetch file with
                        | Error error -> Assert.That(error, Does.Contain(if interrupt then "manifest writer exited" else "sample block unavailable"))
                        | Ok() -> Assert.Fail "Expected the second block to be unavailable."
                    | None ->
                        let code, output = runDownloadSwitch configuration uri destination writer.SetResult
                        Assert.That(code, Is.Not.Zero, output)
                        Assert.That(rangeRequests, Is.EqualTo 2, output)
                        Assert.That(nextRange && unpublished, Is.True, output)

                    Assert.That(File.ReadAllBytes path, Is.EqualTo original)

                    if interrupt then
                        Assert.That(File.ReadAllBytes file.FullObjectPath = damaged, Is.True)

                        let staged =
                            Directory.GetFiles(Path.GetDirectoryName file.FullObjectPath)
                            |> Array.except [ file.FullObjectPath ]
                            |> Array.exactlyOne

                        let partial = File.ReadAllBytes staged
                        Assert.That(partial.Length, Is.GreaterThan 0)
                        Assert.That(partial.Length, Is.LessThan wire.Length)
                        Assert.That((partial = wire[.. partial.Length - 1]), Is.True)
                    else
                        Assert.That(File.Exists file.FullObjectPath, Is.False)

                    Assert.That(revision (), Is.EqualTo before)
                    retry <- true
                    requests.Clear()

                    match manifestFetch with
                    | Some fetch ->
                        match fetch file with
                        | Ok() -> ()
                        | Error error -> Assert.Fail error
                    | None -> ()

                    let code, output = runDownloadSwitch configuration uri destination ignore
                    Assert.That(code, Is.Zero, output)

                    let transfers =
                        requests
                        |> Seq.filter (fun line -> line.Contains("/fixture-container/"))
                        |> Seq.length

                    Assert.That(transfers, Is.EqualTo(if manifestFetch.IsSome then 0 else 1))
                    Assert.That(File.ReadAllBytes file.FullObjectPath = payload, Is.True)
                    Assert.That(File.ReadAllBytes path = payload, Is.True)
                    let after = (LocalStateDb.readStatusSnapshot configuration.GraceStatusFile).GetAwaiter().GetResult()
                    Assert.That(after.RootDirectoryId, Is.EqualTo destination.DirectoryVersionId)

                    if interrupt then
                        // Re-read the repaired object without altering Switch's saved completion record.
                        let reused =
                            downloadFilesFromObjectStorageWithClients
                                (fun _ -> failwith "Unexpected manifest transfer.")
                                (fun _ _ _ -> failwith "Unexpected whole-file transfer.")
                                (Grace.Shared.Parameters.Storage.GetDownloadUriParameters())
                                [| objectStorageDownloadFileFromLocal file |]
                                "reuse-after-exit"

                        match reused.GetAwaiter().GetResult() with
                        | Error error -> Assert.Fail error
                        | Ok() -> Assert.That(File.ReadAllBytes file.FullObjectPath = payload, Is.True)))

    /// Both the compressed text and the binary sample span two download ranges.
    let private checkRangeRetry interrupt (name: string) =
        let bytes = Array.zeroCreate<byte>(5 * 1024 * 1024)
        Random(1681).NextBytes bytes

        let payload =
            if name = "sample.txt" then
                Encoding.UTF8.GetBytes(Convert.ToBase64String bytes)
            else
                bytes

        checkDownloadRetry interrupt name payload None

    /// A canned second-range error leaves the missing object unpublished.
    [<TestCase("sample.txt")>]
    [<TestCase("sample.bin")>]
    let SwitchRetriesAfterRangeError name = checkRangeRetry false name

    /// A stopped download leaves wrong-hash bytes untouched until a fresh Switch repairs them.
    [<TestCase("sample.txt")>]
    [<TestCase("sample.bin")>]
    let SwitchRepairsAfterWriterExit name = checkRangeRetry true name

    /// The server already selected the visible Reference. A child or echoed selector cannot replace it.
    [<Test>]
    let ``branch switch download reference uses the server selection without history`` () =
        let selected = ReferenceId.NewGuid()
        let ids = [ DirectoryVersionId.NewGuid(); DirectoryVersionId.NewGuid() ] :> seq<DirectoryVersionId>
        let version = GraceReturnValue.Create ids "selected"
        version.enhance ("parameter:ReferenceId", ReferenceId.NewGuid()) |> ignore
        version.enhance (nameof ReferenceId, selected) |> ignore

        Branch.hashSwitchReferenceId version
        |> Result.defaultWith (fun error -> failwith error.Error)
        |> should equal selected

    /// A missing match must not turn the echoed request ReferenceId into download permission.
    [<Test>]
    let ``hashSwitchReferenceId helper returns the existing download error for a missing version`` () =
        let version = GraceReturnValue.Create (Seq.empty<DirectoryVersionId>) "missing"

        version.enhance ("parameter:ReferenceId", ReferenceId.NewGuid()) |> ignore

        match Branch.hashSwitchReferenceId version with
        | Ok _ -> Assert.Fail("A missing version cannot supply a ReferenceId.")
        | Error error ->
            error.Error
            |> should equal "Branch switch could not resolve a visible reference for file downloads from the selected directory version."

    /// Builds branch directory with file test data used to exercise CLI branch behavior.
    let private branchDirectoryWithFile () =
        let file = FileVersion.CreateWithHashes "src/App.fs" fileSha256Hash fileBlake3Hash String.Empty false 123L

        let files = List<FileVersion>()
        files.Add(file)

        DirectoryVersion.CreateWithHashes
            (Guid.NewGuid())
            ownerId
            organizationId
            repositoryId
            Constants.RootDirectoryPath
            directorySha256Hash
            directoryBlake3Hash
            (List<DirectoryVersionId>())
            files
            123L

    /// Verifies that list contents formatter uses short blake3 hashes by default.
    [<Test>]
    let ``list contents formatter uses short BLAKE3 hashes by default`` () =
        let parseResult = parse [| "branch"; "list-contents" |]
        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult

        Branch.formatListContentsVersionHash displayMode directoryBlake3Hash directorySha256Hash
        |> should equal "99998888"

        /// Defines a test helper for used by the CLI branch scenario.
        let _, output =
            captureOutput (fun () ->
                Branch.printContents parseResult [| branchDirectoryWithFile () |]
                0)

        output |> should contain "BLAKE3 version hash"
        output |> should contain "99998888"
        output |> should contain "bbbbcccc"

        output |> should not' (contain $"{directorySha256Hash}")

        output |> should not' (contain $"{fileSha256Hash}")

    /// Verifies that list contents formatter honors full hash display options.
    [<Test>]
    let ``list contents formatter honors full hash display options`` () =
        let parseResult = parse [| "branch"; "list-contents"; "--full-hashes" |]

        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult

        Branch.formatListContentsVersionHash displayMode directoryBlake3Hash directorySha256Hash
        |> should equal $"{directoryBlake3Hash}"

        /// Defines a test helper for used by the CLI branch scenario.
        let _, output =
            captureOutput (fun () ->
                Branch.printContents parseResult [| branchDirectoryWithFile () |]
                0)

        output |> should contain $"{directoryBlake3Hash}"
        output |> should contain $"{fileBlake3Hash}"

    /// Verifies that list contents formatter adds sha 256 when requested.
    [<Test>]
    let ``list contents formatter adds SHA-256 when requested`` () =
        let parseResult = parse [| "branch"; "list-contents"; "--show-sha256" |]

        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult

        Branch.formatListContentsVersionHash displayMode directoryBlake3Hash directorySha256Hash
        |> should equal "99998888 (SHA-256 11112222)"

    /// Verifies that list contents formatter shows both full hashes when requested.
    [<Test>]
    let ``list contents formatter shows both full hashes when requested`` () =
        let parseResult = parse [| "branch"; "list-contents"; "--full-hashes"; "--show-sha256" |]

        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult

        Branch.formatListContentsVersionHash displayMode directoryBlake3Hash directorySha256Hash
        |> should equal $"{directoryBlake3Hash} (SHA-256 {directorySha256Hash})"

    /// Exercise parent selection through Create without switching or contacting a server.
    [<TestCase("current")>]
    [<TestCase("parent")>]
    [<TestCase("name")>]
    [<TestCase("id")>]
    [<TestCase("both")>]
    [<TestCase("unreadable")>]
    [<TestCase("root")>]
    [<TestCase("empty")>]
    [<TestCase("missing-parent")>]
    [<TestCase("disabled-parent")>]
    let ``branch create resolves its parent before sending Create`` scenario =
        withTempBranchSwitchRepo (fun () ->
            let parentId = Guid.NewGuid()
            let newId = Guid.NewGuid()

            let options =
                match scenario with
                | "name" -> [| "--parent-branch-name"; "Release" |]
                | "id" -> [| "--parent-branch-id"; string parentId |]
                | "both" -> [| "--parent-branch-name"; "main"; "--parent-branch-id"; string parentId |]
                | "parent" -> [| "--branch-id"; string newId |]
                | _ -> [||]

            let parsed =
                GraceCommand.fullRootCommand.Value.Parse(Array.append [| "branch"; "create"; "-b"; "dev"; "--do-not-switch"; "--output"; "Normal" |] options)

            Assert.That(parsed.Errors, Is.Empty)
            let reads = ResizeArray<string>()
            let creates = ResizeArray<CreateBranchParameters>()

            let current =
                { BranchDto.Default with
                    BranchId = branchId
                    BranchName = "topic"
                    PromotionEnabled = scenario = "current"
                    ParentBranchId =
                        match scenario with
                        | "root" -> Constants.DefaultParentBranchId
                        | "empty" -> Guid.Empty
                        | _ -> parentId
                }

            let parent = { BranchDto.Default with BranchId = parentId; BranchName = "main"; PromotionEnabled = scenario <> "disabled-parent" }

            /// Return only the two Branches in this synthetic Repository.
            let getBranch (request: GetBranchParameters) =
                reads.Add request.BranchId

                match request.BranchId with
                | id when id = string branchId && scenario <> "unreadable" -> Ok(GraceReturnValue.Create current correlationId)
                | id when id = string parentId && scenario <> "missing-parent" -> Ok(GraceReturnValue.Create parent correlationId)
                | _ -> Error(GraceError.Create "Branch unavailable" correlationId)
                |> Task.FromResult

            /// Record every attempted Create, including any sent after a failed read.
            let createBranch request =
                creates.Add request
                Task.FromResult(Ok(GraceReturnValue.Create "created" correlationId))

            let action = Branch.Create(getBranch, createBranch)
            let code, output = captureOutput (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())

            match scenario with
            | "current"
            | "parent"
            | "name"
            | "both"
            | "id" ->
                Assert.That(code, Is.Zero, output)
                let request = Seq.exactlyOne creates

                let expectedId, expectedName, label, expectedReads =
                    match scenario with
                    | "current" -> string branchId, "", "topic", [ string branchId ]
                    | "parent" -> string parentId, "", "main", [ string branchId; string parentId ]
                    | "name" -> "", "Release", "Release", []
                    | "both" -> string parentId, "main", string parentId, []
                    | _ -> string parentId, "", string parentId, []

                Assert.That(request.ParentBranchId, Is.EqualTo expectedId)
                Assert.That(request.ParentBranchName, Is.EqualTo expectedName)
                Assert.That(List.ofSeq reads, Is.EqualTo expectedReads)
                Assert.That(output, Does.Contain label)

                if scenario = "parent" then
                    Assert.That(request.BranchId, Is.EqualTo(string newId))
            | _ ->
                Assert.That(creates, Is.Empty)
                Assert.That(code, Is.Not.Zero)
                Assert.That(output, Does.Contain("Branch")))

    /// The same Branch name identifies different Branches in the configured and selected Repositories.
    [<TestCase(false, true)>]
    [<TestCase(true, true)>]
    [<TestCase(false, false)>]
    [<TestCase(true, false)>]
    let ``branch create resolves the default name in the selected Repository`` (byId: bool, acceptsPromotions: bool) =
        withTempBranchSwitchRepo (fun () ->
            let configured = Current()
            let otherId = Guid.NewGuid()
            let parent = { BranchDto.Default with RepositoryId = otherId; BranchId = Guid.NewGuid(); BranchName = "main"; PromotionEnabled = true }

            let named =
                { BranchDto.Default with
                    RepositoryId = otherId
                    BranchId = Guid.NewGuid()
                    BranchName = configured.BranchName
                    PromotionEnabled = acceptsPromotions
                    ParentBranchId = parent.BranchId
                }

            let selector =
                if byId then
                    [| "--repository-id"; string otherId |]
                else
                    [| "--repository-name"; "other" |]

            let parsed = GraceCommand.fullRootCommand.Value.Parse(Array.append [| "branch"; "create"; "-b"; "dev"; "--output"; "Normal" |] selector)
            Assert.That(parsed.Errors, Is.Empty)
            let reads = ResizeArray<GetBranchParameters>()
            let creates = ResizeArray<CreateBranchParameters>()

            /// Supply the selected Repository's same-named Branch and its immediate parent.
            let getBranch (request: GetBranchParameters) =
                reads.Add request
                let reply = if request.BranchId = string parent.BranchId then parent else named
                Task.FromResult(Ok(GraceReturnValue.Create reply correlationId))

            /// Capture the selected Repository and parent without switching the working copy.
            let createBranch request =
                creates.Add request
                Task.FromResult(Ok(GraceReturnValue.Create "created" correlationId))

            let action = Branch.Create(getBranch, createBranch)
            let code, output = captureOutput (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())
            Assert.That(code, Is.Zero, output)
            let request = Seq.exactlyOne creates
            let expected = if acceptsPromotions then named else parent
            Assert.That(reads.Count, Is.EqualTo(if acceptsPromotions then 1 else 2))
            Assert.That(reads[0].BranchId, Is.Empty)
            Assert.That(reads[0].BranchName, Is.EqualTo named.BranchName)

            if not acceptsPromotions then
                Assert.That(reads[1].BranchId, Is.EqualTo(string parent.BranchId))
                Assert.That(reads[1].BranchName, Is.Empty)

            for read in reads do
                Assert.That(read.RepositoryId, Is.EqualTo request.RepositoryId)
                Assert.That(read.RepositoryName, Is.EqualTo request.RepositoryName)

            if byId then
                Assert.That(request.RepositoryId, Is.EqualTo(string otherId))
            else
                Assert.That(request.RepositoryName, Is.EqualTo "other")
                Assert.That(request.RepositoryId, Is.Empty)

            Assert.That(request.ParentBranchId, Is.EqualTo(string expected.BranchId))
            Assert.That(request.ParentBranchName, Is.Empty)
            Assert.That(output, Does.Contain expected.BranchName)
            Assert.That(Current().RepositoryId, Is.EqualTo repositoryId)
            Assert.That(Current().BranchId, Is.EqualTo branchId))

    /// Check Create's output, cached configuration and saved bytes against a synthetic reply.
    [<TestCase("other", "Normal")>]
    [<TestCase("other-id", "Json")>]
    [<TestCase("other-owner", "Json")>]
    [<TestCase("other-organization", "Json")>]
    [<TestCase("conflicting-name", "Json")>]
    [<TestCase("conflicting-name", "Normal")>]
    [<TestCase("conflicting-name", "Verbose")>]
    [<TestCase("matching-name", "Json")>]
    [<TestCase("local", "Json")>]
    [<TestCase("no-switch", "Json")>]
    [<TestCase("failure", "Json")>]
    let ``branch create selects only a successful local Branch when switching is enabled`` scenario outputMode =
        withTempBranchSwitchRepo (fun () ->
            let current = Current()
            current.OwnerId <- ownerId
            current.OrganizationId <- organizationId
            let path = Path.Combine(current.ConfigurationDirectory, Constants.GraceConfigFileName)
            saveConfigFile path current
            let before = File.ReadAllBytes(path)
            let originalName = current.BranchName
            let originalRepository = current.RepositoryName
            let switchExpected = scenario = "local" || scenario = "matching-name"

            let options =
                match scenario with
                | "other" -> [| "--repository-name"; "other" |]
                | "other-id" -> [| "-r"; string (Guid.NewGuid()) |]
                | "other-owner" -> [| "--owner-name"; "other"; "-n"; originalRepository |]
                | "other-organization" -> [| "--organization-id"; string (Guid.NewGuid()); "-r"; string repositoryId |]
                | "conflicting-name" -> [| "-r"; string repositoryId; "-n"; "other" |]
                | "matching-name" -> [| "-n"; originalRepository.ToUpperInvariant() |]
                | "no-switch" -> [| "--do-not-switch" |]
                | _ -> [||]

            let parsed =
                GraceCommand.fullRootCommand.Value.Parse(
                    Array.append
                        [|
                            "branch"
                            "create"
                            "-b"
                            "dev"
                            "--output"
                            outputMode
                            "--correlation-id"
                            correlationId
                        |]
                        options
                )

            Assert.That(parsed.Errors, Is.Empty)
            let requests = ResizeArray<CreateBranchParameters>()

            /// The parent choice is outside this test. Supply a Branch that accepts Promotions if Create asks.
            let getBranch (_: GetBranchParameters) =
                let parent = { BranchDto.Default with BranchId = branchId; BranchName = originalName; PromotionEnabled = true }
                Task.FromResult(Ok(GraceReturnValue.Create parent correlationId))

            /// Record the request before returning the new Branch's identity or a synthetic refusal.
            let createBranch (request: CreateBranchParameters) =
                requests.Add request

                if scenario = "failure" then
                    Task.FromResult(Error(GraceError.Create "Create refused" correlationId))
                else
                    let reply = GraceReturnValue.Create "Branch created" correlationId
                    reply.Properties[nameof BranchId] <- request.BranchId
                    reply.Properties[nameof BranchName] <- request.BranchName
                    Task.FromResult(Ok reply)

            let action = Branch.Create(getBranch, createBranch)

            let exitCode, output = captureOutput (fun () -> action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())

            let request = Seq.exactlyOne requests
            Assert.That(request.BranchName, Is.EqualTo("dev"))

            if scenario = "failure" then
                Assert.That(exitCode, Is.Not.Zero)
                Assert.That(output, Does.Contain("Create refused"))
            else
                Assert.That(exitCode, Is.Zero, output)

            let after = File.ReadAllBytes(path)
            let cached = Current()
            let saved = deserialize<GraceConfiguration>(File.ReadAllText(path))

            if outputMode = "Json" then
                use document = JsonDocument.Parse(output)

                Assert.That(document.RootElement.GetProperty("CorrelationId").GetString(), Is.EqualTo(correlationId))

            Assert.Multiple(fun () ->
                if scenario = "other" then
                    Assert.That(request.RepositoryName, Is.EqualTo("other"))
                    Assert.That(request.RepositoryId, Is.Empty)

                if scenario = "conflicting-name" then
                    Assert.That(request.RepositoryId, Is.EqualTo(string repositoryId))
                    Assert.That(request.RepositoryName, Is.EqualTo("other"))

                if outputMode <> "Json" then
                    // A matching ID can still put the new Branch in the configured Repository.
                    Assert.That(output, Does.Contain("selectors do not match"))
                    Assert.That(output, Does.Contain("did not switch"))
                    Assert.That(output, Does.Not.Contain("another Repository"))

                if not switchExpected then
                    Assert.That((after = before), Is.True, "Create rewrote graceconfig.json.")
                    Assert.That(File.Exists(path + ".backup"), Is.False)

                for configuration in [ cached; saved ] do
                    Assert.That(configuration.OwnerId, Is.EqualTo(ownerId))
                    Assert.That(configuration.OrganizationId, Is.EqualTo(organizationId))
                    Assert.That(configuration.RepositoryId, Is.EqualTo(repositoryId))
                    Assert.That(configuration.RepositoryName, Is.EqualTo(originalRepository))

                    if switchExpected then
                        Assert.That(configuration.BranchId, Is.EqualTo(Guid.Parse(request.BranchId)))
                        Assert.That(configuration.BranchName, Is.EqualTo("dev"))
                    else
                        Assert.That(configuration.BranchId, Is.EqualTo(branchId))
                        Assert.That(configuration.BranchName, Is.EqualTo(originalName))))

    /// Verifies that list contents formatter shows unavailable for missing blake3.
    [<Test>]
    let ``list contents formatter shows unavailable for missing BLAKE3`` () =
        let parseResult = parse [| "branch"; "list-contents" |]
        let displayMode = Common.HashOptions.bindVersionHashDisplayMode parseResult

        Branch.formatListContentsVersionHash displayMode (Blake3Hash String.Empty) directorySha256Hash
        |> should equal Common.HashOptions.MissingVersionHashText

    /// A Repository name must replace the implicit Repository ID without losing the rest of the Create request.
    [<Test>]
    let ``branch create in another Repository sends only its name and keeps the supplied ReferenceId`` () =
        withTempBranchSwitchRepo (fun () ->
            let configuration = Current()
            configuration.OwnerId <- ownerId
            configuration.OrganizationId <- organizationId
            let referenceId = Guid.NewGuid()

            let parsed =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "branch"
                        "create"
                        "-b"
                        "dev"
                        "--repository-name"
                        "other"
                        "--reference-id"
                        string referenceId
                        "--correlation-id"
                        correlationId
                    |]
                )

            Assert.That(parsed.Errors, Is.Empty)
            let ids = Common.resolveCreateGraceIds Text.OptionName.BranchId parsed
            let request = Branch.buildCreateParameters parsed ids String.Empty String.Empty
            let newBranchId = Guid.Parse(request.BranchId)

            Assert.Multiple(fun () ->
                Assert.That(request.OwnerId, Is.EqualTo(string ownerId))
                Assert.That(request.OrganizationId, Is.EqualTo(string organizationId))
                Assert.That(request.RepositoryName, Is.EqualTo("other"))
                Assert.That(request.RepositoryId, Is.Empty)
                Assert.That(request.BranchName, Is.EqualTo("dev"))

                Assert.That(newBranchId, Is.Not.EqualTo(branchId))
                Assert.That(newBranchId, Is.Not.EqualTo(Guid.Empty))
                Assert.That(request.ReferenceId, Is.EqualTo(referenceId))
                Assert.That(request.CorrelationId, Is.EqualTo(correlationId))))

    /// Explicit References and invalid inputs must not look up a Branch.
    let private unexpectedBranchLookup (_: GetBranchParameters) = failwith "Unexpected Branch lookup."

    /// A missing or inconsistent latest Reference must stop Annotate before capture or submission.
    [<TestCase("lookup error")>]
    [<TestCase("no latest")>]
    [<TestCase("wrong branch")>]
    [<TestCase("wrong reference")>]
    [<TestCase("wrong repository")>]
    let ``branch annotate stops when the requested Branch has no usable latest Reference`` scenario =
        withTempBranchSwitchRepo (fun () ->
            let current = Current()
            current.OwnerId <- ownerId
            current.OrganizationId <- organizationId

            let parsed = GraceCommand.fullRootCommand.Value.Parse([| "branch"; "annotate"; "-b"; "main"; "--path"; "src/App.fs" |])

            Assert.That(parsed.Errors, Is.Empty)
            let selectedId = Guid.NewGuid()
            let main = branchSelectorDto selectedId "main" (Guid.NewGuid()) (Guid.NewGuid())

            let selected =
                match scenario with
                | "no latest" -> { main with LatestReference = ReferenceDto.Default }
                | "wrong branch" -> { main with BranchName = "other" }
                | "wrong reference" -> { main with LatestReference = { main.LatestReference with BranchId = branchId } }
                | "wrong repository" ->
                    let otherId = Guid.NewGuid()
                    { main with RepositoryId = otherId; LatestReference = { main.LatestReference with RepositoryId = otherId } }
                | _ -> main

            /// Simulate a failed lookup or a successful response with inconsistent identity.
            let lookup (parameters: GetBranchParameters) =
                if scenario = "lookup error" then
                    Task.FromResult(Error(GraceError.Create "lookup failed" parameters.CorrelationId))
                else
                    Task.FromResult(Ok(GraceReturnValue.Create selected parameters.CorrelationId))

            let result =
                Branch.annotateHandlerWith (fun _ -> failwith "Unexpected annotation.") (fun _ _ -> failwith "Unexpected local capture.") lookup parsed
                |> fun task -> task.GetAwaiter().GetResult()

            match result with
            | Ok _ -> Assert.Fail("Annotation succeeded without a matching Reference.")
            | Error error when scenario = "lookup error" -> Assert.That(error.Error, Is.EqualTo("lookup failed"))
            | Error error -> Assert.That(error.Error, Is.Not.Empty))

    /// Verifies that annotate handler maps options to parameters.
    [<Test>]
    let ``annotate handler maps options to parameters`` () =
        let explicitReferenceId = Guid.NewGuid()
        /// Tracks captured changes so this scenario can assert the resulting side effect explicitly.
        let mutable captured = Unchecked.defaultof<AnnotateParameters>
        /// Tracks resolver Reference Id changes so this scenario can assert the resulting side effect explicitly.
        let mutable resolverReferenceId = None

        let parseResult =
            parse
                [|
                    "branch"
                    "annotate"
                    "--path"
                    "src\\App.fs"
                    "--reference-id"
                    explicitReferenceId.ToString()
                    "-L"
                    "7,9"
                    "--reference-types"
                    "commit, Promotion"
                    "--show"
                    "introduced"
                    "--max-references"
                    "250"
                |]

        /// Applies annotation command options so branch command assertions can inspect the resulting request.
        let annotate (parameters: AnnotateParameters) : Task<GraceResult<BranchAnnotationDto>> =
            captured <- parameters
            Task.FromResult(Ok(GraceReturnValue.Create sampleAnnotation correlationId))

        /// Resolves the branch target reference supplied by the CLI scenario under test.
        let resolveTargetReference (referenceId: ReferenceId option) (_: CorrelationId) : Task<Result<CliCurrentStateCaptureResult, GraceError>> =
            resolverReferenceId <- referenceId
            Task.FromResult(Ok targetReferenceResult)

        let result = (Branch.annotateHandlerWith annotate resolveTargetReference unexpectedBranchLookup parseResult).Result

        match result with
        | Ok returnValue ->
            returnValue.ReturnValue.Path |> should equal "src/App.fs"

            captured.Path |> should equal "src/App.fs"

            captured.TargetReferenceId |> should equal targetReferenceId

            captured.StartLine |> should equal 7
            captured.EndLine |> should equal 9
            captured.MaxReferences |> should equal 250
            captured.IncludeLineText |> should equal true

            captured.ReferenceTypes
            |> should equal [| ReferenceType.Commit; ReferenceType.Promotion |]

            resolverReferenceId |> should equal (Some explicitReferenceId)
        | Error error -> Assert.Fail($"Expected annotate handler success, got: {error.Error}")

    /// Verifies that annotate handler rejects invalid repository relative paths.
    [<TestCase("C:\\repo\\src\\App.fs", "--path must be repository-relative")>]
    [<TestCase("D:/repo/src/App.fs", "--path must be repository-relative")>]
    [<TestCase("../src/App.fs", "--path must not contain traversal")>]
    [<TestCase("src/../App.fs", "--path must not contain traversal")>]
    let ``annotate handler rejects invalid repository relative paths`` path expectedError =
        let parseResult = parse [| "branch"; "annotate"; "--path"; path |]

        /// Applies annotation command options so branch command assertions can inspect the resulting request.
        let annotate (_: AnnotateParameters) : Task<GraceResult<BranchAnnotationDto>> =
            Task.FromResult(Ok(GraceReturnValue.Create sampleAnnotation correlationId))

        /// Resolves the branch target reference supplied by the CLI scenario under test.
        let resolveTargetReference (_: ReferenceId option) (_: CorrelationId) : Task<Result<CliCurrentStateCaptureResult, GraceError>> =
            Task.FromResult(Ok targetReferenceResult)

        let result = (Branch.annotateHandlerWith annotate resolveTargetReference unexpectedBranchLookup parseResult).Result

        match result with
        | Ok _ -> Assert.Fail("Expected invalid path failure.")
        | Error error -> error.Error |> should contain expectedError

    /// Verifies that annotate handler rejects invalid line range.
    [<Test>]
    let ``annotate handler rejects invalid line range`` () =
        let parseResult = parse [| "branch"; "annotate"; "--path"; "src/App.fs"; "-L"; "9,7" |]

        /// Applies annotation command options so branch command assertions can inspect the resulting request.
        let annotate (_: AnnotateParameters) : Task<GraceResult<BranchAnnotationDto>> =
            Task.FromResult(Ok(GraceReturnValue.Create sampleAnnotation correlationId))

        /// Resolves the branch target reference supplied by the CLI scenario under test.
        let resolveTargetReference (_: ReferenceId option) (_: CorrelationId) : Task<Result<CliCurrentStateCaptureResult, GraceError>> =
            Task.FromResult(Ok targetReferenceResult)

        let result = (Branch.annotateHandlerWith annotate resolveTargetReference unexpectedBranchLookup parseResult).Result

        match result with
        | Ok _ -> Assert.Fail("Expected invalid line range failure.")
        | Error error -> error.Error |> should contain "Invalid annotation line range"

    /// Verifies that annotate handler rejects explicit zero end line.
    [<Test>]
    let ``annotate handler rejects explicit zero end line`` () =
        let parseResult =
            parse
                [|
                    "branch"
                    "annotate"
                    "--path"
                    "src/App.fs"
                    "--start-line"
                    "5"
                    "--end-line"
                    "0"
                |]

        /// Applies annotation command options so branch command assertions can inspect the resulting request.
        let annotate (_: AnnotateParameters) : Task<GraceResult<BranchAnnotationDto>> =
            Task.FromResult(Ok(GraceReturnValue.Create sampleAnnotation correlationId))

        /// Resolves the branch target reference supplied by the CLI scenario under test.
        let resolveTargetReference (_: ReferenceId option) (_: CorrelationId) : Task<Result<CliCurrentStateCaptureResult, GraceError>> =
            Task.FromResult(Ok targetReferenceResult)

        let result = (Branch.annotateHandlerWith annotate resolveTargetReference unexpectedBranchLookup parseResult).Result

        match result with
        | Ok _ -> Assert.Fail("Expected explicit zero end line failure.")
        | Error error -> error.Error |> should contain "Invalid annotation line range"

    /// Verifies that annotate handler defaults omitted end line to start line.
    [<Test>]
    let ``annotate handler defaults omitted end line to start line`` () =
        withTempBranchSwitchRepo (fun () ->
            let current = Current()
            current.OwnerId <- ownerId
            current.OrganizationId <- organizationId

            /// Tracks captured changes so this scenario can assert the resulting side effect explicitly.
            let mutable captured = Unchecked.defaultof<AnnotateParameters>

            let parseResult = parse [| "branch"; "annotate"; "--path"; "src/App.fs"; "--start-line"; "5" |]

            /// Applies annotation command options so branch command assertions can inspect the resulting request.
            let annotate (parameters: AnnotateParameters) : Task<GraceResult<BranchAnnotationDto>> =
                captured <- parameters
                Task.FromResult(Ok(GraceReturnValue.Create sampleAnnotation correlationId))

            /// Resolves the branch target reference supplied by the CLI scenario under test.
            let resolveTargetReference (_: ReferenceId option) (_: CorrelationId) : Task<Result<CliCurrentStateCaptureResult, GraceError>> =
                Task.FromResult(Ok targetReferenceResult)

            let result = (Branch.annotateHandlerWith annotate resolveTargetReference unexpectedBranchLookup parseResult).Result

            match result with
            | Ok _ ->
                captured.StartLine |> should equal 5
                captured.EndLine |> should equal 5
            | Error error -> Assert.Fail($"Expected omitted end line success, got: {error.Error}"))

    /// Verifies that annotate handler rejects reference type typo.
    [<Test>]
    let ``annotate handler rejects reference type typo`` () =
        let parseResult =
            parse
                [|
                    "branch"
                    "annotate"
                    "--path"
                    "src/App.fs"
                    "--reference-types"
                    "Commit,Typo"
                |]

        /// Applies annotation command options so branch command assertions can inspect the resulting request.
        let annotate (_: AnnotateParameters) : Task<GraceResult<BranchAnnotationDto>> =
            Task.FromResult(Ok(GraceReturnValue.Create sampleAnnotation correlationId))

        /// Resolves the branch target reference supplied by the CLI scenario under test.
        let resolveTargetReference (_: ReferenceId option) (_: CorrelationId) : Task<Result<CliCurrentStateCaptureResult, GraceError>> =
            Task.FromResult(Ok targetReferenceResult)

        let result = (Branch.annotateHandlerWith annotate resolveTargetReference unexpectedBranchLookup parseResult).Result

        match result with
        | Ok _ -> Assert.Fail("Expected invalid Reference type failure.")
        | Error error -> error.Error |> should contain "Unknown Reference type"

    /// Verifies that human output is span grouped with requested line numbers and text.
    [<Test>]
    let ``human output is span grouped with requested line numbers and text`` () =
        let parseResult = parse [| "branch"; "annotate"; "--path"; "src/App.fs"; "--show"; "both" |]

        /// Defines a test helper for used by the CLI branch scenario.
        let _, output =
            captureOutput (fun () ->
                Branch.renderBranchAnnotationHumanOutput parseResult Branch.Both sampleAnnotation
                0)

        output |> should contain "Lines 7-8"
        output |> should contain "Line 9"
        output |> should contain "Last changed Reference"
        output |> should contain "Introduced Reference"
        output |> should contain "boundary-1"
        output |> should contain "7"
        output |> should contain "let one = 1"
        output |> should contain "9"
        output |> should contain "let three = 3"

    /// Verifies that show introduced suppresses last changed human label.
    [<Test>]
    let ``show introduced suppresses last changed human label`` () =
        let parseResult = parse [| "branch"; "annotate"; "--path"; "src/App.fs"; "--show"; "introduced" |]

        /// Defines a test helper for used by the CLI branch scenario.
        let _, output =
            captureOutput (fun () ->
                Branch.renderBranchAnnotationHumanOutput parseResult Branch.Introduced sampleAnnotation
                0)

        output |> should contain "Introduced Reference"

        output |> should not' (contain "Last changed Reference")

    /// Verifies that json output remains a single grace result document and skips human spans.
    [<Test>]
    let ``json output remains a single Grace result document and skips human spans`` () =
        let parseResult =
            parse
                [|
                    "--output"
                    "Json"
                    "branch"
                    "annotate"
                    "--path"
                    "src/App.fs"
                    "--show"
                    "introduced"
                |]

        /// Verifies that the CLI branch scenario exits with the expected process status.
        let exitCode, output =
            captureOutput (fun () ->
                let result = Ok(GraceReturnValue.Create sampleAnnotation correlationId)
                let rendered = Common.renderOutput parseResult result
                Branch.renderBranchAnnotationHumanOutput parseResult Branch.Introduced sampleAnnotation
                rendered)

        exitCode |> should equal 0

        output |> should not' (contain "Introduced Reference")

        use document = JsonDocument.Parse(output)

        document.RootElement.ValueKind |> should equal JsonValueKind.Object

        document.RootElement.GetProperty("ReturnValue").GetProperty("Path").GetString()
        |> should equal "src/App.fs"

    /// Verifies that list contents json includes full dual hashes regardless of human display flags.
    [<Test>]
    let ``list contents json includes full dual hashes regardless of human display flags`` () =
        /// Asserts that json contains full dual hashes matches the expected contract.
        let assertJsonContainsFullDualHashes (parseResult: System.CommandLine.ParseResult) =
            parseResult.Errors.Count |> should equal 0

            /// Verifies that the CLI branch scenario exits with the expected process status.
            let exitCode, output =
                captureOutput (fun () ->
                    let result = Ok(GraceReturnValue.Create [| branchDirectoryWithFile () |] correlationId)
                    Common.renderOutput parseResult result)

            exitCode |> should equal 0

            use document = JsonDocument.Parse(output)
            let directory = document.RootElement.GetProperty("ReturnValue")[0]

            directory.GetProperty("Sha256Hash").GetString()
            |> should equal $"{directorySha256Hash}"

            directory.GetProperty("Blake3Hash").GetString()
            |> should equal $"{directoryBlake3Hash}"

            let file = directory.GetProperty("Files")[0]

            file.GetProperty("Sha256Hash").GetString() |> should equal $"{fileSha256Hash}"

            file.GetProperty("Blake3Hash").GetString() |> should equal $"{fileBlake3Hash}"

        let fullHashesParseResult =
            parse
                [|
                    "--output"
                    "Json"
                    "branch"
                    "list-contents"
                    "--full-hashes"
                    "--show-sha256"
                |]

        assertJsonContainsFullDualHashes fullHashesParseResult

    /// Captures plain console text at a width that keeps every row on one line.
    let private captureWideText (action: unit -> unit) =
        let _, output =
            captureOutput (fun () ->
                AnsiConsole.Profile.Width <- 400
                action ()
                0)

        System.Text.RegularExpressions.Regex.Replace(output, @"\x1b\[[0-9;]*m", String.Empty)

    /// A failed status read logs the complete GraceError, including its properties, with each bracket printed once.
    [<Test>]
    let ``branch status prints brackets once in an error and its properties`` () =
        let error = GraceError.Create "Cannot read app/[id].tsx." correlationId
        error.enhance ("Path", "app/[[copy]]/my%20file") |> ignore

        let output = captureWideText (fun () -> Branch.logStatusError error)

        output |> should contain "Error: Cannot read app/[id].tsx."
        output |> should contain "Path: app/[[copy]]/my%20file"
        output |> should contain $"CorrelationId: {correlationId}"

    /// An exception during status keeps a message that contains a closing markup tag.
    [<Test>]
    let ``branch status prints brackets once in an exception message`` () =
        let response = ExceptionResponse.Create(InvalidOperationException("Status failed [id] [/]"))
        let output = captureWideText (fun () -> Branch.logStatusError response)

        output |> should contain "Message: Status failed [id] [/]"

    /// Both switch failure paths show the original message and include details only in Verbose mode.
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    [<TestCase("Verbose")>]
    let ``switch prints bracketed errors without changing the exit code`` (mode: string) =
        let parseResult = parse [| "--output"; mode; "branch"; "switch"; "--to-branch-name"; "main" |]

        let error = GraceError.Create "Cannot switch to [id] [/] my%20file." correlationId

        let output = captureWideText (fun () -> Branch.reportSwitchError parseResult error |> should equal -1)

        if mode = "Verbose" then
            output |> should contain "Error: Cannot switch to [id] [/] my%20file."

            output |> should contain $"CorrelationId: {correlationId}"
        else
            output.TrimEnd() |> should equal "Cannot switch to [id] [/] my%20file."

    /// Verifies that list-contents prints brackets in a RelativePath and a file name as typed.
    [<Test>]
    let ``list contents prints square brackets in paths and file names`` () =
        let parseResult = parse [| "branch"; "list-contents" |]
        let file = FileVersion.CreateWithHashes "app/[slug]/[id].tsx" fileSha256Hash fileBlake3Hash String.Empty false 123L

        let directoryVersion = branchDirectoryWithFile ()
        directoryVersion.RelativePath <- "app/[slug]"
        directoryVersion.Files <- List<FileVersion>([| file |])

        let output = captureWideText (fun () -> Branch.printContents parseResult [| directoryVersion |])

        output |> should contain "/app/[slug] "
        output |> should contain "|- [id].tsx"

    /// Runs the recursive size command with a made-up SDK result and returns its exit code and complete stdout.
    let private runRecursiveSize (outputMode: string) (result: GraceResult<int64>) =
        let parsed = GraceCommand.fullRootCommand.Value.Parse(withIds [| "branch"; "get-recursive-size"; "--output"; outputMode |])

        Assert.That(parsed.Errors, Is.Empty)
        let action = Branch.GetRecursiveSize(fun _ -> Task.FromResult result)

        captureOutput (fun () ->
            AnsiConsole.Profile.Width <- 400
            action.InvokeAsync(parsed, CancellationToken.None).GetAwaiter().GetResult())

    /// A successful Json result is one document that still holds the size, with no text around it.
    [<Test>]
    let ``recursive size json success is one document`` () =
        let exitCode, output = runRecursiveSize "Json" (Ok(GraceReturnValue.Create 1234567L correlationId))

        exitCode |> should equal 0
        use document = JsonDocument.Parse(output)

        document.RootElement.GetProperty("ReturnValue").GetInt64()
        |> should equal 1234567L

        document.RootElement.GetProperty("CorrelationId").GetString()
        |> should equal correlationId

    /// A failed Json result is one document that holds the original error, even when the error looks like formatting.
    [<TestCase("Cannot read app/my%20file.")>]
    [<TestCase("Cannot read [red]file[/] in app/[id].tsx.")>]
    let ``recursive size json failure is one document with the original error`` (message: string) =
        let error = GraceError.Create message correlationId
        error.enhance ("Path", "app/[[copy]]/a%2Fb") |> ignore

        let exitCode, output = runRecursiveSize "Json" (Error error)

        exitCode |> should equal -1
        use document = JsonDocument.Parse(output)

        document.RootElement.GetProperty("Error").GetString() |> should equal message

        document.RootElement.GetProperty("CorrelationId").GetString()
        |> should equal correlationId

        output |> should contain "app/[[copy]]/a%2Fb"

    /// People still see the size, and the whole error with brackets and percent signs as typed.
    [<TestCase("Normal")>]
    [<TestCase("Minimal")>]
    [<TestCase("Verbose")>]
    let ``recursive size text output shows the size and the error as typed`` (outputMode: string) =
        let successCode, success = runRecursiveSize outputMode (Ok(GraceReturnValue.Create 1234567L correlationId))
        successCode |> should equal 0

        success |> should contain $"Total file size: {1234567L:N0}"

        let message = "Cannot read [red]file[/] in app/[id]/my%20file."
        let failureCode, failure = runRecursiveSize outputMode (Error(GraceError.Create message correlationId))
        failureCode |> should equal -1

        failure |> should contain $"Error: {message}"
        failure |> should contain $"CorrelationId: {correlationId}"

    /// Verifies that the References table prints brackets in a message as typed, including text that looks like a closing tag.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    let ``reference table prints square brackets in messages`` (outputMode: string) =
        let parseResult = parse [| "--output"; outputMode; "branch"; "get-commits" |]

        let messages = [| "[WIP] fix login"; "done [/]" |]

        let references =
            messages
            |> Array.map (fun message -> { referenceDto (ReferenceId.NewGuid()) with ReferenceText = ReferenceText message })

        let output =
            captureWideText (fun () ->
                let table = Branch.createReferenceTable parseResult references
                Branch.printReferenceTable table references "sample-branch" "Commits")

        for message in messages do
            output |> should contain message

    /// Verifies that a missing message or Branch name prints as empty text instead of failing.
    [<Test>]
    let ``reference table prints a missing message and Branch name as empty text`` () =
        let parseResult = parse [| "branch"; "get-commits" |]

        let references =
            [|
                { referenceDto (ReferenceId.NewGuid()) with ReferenceText = Unchecked.defaultof<ReferenceText> }
            |]

        let output =
            captureWideText (fun () ->
                let table = Branch.createReferenceTable parseResult references
                Branch.printReferenceTable table references Unchecked.defaultof<BranchName> "Commits")

        output |> should contain "Commits in branch :"
        output |> should contain "Returned 1 rows."

    /// Verifies that select output remains one machine readable document and skips human spans.
    [<Test>]
    let ``select output remains one machine readable document and skips human spans`` () =
        let parseResult =
            parse
                [|
                    "branch"
                    "annotate"
                    "--path"
                    "src/App.fs"
                    "--show"
                    "introduced"
                    "--select"
                    "Path"
                |]

        /// Verifies that the CLI branch scenario exits with the expected process status.
        let exitCode, output =
            captureOutput (fun () ->
                let result = Ok(GraceReturnValue.Create sampleAnnotation correlationId)
                let rendered = Common.renderOutput parseResult result
                Branch.renderBranchAnnotationHumanOutput parseResult Branch.Introduced sampleAnnotation
                rendered)

        exitCode |> should equal 0

        output |> should not' (contain "Introduced Reference")

        output |> should not' (contain "Branch annotation for")

        use document = JsonDocument.Parse(output)

        document.RootElement.ValueKind |> should equal JsonValueKind.String

        document.RootElement.GetString() |> should equal "src/App.fs"

    /// Builds one Reference in the listed Branch, created the given number of minutes after a fixed time.
    let private listedReference referenceType (text: string) minutes =
        { referenceDto (ReferenceId.NewGuid()) with
            BranchId = branchId
            ReferenceType = referenceType
            ReferenceText = ReferenceText text
            CreatedAt = Instant.FromUtc(2026, 1, 1, 0, 0) + Duration.FromMinutes(int64 minutes)
        }

    /// Merges the References as get-checkpoints does and renders them, without the full command line, configuration, or a server.
    let private renderCheckpoints outputFormat maxCount checkpoints commits =
        let command = System.CommandLine.Command("get-checkpoints")
        command.Options.Add(Common.Options.output)
        let parseResult = command.Parse([| "--output"; outputFormat |])

        captureOutput (fun () ->
            let references = Branch.newestCheckpointsAndCommits maxCount checkpoints commits
            let branch = { BranchDto.Default with BranchId = branchId; BranchName = BranchName "small-branch" }

            Ok(GraceReturnValue.Create (branch, references) correlationId)
            |> Branch.renderReferencesOutput parseResult "Checkpoints")

    /// Reads the ReferenceIds, in order, from the (BranchDto, ReferenceDto array) pair in JSON output.
    let private jsonReferenceIds (output: string) =
        use document = JsonDocument.Parse(output)
        let returnValue = document.RootElement.GetProperty("ReturnValue")

        returnValue.GetArrayLength() |> should equal 2

        returnValue[0].GetProperty("BranchId").GetGuid() |> should equal branchId

        returnValue[1].EnumerateArray()
        |> Seq.map (fun reference -> reference.GetProperty("ReferenceId").GetGuid())
        |> Seq.toArray

    /// Verifies that a Branch with fewer References than max-count lists all of them, newest first.
    [<Test>]
    let ``get-checkpoints lists one checkpoint and one commit newest first`` () =
        let checkpoint = listedReference ReferenceType.Checkpoint "older-checkpoint" 1
        let commit = listedReference ReferenceType.Commit "newer-commit" 2

        let jsonExitCode, json = renderCheckpoints "Json" 30 [| checkpoint |] [| commit |]
        jsonExitCode |> should equal 0

        jsonReferenceIds json
        |> should equal [| commit.ReferenceId; checkpoint.ReferenceId |]

        let exitCode, text = renderCheckpoints "Normal" 30 [| checkpoint |] [| commit |]
        exitCode |> should equal 0
        text |> should contain "Returned 2 rows."

        // The table can wrap text at a hyphen, so compare the first word of each message.
        let commitPosition = text.IndexOf("newer", StringComparison.Ordinal)
        let checkpointPosition = text.IndexOf("older", StringComparison.Ordinal)
        commitPosition |> should be (greaterThan -1)

        checkpointPosition |> should be (greaterThan commitPosition)

    /// Verifies that a Branch with no checkpoints or commits lists nothing and succeeds.
    [<Test>]
    let ``get-checkpoints returns an empty list for a Branch with none`` () =
        let jsonExitCode, json = renderCheckpoints "Json" 30 [||] [||]
        jsonExitCode |> should equal 0
        jsonReferenceIds json |> should be Empty

        let exitCode, text = renderCheckpoints "Normal" 30 [||] [||]
        exitCode |> should equal 0
        text |> should contain "Returned 0 rows."

    /// Verifies that max-count limits the merged list, not each kind of Reference, and keeps the newest.
    [<Test>]
    let ``get-checkpoints returns exactly max-count newest checkpoints and commits`` () =
        let checkpoints =
            [| 1; 4; 5 |]
            |> Array.map (listedReference ReferenceType.Checkpoint "checkpoint")

        let commits = [| 2; 3; 6 |] |> Array.map (listedReference ReferenceType.Commit "commit")

        let exitCode, json = renderCheckpoints "Json" 3 checkpoints commits
        exitCode |> should equal 0

        jsonReferenceIds json
        |> should
            equal
            [|
                commits[2].ReferenceId
                checkpoints[2].ReferenceId
                checkpoints[1].ReferenceId
            |]

    /// In-memory stand-ins for what `grace branch create` reads and writes when it selects the new Branch.
    type private CreatedBranchState(status: GraceStatus option) =
        /// The Branch in the last configuration written.
        member val SavedBranch: (BranchId * BranchName) option = None with get, set
        /// The remote-event boundaries, by repository and Branch.
        member val Boundaries = Dictionary<struct (RepositoryId * BranchId), ReferenceMaterializationBoundaryDto>()
        /// The boundary requests sent to the server.
        member val Requests = List<ResolveReferenceEventBoundaryParameters>()

        /// Builds operations whose server answers with the given function.
        member this.Operations answer : Branch.CreatedBranchOperations =
            {
                SaveConfiguration = fun configuration -> this.SavedBranch <- Some(configuration.BranchId, configuration.BranchName)
                ReadLocalStatus = fun () -> Task.FromResult status
                ReadBoundary =
                    fun repositoryId branchId ->
                        match this.Boundaries.TryGetValue(struct (repositoryId, branchId)) with
                        | true, boundary -> Task.FromResult(Some boundary)
                        | _ -> Task.FromResult None
                ResolveBoundary =
                    fun parameters ->
                        this.Requests.Add parameters
                        Task.FromResult(answer parameters)
                EstablishBoundary =
                    fun _ boundary _ ->
                        this.Boundaries.Add(struct (boundary.RepositoryId, boundary.BranchId), boundary)
                        Task.FromResult boundary
            }

    /// The local root that `grace repository init` saved on the first Branch. The new Branch's base has a different root.
    let private initializedStatus =
        { GraceStatus.Default with
            RootDirectoryId = Guid.Parse("16490000-0000-4000-8000-000000000001")
            RootDirectorySha256Hash = Sha256Hash "initialized-sha256"
            RootDirectoryBlake3Hash = Blake3Hash "initialized-blake3"
        }

    /// Builds the boundary that pairs the initialized local root with a cursor on one Branch.
    let private initializedBoundary boundaryBranchId cursor =
        { ReferenceMaterializationBoundaryDto.Default with
            RepositoryId = repositoryId
            BranchId = boundaryBranchId
            DirectoryId = initializedStatus.RootDirectoryId
            Sha256Hash = initializedStatus.RootDirectorySha256Hash
            Blake3Hash = initializedStatus.RootDirectoryBlake3Hash
            EventCursor = cursor
        }

    /// Selects a new Branch named dev from a folder on another Branch.
    let private selectDev (operations: Branch.CreatedBranchOperations) devBranchId =
        let configuration =
            GraceConfiguration(OwnerId = ownerId, OrganizationId = organizationId, RepositoryId = repositoryId, BranchId = branchId, BranchName = "main")

        (Branch.selectCreatedBranch operations configuration devBranchId "dev" correlationId CancellationToken.None).GetAwaiter().GetResult()

    /// Verifies that the new Branch gets the boundary Watch requires at startup, for the root already on disk.
    [<Test>]
    let ``branch create gives the new Branch a boundary for the current local root`` () =
        let devBranchId = Guid.NewGuid()
        let state = CreatedBranchState(Some initializedStatus)
        let mainBoundary = initializedBoundary branchId "main-cursor"
        state.Boundaries.Add(struct (repositoryId, branchId), mainBoundary)

        let result = selectDev (state.Operations(fun _ -> Ok(GraceReturnValue.Create (initializedBoundary devBranchId "dev-cursor") correlationId))) devBranchId

        Assert.That(Result.isOk result, Is.True)
        Assert.That(state.SavedBranch, Is.EqualTo(Some(devBranchId, BranchName "dev")))
        Assert.That(state.Boundaries.ContainsKey(struct (repositoryId, devBranchId)), Is.True, "The new Branch has no remote-event boundary.")
        Assert.That(state.Boundaries[struct (repositoryId, devBranchId)], Is.EqualTo(initializedBoundary devBranchId "dev-cursor"))
        Assert.That(state.Boundaries[struct (repositoryId, branchId)], Is.EqualTo mainBoundary)

        let request = Seq.exactlyOne state.Requests
        Assert.That(request.RepositoryId, Is.EqualTo(string repositoryId))
        Assert.That(request.BranchId, Is.EqualTo(string devBranchId))
        Assert.That(request.DirectoryVersionId, Is.EqualTo initializedStatus.RootDirectoryId)
        Assert.That(request.Sha256Hash, Is.EqualTo initializedStatus.RootDirectorySha256Hash)
        Assert.That(request.Blake3Hash, Is.EqualTo initializedStatus.RootDirectoryBlake3Hash)

    /// Verifies that a failed lookup, or an answer for another Branch, is reported and stores no boundary.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``branch create reports when the new Branch gets no boundary`` answersForAnotherBranch =
        let devBranchId = Guid.NewGuid()
        let state = CreatedBranchState(Some initializedStatus)

        let answer _ =
            if answersForAnotherBranch then
                Ok(GraceReturnValue.Create (initializedBoundary branchId "main-cursor") correlationId)
            else
                Error(GraceError.Create "synthetic lookup failure" correlationId)

        match selectDev (state.Operations answer) devBranchId with
        | Ok() -> Assert.Fail("Branch create reported success without a boundary.")
        | Error error ->
            Assert.That(error.Error, Does.Contain "was created and selected")
            Assert.That(state.SavedBranch, Is.EqualTo(Some(devBranchId, BranchName "dev")))
            Assert.That(state.Boundaries, Is.Empty)

    /// Verifies that a folder with no saved root still selects the new Branch, without asking the server for a boundary.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``branch create without a local root only selects the new Branch`` hasEmptyStatus =
        let devBranchId = Guid.NewGuid()
        let state = CreatedBranchState(if hasEmptyStatus then Some GraceStatus.Default else None)
        let result = selectDev (state.Operations(fun _ -> failwith "No boundary should be requested.")) devBranchId

        Assert.That(Result.isOk result, Is.True)
        Assert.That(state.SavedBranch, Is.EqualTo(Some(devBranchId, BranchName "dev")))
        Assert.That(state.Boundaries, Is.Empty)

    /// Verifies that repeating a create with the same BranchId keeps the cursor already saved for that Branch.
    [<Test>]
    let ``branch create keeps a boundary the Branch already has`` () =
        let devBranchId = Guid.NewGuid()
        let state = CreatedBranchState(Some initializedStatus)
        let existing = initializedBoundary devBranchId "existing-cursor"
        state.Boundaries.Add(struct (repositoryId, devBranchId), existing)
        let result = selectDev (state.Operations(fun _ -> failwith "No boundary should be requested.")) devBranchId

        Assert.That(Result.isOk result, Is.True)
        Assert.That(state.Boundaries[struct (repositoryId, devBranchId)], Is.EqualTo existing)
