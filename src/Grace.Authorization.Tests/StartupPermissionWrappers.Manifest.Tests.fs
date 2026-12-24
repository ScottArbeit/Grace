namespace Grace.Authorization.Tests

open Grace.Server.Security.EndpointAuthorizationManifest
open Grace.Types.Authorization
open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions

/// Checks the endpoint authorization manifest against the permission wrappers Startup.Server.fs puts around each route,
/// and pins the admin permissions on owner and organization delete and undelete (#1254).
[<Parallelizable(ParallelScope.All)>]
type StartupPermissionWrapperManifestTests() =

    let startupPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Startup.Server.fs"))

    let tokenRegex = Regex("(?<method>\\bGET\\b|\\bPOST\\b|\\bPUT\\b)\\s*\\[|(?<kind>subRoute|routef|route)\\s+\"(?<path>[^\"]+)\"", RegexOptions.Multiline)

    /// The operations and resource kinds a security requirement names.
    let rec checksInSecurity security =
        match security with
        | Authorized (operation, resourceKind) -> [ operation, resourceKind ]
        | AnyOf requirements
        | AllOf requirements -> requirements |> List.collect checksInSecurity
        | AllowAnonymous
        | Authenticated -> []

    /// Asserts that each route has exactly one manifest entry and that it records `expectedSecurity`.
    let assertRoutesUseSecurity (expectedSecurity: EndpointSecurity) routes =
        for method_, path in routes do
            match definitions
                  |> List.filter (fun definition ->
                      definition.Method = method_
                      && definition.Path = path)
                with
            | [ definition ] ->
                Assert.That(
                    definition.Security,
                    Is.EqualTo(expectedSecurity),
                    $"Expected {method_} {path} to use {expectedSecurity}, but manifest uses {definition.Security}."
                )
            | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
            | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Routes whose permission check runs inside the handler (or, for `/metrics`, in its own middleware) instead of in a
    /// Startup.Server.fs wrapper, with where the check lives and the permission the manifest must record for it. The role
    /// routes require admin on the scope the request names; the manifest records their system-scope case.
    let routesThatCheckOutsideStartupWrappers =
        [
            "POST", "/authorize/grant-role", "Access.GrantRole", Authorized(Operation.SystemAdmin, ResourceKind.System)
            "POST", "/authorize/revoke-role", "Access.RevokeRole", Authorized(Operation.SystemAdmin, ResourceKind.System)
            "POST", "/authorize/list-role-assignments", "Access.ListRoleAssignments", Authorized(Operation.SystemAdmin, ResourceKind.System)
            "POST", "/authorize/upsert-path-permission", "Access.UpsertPathPermission", Authorized(Operation.RepositoryAdmin, ResourceKind.Repository)
            "POST", "/authorize/remove-path-permission", "Access.RemovePathPermission", Authorized(Operation.RepositoryAdmin, ResourceKind.Repository)
            "POST", "/authorize/list-path-permissions", "Access.ListPathPermissions", Authorized(Operation.RepositoryAdmin, ResourceKind.Repository)
            "POST", "/cache/prepareDirectoryVersionZip", "Cache.PrepareDirectoryVersionZip", Authorized(Operation.RepositoryRead, ResourceKind.Repository)
            "GET",
            "/usage/storage",
            "StorageUsage.GetStorage",
            AnyOf [ Authorized(Operation.OwnerAdmin, ResourceKind.Owner)
                    Authorized(Operation.RepositoryAdmin, ResourceKind.Repository) ]
            "GET", "/metrics", "MetricsAuthorization", Authorized(Operation.SystemAdmin, ResourceKind.System)
        ]

    /// What each Startup.Server.fs permission wrapper requires, in the manifest's terms.
    let startupWrapperSecurity =
        let one operation resourceKind = Authorized(operation, resourceKind)

        let upload =
            AllOf [ one Operation.PathWrite ResourceKind.Path
                    AnyOf [ one Operation.PathWrite ResourceKind.Repository
                            AllOf [ one Operation.RepositoryRead ResourceKind.Repository
                                    one Operation.BranchWrite ResourceKind.Branch ] ] ]

        let anyOf operations resourceKind =
            AnyOf(
                operations
                |> List.map (fun operation -> Authorized(operation, resourceKind))
            )

        Map.ofList [ "requireSystemAdmin", one Operation.SystemAdmin ResourceKind.System
                     "requireSystemOperateOrAdmin",
                     anyOf
                         [
                             Operation.SystemAdmin
                             Operation.SystemOperate
                         ]
                         ResourceKind.System
                     "requireOwnerAdmin", one Operation.OwnerAdmin ResourceKind.Owner
                     "requireOwnerWriteOrAdmin",
                     anyOf
                         [
                             Operation.OwnerAdmin
                             Operation.OwnerWrite
                         ]
                         ResourceKind.Owner
                     "requireOwnerRead", one Operation.OwnerRead ResourceKind.Owner
                     "requireOrganizationAdmin", one Operation.OrganizationAdmin ResourceKind.Organization
                     "requireOrganizationWriteOrAdmin",
                     anyOf
                         [
                             Operation.OrganizationAdmin
                             Operation.OrganizationWrite
                         ]
                         ResourceKind.Organization
                     "requireOrganizationRead", one Operation.OrganizationRead ResourceKind.Organization
                     "requireRepositoryAdmin", one Operation.RepositoryAdmin ResourceKind.Repository
                     "requireRepositoryWriteOrAdmin",
                     anyOf
                         [
                             Operation.RepositoryAdmin
                             Operation.RepositoryWrite
                         ]
                         ResourceKind.Repository
                     "requireRepositoryRead", one Operation.RepositoryRead ResourceKind.Repository
                     "requireWholeRootRead", one Operation.RepositoryRead ResourceKind.Repository
                     "requireRepositoryWrite", one Operation.RepositoryWrite ResourceKind.Repository
                     "requireLibraryRead", one Operation.LibraryRead ResourceKind.Repository
                     "requireLibraryWrite", one Operation.LibraryWrite ResourceKind.Repository
                     "requireArtifactRepositoryRead", one Operation.RepositoryRead ResourceKind.Repository
                     "requireBranchAdmin", one Operation.BranchAdmin ResourceKind.Branch
                     "requireBranchWriteOrAdmin",
                     anyOf
                         [
                             Operation.BranchAdmin
                             Operation.BranchWrite
                         ]
                         ResourceKind.Branch
                     "requireBranchRead", one Operation.BranchRead ResourceKind.Branch
                     "requireBranchWrite", one Operation.BranchWrite ResourceKind.Branch
                     "requireApprovalPolicyManage", one Operation.ApprovalPolicyManage ResourceKind.Repository
                     "requireApprovalPolicyShow", one Operation.ApprovalPolicyManage ResourceKind.Repository
                     "requireApprovalPolicyUpdate", one Operation.ApprovalPolicyManage ResourceKind.Repository
                     "requireApprovalPolicyEnable", one Operation.ApprovalPolicyManage ResourceKind.Repository
                     "requireApprovalPolicyDisable", one Operation.ApprovalPolicyManage ResourceKind.Repository
                     "requireApprovalPolicyDelete", one Operation.ApprovalPolicyManage ResourceKind.Repository
                     "requireApprovalRequestRead", one Operation.ApprovalRequestRead ResourceKind.Repository
                     "requireApprovalRequestShow", one Operation.ApprovalRequestRead ResourceKind.Repository
                     "requireApprovalRequestHistory", one Operation.ApprovalRequestRead ResourceKind.Repository
                     "requireApprovalRequestApprove", one Operation.ApprovalRequestRespond ResourceKind.Repository
                     "requireApprovalRequestReject", one Operation.ApprovalRequestRespond ResourceKind.Repository
                     "requireWebhookRuleManage", one Operation.WebhookManage ResourceKind.Repository
                     "requireWebhookRuleShow", one Operation.WebhookManage ResourceKind.Repository
                     "requireWebhookRuleUpdate", one Operation.WebhookManage ResourceKind.Repository
                     "requireWebhookRuleEnable", one Operation.WebhookManage ResourceKind.Repository
                     "requireWebhookRuleDisable", one Operation.WebhookManage ResourceKind.Repository
                     "requireWebhookRuleDelete", one Operation.WebhookManage ResourceKind.Repository
                     "requireWebhookRuleTest", one Operation.WebhookManage ResourceKind.Repository
                     "requireWebhookDeliveryRead", one Operation.WebhookDeliveryRead ResourceKind.Repository
                     "requireWebhookDeliveryShow", one Operation.WebhookDeliveryRead ResourceKind.Repository
                     "requirePathWrite", upload
                     "requirePathWriteForUploadUri", upload
                     "requirePathWriteForContentBlockUploadUri", upload
                     "requirePathWriteForUploadSession", upload
                     "requirePathRead", one Operation.PathRead ResourceKind.Path
                     "requireAnnotatePathRead", one Operation.PathRead ResourceKind.Path
                     "requirePathReadForContentBlockDownloadUri", one Operation.PathRead ResourceKind.Path ]

    /// Matches a Startup.Server.fs permission wrapper name, such as `requireOwnerAdmin`, but not `requiresPermission`.
    let wrapperNameRegex = Regex("\\brequire[A-Z]\\w*", RegexOptions.CultureInvariant)

    /// Reads the `endpoints` table of Startup.Server.fs as (method, path, handler text) for every route it registers.
    /// Comments are removed first, so a commented-out wrapper doesn't count as a check.
    let parseStartupRouteHandlers () =
        let text = StartupSource.stripComments (File.ReadAllText(startupPath))
        let tableStart = text.IndexOf("let endpoints =", StringComparison.Ordinal)
        let tableEnd = text.IndexOf("let notFoundHandler", tableStart, StringComparison.Ordinal)

        if tableStart < 0 || tableEnd < 0 then
            invalidOp "Could not find the endpoints table in Startup.Server.fs."

        let table = text.Substring(tableStart, tableEnd - tableStart)
        let tokens = tokenRegex.Matches(table) |> Seq.toArray
        let mutable currentPrefix = String.Empty
        let mutable currentMethod = String.Empty
        let routes = ResizeArray<string * string * string>()

        for index in 0 .. tokens.Length - 1 do
            let token = tokens[index]

            if token.Groups["method"].Success then
                currentMethod <- token.Groups["method"].Value
            elif token.Groups["kind"].Value = "subRoute" then
                currentPrefix <- token.Groups["path"].Value
            else
                let handlerStart = token.Index + token.Length

                let handlerEnd = if index + 1 < tokens.Length then tokens[index + 1].Index else table.Length

                let path = currentPrefix + token.Groups["path"].Value
                routes.Add(currentMethod, path, table.Substring(handlerStart, handlerEnd - handlerStart))

        routes |> Seq.toList

    /// Derives what Startup.Server.fs enforces for a route from the permission wrappers around its handler.
    let startupSecurityFor (handlerText: string) =
        let wrappers =
            wrapperNameRegex.Matches(handlerText)
            |> Seq.map (fun wrapper -> wrapper.Value)
            |> Seq.toList

        let unknownWrappers =
            wrappers
            |> List.filter (fun wrapper -> not (startupWrapperSecurity.ContainsKey wrapper))

        if not unknownWrappers.IsEmpty then
            let unknown = String.Join(", ", unknownWrappers)
            invalidOp $"Startup.Server.fs uses permission wrappers this test does not know: {unknown}. Add them to startupWrapperSecurity."

        match wrappers with
        | [] when handlerText.Contains("AllowAnonymousAttribute", StringComparison.Ordinal) -> AllowAnonymous
        | [] -> Authenticated
        | [ wrapper ] -> startupWrapperSecurity[wrapper]
        | _ ->
            AllOf(
                wrappers
                |> List.map (fun wrapper -> startupWrapperSecurity[wrapper])
            )

    /// Verifies the manifest records the Startup wrappers and any additional checks in the handler.
    [<Test>]
    member _.ManifestAgreesWithStartupPermissionWrappers() =
        let startupRoutes = parseStartupRouteHandlers ()

        let checkedOutside =
            routesThatCheckOutsideStartupWrappers
            |> List.map (fun (method_, path, _, _) -> method_, path)
            |> Set.ofList

        let manifestSecurity (method_, path) =
            definitions
            |> List.tryFind (fun definition ->
                definition.Method = method_
                && definition.Path = path)
            |> Option.map (fun definition -> definition.Security)

        let disagreements =
            startupRoutes
            |> List.filter (fun (method_, path, _) -> not (checkedOutside.Contains(method_, path)))
            |> List.choose (fun (method_, path, handlerText) ->
                let wrapped = startupSecurityFor handlerText

                // DirectoryVersion.canStage checks Branch and path permissions after the RepositoryRead wrapper.
                let enforced =
                    match method_, path with
                    | "POST", "/directory/create"
                    | "POST", "/directory/saveDirectoryVersions" ->
                        AllOf [ wrapped
                                Authorized(Operation.BranchWrite, ResourceKind.Branch)
                                Authorized(Operation.PathWrite, ResourceKind.Path) ]
                    | _ -> wrapped

                match manifestSecurity (method_, path) with
                | Some recorded when recorded = enforced -> None
                | Some recorded -> Some $"{method_} {path}: expected {enforced} from the wrappers and handler, manifest records {recorded}."
                | None -> Some $"{method_} {path}: Startup.Server.fs registers it, the manifest does not.")

        if not disagreements.IsEmpty then
            Assert.Fail(
                $"EndpointAuthorizationManifest disagrees with Startup.Server.fs:{Environment.NewLine}{String.concat Environment.NewLine disagreements}"
            )

        // A route on the checks-outside list must really have no Startup wrapper, must register the handler the list
        // names, and the manifest must record exactly the check it makes. `/metrics` isn't in the endpoints table.
        let staleOutsideEntries =
            routesThatCheckOutsideStartupWrappers
            |> List.choose (fun (method_, path, checkedIn, expected) ->
                let registeredHandler =
                    startupRoutes
                    |> List.tryPick (fun (startupMethod, startupPath, handlerText) ->
                        if startupMethod = method_ && startupPath = path then Some handlerText else None)

                match registeredHandler, manifestSecurity (method_, path) with
                | Some handlerText, _ when wrapperNameRegex.IsMatch(handlerText) ->
                    Some $"{method_} {path} has a Startup.Server.fs wrapper; remove it from the checks-outside list."
                | Some handlerText, _ when not (Regex.IsMatch(handlerText, $"\\b{Regex.Escape(checkedIn)}\\b")) ->
                    Some $"{method_} {path} does not register {checkedIn}, the handler that makes its permission check."
                | _, None -> Some $"{method_} {path} is not in the manifest."
                | _, Some recorded when recorded = expected -> None
                | _, Some recorded -> Some $"{method_} {path} checks {expected} in {checkedIn}; the manifest records {recorded}.")

        Assert.That(staleOutsideEntries, Is.Empty)

    /// Verifies each permission wrapper's entry in startupWrapperSecurity names the operations and resource kinds its
    /// definition uses, including those in the function a wrapper calls to choose them at request time. It reads source
    /// text and runs no handler.
    [<Test>]
    member _.StartupWrapperTableMatchesWrapperDefinitions() =
        let serverDirectory = Path.GetDirectoryName startupPath

        let readSource (relativePath: string) = StartupSource.stripComments (File.ReadAllText(Path.Combine(serverDirectory, relativePath)))

        let startupText = readSource "Startup.Server.fs"

        let resolverSources =
            startupText
            :: ([
                    "ApprovalPolicy.Server.fs"
                    "ApprovalRequest.Server.fs"
                    "Webhook.Server.fs"
                    "Security/AuthorizationMiddleware.Server.fs"
                    "Security/StorageAuthorizationResources.Server.fs"
                ]
                |> List.map readSource)

        let definitionRegex = Regex("let\\s+(?<name>require[A-Z]\\w*)\\s*:\\s*HttpHandler\\s*=(?<body>.*?)(?=\\blet\\s)", RegexOptions.Singleline)

        let definedWrappers =
            definitionRegex.Matches(startupText)
            |> Seq.map (fun definition -> definition.Groups["name"].Value, definition.Groups["body"].Value)
            |> Seq.toList

        Assert.That(
            definedWrappers |> List.map fst |> Set.ofList,
            Is.EquivalentTo(startupWrapperSecurity.Keys),
            "startupWrapperSecurity must list every permission wrapper Startup.Server.fs defines, and no others."
        )

        // The functions that hold a check, or choose the operation or resource, on a wrapper's behalf.
        let resolverRegex =
            Regex("\\b(?:requiresWholeRootRead|requireUploadScope|artifactRepositoryPermissionFromQuery|resolveStored\\w+|\\w+Resources?FromContext)\\b")

        // These helpers build the resource, so the text read here names no kind. The Approval and Webhook helpers return a
        // Branch or a Repository resource depending on the stored scope.
        let resourceHelperRegex = Regex("\\bresourceFrom(?:Approval|Webhook)Scope\\b|\\bStorageAuthorizationResources\\.\\w+Resources?\\b")

        /// The source of the one function named `name`, up to the next line indented no deeper than it.
        let resolverDefinition name =
            let pattern = $"(?ms)^(?<indent> +)let {name}\\b.*?(?=^\\k<indent>\\S|\\z)"

            match resolverSources
                  |> List.collect (fun source ->
                      Regex.Matches(source, pattern)
                      |> Seq.map (fun definition -> definition.Value)
                      |> Seq.toList)
                with
            | [ definition ] -> definition
            | found -> invalidOp $"Expected one definition of {name} in the resolver sources, found {found.Length}."

        Assert.Multiple(
            Action (fun () ->
                for name, body in definedWrappers do
                    let checks =
                        resolverRegex.Matches(body)
                        |> Seq.map (fun resolver -> resolver.Value)
                        |> Seq.distinct
                        |> Seq.map resolverDefinition
                        |> Seq.append [ body ]
                        |> String.concat Environment.NewLine

                    /// The case names of `union` the wrapper's source uses.
                    let casesNamed union =
                        Regex.Matches(checks, $"\\b{union}\\.(?<case>\\w+)")
                        |> Seq.map (fun case -> case.Groups["case"].Value)
                        |> Set.ofSeq

                    let tableChecks = checksInSecurity startupWrapperSecurity[name]

                    Assert.That(
                        casesNamed "Operation",
                        Is.EquivalentTo(
                            tableChecks
                            |> List.map (fst >> string)
                            |> Set.ofList
                        ),
                        $"{name} operations in startupWrapperSecurity"
                    )

                    let namedKinds = casesNamed "Resource"

                    Assert.That(
                        namedKinds,
                        Is.SubsetOf(
                            tableChecks
                            |> List.map (snd >> string)
                            |> Set.ofList
                        ),
                        $"{name} resource kinds in startupWrapperSecurity"
                    )

                    if namedKinds.IsEmpty then
                        Assert.That(
                            resourceHelperRegex.IsMatch(checks),
                            Is.True,
                            $"{name} names no resource kind and calls no resource helper this test knows."
                        ))
        )

    /// Verifies the OrganizationAdmin wrapper confirms the request's owner is the one Grace recorded for the organization
    /// before it checks the permission, so an admin grant on one owner can't act on another owner's organization (#1254).
    [<Test>]
    member _.OrganizationAdminWrapperConfirmsTheRecordedOwner() =
        let text = File.ReadAllText(startupPath)

        let definition =
            Regex("let\\s+requireOrganizationAdmin\\s*:\\s*HttpHandler\\s*=(?<body>.*?)(?=///|\\blet\\s)", RegexOptions.Singleline)
                .Match(text)

        Assert.That(definition.Success, Is.True, "Startup.Server.fs must define requireOrganizationAdmin.")

        let body = definition.Groups["body"].Value
        Assert.That(body, Does.Contain "AuthorizationMiddleware.requiresPermissionOnRecordedScope")
        Assert.That(body, Does.Contain "AuthorizationMiddleware.organizationRecordedUnderRequestOwner")
        Assert.That(body, Does.Contain "getRecordedOrganizationOwner")

    /// Verifies deleting or undeleting an owner or an organization requires admin on it (#1254).
    [<Test>]
    member _.OwnerAndOrganizationDeleteAndUndeleteRequireAdmin() =
        [
            "POST", "/owner/delete"
            "POST", "/owner/undelete"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.OwnerAdmin, ResourceKind.Owner))

        [
            "POST", "/organization/delete"
            "POST", "/organization/undelete"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.OrganizationAdmin, ResourceKind.Organization))
