namespace Grace.Server.Tests

open Azure.Storage.Blobs.Specialized
open Grace.Actors.Extensions
open Grace.Server
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Constants
open Grace.Shared.Utilities
open Microsoft.Extensions.Configuration.UserSecrets
open NUnit.Framework
open System
open System.IO
open System.Net
open System.Reflection
open System.Text.Json
open System.Threading.Tasks

/// Starts Grace Server with its optional pub-sub provider and Diff container settings missing, unrecognized, or set
/// (Issue #1772). Each test restarts the shared server. Every value is made up.
[<TestFixture>]
[<NonParallelizable>]
type ServerStartupSettings() =
    let provider = EnvironmentVariables.GracePubSubSystem
    let containerName = EnvironmentVariables.DiffContainerName

    /// The start of the line Grace Server prints about pub-sub at every start.
    let summaryStart = "Grace pub-sub: provider "

    /// Requires the shared hosted test state.
    let hostState () =
        HostState
        |> Option.defaultWith (fun () -> invalidOp "The hosted Grace.Server test state is unavailable.")

    /// Finds the newest pub-sub line in the server's console output. Its timestamp tells one start from another.
    let newestSummaryAsync () =
        task {
            let! lines = AspireTestHost.readGraceServerConsoleLinesAsync (hostState ())

            return
                lines
                |> List.tryFindBack (fun line -> line.Contains(summaryStart, StringComparison.Ordinal))
        }

    /// Restarts the server with these settings, checks that it answers, and returns the pub-sub line from this start.
    let restartAsync changes (context: string) =
        task {
            let! before = newestSummaryAsync ()
            do! AspireTestHost.restartGraceServerWithEnvironmentAsync (hostState ()) changes $"Issue #1772 {context}"
            use! health = Client.GetAsync("/healthz")
            Assert.That(health.StatusCode, Is.EqualTo HttpStatusCode.OK)

            // Aspire can deliver console output shortly after the server answers.
            let deadline = DateTime.UtcNow.AddSeconds 15.0
            let! first = newestSummaryAsync ()
            let mutable newest = first

            while newest = before && DateTime.UtcNow < deadline do
                do! Task.Delay 250
                let! next = newestSummaryAsync ()
                newest <- next

            Assert.That(newest, Is.Not.EqualTo before, "This start printed no pub-sub line.")
            let line = newest.Value
            return line.Substring(line.IndexOf(summaryStart, StringComparison.Ordinal)).TrimEnd()
        }

    /// Saves two roots, asks the server for their Diff, and returns which of the named containers hold it.
    let containersHoldingANewDiffAsync (names: string list) =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "StartupDiff"

            /// Publishes a root with one new child, so the two roots differ.
            let saveRootAsync () =
                task {
                    let child = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/child-{Guid.NewGuid():N}/" []
                    let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId RootDirectoryPath [ child ]
                    do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ child; root ]
                    return root.DirectoryVersionId
                }

            let! first = saveRootAsync ()
            let! second = saveRootAsync ()

            let parameters =
                Parameters.Diff.PopulateParameters(
                    OwnerId = ownerId,
                    OrganizationId = organizationId,
                    RepositoryId = repositoryId,
                    DirectoryVersionId1 = first,
                    DirectoryVersionId2 = second,
                    CorrelationId = generateCorrelationId ()
                )

            use! response = Client.PostAsync("/diff/populate", createJsonContent parameters)
            do! BranchServerTestHelpers.assertOk response

            let! repositoryContainer = AspireTestHost.getAzureStorageContainerClientAsync (hostState ()) repositoryId
            let storage = repositoryContainer.GetParentBlobServiceClient()
            let grainId = Orleans.Runtime.GrainId.Parse $"diffactor/{ActorProxy.Diff.GetPrimaryKey first second}"
            let holding = ResizeArray<string>()

            for name in names do
                let! exists = storage.GetBlobContainerClient(name).GetBlobClient(DiffBlobGrainStorage.safeBlobName "Diff" grainId).ExistsAsync()

                if exists.Value then
                    holding.Add name

            return List.ofSeq holding
        }

    /// Restores the settings that other tests expect.
    [<OneTimeTearDown>]
    member _.RestoreSettingsAsync() = AspireTestHost.restartGraceServerWithEnvironmentAsync (hostState ()) [] "Issue #1772 usual settings restored"

    /// A missing or unrecognized provider turns event publishing off, and the server still starts and says so.
    [<TestCase(null)>]
    [<TestCase("not-a-provider")>]
    member _.StartsWithoutAPubSubProvider(value: string) =
        task {
            let! summary = restartAsync [ provider, Option.ofObj value ] "no usable pub-sub provider"
            Assert.That(summary, Is.EqualTo "Grace pub-sub: provider UnknownPubSubProvider.")
        }

    /// The server reads the Diff container name from its user secrets file, and an environment variable overrides it. The
    /// file is in a temporary directory that the server gets as APPDATA, where .NET looks first, so the server never opens
    /// a developer's own file. The configured provider is unchanged.
    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.StoresDiffsInTheConfiguredContainer(alsoInEnvironment: bool) =
        task {
            let fromSecrets = $"secrets-{Guid.NewGuid():N}"
            let fromEnvironment = $"environment-{Guid.NewGuid():N}"
            let appData = Directory.CreateTempSubdirectory("grace-appdata-").FullName

            try
                let id = typeof<Application.Startup>.Assembly.GetCustomAttribute<UserSecretsIdAttribute>().UserSecretsId
                let secretsDirectory = Directory.CreateDirectory(Path.Combine(appData, "Microsoft", "UserSecrets", id)).FullName
                File.WriteAllText(Path.Combine(secretsDirectory, "secrets.json"), JsonSerializer.Serialize(dict [ getConfigKey containerName, fromSecrets ]))

                let! summary =
                    restartAsync
                        [
                            "APPDATA", Some appData
                            containerName, (if alsoInEnvironment then Some fromEnvironment else None)
                        ]
                        "configured Diff container"

                Assert.That(summary, Does.StartWith "Grace pub-sub: provider AzureServiceBus; ")
                let! holding = containersHoldingANewDiffAsync [ fromSecrets; fromEnvironment; "diffs" ]
                let expected = if alsoInEnvironment then fromEnvironment else fromSecrets
                Assert.That(holding, Is.EqualTo [ expected ])
            finally
                Directory.Delete(appData, true)
        }
