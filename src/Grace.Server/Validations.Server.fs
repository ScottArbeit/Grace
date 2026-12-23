namespace Grace.Server

open FSharpPlus
open Giraffe
open Grace.Actors
open Grace.Actors.Constants
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Extensions.MemoryCache
open Grace.Actors.Interfaces
open Grace.Actors.Services
open Grace.Server.ApplicationContext
open Grace.Shared.Constants
open Grace.Types.Common
open Grace.Shared.Utilities
open Grace.Shared.Validation
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.Logging
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Threading.Tasks
open Services
open Microsoft.Extensions.Caching.Memory

/// Contains Grace Server validations behavior and supporting helpers.
module Validations =

    let log = ApplicationContext.loggerFactory.CreateLogger("Validations.Server")

    /// Converts an Option to a Result<unit, 'TError> to match the format of validation functions.
    let optionToResult<'TError, 'T> (error: 'TError) (option: Task<'T option>) =
        task {
            match! option with
            | Some value -> return Ok()
            | None -> return Error error
        }

    /// Contains Grace Server owner behavior and supporting helpers.
    module Owner =

        /// Implements owner id exists for the server request pipeline.
        let ownerIdExists<'T> (ownerId: string) correlationId (error: 'T) =
            task {
                let mutable ownerGuid = Guid.Empty

                if
                    (not <| String.IsNullOrEmpty(ownerId))
                    && Guid.TryParse(ownerId, &ownerGuid)
                then
                    match memoryCache.GetOwnerIdEntry ownerGuid with
                    | Some value ->
                        match value with
                        | MemoryCache.Exists -> return Ok()
                        | MemoryCache.DoesNotExist -> return Error error
                        | _ ->
                            return!
                                ownerExists ownerId correlationId
                                |> optionToResult error
                    | None ->
                        return!
                            ownerExists ownerId correlationId
                            |> optionToResult error
                else
                    return Error error
            }
            |> ValidationResult

        /// Implements owner id does not exist for the server request pipeline.
        let ownerIdDoesNotExist<'T> (ownerId: string) correlationId (error: 'T) =
            task {
                let mutable ownerGuid = Guid.Empty
                //logToConsole $"In ownerIdDoesNotExist: ownerId: {ownerId}; correlationId: {correlationId}"
                if
                    (not <| String.IsNullOrEmpty(ownerId))
                    && Guid.TryParse(ownerId, &ownerGuid)
                then
                    let ownerActorProxy = Owner.CreateActorProxy ownerGuid correlationId
                    //logToConsole $"In ownerIdDoesNotExist: ownerActorProxy: {serialize ownerActorProxy}"
                    let! exists = ownerActorProxy.Exists correlationId
                    if exists then return Error error else return Ok()
                else
                    return Error error
            }
            |> ValidationResult

        /// Implements owner exists for the server request pipeline.
        let ownerExists<'T> ownerId ownerName (context: HttpContext) (error: 'T) =
            let result =
                let graceIds = getGraceIds context
                if graceIds.HasOwner then Ok() else Error error

            ValueTask.FromResult(result)

        /// Implements owner name does not exist for the server request pipeline.
        let ownerNameDoesNotExist<'T> (ownerName: string) correlationId (error: 'T) =
            task {
                let! ownerNameExists = ownerNameExists ownerName false correlationId
                if ownerNameExists then return Error error else return Ok()
            }
            |> ValidationResult

        /// Implements owner is deleted for the server request pipeline.
        let ownerIsDeleted<'T> context correlationId (error: 'T) =
            task {
                let graceIds = getGraceIds context
                let ownerGuid = Guid.Parse(graceIds.OwnerIdString)

                match memoryCache.GetDeletedOwnerIdEntry ownerGuid with
                | Some value ->
                    match value with
                    | MemoryCache.DoesNotExist -> return Ok()
                    | MemoryCache.Exists -> return Error error
                    | _ ->
                        return!
                            ownerIsDeleted graceIds.OwnerIdString correlationId
                            |> optionToResult error
                | None ->
                    return!
                        ownerIsDeleted graceIds.OwnerIdString correlationId
                        |> optionToResult error
            }
            |> ValidationResult

        /// Implements owner is not deleted for the server request pipeline.
        let ownerIsNotDeleted<'T> context correlationId (error: 'T) =
            task {
                match! ownerIsDeleted context correlationId error with
                | Ok _ -> return Error error
                | Error _ -> return Ok()
            }
            |> ValidationResult

        /// Implements owner does not exist for the server request pipeline.
        let ownerDoesNotExist<'T> ownerId ownerName correlationId (error: 'T) =
            task {
                if not <| String.IsNullOrEmpty(ownerId)
                   && not <| String.IsNullOrEmpty(ownerName) then
                    match! ownerExists ownerId ownerName correlationId error with
                    | Ok _ -> return Error error
                    | Error _ -> return Ok()
                else
                    return Ok()
            }
            |> ValidationResult

    /// Contains Grace Server organization behavior and supporting helpers.
    module Organization =

        /// Implements organization id exists for the server request pipeline.
        let organizationIdExists<'T> (organizationId: string) correlationId (error: 'T) =
            task {
                let mutable organizationGuid = Guid.Empty

                if
                    (not <| String.IsNullOrEmpty(organizationId))
                    && Guid.TryParse(organizationId, &organizationGuid)
                then
                    match memoryCache.GetOrganizationIdEntry organizationGuid with
                    | Some value ->
                        match value with
                        | MemoryCache.Exists -> return Ok()
                        | MemoryCache.DoesNotExist -> return Error error
                        | _ ->
                            return!
                                organizationExists organizationId correlationId
                                |> optionToResult error
                    | None ->
                        return!
                            organizationExists organizationId correlationId
                            |> optionToResult error
                else
                    return Ok()
            }
            |> ValidationResult

        /// Implements organization id does not exist for the server request pipeline.
        let organizationIdDoesNotExist<'T> (organizationId: string) correlationId (error: 'T) =
            task {
                if not <| String.IsNullOrEmpty(organizationId) then
                    match! organizationIdExists organizationId correlationId error with
                    | Ok _ -> return Error error
                    | Error _ -> return Ok()
                else
                    return Ok()
            }
            |> ValidationResult

        /// Implements organization name is unique within owner for the server request pipeline.
        let organizationNameIsUniqueWithinOwner<'T>
            (ownerId: string)
            (ownerName: string)
            (organizationName: string)
            (context: HttpContext)
            correlationId
            (error: 'T)
            =
            task {
                if not <| String.IsNullOrEmpty(organizationName) then
                    let graceIds = getGraceIds context

                    match! organizationNameIsUnique graceIds.OwnerIdString organizationName correlationId with
                    | Ok isUnique ->
                        //logToConsole
                        //    $"In organizationNameIsUnique: correlationId: {correlationId}; ownerId: {ownerId}; ownerName: {ownerName}; organizationName: {organizationName}; isUnique: {isUnique}"

                        if isUnique then return Ok() else return Error error
                    | Error internalError ->
                        logToConsole internalError
                        return Error error
                else
                    return Ok()
            }
            |> ValidationResult

        /// Implements organization exists for the server request pipeline.
        let organizationExists<'T> ownerId ownerName organizationId organizationName correlationId (error: 'T) =
            task {
                try
                    let mutable organizationGuid = Guid.Empty

                    if
                        not <| String.IsNullOrEmpty(organizationId)
                        && Guid.TryParse(organizationId, &organizationGuid)
                    then
                        match memoryCache.GetOrganizationIdEntry organizationGuid with
                        | Some value ->
                            match value with
                            | MemoryCache.Exists -> return Ok()
                            | MemoryCache.DoesNotExist -> return Error error
                            | _ ->
                                return!
                                    organizationExists organizationId correlationId
                                    |> optionToResult error
                        | None ->
                            return!
                                organizationExists organizationId correlationId
                                |> optionToResult error
                    else
                        return Error error
                with
                | ex ->
                    log.LogError(ex, "{CurrentInstant}: Exception in Grace.Server.Validations.organizationExists.", getCurrentInstantExtended ())

                    return Error error
            }
            |> ValidationResult

        /// Implements organization does not exist for the server request pipeline.
        let organizationDoesNotExist<'T> ownerId ownerName organizationId organizationName correlationId (error: 'T) =
            task {
                match! organizationExists ownerId ownerName organizationId organizationName correlationId error with
                | Ok _ -> return Error error
                | Error error -> return Ok()
            }
            |> ValidationResult

        /// Implements organization is deleted for the server request pipeline.
        let organizationIsDeleted<'T> context correlationId (error: 'T) =
            task {
                let graceIds = getGraceIds context
                let organizationGuid = Guid.Parse(graceIds.OrganizationIdString)

                match memoryCache.GetDeletedOrganizationIdEntry organizationGuid with
                | Some value ->
                    match value with
                    | MemoryCache.DoesNotExist -> return Ok()
                    | MemoryCache.Exists -> return Error error
                    | _ ->
                        return!
                            organizationIsDeleted graceIds.OrganizationIdString correlationId
                            |> optionToResult error
                | None ->
                    return!
                        organizationIsDeleted graceIds.OrganizationIdString correlationId
                        |> optionToResult error
            }
            |> ValidationResult

        /// Implements organization is not deleted for the server request pipeline.
        let organizationIsNotDeleted<'T> context correlationId (error: 'T) =
            task {
                match! organizationIsDeleted context correlationId error with
                | Ok _ -> return Error error
                | Error _ -> return Ok()
            }
            |> ValidationResult

    /// Contains Grace Server repository behavior and supporting helpers.
    module Repository =

        /// Passes when the repository has this ID under the owner and organization Grace recorded for it. A repository
        /// recorded under another organization fails the same way as one that doesn't exist.
        let repositoryIdExists<'T> (ownerId: OwnerId) (organizationId: OrganizationId) (repositoryId: string) correlationId (error: 'T) =
            task {
                let mutable repositoryGuid = Guid.Empty

                if
                    (not <| String.IsNullOrEmpty(repositoryId))
                    && Guid.TryParse(repositoryId, &repositoryGuid)
                then
                    match memoryCache.GetRepositoryIdEntry ownerId organizationId repositoryGuid with
                    | Some MemoryCache.Exists -> return Ok()
                    | _ ->
                        return!
                            repositoryExists ownerId organizationId repositoryId correlationId
                            |> optionToResult error
                else
                    return Ok()
            }
            |> ValidationResult

        /// Passes when no repository has this ID in any organization, so a create can't reuse another organization's
        /// repository ID.
        let repositoryIdDoesNotExist<'T> (repositoryId: string) correlationId (error: 'T) =
            task {
                let mutable repositoryGuid = Guid.Empty

                if Guid.TryParse(repositoryId, &repositoryGuid) then
                    match! getRecordedRepositoryScope repositoryGuid correlationId with
                    | Some _ -> return Error error
                    | None -> return Ok()
                else
                    return Ok()
            }
            |> ValidationResult

        /// Implements repository is deleted for the server request pipeline.
        let repositoryIsDeleted<'T> context correlationId (error: 'T) =
            task {
                let graceIds = getGraceIds context
                let repositoryGuid = Guid.Parse(graceIds.RepositoryIdString)

                match memoryCache.GetDeletedRepositoryIdEntry repositoryGuid with
                | Some value ->
                    match value with
                    | MemoryCache.DoesNotExist -> return Ok()
                    | MemoryCache.Exists -> return Error error
                    | _ ->
                        return!
                            repositoryIsDeleted graceIds.RepositoryIdString correlationId
                            |> optionToResult error
                | None ->
                    return!
                        repositoryIsDeleted graceIds.RepositoryIdString correlationId
                        |> optionToResult error
            }
            |> ValidationResult

        /// Implements repository is not deleted for the server request pipeline.
        let repositoryIsNotDeleted<'T> context correlationId (error: 'T) =
            task {
                match! repositoryIsDeleted context correlationId error with
                | Ok _ -> return Error error
                | Error _ -> return Ok()
            }
            |> ValidationResult

        /// Implements repository name is unique for the server request pipeline.
        let repositoryNameIsUnique<'T> ownerId organizationId repositoryName correlationId (error: 'T) =
            task {
                if not <| String.IsNullOrEmpty(repositoryName) then
                    match! repositoryNameIsUnique ownerId organizationId repositoryName correlationId with
                    | Ok isUnique -> if isUnique then return Ok() else return Error error
                    | Error internalError ->
                        logToConsole internalError
                        return Error error
                else
                    return Ok()
            }
            |> ValidationResult

        /// Checks for `POST /repository/setName` that no other repository in the organization holds the new name, so a
        /// repository can be renamed to its own name or a case-only variant of it.
        let repositoryNameIsUniqueForRename<'T> (repositoryId: string) ownerId organizationId repositoryName correlationId (error: 'T) =
            task {
                if not <| String.IsNullOrEmpty(repositoryName) then
                    // ValidateIds has already resolved the repository ID; if it somehow didn't, exclude nothing.
                    let! nameIsUnique =
                        match Guid.TryParse(repositoryId) with
                        | true, renamedRepositoryId ->
                            Services.repositoryNameIsUniqueForRename renamedRepositoryId ownerId organizationId repositoryName correlationId
                        | false, _ -> Services.repositoryNameIsUnique ownerId organizationId repositoryName correlationId

                    match nameIsUnique with
                    | Ok isUnique -> if isUnique then return Ok() else return Error error
                    | Error internalError ->
                        logToConsole internalError
                        return Error error
                else
                    return Ok()
            }
            |> ValidationResult

    /// Contains Grace Server branch behavior and supporting helpers.
    module Branch =

        /// Implements branch id exists for the server request pipeline.
        let branchIdExists<'T> (branchId: string) repositoryId correlationId (error: 'T) =
            task {
                let mutable branchGuid = Guid.Empty

                if
                    (not <| String.IsNullOrEmpty(branchId))
                    && Guid.TryParse(branchId, &branchGuid)
                then
                    match memoryCache.GetBranchIdEntry branchGuid with
                    | Some value ->
                        match value with
                        | MemoryCache.Exists -> return Ok()
                        | MemoryCache.DoesNotExist -> return Error error
                        | _ ->
                            return!
                                branchExists branchGuid repositoryId correlationId
                                |> optionToResult error
                    | None ->
                        return!
                            branchExists branchGuid repositoryId correlationId
                            |> optionToResult error
                else
                    return Ok()
            }
            |> ValidationResult

        /// Implements branch id does not exist for the server request pipeline.
        let branchIdDoesNotExist<'T> (branchId: string) repositoryId correlationId (error: 'T) =
            task {
                let mutable branchGuid = Guid.Empty

                if
                    (not <| String.IsNullOrEmpty(branchId))
                    && Guid.TryParse(branchId, &branchGuid)
                then
                    let branchActorProxy = Branch.CreateActorProxy branchGuid repositoryId correlationId

                    let! exists = branchActorProxy.Exists correlationId
                    if exists then return Error error else return Ok()
                else
                    return Ok()
            }
            |> ValidationResult

        /// Implements branch exists for the server request pipeline.
        let branchExists<'T> ownerId organizationId repositoryId branchId branchName correlationId (error: 'T) =
            task {
                match! resolveBranchId ownerId organizationId repositoryId branchId branchName correlationId with
                | Some branchId ->
                    let exists = memoryCache.Get<string>(branchId)

                    match exists with
                    | MemoryCache.Exists -> return Ok()
                    | MemoryCache.DoesNotExist -> return Error error
                    | _ ->
                        let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId

                        let! exists = branchActorProxy.Exists correlationId

                        if exists then
                            use newCacheEntry =
                                memoryCache.CreateEntry(
                                    branchId,
                                    Value = MemoryCache.Exists,
                                    AbsoluteExpirationRelativeToNow = MemoryCache.DefaultExpirationTime
                                )

                            return Ok()
                        else
                            return Error error
                | None -> return Error error
            }
            |> ValidationResult

        /// Implements branch allows reference type for the server request pipeline.
        let branchAllowsReferenceType<'T> ownerId organizationId repositoryId branchId branchName (referenceType: ReferenceType) correlationId (error: 'T) =
            task {
                let mutable guid = Guid.Empty

                match! resolveBranchId ownerId organizationId repositoryId branchId branchName correlationId with
                | Some branchId ->
                    let mutable allowed = new obj ()

                    if memoryCache.TryGetValue($"{branchId}{referenceType}Allowed", &allowed) then
                        let allowed = allowed :?> bool
                        if allowed then return Ok() else return Error error
                    else
                        let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId

                        let! branchDto = branchActorProxy.Get correlationId

                        let allowed =
                            match referenceType with
                            | Promotion -> if branchDto.PromotionEnabled then true else false
                            | Commit -> if branchDto.CommitEnabled then true else false
                            | Checkpoint -> if branchDto.CheckpointEnabled then true else false
                            | Save -> if branchDto.SaveEnabled then true else false
                            | Tag -> if branchDto.TagEnabled then true else false
                            | External -> if branchDto.ExternalEnabled then true else false
                            | Rebase -> true // Rebase is always allowed.

                        use newCacheEntry =
                            memoryCache.CreateEntry(
                                $"{branchId}{referenceType}Allowed",
                                Value = allowed,
                                AbsoluteExpirationRelativeToNow = MemoryCache.DefaultExpirationTime
                            )

                        if allowed then return Ok() else return Error error
                | None -> return Error error
            }
            |> ValidationResult


        /// Implements branch allows assign for the server request pipeline.
        let branchAllowsAssign<'T> ownerId organizationId repositoryId branchId branchName correlationId (error: 'T) =
            task {
                let mutable guid = Guid.Empty

                match! resolveBranchId ownerId organizationId repositoryId branchId branchName correlationId with
                | Some branchId ->
                    let mutable allowed = new obj ()

                    if memoryCache.TryGetValue($"{branchId}AssignAllowed", &allowed) then
                        let allowed = allowed :?> bool
                        if allowed then return Ok() else return Error error
                    else
                        let branchActorProxy = Branch.CreateActorProxy branchId repositoryId correlationId

                        let! branchDto = branchActorProxy.Get correlationId
                        let allowed = branchDto.AssignEnabled

                        use newCacheEntry =
                            memoryCache.CreateEntry(
                                $"{branchId}AssignAllowed",
                                Value = allowed,
                                AbsoluteExpirationRelativeToNow = MemoryCache.DefaultExpirationTime
                            )

                        if allowed then return Ok() else return Error error
                | None -> return Error error
            }
            |> ValidationResult

        /// Implements parent branch allows promotions for the server request pipeline.
        let parentBranchAllowsPromotions<'T> ownerId organizationId repositoryId parentBranchId parentBranchName correlationId (error: 'T) =
            task {
                match! resolveBranchId ownerId organizationId repositoryId parentBranchId parentBranchName correlationId with
                | Some resolvedParentBranchId ->
                    let mutable allowed = new obj ()

                    if memoryCache.TryGetValue($"{resolvedParentBranchId}PromotionAllowed", &allowed) then
                        let allowed = allowed :?> bool
                        if allowed then return Ok() else return Error error
                    else
                        let branchActorProxy = Branch.CreateActorProxy resolvedParentBranchId repositoryId correlationId

                        let! branchDto = branchActorProxy.Get correlationId
                        let allowed = branchDto.PromotionEnabled

                        use newCacheEntry =
                            memoryCache.CreateEntry(
                                $"{resolvedParentBranchId}PromotionAllowed",
                                Value = allowed,
                                AbsoluteExpirationRelativeToNow = MemoryCache.DefaultExpirationTime
                            )

                        if allowed then return Ok() else return Error error
                | None -> return Error error
            }
            |> ValidationResult

        /// Implements branch name does not exist for the server request pipeline.
        let branchNameDoesNotExist<'T> ownerId organizationId repositoryId branchName correlationId (error: 'T) =
            task {
                match! resolveBranchId ownerId organizationId repositoryId String.Empty branchName correlationId with
                | Some branchId -> return Error error
                | None -> return Ok()
            }
            |> ValidationResult

        /// Implements reference id exists for the server request pipeline.
        let referenceIdExists<'T> (referenceId: ReferenceId) repositoryId correlationId (error: 'T) =
            task {
                if not <| (referenceId = Guid.Empty) then
                    let referenceActorProxy = Reference.CreateActorProxy referenceId repositoryId correlationId

                    let! exists = referenceActorProxy.Exists correlationId
                    if exists then return Ok() else return Error error
                else
                    return Ok()
            }
            |> ValidationResult

    /// Contains Grace Server directory version behavior and supporting helpers.
    module DirectoryVersion =
        /// Implements directory id exists for the server request pipeline.
        let directoryIdExists<'T> (directoryId: DirectoryVersionId) repositoryId correlationId (error: 'T) =
            task {
                let exists = memoryCache.Get<string>(directoryId)

                match exists with
                | MemoryCache.Exists -> return Ok()
                | MemoryCache.DoesNotExist -> return Error error
                | _ ->
                    let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId

                    let! exists = directoryVersionActorProxy.Exists correlationId

                    if exists then
                        use newCacheEntry =
                            memoryCache.CreateEntry(
                                directoryId,
                                Value = MemoryCache.Exists,
                                AbsoluteExpirationRelativeToNow = MemoryCache.DefaultExpirationTime
                            )

                        return Ok()
                    else
                        return Error error
            }
            |> ValidationResult

        /// Reports whether a DirectoryVersion actor read is the requested DirectoryVersion and records the given Repository.
        let isDirectoryVersionInRepository
            (repositoryId: RepositoryId)
            (directoryId: DirectoryVersionId)
            (directoryVersionDto: Grace.Types.DirectoryVersion.DirectoryVersionDto)
            =
            directoryVersionDto.DirectoryVersion.DirectoryVersionId = directoryId
            && directoryVersionDto.DirectoryVersion.RepositoryId = repositoryId

        /// Reports whether the requested Repository has this root for Direct ZIP and Cache access.
        let isZipRoot repositoryId directoryId correlationId =
            task {
                let proxy = DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId
                let! dto = proxy.Get correlationId
                let path = dto.DirectoryVersion.RelativePath

                return
                    isDirectoryVersionInRepository repositoryId directoryId dto
                    && (path = RootDirectoryPath || path = "/")
            }

        /// Refuses a missing, foreign or non-root DirectoryVersion before Direct ZIP creation.
        let zipRootExists directoryId repositoryId correlationId error =
            task {
                let! exists = isZipRoot repositoryId directoryId correlationId
                return if exists then Ok() else Error error
            }
            |> ValidationResult

        /// Passes only when the DirectoryVersion exists and belongs to the given Repository. It reads the actor every time,
        /// because the existence cache that directoryIdExists uses is keyed by DirectoryVersionId alone.
        let directoryIdExistsInRepository<'T> (directoryId: DirectoryVersionId) (repositoryId: RepositoryId) correlationId (error: 'T) =
            task {
                let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId
                let! directoryVersionDto = directoryVersionActorProxy.Get correlationId

                if isDirectoryVersionInRepository repositoryId directoryId directoryVersionDto then
                    return Ok()
                else
                    return Error error
            }
            |> ValidationResult

        /// Implements directory ids exist for the server request pipeline.
        let directoryIdsExist<'T> (directoryIds: List<DirectoryVersionId>) repositoryId correlationId (error: 'T) =
            task {
                let mutable allExist = true
                let directoryIdStack = Queue<DirectoryVersionId>(directoryIds)

                while directoryIdStack.Count > 0 && allExist do
                    let directoryId = directoryIdStack.Dequeue()
                    let directoryVersionActorProxy = DirectoryVersion.CreateActorProxy directoryId repositoryId correlationId

                    let! exists = directoryVersionActorProxy.Exists correlationId
                    allExist <- exists

                if allExist then return Ok() else return Error error
            }
            |> ValidationResult

        /// Computes sha256 hash exists data used by Grace Server.
        let sha256HashExists<'T> repositoryId sha256Hash correlationId (error: 'T) =
            task {
                match! getDirectoryVersionBySha256Hash repositoryId sha256Hash correlationId with
                | Some directoryVersion -> return Ok()
                | None -> return Error error
            }
            |> ValidationResult
