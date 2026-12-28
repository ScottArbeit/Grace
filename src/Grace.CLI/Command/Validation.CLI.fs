namespace Grace.CLI.Command

open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Automation
open Grace.Types.Branch
open Grace.Types.Common
open Grace.Types.Validation
open Spectre.Console
open System
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks

/// Groups the validation-set and validation-result command parsers, handlers, and output helpers.
module ValidationCommand =
    /// The JSON result of validation-set create. Grace Server returns only text, so the CLI supplies the ID it sent.
    type CreateValidationSetResult = { ValidationSetId: ValidationSetId }

    /// Keep false in JSON so scripts can distinguish an optional validation from a missing field.
    type ListedValidation =
        {
            Name: string
            Version: string
            [<JsonIgnore(Condition = JsonIgnoreCondition.Never)>]
            RequiredForApply: bool
        }

    /// Groups the validation definitions by ValidationSetId.
    type ListedValidationSet = { ValidationSetId: ValidationSetId; Validations: ListedValidation list }

    /// Gives --select a named property for the server's list, including an empty list.
    type ListValidationSetsResult = { ValidationSets: ListedValidationSet list }

    /// Defines the options parsed by the validation command handlers.
    module private Options =
        let branch =
            new Option<string>(
                "--branch",
                [| "-b"; "--target-branch" |],
                Required = false,
                Description = "ID or name of the Branch that receives the promotions. [default: current branch]",
                Arity = ArgumentArity.ExactlyOne
            )

        let eventType =
            new Option<string>(
                "--event-type",
                Required = true,
                Description = "The event that asks for this validation to run, such as PromotionSetStepsUpdated.",
                Arity = ArgumentArity.ExactlyOne
            )

        let branchNamePattern =
            new Option<string>(
                "--branch-name-pattern",
                Required = false,
                Description = "Ask for this validation only when the receiving Branch's name matches this pattern. * matches any text.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> "*")
            )

        let validationName =
            new Option<string>("--validation-name", Required = true, Description = "The validation's name, such as tests.", Arity = ArgumentArity.ExactlyOne)

        let validationVersion =
            new Option<string>(
                "--validation-version",
                Required = true,
                Description = "The validation's version, such as 1.0.",
                Arity = ArgumentArity.ExactlyOne
            )

        let required =
            new Option<bool>(
                "--required",
                Required = false,
                Description = "Refuse to apply a promotion set to the Branch until this validation passes.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let validationSetId =
            new Option<string>(
                "--validation-set-id",
                Required = false,
                Description = "The ID <Guid> of the validation set that asked for this result.",
                Arity = ArgumentArity.ExactlyOne
            )

        let promotionSetId =
            new Option<string>(
                "--promotion-set-id",
                [| "--promotion-set" |],
                Required = true,
                Description = "The promotion set ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let stepsComputationAttempt =
            new Option<int>(
                "--steps-computation-attempt",
                Required = true,
                Description = "The promotion set's StepsComputationAttempt that was validated. `grace promotion-set get` shows the current one.",
                Arity = ArgumentArity.ExactlyOne
            )

        let status =
            new Option<string>(
                "--status",
                Required = true,
                Description =
                    $"""The validation's result: {listCases<ValidationStatus> ()
                                                  |> String.concat ", "}.""",
                Arity = ArgumentArity.ExactlyOne
            )

        let summary = new Option<string>("--summary", Required = false, Description = "A short description of the result.", Arity = ArgumentArity.ExactlyOne)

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

    /// Parses a Guid, refusing an empty or malformed one with the given message.
    let private parseGuid errorMessage correlationId (value: string) =
        match Guid.TryParse value with
        | true, parsed when parsed <> Guid.Empty -> Ok parsed
        | _ -> Error(GraceError.Create errorMessage correlationId)

    /// Parses the name of a union case, refusing any other text with a message that lists the allowed names.
    let private parseCase<'T> optionName correlationId (value: string) =
        match discriminatedUnionFromString<'T> value with
        | Some case -> Ok case
        | None ->
            let allowed = listCases<'T> () |> String.concat ", "
            Error(GraceError.Create $"'{value}' is not a valid value for {optionName}. Valid values: {allowed}." correlationId)

    /// Refuses blank text with the given message.
    let private requireText errorMessage correlationId (value: string) =
        if String.IsNullOrWhiteSpace value then
            Error(GraceError.Create errorMessage correlationId)
        else
            Ok value

    /// Reads and checks the validation name and version that both commands take.
    let private parseNameAndVersion (parseResult: ParseResult) correlationId =
        parseResult.GetValue Options.validationName
        |> requireText (ValidationResultError.getErrorMessage ValidationResultError.ValidationNameRequired) correlationId
        |> Result.bind (fun name ->
            parseResult.GetValue Options.validationVersion
            |> requireText (ValidationResultError.getErrorMessage ValidationResultError.ValidationVersionRequired) correlationId
            |> Result.map (fun version -> name, version))

    /// Writes a line of text for people, and nothing in the JSON and Silent output modes.
    let private writeForPeople parseResult (markup: string) =
        if
            not (parseResult |> json)
            && not (parseResult |> silent)
        then
            AnsiConsole.MarkupLine markup

    /// Runs validation-set create with the given service functions, so tests can run it without a server. Every value is
    /// checked before the Branch name is looked up.
    let internal createValidationSetWith
        (getBranch: Parameters.Branch.GetBranchParameters -> Task<GraceResult<BranchDto>>)
        (create: Parameters.Validation.CreateValidationSetParameters -> Task<GraceResult<string>>)
        (parseResult: ParseResult)
        =
        task {
            try
                if
                    parseResult |> verbose
                    && not (parseResult |> json)
                then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let correlationId = getCorrelationId parseResult

                let definition =
                    parseResult.GetValue Options.eventType
                    |> parseCase<AutomationEventType> Options.eventType.Name correlationId
                    |> Result.bind (fun eventType ->
                        parseNameAndVersion parseResult correlationId
                        |> Result.map (fun (name, version) -> eventType, name, version))

                match definition with
                | Error error -> return Error error
                | Ok (eventType, name, version) ->
                    match! PromotionSetCommand.resolveTargetBranchId getBranch Options.branch parseResult graceIds with
                    | Error error -> return Error error
                    | Ok branchId when branchId = BranchId.Empty ->
                        return Error(GraceError.Create (ValidationSetError.getErrorMessage ValidationSetError.InvalidTargetBranchId) correlationId)
                    | Ok branchId ->
                        let validationSetId = Guid.NewGuid()

                        // Grace Server records a Pass for a Synchronous validation without running anything (Issue #1657), so a
                        // result recorded by a CI job needs AsyncCallback.
                        let parameters =
                            Parameters.Validation.CreateValidationSetParameters(
                                ValidationSetId = validationSetId.ToString(),
                                TargetBranchId = branchId.ToString(),
                                Rules =
                                    [
                                        { EventTypes = [ eventType ]; BranchNameGlob = parseResult.GetValue Options.branchNamePattern }
                                    ],
                                Validations =
                                    [
                                        {
                                            Name = name
                                            Version = version
                                            ExecutionMode = ValidationExecutionMode.AsyncCallback
                                            RequiredForApply = parseResult.GetValue Options.required
                                        }
                                    ],
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                CorrelationId = correlationId
                            )

                        match! create parameters with
                        | Error error -> return Error error
                        | Ok returnValue ->
                            writeForPeople parseResult $"[green]Created validation set[/] {validationSetId} [green]for Branch[/] {branchId}"

                            // Keep the server's envelope, so only ReturnValue differs from the response.
                            return
                                Ok
                                    {
                                        ReturnValue = { ValidationSetId = validationSetId }
                                        EventTime = returnValue.EventTime
                                        CorrelationId = returnValue.CorrelationId
                                        Properties = returnValue.Properties
                                    }
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Runs validation-result record with the given service function, so tests can run it without a server.
    let internal recordValidationResultWith
        (record: Parameters.Validation.RecordValidationResultParameters -> Task<GraceResult<ValidationResultDto>>)
        (parseResult: ParseResult)
        =
        task {
            try
                if
                    parseResult |> verbose
                    && not (parseResult |> json)
                then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let correlationId = getCorrelationId parseResult
                let attempt = parseResult.GetValue Options.stepsComputationAttempt

                /// Checks --validation-set-id only when it was given. An explicit blank value is refused.
                let validationSetId =
                    if isNull (parseResult.GetResult Options.validationSetId) then
                        Ok String.Empty
                    else
                        parseResult.GetValue Options.validationSetId
                        |> parseGuid (ValidationResultError.getErrorMessage ValidationResultError.InvalidValidationSetId) correlationId
                        |> Result.map string

                let promotionSetId =
                    parseResult.GetValue Options.promotionSetId
                    |> parseGuid (ValidationResultError.getErrorMessage ValidationResultError.InvalidPromotionSetId) correlationId

                let status =
                    parseResult.GetValue Options.status
                    |> parseCase<ValidationStatus> Options.status.Name correlationId

                match validationSetId, promotionSetId, status, parseNameAndVersion parseResult correlationId with
                | Error error, _, _, _
                | _, Error error, _, _
                | _, _, Error error, _
                | _, _, _, Error error -> return Error error
                | Ok _, Ok _, Ok _, Ok _ when attempt <= 0 ->
                    return Error(GraceError.Create (ValidationResultError.getErrorMessage ValidationResultError.InvalidStepsComputationAttempt) correlationId)
                | Ok validationSetId, Ok promotionSetId, Ok status, Ok (name, version) ->
                    let parameters =
                        Parameters.Validation.RecordValidationResultParameters(
                            ValidationSetId = validationSetId,
                            PromotionSetId = promotionSetId.ToString(),
                            StepsComputationAttempt = attempt,
                            ValidationName = name,
                            ValidationVersion = version,
                            Status = getDiscriminatedUnionCaseName status,
                            Summary =
                                (parseResult.GetValue Options.summary
                                 |> Option.ofObj
                                 |> Option.defaultValue String.Empty),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = correlationId
                        )

                    match! record parameters with
                    | Error error -> return Error error
                    | Ok returnValue ->
                        writeForPeople
                            parseResult
                            $"[green]Recorded[/] {getDiscriminatedUnionCaseName status} [green]for validation[/] {Markup.Escape name} {Markup.Escape version} [green]of promotion set[/] {promotionSetId}"

                        return Ok returnValue
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Keeps the SDK response metadata when naming the fields that --select can read.
    let private withResult (response: GraceReturnValue<'T>) value =
        { ReturnValue = value; EventTime = response.EventTime; CorrelationId = response.CorrelationId; Properties = response.Properties }

    /// Shows the same ID and validation details in text and JSON.
    let private listedSet (item: ValidationSetDto) =
        {
            ValidationSetId = item.ValidationSetId
            Validations =
                item.Validations
                |> List.map (fun validation -> { Name = validation.Name; Version = validation.Version; RequiredForApply = validation.RequiredForApply })
        }

    /// Lists the current or specified Branch's validation sets without changing any validation.
    let internal listValidationSetsWith
        (getBranch: Parameters.Branch.GetBranchParameters -> Task<GraceResult<BranchDto>>)
        (listSets: Parameters.Validation.ListValidationSetsParameters -> Task<GraceResult<ValidationSetDto list>>)
        (parseResult: ParseResult)
        =
        task {
            try
                if verbose parseResult && not (json parseResult) then
                    printParseResult parseResult

                let ids = getNormalizedIdsAndNames parseResult
                let correlationId = getCorrelationId parseResult
                let invalidBranch = GraceError.Create (ValidationSetError.getErrorMessage ValidationSetError.InvalidTargetBranchId) correlationId

                // The shared resolver treats the empty Guid as a name. Refuse it before a lookup.
                match Guid.TryParse(parseResult.GetValue Options.branch) with
                | true, id when id = Guid.Empty -> return Error invalidBranch
                | _ ->
                    match! PromotionSetCommand.resolveTargetBranchId getBranch Options.branch parseResult ids with
                    | Error error -> return Error error
                    | Ok branchId when branchId = BranchId.Empty -> return Error invalidBranch
                    | Ok branchId ->
                        let parameters =
                            Parameters.Validation.ListValidationSetsParameters(
                                TargetBranchId = string branchId,
                                OwnerId = ids.OwnerIdString,
                                OwnerName = ids.OwnerName,
                                OrganizationId = ids.OrganizationIdString,
                                OrganizationName = ids.OrganizationName,
                                RepositoryId = ids.RepositoryIdString,
                                RepositoryName = ids.RepositoryName,
                                CorrelationId = correlationId
                            )

                        match! listSets parameters with
                        | Error error -> return Error error
                        | Ok response ->
                            let sets = response.ReturnValue |> List.map listedSet

                            if sets.IsEmpty then writeForPeople parseResult "No validation sets."

                            for item in sets do
                                writeForPeople parseResult $"[green]Validation set[/] {item.ValidationSetId}"

                                for validation in item.Validations do
                                    let status = if validation.RequiredForApply then "required" else "optional"
                                    writeForPeople parseResult $"  {Markup.Escape validation.Name} {Markup.Escape validation.Version} ({status})"

                            return Ok(withResult response { ValidationSets = sets })
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes validation-set list through the Grace SDK.
    type ListValidationSets() =
        inherit AsynchronousCommandLineAction()

        /// Renders the list or the lookup or service error.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = listValidationSetsWith Grace.SDK.Branch.Get Grace.SDK.ValidationSet.List parseResult
                return result |> renderOutput parseResult
            }

    /// Executes validation-set create through the Grace SDK.
    type CreateValidationSet() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous create action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = createValidationSetWith Grace.SDK.Branch.Get Grace.SDK.ValidationSet.Create parseResult
                return result |> renderOutput parseResult
            }

    /// Executes validation-result record through the Grace SDK.
    type RecordValidationResult() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous record action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = recordValidationResultWith Grace.SDK.ValidationResult.Record parseResult
                return result |> renderOutput parseResult
            }

    /// Adds the options that select the Repository.
    let private addRepositoryOptions (command: Command) =
        command
        |> addOption Options.ownerName
        |> addOption Options.ownerId
        |> addOption Options.organizationName
        |> addOption Options.organizationId
        |> addOption Options.repositoryName
        |> addOption Options.repositoryId

    /// Builds the validation-set command.
    let BuildValidationSet =
        let createCommand =
            new Command("create", Description = "Create a validation set with one validation for a Branch.")
            |> addOption Options.branch
            |> addOption Options.eventType
            |> addOption Options.branchNamePattern
            |> addOption Options.validationName
            |> addOption Options.validationVersion
            |> addOption Options.required
            |> addRepositoryOptions

        createCommand.Action <- new CreateValidationSet()

        let listCommand =
            new Command("list", Description = "List the validation sets for a Branch.")
            |> addOption Options.branch
            |> addRepositoryOptions

        listCommand.Action <- new ListValidationSets()

        let validationSetCommand = new Command("validation-set", Description = "Manage the validations a Branch asks for.")
        validationSetCommand.Subcommands.Add createCommand
        validationSetCommand.Subcommands.Add listCommand
        validationSetCommand

    /// Builds the validation-result command.
    let BuildValidationResult =
        let recordCommand =
            new Command("record", Description = "Record the result of one validation of a promotion set.")
            |> addOption Options.validationSetId
            |> addOption Options.promotionSetId
            |> addOption Options.stepsComputationAttempt
            |> addOption Options.validationName
            |> addOption Options.validationVersion
            |> addOption Options.status
            |> addOption Options.summary
            |> addRepositoryOptions

        recordCommand.Action <- new RecordValidationResult()

        let validationResultCommand = new Command("validation-result", Description = "Record validation results.")
        validationResultCommand.Subcommands.Add recordCommand
        validationResultCommand
