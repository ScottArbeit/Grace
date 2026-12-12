namespace Grace.Authorization.Tests

open Grace.Server.Security.EndpointAuthorizationManifest
open Grace.Types.Authorization
open NUnit.Framework
open System

/// Why a route may need only sign-in, or nothing, in the endpoint authorization manifest (#1254). The texts document
/// handler behavior for reviewers; no test here runs a handler.
type SignInOnlyReason =
    /// An approved, deliberate exemption. The restriction names what the handler still enforces.
    | OpenByDesign of restriction: string
    /// A known authorization gap tracked by an issue. Never a permanent exemption.
    | KnownGap of issue: int * note: string

/// One route on the sign-in-only list, with the security the manifest must record for it.
type SignInOnlyRoute = { RouteMethod: string; RoutePath: string; ExpectedSecurity: EndpointSecurity; Reason: SignInOnlyReason }

/// A disagreement between the sign-in-only list and the endpoint authorization manifest.
type SignInOnlyFinding =
    /// A listed route that the manifest does not contain.
    | ListedRouteMissing of method_: string * path: string
    /// A listed route that the manifest contains more than once.
    | ListedRouteDuplicated of method_: string * path: string
    /// A sign-in-only or anonymous manifest route that the list does not name.
    | Unlisted of method_: string * path: string * actual: EndpointSecurity
    /// A listed route whose sign-in-only security changed, for example widened to anonymous.
    | SecurityChanged of method_: string * path: string * expected: EndpointSecurity * actual: EndpointSecurity
    /// A listed route that the manifest now guards with a permission, so its list entry is stale.
    | NowGuarded of method_: string * path: string * actual: EndpointSecurity
    /// A route the list names more than once.
    | NamedTwice of method_: string * path: string

/// Compares the sign-in-only list with endpoint authorization manifest definitions, in both directions.
module SignInOnlyRouteList =

    /// True for manifest security that needs only sign-in, or nothing.
    let isSignInOnly security =
        match security with
        | AllowAnonymous
        | Authenticated -> true
        | Authorized _
        | AnyOf _
        | AllOf _ -> false

    /// Every disagreement between the list and the manifest definitions.
    let compare (list: SignInOnlyRoute list) (definitions: EndpointSecurityDefinition list) =
        let namedTwice =
            list
            |> List.countBy (fun route -> route.RouteMethod, route.RoutePath)
            |> List.filter (fun (_, count) -> count > 1)
            |> List.map (fun ((method_, path), _) -> NamedTwice(method_, path))

        let listedFindings =
            list
            |> List.collect (fun route ->
                match definitions
                      |> List.filter (fun definition ->
                          definition.Method = route.RouteMethod
                          && definition.Path = route.RoutePath)
                    with
                | [] ->
                    [
                        ListedRouteMissing(route.RouteMethod, route.RoutePath)
                    ]
                | [ definition ] when not (isSignInOnly definition.Security) ->
                    [
                        NowGuarded(route.RouteMethod, route.RoutePath, definition.Security)
                    ]
                | [ definition ] when definition.Security <> route.ExpectedSecurity ->
                    [
                        SecurityChanged(route.RouteMethod, route.RoutePath, route.ExpectedSecurity, definition.Security)
                    ]
                | [ _ ] -> []
                | _ ->
                    [
                        ListedRouteDuplicated(route.RouteMethod, route.RoutePath)
                    ])

        let listed =
            list
            |> List.map (fun route -> route.RouteMethod, route.RoutePath)
            |> Set.ofList

        let unlisted =
            definitions
            |> List.filter (fun definition ->
                isSignInOnly definition.Security
                && not (listed.Contains(definition.Method, definition.Path)))
            |> List.map (fun definition -> Unlisted(definition.Method, definition.Path, definition.Security))

        namedTwice @ listedFindings @ unlisted

/// Contract tests for the list of routes that need only sign-in, or nothing (#1254). They read manifest metadata and
/// synthetic data only, so they prove neither live authorization nor the handler restrictions the list names.
[<Parallelizable(ParallelScope.All)>]
type SignInOnlyRouteListTests() =

    let route method_ path security reason = { RouteMethod = method_; RoutePath = path; ExpectedSecurity = security; Reason = reason }

    let signIn = OpenByDesign "Signing in and out, and the caller's own identity and tokens."
    let ownPermissions = OpenByDesign "The caller's own permissions and assignments, and the role definitions."

    let testSeed =
        OpenByDesign "Test seed route; the handler answers 404 unless GRACE_TESTING is 1 or ASPNETCORE_ENVIRONMENT or DOTNET_ENVIRONMENT is Development."

    let libraryContentLink =
        OpenByDesign
            "Signed content token that expires after 60 seconds; the handler answers 404 unless its signature and expiry validate and the item, content version and revision match the accepted Library change."

    let cacheFillRedemption =
        OpenByDesign
            "Signed permit that expires after 60 seconds; the handler also requires proof of possession (a signature over the permit from its bound key), an unchanged artifact binding, and current RepositoryRead for the permit's user."

    let publicKey = OpenByDesign "Publishes the public key that verifies signed artifact grants."
    let serviceProbe = OpenByDesign "Service root and health probe; return no tenant data."

    let notificationsGap =
        KnownGap(
            1244,
            "Connecting needs only sign-in. RegisterRepository and RegisterParentBranch join a group with no permission check; RegisterCurrentBranch already checks BranchRead and RegisterLibraryContent already checks LibraryRead."
        )

    /// Issue #1254: every sign-in-only route not approved as an exemption goes on the list as a known gap under #1253.
    let knownGap = KnownGap(1253, "Reaches no permission check; a child of #1253 proposes its permission.")

    /// The approved exemptions and the #1244 gap, from Issue #1254's approved exemption list. Not derived from the manifest.
    let approvedRoutes =
        [
            route "GET" "/" AllowAnonymous serviceProbe
            route "GET" "/healthz" AllowAnonymous serviceProbe
            route "GET" "/authenticate/login" AllowAnonymous signIn
            route "GET" "/authenticate/login/%s" AllowAnonymous signIn
            route "GET" "/authenticate/oidc/config" AllowAnonymous signIn
            route "GET" "/authenticate/logout" Authenticated signIn
            route "GET" "/authenticate/me" Authenticated signIn
            route "POST" "/authenticate/token/create" Authenticated signIn
            route "POST" "/authenticate/token/list" Authenticated signIn
            route "POST" "/authenticate/token/revoke" Authenticated signIn
            route "POST" "/authorize/check-permission" Authenticated ownPermissions
            route "POST" "/authorize/show" Authenticated ownPermissions
            route "GET" "/authorize/list-roles" Authenticated ownPermissions
            route "POST" "/approval/request/_seedGenerated" Authenticated testSeed
            route "POST" "/policy/_seedSnapshot" Authenticated testSeed
            route "GET" "/cache/artifact-grant-validation-key" AllowAnonymous publicKey
            route "POST" "/cache/redeemDirectoryVersionZipFill" AllowAnonymous cacheFillRedemption
            route "GET" "/libraries/content/%s" AllowAnonymous libraryContentLink
            route "GET" "/notifications" Authenticated notificationsGap
        ]

    /// The known gaps under #1253, grouped as #1253 counts them. Not derived from the manifest.
    let knownGapRoutes =
        let gaps prefix (names: string list) =
            names
            |> List.map (fun name -> route "POST" $"{prefix}/{name}" Authenticated knownGap)

        List.concat [
                      // #1242: eleven Branch commands.
                      gaps
                          "/branch"
                          [
                              "delete"
                              "enableAssign"
                              "enableAutoRebase"
                              "enableCheckpoint"
                              "enableExternal"
                              "enablePromotion"
                              "enableSave"
                              "enableTag"
                              "setPromotionMode"
                              "updateParentBranch"
                              "rebase"
                          ]
                      // #1243: four diff routes and the batch reference lookup.
                      gaps
                          "/diff"
                          [
                              "getDiff"
                              "getDiffBySha256Hash"
                              "getDiffByBlake3Hash"
                              "populate"
                          ]
                      gaps "/repository" [ "getReferencesByReferenceId" ]
                      // #1253's table of routes not yet filed.
                      gaps
                          "/repository"
                          [
                              "exists"
                              "getBranches"
                              "getBranchesByBranchId"
                              "isEmpty"
                              "setAllowsLargeFiles"
                              "setAnonymousAccess"
                              "setCheckpointDays"
                              "setDiffCacheDays"
                              "setDirectoryVersionCacheDays"
                              "setDefaultServerApiVersion"
                              "setConflictResolutionPolicy"
                              "setLogicalDeleteDays"
                              "setName"
                              "setRecordSaves"
                              "setSaveDays"
                              "setStatus"
                              "undelete"
                          ]
                      gaps
                          "/owner"
                          [
                              "listOrganizations"
                              "setDescription"
                              "setSearchVisibility"
                              "setType"
                          ]
                      gaps
                          "/organization"
                          [
                              "listRepositories"
                              "setDescription"
                              "setSearchVisibility"
                              "setType"
                          ]
                      gaps
                          "/branch"
                          [
                              "getEvents"
                              "getExternals"
                              "getCheckpoints"
                              "getCommits"
                              "getDiffsForReferenceType"
                              "getParentBranch"
                              "getPromotions"
                              "getRecursiveSize"
                              "getReference"
                              "getReferences"
                              "getSaves"
                              "getTags"
                              "getVersion"
                              "listContents"
                          ]
                      gaps
                          "/directory"
                          [
                              "get"
                              "getByDirectoryIds"
                              "getBySha256Hash"
                              "getByBlake3Hash"
                              "getDirectoryVersionsRecursive"
                              "getZipFile"
                          ]
                      gaps
                          "/promotion-set"
                          [
                              "get"
                              "get-events"
                              "update-input-promotions"
                              "recompute"
                              "apply"
                              "%O/resolve-conflicts"
                              "delete"
                          ]
                      gaps
                          "/review"
                          [
                              "notes"
                              "candidate/resolve"
                              "candidate/get"
                              "candidate/required-actions"
                              "candidate/attestations"
                              "report/get"
                              "candidate/retry"
                              "candidate/cancel"
                              "candidate/gate-rerun"
                              "checkpoint"
                              "resolve"
                              "deepen"
                          ]
                      gaps
                          "/queue"
                          [
                              "status"
                              "enqueue"
                              "pause"
                              "resume"
                              "dequeue"
                          ]
                      gaps "/validation-set" [ "get"; "update"; "delete" ]
                      gaps
                          "/reminder"
                          [
                              "list"
                              "get"
                              "delete"
                              "updateTime"
                              "reschedule"
                          ]
                      gaps "/policy" [ "current"; "acknowledge" ] ]

    /// The complete sign-in-only list.
    let signInOnlyRoutes = approvedRoutes @ knownGapRoutes

    let assertNoFindings (findings: SignInOnlyFinding list) =
        let text =
            findings
            |> List.map (sprintf "%A")
            |> String.concat Environment.NewLine

        Assert.That(findings, Is.Empty, $"The sign-in-only list disagrees with the manifest:{Environment.NewLine}{text}")

    /// A small synthetic list with one route of each reason.
    let syntheticList =
        [
            route "GET" "/synthetic/open" AllowAnonymous (OpenByDesign "synthetic")
            route "POST" "/synthetic/self" Authenticated (OpenByDesign "synthetic")
            route "POST" "/synthetic/gap" Authenticated (KnownGap(1, "synthetic"))
        ]

    /// A synthetic manifest that agrees with the synthetic list, plus one guarded route.
    let syntheticManifest =
        [
            endpoint "GET" "/synthetic/open" AllowAnonymous
            endpoint "POST" "/synthetic/self" Authenticated
            endpoint "POST" "/synthetic/gap" Authenticated
            endpoint "POST" "/synthetic/guarded" (Authorized(Operation.RepositoryAdmin, ResourceKind.Repository))
        ]

    let replaceSecurity path security (definitions: EndpointSecurityDefinition list) =
        definitions
        |> List.map (fun definition ->
            if definition.Path = path then
                { definition with Security = security }
            else
                definition)

    /// Every route the manifest records as sign-in-only or anonymous is on the list with that security, and every listed
    /// route is in the manifest once with it.
    [<Test>]
    member _.SignInOnlyListMatchesTheManifest() =
        SignInOnlyRouteList.compare signInOnlyRoutes definitions
        |> assertNoFindings

    /// The four routes approved for admin checks in #1254 are not on the list.
    [<Test>]
    member _.OwnerAndOrganizationDeleteAndUndeleteAreNotOnTheList() =
        let listed =
            signInOnlyRoutes
            |> List.map (fun item -> item.RouteMethod, item.RoutePath)
            |> Set.ofList

        for path in
            [
                "/owner/delete"
                "/owner/undelete"
                "/organization/delete"
                "/organization/undelete"
            ] do
            Assert.That(listed.Contains("POST", path), Is.False, $"POST {path} must not be on the sign-in-only list.")

    /// Notification group authorization stays a tracked gap under #1244, not a deliberate exemption.
    [<Test>]
    member _.NotificationsIsATrackedGapNotAnExemption() =
        let notifications =
            signInOnlyRoutes
            |> List.find (fun item ->
                item.RouteMethod = "GET"
                && item.RoutePath = "/notifications")

        match notifications.Reason with
        | KnownGap (issue, _) -> Assert.That(issue, Is.EqualTo(1244))
        | other -> Assert.Fail($"GET /notifications must stay a known gap under #1244, not {other}.")

    /// A synthetic manifest that agrees with the synthetic list yields no findings.
    [<Test>]
    member _.SyntheticAgreementHasNoFindings() =
        SignInOnlyRouteList.compare syntheticList syntheticManifest
        |> assertNoFindings

    /// A listed route missing from the manifest, or in it twice, is reported.
    [<Test>]
    member _.SyntheticMissingAndDuplicatedRoutesAreReported() =
        let missing =
            syntheticManifest
            |> List.filter (fun item -> item.Path <> "/synthetic/self")

        Assert.That(
            SignInOnlyRouteList.compare syntheticList missing,
            Is.EqualTo(
                [
                    ListedRouteMissing("POST", "/synthetic/self")
                ]
            )
        )

        let duplicated =
            syntheticManifest
            @ [
                endpoint "POST" "/synthetic/self" Authenticated
            ]

        Assert.That(
            SignInOnlyRouteList.compare syntheticList duplicated,
            Is.EqualTo(
                [
                    ListedRouteDuplicated("POST", "/synthetic/self")
                ]
            )
        )

    /// A sign-in-only or anonymous route nobody listed is reported, including one dropped from the list while it stays
    /// in the manifest; a new guarded route is not.
    [<Test>]
    member _.SyntheticUnlistedRoutesAreReported() =
        let extra =
            syntheticManifest
            @ [
                endpoint "POST" "/synthetic/new-open" AllowAnonymous
                endpoint "POST" "/synthetic/new-signed-in" Authenticated
                endpoint "POST" "/synthetic/new-guarded" (Authorized(Operation.RepositoryWrite, ResourceKind.Repository))
            ]

        Assert.That(
            SignInOnlyRouteList.compare syntheticList extra,
            Is.EqualTo(
                [
                    Unlisted("POST", "/synthetic/new-open", AllowAnonymous)
                    Unlisted("POST", "/synthetic/new-signed-in", Authenticated)
                ]
            )
        )

        let dropped =
            syntheticList
            |> List.filter (fun item -> item.RoutePath <> "/synthetic/gap")

        Assert.That(
            SignInOnlyRouteList.compare dropped syntheticManifest,
            Is.EqualTo(
                [
                    Unlisted("POST", "/synthetic/gap", Authenticated)
                ]
            )
        )

    /// Widening a sign-in route to anonymous is reported as a security change.
    [<Test>]
    member _.SyntheticWidenedRouteIsReported() =
        let widened =
            syntheticManifest
            |> replaceSecurity "/synthetic/self" AllowAnonymous

        Assert.That(
            SignInOnlyRouteList.compare syntheticList widened,
            Is.EqualTo(
                [
                    SecurityChanged("POST", "/synthetic/self", Authenticated, AllowAnonymous)
                ]
            )
        )

    /// A listed route that the manifest now guards is reported as stale.
    [<Test>]
    member _.SyntheticGuardedListedRouteIsReportedAsStale() =
        let guard = Authorized(Operation.RepositoryAdmin, ResourceKind.Repository)

        let guarded =
            syntheticManifest
            |> replaceSecurity "/synthetic/gap" guard

        Assert.That(
            SignInOnlyRouteList.compare syntheticList guarded,
            Is.EqualTo(
                [
                    NowGuarded("POST", "/synthetic/gap", guard)
                ]
            )
        )

    /// A route named twice on the list, even under different reasons, is reported.
    [<Test>]
    member _.SyntheticRouteNamedTwiceIsReported() =
        let twice =
            syntheticList
            @ [
                route "POST" "/synthetic/gap" Authenticated (OpenByDesign "synthetic")
            ]

        Assert.That(SignInOnlyRouteList.compare twice syntheticManifest, Is.EqualTo([ NamedTwice("POST", "/synthetic/gap") ]))
