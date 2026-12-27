namespace Grace.Cache

open System
open System.IO
open System.Net
open System.Net.Http
open Grace.Cache.Storage
open Grace.Shared.Parameters.Cache
open Grace.Types.ArtifactGrant
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Hosting.Server.Features
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection

/// Identifies the Cache host assembly to ASP.NET Core's in-process test factory.
type Program =
    class
    end

/// Carries only the opaque Server permit accepted by the Cache fill route.
[<CLIMutable>]
type CacheFillRequest = { Permit: string }

/// Composes the localhost-only HTTP boundary for verified Grace Cache artifacts.
module Host =

    /// Builds the exact local storage tuple selected by a validated signed artifact claim.
    let private tupleForArtifact (artifact: DirectoryVersionZipCacheArtifact) =
        {
            Kind = CacheArtifactGrantContract.ArtifactKind
            CanonicalIdentity = CacheArtifactStore.canonicalIdentity artifact.RepositoryId artifact.DirectoryVersionId artifact.Blake3Hash
            RepositoryId = artifact.RepositoryId
            DirectoryVersionId = artifact.DirectoryVersionId
            ExpectedBlake3 = artifact.Blake3Hash
        }

    /// Creates one redacted typed problem response for the Cache loopback contract.
    let private problem status code detail = Results.Json({ Code = code; Detail = detail }, statusCode = Nullable status)

    /// The launch profile in Grace.Cache's launchSettings.json. `dotnet run` names it in DOTNET_LAUNCH_PROFILE.
    [<Literal>]
    let LocalLaunchProfile = "Grace.Cache"

    /// Resolves the Cache database path and managed root as one pair, because the database records which ZIPs the
    /// managed root holds. Both configured wins; one without the other is refused. With neither, a launch from
    /// Grace.Cache's own launch profile uses a Grace/Cache/Standalone folder under local application data, apart from
    /// DebugLocal's, so `dotnet run --project src/Grace.Cache` starts with no settings; every other launch must set both.
    let resolveStoragePaths (configured: string -> string) (launchProfile: string) (localApplicationData: string) =
        let isLocalLaunch = String.Equals(launchProfile, LocalLaunchProfile, StringComparison.Ordinal)
        let databasePath = configured "Cache:DatabasePath"
        let managedRoot = configured "Cache:ManagedRoot"

        match String.IsNullOrWhiteSpace databasePath, String.IsNullOrWhiteSpace managedRoot with
        | false, false -> Ok(databasePath, managedRoot)
        | false, true
        | true, false -> Error "Set both Cache__DatabasePath and Cache__ManagedRoot, or neither: the database and its managed root stay paired."
        | true, true when not isLocalLaunch -> Error "Cache__DatabasePath is required."
        | true, true when
            String.IsNullOrWhiteSpace localApplicationData
            || not (IO.Path.IsPathFullyQualified localApplicationData)
            ->
            Error "Cache__DatabasePath is required: the local application data folder is unavailable, so there is no default."
        | true, true ->
            let root = IO.Path.Combine(localApplicationData, "Grace", "Cache", "Standalone")
            Ok(IO.Path.Combine(root, "cache.db"), IO.Path.Combine(root, "managed"))

    /// Starts the localhost-only HTTP boundary for verified Grace Cache artifacts.
    [<EntryPoint>]
    let main args =
        let builder = WebApplication.CreateBuilder(args)
        let configuredUrl = builder.Configuration["ASPNETCORE_URLS"]

        let listenPort =
            if String.IsNullOrWhiteSpace(configuredUrl) then
                0
            else
                let urls =
                    configuredUrl.Split(
                        ';',
                        StringSplitOptions.RemoveEmptyEntries
                        ||| StringSplitOptions.TrimEntries
                    )

                match urls with
                | [| url |] ->
                    match Uri.TryCreate(url, UriKind.Absolute) with
                    | true, uri -> uri.Port
                    | _ -> invalidOp "Grace.Cache accepts exactly one valid ASPNETCORE_URLS listener."
                | _ -> invalidOp "Grace.Cache accepts exactly one valid ASPNETCORE_URLS listener."

        builder.WebHost.ConfigureKestrel(fun options -> options.Listen(IPAddress.Loopback, listenPort))
        |> ignore

        builder.Services.AddSingleton<HttpClient>(fun _ -> new HttpClient())
        |> ignore

        let databasePath, managedRoot =
            match
                resolveStoragePaths
                    (fun key -> builder.Configuration[key])
                    (Environment.GetEnvironmentVariable("DOTNET_LAUNCH_PROFILE"))
                    (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify))
                with
            | Ok paths -> paths
            | Error message -> invalidOp message

        let maxConcurrentFills =
            match builder.Configuration["GRACE_CACHE_MAX_CONCURRENT_FILLS"] with
            | null -> 4
            | value ->
                match Int32.TryParse(value) with
                | true, parsed when parsed > 0 -> parsed
                | _ -> invalidOp "GRACE_CACHE_MAX_CONCURRENT_FILLS must be a positive integer."

        let serverUri =
            match builder.Configuration["GRACE_SERVER_URI"] with
            | null -> Uri("http://localhost:5000/")
            | value ->
                match Uri.TryCreate(value.TrimEnd('/') + "/", UriKind.Absolute) with
                | true, uri -> uri
                | _ -> invalidOp "GRACE_SERVER_URI must be an absolute URI."

        let store =
            match CacheStore.openStore databasePath with
            | Opened opened -> opened
            | CacheDatabaseInUse -> invalidOp "Cache database is already owned by another process."

        let artifacts = CacheArtifactStore.create store managedRoot
        let processKey = CacheProcessKey.Create()
        let app = builder.Build()

        // A Cache started on port 0 records the port it bound, so whoever started it can reach it.
        match builder.Configuration[Grace.Shared.Constants.EnvironmentVariables.GraceListenAddressFile] with
        | path when not (String.IsNullOrWhiteSpace path) ->
            app.Lifetime.ApplicationStarted.Register (fun () ->
                let addresses =
                    app
                        .Services
                        .GetRequiredService<IServer>()
                        .Features
                        .Get<IServerAddressesFeature>()
                        .Addresses

                Grace.Shared.Utilities.writeListenAddressFile path addresses)
            |> ignore
        | _ -> ()

        let httpClient = app.Services.GetRequiredService<HttpClient>()
        let grantValidator = new CacheArtifactGrantValidator(serverUri, httpClient, Func<DateTimeOffset>(fun () -> DateTimeOffset.UtcNow))
        let coordinator = new CacheFillCoordinator(artifacts, processKey, serverUri, httpClient, maxConcurrentFills)

        app.Lifetime.ApplicationStopped.Register (fun () ->
            (coordinator :> IDisposable).Dispose()
            (grantValidator :> IDisposable).Dispose()
            httpClient.Dispose()
            (processKey :> IDisposable).Dispose()
            CacheStore.disposeStore store)
        |> ignore

        app.MapGet("/fill-public-key", Func<IResult>(fun () -> Results.Json(processKey.PublicJwk)))
        |> ignore

        app.MapGet(
            "/repositories/{repositoryId}/directory-version-zips/{directoryVersionId}",
            Func<string, string, HttpContext, Threading.Tasks.Task<IResult>> (fun repositoryId directoryVersionId context ->
                task {
                    match Guid.TryParse(repositoryId), Guid.TryParse(directoryVersionId) with
                    | (true, _), (true, _) ->
                        let authorization = string context.Request.Headers.Authorization
                        let route = string context.Request.Path

                        match! grantValidator.ValidateAsync(authorization, route) with
                        | Error Unauthorized ->
                            return problem StatusCodes.Status401Unauthorized "CacheArtifactGrantUnauthorized" "A valid Cache artifact grant is required."
                        | Error Forbidden ->
                            return
                                problem StatusCodes.Status403Forbidden "CacheArtifactGrantForbidden" "The Cache artifact grant does not authorize this request."
                        | Error ValidationKeyUnavailable ->
                            return
                                problem
                                    StatusCodes.Status503ServiceUnavailable
                                    "CacheArtifactGrantValidationKeyUnavailable"
                                    "The Server validation key is unavailable."
                        | Ok artifact ->
                            match CacheArtifactStore.locateForGet artifacts (tupleForArtifact artifact) with
                            | Hit finalPath ->
                                // Keep this response on its open file while a repair renames a verified ZIP into place.
                                let stream = File.Open(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read ||| FileShare.Delete)
                                return Results.File(stream, "application/zip")
                            | Rejected message -> return problem StatusCodes.Status400BadRequest "CacheRequestInvalid" message
                            | _ -> return Results.NotFound()
                    | _ -> return problem StatusCodes.Status400BadRequest "CacheRequestInvalid" "Repository and directory version identities must be GUIDs."
                })
        )
        |> ignore

        app.MapPost(
            "/repositories/{repositoryId}/directory-version-zips/{directoryVersionId}/fill",
            Func<string, string, CacheFillRequest, HttpContext, Threading.Tasks.Task<IResult>> (fun repositoryId directoryVersionId request context ->
                task {
                    if
                        not (fst (Guid.TryParse repositoryId))
                        || not (fst (Guid.TryParse directoryVersionId))
                    then
                        return problem StatusCodes.Status400BadRequest "CacheRequestInvalid" "Repository and directory version identities must be GUIDs."
                    elif
                        isNull (box request)
                        || String.IsNullOrWhiteSpace(request.Permit)
                    then
                        return problem StatusCodes.Status400BadRequest "CachePermitInvalid" "A fill permit is required."
                    else
                        match! coordinator.Fill(repositoryId, directoryVersionId, request.Permit, context.RequestAborted) with
                        | Ok _ -> return Results.NoContent()
                        | Error CapacityExceeded ->
                            return problem StatusCodes.Status429TooManyRequests "CacheFillCapacityExceeded" "Distinct fill capacity is full."
                        | Error TupleConflict ->
                            return problem StatusCodes.Status409Conflict "CacheArtifactConflict" "A conflicting immutable tuple already owns this artifact."
                        | Error CacheFillError.RecoveryRequired ->
                            return
                                problem
                                    StatusCodes.Status409Conflict
                                    "CacheRecoveryRequired"
                                    "The Cache could not store the ZIP. Retry the request. If it still fails, check local Cache storage."
                        | Error RedemptionFailed ->
                            return problem StatusCodes.Status403Forbidden "CachePermitRedemptionFailed" "Grace Server rejected the fill permit."
                        | Error SourceUnavailable ->
                            return problem StatusCodes.Status503ServiceUnavailable "CacheSourceUnavailable" "The approved source is temporarily unavailable."
                        | Error SourceFailed -> return problem StatusCodes.Status502BadGateway "CacheSourceFailed" "The approved source could not be read."
                        | Error IntegrityFailed ->
                            return problem StatusCodes.Status422UnprocessableEntity "CacheIntegrityFailed" "The approved source did not match its artifact."
                })
        )
        |> ignore

        app.Run()
        0
