namespace Grace.CLI.Command

open FSharpPlus
open Grace.CLI.Common
open Grace.CLI.Common.Validations
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Client.Theme
open Grace.Shared.Validation
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open NodaTime
open System
open System.Collections.Generic
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Linq
open System.Threading
open System.Threading.Tasks
open System.CommandLine
open Spectre.Console
open Spectre.Console.Json
open Grace.Shared.Utilities
open Grace.CLI
open Grace.CLI.Services

/// Groups the owner command parser, handlers, and output helpers.
module Owner =

    /// Marks a configuration write failure so owner commands can preserve their existing error result shape without stack output.
    exception private ConfigurationWriteFailure of exn

    /// Updates configuration data while retaining the original exception for command-level projection.
    let private updateConfigurationForCommand configuration =
        try
            updateConfiguration configuration
        with ex ->
            raise (ConfigurationWriteFailure ex)

    /// Reads the ID the server returned under a property name. A missing, malformed or empty ID is an error, and so is one that differs from the ID the
    /// request sent. An empty requested ID means that the request identified the entity by name.
    let internal getReturnedId (propertyName: string) (requestedId: string) (returnValue: GraceReturnValue<string>) =
        let mutable value: obj = null
        let mutable returnedId = Guid.Empty
        let mutable requestedGuid = Guid.Empty

        if
            not (returnValue.Properties.TryGetValue(propertyName, &value))
            || not (Guid.TryParse($"{value}", &returnedId))
            || returnedId = Guid.Empty
        then
            Error $"The command succeeded, but the server didn't return a usable {propertyName}. Your local configuration wasn't changed."
        elif
            not (String.IsNullOrEmpty requestedId)
            && not (Guid.TryParse(requestedId, &requestedGuid) && requestedGuid = returnedId)
        then
            Error
                $"The command succeeded, but the server returned {propertyName} {returnedId} instead of {requestedId}. Your local configuration wasn't changed."
        else
            Ok returnedId

    /// Saves a renamed Owner's new name only when the server says that the renamed Owner is the configured one.
    let internal saveRenamedOwner readConfiguration saveConfiguration requestedOwnerId (newName: string) returnValue =
        getReturnedId (nameof OwnerId) requestedOwnerId returnValue
        |> Result.map (fun renamedOwnerId ->
            let configuration: GraceConfiguration = readConfiguration ()

            if configuration.OwnerId = renamedOwnerId then
                configuration.OwnerName <- newName
                saveConfiguration configuration)

    /// Defines the options parsed by the owner command handlers.
    module private Options =
        let ownerId =
            new Option<OwnerId>(
                OptionName.OwnerId,
                [||],
                Required = false,
                Description = "The Id of the owner <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> OwnerId.Empty)
            )

        let ownerName =
            new Option<String>(
                OptionName.OwnerName,
                Required = false,
                Description = "The name of the owner. [default: current owner]",
                Arity = ArgumentArity.ExactlyOne
            )

        let ownerNameRequired =
            new Option<String>(OptionName.OwnerName, Required = true, Description = "The name of the owner.", Arity = ArgumentArity.ExactlyOne)

        let ownerTypeRequired =
            (new Option<String>(OptionName.OwnerType, Required = true, Description = "The type of owner. [default: Public]", Arity = ArgumentArity.ExactlyOne))
                .AcceptOnlyFromAmong(OwnerType.Names)

        let searchVisibilityRequired =
            (new Option<String>(
                OptionName.SearchVisibility,
                Required = true,
                Description = "Enables or disables the owner appearing in searches. [default: true]",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong(SearchVisibility.Names)

        let descriptionRequired =
            new Option<String>(OptionName.Description, Required = true, Description = "Description of the owner.", Arity = ArgumentArity.ExactlyOne)

        let newName =
            new Option<String>(OptionName.NewName, Required = true, Description = "The new name of the organization.", Arity = ArgumentArity.ExactlyOne)

        let force = new Option<bool>(OptionName.Force, Required = false, Description = "Delete even if there is data under this owner. [default: false]")

        let deleteReason =
            new Option<String>(OptionName.DeleteReason, Required = true, Description = "The reason for deleting the owner.", Arity = ArgumentArity.ExactlyOne)

        let doNotSwitch =
            new Option<bool>(
                OptionName.DoNotSwitch,
                Required = false,
                Description = "Do not switch your current owner to the new owner after it is created. By default, the new owner becomes the current owner.",
                Arity = ArgumentArity.ZeroOrOne
            )

    let ownerCommonValidations = CommonValidations >=> ``Either OwnerId or OwnerName must be provided``

    /// Builds the owner create request from the single identity resolved for verbose output and server submission.
    let internal buildCreateParameters (graceIds: GraceIds) =
        Parameters.Owner.CreateOwnerParameters(OwnerId = graceIds.OwnerIdString, OwnerName = graceIds.OwnerName, CorrelationId = graceIds.CorrelationId)

    // Create subcommand.
    /// Executes the create command by binding ParseResult values to the SDK request and CLI output contract.
    type Create() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous create action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = resolveCreateGraceIds OptionName.OwnerId parseResult

                    if parseResult |> verbose then
                        printParseResultWithResolvedValues parseResult (Some graceIds)

                    let validateIncomingParameters =
                        parseResult
                        |> ownerCommonValidations
                        >>= (``Option must be present`` OptionName.OwnerName OwnerNameIsRequired)

                    let switches = not (parseResult.GetValue(Options.doNotSwitch))

                    let! lease, admission = WorkingDirectoryUpdateCoordination.Lease.admitCreate switches graceIds.CorrelationId validateIncomingParameters
                    use _selection = lease

                    match admission with
                    | Ok _ ->
                        let parameters = buildCreateParameters graceIds

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Owner.Create(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            match result with
                            | Ok returnValue ->
                                // Update the Grace configuration file with the newly-created owner.
                                if not <| parseResult.GetValue(Options.doNotSwitch) then
                                    let newConfig = Current()
                                    newConfig.OwnerId <- Guid.Parse($"{returnValue.Properties[nameof OwnerId]}")
                                    newConfig.OwnerName <- $"{returnValue.Properties[nameof OwnerName]}"
                                    logToAnsiConsole Colors.Verbose $"newConfig: {serialize newConfig}."
                                    updateConfigurationForCommand newConfig

                                return result |> renderOutput parseResult
                            | Error _ -> return result |> renderOutput parseResult
                        else
                            let! result = Owner.Create(parameters)

                            match result with
                            | Ok returnValue ->
                                // Update the Grace configuration file with the newly-created owner.
                                if not <| parseResult.GetValue(Options.doNotSwitch) then
                                    let newConfig = Current()
                                    newConfig.OwnerId <- Guid.Parse($"{returnValue.Properties[nameof OwnerId]}")
                                    newConfig.OwnerName <- $"{returnValue.Properties[nameof OwnerName]}"
                                    logToAnsiConsole Colors.Verbose $"newConfig: {serialize newConfig}."
                                    updateConfigurationForCommand newConfig

                                return result |> renderOutput parseResult
                            | Error _ -> return result |> renderOutput parseResult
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
    type Get internal (send: Parameters.Owner.GetOwnerParameters -> System.Threading.Tasks.Task<GraceResult<Grace.Types.Owner.OwnerDto>>) =
        inherit AsynchronousCommandLineAction()

        /// Use the SDK for command-line invocations.
        new() = Get(fun parameters -> Grace.SDK.Owner.Get(parameters))

        /// Runs the asynchronous get action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose && not (parseResult |> json) then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> ownerCommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Owner.GetOwnerParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput && not (parseResult |> json) then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = send parameters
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
                            let! result = send parameters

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
                    let validateIncomingParameters = parseResult |> ownerCommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Owner.SetOwnerNameParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                NewName = parseResult.GetValue(Options.newName),
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Owner.SetName(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })
                            else
                                Owner.SetName(parameters)

                        match result with
                        | Ok returnValue ->
                            match saveRenamedOwner Current updateConfigurationForCommand parameters.OwnerId parameters.NewName returnValue with
                            | Ok() -> ()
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

    // SetType subcommand
    /// Executes the set type command by binding ParseResult values to the SDK request and CLI output contract.
    type SetType() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous set type action when System.CommandLine dispatches the parsed command.
        override this.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> ownerCommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Owner.SetOwnerTypeParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OwnerType = parseResult.GetValue(Options.ownerTypeRequired),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Owner.SetType(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Owner.SetType(parameters)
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
                    let validateIncomingParameters = parseResult |> ownerCommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Owner.SetOwnerSearchVisibilityParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                SearchVisibility = parseResult.GetValue(Options.searchVisibilityRequired),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Owner.SetSearchVisibility(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Owner.SetSearchVisibility(parameters)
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
                    let validateIncomingParameters = parseResult |> ownerCommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Owner.SetOwnerDescriptionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                Description = parseResult.GetValue(Options.descriptionRequired),
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Owner.SetDescription(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Owner.SetDescription(parameters)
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
                    let validateIncomingParameters = parseResult |> ownerCommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Owner.DeleteOwnerParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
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

                                            let! result = Owner.Delete(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Owner.Delete(parameters)
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult

                with ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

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
                    let validateIncomingParameters = parseResult |> ownerCommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Owner.UndeleteOwnerParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                CorrelationId = getCorrelationId parseResult
                            )

                        if parseResult |> hasOutput then
                            let! result =
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! result = Owner.Undelete(parameters)
                                            t0.Increment(100.0)
                                            return result
                                        })

                            return result |> renderOutput parseResult
                        else
                            let! result = Owner.Undelete(parameters)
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
        let addCommonOptions (command: Command) = command |> addOption Options.ownerName |> addOption Options.ownerId

        // Create main command and aliases, if any.`
        let ownerCommand = new Command("owner", Description = "Create, change, or delete owner-level information.")

        // Add subcommands.
        let ownerCreateCommand =
            new Command("create", Description = "Create a new owner.")
            |> addOption Options.ownerNameRequired
            |> addOption Options.ownerId
            |> addOption Options.doNotSwitch

        ownerCreateCommand.Action <- new Create()
        ownerCommand.Subcommands.Add(ownerCreateCommand)

        let getCommand =
            new Command("get", Description = "Gets details for the owner.")
            |> addCommonOptions

        getCommand.Action <- new Get()
        ownerCommand.Subcommands.Add(getCommand)

        let setNameCommand =
            new Command("set-name", Description = "Change the name of the owner.")
            |> addOption Options.newName
            |> addCommonOptions

        setNameCommand.Action <- new SetName()
        ownerCommand.Subcommands.Add(setNameCommand)

        let setTypeCommand =
            new Command("set-type", Description = "Change the type of the owner.")
            |> addOption Options.ownerTypeRequired
            |> addCommonOptions

        setTypeCommand.Action <- new SetType()
        ownerCommand.Subcommands.Add(setTypeCommand)

        let setSearchVisibilityCommand =
            new Command("set-search-visibility", Description = "Change the search visibility of the owner.")
            |> addOption Options.searchVisibilityRequired
            |> addCommonOptions

        setSearchVisibilityCommand.Action <- new SetSearchVisibility()
        ownerCommand.Subcommands.Add(setSearchVisibilityCommand)

        let setDescriptionCommand =
            new Command("set-description", Description = "Change the description of the owner.")
            |> addOption Options.descriptionRequired
            |> addCommonOptions

        setDescriptionCommand.Action <- new SetDescription()
        ownerCommand.Subcommands.Add(setDescriptionCommand)

        let deleteCommand =
            new Command("delete", Description = "Delete the owner.")
            |> addOption Options.force
            |> addOption Options.deleteReason
            |> addCommonOptions

        deleteCommand.Action <- new Delete()
        ownerCommand.Subcommands.Add(deleteCommand)

        let undeleteCommand =
            new Command("undelete", Description = "Undelete a deleted owner.")
            |> addCommonOptions

        undeleteCommand.Action <- new Undelete()
        ownerCommand.Subcommands.Add(undeleteCommand)

        ownerCommand
