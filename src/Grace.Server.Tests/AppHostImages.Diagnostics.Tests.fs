namespace Grace.Server.TestDiagnostics

open Aspire.Hosting.ApplicationModel
open Aspire.Hosting.Testing
open Grace.Server
open Grace.Server.Tests
open Microsoft.Data.SqlClient
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open StackExchange.Redis
open System
open System.Diagnostics
open System.IO
open System.Linq
open System.Text.RegularExpressions
open System.Threading

/// Checks the Redis server a hosted test reached. On the moving `redis:latest` tag a test can't pin a version, so it
/// requires the version StackExchange.Redis parsed to be a real release that matches what the same server reports.
module RedisServerVersion =

    /// Returns the `redis_version` an `INFO server` reply reports, when it reports one that parses.
    let tryReportedVersion (infoServer: string) =
        if String.IsNullOrEmpty infoServer then
            None
        else
            infoServer.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.tryPick (fun line ->
                if line.StartsWith("redis_version:", StringComparison.Ordinal) then
                    match Version.TryParse(line.Substring("redis_version:".Length).Trim()) with
                    | true, version -> Some version
                    | _ -> None
                else
                    None)

    /// Returns the parsed version when it's a real release that matches the server's `INFO server` reply, or why not.
    let check (parsed: Version) (infoServer: string) : Result<Version, string> =
        let sameRelease (left: Version) (right: Version) =
            left.Major = right.Major
            && left.Minor = right.Minor
            && max left.Build 0 = max right.Build 0

        if isNull parsed || parsed.Major < 1 then
            Error $"StackExchange.Redis did not parse a real Redis version: '{parsed}'."
        else
            match tryReportedVersion infoServer with
            | None -> Error "INFO server did not report a parseable redis_version."
            | Some reported when not (sameRelease parsed reported) ->
                Error $"StackExchange.Redis parsed Redis {parsed}, but INFO server reports redis_version {reported}."
            | Some _ -> Ok parsed

/// Covers the Redis version check the hosted recent-result test applies to the server it reaches.
[<TestFixture>]
type RedisServerVersionTests() =

    /// An `INFO server` reply shaped like the one Redis 8.12.0 sends.
    let infoServer version = $"# Server\r\nredis_version:{version}\r\nredis_git_sha1:00000000\r\nredis_mode:standalone\r\nos:Linux aarch64\r\narch_bits:64\r\n"

    /// A real version that matches the server's own report passes.
    [<Test>]
    member _.MatchingReportedVersionPasses() =
        Assert.That(RedisServerVersion.check (Version(8, 12, 0)) (infoServer "8.12.0"), Is.EqualTo(Ok(Version(8, 12, 0)): Result<Version, string>))

    /// No parsed version, or one below 1.0, isn't a Redis release.
    [<TestCase("")>]
    [<TestCase("0.0.0")>]
    member _.MissingOrMeaninglessParsedVersionFails(parsed: string) =
        let version = if parsed = "" then null else Version.Parse parsed

        Assert.That(
            (RedisServerVersion.check version (infoServer "0.0.0"))
                .IsError,
            Is.True
        )

    /// A parsed version the server doesn't report, such as a client default, fails.
    [<Test>]
    member _.VersionTheServerDoesNotReportFails() =
        Assert.That(
            (RedisServerVersion.check (Version(2, 0, 0)) (infoServer "8.12.0"))
                .IsError,
            Is.True
        )

    /// A parsed version that differs from the server's report only in its patch number fails.
    [<Test>]
    member _.PatchOnlyMismatchFails() =
        Assert.That(
            (RedisServerVersion.check (Version(8, 12, 0)) (infoServer "8.12.1"))
                .IsError,
            Is.True
        )

    /// A reply with no `redis_version`, or one that doesn't parse, fails.
    [<TestCase("")>]
    [<TestCase("# Server\r\nredis_mode:standalone\r\n")>]
    [<TestCase("# Server\r\nredis_version:unknown\r\n")>]
    member _.MissingOrUnparseableReportedVersionFails(reply: string) =
        Assert.That(
            (RedisServerVersion.check (Version(8, 12, 0)) reply)
                .IsError,
            Is.True
        )

/// Keeps the container images a hosted test run resolves from the AppHost in step with what GitHub Validate pre-pulls,
/// so a hosted run never pulls an image mid-test that CI didn't warm, and local Aspire uses the official Redis tag.
[<TestFixture>]
[<NonParallelizable>]
type AppHostImageTests() =

    /// Builds the AppHost model, without starting it, under the environment a hosted test run gives it (its own run id
    /// and Aspire-picked ports), and returns each container resource's image reference by resource name, written the
    /// way `docker pull` takes it. It removes the run folders the AppHost creates while building the model.
    let resolvedImagesAsync () =
        task {
            let runId = $"images-{Guid.NewGuid():N}"

            let hostedTestRunProfile =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            let originals =
                hostedTestRunProfile
                |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

            try
                hostedTestRunProfile
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

                use! builder = DistributedApplicationTestingBuilder.CreateAsync<Projects.Grace_Aspire_AppHost>()

                // Validate runs on x64 Linux. Resolve the same container model here even on a LocalDB host.
                let resources =
                    if LocalOperationsDatabase.UseLocalDb then
                        let sql = Aspire.Hosting.DistributedApplication.CreateBuilder([||])

                        Program.AddOperationsDatabase(sql, runId)
                        |> ignore

                        Seq.append builder.Resources sql.Resources
                    else
                        builder.Resources :> seq<_>

                return
                    resources
                    |> Seq.choose (fun resource ->
                        resource.Annotations.OfType<ContainerImageAnnotation>()
                        |> Seq.tryLast
                        |> Option.map (fun image ->
                            let repository =
                                if String.IsNullOrEmpty image.Registry then
                                    image.Image
                                else
                                    $"{image.Registry}/{image.Image}"

                            resource.Name, $"{repository}:{image.Tag}"))
                    |> Map.ofSeq
            finally
                originals
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

                [
                    Program.GetTestRunStateRoot runId
                    Program.GetTestRunLogDirectory runId
                ]
                |> List.filter Directory.Exists
                |> List.iter (fun runFolder -> Directory.Delete(runFolder, true))
        }

    /// Reads the image list the Validate workflow pulls before the hosted tests start.
    let validatePrePulledImages () =
        let workflow = File.ReadAllText(Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", ".github", "workflows", "validate.yml")))

        let imagesBlock = Regex.Match(workflow, @"images=\(\s*(?<images>[^)]*)\)")
        Assert.That(imagesBlock.Success, Is.True, "Validate no longer declares its pre-pull image list as images=( ... ).")

        Regex.Matches(imagesBlock.Groups["images"].Value, "\"(?<image>[^\"]+)\"")
        |> Seq.map (fun image -> image.Groups["image"].Value)
        |> Set.ofSeq

    /// Local Aspire and hosted test runs use the official Redis image on its moving `latest` tag.
    [<Test>]
    member _.HostedTestRunUsesOfficialRedisLatest() =
        task {
            let! images = resolvedImagesAsync ()

            Assert.That(images |> Map.tryFind "redis", Is.EqualTo(Some "redis:latest"))
        }

    /// Validate pre-pulls exactly the images a hosted test run resolves, so the two can't drift apart.
    [<Test>]
    member _.ValidatePrePullsEveryImageAHostedTestRunResolves() =
        task {
            let! images = resolvedImagesAsync ()

            TestContext.Progress.WriteLine(
                "Hosted test run images: "
                + String.Join(
                    ", ",
                    images
                    |> Map.toSeq
                    |> Seq.map (fun (name, image) -> $"{name}={image}")
                )
            )

            Assert.That(validatePrePulledImages (), Is.EquivalentTo(images |> Map.values |> Set.ofSeq))
        }

/// The isolated launcher kills the marked AppHost and gives its descendants time to finish.
[<TestFixture; NonParallelizable>]
type LocalDbLifetimeTests() =
    /// The provider names its private instance and its database alike.
    let instanceName (connection: string) =
        SqlConnectionStringBuilder(
            connection
        )
            .InitialCatalog

    /// Read the private database's actual files rather than assuming where LocalDB puts them.
    let files (connection: string) =
        use sql = new SqlConnection(connection)
        sql.Open()
        use command = sql.CreateCommand()
        command.CommandText <- "SELECT physical_name FROM sys.database_files"
        use reader = command.ExecuteReader()

        [
            while reader.Read() do
                yield reader.GetString 0
        ]

    /// SqlLocalDB info <name> can return success for a missing instance. Check exact membership instead.
    let registered name =
        let start = ProcessStartInfo("SqlLocalDB.exe", "info", UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true)
        use tool = Process.Start start

        let names =
            tool
                .StandardOutput
                .ReadToEnd()
                .Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

        tool.WaitForExit()
        Assert.That(tool.ExitCode, Is.Zero)
        Assert.That(names, Is.Not.Empty, "An empty listing cannot establish removal.")
        names |> Array.contains name

    /// A failed stop can leave a stopped instance registered. Try deletion and preserve both errors if it fails too.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.FailedStopStillAttemptsDeletion(deleteFails: bool) =
        let stopError = InvalidOperationException("stop acknowledgement lost")
        let deleteError = InvalidOperationException("delete failed")
        let mutable registeredAfterStop = true

        let error =
            Assert.Catch (fun () ->
                LocalOperationsDatabase.StopAndDelete(
                    (fun () -> raise stopError),
                    (fun () ->
                        if deleteFails then raise deleteError
                        registeredAfterStop <- false)
                ))

        if deleteFails then
            Assert.That(error, Is.TypeOf<AggregateException>())
            Assert.That((error :?> AggregateException).InnerExceptions, Is.EqualTo [ stopError; deleteError ])
        else
            Assert.That(registeredAfterStop, Is.False)
            Assert.That(error, Is.SameAs stopError)

    /// Hold another live run open across abrupt termination, application failure and normal shutdown.
    [<Test>]
    member _.OnlyTheExitingAppHostLosesItsDatabase() =
        task {
            if not LocalOperationsDatabase.UseLocalDb then
                Assert.Ignore("LocalDB is used only on Windows ARM64.")

            use other = new LocalOperationsDatabase()
            let! otherConnection = other.GetValueAsync()
            let otherFiles = files otherConnection

            let otherName = instanceName otherConnection

            Assert.That(otherFiles, Is.Not.Empty)

            for exit in [ "kill"; "fail"; "stop" ] do
                let start =
                    ProcessStartInfo("dotnet", UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true)

                start.ArgumentList.Add(typeof<LocalDbLifetimeTests>.Assembly.Location)
                start.ArgumentList.Add("--localdb-lifetime")
                use host = Process.Start start
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 60.0)

                try
                    let! connection = host.StandardOutput.ReadLineAsync(timeout.Token)

                    let name = instanceName connection

                    let ownedFiles = files connection
                    TestContext.Progress.WriteLine($"LocalDB {exit} run {name}")
                    Assert.That(name, Is.Not.EqualTo otherName)
                    Assert.That(registered name, Is.True)
                    Assert.That(ownedFiles, Is.Not.Empty)
                    Assert.That(ownedFiles |> List.forall File.Exists, Is.True)

                    if exit = "fail" then
                        // Lose the owner's SQL connection before shutdown. Only this child's random instance may stop.
                        Assert.That(name, Does.Match("^GraceOperations[0-9a-f]{32}$"))
                        use stop = Process.Start(ProcessStartInfo("SqlLocalDB.exe", $"stop {name} -k", UseShellExecute = false, CreateNoWindow = true))
                        do! stop.WaitForExitAsync(timeout.Token)
                        Assert.That(stop.ExitCode, Is.Zero)

                    if exit = "kill" then host.Kill() else host.StandardInput.WriteLine exit
                    do! host.WaitForExitAsync(timeout.Token)

                    if exit <> "kill" then
                        Assert.That(host.ExitCode, Is.EqualTo(if exit = "fail" then 1 else 0))

                    let removed () =
                        not (registered name)
                        && not (ownedFiles |> List.exists File.Exists)

                    let deadline = Stopwatch.StartNew()

                    while not (removed ())
                          && deadline.Elapsed < TimeSpan.FromSeconds 20.0 do
                        do! System.Threading.Tasks.Task.Delay(200, timeout.Token)

                    Assert.That(removed (), Is.True, $"LocalDB {exit} left {name} or its files behind")
                    Assert.That(registered otherName, Is.True)
                    Assert.That(files otherConnection, Is.EquivalentTo otherFiles)
                finally
                    host.StandardInput.Close()
                    if not host.HasExited then host.Kill()
        }

/// Exercises the connection Grace.Server receives, starting only this run's private SQL database.
[<TestFixture; NonParallelizable>]
type AppHostOperationsTests() =
    /// Resubmitting a committed batch on a fresh writer must leave one copy per repository.
    [<Test>]
    member _.RetriedSweepUsesOnlyTheRunsOperationsDatabase() =
        task {
            let runId = $"sql-{Guid.NewGuid():N}"

            let profile =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            let originals =
                profile
                |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

            try
                profile
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

                use! builder = DistributedApplicationTestingBuilder.CreateAsync<Projects.Grace_Aspire_AppHost>()

                let server =
                    builder.Resources
                    |> Seq.find (fun r -> r.Name = "grace-server")

                use timeout = new CancellationTokenSource(TimeSpan.FromMinutes 4.0)
                let ct = timeout.Token
                let variables = System.Collections.Generic.Dictionary<string, obj>()
                let context = EnvironmentCallbackContext(builder.ExecutionContext, server, variables, ct)

                for callback in server.Annotations.OfType<EnvironmentCallbackAnnotation>() do
                    callback.Callback.Invoke(context) |> ignore

                let key = Grace.Shared.Constants.EnvironmentVariables.OperationsSqlConnectionString
                Assert.That(variables.ContainsKey key, Is.True, "Missing Operations SQL on Grace.Server")
                let connection = variables[key] :?> IValueProvider

                for resource in builder.Resources do
                    if resource.Name <> "operations-sql"
                       && resource.Name <> "operations" then
                        resource.Annotations.Add(ExplicitStartupAnnotation())

                use! app = builder.BuildAsync()
                do! app.StartAsync(ct)
                let! actual = connection.GetValueAsync(ct)

                if OperatingSystem.IsWindows()
                   && Runtime.InteropServices.RuntimeInformation.OSArchitecture = Runtime.InteropServices.Architecture.Arm64 then
                    let target = Microsoft.Data.SqlClient.SqlConnectionStringBuilder(actual)
                    Assert.That(target.DataSource.StartsWith(@"np:\\.\pipe\LOCALDB#", StringComparison.OrdinalIgnoreCase), Is.True)
                    Assert.That(target.InitialCatalog, Does.StartWith "GraceOperations")
                    let! restart = connection.GetValueAsync(ct)
                    Assert.That((restart = actual), Is.True, "A Grace.Server restart must keep this run's ledger.")
                else
                    let notifications = app.Services.GetRequiredService<ResourceNotificationService>()
                    let! _ = notifications.WaitForResourceHealthyAsync("operations", ct)
                    let! expected = app.GetConnectionStringAsync("operations", ct)

                    Assert.That(
                        not (String.IsNullOrWhiteSpace expected)
                        && actual = expected,
                        Is.True,
                        "Grace.Server must use this run's database."
                    )

                let repo = Guid.NewGuid()

                let change: Grace.Types.RepositoryContentCounter.RepositoryStorageMeterChange =
                    { Revision = 1L; LogicalBytesDelta = 123L; RecordedAt = NodaTime.Instant.FromUtc(2026, 12, 12, 0, 0) }

                let batch = Application.storageChangeJson [ Grace.Actors.RepositoryStorageMeter.changeId ("pool", "manifest") change, change ]

                let write repositoryId =
                    let writer = Grace.Operations.Data.OperationsStorageChanges(actual)
                    writer.RecordAsync(repositoryId, batch, ct)

                do! write repo
                do! write repo
                do! write (Guid.NewGuid())
                use sql = new Microsoft.Data.SqlClient.SqlConnection(actual)
                do! sql.OpenAsync ct
                use command = sql.CreateCommand()
                command.CommandText <- "SELECT COUNT(DISTINCT RepositoryId), COUNT(*), SUM(LogicalBytesDelta) FROM ops.RepositoryStorageChange"
                use! reader = command.ExecuteReaderAsync ct
                let! found = reader.ReadAsync ct
                Assert.That(found, Is.True)
                Assert.That((reader.GetInt32 0, reader.GetInt32 1, reader.GetInt64 2), Is.EqualTo((2, 2, 246L)))
            finally
                originals
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

                [
                    Program.GetTestRunStateRoot runId
                    Program.GetTestRunLogDirectory runId
                ]
                |> List.filter Directory.Exists
                |> List.iter (fun folder -> Directory.Delete(folder, true))
        }

/// Starts the AppHost's own `redis` resource through Aspire, alone, under the hosted test profile, so the image Aspire
/// actually runs is proven without the Service Bus credential the full hosted fixture needs. Every other resource gets
/// Aspire's explicit-start annotation, so it stays unstarted; the AppHost graph itself is unchanged.
[<TestFixture>]
[<NonParallelizable>]
type AppHostRedisResourceTests() =

    /// Runs the Docker CLI and returns its trimmed standard output, failing the test with Docker's exit code and
    /// standard error when it doesn't exit 0, so a failed inspection can never pass as an empty answer.
    let docker (arguments: string list) =
        let startInfo = ProcessStartInfo("docker", RedirectStandardOutput = true, RedirectStandardError = true)
        arguments |> List.iter startInfo.ArgumentList.Add
        use docker = Process.Start startInfo
        let error = docker.StandardError.ReadToEndAsync()
        let output = docker.StandardOutput.ReadToEnd()
        docker.WaitForExit()

        Assert.That(docker.ExitCode, Is.EqualTo(0), $"docker {String.Join(' ', arguments)} exited {docker.ExitCode}: {error.Result.Trim()}")

        output.Trim()

    /// Lists the names of every container, running or not, whose name contains the run id.
    let containersForRun (runId: string) =
        let names =
            docker [ "ps"
                     "-a"
                     "--filter"
                     $"name={runId}"
                     "--format"
                     "{{.Names}}" ]

        names.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        |> Set.ofArray

    /// Aspire runs the AppHost's `redis` resource on the official `redis:latest` image, and it answers as a real Redis.
    [<Test>]
    member _.AspireStartsTheAppHostRedisResourceOnOfficialLatest() =
        task {
            let runId = AspireTestHost.TestRunResources.newRunId (AspireTestHost.TestRunResources.currentOwner ()) DateTimeOffset.UtcNow (Guid.NewGuid())

            let redisContainer = $"redis-{runId}"

            let hostedTestRunProfile =
                [
                    "GRACE_TESTING", "1"
                    "GRACE_TEST_RUN_ID", runId
                    "GRACE_TEST_FIXED_PORTS", null
                    "ASPIRE_RESOURCE_MODE", "Local"
                ]

            let originals =
                hostedTestRunProfile
                |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

            try
                hostedTestRunProfile
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

                let! builder = DistributedApplicationTestingBuilder.CreateAsync<Projects.Grace_Aspire_AppHost>()

                let leftUnstarted =
                    builder.Resources
                    |> Seq.filter (fun resource -> resource.Name <> "redis")
                    |> Seq.toList

                leftUnstarted
                |> List.iter (fun resource -> resource.Annotations.Add(ExplicitStartupAnnotation()))

                let! app = builder.BuildAsync()
                use cancellation = new CancellationTokenSource(TimeSpan.FromMinutes 3.0)

                try
                    do! app.StartAsync(cancellation.Token)

                    let notifications = app.Services.GetRequiredService<ResourceNotificationService>()
                    let! _ = notifications.WaitForResourceHealthyAsync("redis", cancellation.Token)

                    let endpoint = app.GetEndpoint("redis", "tcp")
                    let configuration = RepositoryCounterRecentResult.configurationForEndpoint endpoint.Host endpoint.Port
                    // INFO server, read below, is available only in StackExchange.Redis admin mode.
                    configuration.AllowAdmin <- true
                    let! connection = ConnectionMultiplexer.ConnectAsync(configuration)
                    use connection = connection
                    let! roundTrip = connection.GetDatabase().PingAsync()
                    let server = connection.GetServers() |> Seq.exactlyOne
                    let! infoServer = server.InfoRawAsync("server")

                    let configuredImage =
                        docker [ "inspect"
                                 "--format"
                                 "{{.Config.Image}}"
                                 redisContainer ]

                    let runningImageId =
                        docker [ "inspect"
                                 "--format"
                                 "{{.Image}}"
                                 redisContainer ]

                    let latestImageId =
                        docker [ "image"
                                 "inspect"
                                 "--format"
                                 "{{.Id}}"
                                 "redis:latest" ]

                    let runContainers = containersForRun runId

                    TestContext.Progress.WriteLine(
                        $"Aspire redis resource: Container={redisContainer}; Image={configuredImage}; ImageId={runningImageId}; "
                        + $"RedisVersion={server.Version}; Ping={roundTrip.TotalMilliseconds:F1}ms; RunContainers={String.Join(',', runContainers)}"
                    )

                    match RedisServerVersion.check server.Version infoServer with
                    | Ok _ -> ()
                    | Error reason -> Assert.Fail reason

                    Assert.Multiple(
                        Action (fun () ->
                            Assert.That(configuredImage, Is.AnyOf("redis:latest", "docker.io/library/redis:latest"))
                            Assert.That(runningImageId, Is.Not.Empty, "Docker must report the running container's image id.")
                            Assert.That(latestImageId, Is.Not.Empty, "Docker must report the local redis:latest image id.")
                            Assert.That(runningImageId, Is.EqualTo(latestImageId), "Aspire must run the locally pulled redis:latest image.")
                            Assert.That(roundTrip, Is.GreaterThan(TimeSpan.Zero))
                            Assert.That(runContainers, Is.EqualTo(Set.singleton redisContainer), "Only the redis resource may start."))
                    )
                finally
                    app.StopAsync().Wait()
                    app.DisposeAsync().AsTask().Wait()

                let removal = Stopwatch.StartNew()

                while not (containersForRun runId).IsEmpty
                      && removal.Elapsed < TimeSpan.FromSeconds 30.0 do
                    Thread.Sleep 250

                Assert.That(containersForRun runId, Is.Empty, "Aspire must remove the run's session Redis container.")
            finally
                originals
                |> List.iter (fun (name, value) -> Environment.SetEnvironmentVariable(name, value))

                [
                    Program.GetTestRunStateRoot runId
                    Program.GetTestRunLogDirectory runId
                ]
                |> List.filter Directory.Exists
                |> List.iter (fun runFolder -> Directory.Delete(runFolder, true))
        }
