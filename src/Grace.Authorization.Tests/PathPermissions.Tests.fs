namespace Grace.Authorization.Tests

open FsCheck
open Grace.Shared.Authorization
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic

/// Contains tests covering path permissions behavior.
[<Parallelizable(ParallelScope.All)>]
type PathPermissionsTests() =

    let ownerId = Guid.Parse("11111111-1111-1111-1111-111111111111")
    let organizationId = Guid.Parse("22222222-2222-2222-2222-222222222222")
    let repositoryId = Guid.Parse("33333333-3333-3333-3333-333333333333")

    let principal = { PrincipalType = PrincipalType.User; PrincipalId = "user-1" }

    /// Builds a deterministic assignment fixture for the authorization path Permissions assertions.
    let createAssignment scope roleId =
        { Principal = principal; Scope = scope; RoleId = roleId; Source = "test"; SourceDetail = None; CreatedAt = getCurrentInstant () }

    /// Builds one directory rule for the caller's engineering claim.
    let rule path permissions =
        {
            Path = path
            Permissions =
                List<ClaimPermission>(
                    permissions
                    |> List.map (fun permission -> { Claim = "engineering"; DirectoryPermission = permission })
                )
        }

    /// Checks the decision after both path rules and repository roles have been considered.
    let decide assignments rules operation path =
        let resource = Resource.Path(ownerId, organizationId, repositoryId, path)
        checkPermission (RoleCatalog.getAll ()) assignments rules [ principal ] (Set.singleton "engineering") operation resource

    /// Rebuilding parents is allowed, staging outside the assigned subtree is forbidden.
    [<Test>]
    member _.StageOnlyAssignedDirectoriesAndStructuralParents() =
        let policy =
            directoryWritePaths
                false
                [
                    rule "/src/client" [ DirectoryPermission.Modify ]
                    rule "src/client/private" [ DirectoryPermission.NoAccess ]
                ]
                (Set.singleton "engineering")

        for path in
            [
                "."
                "/"
                "src"
                "src/client"
                "src/client/lib"
                "/src/"
                "/src/client/"
                "/src/client/lib/"
            ] do
            Assert.That(canStageDirectory policy path, Is.True, path)

        for path in
            [
                "src/server"
                "src/client2"
                "src/client/private"
                "src/client/../server"
                "/src/client"
                "//"
                "/src/client/private/"
                "/src/server/"
                "/src/client/../server/"
                "//src/client//"
            ] do
            Assert.That(canStageDirectory policy path, Is.False, path)

    /// The proposed tree may reuse a denied sibling but cannot change or remove it.
    [<Test>]
    member _.CompareDestinationAndProposedTree() =
        let nodes = Dictionary<Guid, DirectoryVersion>()

        let directory path children files =
            let id = Guid.NewGuid()
            let node = DirectoryVersion(DirectoryVersionId = id, RepositoryId = repositoryId, RelativePath = path)

            for child in children do
                node.Directories.Add child

            for file, hash in files do
                node.Files.Add(FileVersion(RelativePath = file, Sha256Hash = hash))

            nodes.Add(id, node)
            id

        let server = directory "src/server" [] [ "src/server/app.fs", "old" ]
        let client hash = directory "src/client" [] [ "src/client/app.fs", hash ]
        let root children readme = directory "." [ directory "src" children [] ] [ "README.md", readme ]
        let old = root [ client "old"; server ] "old"

        let policy =
            directoryWritePaths
                false
                [
                    rule "src/client" [ DirectoryPermission.Modify ]
                ]
                (Set.singleton "engineering")

        let compare policy before after =
            (checkDirectoryChanges policy repositoryId (fun id -> System.Threading.Tasks.Task.FromResult nodes[id]) before after)
                .GetAwaiter()
                .GetResult()

        let proposed = root [ client "new"; server ] "old"
        Assert.That(compare policy old proposed, Is.True)
        // The two accepted root spellings must give the same decision in either direction.
        nodes[proposed].RelativePath <- "/"
        Assert.That(compare policy old proposed, Is.True)
        Assert.That(compare policy proposed old, Is.True)
        let slashClient = directory "/src/client/" [] [ "src/client/app.fs", "new" ]

        let slashTree =
            directory
                "/"
                [
                    directory "/src/" [ slashClient; server ] []
                ]
                [ "README.md", "old" ]

        Assert.That(compare policy old slashTree, Is.True)
        Assert.That(compare policy slashTree old, Is.True)
        Assert.That(compare policy slashTree (root [ client "new" ] "old"), Is.False)
        Assert.That(compare policy proposed (root [ client "new"; server ] "changed"), Is.False)
        Assert.That(compare policy old (root [ client "new"; server ] "changed"), Is.False)
        Assert.That(compare policy old (root [ client "new" ] "old"), Is.False)

        let changedSibling =
            root
                [
                    client "old"
                    directory "src/server" [] [ "src/server/app.fs", "changed" ]
                ]
                "old"

        Assert.That(compare policy changedSibling proposed, Is.False)

        let denied =
            directoryWritePaths
                true
                [
                    rule "/src/server" [ DirectoryPermission.NoAccess ]
                ]
                (Set.singleton "engineering")

        Assert.That(compare denied old proposed, Is.True)
        Assert.That(compare denied old changedSibling, Is.False)
        let misplaced = directory "src/client" [] [ "src/server/app.fs", "new" ]
        Assert.That(compare policy old (root [ misplaced; server ] "old"), Is.False)

    /// A repository grant cannot reopen a denied directory, even with a more specific grant.
    [<Test>]
    member _.DenialSurvivesEveryDescendantGrant() =
        let admin = createAssignment (Scope.Repository(ownerId, organizationId, repositoryId)) "RepositoryAdmin"

        /// Vary the depth of the denial and the distance to the requested file independently.
        let property (NonNegativeInt depth) (NonNegativeInt distance) =
            let directory = "src" + String.replicate depth "/internal"

            let target =
                directory
                + String.replicate distance "/child"
                + "/file.txt"

            let deny = rule directory [ DirectoryPermission.NoAccess ]
            let allow = rule target [ DirectoryPermission.FullControl ]

            [ PathRead; PathWrite ]
            |> List.forall (fun operation ->
                [ [ allow; deny ]; [ deny; allow ] ]
                |> List.forall (fun rules ->
                    match decide [ admin ] rules operation target with
                    | Denied _ -> true
                    | Allowed _ -> false))

        Check.QuickThrowOnFailure property

    /// A directory grant reaches nested files but stops at a sibling with a similar name.
    [<Test>]
    member _.DirectoryGrantsRespectSegmentBoundaries() =
        let rules =
            [
                rule "/src/docs" [ DirectoryPermission.Modify ]
            ]

        match decide [] rules PathWrite @"\src\docs\guide\index.md", decide [] rules PathWrite "/src/docs-old/index.md" with
        | Allowed _, Denied _ -> ()
        | results -> Assert.Fail($"Expected write access only inside docs, got {results}.")

    /// Read alone leaves writes to roles, while a same-level denial overrides a grant for the subtree.
    [<Test>]
    member _.InheritedRulesPreservePrecedenceAndFallthrough() =
        let admin = createAssignment (Scope.Repository(ownerId, organizationId, repositoryId)) "RepositoryAdmin"

        let rules =
            [
                rule "." [ DirectoryPermission.Read ]
                rule
                    "docs/private"
                    [
                        DirectoryPermission.Modify
                        DirectoryPermission.NoAccess
                    ]
            ]

        match decide [] rules PathRead "docs/index.md", decide [ admin ] rules PathWrite "docs/index.md", decide [ admin ] rules PathWrite "docs/private/file"
            with
        | Allowed _, Allowed _, Denied _ -> ()
        | results -> Assert.Fail($"Expected inherited read, role write and denied private write, got {results}.")

    /// A deeper grant cannot lift a denial, and that denial cannot block a sibling.
    [<Test>]
    member _.DenialStaysWithinItsSubtree() =
        let rules =
            [
                rule "src" [ DirectoryPermission.Modify ]
                rule "src/private" [ DirectoryPermission.NoAccess ]
                rule "src/private/public/" [ DirectoryPermission.Modify ]
            ]

        match decide [] rules PathRead "src/private/public/file", decide [] rules PathRead "src/private-old/file" with
        | Denied _, Allowed _ -> ()
        | results -> Assert.Fail($"Expected only the sibling to be readable, got {results}.")

    /// Verifies that path separators are normalized.
    [<Test>]
    member _.NormalizesPathSeparators() =
        let permissions = List<ClaimPermission>()
        permissions.Add({ Claim = "engineering"; DirectoryPermission = DirectoryPermission.Modify })

        let pathPermissions =
            [
                { Path = "/images"; Permissions = permissions }
            ]

        let claims = Set.ofList [ "engineering" ]

        let result = checkPathPermission pathPermissions claims "\\images" PathWrite

        match result with
        | Some (Allowed _) -> ()
        | Some (Denied reason) -> Assert.Fail($"Expected Allowed but got Denied: {reason}")
        | None -> Assert.Fail("Expected path permission to match normalized path.")

    /// Verifies that weird paths do not throw and deny by default.
    [<Test>]
    member _.WeirdPathsDoNotThrowAndDenyByDefault() =
        let weirdPaths =
            [
                ""
                " "
                "."
                ".."
                "../x"
                "./x"
                "//"
                "///"
                "/../x"
                "/./x"
            ]

        for path in weirdPaths do
            let resource = Resource.Path(ownerId, organizationId, repositoryId, path)

            let result = checkPermission (RoleCatalog.getAll ()) [] [] [ principal ] Set.empty Operation.PathRead resource

            match result with
            | Denied _ -> ()
            | Allowed reason -> Assert.Fail($"Expected Denied but got Allowed for '{path}': {reason}")
