namespace Grace.Server.Security

open Giraffe
open Grace.Actors.Extensions.ActorProxy
open Grace.Actors.Services
open Grace.Server.Services
open Grace.Shared
open Grace.Types.Authorization
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open System
open System.Collections.Generic
open System.Threading.Tasks

/// A stored DirectoryVersion describes its entire subtree. Only Connect can return a partial view.
module internal CompleteTree =
    /// Check each immutable version once. Follow child IDs because a parent stores no child paths.
    let readable (load: DirectoryVersionId -> Task<DirectoryVersion>) repositoryId rules claims (ids: seq<DirectoryVersionId>) =
        task {
            if not (WholeRootRead.hasDenial claims rules) then
                return true
            else
                let permitted path =
                    match Authorization.checkPathPermission rules claims path PathRead with
                    | Some (Denied _) -> false
                    | _ -> true

                let seen = HashSet<DirectoryVersionId>()
                let pending = Queue<DirectoryVersionId>(ids)
                let mutable visible = true

                while visible && pending.Count > 0 do
                    let id = pending.Dequeue()

                    if seen.Add id then
                        let! node = load id

                        visible <-
                            id <> Guid.Empty
                            && node.RepositoryId = repositoryId
                            && node.DirectoryVersionId = id
                            && permitted node.RelativePath
                            && Seq.forall (fun (file: FileVersion) -> permitted file.RelativePath) node.Files

                        if visible then
                            for child in node.Directories do
                                pending.Enqueue child

                return visible
        }

    /// Resolve the rules once per request. Leave the route in charge of its own missing response.
    let withRules
        (loadRules: RepositoryId * CorrelationId -> Task<PathPermission list>)
        (serve: (seq<DirectoryVersionId> -> Task<bool>) -> HttpHandler)
        : HttpHandler
        =
        fun next context ->
            task {
                let ids = getGraceIds context
                let correlationId = getCorrelationId context

                let! result =
                    task {
                        try
                            let! rules = loadRules (ids.RepositoryId, correlationId)
                            return Ok rules
                        with
                        | ex -> return Error ex
                    }

                match result with
                | Error ex ->
                    let resource = Resource.Repository(ids.OwnerId, ids.OrganizationId, ids.RepositoryId)
                    return! AuthorizationMiddleware.permissionUnavailable context Operation.PathRead resource ex next context
                | Ok rules ->
                    let load id =
                        task {
                            context.RequestAborted.ThrowIfCancellationRequested()
                            let actor = DirectoryVersion.CreateActorProxy id ids.RepositoryId correlationId
                            let! dto = actor.Get correlationId
                            return if dto.DeletedAt.IsSome then DirectoryVersion.Default else dto.DirectoryVersion
                        }

                    return! serve (readable load ids.RepositoryId rules (PrincipalMapper.getEffectiveClaims context.User)) next context
            }

    /// Use the same RepositoryPermission grain as the ZIP check.
    let guard serve : HttpHandler = withRules PermissionEvaluatorDefaults.getPathPermissionsForRepository serve

    /// An ambiguous prefix is also a result about the matching trees. Withhold it if any match is hidden.
    let resolution canRead (result: VersionHashPrefixResolution<DirectoryVersion>) =
        task {
            let ids =
                match result with
                | NoMatches -> [||]
                | UniqueMatch node -> [| node.DirectoryVersionId |]
                | AmbiguousMatches nodes ->
                    nodes
                    |> Array.map (fun node -> node.DirectoryVersionId)

            let! allowed = canRead (ids :> seq<_>)
            return if allowed then result else NoMatches
        }
