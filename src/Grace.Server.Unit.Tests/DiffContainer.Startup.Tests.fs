namespace Grace.Server.Tests

open Azure.Core.Pipeline
open Azure.Storage.Blobs
open Grace.Server
open Grace.Shared
open Grace.Shared.Utilities
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Configuration.UserSecrets
open Microsoft.Extensions.FileProviders
open Microsoft.Extensions.Primitives
open NUnit.Framework
open Orleans
open Orleans.Runtime
open Orleans.Storage
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Reflection
open System.Runtime.CompilerServices
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Answers the Azure Blob SDK's requests from memory, including the 404 for a container nobody created and the 409 for
/// one that already exists. No request leaves the process.
type InMemoryContainerHandler() =
    inherit HttpMessageHandler()

    /// The path of every container that exists.
    member val Containers = HashSet<string>()

    /// Every stored blob's content, by URL path.
    member val Blobs = Dictionary<string, byte[]>()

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
                this.Blobs[path] <- request.Content.ReadAsByteArrayAsync().Result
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

/// Serves configuration files from memory, by name. Any other file doesn't exist, and nothing on disk is read.
type InMemoryFileProvider(files: Map<string, string>) =
    interface IFileProvider with
        member _.GetDirectoryContents _ = NotFoundDirectoryContents.Singleton :> IDirectoryContents
        member _.Watch _ = NullChangeToken.Singleton :> IChangeToken

        member _.GetFileInfo path =
            match files.TryFind path with
            | None -> NotFoundFileInfo path :> IFileInfo
            | Some content ->
                let bytes = Encoding.UTF8.GetBytes content

                { new IFileInfo with
                    member _.Exists = true
                    member _.IsDirectory = false
                    member _.LastModified = DateTimeOffset.UnixEpoch
                    member _.Length = int64 bytes.Length
                    member _.Name = path
                    member _.PhysicalPath = null
                    member _.CreateReadStream() = new MemoryStream(bytes) :> Stream
                }

/// Covers starting Grace Server without a diff container name, and which name it uses when one is set (#1772).
type DiffContainerStartupTests() =

    let containerNameVariable = Constants.EnvironmentVariables.DiffContainerName

    /// Builds configuration through the registration Grace Server uses, `Program.addConfigurationSources`. Every value is
    /// made up. An in-memory file provider stands in for the appsettings files, and an in-memory source stands in for the
    /// environment variables. The caller chooses where user secrets come from. `userSecrets` goes in an in-memory
    /// secrets.json, which only a caller that adds that file reads. A null value leaves the name out of its source.
    let buildConfigurationWith
        addUserSecrets
        (environmentName: string)
        (appSettings: string)
        (environmentAppSettings: string)
        (userSecrets: string)
        (environment: string)
        =
        let key = getConfigKey containerNameVariable

        let files =
            [
                "appsettings.json", appSettings
                $"appsettings.{environmentName}.json", environmentAppSettings
                "secrets.json", userSecrets
            ]
            |> List.filter (fun (_, value) -> not (isNull value))
            |> List.map (fun (name, value) -> name, JsonSerializer.Serialize(dict [ key, value ]))
            |> Map.ofList

        let addEnvironmentVariables (builder: IConfigurationBuilder) =
            builder.AddInMemoryCollection(
                [
                    if not (isNull environment) then
                        KeyValuePair(key, environment)
                ]
            )

        let emptyBuilder = ConfigurationBuilder().SetFileProvider(InMemoryFileProvider(files))

        let builder = Program.addConfigurationSources addUserSecrets addEnvironmentVariables environmentName emptyBuilder
        builder.Build()

    /// Builds configuration with the user secrets file held in memory.
    let buildConfiguration = buildConfigurationWith (fun builder -> builder.AddJsonFile("secrets.json", true, true))

    /// In local development, the environment overrides user secrets, and user secrets override appsettings. A missing or
    /// blank name means `diffs`.
    [<TestCase(null, null, null, "diffs")>]
    [<TestCase(" ", " ", " ", "diffs")>]
    [<TestCase("from-appsettings", null, null, "from-appsettings")>]
    [<TestCase(null, "from-environment", null, "from-environment")>]
    [<TestCase(null, null, "from-secrets", "from-secrets")>]
    [<TestCase("from-appsettings", "from-environment", null, "from-environment")>]
    [<TestCase("from-appsettings", null, "from-secrets", "from-secrets")>]
    [<TestCase("from-appsettings", "from-environment", "from-secrets", "from-environment")>]
    [<TestCase("from-appsettings", "from-environment", " ", "from-environment")>]
    member _.TheContainerNameFollowsTheEnvironmentThenUserSecretsThenAppSettingsThenTheDefault
        (appSettings: string, environment: string, userSecrets: string, expected: string)
        =
        let configuration = buildConfiguration "Development" appSettings null userSecrets environment
        Assert.That(Program.getDiffContainerName configuration, Is.EqualTo expected)

    /// User secrets are used only when the environment name is Development, where they override that environment's
    /// appsettings file. Any other name, or none, ignores them.
    [<TestCase("Development", "from-secrets")>]
    [<TestCase("development", "from-secrets")>]
    [<TestCase("Production", "from-environment-appsettings")>]
    [<TestCase("Staging", "from-environment-appsettings")>]
    [<TestCase("", "from-appsettings")>]
    [<TestCase(null, "from-appsettings")>]
    member _.UserSecretsLoadOnlyInDevelopment(environmentName: string, expected: string) =
        let configuration = buildConfiguration environmentName "from-appsettings" "from-environment-appsettings" "from-secrets" null
        Assert.That(Program.getDiffContainerName configuration, Is.EqualTo expected)

    /// Grace Server's own registration finds the name in a user secrets file on disk, which overrides appsettings and is
    /// overridden by the environment. The file holds one made-up name and is in a temporary directory. .NET looks under
    /// APPDATA first, so the test points APPDATA there, and stops before loading anything if the path is not its own.
    [<TestCase("Development", null, null, "from-secrets-file")>]
    [<TestCase("Development", "from-appsettings", null, "from-secrets-file")>]
    [<TestCase("Development", "from-appsettings", "from-environment", "from-environment")>]
    [<TestCase("Production", "from-appsettings", null, "from-appsettings")>]
    [<NonParallelizable>]
    member _.TheContainerNameLoadsFromAUserSecretsFileOnDisk(environmentName: string, appSettings: string, environment: string, expected: string) =
        let directory = Directory.CreateTempSubdirectory("grace-user-secrets-").FullName
        let previousAppData = Environment.GetEnvironmentVariable "APPDATA"

        try
            let id = typeof<Application.Startup>.Assembly.GetCustomAttribute<UserSecretsIdAttribute>().UserSecretsId
            let secretsFile = Path.Combine(directory, "Microsoft", "UserSecrets", id, "secrets.json")
            Environment.SetEnvironmentVariable("APPDATA", directory)
            Assert.That(PathHelper.GetSecretsPathFromSecretsId id, Is.EqualTo secretsFile, "Only the test's own file may be read.")

            Directory.CreateDirectory(Path.GetDirectoryName secretsFile) |> ignore

            File.WriteAllText(secretsFile, JsonSerializer.Serialize(dict [ getConfigKey containerNameVariable, "from-secrets-file" ]))

            let configuration = buildConfigurationWith Program.addUserSecrets environmentName appSettings null null environment
            Assert.That(Program.getDiffContainerName configuration, Is.EqualTo expected)
        finally
            Environment.SetEnvironmentVariable("APPDATA", previousAppData)
            Directory.Delete(directory, true)

    /// With nothing created at startup, a read finds no saved diff, and the first write creates the one container it needs.
    /// A later write to the existing container also succeeds.
    [<TestCase(null, "diffs")>]
    [<TestCase("from-appsettings", "from-appsettings")>]
    member _.TheFirstSavedDiffCreatesOnlyTheChosenContainer(appSettings: string, expectedContainer: string) =
        task {
            let containerName = Program.getDiffContainerName (buildConfiguration "Production" appSettings null null null)

            use handler = new InMemoryContainerHandler()
            let options = BlobClientOptions(Transport = new HttpClientTransport(handler))
            options.Retry.MaxRetries <- 0
            let client = BlobServiceClient(Uri "http://blobs.invalid", options)
            let storage = DiffBlobGrainStorage(client, containerName) :> IGrainStorage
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
    /// registration stops it there, because the rest of `Configure` needs Cosmos DB and Orleans. `Startup`'s constructor is
    /// skipped because it reads the pub-sub settings from the real environment, and `Configure` uses nothing it sets
    /// before that first registration.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.ConfigureReachesThePipelineWithoutAContainerName() =
        let reachedPipeline = "Configure reached the request pipeline."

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

        let startup = RuntimeHelpers.GetUninitializedObject(typeof<Application.Startup>) :?> Application.Startup
        let error = Assert.Throws<InvalidOperationException>(fun () -> startup.Configure(app, environment))
        Assert.That(error.Message, Is.EqualTo reachedPipeline)
