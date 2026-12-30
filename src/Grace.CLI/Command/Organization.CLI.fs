namespace Grace.CLI.Command

open FSharpPlus
open Grace.CLI.Common
open Grace.CLI.Common.Validations
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open NodaTime
open Spectre.Console
open Spectre.Console.Json
open System
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.Linq
open System.Threading
open System.Threading.Tasks
open Grace.CLI

/// Groups the organization command parser, handlers, and output helpers.
module Organization =

    /// Marks a configuration write failure so organization commands can preserve their existing error result shape without stack output.
    exception private ConfigurationWriteFailure of exn

    /// Updates configuration data while retaining the original exception for command-level projection.
    let private updateConfigurationForCommand configuration =
        try
            updateConfiguration configuration
        with ex ->
            raise (ConfigurationWriteFailure ex)

    /// Executes the common parameters command by binding ParseResult values to the SDK request and CLI output contract.
    type CommonParameters() =
        inherit ParameterBase()
        /// Stores a parsed command value for handler execution.
        member val public OwnerId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public OwnerName: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public OrganizationId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public OrganizationName: string = String.Empty with get, set

    /// Defines the options parsed by the organization command handlers.
    module private Options =
        let ownerId =
            new Option<OwnerId>(
                OptionName.OwnerId,
                Required = false,
                Description = "The organization's owner ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> OwnerId.Empty)
            )

        let ownerName =
            new Option<String>(
                OptionName.OwnerName,
                Required = false,
                Description = "The organization's owner name. [default: current owner]",
                Arity = ArgumentArity.ExactlyOne
            )

        let organizationId =
            new Option<OrganizationId>(
                OptionName.OrganizationId,
                Required = false,
                Description = "The organization ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> OrganizationId.Empty)
            )

        let organizationName =
            new Option<String>(
                OptionName.OrganizationName,
                Required = false,
                Description = "The name of the organization. [default: current organization]",
                Arity = ArgumentArity.ExactlyOne
            )

        let organizationNameRequired =
            new Option<String>(OptionName.OrganizationName, Required = true, Description = "The name of the organization.", Arity = ArgumentArity.ExactlyOne)

        let organizationType =
            (new Option<String>(
                OptionName.OrganizationType,
                Required = true,
                Description = "The type of the organization. [default: Public]",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong(OrganizationType.Names)

        let searchVisibility =
            (new Option<String>(
                OptionName.SearchVisibility,
                Required = true,
                Description = "Enables or disables the organization appearing in searches. [default: Visible]",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong(SearchVisibility.Names)

        let description =
            new Option<String>(OptionName.Description, Required = true, Description = "Description of the organization.", Arity = ArgumentArity.ExactlyOne)

        let newName =
            new Option<String>(OptionName.NewName, Required = true, Description = "The new name of the organization.", Arity = ArgumentArity.ExactlyOne)

        let force = new Option<bool>(OptionName.Force, Required = false, Description = "Delete even if there is data under this organization. [default: false]")

        let deleteReason =
            new Option<String>(
                OptionName.DeleteReason,
                Required = true,
                Description = "The reason for deleting the organization.",
                Arity = ArgumentArity.ExactlyOne
            )

        let doNotSwitch =
            new Option<bool>(
                OptionName.DoNotSwitch,
                Required = false,
                Description =
                    "Do not switch your current organization to the new organization after it is created. By default, the new organization becomes the current organization.",
                Arity = ArgumentArity.ZeroOrOne
            )

    /// Builds the organization create request from the single identity resolved for verbose output and server submission.
    let internal buildCreateParameters (graceIds: GraceIds) =
        Parameters.Organization.CreateOrganizationParameters(
            OwnerId = graceIds.OwnerIdString,
            OwnerName = graceIds.OwnerName,
            OrganizationId = graceIds.OrganizationIdString,
            OrganizationName = graceIds.OrganizationName,
            CorrelationId = graceIds.CorrelationId
        )

    /// Makes a new Organization current, together with the Owner it was created under. A new Organization under the configured Owner keeps the configured
    /// Owner name. Otherwise the Owner name comes from the request, and only when the server used it to find the Owner. If the request also sent an Owner ID,
    /// the server didn't check the name, so the configured name is cleared.
    let internal saveCreatedOrganization
        doNotSwitch
        readConfiguration
        saveConfiguration
        (request: Parameters.Organization.CreateOrganizationParameters)
        returnValue
        =
        if doNotSwitch then
            Ok()
        else
            match Grace.CLI.Command.Owner.getReturnedId (nameof OwnerId) request.OwnerId returnValue,
                  Grace.CLI.Command.Owner.getReturnedId (nameof OrganizationId) request.OrganizationId returnValue
                with
            | Error message, _
            | _, Error message -> Error message
            | Ok ownerId, Ok organizationId ->
                let configuration: GraceConfiguration = readConfiguration ()

                if configuration.OwnerId <> ownerId then
                    configuration.OwnerId <- ownerId

                    configuration.OwnerName <- if String.IsNullOrEmpty request.OwnerId then request.OwnerName else String.Empty

                configuration.OrganizationId <- organizationId
                configuration.OrganizationName <- request.OrganizationName
                saveConfiguration configuration
                Ok()

    // Create subcommand.
    /// Executes the create command by binding ParseResult values to the SDK request and CLI output contract.
    type Create() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous create action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = resolveCreateGraceIds OptionName.OrganizationId parseResult

                    if parseResult |> verbose then
                        printParseResultWithResolvedValues parseResult (Some graceIds)

                    let validateIncomingParameters = parseResult |> CommonValidations

                    let switches = not (parseResult.GetValue(Options.doNotSwitch))

                    let! lease, admission = WorkingDirectoryUpdateCoordination.Lease.admitCreate switches graceIds.CorrelationId validateIncomingParameters
                    use _selection = lease

                    match admission with
                    | Ok _ ->
                        let parameters = buildCreateParameters graceIds

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Organization.Create(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })
                            else
                                Organization.Create(parameters)

                        match result with
                        | Ok returnValue ->
                            let doNotSwitch = parseResult.GetValue(Options.doNotSwitch)

                            match saveCreatedOrganization doNotSwitch Current updateConfigurationForCommand parameters returnValue with
                            | Ok () -> ()
                            | Error message -> raise (ConfigurationWriteFailure(InvalidOperationException message))
                        | Error _ -> ()

                        return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with
                | ConfigurationWriteFailure ex ->
                    return renderOutput parseResult (GraceResult.Error(GraceError.Create ex.Message (parseResult |> getCorrelationId)))
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    // Get subcommand
    /// Executes the get command by binding ParseResult values to the SDK request and CLI output contract.
    type Get() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose && not (parseResult |> json) then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Organization.GetOrganizationParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput && not (parseResult |> json) then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Organization.Get(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            match result with
                            | Ok graceReturnValue ->
                                let jsonText = JsonText(serialize graceReturnValue.ReturnValue)
                                AnsiConsole.Write(jsonText)
                                AnsiConsole.WriteLine()
                                return Ok graceReturnValue |> renderOutput parseResult
                            | Error graceError -> return Error graceError |> renderOutput parseResult
                        else
                            let! result = Organization.Get(parameters)

                            match result with
                            | Ok graceReturnValue ->
                                // renderOutput writes the JSON document, and Silent writes nothing.
                                if not (parseResult |> json) && not (parseResult |> silent) then
                                    let jsonText = JsonText(serialize graceReturnValue.ReturnValue)
                                    AnsiConsole.Write(jsonText)
                                    AnsiConsole.WriteLine()

                                return Ok graceReturnValue |> renderOutput parseResult
                            | Error graceError -> return Error graceError |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    // SetName subcommand
    /// Executes the set name command by binding ParseResult values to the SDK request and CLI output contract.
    type SetName() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous set name action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Organization.SetOrganizationNameParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                NewName = parseResult.GetValue(Options.newName),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Organization.SetName(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Organization.SetName(parameters)
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Organization.SetType subcommand definition
    type SetType() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous set type action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Organization.SetOrganizationTypeParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                OrganizationType = parseResult.GetValue(Options.organizationType),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Organization.SetType(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Organization.SetType(parameters)
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    // SetSearchVisibility subcommand
    /// Executes the set search visibility command by binding ParseResult values to the SDK request and CLI output contract.
    type SetSearchVisibility() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous set search visibility action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Organization.SetOrganizationSearchVisibilityParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                SearchVisibility = parseResult.GetValue(Options.searchVisibility),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Organization.SetSearchVisibility(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Organization.SetSearchVisibility(parameters)
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    // SetDescription subcommand
    /// Executes the set description command by binding ParseResult values to the SDK request and CLI output contract.
    type SetDescription() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous set description action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Organization.SetOrganizationDescriptionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                Description = parseResult.GetValue(Options.description),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Organization.SetDescription(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Organization.SetDescription(parameters)
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    // Delete subcommand
    /// Executes the delete command by binding ParseResult values to the SDK request and CLI output contract.
    type Delete() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous delete action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Organization.DeleteOrganizationParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                Force = parseResult.GetValue(Options.force),
                                DeleteReason = parseResult.GetValue(Options.deleteReason),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Organization.Delete(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Organization.Delete(parameters)
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// The SDK call `grace organization undelete` sends. CLI tests replace it to run the registered command without a
    /// server.
    let mutable internal sendUndelete: Parameters.Organization.UndeleteOrganizationParameters -> Task<GraceResult<string>> =
        fun parameters -> Organization.Undelete(parameters)

    // Undelete subcommand
    /// Executes the undelete command by binding ParseResult values to the SDK request and CLI output contract.
    type Undelete() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous undelete action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Organization.UndeleteOrganizationParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = sendUndelete parameters
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = sendUndelete parameters
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    let Build =
        /// Adds options or child commands to a command definition.
        let addCommonOptionsWithoutOrganizationName (command: Command) =
            command
            |> addOption Options.organizationId
            |> addOption Options.ownerName
            |> addOption Options.ownerId

        /// Adds options or child commands to a command definition.
        let addCommonOptions (command: Command) =
            command
            |> addOption Options.organizationName
            |> addCommonOptionsWithoutOrganizationName

        // Create main command and aliases, if any.
        let organizationCommand = new Command("organization", Description = "Create, change, or delete organization-level information.")

        organizationCommand.Aliases.Add("org")

        // Add subcommands.
        let organizationCreateCommand =
            new Command("create", Description = "Create a new organization.")
            |> addOption Options.organizationNameRequired
            |> addCommonOptionsWithoutOrganizationName
            |> addOption Options.doNotSwitch

        organizationCreateCommand.Action <- new Create()
        organizationCommand.Subcommands.Add(organizationCreateCommand)

        let getCommand =
            new Command("get", Description = "Gets details for the organization.")
            |> addCommonOptions

        getCommand.Action <- new Get()
        organizationCommand.Subcommands.Add(getCommand)

        let setNameCommand =
            new Command("set-name", Description = "Change the name of the organization.")
            |> addOption Options.newName
            |> addCommonOptions

        setNameCommand.Action <- new SetName()
        organizationCommand.Subcommands.Add(setNameCommand)

        let setTypeCommand =
            new Command("set-type", Description = "Change the type of the organization.")
            |> addOption Options.organizationType
            |> addCommonOptions

        setTypeCommand.Action <- new SetType()
        organizationCommand.Subcommands.Add(setTypeCommand)

        let setSearchVisibilityCommand =
            new Command("set-search-visibility", Description = "Change the search visibility of the organization.")
            |> addOption Options.searchVisibility
            |> addCommonOptions

        setSearchVisibilityCommand.Action <- new SetSearchVisibility()
        organizationCommand.Subcommands.Add(setSearchVisibilityCommand)

        let setDescriptionCommand =
            new Command("set-description", Description = "Change the description of the organization.")
            |> addOption Options.description
            |> addCommonOptions

        setDescriptionCommand.Action <- new SetDescription()
        organizationCommand.Subcommands.Add(setDescriptionCommand)

        let deleteCommand =
            new Command("delete", Description = "Delete the organization.")
            |> addOption Options.force
            |> addOption Options.deleteReason
            |> addCommonOptions

        deleteCommand.Action <- new Delete()
        organizationCommand.Subcommands.Add(deleteCommand)

        let undeleteCommand =
            new Command("undelete", Description = "Undeletes the organization.")
            |> addCommonOptions

        undeleteCommand.Action <- new Undelete()
        organizationCommand.Subcommands.Add(undeleteCommand)

        organizationCommand
