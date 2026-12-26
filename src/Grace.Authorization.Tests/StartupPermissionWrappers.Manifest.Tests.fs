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

    let startupPath = StartupSource.startupPath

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

    /// Routes whose handler makes more checks after its Startup.Server.fs wrapper, with the one handler expression that
    /// makes them. DirectoryVersion.canStage checks Branch and path permissions for both.
    let routesThatAlsoCheckInHandler =
        let stagingChecks =
            [
                Authorized(Operation.BranchWrite, ResourceKind.Branch)
                Authorized(Operation.PathWrite, ResourceKind.Path)
            ]

        Map.ofList [ ("POST", "/directory/create"), ("(composeHandlers requireRepositoryRead DirectoryVersion.Create)", stagingChecks)
                     ("POST", "/directory/saveDirectoryVersions"),
                     ("(composeHandlers requireRepositoryRead DirectoryVersion.SaveDirectoryVersions)", stagingChecks) ]

    /// What StorageAuthorizationResources.requireUploadScope checks for every upload wrapper that delegates to it.
    let uploadScopeSecurity =
        AnyOf [ Authorized(Operation.PathWrite, ResourceKind.Repository)
                AllOf [ Authorized(Operation.RepositoryRead, ResourceKind.Repository)
                        Authorized(Operation.BranchWrite, ResourceKind.Branch) ] ]

    /// What each Startup.Server.fs permission wrapper requires, in the manifest's terms.
    let startupWrapperSecurity =
        let one operation resourceKind = Authorized(operation, resourceKind)

        let upload =
            AllOf [ one Operation.PathWrite ResourceKind.Path
                    uploadScopeSecurity ]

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

    /// Derives what Startup.Server.fs enforces for a route from the permission wrappers in its handler expression, and
    /// from its metadata when it has none.
    let startupSecurityFor (handler: string) (metadata: string) =
        let wrappers =
            wrapperNameRegex.Matches(handler)
            |> Seq.map (fun wrapper -> wrapper.Value)
            |> Seq.toList

        let unknownWrappers =
            wrappers
            |> List.filter (fun wrapper -> not (startupWrapperSecurity.ContainsKey wrapper))

        if not unknownWrappers.IsEmpty then
            let unknown = String.Join(", ", unknownWrappers)
            invalidOp $"Startup.Server.fs uses permission wrappers this test does not know: {unknown}. Add them to startupWrapperSecurity."

        match wrappers with
        | [] when metadata.Contains("AllowAnonymousAttribute", StringComparison.Ordinal) -> AllowAnonymous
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
        let startupRoutes = StartupSource.parseStartupRouteRegistrations ()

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

        let registeredMoreThanOnce =
            startupRoutes
            |> List.countBy (fun (method_, path, _, _) -> $"{method_} {path}")
            |> List.filter (fun (_, count) -> count > 1)

        Assert.That(registeredMoreThanOnce, Is.Empty, "Startup.Server.fs must register each route once.")

        let disagreements =
            startupRoutes
            |> List.filter (fun (method_, path, _, _) -> not (checkedOutside.Contains(method_, path)))
            |> List.choose (fun (method_, path, handler, metadata) ->
                let wrapped = startupSecurityFor handler metadata

                // The handler's own checks count only when the route registers the handler that makes them.
                let enforced =
                    match
                        routesThatAlsoCheckInHandler
                        |> Map.tryFind (method_, path)
                        with
                    | Some (checkingHandler, handlerChecks) when handler = checkingHandler -> AllOf(wrapped :: handlerChecks)
                    | _ -> wrapped

                match manifestSecurity (method_, path) with
                | Some recorded when recorded = enforced -> None
                | Some recorded -> Some $"{method_} {path}: expected {enforced} from the wrappers and handler {handler}, manifest records {recorded}."
                | None -> Some $"{method_} {path}: Startup.Server.fs registers it, the manifest does not.")

        if not disagreements.IsEmpty then
            Assert.Fail(
                $"EndpointAuthorizationManifest disagrees with Startup.Server.fs:{Environment.NewLine}{String.concat Environment.NewLine disagreements}"
            )

        // A route on the checks-outside list must register exactly the handler the list names, with no wrapper around it,
        // and the manifest must record exactly the check it makes. `/metrics` isn't in the endpoints table: its own
        // middleware makes the check, so it must have no registration here.
        let staleOutsideEntries =
            routesThatCheckOutsideStartupWrappers
            |> List.choose (fun (method_, path, checkedIn, expected) ->
                let registeredHandlers =
                    startupRoutes
                    |> List.filter (fun (startupMethod, startupPath, _, _) -> startupMethod = method_ && startupPath = path)
                    |> List.map (fun (_, _, handler, _) -> handler)

                let expectedHandlers = if path = "/metrics" then [] else [ checkedIn ]

                match manifestSecurity (method_, path) with
                | _ when registeredHandlers <> expectedHandlers ->
                    Some $"{method_} {path} must have exactly the handlers %A{expectedHandlers}; Startup.Server.fs registers %A{registeredHandlers}."
                | None -> Some $"{method_} {path} is not in the manifest."
                | Some recorded when recorded = expected -> None
                | Some recorded -> Some $"{method_} {path} checks {expected} in {checkedIn}; the manifest records {recorded}.")

        Assert.That(staleOutsideEntries, Is.Empty)

    /// Verifies the holder comparison route runs the comparison behind the SystemAdmin check, and that the diagnosis route
    /// still runs the diagnosis.
    [<TestCase("/admin/manifest-contribution/compare", "ManifestHolderComparison.Compare")>]
    [<TestCase("/admin/manifest-contribution/diagnose", "ManifestContributionDiagnosis.Diagnose")>]
    member _.ManifestContributionRouteRunsItsOwnHandlerForASystemAdmin(path: string, handler: string) =
        let registered =
            StartupSource.parseStartupRouteRegistrations ()
            |> List.filter (fun (_, startupPath, _, _) -> startupPath = path)
            |> List.map (fun (method_, _, handler, _) -> method_, handler)

        Assert.That(registered, Is.EqualTo [ "POST", $"(composeHandlers requireSystemAdmin {handler})" ])

    /// Verifies each permission wrapper's entry in startupWrapperSecurity names the operations and resource kinds its
    /// definition uses, including those in the function a wrapper calls to choose them at request time. An upload
    /// wrapper's own check is compared apart from the upload scope it delegates, because both can name the same operation
    /// or resource kind. It reads source text and runs no handler.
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

        // The functions that choose the operation or resource on a wrapper's behalf. requireUploadScope isn't one: it
        // makes checks of its own, compared separately below.
        let resolverRegex =
            Regex(
                "\\b(?:requiresWholeRootRead|artifactRepositoryPermissionFromQuery|resolveStored\\w+|\\w+Resources?FromContext"
                + "|(?<=StorageAuthorizationResources\\.)\\w+Resources?|contentBlockDownloadResource|pathResource)\\b"
            )

        // The Approval and Webhook helpers return a Branch or a Repository resource depending on the scope, so their
        // wrappers name no single kind.
        let scopeDependentResourceRegex = Regex("\\bresourceFrom(?:Approval|Webhook)Scope\\b")

        /// The source of the one function named `name`, up to the next line indented no deeper than it.
        let resolverDefinition name =
            let pattern = $"(?ms)^(?<indent> +)let (?:private |internal )?{name}\\b.*?(?=^\\k<indent>\\S|\\z)"

            match resolverSources
                  |> List.collect (fun source ->
                      Regex.Matches(source, pattern)
                      |> Seq.map (fun definition -> definition.Value)
                      |> Seq.toList)
                with
            | [ definition ] -> definition
            | found -> invalidOp $"Expected one definition of {name} in the resolver sources, found {found.Length}."

        /// Appends to `text` the definition of every resolver it uses, directly or through another resolver.
        let rec withResolvers (included: Set<string>) (text: string) =
            let added =
                (resolverRegex.Matches(text)
                 |> Seq.map (fun resolver -> resolver.Value)
                 |> Set.ofSeq)
                - included

            if added.IsEmpty then
                text
            else
                text
                + (added
                   |> Seq.map resolverDefinition
                   |> String.concat Environment.NewLine)
                |> withResolvers (included + added)

        /// The case names of `union` that `source` uses.
        let casesNamed union source =
            Regex.Matches(source, $"\\b{union}\\.(?<case>\\w+)")
            |> Seq.map (fun case -> case.Groups["case"].Value)
            |> Set.ofSeq

        Assert.Multiple(
            Action (fun () ->
                for name, body in definedWrappers do
                    let ownSecurity, tableDelegates =
                        match startupWrapperSecurity[name] with
                        | AllOf [ own; scope ] when scope = uploadScopeSecurity -> own, true
                        | own -> own, false

                    Assert.That(
                        body.Contains("|> StorageAuthorizationResources.requireUploadScope", StringComparison.Ordinal),
                        Is.EqualTo(tableDelegates),
                        $"{name} upload scope in startupWrapperSecurity"
                    )

                    let source = withResolvers Set.empty body
                    let ownChecks = checksInSecurity ownSecurity

                    Assert.That(
                        casesNamed "Operation" source,
                        Is.EquivalentTo(
                            ownChecks
                            |> List.map (fst >> string)
                            |> Set.ofList
                        ),
                        $"{name} operations in startupWrapperSecurity"
                    )

                    let namedKinds = casesNamed "Resource" source

                    if
                        not
                            (
                                namedKinds.IsEmpty
                                && scopeDependentResourceRegex.IsMatch source
                            )
                    then
                        Assert.That(
                            namedKinds,
                            Is.EquivalentTo(
                                ownChecks
                                |> List.map (snd >> string)
                                |> Set.ofList
                            ),
                            $"{name} resource kinds in startupWrapperSecurity"
                        )

                // requireUploadScope binds each resource to a local function, so each operation is read with the kind its
                // own function builds.
                let uploadScope = resolverDefinition "requireUploadScope"

                let uploadScopeKinds =
                    Regex.Matches(uploadScope, "\\blet (\\w+) _ = Task\\.FromResult\\(Resource\\.(\\w+)")
                    |> Seq.map (fun binding -> binding.Groups[1].Value, binding.Groups[2].Value)
                    |> Map.ofSeq

                let uploadScopeChecks =
                    Regex.Matches(uploadScope, "\\bOperation\\.(\\w+)\\s+(\\w+)")
                    |> Seq.map (fun check ->
                        check.Groups[1].Value,
                        uploadScopeKinds
                        |> Map.tryFind check.Groups[2].Value)
                    |> Seq.toList

                Assert.That(
                    uploadScopeChecks,
                    Is.EquivalentTo(
                        checksInSecurity uploadScopeSecurity
                        |> List.map (fun (operation, resourceKind) -> string operation, Some(string resourceKind))
                    ),
                    "requireUploadScope checks in the upload scope"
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
