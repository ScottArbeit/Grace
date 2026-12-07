namespace Grace.Authorization.Tests

open Grace.Server.Security.EndpointAuthorizationManifest
open Grace.Types.Authorization
open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Contains tests covering endpoint authorization manifest behavior.
[<Parallelizable(ParallelScope.All)>]
type EndpointAuthorizationManifestTests() =

    let startupPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Startup.Server.fs"))

    let tokenRegex = Regex("(?<method>\\bGET\\b|\\bPOST\\b|\\bPUT\\b)\\s*\\[|(?<kind>subRoute|routef|route)\\s+\"(?<path>[^\"]+)\"", RegexOptions.Multiline)

    /// Parses startup routes.
    let parseStartupRoutes () =
        let text = File.ReadAllText(startupPath)
        let matches = tokenRegex.Matches(text)
        /// Tracks current Prefix changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentPrefix = String.Empty
        /// Tracks current Method changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentMethod = String.Empty
        let routes = ResizeArray<string * string>()

        for matchItem in matches do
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

                    routes.Add(currentMethod, fullPath)

        routes
        |> Seq.toList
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

    /// Reads the manifest entry for one route.
    let manifestSecurity method_ path =
        definitions
        |> List.find (fun definition ->
            definition.Method = method_
            && definition.Path = path)
        |> fun definition -> definition.Security

    /// Parses an `Operation` case name as written in Startup.Server.fs.
    let parseOperation (name: string) =
        let unionCase =
            Microsoft.FSharp.Reflection.FSharpType.GetUnionCases(typeof<Operation>)
            |> Array.find (fun case -> case.Name = name)

        Microsoft.FSharp.Reflection.FSharpValue.MakeUnion(unionCase, [||]) :?> Operation

    /// Splits F# source into code and literals. Returns the source with every comment blanked out (same length, line
    /// breaks kept), so commented-out code is never read as active, and the [start, end) span of each string literal in
    /// code. It tracks nested `(* *)` comments, `//` line comments, double-backtick identifiers, the `(*)` operator, and
    /// string and char literals: regular with escapes, verbatim `@"..."`, triple-quoted, and their `$` interpolated
    /// forms. Inside a block comment, char and string literals and `(*)` are read as the compiler reads them, so none of
    /// them opens or closes the comment. An unterminated literal, identifier, or comment fails loudly.
    let tokenizeSource (text: string) =
        let output = Text.StringBuilder(text.Length)
        let stringSpans = ResizeArray<int * int>()

        let charLiteral = Regex("\\G'(?:\\\\(?:u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8}|[0-9]{3}|[^\\n])|[^\\\\'\\n])'")

        let at (index: int) (token: string) =
            index + token.Length <= text.Length
            && String.CompareOrdinal(text, index, token, 0, token.Length) = 0

        /// Copies text[from..until) unchanged.
        let copy (from: int) (until: int) = output.Append(text, from, until - from) |> ignore

        /// Writes text[from..until) as spaces, keeping line breaks.
        let blank (from: int) (until: int) =
            for position in from .. until - 1 do
                let character = text[position]

                output.Append(if character = '\n' || character = '\r' then character else ' ')
                |> ignore

        /// The index just past the string literal that starts at `index`, or None when no string starts there.
        let tryStringEnd (index: int) =
            let mutable start = index
            let mutable verbatim = false

            while start < text.Length
                  && (text[start] = '$' || text[start] = '@') do
                if text[start] = '@' then verbatim <- true
                start <- start + 1

            if start >= text.Length || text[start] <> '"' then
                None
            elif at start "\"\"\"" then
                let close = text.IndexOf("\"\"\"", start + 3, StringComparison.Ordinal)

                if close < 0 then
                    invalidOp $"Unterminated triple-quoted string at offset {index}."

                // A triple-quoted string can end in more than three quotes; the last three close it.
                let mutable finish = close + 3

                while finish < text.Length && text[finish] = '"' do
                    finish <- finish + 1

                Some finish
            else
                let mutable position = start + 1
                let mutable finish = None

                while finish.IsNone do
                    if position >= text.Length then
                        invalidOp $"Unterminated string at offset {index}."

                    match text[position] with
                    | '\\' when not verbatim -> position <- position + 2
                    | '"' when
                        verbatim
                        && position + 1 < text.Length
                        && text[position + 1] = '"'
                        ->
                        position <- position + 2
                    | '"' -> finish <- Some(position + 1)
                    | _ -> position <- position + 1

                finish

        /// The index just past the string or char literal that starts at `index`, or None when none starts there.
        let tryLiteralEnd (index: int) =
            match text[index] with
            | '"'
            | '$'
            | '@' -> tryStringEnd index
            | '\'' ->
                let character = charLiteral.Match(text, index)

                if character.Success then Some(index + character.Length) else None
            | _ -> None

        let mutable index = 0
        let mutable depth = 0

        while index < text.Length do
            if depth > 0 then
                if at index "(*)" then
                    blank index (index + 3)
                    index <- index + 3
                else
                    match tryLiteralEnd index with
                    | Some finish ->
                        blank index finish
                        index <- finish
                    | None when at index "(*" ->
                        depth <- depth + 1
                        blank index (index + 2)
                        index <- index + 2
                    | None when at index "*)" ->
                        depth <- depth - 1
                        blank index (index + 2)
                        index <- index + 2
                    | None ->
                        blank index (index + 1)
                        index <- index + 1
            elif at index "``" then
                let close = text.IndexOf("``", index + 2, StringComparison.Ordinal)
                let lineEnd = text.IndexOf('\n', index)

                if close < 0 || (lineEnd >= 0 && close > lineEnd) then
                    invalidOp $"Unterminated double-backtick identifier at offset {index}."

                copy index (close + 2)
                index <- close + 2
            elif at index "(*)" then
                // The multiplication operator, not a comment.
                copy index (index + 3)
                index <- index + 3
            elif at index "(*" then
                depth <- 1
                blank index (index + 2)
                index <- index + 2
            elif at index "//" then
                let lineEnd = text.IndexOf('\n', index)
                let finish = if lineEnd < 0 then text.Length else lineEnd
                blank index finish
                index <- finish
            else
                match tryLiteralEnd index with
                | Some finish ->
                    if text[index] <> '\'' then stringSpans.Add((index, finish))
                    copy index finish
                    index <- finish
                | None ->
                    copy index (index + 1)
                    index <- index + 1

        if depth > 0 then invalidOp "Unterminated block comment."

        output.ToString(), stringSpans.ToArray()

    /// F# source with its comments blanked out.
    let blankComments (text: string) = fst (tokenizeSource text)

    /// Matches of `pattern` in tokenized source that start in code, not inside a string literal. When the pattern has a
    /// `quote` group, that quote must open a string literal.
    let codeMatches (text: string, stringSpans: (int * int) []) (pattern: string) =
        let insideString index =
            stringSpans
            |> Array.exists (fun (start, finish) -> start <= index && index < finish)

        let opensString index =
            stringSpans
            |> Array.exists (fun (start, _) -> start = index)

        Regex.Matches(text, pattern)
        |> Seq.filter (fun candidate ->
            let quote = candidate.Groups["quote"]

            not (insideString candidate.Index)
            && (not quote.Success || opensString quote.Index))
        |> Seq.toList

    /// The Branch guards Startup.Server.fs defines: guard name to the middleware helper it calls and the operations it
    /// checks, in order.
    let parseBranchGuards () =
        let tokens = tokenizeSource (File.ReadAllText(startupPath))

        codeMatches
            tokens
            "let\\s+(?<name>require\\w+)\\s*:\\s*HttpHandler\\s*=\\s*AuthorizationMiddleware\\.(?<helper>requiresPermission|requiresAnyPermission)\\s+(?:Operation\\.(?<op>\\w+)|\\[(?<ops>[^\\]]*)\\])\\s+branchResourceFromContext\\b"
        |> Seq.map (fun guard ->
            let operations =
                if guard.Groups["op"].Success then
                    [
                        parseOperation guard.Groups["op"].Value
                    ]
                else
                    Regex.Matches(guard.Groups["ops"].Value, "Operation\\.(\\w+)")
                    |> Seq.map (fun operation -> parseOperation operation.Groups[1].Value)
                    |> Seq.toList

            guard.Groups["name"].Value, (guard.Groups["helper"].Value, operations))
        |> Map.ofSeq

    /// The security a Branch guard enforces, written as a manifest entry.
    let branchGuardSecurity (helper: string, operations: Operation list) =
        match helper, operations with
        | "requiresPermission", [ operation ] -> Authorized(operation, ResourceKind.Branch)
        | _ ->
            operations
            |> List.map (fun operation -> Authorized(operation, ResourceKind.Branch))
            |> AnyOf

    /// Every active `/branch` registration in `source`, by path. Each `route "<path>"` code token counts, whatever handler
    /// follows it; text inside a string literal or a comment never counts. Each registration reads as Ok (Some guard) for
    /// `(composeHandlers guard Branch.X)`, Ok None for a bare `Branch.X` or `(Branch.X)`, or Error with the handler text
    /// when it has another form. A path registered twice keeps both entries.
    let parseBranchRouteGuardsIn (source: string) =
        let tokens = tokenizeSource source
        let text = fst tokens

        let blockStart =
            match codeMatches tokens "\\bsubRoute\\s+(?<quote>\")/branch\""
                  |> List.tryHead
                with
            | Some start -> start.Index
            | None -> invalidOp "The source has no active /branch subRoute."

        let blockEnd =
            codeMatches tokens "\\bsubRoute\\s+(?<quote>\")"
            |> List.tryFind (fun next -> next.Index > blockStart)
            |> Option.map (fun next -> next.Index)
            |> Option.defaultValue text.Length

        let guarded = Regex("\\G\\s+\\(composeHandlers\\s+(?<guard>\\w+)\\s+Branch\\.\\w+\\s*\\)")

        let bare = Regex("\\G\\s+(?:Branch\\.\\w+|\\(\\s*Branch\\.\\w+\\s*\\))")

        codeMatches tokens "\\broute\\s+(?<quote>\")(?<path>[^\"]*)\""
        |> List.filter (fun registration ->
            registration.Index > blockStart
            && registration.Index < blockEnd)
        |> List.map (fun registration ->
            let handlerStart = registration.Index + registration.Length
            let guardedHandler = guarded.Match(text, handlerStart)

            let handler =
                if guardedHandler.Success then
                    Ok(Some guardedHandler.Groups["guard"].Value)
                elif bare.Match(text, handlerStart).Success then
                    Ok None
                else
                    let handlerLength = min 80 (text.Length - handlerStart)

                    Error(text.Substring(handlerStart, handlerLength).Trim())

            let path = registration.Groups["path"].Value
            $"/branch{path}", handler)
        |> List.groupBy fst
        |> List.map (fun (path, registrations) -> path, registrations |> List.map snd)
        |> Map.ofList

    /// Every active `/branch` registration in Startup.Server.fs, by path.
    let parseBranchRouteGuards () = parseBranchRouteGuardsIn (File.ReadAllText(startupPath))

    /// The guard of the one active registration of `path`, or a description of why there isn't exactly one that this
    /// check can read.
    let singleBranchRouteGuard (registrations: Map<string, Result<string option, string> list>) path =
        match registrations |> Map.tryFind path with
        | None
        | Some [] -> Error $"Startup.Server.fs has no active registration of POST {path}."
        | Some [ Ok guard ] -> Ok guard
        | Some [ Error handler ] -> Error $"POST {path} is registered with a handler this check does not read: {handler}"
        | Some handlers -> Error $"Startup.Server.fs registers POST {path} {handlers.Length} times; it must register it once."

    /// The eleven Branch command routes #1242 guards.
    let branchCommandRoutes =
        [
            "/branch/delete"
            "/branch/enableAssign"
            "/branch/enableAutoRebase"
            "/branch/enableCheckpoint"
            "/branch/enableExternal"
            "/branch/enablePromotion"
            "/branch/enableSave"
            "/branch/enableTag"
            "/branch/setPromotionMode"
            "/branch/updateParentBranch"
            "/branch/rebase"
        ]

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
        |> assertRoutesUseSecurity (Authorized(Operation.PathWrite, ResourceKind.Path))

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
            "POST", "/directory/create", [ "RepositoryAdmin"; "RepositoryWrite" ]
            "POST", "/directory/saveDirectoryVersions", [ "RepositoryAdmin"; "RepositoryWrite" ]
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
            "POST", "/branch/save"
            "POST", "/branch/tag"
        ]
        |> assertRoutesUseSecurity (writeOrAdmin Operation.BranchAdmin Operation.BranchWrite ResourceKind.Branch)

        assertRouteDoesNotRequireSecurity "POST" "/branch/save" (Authorized(Operation.RepositoryWrite, ResourceKind.Repository))

    /// Verifies that deleting a branch and changing its settings or parent require BranchAdmin on that branch.
    [<Test>]
    member _.BranchDeleteAndSettingsRoutesRequireBranchAdmin() =
        Assert.Multiple(
            Action (fun () ->
                [
                    "POST", "/branch/delete"
                    "POST", "/branch/enableAssign"
                    "POST", "/branch/enableAutoRebase"
                    "POST", "/branch/enableCheckpoint"
                    "POST", "/branch/enableExternal"
                    "POST", "/branch/enablePromotion"
                    "POST", "/branch/enableSave"
                    "POST", "/branch/enableTag"
                    "POST", "/branch/setPromotionMode"
                    "POST", "/branch/updateParentBranch"
                ]
                |> assertRoutesUseSecurity (Authorized(Operation.BranchAdmin, ResourceKind.Branch)))
        )

    /// Verifies that rebase checks BranchWrite once. Every role that grants BranchAdmin also grants BranchWrite.
    [<Test>]
    member _.BranchRebaseRequiresOneBranchWriteCheck() = assertRouteSecurity "POST" "/branch/rebase" (Authorized(Operation.BranchWrite, ResourceKind.Branch))

    /// Verifies that each of the eleven Branch command routes registers, in Startup.Server.fs, a guard that enforces
    /// exactly its manifest entry. Removing or swapping a guard fails here even while the manifest stays right.
    [<Test>]
    member _.BranchCommandRoutesRegisterTheGuardTheirManifestEntryNames() =
        let guards = parseBranchGuards ()
        let registrations = parseBranchRouteGuards ()

        Assert.Multiple(
            Action (fun () ->
                for path in branchCommandRoutes do
                    match singleBranchRouteGuard registrations path with
                    | Error problem -> Assert.Fail(problem)
                    | Ok None -> Assert.Fail($"POST {path} is registered with no permission guard.")
                    | Ok (Some guardName) ->
                        match guards |> Map.tryFind guardName with
                        | None -> Assert.Fail($"POST {path} uses {guardName}, which is not a Branch permission guard.")
                        | Some guard ->
                            let expected = manifestSecurity "POST" path

                            Assert.That(
                                branchGuardSecurity guard,
                                Is.EqualTo(expected),
                                $"POST {path} registers {guardName}, which does not enforce its manifest entry {expected}."
                            ))
        )

    /// Verifies that the comment blanking the route checks rely on handles nested block comments and F# literal forms,
    /// and fails on an unterminated comment or string.
    [<Test>]
    member _.CommentBlankingKeepsLiteralsAndBlanksNestedComments() =
        let source =
            [
                "let a = \"(* not a comment *)\" // line comment route \"/x\""
                "(* outer (* inner *) still comment route \"/y\" *)"
                "let b = @\"verbatim \"\"quoted\"\" // not a comment\""
                "let c = \"\"\"triple \"quoted\" (* not a comment *)\"\"\""
                "let d = '\"'"
                "let e = $\"interp {a} // kept\""
                "let f = (*) 2 3"
                "(* comment with \"string *) inside\" still comment *)"
                "let g = 'x'"
            ]
            |> String.concat "\n"

        let active = blankComments source

        Assert.Multiple(
            Action (fun () ->
                Assert.That(active.Length, Is.EqualTo(source.Length))

                for kept in
                    [
                        "let a = \"(* not a comment *)\""
                        "let b = @\"verbatim \"\"quoted\"\" // not a comment\""
                        "let c = \"\"\"triple \"quoted\" (* not a comment *)\"\"\""
                        "let d = '\"'"
                        "let e = $\"interp {a} // kept\""
                        "let f = (*) 2 3"
                        "let g = 'x'"
                    ] do
                    Assert.That(active, Does.Contain(kept))

                for blanked in
                    [
                        "line comment"
                        "route \"/x\""
                        "inner"
                        "still comment"
                        "route \"/y\""
                        "inside"
                    ] do
                    Assert.That(active, Does.Not.Contain(blanked)))
        )

        Assert.Throws<InvalidOperationException> (fun () ->
            blankComments "let a = 1 (* open (* nested *)"
            |> ignore)
        |> ignore

        Assert.Throws<InvalidOperationException>(fun () -> blankComments "let a = \"open" |> ignore)
        |> ignore

    /// Verifies that comment blanking reads a char literal or `(*)` inside a block comment, and a double-backtick
    /// identifier holding `(*` or `*)`, as the compiler does. The source is valid F#.
    [<Test>]
    member _.CommentBlankingReadsCharLiteralsOperatorsAndBacktickIdentifiersAsTheCompilerDoes() =
        let source =
            [
                "(* '\"' then \"a *) b\" still comment one *)"
                "(* multiply with (*) inside, still comment two *)"
                "let ``open (* paren`` = 1"
                "let ``close *) paren`` = 2"
                "let kept = ``open (* paren`` + ``close *) paren``"
            ]
            |> String.concat "\n"

        let active = blankComments source

        Assert.Multiple(
            Action (fun () ->
                Assert.That(active.Length, Is.EqualTo(source.Length))

                for kept in
                    [
                        "let ``open (* paren`` = 1"
                        "let ``close *) paren`` = 2"
                        "let kept = ``open (* paren`` + ``close *) paren``"
                    ] do
                    Assert.That(active, Does.Contain(kept))

                for blanked in
                    [
                        "still comment one"
                        "still comment two"
                    ] do
                    Assert.That(active, Does.Not.Contain(blanked)))
        )

    /// Verifies that route parsing counts `route` and `subRoute` only as code: text inside a string literal never
    /// counts, and a double-backtick identifier holding `(*` or `*)` doesn't hide a registration. The source is valid F#.
    [<Test>]
    member _.RouteParsingCountsOnlyCodeTokens() =
        let source =
            [
                "let note = \"\"\"subRoute \"/branch\" [ route \"/real\" (Branch.Real) ]\"\"\""
                "let ``open (* paren`` = 1"
                ""
                "let endpoints ="
                "    ["
                "        subRoute"
                "            \"/branch\""
                "            ["
                "                let sample = \"\"\"route \"/real\" (Branch.Real)\"\"\""
                "                POST [ route \"/real\" (composeHandlers requireBranchAdmin Branch.Real) ]"
                "            ]"
                "        subRoute \"/next\" []"
                "    ]"
                ""
                "let ``close *) paren`` = 2"
            ]
            |> String.concat "\n"

        let guard = singleBranchRouteGuard (parseBranchRouteGuardsIn source) "/branch/real"

        Assert.That(guard, Is.EqualTo(Ok(Some "requireBranchAdmin"): Result<string option, string>), sprintf "POST /branch/real parsed as %A" guard)

    /// Verifies that the guard Startup.Server.fs registers for rebase makes one permission evaluation, and five
    /// assignment reads, for a caller holding BranchWriter or BranchAdmin. Grants are synthetic and the evaluator's
    /// assignment loader is injected; nothing leaves the process. An allowed caller never reaches the middleware's logging,
    /// so this test sets no environment variable and never initializes ApplicationContext.
    [<Test>]
    member _.BranchRebaseGuardMakesOnePermissionEvaluation() =
        task {
            let guardName =
                match singleBranchRouteGuard (parseBranchRouteGuards ()) "/branch/rebase" with
                | Ok (Some guardName) -> guardName
                | Ok None -> failwith "POST /branch/rebase is registered with no permission guard."
                | Error problem -> failwith problem

            let helper, operations =
                match parseBranchGuards () |> Map.tryFind guardName with
                | Some guard -> guard
                | None -> failwith $"POST /branch/rebase uses {guardName}, which is not a Branch permission guard."

            let principal = { PrincipalType = PrincipalType.User; PrincipalId = "rebase-evaluation-count" }
            let branch = Resource.Branch(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())

            let branchScope =
                match branch with
                | Resource.Branch (ownerId, organizationId, repositoryId, branchId) -> Scope.Branch(ownerId, organizationId, repositoryId, branchId)
                | _ -> failwith "Expected a Branch resource."

            for roleId in [ "BranchWriter"; "BranchAdmin" ] do
                let evaluations = ref 0
                let assignmentReads = ref 0
                let reached = ref false

                let loadAssignments (scope: Scope, _correlationId: string) =
                    System.Threading.Interlocked.Increment(&assignmentReads.contents)
                    |> ignore

                    if scope = branchScope then
                        Task.FromResult [ {
                                              Principal = principal
                                              Scope = scope
                                              RoleId = roleId
                                              Source = "test"
                                              SourceDetail = None
                                              CreatedAt = Grace.Shared.Utilities.getCurrentInstant ()
                                          } ]
                    else
                        Task.FromResult []

                let realEvaluator =
                    Grace.Server.Security.GracePermissionEvaluator(loadAssignments, (fun _ -> Task.FromResult []))
                    :> Grace.Server.Security.IGracePermissionEvaluator

                let countingEvaluator =
                    { new Grace.Server.Security.IGracePermissionEvaluator with
                        member _.CheckAsync(principals, claims, operation, resource) =
                            System.Threading.Interlocked.Increment(&evaluations.contents)
                            |> ignore

                            realEvaluator.CheckAsync(principals, claims, operation, resource)
                    }

                let context = Microsoft.AspNetCore.Http.DefaultHttpContext()

                context.User <-
                    System.Security.Claims.ClaimsPrincipal(
                        System.Security.Claims.ClaimsIdentity(
                            [
                                System.Security.Claims.Claim(Grace.Server.Security.PrincipalMapper.GraceUserIdClaim, principal.PrincipalId)
                            ],
                            "test"
                        )
                    )

                let services = Microsoft.Extensions.DependencyInjection.ServiceCollection()

                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(
                    services,
                    countingEvaluator
                )
                |> ignore

                context.RequestServices <- Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services)

                let fromContext = fun (_: Microsoft.AspNetCore.Http.HttpContext) -> Task.FromResult branch

                let guard =
                    match helper with
                    | "requiresPermission" -> Grace.Server.Security.AuthorizationMiddleware.requiresPermission operations.Head fromContext
                    | _ -> Grace.Server.Security.AuthorizationMiddleware.requiresAnyPermission operations fromContext

                let next =
                    fun (context: Microsoft.AspNetCore.Http.HttpContext) ->
                        reached.Value <- true
                        Task.FromResult(Some context)

                let! _ = guard next context

                Assert.That(reached.Value, Is.True, $"A {roleId} caller must pass the rebase guard {guardName}.")

                Assert.That(
                    evaluations.Value,
                    Is.EqualTo 1,
                    $"The rebase guard {guardName} made {evaluations.Value} permission evaluations for a {roleId} caller."
                )

                Assert.That(
                    assignmentReads.Value,
                    Is.EqualTo(
                        Grace.Shared.Authorization.scopesForResource branch
                        |> List.length
                    ),
                    $"The rebase guard {guardName} made {assignmentReads.Value} assignment reads for a {roleId} caller."
                )
        }

    /// Verifies that repository contained creation routes require repository write or admin operations.
    [<Test>]
    member _.RepositoryContainedCreationRoutesRequireRepositoryWriteOrAdminOperations() =
        [
            "POST", "/artifact/create"
            "POST", "/directory/create"
            "POST", "/directory/saveDirectoryVersions"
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
