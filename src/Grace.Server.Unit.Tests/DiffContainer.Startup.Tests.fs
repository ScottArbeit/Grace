namespace Grace.Server.Tests

open Azure.Core.Pipeline
open Azure.Storage.Blobs
open Grace.Server
open Grace.Shared
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.Extensions.Configuration
open NUnit.Framework
open Orleans
open Orleans.Runtime
open Orleans.Storage
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Threading.Tasks

/// Answers the Azure Blob SDK's requests from memory, including the 404 for a container nobody created and the 409 for
/// one that already exists. No request leaves the process.
type InMemoryContainerHandler() =
    inherit HttpMessageHandler()

    /// The path of every container that exists.
    member val Containers = HashSet<string>()

    /// Every stored blob's content, by URL path.
    member val Blobs = Dictionary<string, byte []>()

    /// Answers one Blob request.
    member private this.Answer(request: HttpRequestMessage) =
        let path = request.RequestUri.AbsolutePath
        let isContainer = request.RequestUri.Query.Contains("restype=container", StringComparison.Ordinal)
        let containerExists = this.Containers.Contains("/" + path.Split('/')[1])

        let status, errorCode, content =
            if isContainer && request.Method = HttpMethod.Put then
                if this.Containers.Add path then
                    HttpStatusCode.Created, None, Array.empty
                else
                    HttpStatusCode.Conflict, Some "ContainerAlreadyExists", Array.empty
            elif not containerExists then
                HttpStatusCode.NotFound, Some "ContainerNotFound", Array.empty
            elif request.Method = HttpMethod.Put then
                this.Blobs[ path ] <- request.Content.ReadAsByteArrayAsync().Result
                HttpStatusCode.Created, None, Array.empty
            elif request.Method = HttpMethod.Get then
                match this.Blobs.TryGetValue path with
                | true, stored -> HttpStatusCode.OK, None, stored
                | _ -> HttpStatusCode.NotFound, Some "BlobNotFound", Array.empty
            else
                failwith $"Unexpected Blob request {request.Method} {request.RequestUri}."

        let response = new HttpResponseMessage(status, RequestMessage = request, Content = new ByteArrayContent(content))
        response.Headers.ETag <- Headers.EntityTagHeaderValue "\"1\""
        response.Content.Headers.LastModified <- Nullable DateTimeOffset.UnixEpoch

        errorCode
        |> Option.iter (fun code -> response.Headers.Add("x-ms-error-code", code))

        response

    override this.Send(request, _) = this.Answer request
    override this.SendAsync(request, _) = Task.FromResult(this.Answer request)

/// Covers starting Grace Server without a diff container name, and which name it uses when one is set (#1772).
[<NonParallelizable>]
type DiffContainerStartupTests() =

    let containerNameVariable = Constants.EnvironmentVariables.DiffContainerName

    /// Runs `body` with one environment variable set, or removed when `value` is null, then restores it.
    let withEnvironmentVariable (name: string) (value: string) (body: unit -> 'T) =
        let previous = Environment.GetEnvironmentVariable name

        try
            Environment.SetEnvironmentVariable(name, value)
            body ()
        finally
            Environment.SetEnvironmentVariable(name, previous)

    /// Builds configuration in the order `Program.main` does: appsettings, environment variables, then user secrets.
    /// Memory stands in for the appsettings file and the user secrets, so the test reads neither.
    let buildConfiguration (appSettings: string) (userSecrets: string) =
        let source value =
            [
                if not (isNull value) then
                    KeyValuePair(getConfigKey containerNameVariable, value)
            ]

        ConfigurationBuilder()
            .AddInMemoryCollection(source appSettings)
            .AddEnvironmentVariables()
            .AddInMemoryCollection(source userSecrets)
            .Build()

    /// The name comes from configuration, where user secrets override the environment and the environment overrides
    /// appsettings. A blank name falls back to the environment variable, then to `diffs`.
    [<TestCase(null, null, null, "diffs")>]
    [<TestCase(" ", " ", " ", "diffs")>]
    [<TestCase("from-appsettings", null, null, "from-appsettings")>]
    [<TestCase(null, "from-environment", null, "from-environment")>]
    [<TestCase(null, null, "from-secrets", "from-secrets")>]
    [<TestCase("from-appsettings", "from-environment", null, "from-environment")>]
    [<TestCase("from-appsettings", "from-environment", "from-secrets", "from-secrets")>]
    [<TestCase("from-appsettings", "from-environment", " ", "from-environment")>]
    member _.TheContainerNameFollowsConfigurationThenTheEnvironmentThenTheDefault
        (
            appSettings: string,
            environment: string,
            userSecrets: string,
            expected: string
        ) =
        withEnvironmentVariable containerNameVariable environment (fun () ->
            Assert.That(Program.getDiffContainerName (buildConfiguration appSettings userSecrets), Is.EqualTo expected))

    /// With nothing created at startup, a read finds no saved diff, and the first write creates the one container it needs.
    /// A later write to the existing container also succeeds.
    [<TestCase(null, "diffs")>]
    [<TestCase("from-appsettings", "from-appsettings")>]
    member _.TheFirstSavedDiffCreatesOnlyTheChosenContainer(appSettings: string, expectedContainer: string) =
        task {
            let containerName =
                withEnvironmentVariable containerNameVariable null (fun () -> Program.getDiffContainerName (buildConfiguration appSettings null))

            use handler = new InMemoryContainerHandler()
            let options = BlobClientOptions(Transport = new HttpClientTransport(handler))
            options.Retry.MaxRetries <- 0
            let client = BlobServiceClient(Uri "http://blobs.invalid", options)
            let storage = DiffBlobGrainStorage("diff-storage", client, containerName) :> IGrainStorage
            let firstGrain = GrainId.Parse "diffactor/first"
            let secondGrain = GrainId.Parse "diffactor/second"

            let missing = GrainState<string>("unset")
            do! storage.ReadStateAsync("Diff", firstGrain, missing)
            Assert.That(missing.RecordExists, Is.False, "A missing container means no saved diff.")
            Assert.That(handler.Containers, Is.Empty, "A read creates nothing.")

            do! storage.WriteStateAsync("Diff", firstGrain, GrainState<string>("first diff"))
            do! storage.WriteStateAsync("Diff", secondGrain, GrainState<string>("second diff"))
            Assert.That(handler.Containers, Is.EquivalentTo [ $"/{expectedContainer}" ])

            let saved = GrainState<string>()
            do! storage.ReadStateAsync("Diff", firstGrain, saved)
            Assert.That(saved.RecordExists, Is.True)
            Assert.That(saved.State, Is.EqualTo "first diff")
        }

    /// `Startup.Configure` gets as far as building the request pipeline with no container name set. The first middleware
    /// registration stops it there, because the rest of `Configure` needs Cosmos DB and Orleans.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConfigureReachesThePipelineWithoutAContainerName() =
        let reachedPipeline = "Configure reached the request pipeline."
        let previousConfiguration = ApplicationContext.Configuration()

        let app =
            { new IApplicationBuilder with
                member _.ApplicationServices
                    with get () = null
                    and set _ = ()

                member _.Build() = raise (NotSupportedException())
                member _.New() = raise (NotSupportedException())
                member _.Properties = Dictionary<string, obj>()
                member _.ServerFeatures = null
                member _.Use _ = invalidOp reachedPipeline
            }

        let environment =
            { new IWebHostEnvironment with
                member _.ApplicationName
                    with get () = "Grace.Server"
                    and set _ = ()

                member _.ContentRootFileProvider
                    with get () = null
                    and set _ = ()

                member _.ContentRootPath
                    with get () = null
                    and set _ = ()

                member _.EnvironmentName
                    with get () = "Production"
                    and set _ = ()

                member _.WebRootFileProvider
                    with get () = null
                    and set _ = ()

                member _.WebRootPath
                    with get () = null
                    and set _ = ()
            }

        try
            withEnvironmentVariable containerNameVariable null (fun () ->
                // Startup's constructor also reads the pub-sub provider, so it is named here to keep this test about storage.
                withEnvironmentVariable Constants.EnvironmentVariables.GracePubSubSystem "none" (fun () ->
                    let startup = Application.Startup(ConfigurationBuilder().Build())
                    let error = Assert.Throws<InvalidOperationException>(fun () -> startup.Configure(app, environment))
                    Assert.That(error.Message, Is.EqualTo reachedPipeline)))
        finally
            ApplicationContext.setConfiguration previousConfiguration
