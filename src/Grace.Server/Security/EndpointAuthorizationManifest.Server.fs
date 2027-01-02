namespace Grace.Server.Security

open Grace.Types.Authorization

/// Contains Grace Server endpoint authorization manifest behavior and supporting helpers.
module EndpointAuthorizationManifest =

    /// Represents resource kind used by Grace Server APIs and background services.
    type ResourceKind =
        | System
        | Owner
        | Organization
        | Repository
        | Branch
        | Path

    /// Represents endpoint security used by Grace Server APIs and background services.
    type EndpointSecurity =
        | AllowAnonymous
        | Authenticated
        | Authorized of Operation * ResourceKind
        | AnyOf of EndpointSecurity list
        | AllOf of EndpointSecurity list

    /// Represents endpoint security definition used by Grace Server APIs and background services.
    /// OpenWhenRepositoryDeleted keeps the endpoint answering when the repository its request names is deleted; every
    /// other endpoint that names a repository answers 400 RepositoryIsDeleted then (#1220).
    type EndpointSecurityDefinition = { Method: string; Path: string; Security: EndpointSecurity; OpenWhenRepositoryDeleted: bool }

    /// Describes an HTTP endpoint and the Grace permission it requires.
    let endpoint method_ path security = { Method = method_; Path = path; Security = security; OpenWhenRepositoryDeleted = false }

    /// Keeps an endpoint answering when the repository its request names is deleted.
    let openWhenRepositoryDeleted definition = { definition with OpenWhenRepositoryDeleted = true }

    /// Every upload must pass the path check. Without a BranchId only Repository-wide PathWrite qualifies.
    let private uploadSecurity =
        AllOf
            [
                Authorized(PathWrite, Path)
                AnyOf
                    [
                        Authorized(PathWrite, Repository)
                        AllOf [ Authorized(RepositoryRead, Repository); Authorized(BranchWrite, Branch) ]
                    ]
            ]

    /// Creating, updating, and deleting a ValidationSet require the same Repository grant.
    let private validationSetWrite =
        AnyOf
            [
                Authorized(RepositoryAdmin, Repository)
                Authorized(RepositoryWrite, Repository)
            ]

    let definitions: EndpointSecurityDefinition list =
        [
            endpoint "GET" "/" AllowAnonymous
            endpoint "POST" "/authorize/check-permission" Authenticated
            endpoint "POST" "/authorize/grant-role" (Authorized(SystemAdmin, System))
            endpoint "POST" "/authorize/list-path-permissions" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/authorize/list-role-assignments" (Authorized(SystemAdmin, System))
            endpoint "GET" "/authorize/list-roles" Authenticated
            endpoint "POST" "/authorize/remove-path-permission" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/authorize/revoke-role" (Authorized(SystemAdmin, System))
            endpoint "POST" "/authorize/show" Authenticated
            endpoint "POST" "/authorize/upsert-path-permission" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/admin/deleteAllFromCosmosDB" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/deleteAllRemindersFromCosmosDB" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/manifest-contribution/diagnose" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/manifest-contribution/compare" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/directory-version-size/diagnose" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/text-content-size/diagnose" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/artifact-size/diagnose" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/library-content-size/diagnose" (Authorized(SystemAdmin, System))
            endpoint "POST" "/admin/manifest-contribution/repair" (Authorized(SystemAdmin, System))
            endpoint "POST" "/approval/policy/create" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/policy/list" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/policy/show" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/policy/update" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/policy/enable" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/policy/disable" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/policy/delete" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/policy/evaluate" (Authorized(ApprovalPolicyManage, Repository))
            endpoint "POST" "/approval/request/list" (Authorized(ApprovalRequestRead, Repository))
            endpoint "POST" "/approval/request/show" (Authorized(ApprovalRequestRead, Repository))
            endpoint "POST" "/approval/request/approve" (Authorized(ApprovalRequestRespond, Repository))
            endpoint "POST" "/approval/request/reject" (Authorized(ApprovalRequestRespond, Repository))
            endpoint "POST" "/approval/request/history" (Authorized(ApprovalRequestRead, Repository))
            endpoint "POST" "/approval/request/_seedGenerated" Authenticated
            endpoint "POST" "/webhook/rule/create" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/list" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/show" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/rotateSecret" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/update" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/enable" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/disable" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/delete" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/rule/test" (Authorized(WebhookManage, Repository))
            endpoint "POST" "/webhook/delivery/list" (Authorized(WebhookDeliveryRead, Repository))
            endpoint "POST" "/webhook/delivery/show" (Authorized(WebhookDeliveryRead, Repository))
            endpoint "GET" "/authenticate/login" AllowAnonymous
            endpoint "GET" "/authenticate/login/%s" AllowAnonymous
            endpoint "GET" "/authenticate/logout" Authenticated
            endpoint "GET" "/authenticate/me" Authenticated
            endpoint "GET" "/authenticate/oidc/config" AllowAnonymous
            endpoint "POST" "/authenticate/token/create" Authenticated
            endpoint "POST" "/authenticate/token/list" Authenticated
            endpoint "POST" "/authenticate/token/revoke" Authenticated
            endpoint "POST" "/agent/session/active" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/agent/session/listActive" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/agent/session/start" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/agent/session/status" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/agent/session/stop" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/branch/assign" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint "POST" "/branch/annotate" (AllOf [ Authorized(BranchRead, Branch); Authorized(PathRead, Path) ])
            endpoint "POST" "/branch/checkpoint" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint "POST" "/branch/commit" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint
                "POST"
                "/branch/create"
                (AnyOf
                    [
                        Authorized(RepositoryAdmin, Repository)
                        Authorized(RepositoryWrite, Repository)
                    ])
            endpoint "POST" "/branch/createExternal" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint "POST" "/branch/delete" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enableAssign" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enableAutoRebase" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enableCheckpoint" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enableCommit" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enableExternal" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enablePromotion" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enableSave" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/enableTag" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/get" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getCheckpoints" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getCommits" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getDiffsForReferenceType" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getEvents" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getConnect" (AllOf [ Authorized(RepositoryRead, Repository); Authorized(BranchRead, Branch) ])
            endpoint "POST" "/branch/getReferenceMaterializationBoundary" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/resolveReferenceEventBoundary" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/replayReferenceEvents" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getExternals" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getParentBranch" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getPromotions" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getRecursiveSize" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getReference" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getReferences" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getSaves" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getTags" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/getVersion" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/listContents" (Authorized(BranchRead, Branch))
            endpoint "POST" "/branch/promote" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint "POST" "/branch/rebase" (Authorized(BranchWrite, Branch))
            endpoint "POST" "/branch/save" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint "POST" "/branch/setPromotionMode" (Authorized(BranchAdmin, Branch))
            endpoint "POST" "/branch/tag" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint "POST" "/branch/updateParentBranch" (Authorized(BranchAdmin, Branch))
            endpoint "GET" "/cache/artifact-grant-validation-key" AllowAnonymous
            endpoint "POST" "/cache/prepareDirectoryVersionZip" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/cache/redeemDirectoryVersionZipFill" AllowAnonymous
            endpoint
                "POST"
                "/promotion-set/create"
                (AnyOf
                    [
                        Authorized(RepositoryAdmin, Repository)
                        Authorized(RepositoryWrite, Repository)
                    ])
            endpoint "POST" "/promotion-set/get" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/promotion-set/get-events" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/promotion-set/update-input-promotions" (Authorized(BranchWrite, Branch))
            endpoint "POST" "/promotion-set/recompute-status" Authenticated
            endpoint "POST" "/promotion-set/restart-recompute" Authenticated
            endpoint "POST" "/promotion-set/recompute" (Authorized(BranchWrite, Branch))
            endpoint "POST" "/promotion-set/apply" (Authorized(BranchWrite, Branch))
            endpoint "POST" "/promotion-set/%O/resolve-conflicts" (Authorized(BranchWrite, Branch))
            endpoint "POST" "/promotion-set/delete" (Authorized(BranchWrite, Branch))
            endpoint "POST" "/validation-set/create" validationSetWrite
            endpoint "POST" "/validation-set/get" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/validation-set/list" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/validation-set/update" validationSetWrite
            endpoint "POST" "/validation-set/delete" validationSetWrite
            endpoint
                "POST"
                "/validation-result/record"
                (AnyOf
                    [
                        Authorized(RepositoryAdmin, Repository)
                        Authorized(RepositoryWrite, Repository)
                    ])
            endpoint
                "POST"
                "/artifact/create"
                (AnyOf
                    [
                        Authorized(RepositoryAdmin, Repository)
                        Authorized(RepositoryWrite, Repository)
                    ])
            endpoint "GET" "/artifact/%O/download-uri" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/diff/getDiff" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/diff/getDiffBySha256Hash" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/diff/getDiffByBlake3Hash" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/diff/populate" (Authorized(RepositoryRead, Repository))
            endpoint
                "POST"
                "/directory/create"
                (AllOf
                    [
                        Authorized(RepositoryRead, Repository)
                        Authorized(BranchWrite, Branch)
                        Authorized(PathWrite, Path)
                    ])
            endpoint "POST" "/directory/get" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/directory/getByDirectoryIds" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/directory/getBySha256Hash" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/directory/getByBlake3Hash" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/directory/getDirectoryVersionsRecursive" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/directory/getZipFile" (Authorized(RepositoryRead, Repository))
            endpoint
                "POST"
                "/directory/saveDirectoryVersions"
                (AllOf
                    [
                        Authorized(RepositoryRead, Repository)
                        Authorized(BranchWrite, Branch)
                        Authorized(PathWrite, Path)
                    ])
            endpoint "GET" "/healthz" AllowAnonymous
            endpoint "POST" "/libraries/catalog/get" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/libraries/list" (Authorized(LibraryRead, Repository))
            endpoint "POST" "/libraries/add" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/libraries/remove" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/libraries/bootstrap/start" (Authorized(LibraryRead, Repository))
            endpoint "POST" "/libraries/bootstrap/continue" (Authorized(LibraryRead, Repository))
            endpoint "POST" "/libraries/changes/get" (Authorized(LibraryRead, Repository))
            endpoint "POST" "/libraries/changes/submit" (Authorized(LibraryWrite, Repository))
            endpoint "POST" "/libraries/content/prepare" (Authorized(LibraryWrite, Repository))
            endpoint "POST" "/libraries/content/read" (Authorized(LibraryRead, Repository))
            endpoint "GET" "/libraries/content/%s" AllowAnonymous
            endpoint "POST" "/libraries/status/get" (Authorized(LibraryRead, Repository))
            endpoint "POST" "/organization/create" (AnyOf [ Authorized(OwnerAdmin, Owner); Authorized(OwnerWrite, Owner) ])
            endpoint "POST" "/organization/delete" (Authorized(OrganizationAdmin, Organization))
            endpoint "POST" "/organization/get" (Authorized(OrganizationRead, Organization))
            endpoint "POST" "/organization/listRepositories" (Authorized(OrganizationRead, Organization))
            endpoint "POST" "/organization/setDescription" (Authorized(OrganizationAdmin, Organization))
            endpoint "POST" "/organization/setName" (Authorized(OrganizationAdmin, Organization))
            endpoint "POST" "/organization/setSearchVisibility" (Authorized(OrganizationAdmin, Organization))
            endpoint "POST" "/organization/setType" (Authorized(OrganizationAdmin, Organization))
            endpoint "POST" "/organization/undelete" (Authorized(OrganizationAdmin, Organization))
            endpoint "POST" "/owner/create" (AnyOf [ Authorized(SystemAdmin, System); Authorized(SystemOperate, System) ])
            endpoint "POST" "/owner/delete" (Authorized(OwnerAdmin, Owner))
            endpoint "POST" "/owner/get" (Authorized(OwnerRead, Owner))
            endpoint "POST" "/owner/listOrganizations" (Authorized(OwnerRead, Owner))
            endpoint "POST" "/owner/setDescription" (Authorized(OwnerAdmin, Owner))
            endpoint "POST" "/owner/setName" (Authorized(OwnerAdmin, Owner))
            endpoint "POST" "/owner/setSearchVisibility" (Authorized(OwnerAdmin, Owner))
            endpoint "POST" "/owner/setType" (Authorized(OwnerAdmin, Owner))
            endpoint "POST" "/owner/undelete" (Authorized(OwnerAdmin, Owner))
            endpoint "POST" "/queue/dequeue" Authenticated
            endpoint "POST" "/queue/enqueue" Authenticated
            endpoint "POST" "/queue/pause" Authenticated
            endpoint "POST" "/queue/resume" Authenticated
            endpoint "POST" "/queue/status" Authenticated
            endpoint
                "POST"
                "/reminder/create"
                (AnyOf
                    [
                        Authorized(RepositoryAdmin, Repository)
                        Authorized(RepositoryWrite, Repository)
                    ])
            endpoint "POST" "/reminder/delete" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/reminder/get" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/reminder/list" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/reminder/reschedule" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/reminder/updateTime" (Authorized(RepositoryAdmin, Repository))
            endpoint
                "POST"
                "/repository/create"
                (AnyOf
                    [
                        Authorized(OrganizationAdmin, Organization)
                        Authorized(OrganizationWrite, Organization)
                    ])
            endpoint "POST" "/repository/delete" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/exists" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/repository/get" (Authorized(RepositoryRead, Repository))
            |> openWhenRepositoryDeleted
            endpoint "POST" "/repository/getBranches" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/repository/getBranchesByBranchId" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/repository/getReferencesByReferenceId" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/repository/isEmpty" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/repository/setAllowsLargeFiles" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setCheckpointDays" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setConflictResolutionPolicy" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setDescription" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setDiffCacheDays" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setDirectoryVersionCacheDays" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setLogicalDeleteDays" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setName" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setSaveDays" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/setVisibility" (Authorized(RepositoryAdmin, Repository))
            endpoint "POST" "/repository/undelete" (Authorized(RepositoryAdmin, Repository))
            |> openWhenRepositoryDeleted
            endpoint "POST" "/branch/revealReference" (AnyOf [ Authorized(BranchAdmin, Branch); Authorized(BranchWrite, Branch) ])
            endpoint "GET" "/usage/storage" (AnyOf [ Authorized(OwnerAdmin, Owner); Authorized(RepositoryAdmin, Repository) ])
            endpoint "POST" "/review/checkpoint" Authenticated
            endpoint "POST" "/review/candidate/attestations" Authenticated
            endpoint "POST" "/review/candidate/cancel" Authenticated
            endpoint "POST" "/review/candidate/gate-rerun" Authenticated
            endpoint "POST" "/review/candidate/get" Authenticated
            endpoint "POST" "/review/candidate/required-actions" Authenticated
            endpoint "POST" "/review/candidate/resolve" Authenticated
            endpoint "POST" "/review/candidate/retry" Authenticated
            endpoint "POST" "/review/notes" Authenticated
            endpoint "POST" "/review/report/get" Authenticated
            endpoint "POST" "/review/resolve" Authenticated
            endpoint "POST" "/storage/getDownloadUri" (Authorized(PathRead, Path))
            endpoint "POST" "/storage/claimReuseRanges" uploadSecurity
            endpoint "POST" "/storage/confirmContentBlockUpload" uploadSecurity
            endpoint "POST" "/storage/discoverContentBlocks" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/storage/finalizeManifestUpload" uploadSecurity
            endpoint "POST" "/storage/getContentBlockDownloadUri" (Authorized(PathRead, Path))
            endpoint "POST" "/storage/getContentBlockUploadUri" uploadSecurity
            endpoint "POST" "/storage/getUploadMetadataForFiles" uploadSecurity
            endpoint "POST" "/storage/getUploadUri" uploadSecurity
            endpoint "POST" "/storage/issueDedupeDiscovery" uploadSecurity
            endpoint "POST" "/storage/registerContentBlockUpload" uploadSecurity
            endpoint "POST" "/storage/startManifestUploadSession" uploadSecurity
            endpoint
                "POST"
                "/work/create"
                (AnyOf
                    [
                        Authorized(RepositoryAdmin, Repository)
                        Authorized(RepositoryWrite, Repository)
                    ])
            endpoint "POST" "/work/description/set" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/description/clear" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/add-summary" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/get" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/work/link/artifact" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/link/promotion-set" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/link/reference" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/links/list" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/work/attachments/list" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/work/attachments/show" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/work/attachments/download" (Authorized(RepositoryRead, Repository))
            endpoint "POST" "/work/attachments/delete" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/attachments/undelete" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/links/remove/artifact" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/links/remove/artifact-type" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/links/remove/promotion-set" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/links/remove/reference" (Authorized(RepositoryWrite, Repository))
            endpoint "POST" "/work/update" (Authorized(RepositoryWrite, Repository))
            endpoint "GET" "/metrics" (Authorized(SystemAdmin, System))
            endpoint "GET" "/notifications" Authenticated
        ]

    /// The endpoints that keep answering when the repository their request names is deleted, as "METHOD /path".
    let private openWhenRepositoryDeletedRoutes =
        definitions
        |> List.filter (fun definition -> definition.OpenWhenRepositoryDeleted)
        |> List.map (fun definition -> $"{definition.Method} {definition.Path}")
        |> fun routes -> System.Collections.Generic.HashSet<string>(routes, System.StringComparer.OrdinalIgnoreCase)

    /// Reports whether the endpoint keeps answering when the repository its request names is deleted.
    let isOpenWhenRepositoryDeleted (method_: string) (path: string) = openWhenRepositoryDeletedRoutes.Contains($"{method_} {path}")
