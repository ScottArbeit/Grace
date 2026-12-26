namespace Grace.CLI.Command

open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Library
open Grace.Shared.Utilities
open Grace.Shared.Validation.Library
open Grace.Types.Common
open Grace.Types.Library
open System
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Threading
open System.Threading.Tasks

/// Defines Library catalog management and local synchronization commands.
/// This file remains the command entry point. Library support modules (local state, filesystem mechanics, manifest
/// upload, baseline acquisition and synchronization) live in `Grace.CLI/Library/`; preserve their module names and the
/// explicit F# compile order when moving files.
module LibraryCommand =

    /// Defines options shared by the Library handlers.
    module private Options =
        let libraryPath = Argument<string>("path", Description = "Repository-relative Library path.")

        /// Selects one materialized file without exposing internal item or namespace identities.
        let renamePath = Argument<string>("path", Description = "Repository-relative synchronized nonempty file path.")

        /// Supplies a different filename within the file's existing parent.
        let newName = Argument<string>("new-name", Description = "New filename in the same parent; case-only changes are excluded.")

        let expectedVersion =
            Option<Guid>("--expected-version", Required = false, Description = "Exact Library catalog version <Guid>; reads the current version when omitted.")

        let operationId =
            Option<Guid>("--operation-id", Required = false, Description = "Library operation identity <Guid>; creates a new identity when omitted.")

        let ownerId =
            Option<OwnerId>(OptionName.OwnerId, Required = false, Description = "Repository owner ID <Guid>.", DefaultValueFactory = (fun _ -> OwnerId.Empty))

        let ownerName = Option<string>(OptionName.OwnerName, Required = false, Description = "Repository owner name.")

        let organizationId =
            Option<OrganizationId>(
                OptionName.OrganizationId,
                Required = false,
                Description = "Repository organization ID <Guid>.",
                DefaultValueFactory = (fun _ -> OrganizationId.Empty)
            )

        let organizationName = Option<string>(OptionName.OrganizationName, Required = false, Description = "Repository organization name.")

        let repositoryId =
            Option<RepositoryId>(
                OptionName.RepositoryId,
                Required = false,
                Description = "Repository ID <Guid>.",
                DefaultValueFactory = (fun _ -> RepositoryId.Empty)
            )

        let repositoryName = Option<string>(OptionName.RepositoryName, Required = false, Description = "Repository name.")

    /// Applies the resolved repository identity and correlation ID to one Library request.
    let private applyScope (parameters: #LibraryParameters) (parseResult: ParseResult) =
        let graceIds = getNormalizedIdsAndNames parseResult
        parameters.OwnerId <- graceIds.OwnerIdString
        parameters.OwnerName <- graceIds.OwnerName
        parameters.OrganizationId <- graceIds.OrganizationIdString
        parameters.OrganizationName <- graceIds.OrganizationName
        parameters.RepositoryId <- graceIds.RepositoryIdString
        parameters.RepositoryName <- graceIds.RepositoryName
        parameters.CorrelationId <- graceIds.CorrelationId
        parameters

    /// Reads the persisted Library configuration through the remote SDK.
    let internal getLibraryHandler parseResult =
        task {
            try
                let parameters =
                    GetLibraryCatalogParameters()
                    |> fun value -> applyScope value parseResult

                match! Libraries.GetCatalog parameters with
                | Error error -> return Error error
                | Ok result ->
                    let requestedPath = parseResult.GetValue Options.libraryPath

                    match
                        result.ReturnValue.Libraries
                        |> Array.tryFind (pathsEqual requestedPath)
                        with
                    | Some libraryPath -> return Ok { result with ReturnValue = { result.ReturnValue with Libraries = [| libraryPath |] } }
                    | None -> return Error(GraceError.Create $"Library '{requestedPath}' was not found." (getCorrelationId parseResult))
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Lists the current deterministic Library paths through the remote SDK.
    let internal listLibrariesHandler parseResult =
        task {
            try
                let parameters =
                    ListLibrariesParameters()
                    |> fun value -> applyScope value parseResult

                return! Libraries.ListLibraries parameters
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Sends one catalog mutation using explicit inputs or one lookup and one invocation-local operation identity.
    /// Add/remove read one catalog version and generate one operation ID only when those options are omitted. Explicit
    /// values bypass the defaults, including invalid values handled by existing validation. Lookup errors and stale
    /// mutation results are returned as-is, without retries or durable command state.
    let internal changeLibraryHandlerWith
        (newOperationId: unit -> Guid)
        (getCatalog: GetLibraryCatalogParameters -> Task<GraceResult<LibraryCatalogDto>>)
        (add: AddLibraryParameters -> Task<GraceResult<LibraryCatalogChangeResultDto>>)
        (remove: RemoveLibraryParameters -> Task<GraceResult<LibraryCatalogChangeResultDto>>)
        addLibrary
        (parseResult: ParseResult)
        : Task<GraceResult<LibraryCatalogChangeResultDto>>
        =
        task {
            try
                let libraryPath = parseResult.GetValue Options.libraryPath
                let operationResult = parseResult.GetResult Options.operationId

                let operationId =
                    if isNull operationResult || operationResult.Implicit then
                        newOperationId ()
                    else
                        parseResult.GetValue Options.operationId

                let! version =
                    task {
                        let versionResult = parseResult.GetResult Options.expectedVersion

                        if isNull versionResult || versionResult.Implicit then
                            let! catalog = getCatalog (applyScope (GetLibraryCatalogParameters()) parseResult)

                            return
                                catalog
                                |> Result.map (fun result -> result.ReturnValue.Version)
                        else
                            return Ok(parseResult.GetValue Options.expectedVersion)
                    }

                match version with
                | Error error -> return Error error
                | Ok expectedVersion when addLibrary ->
                    let parameters =
                        AddLibraryParameters()
                        |> fun value -> applyScope value parseResult

                    parameters.ExpectedVersion <- expectedVersion
                    parameters.LibraryPath <- libraryPath
                    parameters.OperationId <- operationId
                    return! add parameters
                | Ok expectedVersion ->
                    let parameters =
                        RemoveLibraryParameters()
                        |> fun value -> applyScope value parseResult

                    parameters.ExpectedVersion <- expectedVersion
                    parameters.LibraryPath <- libraryPath
                    parameters.OperationId <- operationId
                    return! remove parameters
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Uses the ordinary SDK once for lookup when needed and once for the requested catalog mutation, without retries.
    let private changeLibraryHandler addLibrary parseResult =
        changeLibraryHandlerWith Guid.NewGuid Libraries.GetCatalog Libraries.AddLibrary Libraries.RemoveLibrary addLibrary parseResult

    /// Prints each Library path on its own line in Normal, Minimal and Verbose output, then renders the reply.
    let internal renderCatalog (parseResult: ParseResult) (result: GraceResult<LibraryCatalogDto>) =
        match result with
        | Ok value when not (json parseResult) && not (silent parseResult) ->
            value.ReturnValue.Libraries
            |> Array.iter Console.Out.WriteLine
        | _ -> ()

        renderOutput parseResult result

    /// Renders an add or remove reply. The server sends a refusal as a successful reply with a Rejected outcome, so this
    /// returns an error exit code for it. JSON and selected output keep the complete reply. Other formats print the reason.
    let internal renderCatalogChange addLibrary (parseResult: ParseResult) (result: GraceResult<LibraryCatalogChangeResultDto>) =
        match result with
        | Ok value when value.ReturnValue.Outcome = OutcomeKind.Rejected ->
            if json parseResult then
                renderOutput parseResult result |> ignore
                -1
            else
                let action = if addLibrary then "added" else "removed"

                let reason =
                    value.ReturnValue.ReasonCode
                    |> Option.defaultValue "The server gave no reason."

                let error = GraceError.Create $"Library '{parseResult.GetValue Options.libraryPath}' was not {action}: {reason}" value.CorrelationId
                renderOutput parseResult (Error { error with Properties = value.Properties }: GraceResult<LibraryCatalogChangeResultDto>)
        | _ -> renderOutput parseResult result

    /// Dispatches `grace library get <path>` and prints the matching Library path.
    type GetLibrary() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous root-configuration read action.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) =
            task {
                let! result = getLibraryHandler parseResult
                return renderCatalog parseResult result
            }

    /// Dispatches `grace library list` and prints every Library path.
    type ListLibraries() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous root-list read action.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) =
            task {
                let! result = listLibrariesHandler parseResult
                return renderCatalog parseResult result
            }

    /// Dispatches `grace library add <path>` and renders its typed accepted, stale, unchanged, or rejected result.
    type AddLibrary() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous root-add action.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) =
            task {
                let! result = changeLibraryHandler true parseResult
                return renderCatalogChange true parseResult result
            }

    /// Dispatches `grace library remove <path>` and renders its typed accepted, stale, unchanged, or rejected result.
    type RemoveLibrary() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous root-remove action.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) =
            task {
                let! result = changeLibraryHandler false parseResult
                return renderCatalogChange false parseResult result
            }

    /// Runs synchronization against the repository configured for this working copy.
    let internal synchronizationHandler verb (parseResult: ParseResult) cancellationToken =
        task {
            try
                let configuration = Current()
                let locator = applyScope (GetLibraryCatalogParameters()) parseResult

                if locator.RepositoryId
                   <> configuration.RepositoryId.ToString("D")
                   || locator.OwnerId
                      <> configuration.OwnerId.ToString("D")
                   || locator.OrganizationId
                      <> configuration.OrganizationId.ToString("D") then
                    invalidOp "Library synchronization must target the configured working-copy repository."

                let! status =
                    match verb with
                    | "enable" -> LibrarySynchronization.enable configuration locator.CorrelationId cancellationToken
                    | "run" -> LibrarySynchronization.run configuration locator.CorrelationId cancellationToken
                    | "pause" -> LibrarySynchronization.pause configuration cancellationToken
                    | "resume" -> LibrarySynchronization.resume configuration locator.CorrelationId cancellationToken
                    | "status" -> LibrarySynchronization.status configuration
                    | _ -> invalidArg (nameof verb) "Unsupported Library synchronization command."

                return Ok(GraceReturnValue.Create status locator.CorrelationId)
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Renders `grace library sync` status for people: the participation line, then the latest failure and what to do about it.
    let internal synchronizationStatusText (status: LibrarySynchronization.LibrarySynchronizationStatus) =
        let text = stringBuilderPool.Get()

        try
            text.AppendLine(
                $"Library synchronization: Enabled={status.Enabled}, Paused={status.Paused}, State={status.State}, Pending={status.PendingOperationCount}."
            )
            |> ignore

            match status.LastError with
            | Some error ->
                let at =
                    status.LastErrorAt
                    |> Option.map (fun value -> $" at {value}")
                    |> Option.defaultValue ""

                text.AppendLine($"Last error{at}: {error}")
                |> ignore

                status.LastErrorPath
                |> Option.iter (fun path ->
                    text.AppendLine($"Affected path: {path}")
                    |> ignore)

                status.NextStep
                |> Option.iter (fun step -> text.AppendLine($"Next step: {step}") |> ignore)
            | None -> ()

            status.LastSuccessfulSyncAt
            |> Option.iter (fun value ->
                text.AppendLine($"Last successful sync: {value}")
                |> ignore)

            text.ToString()
        finally
            stringBuilderPool.Return(text)

    /// Exposes stable command fields while separating server rejection codes from local diagnostics.
    [<CLIMutable>]
    type RenameOutput = { OperationId: Guid; SourcePath: string; TargetPath: string; Outcome: string; ReasonCode: string option; Diagnostic: string option }

    /// Converts internal outcomes only at the CLI boundary, keeping their existing output spellings.
    let internal renameOutput (result: LibrarySynchronization.RenameResult) =
        let outcome, reason, diagnostic =
            match result.Outcome with
            | LibrarySynchronization.RenameOutcome.Completed -> "completed", None, None
            | LibrarySynchronization.RenameOutcome.Rejected code -> "rejected", Some(Grace.CLI.LibraryOperation.rejectionCodeText code), None
            | LibrarySynchronization.RenameOutcome.Ambiguous message -> "ambiguous", None, message
            | LibrarySynchronization.RenameOutcome.AcceptedButObstructed message -> "acceptedButObstructed", None, message

        {
            OperationId = result.OperationId
            SourcePath = result.SourcePath
            TargetPath = result.TargetPath
            Outcome = outcome
            ReasonCode = reason
            Diagnostic = diagnostic
        }

    /// Explains the retained rename state without describing an unresolved filename change as success.
    let internal renameMessage (result: LibrarySynchronization.RenameResult) =
        let message =
            match result.Outcome with
            | LibrarySynchronization.RenameOutcome.Completed -> $"Library rename completed: '{result.SourcePath}' to '{result.TargetPath}'."
            | LibrarySynchronization.RenameOutcome.Rejected _ -> "Library rename rejected. This request changed no local filenames."
            | LibrarySynchronization.RenameOutcome.AcceptedButObstructed (Some diagnostic) when diagnostic = LibrarySynchronization.renameCatchingUpDiagnostic ->
                "Library rename accepted by the server; local application is incomplete."
            | LibrarySynchronization.RenameOutcome.AcceptedButObstructed _ ->
                "Library rename accepted by the server; local application is incomplete. Resolve the obstruction and rerun the same command."
            | LibrarySynchronization.RenameOutcome.Ambiguous _ ->
                "Library rename outcome is ambiguous. The selected request is retained; rerun the same command to resume."

        let output = renameOutput result

        output.ReasonCode
        |> Option.orElse output.Diagnostic
        |> Option.map (fun reason -> message + " " + reason)
        |> Option.defaultValue message

    /// Builds Library catalog and synchronization commands.
    let Build =
        let addScopeOptions (command: Command) =
            command
            |> addOption Options.ownerName
            |> addOption Options.ownerId
            |> addOption Options.organizationName
            |> addOption Options.organizationId
            |> addOption Options.repositoryName
            |> addOption Options.repositoryId

        let addChangeOptions command =
            command
            |> addOption Options.expectedVersion
            |> addOption Options.operationId
            |> addScopeOptions

        let libraryCommand = Command("library", "Manage repository Libraries.")

        let getCommand =
            Command("get", "Get one configured Library.")
            |> addScopeOptions

        getCommand.Arguments.Add Options.libraryPath
        getCommand.Action <- GetLibrary()
        libraryCommand.Subcommands.Add getCommand

        let listCommand =
            Command("list", "List Library paths.")
            |> addScopeOptions

        listCommand.Action <- ListLibraries()
        libraryCommand.Subcommands.Add listCommand

        let addCommand =
            Command("add", "Add one empty repository-relative Library.")
            |> addChangeOptions

        addCommand.Arguments.Add Options.libraryPath
        addCommand.Action <- AddLibrary()
        libraryCommand.Subcommands.Add addCommand

        let removeCommand =
            Command("remove", "Remove one empty Library.")
            |> addChangeOptions

        removeCommand.Arguments.Add Options.libraryPath
        removeCommand.Action <- RemoveLibrary()
        libraryCommand.Subcommands.Add removeCommand

        let renameCommand = Command("rename", "Rename one clean synchronized nonempty file in its existing parent.")
        renameCommand.Arguments.Add Options.renamePath
        renameCommand.Arguments.Add Options.newName

        renameCommand.Action <-
            { new AsynchronousCommandLineAction() with
                /// Runs the configured-copy rename and reports receipt and local completion separately.
                override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) =
                    task {
                        let! result =
                            task {
                                try
                                    let correlationId = getCorrelationId parseResult

                                    let! result =
                                        LibrarySynchronization.rename
                                            (Current())
                                            correlationId
                                            (parseResult.GetValue Options.renamePath)
                                            (parseResult.GetValue Options.newName)
                                            cancellationToken

                                    return Ok(GraceReturnValue.Create result correlationId)
                                with
                                | ex -> return Error(GraceError.Create ex.Message (getCorrelationId parseResult))
                            }

                        match result with
                        | Ok value when not (hasSelect parseResult) ->
                            let output =
                                OutputFormat
                                    .TryParse(
                                        parseResult.GetValue Grace.CLI.Common.Options.output
                                    )
                                    .Value

                            match output with
                            | Normal
                            | Verbose
                            | Minimal -> Console.Out.WriteLine(renameMessage value.ReturnValue)
                            | _ -> ()
                        | _ -> ()

                        let output =
                            result
                            |> Result.map (fun value -> GraceReturnValue.Create (renameOutput value.ReturnValue) (getCorrelationId parseResult))

                        let rendered = renderOutput parseResult output

                        return
                            match result with
                            | Ok result when
                                result.ReturnValue.Outcome
                                <> LibrarySynchronization.RenameOutcome.Completed
                                ->
                                1
                            | _ -> rendered
                    }
            }

        libraryCommand.Subcommands.Add renameCommand

        let syncCommand = Command("sync", "Synchronize Library files in this working copy.")

        for verb in
            [
                "enable"
                "run"
                "pause"
                "resume"
                "status"
            ] do
            let command =
                Command(
                    verb,
                    match verb with
                    | "pause" -> "Pause this onboarded copy locally, retaining saved and pending work."
                    | "resume" -> "Resume this paused copy and synchronize retained and latest saved work."
                    | "status" -> "Show participation, pause setting, synchronization progress, and the latest failure with its next step."
                    | _ -> $"Library synchronization {verb}."
                )
                |> addScopeOptions

            command.Action <-
                { new AsynchronousCommandLineAction() with
                    override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) =
                        task {
                            let! result = synchronizationHandler verb parseResult cancellationToken

                            match result with
                            | Ok value when not (hasSelect parseResult) ->
                                let output =
                                    OutputFormat
                                        .TryParse(
                                            parseResult.GetValue Grace.CLI.Common.Options.output
                                        )
                                        .Value

                                match output with
                                | Normal
                                | Verbose
                                | Minimal -> Console.Out.Write(synchronizationStatusText value.ReturnValue)
                                | _ -> ()
                            | _ -> ()

                            return renderOutput parseResult result
                        }
                }

            syncCommand.Subcommands.Add command

        libraryCommand.Subcommands.Add syncCommand
        libraryCommand
