namespace Grace.CLI.Command

open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Queue
open Grace.Types.Common
open Spectre.Console
open System
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Threading
open System.Threading.Tasks

/// Groups the queue command parser, handlers, and output helpers.
module QueueCommand =
    /// Defines the options parsed by the queue command handlers.
    module private Options =
        let promotionSetId =
            new Option<string>(
                "--promotion-set",
                [| "--promotion-set-id" |],
                Required = true,
                Description = "The promotion set ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let workItemId =
            new Option<string>(
                "--work",
                [| "--work-item-id"; "-w" |],
                Required = false,
                Description = "The work item ID <Guid> or work item number <positive integer>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let branch = new Option<string>("--branch", [| "-b" |], Required = false, Description = "Target branch ID or name.", Arity = ArgumentArity.ExactlyOne)

        let branchId =
            new Option<BranchId>(
                OptionName.BranchId,
                Required = false,
                Description = "Target branch ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> BranchId.Empty)
            )

        let branchName =
            new Option<string>(
                OptionName.BranchName,
                Required = false,
                Description = "Target branch name. [default: current branch]",
                Arity = ArgumentArity.ExactlyOne
            )

        let ownerId =
            new Option<OwnerId>(
                OptionName.OwnerId,
                Required = false,
                Description = "The repository's owner ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> OwnerId.Empty)
            )

        let ownerName =
            new Option<string>(
                OptionName.OwnerName,
                Required = false,
                Description = "The repository's owner name. [default: current owner]",
                Arity = ArgumentArity.ExactlyOne
            )

        let organizationId =
            new Option<OrganizationId>(
                OptionName.OrganizationId,
                Required = false,
                Description = "The organization's ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> OrganizationId.Empty)
            )

        let organizationName =
            new Option<string>(
                OptionName.OrganizationName,
                Required = false,
                Description = "The organization's name. [default: current organization]",
                Arity = ArgumentArity.ExactlyOne
            )

        let repositoryId =
            new Option<RepositoryId>(
                OptionName.RepositoryId,
                Required = false,
                Description = "The repository's ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> RepositoryId.Empty)
            )

        let repositoryName =
            new Option<string>(
                OptionName.RepositoryName,
                Required = false,
                Description = "The repository's name. [default: current repository]",
                Arity = ArgumentArity.ExactlyOne
            )

    /// Tries to map parse guid and returns a GraceError instead of throwing on unsupported input.
    let private tryParseGuid (value: string) (error: QueueError) (parseResult: ParseResult) =
        let mutable parsed = Guid.Empty

        if
            String.IsNullOrWhiteSpace(value)
            || Guid.TryParse(value, &parsed) = false
            || parsed = Guid.Empty
        then
            Error(GraceError.Create (QueueError.getErrorMessage error) (getCorrelationId parseResult))
        else
            Ok parsed

    /// Tries to map parse work item id and returns a GraceError instead of throwing on unsupported input.
    let private tryParseWorkItemId (value: string) (parseResult: ParseResult) =
        let mutable parsedGuid = Guid.Empty

        if String.IsNullOrWhiteSpace(value) then
            Ok String.Empty
        elif Guid.TryParse(value, &parsedGuid) && parsedGuid <> Guid.Empty then
            Ok(parsedGuid.ToString())
        else
            let mutable parsedNumber = 0L

            if Int64.TryParse(value, &parsedNumber) then
                if parsedNumber > 0L then
                    Ok(parsedNumber.ToString())
                else
                    Error(GraceError.Create (WorkItemError.getErrorMessage WorkItemError.InvalidWorkItemNumber) (getCorrelationId parseResult))
            else
                Error(GraceError.Create (WorkItemError.getErrorMessage WorkItemError.InvalidWorkItemId) (getCorrelationId parseResult))

    /// Resolves branch by name from command options, configuration, or local state.
    let private resolveBranchByName (parseResult: ParseResult) (graceIds: GraceIds) (branchName: string) =
        task {
            let parameters =
                Parameters.Branch.GetBranchParameters(
                    BranchName = branchName,
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    CorrelationId = graceIds.CorrelationId
                )

            match! Grace.SDK.Branch.Get(parameters) with
            | Error error -> return Error error
            | Ok returnValue -> return Ok returnValue.ReturnValue.BranchId
        }

    /// Resolves target branch id from command options, configuration, or local state.
    let private resolveTargetBranchId (parseResult: ParseResult) (graceIds: GraceIds) =
        task {
            let branchRaw =
                parseResult.GetValue(Options.branch)
                |> Option.ofObj
                |> Option.defaultValue String.Empty

            if not (String.IsNullOrWhiteSpace branchRaw) then
                let mutable parsed = Guid.Empty

                if Guid.TryParse(branchRaw, &parsed) && parsed <> Guid.Empty then
                    return Ok parsed
                else
                    return! resolveBranchByName parseResult graceIds branchRaw
            elif graceIds.BranchId <> Guid.Empty then
                return Ok graceIds.BranchId
            elif not (String.IsNullOrWhiteSpace graceIds.BranchName) then
                return! resolveBranchByName parseResult graceIds graceIds.BranchName
            else
                return Error(GraceError.Create (QueueError.getErrorMessage QueueError.InvalidTargetBranchId) (getCorrelationId parseResult))
        }

    /// Writes queue status data through the CLI output contract.
    let private writeQueueStatus (parseResult: ParseResult) (queue: PromotionQueue) =
        if not (parseResult |> json) && not (parseResult |> silent) then
            let table = Table(Border = TableBorder.Rounded)

            table.AddColumn(TableColumn("[bold]Field[/]").LeftAligned()) |> ignore

            table.AddColumn(TableColumn("[bold]Value[/]").LeftAligned()) |> ignore

            table.AddRow("Target branch", Markup.Escape(queue.TargetBranchId.ToString()))
            |> ignore

            table.AddRow("State", Markup.Escape(getDiscriminatedUnionCaseName queue.State))
            |> ignore

            table.AddRow("Promotion set count", queue.PromotionSetIds.Length.ToString())
            |> ignore

            match queue.RunningPromotionSetId with
            | Some promotionSetId ->
                table.AddRow("Running promotion set", Markup.Escape(promotionSetId.ToString()))
                |> ignore
            | None -> table.AddRow("Running promotion set", "-") |> ignore

            AnsiConsole.Write(table)

    /// Routes the status command from parsed options through validation, the SDK call, and result rendering.
    let private statusHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames

                let! targetBranchIdResult = resolveTargetBranchId parseResult graceIds

                match targetBranchIdResult with
                | Error error -> return Error error
                | Ok targetBranchId ->
                    let parameters =
                        Parameters.Queue.QueueStatusParameters(
                            TargetBranchId = targetBranchId.ToString(),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = Queue.Status(parameters)

                    match result with
                    | Ok returnValue ->
                        writeQueueStatus parseResult returnValue.ReturnValue
                        return Ok returnValue
                    | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the status command by binding ParseResult values to the SDK request and CLI output contract.
    type Status() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous status action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = statusHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Pause, resume and repeated enqueue can return Ok without changing the queue. Only a saved event confirms the change.
    let private writeQueueActionResult parseResult successMessage (result: GraceResult<string>) =
        match result with
        | Ok reply when not (parseResult |> json) && not (parseResult |> silent) ->
            if reply.Properties.ContainsKey(nameof PromotionQueueEventType) then
                AnsiConsole.MarkupLine(successMessage)
            else
                AnsiConsole.MarkupLine(Markup.Escape(reply.ReturnValue))
        | _ -> ()

    /// Routes the pause command from parsed options through validation, the supplied request, and result rendering.
    let internal pauseHandler (send: Parameters.Queue.QueueActionParameters -> Task<GraceResult<string>>) (parseResult: ParseResult) =
        task {
            try
                if verbose parseResult && not (json parseResult) then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames

                let! targetBranchIdResult = resolveTargetBranchId parseResult graceIds

                match targetBranchIdResult with
                | Error error -> return Error error
                | Ok targetBranchId ->
                    let parameters =
                        Parameters.Queue.QueueActionParameters(
                            TargetBranchId = targetBranchId.ToString(),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = send parameters

                    writeQueueActionResult parseResult "[green]Queue paused.[/]" result

                    return result
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the pause command by binding ParseResult values to the SDK request and CLI output contract.
    type Pause() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous pause action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = pauseHandler Queue.Pause parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the resume command from parsed options through validation, the supplied request, and result rendering.
    let internal resumeHandler (send: Parameters.Queue.QueueActionParameters -> Task<GraceResult<string>>) (parseResult: ParseResult) =
        task {
            try
                if verbose parseResult && not (json parseResult) then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames

                let! targetBranchIdResult = resolveTargetBranchId parseResult graceIds

                match targetBranchIdResult with
                | Error error -> return Error error
                | Ok targetBranchId ->
                    let parameters =
                        Parameters.Queue.QueueActionParameters(
                            TargetBranchId = targetBranchId.ToString(),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = send parameters

                    writeQueueActionResult parseResult "[green]Queue resumed.[/]" result

                    return result
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the resume command by binding ParseResult values to the SDK request and CLI output contract.
    type Resume() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous resume action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = resumeHandler Queue.Resume parseResult
                return result |> renderOutput parseResult
            }

    /// Builds command objects or parameters for execution.
    let private buildEnqueueParameters (graceIds: GraceIds) (targetBranchId: Guid) (promotionSetId: Guid) (workItemId: string) =
        Parameters.Queue.EnqueueParameters(
            TargetBranchId = targetBranchId.ToString(),
            PromotionSetId = promotionSetId.ToString(),
            WorkItemId = workItemId,
            OwnerId = graceIds.OwnerIdString,
            OwnerName = graceIds.OwnerName,
            OrganizationId = graceIds.OrganizationIdString,
            OrganizationName = graceIds.OrganizationName,
            RepositoryId = graceIds.RepositoryIdString,
            RepositoryName = graceIds.RepositoryName,
            CorrelationId = graceIds.CorrelationId
        )

    /// Routes the enqueue handler command from parsed options through validation, the supplied request, and result rendering.
    let private enqueueHandlerImpl (send: Parameters.Queue.EnqueueParameters -> Task<GraceResult<string>>) (parseResult: ParseResult) =
        task {
            if verbose parseResult && not (json parseResult) then
                printParseResult parseResult

            let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

            let workItemIdRaw =
                parseResult.GetValue(Options.workItemId)
                |> Option.ofObj
                |> Option.defaultValue String.Empty

            match tryParseGuid promotionSetIdRaw QueueError.InvalidPromotionSetId parseResult with
            | Error error -> return Error error
            | Ok promotionSetId ->
                match tryParseWorkItemId workItemIdRaw parseResult with
                | Error error -> return Error error
                | Ok workItemId ->
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let! targetBranchIdResult = resolveTargetBranchId parseResult graceIds

                    match targetBranchIdResult with
                    | Error error -> return Error error
                    | Ok targetBranchId ->
                        let parameters = buildEnqueueParameters graceIds targetBranchId promotionSetId workItemId

                        let! result = send parameters

                        writeQueueActionResult parseResult $"[green]Enqueued promotion set[/] {Markup.Escape(promotionSetId.ToString())}" result

                        return result
        }

    /// Routes the enqueue command from parsed options through validation, the supplied request, and result rendering.
    let internal enqueueHandler (send: Parameters.Queue.EnqueueParameters -> Task<GraceResult<string>>) (parseResult: ParseResult) =
        task {
            try
                return! enqueueHandlerImpl send parseResult
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the enqueue command by binding ParseResult values to the SDK request and CLI output contract.
    type Enqueue() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enqueue action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = enqueueHandler Queue.Enqueue parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the dequeue command from parsed options through validation, the supplied request, and result rendering.
    let internal dequeueHandler (send: Parameters.Queue.PromotionSetActionParameters -> Task<GraceResult<string>>) (parseResult: ParseResult) =
        task {
            try
                if verbose parseResult && not (json parseResult) then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames

                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                match tryParseGuid promotionSetIdRaw QueueError.InvalidPromotionSetId parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let! targetBranchIdResult = resolveTargetBranchId parseResult graceIds

                    match targetBranchIdResult with
                    | Error error -> return Error error
                    | Ok targetBranchId ->
                        let parameters =
                            Parameters.Queue.PromotionSetActionParameters(
                                TargetBranchId = targetBranchId.ToString(),
                                PromotionSetId = promotionSetId.ToString(),
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result = send parameters

                        if Result.isOk result && not (parseResult |> json) && not (parseResult |> silent) then
                            AnsiConsole.MarkupLine($"[green]Dequeued promotion set[/] {Markup.Escape(promotionSetId.ToString())}")

                        return result
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the dequeue command by binding ParseResult values to the SDK request and CLI output contract.
    type Dequeue() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous dequeue action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = dequeueHandler Queue.Dequeue parseResult
                return result |> renderOutput parseResult
            }

    let Build =
        /// Adds options or child commands to a command definition.
        let addCommonOptions (command: Command) =
            command
            |> addOption Options.ownerName
            |> addOption Options.ownerId
            |> addOption Options.organizationName
            |> addOption Options.organizationId
            |> addOption Options.repositoryName
            |> addOption Options.repositoryId

        /// Adds options or child commands to a command definition.
        let addBranchOptions (command: Command) =
            command
            |> addOption Options.branch
            |> addOption Options.branchId
            |> addOption Options.branchName

        let queueCommand = new Command("queue", Description = "Manage promotion queues.")

        let statusCommand =
            new Command("status", Description = "Get the status of a promotion queue.")
            |> addBranchOptions
            |> addCommonOptions

        statusCommand.Action <- new Status()
        queueCommand.Subcommands.Add(statusCommand)

        let enqueueCommand =
            new Command("enqueue", Description = "Enqueue a promotion set in a promotion queue.")
            |> addOption Options.promotionSetId
            |> addOption Options.workItemId
            |> addBranchOptions
            |> addCommonOptions

        enqueueCommand.Action <- new Enqueue()
        queueCommand.Subcommands.Add(enqueueCommand)

        let pauseCommand =
            new Command("pause", Description = "Pause a promotion queue.")
            |> addBranchOptions
            |> addCommonOptions

        pauseCommand.Action <- new Pause()
        queueCommand.Subcommands.Add(pauseCommand)

        let resumeCommand =
            new Command("resume", Description = "Resume a promotion queue.")
            |> addBranchOptions
            |> addCommonOptions

        resumeCommand.Action <- new Resume()
        queueCommand.Subcommands.Add(resumeCommand)

        let dequeueCommand =
            new Command("dequeue", Description = "Dequeue a promotion set (admin).")
            |> addOption Options.promotionSetId
            |> addBranchOptions
            |> addCommonOptions

        dequeueCommand.Action <- new Dequeue()
        queueCommand.Subcommands.Add(dequeueCommand)

        queueCommand
