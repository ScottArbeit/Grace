namespace Grace.CLI.Command

open FSharpPlus
open Grace.CLI.Common
open Grace.CLI.Common.Validations
open Grace.CLI.Services
open Grace.CLI.Text
open Grace.SDK
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Access
open Grace.Shared.Parameters.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Authorization
open Grace.Types.Common
open Spectre.Console
open Spectre.Console.Json
open System
open System.Collections.Generic
open System.CommandLine
open System.CommandLine.Invocation
open System.CommandLine.Parsing
open System.Threading
open System.Threading.Tasks

/// Groups the access command parser, handlers, and output helpers.
module Access =

    /// Models the explicit access-assignment scope selected by mutually exclusive CLI options.
    type private ExplicitShowScope =
        | Owner
        | Organization
        | Repository
        | Branch

    /// Defines the options parsed by the access command handlers.
    module private Options =
        let ownerId =
            new Option<OwnerId>(
                OptionName.OwnerId,
                Required = false,
                Description = "The owner ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> OwnerId.Empty)
            )

        let organizationId =
            new Option<OrganizationId>(
                OptionName.OrganizationId,
                Required = false,
                Description = "The organization ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> OrganizationId.Empty)
            )

        let repositoryId =
            new Option<RepositoryId>(
                OptionName.RepositoryId,
                [| "-r" |],
                Required = false,
                Description = "The repository ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> RepositoryId.Empty)
            )

        let branchId =
            new Option<BranchId>(
                OptionName.BranchId,
                Required = false,
                Description = "The branch ID <Guid>.",
                Arity = ArgumentArity.ZeroOrOne,
                DefaultValueFactory = (fun _ -> BranchId.Empty)
            )

        let principalTypeRequired =
            (new Option<string>(
                OptionName.PrincipalType,
                Required = true,
                Description = "The principal type (User, Group, Service).",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong(PrincipalType.Names)

        let principalIdRequired =
            new Option<string>(OptionName.PrincipalId, Required = true, Description = "The principal identifier.", Arity = ArgumentArity.ExactlyOne)

        let principalTypeOptional =
            (new Option<string>(
                OptionName.PrincipalType,
                Required = false,
                Description = "Optional principal type filter (User, Group, Service).",
                Arity = ArgumentArity.ZeroOrOne
            ))
                .AcceptOnlyFromAmong(PrincipalType.Names)

        let principalIdOptional =
            new Option<string>(OptionName.PrincipalId, Required = false, Description = "Optional principal identifier filter.", Arity = ArgumentArity.ZeroOrOne)

        let scopeKindRequired =
            (new Option<string>(
                OptionName.ScopeKind,
                Required = true,
                Description = "Scope kind (system, owner, org, repo, branch).",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong(
                    [|
                        "system"
                        "owner"
                        "org"
                        "organization"
                        "repo"
                        "repository"
                        "branch"
                    |]
                )

        let private canonicalRoleIds =
            Authorization.RoleCatalog.getAll ()
            |> List.map (fun role -> role.RoleId)

        let grantRoleId = new Option<string>(OptionName.RoleId, Required = true, Description = "Role identifier.", Arity = ArgumentArity.ExactlyOne)

        grantRoleId.Validators.Add (fun optionResult ->
            let roleId = optionResult.GetValueOrDefault<string>()
            let allowedRoleIds = String.Join(", ", canonicalRoleIds)

            if canonicalRoleIds
               |> List.exists (fun canonicalRoleId -> canonicalRoleId.Equals(roleId, StringComparison.OrdinalIgnoreCase))
               |> not then
                optionResult.AddError($"{OptionName.RoleId} only accepts one of these values: {allowedRoleIds}"))

        let revokeRoleId = new Option<string>(OptionName.RoleId, Required = true, Description = "Role identifier.", Arity = ArgumentArity.ExactlyOne)

        let source = new Option<string>(OptionName.Source, Required = false, Description = "Optional role assignment source.", Arity = ArgumentArity.ZeroOrOne)

        let sourceDetail =
            new Option<string>(
                OptionName.SourceDetail,
                Required = false,
                Description = "Optional role assignment source detail.",
                Arity = ArgumentArity.ZeroOrOne
            )

        let pathRequired = new Option<string>(OptionName.Path, Required = true, Description = "Repository relative path.", Arity = ArgumentArity.ExactlyOne)

        let pathOptional =
            new Option<string>(OptionName.Path, Required = false, Description = "Optional repository relative path filter.", Arity = ArgumentArity.ZeroOrOne)

        let claim =
            new Option<string []>(
                OptionName.Claim,
                Required = true,
                Description = "Claim to grant permissions for (repeatable).",
                Arity = ArgumentArity.OneOrMore
            )

        let directoryPermission =
            new Option<string []>(
                OptionName.DirectoryPermission,
                Required = true,
                Description = "Directory permission to apply (repeatable; match --claim order).",
                Arity = ArgumentArity.OneOrMore
            )

        let operationRequired =
            (new Option<string>(OptionName.Operation, Required = true, Description = "Operation to check.", Arity = ArgumentArity.ExactlyOne))
                .AcceptOnlyFromAmong(Operation.Names)

        let canAction =
            (new Argument<string>("action", Description = "Capability action (read, write, administer).", Arity = ArgumentArity.ExactlyOne))
                .AcceptOnlyFromAmong(
                    [|
                        "read"
                        "write"
                        "admin"
                        "administer"
                    |]
                )

        let canResource =
            (new Argument<string>("resource", Description = "Capability resource (repo, branch, path).", Arity = ArgumentArity.ExactlyOne))
                .AcceptOnlyFromAmong(
                    [|
                        "repo"
                        "repository"
                        "branch"
                        "path"
                    |]
                )

        let resourceKindRequired =
            (new Option<string>(
                OptionName.ResourceKind,
                Required = true,
                Description = "Resource kind (system, owner, org, repo, branch, path).",
                Arity = ArgumentArity.ExactlyOne
            ))
                .AcceptOnlyFromAmong(
                    [|
                        "system"
                        "owner"
                        "org"
                        "organization"
                        "repo"
                        "repository"
                        "branch"
                        "path"
                    |]
                )

    /// Checks whether a scope option was explicitly supplied instead of inherited from local Grace ids.
    let private isExplicitScopeOption (parseResult: ParseResult) optionName =
        /// Checks whether the supplied option was explicitly present in the parse result.
        let isExplicit optionName =
            isOptionPresent parseResult optionName
            && not
               <| isOptionResultImplicit parseResult optionName

        isExplicit optionName

    /// Reads the explicit owner, organization, repository, or branch scope selected by access-command options.
    let private getExplicitScope (parseResult: ParseResult) =
        let isExplicit = isExplicitScopeOption parseResult

        let explicitScope =
            if isExplicit OptionName.BranchId then Some Branch
            elif isExplicit OptionName.RepositoryId then Some Repository
            elif isExplicit OptionName.OrganizationId then Some Organization
            elif isExplicit OptionName.OwnerId then Some Owner
            else None

        explicitScope

    /// Clears inherited branch values so explicitly scoped access commands do not target child resources accidentally.
    let private clearBranch (graceIds: GraceIds) = { graceIds with BranchId = BranchId.Empty; BranchIdString = String.Empty; HasBranch = false }

    /// Clears inherited repository values so explicitly scoped access commands do not target child resources accidentally.
    let private clearRepository (graceIds: GraceIds) =
        { clearBranch graceIds with RepositoryId = RepositoryId.Empty; RepositoryIdString = String.Empty; HasRepository = false }

    /// Clears inherited organization values so explicitly scoped access commands do not target child resources accidentally.
    let private clearOrganization (graceIds: GraceIds) =
        { clearRepository graceIds with OrganizationId = OrganizationId.Empty; OrganizationIdString = String.Empty; HasOrganization = false }

    /// Clears inherited child scope ids so explicitly scoped access commands do not target child resources accidentally.
    let private clearImplicitChildScopeIds (parseResult: ParseResult) (graceIds: GraceIds) =
        /// Clears inherited branch if implicit values so explicitly scoped access commands do not target child resources accidentally.
        let clearBranchIfImplicit current =
            if isExplicitScopeOption parseResult OptionName.BranchId then
                current
            else
                clearBranch current

        /// Clears inherited repository if implicit values so explicitly scoped access commands do not target child resources accidentally.
        let clearRepositoryIfImplicit current =
            if isExplicitScopeOption parseResult OptionName.RepositoryId then
                current
            else
                clearRepository current

        /// Clears inherited organization if implicit values so explicitly scoped access commands do not target child resources accidentally.
        let clearOrganizationIfImplicit current =
            if isExplicitScopeOption parseResult OptionName.OrganizationId then
                current
            else
                clearOrganization current

        let explicitScope = getExplicitScope parseResult

        match explicitScope with
        | Some Owner ->
            graceIds
            |> clearOrganizationIfImplicit
            |> clearRepositoryIfImplicit
            |> clearBranchIfImplicit
        | Some Organization ->
            graceIds
            |> clearRepositoryIfImplicit
            |> clearBranchIfImplicit
        | Some Repository -> graceIds |> clearBranchIfImplicit
        | Some Branch
        | None -> graceIds

    /// Normalizes Grace ids for show role assignment ids by keeping explicit scope values and clearing implicit child scopes.
    let internal normalizeShowRoleAssignmentIds (parseResult: ParseResult) =
        parseResult
        |> getNormalizedIdsAndNames
        |> clearImplicitChildScopeIds parseResult

    /// Normalizes Grace ids for can permission ids by keeping explicit scope values and clearing implicit child scopes.
    let internal normalizeCanPermissionIds (parseResult: ParseResult) =
        parseResult
        |> getNormalizedIdsAndNames
        |> clearImplicitChildScopeIds parseResult

    /// Resolves no local scope for system checks and preserves configured ids for narrower permission checks.
    let internal normalizeCheckPermissionIds (parseResult: ParseResult) (resourceKind: string) =
        if resourceKind.Equals("system", StringComparison.OrdinalIgnoreCase) then
            GraceIds.Default
        else
            parseResult |> getNormalizedIdsAndNames

    /// Formats scope values into the text shown in Spectre.Console tables or command output.
    let private formatScope (scope: Scope) =
        match scope with
        | Scope.System -> "System"
        | Scope.Owner ownerId -> $"Owner:{ownerId}"
        | Scope.Organization (ownerId, organizationId) -> $"Org:{ownerId}/{organizationId}"
        | Scope.Repository (ownerId, organizationId, repositoryId) -> $"Repo:{ownerId}/{organizationId}/{repositoryId}"
        | Scope.Branch (ownerId, organizationId, repositoryId, branchId) -> $"Branch:{ownerId}/{organizationId}/{repositoryId}/{branchId}"

    /// Formats claim permissions values into the text shown in Spectre.Console tables or command output.
    let private formatClaimPermissions (permissions: IEnumerable<ClaimPermission>) =
        permissions
        |> Seq.map (fun permission -> $"{permission.Claim}:{permission.DirectoryPermission}")
        |> String.concat ", "

    /// Renders assignments results only when the selected output mode includes human-readable console text.
    let private renderAssignments (parseResult: ParseResult) (assignments: RoleAssignment list) =
        if parseResult |> hasOutput then
            if Seq.isEmpty assignments then
                logToAnsiConsole Colors.Highlighted "No role assignments found."
            else
                let table = Table(Border = TableBorder.DoubleEdge)

                table.AddColumns(
                    [|
                        TableColumn($"[{Colors.Important}]Principal[/]")
                        TableColumn($"[{Colors.Important}]Scope[/]")
                        TableColumn($"[{Colors.Important}]Role[/]")
                        TableColumn($"[{Colors.Important}]Source[/]")
                        TableColumn($"[{Colors.Important}]Created[/]")
                    |]
                )
                |> ignore

                for assignment in assignments do
                    let principalText = $"{assignment.Principal.PrincipalType}:{assignment.Principal.PrincipalId}"
                    let sourceDetail = assignment.SourceDetail |> Option.defaultValue ""

                    let sourceText =
                        if String.IsNullOrWhiteSpace sourceDetail then
                            assignment.Source
                        else
                            $"{assignment.Source} ({sourceDetail})"

                    table.AddRow(
                        $"[{Colors.Deemphasized}]{principalText}[/]",
                        formatScope assignment.Scope,
                        assignment.RoleId,
                        sourceText,
                        formatInstantExtended assignment.CreatedAt
                    )
                    |> ignore

                AnsiConsole.Write(table)

    /// Renders roles results only when the selected output mode includes human-readable console text.
    let private renderRoles (parseResult: ParseResult) (roles: RoleDefinition list) =
        if parseResult |> hasOutput then
            if Seq.isEmpty roles then
                logToAnsiConsole Colors.Highlighted "No roles found."
            else
                let table = Table(Border = TableBorder.DoubleEdge)

                table.AddColumns(
                    [|
                        TableColumn($"[{Colors.Important}]Role[/]")
                        TableColumn($"[{Colors.Important}]Applies To[/]")
                        TableColumn($"[{Colors.Important}]Operations[/]")
                    |]
                )
                |> ignore

                for role in roles do
                    let appliesTo = role.AppliesTo |> Seq.sort |> String.concat ", "

                    let operations =
                        role.AllowedOperations
                        |> Seq.map string
                        |> Seq.sort
                        |> String.concat ", "

                    table.AddRow($"[{Colors.Deemphasized}]{role.RoleId}[/]", appliesTo, operations)
                    |> ignore

                AnsiConsole.Write(table)

    /// Renders path permissions results only when the selected output mode includes human-readable console text.
    let private renderPathPermissions (parseResult: ParseResult) (pathPermissions: PathPermission list) =
        if parseResult |> hasOutput then
            if Seq.isEmpty pathPermissions then
                logToAnsiConsole Colors.Highlighted "No path permissions found."
            else
                let table = Table(Border = TableBorder.DoubleEdge)

                table.AddColumns(
                    [|
                        TableColumn($"[{Colors.Important}]Path[/]")
                        TableColumn($"[{Colors.Important}]Claims[/]")
                    |]
                )
                |> ignore

                for pathPermission in pathPermissions do
                    let claims = formatClaimPermissions pathPermission.Permissions

                    table.AddRow($"[{Colors.Deemphasized}]{pathPermission.Path}[/]", claims)
                    |> ignore

                AnsiConsole.Write(table)

    /// Renders permission check results only when the selected output mode includes human-readable console text.
    let private renderPermissionCheck (parseResult: ParseResult) (result: PermissionCheckResult) =
        if hasSelect parseResult then
            ()
        elif minimal parseResult then
            match result with
            | Allowed _ -> Console.Out.WriteLine("Allowed")
            | Denied _ -> Console.Out.WriteLine("Denied")
        elif hasOutput parseResult then
            match result with
            | Allowed reason -> AnsiConsole.MarkupLine($"[{Colors.Highlighted}]Allowed[/]: {Markup.Escape(reason)}")
            | Denied reason -> AnsiConsole.MarkupLine($"[{Colors.Error}]Denied[/]: {Markup.Escape(reason)}")

    /// Resolves the single assignment scope supported by a role id before role-grant validation runs.
    let private deriveScopeKindForRole (parseResult: ParseResult) (roleId: string) =
        let correlationId = getCorrelationId parseResult

        if String.IsNullOrWhiteSpace roleId then
            Error(GraceError.Create "RoleId is required." correlationId)
        else
            match Authorization.RoleCatalog.tryGet roleId with
            | None -> Error(GraceError.Create $"Unknown RoleId '{roleId}'." correlationId)
            | Some roleDefinition when roleDefinition.AppliesTo.Count = 1 -> Ok(roleDefinition.AppliesTo |> Seq.exactlyOne)
            | Some _ -> Error(GraceError.Create $"Role '{roleId}' does not map to exactly one assignment scope." correlationId)

    /// Resolves a revoke scope from role metadata, falling back to the explicit scope option for custom roles.
    let internal deriveScopeKindForRevoke (parseResult: ParseResult) (roleId: string) =
        match deriveScopeKindForRole parseResult roleId with
        | Ok scopeKind -> Ok scopeKind
        | Error _ ->
            match getExplicitScope parseResult with
            | Some Owner -> Ok "owner"
            | Some Organization -> Ok "organization"
            | Some Repository -> Ok "repository"
            | Some Branch -> Ok "branch"
            | None ->
                Error(
                    GraceError.Create
                        $"Unknown RoleId '{roleId}'. Supply an explicit scope option when revoking a stale or deleted role."
                        (getCorrelationId parseResult)
                )

    /// Maps capability and returns a GraceError instead of throwing on unsupported input.
    let private tryMapCapability (parseResult: ParseResult) (action: string) (resource: string) (pathValue: string) =
        let correlationId = getCorrelationId parseResult
        let normalizedAction = action.Trim().ToLowerInvariant()
        let normalizedResource = resource.Trim().ToLowerInvariant()

        match normalizedAction, normalizedResource with
        | "read",
          ("repo"
          | "repository") -> Ok("RepositoryRead", "repository")
        | "write",
          ("repo"
          | "repository") -> Ok("RepositoryWrite", "repository")
        | ("admin"
          | "administer"),
          ("repo"
          | "repository") -> Ok("RepositoryAdmin", "repository")
        | "read", "branch" -> Ok("BranchRead", "branch")
        | "write", "branch" -> Ok("BranchWrite", "branch")
        | ("admin"
          | "administer"),
          "branch" -> Ok("BranchAdmin", "branch")
        | "read", "path" when not (String.IsNullOrWhiteSpace pathValue) -> Ok("PathRead", "path")
        | "write", "path" when not (String.IsNullOrWhiteSpace pathValue) -> Ok("PathWrite", "path")
        | ("read"
          | "write"),
          "path" -> Error(GraceError.Create "Path is required for Path resources." correlationId)
        | ("admin"
          | "administer"),
          "path" -> Error(GraceError.Create "Path does not support administer checks; use read or write." correlationId)
        | _ -> Error(GraceError.Create $"Unsupported authorization capability '{action} {resource}'." correlationId)

    /// Validates claim permissions from parsed options and returns a correlated GraceError when input is invalid.
    let private validateClaimPermissions (parseResult: ParseResult) =
        let correlationId = getCorrelationId parseResult
        let claims = parseResult.GetValue(Options.claim)
        let permissions = parseResult.GetValue(Options.directoryPermission)

        if isNull claims || claims.Length = 0 then
            Error(GraceError.Create "At least one --claim value is required." correlationId)
        elif isNull permissions || permissions.Length = 0 then
            Error(GraceError.Create "At least one --dir-perm value is required." correlationId)
        elif claims.Length <> permissions.Length then
            Error(GraceError.Create "--claim and --dir-perm counts must match." correlationId)
        else
            let invalid =
                permissions
                |> Array.tryFind (fun value ->
                    discriminatedUnionFromString<DirectoryPermission> value
                    |> Option.isNone)

            match invalid with
            | Some value -> Error(GraceError.Create $"Invalid DirectoryPermission '{value}'." correlationId)
            | None -> Ok parseResult

    /// Validates principal filter from parsed options and returns a correlated GraceError when input is invalid.
    let private validatePrincipalFilter (parseResult: ParseResult) (principalType: string option) (principalId: string option) =
        let correlationId = getCorrelationId parseResult
        let principalTypeValue = principalType |> Option.defaultValue String.Empty
        let principalIdValue = principalId |> Option.defaultValue String.Empty

        if String.IsNullOrWhiteSpace principalTypeValue
           && String.IsNullOrWhiteSpace principalIdValue then
            Ok parseResult
        elif String.IsNullOrWhiteSpace principalTypeValue
             || String.IsNullOrWhiteSpace principalIdValue then
            Error(GraceError.Create "PrincipalType and PrincipalId must be provided together." correlationId)
        else
            Ok parseResult

    /// Validates path resource from parsed options and returns a correlated GraceError when input is invalid.
    let private validatePathResource (parseResult: ParseResult) (resourceKind: string) (pathValue: string) =
        if
            resourceKind.Equals("path", StringComparison.InvariantCultureIgnoreCase)
            && String.IsNullOrWhiteSpace pathValue
        then
            Error(GraceError.Create "Path is required for Path resources." (getCorrelationId parseResult))
        else
            Ok parseResult

    /// Executes the grant role command by binding ParseResult values to the SDK request and CLI output contract.
    type GrantRole() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous grant role action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let roleId = parseResult.GetValue(Options.grantRoleId)

                        match deriveScopeKindForRole parseResult roleId with
                        | Error error -> return Error error |> renderOutput parseResult
                        | Ok scopeKind ->
                            let parameters =
                                GrantRoleParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    BranchId = graceIds.BranchIdString,
                                    PrincipalType = parseResult.GetValue(Options.principalTypeRequired),
                                    PrincipalId = parseResult.GetValue(Options.principalIdRequired),
                                    ScopeKind = scopeKind,
                                    RoleId = roleId,
                                    Source = parseResult.GetValue(Options.source),
                                    SourceDetail = parseResult.GetValue(Options.sourceDetail),
                                    CorrelationId = getCorrelationId parseResult
                                )

                            let! result =
                                if parseResult |> hasOutput then
                                    progress
                                        .Columns(progressColumns)
                                        .StartAsync(fun progressContext ->
                                            task {
                                                let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                                let! response = Access.GrantRole(parameters)
                                                t0.Increment(100.0)
                                                return response
                                            })
                                else
                                    Access.GrantRole(parameters)

                            match result with
                            | Ok graceReturnValue ->
                                renderAssignments parseResult graceReturnValue.ReturnValue
                                return result |> renderOutput parseResult
                            | Error error ->
                                logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                                return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the revoke role command by binding ParseResult values to the SDK request and CLI output contract.
    type RevokeRole() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous revoke role action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> normalizeShowRoleAssignmentIds
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let roleId = parseResult.GetValue(Options.revokeRoleId)

                        match deriveScopeKindForRevoke parseResult roleId with
                        | Error error -> return Error error |> renderOutput parseResult
                        | Ok scopeKind ->
                            let parameters =
                                RevokeRoleParameters(
                                    OwnerId = graceIds.OwnerIdString,
                                    OrganizationId = graceIds.OrganizationIdString,
                                    RepositoryId = graceIds.RepositoryIdString,
                                    BranchId = graceIds.BranchIdString,
                                    PrincipalType = parseResult.GetValue(Options.principalTypeRequired),
                                    PrincipalId = parseResult.GetValue(Options.principalIdRequired),
                                    ScopeKind = scopeKind,
                                    RoleId = roleId,
                                    CorrelationId = getCorrelationId parseResult
                                )

                            let! result =
                                if parseResult |> hasOutput then
                                    progress
                                        .Columns(progressColumns)
                                        .StartAsync(fun progressContext ->
                                            task {
                                                let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                                let! response = Access.RevokeRole(parameters)
                                                t0.Increment(100.0)
                                                return response
                                            })
                                else
                                    Access.RevokeRole(parameters)

                            match result with
                            | Ok graceReturnValue ->
                                renderAssignments parseResult graceReturnValue.ReturnValue
                                return result |> renderOutput parseResult
                            | Error error ->
                                logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                                return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the show role assignments command by binding ParseResult values to the SDK request and CLI output contract.
    type ShowRoleAssignments() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous show role assignments action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> normalizeShowRoleAssignmentIds
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            ShowRoleAssignmentsParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                BranchId = graceIds.BranchIdString,
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Loading my role assignments.[/]")
                                            let! response = Access.ShowRoleAssignments(parameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Access.ShowRoleAssignments(parameters)

                        match result with
                        | Ok graceReturnValue ->
                            renderAssignments parseResult graceReturnValue.ReturnValue
                            return result |> renderOutput parseResult
                        | Error error ->
                            logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the list role assignments command by binding ParseResult values to the SDK request and CLI output contract.
    type ListRoleAssignments() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous list role assignments action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let principalType =
                        parseResult.GetValue(Options.principalTypeOptional)
                        |> Option.ofObj

                    let principalId =
                        parseResult.GetValue(Options.principalIdOptional)
                        |> Option.ofObj

                    let validateIncomingParameters =
                        parseResult
                        |> CommonValidations
                        >>= (fun _ -> validatePrincipalFilter parseResult principalType principalId)

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            ListRoleAssignmentsParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                BranchId = graceIds.BranchIdString,
                                PrincipalType = (principalType |> Option.defaultValue ""),
                                PrincipalId = (principalId |> Option.defaultValue ""),
                                ScopeKind = parseResult.GetValue(Options.scopeKindRequired),
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                            let! response = Access.ListRoleAssignments(parameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Access.ListRoleAssignments(parameters)

                        match result with
                        | Ok graceReturnValue ->
                            renderAssignments parseResult graceReturnValue.ReturnValue
                            return result |> renderOutput parseResult
                        | Error error ->
                            logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the upsert path permission command by binding ParseResult values to the SDK request and CLI output contract.
    type UpsertPathPermission() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous upsert path permission action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames

                    let validateIncomingParameters =
                        parseResult
                        |> CommonValidations
                        >>= validateClaimPermissions

                    match validateIncomingParameters with
                    | Ok _ ->
                        let claims = parseResult.GetValue(Options.claim)
                        let permissions = parseResult.GetValue(Options.directoryPermission)
                        let claimPermissions = List<ClaimPermissionParameters>()

                        for index in 0 .. claims.Length - 1 do
                            claimPermissions.Add(ClaimPermissionParameters(Claim = claims[index], DirectoryPermission = permissions[index]))

                        let parameters =
                            UpsertPathPermissionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                Path = parseResult.GetValue(Options.pathRequired),
                                ClaimPermissions = claimPermissions,
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                            let! response = Access.UpsertPathPermission(parameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Access.UpsertPathPermission(parameters)

                        match result with
                        | Ok graceReturnValue ->
                            renderPathPermissions parseResult graceReturnValue.ReturnValue
                            return result |> renderOutput parseResult
                        | Error error ->
                            logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the remove path permission command by binding ParseResult values to the SDK request and CLI output contract.
    type RemovePathPermission() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous remove path permission action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            RemovePathPermissionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                Path = parseResult.GetValue(Options.pathRequired),
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                            let! response = Access.RemovePathPermission(parameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Access.RemovePathPermission(parameters)

                        match result with
                        | Ok graceReturnValue ->
                            renderPathPermissions parseResult graceReturnValue.ReturnValue
                            return result |> renderOutput parseResult
                        | Error error ->
                            logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the list path permissions command by binding ParseResult values to the SDK request and CLI output contract.
    type ListPathPermissions() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous list path permissions action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let graceIds = parseResult |> getNormalizedIdsAndNames
                    let validateIncomingParameters = parseResult |> CommonValidations

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            ListPathPermissionsParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                Path =
                                    (parseResult.GetValue(Options.pathOptional)
                                     |> Option.ofObj
                                     |> Option.defaultValue ""),
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if parseResult |> hasOutput then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                            let! response = Access.ListPathPermissions(parameters)
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                Access.ListPathPermissions(parameters)

                        match result with
                        | Ok graceReturnValue ->
                            renderPathPermissions parseResult graceReturnValue.ReturnValue
                            return result |> renderOutput parseResult
                        | Error error ->
                            logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                            return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the check permission command by binding ParseResult values to the SDK request and CLI output contract.
    type CheckPermission internal (checkPermission: CheckPermissionParameters -> Task<GraceResult<PermissionCheckResult>>, progress: Spectre.Console.Progress) =
        inherit AsynchronousCommandLineAction()

        /// Uses the SDK and the shared progress display for the registered command.
        new() = CheckPermission(Access.CheckPermission, Grace.CLI.Common.progress)

        /// Runs the asynchronous check permission action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if verbose parseResult && not (hasSelect parseResult) then
                        printParseResult parseResult

                    let resourceKind = parseResult.GetValue(Options.resourceKindRequired)
                    let graceIds = normalizeCheckPermissionIds parseResult resourceKind

                    let pathValue =
                        parseResult.GetValue(Options.pathOptional)
                        |> Option.ofObj
                        |> Option.defaultValue ""

                    let principalType =
                        parseResult.GetValue(Options.principalTypeOptional)
                        |> Option.ofObj

                    let principalId =
                        parseResult.GetValue(Options.principalIdOptional)
                        |> Option.ofObj

                    let validateIncomingParameters =
                        parseResult
                        |> CommonValidations
                        >>= (fun _ -> validatePrincipalFilter parseResult principalType principalId)
                        >>= (fun _ -> validatePathResource parseResult resourceKind pathValue)

                    match validateIncomingParameters with
                    | Ok _ ->
                        let parameters =
                            CheckPermissionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                BranchId = graceIds.BranchIdString,
                                Operation = parseResult.GetValue(Options.operationRequired),
                                ResourceKind = resourceKind,
                                Path = pathValue,
                                PrincipalType = (principalType |> Option.defaultValue ""),
                                PrincipalId = (principalId |> Option.defaultValue ""),
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if
                                hasOutput parseResult
                                && not (hasSelect parseResult)
                            then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Checking permission.[/]")
                                            let! response = checkPermission parameters
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                checkPermission parameters

                        result
                        |> Result.iter (fun reply -> renderPermissionCheck parseResult reply.ReturnValue)

                        return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the can command by binding ParseResult values to the SDK request and CLI output contract.
    type Can internal (checkPermission: CheckPermissionParameters -> Task<GraceResult<PermissionCheckResult>>, progress: Spectre.Console.Progress) =
        inherit AsynchronousCommandLineAction()

        /// Uses the same SDK operation and progress display as authorize check.
        new() = Can(Access.CheckPermission, Grace.CLI.Common.progress)

        /// Runs the asynchronous can action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if verbose parseResult && not (hasSelect parseResult) then
                        printParseResult parseResult

                    let graceIds = parseResult |> normalizeCanPermissionIds

                    let pathValue =
                        parseResult.GetValue(Options.pathOptional)
                        |> Option.ofObj
                        |> Option.defaultValue ""

                    let mapped = tryMapCapability parseResult (parseResult.GetValue(Options.canAction)) (parseResult.GetValue(Options.canResource)) pathValue

                    let validateIncomingParameters =
                        parseResult
                        |> CommonValidations
                        >>= (fun _ -> mapped |> Result.map (fun _ -> parseResult))

                    match validateIncomingParameters with
                    | Ok _ ->
                        let operation, resourceKind =
                            mapped
                            |> Result.defaultWith (fun error -> raise (InvalidOperationException(error.Error)))

                        let parameters =
                            CheckPermissionParameters(
                                OwnerId = graceIds.OwnerIdString,
                                OrganizationId = graceIds.OrganizationIdString,
                                RepositoryId = graceIds.RepositoryIdString,
                                BranchId = graceIds.BranchIdString,
                                Operation = operation,
                                ResourceKind = resourceKind,
                                Path = pathValue,
                                CorrelationId = getCorrelationId parseResult
                            )

                        let! result =
                            if
                                hasOutput parseResult
                                && not (hasSelect parseResult)
                            then
                                progress
                                    .Columns(progressColumns)
                                    .StartAsync(fun progressContext ->
                                        task {
                                            let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Checking permission.[/]")
                                            let! response = checkPermission parameters
                                            t0.Increment(100.0)
                                            return response
                                        })
                            else
                                checkPermission parameters

                        result
                        |> Result.iter (fun reply -> renderPermissionCheck parseResult reply.ReturnValue)

                        return result |> renderOutput parseResult
                    | Error error -> return Error error |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    /// Executes the list roles command by binding ParseResult values to the SDK request and CLI output contract.
    type ListRoles() =
        inherit AsynchronousCommandLineAction()

        /// Runs the asynchronous list roles action when System.CommandLine dispatches the parsed command.
        override _.InvokeAsync(parseResult: ParseResult, cancellationToken: CancellationToken) : Task<int> =
            task {
                try
                    if parseResult |> verbose then printParseResult parseResult

                    let parameters = CommonParameters(CorrelationId = getCorrelationId parseResult)

                    let! result =
                        if parseResult |> hasOutput then
                            progress
                                .Columns(progressColumns)
                                .StartAsync(fun progressContext ->
                                    task {
                                        let t0 = progressContext.AddTask($"[{Color.DodgerBlue1}]Sending command to the server.[/]")
                                        let! response = Access.ListRoles(parameters)
                                        t0.Increment(100.0)
                                        return response
                                    })
                        else
                            Access.ListRoles(parameters)

                    match result with
                    | Ok graceReturnValue ->
                        renderRoles parseResult graceReturnValue.ReturnValue
                        return result |> renderOutput parseResult
                    | Error error ->
                        logToAnsiConsole Colors.Error (Markup.Escape($"{error}"))
                        return result |> renderOutput parseResult
                with
                | ex ->
                    return
                        renderOutput
                            parseResult
                            (GraceResult.Error(GraceError.Create $"{Utilities.ExceptionResponse.Create ex}" (parseResult |> getCorrelationId)))
            }

    let Build =
        /// Adds options or child commands to a command definition.
        let addScopeOptions (command: Command) =
            command
            |> addOption Options.ownerId
            |> addOption Options.organizationId
            |> addOption Options.repositoryId
            |> addOption Options.branchId

        let accessCommand = new Command("authorize", Description = "Manages access control and permissions.")
        accessCommand.Aliases.Add("authz")

        let grantRoleCommand =
            new Command("grant-role", Description = "Grants a role to a principal at a scope.")
            |> addScopeOptions
            |> addOption Options.principalTypeRequired
            |> addOption Options.principalIdRequired
            |> addOption Options.grantRoleId
            |> addOption Options.source
            |> addOption Options.sourceDetail

        grantRoleCommand.Action <- new GrantRole()
        accessCommand.Subcommands.Add(grantRoleCommand)

        let revokeRoleCommand =
            new Command("revoke-role", Description = "Revokes a role from a principal at a scope.")
            |> addScopeOptions
            |> addOption Options.principalTypeRequired
            |> addOption Options.principalIdRequired
            |> addOption Options.revokeRoleId

        revokeRoleCommand.Action <- new RevokeRole()
        accessCommand.Subcommands.Add(revokeRoleCommand)

        let listRoleAssignmentsCommand =
            new Command("list-role-assignments", Description = "Lists all role assignments at a scope. Requires scope admin permission.")
            |> addScopeOptions
            |> addOption Options.scopeKindRequired
            |> addOption Options.principalTypeOptional
            |> addOption Options.principalIdOptional

        listRoleAssignmentsCommand.Action <- new ListRoleAssignments()
        accessCommand.Subcommands.Add(listRoleAssignmentsCommand)

        let showRoleAssignmentsCommand =
            new Command("show", Description = "Display my role assignments")
            |> addScopeOptions

        showRoleAssignmentsCommand.Action <- new ShowRoleAssignments()
        accessCommand.Subcommands.Add(showRoleAssignmentsCommand)

        let upsertPathPermissionCommand =
            new Command("upsert-path-permission", Description = "Upserts repository path permissions.")
            |> addScopeOptions
            |> addOption Options.pathRequired
            |> addOption Options.claim
            |> addOption Options.directoryPermission

        upsertPathPermissionCommand.Action <- new UpsertPathPermission()
        accessCommand.Subcommands.Add(upsertPathPermissionCommand)

        let removePathPermissionCommand =
            new Command("remove-path-permission", Description = "Removes repository path permissions.")
            |> addScopeOptions
            |> addOption Options.pathRequired

        removePathPermissionCommand.Action <- new RemovePathPermission()
        accessCommand.Subcommands.Add(removePathPermissionCommand)

        let listPathPermissionsCommand =
            new Command("list-path-permissions", Description = "Lists repository path permissions.")
            |> addScopeOptions
            |> addOption Options.pathOptional

        listPathPermissionsCommand.Action <- new ListPathPermissions()
        accessCommand.Subcommands.Add(listPathPermissionsCommand)

        let checkPermissionCommand =
            new Command("check", Description = "Checks a permission for the current or specified principal.")
            |> addScopeOptions
            |> addOption Options.operationRequired
            |> addOption Options.resourceKindRequired
            |> addOption Options.pathOptional
            |> addOption Options.principalTypeOptional
            |> addOption Options.principalIdOptional

        checkPermissionCommand.Action <- new CheckPermission()
        accessCommand.Subcommands.Add(checkPermissionCommand)

        let canCommand =
            new Command("can", Description = "Checks whether I can perform an action on a resource.")
            |> addScopeOptions
            |> addOption Options.pathOptional

        canCommand.Arguments.Add(Options.canAction)
        canCommand.Arguments.Add(Options.canResource)
        canCommand.Action <- new Can()
        accessCommand.Subcommands.Add(canCommand)

        let listRolesCommand = new Command("list-roles", Description = "Lists available roles.")

        listRolesCommand.Action <- new ListRoles()
        accessCommand.Subcommands.Add(listRolesCommand)

        accessCommand
