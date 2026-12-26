namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open Grace.Shared.Parameters.Library
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Library
open NUnit.Framework
open Spectre.Console
open System
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Tests catalog command request construction without changing global SDK clients or invoking a server.
[<NonParallelizable>]
module LibraryCommandTests =

    /// Keeps human output explicit about rejection, unknown acceptance, incomplete accepted application and finished filenames.
    [<TestCase("completed", "completed");
      TestCase("rejected", "rejected");
      TestCase("ambiguous", "ambiguous");
      TestCase("acceptedButObstructed", "local application is incomplete")>]
    let ``rename human output distinguishes every retained outcome`` outcome expected =
        let typedOutcome =
            match outcome with
            | "completed" -> LibrarySynchronization.RenameOutcome.Completed
            | "rejected" -> LibrarySynchronization.RenameOutcome.Rejected LibraryOperation.RejectionCode.SlotOccupied
            | "ambiguous" -> LibrarySynchronization.RenameOutcome.Ambiguous(Some "detail")
            | _ -> LibrarySynchronization.RenameOutcome.AcceptedButObstructed(Some "detail")

        let result: LibrarySynchronization.RenameResult =
            { OperationId = Guid.NewGuid(); SourcePath = "Library/a.txt"; TargetPath = "Library/b.txt"; Outcome = typedOutcome }

        let message = LibraryCommand.renameMessage result
        Assert.That(message, Does.Contain(expected))
        let output = LibraryCommand.renameOutput result
        Assert.That(output.Outcome, Is.EqualTo(outcome))
        Assert.That(output.ReasonCode, Is.EqualTo(if outcome = "rejected" then Some RejectionReason.SlotOccupied else None))

        Assert.That(
            output.Diagnostic,
            Is.EqualTo(
                if outcome = "ambiguous"
                   || outcome = "acceptedButObstructed" then
                    Some "detail"
                else
                    None
            )
        )

        if outcome <> "completed" then
            Assert.That(message, Does.Not.Contain("completed:"))

    /// A rename that one run didn't finish because sync reached its page limit isn't described as obstructed.
    [<Test>]
    let ``rename stopped by the page limit doesn't ask the user to resolve an obstruction`` () =
        let result: LibrarySynchronization.RenameResult =
            {
                OperationId = Guid.NewGuid()
                SourcePath = "Library/a.txt"
                TargetPath = "Library/b.txt"
                Outcome = LibrarySynchronization.RenameOutcome.AcceptedButObstructed(Some LibrarySynchronization.renameCatchingUpDiagnostic)
            }

        let message = LibraryCommand.renameMessage result

        Assert.That((LibraryCommand.renameOutput result).Outcome, Is.EqualTo("acceptedButObstructed"))

        Assert.That(message, Does.Contain("local application is incomplete"))
        Assert.That(message, Does.Not.Contain("Resolve the obstruction"))
        Assert.That(message, Does.Contain("rerun the same command"))

    /// Supplies fixed repository scope independent of the current working copy.
    let private ownerId = Guid.Parse "a866eac9-c4aa-496b-aef7-851cc9dbe059"
    let private organizationId = Guid.Parse "d9be512f-c4a0-48d7-ae24-9e383dfeab1f"
    let private repositoryId = Guid.Parse "522c661e-445b-435c-a092-d073d903083f"
    let private correlationId = "library-command-options"

    /// Parses the actual command with explicit scope and the chosen optional arguments.
    let private parse verb options =
        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                Array.concat [ [|
                                   "library"
                                   verb
                                   "shared/docs"
                                   "--owner-id"
                                   string ownerId
                                   "--organization-id"
                                   string organizationId
                                   "--repository-id"
                                   string repositoryId
                                   "--correlation-id"
                                   correlationId
                               |]
                               options ]
            )

        Assert.That(parsed.Errors.Count, Is.Zero)
        parsed

    /// Supplies one fetched catalog version that is deliberately distinct from an explicit version.
    let private catalog () =
        {
            RepositoryId = repositoryId
            Version = Guid.NewGuid()
            Libraries = [| "shared/docs" |]
            CreatedAt = getCurrentInstant ()
            CreatedBy = "test"
            PreviousVersion = None
        }

    /// Requires catalog reads and mutations to use the same explicitly selected repository scope.
    let private assertScope (parameters: LibraryParameters) =
        Assert.That(parameters.OwnerId, Is.EqualTo(string ownerId))
        Assert.That(parameters.OrganizationId, Is.EqualTo(string organizationId))
        Assert.That(parameters.RepositoryId, Is.EqualTo(string repositoryId))
        Assert.That(parameters.CorrelationId, Is.EqualTo(correlationId))

    /// Returns the server's ordinary accepted or stale catalog outcome unchanged to the handler.
    let private response catalog operationId outcome reason : GraceResult<LibraryCatalogChangeResultDto> =
        Ok(
            GraceReturnValue.Create
                { OperationId = operationId; Outcome = outcome; LibraryCatalog = catalog; ReasonCode = reason; RecordedAt = getCurrentInstant () }
                correlationId
        )

    /// Covers an omitted and an explicit version and ID, each through both actual parsed command verbs. The handler
    /// resolves the version, the ID and the verb independently, so the cases pair every value with every other.
    [<TestCase("add", false, false)>]
    [<TestCase("add", true, true)>]
    [<TestCase("remove", false, true)>]
    [<TestCase("remove", true, false)>]
    let ``catalog mutation uses one selected version and one operation identity`` verb explicitVersion explicitId =
        task {
            let catalog = catalog ()
            let suppliedVersion, suppliedId, generatedId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

            let options =
                Array.concat [ (if explicitVersion then
                                    [|
                                        "--expected-version"
                                        string suppliedVersion
                                    |]
                                else
                                    [||])
                               (if explicitId then
                                    [|
                                        "--operation-id"
                                        string suppliedId
                                    |]
                                else
                                    [||]) ]

            let parsed = parse verb options
            let mutable lookups, generated, additions, removals = 0, 0, 0, 0
            let expectedVersion = if explicitVersion then suppliedVersion else catalog.Version
            let expectedId = if explicitId then suppliedId else generatedId

            /// Counts invocation-local identity creation separately from server calls.
            let newId () =
                generated <- generated + 1
                generatedId

            /// Verifies the optional read carries the actual parsed scope.
            let getCatalog parameters =
                lookups <- lookups + 1
                assertScope parameters
                Task.FromResult(Ok(GraceReturnValue.Create catalog correlationId))

            /// Checks all mutation preconditions without substituting a different test-only request builder.
            let assertMutation (parameters: LibraryParameters) (path: string) (version: Guid) (id: Guid) =
                assertScope parameters
                Assert.That(path, Is.EqualTo("shared/docs"))
                Assert.That(version, Is.EqualTo(expectedVersion))
                Assert.That(id, Is.EqualTo(expectedId))

            /// Records the single add request selected by the command.
            let add (parameters: AddLibraryParameters) =
                additions <- additions + 1
                assertMutation parameters parameters.LibraryPath parameters.ExpectedVersion parameters.OperationId
                Task.FromResult(response catalog parameters.OperationId OutcomeKind.Accepted None)

            /// Records the single remove request selected by the command.
            let remove (parameters: RemoveLibraryParameters) =
                removals <- removals + 1
                assertMutation parameters parameters.LibraryPath parameters.ExpectedVersion parameters.OperationId
                Task.FromResult(response catalog parameters.OperationId OutcomeKind.Accepted None)

            let! actual = LibraryCommand.changeLibraryHandlerWith newId getCatalog add remove (verb = "add") parsed
            Assert.That(lookups, Is.EqualTo(if explicitVersion then 0 else 1))
            Assert.That(generated, Is.EqualTo(if explicitId then 0 else 1))
            Assert.That(additions, Is.EqualTo(if verb = "add" then 1 else 0))
            Assert.That(removals, Is.EqualTo(if verb = "remove" then 1 else 0))

            match actual with
            | Ok value -> Assert.That(value.ReturnValue.OperationId, Is.EqualTo(expectedId))
            | Error error -> Assert.Fail(error.Error)
        }

    /// A failed lookup must prevent both kinds of mutation and preserve the actual SDK error.
    [<TestCase("add")>]
    let ``catalog lookup failure aborts before mutation`` verb =
        task {
            let error = GraceError.Create "lookup denied" correlationId
            let mutable lookups, mutations = 0, 0

            /// Returns an observable failed lookup under the selected repository scope.
            let getCatalog parameters =
                lookups <- lookups + 1
                assertScope parameters
                Task.FromResult(Error error)

            /// Fails the test if a lookup error is ignored by the command.
            let mutate _ =
                mutations <- mutations + 1
                Task.FromResult(response (catalog ()) Guid.Empty OutcomeKind.Accepted None)

            let! actual = LibraryCommand.changeLibraryHandlerWith Guid.NewGuid getCatalog mutate mutate (verb = "add") (parse verb [||])
            Assert.That(lookups, Is.EqualTo(1))
            Assert.That(mutations, Is.Zero)

            match actual with
            | Error actual -> Assert.That(actual, Is.SameAs(error))
            | Ok _ -> Assert.Fail("Lookup failure must remain an error.")
        }

    /// A catalog change between lookup and mutation stays visible as stale with no reread or retry.
    [<TestCase("remove")>]
    let ``stale catalog response returns unchanged without retrying the request`` verb =
        task {
            let selected = catalog ()
            let newer = { selected with Version = Guid.NewGuid() }
            let id = Guid.NewGuid()
            let stale = response newer id OutcomeKind.Rejected (Some OutcomeKind.StalePolicy)
            let mutable lookups, mutations, generated = 0, 0, 0

            /// Supplies exactly the old catalog version before the server changes it.
            let getCatalog _ =
                lookups <- lookups + 1
                Task.FromResult(Ok(GraceReturnValue.Create selected correlationId))

            /// Generates the sole operation identity used by this invocation.
            let newId () =
                generated <- generated + 1
                id

            /// Verifies the stale request was sent using the fetched version, not the newer response catalog.
            let check (version: Guid) (operationId: Guid) =
                mutations <- mutations + 1
                Assert.That(version, Is.EqualTo(selected.Version))
                Assert.That(operationId, Is.EqualTo(id))
                Task.FromResult stale

            let! actual =
                LibraryCommand.changeLibraryHandlerWith
                    newId
                    getCatalog
                    (fun parameters -> check parameters.ExpectedVersion parameters.OperationId)
                    (fun parameters -> check parameters.ExpectedVersion parameters.OperationId)
                    (verb = "add")
                    (parse verb [||])

            Assert.That(actual, Is.EqualTo(stale))
            Assert.That(lookups, Is.EqualTo(1))
            Assert.That(mutations, Is.EqualTo(1))
            Assert.That(generated, Is.EqualTo(1))
        }

    /// Explicit empty GUIDs retain server validation semantics rather than becoming implicit defaults.
    [<TestCase("add")>]
    let ``explicit zero GUID values do not trigger lookup or identity generation`` verb =
        task {
            let mutable lookups, generated, mutations = 0, 0, 0
            let error = GraceError.Create "server rejects explicit zero" correlationId

            /// Detects accidental replacement of an explicitly supplied empty operation identity.
            let newId () =
                generated <- generated + 1
                Guid.NewGuid()

            /// Detects accidental lookup for an explicitly supplied empty expected version.
            let getCatalog _ =
                lookups <- lookups + 1
                Task.FromResult(Ok(GraceReturnValue.Create (catalog ()) correlationId))

            /// Records that the exact explicit invalid values reach the existing server validation boundary.
            let check (version: Guid) (id: Guid) =
                mutations <- mutations + 1
                Assert.That(version, Is.EqualTo(Guid.Empty))
                Assert.That(id, Is.EqualTo(Guid.Empty))
                Task.FromResult(Error error)

            let! actual =
                LibraryCommand.changeLibraryHandlerWith
                    newId
                    getCatalog
                    (fun parameters -> check parameters.ExpectedVersion parameters.OperationId)
                    (fun parameters -> check parameters.ExpectedVersion parameters.OperationId)
                    (verb = "add")
                    (parse
                        verb
                        [|
                            "--expected-version"
                            string Guid.Empty
                            "--operation-id"
                            string Guid.Empty
                        |])

            Assert.That(lookups, Is.Zero)
            Assert.That(generated, Is.Zero)
            Assert.That(mutations, Is.EqualTo(1))

            match actual with
            | Error actual -> Assert.That(actual, Is.SameAs(error))
            | Ok _ -> Assert.Fail("Server rejection must remain visible.")
        }

    /// Renders one synthetic reply and returns the exit code and everything printed, without calling a server.
    let private capture (render: unit -> int) =
        let savedOut, savedConsole = Console.Out, AnsiConsole.Console
        use output = new StringWriter()

        try
            Console.SetOut output

            let settings =
                AnsiConsoleSettings(Ansi = AnsiSupport.No, Out = AnsiConsoleOutput output, Enrichment = ProfileEnrichment(UseDefaultEnrichers = false))

            AnsiConsole.Console <- AnsiConsole.Create settings
            let exitCode = render ()
            exitCode, output.ToString()
        finally
            Console.SetOut savedOut
            AnsiConsole.Console <- savedConsole

    /// Renders an add or remove reply through the renderer its command uses.
    let private captureChange verb options outcome reason =
        let parsed = parse verb options
        capture (fun () -> LibraryCommand.renderCatalogChange (verb = "add") parsed (response (catalog ()) (Guid.NewGuid()) outcome reason))

    /// Issue #2043: the server sends a refusal as a successful reply, so the command must explain it and fail.
    [<Test>]
    let ``refused catalog change prints the reason and fails``
        ([<Values("add", "remove")>] verb: string)
        ([<Values("Normal", "Minimal", "Verbose")>] format: string)
        =
        let exitCode, output = captureChange verb [| "--output"; format |] OutcomeKind.Rejected (Some CatalogRejectionReason.LibraryOverlap)
        Assert.That(output, Does.Contain(CatalogRejectionReason.LibraryOverlap))
        Assert.That(output, Does.Contain("shared/docs"))
        Assert.That(exitCode, Is.Not.Zero)

    /// Scripts keep the complete reply on stdout and can see the refusal in the exit code.
    [<TestCase("add")>]
    [<TestCase("remove")>]
    let ``refused catalog change keeps its JSON reply and fails`` verb =
        let exitCode, output = captureChange verb [| "--output"; "Json" |] OutcomeKind.Rejected (Some CatalogRejectionReason.SlotOccupied)
        use json = JsonDocument.Parse output
        let reply = json.RootElement.GetProperty "ReturnValue"
        Assert.That(reply.GetProperty("Outcome").GetString(), Is.EqualTo(OutcomeKind.Rejected))
        Assert.That(reply.GetProperty("ReasonCode").GetString(), Is.EqualTo(CatalogRejectionReason.SlotOccupied))
        Assert.That(exitCode, Is.Not.Zero)

    /// An accepted change must not be reported as a failure in any output format.
    [<Test>]
    let ``accepted catalog change succeeds`` ([<Values("Normal", "Minimal", "Verbose", "Json")>] format: string) =
        let exitCode, output = captureChange "add" [| "--output"; format |] OutcomeKind.Accepted None
        Assert.That(exitCode, Is.Zero)
        Assert.That(output, Does.Not.Contain("was not added"))

    /// Issue #2043: list and get print each Library path on its own line outside JSON output.
    [<Test>]
    let ``catalog reads print every Library path`` ([<Values("list", "get")>] verb: string) ([<Values("Normal", "Minimal", "Verbose")>] format: string) =
        let paths =
            if verb = "list" then
                [| "assets/[raw]"; "shared/docs" |]
            else
                [| "shared/docs" |]

        let arguments =
            Array.concat [ [| "library"; verb |]
                           (if verb = "get" then paths else [||])
                           [| "--output"; format |] ]

        let parsed = GraceCommand.fullRootCommand.Value.Parse arguments
        Assert.That(parsed.Errors.Count, Is.Zero)
        let reply = Ok(GraceReturnValue.Create { catalog () with Libraries = paths } correlationId)
        let exitCode, output = capture (fun () -> LibraryCommand.renderCatalog parsed reply)
        Assert.That(output.Split(Environment.NewLine), Is.SupersetOf(paths))
        Assert.That(exitCode, Is.Zero)

    /// The path lines must not break the single JSON document that scripts read.
    [<Test>]
    let ``catalog read keeps one JSON document`` () =
        let parsed =
            GraceCommand.fullRootCommand.Value.Parse(
                [|
                    "library"
                    "list"
                    "--output"
                    "Json"
                |]
            )

        let exitCode, output = capture (fun () -> LibraryCommand.renderCatalog parsed (Ok(GraceReturnValue.Create (catalog ()) correlationId)))
        use json = JsonDocument.Parse output

        Assert.That(
            json
                .RootElement
                .GetProperty("ReturnValue")
                .GetProperty("Libraries")
                .GetArrayLength(),
            Is.EqualTo(1)
        )

        Assert.That(exitCode, Is.Zero)
