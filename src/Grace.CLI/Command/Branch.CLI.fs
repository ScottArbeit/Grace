namespace Grace.CLI.Command

open FSharpPlus
open Grace.CLI.Common
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Client.Theme
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared.Services
open Grace.Shared.Resources
open Grace.Shared.Utilities
open Grace.Shared.Validation
open Grace.Shared.Validation.Errors
open Grace.Types.Branch
open Grace.Types.DirectoryVersion
open Grace.Types.Annotation
open Grace.Types.Reference
open Grace.Types.Common
open NodaTime
open NodaTime.TimeZones
open Spectre.Console
open Spectre.Console.Json
open Spectre.Console.Rendering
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
open System.Threading
open System.Security.Cryptography
open System.Threading.Tasks
open System.Text
open System.Text.Json
open Grace.Shared.Parameters
open Grace.Shared.Client
open System.Text.RegularExpressions
open System.CommandLine.Completions

/// Groups the branch command parser, handlers, and output helpers.
module Branch =

    /// Marks a configuration write failure so branch commands can preserve their existing error result shape without stack output.
    exception private ConfigurationWriteFailure of exn

    /// Marks a selected Reference identity failure so no switch effect begins from inconsistent server responses.
    exception private ReferenceSwitchValidationFailure of string

    /// Updates configuration data while retaining the original exception for command-level projection.
    let private updateConfigurationForCommand configuration =
        try
            updateConfiguration configuration
        with ex ->
            raise (ConfigurationWriteFailure ex)

    /// Derives the retry-stable child Rebase identity owned by one caller-selected Promotion identity.
    let internal buildPromotionRebaseReferenceId (promotionReferenceId: ReferenceId) =
        let seed = $"grace.branch.promote-rebase-reference.v1|{promotionReferenceId:N}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed))
        let guidBytes = hash[0..15]
        guidBytes[6] <- (guidBytes[6] &&& 0x0Fuy) ||| 0x50uy
        guidBytes[8] <- (guidBytes[8] &&& 0x3Fuy) ||| 0x80uy
        Guid(guidBytes)

    /// Executes the common parameters command by binding ParseResult values to the SDK request and CLI output contract.
    type CommonParameters() =
        inherit ParameterBase()
        /// Stores a parsed command value for handler execution.
        member val public BranchId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public BranchName: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public OwnerId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public OwnerName: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public OrganizationId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public OrganizationName: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public RepositoryId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val public RepositoryName: string = String.Empty with get, set

    /// Defines the options parsed by the branch command handlers.
    module private Options =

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

        let branchId =
            new Option<BranchId>(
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

        let visibility =
            (new Option<String>(
                "--visibility",
                Required = false,
                Description =
                    "Visibility defaults to Private unless you create a RepositoryOwned Branch in a Public Repository. In that case, visibility defaults to Public and Grace rejects --visibility Private.",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong("Private", "Public")

        let ownership =
            (new Option<String>(
                "--ownership",
                Required = false,
                Description = "Ownership defaults to RepositoryOwned. To use ContributorOwned, the server must have contributor-owned work enabled.",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong("RepositoryOwned", "ContributorOwned")

        let parentBranchId =
            new Option<Guid>(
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

        let doNotSwitch =
            new Option<bool>(
                OptionName.DoNotSwitch,
                Required = false,
                Description = "Do not switch your current branch to the new branch after it is created. By default, the new branch becomes the current branch.",
                Arity = ArgumentArity.ZeroOrOne
            )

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

        let annotatePath =
            new Option<String>(OptionName.Path, Required = true, Description = "The repository-relative path to annotate.", Arity = ArgumentArity.ExactlyOne)

        let annotateLineRange =
            new Option<String>(
                "--line-range",
                [| "-L" |],
                Required = false,
                Description = "The inclusive 1-based line range to annotate, formatted as start,end.",
                Arity = ArgumentArity.ExactlyOne
            )

        let annotateStartLine =
            new Option<int>(
                "--start-line",
                Required = false,
                Description = "The first 1-based line to annotate. [default: 1]",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> 1)
            )

        let annotateEndLine =
            new Option<int>(
                "--end-line",
                Required = false,
                Description = "The final 1-based line to annotate. Defaults to --start-line when omitted.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> 0)
            )

        let annotateReferenceTypes =
            new Option<String>(
                "--reference-types",
                Required = false,
                Description = "Comma-separated Reference types to use for attribution, for example Commit,Promotion.",
                Arity = ArgumentArity.ExactlyOne
            )

        let annotateShow =
            (new Option<String>(
                "--show",
                Required = false,
                Description = "Human output source details to show: last-changed, introduced, or both. JSON always includes the complete DTO.",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> "last-changed")
            ))
                .AcceptOnlyFromAmong([| "last-changed"; "introduced"; "both" |])

        let annotateMaxReferences =
            new Option<int>(
                "--max-references",
                Required = false,
                Description = $"Maximum References to traverse while annotating. [default: {DefaultMaxReferences}; maximum: {MaximumMaxReferences}]",
                Arity = ArgumentArity.ExactlyOne,
                DefaultValueFactory = (fun _ -> DefaultMaxReferences)
            )

        let sha256Hash = HashOptions.sha256HashOption "The full or partial SHA-256 compatibility hash value of the version."

        let blake3Hash = HashOptions.blake3HashOption "The full or partial BLAKE3 hash value of the version."

        // System.CommandLine gives Option<bool> an implicit default of false, which defeats Required. Nullable<bool> has none.
        let enabled =
            new Option<Nullable<bool>>(
                OptionName.Enabled,
                [||],
                Required = true,
                Description = "True to enable the feature; false to disable it.",
                Arity = ArgumentArity.ZeroOrOne
            )

        let showEvents =
            new Option<bool>(OptionName.ShowEvents, [| "-e" |], Required = false, Description = "Include actor events in the result. [default: false]")

        let initialPermissions =
            new Option<ReferenceType array>(
                OptionName.InitialPermissions,
                Required = false,
                Description = "A list of reference types allowed in this branch.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> [| Commit; Checkpoint; Save; Tag; External |])
            )

        let reassignChildBranches =
            new Option<bool>(
                OptionName.ReassignChildBranches,
                [| "--reassign-child-branches" |],
                Required = false,
                Description = "Reassign child branches to a new parent when deleting a branch.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let newParentBranchId =
            new Option<String>(
                OptionName.NewParentBranchId,
                [| "--new-parent-branch-id" |],
                Required = false,
                Description = "The new parent branch's ID <Guid> for reassigning children.",
                Arity = ArgumentArity.ExactlyOne
            )

        let newParentBranchName =
            new Option<String>(
                OptionName.NewParentBranchName,
                [| "--new-parent-branch-name" |],
                Required = false,
                Description = "The name of the new parent branch for reassigning children.",
                Arity = ArgumentArity.ExactlyOne
            )

        let force =
            new Option<bool>(
                OptionName.Force,
                [| "-f"; "--force" |],
                Required = false,
                Description = "Force delete all child branches before deleting this branch.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let individual =
            new Option<bool>(
                OptionName.Individual,
                [| "--individual" |],
                Required = false,
                Description = "Force an individual promotion, bypassing any promotion group on a Hybrid branch.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> false)
            )

        let promotionMode =
            (new Option<String>(
                "--promotion-mode",
                [| "-pm" |],
                Required = true,
                Description = "The promotion mode for the branch: IndividualOnly, GroupOnly, or Hybrid.",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong(BranchPromotionMode.Names)

        let toBranchId =
            new Option<BranchId>(
                OptionName.ToBranchId,
                [| "-d" |],
                Required = false,
                Description = "The ID of the branch to switch to <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )

        let toBranchName =
            new Option<String>(
                OptionName.ToBranchName,
                [| "-c" |],
                Required = false,
                Description = "The name of the branch to switch to.",
                Arity = ArgumentArity.ExactlyOne
            )

        let forceRecompute =
            new Option<bool>(
                OptionName.ForceRecompute,
                Required = false,
                Description = "Force the re-computation of the recursive directory contents. [default: false]",
                Arity = ArgumentArity.ZeroOrOne
            )

        let directoryVersionId =
            new Option<DirectoryVersionId>(
                OptionName.DirectoryVersionId,
                [| "-v" |],
                Required = false,
                Description = "The directory version ID to assign to the promotion <Guid>.",
                Arity = ArgumentArity.ExactlyOne
            )
    //let listDirectories = new Option<bool>("--listDirectories", Required = false, Description = "Show directories when listing contents. [default: false]")
    //let listFiles = new Option<bool>("--listFiles", Required = false, Description = "Show files when listing contents. Implies --listDirectories. [default: false]")

    /// Validates must be avalid guid and adds a parser error when the command input is not acceptable.
    let mustBeAValidGuid (parseResult: ParseResult) (parameters: CommonParameters) (option: Option) (value: string) (error: BranchError) =
        let mutable guid = Guid.Empty

        if
            parseResult.GetResult(option) <> null
            && not <| String.IsNullOrEmpty(value)
            && (Guid.TryParse(value, &guid) = false || guid = Guid.Empty)
        then
            Error(GraceError.Create (getErrorMessage error) (getCorrelationId parseResult))
        else
            Ok(parseResult, parameters)

    /// Validates must be avalid grace name and adds a parser error when the command input is not acceptable.
    let mustBeAValidGraceName (parseResult: ParseResult) (parameters: CommonParameters) (option: Option) (value: string) (error: BranchError) =
        if
            parseResult.GetResult(option) <> null
            && not <| Constants.GraceNameRegex.IsMatch(value)
        then
            Error(GraceError.Create (getErrorMessage error) (getCorrelationId parseResult))
        else
            Ok(parseResult, parameters)

    /// Validates one of these options must be provided and adds a parser error when the command input is not acceptable.
    let oneOfTheseOptionsMustBeProvided (parseResult: ParseResult) (options: Option array) (error: BranchError) =
        match options |> Array.tryFind (fun opt -> not <| isNull (parseResult.GetResult(opt))) with
        | Some opt -> Ok(parseResult)
        | None -> Error(GraceError.Create (getErrorMessage error) (getCorrelationId parseResult))

    /// Adjusts parameters to account for whether Id's or Name's were specified by the user, or should be taken from default values.
    let normalizeIdsAndNames<'T when 'T :> CommonParameters> (parseResult: ParseResult) (parameters: 'T) =
        if
            parseResult.GetResult(Options.ownerId).Implicit
            && not <| isNull (parseResult.GetResult(Options.ownerName))
            && not <| parseResult.GetResult(Options.ownerName).Implicit
        then
            parameters.OwnerId <- String.Empty

        if
            parseResult.GetResult(Options.organizationId).Implicit
            && not <| isNull (parseResult.GetResult(Options.organizationName))
            && not <| parseResult.GetResult(Options.organizationName).Implicit
        then
            parameters.OrganizationId <- String.Empty

        if
            parseResult.GetResult(Options.repositoryId).Implicit
            && not <| isNull (parseResult.GetResult(Options.repositoryName))
            && not <| parseResult.GetResult(Options.repositoryName).Implicit
        then
            parameters.RepositoryId <- String.Empty

        parameters

    /// Refuses a blank message or one longer than 2048 characters. Only a command that doesn't require a message can leave it out.
    let internal CommonValidations (parseResult: ParseResult) =
        let messageOption = parseResult.CommandResult.Command.Options.FirstOrDefault(fun option -> option.Name = OptionName.Message)

        /// Builds the error result for a message this command can't accept.
        let refuse (error: BranchError) = Error(GraceError.Create (getErrorMessage error) (getCorrelationId parseResult))

        if isNull messageOption then
            Ok(parseResult)
        else
            match parseResult.GetValue<string>(OptionName.Message) with
            | null when not messageOption.Required -> Ok(parseResult)
            | message when String.IsNullOrWhiteSpace(message) -> refuse BranchError.MessageIsRequired
            | message when message.Trim().Length > 2048 -> refuse BranchError.StringIsTooLong
            | _ -> Ok(parseResult)

    /// Refuses a missing message when a command runs. Promote uses this instead of a required option, which would also
    /// make the parser refuse --schema and --examples without a message.
    let internal requireMessage (parseResult: ParseResult) =
        if isNull (parseResult.GetValue<string>(OptionName.Message)) then
            Error(GraceError.Create (getErrorMessage BranchError.MessageIsRequired) (getCorrelationId parseResult))
        else
            CommonValidations parseResult

    /// Validates branch name must not be empty and adds a parser error when the command input is not acceptable.
    let private ``BranchName must not be empty`` (parseResult: ParseResult) =
        let graceIds = getNormalizedIdsAndNames parseResult

        if
            (parseResult.CommandResult.Command.Options.Contains(Options.branchNameRequired)
             || parseResult.CommandResult.Command.Options.Contains(Options.branchName))
            && not <| String.IsNullOrEmpty(graceIds.BranchName)
        then
            Ok parseResult
        else
            Error(GraceError.Create (getErrorMessage BranchError.BranchNameIsRequired) (getCorrelationId parseResult))

    /// Coordinates value or empty behavior for this CLI command path.
    let private valueOrEmpty (value: string) = if String.IsNullOrWhiteSpace(value) then String.Empty else value

    /// Coordinates guid to string behavior for this CLI command path.
    let private guidToString (value: Guid) = if value = Guid.Empty then String.Empty else $"{value}"

    /// Coordinates fallback string behavior for this CLI command path.
    let private fallbackString hasValue supplied fallbackValue = if hasValue then supplied |> valueOrEmpty else fallbackValue |> valueOrEmpty

    /// Coordinates fallback guid string behavior for this CLI command path.
    let private fallbackGuidString hasValue supplied fallbackValue = if hasValue then supplied |> valueOrEmpty else fallbackValue |> guidToString

    /// Checks whether switch hash locator evidence is true for the parsed command input.
    let internal switchHashLocatorEvidence (sha256Hash: string) (blake3Hash: string) =
        if not <| String.IsNullOrEmpty(sha256Hash) then sha256Hash, blake3Hash
        elif not <| String.IsNullOrEmpty(blake3Hash) then String.Empty, blake3Hash
        else String.Empty, String.Empty

    /// Selects the hash-only Branch tracer only when exactly one hash and no competing selector was supplied.
    let internal classifyHashSelectedSwitch sha256Hash blake3Hash hasBranchSelector hasReferenceSelector =
        let hashCount =
            [ sha256Hash; blake3Hash ]
            |> List.filter (String.IsNullOrWhiteSpace >> not)
            |> List.length

        if hashCount = 0 then
            Ok false
        elif hashCount = 1 && not hasBranchSelector && not hasReferenceSelector then
            Ok true
        else
            Error "Branch switch accepts exactly one hash selector without a Branch or Reference selector."

    /// Names the only supported routes for a Reference-only Branch switch.
    type internal ReferenceSwitchRoute =
        | ReferenceWithoutSave
        | ReferenceWithSave

    /// Binds an exact Reference to the Branch selected before target retrieval begins.
    type internal ReferenceSwitchTarget = { ReferenceId: ReferenceId; SelectedBranchId: BranchId option }

    /// Validates one Branch selector response and captures its exact latest Reference without chasing later Branch state.
    let internal tryCreateBranchSelectorReferenceTarget ownerId organizationId repositoryId requestedBranchId requestedBranchName (selectedBranch: BranchDto) =
        let latestReference = selectedBranch.LatestReference

        if
            selectedBranch.OwnerId <> ownerId
            || selectedBranch.OrganizationId <> organizationId
            || selectedBranch.RepositoryId <> repositoryId
        then
            Error "The selected Branch does not belong to the configured repository."
        elif selectedBranch.BranchId = BranchId.Empty then
            Error "The selected Branch response has an empty Branch ID."
        elif
            requestedBranchId <> BranchId.Empty
            && selectedBranch.BranchId <> requestedBranchId
        then
            Error "The selected Branch response does not match the requested Branch ID."
        elif
            requestedBranchId = BranchId.Empty
            && (String.IsNullOrWhiteSpace requestedBranchName
                || not (String.Equals(string selectedBranch.BranchName, requestedBranchName, StringComparison.OrdinalIgnoreCase)))
        then
            Error "The selected Branch response does not match the requested Branch name."
        elif latestReference.ReferenceId = ReferenceId.Empty then
            Error "The selected Branch does not have a latest Reference."
        elif
            latestReference.OwnerId <> ownerId
            || latestReference.OrganizationId <> organizationId
            || latestReference.RepositoryId <> repositoryId
            || latestReference.BranchId <> selectedBranch.BranchId
        then
            Error "The selected Branch latest Reference does not belong to that Branch."
        elif latestReference.DirectoryId = DirectoryVersionId.Empty then
            Error "The selected Branch latest Reference has an empty target root."
        else
            Ok { ReferenceId = latestReference.ReferenceId; SelectedBranchId = Some selectedBranch.BranchId }

    /// Validates an exact Reference fetch against the configured repository and any preselected Branch identity.
    let internal tryValidateReferenceSwitchTarget ownerId organizationId repositoryId target (reference: ReferenceDto) =
        match target.SelectedBranchId with
        | None -> Ok()
        | Some selectedBranchId ->
            if reference.ReferenceId <> target.ReferenceId then
                Error "The server returned a different Reference than the exact selected Reference."
            elif
                reference.OwnerId <> ownerId
                || reference.OrganizationId <> organizationId
                || reference.RepositoryId <> repositoryId
            then
                Error "The exact selected Reference does not belong to the configured repository."
            elif reference.BranchId = BranchId.Empty || reference.BranchId <> selectedBranchId then
                Error "The exact selected Reference does not belong to the selected Branch."
            elif reference.DirectoryId = DirectoryVersionId.Empty then
                Error "The exact selected Reference has an empty target root."
            else
                Ok()

    /// Validates the fetched Branch identity used for exact Reference target preparation and publication.
    let internal tryValidateReferenceSwitchBranch ownerId organizationId repositoryId target (reference: ReferenceDto) (selectedBranch: BranchDto) =
        match target.SelectedBranchId with
        | None -> Ok()
        | Some selectedBranchId ->
            if
                selectedBranch.OwnerId <> ownerId
                || selectedBranch.OrganizationId <> organizationId
                || selectedBranch.RepositoryId <> repositoryId
                || selectedBranch.BranchId <> reference.BranchId
                || selectedBranch.BranchId <> selectedBranchId
            then
                Error "The server returned a Branch that does not match the exact selected Reference."
            else
                Ok()

    /// Requires the exact Reference root to be the first root of a nonempty resolved target graph.
    let internal tryValidateReferenceTargetGraphRoot (reference: ReferenceDto) (directoryIds: DirectoryVersionId array) =
        if directoryIds.Length = 0 then
            Error "The server returned an empty DirectoryVersion graph for the exact selected Reference."
        elif directoryIds[0] <> reference.DirectoryId then
            Error "The server returned a DirectoryVersion graph whose root does not match the exact selected Reference."
        else
            Ok()

    /// Holds the stable machine-readable result emitted by initial and resumed exact-Reference switching.
    type internal ReferenceSwitchOutput = { Outcome: string; Message: string; BranchId: BranchId; DirectoryVersionId: DirectoryVersionId }

    /// Creates the single machine-output shape for exact-Reference switch results.
    let internal referenceSwitchOutput outcome message branchId directoryVersionId =
        { Outcome = outcome; Message = message; BranchId = branchId; DirectoryVersionId = directoryVersionId }

    /// Selects the Reference-only WDU admission from the current Branch Save capability.
    let internal referenceOnlySwitchRoute saveEnabled = if saveEnabled then ReferenceWithSave else ReferenceWithoutSave

    /// If Save was disabled after selection, keep the bound Reference and use the normal no-Save workflow
    /// before reading status or preparing a Save. A Branch selector must not resolve a second latest Reference.
    let internal runSwitchAfterBranchRead
        (selection: ReferenceSwitchTarget option)
        (currentBranch: BranchDto)
        (withoutSave: ReferenceSwitchTarget -> 'T)
        (continueSwitch: unit -> 'T)
        =
        match selection with
        | Some selected when not currentBranch.SaveEnabled -> withoutSave selected
        | _ -> continueSwitch ()

    /// Persists the server-saved status, rereads its complete SQLite graph and revision, and seals the WDU admission before target preparation.
    let internal sealSavedBranchPhase
        (configuration: GraceConfiguration)
        (savedStatus: GraceStatus)
        (newDirectoryVersions: IEnumerable<LocalDirectoryVersion>)
        (differences: IEnumerable<FileSystemDifference>)
        (correlationId: CorrelationId)
        =
        task {
            try
                let! persistedRevision =
                    Grace.CLI.LocalStateDb.applyStatusIncrementalWithRevision configuration.GraceStatusFile savedStatus newDirectoryVersions differences

                let! revisionBeforeStatusRead = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile

                let! rereadStatus =
                    Grace.CLI.LocalStateDb.readCompleteStatusSnapshotReadOnly
                        configuration.GraceStatusFile
                        configuration.OwnerId
                        configuration.OrganizationId
                        configuration.RepositoryId

                let! revisionAfterStatusRead = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile

                match rereadStatus with
                | Error error -> return Error(GraceError.Create $"Save admission could not reread a complete local status graph: {error}" correlationId)
                | Ok status when
                    persistedRevision <> revisionBeforeStatusRead
                    || persistedRevision <> revisionAfterStatusRead
                    || not (WorkingDirectoryUpdate.LocalApplication.statusFingerprintMatches savedStatus status)
                    ->
                    return Error(GraceError.Create "Save admission refused because the persisted local status changed while it was being reread." correlationId)
                | Ok status ->
                    return
                        WorkingDirectoryUpdateContracts.AcceptedBranchPhase.noSave status persistedRevision configuration.BranchId
                        |> Result.mapError (fun error -> GraceError.Create error correlationId)
            with ex ->
                return Error(GraceError.Create $"Save admission failed before target preparation: {ex.Message}" correlationId)
        }

    /// Builds local status from only the DirectoryVersions the server returned for the selected version, so no entry from the previous status can remain.
    let internal selectedReferenceTargetStatus (savePredecessorStatus: GraceStatus) (selectedDirectories: IEnumerable<LocalDirectoryVersion>) =
        let selectedIndex = GraceIndex()

        for directory in selectedDirectories do
            selectedIndex.AddOrUpdate(directory.DirectoryVersionId, directory, (fun _ _ -> directory))
            |> ignore

        match
            selectedIndex.Values
            |> Seq.tryFind (fun directory -> directory.RelativePath = Constants.RootDirectoryPath)
        with
        | None -> Error "The server-selected DirectoryVersion graph does not contain a root directory."
        | Some rootDirectory ->
            Ok
                {
                    Index = selectedIndex
                    RootDirectoryId = rootDirectory.DirectoryVersionId
                    RootDirectorySha256Hash = rootDirectory.Sha256Hash
                    RootDirectoryBlake3Hash = rootDirectory.Blake3Hash
                    LastSuccessfulDirectoryVersionUpload = savePredecessorStatus.LastSuccessfulDirectoryVersionUpload
                    LastSuccessfulFileUpload = savePredecessorStatus.LastSuccessfulFileUpload
                }

    /// Builds local status from a whole-tree server response, and returns it only when it is one complete tree with matching hashes.
    let internal validatedSelectedTreeStatus (currentStatus: GraceStatus) (directoryVersionDtos: IEnumerable<DirectoryVersionDto>) =
        directoryVersionDtos
        |> Seq.map (fun dto -> confirmedLocalDirectoryVersion dto.DirectoryVersion DateTime.UtcNow)
        |> selectedReferenceTargetStatus currentStatus
        |> Result.bind (fun selectedStatus ->
            Grace.CLI.LocalStateDb.validateCompleteStatusTree selectedStatus
            |> Result.map (fun () -> selectedStatus))

    /// Projects one WDU outcome into the public outcome name, message, and process exit status shared by human and JSON output.
    let internal projectHashSwitchOutcome outcome =
        match outcome with
        | WorkingDirectoryUpdateContracts.Outcome.Updated _ -> "Updated", String.Empty, 0
        | WorkingDirectoryUpdateContracts.Outcome.Unchanged _ -> "Unchanged", String.Empty, 0
        | WorkingDirectoryUpdateContracts.Outcome.Rejected failure -> "Rejected", WorkingDirectoryUpdateContracts.Failure.reason failure, -1
        | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure -> "UpdateIncomplete", WorkingDirectoryUpdateContracts.Failure.reason failure, -1
        | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(_, failure) ->
            "FinalizationIncomplete", WorkingDirectoryUpdateContracts.Failure.reason failure, -1

    /// Checks whether file content hashes match is true for the parsed command input.
    let internal fileContentHashesMatch (left: LocalFileVersion) (right: LocalFileVersion) =
        let leftBlake3Hash = string left.Blake3Hash
        let rightBlake3Hash = string right.Blake3Hash

        left.Sha256Hash = right.Sha256Hash
        && (String.IsNullOrWhiteSpace leftBlake3Hash
            || String.IsNullOrWhiteSpace rightBlake3Hash
            || left.Blake3Hash = right.Blake3Hash)

    /// Reads sha256 hash prefix from ParseResult, local configuration, or Grace ids.
    let private getSha256HashPrefix (parseResult: ParseResult) = HashOptions.getSha256CompatibilityHashPrefix parseResult

    /// Reads blake3 hash prefix from ParseResult, local configuration, or Grace ids.
    let private getBlake3HashPrefix (parseResult: ParseResult) = HashOptions.getBlake3HashPrefix parseResult

    /// Reads an explicit retry identity or allocates one stable ReferenceId for this CLI invocation.
    let internal getOrCreateReferenceId (parseResult: ParseResult) =
        let optionResult = parseResult.GetResult(Options.referenceId)

        if isNull optionResult then
            ReferenceId.NewGuid()
        else
            let referenceId = parseResult.GetValue(Options.referenceId)
            if referenceId = ReferenceId.Empty then ReferenceId.NewGuid() else referenceId

    /// A name alone clears the implicit ID. If the caller supplied both, both must match.
    let private matchesConfiguredSelector parseResult idOption (id, name) (configuredId, configuredName) =
        (isOptionResultImplicit parseResult idOption || id = configuredId)
        && (isNull name
            || String.Equals(name, configuredName, StringComparison.OrdinalIgnoreCase))

    /// Only a Branch in the working directory's Repository can use or replace its local state.
    let private matchesConfiguredRepository parseResult (ids: GraceIds) (current: GraceConfiguration) =
        matchesConfiguredSelector parseResult OptionName.OwnerId (ids.OwnerId, ids.OwnerName) (current.OwnerId, current.OwnerName)
        && matchesConfiguredSelector
            parseResult
            OptionName.OrganizationId
            (ids.OrganizationId, ids.OrganizationName)
            (current.OrganizationId, current.OrganizationName)
        && matchesConfiguredSelector parseResult OptionName.RepositoryId (ids.RepositoryId, ids.RepositoryName) (current.RepositoryId, current.RepositoryName)

    /// Builds the branch create request from the single identity resolved for verbose output and server submission.
    let internal buildCreateParameters (parseResult: ParseResult) (graceIds: GraceIds) (parentBranchId: string) (parentBranchName: string) =
        let initialPermissions =
            match parseResult.GetValue(Options.initialPermissions) with
            | null -> Array.empty<ReferenceType>
            | permissions -> permissions

        CreateBranchParameters(
            RepositoryId = graceIds.RepositoryIdString,
            RepositoryName = graceIds.RepositoryName,
            OwnerId = graceIds.OwnerIdString,
            OwnerName = graceIds.OwnerName,
            OrganizationId = graceIds.OrganizationIdString,
            OrganizationName = graceIds.OrganizationName,
            BranchId = graceIds.BranchIdString,
            BranchName = graceIds.BranchName,
            ParentBranchId = parentBranchId,
            ParentBranchName = parentBranchName,
            ReferenceId = getOrCreateReferenceId parseResult,
            InitialPermissions = initialPermissions,
            Visibility = parseResult.GetValue(Options.visibility),
            Ownership = parseResult.GetValue(Options.ownership),
            CorrelationId = graceIds.CorrelationId
        )

    /// The saved state and server call that selecting a newly created Branch uses, so tests can supply them in memory.
    type internal CreatedBranchOperations =
        {
            SaveConfiguration: GraceConfiguration -> unit
            ReadLocalStatus: unit -> Task<GraceStatus option>
            ReadBoundary: RepositoryId -> BranchId -> Task<ReferenceMaterializationBoundaryDto option>
            ResolveBoundary: ResolveReferenceEventBoundaryParameters -> Task<GraceResult<ReferenceMaterializationBoundaryDto>>
            EstablishBoundary: GraceStatus -> ReferenceMaterializationBoundaryDto -> CancellationToken -> Task<ReferenceMaterializationBoundaryDto>
        }

    /// Selects a newly created Branch in the local configuration, then saves the remote-event boundary that Watch requires
    /// for that Branch at startup. The boundary pairs the root already on disk with a cursor from the server, so working
    /// files and local status don't change. A folder with no saved root has nothing to pair, and a Branch that already has a
    /// boundary keeps it.
    let internal selectCreatedBranch
        (operations: CreatedBranchOperations)
        (configuration: GraceConfiguration)
        (branchId: BranchId)
        (branchName: BranchName)
        (correlationId: CorrelationId)
        (cancellationToken: CancellationToken)
        : Task<Result<unit, GraceError>>
        =
        task {
            configuration.BranchId <- branchId
            configuration.BranchName <- branchName
            operations.SaveConfiguration configuration

            try
                match! operations.ReadLocalStatus() with
                | Some status when status.RootDirectoryId <> DirectoryVersionId.Empty ->
                    match! operations.ReadBoundary configuration.RepositoryId branchId with
                    | Some _ -> return Ok()
                    | None ->
                        let parameters =
                            ResolveReferenceEventBoundaryParameters(
                                OwnerId = $"{configuration.OwnerId}",
                                OwnerName = configuration.OwnerName,
                                OrganizationId = $"{configuration.OrganizationId}",
                                OrganizationName = configuration.OrganizationName,
                                RepositoryId = $"{configuration.RepositoryId}",
                                RepositoryName = configuration.RepositoryName,
                                BranchId = $"{branchId}",
                                BranchName = branchName,
                                DirectoryVersionId = status.RootDirectoryId,
                                Sha256Hash = status.RootDirectorySha256Hash,
                                Blake3Hash = status.RootDirectoryBlake3Hash,
                                CorrelationId = correlationId
                            )

                        match! operations.ResolveBoundary parameters with
                        | Error error -> return invalidOp error.Error
                        | Ok resolved ->
                            let boundary = resolved.ReturnValue

                            if
                                boundary.RepositoryId <> configuration.RepositoryId
                                || boundary.BranchId <> branchId
                            then
                                invalidOp "Grace Server returned a remote-event boundary for a different Branch."

                            let! _ = operations.EstablishBoundary status boundary cancellationToken
                            return Ok()
                | _ -> return Ok()
            with ex ->
                return
                    Error(
                        GraceError.Create
                            $"Branch {branchName} was created and selected, but its remote-event boundary could not be saved, so grace watch can't start on it yet: {ex.Message}"
                            correlationId
                    )
        }

    /// Selects a created Branch with the real configuration file, local state database, and Grace Server.
    let private createdBranchOperations =
        {
            SaveConfiguration = updateConfigurationForCommand
            ReadLocalStatus =
                fun () ->
                    task {
                        // Reading a missing database would create it, so check first.
                        if File.Exists(Current().GraceStatusFile) then
                            let! status = readGraceStatusMeta ()
                            return Some status
                        else
                            return None
                    }
            ReadBoundary = fun repositoryId branchId -> Grace.CLI.LocalStateDb.readRemoteReferenceBoundary (Current().GraceStatusFile) repositoryId branchId
            ResolveBoundary = Grace.SDK.Branch.ResolveReferenceEventBoundary
            EstablishBoundary =
                fun status boundary cancellationToken ->
                    Grace.CLI.LocalStateDb.establishRemoteReferenceBoundaryIfAbsent (Current().GraceStatusFile) status boundary cancellationToken
        }

    // Create subcommand.
    /// Executes the create command by binding ParseResult values to the SDK request and CLI output contract.
    type Create internal (getBranch: GetBranchParameters -> Task<GraceResult<BranchDto>>, createBranch: CreateBranchParameters -> Task<GraceResult<string>>) =
        inherit AsynchronousCommandLineAction()

        /// Production calls use the SDK for both operations.
        new() = Create(Branch.Get, Branch.Create)

        /// Runs the asynchronous create action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = resolveCreateGraceIds OptionName.BranchId parseResult

                    if parseResult |> verbose then
                        printParseResultWithResolvedValues parseResult (Some graceIds)

                    let validateIncomingParameters = parseResult |> CommonValidations >>= ``BranchName must not be empty``

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parentBranchId = parseResult.GetValue(Options.parentBranchId)
                        let parentBranchNameResult = parseResult.GetResult(Options.parentBranchName)
                        let parentBranchIdResult = parseResult.GetResult(Options.parentBranchId)

                        let parentBranchNameExplicit = not <| isNull parentBranchNameResult && not parentBranchNameResult.Implicit

                        let parentBranchIdExplicit = not <| isNull parentBranchIdResult && not parentBranchIdResult.Implicit

                        let parentBranchName =
                            let suppliedParentBranchName = parseResult.GetValue(Options.parentBranchName) |> valueOrEmpty

                            if
                                not parentBranchNameExplicit
                                && not parentBranchIdExplicit
                                && suppliedParentBranchName = String.Empty
                                && parentBranchId = Guid.Empty
                            then
                                Current().BranchName
                            else
                                suppliedParentBranchName

                        let! parentBranchIdString =
                            task {
                                match parentBranchId, parentBranchName with
                                | parentBranchId, parentBranchName when parentBranchId <> Guid.Empty -> return parentBranchId.ToString()
                                | parentBranchId, parentBranchName when parentBranchName <> String.Empty -> return String.Empty
                                | _ ->
                                    // No parent specified, determine based on current branch's promotion support
                                    if parseResult.GetResult(Options.branchId).Implicit then
                                        // Get the current branch (before we changed graceIds.BranchId to the new branch)
                                        let currentBranchId = Current().BranchId

                                        if currentBranchId <> Guid.Empty then
                                            // Get current branch details to check if it supports promotions
                                            let currentBranchParameters =
                                                GetBranchParameters(
                                                    OwnerId = graceIds.OwnerIdString,
                                                    OwnerName = graceIds.OwnerName,
                                                    OrganizationId = graceIds.OrganizationIdString,
                                                    OrganizationName = graceIds.OrganizationName,
                                                    RepositoryId = graceIds.RepositoryIdString,
                                                    RepositoryName = graceIds.RepositoryName,
                                                    BranchId = $"{currentBranchId}",
                                                    BranchName = String.Empty,
                                                    CorrelationId = graceIds.CorrelationId
                                                )

                                            match! getBranch currentBranchParameters with
                                            | Ok returnValue ->
                                                let currentBranch = returnValue.ReturnValue
                                                // If current branch supports promotions, use it as parent
                                                if currentBranch.PromotionEnabled then
                                                    return $"{currentBranchId}"
                                                // If current branch doesn't support promotions, use its parent (if valid)
                                                elif currentBranch.ParentBranchId <> Guid.Empty then
                                                    return $"{currentBranch.ParentBranchId}"
                                                else
                                                    // Current branch has no valid parent, let server handle the error
                                                    return String.Empty
                                            | Error _ ->
                                                // If we can't get current branch info, let server handle validation
                                                return String.Empty
                                        else
                                            return String.Empty
                                    else
                                        return String.Empty
                            }

                        let parameters = buildCreateParameters parseResult graceIds parentBranchIdString parentBranchName

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! response = createBranch parameters
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                createBranch parameters

                        match result with
                        | Ok _ when
                            not (parseResult.GetValue(Options.doNotSwitch))
                            && not (matchesConfiguredRepository parseResult graceIds (Current()))
                            ->
                            if hasOutput parseResult && not (hasSelect parseResult) then
                                AnsiConsole.WriteLine(
                                    $"Created Branch {parameters.BranchName}. This working copy did not switch because the supplied selectors do not match its configuration."
                                )

                            return result |> renderOutput parseResult
                        | Ok returnValue ->
                            if parseResult.GetValue(Options.doNotSwitch) then
                                return result |> renderOutput parseResult
                            else
                                let! selected =
                                    selectCreatedBranch
                                        createdBranchOperations
                                        (Current())
                                        (Guid.Parse($"{returnValue.Properties[nameof BranchId]}"))
                                        $"{returnValue.Properties[nameof BranchName]}"
                                        (getCorrelationId parseResult)
                                        cancellationToken

                                match selected with
                                | Ok() -> return result |> renderOutput parseResult
                                | Error error -> return GraceResult.Error error |> renderOutput parseResult
                        | Error _ -> return result |> renderOutput parseResult
                    | Error error -> return GraceResult.Error error |> renderOutput parseResult
                with
                | ConfigurationWriteFailure ex ->
                    let graceError = GraceError.Create ex.Message (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
                | ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Reads recursive size impl from ParseResult, local configuration, or Grace ids.
    let private getRecursiveSizeImpl (parseResult: ParseResult) : Tasks.Task<int> =
        if parseResult |> verbose then
            printParseResult parseResult

        let graceIds = parseResult |> getNormalizedIdsAndNames
        let validateIncomingParameters = parseResult |> CommonValidations
        let correlationId = getCorrelationId parseResult

        match validateIncomingParameters with
        | Error error -> Task.FromResult(GraceResult.Error error |> renderOutput parseResult)
        | Ok _ ->
            let referenceId =
                if isNull (parseResult.GetResult(Options.referenceId)) then
                    String.Empty
                else
                    parseResult.GetValue(Options.referenceId).ToString()

            let sha256Hash = getSha256HashPrefix parseResult

            let blake3Hash = getBlake3HashPrefix parseResult

            let sdkParameters =
                Parameters.Branch.ListContentsParameters(
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    BranchId = graceIds.BranchIdString,
                    BranchName = graceIds.BranchName,
                    Sha256Hash = sha256Hash,
                    Blake3Hash = blake3Hash,
                    ReferenceId = referenceId,
                    Pattern = String.Empty,
                    ShowDirectories = true,
                    ShowFiles = true,
                    ForceRecompute = false,
                    CorrelationId = correlationId
                )

            task {
                let! result =
                    if parseResult |> hasOutput then
                        progress
                            .Columns(progressColumns)
                            .StartAsync(fun progressContext ->
                                task {
                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                    let! response = Branch.GetRecursiveSize(sdkParameters)
                                    t0.Increment(100.0)
                                    return response
                                })
                    else
                        Branch.GetRecursiveSize(sdkParameters)

                match result with
                | Ok returnValue -> AnsiConsole.MarkupLine $"[{Colors.Highlighted}]Total file size: {returnValue.ReturnValue:N0}[/]"
                | Error error -> AnsiConsole.MarkupLine $"[{Colors.Error}]{error}[/]"

                return result |> renderOutput parseResult
            }

    /// Executes the get recursive size command by binding ParseResult values to the SDK request and CLI output contract.
    type GetRecursiveSize() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get recursive size action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    return! getRecursiveSizeImpl parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Formats list contents version hash values into the text shown in Spectre.Console tables or command output.
    let internal formatListContentsVersionHash (hashDisplayMode: HashOptions.VersionHashDisplayMode) (blake3Hash: Blake3Hash) (sha256Hash: Sha256Hash) =
        HashOptions.formatVersionHashPair hashDisplayMode blake3Hash sha256Hash

    /// Tries to map get root version hashes and returns a GraceError instead of throwing on unsupported input.
    let private tryGetRootVersionHashes (directoryVersions: IEnumerable<DirectoryVersion>) =
        directoryVersions
        |> Seq.tryFind (fun directoryVersion -> directoryVersion.RelativePath = Constants.RootDirectoryPath)
        |> Option.map (fun directoryVersion -> directoryVersion.Blake3Hash, directoryVersion.Sha256Hash)

    /// Formats print contents data for Spectre.Console output.
    let printContents (parseResult: ParseResult) (directoryVersions: IEnumerable<DirectoryVersion>) =
        let hashDisplayMode = HashOptions.bindVersionHashDisplayMode parseResult
        let directoryVersionArray = directoryVersions |> Seq.toArray

        if directoryVersionArray.Length > 0 then
            let longestRelativePath =
                getLongestRelativePath (
                    directoryVersionArray
                    |> Seq.map (fun directoryVersion -> directoryVersion.ToLocalDirectoryVersion(DateTime.UtcNow))
                )
            //logToAnsiConsole Colors.Verbose $"In printContents: getLongestRelativePath: {longestRelativePath}"
            let additionalSpaces = String.replicate (longestRelativePath - 2) " "
            let additionalImportantDashes = String.replicate (longestRelativePath + 3) "-"
            let additionalDeemphasizedDashes = String.replicate (38) "-"

            directoryVersionArray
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
                    (String.replicate (longestRelativePath - directoryVersion.RelativePath.Length) " ")
                    + $"({directoryVersion.DirectoryVersionId})"

                AnsiConsole.MarkupLine(
                    $"[{Colors.Highlighted}]{formatInstantAligned directoryVersion.CreatedAt}   {formatListContentsVersionHash hashDisplayMode directoryVersion.Blake3Hash directoryVersion.Sha256Hash}  {directoryVersion.Size, 13:N0}  /{Markup.Escape(directoryVersion.RelativePath)}[/] [{Colors.Deemphasized}] {rightAlignedDirectoryVersionId}[/]"
                )
                //if parseResult.CommandResult.Command.Options.Contains(Options.listFiles) then
                let sortedFiles = directoryVersion.Files.OrderBy(fun f -> f.RelativePath)

                for file in sortedFiles do
                    AnsiConsole.MarkupLine(
                        $"[{Colors.Verbose}]{formatInstantAligned file.CreatedAt}   {formatListContentsVersionHash hashDisplayMode file.Blake3Hash file.Sha256Hash}  {file.Size, 13:N0}  |- {Markup.Escape(file.RelativePath.Split('/').LastOrDefault())}[/]"
                    ))

    /// Routes the list contents command from parsed options through validation, the SDK call, and result rendering.
    let private listContentsImpl (parseResult: ParseResult) : Tasks.Task<int> =
        if parseResult |> verbose then
            printParseResult parseResult

        let graceIds = parseResult |> getNormalizedIdsAndNames
        let validateIncomingParameters = parseResult |> CommonValidations
        let correlationId = getCorrelationId parseResult

        match validateIncomingParameters with
        | Error error -> Task.FromResult(GraceResult.Error error |> renderOutput parseResult)
        | Ok _ ->
            let referenceId =
                if isNull (parseResult.GetResult Options.referenceId) then
                    String.Empty
                else
                    (parseResult.GetValue Options.referenceId).ToString()

            let sha256Hash = getSha256HashPrefix parseResult

            let blake3Hash = getBlake3HashPrefix parseResult

            let forceRecompute = parseResult.GetValue Options.forceRecompute

            let sdkParameters =
                ListContentsParameters(
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    BranchId = graceIds.BranchIdString,
                    BranchName = graceIds.BranchName,
                    Sha256Hash = sha256Hash,
                    Blake3Hash = blake3Hash,
                    ReferenceId = referenceId,
                    Pattern = String.Empty,
                    ShowDirectories = true,
                    ShowFiles = true,
                    ForceRecompute = forceRecompute,
                    CorrelationId = correlationId
                )

            task {
                let! result =
                    if parseResult |> hasOutput then
                        progress
                            .Columns(progressColumns)
                            .StartAsync(fun progressContext ->
                                task {
                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                    let! response = Branch.ListContents(sdkParameters)
                                    t0.Value <- 100.0
                                    return response
                                })
                    else
                        Branch.ListContents(sdkParameters)

                match result with
                | Ok returnValue ->
                    let directoryVersions =
                        returnValue.ReturnValue
                            .Select(fun directoryVersionDto -> directoryVersionDto.DirectoryVersion)
                            .OrderBy(fun dv -> dv.RelativePath)
                            .ToArray()

                    let directoryCount = directoryVersions.Length

                    let fileCount = directoryVersions.Sum(fun directoryVersion -> directoryVersion.Files.Count)

                    let totalFileSize = directoryVersions.Sum(fun directoryVersion -> directoryVersion.Files.Sum(fun f -> f.Size))

                    AnsiConsole.MarkupLine($"[{Colors.Important}]All values taken from the selected version of this branch from the server.[/]")
                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of directories: {directoryCount}.[/]")
                    AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Number of files: {fileCount}; total file size: {totalFileSize:N0}.[/]")

                    match tryGetRootVersionHashes directoryVersions with
                    | Some(rootBlake3Hash, rootSha256Hash) ->
                        let hashDisplayMode = HashOptions.bindVersionHashDisplayMode parseResult

                        AnsiConsole.MarkupLine(
                            $"[{Colors.Highlighted}]Root BLAKE3 version hash: {formatListContentsVersionHash hashDisplayMode rootBlake3Hash rootSha256Hash}[/]"
                        )
                    | None ->
                        AnsiConsole.MarkupLine($"[{Colors.Error}]Root BLAKE3 version hash: unavailable (root directory entry missing from server response).[/]")

                    if directoryCount > 0 then
                        printContents parseResult directoryVersions
                    else
                        AnsiConsole.MarkupLine($"[{Colors.Verbose}]No directory entries were returned.[/]")
                | Error _ -> ()

                return result |> renderOutput parseResult
            }

    /// Executes the list contents command by binding ParseResult values to the SDK request and CLI output contract.
    type ListContents() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous list contents action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) =
            task {
                try
                    return! listContentsImpl parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the set name command by binding ParseResult values to the SDK request and CLI output contract.
    type SetName() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous set name action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations
                    let correlationId = getCorrelationId parseResult
                    let newName = parseResult.GetValue(Options.newName)

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            Parameters.Branch.SetBranchNameParameters(
                                BranchId = graceIds.BranchIdString,
                                BranchName = graceIds.BranchName,
                                NewName = newName,
                                CorrelationId = correlationId
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! response = Branch.SetName(parameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Branch.SetName(parameters)

                        return result |> renderOutput parseResult
                    | Error error -> return GraceResult.Error error |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Validates the parsed options and builds the request for branch assign.
    let internal buildAssignParameters (parseResult: ParseResult) =
        let graceIds = parseResult |> getNormalizedIdsAndNames
        let correlationId = getCorrelationId parseResult
        let validateIncomingParameters = parseResult |> CommonValidations

        let requiredInputs =
            oneOfTheseOptionsMustBeProvided
                parseResult
                [| Options.directoryVersionId; Options.sha256Hash; Options.blake3Hash |]
                BranchError.EitherDirectoryVersionIdOrSha256HashRequired

        match validateIncomingParameters, requiredInputs with
        | Error error, _
        | _, Error error -> Error error
        | Ok _, Ok _ ->
            let directoryVersionId =
                if isNull (parseResult.GetResult(Options.directoryVersionId)) then
                    Guid.Empty
                else
                    parseResult.GetValue(Options.directoryVersionId)

            let sha256Hash = getSha256HashPrefix parseResult

            let blake3Hash = getBlake3HashPrefix parseResult

            Ok(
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
                    Message = valueOrEmpty (parseResult.GetValue(Options.message)),
                    CorrelationId = correlationId
                )
            )

    /// Sends a valid assign request and renders the result.
    let private assignImpl (parseResult: ParseResult) : Tasks.Task<int> =
        if parseResult |> verbose then
            printParseResult parseResult

        match buildAssignParameters parseResult with
        | Error error -> Task.FromResult(GraceResult.Error error |> renderOutput parseResult)
        | Ok parameters ->
            task {
                let! result =
                    if parseResult |> hasOutput then
                        progress
                            .Columns(progressColumns)
                            .StartAsync(fun progressContext ->
                                task {
                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                    let! response = Branch.Assign(parameters)
                                    t0.Increment(100.0)
                                    return response
                                })
                    else
                        Branch.Assign(parameters)

                return result |> renderOutput parseResult
            }

    /// Executes the assign command by binding ParseResult values to the SDK request and CLI output contract.
    type Assign() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous assign action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    return! assignImpl parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Cleans the message text and refuses control characters. Empty text stays empty, because CommonValidations decides
    /// whether the command can leave its message out.
    let internal validateAndCleanMessage (message: string) (correlationId: CorrelationId) : Result<string, GraceError> =

        // Helpers local to this function to keep things simple.
        /// Builds a correlated GraceError for validation failures in this command path.
        let fail msg = Error(GraceError.Create msg correlationId)

        // Regexes: created per-call for simplicity;
        // you can hoist them to module-level if you want them compiled once.
        let disallowedControlChars = Regex("[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]", RegexOptions.Compiled)
        let bidiControls = Regex("[\u202A-\u202E\u2066-\u2069]", RegexOptions.Compiled)

        // 1. Normalize newlines to '\n'
        let step1 = message.Trim().Replace("\r\n", "\n").Replace("\r", "\n")

        // 2. Trim trailing whitespace per line
        let step2 =
            let lines = step1.Split('\n')
            let trimmedLines = lines |> Array.map (fun line -> line.TrimEnd())
            String.concat "\n" trimmedLines

        // 3. Remove leading / trailing *blank* lines (whitespace-only)
        let step3 =
            let lines = step2.Split('\n')

            let mutable start = 0
            let mutable finish = lines.Length - 1

            while start <= finish && String.IsNullOrWhiteSpace lines[start] do
                start <- start + 1

            while finish >= start && String.IsNullOrWhiteSpace lines[finish] do
                finish <- finish - 1

            if start > finish then "" else String.concat "\n" lines[start..finish]

        // 4. Unicode normalization to NFC
        let cleaned = step3.Normalize(NormalizationForm.FormC)

        // 5. Actual validations

        // 5a. Disallow unwanted control characters
        if disallowedControlChars.IsMatch cleaned then
            fail "Message contains disallowed control characters."
        // 5b. Disallow bidi control characters
        elif bidiControls.IsMatch cleaned then
            fail "Message contains disallowed Unicode bidi control characters."
        else
            Ok cleaned

    /// Models create reference command values passed between the parser and branch handlers.
    type CreateReferenceCommand = CreateReferenceParameters -> Task<GraceResult<String>>

    /// Reads the remote repository root policy that ordinary version-control paths must exclude for one operation.
    let private getCurrentLibraries ownerId ownerName organizationId organizationName repositoryId repositoryName correlationId =
        task {
            let parameters =
                Grace.Shared.Parameters.Library.GetLibraryCatalogParameters(
                    OwnerId = string ownerId,
                    OwnerName = string ownerName,
                    OrganizationId = string organizationId,
                    OrganizationName = string organizationName,
                    RepositoryId = string repositoryId,
                    RepositoryName = string repositoryName,
                    CorrelationId = correlationId
                )

            match! Grace.SDK.Libraries.GetCatalog parameters with
            | Ok result -> return result.ReturnValue.Libraries
            | Error error -> return raise (InvalidOperationException($"Error retrieving Library policy: {error.Error}"))
        }

    /// Routes the create reference command from parsed options through validation, the SDK call, and result rendering.
    /// Builds the operations a save uses to recover from DirectoryVersions the server no longer has, scoped to the
    /// command's Grace ids.
    let internal saveRecoveryOperations (graceIds: GraceIds) correlationId : MissingDirectoryVersionRecoveryOperations =
        {
            SaveDirectoryVersions =
                fun directoryVersions ->
                    task {
                        let saveParameters = directoryWriteParameters graceIds correlationId
                        saveParameters.DirectoryVersions <- directoryVersions

                        match! DirectoryVersion.SaveDirectoryVersions saveParameters with
                        | Ok _ -> return Ok()
                        | Error error -> return Error error
                    }
            EnsureLocalFileContent = ensureLocalFileContentInObjectCache
            GetDirectoryVersion = fun directoryVersionId -> getDirectoryVersionForRecovery directoryVersionId correlationId
            UploadFileVersions =
                fun fileVersions ->
                    task {
                        let parameters =
                            Storage.GetUploadMetadataForFilesParameters(
                                BranchId = graceIds.BranchIdString,
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                CorrelationId = correlationId,
                                FileVersions =
                                    (fileVersions
                                     |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                                     |> Seq.toArray)
                            )

                        match! uploadFilesToObjectStorage parameters with
                        | Ok returnValue -> return Ok returnValue.ReturnValue
                        | Error error -> return Error error
                    }
            NewDirectoryVersionId = fun () -> DirectoryVersionId.NewGuid()
        }

    /// Stops a save with a GraceError rather than prose, so the error's properties, such as the missing
    /// DirectoryVersionIds, reach the renderer through the progress display.
    exception internal SaveStopped of GraceError

    /// Prefixes a failed step's error with what the save was doing, keeping its missing DirectoryVersionIds.
    let private saveStoppedError (step: string) (error: GraceError) =
        GraceError.Create $"{step}: {error.Error}" error.CorrelationId
        |> withMissingDirectoryVersionIdsFrom error

    /// Converts a failure that ended a save into the GraceError the command renders.
    let internal saveFailureError (ex: exn) correlationId =
        match ex with
        | SaveStopped error -> error
        | ex -> GraceError.Create $"{ExceptionResponse.Create ex}" correlationId

    /// Uploads a save's new DirectoryVersions, using `readSavedTree` when local references are incomplete. A previous root the
    /// server no longer has is read as the typed missing answer, so the save proceeds from local status and its own
    /// answer names what to rebuild.
    let internal uploadSaveDirectoryVersionsWith
        (recoveryOperations: MissingDirectoryVersionRecoveryOperations)
        (readSavedTree: DirectoryVersionId -> Task<Result<DirectoryVersion array, GraceError>>)
        (previousGraceStatus: GraceStatus)
        (newGraceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (uploadedFileVersions: FileVersion array)
        =
        task {
            let! savedTreeResult = resolveSaveInputs recoveryOperations previousGraceStatus readSavedTree newDirectoryVersions uploadedFileVersions

            let savedDirectoryVersions, uploadedFileVersions, serverDirectories =
                match savedTreeResult with
                | Ok resolved -> resolved
                | Error error -> raise (SaveStopped(saveStoppedError "Error retrieving saved directory versions" error))

            let directoryVersionsToSave =
                applyUploadedFileVersionsToDirectoryVersionsWithSavedDirectoryVersions
                    uploadedFileVersions
                    (withPreviousStatusDirectoryVersions previousGraceStatus savedDirectoryVersions)
                    newDirectoryVersions

            match!
                uploadDirectoryVersionsWithRecovery
                    recoveryOperations
                    (syncGraceStatusRootDirectoryHash newGraceStatus)
                    newDirectoryVersions
                    directoryVersionsToSave
                    serverDirectories
            with
            | Ok outcome -> return { outcome with GraceStatus = syncGraceStatusRootDirectoryHash outcome.GraceStatus }
            | Error error -> return raise (SaveStopped(saveStoppedError "Error uploading directory versions" error))
        }

    /// Uploads a save's new DirectoryVersions, reading the previous tree from Grace Server only when needed.
    let private uploadSaveDirectoryVersions
        (recoveryOperations: MissingDirectoryVersionRecoveryOperations)
        (previousGraceStatus: GraceStatus)
        (newGraceStatus: GraceStatus)
        (newDirectoryVersions: List<LocalDirectoryVersion>)
        (uploadedFileVersions: FileVersion array)
        correlationId
        =
        uploadSaveDirectoryVersionsWith
            recoveryOperations
            (fun rootDirectoryId -> getSavedDirectoryVersionsForRootDirectory rootDirectoryId correlationId)
            previousGraceStatus
            newGraceStatus
            newDirectoryVersions
            uploadedFileVersions

    /// Creates a save's Reference, recovering once if the server no longer has its root, and then writes the local
    /// status the Reference names.
    let private createReferenceAndApplyStatus
        (recoveryOperations: MissingDirectoryVersionRecoveryOperations)
        (createReference: LocalDirectoryVersion -> Task<GraceResult<'T>>)
        (outcome: DirectoryVersionUploadOutcome)
        (differences: List<FileSystemDifference>)
        =
        task {
            match! createReferenceWithRecovery recoveryOperations createReference outcome with
            | Ok(returnValue, finalOutcome) ->
                do! applyGraceStatusIncremental finalOutcome.GraceStatus finalOutcome.NewDirectoryVersions differences
                return Ok returnValue
            | Error error -> return Error error
        }

    /// Saves the working directory's changes and creates one Reference from them. Every output mode runs these same steps.
    /// Normal and Verbose print progress and errors about single files as they happen. The other modes print only their
    /// result, so there an error about a single file stops the save before it creates a Reference.
    let private createReferenceHandler (parseResult: ParseResult) (message: string) (command: CreateReferenceCommand) (commandType: string) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let validateIncomingParameters = parseResult |> CommonValidations
                let referenceMessage = validateAndCleanMessage message (getCorrelationId parseResult)
                let referenceId = getOrCreateReferenceId parseResult

                match (validateIncomingParameters, referenceMessage) with
                | Ok _, Ok referenceMessage ->
                    let! graceIds = getDirectoryWriteIds parseResult

                    let! libraries =
                        getCurrentLibraries
                            graceIds.OwnerIdString
                            graceIds.OwnerName
                            graceIds.OrganizationIdString
                            graceIds.OrganizationName
                            graceIds.RepositoryIdString
                            graceIds.RepositoryName
                            (getCorrelationId parseResult)

                    use _libraryPolicy = beginLibraryPolicy libraries

                    let fileErrors = ConcurrentQueue<string>()
                    use _fileErrors = if parseResult |> hasOutput then null else collectFileErrors fileErrors

                    /// Stops the save if a step gathered errors about single files.
                    let stopOnFileErrors () =
                        if not fileErrors.IsEmpty then
                            let details = String.Join(Environment.NewLine, fileErrors |> Seq.distinct)
                            raise (SaveStopped(GraceError.Create $"No {commandType} was created. {details}" (getCorrelationId parseResult)))

                    //let sha256Bytes = SHA256.HashData(Encoding.ASCII.GetBytes(rnd.NextInt64().ToString("x8")))
                    //let sha256Hash = Seq.fold (fun (sb: StringBuilder) currentByte ->
                    //    sb.Append(sprintf $"{currentByte:X2}")) (StringBuilder(sha256Bytes.Length)) sha256Bytes

                    return!
                        (progressForOutput parseResult)
                            .Columns(progressColumns)
                            .StartAsync(fun progressContext ->
                                task {
                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading Grace status file.[/]")

                                    let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Scanning working directory for changes.[/]", autoStart = false)

                                    let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating new directory verions.[/]", autoStart = false)

                                    let t3 = progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading changed files to object storage.[/]", autoStart = false)

                                    let t4 = progressContext.AddTask($"[{Color.DodgerBlue1}]Uploading new directory versions.[/]", autoStart = false)

                                    let t5 = progressContext.AddTask($"[{Color.DodgerBlue1}]Creating new {commandType}.[/]", autoStart = false)

                                    //let mutable rootDirectoryId = DirectoryId.Empty
                                    //let mutable rootDirectorySha256Hash = Sha256Hash String.Empty
                                    let rootDirectoryVersion = ref (DirectoryVersionId.Empty, Sha256Hash String.Empty, Blake3Hash String.Empty)
                                    let recoveryOperations = saveRecoveryOperations graceIds (getCorrelationId parseResult)
                                    let mutable localUploadOutcome: DirectoryVersionUploadOutcome option = None
                                    let mutable localDifferences = List<FileSystemDifference>()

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
                                        localDifferences <- differences
                                        //logToAnsiConsole Colors.Verbose $"differences: {serialize differences}"
                                        stopOnFileErrors ()

                                        let! newFileVersions = copyUpdatedFilesToObjectCache t1 previousGraceStatus differences
                                        stopOnFileErrors ()
                                        //logToAnsiConsole Colors.Verbose $"newFileVersions: {serialize newFileVersions}"
                                        t1.Value <- 100.0

                                        t2.StartTask() // Create new directory versions.

                                        let! (updatedGraceStatus, newDirectoryVersions) = getNewGraceStatusAndDirectoryVersions previousGraceStatus differences
                                        stopOnFileErrors ()

                                        newGraceStatus <- updatedGraceStatus

                                        rootDirectoryVersion.Value <-
                                            (newGraceStatus.RootDirectoryId,
                                             newGraceStatus.RootDirectorySha256Hash,
                                             newGraceStatus.Index[newGraceStatus.RootDirectoryId].Blake3Hash)

                                        t2.Value <- 100.0

                                        t3.StartTask() // Upload to object storage.

                                        let fileVersionsToUpload = getChangedFileVersionsReferencedByUpdatedDirectories differences newDirectoryVersions

                                        let mutable lastFileUploadInstant = newGraceStatus.LastSuccessfulFileUpload
                                        let mutable uploadedFileVersions = Array.empty<FileVersion>

                                        if fileVersionsToUpload.Count() > 0 then
                                            let getUploadMetadataForFilesParameters =
                                                Storage.GetUploadMetadataForFilesParameters(
                                                    BranchId = graceIds.BranchIdString,
                                                    OwnerId = graceIds.OwnerIdString,
                                                    OwnerName = graceIds.OwnerName,
                                                    OrganizationId = graceIds.OrganizationIdString,
                                                    OrganizationName = graceIds.OrganizationName,
                                                    RepositoryId = graceIds.RepositoryIdString,
                                                    RepositoryName = graceIds.RepositoryName,
                                                    CorrelationId = getCorrelationId parseResult,
                                                    FileVersions =
                                                        (fileVersionsToUpload
                                                         |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                                                         |> Seq.toArray)
                                                )

                                            match! uploadFilesToObjectStorage getUploadMetadataForFilesParameters with
                                            | Ok returnValue -> uploadedFileVersions <- returnValue.ReturnValue
                                            | Error error ->
                                                stopOnFileErrors ()
                                                raise (InvalidOperationException($"Error uploading files to object storage: {error.Error}"))

                                            lastFileUploadInstant <- getCurrentInstant ()

                                        t3.Value <- 100.0

                                        t4.StartTask() // Upload directory versions.

                                        let mutable lastDirectoryVersionUpload = newGraceStatus.LastSuccessfulDirectoryVersionUpload

                                        let mutable outcome =
                                            {
                                                GraceStatus = newGraceStatus
                                                NewDirectoryVersions = newDirectoryVersions
                                                KnownDirectoryVersions = Array.empty
                                                Recovered = false
                                            }

                                        if newDirectoryVersions.Count > 0 then
                                            let! uploadOutcome =
                                                uploadSaveDirectoryVersions
                                                    recoveryOperations
                                                    previousGraceStatus
                                                    newGraceStatus
                                                    newDirectoryVersions
                                                    uploadedFileVersions
                                                    (getCorrelationId parseResult)

                                            outcome <- uploadOutcome
                                            lastDirectoryVersionUpload <- getCurrentInstant ()

                                        t4.Value <- 100.0

                                        localUploadOutcome <-
                                            Some
                                                { outcome with
                                                    GraceStatus =
                                                        { outcome.GraceStatus with
                                                            LastSuccessfulFileUpload = lastFileUploadInstant
                                                            LastSuccessfulDirectoryVersionUpload = lastDirectoryVersionUpload
                                                        }
                                                }

                                    t5.StartTask() // Create new reference.

                                    /// Creates the Reference for one root DirectoryVersion.
                                    let createReference (rootDirectoryId, rootDirectorySha256Hash, rootDirectoryBlake3Hash) =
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
                                                Message = referenceMessage,
                                                CorrelationId = graceIds.CorrelationId
                                            )

                                        command sdkParameters

                                    let differencesForStatus = localDifferences

                                    let! result =
                                        match localUploadOutcome with
                                        | None ->
                                            task {
                                                let watchRootId, watchRootSha256Hash, watchRootBlake3Hash = rootDirectoryVersion.Value

                                                let watchRoot =
                                                    LocalDirectoryVersion.CreateWithHashes
                                                        watchRootId
                                                        graceIds.OwnerId
                                                        graceIds.OrganizationId
                                                        graceIds.RepositoryId
                                                        Constants.RootDirectoryPath
                                                        watchRootSha256Hash
                                                        watchRootBlake3Hash
                                                        (List<DirectoryVersionId>())
                                                        (List<LocalFileVersion>())
                                                        0L
                                                        DateTime.UtcNow

                                                match!
                                                    createWatchReferenceWithRecovery
                                                        recoveryOperations
                                                        readGraceStatusWithRevision
                                                        applyGraceStatusIncrementalIfRevision
                                                        (fun root -> createReference (root.DirectoryVersionId, root.Sha256Hash, root.Blake3Hash))
                                                        watchRoot
                                                with
                                                | Error error -> return Error error
                                                | Ok(returnValue, _) -> return Ok returnValue
                                            }
                                        | Some outcome ->
                                            createReferenceAndApplyStatus
                                                recoveryOperations
                                                (fun root -> createReference (root.DirectoryVersionId, root.Sha256Hash, root.Blake3Hash))
                                                outcome
                                                differencesForStatus

                                    t5.Value <- 100.0

                                    return result
                                })
                | Error error, _ -> return Error error
                | _, Error error -> return Error error
            with ex ->
                return Error(saveFailureError ex (parseResult |> getCorrelationId))
        }

    /// Validates Promote, promotes to the parent Branch and rebases the current Branch using the supplied operations.
    let internal promotionHandlerWith
        (readStatus: unit -> Task<GraceStatus>)
        (getBranch: GetBranchParameters -> Task<GraceResult<BranchDto>>)
        (getParent: GetBranchParameters -> Task<GraceResult<BranchDto>>)
        (getReferences: Parameters.Repository.GetReferencesByReferenceIdParameters -> Task<GraceResult<seq<ReferenceDto>>>)
        (promote: PromoteParameters -> Task<GraceResult<string>>)
        (rebase: RebaseParameters -> Task<GraceResult<string>>)
        (parseResult: ParseResult)
        (message: string)
        =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let validateIncomingParameters = parseResult |> CommonValidations
                let sanitizedMessage = message.Trim()
                let newPromotionReferenceId = getOrCreateReferenceId parseResult

                match validateIncomingParameters with
                | Ok _ ->
                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    return!
                        (progressForOutput parseResult)
                            .Columns(progressColumns)
                            .StartAsync(fun progressContext ->
                                task {
                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Reading Grace status file.[/]")

                                    let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]Checking if the promotion is valid.[/]", autoStart = false)

                                    let t2 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]", autoStart = false)

                                    // Read Grace status file.
                                    let! graceStatus = readStatus ()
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

                                    //logToAnsiConsole
                                    //    Colors.Verbose
                                    //    $"In promotionHandler: branchGetParameters:{Environment.NewLine}{serialize branchGetParameters}"

                                    let! branchResult = getBranch branchGetParameters

                                    match branchResult with
                                    | Ok branchReturnValue ->
                                        // If we succeeded, get the parent branch Dto. That will have its latest promotion.
                                        let! parentBranchResult = getParent branchGetParameters

                                        match parentBranchResult with
                                        | Ok parentBranchReturnValue ->
                                            // Yay, we have both Dto's.
                                            let branchDto = branchReturnValue.ReturnValue

                                            //logToAnsiConsole Colors.Verbose $"In promotionHandler: branchDto:{Environment.NewLine}{serialize branchDto}"

                                            let parentBranchDto = parentBranchReturnValue.ReturnValue

                                            let referenceIds = concreteReferenceIds [ branchDto.LatestCommit; branchDto.LatestPromotion ]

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

                                                //logToAnsiConsole
                                                //    Colors.Verbose
                                                //    $"In promotionHandler: getReferencesByReferenceIdParameters:{Environment.NewLine}{serialize getReferencesByReferenceIdParameters}"

                                                match! getReferences getReferencesByReferenceIdParameters with
                                                | Ok returnValue ->
                                                    let references = returnValue.ReturnValue

                                                    let latestPromotableReference = references.OrderByDescending(fun reference -> reference.CreatedAt).First()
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
                                                            Parameters.Branch.PromoteParameters(
                                                                BranchId = $"{parentBranchDto.BranchId}",
                                                                OwnerId = graceIds.OwnerIdString,
                                                                OwnerName = graceIds.OwnerName,
                                                                OrganizationId = graceIds.OrganizationIdString,
                                                                OrganizationName = graceIds.OrganizationName,
                                                                RepositoryId = graceIds.RepositoryIdString,
                                                                RepositoryName = graceIds.RepositoryName,
                                                                ReferenceId = newPromotionReferenceId,
                                                                DirectoryVersionId = latestPromotableReference.DirectoryId,
                                                                Sha256Hash = latestPromotableReference.Sha256Hash,
                                                                Blake3Hash = latestPromotableReference.Blake3Hash,
                                                                Message = sanitizedMessage,
                                                                SourceBranchId = branchDto.BranchId,
                                                                BasedOn = branchDto.BasedOn.ReferenceId,
                                                                CorrelationId = graceIds.CorrelationId
                                                            )

                                                        let! promotionResult = promote promotionParameters

                                                        match promotionResult with
                                                        | Ok returnValue ->
                                                            //logToAnsiConsole Colors.Verbose $"Succeeded doing promotion."

                                                            //logToAnsiConsole
                                                            //    Colors.Verbose
                                                            //    $"{serialize (returnValue.Properties.OrderBy(fun kvp -> kvp.Key))}"

                                                            let promotionReferenceId = returnValue.Properties["ReferenceId"].ToString()
                                                            //let promotionReferenceId = returnValue.Properties.Item(nameof ReferenceId) :?> string

                                                            let rebaseParameters =
                                                                Parameters.Branch.RebaseParameters(
                                                                    BranchId = $"{branchDto.BranchId}",
                                                                    RepositoryId = $"{branchDto.RepositoryId}",
                                                                    OwnerId = graceIds.OwnerIdString,
                                                                    OwnerName = graceIds.OwnerName,
                                                                    OrganizationId = graceIds.OrganizationIdString,
                                                                    OrganizationName = graceIds.OrganizationName,
                                                                    ReferenceId = buildPromotionRebaseReferenceId newPromotionReferenceId,
                                                                    BasedOn = Guid.Parse(promotionReferenceId)
                                                                )

                                                            let! rebaseResult = rebase rebaseParameters
                                                            t2.Value <- 100.0

                                                            match rebaseResult with
                                                            | Ok returnValue ->
                                                                //logToAnsiConsole Colors.Verbose $"Succeeded doing rebase."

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
                                                            (getErrorMessage BranchError.PromotionNotAvailableBecauseThereAreNoPromotableReferences)
                                                            (parseResult |> getCorrelationId)
                                                    )
                                        | Error error ->
                                            t1.Value <- 100.0
                                            return Error error
                                    | Error error ->
                                        t1.Value <- 100.0
                                        return Error error
                                })
                | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
        }

    /// Runs Promote with the current status and the Branch and Repository SDK operations.
    let private promotionHandler parseResult message =
        promotionHandlerWith
            readGraceStatusFile
            Branch.Get
            Branch.GetParentBranch
            Repository.GetReferencesByReferenceId
            Branch.Promote
            Branch.Rebase
            parseResult
            message

    /// Executes the promote command by binding ParseResult values to the SDK request and CLI output contract.
    type Promote() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous promote action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let message = parseResult.GetValue(Options.message) |> valueOrEmpty

                    let! result =
                        match requireMessage parseResult with
                        | Ok _ -> promotionHandler parseResult message
                        | Error error -> Task.FromResult(Error error)

                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the commit command by binding ParseResult values to the SDK request and CLI output contract.
    type Commit() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous commit action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let message = parseResult.GetValue(Options.messageRequired) |> valueOrEmpty

                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: CreateReferenceParameters) = task { return! Branch.Commit(parameters) }

                    let! result = createReferenceHandler parseResult message command (nameof(Commit).ToLowerInvariant())

                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the checkpoint command by binding ParseResult values to the SDK request and CLI output contract.
    type Checkpoint() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous checkpoint action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let message = parseResult.GetValue(Options.message) |> valueOrEmpty

                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: CreateReferenceParameters) = task { return! Branch.Checkpoint(parameters) }

                    let! result = createReferenceHandler parseResult message command (nameof(Checkpoint).ToLowerInvariant())

                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the save command by binding ParseResult values to the SDK request and CLI output contract.
    type Save() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous save action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let message = parseResult.GetValue(Options.message) |> valueOrEmpty

                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: CreateReferenceParameters) = task { return! Branch.Save(parameters) }

                    let! result = createReferenceHandler parseResult message command (nameof(Save).ToLowerInvariant())

                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the tag command by binding ParseResult values to the SDK request and CLI output contract.
    type Tag() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous tag action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let message = parseResult.GetValue(Options.messageRequired) |> valueOrEmpty

                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: CreateReferenceParameters) = task { return! Branch.Tag(parameters) }

                    let! result = createReferenceHandler parseResult message command (nameof(Tag).ToLowerInvariant())

                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the create external command by binding ParseResult values to the SDK request and CLI output contract.
    type CreateExternal() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous create external action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let message = parseResult.GetValue(Options.messageRequired) |> valueOrEmpty

                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: CreateReferenceParameters) = task { return! Branch.CreateExternal(parameters) }

                    let! result = createReferenceHandler parseResult message command ("External".ToLowerInvariant())

                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Models enable feature command values passed between the parser and branch handlers.
    type EnableFeatureCommand = EnableFeatureParameters -> Task<GraceResult<string>>

    /// Models branch annotate show values passed between the parser and branch handlers.
    type BranchAnnotateShow =
        | LastChanged
        | Introduced
        | Both

    /// Models branch annotate command values passed between the parser and branch handlers.
    type BranchAnnotateCommand = AnnotateParameters -> Task<GraceResult<BranchAnnotationDto>>

    /// Models branch annotate target reference resolver values passed between the parser and branch handlers.
    type BranchAnnotateTargetReferenceResolver = ReferenceId option -> CorrelationId -> Task<Result<CliCurrentStateCaptureResult, GraceError>>

    let private validReferenceTypeNames = ReferenceType.Names

    /// Tries to map parse reference type and returns a GraceError instead of throwing on unsupported input.
    let private tryParseReferenceType (value: string) =
        validReferenceTypeNames
        |> Array.tryFind (fun name -> String.Equals(name, value.Trim(), StringComparison.OrdinalIgnoreCase))
        |> Option.bind (fun canonicalName -> discriminatedUnionFromString<ReferenceType> canonicalName)

    /// Tries to map parse branch annotate reference types and returns a GraceError instead of throwing on unsupported input.
    let internal tryParseBranchAnnotateReferenceTypes correlationId (value: string) =
        if String.IsNullOrWhiteSpace(value) then
            Ok Array.empty
        else
            let tokens = value.Split(',', StringSplitOptions.None)

            let invalid =
                tokens
                |> Array.choose (fun token ->
                    if String.IsNullOrWhiteSpace(token) then
                        Some "<blank>"
                    else
                        match tryParseReferenceType token with
                        | Some _ -> None
                        | None -> Some(token.Trim()))

            if invalid.Length > 0 then
                let invalidText = String.Join(", ", invalid)
                let validText = String.Join(", ", validReferenceTypeNames)

                Error(GraceError.Create $"Unknown Reference type(s): {invalidText}. Allowed values: {validText}." correlationId)
            else
                tokens |> Array.choose tryParseReferenceType |> Array.distinct |> Ok

    /// Evaluates is windows drive rooted path against parsed options and command state.
    let private isWindowsDriveRootedPath (path: string) =
        path.Length >= 3
        && Char.IsLetter(path[0])
        && path[1] = ':'
        && (path[2] = '/' || path[2] = '\\')

    /// Normalizes Grace ids for branch annotate path by keeping explicit scope values and clearing implicit child scopes.
    let private normalizeBranchAnnotatePath correlationId (path: string) =
        let trimmed = if isNull path then String.Empty else path.Trim()

        if String.IsNullOrWhiteSpace(trimmed) then
            Error(GraceError.Create "--path is required and must be repository-relative." correlationId)
        elif
            isWindowsDriveRootedPath trimmed
            || Path.IsPathFullyQualified(trimmed)
            || trimmed.StartsWith("/", StringComparison.Ordinal)
            || trimmed.StartsWith("\\", StringComparison.Ordinal)
        then
            Error(GraceError.Create "--path must be repository-relative; absolute paths are not allowed." correlationId)
        else
            let normalized = trimmed.Replace('\\', '/')

            let hasTraversal =
                normalized.Split('/', StringSplitOptions.RemoveEmptyEntries)
                |> Array.exists (fun segment -> segment = ".." || segment = ".")

            if
                hasTraversal
                || normalized.Contains("../", StringComparison.Ordinal)
                || normalized.EndsWith("/..", StringComparison.Ordinal)
            then
                Error(GraceError.Create "--path must not contain traversal segments." correlationId)
            elif normalized.Contains(":", StringComparison.Ordinal) then
                Error(GraceError.Create "--path must not contain drive or URI separators." correlationId)
            else
                Ok(RelativePath normalized)

    /// Parses command input into typed values.
    let internal parseBranchAnnotateLineRange correlationId (lineRange: string) startLine endLine endLineWasSpecified =
        let parsedRange =
            if String.IsNullOrWhiteSpace(lineRange) then
                let effectiveEndLine = if endLine = 0 && not endLineWasSpecified then startLine else endLine

                { StartLine = startLine; EndLine = effectiveEndLine }
            else
                let parts = lineRange.Split(',', StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries)

                if parts.Length <> 2 then
                    { StartLine = 0; EndLine = -1 }
                else
                    match Int32.TryParse(parts[0]), Int32.TryParse(parts[1]) with
                    | (true, parsedStart), (true, parsedEnd) -> { StartLine = parsedStart; EndLine = parsedEnd }
                    | _ -> { StartLine = 0; EndLine = -1 }

        match validateLineRange parsedRange with
        | Ok() -> Ok parsedRange
        | Error errors ->
            let errorText = String.Join(" ", errors)
            Error(GraceError.Create $"Invalid annotation line range: {errorText}" correlationId)

    /// Parses command input into typed values.
    let private parseBranchAnnotateShow (value: string) =
        match value with
        | value when String.Equals(value, "introduced", StringComparison.OrdinalIgnoreCase) -> Introduced
        | value when String.Equals(value, "both", StringComparison.OrdinalIgnoreCase) -> Both
        | _ -> LastChanged

    /// Keep the first match for each ID, including null, just as Array.tryFind does.
    let private annotationLookup (items: 'T array) getId =
        let index = Dictionary<string voption, 'T>(items.Length)

        for item in items do
            index.TryAdd(ValueOption.ofObj (getId item), item) |> ignore

        fun id ->
            match index.TryGetValue(ValueOption.ofObj id) with
            | true, item -> Some item
            | _ -> None

    /// Visit spans in start order and share the sorted lines across overlapping ranges.
    let private iterAnnotationSpans (annotation: BranchAnnotationDto) renderSpan =
        let findRow = annotationLookup annotation.SourceRows (fun row -> row.SourceRowId)
        let findReference = annotationLookup annotation.SourceReferences (fun source -> source.SourceReferenceId)

        /// Resolve the first row before looking up its Reference, even if that link is missing.
        let trySource id =
            findRow id
            |> Option.bind (fun row -> findReference row.SourceReferenceId |> Option.map (fun source -> row, source))

        let lines = annotation.Lines |> Array.sortBy (fun line -> line.LineNumber)
        let mutable first = 0

        for span in annotation.Spans |> Array.sortBy (fun span -> span.LineRange.StartLine) do
            while first < lines.Length && lines[first].LineNumber < span.LineRange.StartLine do
                first <- first + 1

            // Only the start moves monotonically. Later spans can end before this one.
            let mutable pastEnd = first
            let mutable hasTies = false

            while pastEnd < lines.Length && lines[pastEnd].LineNumber <= span.LineRange.EndLine do
                if pastEnd > first && lines[pastEnd - 1].LineNumber = lines[pastEnd].LineNumber then
                    hasTies <- true

                pastEnd <- pastEnd + 1

            let spanLines =
                if hasTies then
                    // Array.sortBy can order ties differently when sorting a subset.
                    annotation.Lines
                    |> Array.filter (fun line ->
                        line.LineNumber >= span.LineRange.StartLine
                        && line.LineNumber <= span.LineRange.EndLine)
                    |> Array.sortBy (fun line -> line.LineNumber)
                    |> ArraySegment
                else
                    ArraySegment(lines, first, pastEnd - first)

            renderSpan span spanLines (span.SourceRowIds |> Array.choose trySource)

    /// Describe the source range and its Reference, including any available creator and message.
    let private sourceReferenceText label (source: AnnotationSourceRow * AnnotationSourceReference) =
        let sourceRow, sourceReference = source

        let createdBy = sourceReference.CreatedBy |> Option.defaultValue "unknown Reference creator"

        let referenceText =
            if String.IsNullOrWhiteSpace(sourceReference.ReferenceText) then
                String.Empty
            else
                $" - {sourceReference.ReferenceText}"

        $"{label}: {sourceReference.ReferenceType} {sourceReference.ReferenceId} lines {sourceRow.LineRange.StartLine}-{sourceRow.LineRange.EndLine}; creator {createdBy}{referenceText}"

    /// Reuse wrapped Spectre layouts when only single-cell letters or digits change.
    let private wrappedAnnotationRenderer () =
        let layouts = Dictionary<struct (RenderOptions * int * string), Segment array>()

        fun options width (text: string) (markup: unit -> IRenderable) ->
            // Keep every space and punctuation mark in place, including the delimiters around the line range.
            let shape = text |> String.map (fun c -> if Char.IsAsciiLetterOrDigit c then 'a' else c)
            let key = struct (options, width, shape)

            match layouts.TryGetValue(key) with
            | true, segments ->
                let mutable start = 0

                segments
                |> Array.map (fun segment ->
                    if segment.IsLineBreak then
                        segment
                    else
                        let value = text.AsSpan(start, segment.Text.Length)
                        start <- start + value.Length

                        if value.SequenceEqual(segment.Text.AsSpan()) then
                            segment
                        else
                            Segment(value.ToString(), segment.Style, segment.Link))
                :> seq<Segment>
            | _ ->
                let segments = (markup ()).Render(options, width) |> Seq.toArray

                let visible =
                    segments
                    |> Array.choose (fun segment -> if segment.IsLineBreak then None else Some segment.Text)

                // A layout that dropped whitespace or transformed the text cannot be used as a template.
                if String.Concat(visible) = text then
                    // Keep both attribution labels for a few alternating References without retaining every message.
                    if layouts.Count = 8 then
                        layouts.Clear()

                    layouts.Add(key, segments)

                segments

    /// Queue simple rows for Spectre and retain the original markup path for complex text and styles.
    let private annotationWriter enqueue flush (indent: string) (color: string) =
        let wrap = wrappedAnnotationRenderer ()

        let style =
            if
                String.length color = 7
                && color[0] = '#'
                && (color[1..] |> Seq.forall Char.IsAsciiHexDigit)
            then
                Some(Style.Parse(color))
            else
                None

        /// Printable ASCII has a fixed cell width. Two colons can delimit an emoji alias.
        let simple (text: string) =
            // MarkupLine must wrap a trailing space together with its newline, even if the console shrinks.
            // An empty source line still ends in the space after the line number.
            not (String.IsNullOrEmpty text)
            && not (text.EndsWith(' '))
            && not (text.AsSpan().ContainsAnyExceptInRange(' ', '~'))
            && text.IndexOf(':') = text.LastIndexOf(':')

        fun (label: string) (body: string option) ->
            /// Preserve the exact escaped markup for fallback and for Spectre's own layout pass.
            let markup () =
                let suffix =
                    match body with
                    | Some text -> $" {Markup.Escape(text)}"
                    | None -> String.Empty

                $"{indent}[{color}]{Markup.Escape(label)}[/]{suffix}"

            let suffixLength =
                match body with
                | Some text -> 1 + String.length text
                | None -> 0

            let length = indent.Length + label.Length + suffixLength
            let columns = AnsiConsole.Profile.Width
            let fits = length <= columns
            // Bound the size of cached layouts and always let markup wrap source code.
            let shortLabel = body.IsNone && length <= 2 * columns

            match style with
            | Some style when (fits || shortLabel) && simple label && Option.forall simple body ->
                /// Let Spectre measure or reflow the original markup if the available width changes.
                let fallback () = Markup(markup ()) :> IRenderable

                enqueue
                    { new IRenderable with
                        member _.Measure(options, width) = (fallback ()).Measure(options, width)

                        member _.Render(options, width) =
                            if
                                width <> columns
                                || options.Justification.GetValueOrDefault(Justify.Left) <> Justify.Left
                            then
                                (fallback ()).Render(options, width)
                            elif not fits then
                                wrap options width (indent + label) fallback
                            else
                                [|
                                    if indent.Length > 0 then
                                        Segment(indent)
                                    Segment(label, style)
                                    match body with
                                    | Some text -> Segment(" " + text)
                                    | None -> ()
                                |]
                    }
            | _ ->
                flush ()
                AnsiConsole.MarkupLine(markup ())

    /// Send bounded batches through Spectre, preserving order across markup fallbacks and annotation boundaries.
    let private renderBranchAnnotationSpans showMode annotation =
        let pending = ResizeArray<IRenderable>()

        /// Rows adds the terminating newline for each queued renderable.
        let flush () =
            if pending.Count > 0 then
                let rows = Rows(pending.ToArray())
                pending.Clear()
                AnsiConsole.Write(rows)

        /// Keep memory and the interval between writes bounded even for a single large span.
        let enqueue row =
            pending.Add(row)

            if pending.Count = 128 then
                flush ()

        let writeHeader = annotationWriter enqueue flush "" Colors.Important
        let writeSource = annotationWriter enqueue flush "  " Colors.Deemphasized
        let writeLine = annotationWriter enqueue flush "  " Colors.Highlighted

        /// Write a span with its resolved attribution and ordered source lines.
        let renderSpan (span: AnnotationSpan) (spanLines: ArraySegment<AnnotationLine>) (sourceRows: (AnnotationSourceRow * AnnotationSourceReference) array) =
            let lineHeader =
                if span.LineRange.StartLine = span.LineRange.EndLine then
                    $"Line {span.LineRange.StartLine}"
                else
                    $"Lines {span.LineRange.StartLine}-{span.LineRange.EndLine}"

            writeHeader lineHeader None

            if sourceRows.Length > 0 then
                if showMode = LastChanged || showMode = Both then
                    writeSource (sourceReferenceText "Last changed Reference" sourceRows[0]) None

                if showMode = Introduced || showMode = Both then
                    let introduced = if sourceRows.Length > 1 then sourceRows[1] else sourceRows[0]
                    writeSource (sourceReferenceText "Introduced Reference" introduced) None

            if not (String.IsNullOrWhiteSpace(span.BoundaryId)) then
                flush ()
                AnsiConsole.MarkupLine($"  [{Colors.Important}]Annotation boundary:[/] {Markup.Escape(span.BoundaryId)}")

            for line in spanLines do
                writeLine $"{line.LineNumber, 5}" (Some line.Text)

            enqueue Text.Empty

        try
            iterAnnotationSpans annotation renderSpan
        finally
            flush ()

    /// Renders branch annotation human output results only when the selected output mode includes human-readable console text.
    let internal renderBranchAnnotationHumanOutput parseResult showMode (annotation: BranchAnnotationDto) =
        if (parseResult |> hasOutput) && not (parseResult |> hasSelect) then
            AnsiConsole.MarkupLine($"[{Colors.Important}]Branch annotation for {Markup.Escape(annotation.Path)} at Reference {annotation.TargetReferenceId}[/]")

            if annotation.Spans.Length > 0 then
                renderBranchAnnotationSpans showMode annotation

            AnsiConsole.MarkupLine($"[{Colors.Important}]Returned {annotation.Spans.Length} annotation spans.[/]")

    /// Resolve a different Branch once and bind the annotation to the exact Reference returned by that lookup.
    let private latestAnnotationReference (getBranch: GetBranchParameters -> Task<GraceResult<BranchDto>>) (ids: GraceIds) =
        task {
            let parameters =
                GetBranchParameters(
                    OwnerId = ids.OwnerIdString,
                    OwnerName = ids.OwnerName,
                    OrganizationId = ids.OrganizationIdString,
                    OrganizationName = ids.OrganizationName,
                    RepositoryId = ids.RepositoryIdString,
                    RepositoryName = ids.RepositoryName,
                    BranchId = ids.BranchIdString,
                    BranchName = ids.BranchName,
                    CorrelationId = ids.CorrelationId
                )

            match! getBranch parameters with
            | Error error -> return Error error
            | Ok response ->
                let selected = response.ReturnValue

                /// A name-only selector leaves its ID empty until the lookup returns.
                let resolvedId requested resolved = if requested = Guid.Empty then resolved else requested

                let ownerId = resolvedId ids.OwnerId selected.OwnerId
                let organizationId = resolvedId ids.OrganizationId selected.OrganizationId
                let repositoryId = resolvedId ids.RepositoryId selected.RepositoryId

                match tryCreateBranchSelectorReferenceTarget ownerId organizationId repositoryId ids.BranchId ids.BranchName selected with
                | Error message -> return Error(GraceError.Create message ids.CorrelationId)
                | Ok _ when
                    not (isNull ids.BranchName)
                    && not (String.Equals(ids.BranchName, selected.BranchName, StringComparison.OrdinalIgnoreCase))
                    ->
                    return Error(GraceError.Create "The selected Branch response does not match the requested Branch name." ids.CorrelationId)
                | Ok reference ->
                    let resolved =
                        { ids with
                            OwnerId = ownerId
                            OwnerIdString = string ownerId
                            OrganizationId = organizationId
                            OrganizationIdString = string organizationId
                            RepositoryId = repositoryId
                            RepositoryIdString = string repositoryId
                            BranchId = selected.BranchId
                            BranchIdString = string selected.BranchId
                        }

                    return Ok(resolved, reference.ReferenceId)
        }

    /// Validate the request before resolving a Reference or capturing the working directory.
    let internal annotateHandlerWith
        (annotateCommand: BranchAnnotateCommand)
        (resolveTargetReference: BranchAnnotateTargetReferenceResolver)
        (getBranch: GetBranchParameters -> Task<GraceResult<BranchDto>>)
        (parseResult: ParseResult)
        =
        task {
            let correlationId = getCorrelationId parseResult
            let graceIds = parseResult |> getNormalizedIdsAndNames

            let explicitReferenceId =
                if isNull (parseResult.GetResult(Options.referenceId)) then
                    None
                else
                    let referenceId = parseResult.GetValue(Options.referenceId)
                    if referenceId = ReferenceId.Empty then None else Some referenceId

            let pathResult =
                parseResult.GetValue(Options.annotatePath)
                |> normalizeBranchAnnotatePath correlationId

            let lineRangeText =
                if isNull (parseResult.GetResult(Options.annotateLineRange)) then
                    String.Empty
                else
                    parseResult.GetValue(Options.annotateLineRange)

            let endLineResult = parseResult.GetResult(Options.annotateEndLine)

            let rangeResult =
                parseBranchAnnotateLineRange
                    correlationId
                    lineRangeText
                    (parseResult.GetValue(Options.annotateStartLine))
                    (parseResult.GetValue(Options.annotateEndLine))
                    (not (isNull endLineResult) && not endLineResult.Implicit)

            let referenceTypesText =
                if isNull (parseResult.GetResult(Options.annotateReferenceTypes)) then
                    String.Empty
                else
                    parseResult.GetValue(Options.annotateReferenceTypes)

            let referenceTypesResult = tryParseBranchAnnotateReferenceTypes correlationId referenceTypesText
            let maxReferences = parseResult.GetValue(Options.annotateMaxReferences)

            match pathResult, rangeResult, referenceTypesResult, validateMaxReferences maxReferences with
            | Error error, _, _, _ -> return Error error
            | _, Error error, _, _ -> return Error error
            | _, _, Error error, _ -> return Error error
            | _, _, _, Error errors ->
                let errorText = String.Join(" ", errors)
                return Error(GraceError.Create $"Invalid --max-references: {errorText}" correlationId)
            | Ok path, Ok lineRange, Ok referenceTypes, Ok() ->
                /// Only the configured Branch can use a Save made from the working directory.
                let usesConfiguredBranch () =
                    let current = Current()

                    matchesConfiguredRepository parseResult graceIds current
                    && matchesConfiguredSelector parseResult OptionName.BranchId (graceIds.BranchId, graceIds.BranchName) (current.BranchId, current.BranchName)

                let! selection =
                    task {
                        if explicitReferenceId.IsSome || usesConfiguredBranch () then
                            let! capture = resolveTargetReference explicitReferenceId correlationId

                            return capture |> Result.map (fun value -> graceIds, value.TargetReferenceId)
                        else
                            return! latestAnnotationReference getBranch graceIds
                    }

                match selection with
                | Error error -> return Error error
                | Ok(graceIds, referenceId) ->
                    let parameters =
                        AnnotateParameters(
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            BranchId = graceIds.BranchIdString,
                            BranchName = graceIds.BranchName,
                            TargetReferenceId = referenceId,
                            Path = path,
                            StartLine = lineRange.StartLine,
                            EndLine = lineRange.EndLine,
                            ReferenceTypes = referenceTypes,
                            MaxReferences = maxReferences,
                            IncludeLineText = true,
                            CorrelationId = correlationId
                        )

                    return! annotateCommand parameters
        }

    /// Executes the annotate command by binding ParseResult values to the SDK request and CLI output contract.
    type Annotate() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous annotate action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let! result = annotateHandlerWith Branch.Annotate resolveCliCurrentStateTargetReferenceForBranchAnnotate Branch.Get parseResult

                    let rendered = result |> renderOutput parseResult

                    match result with
                    | Ok returnValue ->
                        let showMode = parseResult.GetValue(Options.annotateShow) |> parseBranchAnnotateShow

                        renderBranchAnnotationHumanOutput parseResult showMode returnValue.ReturnValue
                    | Error _ -> ()

                    return rendered
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Routes the enable feature command from parsed options through validation, the SDK call, and result rendering.
    let private enableFeatureHandler (parseResult: ParseResult) (enabled: bool) (command: EnableFeatureCommand) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let validateIncomingParameters = parseResult |> CommonValidations

                match validateIncomingParameters with
                | Ok _ ->
                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let parameters =
                        Parameters.Branch.EnableFeatureParameters(
                            BranchId = graceIds.BranchIdString,
                            BranchName = graceIds.BranchName,
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            Enabled = enabled,
                            CorrelationId = graceIds.CorrelationId
                        )

                    let! result = command parameters

                    match result with
                    | Ok returnValue -> return Ok(GraceReturnValue.Create (returnValue.ReturnValue) graceIds.CorrelationId)
                    | Error error -> return Error error
                | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
        }

    /// Executes the enable assign command by binding ParseResult values to the SDK request and CLI output contract.
    type EnableAssign() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable assign action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnableAssign(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the enable promotion command by binding ParseResult values to the SDK request and CLI output contract.
    type EnablePromotion() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable promotion action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnablePromotion(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the enable commit command by binding ParseResult values to the SDK request and CLI output contract.
    type EnableCommit() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable commit action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnableCommit(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the enable checkpoint command by binding ParseResult values to the SDK request and CLI output contract.
    type EnableCheckpoint() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable checkpoint action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnableCheckpoint(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the enable save command by binding ParseResult values to the SDK request and CLI output contract.
    type EnableSave() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable save action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnableSave(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the enable tag command by binding ParseResult values to the SDK request and CLI output contract.
    type EnableTag() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable tag action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnableTag(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the enable external command by binding ParseResult values to the SDK request and CLI output contract.
    type EnableExternal() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable external action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnableExternal(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the enable auto rebase command by binding ParseResult values to the SDK request and CLI output contract.
    type EnableAutoRebase() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous enable auto rebase action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let enabled = parseResult.GetValue(Options.enabled).Value
                    /// Delegates parsed parameters to the SDK operation owned by this subcommand.
                    let command (parameters: EnableFeatureParameters) = task { return! Branch.EnableAutoRebase(parameters) }

                    let! result = enableFeatureHandler parseResult enabled command
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the set promotion mode command by binding ParseResult values to the SDK request and CLI output contract.
    type SetPromotionMode() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous set promotion mode action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let graceIds = parseResult |> getNormalizedIdsAndNames
                        let promotionMode = parseResult.GetValue(Options.promotionMode)

                        let parameters =
                            Parameters.Branch.SetPromotionModeParameters(
                                BranchId = graceIds.BranchIdString,
                                BranchName = graceIds.BranchName,
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                PromotionMode = promotionMode,
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                            let! response = Branch.SetPromotionMode(parameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Branch.SetPromotionMode(parameters)

                        return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    // Get subcommand
    /// Executes the get command by binding ParseResult values to the SDK request and CLI output contract.
    type Get() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    if parseResult |> verbose then
                        printParseResult parseResult

                    let showEvents = parseResult.GetValue(Options.showEvents)
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let graceIds = parseResult |> getNormalizedIdsAndNames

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
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                            let! response = Branch.Get(branchParameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Branch.Get(branchParameters)

                        match result with
                        | Ok graceReturnValue ->
                            let jsonText = JsonText(serialize graceReturnValue.ReturnValue)
                            AnsiConsole.Write(jsonText)
                            AnsiConsole.WriteLine()

                            if showEvents then
                                let eventsParameters =
                                    GetBranchVersionParameters(
                                        OwnerId = graceIds.OwnerIdString,
                                        OwnerName = graceIds.OwnerName,
                                        OrganizationId = graceIds.OrganizationIdString,
                                        OrganizationName = graceIds.OrganizationName,
                                        RepositoryId = graceIds.RepositoryIdString,
                                        RepositoryName = graceIds.RepositoryName,
                                        BranchId = graceIds.BranchIdString,
                                        BranchName = graceIds.BranchName,
                                        CorrelationId = graceIds.CorrelationId
                                    )

                                let! eventsResult =
                                    if parseResult |> hasOutput then
                                        progress
                                            .Columns(progressColumns)
                                            .StartAsync(fun progressContext ->
                                                task {
                                                    let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                                    let! response = Branch.GetEvents(eventsParameters)
                                                    t0.Increment(100.0)
                                                    return response
                                                })
                                    else
                                        Branch.GetEvents(eventsParameters)

                                match eventsResult with
                                | Ok eventsValue ->
                                    let sb = StringBuilder()

                                    for line in eventsValue.ReturnValue do
                                        sb.AppendLine($"{Markup.Escape(line)},") |> ignore
                                        AnsiConsole.MarkupLine $"[{Colors.Verbose}]{Markup.Escape(line)}[/]"

                                    if sb.Length > 0 then
                                        sb.Remove(sb.Length - 1, 1) |> ignore

                                    AnsiConsole.WriteLine()
                                    return 0
                                | Error graceError -> return renderOutput parseResult (GraceResult.Error graceError)
                            else
                                return 0
                        | Error graceError -> return renderOutput parseResult (GraceResult.Error graceError)
                    | Error graceError -> return renderOutput parseResult (GraceResult.Error graceError)
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }


    /// Models get reference query values passed between the parser and branch handlers.
    type GetReferenceQuery = GetReferencesParameters -> Task<GraceResult<ReferenceDto array>>

    /// Coordinates fetch references behavior for this CLI command path.
    let private fetchReferences
        (getBranchParameters: GetBranchParameters)
        (getReferencesParameters: GetReferencesParameters)
        (query: GetReferenceQuery)
        (graceIds: GraceIds)
        =
        task {
            let! branchResult = Branch.Get(getBranchParameters)
            let! referencesResult = query getReferencesParameters

            match (branchResult, referencesResult) with
            | (Ok branchValue, Ok referencesValue) ->
                let graceReturnValue = GraceReturnValue.Create (branchValue.ReturnValue, referencesValue.ReturnValue) graceIds.CorrelationId

                referencesValue.Properties
                |> Seq.iter (fun kvp -> graceReturnValue.Properties.Add(kvp.Key, kvp.Value))

                return Ok graceReturnValue
            | (_, Error error)
            | (Error error, _) -> return Error error
        }

    /// Reads reference handler impl from ParseResult, local configuration, or Grace ids.
    let private getReferenceHandlerImpl (parseResult: ParseResult) (maxCount: int) (query: GetReferenceQuery) =
        if parseResult |> verbose then
            printParseResult parseResult

        let validateIncomingParameters = parseResult |> CommonValidations
        let graceIds = parseResult |> getNormalizedIdsAndNames

        match validateIncomingParameters with
        | Error error -> Task.FromResult(Error error)
        | Ok _ ->
            let getBranchParameters =
                GetBranchParameters(
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    BranchId = graceIds.BranchIdString,
                    BranchName = graceIds.BranchName,
                    CorrelationId = graceIds.CorrelationId
                )

            let getReferencesParameters =
                GetReferencesParameters(
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    BranchId = graceIds.BranchIdString,
                    BranchName = graceIds.BranchName,
                    MaxCount = maxCount,
                    CorrelationId = graceIds.CorrelationId
                )

            /// Coordinates fetch behavior for this CLI command path.
            let fetch () = fetchReferences getBranchParameters getReferencesParameters query graceIds

            if parseResult |> hasOutput then
                progress
                    .Columns(progressColumns)
                    .StartAsync(fun progressContext ->
                        task {
                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                            let! response = fetch ()
                            t0.Increment(100.0)
                            return response
                        })
            else
                fetch ()

    /// Reads reference handler from ParseResult, local configuration, or Grace ids.
    let getReferenceHandler (parseResult: ParseResult) (maxCount: int) (query: GetReferenceQuery) =
        task {
            try
                return! getReferenceHandlerImpl parseResult maxCount query
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
        }

    /// Builds the Spectre table that displays branch references and their metadata.
    let internal createReferenceTable (parseResult: ParseResult) (references: ReferenceDto array) =
        let sortedResults = references |> Array.sortByDescending (fun row -> row.CreatedAt)

        let table = Table(Border = TableBorder.Rounded, ShowHeaders = true)

        table.AddColumns(
            [|
                TableColumn($"[{Colors.Important}]Type[/]")
                TableColumn($"[{Colors.Important}]Message[/]")
                TableColumn($"[{Colors.Important}]BLAKE3 version hash[/]")
                TableColumn($"[{Colors.Important}]When[/]", Alignment = Justify.Right)
                TableColumn($"[{Colors.Important}][/]")
            |]
        )
        |> ignore

        if parseResult |> verbose then
            table
                .AddColumns([| TableColumn($"[{Colors.Deemphasized}]ReferenceId[/]") |])
                .AddColumns([| TableColumn($"[{Colors.Deemphasized}]Root DirectoryVersionId[/]") |])
            |> ignore

        for row in sortedResults do
            //logToAnsiConsole Colors.Verbose $"{serialize row}"
            let hashDisplayMode = HashOptions.bindVersionHashDisplayMode parseResult

            let versionHash = HashOptions.formatVersionHashPair hashDisplayMode row.Blake3Hash row.Sha256Hash

            let localCreatedAtTime = row.CreatedAt.ToDateTimeUtc().ToLocalTime()

            let referenceTime = $"""{localCreatedAtTime.ToString("g", CultureInfo.CurrentUICulture)}"""

            if parseResult |> verbose then
                table.AddRow(
                    [|
                        $"{getDiscriminatedUnionCaseName (row.ReferenceType)}"
                        Markup.Escape($"{row.ReferenceText}")
                        versionHash
                        ago row.CreatedAt
                        $"[{Colors.Deemphasized}]{referenceTime}[/]"
                        $"[{Colors.Deemphasized}]{row.ReferenceId}[/]"
                        $"[{Colors.Deemphasized}]{row.DirectoryId}[/]"
                    |]
                )
            else
                table.AddRow(
                    [|
                        $"{getDiscriminatedUnionCaseName (row.ReferenceType)}"
                        Markup.Escape($"{row.ReferenceText}")
                        versionHash
                        ago row.CreatedAt
                        $"[{Colors.Deemphasized}]{referenceTime}[/]"
                    |]
                )
            |> ignore

        table

    /// Formats print reference table data for Spectre.Console output.
    let printReferenceTable (table: Table) (references: ReferenceDto array) branchName referenceName =
        AnsiConsole.MarkupLine($"[{Colors.Important}]{referenceName} in branch {Markup.Escape(string branchName)}:[/]")
        AnsiConsole.Write(table)
        AnsiConsole.MarkupLine($"[{Colors.Important}]Returned {references.Length} rows.[/]")

    /// Renders references output results only when the selected output mode includes human-readable console text.
    let internal renderReferencesOutput (parseResult: ParseResult) (label: string) (result: GraceResult<BranchDto * ReferenceDto array>) =
        match result with
        | Ok graceReturnValue ->
            let (branchDto, references) = graceReturnValue.ReturnValue
            let rendered = result |> renderOutput parseResult

            if parseResult |> hasOutput then
                let referenceTable = createReferenceTable parseResult references
                printReferenceTable referenceTable references branchDto.BranchName label

            rendered
        | Error _ -> result |> renderOutput parseResult

    /// Executes the get references command by binding ParseResult values to the SDK request and CLI output contract.
    type GetReferences() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get references action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let maxCount = parseResult.GetValue(Options.maxCount)
                    /// Delegates reference-query parameters to the SDK operation owned by this listing command.
                    let query (parameters: GetReferencesParameters) = Branch.GetReferences parameters

                    let! result = getReferenceHandler parseResult maxCount query
                    return renderReferencesOutput parseResult "References" result
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the get promotions command by binding ParseResult values to the SDK request and CLI output contract.
    type GetPromotions() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get promotions action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let maxCount = parseResult.GetValue(Options.maxCount)
                    /// Delegates reference-query parameters to the SDK operation owned by this listing command.
                    let query (parameters: GetReferencesParameters) = task { return! Branch.GetPromotions(parameters) }

                    let! result = getReferenceHandler parseResult maxCount query
                    return renderReferencesOutput parseResult "Promotions" result
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the get commits command by binding ParseResult values to the SDK request and CLI output contract.
    type GetCommits() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get commits action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let maxCount = parseResult.GetValue(Options.maxCount)
                    /// Delegates reference-query parameters to the SDK operation owned by this listing command.
                    let query (parameters: GetReferencesParameters) = task { return! Branch.GetCommits(parameters) }

                    let! result = getReferenceHandler parseResult maxCount query
                    return renderReferencesOutput parseResult "Commits" result
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Merges a Branch's checkpoints and commits, newest first, and returns at most maxCount of them.
    let internal newestCheckpointsAndCommits (maxCount: int) (checkpoints: ReferenceDto array) (commits: ReferenceDto array) =
        Seq.append checkpoints commits
        |> Seq.sortByDescending (fun reference -> reference.CreatedAt)
        |> Seq.truncate maxCount
        |> Seq.toArray

    /// Executes the get checkpoints command by binding ParseResult values to the SDK request and CLI output contract.
    type GetCheckpoints() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get checkpoints action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let maxCount = parseResult.GetValue(Options.maxCount)

                    /// Delegates reference-query parameters to the SDK operation owned by this listing command.
                    let query (parameters: GetReferencesParameters) =
                        task {
                            let! checkpointsResult = Branch.GetCheckpoints(parameters)

                            match checkpointsResult with
                            | Ok checkpointsValue ->
                                let! commitsResult = Branch.GetCommits(parameters)

                                match commitsResult with
                                | Ok commitsValue ->
                                    let combined = newestCheckpointsAndCommits maxCount checkpointsValue.ReturnValue commitsValue.ReturnValue

                                    return Ok(GraceReturnValue.Create combined (getCorrelationId parseResult))
                                | Error error -> return Error error
                            | Error error -> return Error error
                        }

                    let! result = getReferenceHandler parseResult maxCount query
                    return renderReferencesOutput parseResult "Checkpoints" result
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the get saves command by binding ParseResult values to the SDK request and CLI output contract.
    type GetSaves() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get saves action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let maxCount = parseResult.GetValue(Options.maxCount)
                    /// Delegates reference-query parameters to the SDK operation owned by this listing command.
                    let query (parameters: GetReferencesParameters) = task { return! Branch.GetSaves(parameters) }

                    let! result = getReferenceHandler parseResult maxCount query
                    return renderReferencesOutput parseResult "Saves" result
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the get tags command by binding ParseResult values to the SDK request and CLI output contract.
    type GetTags() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get tags action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let maxCount = parseResult.GetValue(Options.maxCount)
                    /// Delegates reference-query parameters to the SDK operation owned by this listing command.
                    let query (parameters: GetReferencesParameters) = task { return! Branch.GetTags(parameters) }

                    let! result = getReferenceHandler parseResult maxCount query
                    return renderReferencesOutput parseResult "Tags" result
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Executes the get externals command by binding ParseResult values to the SDK request and CLI output contract.
    type GetExternals() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous get externals action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let maxCount = parseResult.GetValue(Options.maxCount)
                    /// Delegates reference-query parameters to the SDK operation owned by this listing command.
                    let query (parameters: GetReferencesParameters) = task { return! Branch.GetExternals(parameters) }

                    let! result = getReferenceHandler parseResult maxCount query
                    return renderReferencesOutput parseResult "Externals" result
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)
                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Return a normal switch failure before starting the Save when the final paths collide.
    let internal prepareSwitchSave (correlationId: CorrelationId) build (status: GraceStatus) (differences: List<FileSystemDifference>) =
        match tryFindSavePathCollision status differences with
        | Some message -> Error(GraceError.Create message correlationId)
        | None -> Ok(build status differences)

    /// Render failures from either the current Branch read or the remaining switch steps.
    let internal reportSwitchError (parseResult: ParseResult) (error: GraceError) =
        if parseResult |> json then
            writeJsonErrorStdout error
        elif parseResult |> verbose then
            AnsiConsole.MarkupLine($"[{Colors.Error}]{Markup.Escape(error.ToString())}[/]")
        else
            AnsiConsole.MarkupLine($"[{Colors.Error}]{Markup.Escape(error.Error)}[/]")

        -1

    /// Executes the switch parameters command by binding ParseResult values to the SDK request and CLI output contract.
    type SwitchParameters() =
        /// Stores a parsed command value for handler execution.
        member val ToBranchId: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val ToBranchName: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val Sha256Hash: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val Blake3Hash: string = String.Empty with get, set
        /// Stores a parsed command value for handler execution.
        member val ReferenceId: string = String.Empty with get, set

    /// Selects an observable reference whose root contributed to the directory-version closure selected for branch switch.
    let internal trySelectSwitchDownloadReference (directoryIds: IEnumerable<DirectoryVersionId>) (references: ReferenceDto array) =
        match directoryIds |> Seq.tryHead with
        | None -> None
        | Some selectedRootDirectoryId ->
            references
            |> Array.tryFindBack (fun referenceDto ->
                referenceDto.ReferenceId <> ReferenceId.Empty
                && referenceDto.DirectoryId = selectedRootDirectoryId)
            |> Option.map (fun referenceDto -> referenceDto.ReferenceId)

    /// Builds the hash-selected switch download request. When a visible current-branch Reference has the selected root,
    /// its id goes in ReferenceId as the reachability proof the server requires before it issues a download URI.
    let internal buildHashSwitchDownloadUriParameters
        (graceIds: GraceIds)
        (directoryIds: IEnumerable<DirectoryVersionId>)
        (currentBranchReferences: ReferenceDto array)
        =
        Storage.GetDownloadUriParameters(
            OwnerId = graceIds.OwnerIdString,
            OwnerName = graceIds.OwnerName,
            OrganizationId = graceIds.OrganizationIdString,
            OrganizationName = graceIds.OrganizationName,
            RepositoryId = graceIds.RepositoryIdString,
            RepositoryName = graceIds.RepositoryName,
            ReferenceId =
                (trySelectSwitchDownloadReference directoryIds currentBranchReferences
                 |> Option.defaultValue ReferenceId.Empty),
            CorrelationId = graceIds.CorrelationId
        )

    /// Reads already downloaded object-cache files as exact prepared content before the WDU lease is acquired.
    type private BranchSwitchPreparedReader(files: IReadOnlyDictionary<string, string>) =
        interface WorkingDirectoryUpdateContracts.IPreparedContentReader with
            member _.FilePaths = files.Keys

            member _.OpenReadAsync(path, cancellationToken) =
                cancellationToken.ThrowIfCancellationRequested()
                Task.FromResult(File.OpenRead(files[string path]) :> Stream)

            member _.Dispose() = ()

    /// Defines the injected side-effect boundary for branch-switch Watch-clean preflight tests.
    type internal BranchSwitchWatchCleanPreflightOperations =
        {
            UpdateMarkerExists: unit -> bool
            InspectWatchStatus: unit -> Task<GraceWatchStatusInspection>
            ReadPendingJournalSummary: unit -> Task<Grace.CLI.LocalStateDb.WatchJournalPendingWorkSummary>
        }

    /// Builds the branch-switch refusal reason for an untrusted Watch IPC snapshot.
    let private branchSwitchWatchCleanPreflightRefusalReason updateMarkerExists (inspection: GraceWatchStatusInspection) =
        let modeText = inspection.EffectiveMode |> Option.map string |> Option.defaultValue "unknown"

        match updateMarkerExists, inspection.Status with
        | true, _ -> Some "the Grace update marker already exists for the current branch; another Grace-owned working-tree update may be in progress."
        | false, _ when not inspection.Exists -> Some "the Grace Watch status file is missing."
        | false, _ when inspection.ReadError.IsSome -> Some "the Grace Watch status file exists but could not be read."
        | false, None -> Some "the Grace Watch status file is unreadable."
        | false, Some _ when not inspection.WatchIsRunning -> Some "Grace Watch is not running, so its status file is out of date."
        | false, Some status when not inspection.IsFresh -> Some "the Grace Watch status heartbeat is stale."
        | false, Some status when status.IsStartupClaim -> Some "Grace Watch is still starting and has not published a usable clean snapshot."
        | false, Some status when not inspection.HasCurrentRepositoryIdentity ->
            let hasLegacyNonAuthoritativeIdentity =
                String.IsNullOrWhiteSpace(status.RootDirectory)
                || (status.RepositoryId = RepositoryId.Empty
                    && String.IsNullOrWhiteSpace(string status.RepositoryName))
                || (status.BranchId = BranchId.Empty
                    && String.IsNullOrWhiteSpace(string status.BranchName))

            if hasLegacyNonAuthoritativeIdentity then
                Some "the Grace Watch status uses legacy non-authoritative identity and cannot prove the current repository root, repository ID, and branch ID."
            else
                Some
                    "the Grace Watch status does not match the current repository root, repository ID, or branch ID; persisted IDs are authoritative, and names are only a legacy fallback when IDs are empty."
        | false, Some _ when inspection.EffectiveMode <> Some GraceWatchRuntimeMode.HealthyIncremental ->
            Some $"Grace Watch mode is {modeText}; branch switch requires healthy/current incremental mode with no scan or apply confidence loss."
        | false, Some status when status.Mode <> GraceWatchRuntimeMode.HealthyIncremental ->
            Some "the Grace Watch status is resynchronizing because it lacks trusted root or directory index data."
        | false, Some status when not status.IsWorkingTreeClean -> Some "Grace Watch reports a dirty working tree."
        | false, Some status when status.HasPendingWatchWork -> Some "Grace Watch reports pending local observations or pending status apply work."
        | false, Some _ when not inspection.IsFromCurrentWatchAndConfiguration ->
            Some
                "the Grace Watch status does not match the saved Grace configuration. Wait a few seconds and try again. If this continues, run `grace connect` again to save the configuration."
        | false, Some _ when not inspection.IsUsable ->
            let flags =
                if isNull inspection.SafetyFlags || inspection.SafetyFlags.Length = 0 then
                    "none"
                else
                    String.Join(", ", inspection.SafetyFlags)

            Some $"Grace Watch status did not prove a clean current branch. Safety flags: {flags}."
        | false, Some _ -> None

    /// Validates the branch-switch Watch-clean preflight contract without creating the update marker.
    let internal validateBranchSwitchWatchCleanPreflight updateMarkerExists inspection =
        match branchSwitchWatchCleanPreflightRefusalReason updateMarkerExists inspection with
        | Some reason -> Error reason
        | None -> Ok()

    /// Refuses branch switch mutation when durable Watch journal evidence cannot prove no unapplied rows exist.
    let private validateBranchSwitchDurablePendingWorkSummary (operations: BranchSwitchWatchCleanPreflightOperations) correlationId boundaryDescription =
        task {
            try
                let! pendingJournalSummary = operations.ReadPendingJournalSummary()

                if pendingJournalSummary.HasPendingRows then
                    return
                        Error(
                            GraceError.Create
                                $"Branch switch refused before mutation: Grace Watch has {pendingJournalSummary.PendingRowCount} unresolved durable journal rows that have not reached the applied boundary{boundaryDescription}."
                                correlationId
                        )
                else
                    return Ok()
            with ex ->
                return
                    Error(
                        GraceError.Create
                            $"Branch switch refused before mutation: Grace Watch durable journal pending-work evidence could not be inspected{boundaryDescription}: {ex.Message}"
                            correlationId
                    )
        }

    /// Runs the branch-switch Watch-clean preflight while permitting only the marker written by this invocation.
    let private runBranchSwitchWatchCleanPreflightWithOwnedMarker
        (operations: BranchSwitchWatchCleanPreflightOperations)
        correlationId
        (ownedMarker: (unit -> bool) option)
        (durablePendingWorkBoundary: string)
        =
        task {
            if
                operations.UpdateMarkerExists()
                && (ownedMarker
                    |> Option.map (fun ownsMarker -> ownsMarker ())
                    |> Option.defaultValue false
                    |> not)
            then
                return
                    Error(
                        GraceError.Create
                            "Branch switch refused before mutation: the Grace update marker already exists for the current branch; another Grace-owned working-tree update may be in progress."
                            correlationId
                    )
            else
                let! inspection = operations.InspectWatchStatus()

                match validateBranchSwitchWatchCleanPreflight false inspection with
                | Error reason -> return Error(GraceError.Create $"Branch switch refused before mutation: {reason}" correlationId)
                | Ok() -> return! validateBranchSwitchDurablePendingWorkSummary operations correlationId durablePendingWorkBoundary
        }

    /// Runs the branch-switch Watch-clean preflight without suppressing later filesystem observations.
    let internal runBranchSwitchWatchCleanPreflight (operations: BranchSwitchWatchCleanPreflightOperations) correlationId =
        runBranchSwitchWatchCleanPreflightWithOwnedMarker operations correlationId None ""

    /// Reruns the complete branch-switch Watch-clean preflight after this invocation created its update marker.
    let private runBranchSwitchWatchCleanPreflightAfterOwnedMarker
        (operations: BranchSwitchWatchCleanPreflightOperations)
        correlationId
        (updateMarkerFileName: string)
        (markerText: string)
        =
        runBranchSwitchWatchCleanPreflightWithOwnedMarker
            operations
            correlationId
            (Some(fun () ->
                try
                    File.Exists(updateMarkerFileName)
                    && String.Equals(File.ReadAllText(updateMarkerFileName), markerText, StringComparison.Ordinal)
                with _ ->
                    false))
            " after update marker creation"

    /// Writes branch-switch marker content through an injectable writer so failure cleanup can be tested deterministically.
    let internal createBranchSwitchUpdateMarkerWithWriter
        (writeMarkerText: StreamWriter -> string -> Task)
        (updateMarkerFileName: string)
        (markerText: string)
        =
        task {
            Directory.CreateDirectory(Path.GetDirectoryName(updateMarkerFileName)) |> ignore

            let mutable markerCreatedByThisInvocation = false

            try
                use fileStream = new FileStream(updateMarkerFileName, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                markerCreatedByThisInvocation <- true
                use writer = new StreamWriter(fileStream, Encoding.UTF8)
                do! writeMarkerText writer markerText
            with ex ->
                if markerCreatedByThisInvocation then
                    try
                        if File.Exists(updateMarkerFileName) then
                            File.Delete(updateMarkerFileName)
                    with
                    | :? IOException -> ()
                    | :? UnauthorizedAccessException -> ()

                return raise ex
        }

    /// Creates the Grace update marker used to keep Watch from observing branch-switch working-tree writes.
    let private createBranchSwitchUpdateMarker (updateMarkerFileName: string) (markerText: string) =
        let completedFileName = updateMarkerFileName + ".completed"

        if File.Exists(completedFileName) then
            try
                File.Delete(completedFileName)
            with
            | :? IOException -> ()
            | :? UnauthorizedAccessException -> ()

        createBranchSwitchUpdateMarkerWithWriter
            (fun writer markerText ->
                task {
                    do! writer.WriteAsync(markerText)
                    do! writer.FlushAsync()
                })
            updateMarkerFileName
            markerText

    /// Records the update marker completion instant before marker removal so Watch can classify delayed callbacks.
    let private writeBranchSwitchUpdateMarkerCompleted (updateMarkerFileName: string) =
        try
            let completedFileName = updateMarkerFileName + ".completed"

            Directory.CreateDirectory(Path.GetDirectoryName(completedFileName)) |> ignore

            File.WriteAllText(completedFileName, serializeGraceUpdateMarkerCompletion GraceUpdateMarkerPurpose.BranchTransition DateTime.UtcNow)
        with
        | :? IOException -> ()
        | :? UnauthorizedAccessException -> ()

    /// Removes only the branch-switch marker content written by this command invocation.
    let internal deleteBranchSwitchUpdateMarkerIfOwned (updateMarkerFileName: string) (markerText: string) =
        try
            if
                File.Exists(updateMarkerFileName)
                && String.Equals(File.ReadAllText(updateMarkerFileName), markerText, StringComparison.Ordinal)
            then
                File.Delete(updateMarkerFileName)
        with
        | :? IOException -> ()
        | :? UnauthorizedAccessException -> ()

    /// Gets the repository/worktree-scoped branch-switch workflow lease path without using mutable branch identity.
    let internal branchSwitchWorkflowLeaseFileName (updateMarkerFileName: string) =
        let branchDirectory = DirectoryInfo(Path.GetDirectoryName(updateMarkerFileName))
        let repositoryRootScopeDirectory = branchDirectory.Parent.Parent

        Path.Combine(repositoryRootScopeDirectory.FullName, "branch-switch-workflow.lease")

    /// Creates the branch-switch workflow lease through an injectable writer for deterministic race tests.
    let internal createBranchSwitchWorkflowLeaseWithWriter (writeLeaseText: StreamWriter -> string -> Task) (switchLeaseFileName: string) (leaseText: string) =
        createBranchSwitchUpdateMarkerWithWriter writeLeaseText switchLeaseFileName leaseText

    /// Removes only the branch-switch workflow lease content written by this command invocation.
    let internal deleteBranchSwitchWorkflowLeaseIfOwned (switchLeaseFileName: string) (leaseText: string) =
        deleteBranchSwitchUpdateMarkerIfOwned switchLeaseFileName leaseText

    /// Runs a branch-switch workflow under its precompute lease before state is computed.
    let internal runBranchSwitchWorkflowWithLease
        (operations: BranchSwitchWatchCleanPreflightOperations)
        correlationId
        (switchLeaseFileName: string)
        (leaseText: string)
        (workflow: unit -> Task<'T>)
        =
        task {
            let mutable leaseCreatedByThisInvocation = false

            let! leaseResult =
                task {
                    try
                        do!
                            createBranchSwitchWorkflowLeaseWithWriter
                                (fun writer leaseText ->
                                    task {
                                        do! writer.WriteAsync(leaseText)
                                        do! writer.FlushAsync()
                                    })
                                switchLeaseFileName
                                leaseText

                        leaseCreatedByThisInvocation <- true
                        return Ok()
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException ->
                        return
                            Error(
                                GraceError.Create
                                    "Branch switch refused before state precomputation: another `grace switch` workflow is already in progress for the current branch."
                                    correlationId
                            )
                }

            match leaseResult with
            | Error error -> return Error error
            | Ok() ->
                try
                    match! runBranchSwitchWatchCleanPreflight operations correlationId with
                    | Error error -> return Error error
                    | Ok() ->
                        match! runBranchSwitchWatchCleanPreflight operations correlationId with
                        | Error error -> return Error error
                        | Ok() ->
                            let! workflowResult = workflow ()
                            return Ok workflowResult
                finally
                    if leaseCreatedByThisInvocation then
                        deleteBranchSwitchWorkflowLeaseIfOwned switchLeaseFileName leaseText
        }

    /// Applies branch switch local state in the order that keeps branch identity ahead of cache refresh failures.
    let internal applyBranchSwitchLocalState (writeStatus: unit -> Task) (updateBranchIdentity: unit -> unit) (refreshObjectCache: unit -> Task) =
        task {
            do! writeStatus ()
            updateBranchIdentity ()
            do! refreshObjectCache ()
        }

    /// Runs branch-switch working-tree mutation after a mutation-boundary Watch-clean preflight creates the marker.
    let internal runBranchSwitchWorkingTreeUpdateWithMarker
        (operations: BranchSwitchWatchCleanPreflightOperations)
        correlationId
        (updateMarkerFileName: string)
        (markerText: string)
        (operation: unit -> Task<'T>)
        =
        task {
            let mutable markerCreatedByThisInvocation = false

            match! runBranchSwitchWatchCleanPreflight operations correlationId with
            | Error error -> return Error error
            | Ok() ->
                let! markerResult =
                    task {
                        try
                            do! createBranchSwitchUpdateMarker updateMarkerFileName markerText
                            markerCreatedByThisInvocation <- true
                            return Ok()
                        with :? IOException ->
                            return
                                Error(
                                    GraceError.Create
                                        "Branch switch refused before mutation: the Grace update marker appeared while preflight was running; another Grace-owned working-tree update may be in progress."
                                        correlationId
                                )
                    }

                match markerResult with
                | Error error -> return Error error
                | Ok() ->
                    try
                        match! runBranchSwitchWatchCleanPreflightAfterOwnedMarker operations correlationId updateMarkerFileName markerText with
                        | Error error -> return Error error
                        | Ok() ->
                            let! result = operation ()
                            writeBranchSwitchUpdateMarkerCompleted updateMarkerFileName
                            return Ok result
                    finally
                        if markerCreatedByThisInvocation then
                            deleteBranchSwitchUpdateMarkerIfOwned updateMarkerFileName markerText
        }

    /// Defines the action-boundary operations used to exercise built Reference-only switch routing without a server.
    type internal SwitchTestOperations =
        {
            ResumePending: CancellationToken -> Task<WorkingDirectoryUpdateContracts.Outcome option>
            ResolveReferenceRoute: GetBranchParameters -> Task<Result<ReferenceSwitchRoute option, GraceError>>
            ResolveBranchSelector: GetBranchParameters -> Task<Result<ReferenceSwitchTarget, GraceError>>
            RunReferenceWithoutSave: ReferenceSwitchTarget -> ParseResult -> CancellationToken -> Task<int>
            RunReferenceWithSave: ReferenceSwitchTarget -> ParseResult -> CancellationToken -> Task<int>
            RunLegacy: ParseResult -> CancellationToken -> Task<int>
        }

    /// Executes the switch command by binding ParseResult values to the SDK request and CLI output contract.
    type Switch private (testOperations: SwitchTestOperations option) =
        inherit AsynchronousCommandLineAction()

        /// Runs the Product V1 hash-selected DirectoryVersion tracer without entering legacy Branch/Reference switch behavior.
        let hashSelectedDirectoryVersionHandler (parseResult: ParseResult) (cancellationToken: CancellationToken) =
            task {
                try
                    let configuration = Current()
                    let graceIds = getNormalizedIdsAndNames parseResult
                    let sha256Hash = getSha256HashPrefix parseResult
                    let blake3Hash = getBlake3HashPrefix parseResult

                    let getBranchParameters =
                        GetBranchParameters(
                            OwnerId = $"{configuration.OwnerId}",
                            OrganizationId = $"{configuration.OrganizationId}",
                            RepositoryId = $"{configuration.RepositoryId}",
                            BranchId = $"{configuration.BranchId}",
                            CorrelationId = getCorrelationId parseResult
                        )

                    match! Branch.Get getBranchParameters with
                    | Error error -> return renderOutput parseResult (GraceResult.Error error)
                    | Ok branchResult ->
                        let currentBranch = branchResult.ReturnValue
                        let! currentStatus = readGraceStatusFile ()
                        let! acceptedRevision = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile
                        let locatorSha256, locatorBlake3 = switchHashLocatorEvidence sha256Hash blake3Hash

                        let versionParameters =
                            GetBranchVersionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                BranchId = $"{currentBranch.BranchId}",
                                Sha256Hash = locatorSha256,
                                Blake3Hash = locatorBlake3,
                                CorrelationId = graceIds.CorrelationId
                            )

                        match! Branch.GetVersion versionParameters with
                        | Error error -> return renderOutput parseResult (GraceResult.Error error)
                        | Ok versionResult ->
                            let directoryIds = versionResult.ReturnValue |> Seq.distinct |> Seq.toArray

                            // The recursive read checks access once, at the root. It answers 200 even when it leaves out a directory it
                            // could not read, so the checks below are what prove the tree is complete.
                            let getDirectoriesParameters =
                                Parameters.DirectoryVersion.GetParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OwnerName = graceIds.OwnerName,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    OrganizationName = graceIds.OrganizationName,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    RepositoryName = graceIds.RepositoryName,
                                    DirectoryVersionId = $"{directoryIds[0]}",
                                    CorrelationId = graceIds.CorrelationId
                                )

                            match! DirectoryVersion.GetDirectoryVersionsRecursive getDirectoriesParameters with
                            | Error error -> return renderOutput parseResult (GraceResult.Error error)
                            | Ok directoryResult ->
                                let directoryDtos = directoryResult.ReturnValue |> Seq.toArray

                                let returnedIds =
                                    directoryDtos
                                    |> Seq.map (fun dto -> dto.DirectoryVersion.DirectoryVersionId)
                                    |> HashSet

                                if directoryIds |> Array.exists (returnedIds.Contains >> not) then
                                    let error =
                                        GraceError.Create
                                            "The server did not return the complete selected DirectoryVersion graph."
                                            (getCorrelationId parseResult)

                                    return renderOutput parseResult (GraceResult.Error error)
                                else
                                    match validatedSelectedTreeStatus currentStatus directoryDtos with
                                    | Error validationError ->
                                        let error =
                                            GraceError.Create
                                                $"The selected DirectoryVersion graph is incomplete: {validationError}"
                                                (getCorrelationId parseResult)

                                        return renderOutput parseResult (GraceResult.Error error)
                                    | Ok targetStatus ->
                                        let targetDirectories = targetStatus.Index.Values |> Seq.toArray

                                        let getReferencesParameters =
                                            GetReferencesParameters(
                                                OwnerId = graceIds.OwnerIdString,
                                                OwnerName = graceIds.OwnerName,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                OrganizationName = graceIds.OrganizationName,
                                                RepositoryId = graceIds.RepositoryIdString,
                                                RepositoryName = graceIds.RepositoryName,
                                                BranchId = $"{currentBranch.BranchId}",
                                                MaxCount = Int32.MaxValue,
                                                CorrelationId = graceIds.CorrelationId
                                            )

                                        let! currentBranchReferences =
                                            task {
                                                match! Branch.GetReferences getReferencesParameters with
                                                | Ok referencesReturnValue -> return Ok referencesReturnValue.ReturnValue
                                                | Error error -> return Error error
                                            }

                                        match currentBranchReferences with
                                        | Error error -> return renderOutput parseResult (GraceResult.Error error)
                                        | Ok currentBranchReferences ->
                                            let getDownloadUriParameters = buildHashSwitchDownloadUriParameters graceIds directoryIds currentBranchReferences

                                            let targetFiles =
                                                targetDirectories
                                                |> Seq.collect (fun directory -> directory.Files)
                                                |> Seq.toArray

                                            match!
                                                downloadFileVersionsFromObjectStorage
                                                    getDownloadUriParameters
                                                    (targetFiles |> Seq.map (fun file -> file.ToFileVersion))
                                                    (getCorrelationId parseResult)
                                            with
                                            | Error error ->
                                                return renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                                            | Ok _ ->
                                                let manifestEntries =
                                                    seq {
                                                        for directory in targetDirectories do
                                                            if directory.RelativePath <> Constants.RootDirectoryPath then
                                                                yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory directory.RelativePath

                                                            for file in directory.Files do
                                                                yield
                                                                    WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(
                                                                        file.RelativePath,
                                                                        file.Sha256Hash,
                                                                        file.Blake3Hash
                                                                    )
                                                    }

                                                match WorkingDirectoryUpdateContracts.PreparedManifest.create manifestEntries with
                                                | Error error ->
                                                    return renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                                                | Ok manifest ->
                                                    let preparedFiles = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

                                                    for file in targetFiles do
                                                        preparedFiles[string file.RelativePath] <-
                                                            Path.Combine(
                                                                configuration.ObjectDirectory,
                                                                string file.RelativePath,
                                                                getLocalObjectCacheFileName file.RelativePath file.Sha256Hash file.Blake3Hash
                                                            )

                                                    let reader = new BranchSwitchPreparedReader(preparedFiles)

                                                    match! WorkingDirectoryUpdateContracts.PreparedContent.create manifest reader cancellationToken with
                                                    | Error error ->
                                                        return
                                                            renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                                                    | Ok preparedContent ->
                                                        let target =
                                                            WorkingDirectoryUpdateContracts.Target.create
                                                                configuration.RepositoryId
                                                                configuration.BranchId
                                                                targetStatus.RootDirectoryId
                                                                targetStatus.RootDirectorySha256Hash
                                                                targetStatus.RootDirectoryBlake3Hash
                                                            |> Result.defaultWith invalidOp

                                                        let operation =
                                                            WorkingDirectoryUpdateContracts.Operation.branchSwitchWithSelection
                                                                configuration.BranchId
                                                                WorkingDirectoryUpdateContracts.BranchSelection.DirectoryVersion
                                                                target
                                                            |> Result.defaultWith invalidOp

                                                        let request =
                                                            WorkingDirectoryUpdateContracts.Request.create
                                                                target
                                                                operation
                                                                preparedContent
                                                                (getCorrelationId parseResult)
                                                            |> Result.defaultWith invalidOp

                                                        let! outcome =
                                                            WorkingDirectoryUpdate.BranchDirectoryVersion.runAtRevision
                                                                request
                                                                currentStatus
                                                                targetStatus
                                                                targetDirectories
                                                                manifest
                                                                configuration.RootDirectory
                                                                configuration.GraceStatusFile
                                                                acceptedRevision
                                                                cancellationToken
                                                                WorkingDirectoryUpdate.BranchDirectoryVersion.none

                                                        let outcomeName, message, exitCode = projectHashSwitchOutcome outcome

                                                        let output =
                                                            {|
                                                                Outcome = outcomeName
                                                                Message = message
                                                                BranchId = configuration.BranchId
                                                                DirectoryVersionId = targetStatus.RootDirectoryId
                                                                Sha256Hash = targetStatus.RootDirectorySha256Hash
                                                                Blake3Hash = targetStatus.RootDirectoryBlake3Hash
                                                            |}

                                                        if parseResult |> isOutputFormat OutputFormat.Json then
                                                            AnsiConsole.Write(JsonText(serialize output))
                                                        else
                                                            let suffix = if String.IsNullOrWhiteSpace message then String.Empty else $" {message}"

                                                            logToConsole
                                                                $"Branch working directory {outcomeName}: DirectoryVersion {targetStatus.RootDirectoryId}.{suffix}"

                                                        return exitCode
                with ex ->
                    let error = GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult)
                    return renderOutput parseResult (GraceResult.Error error)
            }

        /// Runs the Product V1 exact-Reference switch through WDU so Branch identity cannot publish before verified local completion.
        let referenceSelectedHandler (target: ReferenceSwitchTarget) (parseResult: ParseResult) (cancellationToken: CancellationToken) =
            task {
                try
                    let configuration = Current()
                    let graceIds = getNormalizedIdsAndNames parseResult
                    let referenceId = target.ReferenceId
                    let! currentStatus = readGraceStatusFile ()
                    let! acceptedRevision = Grace.CLI.LocalStateDb.readLocalStatusRevisionReadOnly configuration.GraceStatusFile

                    let getReferenceParameters =
                        GetReferenceParameters(
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            BranchId = $"{configuration.BranchId}",
                            ReferenceId = $"{referenceId}",
                            CorrelationId = graceIds.CorrelationId
                        )

                    match! Branch.GetReference getReferenceParameters with
                    | Error error -> return renderOutput parseResult (GraceResult.Error error)
                    | Ok referenceResult ->
                        let reference = referenceResult.ReturnValue

                        tryValidateReferenceSwitchTarget configuration.OwnerId configuration.OrganizationId configuration.RepositoryId target reference
                        |> Result.defaultWith (ReferenceSwitchValidationFailure >> raise)

                        let getBranchParameters =
                            GetBranchParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                BranchId = $"{reference.BranchId}",
                                CorrelationId = graceIds.CorrelationId
                            )

                        let getVersionParameters =
                            GetBranchVersionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OwnerName = graceIds.OwnerName,
                                OrganizationId = graceIds.OrganizationIdString,
                                OrganizationName = graceIds.OrganizationName,
                                RepositoryId = graceIds.RepositoryIdString,
                                RepositoryName = graceIds.RepositoryName,
                                BranchId = $"{reference.BranchId}",
                                ReferenceId = $"{referenceId}",
                                CorrelationId = graceIds.CorrelationId
                            )

                        let! branchResult = Branch.Get getBranchParameters
                        let! versionResult = Branch.GetVersion getVersionParameters

                        match branchResult, versionResult with
                        | Ok branchResult, Ok versionResult ->
                            let selectedBranch = branchResult.ReturnValue

                            tryValidateReferenceSwitchBranch
                                configuration.OwnerId
                                configuration.OrganizationId
                                configuration.RepositoryId
                                target
                                reference
                                selectedBranch
                            |> Result.defaultWith (ReferenceSwitchValidationFailure >> raise)

                            let directoryIds = versionResult.ReturnValue |> Seq.distinct |> Seq.toArray

                            if target.SelectedBranchId.IsSome then
                                tryValidateReferenceTargetGraphRoot reference directoryIds
                                |> Result.defaultWith (ReferenceSwitchValidationFailure >> raise)

                            // The recursive read checks access once, at the root. It answers 200 even when it leaves out a directory it
                            // could not read, so the checks below are what prove the tree is complete.
                            let getDirectoriesParameters =
                                Parameters.DirectoryVersion.GetParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OwnerName = graceIds.OwnerName,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    OrganizationName = graceIds.OrganizationName,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    RepositoryName = graceIds.RepositoryName,
                                    DirectoryVersionId = $"{directoryIds[0]}",
                                    CorrelationId = graceIds.CorrelationId
                                )

                            match! DirectoryVersion.GetDirectoryVersionsRecursive getDirectoriesParameters with
                            | Error error -> return renderOutput parseResult (GraceResult.Error error)
                            | Ok directoryResult ->
                                let directoryDtos = directoryResult.ReturnValue |> Seq.toArray

                                let returnedIds =
                                    directoryDtos
                                    |> Seq.map (fun dto -> dto.DirectoryVersion.DirectoryVersionId)
                                    |> HashSet

                                if directoryIds |> Array.exists (returnedIds.Contains >> not) then
                                    return
                                        renderOutput
                                            parseResult
                                            (GraceResult.Error(
                                                GraceError.Create
                                                    "The server did not return the complete selected DirectoryVersion graph."
                                                    (getCorrelationId parseResult)
                                            ))
                                else
                                    match validatedSelectedTreeStatus currentStatus directoryDtos with
                                    | Error validationError ->
                                        return
                                            renderOutput
                                                parseResult
                                                (GraceResult.Error(
                                                    GraceError.Create
                                                        $"The selected DirectoryVersion graph is incomplete: {validationError}"
                                                        (getCorrelationId parseResult)
                                                ))
                                    | Ok targetStatus ->
                                        let targetDirectories = targetStatus.Index.Values |> Seq.toArray

                                        let getDownloadUriParameters =
                                            Storage.GetDownloadUriParameters(
                                                OwnerId = graceIds.OwnerIdString,
                                                OwnerName = graceIds.OwnerName,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                OrganizationName = graceIds.OrganizationName,
                                                RepositoryId = graceIds.RepositoryIdString,
                                                RepositoryName = graceIds.RepositoryName,
                                                ReferenceId = referenceId,
                                                CorrelationId = graceIds.CorrelationId
                                            )

                                        let targetFiles =
                                            targetDirectories
                                            |> Seq.collect (fun directory -> directory.Files)
                                            |> Seq.toArray

                                        match!
                                            downloadFileVersionsFromObjectStorage
                                                getDownloadUriParameters
                                                (targetFiles |> Seq.map (fun file -> file.ToFileVersion))
                                                (getCorrelationId parseResult)
                                        with
                                        | Error error ->
                                            return renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                                        | Ok _ ->
                                            let manifestEntries =
                                                seq {
                                                    for directory in targetDirectories do
                                                        if directory.RelativePath <> Constants.RootDirectoryPath then
                                                            yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory directory.RelativePath

                                                        for file in directory.Files do
                                                            yield
                                                                WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(
                                                                    file.RelativePath,
                                                                    file.Sha256Hash,
                                                                    file.Blake3Hash
                                                                )
                                                }

                                            match WorkingDirectoryUpdateContracts.PreparedManifest.create manifestEntries with
                                            | Error error ->
                                                return renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                                            | Ok manifest ->
                                                let preparedFiles = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

                                                for file in targetFiles do
                                                    preparedFiles[string file.RelativePath] <-
                                                        Path.Combine(
                                                            configuration.ObjectDirectory,
                                                            string file.RelativePath,
                                                            getLocalObjectCacheFileName file.RelativePath file.Sha256Hash file.Blake3Hash
                                                        )

                                                let reader = new BranchSwitchPreparedReader(preparedFiles)

                                                match! WorkingDirectoryUpdateContracts.PreparedContent.create manifest reader cancellationToken with
                                                | Error error ->
                                                    return renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                                                | Ok preparedContent ->
                                                    let selection = WorkingDirectoryUpdateContracts.BranchSelection.Reference referenceId

                                                    let acceptedPhase =
                                                        WorkingDirectoryUpdateContracts.AcceptedBranchPhase.noSave
                                                            currentStatus
                                                            acceptedRevision
                                                            configuration.BranchId
                                                        |> Result.defaultWith invalidOp

                                                    let target =
                                                        WorkingDirectoryUpdateContracts.Target.create
                                                            configuration.RepositoryId
                                                            selectedBranch.BranchId
                                                            targetStatus.RootDirectoryId
                                                            targetStatus.RootDirectorySha256Hash
                                                            targetStatus.RootDirectoryBlake3Hash
                                                        |> Result.defaultWith invalidOp

                                                    let operation =
                                                        WorkingDirectoryUpdateContracts.Operation.branchSwitchWithSelection
                                                            configuration.BranchId
                                                            selection
                                                            target
                                                        |> Result.defaultWith invalidOp

                                                    let resolvedTargetGraph =
                                                        WorkingDirectoryUpdateContracts.ResolvedTargetGraph.create
                                                            acceptedPhase
                                                            selection
                                                            target
                                                            targetStatus
                                                            targetDirectories
                                                            manifest
                                                        |> Result.defaultWith invalidOp

                                                    let request =
                                                        WorkingDirectoryUpdateContracts.Request.create
                                                            target
                                                            operation
                                                            preparedContent
                                                            (getCorrelationId parseResult)
                                                        |> Result.defaultWith invalidOp

                                                    let! libraries =
                                                        getCurrentLibraries
                                                            configuration.OwnerId
                                                            configuration.OwnerName
                                                            configuration.OrganizationId
                                                            configuration.OrganizationName
                                                            configuration.RepositoryId
                                                            configuration.RepositoryName
                                                            (getCorrelationId parseResult)

                                                    use _libraryPolicy = beginLibraryPolicy libraries

                                                    let! runOutcome =
                                                        WorkingDirectoryUpdate.run
                                                            acceptedPhase
                                                            selection
                                                            resolvedTargetGraph
                                                            preparedContent
                                                            (getCorrelationId parseResult)
                                                            cancellationToken
                                                            WorkingDirectoryUpdate.BranchDirectoryVersion.none

                                                    let outcome = WorkingDirectoryUpdate.projectRunOutcome runOutcome
                                                    let outcomeName, message, exitCode = projectHashSwitchOutcome outcome
                                                    let branchId = Current().BranchId

                                                    let output = referenceSwitchOutput outcomeName message branchId targetStatus.RootDirectoryId

                                                    if parseResult |> isOutputFormat OutputFormat.Json then
                                                        AnsiConsole.Write(JsonText(serialize output))
                                                    else
                                                        let suffix = if String.IsNullOrWhiteSpace message then String.Empty else $" {message}"
                                                        logToConsole $"Branch working directory {outcomeName}: Reference {referenceId}.{suffix}"

                                                    return exitCode
                        | Error error, _
                        | _, Error error -> return renderOutput parseResult (GraceResult.Error error)
                with
                | ReferenceSwitchValidationFailure error ->
                    return renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                | ex ->
                    let error = GraceError.Create $"{ExceptionResponse.Create ex}" (getCorrelationId parseResult)
                    return renderOutput parseResult (GraceResult.Error error)
            }

        /// Routes the switch command from parsed options through validation, the SDK call, and result rendering.
        let switchHandler
            (parseResult: ParseResult)
            (switchParameters: SwitchParameters)
            (resolvedReferenceTarget: ReferenceSwitchTarget option)
            (cancellationToken: CancellationToken)
            =
            task {
                try
                    let graceIds = getNormalizedIdsAndNames parseResult

                    /// The GraceStatus at the beginning of running this command.
                    let mutable previousGraceStatus = GraceStatus.Default
                    /// The GraceStatus after the current version is saved.
                    let mutable newGraceStatus = GraceStatus.Default
                    /// The DirectoryId of the root directory version.
                    let mutable rootDirectoryId = DirectoryVersionId.Empty
                    /// The SHA-256 hash of the root directory version.
                    let mutable rootDirectorySha256Hash = Sha256Hash String.Empty
                    /// The set of DirectoryIds in the working directory after the current version is saved.
                    let mutable directoryIdsInNewGraceStatus: HashSet<DirectoryVersionId> = null
                    /// The exact new directory versions included in the server-saved local status.
                    let mutable savedDirectoryVersions = List<LocalDirectoryVersion>()
                    /// The exact filesystem differences included in the server-saved local status.
                    let mutable savedDifferences = List<FileSystemDifference>()
                    /// The sealed Save admission that must survive target resolution and immutable preparation.
                    let mutable savedAcceptedPhase: WorkingDirectoryUpdateContracts.AcceptedBranchPhase option = None

                    let showOutput = parseResult |> hasOutput

                    if parseResult |> verbose then
                        printParseResult parseResult

                    // Validate the incoming parameters.
                    /// Validates incoming parameters from parsed options and returns a correlated GraceError when input is invalid.
                    let validateIncomingParameters (showOutput, parseResult: ParseResult, parameters: SwitchParameters) =
                        let ``Either ToBranchId or ToBranchName must be provided if no Sha256Hash or ReferenceId`` (parseResult: ParseResult) =
                            oneOfTheseOptionsMustBeProvided
                                parseResult
                                [|
                                    Options.toBranchId
                                    Options.toBranchName
                                    Options.sha256Hash
                                    Options.blake3Hash
                                    Options.referenceId
                                |]
                                BranchError.EitherToBranchIdOrToBranchNameIsRequired

                        match
                            parseResult
                            |> CommonValidations
                            >>= ``Either ToBranchId or ToBranchName must be provided if no Sha256Hash or ReferenceId``
                        with
                        | Ok result -> Ok(showOutput, parseResult, parameters) |> returnTask
                        | Error error -> Error error |> returnTask

                    // 0. Get the branchDto for the current branch.
                    /// Reads current branch from ParseResult, local configuration, or Grace ids.
                    let getCurrentBranch (t: ProgressTask) (showOutput, parseResult: ParseResult, parameters: SwitchParameters) =
                        task {
                            t |> startProgressTask showOutput

                            let getParameters =
                                GetBranchParameters(
                                    OwnerId = $"{Current().OwnerId}",
                                    OrganizationId = $"{Current().OrganizationId}",
                                    RepositoryId = $"{Current().RepositoryId}",
                                    BranchId = $"{Current().BranchId}",
                                    CorrelationId = getCorrelationId parseResult
                                )

                            match! Branch.Get(getParameters) with
                            | Ok returnValue ->
                                t |> setProgressTaskValue showOutput 100.0
                                let branchDto = returnValue.ReturnValue
                                return Ok(showOutput, parseResult, parameters, branchDto)
                            | Error error ->
                                t |> setProgressTaskValue showOutput 50.0
                                return Error error
                        }

                    // 1. Read the Grace status file.
                    /// Reads grace status file data needed by the CLI workflow.
                    let readGraceStatusFile (t: ProgressTask) (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto) =
                        task {
                            t |> startProgressTask showOutput
                            let! existingGraceStaus = readGraceStatusFile ()
                            previousGraceStatus <- existingGraceStaus
                            newGraceStatus <- existingGraceStaus
                            t |> setProgressTaskValue showOutput 100.0
                            return Ok(showOutput, parseResult, parameters, currentBranch)
                        }

                    // 2. Scan the working directory for differences.
                    /// Coordinates scan for differences behavior for this CLI command path.
                    let scanForDifferences (t: ProgressTask) (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto) =
                        task {
                            t |> startProgressTask showOutput

                            let! differences =
                                if currentBranch.SaveEnabled then
                                    scanForDifferences newGraceStatus
                                else
                                    List<FileSystemDifference>() |> returnTask

                            t |> setProgressTaskValue showOutput 100.0
                            return Ok(showOutput, parseResult, parameters, currentBranch, differences)
                        }

                    // 3. Create new directory versions.
                    let getNewGraceStatusAndDirectoryVersions
                        (t: ProgressTask)
                        (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto, differences: List<FileSystemDifference>)
                        =
                        task {
                            t |> startProgressTask showOutput

                            let preparation =
                                if currentBranch.SaveEnabled then
                                    prepareSwitchSave (getCorrelationId parseResult) getNewGraceStatusAndDirectoryVersions previousGraceStatus differences
                                else
                                    Ok(returnTask (newGraceStatus, List<LocalDirectoryVersion>()))

                            match preparation with
                            | Error error -> return Error error
                            | Ok work ->
                                let! (updatedGraceStatus, newVersions) = work
                                newGraceStatus <- updatedGraceStatus

                                if currentBranch.SaveEnabled then
                                    savedDirectoryVersions <- newVersions
                                    savedDifferences <- differences

                                rootDirectoryId <- newGraceStatus.RootDirectoryId
                                rootDirectorySha256Hash <- newGraceStatus.RootDirectorySha256Hash
                                directoryIdsInNewGraceStatus <- newGraceStatus.Index.Keys.ToHashSet()
                                t |> setProgressTaskValue showOutput 100.0
                                return Ok(showOutput, parseResult, parameters, currentBranch, differences, newVersions)
                        }

                    // 4. Upload changed files to object storage.
                    let uploadChangedFilesToObjectStorage
                        (t: ProgressTask)
                        (
                            showOutput,
                            parseResult: ParseResult,
                            parameters: SwitchParameters,
                            currentBranch: BranchDto,
                            differences: List<FileSystemDifference>,
                            newDirectoryVersions: List<LocalDirectoryVersion>
                        )
                        =
                        task {
                            t |> startProgressTask showOutput

                            if currentBranch.SaveEnabled && newDirectoryVersions.Any() then
                                let newFileVersions = getChangedFileVersionsReferencedByUpdatedDirectories differences newDirectoryVersions

                                logToAnsiConsole
                                    Colors.Verbose
                                    $"Uploading {newFileVersions.Count()} file(s) from {newDirectoryVersions.Count} new directory version(s) to object storage."

                                let getUploadMetadataForFilesParameters =
                                    Storage.GetUploadMetadataForFilesParameters(
                                        BranchId = string currentBranch.BranchId,
                                        OwnerId = graceIds.OwnerIdString,
                                        OwnerName = graceIds.OwnerName,
                                        OrganizationId = graceIds.OrganizationIdString,
                                        OrganizationName = graceIds.OrganizationName,
                                        RepositoryId = graceIds.RepositoryIdString,
                                        RepositoryName = graceIds.RepositoryName,
                                        CorrelationId = getCorrelationId parseResult,
                                        FileVersions =
                                            (newFileVersions
                                             |> Seq.map (fun localFileVersion -> localFileVersion.ToFileVersion)
                                             |> Seq.toArray)
                                    )

                                match! uploadFilesToObjectStorage getUploadMetadataForFilesParameters with
                                | Ok returnValue ->
                                    t |> setProgressTaskValue showOutput 100.0
                                    return Ok(showOutput, parseResult, parameters, currentBranch, newDirectoryVersions, returnValue.ReturnValue)
                                | Error error ->
                                    t |> setProgressTaskValue showOutput 50.0
                                    return Error error
                            else
                                t |> setProgressTaskValue showOutput 100.0
                                return Ok(showOutput, parseResult, parameters, currentBranch, newDirectoryVersions, Array.empty<FileVersion>)
                        }

                    // 5. Upload new directory versions.
                    let uploadNewDirectoryVersions
                        (t: ProgressTask)
                        (
                            showOutput,
                            parseResult: ParseResult,
                            parameters: SwitchParameters,
                            currentBranch: BranchDto,
                            newDirectoryVersions: List<LocalDirectoryVersion>,
                            uploadedFileVersions: FileVersion array
                        )
                        =
                        task {
                            t |> startProgressTask showOutput

                            if currentBranch.SaveEnabled && newDirectoryVersions.Any() then
                                let saveParameters = SaveDirectoryVersionsParameters(BranchId = string currentBranch.BranchId)
                                saveParameters.OwnerId <- graceIds.OwnerIdString
                                saveParameters.OwnerName <- graceIds.OwnerName
                                saveParameters.OrganizationId <- graceIds.OrganizationIdString
                                saveParameters.OrganizationName <- graceIds.OrganizationName
                                saveParameters.RepositoryId <- graceIds.RepositoryIdString
                                saveParameters.RepositoryName <- graceIds.RepositoryName
                                saveParameters.CorrelationId <- getCorrelationId parseResult

                                let! savedDirectoryVersionsResult =
                                    getSavedDirectoryVersionsForSave
                                        previousGraceStatus
                                        newDirectoryVersions
                                        uploadedFileVersions
                                        (getCorrelationId parseResult)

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
                                | Ok returnValue ->
                                    retainSavedReferences newDirectoryVersions saveParameters.DirectoryVersions
                                    t |> setProgressTaskValue showOutput 100.0

                                    return Ok(showOutput, parseResult, parameters, currentBranch, $"Save created prior to branch switch.")
                                | Error error ->
                                    t |> setProgressTaskValue showOutput 50.0
                                    return Error error
                            else
                                t |> setProgressTaskValue showOutput 100.0

                                return Ok(showOutput, parseResult, parameters, currentBranch, $"Save created prior to branch switch.")
                        }

                    // 6. Create a before save reference.
                    let createSaveReference
                        (t: ProgressTask)
                        (showOutput, parseResult: ParseResult, parameters: SwitchParameters, branchDto: BranchDto, message: string)
                        =
                        task {
                            t |> startProgressTask showOutput

                            if parseResult |> verbose then
                                logToAnsiConsole
                                    Colors.Verbose
                                    $"In createSaveReference: BranchName: {branchDto.BranchName}; message: {message}; SaveEnabled = {branchDto.SaveEnabled}."

                            if branchDto.SaveEnabled then
                                match! createSaveReference newGraceStatus.Index[rootDirectoryId] message (getCorrelationId parseResult) with
                                | Ok returnValue ->
                                    if parseResult |> verbose then
                                        logToAnsiConsole
                                            Colors.Verbose
                                            $"In createSaveReference: BranchName: {branchDto.BranchName}; message: {message}; Succeeded."

                                    t |> setProgressTaskValue showOutput 100.0
                                    return Ok(showOutput, parseResult, parameters, branchDto)
                                | Error error ->
                                    if parseResult |> verbose then
                                        logToAnsiConsole
                                            Colors.Verbose
                                            $"In createSaveReference: BranchName: {branchDto.BranchName}; message: {message}; Error: {error}."

                                    t |> setProgressTaskValue showOutput 50.0
                                    return Error error
                            else
                                t |> setProgressTaskValue showOutput 100.0
                                return Ok(showOutput, parseResult, parameters, branchDto)
                        }

                    /// Resolves the caller-observable reference that owns the selected switch root before downloads request SAS URIs.
                    let resolveDownloadReferenceForDirectoryIds (branch: BranchDto) (directoryIds: IEnumerable<DirectoryVersionId>) (parseResult: ParseResult) =
                        task {
                            let getReferencesParameters =
                                GetReferencesParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OwnerName = graceIds.OwnerName,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    OrganizationName = graceIds.OrganizationName,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    RepositoryName = graceIds.RepositoryName,
                                    BranchId = $"{branch.BranchId}",
                                    MaxCount = Int32.MaxValue,
                                    CorrelationId = graceIds.CorrelationId
                                )

                            match! Branch.GetReferences getReferencesParameters with
                            | Error error -> return Error error
                            | Ok referencesReturnValue ->
                                match trySelectSwitchDownloadReference directoryIds referencesReturnValue.ReturnValue with
                                | Some referenceId -> return Ok referenceId
                                | None ->
                                    return
                                        Error(
                                            GraceError.Create
                                                "Branch switch could not resolve a visible reference for file downloads from the selected directory version."
                                                (getCorrelationId parseResult)
                                        )
                        }

                    /// Seals the post-Save local SQLite status before selecting, downloading, or preparing a Reference target.
                    let sealSaveAdmission (t: ProgressTask) (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto) =
                        task {
                            let isSaveReferenceSwitch =
                                currentBranch.SaveEnabled
                                && not (String.IsNullOrWhiteSpace(switchParameters.ReferenceId))
                                && String.IsNullOrWhiteSpace(switchParameters.ToBranchId)
                                && String.IsNullOrWhiteSpace(switchParameters.ToBranchName)
                                && String.IsNullOrWhiteSpace(switchParameters.Sha256Hash)
                                && String.IsNullOrWhiteSpace(switchParameters.Blake3Hash)

                            if isSaveReferenceSwitch then
                                match!
                                    sealSavedBranchPhase (Current()) newGraceStatus savedDirectoryVersions savedDifferences (getCorrelationId parseResult)
                                with
                                | Ok acceptedPhase ->
                                    savedAcceptedPhase <- Some acceptedPhase
                                    t |> setProgressTaskValue showOutput 100.0
                                    return Ok(showOutput, parseResult, parameters, currentBranch)
                                | Error error ->
                                    t |> setProgressTaskValue showOutput 50.0
                                    return Error error
                            else
                                t |> setProgressTaskValue showOutput 100.0
                                return Ok(showOutput, parseResult, parameters, currentBranch)
                        }

                    /// 7. Get the branch and directory versions for the requested version we're switching to from the server.
                    let getVersionToSwitchToFromBranch
                        (t: ProgressTask)
                        (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto)
                        =
                        task {
                            let getNewBranchParameters =
                                GetBranchParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OwnerName = graceIds.OwnerName,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    OrganizationName = graceIds.OrganizationName,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    RepositoryName = graceIds.RepositoryName,
                                    BranchId = switchParameters.ToBranchId,
                                    BranchName = switchParameters.ToBranchName,
                                    Sha256Hash = switchParameters.Sha256Hash,
                                    ReferenceId = switchParameters.ReferenceId,
                                    CorrelationId = graceIds.CorrelationId
                                )

                            if parseResult |> verbose then
                                logToAnsiConsole Colors.Verbose $"In getVersionToSwitchTo: getNewBranchParameters: {serialize getNewBranchParameters}."

                            let! newBranchResult = Branch.Get(getNewBranchParameters)

                            match newBranchResult with
                            | Error error -> return Error error
                            | Ok returnValue ->
                                let newBranch = returnValue.ReturnValue

                                if parseResult |> verbose then
                                    logToAnsiConsole Colors.Verbose $"In getVersionToSwitchTo: New branch: {serialize newBranch}."

                                let getBranchVersionParameters =
                                    GetBranchVersionParameters(
                                        OwnerId = graceIds.OwnerIdString,
                                        OwnerName = graceIds.OwnerName,
                                        OrganizationId = graceIds.OrganizationIdString,
                                        OrganizationName = graceIds.OrganizationName,
                                        RepositoryId = $"{newBranch.RepositoryId}",
                                        BranchId = $"{newBranch.BranchId}",
                                        ReferenceId = switchParameters.ReferenceId,
                                        Sha256Hash = switchParameters.Sha256Hash,
                                        Blake3Hash = switchParameters.Blake3Hash,
                                        CorrelationId = graceIds.CorrelationId
                                    )

                                if parseResult |> verbose then
                                    logToAnsiConsole
                                        Colors.Verbose
                                        $"In getVersionToSwitchTo: getBranchVersionParameters: {serialize getBranchVersionParameters}."

                                let! versionResult = Branch.GetVersion getBranchVersionParameters

                                match versionResult with
                                | Error error -> return Error error
                                | Ok returnValue ->
                                    let directoryIds = returnValue.ReturnValue

                                    if parseResult |> verbose then
                                        logToAnsiConsole
                                            Colors.Verbose
                                            $"Retrieved {directoryIds.Count()} directory version(s) for branch {newBranch.BranchName}."

                                    t |> setProgressTaskValue showOutput 100.0

                                    let! downloadReferenceResult =
                                        if not (String.IsNullOrWhiteSpace switchParameters.ReferenceId) then
                                            let getReferenceParameters =
                                                GetReferenceParameters(
                                                    OwnerId = graceIds.OwnerIdString,
                                                    OwnerName = graceIds.OwnerName,
                                                    OrganizationId = graceIds.OrganizationIdString,
                                                    OrganizationName = graceIds.OrganizationName,
                                                    RepositoryId = graceIds.RepositoryIdString,
                                                    RepositoryName = graceIds.RepositoryName,
                                                    BranchId = $"{newBranch.BranchId}",
                                                    ReferenceId = switchParameters.ReferenceId,
                                                    CorrelationId = graceIds.CorrelationId
                                                )

                                            task {
                                                match! Branch.GetReference getReferenceParameters with
                                                | Error error -> return Error error
                                                | Ok referenceReturnValue ->
                                                    if referenceReturnValue.ReturnValue.ReferenceId = ReferenceId.Empty then
                                                        return
                                                            Error(
                                                                GraceError.Create
                                                                    "Branch switch could not resolve the requested reference for file downloads."
                                                                    graceIds.CorrelationId
                                                            )
                                                    else
                                                        return Ok referenceReturnValue.ReturnValue.ReferenceId
                                            }
                                        else
                                            resolveDownloadReferenceForDirectoryIds newBranch directoryIds parseResult

                                    match downloadReferenceResult with
                                    | Error error -> return Error error
                                    | Ok downloadReferenceId ->
                                        return Ok(showOutput, parseResult, parameters, currentBranch, newBranch, directoryIds, downloadReferenceId)
                        }

                    let getVersionToSwitchToFromReference
                        (t: ProgressTask)
                        (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto)
                        =
                        task {
                            let exactReferenceTarget =
                                resolvedReferenceTarget
                                |> Option.defaultWith (fun () -> { ReferenceId = Guid.Parse(switchParameters.ReferenceId); SelectedBranchId = None })

                            let getReferenceParameters =
                                GetReferenceParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OwnerName = graceIds.OwnerName,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    OrganizationName = graceIds.OrganizationName,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    RepositoryName = graceIds.RepositoryName,
                                    BranchId = graceIds.BranchIdString,
                                    BranchName = graceIds.BranchName,
                                    ReferenceId = switchParameters.ReferenceId,
                                    CorrelationId = graceIds.CorrelationId
                                )

                            let! referenceResult = Branch.GetReference(getReferenceParameters)

                            match referenceResult with
                            | Error error -> return Error error
                            | Ok returnValue ->
                                // We have the reference, let's get the new branch and the DirectoryVersion from the reference.
                                let reference = returnValue.ReturnValue

                                tryValidateReferenceSwitchTarget
                                    (Current().OwnerId)
                                    (Current().OrganizationId)
                                    (Current().RepositoryId)
                                    exactReferenceTarget
                                    reference
                                |> Result.defaultWith (ReferenceSwitchValidationFailure >> raise)

                                let getNewBranchParameters =
                                    GetBranchParameters(
                                        OwnerId = graceIds.OwnerIdString,
                                        OwnerName = graceIds.OwnerName,
                                        OrganizationId = graceIds.OrganizationIdString,
                                        OrganizationName = graceIds.OrganizationName,
                                        RepositoryId = graceIds.RepositoryIdString,
                                        RepositoryName = graceIds.RepositoryName,
                                        BranchId = $"{reference.BranchId}",
                                        CorrelationId = graceIds.CorrelationId
                                    )

                                let! getNewBranchResult = Branch.Get(getNewBranchParameters)

                                let getVersionParameters =
                                    GetBranchVersionParameters(
                                        OwnerId = graceIds.OwnerIdString,
                                        OwnerName = graceIds.OwnerName,
                                        OrganizationId = graceIds.OrganizationIdString,
                                        OrganizationName = graceIds.OrganizationName,
                                        RepositoryId = graceIds.RepositoryIdString,
                                        RepositoryName = graceIds.RepositoryName,
                                        BranchId = $"{reference.BranchId}",
                                        ReferenceId = switchParameters.ReferenceId,
                                        CorrelationId = graceIds.CorrelationId
                                    )

                                let! getVersionResult = Branch.GetVersion getVersionParameters

                                match (getNewBranchResult, getVersionResult) with
                                | Ok branchReturnValue, Ok versionReturnValue ->
                                    let newBranch = branchReturnValue.ReturnValue

                                    tryValidateReferenceSwitchBranch
                                        (Current().OwnerId)
                                        (Current().OrganizationId)
                                        (Current().RepositoryId)
                                        exactReferenceTarget
                                        reference
                                        newBranch
                                    |> Result.defaultWith (ReferenceSwitchValidationFailure >> raise)

                                    let directoryIds = versionReturnValue.ReturnValue |> Seq.distinct |> Seq.toArray

                                    if exactReferenceTarget.SelectedBranchId.IsSome then
                                        tryValidateReferenceTargetGraphRoot reference directoryIds
                                        |> Result.defaultWith (ReferenceSwitchValidationFailure >> raise)

                                    t |> setProgressTaskValue showOutput 100.0

                                    return
                                        Ok(
                                            showOutput,
                                            parseResult,
                                            parameters,
                                            currentBranch,
                                            newBranch,
                                            directoryIds :> IEnumerable<DirectoryVersionId>,
                                            reference.ReferenceId
                                        )
                                | Error error, _ -> return Error error
                                | _, Error error -> return Error error
                        }

                    let getVersionToSwitchToFromHash
                        sha256Hash
                        blake3Hash
                        (t: ProgressTask)
                        (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto)
                        =
                        task {
                            let getVersionParameters =
                                GetBranchVersionParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OwnerName = graceIds.OwnerName,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    OrganizationName = graceIds.OrganizationName,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    RepositoryName = graceIds.RepositoryName,
                                    BranchId = $"{currentBranch.BranchId}",
                                    Sha256Hash = sha256Hash,
                                    Blake3Hash = blake3Hash,
                                    CorrelationId = graceIds.CorrelationId
                                )

                            let! versionResult = Branch.GetVersion getVersionParameters

                            match versionResult with
                            | Ok returnValue ->
                                let directoryIds = returnValue.ReturnValue
                                t |> setProgressTaskValue showOutput 100.0

                                match! resolveDownloadReferenceForDirectoryIds currentBranch directoryIds parseResult with
                                | Error error -> return Error error
                                | Ok downloadReferenceId ->
                                    return Ok(showOutput, parseResult, parameters, currentBranch, currentBranch, directoryIds, downloadReferenceId)
                            | Error error -> return Error error
                        }

                    /// Reads version to switch to from ParseResult, local configuration, or Grace ids.
                    let getVersionToSwitchTo (t: ProgressTask) (showOutput, parseResult: ParseResult, parameters: SwitchParameters, currentBranch: BranchDto) =
                        t |> startProgressTask showOutput

                        if
                            not <| String.IsNullOrEmpty(switchParameters.ToBranchId)
                            || not <| String.IsNullOrEmpty(switchParameters.ToBranchName)
                        then
                            getVersionToSwitchToFromBranch t (showOutput, parseResult, parameters, currentBranch)
                        elif not <| String.IsNullOrEmpty(switchParameters.ReferenceId) then
                            getVersionToSwitchToFromReference t (showOutput, parseResult, parameters, currentBranch)
                        elif not <| String.IsNullOrEmpty(switchParameters.Sha256Hash) then
                            let sha256Hash, blake3Hash = switchHashLocatorEvidence switchParameters.Sha256Hash switchParameters.Blake3Hash

                            getVersionToSwitchToFromHash sha256Hash blake3Hash t (showOutput, parseResult, parameters, currentBranch)
                        elif not <| String.IsNullOrEmpty(switchParameters.Blake3Hash) then
                            getVersionToSwitchToFromHash String.Empty switchParameters.Blake3Hash t (showOutput, parseResult, parameters, currentBranch)
                        else
                            Task.FromResult(
                                Error(
                                    GraceError.Create (getErrorMessage BranchError.EitherToBranchIdOrToBranchNameIsRequired) (parseResult |> getCorrelationId)
                                )
                            )

                    /// Reads missing directory versions with closure from ParseResult, local configuration, or Grace ids.
                    let getMissingDirectoryVersionsWithClosure (missingDirectoryIds: IEnumerable<DirectoryVersionId>) =
                        task {
                            let knownDirectoryIds = HashSet<DirectoryVersionId>(directoryIdsInNewGraceStatus)
                            let fetchedDirectoryVersions = Dictionary<DirectoryVersionId, DirectoryVersionDto>()
                            let pendingDirectoryIds = Queue<DirectoryVersionId>()

                            missingDirectoryIds
                            |> Seq.distinct
                            |> Seq.iter (fun directoryId -> pendingDirectoryIds.Enqueue(directoryId))

                            let mutable resultError: GraceError option = None

                            while pendingDirectoryIds.Count > 0 && resultError.IsNone do
                                let batch = List<DirectoryVersionId>()

                                while pendingDirectoryIds.Count > 0 do
                                    let directoryId = pendingDirectoryIds.Dequeue()

                                    if
                                        not (knownDirectoryIds.Contains(directoryId))
                                        && not (fetchedDirectoryVersions.ContainsKey(directoryId))
                                    then
                                        batch.Add(directoryId)

                                if batch.Count > 0 then
                                    let getByDirectoryIdParameters =
                                        GetByDirectoryIdsParameters(
                                            OwnerId = graceIds.OwnerIdString,
                                            OwnerName = graceIds.OwnerName,
                                            OrganizationId = graceIds.OrganizationIdString,
                                            OrganizationName = graceIds.OrganizationName,
                                            RepositoryId = graceIds.RepositoryIdString,
                                            RepositoryName = graceIds.RepositoryName,
                                            DirectoryVersionId = $"{rootDirectoryId}",
                                            DirectoryIds = batch,
                                            CorrelationId = graceIds.CorrelationId
                                        )

                                    match! DirectoryVersion.GetByDirectoryIds getByDirectoryIdParameters with
                                    | Ok returnValue ->
                                        let fetchedBatch = returnValue.ReturnValue |> Seq.toArray
                                        let fetchedBatchIds = HashSet<DirectoryVersionId>()

                                        fetchedBatch
                                        |> Seq.iter (fun directoryVersionDto ->
                                            let directoryVersion = directoryVersionDto.DirectoryVersion

                                            fetchedBatchIds.Add(directoryVersion.DirectoryVersionId) |> ignore

                                            knownDirectoryIds.Add(directoryVersion.DirectoryVersionId) |> ignore

                                            fetchedDirectoryVersions[directoryVersion.DirectoryVersionId] <- directoryVersionDto)

                                        let unresolvedRequestedIds =
                                            batch
                                                .Where(fun requestedId ->
                                                    not (fetchedBatchIds.Contains(requestedId))
                                                    && not (knownDirectoryIds.Contains(requestedId)))
                                                .ToArray()

                                        if unresolvedRequestedIds.Length > 0 then
                                            let unresolvedRequestedIdsText =
                                                unresolvedRequestedIds
                                                |> Seq.map (fun directoryId -> $"{directoryId}")
                                                |> String.concat ", "

                                            resultError <-
                                                Some(
                                                    GraceError.Create
                                                        $"Failed switching branches because the server did not return required DirectoryVersionId values: {unresolvedRequestedIdsText}."
                                                        (parseResult |> getCorrelationId)
                                                )
                                        else
                                            fetchedBatch
                                            |> Seq.collect (fun directoryVersionDto -> directoryVersionDto.DirectoryVersion.Directories)
                                            |> Seq.iter (fun childDirectoryId ->
                                                if
                                                    not (knownDirectoryIds.Contains(childDirectoryId))
                                                    && not (fetchedDirectoryVersions.ContainsKey(childDirectoryId))
                                                then
                                                    pendingDirectoryIds.Enqueue(childDirectoryId))
                                    | Error error -> resultError <- Some error

                            match resultError with
                            | Some error -> return Error error
                            | None -> return Ok(fetchedDirectoryVersions.Values |> Seq.toArray :> IEnumerable<DirectoryVersionDto>)
                        }

                    /// Applies a Save-enabled Reference target through the existing five-input WDU transaction.
                    let runSavedReferenceWorkingDirectoryUpdate
                        (parseResult: ParseResult)
                        (newBranch: BranchDto)
                        (directoryIds: IEnumerable<DirectoryVersionId>)
                        (downloadReferenceId: ReferenceId)
                        =
                        task {
                            match savedAcceptedPhase with
                            | None ->
                                return
                                    Error(
                                        GraceError.Create
                                            "Save admission did not produce an accepted local status before Reference target preparation."
                                            (getCorrelationId parseResult)
                                    )
                            | Some acceptedPhase ->
                                let configuration = Current()
                                let selectedDirectoryIds = directoryIds |> Seq.distinct |> Seq.toArray

                                if selectedDirectoryIds.Length = 0 then
                                    return
                                        Error(GraceError.Create "The server did not return a selected DirectoryVersion graph." (getCorrelationId parseResult))
                                else
                                    // The recursive read checks access once, at the root. It answers 200 even when it leaves out a directory it
                                    // could not read, so the checks below are what prove the tree is complete.
                                    let getDirectoriesParameters =
                                        Parameters.DirectoryVersion.GetParameters(
                                            OwnerId = graceIds.OwnerIdString,
                                            OwnerName = graceIds.OwnerName,
                                            OrganizationId = graceIds.OrganizationIdString,
                                            OrganizationName = graceIds.OrganizationName,
                                            RepositoryId = graceIds.RepositoryIdString,
                                            RepositoryName = graceIds.RepositoryName,
                                            DirectoryVersionId = $"{selectedDirectoryIds[0]}",
                                            CorrelationId = graceIds.CorrelationId
                                        )

                                    match! DirectoryVersion.GetDirectoryVersionsRecursive getDirectoriesParameters with
                                    | Error error -> return Error error
                                    | Ok directoryResult ->
                                        let directoryDtos = directoryResult.ReturnValue |> Seq.toArray

                                        let returnedIds =
                                            directoryDtos
                                            |> Seq.map (fun dto -> dto.DirectoryVersion.DirectoryVersionId)
                                            |> HashSet

                                        if selectedDirectoryIds |> Array.exists (returnedIds.Contains >> not) then
                                            return
                                                Error(
                                                    GraceError.Create
                                                        "The server did not return the complete selected DirectoryVersion graph."
                                                        (getCorrelationId parseResult)
                                                )
                                        else
                                            let selectedDirectories =
                                                directoryDtos
                                                |> Seq.map (fun directory -> confirmedLocalDirectoryVersion directory.DirectoryVersion DateTime.UtcNow)
                                                |> Seq.toArray

                                            let targetStatus =
                                                selectedReferenceTargetStatus newGraceStatus selectedDirectories
                                                |> Result.defaultWith invalidOp

                                            let targetDirectories = targetStatus.Index.Values |> Seq.toArray

                                            match Grace.CLI.LocalStateDb.validateCompleteStatusTree targetStatus with
                                            | Error validationError ->
                                                return
                                                    Error(
                                                        GraceError.Create
                                                            $"The selected DirectoryVersion graph is incomplete: {validationError}"
                                                            (getCorrelationId parseResult)
                                                    )
                                            | Ok() ->
                                                let getDownloadUriParameters =
                                                    Storage.GetDownloadUriParameters(
                                                        OwnerId = graceIds.OwnerIdString,
                                                        OwnerName = graceIds.OwnerName,
                                                        OrganizationId = graceIds.OrganizationIdString,
                                                        OrganizationName = graceIds.OrganizationName,
                                                        RepositoryId = graceIds.RepositoryIdString,
                                                        RepositoryName = graceIds.RepositoryName,
                                                        ReferenceId = downloadReferenceId,
                                                        CorrelationId = graceIds.CorrelationId
                                                    )

                                                let targetFiles =
                                                    targetDirectories
                                                    |> Seq.collect (fun directory -> directory.Files)
                                                    |> Seq.toArray

                                                match!
                                                    downloadFileVersionsFromObjectStorage
                                                        getDownloadUriParameters
                                                        (targetFiles |> Seq.map (fun file -> file.ToFileVersion))
                                                        (getCorrelationId parseResult)
                                                with
                                                | Error error -> return Error(GraceError.Create error (getCorrelationId parseResult))
                                                | Ok _ ->
                                                    let manifestEntries =
                                                        seq {
                                                            for directory in targetDirectories do
                                                                if directory.RelativePath <> Constants.RootDirectoryPath then
                                                                    yield WorkingDirectoryUpdateContracts.PreparedManifestEntry.Directory directory.RelativePath

                                                                for file in directory.Files do
                                                                    yield
                                                                        WorkingDirectoryUpdateContracts.PreparedManifestEntry.File(
                                                                            file.RelativePath,
                                                                            file.Sha256Hash,
                                                                            file.Blake3Hash
                                                                        )
                                                        }

                                                    match WorkingDirectoryUpdateContracts.PreparedManifest.create manifestEntries with
                                                    | Error error -> return Error(GraceError.Create error (getCorrelationId parseResult))
                                                    | Ok manifest ->
                                                        let preparedFiles = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

                                                        for file in targetFiles do
                                                            preparedFiles[string file.RelativePath] <-
                                                                Path.Combine(
                                                                    configuration.ObjectDirectory,
                                                                    string file.RelativePath,
                                                                    getLocalObjectCacheFileName file.RelativePath file.Sha256Hash file.Blake3Hash
                                                                )

                                                        let reader = new BranchSwitchPreparedReader(preparedFiles)

                                                        match! WorkingDirectoryUpdateContracts.PreparedContent.create manifest reader cancellationToken with
                                                        | Error error -> return Error(GraceError.Create error (getCorrelationId parseResult))
                                                        | Ok preparedContent ->
                                                            let selection =
                                                                WorkingDirectoryUpdateContracts.BranchSelection.Reference(
                                                                    Guid.Parse(switchParameters.ReferenceId)
                                                                )

                                                            let target =
                                                                WorkingDirectoryUpdateContracts.Target.create
                                                                    configuration.RepositoryId
                                                                    newBranch.BranchId
                                                                    targetStatus.RootDirectoryId
                                                                    targetStatus.RootDirectorySha256Hash
                                                                    targetStatus.RootDirectoryBlake3Hash
                                                                |> Result.defaultWith invalidOp

                                                            let resolvedTargetGraph =
                                                                WorkingDirectoryUpdateContracts.ResolvedTargetGraph.create
                                                                    acceptedPhase
                                                                    selection
                                                                    target
                                                                    targetStatus
                                                                    targetDirectories
                                                                    manifest
                                                                |> Result.defaultWith invalidOp

                                                            let! libraries =
                                                                getCurrentLibraries
                                                                    configuration.OwnerId
                                                                    configuration.OwnerName
                                                                    configuration.OrganizationId
                                                                    configuration.OrganizationName
                                                                    configuration.RepositoryId
                                                                    configuration.RepositoryName
                                                                    (getCorrelationId parseResult)

                                                            use _libraryPolicy = beginLibraryPolicy libraries

                                                            let! runOutcome =
                                                                WorkingDirectoryUpdate.run
                                                                    acceptedPhase
                                                                    selection
                                                                    resolvedTargetGraph
                                                                    preparedContent
                                                                    (getCorrelationId parseResult)
                                                                    cancellationToken
                                                                    WorkingDirectoryUpdate.BranchDirectoryVersion.none

                                                            let outcome = WorkingDirectoryUpdate.projectRunOutcome runOutcome

                                                            match outcome with
                                                            | WorkingDirectoryUpdateContracts.Outcome.Updated _
                                                            | WorkingDirectoryUpdateContracts.Outcome.Unchanged _ ->
                                                                newGraceStatus <- targetStatus
                                                                rootDirectoryId <- targetStatus.RootDirectoryId
                                                                rootDirectorySha256Hash <- targetStatus.RootDirectorySha256Hash
                                                                directoryIdsInNewGraceStatus <- targetStatus.Index.Keys.ToHashSet()

                                                                return
                                                                    Ok(
                                                                        showOutput,
                                                                        parseResult,
                                                                        switchParameters,
                                                                        newBranch,
                                                                        "Save created after branch switch."
                                                                    )
                                                            | WorkingDirectoryUpdateContracts.Outcome.Rejected failure
                                                            | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure ->
                                                                return
                                                                    Error(
                                                                        GraceError.Create
                                                                            (WorkingDirectoryUpdateContracts.Failure.reason failure)
                                                                            (getCorrelationId parseResult)
                                                                    )
                                                            | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(_, failure) ->
                                                                return
                                                                    Error(
                                                                        GraceError.Create
                                                                            (WorkingDirectoryUpdateContracts.Failure.reason failure)
                                                                            (getCorrelationId parseResult)
                                                                    )
                        }

                    /// 8. Updates the selected target through WDU for Save-enabled Reference admission or the preserved legacy branch route.
                    let updateWorkingDirectory
                        (t: ProgressTask)
                        (
                            showOutput,
                            parseResult: ParseResult,
                            parameters: SwitchParameters,
                            currentBranch: BranchDto,
                            newBranch: BranchDto,
                            directoryIds: IEnumerable<DirectoryVersionId>,
                            downloadReferenceId: ReferenceId
                        )
                        =
                        task {
                            t |> startProgressTask showOutput

                            let isSaveReferenceSwitch =
                                currentBranch.SaveEnabled
                                && not (String.IsNullOrWhiteSpace(switchParameters.ReferenceId))
                                && String.IsNullOrWhiteSpace(switchParameters.ToBranchId)
                                && String.IsNullOrWhiteSpace(switchParameters.ToBranchName)
                                && String.IsNullOrWhiteSpace(switchParameters.Sha256Hash)
                                && String.IsNullOrWhiteSpace(switchParameters.Blake3Hash)

                            if isSaveReferenceSwitch then
                                let! result = runSavedReferenceWorkingDirectoryUpdate parseResult newBranch directoryIds downloadReferenceId

                                match result with
                                | Ok result ->
                                    t |> setProgressTaskValue showOutput 100.0
                                    return Ok result
                                | Error error ->
                                    t |> setProgressTaskValue showOutput 50.0
                                    return Error error
                            else

                                let missingDirectoryIds =
                                    directoryIds.Where(fun directoryId -> not <| directoryIdsInNewGraceStatus.Contains(directoryId)).ToList()

                                if parseResult |> verbose then
                                    logToAnsiConsole Colors.Verbose $"In updateWorkingDirectory: missingDirectoryIds.Count: {missingDirectoryIds.Count()}."

                                match! getMissingDirectoryVersionsWithClosure missingDirectoryIds with
                                | Ok newDirectoryVersionDtos ->
                                    // Create a new version of GraceStatus that includes the new DirectoryVersions.
                                    if parseResult |> verbose then
                                        logToAnsiConsole
                                            Colors.Verbose
                                            $"In updateWorkingDirectory: newDirectoryVersions.Count: {newDirectoryVersionDtos.Count()}."

                                    let selected = updateGraceStatusWithNewDirectoryVersionsFromServer newGraceStatus newDirectoryVersionDtos

                                    // The missing-only response can reuse local entries, but must still cover the selected version.
                                    if
                                        Seq.tryHead directoryIds <> Some selected.RootDirectoryId
                                        || directoryIds |> Seq.exists (selected.Index.ContainsKey >> not)
                                    then
                                        raise (ReferenceSwitchValidationFailure "The server did not return the complete selected DirectoryVersion graph.")

                                    let mutable isError = false

                                    // Identify files that we don't already have in object cache and download them.
                                    let getDownloadUriParameters =
                                        Storage.GetDownloadUriParameters(
                                            OwnerId = graceIds.OwnerIdString,
                                            OwnerName = graceIds.OwnerName,
                                            OrganizationId = graceIds.OrganizationIdString,
                                            OrganizationName = graceIds.OrganizationName,
                                            RepositoryId = graceIds.RepositoryIdString,
                                            RepositoryName = graceIds.RepositoryName,
                                            ReferenceId = downloadReferenceId,
                                            CorrelationId = graceIds.CorrelationId
                                        )

                                    for directoryVersionDto in newDirectoryVersionDtos do
                                        match!
                                            (downloadFileVersionsFromObjectStorage
                                                getDownloadUriParameters
                                                directoryVersionDto.DirectoryVersion.Files
                                                (getCorrelationId parseResult))
                                        with
                                        | Ok _ -> ()
                                        | Error error ->
                                            if parseResult |> verbose then
                                                logToAnsiConsole
                                                    Colors.Verbose
                                                    $"Failed downloading files from object storage for {directoryVersionDto.DirectoryVersion.RelativePath}."

                                            logToAnsiConsole Colors.Error $"{error}"
                                            isError <- true

                                    if not <| isError then
                                        let workingTreeUpdateMarkerFileName = updateInProgressFileName ()
                                        let workingTreeUpdateMarkerText = $"`grace switch` is in progress. Lease: {Guid.NewGuid():N}"

                                        let preflightOperations =
                                            {
                                                UpdateMarkerExists = fun () -> File.Exists(workingTreeUpdateMarkerFileName)
                                                InspectWatchStatus = inspectGraceWatchStatus
                                                ReadPendingJournalSummary =
                                                    fun () ->
                                                        Grace.CLI.LocalStateDb.readWatchJournalPendingWorkSummaryForTransitionCheck (Current().GraceStatusFile)
                                            }

                                        let! workingTreeUpdateResult =
                                            runBranchSwitchWorkingTreeUpdateWithMarker
                                                preflightOperations
                                                (getCorrelationId parseResult)
                                                workingTreeUpdateMarkerFileName
                                                workingTreeUpdateMarkerText
                                                (fun () ->
                                                    task {
                                                        //logToAnsiConsole Colors.Verbose $"Succeeded downloading files from object storage for {directoryVersion.RelativePath}."

                                                        // Update working directory based on new GraceStatus.Index
                                                        do!
                                                            updateWorkingDirectory
                                                                newGraceStatus
                                                                selected
                                                                newDirectoryVersionDtos
                                                                getDownloadUriParameters.ReferenceId
                                                                (getCorrelationId parseResult)
                                                        //logToAnsiConsole Colors.Verbose $"Succeeded calling updateWorkingDirectory."

                                                        // Save the new Grace Status.
                                                        do!
                                                            applyBranchSwitchLocalState
                                                                (fun () -> writeGraceStatusFile selected)
                                                                (fun () ->
                                                                    let configuration = Current()
                                                                    configuration.BranchId <- newBranch.BranchId
                                                                    configuration.BranchName <- newBranch.BranchName
                                                                    updateConfigurationForCommand configuration)
                                                                (fun () -> upsertObjectCache selected.Index.Values)

                                                        t |> setProgressTaskValue showOutput 100.0
                                                    })

                                        match workingTreeUpdateResult with
                                        | Error error -> return Error error
                                        | Ok() ->
                                            newGraceStatus <- selected
                                            rootDirectoryId <- newGraceStatus.RootDirectoryId
                                            rootDirectorySha256Hash <- newGraceStatus.RootDirectorySha256Hash
                                            directoryIdsInNewGraceStatus <- newGraceStatus.Index.Keys.ToHashSet()

                                            if parseResult |> verbose then
                                                logToAnsiConsole Colors.Verbose $"About to exit updateWorkingDirectory."

                                            return Ok(showOutput, parseResult, parameters, newBranch, $"Save created after branch switch.")
                                    else
                                        return Error(GraceError.Create $"Failed downloading files from object storage." (parseResult |> getCorrelationId))
                                | Error error ->
                                    if parseResult |> verbose then
                                        logToAnsiConsole Colors.Verbose $"Failed retrieving directory versions for switch."

                                    logToAnsiConsole Colors.Error $"{error}"
                                    return Error(GraceError.Create $"{error}" (parseResult |> getCorrelationId))
                        }

                    /// Continues with the Branch already read under the workflow lease.
                    let continueSwitch (progressTasks: ProgressTask array) state =
                        task {
                            let! result =
                                readGraceStatusFile progressTasks[1] state
                                >>=! scanForDifferences progressTasks[2]
                                >>=! getNewGraceStatusAndDirectoryVersions progressTasks[3]
                                >>=! uploadChangedFilesToObjectStorage progressTasks[4]
                                >>=! uploadNewDirectoryVersions progressTasks[5]
                                >>=! createSaveReference progressTasks[6]
                                >>=! sealSaveAdmission progressTasks[6]
                                >>=! getVersionToSwitchTo progressTasks[7]
                                >>=! updateWorkingDirectory progressTasks[8]
                                >>=! createSaveReference progressTasks[9]

                            match result with
                            | Ok _ -> return 0
                            | Error error -> return reportSwitchError parseResult error
                        }

                    /// Use the second current Branch read to choose the workflow before any local changes.
                    let generateResult (progressTasks: ProgressTask array) =
                        task {
                            let! current =
                                (showOutput, parseResult, switchParameters) |> validateIncomingParameters
                                >>=! getCurrentBranch progressTasks[0]

                            match current with
                            | Error error -> return reportSwitchError parseResult error
                            | Ok((_, _, _, currentBranch) as state) ->
                                return!
                                    runSwitchAfterBranchRead
                                        resolvedReferenceTarget
                                        currentBranch
                                        (fun selected -> referenceSelectedHandler selected parseResult cancellationToken)
                                        (fun () -> continueSwitch progressTasks state)
                        }

                    if showOutput then
                        return!
                            progress
                                .Columns(progressColumns)
                                .StartAsync(fun progressContext ->
                                    task {
                                        let t0 =
                                            progressContext.AddTask($"[{Color.DodgerBlue1}]{UIString.getString GettingCurrentBranch}[/]", autoStart = false)

                                        let t1 = progressContext.AddTask($"[{Color.DodgerBlue1}]{UIString.getString ReadingGraceStatus}[/]", autoStart = false)

                                        let t2 =
                                            progressContext.AddTask(
                                                $"[{Color.DodgerBlue1}]{UIString.getString ScanningWorkingDirectory}[/]",
                                                autoStart = false
                                            )

                                        let t3 =
                                            progressContext.AddTask(
                                                $"[{Color.DodgerBlue1}]{UIString.getString CreatingNewDirectoryVersions}[/]",
                                                autoStart = false
                                            )

                                        let t4 = progressContext.AddTask($"[{Color.DodgerBlue1}]{UIString.getString UploadingFiles}[/]", autoStart = false)

                                        let t5 =
                                            progressContext.AddTask($"[{Color.DodgerBlue1}]{UIString.getString SavingDirectoryVersions}[/]", autoStart = false)

                                        let t6 =
                                            progressContext.AddTask($"[{Color.DodgerBlue1}]{UIString.getString CreatingSaveReference}[/]", autoStart = false)

                                        let t7 =
                                            progressContext.AddTask($"[{Color.DodgerBlue1}]{UIString.getString GettingLatestVersion}[/]", autoStart = false)

                                        let t8 =
                                            progressContext.AddTask(
                                                $"[{Color.DodgerBlue1}]{UIString.getString UpdatingWorkingDirectory}[/]",
                                                autoStart = false
                                            )

                                        let t9 =
                                            progressContext.AddTask($"[{Color.DodgerBlue1}]{UIString.getString CreatingSaveReference}[/]", autoStart = false)

                                        return! generateResult [| t0; t1; t2; t3; t4; t5; t6; t7; t8; t9 |]
                                    })
                    else
                        // If we're not showing output, we don't need to create the progress tasks.
                        return!
                            generateResult
                                [|
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                    emptyTask
                                |]
                with
                | ConfigurationWriteFailure ex ->
                    return renderOutput parseResult (GraceResult.Error(GraceError.Create ex.Message (parseResult |> getCorrelationId)))
                | ReferenceSwitchValidationFailure error ->
                    return renderOutput parseResult (GraceResult.Error(GraceError.Create error (getCorrelationId parseResult)))
                | ex ->
                    logToConsole $"{ExceptionResponse.Create ex}"
                    logToAnsiConsole Colors.Error (Markup.Escape($"{ExceptionResponse.Create ex}"))
                    logToAnsiConsole Colors.Important $"CorrelationId: {(parseResult |> getCorrelationId)}"
                    return -1
            }

        /// Creates the production switch action used by command registration.
        new() = Switch(None)

        /// Creates a switch action with action-boundary operations for behavioral routing tests.
        static member internal CreateForTests(operations: SwitchTestOperations) = Switch(Some operations)

        /// Runs the asynchronous switch action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            let sha256Hash = getSha256HashPrefix parseResult
            let blake3Hash = getBlake3HashPrefix parseResult
            let branchIdBeforeFinalization = Current().BranchId
            let requestedBranchId = parseResult.GetValue(Options.toBranchId)
            let requestedBranchName = parseResult.GetValue(Options.toBranchName)

            let hasBranchSelector =
                requestedBranchId <> Guid.Empty
                || not (String.IsNullOrWhiteSpace requestedBranchName)

            let hasReferenceSelector = parseResult.GetValue(Options.referenceId) <> Guid.Empty

            task {
                match!
                    match testOperations with
                    | Some operations -> operations.ResumePending cancellationToken
                    | None -> WorkingDirectoryUpdate.resumePendingReferenceFinalization cancellationToken
                with
                | Some outcome ->
                    let outcomeName, message, exitCode = projectHashSwitchOutcome outcome

                    let directoryVersionId =
                        match outcome with
                        | WorkingDirectoryUpdateContracts.Outcome.Updated receipt
                        | WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt
                        | WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(receipt, _) ->
                            WorkingDirectoryUpdateContracts.Receipt.target receipt
                            |> WorkingDirectoryUpdateContracts.Target.rootDirectoryVersionId
                        | WorkingDirectoryUpdateContracts.Outcome.Rejected _
                        | WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete _ -> DirectoryVersionId.Empty

                    let branchId =
                        try
                            Current().BranchId
                        with _ ->
                            branchIdBeforeFinalization

                    let output = referenceSwitchOutput outcomeName message branchId directoryVersionId

                    if parseResult |> isOutputFormat OutputFormat.Json then
                        AnsiConsole.Write(JsonText(serialize output))
                    else
                        let suffix = if String.IsNullOrWhiteSpace message then String.Empty else $" {message}"
                        logToConsole $"Branch working directory {outcomeName}: persisted Reference finalization.{suffix}"

                    return exitCode
                | None when hasBranchSelector && hasReferenceSelector ->
                    let error = GraceError.Create "Branch switch cannot combine a Branch selector with a Reference selector." (getCorrelationId parseResult)

                    return renderOutput parseResult (GraceResult.Error error)
                | None ->
                    let isExactBranchSelector =
                        hasBranchSelector
                        && not hasReferenceSelector
                        && String.IsNullOrWhiteSpace sha256Hash
                        && String.IsNullOrWhiteSpace blake3Hash

                    let isExactReferenceSelector =
                        hasReferenceSelector
                        && not hasBranchSelector
                        && String.IsNullOrWhiteSpace sha256Hash
                        && String.IsNullOrWhiteSpace blake3Hash

                    /// Resolves the current Branch capability that selects the established Reference WDU route.
                    let resolveReferenceRoute () =
                        let configuration = Current()

                        let parameters =
                            GetBranchParameters(
                                OwnerId = $"{configuration.OwnerId}",
                                OrganizationId = $"{configuration.OrganizationId}",
                                RepositoryId = $"{configuration.RepositoryId}",
                                BranchId = $"{configuration.BranchId}",
                                CorrelationId = getCorrelationId parseResult
                            )

                        match testOperations with
                        | Some operations -> operations.ResolveReferenceRoute parameters
                        | None ->
                            task {
                                let! result = Branch.Get parameters

                                return
                                    result
                                    |> Result.map (fun value -> Some(referenceOnlySwitchRoute value.ReturnValue.SaveEnabled))
                            }

                    /// Selects a Branch by ID precedence or name and binds its exact latest Reference once.
                    let resolveBranchSelector () =
                        let configuration = Current()

                        let parameters =
                            GetBranchParameters(
                                OwnerId = $"{configuration.OwnerId}",
                                OrganizationId = $"{configuration.OrganizationId}",
                                RepositoryId = $"{configuration.RepositoryId}",
                                BranchId = (if requestedBranchId = Guid.Empty then String.Empty else $"{requestedBranchId}"),
                                BranchName = (if requestedBranchId = Guid.Empty then requestedBranchName else String.Empty),
                                CorrelationId = getCorrelationId parseResult
                            )

                        match testOperations with
                        | Some operations -> operations.ResolveBranchSelector parameters
                        | None ->
                            task {
                                let! result = Branch.Get parameters

                                return
                                    result
                                    |> Result.bind (fun value ->
                                        tryCreateBranchSelectorReferenceTarget
                                            configuration.OwnerId
                                            configuration.OrganizationId
                                            configuration.RepositoryId
                                            requestedBranchId
                                            requestedBranchName
                                            value.ReturnValue
                                        |> Result.mapError (fun error -> GraceError.Create error (getCorrelationId parseResult)))
                            }

                    let! referenceSelection =
                        task {
                            if isExactBranchSelector then
                                match! resolveBranchSelector () with
                                | Error error -> return Error error
                                | Ok target ->
                                    let! route = resolveReferenceRoute ()

                                    return route |> Result.map (fun value -> Some target, value)
                            elif isExactReferenceSelector then
                                let target = { ReferenceId = parseResult.GetValue(Options.referenceId); SelectedBranchId = None }

                                let! route = resolveReferenceRoute ()

                                return route |> Result.map (fun value -> Some target, value)
                            else
                                return Ok(None, None)
                        }

                    match referenceSelection with
                    | Error error -> return renderOutput parseResult (GraceResult.Error error)
                    | Ok(referenceTarget, referenceRoute) ->
                        match classifyHashSelectedSwitch sha256Hash blake3Hash hasBranchSelector hasReferenceSelector with
                        | Ok true -> return! hashSelectedDirectoryVersionHandler parseResult cancellationToken
                        | Error message ->
                            let error = GraceError.Create message (getCorrelationId parseResult)
                            return renderOutput parseResult (GraceResult.Error error)
                        | Ok false when referenceRoute = Some ReferenceWithoutSave ->
                            let target =
                                referenceTarget
                                |> Option.defaultWith (fun () -> invalidOp "Reference route requires an exact target.")

                            match testOperations with
                            | Some operations -> return! operations.RunReferenceWithoutSave target parseResult cancellationToken
                            | None -> return! referenceSelectedHandler target parseResult cancellationToken
                        | Ok false ->
                            match testOperations with
                            | Some operations when referenceRoute = Some ReferenceWithSave ->
                                let target =
                                    referenceTarget
                                    |> Option.defaultWith (fun () -> invalidOp "Reference route requires an exact target.")

                                return! operations.RunReferenceWithSave target parseResult cancellationToken
                            | Some operations -> return! operations.RunLegacy parseResult cancellationToken
                            | None ->
                                return!
                                    task {
                                        let updateMarkerFileName = updateInProgressFileName ()
                                        let switchLeaseFileName = branchSwitchWorkflowLeaseFileName updateMarkerFileName
                                        let switchLeaseText = $"`grace switch` workflow lease. Lease: {Guid.NewGuid():N}"

                                        if parseResult |> verbose then
                                            printParseResult parseResult

                                        let preflightOperations =
                                            {
                                                UpdateMarkerExists = fun () -> File.Exists(updateMarkerFileName)
                                                InspectWatchStatus = inspectGraceWatchStatus
                                                ReadPendingJournalSummary =
                                                    fun () ->
                                                        Grace.CLI.LocalStateDb.readWatchJournalPendingWorkSummaryForTransitionCheck (Current().GraceStatusFile)
                                            }

                                        let! switchResult =
                                            runBranchSwitchWorkflowWithLease
                                                preflightOperations
                                                (getCorrelationId parseResult)
                                                switchLeaseFileName
                                                switchLeaseText
                                                (fun () ->
                                                    task {
                                                        let switchParameters = SwitchParameters()

                                                        match referenceTarget, referenceRoute with
                                                        | Some target, Some ReferenceWithSave -> switchParameters.ReferenceId <- $"{target.ReferenceId}"
                                                        | _ ->
                                                            if requestedBranchId <> Guid.Empty then
                                                                switchParameters.ToBranchId <- $"{requestedBranchId}"

                                                            switchParameters.ToBranchName <- requestedBranchName

                                                            let referenceId = parseResult.GetValue(Options.referenceId)

                                                            if referenceId <> Guid.Empty then
                                                                switchParameters.ReferenceId <- $"{referenceId}"

                                                            switchParameters.Sha256Hash <- sha256Hash
                                                            switchParameters.Blake3Hash <- blake3Hash

                                                        let! result =
                                                            switchHandler
                                                                parseResult
                                                                switchParameters
                                                                (if referenceRoute = Some ReferenceWithSave then referenceTarget else None)
                                                                cancellationToken

                                                        return result
                                                    })

                                        match switchResult with
                                        | Error error ->
                                            if parseResult |> verbose then
                                                AnsiConsole.MarkupLine($"[{Colors.Error}]{Markup.Escape(error.ToString())}[/]")
                                            else
                                                AnsiConsole.MarkupLine($"[{Colors.Error}]{Markup.Escape(error.Error)}[/]")

                                            return -1
                                        | Ok result -> return result
                                    }
            }

    /// Routes the rebase command from parsed options through validation, the SDK call, and result rendering.
    let rebaseHandler (graceIds: GraceIds) (graceStatus: GraceStatus) (referenceId: ReferenceId) =
        task {
            // --------------------------------------------------------------------------------------------------------------------------------------
            // Algorithm:
            //
            // Get a diff between the promotion from the parent branch that the current branch is based on, and the latest promotion from the parent branch.
            //   These are the changes that we expect to apply to the current branch.
            //
            // Get a diff between the latest reference on this branch and the promotion that it's based on from the parent branch.
            //   This will be what's changed in the current branch since it was last rebased.
            //
            // If a file has changed in the first diff, but not in the second diff, cool, we can automatically copy them.
            // If a file has changed in the second diff, but not in the first diff, cool, we can keep those changes.
            // If a file has changed in both, we have a promotion conflict, so we'll call an LLM to suggest a resolution.
            //
            // Then we call Branch.Rebase() to actually record the update.
            // --------------------------------------------------------------------------------------------------------------------------------------

            logToAnsiConsole Colors.Verbose $"In Branch.CLI.rebaseHandler: GraceIds:{Environment.NewLine}{serialize graceIds}"

            // First, get the current branchDto so we have the latest promotion that it's based on.
            let branchGetParameters =
                GetBranchParameters(
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    BranchId = graceIds.BranchIdString,
                    BranchName = graceIds.BranchName,
                    CorrelationId = graceIds.CorrelationId
                )

            match! Branch.Get(branchGetParameters) with
            | Ok returnValue ->
                let branchDto = returnValue.ReturnValue

                // Now, get the parent branch information so we have its latest promotion.
                match! Branch.GetParentBranch(branchGetParameters) with
                | Ok returnValue ->
                    let parentBranchDto = returnValue.ReturnValue

                    if branchDto.BasedOn.ReferenceId = parentBranchDto.LatestPromotion.ReferenceId then
                        AnsiConsole.MarkupLine("The current branch is already based on the latest promotion in the parent branch.")

                        AnsiConsole.MarkupLine("Run `grace status` to see more.")
                        return 0
                    else
                        // Now, get ReferenceDtos for current.BasedOn and parent.LatestPromotion so we have their DirectoryId's.
                        let latestCommit = branchDto.LatestCommit
                        let parentLatestPromotion = parentBranchDto.LatestPromotion
                        let basedOn = branchDto.BasedOn

                        // Get the latest reference from the current branch.
                        let getReferencesParameters =
                            Parameters.Branch.GetReferencesParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                BranchId = graceIds.BranchIdString,
                                MaxCount = 1,
                                CorrelationId = graceIds.CorrelationId
                            )
                        //logToAnsiConsole Colors.Verbose $"getReferencesParameters: {getReferencesParameters |> serialize)}"
                        match! Branch.GetReferences(getReferencesParameters) with
                        | Ok returnValue ->
                            let latestReference =
                                if returnValue.ReturnValue.Count() > 0 then
                                    returnValue.ReturnValue.First()
                                else
                                    ReferenceDto.Default
                            //logToAnsiConsole Colors.Verbose $"latestReference: {serialize latestReference}"
                            // Now we have all of the references we need, so we have DirectoryId's to do diffs with.

                            let! (diffs, errors) =
                                task {
                                    if basedOn.DirectoryId <> DirectoryVersionId.Empty then
                                        // First diff: parent promotion that current branch is based on vs. parent's latest promotion.
                                        let diffParameters =
                                            Parameters.Diff.GetDiffParameters(
                                                OwnerId = graceIds.OwnerIdString,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                RepositoryId = $"{branchDto.RepositoryId}",
                                                DirectoryVersionId1 = basedOn.DirectoryId,
                                                DirectoryVersionId2 = parentLatestPromotion.DirectoryId,
                                                CorrelationId = graceIds.CorrelationId
                                            )
                                        //logToAnsiConsole Colors.Verbose $"First diff: {Markup.Escape(serialize diffParameters)}"
                                        let! firstDiff = Diff.GetDiff(diffParameters)

                                        // Second diff: latest reference on current branch vs. parent promotion that current branch is based on.
                                        let diffParameters =
                                            Parameters.Diff.GetDiffParameters(
                                                OwnerId = graceIds.OwnerIdString,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                RepositoryId = $"{branchDto.RepositoryId}",
                                                DirectoryVersionId1 = latestReference.DirectoryId,
                                                DirectoryVersionId2 = basedOn.DirectoryId,
                                                CorrelationId = graceIds.CorrelationId
                                            )
                                        //logToAnsiConsole Colors.Verbose $"Second diff: {Markup.Escape(serialize diffParameters)}"
                                        let! secondDiff = Diff.GetDiff(diffParameters)

                                        let returnValue = Result.partition [ firstDiff; secondDiff ]

                                        return returnValue
                                    else
                                        // This should only happen when first creating a repository, when main has no promotions.
                                        // Only one diff possible: latest reference on current branch vs. parent's latest promotion.
                                        let diffParameters =
                                            Parameters.Diff.GetDiffParameters(
                                                OwnerId = graceIds.OwnerIdString,
                                                OrganizationId = graceIds.OrganizationIdString,
                                                RepositoryId = $"{branchDto.RepositoryId}",
                                                DirectoryVersionId1 = latestReference.DirectoryId,
                                                DirectoryVersionId2 = parentLatestPromotion.DirectoryId,
                                                CorrelationId = graceIds.CorrelationId
                                            )
                                        //logToAnsiConsole Colors.Verbose $"Initial diff: {Markup.Escape(serialize diffParameters)}"
                                        let! diff = Diff.GetDiff(diffParameters)
                                        let returnValue = Result.partition [ diff ]
                                        return returnValue
                                }

                            // So, right now, if repo just created, and BasedOn is empty, we'll have a single diff.
                            // That fails a few lines below here.
                            // Have to decide what to do in this case.

                            if errors.Count() = 0 then
                                // Yay! We have our two diffs.
                                let diff1 = diffs[0].ReturnValue
                                let diff2 = diffs[1].ReturnValue

                                let filesToDownload = List<FileSystemDifference>()

                                // Identify which files have been changed in the first diff, but not in the second diff.
                                //   We can just download and copy these files into place in the working directory.
                                for fileDifference in diff1.Differences do
                                    if
                                        not
                                        <| diff2.Differences.Any(fun d -> d.RelativePath = fileDifference.RelativePath)
                                    then
                                        // Copy different file version into place - similar to how we do it for switch
                                        filesToDownload.Add(fileDifference)

                                let getParentLatestPromotionDirectoryParameters =
                                    Parameters.DirectoryVersion.GetParameters(
                                        OwnerId = $"{branchDto.OwnerId}",
                                        OrganizationId = $"{branchDto.OrganizationId}",
                                        RepositoryId = $"{branchDto.RepositoryId}",
                                        DirectoryVersionId = $"{parentLatestPromotion.DirectoryId}",
                                        CorrelationId = graceIds.CorrelationId
                                    )

                                let getLatestReferenceDirectoryParameters =
                                    Parameters.DirectoryVersion.GetParameters(
                                        OwnerId = $"{branchDto.OwnerId}",
                                        OrganizationId = $"{branchDto.OrganizationId}",
                                        RepositoryId = $"{branchDto.RepositoryId}",
                                        DirectoryVersionId = $"{latestReference.DirectoryId}",
                                        CorrelationId = graceIds.CorrelationId
                                    )

                                // Get the directory versions for the parent promotion that we're rebasing on, and the latest reference.
                                let! d1 = DirectoryVersion.GetDirectoryVersionsRecursive(getParentLatestPromotionDirectoryParameters)

                                let! d2 = DirectoryVersion.GetDirectoryVersionsRecursive(getLatestReferenceDirectoryParameters)

                                /// Indexes directory-version file entries by repository-relative path for switch/rebase comparisons.
                                let createFileVersionLookupDictionary (directoryVersionDtos: IEnumerable<DirectoryVersionDto>) =
                                    let lookup = Dictionary<RelativePath, LocalFileVersion>(StringComparer.OrdinalIgnoreCase)

                                    directoryVersionDtos
                                    |> Seq.map (fun dv -> dv.DirectoryVersion)
                                    |> Seq.map (fun dv -> confirmedLocalDirectoryVersion dv (dv.CreatedAt.ToDateTimeUtc()))
                                    |> Seq.map (fun dv -> dv.Files)
                                    |> Seq.concat
                                    |> Seq.iter (fun file ->
                                        //logToConsole $"In Branch.CLI.createFileVersionLookupDictionary: Adding to lookup: {file.RelativePath}."
                                        lookup.TryAdd(file.RelativePath, file) |> ignore)

                                    //lookup.GetAlternateLookup()
                                    lookup

                                let (directories, errors) = Result.partition [ d1; d2 ]

                                if errors.Count() = 0 then
                                    let parentLatestPromotionDirectoryVersions = directories[0].ReturnValue
                                    let latestReferenceDirectoryVersions = directories[1].ReturnValue

                                    let parentLatestPromotionLookup = createFileVersionLookupDictionary parentLatestPromotionDirectoryVersions

                                    let latestReferenceLookup = createFileVersionLookupDictionary latestReferenceDirectoryVersions

                                    // Get the specific FileVersions for those files from the contents of the parent's latest promotion.
                                    let fileVersionsToDownload =
                                        filesToDownload
                                        |> Seq.where (fun fileToDownload -> parentLatestPromotionLookup.ContainsKey($"{fileToDownload.RelativePath}"))
                                        |> Seq.map (fun fileToDownload -> parentLatestPromotionLookup[$"{fileToDownload.RelativePath}"])
                                    //logToAnsiConsole Colors.Verbose $"fileVersionsToDownload: {fileVersionsToDownload.Count()}"
                                    //for f in fileVersionsToDownload do
                                    //    logToAnsiConsole Colors.Verbose  $"relativePath: {f.RelativePath}"

                                    // Download those FileVersions from object storage, and copy them into the working directory.
                                    let getDownloadUriParameters =
                                        Storage.GetDownloadUriParameters(
                                            OwnerId = graceIds.OwnerIdString,
                                            OrganizationId = graceIds.OrganizationIdString,
                                            RepositoryId = graceIds.RepositoryIdString,
                                            ReferenceId = parentLatestPromotion.ReferenceId,
                                            CorrelationId = graceIds.CorrelationId
                                        )

                                    match! downloadFilesFromObjectStorage getDownloadUriParameters fileVersionsToDownload graceIds.CorrelationId with
                                    | Error error ->
                                        // Rebase hasn't applied the parent's changes, updated Grace Status or created a Reference, so the user can run it again.
                                        logToAnsiConsole Colors.Error error
                                        return -1
                                    | Ok _ ->
                                        //logToAnsiConsole Colors.Verbose $"Succeeded in downloadFilesFromObjectStorage."
                                        fileVersionsToDownload
                                        |> Seq.iter (fun file ->
                                            // Delete the existing file in the working directory.
                                            File.Delete(file.FullName)
                                            // Copy the version from the object cache to the working directory.
                                            File.Copy(file.FullObjectPath, file.FullName))

                                        //logToAnsiConsole Colors.Verbose $"Copied files into place."

                                        // If a file has changed in the second diff, but not in the first diff, cool, we can keep those changes, nothing to be done.

                                        // If a file has changed in both, we have to check the two diffs at the line-level to see if there are any conflicts.
                                        let mutable potentialPromotionConflicts = false

                                        for diff1Difference in diff1.Differences do
                                            let diff2DifferenceQuery =
                                                diff2.Differences.Where(fun d ->
                                                    d.RelativePath = diff1Difference.RelativePath
                                                    && d.FileSystemEntryType = FileSystemEntryType.File
                                                    && d.DifferenceType = DifferenceType.Change)

                                            if diff2DifferenceQuery.Count() = 1 then
                                                // We have a file that's changed in both diffs.
                                                let diff2Difference = diff2DifferenceQuery.First()

                                                // Check the paired file hashes; if they're identical, ignore the file.
                                                //let fileVersion1 = parentLatestPromotionLookup[$"{diff1Difference.RelativePath}"]
                                                let fileVersion1 =
                                                    parentLatestPromotionLookup.FirstOrDefault(fun kvp -> kvp.Key = $"{diff1Difference.RelativePath}")
                                                //let fileVersion2 = latestReferenceLookup[$"{diff2Difference.RelativePath}"]
                                                let fileVersion2 = latestReferenceLookup.FirstOrDefault(fun kvp -> kvp.Key = $"{diff2Difference.RelativePath}")

                                                if not (fileContentHashesMatch fileVersion1.Value fileVersion2.Value) then
                                                    // Compare them at a line level; if there are no overlapping lines, we can just modify the working-directory version.
                                                    // ...
                                                    // For now, we're just going to show a message.
                                                    AnsiConsole.MarkupLine(
                                                        $"[{Colors.Important}]Potential promotion conflict: file {diff1Difference.RelativePath} has been changed in both the latest promotion, and in the current branch.[/]"
                                                    )

                                                    AnsiConsole.MarkupLine(
                                                        $"[{Colors.Important}]fileVersion1.Sha256Hash: {fileVersion1.Value.Sha256Hash}; fileVersion1.LastWriteTimeUTC: {fileVersion1.Value.LastWriteTimeUtc}.[/]"
                                                    )

                                                    AnsiConsole.MarkupLine(
                                                        $"[{Colors.Important}]fileVersion2.Sha256Hash: {fileVersion2.Value.Sha256Hash}; fileVersion2.LastWriteTimeUTC: {fileVersion2.Value.LastWriteTimeUtc}.[/]"
                                                    )

                                                    potentialPromotionConflicts <- true

                                        /// Create new directory versions and updates Grace Status with them.
                                        let getNewGraceStatusAndDirectoryVersions
                                            (showOutput, graceStatus, currentBranch: BranchDto, differences: IEnumerable<FileSystemDifference>)
                                            =
                                            task {
                                                if differences.Count() > 0 then
                                                    let! (updatedGraceStatus, newDirectoryVersions) =
                                                        getNewGraceStatusAndDirectoryVersions graceStatus differences

                                                    return Ok(updatedGraceStatus, newDirectoryVersions)
                                                else
                                                    return Ok(graceStatus, List<LocalDirectoryVersion>())
                                            }

                                        /// Upload new DirectoryVersion records to the server.
                                        let uploadNewDirectoryVersions (currentBranch: BranchDto) (newDirectoryVersions: List<LocalDirectoryVersion>) =
                                            task {
                                                if currentBranch.SaveEnabled && newDirectoryVersions.Any() then
                                                    let saveParameters = SaveDirectoryVersionsParameters(BranchId = string currentBranch.BranchId)
                                                    saveParameters.OwnerId <- graceIds.OwnerIdString
                                                    saveParameters.OrganizationId <- graceIds.OrganizationIdString
                                                    saveParameters.RepositoryId <- graceIds.RepositoryIdString
                                                    saveParameters.CorrelationId <- graceIds.CorrelationId

                                                    saveParameters.DirectoryVersions <- newDirectoryVersions.Select(fun dv -> dv.ToDirectoryVersion).ToList()

                                                    match! DirectoryVersion.SaveDirectoryVersions saveParameters with
                                                    | Ok returnValue -> return Ok()
                                                    | Error error -> return Error error
                                                else
                                                    return Ok()
                                            }

                                        if not <| potentialPromotionConflicts then
                                            // Yay! No promotion conflicts.
                                            let mutable newGraceStatus = graceStatus

                                            // Update the GraceStatus file with the new file versions (and therefore new LocalDirectoryVersion's) we just put in place.
                                            // filesToDownload is, conveniently, the list of files we're changing in the rebase.
                                            match! getNewGraceStatusAndDirectoryVersions (true, graceStatus, branchDto, filesToDownload) with
                                            | Ok(updatedGraceStatus, newDirectoryVersions) ->
                                                // Ensure that previous DirectoryVersions for a given path are deleted from GraceStatus.
                                                newDirectoryVersions
                                                |> Seq.iter (fun localDirectoryVersion ->
                                                    let directoryVersionsWithSameRelativePath =
                                                        updatedGraceStatus.Index.Values.Where(fun dv -> dv.RelativePath = localDirectoryVersion.RelativePath)

                                                    if directoryVersionsWithSameRelativePath.Count() > 1 then
                                                        // Delete all but the most recent DirectoryVersion for this path.
                                                        directoryVersionsWithSameRelativePath
                                                        |> Seq.where (fun dv -> dv.DirectoryVersionId <> localDirectoryVersion.DirectoryVersionId)
                                                        |> Seq.iter (fun dv ->
                                                            let mutable localDirectoryVersion = LocalDirectoryVersion.Default

                                                            updatedGraceStatus.Index.Remove(dv.DirectoryVersionId, &localDirectoryVersion)
                                                            |> ignore))

                                                let! result = uploadNewDirectoryVersions branchDto newDirectoryVersions
                                                do! writeGraceStatusFile updatedGraceStatus
                                                do! updateGraceWatchInterprocessFilePreservingLiveWorkState updatedGraceStatus None
                                                newGraceStatus <- updatedGraceStatus

                                            | Error error -> logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))

                                            // Create a save reference to mark the state of the branch after rebase.
                                            let rootDirectoryVersion = getRootDirectoryVersion newGraceStatus

                                            let saveReferenceParameters =
                                                Parameters.Branch.CreateReferenceParameters(
                                                    OwnerId = graceIds.OwnerIdString,
                                                    OrganizationId = graceIds.OrganizationIdString,
                                                    RepositoryId = graceIds.RepositoryIdString,
                                                    BranchId = graceIds.BranchIdString,
                                                    ReferenceId = ReferenceId.NewGuid(),
                                                    Sha256Hash = rootDirectoryVersion.Sha256Hash,
                                                    Blake3Hash = rootDirectoryVersion.Blake3Hash,
                                                    DirectoryVersionId = rootDirectoryVersion.DirectoryVersionId,
                                                    Message =
                                                        $"Save after rebase from {parentBranchDto.BranchName}; {getShortSha256Hash parentLatestPromotion.Sha256Hash} - {parentLatestPromotion.ReferenceText}."
                                                )

                                            match! Branch.Save(saveReferenceParameters) with
                                            | Ok returnValue ->
                                                // Add a rebase event to the branch.
                                                let rebaseParameters =
                                                    Parameters.Branch.RebaseParameters(
                                                        OwnerId = graceIds.OwnerIdString,
                                                        OrganizationId = graceIds.OrganizationIdString,
                                                        RepositoryId = graceIds.RepositoryIdString,
                                                        BranchId = graceIds.BranchIdString,
                                                        ReferenceId = referenceId,
                                                        BasedOn = parentLatestPromotion.ReferenceId
                                                    )

                                                match! Branch.Rebase(rebaseParameters) with
                                                | Ok returnValue ->
                                                    AnsiConsole.MarkupLine($"[{Colors.Important}]Rebase succeeded.[/]")
                                                    return 0
                                                | Error error ->
                                                    logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                                                    return -1
                                            | Error error ->
                                                logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                                                return -1
                                        else
                                            AnsiConsole.MarkupLine(
                                                $"[{Colors.Highlighted}]A potential promotion conflict was detected. Rebase not successful.[/]"
                                            )

                                            return -1
                                else
                                    logToAnsiConsole Colors.Error (Markup.Escape($"{errors.First()}"))
                                    return -1
                            else
                                logToAnsiConsole Colors.Error (Markup.Escape($"{errors.First()}"))
                                return -1
                        | Error error ->
                            logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                            return -1
                | Error error ->
                    logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                    return -1
            | Error error ->
                logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                return -1
        }

    /// Runs Rebase with the working directory's status and the caller's ReferenceId.
    type Rebase internal (run: GraceIds -> ParseResult -> Task<int>) =
        inherit AsynchronousCommandLineAction()

        /// Reads local status before applying the parent Branch's changes.
        new() =
            Rebase(fun graceIds parseResult ->
                task {
                    let! graceStatus = readGraceStatusFile ()
                    return! rebaseHandler graceIds graceStatus (getOrCreateReferenceId parseResult)
                })

        /// Check the Branch and its parents before creating the Watch marker or reading local status.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let current = Current()
                let ids = getNormalizedIdsAndNames parseResult

                /// An explicit name clears the implicit ID. When both are supplied, both must match.
                let matches idOption (id, name) (configuredId, configuredName) =
                    (isOptionResultImplicit parseResult idOption || id = configuredId)
                    && (isNull name
                        || String.Equals(name, configuredName, StringComparison.OrdinalIgnoreCase))

                let matchesConfiguration =
                    matches OptionName.OwnerId (ids.OwnerId, ids.OwnerName) (current.OwnerId, current.OwnerName)
                    && matches OptionName.OrganizationId (ids.OrganizationId, ids.OrganizationName) (current.OrganizationId, current.OrganizationName)
                    && matches OptionName.RepositoryId (ids.RepositoryId, ids.RepositoryName) (current.RepositoryId, current.RepositoryName)
                    && matches OptionName.BranchId (ids.BranchId, ids.BranchName) (current.BranchId, current.BranchName)

                if current.BranchId = BranchId.Empty || not matchesConfiguration then
                    let error =
                        GraceError.Create
                            "Rebase requires the configured Branch, Repository, Organization and Owner. Switch to the Branch you want to rebase first."
                            ids.CorrelationId

                    return renderOutput parseResult (GraceResult.Error error)
                else
                    // A name alone leaves the normalized ID empty. Save and Rebase both need the configured ID.
                    let graceIds = { ids with BranchId = current.BranchId; BranchIdString = string current.BranchId }
                    let marker = updateInProgressFileName ()

                    try
                        if parseResult |> verbose then
                            printParseResult parseResult

                        do! File.WriteAllTextAsync(marker, "`grace rebase` is in progress.")
                        return! run graceIds parseResult
                    finally
                        if File.Exists(marker) then
                            File.Delete(marker)
            }

    /// Models parent branch references state values passed between the parser and branch handlers.
    type ParentBranchReferencesState =
        | NoParentBranch
        | References of ReferenceDto array
        | FetchError of GraceError

    /// Classifies the strict parent lookup result for status rendering while preserving valid parentless branches.
    let internal classifyParentBranchForStatus parentBranchResult =
        match parentBranchResult with
        | Ok parentBranchReturnValue -> Ok parentBranchReturnValue.ReturnValue
        | Error error when error.Error = BranchError.getErrorMessage BranchError.ParentBranchDoesNotExist -> Ok BranchDto.Default
        | Error error -> Error error

    /// Reads parent branch references state from ParseResult, local configuration, or Grace ids.
    let private getParentBranchReferencesState (graceIds: GraceIds) (branchDto: BranchDto) =
        if branchDto.ParentBranchId <> Constants.DefaultParentBranchId then
            let getParentBranchReferencesParameters =
                GetReferencesParameters(
                    BranchId = $"{branchDto.ParentBranchId}",
                    OwnerId = $"{branchDto.OwnerId}",
                    OrganizationId = $"{branchDto.OrganizationId}",
                    RepositoryId = $"{branchDto.RepositoryId}",
                    MaxCount = 5,
                    CorrelationId = graceIds.CorrelationId
                )

            task {
                let! parentBranchReferencesResult = Branch.GetReferences(getParentBranchReferencesParameters)

                return
                    match parentBranchReferencesResult with
                    | Ok returnValue -> References returnValue.ReturnValue
                    | Error error -> FetchError error
            }
        else
            Task.FromResult NoParentBranch

    /// Renders branch status results only when the selected output mode includes human-readable console text.
    let private renderBranchStatus
        (parseResult: ParseResult)
        (branchDto: BranchDto)
        (parentBranchDto: BranchDto)
        (mostRecentReferences: ReferenceDto array)
        (parentBranchReferencesState: ParentBranchReferencesState)
        =
        let horizontalLineChar = "-"
        let separator = "-"

        // Now that I have the current and parent branch, I can get the details for the latest
        // promotion, latest commit, latest checkpoint, and latest save.
        let latestSave = branchDto.LatestSave
        let latestCheckpoint = branchDto.LatestCheckpoint
        let latestCommit = branchDto.LatestCommit
        let latestParentBranchPromotion = parentBranchDto.LatestPromotion
        let basedOn = branchDto.BasedOn

        let longestAgoLength =
            [
                latestSave
                latestCheckpoint
                latestCommit
                latestParentBranchPromotion
                basedOn
            ]
            |> Seq.map (fun b -> (ago b.CreatedAt).Length)
            |> Seq.max

        /// Coordinates aligned behavior for this CLI command path.
        let aligned (s: string) =
            let space = " "
            $"{String.replicate (longestAgoLength - s.Length) space}{s}"

        /// Coordinates permissions behavior for this CLI command path.
        let permissions (branchDto: BranchDto) =
            let sb = stringBuilderPool.Get()

            try
                if branchDto.PromotionEnabled then
                    sb.Append("Promotion/") |> ignore

                if branchDto.CommitEnabled then
                    sb.Append("Commit/") |> ignore

                if branchDto.CheckpointEnabled then
                    sb.Append("Checkpoint/") |> ignore

                if branchDto.SaveEnabled then
                    sb.Append("Save/") |> ignore

                if branchDto.TagEnabled then
                    sb.Append("Tag/") |> ignore

                if branchDto.ExternalEnabled then
                    sb.Append("External/") |> ignore

                if sb.Length > 0 && sb[sb.Length - 1] = '/' then
                    sb.Remove(sb.Length - 1, 1) |> ignore

                sb.ToString()
            finally
                if not <| isNull sb then
                    stringBuilderPool.Return(sb)

        let ownerLabel = Utilities.getLocalizedString Text.StringResourceName.Owner
        let organizationLabel = Utilities.getLocalizedString Text.StringResourceName.Organization
        let repositoryLabel = Utilities.getLocalizedString Text.StringResourceName.Repository
        let branchLabel = Utilities.getLocalizedString Text.StringResourceName.Branch

        let headerLength = ownerLabel.Length + organizationLabel.Length + repositoryLabel.Length + 6

        let column1 = TableColumn(String.replicate headerLength horizontalLineChar)

        let basedOnMessage =
            if
                branchDto.BasedOn.ReferenceId = parentBranchDto.LatestPromotion.ReferenceId
                || branchDto.ParentBranchId = Constants.DefaultParentBranchId
            then
                $"[{Colors.Added}]Based on latest promotion[/]"
            else
                $"[{Colors.Important}]Not based on latest promotion[/]"

        let referenceTable = (createReferenceTable parseResult mostRecentReferences).Expand()

        let ownerOrgRepoHeader =
            if parseResult |> verbose then
                $"[{Colors.Important}]{ownerLabel}:[/] {Current().OwnerName} [{Colors.Deemphasized}]{separator} {Current().OwnerId}[/] {separator} [{Colors.Important}]{organizationLabel}:[/] {Current().OrganizationName} [{Colors.Deemphasized}]{separator} {Current().OrganizationId}[/] {separator} [{Colors.Important}]{repositoryLabel}:[/] {Current().RepositoryName} [{Colors.Deemphasized}]{separator} {Current().RepositoryId}[/]"
            else
                $"[{Colors.Important}]{ownerLabel}:[/] {Current().OwnerName} {separator} [{Colors.Important}]{organizationLabel}:[/] {Current().OrganizationName} {separator} [{Colors.Important}]{repositoryLabel}:[/] {Current().RepositoryName}"

        let branchHeader =
            if parseResult |> verbose then
                $"[{Colors.Important}] {branchLabel}:[/] {branchDto.BranchName} [{Colors.Deemphasized}]{separator}[/] {basedOnMessage} [{Colors.Deemphasized}]{separator} Allows {permissions branchDto} {separator} {branchDto.BranchId} [/]"
            else
                $"[{Colors.Important}] {branchLabel}:[/] {branchDto.BranchName} [{Colors.Deemphasized}]{separator}[/] {basedOnMessage} [{Colors.Deemphasized}]{separator} Allows {permissions branchDto} [/]"

        let parentBranchHeader =
            if parseResult |> verbose then
                $"[{Colors.Important}] Parent branch:[/] {parentBranchDto.BranchName} [{Colors.Deemphasized}]{separator} Allows {permissions parentBranchDto} {separator} {parentBranchDto.BranchId} [/]"
            else
                $"[{Colors.Important}] Parent branch:[/] {parentBranchDto.BranchName} [{Colors.Deemphasized}]{separator} Allows {permissions parentBranchDto} [/]"

        let commitReferenceTable =
            let sortedReferences =
                [| latestCommit; latestCheckpoint |]
                |> Array.sortByDescending (fun r -> r.CreatedAt)

            (createReferenceTable parseResult sortedReferences).Expand()

        let outerTable = Table(Border = TableBorder.None, ShowHeaders = false).AddColumns(column1)

        let branchTable = Table(ShowHeaders = false, Border = TableBorder.None, Expand = true)

        branchTable
            .AddColumn(column1)
            .AddEmptyRow()
            .AddRow($"[{Colors.Important}] Most recent references:[/]")
            .AddRow(Padder(referenceTable).Padding(1, 0, 0, 0))
            .AddEmptyRow()
        |> ignore

        let branchPanel = Panel(branchTable, Expand = true)
        branchPanel.Header <- PanelHeader(branchHeader, Justify.Left)
        branchPanel.Border <- BoxBorder.Double

        outerTable.AddRow(branchPanel).AddEmptyRow() |> ignore

        match parentBranchReferencesState with
        | References parentBranchReferences ->
            let parentBranchReferencesTable = (createReferenceTable parseResult parentBranchReferences).Expand()

            let parentBranchTable = Table(ShowHeaders = false, Border = TableBorder.None, Expand = true)

            parentBranchTable
                .AddColumn(column1)
                .AddEmptyRow()
                .AddRow($"[{Colors.Important}] Most recent references:[/]")
                .AddRow(Padder(parentBranchReferencesTable).Padding(1, 0, 0, 0))
            |> ignore

            let parentBranchPanel = Panel(parentBranchTable, Expand = true)
            parentBranchPanel.Header <- PanelHeader(parentBranchHeader, Justify.Left)
            parentBranchPanel.Border <- BoxBorder.Double
            outerTable.AddRow(parentBranchPanel) |> ignore
        | FetchError error -> logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
        | NoParentBranch -> outerTable.AddRow($"[{Colors.Important}]Parent branch[/]: None") |> ignore

        outerTable.AddEmptyRow().AddRow(ownerOrgRepoHeader) |> ignore

        AnsiConsole.Write(outerTable)

        0

    /// Routes the status handler command from parsed options through validation, the SDK call, and result rendering.
    let private statusHandlerImpl (parseResult: ParseResult) =
        task {
            if parseResult |> verbose then
                printParseResult parseResult

            do! Auth.ensureAccessToken parseResult
            let graceIds = parseResult |> getNormalizedIdsAndNames

            // Show repo and branch names.
            let getParameters =
                GetBranchParameters(
                    OwnerId = graceIds.OwnerIdString,
                    OwnerName = graceIds.OwnerName,
                    OrganizationId = graceIds.OrganizationIdString,
                    OrganizationName = graceIds.OrganizationName,
                    RepositoryId = graceIds.RepositoryIdString,
                    RepositoryName = graceIds.RepositoryName,
                    BranchId = graceIds.BranchIdString,
                    BranchName = graceIds.BranchName,
                    CorrelationId = graceIds.CorrelationId
                )

            let! branchResult = Branch.Get(getParameters)
            let! parentBranchResult = Branch.GetParentBranch(getParameters)

            match branchResult, classifyParentBranchForStatus parentBranchResult with
            | Ok branchReturnValue, Ok parentBranchDto ->
                let branchDto = branchReturnValue.ReturnValue

                let getReferencesParameters =
                    Parameters.Branch.GetReferencesParameters(
                        BranchId = graceIds.BranchIdString,
                        BranchName = graceIds.BranchName,
                        OwnerId = graceIds.OwnerIdString,
                        OwnerName = graceIds.OwnerName,
                        OrganizationId = graceIds.OrganizationIdString,
                        OrganizationName = graceIds.OrganizationName,
                        RepositoryId = graceIds.RepositoryIdString,
                        RepositoryName = graceIds.RepositoryName,
                        MaxCount = 10,
                        CorrelationId = graceIds.CorrelationId
                    )

                let! referencesResult = Branch.GetReferences(getReferencesParameters)

                let mostRecentReferences =
                    match referencesResult with
                    | Ok returnValue -> returnValue.ReturnValue
                    | Error _ -> Array.Empty<ReferenceDto>()

                let! parentBranchReferencesState = getParentBranchReferencesState graceIds branchDto

                return renderBranchStatus parseResult branchDto parentBranchDto mostRecentReferences parentBranchReferencesState
            | Error error, _
            | _, Error error ->
                logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                return -1
        }

    /// Routes the status command from parsed options through validation, the SDK call, and result rendering.
    let private statusHandler (parseResult: ParseResult) =
        task {
            try
                match! WorkingDirectoryUpdate.Connect.describeUnfinishedFiltered (Current()) with
                | Some reason -> return renderOutput parseResult (Error(GraceError.Create reason (getCorrelationId parseResult)))
                | None when (Current()).FilteredReferenceId <> Guid.Empty ->
                    let! status = readGraceStatusFile ()
                    let! changes = scanForDifferences status
                    let correlation = getCorrelationId parseResult

                    if not (wasLastScanForDifferencesSuccessful ()) then
                        return renderOutput parseResult (Error(GraceError.Create "Could not scan the working directory." correlation))
                    else
                        let summary =
                            if changes.Count = 0 then
                                "No differences"
                            else
                                changes
                                |> Seq.map (fun change -> string change.RelativePath)
                                |> String.concat Environment.NewLine

                        if parseResult |> hasOutput && not (parseResult |> json) then
                            Console.WriteLine(summary)

                        return renderOutput parseResult (Ok(GraceReturnValue.Create summary correlation))
                | None -> return! statusHandlerImpl parseResult
            with
            | :? OperationCanceledException -> return 1
            | ex ->
                logToAnsiConsole Colors.Error (Markup.Escape($"{ExceptionResponse.Create ex}"))
                return -1
        }

    /// Executes the status command by binding ParseResult values to the SDK request and CLI output contract.
    type Status() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous status action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                let graceIds = parseResult |> getNormalizedIdsAndNames
                return! statusHandler parseResult
            }

    /// Routes the delete handler command from parsed options through validation, the SDK call, and result rendering.
    let private deleteHandlerImpl (parseResult: ParseResult) =
        if parseResult |> verbose then
            printParseResult parseResult

        let graceIds = parseResult |> getNormalizedIdsAndNames

        let validateIncomingParameters = parseResult |> CommonValidations

        match validateIncomingParameters with
        | Error error -> Task.FromResult(Error error)
        | Ok _ ->
            let force = parseResult.GetValue(Options.force)
            let reassignChildBranches = parseResult.GetValue(Options.reassignChildBranches)

            let newParentBranchId = parseResult.GetValue(Options.newParentBranchId) |> valueOrEmpty

            let newParentBranchName = parseResult.GetValue(Options.newParentBranchName) |> valueOrEmpty

            // Validate that --force and --reassign-child-branches are not both specified
            if force && reassignChildBranches then
                Task.FromResult(
                    Error(GraceError.Create (BranchError.getErrorMessage BranchError.CannotSpecifyBothForceAndReassignChildBranches) graceIds.CorrelationId)
                )
            else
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
                        Force = force,
                        ReassignChildBranches = reassignChildBranches,
                        NewParentBranchId = newParentBranchId,
                        NewParentBranchName = newParentBranchName,
                        CorrelationId = graceIds.CorrelationId
                    )

                if parseResult |> hasOutput then
                    progress
                        .Columns(progressColumns)
                        .StartAsync(fun progressContext ->
                            task {
                                let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                let! result = Branch.Delete(deleteParameters)
                                t0.Increment(100.0)
                                return result
                            })
                else
                    Branch.Delete(deleteParameters)

    /// Routes the delete command from parsed options through validation, the SDK call, and result rendering.
    let private deleteHandler (parseResult: ParseResult) =
        task {
            try
                return! deleteHandlerImpl parseResult
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
        }

    /// Executes the delete command by binding ParseResult values to the SDK request and CLI output contract.
    type Delete() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous delete action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let! result = deleteHandler parseResult
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    /// Routes the update parent branch command from parsed options through validation, the SDK call, and result rendering.
    let private updateParentBranchHandler (parseResult: ParseResult) =
        task {
            try
                if parseResult |> verbose then
                    printParseResult parseResult

                let graceIds = parseResult |> getNormalizedIdsAndNames

                let validateIncomingParameters = parseResult |> CommonValidations

                match validateIncomingParameters with
                | Ok _ ->
                    let newParentBranchId = parseResult.GetValue(Options.newParentBranchId) |> valueOrEmpty

                    let newParentBranchName = parseResult.GetValue(Options.newParentBranchName) |> valueOrEmpty

                    let updateParentBranchParameters =
                        Parameters.Branch.UpdateParentBranchParameters(
                            BranchId = graceIds.BranchIdString,
                            BranchName = graceIds.BranchName,
                            OwnerId = graceIds.OwnerIdString,
                            OwnerName = graceIds.OwnerName,
                            OrganizationId = graceIds.OrganizationIdString,
                            OrganizationName = graceIds.OrganizationName,
                            RepositoryId = graceIds.RepositoryIdString,
                            RepositoryName = graceIds.RepositoryName,
                            NewParentBranchId = newParentBranchId,
                            NewParentBranchName = newParentBranchName,
                            CorrelationId = graceIds.CorrelationId
                        )

                    if parseResult |> hasOutput then
                        return!
                            progress
                                .Columns(progressColumns)
                                .StartAsync(fun progressContext ->
                                    task {
                                        let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")

                                        let! result = Branch.UpdateParentBranch(updateParentBranchParameters)
                                        t0.Increment(100.0)
                                        return result
                                    })
                    else
                        return! Branch.UpdateParentBranch(updateParentBranchParameters)
                | Error error -> return Error error
            with ex ->
                return Error(GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
        }

    /// Executes the update parent branch command by binding ParseResult values to the SDK request and CLI output contract.
    type UpdateParentBranch() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous update parent branch action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Tasks.Task<int> =
            task {
                try
                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let! result = updateParentBranchHandler parseResult
                    return result |> renderOutput parseResult
                with ex ->
                    let graceError = GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)

                    return renderOutput parseResult (GraceResult.Error graceError)
            }

    //type UndeleteParameters() =
    //    inherit CommonParameters()
    //let private undeleteHandler (parseResult: ParseResult) (undeleteParameters: UndeleteParameters) =
    //    task {
    //        try
    //            if parseResult |> verbose then printParseResult parseResult
    //            let validateIncomingParameters = parseResult |> CommonValidations
    //            match validateIncomingParameters with
    //            | Ok _ ->
    //                let parameters = Parameters.Owner.UndeleteParameters(OwnerId = undeletecontext.OwnerId, OwnerName = undeletecontext.OwnerName, CorrelationId = undeletecontext.CorrelationId)
    //                if parseResult |> showOutput then
    //                    return! progress.Columns(progressColumns)
    //                            .StartAsync(fun progressContext ->
    //                            task {
    //                                let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
    //                                let! result = Owner.Undelete(parameters)
    //                                t0.Increment(100.0)
    //                                return result
    //                            })
    //                else
    //                    return! Owner.Undelete(parameters)
    //            | Error error -> return Error error
    //        with
    //            | ex -> return Error (GraceError.Create $"{ExceptionResponse.Create ex}" (parseResult |> getCorrelationId))
    //    }
    //let private Undelete =
    //    CommandHandler.Create(fun (parseResult: ParseResult) (undeleteParameters: UndeleteParameters) ->
    //        task {
    //            let! result = undeleteHandler parseResult undeleteParameters
    //            return result |> renderOutput parseResult
    //        })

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
        let branchCommand = new Command("branch", Description = "Create, change, or delete branch-level information.")

        branchCommand.Aliases.Add("br")

        // Add subcommands.
        let branchCreateCommand =
            new Command("create", Description = "Create a new branch.")
            |> addOption Options.branchNameRequired
            |> addOption Options.branchId
            |> addOption Options.parentBranchName
            |> addOption Options.parentBranchId
            |> addOption Options.ownerName
            |> addOption Options.ownerId
            |> addOption Options.organizationName
            |> addOption Options.organizationId
            |> addOption Options.repositoryName
            |> addOption Options.repositoryId
            |> addOption Options.referenceId
            |> addOption Options.initialPermissions
            |> addOption Options.visibility
            |> addOption Options.ownership
            |> addOption Options.doNotSwitch

        branchCreateCommand.Action <- new Create()
        branchCommand.Subcommands.Add(branchCreateCommand)

        let switchCommand =
            new Command(
                "switch",
                Description =
                    "Switches your current branch to another branch, or to a specific reference or Sha256Hash. If a Sha256Hash is provided, the current branch will be set to the version with that hash."
            )
            |> addOption Options.toBranchId
            |> addOption Options.toBranchName
            |> addOption Options.sha256Hash
            |> addOption Options.blake3Hash
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha
            |> addOption Options.referenceId
            |> addCommonOptions

        switchCommand.Aliases.Add("download")
        switchCommand.Action <- new Switch()
        branchCommand.Subcommands.Add(switchCommand)

        let statusCommand =
            new Command("status", Description = "Displays status information about the current repository and branch.")
            |> addCommonOptions

        statusCommand.Action <- new Status()
        branchCommand.Subcommands.Add(statusCommand)

        let promoteCommand =
            new Command("promote", Description = "Promotes a commit into the parent branch.")
            |> addOption Options.message
            |> addOption Options.individual
            |> addOption Options.referenceId
            |> addCommonOptions

        promoteCommand.Action <- new Promote()
        branchCommand.Subcommands.Add(promoteCommand)

        let commitCommand =
            new Command("commit", Description = "Create a commit.")
            |> addOption Options.messageRequired
            |> addOption Options.referenceId
            |> addCommonOptions

        commitCommand.Action <- new Commit()
        branchCommand.Subcommands.Add(commitCommand)

        let checkpointCommand =
            new Command("checkpoint", Description = "Create a checkpoint.")
            |> addOption Options.message
            |> addOption Options.referenceId
            |> addCommonOptions

        checkpointCommand.Action <- new Checkpoint()
        branchCommand.Subcommands.Add(checkpointCommand)

        let saveCommand =
            new Command("save", Description = "Create a save.")
            |> addOption Options.message
            |> addOption Options.referenceId
            |> addCommonOptions

        saveCommand.Action <- new Save()
        branchCommand.Subcommands.Add(saveCommand)

        let tagCommand =
            new Command("tag", Description = "Create a tag.")
            |> addOption Options.messageRequired
            |> addOption Options.referenceId
            |> addCommonOptions

        tagCommand.Action <- new Tag()
        branchCommand.Subcommands.Add(tagCommand)

        let createExternalCommand =
            new Command("create-external", Description = "Create an external reference.")
            |> addOption Options.messageRequired
            |> addOption Options.referenceId
            |> addCommonOptions

        createExternalCommand.Action <- new CreateExternal()
        branchCommand.Subcommands.Add(createExternalCommand)

        let rebaseCommand =
            new Command("rebase", Description = "Rebase this branch on a promotion from the parent branch.")
            |> addOption Options.referenceId
            |> addCommonOptions

        rebaseCommand.Action <- new Rebase()
        branchCommand.Subcommands.Add(rebaseCommand)

        let listContentsCommand =
            new Command("list-contents", Description = "List directories and files in the current branch.")
            |> addOption Options.referenceId
            |> addOption Options.sha256Hash
            |> addOption Options.blake3Hash
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha
            |> addOption Options.forceRecompute
            |> addCommonOptions

        listContentsCommand.Action <- new ListContents()
        branchCommand.Subcommands.Add(listContentsCommand)

        let getRecursiveSizeCommand =
            new Command("get-recursive-size", Description = "Get the recursive size of the current branch.")
            |> addOption Options.referenceId
            |> addOption Options.sha256Hash
            |> addOption Options.blake3Hash
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha
            |> addCommonOptions

        getRecursiveSizeCommand.Action <- new GetRecursiveSize()
        branchCommand.Subcommands.Add(getRecursiveSizeCommand)

        let annotateCommand =
            new Command(
                "annotate",
                Description =
                    "Annotate visible text lines at a repository-relative path with Last changed and Introduced References. V1 is exact-path only and does not follow renames, copies, or moved blocks."
            )
            |> addOption Options.annotatePath
            |> addOption Options.referenceId
            |> addOption Options.annotateLineRange
            |> addOption Options.annotateStartLine
            |> addOption Options.annotateEndLine
            |> addOption Options.annotateReferenceTypes
            |> addOption Options.annotateShow
            |> addOption Options.annotateMaxReferences
            |> addCommonOptions

        annotateCommand.Action <- new Annotate()
        branchCommand.Subcommands.Add(annotateCommand)

        let enableAssignCommand =
            new Command("enable-assign", Description = "Enable or disable assigning promotions on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enableAssignCommand.Action <- new EnableAssign()
        branchCommand.Subcommands.Add(enableAssignCommand)

        let enablePromotionCommand =
            new Command("enable-promotion", Description = "Enable or disable promotions on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enablePromotionCommand.Action <- new EnablePromotion()
        branchCommand.Subcommands.Add(enablePromotionCommand)

        let enableCommitCommand =
            new Command("enable-commit", Description = "Enable or disable commits on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enableCommitCommand.Action <- new EnableCommit()
        branchCommand.Subcommands.Add(enableCommitCommand)

        let enableCheckpointsCommand =
            new Command("enable-checkpoints", Description = "Enable or disable checkpoints on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enableCheckpointsCommand.Action <- new EnableCheckpoint()
        branchCommand.Subcommands.Add(enableCheckpointsCommand)

        let enableSaveCommand =
            new Command("enable-save", Description = "Enable or disable saves on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enableSaveCommand.Action <- new EnableSave()
        branchCommand.Subcommands.Add(enableSaveCommand)

        let enableTagCommand =
            new Command("enable-tag", Description = "Enable or disable tags on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enableTagCommand.Action <- new EnableTag()
        branchCommand.Subcommands.Add(enableTagCommand)

        let enableExternalCommand =
            new Command("enable-external", Description = "Enable or disable external references on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enableExternalCommand.Action <- new EnableExternal()
        branchCommand.Subcommands.Add(enableExternalCommand)

        let enableAutoRebaseCommand =
            new Command("enable-auto-rebase", Description = "Enable or disable auto-rebase on this branch.")
            |> addOption Options.enabled
            |> addCommonOptions

        enableAutoRebaseCommand.Action <- new EnableAutoRebase()
        branchCommand.Subcommands.Add(enableAutoRebaseCommand)

        let setPromotionModeCommand =
            new Command("set-promotion-mode", Description = "Set the promotion mode for the branch (IndividualOnly, GroupOnly, or Hybrid).")
            |> addOption Options.promotionMode
            |> addCommonOptions

        setPromotionModeCommand.Action <- new SetPromotionMode()
        branchCommand.Subcommands.Add(setPromotionModeCommand)

        let setNameCommand =
            new Command("set-name", Description = "Change the name of the branch.")
            |> addOption Options.newName
            |> addCommonOptions

        setNameCommand.Action <- new SetName()
        branchCommand.Subcommands.Add(setNameCommand)

        let getCommand =
            new Command("get", Description = "Gets details for the branch.")
            |> addOption Options.showEvents
            |> addCommonOptions

        getCommand.Action <- new Get()
        branchCommand.Subcommands.Add(getCommand)

        let getReferencesCommand =
            new Command("get-references", Description = "Retrieves a list of the most recent references from the branch.")
            |> addCommonOptions
            |> addOption Options.maxCount
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha

        getReferencesCommand.Action <- new GetReferences()
        branchCommand.Subcommands.Add(getReferencesCommand)

        let getPromotionsCommand =
            new Command("get-promotions", Description = "Retrieves a list of the most recent promotions from the branch.")
            |> addCommonOptions
            |> addOption Options.maxCount
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha

        getPromotionsCommand.Action <- new GetPromotions()
        branchCommand.Subcommands.Add(getPromotionsCommand)

        let getCommitsCommand =
            new Command("get-commits", Description = "Retrieves a list of the most recent commits from the branch.")
            |> addCommonOptions
            |> addOption Options.maxCount
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha

        getCommitsCommand.Action <- new GetCommits()
        branchCommand.Subcommands.Add(getCommitsCommand)

        let getCheckpointsCommand =
            new Command("get-checkpoints", Description = "Retrieves a list of the most recent checkpoints from the branch.")
            |> addCommonOptions
            |> addOption Options.maxCount
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha

        getCheckpointsCommand.Action <- new GetCheckpoints()
        branchCommand.Subcommands.Add(getCheckpointsCommand)

        let getSavesCommand =
            new Command("get-saves", Description = "Retrieves a list of the most recent saves from the branch.")
            |> addCommonOptions
            |> addOption Options.maxCount
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha

        getSavesCommand.Action <- new GetSaves()
        branchCommand.Subcommands.Add(getSavesCommand)

        let getTagsCommand =
            new Command("get-tags", Description = "Retrieves a list of the most recent tags from the branch.")
            |> addCommonOptions
            |> addOption Options.maxCount
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha

        getTagsCommand.Action <- new GetTags()
        branchCommand.Subcommands.Add(getTagsCommand)

        let getExternalsCommand =
            new Command("get-externals", Description = "Retrieves a list of the most recent external references from the branch.")
            |> addCommonOptions
            |> addOption Options.maxCount
            |> addOption Options.fullHashes
            |> addOption Options.showSha256
            |> addOption Options.fullSha

        getExternalsCommand.Action <- new GetExternals()
        branchCommand.Subcommands.Add(getExternalsCommand)

        let deleteCommand =
            new Command("delete", Description = "Delete the branch.")
            |> addOption Options.force
            |> addOption Options.reassignChildBranches
            |> addOption Options.newParentBranchId
            |> addOption Options.newParentBranchName
            |> addCommonOptions

        deleteCommand.Action <- new Delete()
        branchCommand.Subcommands.Add(deleteCommand)

        let updateParentBranchCommand =
            new Command("update-parent-branch", Description = "Update the parent branch of this branch.")
            |> addOption Options.newParentBranchId
            |> addOption Options.newParentBranchName
            |> addCommonOptions

        updateParentBranchCommand.Action <- new UpdateParentBranch()
        branchCommand.Subcommands.Add(updateParentBranchCommand)

        let assignCommand =
            new Command("assign", Description = "Assign a promotion to this branch.")
            |> addOption Options.directoryVersionId
            |> addOption Options.sha256Hash
            |> addOption Options.blake3Hash
            |> addOption Options.message
            |> addOption Options.referenceId
            |> addCommonOptions

        assignCommand.Action <- new Assign()
        branchCommand.Subcommands.Add(assignCommand)

        //let undeleteCommand = new Command("undelete", Description = "Undelete a deleted owner.") |> addCommonOptions
        //undeleteCommand.Action <- Undelete
        //branchCommand.Subcommands.Add(undeleteCommand)

        branchCommand
