namespace Grace.CLI.Command

open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.PromotionSet
open Grace.Types.Common
open Grace.Types.Webhooks
open Spectre.Console
open System
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups the promotion set command parser, handlers, and output helpers.
module PromotionSetCommand =
    /// Defines the options parsed by the promotion set command handlers.
    module private Options =
        let promotionSetId =
            new Option<string>(
                "--promotion-set",
                [| "--promotion-set-id"; "--promotionSetId" |],
                Required = true,
                Description = "The promotion set ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let promotionSetIdOptional =
            new Option<string>(
                "--promotion-set",
                [| "--promotion-set-id"; "--promotionSetId" |],
                Required = false,
                Description = "The promotion set ID <Guid>. If omitted, a new one is generated.",
                Arity = ArgumentArity.ExactlyOne
            )

        let targetBranchId =
            new Option<string>(
                "--target-branch-id",
                [| "--target-branch" |],
                Required = true,
                Description = "The target branch ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let branch =
            new Option<string>(
                "--branch",
                [| "-b"; "--target-branch" |],
                Required = false,
                Description = "Target branch ID or name. [default: current branch]",
                Arity = ArgumentArity.ExactlyOne
            )

        let promotionPointersFile =
            new Option<string>(
                "--promotion-pointers-file",
                [| "--pointers-file"; "--input-file" |],
                Required = true,
                Description = "Path to a JSON file containing PromotionPointer entries.",
                Arity = ArgumentArity.ExactlyOne
            )

        let expectedAttemptId = new Option<Guid>("--expected-attempt-id", Required = true, Description = "Attempt returned by recompute-status.")

        let reason =
            new Option<string>(
                "--reason",
                [| "--recompute-reason" |],
                Required = false,
                Description = "Optional reason for recomputing the promotion set.",
                Arity = ArgumentArity.ExactlyOne
            )

        let force =
            new Option<bool>(
                OptionName.Force,
                [| "-f"; "--force" |],
                Required = false,
                Description = "Force logical deletion of the promotion set.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let deleteReason =
            new Option<string>(
                OptionName.DeleteReason,
                Required = false,
                Description = "Optional reason for deleting the promotion set.",
                Arity = ArgumentArity.ExactlyOne
            )

        let allConflicts = new Option<bool>("--all", Description = "List all conflicting paths and version identities.")
        let conflictPath = new Option<string>("--path", Description = "Inspect one conflicting RelativePath.")

        let stepId =
            new Option<string>(
                "--step",
                [| "--step-id"; "--stepId" |],
                Required = true,
                Description = "The promotion set step ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let blockedCorrelationId =
            new Option<string>(
                "--blocked-correlation-id",
                Required = true,
                Description = "BlockedCorrelationId returned by conflicts show for the decisions in this file.",
                Arity = ArgumentArity.ExactlyOne
            )

        let decisionsFile =
            new Option<string>(
                "--decisions-file",
                [| "--decisionsFile" |],
                Required = true,
                Description = "Path to a JSON file containing ConflictResolutionDecision entries.",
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

    /// Models the explicit access-assignment scope selected by mutually exclusive CLI options.
    type private ConflictStepDisplay =
        {
            StepId: PromotionSetStepId
            Order: int
            ConflictStatus: string
            ConflictSummaryArtifactId: ArtifactId option
            DownloadUri: UriWithSharedAccessSignature option
            DownloadUriError: string option
        }

    /// Preserve the saved-step display when no blocked inspection was returned.
    type private ConflictShowResult =
        {
            PromotionSetId: PromotionSetId
            Status: string
            StepsComputationStatus: string
            StepsComputationAttempt: int
            ConflictedSteps: ConflictStepDisplay list
            ConflictInspection: System.Text.Json.Serialization.Skippable<ConflictInspection>
        }

    /// Defines structured data exchanged by CLI helpers.
    type private ConflictDecisionsWrapper = { Decisions: ConflictResolutionDecision list }
    /// Defines structured data exchanged by CLI helpers.
    type private PromotionPointersWrapper = { PromotionPointers: PromotionPointer list }

    /// Tries to map parse guid and returns a GraceError instead of throwing on unsupported input.
    let private tryParseGuid (value: string) (errorMessage: string) (parseResult: ParseResult) =
        let mutable parsed = Guid.Empty

        if
            String.IsNullOrWhiteSpace(value)
            || Guid.TryParse(value, &parsed) = false
            || parsed = Guid.Empty
        then
            Error(GraceError.Create errorMessage (getCorrelationId parseResult))
        else
            Ok parsed

    /// Parses command input into typed values.
    let private parseOptionalPromotionSetId (value: string) (parseResult: ParseResult) =
        if String.IsNullOrWhiteSpace(value) then
            Ok(Guid.NewGuid())
        else
            tryParseGuid value (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult

    /// Tries to map deserialize decisions from file and returns a GraceError instead of throwing on unsupported input.
    let private tryDeserializeDecisionsFromFile (filePath: string) =
        if not <| File.Exists filePath then
            Error $"Decisions file does not exist: {filePath}"
        else
            try
                let fileContent = File.ReadAllText filePath

                let decisionsResult =
                    try
                        Ok(JsonSerializer.Deserialize<ConflictResolutionDecision list>(fileContent, Constants.JsonSerializerOptions))
                    with _ ->
                        try
                            let wrapped = JsonSerializer.Deserialize<ConflictDecisionsWrapper>(fileContent, Constants.JsonSerializerOptions)
                            Ok wrapped.Decisions
                        with _ ->
                            Error "Decisions file must be valid JSON as an array or { \"decisions\": [...] }."

                match decisionsResult with
                | Ok decisions when List.isEmpty decisions -> Error "Decisions file must contain at least one decision."
                | Ok decisions -> Ok decisions
                | Error error -> Error error
            with ex ->
                Error($"Unable to read decisions file: {ex.Message}")

    /// Tries to map deserialize promotion pointers from file and returns a GraceError instead of throwing on unsupported input.
    let private tryDeserializePromotionPointersFromFile (filePath: string) =
        if not <| File.Exists filePath then
            Error $"Promotion pointers file does not exist: {filePath}"
        else
            try
                let fileContent = File.ReadAllText filePath

                let pointersResult =
                    try
                        Ok(JsonSerializer.Deserialize<PromotionPointer list>(fileContent, Constants.JsonSerializerOptions))
                    with _ ->
                        try
                            let wrapped = JsonSerializer.Deserialize<PromotionPointersWrapper>(fileContent, Constants.JsonSerializerOptions)
                            Ok wrapped.PromotionPointers
                        with _ ->
                            Error "Promotion pointers file must be valid JSON as an array or { \"promotionPointers\": [...] }."

                match pointersResult with
                | Ok pointers ->
                    let normalizedPointers = if obj.ReferenceEquals(box pointers, null) then [] else pointers

                    if List.isEmpty normalizedPointers then
                        Error "Promotion pointers file must contain at least one entry."
                    else
                        Ok normalizedPointers
                | Error error -> Error error
            with ex ->
                Error($"Unable to read promotion pointers file: {ex.Message}")

    /// Tries to map approval summary from properties and returns a GraceError instead of throwing on unsupported input.
    let internal tryApprovalSummaryFromProperties (properties: Collections.Generic.IDictionary<string, obj>) =
        match properties.TryGetValue("ApprovalSummary") with
        | true, value when not (isNull value) ->
            try
                match value with
                | :? PromotionSetApprovalSummary as summary -> Option.Some summary
                | :? JsonElement as jsonElement -> Option.Some(jsonElement.Deserialize<PromotionSetApprovalSummary>(Constants.JsonSerializerOptions))
                | _ ->
                    let jsonText = JsonSerializer.Serialize(value, Constants.JsonSerializerOptions)
                    Option.Some(JsonSerializer.Deserialize<PromotionSetApprovalSummary>(jsonText, Constants.JsonSerializerOptions))
            with _ ->
                Option.None
        | _ -> Option.None

    /// Reads the server's answer to whether the receiving Branch has moved since the steps were computed. None means the
    /// server gave no answer.
    let private tryStepsOutOfDateFromProperties (properties: Collections.Generic.IDictionary<string, obj>) =
        match properties.TryGetValue "StepsOutOfDate" with
        | true, (:? bool as answer) -> Some answer
        | true, (:? JsonElement as answer) when answer.ValueKind = JsonValueKind.True || answer.ValueKind = JsonValueKind.False -> Some(answer.GetBoolean())
        | _ -> Option.None

    /// The warning for steps that are out of date, or that should have an answer and don't. An applied PromotionSet or one
    /// without computed steps needs no warning.
    let private stepsOutOfDateWarning (promotionSet: PromotionSetDto) (stepsOutOfDate: bool option) =
        match stepsOutOfDate with
        | Some true -> Some "These steps are out of date. The receiving Branch has moved since they were computed, so Apply recomputes them first."
        | Option.None when
            promotionSet.StepsComputationStatus = StepsComputationStatus.Computed
            && promotionSet.Status <> PromotionSetStatus.Succeeded
            ->
            Some "Grace couldn't check whether these steps are out of date."
        | _ -> Option.None

    /// Reads promotion set from ParseResult, local configuration, or Grace ids.
    let private readPromotionSet (inspection: ConflictInspectionRequest option) (graceIds: GraceIds) (promotionSetId: PromotionSetId) =
        let parameters =
            Parameters.PromotionSet.GetPromotionSetParameters(
                ConflictInspection = inspection,
                PromotionSetId = promotionSetId.ToString(),
                OwnerId = graceIds.OwnerIdString,
                OwnerName = graceIds.OwnerName,
                OrganizationId = graceIds.OrganizationIdString,
                OrganizationName = graceIds.OrganizationName,
                RepositoryId = graceIds.RepositoryIdString,
                RepositoryName = graceIds.RepositoryName,
                CorrelationId = graceIds.CorrelationId
            )

        Grace.SDK.PromotionSet.Get(parameters)

    /// Ordinary Get never requests conflict inspection.
    let private getPromotionSet = readPromotionSet Option.None

    /// Reads artifact download uri from ParseResult, local configuration, or Grace ids.
    let private getArtifactDownloadUri (graceIds: GraceIds) (artifactId: ArtifactId) =
        let parameters =
            Parameters.Artifact.GetArtifactDownloadUriParameters(
                ArtifactId = artifactId.ToString(),
                OwnerId = graceIds.OwnerIdString,
                OwnerName = graceIds.OwnerName,
                OrganizationId = graceIds.OrganizationIdString,
                OrganizationName = graceIds.OrganizationName,
                RepositoryId = graceIds.RepositoryIdString,
                RepositoryName = graceIds.RepositoryName,
                CorrelationId = graceIds.CorrelationId
            )

        Artifact.GetDownloadUri(parameters)

    /// Renders promotion set results only when the selected output mode includes human-readable console text.
    let private renderPromotionSet (parseResult: ParseResult) (promotionSet: PromotionSetDto) =
        if not (parseResult |> json) && not (parseResult |> silent) then
            let table = Table(Border = TableBorder.Rounded)
            table.AddColumn("Field") |> ignore
            table.AddColumn("Value") |> ignore

            table.AddRow("PromotionSetId", Markup.Escape(promotionSet.PromotionSetId.ToString()))
            |> ignore

            table.AddRow("TargetBranchId", Markup.Escape(promotionSet.TargetBranchId.ToString()))
            |> ignore

            table.AddRow("Status", Markup.Escape(getDiscriminatedUnionCaseName promotionSet.Status))
            |> ignore

            table.AddRow("StepsComputationStatus", Markup.Escape(getDiscriminatedUnionCaseName promotionSet.StepsComputationStatus))
            |> ignore

            table.AddRow("StepsComputationAttempt", promotionSet.StepsComputationAttempt.ToString())
            |> ignore

            table.AddRow("StepCount", promotionSet.Steps.Length.ToString()) |> ignore

            AnsiConsole.Write(table)

    /// Renders the warning that a PromotionSet's steps are out of date or couldn't be checked, in human-readable output only.
    let private renderStepsOutOfDateWarning (parseResult: ParseResult) (promotionSet: PromotionSetDto) (stepsOutOfDate: bool option) =
        if not (parseResult |> json) && not (parseResult |> silent) then
            stepsOutOfDateWarning promotionSet stepsOutOfDate
            |> Option.iter (fun warning -> AnsiConsole.MarkupLine($"[yellow]{Markup.Escape warning}[/]"))

    /// Renders promotion set with approval summary results only when the selected output mode includes human-readable console text.
    let internal renderPromotionSetWithApprovalSummary
        (parseResult: ParseResult)
        (promotionSet: PromotionSetDto)
        (properties: Collections.Generic.IDictionary<string, obj>)
        =
        let approvalSummary = tryApprovalSummaryFromProperties properties
        renderPromotionSet parseResult promotionSet
        renderStepsOutOfDateWarning parseResult promotionSet (tryStepsOutOfDateFromProperties properties)

        match approvalSummary with
        | Option.Some summary when summary.State <> PromotionSetApprovalState.NotRequired -> ApprovalCommand.renderApprovalSummary parseResult summary
        | _ -> ()

    /// Renders promotion set list results only when the selected output mode includes human-readable console text. The Status
    /// of each set in `outOfDate` says that its steps are out of date.
    let private renderPromotionSetListMarking
        (outOfDate: Set<PromotionSetId>)
        (parseResult: ParseResult)
        (items: (PromotionSetDto * PromotionSetApprovalSummary option) seq)
        =
        if not (parseResult |> json) && not (parseResult |> silent) then
            let table = Table(Border = TableBorder.Rounded)
            table.AddColumn("PromotionSetId") |> ignore
            table.AddColumn("TargetBranchId") |> ignore
            table.AddColumn("Status") |> ignore
            table.AddColumn("Approval") |> ignore
            table.AddColumn("ApprovalRequestId") |> ignore

            items
            |> Seq.iter (fun (promotionSet, summary) ->
                let approvalState =
                    summary
                    |> Option.map (fun value -> getDiscriminatedUnionCaseName value.State)
                    |> Option.defaultValue "-"

                let approvalRequestId =
                    summary
                    |> Option.bind (fun value -> value.ApprovalRequestId)
                    |> Option.map string
                    |> Option.defaultValue "-"

                let status = getDiscriminatedUnionCaseName promotionSet.Status

                table.AddRow(
                    Markup.Escape(promotionSet.PromotionSetId.ToString()),
                    Markup.Escape(promotionSet.TargetBranchId.ToString()),
                    Markup.Escape(
                        if outOfDate.Contains promotionSet.PromotionSetId then
                            $"{status} (out of date)"
                        else
                            status
                    ),
                    Markup.Escape(approvalState),
                    Markup.Escape(approvalRequestId)
                )
                |> ignore)

            AnsiConsole.Write(table)

    /// Renders a promotion set list without marking any set as out of date.
    let internal renderPromotionSetList parseResult items = renderPromotionSetListMarking Set.empty parseResult items

    /// Renders promotion set events results only when the selected output mode includes human-readable console text.
    let private renderPromotionSetEvents (parseResult: ParseResult) (promotionSetId: PromotionSetId) (events: PromotionSetEvent seq) =
        if not (parseResult |> json) && not (parseResult |> silent) then
            let eventsList = events |> Seq.toList

            if List.isEmpty eventsList then
                AnsiConsole.MarkupLine($"[yellow]No events found for promotion set[/] {Markup.Escape(promotionSetId.ToString())}.")
            else
                let table = Table(Border = TableBorder.Rounded)
                table.AddColumn("Timestamp") |> ignore
                table.AddColumn("Event") |> ignore
                table.AddColumn("Principal") |> ignore

                eventsList
                |> List.iter (fun promotionSetEvent ->
                    table.AddRow(
                        Markup.Escape(promotionSetEvent.Metadata.Timestamp.ToString()),
                        Markup.Escape(getDiscriminatedUnionCaseName promotionSetEvent.Event),
                        Markup.Escape(promotionSetEvent.Metadata.Principal)
                    )
                    |> ignore)

                AnsiConsole.Write(table)

    /// Builds command objects or parameters for execution.
    let private buildConflictStepDisplay
        (getArtifactDownloadUri: GraceIds -> ArtifactId -> Task<GraceResult<Grace.Types.Artifact.ArtifactDownloadUriResult>>)
        (graceIds: GraceIds)
        (step: PromotionSetStep)
        =
        task {
            let baseDisplay =
                {
                    StepId = step.StepId
                    Order = step.Order
                    ConflictStatus = getDiscriminatedUnionCaseName step.ConflictStatus
                    ConflictSummaryArtifactId = step.ConflictSummaryArtifactId
                    DownloadUri = Option.None
                    DownloadUriError = Option.None
                }

            match step.ConflictSummaryArtifactId with
            | Option.None -> return baseDisplay
            | Option.Some artifactId ->
                match! getArtifactDownloadUri graceIds artifactId with
                | Ok returnValue -> return { baseDisplay with DownloadUri = Option.Some returnValue.ReturnValue.DownloadUri }
                | Error error -> return { baseDisplay with DownloadUriError = Option.Some error.Error }
        }

    /// Use the reversible JSON representation when a terminal would replace characters or interpret control codes.
    let internal proposalPreview (encoding: Text.Encoding) (content: string) =
        let controls =
            content.Replace("\r\n", "\n")
            |> Seq.exists (fun c -> Char.IsControl c && c <> '\n' && c <> '\t')

        if controls || encoding.GetString(encoding.GetBytes content) <> content then
            "Proposed text (JSON escaped):", serialize content
        else
            "Proposed text:", content

    /// Renders conflict summary results only when the selected output mode includes human-readable console text.
    let private renderConflictSummary (parseResult: ParseResult) (promotionSet: PromotionSetDto) (stepsOutOfDate: bool option) (result: ConflictShowResult) =
        if not (parseResult |> json) && not (parseResult |> silent) then
            AnsiConsole.MarkupLine($"[bold]Promotion Set[/] {Markup.Escape(result.PromotionSetId.ToString())}")

            AnsiConsole.MarkupLine(
                $"[bold]Status:[/] {Markup.Escape(result.Status)}  [bold]Computation:[/] {Markup.Escape(result.StepsComputationStatus)}  [bold]Attempt:[/] {result.StepsComputationAttempt}"
            )

            renderStepsOutOfDateWarning parseResult promotionSet stepsOutOfDate

            let isBlocked = promotionSet.Status = PromotionSetStatus.Blocked

            if isBlocked then
                match promotionSet.StepsComputationError with
                | Option.Some reason when not (String.IsNullOrWhiteSpace reason) -> AnsiConsole.MarkupLine($"[red]Blocked:[/] {Markup.Escape(reason)}")
                | _ -> AnsiConsole.MarkupLine("[red]Blocked:[/] The blocking details are unavailable.")

            let inspection = System.Text.Json.Serialization.Skippable.toOption result.ConflictInspection

            if inspection.IsSome then
                let page = inspection.Value
                AnsiConsole.WriteLine($"Step {page.Order} of {promotionSet.Steps.Length} ({page.StepId}), blocked command {page.BlockedCorrelationId}")
                AnsiConsole.WriteLine($"Conflict report {page.ReportStatus}. Showing {page.ReturnedCount} of {page.TotalCount} conflicts.")

                if
                    page.ReturnedCount = 0
                    && page.Complete
                    && not (String.IsNullOrEmpty(parseResult.GetValue Options.conflictPath))
                then
                    AnsiConsole.WriteLine("The requested path is not among the conflicts for this step.")

                for entry in page.Entries do
                    AnsiConsole.WriteLine($"{entry.RelativePath}  {entry.Kind}")

                    if entry.AccumulatedPath <> entry.IncomingPath then
                        let accumulated = Option.defaultValue "(absent)" entry.AccumulatedPath
                        let incoming = Option.defaultValue "(absent)" entry.IncomingPath
                        AnsiConsole.WriteLine($"  Accumulated  {accumulated}")
                        AnsiConsole.WriteLine($"  Incoming     {incoming}")

                    if not (String.IsNullOrEmpty(parseResult.GetValue Options.conflictPath)) then
                        match
                            entry.Analysis
                            |> Option.bind (fun analysis -> analysis.ProposedResolution)
                            |> Option.bind (fun outcome -> System.Text.Json.Serialization.Skippable.toOption outcome.Proposal)
                        with
                        | Some(ConflictProposal.Text "") -> AnsiConsole.WriteLine("Proposal: keep an empty file.")
                        | Some(ConflictProposal.Text content) when not (isNull content) ->
                            let label, preview = proposalPreview Console.OutputEncoding content
                            AnsiConsole.WriteLine label
                            AnsiConsole.WriteLine preview
                        | Some ConflictProposal.Delete -> AnsiConsole.WriteLine("Proposal: delete this file.")
                        | _ when entry.IsBinary = Some false -> AnsiConsole.WriteLine("No saved proposal is available.")
                        | _ -> ()

                        AnsiConsole.WriteLine(serialize entry)

                match page.Recovery with
                | Some message -> AnsiConsole.WriteLine message
                | _ when page.ReturnedCount < page.TotalCount ->
                    AnsiConsole.WriteLine($"View all paths with grace promotion-set conflicts show --promotion-set {page.PromotionSetId} --all")
                | _ -> ()
            elif List.isEmpty result.ConflictedSteps then
                if not isBlocked then
                    let steps = if stepsOutOfDate = Some false then "current" else "saved"

                    AnsiConsole.MarkupLine($"[yellow]No conflicts found on the {steps} PromotionSet steps.[/]")
            else
                if isBlocked then
                    AnsiConsole.MarkupLine("[yellow]These conflict rows come from the saved steps and may not match the computation that blocked.[/]")

                let table = Table(Border = TableBorder.Rounded)

                table.AddColumns([| "Order"; "StepId"; "ConflictStatus"; "ArtifactId"; "DownloadUri" |])
                |> ignore

                result.ConflictedSteps
                |> List.iter (fun step ->
                    let artifactIdText =
                        match step.ConflictSummaryArtifactId with
                        | Option.Some artifactId -> Markup.Escape(artifactId.ToString())
                        | Option.None -> "-"

                    let downloadUriText =
                        match step.DownloadUri, step.DownloadUriError with
                        | Option.Some uri, _ -> Markup.Escape(uri.ToString())
                        | Option.None, Option.Some error -> Markup.Escape($"Unavailable: {error}")
                        | _ -> "-"

                    table.AddRow(
                        step.Order.ToString(),
                        Markup.Escape(step.StepId.ToString()),
                        Markup.Escape(step.ConflictStatus),
                        artifactIdText,
                        downloadUriText
                    )
                    |> ignore)

                AnsiConsole.Write(table)

    /// Combine pages only while the server continues the original block.
    let private readPages (read: ConflictInspectionRequest -> Task<GraceResult<PromotionSetDto>>) request =
        task {
            let entries = ResizeArray<ConflictEntry>()
            let mutable next = Some request
            let mutable result = Error(GraceError.Create "Conflict inspection failed." "")

            while next.IsSome do
                let current = next.Value
                next <- Option.None

                match! read current with
                | Error error -> result <- Error error
                | Ok response ->
                    match response.Properties.TryGetValue "ConflictInspection" with
                    | true, value ->
                        let page = deserialize<ConflictInspection>(serialize value)

                        if
                            page.PromotionSetId <> response.ReturnValue.PromotionSetId
                            || (current.Offset > 0 && page.BlockedCorrelationId <> current.BlockedCorrelationId)
                        then
                            result <- Error(GraceError.Create "The blocked computation changed. Refresh the conflict summary." response.CorrelationId)
                        else
                            entries.AddRange page.Entries

                            match page.NextOffset with
                            | Some offset when offset > current.Offset ->
                                next <- Some { current with Offset = offset; BlockedCorrelationId = page.BlockedCorrelationId }
                            | Some _ -> result <- Error(GraceError.Create "Invalid conflict continuation." response.CorrelationId)
                            | _ ->
                                result <-
                                    Ok(
                                        response,
                                        Some
                                            { page with
                                                Entries = List.ofSeq entries
                                                ReturnedCount = entries.Count
                                                AvailableCount = max entries.Count page.AvailableCount
                                            }
                                    )
                    | _ when current.Offset > 0 || response.ReturnValue.PromotionSetId = PromotionSetId.Empty ->
                        result <- Error(GraceError.Create "PromotionSet unavailable." response.CorrelationId)
                    | _ -> result <- Ok(response, Option.None)

            return result
        }

    /// Routes the show conflicts command from parsed options through validation, the SDK call, and result rendering.
    let private showConflictsWithHandler
        (getPromotionSet: GraceIds -> PromotionSetId -> ConflictInspectionRequest -> Task<GraceResult<PromotionSetDto>>)
        (getArtifactDownloadUri: GraceIds -> ArtifactId -> Task<GraceResult<Grace.Types.Artifact.ArtifactDownloadUriResult>>)
        (parseResult: ParseResult)
        =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let all = parseResult.GetValue Options.allConflicts
                    let path = parseResult.GetValue Options.conflictPath

                    if all && not (String.IsNullOrEmpty path) then
                        invalidArg "--path" "Choose either --all or --path."

                    let request = { Path = path; Offset = 0; BlockedCorrelationId = ""; PageSize = if all then 500 else 0 }

                    match! readPages (getPromotionSet graceIds promotionSetId) request with
                    | Error error -> return Error error
                    | Ok(response, inspection) ->
                        let promotionSet = response.ReturnValue
                        let stepsOutOfDate = tryStepsOutOfDateFromProperties response.Properties

                        let conflictedSteps =
                            (if inspection.IsSome then [] else promotionSet.Steps)
                            |> List.filter (fun step ->
                                step.ConflictStatus <> StepConflictStatus.NoConflicts
                                || step.ConflictSummaryArtifactId.IsSome)

                        let! displays =
                            conflictedSteps
                            |> List.map (buildConflictStepDisplay getArtifactDownloadUri graceIds)
                            |> List.toArray
                            |> Task.WhenAll

                        let result =
                            {
                                PromotionSetId = promotionSet.PromotionSetId
                                Status = getDiscriminatedUnionCaseName promotionSet.Status
                                StepsComputationStatus = getDiscriminatedUnionCaseName promotionSet.StepsComputationStatus
                                StepsComputationAttempt = promotionSet.StepsComputationAttempt
                                ConflictedSteps = displays |> Array.toList
                                ConflictInspection = System.Text.Json.Serialization.Skippable.ofOption inspection
                            }

                        renderConflictSummary parseResult promotionSet stepsOutOfDate result
                        let returnValue = GraceReturnValue.Create result graceIds.CorrelationId

                        stepsOutOfDate
                        |> Option.iter (fun answer -> returnValue.enhance ("StepsOutOfDate", answer) |> ignore)

                        return Ok returnValue
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Runs the show conflicts command with injected reads and returns the CLI exit code.
    let internal showConflictsWith
        (getPromotionSet: GraceIds -> PromotionSetId -> ConflictInspectionRequest -> Task<GraceResult<PromotionSetDto>>)
        (getArtifactDownloadUri: GraceIds -> ArtifactId -> Task<GraceResult<Grace.Types.Artifact.ArtifactDownloadUriResult>>)
        (parseResult: ParseResult)
        =
        task {
            let! result = showConflictsWithHandler getPromotionSet getArtifactDownloadUri parseResult
            return result |> renderOutput parseResult
        }

    /// Executes the show conflicts command by binding ParseResult values to the SDK request and CLI output contract.
    type ShowConflicts() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous show conflicts action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            showConflictsWith (fun ids id request -> readPromotionSet (Some request) ids id) getArtifactDownloadUri parseResult

    /// Routes the create promotion set command from parsed options through validation, the SDK call, and result rendering.
    let private createPromotionSetHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetIdOptional)
                let targetBranchIdRaw = parseResult.GetValue(Options.targetBranchId)

                match parseOptionalPromotionSetId promotionSetIdRaw parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    match tryParseGuid targetBranchIdRaw (QueueError.getErrorMessage QueueError.InvalidTargetBranchId) parseResult with
                    | Error error -> return Error error
                    | Ok targetBranchId ->
                        let parameters =
                            Parameters.PromotionSet.CreatePromotionSetParameters(
                                PromotionSetId = promotionSetId.ToString(),
                                TargetBranchId = targetBranchId.ToString(),
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result = Grace.SDK.PromotionSet.Create(parameters)

                        match result with
                        | Ok returnValue ->
                            if not (parseResult |> json) && not (parseResult |> silent) then
                                AnsiConsole.MarkupLine(
                                    $"[green]Created promotion set[/] {Markup.Escape(promotionSetId.ToString())} [green]for target branch[/] {Markup.Escape(targetBranchId.ToString())}"
                                )

                            return Ok returnValue
                        | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the create promotion set command by binding ParseResult values to the SDK request and CLI output contract.
    type CreatePromotionSet() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous create promotion set action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = createPromotionSetHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Reads promotion set handler from ParseResult, local configuration, or Grace ids.
    let private getPromotionSetHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    match! getPromotionSet graceIds promotionSetId with
                    | Ok returnValue ->
                        renderPromotionSetWithApprovalSummary parseResult returnValue.ReturnValue returnValue.Properties
                        return Ok returnValue
                    | Error error ->
                        match tryApprovalSummaryFromProperties error.Properties with
                        | Option.Some summary when summary.State = PromotionSetApprovalState.Pending ->
                            ApprovalCommand.renderPendingApproval parseResult summary
                        | Option.Some summary -> ApprovalCommand.renderApprovalSummary parseResult summary
                        | Option.None -> ()

                        return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the get promotion set command by binding ParseResult values to the SDK request and CLI output contract.
    type GetPromotionSet() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get promotion set action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = getPromotionSetHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Uses the configured Branch when --branch is omitted. That Branch belongs only to the configured RepositoryId, so any
    /// other Repository needs --branch. A Repository given only by name also does, because its ID isn't known here.
    let private getCurrentBranchId (graceIds: GraceIds) =
        match Client.Configuration.tryCurrent () with
        | Ok configuration when configuration.BranchId <> BranchId.Empty ->
            if
                graceIds.RepositoryId <> RepositoryId.Empty
                && graceIds.RepositoryId = configuration.RepositoryId
            then
                Ok configuration.BranchId
            else
                Error(
                    GraceError.Create
                        "A Branch is required. Use --branch to provide its ID or name. The current Branch is the default only for the current RepositoryId."
                        graceIds.CorrelationId
                )
        | _ -> Error(GraceError.Create "A Branch is required. Use --branch to provide its ID or name." graceIds.CorrelationId)

    /// Resolves the Branch from the given --branch option, or from the current configuration when that option is omitted.
    /// Returns BranchId.Empty when the option was given a blank value.
    let internal resolveTargetBranchId
        (getBranch: Parameters.Branch.GetBranchParameters -> Task<GraceResult<Grace.Types.Branch.BranchDto>>)
        (branchOption: Option<string>)
        (parseResult: ParseResult)
        (graceIds: GraceIds)
        =
        task {
            let branchRaw =
                parseResult.GetValue(branchOption)
                |> Option.ofObj
                |> Option.defaultValue String.Empty

            if isNull (parseResult.GetResult(branchOption)) then
                return getCurrentBranchId graceIds
            elif String.IsNullOrWhiteSpace branchRaw then
                // An explicit blank value, such as an empty script variable, is a mistake and must not select a Branch.
                return Ok BranchId.Empty
            else
                let mutable parsed = Guid.Empty

                if Guid.TryParse(branchRaw, &parsed) && parsed <> Guid.Empty then
                    return Ok parsed
                else
                    let parameters =
                        Parameters.Branch.GetBranchParameters(
                            BranchName = branchRaw,
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    match! getBranch parameters with
                    | Ok branch -> return Ok branch.ReturnValue.BranchId
                    | Error error -> return Error error
        }

    /// Runs the list promotion sets flow with injected service functions so tests can exercise the command without the real SDK calls.
    let internal listPromotionSetsWith
        (getBranch: Parameters.Branch.GetBranchParameters -> Task<GraceResult<Grace.Types.Branch.BranchDto>>)
        (getQueueStatus: Parameters.Queue.QueueStatusParameters -> Task<GraceResult<Grace.Types.Queue.PromotionQueue>>)
        (getPromotionSet: Parameters.PromotionSet.GetPromotionSetParameters -> Task<GraceResult<PromotionSetDto>>)
        (parseResult: ParseResult)
        =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let! targetBranchIdResult = resolveTargetBranchId getBranch Options.branch parseResult graceIds

                match targetBranchIdResult with
                | Error error -> return Error error
                | Ok targetBranchId when targetBranchId = Guid.Empty ->
                    return Error(GraceError.Create (QueueError.getErrorMessage QueueError.InvalidTargetBranchId) (getCorrelationId parseResult))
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

                    match! getQueueStatus parameters with
                    | Error error -> return Error error
                    | Ok queue ->
                        let! (promotionSets: GraceResult<PromotionSetDto> array) =
                            queue.ReturnValue.PromotionSetIds
                            |> Seq.map (fun promotionSetId ->
                                task {
                                    let parameters =
                                        Parameters.PromotionSet.GetPromotionSetParameters(
                                            PromotionSetId = promotionSetId.ToString(),
                                            OwnerId = graceIds.OwnerIdString,
                                            OwnerName = graceIds.OwnerName,
                                            OrganizationId = graceIds.OrganizationIdString,
                                            OrganizationName = graceIds.OrganizationName,
                                            RepositoryId = graceIds.RepositoryIdString,
                                            RepositoryName = graceIds.RepositoryName,
                                            CorrelationId = graceIds.CorrelationId
                                        )

                                    return! getPromotionSet parameters
                                })
                            |> Task.WhenAll

                        let failures =
                            promotionSets
                            |> Array.choose (function
                                | Error error -> Option.Some error
                                | Ok _ -> Option.None)

                        if failures.Length > 0 then
                            let details =
                                failures
                                |> Seq.map (fun error -> error.Error)
                                |> String.concat Environment.NewLine

                            return
                                Error(
                                    (GraceError.Create
                                        $"Unable to list promotion sets because {failures.Length} promotion set fetch(es) failed."
                                        graceIds.CorrelationId)
                                        .enhance("Errors", details)
                                )
                        else
                            let successful =
                                promotionSets
                                |> Array.choose (function
                                    | Ok value -> Option.Some(value.ReturnValue, tryApprovalSummaryFromProperties value.Properties)
                                    | Error _ -> Option.None)
                                |> Array.toList

                            let outOfDate =
                                promotionSets
                                |> Seq.choose (function
                                    | Ok value when tryStepsOutOfDateFromProperties value.Properties = Some true -> Some value.ReturnValue.PromotionSetId
                                    | _ -> Option.None)
                                |> Set.ofSeq

                            renderPromotionSetListMarking outOfDate parseResult successful
                            return Ok(GraceReturnValue.Create successful graceIds.CorrelationId)
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Routes the list promotion sets command from parsed options through validation, the SDK call, and result rendering.
    let private listPromotionSetsHandler parseResult = listPromotionSetsWith Grace.SDK.Branch.Get Grace.SDK.Queue.Status Grace.SDK.PromotionSet.Get parseResult

    /// Executes the list promotion sets command by binding ParseResult values to the SDK request and CLI output contract.
    type ListPromotionSets() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous list promotion sets action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = listPromotionSetsHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Reads promotion set events handler from ParseResult, local configuration, or Grace ids.
    let private getPromotionSetEventsHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let parameters =
                        Parameters.PromotionSet.GetPromotionSetEventsParameters(
                            PromotionSetId = promotionSetId.ToString(),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = Grace.SDK.PromotionSet.GetEvents(parameters)

                    match result with
                    | Ok returnValue ->
                        renderPromotionSetEvents parseResult promotionSetId returnValue.ReturnValue
                        return Ok returnValue
                    | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the get promotion set events command by binding ParseResult values to the SDK request and CLI output contract.
    type GetPromotionSetEvents() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get promotion set events action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = getPromotionSetEventsHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the update input promotions command from parsed options through validation, the SDK call, and result rendering.
    let private updateInputPromotionsHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)
                let promotionPointersFilePath = parseResult.GetValue(Options.promotionPointersFile)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    match tryDeserializePromotionPointersFromFile promotionPointersFilePath with
                    | Error errorText -> return Error(GraceError.Create errorText (getCorrelationId parseResult))
                    | Ok promotionPointers ->
                        let parameters =
                            Parameters.PromotionSet.UpdatePromotionSetInputPromotionsParameters(
                                PromotionSetId = promotionSetId.ToString(),
                                PromotionPointers = promotionPointers,
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result = Grace.SDK.PromotionSet.UpdateInputPromotions(parameters)

                        match result with
                        | Ok returnValue ->
                            if not (parseResult |> json) && not (parseResult |> silent) then
                                AnsiConsole.MarkupLine(
                                    $"[green]Updated input promotions for promotion set[/] {Markup.Escape(promotionSetId.ToString())} [green]with[/] {promotionPointers.Length} [green]pointer(s).[/]"
                                )

                            return Ok returnValue
                        | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the update input promotions command by binding ParseResult values to the SDK request and CLI output contract.
    type UpdateInputPromotions() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous update input promotions action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = updateInputPromotionsHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the restart-recompute promotion set command from parsed options through validation, the SDK call, and result rendering.
    let private restartRecomputeHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let parameters =
                        Parameters.PromotionSet.RestartRecomputeParameters(
                            PromotionSetId = promotionSetId.ToString(),
                            ExpectedAttemptId = parseResult.GetValue(Options.expectedAttemptId),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = Grace.SDK.PromotionSet.RestartRecompute(parameters)

                    match result with
                    | Ok returnValue ->
                        if not (parseResult |> json) && not (parseResult |> silent) then
                            AnsiConsole.MarkupLine(Markup.Escape(returnValue.ReturnValue))

                        return Ok returnValue
                    | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the restart-recompute promotion set command by binding ParseResult values to the SDK request and CLI output contract.
    type RestartRecomputeCommand() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous restart-recompute promotion set action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = restartRecomputeHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the recompute-status promotion set command from parsed options through validation, the SDK call, and result rendering.
    let private recomputeStatusHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let parameters =
                        Parameters.PromotionSet.RecomputeStatusParameters(
                            PromotionSetId = promotionSetId.ToString(),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = Grace.SDK.PromotionSet.RecomputeStatus(parameters)

                    match result with
                    | Ok returnValue ->
                        if not (parseResult |> json) && not (parseResult |> silent) then
                            let status = returnValue.ReturnValue
                            AnsiConsole.MarkupLine(Markup.Escape(string status.RecomputeStatus))

                            status.RestartAttemptId
                            |> System.Text.Json.Serialization.Skippable.toOption
                            |> Option.iter (fun id -> AnsiConsole.MarkupLine($"Restart attempt ID: {id:D}"))

                        return Ok returnValue
                    | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the recompute-status promotion set command by binding ParseResult values to the SDK request and CLI output contract.
    type RecomputeStatusCommand() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous recompute-status promotion set action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = recomputeStatusHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the recompute promotion set command from parsed options through validation, the SDK call, and result rendering.
    let private recomputePromotionSetHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                let reasonText =
                    parseResult.GetValue(Options.reason)
                    |> Option.ofObj
                    |> Option.defaultValue String.Empty

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let parameters =
                        Parameters.PromotionSet.RecomputePromotionSetParameters(
                            PromotionSetId = promotionSetId.ToString(),
                            Reason = reasonText,
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = Grace.SDK.PromotionSet.Recompute(parameters)

                    match result with
                    | Ok returnValue ->
                        if not (parseResult |> json) && not (parseResult |> silent) then
                            if returnValue.ReturnValue = "PromotionSet was already applied." then
                                AnsiConsole.MarkupLine($"[green]PromotionSet was already applied.[/] {Markup.Escape(promotionSetId.ToString())}")
                            else
                                AnsiConsole.MarkupLine($"[green]Requested recompute for promotion set[/] {Markup.Escape(promotionSetId.ToString())}")

                        return Ok returnValue
                    | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the recompute promotion set command by binding ParseResult values to the SDK request and CLI output contract.
    type RecomputePromotionSet() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous recompute promotion set action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = recomputePromotionSetHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the apply promotion set command from parsed options through validation, the SDK call, and result rendering.
    let private applyPromotionSetHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let parameters =
                        Parameters.PromotionSet.ApplyPromotionSetParameters(
                            PromotionSetId = promotionSetId.ToString(),
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = Grace.SDK.PromotionSet.Apply(parameters)

                    match result with
                    | Ok returnValue ->
                        if not (parseResult |> json) && not (parseResult |> silent) then
                            if returnValue.ReturnValue = "PromotionSet was already applied." then
                                AnsiConsole.MarkupLine($"[green]PromotionSet was already applied.[/] {Markup.Escape(promotionSetId.ToString())}")

                                match returnValue.Properties.TryGetValue(nameof ReferenceId) with
                                | true, referenceId -> AnsiConsole.MarkupLine($"ReferenceId: {Markup.Escape(string referenceId)}")
                                | _ -> ()
                            else
                                AnsiConsole.MarkupLine($"[green]Requested apply for promotion set[/] {Markup.Escape(promotionSetId.ToString())}")

                        return Ok returnValue
                    | Error error ->
                        match tryApprovalSummaryFromProperties error.Properties with
                        | Option.Some summary when summary.State = PromotionSetApprovalState.Pending ->
                            ApprovalCommand.renderPendingApproval parseResult summary
                        | Option.Some summary -> ApprovalCommand.renderApprovalSummary parseResult summary
                        | Option.None -> ()

                        return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the apply promotion set command by binding ParseResult values to the SDK request and CLI output contract.
    type ApplyPromotionSet() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous apply promotion set action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = applyPromotionSetHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the delete promotion set command from parsed options through validation, the SDK call, and result rendering.
    let private deletePromotionSetHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)
                let force = parseResult.GetValue(Options.force)

                let deleteReason =
                    parseResult.GetValue(Options.deleteReason)
                    |> Option.ofObj
                    |> Option.defaultValue String.Empty

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    let parameters =
                        Parameters.PromotionSet.DeletePromotionSetParameters(
                            PromotionSetId = promotionSetId.ToString(),
                            Force = force,
                            DeleteReason = deleteReason,
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = Grace.SDK.PromotionSet.Delete(parameters)

                    match result with
                    | Ok returnValue ->
                        if not (parseResult |> json) && not (parseResult |> silent) then
                            AnsiConsole.MarkupLine($"[green]Deleted promotion set[/] {Markup.Escape(promotionSetId.ToString())}")

                        return Ok returnValue
                    | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the delete promotion set command by binding ParseResult values to the SDK request and CLI output contract.
    type DeletePromotionSet() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous delete promotion set action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = deletePromotionSetHandler parseResult
                return result |> renderOutput parseResult
            }

    /// Routes the resolve conflicts command from parsed options through validation, the SDK call, and result rendering.
    let private resolveConflictsHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames
                let promotionSetIdRaw = parseResult.GetValue(Options.promotionSetId)
                let stepIdRaw = parseResult.GetValue(Options.stepId)
                let decisionsFilePath = parseResult.GetValue(Options.decisionsFile)

                match tryParseGuid promotionSetIdRaw (QueueError.getErrorMessage QueueError.InvalidPromotionSetId) parseResult with
                | Error error -> return Error error
                | Ok promotionSetId ->
                    match tryParseGuid stepIdRaw (ValidationResultError.getErrorMessage ValidationResultError.InvalidPromotionSetStepId) parseResult with
                    | Error error -> return Error error
                    | Ok stepId ->
                        match tryDeserializeDecisionsFromFile decisionsFilePath with
                        | Error errorText -> return Error(GraceError.Create errorText (getCorrelationId parseResult))
                        | Ok decisions ->
                            let parameters =
                                Parameters.PromotionSet.ResolvePromotionSetConflictsParameters(
                                    PromotionSetId = promotionSetId.ToString(),
                                    StepId = stepId.ToString(),
                                    Decisions = decisions,
                                    BlockedCorrelationId = parseResult.GetValue Options.blockedCorrelationId,
                                    OwnerId = graceIds.OwnerIdString,
                                    OwnerName = graceIds.OwnerName,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    OrganizationName = graceIds.OrganizationName,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    RepositoryName = graceIds.RepositoryName,
                                    CorrelationId = graceIds.CorrelationId
                                )

                            let! result = Grace.SDK.PromotionSet.ResolveConflicts(parameters)

                            match result with
                            | Ok returnValue ->
                                if not (parseResult |> json) && not (parseResult |> silent) then
                                    AnsiConsole.MarkupLine(
                                        $"[green]Submitted conflict decisions for promotion set[/] {Markup.Escape(promotionSetId.ToString())} [green]step[/] {Markup.Escape(stepId.ToString())}"
                                    )

                                return Ok returnValue
                            | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult))
        }

    /// Executes the resolve conflicts command by binding ParseResult values to the SDK request and CLI output contract.
    type ResolveConflicts() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous resolve conflicts action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, _: CancellationToken) : Task<int> =
            task {
                let! result = resolveConflictsHandler parseResult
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

        let promotionSetCommand = new Command("promotion-set", Description = "Manage promotion sets.")
        promotionSetCommand.Aliases.Add("prset")
        let conflictsCommand = new Command("conflicts", Description = "Inspect and resolve promotion set conflicts.")

        let createCommand =
            new Command("create", Description = "Create a promotion set for a target branch.")
            |> addOption Options.promotionSetIdOptional
            |> addOption Options.targetBranchId
            |> addCommonOptions

        createCommand.Action <- new CreatePromotionSet()
        promotionSetCommand.Subcommands.Add(createCommand)

        let getCommand =
            new Command("get", Description = "Get promotion set details.")
            |> addOption Options.promotionSetId
            |> addCommonOptions

        getCommand.Action <- new GetPromotionSet()
        promotionSetCommand.Subcommands.Add(getCommand)

        let showCommand =
            new Command("show", Description = "Show promotion set details.")
            |> addOption Options.promotionSetId
            |> addCommonOptions

        showCommand.Action <- new GetPromotionSet()
        promotionSetCommand.Subcommands.Add(showCommand)

        let listCommand =
            new Command("list", Description = "List promotion sets for a target branch.")
            |> addOption Options.branch
            |> addCommonOptions

        listCommand.Action <- new ListPromotionSets()
        promotionSetCommand.Subcommands.Add(listCommand)

        let getEventsCommand =
            new Command("get-events", Description = "Get promotion set events.")
            |> addOption Options.promotionSetId
            |> addCommonOptions

        getEventsCommand.Action <- new GetPromotionSetEvents()
        promotionSetCommand.Subcommands.Add(getEventsCommand)

        let updateInputPromotionsCommand =
            new Command("update-input-promotions", Description = "Update input promotion pointers for a promotion set.")
            |> addOption Options.promotionSetId
            |> addOption Options.promotionPointersFile
            |> addCommonOptions

        updateInputPromotionsCommand.Action <- new UpdateInputPromotions()
        promotionSetCommand.Subcommands.Add(updateInputPromotionsCommand)

        let recomputeStatusCommand =
            new Command("recompute-status", Description = "Inspect Recompute status and restart eligibility.")
            |> addOption Options.promotionSetId
            |> addCommonOptions

        recomputeStatusCommand.Action <- new RecomputeStatusCommand()
        promotionSetCommand.Subcommands.Add(recomputeStatusCommand)

        let restartRecomputeCommand =
            new Command("restart-recompute", Description = "Restart a confirmed interrupted Recompute.")
            |> addOption Options.promotionSetId
            |> addOption Options.expectedAttemptId
            |> addCommonOptions

        restartRecomputeCommand.Action <- new RestartRecomputeCommand()
        promotionSetCommand.Subcommands.Add(restartRecomputeCommand)

        let recomputeCommand =
            new Command("recompute", Description = "Request recomputation of promotion set steps.")
            |> addOption Options.promotionSetId
            |> addOption Options.reason
            |> addCommonOptions

        recomputeCommand.Action <- new RecomputePromotionSet()
        promotionSetCommand.Subcommands.Add(recomputeCommand)

        let applyCommand =
            new Command("apply", Description = "Apply a promotion set.")
            |> addOption Options.promotionSetId
            |> addCommonOptions

        applyCommand.Action <- new ApplyPromotionSet()
        promotionSetCommand.Subcommands.Add(applyCommand)

        let deleteCommand =
            new Command("delete", Description = "Logically delete a promotion set.")
            |> addOption Options.promotionSetId
            |> addOption Options.force
            |> addOption Options.deleteReason
            |> addCommonOptions

        deleteCommand.Action <- new DeletePromotionSet()
        promotionSetCommand.Subcommands.Add(deleteCommand)

        let showConflictsCommand =
            new Command("show", Description = "Show the blocked step, all conflict paths, or one file.")
            |> addOption Options.allConflicts
            |> addOption Options.conflictPath
            |> addOption Options.promotionSetId
            |> addCommonOptions

        showConflictsCommand.Action <- new ShowConflicts()
        conflictsCommand.Subcommands.Add(showConflictsCommand)

        let resolveConflictsCommand =
            new Command("resolve", Description = "Resolve blocked promotion set conflicts from a decisions JSON file.")
            |> addOption Options.promotionSetId
            |> addOption Options.stepId
            |> addOption Options.blockedCorrelationId
            |> addOption Options.decisionsFile
            |> addCommonOptions

        resolveConflictsCommand.Action <- new ResolveConflicts()
        conflictsCommand.Subcommands.Add(resolveConflictsCommand)

        promotionSetCommand.Subcommands.Add(conflictsCommand)
        promotionSetCommand
