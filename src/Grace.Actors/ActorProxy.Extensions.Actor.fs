namespace Grace.Actors.Extensions

open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Constants
open Grace.Actors.Context
open Grace.Actors.Interfaces
open Grace.Actors.Timing
open Grace.Actors.Types
open Grace.Shared
open Grace.Types.Common
open Grace.Types.Webhooks
open Grace.Shared.Utilities
open Orleans
open Orleans.Runtime
open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text

/// Groups Orleans actor helpers for actor proxy keys, proxies, state, or workflow transitions.
module ActorProxy =

    /// Formats the Orleans grain type and key for diagnostics and proxy tracing.
    let getGrainIdentity (grainId: GrainId) = $"{grainId.Type}/{grainId.Key}"

    /// Coordinates scoped upload session actor id logic for the ActorProxy Extensions actor.
    let private scopedUploadSessionActorId (repositoryId: RepositoryId) (uploadSessionId: UploadSessionId) =
        let preimage = $"grace.upload-session.v1\n{repositoryId}\n{uploadSessionId:N}"
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes(preimage))
        Guid(hash |> Array.take 16)

    /// Wraps orleans records exchanged by actor queries or projections.
    type Orleans.IGrainFactory with
        /// Creates an Orleans grain reference for the given interface and actor type, and adds the correlationId to the grain's context.
        member this.CreateActorProxyWithCorrelationId<'T when 'T :> IGrainWithGuidKey>(primaryKey: Guid, correlationId) =
            //logToConsole $"Creating grain for {typeof<'T>.Name} with primary key: {primaryKey}."
            RequestContext.Set(Constants.CorrelationId, correlationId)
            let grain = orleansClient.GetGrain<'T>(primaryKey)
            //logToConsole $"Created actor proxy: CorrelationId: {correlationId}; ActorType: {typeof<'T>.Name}; GrainIdentity: {grain.GetGrainId()}."
            grain

        /// Creates an Orleans grain proxy and attaches the caller correlation id to the actor context.
        member this.CreateActorProxyWithCorrelationId<'T when 'T :> IGrainWithStringKey>(primaryKey: String, correlationId) =
            //logToConsole $"Creating grain for {typeof<'T>.Name} with primary key: {primaryKey}."
            RequestContext.Set(Constants.CorrelationId, correlationId)
            let grain = orleansClient.GetGrain<'T>(primaryKey)
            //logToConsole $"Created actor proxy: CorrelationId: {correlationId}; ActorType: {typeof<'T>.Name}; GrainIdentity: {grain.GetGrainId()}."
            grain

        /// Creates a proxy for a grain whose key is its own ID plus the ID of the parent that owns its record.
        member this.CreateActorProxyWithCorrelationId<'T when 'T :> IGrainWithGuidCompoundKey>(primaryKey: Guid, parentId: Guid, correlationId: string) =
            RequestContext.Set(Constants.CorrelationId, correlationId)
            orleansClient.GetGrain<'T>(primaryKey, $"{parentId}")

    /// Groups Orleans actor helpers for branch keys, proxies, state, or workflow transitions.
    module Branch =
        /// Creates an ActorProxy for a Branch actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (branchId: BranchId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IBranchActor>(branchId, correlationId)

    /// Groups Orleans actor helpers for branch name keys, proxies, state, or workflow transitions.
    module BranchName =
        /// Creates an ActorProxy for a BranchName actor with the correlationId.
        let CreateActorProxy (repositoryId: RepositoryId) (branchName: BranchName) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IBranchNameActor>($"{repositoryId}|{normalizeNameForKey branchName}", correlationId)

    /// Groups Orleans actor helpers for diff keys, proxies, state, or workflow transitions.
    module Diff =
        /// Attempts to parse guid exact and returns no value when the required invariant is not met.
        let private tryParseGuidExact (format: string) (value: string) =
            try
                Some(Guid.ParseExact(value, format))
            with
            | :? FormatException -> None
            | :? ArgumentException -> None

        /// Parses a compound grain key into the owner, organization, and repository identifiers it carries.
        let TryParsePrimaryKey (primaryKey: string) =
            if String.IsNullOrWhiteSpace primaryKey then
                None
            elif primaryKey.Length = 64 then
                match tryParseGuidExact "N" primaryKey[0..31], tryParseGuidExact "N" primaryKey[32..63] with
                | Some directoryVersionId1, Some directoryVersionId2 -> Some(directoryVersionId1, directoryVersionId2)
                | _ -> None
            elif primaryKey.Contains("*", StringComparison.Ordinal) then
                match primaryKey.Split("*", StringSplitOptions.None) with
                | [| directoryVersionId1; directoryVersionId2 |] ->
                    match tryParseGuidExact "D" directoryVersionId1, tryParseGuidExact "D" directoryVersionId2 with
                    | Some directoryVersionId1, Some directoryVersionId2 -> Some(directoryVersionId1, directoryVersionId2)
                    | _ -> None
                | _ -> None
            else
                None

        /// Parses a compound grain key and raises when any required identifier segment is invalid.
        let ParsePrimaryKey (primaryKey: string) =
            match TryParsePrimaryKey primaryKey with
            | Some directoryVersionIds -> directoryVersionIds
            | None -> invalidArg (nameof primaryKey) $"Diff actor primary key is not a supported format: {primaryKey}"

        /// Gets an ActorId for a Diff actor.
        let GetPrimaryKey (directoryVersionId1: DirectoryVersionId) (directoryVersionId2: DirectoryVersionId) =
            let directoryVersionId1Text = directoryVersionId1.ToString("N")
            let directoryVersionId2Text = directoryVersionId2.ToString("N")

            if directoryVersionId1 < directoryVersionId2 then
                $"{directoryVersionId1Text}{directoryVersionId2Text}"
            else
                $"{directoryVersionId2Text}{directoryVersionId1Text}"

        /// Reminder delivery uses the stored key. Diff requests pass the Repository directly to the grain.
        let CreateActorProxyForPrimaryKey (primaryKey: string) correlationId =
            orleansClient.CreateActorProxyWithCorrelationId<IDiffActor>(primaryKey, correlationId)

        /// Both orders of the same directory pair share a Diff.
        let CreateActorProxy directoryVersionId1 directoryVersionId2 correlationId =
            CreateActorProxyForPrimaryKey (GetPrimaryKey directoryVersionId1 directoryVersionId2) correlationId

    /// Groups Orleans actor helpers for directory version keys, proxies, state, or workflow transitions.
    module DirectoryVersion =
        /// Creates an ActorProxy for a DirectoryVersion actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (directoryVersionId: DirectoryVersionId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IDirectoryVersionActor>(directoryVersionId, correlationId)

    /// Groups Orleans actor helpers for directory appearance keys, proxies, state, or workflow transitions.
    module DirectoryAppearance =
        /// Creates an ActorProxy for a DirectoryAppearance actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (directoryVersionId: DirectoryVersionId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IDirectoryAppearanceActor>(directoryVersionId, correlationId)

    /// Groups Orleans actor helpers for file appearance keys, proxies, state, or workflow transitions.
    module FileAppearance =
        /// Creates an ActorProxy for a FileAppearance actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (fileVersionWithRelativePath: string) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IFileAppearanceActor>(fileVersionWithRelativePath, correlationId)

    /// Groups Orleans actor helpers for global lock keys, proxies, state, or workflow transitions.
    module GlobalLock =
        /// Creates an ActorProxy for a GlobalLock actor with the correlationId.
        let CreateActorProxy (lockId: string) (correlationId: string) = orleansClient.CreateActorProxyWithCorrelationId<IGlobalLockActor>(lockId, correlationId)

    /// Groups Orleans actor helpers for organization keys, proxies, state, or workflow transitions.
    module Organization =
        /// Creates an ActorProxy for an Organization actor with the correlationId.
        let CreateActorProxy (organizationId: OrganizationId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IOrganizationActor>(organizationId, correlationId)

    /// Groups Orleans actor helpers for organization name keys, proxies, state, or workflow transitions.
    module OrganizationName =
        /// Creates an ActorProxy for an OrganizationName actor with the correlationId.
        let CreateActorProxy (ownerId: OwnerId) (organizationName: OrganizationName) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IOrganizationNameActor>($"{ownerId}|{normalizeNameForKey organizationName}", correlationId)

    /// Groups Orleans actor helpers for owner keys, proxies, state, or workflow transitions.
    module Owner =
        /// Creates an ActorProxy for an Owner actor with the correlationId.
        let CreateActorProxy (ownerId: OwnerId) (correlationId: string) = orleansClient.CreateActorProxyWithCorrelationId<IOwnerActor>(ownerId, correlationId)

    /// Groups Orleans actor helpers for owner name keys, proxies, state, or workflow transitions.
    module OwnerName =
        /// Creates an ActorProxy for an OwnerName actor with the correlationId.
        let CreateActorProxy (ownerName: OwnerName) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IOwnerNameActor>(ownerName, correlationId)

    /// Groups Orleans actor helpers for personal access token keys, proxies, state, or workflow transitions.
    module PersonalAccessToken =
        /// Creates an ActorProxy for a PersonalAccessToken actor with the correlationId.
        let CreateActorProxy (userId: string) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IPersonalAccessTokenActor>(userId, correlationId)

    /// Groups Orleans actor helpers for reminder keys, proxies, state, or workflow transitions.
    module Reminder =
        /// Creates an ActorProxy for a Reminder actor with the correlationId.
        let CreateActorProxy (reminderId: ReminderId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IReminderActor>(reminderId, correlationId)

    /// Groups Orleans actor helpers for reference keys, proxies, state, or workflow transitions.
    module Reference =
        /// Creates an ActorProxy for a Reference actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (referenceId: ReferenceId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IReferenceActor>(referenceId, correlationId)

    /// Groups Orleans actor helpers for repository keys, proxies, state, or workflow transitions.
    module Repository =
        /// Creates an ActorProxy for a Repository actor with the correlationId. A Repository record lives in the partition
        ///   named by its own ID, so the proxy needs nothing from the request; callers compare the recorded owner and
        ///   organization with the request's.
        let CreateActorProxy (repositoryId: RepositoryId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IRepositoryActor>(repositoryId, correlationId)

    /// Groups Orleans actor helpers for repository name keys, proxies, state, or workflow transitions.
    module RepositoryName =
        /// Gets an ActorId for a RepositoryName actor.
        let GetPrimaryKey (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryName: RepositoryName) = $"{repositoryName}|{ownerId}|{organizationId}"

        /// Creates an ActorProxy for a RepositoryName actor with the correlationId.
        let CreateActorProxy (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryName: RepositoryName) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IRepositoryNameActor>(
                $"{ownerId}|{organizationId}|{normalizeNameForKey repositoryName}",
                correlationId
            )

    /// Groups Orleans actor helpers for promotion queue keys, proxies, state, or workflow transitions.
    module PromotionQueue =
        open Grace.Types.Queue

        /// Creates an ActorProxy for a PromotionQueue actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (targetBranchId: BranchId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IPromotionQueueActor>(targetBranchId, correlationId)

    /// Groups Orleans actor helpers for promotion set keys, proxies, state, or workflow transitions.
    module PromotionSet =
        open Grace.Types.PromotionSet

        /// Creates an ActorProxy for a PromotionSet actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (promotionSetId: PromotionSetId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IPromotionSetActor>(promotionSetId, correlationId)

    /// Groups Orleans actor helpers for validation set keys, proxies, state, or workflow transitions.
    module ValidationSet =
        open Grace.Types.Validation

        /// Creates an ActorProxy for a ValidationSet actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (validationSetId: ValidationSetId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IValidationSetActor>(validationSetId, correlationId)

    /// Groups Orleans actor helpers for validation result keys, proxies, state, or workflow transitions.
    module ValidationResult =
        open Grace.Types.Validation

        /// Creates an ActorProxy for a ValidationResult actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (validationResultId: ValidationResultId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IValidationResultActor>(validationResultId, correlationId)

    /// Groups Orleans actor helpers for artifact keys, proxies, state, or workflow transitions.
    module Artifact =
        open Grace.Types.Artifact

        /// Creates an ActorProxy for an Artifact actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (artifactId: ArtifactId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IArtifactActor>(artifactId, correlationId)

    /// Groups Orleans actor helpers for approval request keys, proxies, state, or workflow transitions.
    module ApprovalRequest =
        /// Builds the approval-request index key from repository scope and target branch identifiers.
        let scopeKey (scope: ApprovalScope) = $"{scope.OwnerId:N}|{scope.OrganizationId:N}|{scope.RepositoryId:N}|{scope.TargetBranchId:N}"

        /// Creates the typed Orleans proxy for the ActorProxy Extensions actor key.
        let CreateActorProxy (approvalRequestId: ApprovalRequestId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IApprovalRequestActor>(approvalRequestId, correlationId)

        /// Creates the approval-request index actor for a repository and target branch scope.
        let CreateIndexActorProxy (scope: ApprovalScope) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, scope.RepositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IApprovalRequestIndexActor>(scopeKey scope, correlationId)

    /// Creates proxies for the grain that holds a Repository's webhook rules.
    module WebhookRules =
        /// Creates the proxy for one Repository's webhook rules.
        let CreateActorProxy (repositoryId: RepositoryId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IWebhookRulesActor>(repositoryId, correlationId)

    /// Groups Orleans actor helpers for upload session keys, proxies, state, or workflow transitions.
    module UploadSession =
        open Grace.Types.UploadSession

        /// Builds actor proxy for primary key data needed by the ActorProxy Extensions actor.
        let private createActorProxyForPrimaryKey (primaryKey: Guid) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IUploadSessionActor>(primaryKey, correlationId)

        /// Creates an ActorProxy for an UploadSession actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (uploadSessionId: UploadSessionId) (repositoryId: RepositoryId) (correlationId: string) =
            createActorProxyForPrimaryKey (scopedUploadSessionActorId repositoryId uploadSessionId) repositoryId correlationId

        /// Builds a typed actor proxy from the identifiers encoded in a primary key.
        let CreateActorProxyForPrimaryKey (primaryKey: Guid) (repositoryId: RepositoryId) (correlationId: string) =
            createActorProxyForPrimaryKey primaryKey repositoryId correlationId

    /// Groups Orleans actor helpers for policy keys, proxies, state, or workflow transitions.
    module Policy =
        open Grace.Types.Policy

        /// Creates an ActorProxy for a Policy actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (targetBranchId: BranchId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IPolicyActor>(targetBranchId, correlationId)

    /// Groups Orleans actor helpers for review keys, proxies, state, or workflow transitions.
    module Review =
        open Grace.Types.Review

        /// Creates an ActorProxy for a Review actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (promotionSetId: PromotionSetId) (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IReviewActor>(promotionSetId, correlationId)

    /// Groups Orleans actor helpers for work item keys, proxies, state, or workflow transitions.
    module WorkItem =
        open Grace.Types.WorkItem

        /// Creates an ActorProxy for the WorkItem with this ID in this Repository. The same ID in another Repository is another actor.
        let CreateActorProxy (workItemId: WorkItemId) (repositoryId: RepositoryId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IWorkItemActor>(workItemId, repositoryId, correlationId)

    /// Groups Orleans actor helpers for work item number keys, proxies, state, or workflow transitions.
    module WorkItemNumber =
        /// Creates an ActorProxy for a WorkItemNumber actor. The primary key is repository-scoped.
        let CreateActorProxy (repositoryId: RepositoryId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IWorkItemNumberActor>($"{repositoryId}", correlationId)

    /// Groups Orleans actor helpers for work item number counter keys, proxies, state, or workflow transitions.
    module WorkItemNumberCounter =
        /// Creates an ActorProxy for a WorkItemNumberCounter actor. The primary key is repository-scoped.
        let CreateActorProxy (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IWorkItemNumberCounterActor>($"{repositoryId}", correlationId)

    /// Groups Orleans actor helpers for access control keys, proxies, state, or workflow transitions.
    module AccessControl =
        /// Creates an ActorProxy for an AccessControl actor with the correlationId.
        let CreateActorProxy (scopeKey: string) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IAccessControlActor>(scopeKey, correlationId)

    /// Groups Orleans actor helpers for repository permission keys, proxies, state, or workflow transitions.
    module RepositoryPermission =
        /// Creates an ActorProxy for a RepositoryPermission actor with the correlationId and the RepositoryId that selects its partition.
        let CreateActorProxy (repositoryId: RepositoryId) (correlationId: string) =
            RequestContext.Set(nameof RepositoryId, repositoryId)
            orleansClient.CreateActorProxyWithCorrelationId<IRepositoryPermissionActor>($"{repositoryId}", correlationId)

    /// Groups Orleans actor helpers for repository Library proxies.
    module RepositoryLibrary =
        /// Creates an ActorProxy for a RepositoryLibrary actor and carries the caller CorrelationId across the grain call.
        let CreateActorProxy (repositoryId: RepositoryId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IRepositoryLibraryActor>(repositoryId, correlationId)

    /// Groups Orleans actor helpers for repository storage meter keys and proxies.
    module RepositoryStorageMeter =
        /// Keys a repository's storage meter in the same "N" format as RepositoryContentCounter, so both share a partition.
        let GetPrimaryKey (repositoryId: RepositoryId) = $"{repositoryId:N}"

        /// Creates an ActorProxy for a RepositoryStorageMeter actor and carries the caller CorrelationId across the grain call.
        let CreateActorProxy (repositoryId: RepositoryId) (correlationId: string) =
            orleansClient.CreateActorProxyWithCorrelationId<IRepositoryStorageMeterActor>(GetPrimaryKey repositoryId, correlationId)
