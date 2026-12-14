namespace Grace.Authorization.Tests

open Grace.Server.Security.EndpointAuthorizationManifest
open Grace.Types.Authorization
open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions

/// Contains tests covering endpoint authorization manifest behavior.
[<Parallelizable(ParallelScope.All)>]
type EndpointAuthorizationManifestTests() =

    let startupPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Startup.Server.fs"))

    let tokenRegex = Regex("(?<method>\\bGET\\b|\\bPOST\\b|\\bPUT\\b)\\s*\\[|(?<kind>subRoute|routef|route)\\s+\"(?<path>[^\"]+)\"", RegexOptions.Multiline)

    /// Removes F# comments from source text: nested (* *) block comments by depth, and // line comments, while keeping
    /// string literals (including "https://..." and triple-quoted strings) intact. Newlines are kept so layout survives.
    let stripComments (text: string) =
        let result = Text.StringBuilder(text.Length)
        let mutable index = 0
        let mutable blockDepth = 0

        let startsWithAt (token: string) position =
            position + token.Length <= text.Length
            && String.CompareOrdinal(text, position, token, 0, token.Length) = 0

        while index < text.Length do
            if blockDepth > 0 then
                if startsWithAt "(*" index then
                    blockDepth <- blockDepth + 1
                    index <- index + 2
                elif startsWithAt "*)" index then
                    blockDepth <- blockDepth - 1
                    index <- index + 2
                else
                    if text[index] = '\n' then result.Append('\n') |> ignore
                    index <- index + 1
            elif startsWithAt "\"\"\"" index then
                let closing = text.IndexOf("\"\"\"", index + 3, StringComparison.Ordinal)
                let stop = if closing < 0 then text.Length else closing + 3
                result.Append(text, index, stop - index) |> ignore
                index <- stop
            elif text[index] = '"' then
                let start = index
                index <- index + 1

                while index < text.Length && text[index] <> '"' do
                    if text[index] = '\\' then index <- index + 1
                    index <- index + 1

                index <- min text.Length (index + 1)

                result.Append(text, start, index - start)
                |> ignore
            elif startsWithAt "(*)" index then
                // The multiplication operator section, not a comment.
                result.Append("(*)") |> ignore
                index <- index + 3
            elif startsWithAt "(*" index then
                blockDepth <- 1
                index <- index + 2
            elif startsWithAt "//" index then
                while index < text.Length && text[index] <> '\n' do
                    index <- index + 1
            else
                result.Append(text[index]) |> ignore
                index <- index + 1

        result.ToString()

    /// Parses startup route registrations from active (comment-free) code as (method, full path, handler expression).
    /// The handler expression is the whitespace-normalized text after the route's path, up to its `|>` metadata or the
    /// next route token, so it reads the same whether the registration spans one line or several.
    let parseStartupRouteRegistrations () =
        let text = stripComments (File.ReadAllText(startupPath))
        let matches = tokenRegex.Matches(text) |> Seq.toArray
        /// Tracks current Prefix changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentPrefix = String.Empty
        /// Tracks current Method changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentMethod = String.Empty
        let routes = ResizeArray<string * string * string>()

        for matchIndex in 0 .. matches.Length - 1 do
            let matchItem = matches[matchIndex]

            if matchItem.Groups["method"].Success then
                currentMethod <- matchItem.Groups["method"].Value
            elif matchItem.Groups["kind"].Success then
                let kind = matchItem.Groups["kind"].Value
                let path = matchItem.Groups["path"].Value

                if kind = "subRoute" then
                    currentPrefix <- path
                else if String.IsNullOrWhiteSpace currentMethod then
                    invalidOp $"Missing HTTP method before route '{path}'."
                else
                    let fullPath =
                        if String.IsNullOrWhiteSpace currentPrefix then
                            path
                        else
                            $"{currentPrefix}{path}"

                    let handlerStart = matchItem.Index + matchItem.Length

                    let handlerEnd =
                        if matchIndex + 1 < matches.Length then
                            matches[matchIndex + 1].Index
                        else
                            text.Length

                    let handlerText = text.Substring(handlerStart, handlerEnd - handlerStart)
                    let metadataStart = handlerText.IndexOf("|>", StringComparison.Ordinal)

                    let handler =
                        (if metadataStart >= 0 then
                             handlerText.Substring(0, metadataStart)
                         else
                             handlerText)
                            .Trim([| ' '; '\t'; '\r'; '\n'; '['; ']' |])
                        // Collapse whitespace, then drop it just inside parentheses, so layout never changes the text.
                        |> fun expression -> Regex.Replace(expression, "\\s+", " ")
                        |> fun expression -> Regex.Replace(expression, "\\( | \\)", (fun (m: Match) -> m.Value.Trim()))

                    routes.Add(currentMethod, fullPath, handler)

        routes |> Seq.toList

    /// Parses startup routes.
    let parseStartupRoutes () =
        parseStartupRouteRegistrations ()
        |> List.map (fun (method_, path, _) -> method_, path)
        |> List.append [ ("GET", "/metrics")
                         ("GET", "/notifications") ]

    /// Asserts route security.
    let assertRouteSecurity method_ path (expectedSecurity: EndpointSecurity) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            Assert.That(
                definition.Security,
                Is.EqualTo(expectedSecurity),
                $"Expected {method_} {path} to use {expectedSecurity}, but manifest uses {definition.Security}."
            )
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Asserts routes use security.
    let assertRoutesUseSecurity expectedSecurity routes =
        for method_, path in routes do
            assertRouteSecurity method_ path expectedSecurity

    /// Exercises includes security coverage for the authorization endpoint Authorization Manifest contract.
    let rec includesSecurity expectedSecurity actualSecurity =
        actualSecurity = expectedSecurity
        || match actualSecurity with
           | AnyOf requirements
           | AllOf requirements ->
               requirements
               |> List.exists (includesSecurity expectedSecurity)
           | _ -> false

    /// Asserts route requires security.
    let assertRouteRequiresSecurity method_ path (expectedSecurity: EndpointSecurity) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            Assert.That(
                includesSecurity expectedSecurity definition.Security,
                Is.True,
                $"Expected {method_} {path} to require {expectedSecurity}, but manifest uses {definition.Security}."
            )
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Asserts route does not require security.
    let assertRouteDoesNotRequireSecurity method_ path (unexpectedSecurity: EndpointSecurity) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            Assert.That(
                includesSecurity unexpectedSecurity definition.Security,
                Is.False,
                $"Expected {method_} {path} not to require {unexpectedSecurity}, but manifest uses {definition.Security}."
            )
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Exercises write or admin coverage for the authorization endpoint Authorization Manifest contract.
    let writeOrAdmin adminOperation writeOperation resourceKind =
        AnyOf [ Authorized(adminOperation, resourceKind)
                Authorized(writeOperation, resourceKind) ]

    /// Exercises operations in security coverage for the authorization endpoint Authorization Manifest contract.
    let rec operationsInSecurity security =
        match security with
        | Authorized (operation, _) -> [ operation ]
        | AnyOf requirements
        | AllOf requirements -> requirements |> List.collect operationsInSecurity
        | AllowAnonymous
        | Authenticated -> []

    /// Asserts route uses canonical operation names.
    let assertRouteUsesCanonicalOperationNames method_ path (expectedOperationNames: string list) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            let actualOperationNames =
                definition.Security
                |> operationsInSecurity
                |> List.map string
                |> List.toArray

            Assert.That(actualOperationNames, Is.EquivalentTo(expectedOperationNames), $"{method_} {path} must use canonical full operation names.")

            let abbreviatedNames =
                actualOperationNames
                |> Array.filter (fun operationName ->
                    [
                        "OrgAdmin"
                        "OrgWrite"
                        "RepoAdmin"
                        "RepoWrite"
                    ]
                    |> List.contains operationName)

            Assert.That(abbreviatedNames, Is.Empty, $"{method_} {path} must not use stale abbreviated operation names.")
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Verifies that manifest covers all routes.
    [<Test>]
    member _.ManifestCoversAllRoutes() =
        let startupRoutes = parseStartupRoutes () |> Set.ofList

        let manifestRoutes =
            definitions
            |> List.map (fun definition -> definition.Method, definition.Path)
            |> Set.ofList

        let missing = startupRoutes - manifestRoutes

        if missing.Count > 0 then
            let missingText =
                missing
                |> Seq.sort
                |> Seq.map (fun (method, path) -> $"{method} {path}")
                |> String.concat Environment.NewLine

            Assert.Fail($"EndpointAuthorizationManifest is missing routes:{Environment.NewLine}{missingText}")

        let extra = manifestRoutes - startupRoutes

        if extra.Count > 0 then
            let extraText =
                extra
                |> Seq.sort
                |> Seq.map (fun (method, path) -> $"{method} {path}")
                |> String.concat Environment.NewLine

            Assert.Fail($"EndpointAuthorizationManifest includes routes not in Startup.Server.fs:{Environment.NewLine}{extraText}")

    /// Verifies that manifest does not contain duplicates.
    [<Test>]
    member _.ManifestDoesNotContainDuplicates() =
        let duplicates =
            definitions
            |> List.groupBy (fun definition -> definition.Method, definition.Path)
            |> List.choose (fun (key, entries) -> if entries.Length > 1 then Some key else None)

        if duplicates.Length > 0 then
            let message =
                duplicates
                |> List.map (fun (method, path) -> $"{method} {path}")
                |> String.concat Environment.NewLine

            Assert.Fail($"EndpointAuthorizationManifest contains duplicate entries:{Environment.NewLine}{message}")

    /// Verifies the catalog is readable with repository read, catalog changes stay repository-admin, and Library content
    /// operations use the specialized Library roles.
    [<Test>]
    member _.LibraryContentRoutesUseAcceptedRepositoryPolicies() =
        // Every working copy needs the Library roots to keep Library files out of version control, including copies
        // whose users have no Library role, so reading the catalog needs only repository read.
        assertRouteSecurity "POST" "/libraries/catalog/get" (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

        [
            "POST", "/libraries/list"
            "POST", "/libraries/bootstrap/start"
            "POST", "/libraries/bootstrap/continue"
            "POST", "/libraries/changes/get"
            "POST", "/libraries/content/read"
            "POST", "/libraries/status/get"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.LibraryRead, ResourceKind.Repository))

        [
            "POST", "/libraries/changes/submit"
            "POST", "/libraries/content/prepare"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.LibraryWrite, ResourceKind.Repository))

        [
            "POST", "/libraries/add"
            "POST", "/libraries/remove"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryAdmin, ResourceKind.Repository))

        assertRouteSecurity "GET" "/libraries/content/%s" AllowAnonymous

    /// Verifies that approval policy routes require repository policy manage.
    [<Test>]
    member _.ApprovalPolicyRoutesRequireRepositoryPolicyManage() =
        [
            "POST", "/approval/policy/create"
            "POST", "/approval/policy/list"
            "POST", "/approval/policy/show"
            "POST", "/approval/policy/update"
            "POST", "/approval/policy/enable"
            "POST", "/approval/policy/disable"
            "POST", "/approval/policy/delete"
            "POST", "/approval/policy/evaluate"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.ApprovalPolicyManage, ResourceKind.Repository))

    /// Verifies that approval request routes use expected repository policies.
    [<Test>]
    member _.ApprovalRequestRoutesUseExpectedRepositoryPolicies() =
        [
            "POST", "/approval/request/list"
            "POST", "/approval/request/show"
            "POST", "/approval/request/history"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.ApprovalRequestRead, ResourceKind.Repository))

        [
            "POST", "/approval/request/approve"
            "POST", "/approval/request/reject"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.ApprovalRequestRespond, ResourceKind.Repository))

        assertRouteSecurity "POST" "/approval/request/_seedGenerated" Authenticated

    /// Verifies that policy and queue routes use authenticated access.
    [<Test>]
    member _.PolicyAndQueueRoutesUseAuthenticatedAccess() =
        [
            "POST", "/policy/acknowledge"
            "POST", "/policy/current"
            "POST", "/policy/_seedSnapshot"
            "POST", "/queue/dequeue"
            "POST", "/queue/enqueue"
            "POST", "/queue/pause"
            "POST", "/queue/resume"
            "POST", "/queue/status"
        ]
        |> assertRoutesUseSecurity Authenticated

    /// Verifies that webhook routes use expected repository policies.
    [<Test>]
    member _.WebhookRoutesUseExpectedRepositoryPolicies() =
        [
            "POST", "/webhook/rule/create"
            "POST", "/webhook/rule/list"
            "POST", "/webhook/rule/show"
            "POST", "/webhook/rule/update"
            "POST", "/webhook/rule/enable"
            "POST", "/webhook/rule/disable"
            "POST", "/webhook/rule/delete"
            "POST", "/webhook/rule/test"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.WebhookManage, ResourceKind.Repository))

        [
            "POST", "/webhook/delivery/list"
            "POST", "/webhook/delivery/show"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.WebhookDeliveryRead, ResourceKind.Repository))

    /// Verifies that authorization routes use expected authenticated and admin policies.
    [<Test>]
    member _.AuthorizationRoutesUseExpectedAuthenticatedAndAdminPolicies() =
        [
            "GET", "/authorize/list-roles"
            "POST", "/authorize/check-permission"
            "POST", "/authorize/show"
        ]
        |> assertRoutesUseSecurity Authenticated

        [
            "POST", "/authorize/grant-role"
            "POST", "/authorize/list-role-assignments"
            "POST", "/authorize/revoke-role"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.SystemAdmin, ResourceKind.System))

        [
            "POST", "/authorize/list-path-permissions"
            "POST", "/authorize/remove-path-permission"
            "POST", "/authorize/upsert-path-permission"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryAdmin, ResourceKind.Repository))

    /// Verifies that auth routes use expected anonymous and authenticated policies.
    [<Test>]
    member _.AuthRoutesUseExpectedAnonymousAndAuthenticatedPolicies() =
        [
            "GET", "/authenticate/login"
            "GET", "/authenticate/login/%s"
            "GET", "/authenticate/oidc/config"
        ]
        |> assertRoutesUseSecurity AllowAnonymous

        [
            "GET", "/authenticate/logout"
            "GET", "/authenticate/me"
            "POST", "/authenticate/token/create"
            "POST", "/authenticate/token/list"
            "POST", "/authenticate/token/revoke"
        ]
        |> assertRoutesUseSecurity Authenticated

    /// Verifies that authentication and authorization routes do not keep legacy prefixes.
    [<Test>]
    member _.AuthenticationAndAuthorizationRoutesDoNotKeepLegacyPrefixes() =
        let legacyRoutes =
            definitions
            |> List.filter (fun definition ->
                definition.Path.StartsWith("/auth/", StringComparison.Ordinal)
                || definition.Path.StartsWith("/access/", StringComparison.Ordinal))

        if not legacyRoutes.IsEmpty then
            legacyRoutes
            |> List.map (fun definition -> $"{definition.Method} {definition.Path}")
            |> String.concat Environment.NewLine
            |> fun routes -> Assert.Fail($"Legacy auth/access routes must not remain in EndpointAuthorizationManifest:{Environment.NewLine}{routes}")

    /// Verifies that metrics and manual routes use expected policies.
    [<Test>]
    member _.MetricsAndManualRoutesUseExpectedPolicies() =
        assertRouteSecurity "GET" "/metrics" (Authorized(Operation.SystemAdmin, ResourceKind.System))
        assertRouteSecurity "GET" "/notifications" Authenticated
        assertRouteSecurity "GET" "/usage/storage" (Authorized(Operation.OwnerAdmin, ResourceKind.Owner))

    /// Verifies that storage routes use expected path and repository policies.
    [<Test>]
    member _.StorageRoutesUseExpectedPathAndRepositoryPolicies() =
        [
            "POST", "/storage/getDownloadUri"
            "POST", "/storage/getContentBlockDownloadUri"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.PathRead, ResourceKind.Path))

        [
            "POST", "/storage/discoverContentBlocks"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

        [
            "POST", "/storage/claimReuseRanges"
            "POST", "/storage/confirmContentBlockUpload"
            "POST", "/storage/finalizeManifestUpload"
            "POST", "/storage/getContentBlockUploadUri"
            "POST", "/storage/getUploadMetadataForFiles"
            "POST", "/storage/getUploadUri"
            "POST", "/storage/issueDedupeDiscovery"
            "POST", "/storage/registerContentBlockUpload"
            "POST", "/storage/startManifestUploadSession"
        ]
        |> assertRoutesUseSecurity (
            AllOf [ Authorized(Operation.PathWrite, ResourceKind.Path)
                    AnyOf [ Authorized(Operation.PathWrite, ResourceKind.Repository)
                            AllOf [ Authorized(Operation.RepositoryRead, ResourceKind.Repository)
                                    Authorized(Operation.BranchWrite, ResourceKind.Branch) ] ] ]
        )

    /// Verifies RepositoryRead for the batch Reference lookup and all Diff routes in the manifest and Startup.
    [<TestCase("/repository/getReferencesByReferenceId", "Repository.GetReferencesByReferenceId")>]
    [<TestCase("/diff/getDiff", "Diff.GetDiff")>]
    [<TestCase("/diff/getDiffBySha256Hash", "Diff.GetDiffBySha256Hash")>]
    [<TestCase("/diff/getDiffByBlake3Hash", "Diff.GetDiffByBlake3Hash")>]
    [<TestCase("/diff/populate", "Diff.Populate")>]
    member _.DiffAndBatchReferenceRoutesRequireRepositoryRead(path: string, handler: string) =
        assertRouteSecurity "POST" path (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

        // Check every POST registration of this path across route groups and line breaks.
        let registeredHandlers =
            parseStartupRouteRegistrations ()
            |> List.filter (fun (method_, routePath, _) -> method_ = "POST" && routePath = path)
            |> List.map (fun (_, _, registeredHandler) -> registeredHandler)

        Assert.That(
            registeredHandlers,
            Is.EqualTo(
                [
                    $"(composeHandlers requireRepositoryRead {handler})"
                ]
            ),
            $"Startup.Server.fs must register POST {path} once, guarded with requireRepositoryRead."
        )

    /// Verifies that scope creation routes require parent write or admin operations.
    [<Test>]
    member _.ScopeCreationRoutesRequireParentWriteOrAdminOperations() =
        [
            "POST", "/owner/create", writeOrAdmin Operation.SystemAdmin Operation.SystemOperate ResourceKind.System
            "POST", "/organization/create", writeOrAdmin Operation.OwnerAdmin Operation.OwnerWrite ResourceKind.Owner
            "POST", "/repository/create", writeOrAdmin Operation.OrganizationAdmin Operation.OrganizationWrite ResourceKind.Organization
            "POST", "/branch/create", writeOrAdmin Operation.RepositoryAdmin Operation.RepositoryWrite ResourceKind.Repository
        ]
        |> List.iter (fun (method_, path, expectedSecurity) -> assertRouteSecurity method_ path expectedSecurity)

        assertRouteDoesNotRequireSecurity "POST" "/branch/create" (Authorized(Operation.BranchWrite, ResourceKind.Branch))

    /// Verifies that creation route operations use canonical full names.
    [<Test>]
    member _.CreationRouteOperationsUseCanonicalFullNames() =
        [
            "POST", "/owner/create", [ "SystemAdmin"; "SystemOperate" ]
            "POST", "/organization/create", [ "OwnerAdmin"; "OwnerWrite" ]
            "POST",
            "/repository/create",
            [
                "OrganizationAdmin"
                "OrganizationWrite"
            ]
            "POST", "/branch/create", [ "RepositoryAdmin"; "RepositoryWrite" ]
            "POST",
            "/directory/create",
            [
                "RepositoryRead"
                "BranchWrite"
                "PathWrite"
            ]
            "POST",
            "/directory/saveDirectoryVersions",
            [
                "RepositoryRead"
                "BranchWrite"
                "PathWrite"
            ]
        ]
        |> List.iter (fun (method_, path, expectedOperationNames) -> assertRouteUsesCanonicalOperationNames method_ path expectedOperationNames)

    /// Verifies that branch reference creation routes use branch write or admin not repository scope creation.
    [<Test>]
    member _.BranchReferenceCreationRoutesUseBranchWriteOrAdminNotRepositoryScopeCreation() =
        [
            "POST", "/branch/assign"
            "POST", "/branch/checkpoint"
            "POST", "/branch/commit"
            "POST", "/branch/createExternal"
            "POST", "/branch/promote"
            "POST", "/branch/rebase"
            "POST", "/branch/save"
            "POST", "/branch/tag"
        ]
        |> assertRoutesUseSecurity (writeOrAdmin Operation.BranchAdmin Operation.BranchWrite ResourceKind.Branch)

        assertRouteDoesNotRequireSecurity "POST" "/branch/save" (Authorized(Operation.RepositoryWrite, ResourceKind.Repository))

    /// Verifies that repository contained creation routes require repository write or admin operations.
    [<Test>]
    member _.RepositoryContainedCreationRoutesRequireRepositoryWriteOrAdminOperations() =
        [
            "POST", "/artifact/create"
            "POST", "/promotion-set/create"
            "POST", "/reminder/create"
            "POST", "/validation-set/create"
            "POST", "/validation-result/record"
            "POST", "/work/create"
        ]
        |> assertRoutesUseSecurity (writeOrAdmin Operation.RepositoryAdmin Operation.RepositoryWrite ResourceKind.Repository)

    /// Verifies that branch annotate requires branch read and path read.
    [<Test>]
    member _.BranchAnnotateRequiresBranchReadAndPathRead() =
        assertRouteRequiresSecurity "POST" "/branch/annotate" (Authorized(Operation.BranchRead, ResourceKind.Branch))
        assertRouteRequiresSecurity "POST" "/branch/annotate" (Authorized(Operation.PathRead, ResourceKind.Path))

    /// Verifies that selected work item routes use expected policies.
    [<Test>]
    member _.SelectedWorkItemRoutesUseExpectedPolicies() =
        [
            "POST", "/work/add-summary"
            "POST", "/work/description/clear"
            "POST", "/work/description/set"
            "POST", "/work/link/artifact"
            "POST", "/work/link/promotion-set"
            "POST", "/work/link/reference"
            "POST", "/work/links/remove/artifact"
            "POST", "/work/links/remove/artifact-type"
            "POST", "/work/links/remove/promotion-set"
            "POST", "/work/links/remove/reference"
            "POST", "/work/update"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryWrite, ResourceKind.Repository))

        [
            "POST", "/work/get"
            "POST", "/work/links/list"
            "POST", "/work/attachments/list"
            "POST", "/work/attachments/show"
            "POST", "/work/attachments/download"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

    /// Verifies that only `get` and `undelete` on the repository itself keep answering when the repository a request
    /// names is deleted; every other route that names one answers RepositoryIsDeleted (#1220).
    [<Test>]
    member _.OnlyRepositoryGetAndUndeleteStayOpenOnADeletedRepository() =
        let openRoutes =
            definitions
            |> List.filter (fun definition -> definition.OpenWhenRepositoryDeleted)
            |> List.map (fun definition -> definition.Method, definition.Path)

        Assert.That(
            openRoutes,
            Is.EquivalentTo [ "POST", "/repository/get"
                              "POST", "/repository/undelete" ]
        )

        for method_, path in openRoutes do
            Assert.That(isOpenWhenRepositoryDeleted method_ path, Is.True, $"{method_} {path}")

        Assert.That(isOpenWhenRepositoryDeleted "POST" "/branch/get", Is.False)
