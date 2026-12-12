namespace Grace.CLI.Command

open FSharpPlus
open Grace.CLI.Common
open Grace.CLI.Common.Validations
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Validation.Errors
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Parameters.Storage
open Grace.Shared.Services
open Grace.Types.Branch
open Grace.Types.Reference
open Grace.Types.Common
open Grace.Shared.Utilities
open NodaTime
open NodaTime.TimeZones
open Spectre.Console
open Spectre.Console.Json
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Globalization
open System.IO
open System.IO.Enumeration
open System.Linq
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open System.Text
open System.Text.Json

/// Groups the reference command parser, handlers, and output helpers.
module Reference =
    open Grace.Shared.Validation.Common.Input

    /// Defines the options parsed by the reference command handlers.
    module private Options =

        let branchId =
            new Option<Guid>(
                OptionName.BranchId,
                [| "-i" |],
                Required = false,
                Description = "The branch's ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> BranchId.Empty)
            )

        let branchName =
            new Option<String>(
                OptionName.BranchName,
                [| "-b" |],
                Required = false,
                Description = "The name of the branch. [default: current branch]",
                Arity = ArgumentArity.ExactlyOne
            )

        let branchNameRequired =
            new Option<String>(OptionName.BranchName, [| "-b" |], Required = true, Description = "The name of the branch.", Arity = ArgumentArity.ExactlyOne)

        let ownerId =
            new Option<OwnerId>(
                OptionName.OwnerId,
                Required = false,
                Description = "The repository's owner ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> OwnerId.Empty)
            )

        let ownerName =
            new Option<String>(
                OptionName.OwnerName,
                Required = false,
                Description = "The repository's owner name. [default: current owner]",
                Arity = ArgumentArity.ExactlyOne
            )

        let organizationId =
            new Option<OrganizationId>(
                OptionName.OrganizationId,
                Required = false,
                Description = "The repository's organization ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> OrganizationId.Empty)
            )

        let organizationName =
            new Option<String>(
                OptionName.OrganizationName,
                Required = false,
                Description = "The repository's organization name. [default: current organization]",
                Arity = ArgumentArity.ZeroOrOne
            )

        let repositoryId =
            new Option<RepositoryId>(
                OptionName.RepositoryId,
                [| "-r" |],
                Required = false,
                Description = "The repository's ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> RepositoryId.Empty)
            )

        let repositoryName =
            new Option<String>(
                OptionName.RepositoryName,
                [| "-n" |],
                Required = false,
                Description = "The name of the repository. [default: current repository]",
                Arity = ArgumentArity.ExactlyOne
            )

        let parentBranchId =
            new Option<BranchId>(
                OptionName.ParentBranchId,
                [||],
                Required = false,
                Description = "The parent branch's ID <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let parentBranchName =
            new Option<String>(
                OptionName.ParentBranchName,
                [||],
                Required = false,
                Description = "The name of the parent branch. [default: current branch]",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> String.Empty)
            )

        let newName = new Option<String>(OptionName.NewName, Required = true, Description = "The new name of the branch.", Arity = ArgumentArity.ExactlyOne)

        let message =
            new Option<String>(
                OptionName.Message,
                [| "-m" |],
                Required = false,
                Description = "The text to store with this reference.",
                Arity = ArgumentArity.ExactlyOne
            )

        let messageRequired =
            new Option<String>(
                OptionName.Message,
                [| "-m" |],
                Required = true,
                Description = "The text to store with this reference.",
                Arity = ArgumentArity.ExactlyOne
            )

        let referenceType =
            (new Option<String>(OptionName.ReferenceType, Required = false, Description = "The type of reference.", Arity = ArgumentArity.ExactlyOne))
                .AcceptOnlyFromAmong(ReferenceType.Names)

        let fullSha = HashOptions.deprecatedFullSha

        let fullHashes = HashOptions.fullHashes

        let showSha256 = HashOptions.showSha256

        let maxCount =
            new Option<int>(
                OptionName.MaxCount,
                Required = false,
                Description = "The maximum number of results to return.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> 30)
            )

        let referenceId =
            new Option<ReferenceId>(OptionName.ReferenceId, [||], Required = false, Description = "The reference ID <Guid>.", Arity = ArgumentArity.ExactlyOne)

        let sha256Hash = HashOptions.sha256HashOption "The full or partial SHA-256 compatibility hash value of the version."

        let blake3Hash = HashOptions.blake3HashOption "The full or partial BLAKE3 hash value of the version."

        let enabled =
            new Option<bool>(
                OptionName.Enabled,
                Required = false,
                Description = "True to enable the feature; false to disable it.",
                Arity = ArgumentArity.ZeroOrOne
            )

        let includeDeleted =
            new Option<bool>(OptionName.IncludeDeleted, [| "-d" |], Required = false, Description = "Include deleted branches in the result. [default: false]")

        let showEvents =
            new Option<bool>(OptionName.ShowEvents, [| "-e" |], Required = false, Description = "Include actor events in the result. [default: false]")

        let directoryVersionId =
            new Option<DirectoryVersionId>(
                OptionName.DirectoryVersionId,
                [| "-v" |],
                Required = false,
                Description = "The directory version ID to assign to the promotion <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

    /// Coordinates value or empty behavior for this CLI command path.
    let private valueOrEmpty (value: string) = if String.IsNullOrWhiteSpace(value) then String.Empty else value

    /// Reads optional blake3 hash from ParseResult, local configuration, or Grace ids.
    let private getOptionalBlake3Hash (parseResult: ParseResult) = HashOptions.getBlake3HashPrefix parseResult

    /// Coordinates reference validations behavior for this CLI command path.
    let private ReferenceValidations (parseResult: ParseResult) = Ok parseResult

    /// Formats print contents data for Spectre.Console output.
    let printContents (parseResult: ParseResult) (directoryVersions: IEnumerable<DirectoryVersion>) =
        let hashDisplayMode = HashOptions.bindVersionHashDisplayMode parseResult

        let longestRelativePath =
            getLongestRelativePath (
                directoryVersions
                |> Seq.map (fun directoryVersion -> directoryVersion.ToLocalDirectoryVersion(DateTime.UtcNow))
            )
        //logToAnsiConsole Colors.Verbose $"In printContents: getLongestRelativePath: {longestRelativePath}"
        let additionalSpaces = String.replicate (longestRelativePath - 2) " "
        let additionalImportantDashes = String.replicate (longestRelativePath + 3) "-"
        let additionalDeemphasizedDashes = String.replicate (38) "-"

        directoryVersions
        |> Seq.iteri (fun i directoryVersion ->
            AnsiConsole.WriteLine()

            if i = 0 then
                AnsiConsole.MarkupLine(
                    $"[{Colors.Important}]Created At                   BLAKE3 version hash  Size  Path{additionalSpaces}[/][{Colors.Deemphasized}] (DirectoryVersionId)[/]"
                )

                AnsiConsole.MarkupLine(
                    $"[{Colors.Important}]-----------------------------------------------------{additionalImportantDashes}[/][{Colors.Deemphasized}] {additionalDeemphasizedDashes}[/]"
                )
            //logToAnsiConsole Colors.Verbose $"In printContents: directoryVersion.RelativePath: {directoryVersion.RelativePath}"
            let rightAlignedDirectoryVersionId =
                (String.replicate
                    (longestRelativePath
                     - directoryVersion.RelativePath.Length)
                    " ")
                + $"({directoryVersion.DirectoryVersionId})"

            AnsiConsole.MarkupLine(
                $"[{Colors.Highlighted}]{formatInstantAligned directoryVersion.CreatedAt}   {HashOptions.formatVersionHashPair hashDisplayMode directoryVersion.Blake3Hash directoryVersion.Sha256Hash}  {directoryVersion.Size, 13:N0}  /{directoryVersion.RelativePath}[/] [{Colors.Deemphasized}] {rightAlignedDirectoryVersionId}[/]"
            )
            //if parseResult.CommandResult.Command.Options.Contains(Options.listFiles) then
            let sortedFiles = directoryVersion.Files.OrderBy(fun f -> f.RelativePath)

            for file in sortedFiles do
                AnsiConsole.MarkupLine(
                    $"[{Colors.Verbose}]{formatInstantAligned file.CreatedAt}   {HashOptions.formatVersionHashPair hashDisplayMode file.Blake3Hash file.Sha256Hash}  {file.Size, 13:N0}  |- {file.RelativePath.Split('/').LastOrDefault()}[/]"
                ))

    /// Executes the get recursive size command by binding ParseResult values to the SDK request and CLI output contract.
    type GetRecursiveSize() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get recursive size action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let validateIncomingParameters =
                        parseResult
                        |> CommonValidations
                        >>= ReferenceValidations

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    match validateIncomingParameters with
                    | Ok _ ->
                        let referenceId =
                            if
                                not
                                <| isNull (parseResult.GetResult(Options.referenceId))
                            then
                                parseResult
                                    .GetValue(Options.referenceId)
                                    .ToString()
                            else
                                String.Empty

                        let sha256Hash = HashOptions.getSha256CompatibilityHashPrefix parseResult

                        let sdkParameters =
                            Parameters.Branch.ListContentsParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                BranchId = graceIds.BranchIdString,
                                BranchName = graceIds.BranchName,
                                Sha256Hash = sha256Hash,
                                ReferenceId = referenceId,
                                Pattern = String.Empty,
                                ShowDirectories = true,
                                ShowFiles = true,
                                ForceRecompute = false,
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! response = Grace.SDK.Branch.GetRecursiveSize(sdkParameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Grace.SDK.Branch.GetRecursiveSize(sdkParameters)

                        match result with
                        | Ok returnValue -> AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Total file size: {returnValue.ReturnValue:N0}[/]"
                        | Error error -> AnsiConsole.MarkupLine $"[{Colors.Error}]{error}[/]"

                        return result |> renderOutput parseResult
                    | Error error ->
                        return
                            GraceResult.Error error
                            |> renderOutput parseResult
                with
                | ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the list contents command by binding ParseResult values to the SDK request and CLI output contract.
    type ListContents() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous list contents action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> ReferenceValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let referenceId =
                            if
                                not
                                <| isNull (parseResult.GetResult(Options.referenceId))
                            then
                                parseResult
                                    .GetValue(Options.referenceId)
                                    .ToString()
                            else
                                String.Empty

                        let sha256Hash = HashOptions.getSha256CompatibilityHashPrefix parseResult

                        let sdkParameters =
                            Parameters.Branch.ListContentsParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                BranchId = graceIds.BranchIdString,
                                BranchName = graceIds.BranchName,
                                Sha256Hash = sha256Hash,
                                ReferenceId = referenceId,
                                Pattern = String.Empty,
                                ShowDirectories = true,
                                ShowFiles = true,
                                ForceRecompute = false,
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! response = Grace.SDK.Branch.ListContents(sdkParameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Grace.SDK.Branch.ListContents(sdkParameters)

                        match result with
                        | Ok returnValue ->
                            let! graceStatus = readGraceStatusFile ()

                            let directoryVersions =
                                returnValue
                                    .ReturnValue
                                    .Select(fun directoryVersionDto -> directoryVersionDto.DirectoryVersion)
                                    .OrderBy(fun dv -> dv.RelativePath)

                            let directoryCount = directoryVersions.Count()

                            let fileCount =
                                directoryVersions
                                    .Select(fun directoryVersion -> directoryVersion.Files.Count)
                                    .Sum()

                            let totalFileSize = directoryVersions.Sum(fun directoryVersion -> directoryVersion.Files.Sum(fun f -> f.Size))

                            let rootDirectoryVersion = directoryVersions.First(fun d -> d.RelativePath = Constants.RootDirectoryPath)

                            AnsiConsole.MarkupLine($"[{Colors.Important}]All values taken from the selected version of this branch from the server.[/]")
                            AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of directories: {directoryCount}.[/]")
                            AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of files: {fileCount}; total file size: {totalFileSize:N0}.[/]")
                            let hashDisplayMode = HashOptions.bindVersionHashDisplayMode parseResult

                            AnsiConsole.MarkupLine(
                                $"[{Colors.Highlighted}]Root BLAKE3 version hash: {HashOptions.formatVersionHashPair hashDisplayMode rootDirectoryVersion.Blake3Hash rootDirectoryVersion.Sha256Hash}[/]"
                            )

                            printContents parseResult directoryVersions
                            return result |> renderOutput parseResult
                        | Error _ -> return result |> renderOutput parseResult
                    | Error error ->
                        return
                            GraceResult.Error error
                            |> renderOutput parseResult
                with
                | ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Reads an explicit retry identity or allocates one stable ReferenceId for this CLI invocation.
    let internal getOrCreateReferenceId (parseResult: ParseResult) =
        let optionResult = parseResult.GetResult(Options.referenceId)

        if isNull optionResult then
            ReferenceId.NewGuid()
        else
            let referenceId = parseResult.GetValue(Options.referenceId)
            if referenceId = ReferenceId.Empty then ReferenceId.NewGuid() else referenceId

    /// Builds command objects or parameters for execution.
    let buildAssignParameters (parseResult: ParseResult) : Parameters.Branch.AssignParameters =
        let graceIds = parseResult |> getNormalizedIdsAndNames

        let directoryVersionId =
            if
                not
                <| isNull (parseResult.GetResult(Options.directoryVersionId))
            then
                parseResult.GetValue(Options.directoryVersionId)
            else
                Guid.Empty

        let sha256Hash = HashOptions.getSha256CompatibilityHashPrefix parseResult

        let message =
            parseResult.GetValue(Options.message)
            |> valueOrEmpty

        let blake3Hash = parseResult |> getOptionalBlake3Hash

        Parameters.Branch.AssignParameters(
            OwnerId = graceIds.OwnerIdString,
            OwnerName = graceIds.OwnerName,
            OrganizationId = graceIds.OrganizationIdString,
            OrganizationName = graceIds.OrganizationName,
            RepositoryId = graceIds.RepositoryIdString,
            RepositoryName = graceIds.RepositoryName,
            BranchId = graceIds.BranchIdString,
            BranchName = graceIds.BranchName,
            ReferenceId = getOrCreateReferenceId parseResult,
            DirectoryVersionId = directoryVersionId,
            Sha256Hash = sha256Hash,
            Blake3Hash = blake3Hash,
            Message = message,
            CorrelationId = getCorrelationId parseResult
        )

    /// Routes the assign command from parsed options through validation, the SDK call, and result rendering.
    let private assignImpl (parseResult: ParseResult) : Tasks.Task<int> =
        try
            if parseResult |> verbose then printParseResult parseResult

            let validateIncomingParameters = parseResult |> ReferenceValidations

            match validateIncomingParameters with
            | Error graceError -> Task.FromResult(Error graceError |> renderOutput parseResult)
            | Ok _ ->
                let assignParameters = buildAssignParameters parseResult

                match (assignParameters.DirectoryVersionId, assignParameters.Sha256Hash, assignParameters.Blake3Hash) with
                | (directoryVersionId, sha256Hash, blake3Hash) when
                    directoryVersionId = Guid.Empty
                    && sha256Hash = String.Empty
                    && blake3Hash = String.Empty
                    ->
                    let error =
                        GraceError.Create (getErrorMessage ReferenceError.EitherDirectoryVersionIdOrSha256HashRequired) (parseResult |> getCorrelationId)

                    Task.FromResult(Error error |> renderOutput parseResult)
                | _ ->
                    task {
                        try
                            let! result =
                                if parseResult |> hasOutput then
                                    progress
                                        .Columns(progressColumns)
                                        .StartAsync(fun progressContext ->
                                            task {
                                                let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                                let! response = Grace.SDK.Branch.Assign(assignParameters)
                                                t0.Increment(100.0)
                                                return response
                                            })
                                else
                                    Grace.SDK.Branch.Assign(assignParameters)

                            return result |> renderOutput parseResult
                        with
                        | ex ->
                            let error = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                            return Error error |> renderOutput parseResult
                    }
        with
        | ex ->
            let error = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

            Task.FromResult(Error error |> renderOutput parseResult)

    /// Executes the assign command by binding ParseResult values to the SDK request and CLI output contract.
    type Assign() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous assign action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> = assignImpl parseResult

    /// Models create reference command values passed between the parser and reference handlers.
    type CreateReferenceCommand = CreateReferenceParameters -> Task<GraceResult<string>>

    //type ReferenceCommandContext =
    //    { GraceIds: GraceIds
    //      OwnerId: string
    //      OwnerName: string
    //      OrganizationId: string
    //      OrganizationName: string
    //      RepositoryId: string
    //      RepositoryName: string
    //      BranchId: string
    //      BranchName: string
    //      CorrelationId: string }

    //let buildReferenceContext (parseResult: ParseResult) =
    //    let graceIds = parseResult |> getNormalizedIdsAndNames

    //    let commonParameters = CommonParameters()
    //    commonParameters.OwnerId <- graceIds.OwnerIdString |> valueOrEmpty
    //    commonParameters.OwnerName <- graceIds.OwnerName |> valueOrEmpty
    //    commonParameters.OrganizationId <- graceIds.OrganizationIdString |> valueOrEmpty
    //    commonParameters.OrganizationName <- graceIds.OrganizationName |> valueOrEmpty
    //    commonParameters.RepositoryId <- graceIds.RepositoryIdString |> valueOrEmpty
    //    commonParameters.RepositoryName <- graceIds.RepositoryName |> valueOrEmpty
    //    commonParameters.BranchId <- graceIds.BranchIdString |> valueOrEmpty
    //    commonParameters.BranchName <- graceIds.BranchName |> valueOrEmpty

    //    let (ownerId, organizationId, repositoryId, branchId) = getIds commonParameters

    //    let ownerName =
    //        if String.IsNullOrWhiteSpace(commonParameters.OwnerName) then
    //            $"{Current().OwnerName}"
    //        else
    //            commonParameters.OwnerName

    //    let organizationName =
    //        if String.IsNullOrWhiteSpace(commonParameters.OrganizationName) then
    //            $"{Current().OrganizationName}"
    //        else
    //            commonParameters.OrganizationName

    //    let repositoryName =
    //        if String.IsNullOrWhiteSpace(commonParameters.RepositoryName) then
    //            $"{Current().RepositoryName}"
    //        else
    //            commonParameters.RepositoryName

    //    let branchName =
    //        if String.IsNullOrWhiteSpace(commonParameters.BranchName) then
    //            $"{Current().BranchName}"
    //        else
    //            commonParameters.BranchName

    //    { GraceIds = graceIds
    //      OwnerId = ownerId
    //      OwnerName = ownerName
    //      OrganizationId = organizationId
    //      OrganizationName = organizationName
    //      RepositoryId = repositoryId
    //      RepositoryName = repositoryName
    //      BranchId = branchId
    //      BranchName = branchName
    //      CorrelationId = getCorrelationId parseResult }

    /// Routes the create reference command from parsed options through validation, the SDK call, and result rendering.
    let createReferenceHandler (parseResult: ParseResult) (message: string) (command: CreateReferenceCommand) (commandType: string) =
        task {
            try
                if parseResult |> verbose then printParseResult parseResult

                let referenceId = getOrCreateReferenceId parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames

                let validateIncomingParameters =
                    parseResult
                    |> CommonValidations
                    >>= ReferenceValidations

                match validateIncomingParameters with
                | Ok _ ->
                    //let sha256Bytes = SHA256.HashData(Encoding.ASCII.GetBytes(rnd.NextInt64().ToString("x8")))
                    //let sha256Hash = Seq.fold (fun (sb: StringBuilder) currentByte ->
                    //    sb.Append(sprintf $"{currentByte:X2}")) (StringBuilder(sha256Bytes.Length)) sha256Bytes
                    if parseResult |> hasOutput then
                        return!
                            progress
                                .Columns(progressColumns)
                                .StartAsync(fun progressContext ->
                                    task {
                                        let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading Grace status file.[/]")

                                        let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Scanning working directory for changes.[/]", autoStart = false)

                                        let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating new directory verions.[/]", autoStart = false)

                                        let t3 =
                                            progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading changed files to object storage.[/]", autoStart = false)

                                        let t4 = progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading new directory versions.[/]", autoStart = false)

                                        let t5 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating new {commandType}.[/]", autoStart = false)

                                        //let mutable rootDirectoryId = DirectoryId.Empty
                                        //let mutable rootDirectorySha256Hash = Sha256Hash String.Empty
                                        let rootDirectoryVersion = ref (DirectoryVersionId.Empty, Sha256Hash String.Empty, Blake3Hash String.Empty)
                                        let mutable applyLocalStatusAfterReferenceSave = fun () -> Task.FromResult(())

                                        match! getGraceWatchStatus () with
                                        | Some graceWatchStatus ->
                                            t0.Value <- 100.0
                                            t1.Value <- 100.0
                                            t2.Value <- 100.0
                                            t3.Value <- 100.0
                                            t4.Value <- 100.0

                                            rootDirectoryVersion.Value <-
                                                (graceWatchStatus.RootDirectoryId,
                                                 graceWatchStatus.RootDirectorySha256Hash,
                                                 graceWatchStatus.RootDirectoryBlake3Hash)
                                        | None ->
                                            t0.StartTask() // Read Grace status file.
                                            let! previousGraceStatus = readGraceStatusFile ()
                                            let mutable newGraceStatus = previousGraceStatus
                                            t0.Value <- 100.0

                                            t1.StartTask() // Scan for differences.
                                            let! differences = scanForDifferences previousGraceStatus
                                            //logToAnsiConsole Colors.Verbose $"differences: {serialize differences}"
                                            let! newFileVersions = copyUpdatedFilesToObjectCache t1 differences
                                            //logToAnsiConsole Colors.Verbose $"newFileVersions: {serialize newFileVersions}"
                                            t1.Value <- 100.0

                                            t2.StartTask() // Create new directory versions.

                                            let! (updatedGraceStatus, newDirectoryVersions) =
                                                getNewGraceStatusAndDirectoryVersions previousGraceStatus differences

                                            newGraceStatus <- updatedGraceStatus

                                            rootDirectoryVersion.Value <-
                                                (newGraceStatus.RootDirectoryId,
                                                 newGraceStatus.RootDirectorySha256Hash,
                                                 (getRootDirectoryVersion newGraceStatus)
                                                     .Blake3Hash)

                                            t2.Value <- 100.0

                                            t3.StartTask() // Upload to object storage.

                                            let updatedRelativePaths =
                                                differences
                                                    .Select(fun difference ->
                                                        match difference.DifferenceType with
                                                        | Add ->
                                                            match difference.FileSystemEntryType with
                                                            | FileSystemEntryType.File -> Some difference.RelativePath
                                                            | FileSystemEntryType.Directory -> None
                                                        | Change ->
                                                            match difference.FileSystemEntryType with
                                                            | FileSystemEntryType.File -> Some difference.RelativePath
                                                            | FileSystemEntryType.Directory -> None
                                                        | Delete -> None)
                                                    .Where(fun relativePathOption -> relativePathOption.IsSome)
                                                    .Select(fun relativePath -> relativePath.Value)

                                            // let newFileVersions = updatedRelativePaths.Select(fun relativePath ->
                                            //     newDirectoryVersions.First(fun dv -> dv.Files.Exists(fun file -> file.RelativePath = relativePath)).Files.First(fun file -> file.RelativePath = relativePath))

                                            let mutable lastFileUploadInstant = newGraceStatus.LastSuccessfulFileUpload
                                            let mutable uploadedFileVersions = Array.empty<FileVersion>

                                            if newFileVersions.Count() > 0 then
                                                let getUploadMetadataForFilesParameters =
                                                    GetUploadMetadataForFilesParameters(
                                                        OwnerId = graceIds.OwnerIdString,
                                                        OwnerName = graceIds.OwnerName,
                                                        OrganizationId = graceIds.OrganizationIdString,
                                                        OrganizationName = graceIds.OrganizationName,
                                                        RepositoryId = graceIds.RepositoryIdString,
                                                        RepositoryName = graceIds.RepositoryName,
                                                        CorrelationId = graceIds.CorrelationId,
                                                        FileVersions =
                                                            (newFileVersions
                                                             |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                                                             |> Seq.toArray)
                                                    )

                                                match! uploadFilesToObjectStorage getUploadMetadataForFilesParameters with
                                                | Ok returnValue -> uploadedFileVersions <- returnValue.ReturnValue
                                                | Error error -> raise (InvalidOperationException($"Error uploading files to object storage: {error.Error}"))

                                                lastFileUploadInstant <- getCurrentInstant ()

                                            t3.Value <- 100.0

                                            t4.StartTask() // Upload directory versions.

                                            let mutable lastDirectoryVersionUpload = newGraceStatus.LastSuccessfulDirectoryVersionUpload

                                            if newDirectoryVersions.Count > 0 then
                                                let saveParameters = SaveDirectoryVersionsParameters(BranchId = graceIds.BranchIdString)
                                                saveParameters.OwnerId <- graceIds.OwnerIdString
                                                saveParameters.OwnerName <- graceIds.OwnerName
                                                saveParameters.OrganizationId <- graceIds.OrganizationIdString
                                                saveParameters.OrganizationName <- graceIds.OrganizationName
                                                saveParameters.RepositoryId <- graceIds.RepositoryIdString
                                                saveParameters.RepositoryName <- graceIds.RepositoryName
                                                saveParameters.CorrelationId <- graceIds.CorrelationId
                                                saveParameters.DirectoryVersionId <- $"{newGraceStatus.RootDirectoryId}"

                                                let! savedDirectoryVersionsResult =
                                                    getSavedDirectoryVersionsForRootDirectory previousGraceStatus.RootDirectoryId graceIds.CorrelationId

                                                let savedDirectoryVersions =
                                                    match savedDirectoryVersionsResult with
                                                    | Ok returnValue -> returnValue
                                                    | Error error ->
                                                        raise (InvalidOperationException($"Error retrieving saved directory versions: {error.Error}"))

                                                saveParameters.DirectoryVersions <-
                                                    applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                                                        uploadedFileVersions
                                                        savedDirectoryVersions
                                                        newDirectoryVersions

                                                match! DirectoryVersion.SaveDirectoryVersions saveParameters with
                                                | Ok _ -> ()
                                                | Error error -> raise (InvalidOperationException($"Error uploading directory versions: {error.Error}"))

                                                newGraceStatus <- syncGraceStatusRootDirectoryHash newGraceStatus

                                                rootDirectoryVersion.Value <-
                                                    (newGraceStatus.RootDirectoryId,
                                                     newGraceStatus.RootDirectorySha256Hash,
                                                     (getRootDirectoryVersion newGraceStatus)
                                                         .Blake3Hash)

                                                lastDirectoryVersionUpload <- getCurrentInstant ()

                                            t4.Value <- 100.0

                                            newGraceStatus <-
                                                { newGraceStatus with
                                                    LastSuccessfulFileUpload = lastFileUploadInstant
                                                    LastSuccessfulDirectoryVersionUpload = lastDirectoryVersionUpload
                                                }

                                            applyLocalStatusAfterReferenceSave <-
                                                fun () -> applyGraceStatusIncremental newGraceStatus newDirectoryVersions differences

                                        t5.StartTask() // Create new reference.

                                        let (rootDirectoryId, rootDirectorySha256Hash, rootDirectoryBlake3Hash) = rootDirectoryVersion.Value

                                        let sdkParameters =
                                            Parameters.Branch.CreateReferenceParameters(
                                                BranchId = graceIds.BranchIdString,
                                                BranchName = graceIds.BranchName,
                                                OwnerId = graceIds.OwnerIdString,
                                                OwnerName = graceIds.OwnerName,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                OrganizationName = graceIds.OrganizationName,
                                                RepositoryId = graceIds.RepositoryIdString,
                                                RepositoryName = graceIds.RepositoryName,
                                                ReferenceId = referenceId,
                                                DirectoryVersionId = rootDirectoryId,
                                                Sha256Hash = rootDirectorySha256Hash,
                                                Blake3Hash = rootDirectoryBlake3Hash,
                                                Message = message,
                                                CorrelationId = graceIds.CorrelationId
                                            )

                                        let! result = command sdkParameters

                                        match result with
                                        | Ok _ -> do! applyLocalStatusAfterReferenceSave ()
                                        | Error _ -> ()

                                        t5.Value <- 100.0

                                        return result
                                    })
                    else
                        let! previousGraceStatus = readGraceStatusFile ()
                        let! differences = scanForDifferences previousGraceStatus

                        let! (newGraceIndex, newDirectoryVersions) = getNewGraceStatusAndDirectoryVersions previousGraceStatus differences

                        let updatedRelativePaths =
                            differences
                                .Select(fun difference ->
                                    match difference.DifferenceType with
                                    | Add ->
                                        match difference.FileSystemEntryType with
                                        | FileSystemEntryType.File -> Some difference.RelativePath
                                        | FileSystemEntryType.Directory -> None
                                    | Change ->
                                        match difference.FileSystemEntryType with
                                        | FileSystemEntryType.File -> Some difference.RelativePath
                                        | FileSystemEntryType.Directory -> None
                                    | Delete -> None)
                                .Where(fun relativePathOption -> relativePathOption.IsSome)
                                .Select(fun relativePath -> relativePath.Value)

                        let newFileVersions =
                            updatedRelativePaths.Select (fun relativePath ->
                                newDirectoryVersions
                                    .First(fun dv -> dv.Files.Exists(fun file -> file.RelativePath = relativePath))
                                    .Files.First(fun file -> file.RelativePath = relativePath))

                        let getUploadMetadataForFilesParameters =
                            GetUploadMetadataForFilesParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                CorrelationId = graceIds.CorrelationId,
                                FileVersions =
                                    (newFileVersions
                                     |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                                     |> Seq.toArray)
                            )

                        let! uploadResult = uploadFilesToObjectStorage getUploadMetadataForFilesParameters

                        let uploadedFileVersions =
                            match uploadResult with
                            | Ok returnValue -> returnValue.ReturnValue
                            | Error error -> raise (InvalidOperationException($"Error uploading files to object storage: {error.Error}"))

                        let saveParameters = SaveDirectoryVersionsParameters(BranchId = graceIds.BranchIdString)
                        saveParameters.OwnerId <- graceIds.OwnerIdString
                        saveParameters.OwnerName <- graceIds.OwnerName
                        saveParameters.OrganizationId <- graceIds.OrganizationIdString
                        saveParameters.OrganizationName <- graceIds.OrganizationName
                        saveParameters.RepositoryId <- graceIds.RepositoryIdString
                        saveParameters.RepositoryName <- graceIds.RepositoryName
                        saveParameters.CorrelationId <- graceIds.CorrelationId

                        let! savedDirectoryVersionsResult = getSavedDirectoryVersionsForRootDirectory previousGraceStatus.RootDirectoryId graceIds.CorrelationId

                        let savedDirectoryVersions =
                            match savedDirectoryVersionsResult with
                            | Ok returnValue -> returnValue
                            | Error error -> raise (InvalidOperationException($"Error retrieving saved directory versions: {error.Error}"))

                        saveParameters.DirectoryVersions <-
                            applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                                uploadedFileVersions
                                savedDirectoryVersions
                                newDirectoryVersions

                        match! DirectoryVersion.SaveDirectoryVersions saveParameters with
                        | Ok _ -> ()
                        | Error error -> raise (InvalidOperationException($"Error uploading directory versions: {error.Error}"))

                        let newGraceIndex = syncGraceStatusRootDirectoryHash newGraceIndex
                        let rootDirectoryVersion = getRootDirectoryVersion newGraceIndex

                        let sdkParameters =
                            Parameters.Branch.CreateReferenceParameters(
                                BranchId = graceIds.BranchIdString,
                                BranchName = graceIds.BranchName,
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                ReferenceId = referenceId,
                                DirectoryVersionId = rootDirectoryVersion.DirectoryVersionId,
                                Sha256Hash = rootDirectoryVersion.Sha256Hash,
                                Blake3Hash = rootDirectoryVersion.Blake3Hash,
                                Message = message,
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result = command sdkParameters
                        return result
                | Error error -> return Error error
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
        }

    /// Routes the promotion command from parsed options through validation, the SDK call, and result rendering.
    let promotionHandler (parseResult: ParseResult) (message: string) =
        task {
            try
                if parseResult |> verbose then printParseResult parseResult

                let validateIncomingParameters = parseResult |> ReferenceValidations
                let referenceId = getOrCreateReferenceId parseResult
                let graceIds = parseResult |> getNormalizedIdsAndNames

                match validateIncomingParameters with
                | Ok _ ->
                    if parseResult |> hasOutput then
                        return!
                            progress
                                .Columns(progressColumns)
                                .StartAsync(fun progressContext ->
                                    task {
                                        let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading Grace status file.[/]")

                                        let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Checking if the promotion is valid.[/]", autoStart = false)

                                        let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]", autoStart = false)

                                        // Read Grace status file.
                                        let! graceStatus = readGraceStatusFile ()
                                        let rootDirectoryId = graceStatus.RootDirectoryId
                                        let rootDirectorySha256Hash = graceStatus.RootDirectorySha256Hash
                                        t0.Value <- 100.0

                                        // Check if the promotion is valid; i.e. it's allowed by the ReferenceTypes enabled in the repository.
                                        t1.StartTask()
                                        // For single-step promotion, the current branch's latest commit will become the parent branch's next promotion.
                                        // If our current state is not the latest commit, print a warning message.

                                        // Get the Dto for the current branch. That will have its latest commit.
                                        let branchGetParameters =
                                            GetBranchParameters(
                                                BranchId = graceIds.BranchIdString,
                                                BranchName = graceIds.BranchName,
                                                OwnerId = graceIds.OwnerIdString,
                                                OwnerName = graceIds.OwnerName,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                OrganizationName = graceIds.OrganizationName,
                                                RepositoryId = graceIds.RepositoryIdString,
                                                RepositoryName = graceIds.RepositoryName,
                                                CorrelationId = graceIds.CorrelationId
                                            )

                                        let! branchResult = Grace.SDK.Branch.Get(branchGetParameters)

                                        match branchResult with
                                        | Ok branchReturnValue ->
                                            // If we succeeded, get the parent branch Dto. That will have its latest promotion.
                                            let! parentBranchResult = Branch.GetParentBranch(branchGetParameters)

                                            match parentBranchResult with
                                            | Ok parentBranchReturnValue ->
                                                // Yay, we have both Dto's.
                                                let branchDto = branchReturnValue.ReturnValue
                                                let parentBranchDto = parentBranchReturnValue.ReturnValue

                                                // Get the references for the latest commit and/or promotion on the current branch.
                                                //let getReferenceParameters =
                                                //    Parameters.Branch.GetReferenceParameters(BranchId = parameters.BranchId, BranchName = parameters.BranchName,
                                                //        OwnerId = parameters.OwnerId, OwnerName = parameters.OwnerName,
                                                //        OrganizationId = parameters.OrganizationId, OrganizationName = parameters.OrganizationName,
                                                //        RepositoryId = parameters.RepositoryId, RepositoryName = parameters.RepositoryName,
                                                //        ReferenceId = $"{branchDto.LatestCommit}", CorrelationId = parameters.CorrelationId)
                                                //let! referenceResult = Branch.GetReference(getReferenceParameters)

                                                let referenceIds =
                                                    concreteReferenceIds [ branchDto.LatestCommit
                                                                           branchDto.LatestPromotion ]

                                                if referenceIds.Length > 0 then
                                                    let getReferencesByReferenceIdParameters =
                                                        Parameters.Repository.GetReferencesByReferenceIdParameters(
                                                            OwnerId = graceIds.OwnerIdString,
                                                            OwnerName = graceIds.OwnerName,
                                                            OrganizationId = graceIds.OrganizationIdString,
                                                            OrganizationName = graceIds.OrganizationName,
                                                            RepositoryId = graceIds.RepositoryIdString,
                                                            RepositoryName = graceIds.RepositoryName,
                                                            ReferenceIds = referenceIds,
                                                            CorrelationId = graceIds.CorrelationId
                                                        )

                                                    match! Repository.GetReferencesByReferenceId(getReferencesByReferenceIdParameters) with
                                                    | Ok returnValue ->
                                                        let references = returnValue.ReturnValue

                                                        let latestPromotableReference =
                                                            references
                                                                .OrderByDescending(fun reference -> reference.CreatedAt)
                                                                .First()
                                                        // If the current branch's latest reference is not the latest commit - i.e. they've done more work in the branch
                                                        //   after the commit they're expecting to promote - print a warning.
                                                        //match getReferencesByReferenceIdResult with
                                                        //| Ok returnValue ->
                                                        //    let references = returnValue.ReturnValue
                                                        //    if referenceDto.DirectoryId <> graceStatus.RootDirectoryId then
                                                        //        logToAnsiConsole Colors.Important $"Note: the branch has been updated since the latest commit."
                                                        //| Error error -> () // I don't really care if this call fails, it's just a warning message.
                                                        t1.Value <- 100.0

                                                        // If the current branch is based on the parent's latest promotion, then we can proceed with the promotion.
                                                        if branchDto.BasedOn.ReferenceId = parentBranchDto.LatestPromotion.ReferenceId then
                                                            t2.StartTask()

                                                            let promotionParameters =
                                                                Parameters.Branch.CreateReferenceParameters(
                                                                    BranchId = $"{parentBranchDto.BranchId}",
                                                                    OwnerId = graceIds.OwnerIdString,
                                                                    OwnerName = graceIds.OwnerName,
                                                                    OrganizationId = graceIds.OrganizationIdString,
                                                                    OrganizationName = graceIds.OrganizationName,
                                                                    RepositoryId = graceIds.RepositoryIdString,
                                                                    RepositoryName = graceIds.RepositoryName,
                                                                    ReferenceId = referenceId,
                                                                    DirectoryVersionId = latestPromotableReference.DirectoryId,
                                                                    Sha256Hash = latestPromotableReference.Sha256Hash,
                                                                    Blake3Hash = latestPromotableReference.Blake3Hash,
                                                                    Message = message,
                                                                    CorrelationId = graceIds.CorrelationId
                                                                )

                                                            let! promotionResult = Grace.SDK.Branch.Promote(promotionParameters)

                                                            match promotionResult with
                                                            | Ok returnValue ->
                                                                logToAnsiConsole Colors.Verbose $"Succeeded doing promotion."

                                                                let promotionReferenceId = Guid.Parse(returnValue.Properties["ReferenceId"] :?> string)

                                                                let rebaseParameters =
                                                                    Parameters.Branch.RebaseParameters(
                                                                        BranchId = $"{branchDto.BranchId}",
                                                                        RepositoryId = $"{branchDto.RepositoryId}",
                                                                        OwnerId = graceIds.OwnerIdString,
                                                                        OwnerName = graceIds.OwnerName,
                                                                        OrganizationId = graceIds.OrganizationIdString,
                                                                        OrganizationName = graceIds.OrganizationName,
                                                                        ReferenceId = ReferenceId.NewGuid(),
                                                                        BasedOn = promotionReferenceId
                                                                    )

                                                                let! rebaseResult = Grace.SDK.Branch.Rebase(rebaseParameters)
                                                                t2.Value <- 100.0

                                                                match rebaseResult with
                                                                | Ok returnValue ->
                                                                    logToAnsiConsole Colors.Verbose $"Succeeded doing rebase."

                                                                    return promotionResult
                                                                | Error error -> return Error error
                                                            | Error error ->
                                                                t2.Value <- 100.0
                                                                return Error error

                                                        else
                                                            return
                                                                Error(
                                                                    GraceError.Create
                                                                        (getErrorMessage BranchError.BranchIsNotBasedOnLatestPromotion)
                                                                        (parseResult |> getCorrelationId)
                                                                )
                                                    | Error error ->
                                                        t2.Value <- 100.0
                                                        return Error error
                                                else
                                                    return
                                                        Error(
                                                            GraceError.Create
                                                                (getErrorMessage ReferenceError.PromotionNotAvailableBecauseThereAreNoPromotableReferences)
                                                                (parseResult |> getCorrelationId)
                                                        )
                                            | Error error ->
                                                t1.Value <- 100.0
                                                return Error error
                                        | Error error ->
                                            t1.Value <- 100.0
                                            return Error error
                                    })
                    else
                        // Same result, with no output.
                        return Error(GraceError.Create "Need to implement the else clause." (parseResult |> getCorrelationId))
                | Error error -> return Error error
            with
            | ex -> return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
        }

    /// Executes the promote command by binding ParseResult values to the SDK request and CLI output contract.
    type Promote() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous promote action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let graceIds = parseResult |> getNormalizedIdsAndNames

                let message =
                    parseResult.GetValue(Options.message)
                    |> valueOrEmpty

                let! result = promotionHandler parseResult message
                return result |> renderOutput parseResult
            }

    /// Executes the commit command by binding ParseResult values to the SDK request and CLI output contract.
    type Commit() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous commit action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let graceIds = parseResult |> getNormalizedIdsAndNames

                let message =
                    parseResult.GetValue(Options.messageRequired)
                    |> valueOrEmpty

                /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                let command (parameters: CreateReferenceParameters) = task { return! Grace.SDK.Branch.Commit(parameters) }

                let! result = createReferenceHandler parseResult message command (nameof(Commit).ToLowerInvariant())

                return result |> renderOutput parseResult
            }

    /// Executes the checkpoint command by binding ParseResult values to the SDK request and CLI output contract.
    type Checkpoint() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous checkpoint action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let graceIds = parseResult |> getNormalizedIdsAndNames

                let message =
                    parseResult.GetValue(Options.message)
                    |> valueOrEmpty

                /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                let command (parameters: CreateReferenceParameters) = task { return! Grace.SDK.Branch.Checkpoint(parameters) }

                let! result = createReferenceHandler parseResult message command (nameof(Checkpoint).ToLowerInvariant())

                return result |> renderOutput parseResult
            }

    /// Executes the save command by binding ParseResult values to the SDK request and CLI output contract.
    type Save() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous save action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let graceIds = parseResult |> getNormalizedIdsAndNames

                let message =
                    parseResult.GetValue(Options.message)
                    |> valueOrEmpty

                /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                let command (parameters: CreateReferenceParameters) = task { return! Grace.SDK.Branch.Save(parameters) }

                let! result = createReferenceHandler parseResult message command (nameof(Save).ToLowerInvariant())

                return result |> renderOutput parseResult
            }

    /// Executes the tag command by binding ParseResult values to the SDK request and CLI output contract.
    type Tag() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous tag action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let graceIds = parseResult |> getNormalizedIdsAndNames

                let message =
                    parseResult.GetValue(Options.messageRequired)
                    |> valueOrEmpty

                /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                let command (parameters: CreateReferenceParameters) = task { return! Grace.SDK.Branch.Tag(parameters) }

                let! result = createReferenceHandler parseResult message command (nameof(Tag).ToLowerInvariant())

                return result |> renderOutput parseResult
            }

    /// Executes the create external command by binding ParseResult values to the SDK request and CLI output contract.
    type CreateExternal() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous create external action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let graceIds = parseResult |> getNormalizedIdsAndNames

                let message =
                    parseResult.GetValue(Options.messageRequired)
                    |> valueOrEmpty

                /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                let command (parameters: CreateReferenceParameters) = task { return! Grace.SDK.Branch.CreateExternal(parameters) }

                let! result = createReferenceHandler parseResult message command ("External".ToLowerInvariant())

                return result |> renderOutput parseResult
            }

    /// Executes the get command by binding ParseResult values to the SDK request and CLI output contract.
    type Get() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let includeDeleted = parseResult.GetValue(Options.includeDeleted)
                    let showEvents = parseResult.GetValue(Options.showEvents)
                    let validateIncomingParameters = parseResult |> ReferenceValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let branchParameters =
                            GetBranchParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                BranchId = graceIds.BranchIdString,
                                BranchName = graceIds.BranchName,
                                IncludeDeleted = includeDeleted,
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                            let! response = Grace.SDK.Branch.Get(branchParameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Grace.SDK.Branch.Get(branchParameters)

                        match result with
                        | Ok graceReturnValue ->
                            let jsonText = JsonText(serialize graceReturnValue.ReturnValue)
                            AnsiConsole.Write(jsonText)
                            AnsiConsole.WriteLine()

                            if showEvents then
                                let eventParameters =
                                    GetBranchVersionParameters(
                                        OwnerId = graceIds.OwnerIdString,
                                        OwnerName = graceIds.OwnerName,
                                        OrganizationId = graceIds.OrganizationIdString,
                                        OrganizationName = graceIds.OrganizationName,
                                        RepositoryId = graceIds.RepositoryIdString,
                                        RepositoryName = graceIds.RepositoryName,
                                        BranchId = graceIds.BranchIdString,
                                        BranchName = graceIds.BranchName,
                                        IncludeDeleted = includeDeleted,
                                        CorrelationId = getCorrelationId parseResult
                                    )

                                let! eventsResult =
                                    if parseResult |> hasOutput then
                                        progress
                                            .Columns(progressColumns)
                                            .StartAsync(fun progressContext ->
                                                task {
                                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                                    let! response = Branch.GetEvents(eventParameters)
                                                    t0.Increment(100.0)
                                                    return response
                                                })
                                    else
                                        Branch.GetEvents(eventParameters)

                                match eventsResult with
                                | Ok eventsValue ->
                                    for line in eventsValue.ReturnValue do
                                        AnsiConsole.MarkupLine $"[{Colors.Verbose}]{Markup.Escape(line)}[/]"

                                    AnsiConsole.WriteLine()
                                    return 0
                                | Error eventError ->
                                    return
                                        GraceResult.Error eventError
                                        |> renderOutput parseResult
                            else
                                return 0
                        | Error graceError ->
                            return
                                GraceResult.Error graceError
                                |> renderOutput parseResult
                    | Error graceError ->
                        return
                            GraceResult.Error graceError
                            |> renderOutput parseResult
                with
                | ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the delete command by binding ParseResult values to the SDK request and CLI output contract.
    type Delete() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous delete action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> ReferenceValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let deleteParameters =
                            Parameters.Branch.DeleteBranchParameters(
                                BranchId = graceIds.BranchIdString,
                                BranchName = graceIds.BranchName,
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! response = Grace.SDK.Branch.Delete(deleteParameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Grace.SDK.Branch.Delete(deleteParameters)

                        return result |> renderOutput parseResult
                    | Error graceError ->
                        return
                            GraceResult.Error graceError
                            |> renderOutput parseResult
                with
                | ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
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
            |> addOption Options.branchName
            |> addOption Options.branchId

        // Create main command and aliases, if any.`
        let referenceCommand = new Command("reference", Description = "Create or delete references.")

        referenceCommand.Aliases.Add("ref")

        let promoteCommand =
            new Command("promote", Description = "Promotes a commit into the parent branch.")
            |> addOption Options.message
            |> addOption Options.referenceId
            |> addCommonOptions

        promoteCommand.Action <- new Promote()
        referenceCommand.Subcommands.Add(promoteCommand)

        let commitCommand =
            new Command("commit", Description = "Create a commit.")
            |> addOption Options.messageRequired
            |> addOption Options.referenceId
            |> addCommonOptions

        commitCommand.Action <- new Commit()
        referenceCommand.Subcommands.Add(commitCommand)

        let checkpointCommand =
            new Command("checkpoint", Description = "Create a checkpoint.")
            |> addOption Options.message
            |> addOption Options.referenceId
            |> addCommonOptions

        checkpointCommand.Action <- new Checkpoint()
        referenceCommand.Subcommands.Add(checkpointCommand)

        let saveCommand =
            new Command("save", Description = "Create a save.")
            |> addOption Options.message
            |> addOption Options.referenceId
            |> addCommonOptions

        saveCommand.Action <- new Save()
        referenceCommand.Subcommands.Add(saveCommand)

        let tagCommand =
            new Command("tag", Description = "Create a tag.")
            |> addOption Options.messageRequired
            |> addOption Options.referenceId
            |> addCommonOptions

        tagCommand.Action <- new Tag()
        referenceCommand.Subcommands.Add(tagCommand)

        let createExternalCommand =
            new Command("create-external", Description = "Create an external reference.")
            |> addOption Options.messageRequired
            |> addOption Options.referenceId
            |> addCommonOptions

        createExternalCommand.Action <- new CreateExternal()
        referenceCommand.Subcommands.Add(createExternalCommand)

        let getCommand =
            new Command("get", Description = "Gets details for the branch.")
            |> addOption Options.includeDeleted
            |> addOption Options.showEvents
            |> addCommonOptions

        getCommand.Action <- new Get()
        referenceCommand.Subcommands.Add(getCommand)

        let assignCommand =
            new Command("assign", Description = "Assign a promotion to this branch.")
            |> addOption Options.directoryVersionId
            |> addOption Options.sha256Hash
            |> addOption Options.blake3Hash
            |> addOption Options.message
            |> addOption Options.referenceId
            |> addCommonOptions

        assignCommand.Action <- new Assign()
        referenceCommand.Subcommands.Add(assignCommand)

        //let undeleteCommand = new Command("undelete", Description = "Undelete a deleted owner.") |> addCommonOptions
        //undeleteCommand.Action <- Undelete
        //branchCommand.Subcommands.Add(undeleteCommand)

        referenceCommand
