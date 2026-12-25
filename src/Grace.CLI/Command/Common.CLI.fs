namespace Grace.CLI

open FSharpPlus
open Grace.SDK
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.Shared
open Grace.Shared.Validation.Errors
open Grace.Shared.Client.Configuration
open Grace.Shared.Resources.Text
open Grace.Types.Common
open Grace.Types.Reference
open Grace.Types.Webhooks
open Grace.Shared.Utilities
open Spectre.Console
open System
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Parsing
open System.Globalization
open System.Linq
open System.Text.Json
open System.Threading.Tasks
open Spectre.Console.Rendering
open Spectre.Console.Json
open System.Text.RegularExpressions

/// Groups the common command parser, handlers, and output helpers.
module Common =

    let mutable private renderedLifecycleWarnings = HashSet<string>(StringComparer.OrdinalIgnoreCase)

    /// Clears process-local lifecycle warning suppression so tests and repeated invocations can render warnings again.
    let resetLifecycleWarningSuppression () = renderedLifecycleWarnings <- HashSet<string>(StringComparer.OrdinalIgnoreCase)

    /// Selects concrete typed-slot Reference IDs so canonical absence sentinels never reach a Reference mutation or lookup boundary.
    let concreteReferenceIds (references: seq<ReferenceDto>) =
        references
        |> Seq.choose (fun referenceDto ->
            if referenceDto.ReferenceId = ReferenceId.Empty then
                None
            else
                Some referenceDto.ReferenceId)
        |> Seq.toList

    /// Executes the parameter base command by binding ParseResult values to the SDK request and CLI output contract.
    type ParameterBase() =
        /// Stores a parsed command value for handler execution.
        member val public CorrelationId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public Json: bool = false with get, set
        /// Stores a parsed command value for handler execution.
        member val public OutputFormat: string = String.Empty with get, set

    /// Groups the common command parser, handlers, and output helpers.
    module LocalOutputDto =
        /// Defines structured data exchanged by CLI helpers.
        type AliasListItemDto = { Alias: string; CommandPath: string array; Command: string }

        /// Defines structured data exchanged by CLI helpers.
        type AliasListDto = { Aliases: AliasListItemDto array; Count: int }

        /// Models history entry dto values passed between the parser and common handlers.
        type HistoryEntryDto =
            {
                Id: Guid
                TimestampUtc: NodaTime.Instant
                CommandLine: string
                Cwd: string
                RepoRoot: string option
                RepoName: string option
                RepoBranch: string option
                GraceVersion: string
                ExitCode: int
                DurationMs: int64
                ParseSucceeded: bool
                Source: string option
                RedactionCount: int
            }

        /// Defines structured data exchanged by CLI helpers.
        type HistoryEntriesDto = { Entries: HistoryEntryDto array; Count: int; CorruptCount: int }

        /// Defines structured data exchanged by CLI helpers.
        type HistoryRecordingDto = { Enabled: bool }

        /// Defines structured data exchanged by CLI helpers.
        type HistoryDeleteDto = { Deleted: bool; Removed: int }

        /// Models repository init dto values passed between the parser and common handlers.
        type RepositoryInitDto =
            {
                Message: string
                DirectoryCount: int option
                FileCount: int option
                TotalFileSize: int64 option
                RootSha256Hash: string option
                RootBlake3Hash: string option
            }

        /// Models connect dto values passed between the parser and common handlers.
        type ConnectDto =
            {
                OwnerId: Guid
                OwnerName: string
                OrganizationId: Guid
                OrganizationName: string
                RepositoryId: Guid
                RepositoryName: string
                BranchId: Guid
                BranchName: string
                DefaultBranchName: string
                RetrievedDefaultBranch: bool
            }

        /// Defines structured data exchanged by CLI helpers.
        type ReviewReportExportDto = { CandidateId: string; Format: string; OutputFile: string; BytesWritten: int64 }

        /// Defines structured data exchanged by CLI helpers.
        type MaintenanceStatsDto = { DirectoryCount: int; FileCount: int; TotalFileSize: int64; RootSha256Hash: string option; RootBlake3Hash: string option }

        /// Models maintenance list contents file dto values passed between the parser and common handlers.
        type MaintenanceListContentsFileDto =
            {
                RelativePath: string
                FileName: string
                Sha256Hash: string
                Blake3Hash: string
                Size: int64
                LastWriteTimeUtc: DateTime
            }

        /// Models maintenance list contents directory dto values passed between the parser and common handlers.
        type MaintenanceListContentsDirectoryDto =
            {
                RelativePath: string
                DirectoryVersionId: Guid
                Sha256Hash: string
                Blake3Hash: string
                Size: int64
                LastWriteTimeUtc: DateTime
                Files: MaintenanceListContentsFileDto array
            }

        /// Defines structured data exchanged by CLI helpers.
        type MaintenanceListContentsDto = { Summary: MaintenanceStatsDto; Directories: MaintenanceListContentsDirectoryDto array }

        /// Defines structured data exchanged by CLI helpers.
        type MaintenanceIgnoreEntriesDto = { DirectoryEntries: string array; FileEntries: string array }

        /// Defines structured data exchanged by CLI helpers.
        type MaintenanceScanDifferenceDto = { DifferenceType: string; FileSystemEntryType: string; RelativePath: string }

        /// Defines structured data exchanged by CLI helpers.
        type MaintenanceScanDirectoryVersionDto = { DirectoryVersionId: Guid; RelativePath: string; Sha256Hash: string; Blake3Hash: string }

        /// Models maintenance scan dto values passed between the parser and common handlers.
        type MaintenanceScanDto =
            {
                DifferenceCount: int
                Differences: MaintenanceScanDifferenceDto array
                NewDirectoryVersionCount: int
                NewDirectoryVersions: MaintenanceScanDirectoryVersionDto array
            }

        /// Models one durable Watch journal row emitted by maintenance show-journal.
        type MaintenanceJournalRowDto =
            {
                Sequence: int64
                CreatedAtUnixTicks: int64
                State: string
                DifferenceType: string
                FileSystemEntryType: string
                RelativePath: string option
                QuarantineReason: string option
            }

        /// Models filtered durable Watch journal diagnostics for maintenance show-journal.
        type MaintenanceShowJournalDto =
            {
                DbPath: string
                AppliedThroughSequence: int64
                AllocatedSequence: int64
                TotalRows: int64
                RowCount: int
                StateFilter: string
                PathFilter: string option
                Limit: int
                Rows: MaintenanceJournalRowDto array
            }

        /// Models the scoped durable Watch journal reset result for maintenance clear-journal.
        type MaintenanceClearJournalDto =
            {
                DbPath: string
                RowsDeleted: int64
                AppliedThroughSequenceBefore: int64
                AppliedThroughSequenceAfter: int64
                AllocatedSequenceBefore: int64
                AllocatedSequenceAfter: int64
            }

        /// Defines structured data exchanged by CLI helpers.
        type DoctorCheckDto = { Id: string; Category: string; Title: string; Description: string; DefaultEnabled: bool; SupportsOffline: bool }

        /// Defines structured data exchanged by CLI helpers.
        type DoctorCheckResultDto = { Id: string; Category: string; Title: string; Status: string; Severity: string; Summary: string }

        /// Defines structured data exchanged by CLI helpers.
        type DoctorSummaryDto = { Total: int; Ok: int; Warning: int; Failed: int; Skipped: int }

        /// Models doctor report dto values passed between the parser and common handlers.
        type DoctorReportDto =
            {
                ReportVersion: string
                Status: string
                ExitCode: int
                Full: bool
                Offline: bool
                Strict: bool
                ListOnly: bool
                RequestedChecks: string array
                Catalog: DoctorCheckDto array
                Checks: DoctorCheckResultDto array
                Summary: DoctorSummaryDto
            }

        /// Defines structured data exchanged by CLI helpers.
        type WatchResultDto = { Started: bool; Completed: bool; Message: string; RootDirectory: string; ServerUri: string; RepositoryId: Guid; BranchId: Guid }

    /// The output format for the command.
    type OutputFormat =
        | Normal
        | Json
        | Minimal
        | Silent
        | Verbose

        /// Every output format, in declaration order.
        static member All =
            [|
                Normal
                Json
                Minimal
                Silent
                Verbose
            |]

        /// The name Grace accepts for this output format on the command line.
        member this.Name =
            match this with
            | Normal -> nameof OutputFormat.Normal
            | Json -> nameof OutputFormat.Json
            | Minimal -> nameof OutputFormat.Minimal
            | Silent -> nameof OutputFormat.Silent
            | Verbose -> nameof OutputFormat.Verbose

        /// Every output format name, in declaration order, so option validation doesn't reflect over the union at startup.
        static member Names =
            OutputFormat.All
            |> Array.map (fun format -> format.Name)

        /// Parses an output format name case-insensitively without reflection; None when the name isn't an output format.
        static member TryParse(value: string) =
            OutputFormat.All
            |> Array.tryFind (fun format -> String.Equals(format.Name, value, StringComparison.OrdinalIgnoreCase))

    /// Adds an option (i.e. parameter) to a command, so you can do cool stuff like `|> addOption Options.someOption |> addOption Options.anotherOption`.
    let addOption (option: Option) (command: Command) =
        command.Options.Add(option)
        command

    let public Language = CultureInfo.CurrentCulture.TwoLetterISOLanguageName

    /// Gets the "... ago" text.
    let ago = ago Language

    /// Defines the options parsed by the common command handlers.
    module Options =
        let correlationId =
            new Option<String>(
                OptionName.CorrelationId,
                [| "-c" |],
                Required = false,
                Description = "CorrelationId for end-to-end tracking <String>.",
                Arity = ArgumentArity.ExactlyOne,
                Recursive = true,
                DefaultValueFactory = (fun _ -> CorrelationId.Empty)
            )

        let source =
            new Option<string>(
                OptionName.Source,
                Required = false,
                Description = "Optional invocation source metadata for history attribution.",
                Arity = ArgumentArity.ExactlyOne,
                Recursive = true
            )

        let output =
            (new Option<String>(
                OptionName.Output,
                [| "-o" |],
                Required = false,
                Description = "The style of output.",
                Arity = ArgumentArity.ExactlyOne,
                Recursive = true,
                DefaultValueFactory = (fun _ -> "Normal")
            ))
                .AcceptOnlyFromAmong(OutputFormat.Names)

        let schema =
            new Option<bool>(
                OptionName.Schema,
                Required = false,
                Description = "Emit the machine-readable JSON contract schema for the selected command.",
                Arity = ArgumentArity.Zero,
                Recursive = true,
                DefaultValueFactory = (fun _ -> false)
            )

        let examples =
            new Option<bool>(
                OptionName.Examples,
                Required = false,
                Description = "Emit representative machine-readable JSON examples for the selected command.",
                Arity = ArgumentArity.Zero,
                Recursive = true,
                DefaultValueFactory = (fun _ -> false)
            )

        let select =
            new Option<string>(
                OptionName.Select,
                Required = false,
                Description = "Emit only the selected dot-separated ReturnValue property path as JSON.",
                Arity = ArgumentArity.ExactlyOne,
                Recursive = true
            )

    /// Groups the common command parser, handlers, and output helpers.
    module HashOptions =
        [<Literal>]
        let MinimumVersionHashPrefixLength = 2

        [<Literal>]
        let FullVersionHashLength = 64

        /// Models version hash algorithm values passed between the parser and common handlers.
        type VersionHashAlgorithm =
            | Blake3
            | Sha256Compatibility

        /// Models version hash lookup mode values passed between the parser and common handlers.
        type VersionHashLookupMode =
            | NoVersionHashLookup
            | Blake3VersionHashLookup of blake3HashPrefix: string
            | Sha256CompatibilityVersionHashLookup of sha256HashPrefix: string
            | PairedVersionHashLookup of sha256HashPrefix: string * blake3HashPrefix: string

        /// Defines structured data exchanged by CLI helpers.
        type VersionHashDisplayMode = { FullHashes: bool; ShowSha256: bool; UsedDeprecatedFullSha: bool }

        [<Literal>]
        let MissingVersionHashText = "unavailable"

        /// Centralizes shared CLI algorithm name behavior used across command modules.
        let private algorithmName algorithm =
            match algorithm with
            | Blake3 -> "BLAKE3"
            | Sha256Compatibility -> "SHA-256"

        /// Normalizes short hash values used by hash-based version lookup and display options.
        let private shortHash (value: string) =
            if String.IsNullOrWhiteSpace value then MissingVersionHashText
            elif value.Length <= 8 then value
            else value.Substring(0, 8)

        /// Formats version hash values into the text shown in Spectre.Console tables or command output.
        let formatVersionHash (hashDisplayMode: VersionHashDisplayMode) (value: string) =
            if String.IsNullOrWhiteSpace value then MissingVersionHashText
            elif hashDisplayMode.FullHashes then value
            else shortHash value

        /// Formats version hash pair values into the text shown in Spectre.Console tables or command output.
        let formatVersionHashPair (hashDisplayMode: VersionHashDisplayMode) (blake3Hash: Blake3Hash) (sha256Hash: Sha256Hash) =
            let blake3Display = formatVersionHash hashDisplayMode $"{blake3Hash}"

            if hashDisplayMode.ShowSha256 then
                let sha256Display = formatVersionHash hashDisplayMode $"{sha256Hash}"
                $"{blake3Display} (SHA-256 {sha256Display})"
            else
                blake3Display

        /// Formats the root version hash summary line: BLAKE3 by default, with SHA-256 only when --show-sha256 asks for it.
        /// A missing BLAKE3 value renders as unavailable; SHA-256 never stands in for it.
        let formatRootVersionHashSummary (hashDisplayMode: VersionHashDisplayMode) (blake3Hash: Blake3Hash option) (sha256Hash: Sha256Hash option) =
            let blake3Hash = blake3Hash |> Option.defaultValue String.Empty
            let sha256Hash = sha256Hash |> Option.defaultValue String.Empty
            $"Root BLAKE3 version hash: {formatVersionHashPair hashDisplayMode blake3Hash sha256Hash}"

        /// Evaluates is hex against parsed options and command state.
        let private isHex value =
            value
            |> Seq.forall (fun c ->
                Char.IsDigit c
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F'))

        /// Normalizes Grace ids for version hash prefix by keeping explicit scope values and clearing implicit child scopes.
        let normalizeVersionHashPrefix algorithm optionName (value: string) =
            let trimmed = if isNull value then String.Empty else value.Trim()

            if String.IsNullOrWhiteSpace trimmed then
                Error $"{optionName} requires a non-empty {algorithmName algorithm} version hash prefix."
            elif trimmed.Length < MinimumVersionHashPrefixLength then
                Error $"{optionName} must be at least {MinimumVersionHashPrefixLength} hex characters."
            elif trimmed.Length > FullVersionHashLength then
                Error $"{optionName} must be at most {FullVersionHashLength} hex characters."
            elif not <| isHex trimmed then
                Error $"{optionName} must contain only hexadecimal characters."
            else
                Ok(trimmed.ToLowerInvariant())

        /// Adds options or child commands to a command definition.
        let addVersionHashValidator algorithm optionName (option: Option<string>) =
            option.Validators.Add (fun optionResult ->
                let value = optionResult.GetValueOrDefault<string>()

                match normalizeVersionHashPrefix algorithm optionName value with
                | Ok _ -> ()
                | Error message -> optionResult.AddError(message))

            option

        /// Defines the sha256 hash option used by this command parser.
        let sha256HashOption description =
            new Option<string>(OptionName.Sha256Hash, [||], Required = false, Description = description, Arity = ArgumentArity.ExactlyOne)
            |> addVersionHashValidator Sha256Compatibility OptionName.Sha256Hash

        /// Defines the blake3 hash option used by this command parser.
        let blake3HashOption description =
            new Option<string>(OptionName.Blake3Hash, [||], Required = false, Description = description, Arity = ArgumentArity.ExactlyOne)
            |> addVersionHashValidator Blake3 OptionName.Blake3Hash

        /// Defines the shared explicit option value parser option used by multiple Grace commands.
        let private explicitOptionValue (optionName: string) algorithm (parseResult: ParseResult) =
            let result = getResultByName parseResult optionName

            if isNull result then
                None
            else
                match getValueByName<string> parseResult optionName
                      |> normalizeVersionHashPrefix algorithm optionName
                    with
                | Ok normalized -> Some normalized
                | Error _ -> None

        /// Normalizes bind version hash lookup mode values used by hash-based version lookup and display options.
        let bindVersionHashLookupMode (parseResult: ParseResult) =
            let sha256Hash = explicitOptionValue OptionName.Sha256Hash Sha256Compatibility parseResult
            let blake3Hash = explicitOptionValue OptionName.Blake3Hash Blake3 parseResult

            match sha256Hash, blake3Hash with
            | Some sha256Hash, Some blake3Hash -> PairedVersionHashLookup(sha256Hash, blake3Hash)
            | Some sha256Hash, None -> Sha256CompatibilityVersionHashLookup sha256Hash
            | None, Some blake3Hash -> Blake3VersionHashLookup blake3Hash
            | None, None -> NoVersionHashLookup

        /// Reads sha256 compatibility hash prefix from ParseResult, local configuration, or Grace ids.
        let getSha256CompatibilityHashPrefix (parseResult: ParseResult) =
            explicitOptionValue OptionName.Sha256Hash Sha256Compatibility parseResult
            |> Option.defaultValue String.Empty

        /// Reads blake3 hash prefix from ParseResult, local configuration, or Grace ids.
        let getBlake3HashPrefix (parseResult: ParseResult) =
            explicitOptionValue OptionName.Blake3Hash Blake3 parseResult
            |> Option.defaultValue String.Empty

        /// Normalizes bind version hash display mode values used by hash-based version lookup and display options.
        let bindVersionHashDisplayMode (parseResult: ParseResult) =
            /// Evaluates has option against parsed options and command state.
            let hasOption (optionName: string) =
                not
                <| isNull (getResultByName parseResult optionName)

            let fullHashes =
                hasOption OptionName.FullHashes
                && getValueByName<bool> parseResult OptionName.FullHashes

            let showSha256 =
                hasOption OptionName.ShowSha256
                && getValueByName<bool> parseResult OptionName.ShowSha256

            let deprecatedFullSha =
                hasOption OptionName.FullSha
                && getValueByName<bool> parseResult OptionName.FullSha

            { FullHashes = fullHashes || deprecatedFullSha; ShowSha256 = showSha256 || deprecatedFullSha; UsedDeprecatedFullSha = deprecatedFullSha }

        let fullHashes =
            new Option<bool>(
                OptionName.FullHashes,
                Required = false,
                Description = "Show full version hash values in human output.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let showSha256 =
            new Option<bool>(
                OptionName.ShowSha256,
                Required = false,
                Description = "Include SHA-256 compatibility hash values in human output.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let deprecatedFullSha =
            new Option<bool>(
                OptionName.FullSha,
                Required = false,
                Description = "Deprecated compatibility option. Use --full-hashes with --show-sha256 instead.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

    /// Gets the correlationId value from the command's ParseResult.
    let getCorrelationId (parseResult: ParseResult) = Services.resolveCorrelationId parseResult

    [<Literal>]
    let SourceEnvironmentVariableName = "GRACE_SOURCE"

    /// Normalizes Grace ids for source by keeping explicit scope values and clearing implicit child scopes.
    let private normalizeSource (value: string) = if String.IsNullOrWhiteSpace(value) then None else Some(value.Trim())

    /// Tries to map get explicit source from parse result and returns a GraceError instead of throwing on unsupported input.
    let private tryGetExplicitSourceFromParseResult (parseResult: ParseResult) =
        if isNull parseResult then
            None
        else
            let result = getResultByName parseResult OptionName.Source

            if isNull result then
                None
            else
                try
                    let optionResult = result :?> OptionResult

                    if optionResult.Implicit then
                        None
                    else
                        getValueByName<string> parseResult OptionName.Source
                        |> normalizeSource
                with
                | :? InvalidOperationException -> None

    /// Resolves shared CLI resolve invocation source values from parse results, configuration, or Grace identifiers.
    let resolveInvocationSource (parseResult: ParseResult) =
        match tryGetExplicitSourceFromParseResult parseResult with
        | Some source -> Some source
        | None ->
            Environment.GetEnvironmentVariable(SourceEnvironmentVariableName)
            |> normalizeSource

    /// Groups the common command parser, handlers, and output helpers.
    module Validations =
        /// Checks that a given name option is a valid Grace name. If the option is not present, it does not return an error.
        let mustBeAValidGraceName<'T when 'T :> IErrorDiscriminatedUnion> (parseResult: ParseResult) (optionName: string) (error: 'T) =
            let result = getResultByName parseResult optionName
            let value = getValueByName<string> parseResult optionName

            if result <> null
               && not <| Constants.GraceNameRegex.IsMatch(value) then
                Error(GraceError.Create (getErrorMessage error) (parseResult |> getCorrelationId))
            else
                Ok(parseResult)

        let ``Option must be present`` (optionName: string) (error: IErrorDiscriminatedUnion) (parseResult: ParseResult) =
            let result = getResultByName parseResult optionName

            if isNull result then
                Error(GraceError.Create (getErrorMessage error) (parseResult |> getCorrelationId))
            else
                Ok(parseResult)

        let ``OwnerName must be a valid Grace name`` (parseResult: ParseResult) =
            mustBeAValidGraceName parseResult OptionName.OwnerName OwnerError.InvalidOwnerName

        let ``OrganizationName must be a valid Grace name`` (parseResult: ParseResult) =
            mustBeAValidGraceName parseResult OptionName.OrganizationName OrganizationError.InvalidOrganizationName

        let ``RepositoryName must be a valid Grace name`` (parseResult: ParseResult) =
            mustBeAValidGraceName parseResult OptionName.RepositoryName RepositoryError.InvalidRepositoryName

        let ``BranchName must be a valid Grace name`` (parseResult: ParseResult) =
            mustBeAValidGraceName parseResult OptionName.BranchName BranchError.InvalidBranchName

        let ``NewName must be a valid Grace name`` (parseResult: ParseResult) =
            mustBeAValidGraceName parseResult OptionName.NewName RepositoryError.InvalidNewName

        let ``Either OwnerId or OwnerName must be provided`` (parseResult: ParseResult) =
            // Get the command that was invoked.
            let command = parseResult.CommandResult.Command

            // Only perform this validation if the command has an OwnerId option.
            if command.Options.Any(fun option -> option.Name = OptionName.OwnerId) then
                let ownerIdResult = getResultByName parseResult OptionName.OwnerId :?> OptionResult
                let ownerId = getValueByName<Guid> parseResult OptionName.OwnerId
                let ownerName = getValueByName<string> parseResult OptionName.OwnerName

                let isOk =
                    ownerIdResult.Implicit
                    || ownerId <> Guid.Empty
                    || not <| String.IsNullOrWhiteSpace(ownerName)

                if isOk then
                    Ok(parseResult)
                else
                    Error(GraceError.Create (getErrorMessage OwnerError.EitherOwnerIdOrOwnerNameRequired) (parseResult |> getCorrelationId))
            else
                Ok(parseResult)

        let ``Either OrganizationId or OrganizationName must be provided`` (parseResult: ParseResult) =
            // Get the command that was invoked.
            let command = parseResult.CommandResult.Command
            // Only perform this validation if the command has an OrganizationId option.
            if command.Options.Any(fun option -> option.Name = OptionName.OrganizationId) then
                let organizationId = getValueByName<Guid> parseResult OptionName.OrganizationId
                let organizationName = getValueByName<string> parseResult OptionName.OrganizationName

                if
                    organizationId = Guid.Empty
                    && String.IsNullOrWhiteSpace(organizationName)
                then
                    Error(
                        GraceError.Create (getErrorMessage OrganizationError.EitherOrganizationIdOrOrganizationNameRequired) (parseResult |> getCorrelationId)
                    )
                else
                    Ok(parseResult)
            else
                Ok(parseResult)


        let ``Either RepositoryId or RepositoryName must be provided`` (parseResult: ParseResult) =
            // Get the command that was invoked.
            let command = parseResult.CommandResult.Command
            // Only perform this validation if the command has a RepositoryId option.
            if command.Options.Any(fun option -> option.Name = OptionName.RepositoryId) then
                let repositoryId = getValueByName<Guid> parseResult OptionName.RepositoryId
                let repositoryName = getValueByName<string> parseResult OptionName.RepositoryName

                if
                    repositoryId = Guid.Empty
                    && String.IsNullOrWhiteSpace(repositoryName)
                then
                    Error(GraceError.Create (getErrorMessage RepositoryError.EitherRepositoryIdOrRepositoryNameRequired) (parseResult |> getCorrelationId))
                else
                    Ok(parseResult)
            else
                Ok(parseResult)

        let ``Either BranchId or BranchName must be provided`` (parseResult: ParseResult) =
            // Get the command that was invoked.
            let command = parseResult.CommandResult.Command
            // Only perform this validation if the command has a BranchId option.
            if command.Options.Any(fun option -> option.Name = OptionName.BranchId) then
                let branchId = getValueByName<Guid> parseResult OptionName.BranchId
                let branchName = getValueByName<string> parseResult OptionName.BranchName

                if
                    branchId = Guid.Empty
                    && String.IsNullOrWhiteSpace(branchName)
                then
                    Error(GraceError.Create (getErrorMessage BranchError.EitherBranchIdOrBranchNameRequired) (parseResult |> getCorrelationId))
                else
                    Ok(parseResult)
            else
                Ok(parseResult)

        /// Centralizes shared CLI common validations behavior used across command modules.
        let CommonValidations (parseResult: ParseResult) =
            parseResult
            |> ``OwnerName must be a valid Grace name``
            >>= ``OrganizationName must be a valid Grace name``
            >>= ``RepositoryName must be a valid Grace name``
            >>= ``BranchName must be a valid Grace name``
            >>= ``NewName must be a valid Grace name``

    //>>= ``Either OwnerId or OwnerName must be provided``
    //>>= ``Either OrganizationId or OrganizationName must be provided``
    //>>= ``Either RepositoryId or RepositoryName must be provided``
    //>>= ``Either BranchId or BranchName must be provided``

    /// Checks if the output format from the command line is a specific format.
    let isOutputFormat (outputFormat: OutputFormat) (parseResult: ParseResult) =
        try
            let outputOption = parseResult.GetValue(Options.output)

            match outputOption with
            | null ->
                // The command didn't have an output option set, which means it defaults to Normal.
                if outputFormat = OutputFormat.Normal then true else false
            | _ ->
                // The command had an output option set, so we check if it matches the expected output format.
                let formatFromCommand = parseResult.GetValue<string>(Options.output)

                if outputFormat = OutputFormat.TryParse(formatFromCommand).Value then
                    true
                else
                    false
        with
        | ex ->
            logToAnsiConsole Colors.Error $"Exception in isOutputFormat: {ExceptionResponse.Create ex}"
            false

    /// Checks if the output format from the command line is Json.
    let tryGetSelect (parseResult: ParseResult) =
        if isNull parseResult then
            None
        else
            let result = getResultByName parseResult OptionName.Select

            if isNull result then
                None
            else
                try
                    parseResult.GetValue<string>(Options.select)
                    |> Option.ofObj
                with
                | :? InvalidOperationException -> None

    /// Evaluates has select against parsed options and command state.
    let hasSelect parseResult = tryGetSelect parseResult |> Option.isSome

    /// Checks if the command should emit machine-readable JSON.
    let json parseResult =
        (parseResult |> isOutputFormat Json)
        || (parseResult |> hasSelect)

    /// Checks if the output format from the command line is Minimal.
    let minimal parseResult = parseResult |> isOutputFormat Minimal

    /// Checks if the output format from the command line is Normal.
    let normal parseResult = parseResult |> isOutputFormat Normal

    /// Checks if the output format from the command line is Silent.
    let silent parseResult = parseResult |> isOutputFormat Silent

    /// Checks if the output format from the command line is Verbose.
    let verbose parseResult = parseResult |> isOutputFormat Verbose

    /// Checks if the output format from the command line is either Normal or Verbose; i.e. it has output.
    let hasOutput parseResult = parseResult |> normal || parseResult |> verbose

    /// Centralizes shared CLI start progress task behavior used across command modules.
    let startProgressTask showOutput (t: ProgressTask) = if showOutput then t.StartTask()

    /// Centralizes shared CLI set progress task value behavior used across command modules.
    let setProgressTaskValue showOutput (value: float) (t: ProgressTask) = if showOutput then t.Value <- value

    /// Centralizes shared CLI increment progress task value behavior used across command modules.
    let incrementProgressTaskValue showOutput (value: float) (t: ProgressTask) = if showOutput then t.Increment(value)

    let emptyTask = ProgressTask(0, "Empty progress task", 0.0, autoStart = false)

    /// Rewrites "[" to "[[" and "]" to "]]".
    let escapeBrackets s = s.ToString().Replace("[", "[[").Replace("]", "]]")

    let private resolvedValueOptionNames =
        [
            OptionName.OwnerId
            OptionName.OwnerName
            OptionName.OrganizationId
            OptionName.OrganizationName
            OptionName.RepositoryId
            OptionName.RepositoryName
            OptionName.BranchId
            OptionName.BranchName
        ]

    /// Describes how an omitted hierarchy identity is presented before command-time resolution.
    type internal HierarchyIdentityDefaultDisplay = { OptionAlias: string; CurrentDisplay: string; CreateDisplay: string; CreateParentCommand: string }

    /// Defines the shared, configuration-independent hierarchy identity presentation used by help and verbose output.
    let internal hierarchyIdentityDefaultDisplays =
        [
            { OptionAlias = OptionName.OwnerId; CurrentDisplay = "current OwnerId"; CreateDisplay = "new Guid"; CreateParentCommand = "owner" }
            {
                OptionAlias = OptionName.OrganizationId
                CurrentDisplay = "current OrganizationId"
                CreateDisplay = "new Guid"
                CreateParentCommand = "organization"
            }
            { OptionAlias = OptionName.RepositoryId; CurrentDisplay = "current RepositoryId"; CreateDisplay = "new Guid"; CreateParentCommand = "repository" }
            { OptionAlias = OptionName.BranchId; CurrentDisplay = "current BranchId"; CreateDisplay = "new Guid"; CreateParentCommand = "branch" }
        ]

    /// Returns the symbolic human display for an omitted GUID option without resolving configuration or generating an identity.
    let private tryGetImplicitGuidDisplay (parseResult: ParseResult) (option: Option) (value: obj) =
        let optionResult = getResultByName parseResult option.Name :?> OptionResult

        if isNull optionResult
           || not optionResult.Implicit
           || not (value :? Guid)
           || unbox<Guid> value <> Guid.Empty then
            None
        else
            match hierarchyIdentityDefaultDisplays
                  |> List.tryFind (fun display -> display.OptionAlias = option.Name)
                with
            | Some display ->
                let isCreate = parseResult.CommandResult.Command.Name.Equals("create", StringComparison.OrdinalIgnoreCase)

                let createsThisIdentity =
                    isCreate
                    && parseResult
                        .CommandResult
                        .Command
                        .Parents
                        .OfType<Command>()
                        .Any(fun parent -> parent.Name.Equals(display.CreateParentCommand, StringComparison.OrdinalIgnoreCase))

                if createsThisIdentity then
                    Some display.CreateDisplay
                else
                    Some display.CurrentDisplay
            | None -> Some "not supplied"

    /// Resolves shared CLI should show resolved values values from parse results, configuration, or Grace identifiers.
    let private shouldShowResolvedValues (parseResult: ParseResult) =
        resolvedValueOptionNames
        |> List.exists (isOptionPresent parseResult)

    /// Tries to map build resolved values text and returns a GraceError instead of throwing on unsupported input.
    let private tryBuildResolvedValuesText (parseResult: ParseResult) (resolvedGraceIds: GraceIds option) =
        if
            isNull parseResult
            || (resolvedGraceIds.IsNone
                && not (configurationFileExists ()))
            || not (shouldShowResolvedValues parseResult)
        then
            None
        else
            let graceIds =
                resolvedGraceIds
                |> Option.defaultWith (fun () -> Services.getNormalizedIdsAndNames parseResult)

            let sb = stringBuilderPool.Get()

            try
                /// Centralizes shared CLI append line behavior used across command modules.
                let appendLine label value = sb.AppendLine($"{label}: {value}") |> ignore

                /// Centralizes shared CLI append name behavior used across command modules.
                let appendName label (value: string) = if not <| String.IsNullOrWhiteSpace(value) then appendLine label value

                if graceIds.HasOwner then
                    appendLine "OwnerId" graceIds.OwnerId
                    appendName "OwnerName" graceIds.OwnerName

                if graceIds.HasOrganization then
                    appendLine "OrganizationId" graceIds.OrganizationId
                    appendName "OrganizationName" graceIds.OrganizationName

                if graceIds.HasRepository then
                    appendLine "RepositoryId" graceIds.RepositoryId
                    appendName "RepositoryName" graceIds.RepositoryName

                if graceIds.HasBranch then
                    appendLine "BranchId" graceIds.BranchId
                    appendName "BranchName" graceIds.BranchName

                if sb.Length > 0 then Some(sb.ToString()) else None
            finally
                stringBuilderPool.Return sb

    /// Prints the ParseResult with symbolic implicit GUIDs and optional command-resolved hierarchy values.
    let printParseResultWithResolvedValues (parseResult: ParseResult) (resolvedGraceIds: GraceIds option) =
        if not <| isNull parseResult then
            let sb = stringBuilderPool.Get()

            try
                // Gather all options from the root command and the invoked command.
                let optionList =
                    parseResult.RootCommandResult.Command.Options
                    |> Seq.append parseResult.CommandResult.Command.Options
                    |> Seq.sortBy (fun option -> option.Name)
                    |> Seq.toIReadOnlyList

                /// Tries to map get value and returns a GraceError instead of throwing on unsupported input.
                let tryGetValue (option: Option) =
                    let result = getResultByName parseResult option.Name

                    if isNull result then
                        None
                    else
                        try
                            let value = parseResult.GetValue(option.Name)
                            if isNull value then None else Some value
                        with
                        | :? InvalidOperationException -> None

                let mutable synopsis = parseResult.ToString()

                for option in optionList do
                    if option.Name = OptionName.CorrelationId then
                        let correlationId = getCorrelationId parseResult

                        synopsis <-
                            synopsis.Replace(
                                $"{option.Name} <{parseResult.GetValue(option.Name)}>",
                                $"{option.Name} <{correlationId}>",
                                StringComparison.Ordinal
                            )

                        sb.AppendLine($"{option.Name}: {correlationId}")
                        |> ignore
                    else
                        match tryGetValue option with
                        | Some value ->
                            match tryGetImplicitGuidDisplay parseResult option value with
                            | Some display ->
                                synopsis <- synopsis.Replace($"{option.Name} <{value}>", $"{option.Name} <{display}>", StringComparison.Ordinal)

                                sb.AppendLine($"{option.Name}: {display}")
                                |> ignore
                            | None ->
                                if option.ValueType.IsArray then
                                    sb.AppendLine($"{option.Name}: {serialize value}")
                                    |> ignore
                                else
                                    sb.AppendLine($"{option.Name}: {value}") |> ignore
                        | None when option.ValueType = typeof<Guid> ->
                            sb.AppendLine($"{option.Name}: not supplied")
                            |> ignore
                        | None -> ()

                AnsiConsole.MarkupLine($"[{Colors.Verbose}]{escapeBrackets synopsis}[/]")
                AnsiConsole.WriteLine()
                AnsiConsole.MarkupLine($"[{Colors.Verbose}]Parameter values:[/]")
                AnsiConsole.MarkupLine($"[{Colors.Verbose}]{escapeBrackets (sb.ToString())}[/]")
                AnsiConsole.WriteLine()

                match tryBuildResolvedValuesText parseResult resolvedGraceIds with
                | Some resolvedValues ->
                    AnsiConsole.MarkupLine($"[{Colors.Verbose}]Resolved values:[/]")
                    AnsiConsole.MarkupLine($"[{Colors.Verbose}]{escapeBrackets resolvedValues}[/]")
                    AnsiConsole.WriteLine()
                | None -> ()
            finally
                stringBuilderPool.Return sb

    /// Prints the ParseResult with markup using configuration-backed hierarchy resolution when available.
    let printParseResult (parseResult: ParseResult) = printParseResultWithResolvedValues parseResult None

    /// Resolves one create-owned hierarchy identity exactly once while preserving explicit IDs and all parsed names.
    let internal resolveCreateGraceIdsWith (newGuid: unit -> Guid) (createdIdOptionName: string) (parseResult: ParseResult) =
        let graceIds = Services.getNormalizedIdsAndNames parseResult
        let optionResult = getResultByName parseResult createdIdOptionName :?> OptionResult

        if isNull optionResult || not optionResult.Implicit then
            graceIds
        else
            let createdId = newGuid ()
            let createdIdString = createdId.ToString()

            match createdIdOptionName with
            | OptionName.OwnerId -> { graceIds with OwnerId = createdId; OwnerIdString = createdIdString }
            | OptionName.OrganizationId -> { graceIds with OrganizationId = createdId; OrganizationIdString = createdIdString }
            | OptionName.RepositoryId -> { graceIds with RepositoryId = createdId; RepositoryIdString = createdIdString }
            | OptionName.BranchId -> { graceIds with BranchId = createdId; BranchIdString = createdIdString }
            | _ -> invalidArg (nameof createdIdOptionName) $"{createdIdOptionName} is not a create-owned hierarchy identity option."

    /// Resolves one create-owned hierarchy identity for command output, local reporting, and request construction.
    let resolveCreateGraceIds createdIdOptionName parseResult = resolveCreateGraceIdsWith Guid.NewGuid createdIdOptionName parseResult

    /// Prints AnsiConsole markup to the console.
    let writeMarkup (markup: IRenderable) =
        AnsiConsole.Write(markup)
        AnsiConsole.WriteLine()

    let private redactedValue = "[redacted]"

    /// Centralizes shared CLI redact scoped outbound url behavior used across command modules.
    let private redactScopedOutboundUrl (url: ScopedOutboundUrl) = { url with Url = redactedValue }

    /// Centralizes shared CLI redact webhook rule behavior used across command modules.
    let private redactWebhookRule (rule: WebhookRule) = { rule with Url = redactScopedOutboundUrl rule.Url; SigningSecretVersion = redactedValue }

    /// Centralizes shared CLI redact approval policy behavior used across command modules.
    let private redactApprovalPolicy (policy: ApprovalPolicy) =
        { policy with
            NotificationUrl =
                policy.NotificationUrl
                |> Option.map redactScopedOutboundUrl
        }

    /// Centralizes shared CLI redact json return value behavior used across command modules.
    let private redactJsonReturnValue<'T> (returnValue: 'T) =
        match box returnValue with
        | :? WebhookRule as rule -> box (redactWebhookRule rule)
        | :? (WebhookRule array) as rules -> box (rules |> Array.map redactWebhookRule)
        | :? (IEnumerable<WebhookRule>) as rules -> box (rules |> Seq.map redactWebhookRule |> Seq.toArray)
        | :? ApprovalPolicy as policy -> box (redactApprovalPolicy policy)
        | :? (ApprovalPolicy array) as policies -> box (policies |> Array.map redactApprovalPolicy)
        | :? (IEnumerable<ApprovalPolicy>) as policies ->
            box (
                policies
                |> Seq.map redactApprovalPolicy
                |> Seq.toArray
            )
        | _ -> box returnValue

    /// Writes json stdout data through the CLI output contract.
    let writeJsonStdout value = Console.Out.WriteLine(serialize value)

    /// Writes json error stdout data through the CLI output contract.
    let writeJsonErrorStdout (error: GraceError) = writeJsonStdout error

    /// Renders json return value results only when the selected output mode includes human-readable console text.
    let private renderJsonReturnValue (graceReturnValue: GraceReturnValue<'T>) =
        let output =
            {|
                ReturnValue = redactJsonReturnValue graceReturnValue.ReturnValue
                EventTime = graceReturnValue.EventTime
                CorrelationId = graceReturnValue.CorrelationId
                Properties = graceReturnValue.Properties.Select(fun kvp -> {| Key = kvp.Key; Value = kvp.Value |})
            |}

        serialize output

    /// Writes json return value stdout data through the CLI output contract.
    let writeJsonReturnValueStdout (graceReturnValue: GraceReturnValue<'T>) = Console.Out.WriteLine(renderJsonReturnValue graceReturnValue)

    /// Tries to map render json selection and returns a GraceError instead of throwing on unsupported input.
    let private tryRenderJsonSelection (parseResult: ParseResult) (graceReturnValue: GraceReturnValue<'T>) =
        match tryGetSelect parseResult with
        | None -> None
        | Some selectorText ->
            let correlationId = graceReturnValue.CorrelationId

            match SelectProjection.tryParse correlationId selectorText with
            | Error error -> Some(Error error)
            | Ok selector ->
                let returnValue = redactJsonReturnValue graceReturnValue.ReturnValue

                match SelectProjection.project correlationId selector returnValue with
                | Error error -> Some(Error error)
                | Ok selected -> Some(Ok(SelectProjection.renderSelectedJson selected))

    /// Tries to map get property and returns a GraceError instead of throwing on unsupported input.
    let private tryGetProperty (properties: Dictionary<string, obj>) key =
        if isNull properties then
            None
        else
            match properties.TryGetValue key with
            | true, value when
                not (isNull value)
                && not <| String.IsNullOrWhiteSpace($"{value}")
                ->
                Some($"{value}")
            | _ -> None

    /// Evaluates is true property against parsed options and command state.
    let private isTrueProperty (properties: Dictionary<string, obj>) key =
        match tryGetProperty properties key with
        | Some value -> value.Equals("true", StringComparison.OrdinalIgnoreCase)
        | None -> false

    /// Centralizes shared CLI sanitize lifecycle properties for human output behavior used across command modules.
    let private sanitizeLifecyclePropertiesForHumanOutput (properties: Dictionary<string, obj>) =
        let sanitized = Dictionary<string, obj>()
        let updateUrlIsHttps = isTrueProperty properties ClientIdentity.LifecycleUpdateUrlIsHttpsPropertyKey

        if not (isNull properties) then
            properties
            |> Seq.iter (fun kvp ->
                if
                    kvp.Key.Equals(ClientIdentity.LifecycleUpdateUrlPropertyKey, StringComparison.Ordinal)
                    && not updateUrlIsHttps
                then
                    ()
                else
                    sanitized[kvp.Key] <- kvp.Value)

        sanitized

    /// Centralizes shared CLI append if some behavior used across command modules.
    let private appendIfSome (lines: ResizeArray<string>) label value =
        match value with
        | Some value -> lines.Add($"{label}: {value}")
        | None -> ()

    /// Tries to map build lifecycle warning and returns a GraceError instead of throwing on unsupported input.
    let private tryBuildLifecycleWarning (properties: Dictionary<string, obj>) =
        match tryGetProperty properties ClientIdentity.LifecycleStatusPropertyKey with
        | None -> None
        | Some status ->
            let recommendedVersion = tryGetProperty properties ClientIdentity.LifecycleRecommendedVersionPropertyKey
            let minimumVersion = tryGetProperty properties ClientIdentity.LifecycleMinimumVersionPropertyKey
            let unsupportedAfter = tryGetProperty properties ClientIdentity.LifecycleUnsupportedAfterPropertyKey
            let updateUrl = tryGetProperty properties ClientIdentity.LifecycleUpdateUrlPropertyKey
            let updateUrlIsHttps = isTrueProperty properties ClientIdentity.LifecycleUpdateUrlIsHttpsPropertyKey
            let unsupportedAfterIsMalformed = isTrueProperty properties ClientIdentity.LifecycleUnsupportedAfterIsMalformedPropertyKey
            let normalizedStatus = status.Trim().ToLowerInvariant()

            let title =
                match normalizedStatus with
                | "unsupported" -> "This Grace client version is no longer supported."
                | "deprecated" -> "This Grace client version is deprecated."
                | _ -> $"Grace reported client lifecycle status '{status}'."

            let lines = ResizeArray<string>()
            lines.Add(title)

            match recommendedVersion, minimumVersion with
            | Some recommendedVersion, _ -> lines.Add($"Update to Grace CLI/SDK version {recommendedVersion} or newer.")
            | None, Some minimumVersion -> lines.Add($"Update to Grace CLI/SDK version {minimumVersion} or newer.")
            | None, None -> lines.Add("Update Grace CLI/SDK before continuing with production workflows.")

            if normalizedStatus = "unsupported" then
                lines.Add("The server rejected this request because the client version is unsupported.")

            appendIfSome lines "Minimum supported version" minimumVersion
            appendIfSome lines "Recommended version" recommendedVersion

            match unsupportedAfter with
            | Some value when unsupportedAfterIsMalformed -> lines.Add($"Unsupported-after value from server could not be parsed: {value}.")
            | Some value -> lines.Add($"Unsupported after: {value}.")
            | None -> ()

            match updateUrl, updateUrlIsHttps with
            | Some value, true -> lines.Add($"Update URL: {value}")
            | Some _, false -> lines.Add("Update URL from server was not HTTPS and was not displayed.")
            | None, _ -> ()

            Some(normalizedStatus, String.Join(Environment.NewLine, lines))

    /// Renders lifecycle warning once results only when the selected output mode includes human-readable console text.
    let private renderLifecycleWarningOnce parseResult outputFormat properties =
        match outputFormat with
        | Json
        | Silent -> ()
        | _ when parseResult |> hasSelect -> ()
        | _ ->
            match tryBuildLifecycleWarning properties with
            | Some (status, warningText) ->
                let warningKey = $"{status}:{warningText}"

                if renderedLifecycleWarnings.Add warningKey then
                    AnsiConsole.MarkupLine($"[{Colors.Important}]{Markup.Escape(warningText)}[/]")
            | None -> ()

    /// Prints output to the console, depending on the output format.
    let renderOutput (parseResult: ParseResult) (result: GraceResult<'T>) =
        let outputFormat =
            OutputFormat
                .TryParse(
                    parseResult.GetValue(Options.output)
                )
                .Value

        match result with
        | Ok graceReturnValue ->
            renderLifecycleWarningOnce parseResult outputFormat graceReturnValue.Properties

            match tryRenderJsonSelection parseResult graceReturnValue with
            | Some (Ok json) ->
                Console.Out.WriteLine(json)
                0
            | Some (Error error) ->
                writeJsonErrorStdout error
                -1
            | None ->
                match outputFormat with
                | Json -> writeJsonReturnValueStdout graceReturnValue
                | Minimal -> () //AnsiConsole.MarkupLine($"""[{Colors.Highlighted}]{Markup.Escape($"{graceReturnValue.ReturnValue}")}[/]""")
                | Silent -> ()
                | Verbose ->
                    AnsiConsole.WriteLine()

                    AnsiConsole.MarkupLine($"""[{Colors.Verbose}]EventTime: {formatInstantExtended graceReturnValue.EventTime}[/]""")

                    AnsiConsole.MarkupLine($"""[{Colors.Verbose}]CorrelationId: "{graceReturnValue.CorrelationId}"[/]""")

                    let properties = sanitizeLifecyclePropertiesForHumanOutput graceReturnValue.Properties

                    AnsiConsole.MarkupLine($"""[{Colors.Verbose}]Properties: {Markup.Escape(serialize properties)}[/]""")

                    AnsiConsole.WriteLine()
                | Normal -> () // Return unit because in the Normal case, we expect to print output within each command.

                0
        | Error error ->
            renderLifecycleWarningOnce parseResult outputFormat error.Properties

            // A 400 reaches the CLI with the server's GraceError serialized inside Error, so a typed missing answer's ids
            // would only appear inside that text. Lift them into this error's properties so JSON output carries them.
            let error =
                match Grace.Types.DirectoryVersion.MissingDirectoryVersions.get error with
                | [||] ->
                    match Grace.CLI.Services.missingDirectoryVersionIds error with
                    | [||] -> error
                    | missingIds ->
                        error
                        |> Grace.Types.DirectoryVersion.MissingDirectoryVersions.addTo missingIds
                | _ -> error

            let json =
                if error.Error.Contains("Stack trace") then
                    Uri.UnescapeDataString(error.Error)
                else
                    Uri.UnescapeDataString(serialize error)

            let errorText =
                if error.Error.Contains("Stack trace") then
                    try
                        let exceptionResponse = deserialize<ExceptionResponse> error.Error
                        Uri.UnescapeDataString($"{exceptionResponse}")
                    with
                    | ex -> Uri.UnescapeDataString(error.Error)
                else
                    Uri.UnescapeDataString(error.Error)

            match outputFormat with
            | _ when parseResult |> hasSelect -> writeJsonErrorStdout error
            | Json -> writeJsonErrorStdout error
            | Minimal -> AnsiConsole.MarkupLine($"[{Colors.Error}]{Markup.Escape(errorText)}[/]")
            | Silent -> ()
            | Verbose ->
                AnsiConsole.MarkupLine($"[{Colors.Error}]{Markup.Escape(errorText)}[/]")
                AnsiConsole.WriteLine()

                let sanitizedError = { error with Properties = sanitizeLifecyclePropertiesForHumanOutput error.Properties }

                let verboseJson =
                    if error.Error.Contains("Stack trace") then
                        json
                    else
                        Uri.UnescapeDataString(serialize sanitizedError)

                AnsiConsole.MarkupLine($"[{Colors.Verbose}]{Markup.Escape(verboseJson)}[/]")
                AnsiConsole.WriteLine()
            | Normal -> AnsiConsole.MarkupLine($"[{Colors.Error}]{Markup.Escape(errorText)}[/]")

            -1

    let progressBarColumn = new ProgressBarColumn()
    progressBarColumn.FinishedStyle <- new Style(foreground = Color.Green)

    let percentageColumn = new PercentageColumn()
    percentageColumn.Style <- new Style(foreground = Color.Yellow)
    percentageColumn.CompletedStyle <- new Style(foreground = Color.Yellow)

    let spinnerColumn = new SpinnerColumn(Spinner.Known.Dots)

    let progressColumns: ProgressColumn [] =
        [|
            new TaskDescriptionColumn(Alignment = Justify.Right)
            progressBarColumn
            percentageColumn
            spinnerColumn
        |]

    let progress = AnsiConsole.Progress(AutoRefresh = true, AutoClear = false, HideCompleted = false)

    /// Returns the progress display for a command's output mode. Json, Minimal, and Silent get one that writes nowhere, so
    /// a command runs the same steps in every mode and only the printing differs.
    let progressForOutput parseResult =
        if parseResult |> hasOutput then
            progress
        else
            let settings = AnsiConsoleSettings()
            settings.Out <- AnsiConsoleOutput(IO.TextWriter.Null)

            AnsiConsole
                .Create(settings)
                .Progress(AutoRefresh = false, AutoClear = true, HideCompleted = true)
