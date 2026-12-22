namespace Grace.Shared

open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open System

/// Contains authorization helpers.
module Authorization =

    /// Contains role catalog helpers.
    module RoleCatalog =

        /// Explicit service assignment checked at queue dispatch, without inherited operation permissions.
        [<Literal>]
        let QueueProcessor = "QueueProcessor"

        let private scopeSystem = "system"
        let private scopeOwner = "owner"
        let private scopeOrganization = "organization"
        let private scopeRepository = "repository"
        let private scopeBranch = "branch"

        let private systemAdminOperations =
            set [ SystemAdmin
                  SystemOperate
                  SystemRead
                  OwnerAdmin
                  OwnerWrite
                  OwnerRead
                  OrganizationAdmin
                  OrganizationWrite
                  OrganizationRead
                  RepositoryAdmin
                  RepositoryWrite
                  RepositoryRead
                  LibraryRead
                  LibraryWrite
                  BranchAdmin
                  BranchWrite
                  BranchRead
                  PathRead
                  PathWrite
                  ApprovalPolicyManage
                  ApprovalRequestRead
                  ApprovalRequestRespond
                  WebhookManage
                  WebhookDeliveryRead ]

        let private systemOperatorOperations =
            set [ SystemOperate
                  SystemRead
                  OwnerAdmin
                  OwnerWrite
                  OwnerRead
                  OrganizationAdmin
                  OrganizationWrite
                  OrganizationRead
                  RepositoryAdmin
                  RepositoryWrite
                  RepositoryRead
                  LibraryRead
                  LibraryWrite
                  BranchAdmin
                  BranchWrite
                  BranchRead
                  PathRead
                  PathWrite
                  ApprovalPolicyManage
                  ApprovalRequestRead
                  ApprovalRequestRespond
                  WebhookManage
                  WebhookDeliveryRead ]

        let private systemReaderOperations =
            set [ SystemRead
                  OwnerRead
                  OrganizationRead
                  RepositoryRead
                  BranchRead
                  PathRead
                  ApprovalRequestRead
                  WebhookDeliveryRead ]

        let private ownerAdminOperations =
            set [ OwnerAdmin
                  OwnerWrite
                  OwnerRead
                  OrganizationAdmin
                  OrganizationWrite
                  OrganizationRead
                  RepositoryAdmin
                  RepositoryWrite
                  RepositoryRead
                  LibraryRead
                  LibraryWrite
                  BranchAdmin
                  BranchWrite
                  BranchRead
                  PathRead
                  PathWrite
                  ApprovalPolicyManage
                  ApprovalRequestRead
                  ApprovalRequestRespond
                  WebhookManage
                  WebhookDeliveryRead ]

        let private ownerContributorOperations =
            set [ OwnerWrite
                  OwnerRead
                  OrganizationWrite
                  OrganizationRead
                  RepositoryWrite
                  RepositoryRead
                  BranchWrite
                  BranchRead
                  PathWrite
                  PathRead ]

        let private ownerReaderOperations =
            set [ OwnerRead
                  OrganizationRead
                  RepositoryRead
                  BranchRead
                  PathRead ]

        let private organizationAdminOperations =
            set [ OrganizationAdmin
                  OrganizationWrite
                  OrganizationRead
                  RepositoryAdmin
                  RepositoryWrite
                  RepositoryRead
                  LibraryRead
                  LibraryWrite
                  PathWrite
                  PathRead
                  BranchAdmin
                  BranchWrite
                  BranchRead
                  ApprovalPolicyManage
                  ApprovalRequestRead
                  ApprovalRequestRespond
                  WebhookManage
                  WebhookDeliveryRead ]

        let private organizationContributorOperations =
            set [ OrganizationWrite
                  OrganizationRead
                  RepositoryWrite
                  RepositoryRead
                  PathWrite
                  PathRead
                  BranchWrite
                  BranchRead ]

        let private organizationReaderOperations =
            set [ OrganizationRead
                  RepositoryRead
                  PathRead
                  BranchRead ]

        let private repositoryAdminOperations =
            set [ RepositoryAdmin
                  RepositoryWrite
                  RepositoryRead
                  LibraryRead
                  LibraryWrite
                  PathWrite
                  PathRead
                  BranchAdmin
                  BranchWrite
                  BranchRead
                  ApprovalPolicyManage
                  ApprovalRequestRead
                  ApprovalRequestRespond
                  WebhookManage
                  WebhookDeliveryRead ]

        let private repositoryContributorOperations =
            set [ RepositoryWrite
                  RepositoryRead
                  PathWrite
                  PathRead
                  BranchWrite
                  BranchRead ]

        let private repositoryReaderOperations =
            set [ RepositoryRead
                  PathRead
                  BranchRead
                  ApprovalRequestRead ]

        let private libraryReaderOperations = set [ RepositoryRead; LibraryRead ]

        let private libraryWriterOperations =
            set [ RepositoryRead
                  LibraryRead
                  LibraryWrite ]

        /// Creating DirectoryVersions only; Branch writes and Repository writes are separate grants.
        let private directoryVersionWriterOperations = set [ DirectoryVersionWrite ]

        let private branchAdminOperations =
            set [ BranchAdmin
                  BranchWrite
                  BranchRead ]

        let private branchWriterOperations = set [ BranchWrite; BranchRead ]

        let private branchReaderOperations = set [ BranchRead ]

        let private approvalResponderOperations =
            set [ ApprovalRequestRead
                  ApprovalRequestRespond ]

        let private legacyApprovalResponderRoleId = "ApprovalResponder"

        /// Returns role assignments that are effective for the requested organization, repository, or global scope.
        let private roles: RoleDefinition list =
            [
                { RoleId = "SystemAdmin"; AllowedOperations = systemAdminOperations; AppliesTo = Set.ofList [ scopeSystem ] }
                { RoleId = "SystemOperator"; AllowedOperations = systemOperatorOperations; AppliesTo = Set.ofList [ scopeSystem ] }
                { RoleId = "SystemReader"; AllowedOperations = systemReaderOperations; AppliesTo = Set.ofList [ scopeSystem ] }
                { RoleId = "OwnerAdmin"; AllowedOperations = ownerAdminOperations; AppliesTo = Set.ofList [ scopeOwner ] }
                { RoleId = "OwnerContributor"; AllowedOperations = ownerContributorOperations; AppliesTo = Set.ofList [ scopeOwner ] }
                { RoleId = "OwnerReader"; AllowedOperations = ownerReaderOperations; AppliesTo = Set.ofList [ scopeOwner ] }
                { RoleId = "OrganizationAdmin"; AllowedOperations = organizationAdminOperations; AppliesTo = Set.ofList [ scopeOrganization ] }
                { RoleId = "OrganizationContributor"; AllowedOperations = organizationContributorOperations; AppliesTo = Set.ofList [ scopeOrganization ] }
                { RoleId = "OrganizationReader"; AllowedOperations = organizationReaderOperations; AppliesTo = Set.ofList [ scopeOrganization ] }
                { RoleId = "RepositoryAdmin"; AllowedOperations = repositoryAdminOperations; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = "RepositoryContributor"; AllowedOperations = repositoryContributorOperations; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = "RepositoryReader"; AllowedOperations = repositoryReaderOperations; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = "LibraryReader"; AllowedOperations = libraryReaderOperations; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = "LibraryWriter"; AllowedOperations = libraryWriterOperations; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = "DirectoryVersionWriter"; AllowedOperations = directoryVersionWriterOperations; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = QueueProcessor; AllowedOperations = Set.empty; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = "BranchAdmin"; AllowedOperations = branchAdminOperations; AppliesTo = Set.ofList [ scopeBranch ] }
                { RoleId = "BranchWriter"; AllowedOperations = branchWriterOperations; AppliesTo = Set.ofList [ scopeBranch ] }
                { RoleId = "BranchReader"; AllowedOperations = branchReaderOperations; AppliesTo = Set.ofList [ scopeBranch ] }
                { RoleId = "RepositoryApprovalResponder"; AllowedOperations = approvalResponderOperations; AppliesTo = Set.ofList [ scopeRepository ] }
                { RoleId = "BranchApprovalResponder"; AllowedOperations = approvalResponderOperations; AppliesTo = Set.ofList [ scopeBranch ] }
            ]

        /// Gets all.
        let getAll () = roles

        /// Attempts to get.
        let tryGet (roleId: RoleId) =
            roles
            |> List.tryFind (fun role -> role.RoleId.Equals(roleId, StringComparison.OrdinalIgnoreCase))

        /// Attempts to get single scope kind.
        let tryGetSingleScopeKind (roleId: RoleId) =
            tryGet roleId
            |> Option.bind (fun role ->
                if role.AppliesTo.Count = 1 then
                    role.AppliesTo |> Seq.exactlyOne |> Some
                else
                    None)

        /// Attempts to get legacy assignment role.
        let tryGetLegacyAssignmentRole (roleId: RoleId) (assignmentScopeKind: string) =
            if
                legacyApprovalResponderRoleId.Equals(roleId, StringComparison.OrdinalIgnoreCase)
                && (assignmentScopeKind.Equals(scopeRepository, StringComparison.OrdinalIgnoreCase)
                    || assignmentScopeKind.Equals(scopeBranch, StringComparison.OrdinalIgnoreCase))
            then
                Some { RoleId = legacyApprovalResponderRoleId; AllowedOperations = approvalResponderOperations; AppliesTo = Set.ofList [ assignmentScopeKind ] }
            else
                None

    /// Builds the resource scopes that can satisfy an authorization check for the requested resource.
    let scopesForResource (resource: Resource) =
        match resource with
        | Resource.System -> [ Scope.System ]
        | Resource.Owner ownerId -> [ Scope.Owner ownerId; Scope.System ]
        | Resource.Organization (ownerId, organizationId) ->
            [
                Scope.Organization(ownerId, organizationId)
                Scope.Owner ownerId
                Scope.System
            ]
        | Resource.Repository (ownerId, organizationId, repositoryId) ->
            [
                Scope.Repository(ownerId, organizationId, repositoryId)
                Scope.Organization(ownerId, organizationId)
                Scope.Owner ownerId
                Scope.System
            ]
        | Resource.Branch (ownerId, organizationId, repositoryId, branchId) ->
            [
                Scope.Branch(ownerId, organizationId, repositoryId, branchId)
                Scope.Repository(ownerId, organizationId, repositoryId)
                Scope.Organization(ownerId, organizationId)
                Scope.Owner ownerId
                Scope.System
            ]
        | Resource.Path (ownerId, organizationId, repositoryId, _relativePath) ->
            [
                Scope.Repository(ownerId, organizationId, repositoryId)
                Scope.Organization(ownerId, organizationId)
                Scope.Owner ownerId
                Scope.System
            ]

    /// Classifies a scope string as global, organization, repository, or unsupported.
    let private scopeKind (scope: Scope) =
        match scope with
        | Scope.System -> "system"
        | Scope.Owner _ -> "owner"
        | Scope.Organization _ -> "organization"
        | Scope.Repository _ -> "repository"
        | Scope.Branch _ -> "branch"

    /// Combines matching role grants into the operation set available to the principal.
    let effectiveOperations (roleCatalog: RoleDefinition list) (assignments: RoleAssignment list) (principalSet: Principal list) (resource: Resource) =
        let scopeSet = scopesForResource resource |> Set.ofList
        let principalLookup = principalSet |> Set.ofList

        assignments
        |> List.choose (fun assignment ->
            if principalLookup.Contains assignment.Principal
               && scopeSet.Contains assignment.Scope then
                let scopeKind = scopeKind assignment.Scope

                roleCatalog
                |> List.tryFind (fun role ->
                    role.RoleId.Equals(assignment.RoleId, StringComparison.OrdinalIgnoreCase)
                    && role.AppliesTo.Contains scopeKind)
                |> Option.orElseWith (fun () -> RoleCatalog.tryGetLegacyAssignmentRole assignment.RoleId scopeKind)
            else
                None)
        |> List.collect (fun role -> role.AllowedOperations |> Set.toList)
        |> Set.ofList

    /// Matches the directory itself and descendants at a path segment boundary.
    let private appliesToPath (target: string) (rule: PathPermission) =
        let directory = normalizeFilePath rule.Path

        directory = target
        || (directory = Constants.RootDirectoryPath
            && not (String.IsNullOrWhiteSpace target))
        || (directory.Length > 0
            && target.Length > directory.Length
            && target.StartsWith(directory, StringComparison.Ordinal)
            && (directory.EndsWith('/')
                || target[directory.Length] = '/'))

    /// Consider all matching ancestors together so a deeper grant cannot override NoAccess.
    let checkPathPermission (pathPermissions: PathPermission list) (effectiveClaims: Set<string>) (targetPath: RelativePath) (operation: Operation) =
        match operation with
        | PathRead
        | PathWrite ->
            let normalizedTarget = normalizeFilePath targetPath

            let matchingClaimPermissions =
                pathPermissions
                |> List.filter (appliesToPath normalizedTarget)
                |> List.collect (fun pathPermission -> pathPermission.Permissions |> Seq.toList)
                |> List.filter (fun permission -> effectiveClaims.Contains permission.Claim)

            let hasDeny =
                matchingClaimPermissions
                |> List.exists (fun permission -> permission.DirectoryPermission = DirectoryPermission.NoAccess)

            if hasDeny then
                Some(Denied($"Denied by path permission at '{normalizedTarget}'."))
            else
                let allowsRead, allowsWrite =
                    matchingClaimPermissions
                    |> List.fold
                        (fun (readAllowed, writeAllowed) permission ->
                            match permission.DirectoryPermission with
                            | DirectoryPermission.FullControl
                            | DirectoryPermission.Modify -> true, true
                            | DirectoryPermission.Read
                            | DirectoryPermission.ListContents -> true, writeAllowed
                            | DirectoryPermission.NoAccess
                            | DirectoryPermission.NotSet -> readAllowed, writeAllowed)
                        (false, false)

                match operation with
                | PathRead when allowsRead -> Some(Allowed($"Allowed by path permission at '{normalizedTarget}'."))
                | PathWrite when allowsWrite -> Some(Allowed($"Allowed by path permission at '{normalizedTarget}'."))
                | _ -> None
        | _ -> None

    /// Reduce the caller's grants to directory names. No claims travel with the Branch command.
    let directoryWritePaths all (rules: PathPermission list) (claims: Set<string>) =
        let paths permission =
            rules
            |> List.choose (fun rule ->
                let path = (normalizeFilePath rule.Path).Trim('/')

                if
                    not (String.IsNullOrWhiteSpace rule.Path)
                    && rule.Permissions
                       |> Seq.exists (fun p ->
                           claims.Contains p.Claim
                           && permission p.DirectoryPermission)
                then
                    Some(if path = "" then Constants.RootDirectoryPath else path)
                else
                    None)
            |> List.distinct
            |> List.toArray

        let grants =
            if all then
                [| Constants.RootDirectoryPath |]
            else
                paths (function
                    | DirectoryPermission.Modify
                    | DirectoryPermission.FullControl -> true
                    | _ -> false)

        grants, paths ((=) DirectoryPermission.NoAccess)

    /// An ancestor matches complete path segments only.
    let private containsPath (parent: string) (path: string) =
        parent = Constants.RootDirectoryPath
        || parent = path
        || path.StartsWith(parent + "/", StringComparison.Ordinal)

    /// A candidate must use a Repository-relative path with no alternate spelling.
    let private validPath (path: string) =
        not (String.IsNullOrWhiteSpace path)
        && (path = Constants.RootDirectoryPath
            || (not (path.Contains '\\')
                && path.Split('/')
                   |> Array.forall (fun name -> name <> "" && name <> "." && name <> "..")))

    /// Ancestor denials override both Repository and directory grants.
    let private writable (grants: string array, denials: string array) path =
        validPath path
        && not (
            denials
            |> Array.exists (fun d -> containsPath d path)
        )
        && grants
           |> Array.exists (fun g -> containsPath g path)

    /// Compare "/" and "/src/" as "." and "src" without changing stored paths or hashes.
    /// Remove only one pair of delimiters so malformed paths still fail validation.
    let private directoryPermissionPath (path: string) =
        if path = "/" then
            Constants.RootDirectoryPath
        elif
            not (isNull path)
            && path.Length > 2
            && path <> "/./"
            && path.StartsWith('/')
            && path.EndsWith('/')
        then
            path.Substring(1, path.Length - 2)
        else
            path

    /// A candidate may link an accessible descendant, but it cannot reopen a denied ancestor.
    let canStageDirectory ((grants, _) as policy) path =
        let path = directoryPermissionPath path

        writable policy path
        || (validPath path
            && grants
               |> Array.exists (fun g -> containsPath path g && writable policy g))

    /// Check the immediate parent as well as the file's supplied name.
    let private directChild parent (path: string) =
        validPath path
        && path <> Constants.RootDirectoryPath
        && (match path.LastIndexOf('/') with
            | -1 -> parent = Constants.RootDirectoryPath
            | index -> path.Substring(0, index) = parent)

    /// Compare stored file content, ignoring the time the client constructed its FileVersion.
    let private sameFile (a: FileVersion) (b: FileVersion) =
        a.Sha256Hash = b.Sha256Hash
        && a.Blake3Hash = b.Blake3Hash
        && a.Size = b.Size
        && a.IsBinary = b.IsBinary
        && a.BlobUri = b.BlobUri
        && a.ContentReference = b.ContentReference

    /// Compare additions, removals and replacements by path. Equal immutable child ids need no descent.
    let checkDirectoryChanges policy repositoryId (load: Guid -> System.Threading.Tasks.Task<DirectoryVersion>) before after =
        task {
            let cache = System.Collections.Generic.Dictionary<Guid, DirectoryVersion>()
            let mutable valid = true

            /// Read each directory at most once, rejecting missing or mismatched identities.
            let read id =
                task {
                    match cache.TryGetValue id with
                    | true, node -> return node
                    | _ ->
                        let! node = load id

                        if id = Guid.Empty
                           || node.RepositoryId <> repositoryId
                           || node.DirectoryVersionId <> id then
                            valid <- false

                        cache[id] <- node
                        return node
                }

            /// Index both kinds of entries together so ambiguous trees cannot hide a change.
            let entries path (node: DirectoryVersion option) =
                task {
                    let mutable result = Map.empty

                    let add name value =
                        if
                            not (directChild path name)
                            || Map.containsKey name result
                        then
                            valid <- false
                        else
                            result <- result.Add(name, value)

                    match node with
                    | None -> ()
                    | Some directory ->
                        if directoryPermissionPath directory.RelativePath
                           <> path then
                            valid <- false

                        for file in directory.Files do
                            add file.RelativePath (Choice1Of2 file)

                        for id in directory.Directories do
                            let! child = read id
                            add (directoryPermissionPath child.RelativePath) (Choice2Of2 child)

                    return result
                }

            let! proposed = read after

            let! current =
                task {
                    if before = Guid.Empty then
                        return None
                    else
                        let! node = read before
                        return Some node
                }

            let pending = System.Collections.Generic.Queue<string * DirectoryVersion option * DirectoryVersion option>()
            pending.Enqueue(Constants.RootDirectoryPath, current, Some proposed)

            while valid && pending.Count > 0 do
                let path, oldNode, newNode = pending.Dequeue()
                let! left = entries path oldNode
                let! right = entries path newNode
                let names = Seq.append left.Keys right.Keys |> Set.ofSeq

                if
                    not (canStageDirectory policy path)
                    || (names.IsEmpty
                        && not (writable policy path)
                        && oldNode.IsSome <> newNode.IsSome)
                then
                    valid <- false

                for name in names do
                    let oldEntry, newEntry = left.TryFind name, right.TryFind name

                    match oldEntry, newEntry with
                    | Some (Choice1Of2 a), Some (Choice1Of2 b) when sameFile a b -> ()
                    | Some (Choice2Of2 a), Some (Choice2Of2 b) when a.DirectoryVersionId = b.DirectoryVersionId -> ()
                    | _ ->
                        let directory =
                            function
                            | Some (Choice2Of2 node) -> Some node
                            | _ -> None

                        let file =
                            function
                            | Some (Choice1Of2 _) -> true
                            | _ -> false

                        if
                            (file oldEntry || file newEntry)
                            && not (writable policy name)
                        then
                            valid <- false

                        if (directory oldEntry).IsSome
                           || (directory newEntry).IsSome then
                            pending.Enqueue(name, directory oldEntry, directory newEntry)

            return valid
        }

    /// The reason a role check gives when no role assignment grants the operation.
    let missingPermissionReason (operation: Operation) = $"Denied: missing permission {operation}."

    let checkPermission
        (roleCatalog: RoleDefinition list)
        (assignments: RoleAssignment list)
        (pathPermissions: PathPermission list)
        (principalSet: Principal list)
        (effectiveClaims: Set<string>)
        (operation: Operation)
        (resource: Resource)
        =
        let pathDecision =
            match resource with
            | Resource.Path (_, _, _, relativePath) -> checkPathPermission pathPermissions effectiveClaims relativePath operation
            | _ -> None

        match pathDecision with
        | Some decision -> decision
        | None ->
            let effectiveOps = effectiveOperations roleCatalog assignments principalSet resource

            if effectiveOps.Contains operation then
                Allowed $"Allowed by role assignments for {operation}."
            else
                Denied(missingPermissionReason operation)
