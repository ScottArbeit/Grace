namespace Grace.Authorization.Tests

open Grace.Shared.Authorization
open Grace.Shared.Utilities
open Grace.Types.Authorization
open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions

/// Pins that a Reference-creating Branch route authorizes against the resolved Branch and creates its Reference on that same Branch.
[<Parallelizable(ParallelScope.All)>]
type BranchReferenceDestinationTests() =

    let sourceRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))

    let readSource relativePath = File.ReadAllText(Path.Combine(sourceRoot, relativePath))

    /// Builds a pattern that matches the tokens in order with any whitespace between them.
    let tokens (parts: string list) =
        parts
        |> List.map Regex.Escape
        |> String.concat @"\s*"

    let countMatches (text: string) (pattern: string) = Regex.Matches(text, pattern).Count

    /// Returns the text of a top-level `let <name>` member, ending before the next top-level member or doc comment.
    let memberBody (text: string) (name: string) =
        let found = Regex.Match(text, $@"(?ms)^    let {Regex.Escape name}\b.*?(?=^    (let\b|///|\[<|module\b|type\b))")
        Assert.That(found.Success, Is.True, $"Expected to find top-level member '{name}'.")
        found.Value

    /// The Reference-creating Branch routes, their Branch.Server handlers, and the BranchCommand cases they send.
    let referenceRoutes =
        [
            "/assign", "Assign", "Assign"
            "/checkpoint", "Checkpoint", "Checkpoint"
            "/commit", "Commit", "Commit"
            "/createExternal", "CreateExternal", "CreateExternal"
            "/promote", "Promote", "Promote"
            "/save", "Save", "Save"
            "/tag", "Tag", "Tag"
        ]

    let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")
    let branchA = Guid.Parse("44444444-4444-4444-4444-444444444444")
    let branchB = Guid.Parse("55555555-5555-5555-5555-555555555555")
    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "user-1" }

    /// Verifies Startup guards each Reference-creating route with Branch write or admin on the resolved Branch.
    [<Test>]
    member _.ReferenceRoutesAreGuardedByBranchWriteOrAdminOnTheResolvedBranch() =
        let startup = readSource (Path.Combine("Grace.Server", "Startup.Server.fs"))

        Assert.That(
            countMatches
                startup
                (tokens [ "let branchResourceFromContext (context: HttpContext) ="
                          "task {"
                          "let graceIds = Services.getGraceIds context"
                          "return Resource.Branch(graceIds.OwnerId, graceIds.OrganizationId, graceIds.RepositoryId, graceIds.BranchId)" ]),
            Is.EqualTo(1),
            "branchResourceFromContext must authorize against the Branch that ValidateIds resolved into GraceIds."
        )

        Assert.That(
            countMatches
                startup
                (tokens [ "let requireBranchWriteOrAdmin: HttpHandler ="
                          "AuthorizationMiddleware.requiresAnyPermission"
                          "["
                          "Operation.BranchAdmin"
                          "Operation.BranchWrite"
                          "]"
                          "branchResourceFromContext" ]),
            Is.EqualTo(1),
            "requireBranchWriteOrAdmin must require BranchAdmin or BranchWrite on branchResourceFromContext."
        )

        for path, handler, _ in referenceRoutes do
            let guarded =
                tokens [ $"route \"{path}\""
                         "(composeHandlers requireBranchWriteOrAdmin"
                         $"Branch.{handler})" ]

            Assert.That(countMatches startup guarded, Is.EqualTo(1), $"POST /branch{path} must compose requireBranchWriteOrAdmin before Branch.{handler}.")

    /// Verifies each handler dispatches to the Branch actor keyed by the resolved Branch ID, after overwriting request IDs.
    [<Test>]
    member _.ReferenceHandlersDispatchToTheResolvedBranch() =
        let branchServer = readSource (Path.Combine("Grace.Server", "Branch.Server.fs"))
        let dispatch = memberBody branchServer "processCommandWithPostSuccess"

        let overwrite = Regex.Match(dispatch, tokens [ "parameters.BranchId <- graceIds.BranchIdString" ])
        let validate = Regex.Match(dispatch, tokens [ "let validationResults = validations parameters" ])
        let build = Regex.Match(dispatch, tokens [ "let! cmd = command parameters" ])

        Assert.That(overwrite.Success, Is.True, "processCommandWithPostSuccess must overwrite the request BranchId with the resolved BranchId.")
        Assert.That(validate.Success && build.Success, Is.True, "processCommandWithPostSuccess must validate and build the command from parameters.")
        Assert.That(overwrite.Index, Is.LessThan(validate.Index), "The resolved BranchId must be in place before validations read parameters.")
        Assert.That(overwrite.Index, Is.LessThan(build.Index), "The resolved BranchId must be in place before the command is built.")

        Assert.That(
            countMatches dispatch (tokens [ "Branch.CreateActorProxy graceIds.BranchId graceIds.RepositoryId correlationId" ]),
            Is.EqualTo(1),
            "processCommandWithPostSuccess must dispatch to the Branch actor for the resolved BranchId."
        )

        Assert.That(countMatches dispatch "CreateActorProxy", Is.EqualTo(1), "processCommandWithPostSuccess must dispatch to exactly one actor.")

        for name in
            [
                "processCommand"
                "processCommandWithFailure"
            ] do
            Assert.That(
                countMatches (memberBody branchServer name) (tokens [ "processCommandWithPostSuccess context validations command" ]),
                Is.EqualTo(1),
                $"{name} must delegate to processCommandWithPostSuccess."
            )

        for _, handler, _ in referenceRoutes do
            let body = memberBody branchServer $"{handler}: HttpHandler"

            Assert.That(
                countMatches body @"return!\s*processCommand(WithFailure)?\s+context\s+validations\b",
                Is.EqualTo(1),
                $"Branch.{handler} must dispatch through processCommand."
            )

            Assert.That(countMatches body "CreateActorProxy", Is.EqualTo(0), $"Branch.{handler} must not dispatch to an actor of its own choosing.")

    /// Verifies the Branch actor creates each Reference on its own Branch.
    [<Test>]
    member _.BranchActorCreatesReferencesOnItsOwnBranch() =
        let actor = readSource (Path.Combine("Grace.Actors", "Branch.Actor.fs"))

        let createOnCurrentBranch =
            tokens [ "referenceId,"
                     "branchDto.RepositoryId,"
                     "ReferenceCommand.Create("
                     "referenceId,"
                     "branchDto.OwnerId,"
                     "branchDto.OrganizationId,"
                     "branchDto.RepositoryId,"
                     "branchDto.BranchId," ]

        Assert.That(
            countMatches
                actor
                (@"let createFromCurrentBranch\b[^=]*=\s*"
                 + createOnCurrentBranch),
            Is.EqualTo(1),
            "createFromCurrentBranch must create the Reference on the actor's own Branch."
        )

        for _, _, commandCase in referenceRoutes do
            let mapsToCurrentBranch = $@"\|\s*BranchCommand\.{commandCase}\s*\([^)]*\)\s*->\s*return\s+Some\s*\(\s*createFromCurrentBranch\b"

            Assert.That(
                countMatches actor mapsToCurrentBranch,
                Is.EqualTo(1),
                $"BranchCommand.{commandCase} must create its Reference through createFromCurrentBranch."
            )

    /// Verifies a Branch write grant on one Branch does not authorize Reference creation on a sibling Branch.
    [<Test>]
    member _.BranchWriteGrantOnOneBranchDoesNotAuthorizeASiblingBranch() =
        let roleCatalog = RoleCatalog.getAll ()

        let assignment =
            {
                Principal = principal
                Scope = Scope.Branch(ownerId, organizationId, repositoryId, branchA)
                RoleId = "BranchWriter"
                Source = "test"
                SourceDetail = None
                CreatedAt = getCurrentInstant ()
            }

        let decide operation branchId =
            checkPermission roleCatalog [ assignment ] [] [ principal ] Set.empty operation (Resource.Branch(ownerId, organizationId, repositoryId, branchId))

        match decide Operation.BranchWrite branchA with
        | Allowed _ -> ()
        | Denied reason -> Assert.Fail($"Expected BranchWriter on Branch A to allow BranchWrite on Branch A, but got Denied: {reason}")

        for operation in
            [
                Operation.BranchWrite
                Operation.BranchAdmin
            ] do
            match decide operation branchB with
            | Denied _ -> ()
            | Allowed reason -> Assert.Fail($"Expected BranchWriter on Branch A not to allow {operation} on Branch B, but got Allowed: {reason}")
