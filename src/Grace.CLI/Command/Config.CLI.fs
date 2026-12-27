namespace Grace.CLI.Command

open DiffPlex
open DiffPlex.DiffBuilder.Model
open FSharpPlus
open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Types.Branch
open Grace.Types.Reference
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Spectre.Console
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Linq
open System.IO
open System.Text.Json
open System.Threading.Tasks

/// Groups the config command parser, handlers, and output helpers.
module Config =

    /// Defines the options parsed by the config command handlers.
    module private Options =
        let directory =
            new Option<string>(
                OptionName.Directory,
                Required = false,
                Description = "The root path of the repository to initialize Grace in [default: current directory]",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> ".")
            )

        let overwrite =
            new Option<bool>(
                OptionName.Overwrite,
                Required = false,
                Description =
                    "Allows Grace to overwrite an existing graceconfig.json file with default values. Keeps every other file in .grace. Grace refuses if the working directory is connected to a Repository, or if the file can't be read.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

    /// Coordinates common validations behavior for this CLI command path.
    let private CommonValidations parseResult =
        let ``Directory must be a valid path`` (parseResult: ParseResult) =
            let directory = parseResult.GetValue(Options.directory)

            if Directory.Exists(directory) then
                Ok parseResult
            else
                Error(GraceError.Create (getErrorMessage ConfigError.InvalidDirectoryPath) (getCorrelationId parseResult))

        parseResult |> ``Directory must be a valid path``

    /// Renders line results only when the selected output mode includes human-readable console text.
    let private renderLine (diffLine: DiffPiece) =
        if not <| diffLine.Position.HasValue then
            $"        {diffLine.Text.EscapeMarkup()}"
        else
            $"{diffLine.Position, 6:D}: {diffLine.Text.EscapeMarkup()}"

    /// Reads markup from ParseResult, local configuration, or Grace ids.
    let private getMarkup (diffLine: DiffPiece) =
        if diffLine.Type = ChangeType.Deleted then
            Markup($"[{Colors.Deleted}]-{renderLine diffLine}[/]")
        elif diffLine.Type = ChangeType.Inserted then
            Markup($"[{Colors.Added}]+{renderLine diffLine}[/]")
        elif diffLine.Type = ChangeType.Modified then
            Markup($"[{Colors.Changed}]~{renderLine diffLine}[/]")
        elif diffLine.Type = ChangeType.Imaginary then
            Markup($"[{Colors.Deemphasized}] {renderLine diffLine}[/]")
        elif diffLine.Type = ChangeType.Unchanged then
            Markup($"[{Colors.Important}] {renderLine diffLine}[/]")
        else
            Markup($"[{Colors.Important}] {diffLine.Text}[/]")

    /// Explains why `grace config write` must not write the configuration file at this path, or returns None when it may.
    /// A filtered working directory is read-only, including its subdirectories, with or without `--overwrite`.
    /// A file that names a Repository belongs to a connected working directory. A file that can't be read might.
    /// The caller holds the root's Connect lease, so no Connect can change the answer before the file is written.
    let private describeWriteRefusal (root: string) graceConfigPath replacesExisting =
        task {
            match tryInspectDirectoryConfiguration root with
            | Error (ConfigurationFileMalformed (_, message)) when replacesExisting ->
                return
                    Some
                        $"Grace did not overwrite '{graceConfigPath}' because it can't read the file, so it can't tell whether this working directory is connected to a Repository. Nothing was changed. Repair the file, or use a new directory. {message}"
            | Error _ -> return None
            | Ok saved ->
                match! WorkingDirectoryUpdate.Connect.describeFilteredRefusal saved.Configuration with
                | Some reason -> return Some reason
                | None when
                    replacesExisting
                    && (saved.Configuration.RepositoryId <> Guid.Empty
                        || not (String.IsNullOrWhiteSpace saved.Configuration.RepositoryName))
                    ->
                    return
                        Some
                            $"Grace did not overwrite '{graceConfigPath}' because this working directory is connected to a Repository. Nothing was changed. Use a new directory for a default configuration."
                | None -> return None
        }

    /// Writes the default configuration to a temporary file beside graceConfigPath, then renames it into place.
    /// If either step fails, an existing file keeps its contents, the temporary file is deleted, and the exception is raised.
    let private saveDefaultConfiguration (graceConfigPath: string) replaceExisting =
        Directory.CreateDirectory(Path.GetDirectoryName(graceConfigPath))
        |> ignore

        let temporaryPath = $"{graceConfigPath}.{Guid.NewGuid():N}.tmp"

        try
            GraceConfiguration()
            |> saveConfigFile temporaryPath

            File.Move(temporaryPath, graceConfigPath, replaceExisting)
        with
        | _ ->
            // Report the write failure, not a failure to delete the temporary file.
            try
                File.Delete(temporaryPath)
            with
            | _ -> ()

            reraise ()

    /// Keep the unit result for a skipped write and put the explanation inside the JSON envelope.
    let private skippedWrite parseResult graceConfigPath correlationId =
        let message =
            $"Found existing Grace configuration file at {graceConfigPath}. Nothing was written. Specify {OptionName.Overwrite} if you'd like to overwrite it."

        let result = GraceReturnValue.Create () correlationId

        if json parseResult then result.enhance ("Message", message) |> ignore
        elif hasOutput parseResult then printfn $"{message}{Environment.NewLine}"
        elif minimal parseResult then printfn "%s" message

        Ok result

    /// Creates a default graceconfig.json under the directory. An existing file is left alone unless overwrite is set.
    /// Holds the Connect lease for that directory from before it reads the configuration until the new file is in place.
    /// Tests use beforeSave to run code after the checks pass and before the file is written.
    let internal writeDefaultConfiguration
        (beforeSave: unit -> unit)
        (parseResult: ParseResult)
        (directory: string)
        overwrite
        (cancellationToken: Threading.CancellationToken)
        =
        task {
            try
                let root = Path.GetFullPath(directory)
                let graceConfigPath = Path.Combine(root, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)
                use! _lease = WorkingDirectoryUpdateCoordination.Lease.acquireConnect root cancellationToken
                let configurationExists = File.Exists(graceConfigPath)

                match! describeWriteRefusal root graceConfigPath (configurationExists && overwrite) with
                | Some reason -> return Error(GraceError.Create reason (getCorrelationId parseResult))
                | None when configurationExists && not overwrite -> return skippedWrite parseResult graceConfigPath (getCorrelationId parseResult)
                | None ->
                    if parseResult |> hasOutput then
                        printfn $"Writing new Grace configuration file at {graceConfigPath}.{Environment.NewLine}"

                    beforeSave ()
                    saveDefaultConfiguration graceConfigPath configurationExists
                    return Ok(GraceReturnValue.Create () (getCorrelationId parseResult))
            with
            | ex -> return Error(GraceError.Create ex.Message (getCorrelationId parseResult))
        }

    /// Executes the write command by binding ParseResult values to the SDK request and CLI output contract.
    type Write() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous write action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: Threading.CancellationToken) : Task<int> =
            task {
                if parseResult |> verbose then printParseResult parseResult

                match parseResult |> CommonValidations with
                | Ok _ ->
                    let directory = parseResult.GetValue(Options.directory)
                    let overwrite = parseResult.GetValue(Options.overwrite)

                    let! result = writeDefaultConfiguration ignore parseResult directory overwrite cancellationToken

                    return result |> renderOutput parseResult
                | Error error -> return (Error error) |> renderOutput parseResult
            }

    let Build =
        /// Adds options or child commands to a command definition.
        let addCommonOptions (command: Command) =
            command
            |> addOption Options.directory
            |> addOption Options.overwrite

        let configCommand = new Command("config", Description = "Initializes a repository with the default Grace configuration.")

        let writeCommand =
            new Command("write", Description = "Initializes a repository with a default Grace configuration.")
            |> addCommonOptions

        writeCommand.Action <- Write()
        configCommand.Subcommands.Add(writeCommand)

        configCommand
