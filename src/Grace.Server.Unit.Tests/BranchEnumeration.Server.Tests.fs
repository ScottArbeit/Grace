namespace Grace.Server.Unit.Tests

open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Tests
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Repository
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open System
open System.IO
open System.Text
open System.Threading.Tasks

/// Runs both handlers against scripted Cosmos pages. Page zero means a successful empty query.
[<NonParallelizable>]
type BranchEnumerationTests() =
    /// A successful query can have empty intermediate pages and no matching rows.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CompleteEmptyQueries() =
        ActorTestHarness.withActorContext null (fun () ->
            task {
                let owner, organization, repository = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
                let provider, previous = Grace.Actors.Context.actorStateStorageProvider, Grace.Actors.Context.cosmosContainer
                let container = RecordingCosmosContainer(fun _ -> [ Ok [||]; Ok [||] ])

                try
                    Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                    Grace.Actors.Context.setCosmosContainer container
                    let! organizations = Grace.Actors.Services.getOrganizations owner Int32.MaxValue false
                    let! repositories = Grace.Actors.Services.getRepositories owner organization Int32.MaxValue false
                    let! workItem = Grace.Actors.Services.getWorkItemIdByNumber repository 1677L "empty-number"
                    Assert.That(organizations, Is.Empty)
                    Assert.That(repositories, Is.Empty)
                    Assert.That(workItem.IsNone, Is.True)

                    for sha, blake in [ "abcdef12", ""; "", "abcdef12"; "abcdef12", "12345678" ] do
                        let! resolution = Grace.Actors.Services.getRootDirectoryVersionResolutionByHashQuery repository sha blake "empty-root"

                        Assert.That(
                            resolution,
                            Is.EqualTo(Grace.Actors.Services.NoMatches: Grace.Actors.Services.VersionHashPrefixResolution<DirectoryVersion>)
                        )

                    Assert.That(container.Received.Count, Is.EqualTo 6)
                    Assert.That(container.PagesRead, Is.EqualTo 12)
                    let id = Guid.NewGuid()
                    let lookup = RecordingCosmosContainer(fun _ -> [ Ok [||]; Ok [| box (Grace.Actors.Services.ActorIdValue(id = string id)) |] ])
                    Grace.Actors.Context.setCosmosContainer lookup
                    let! found = Grace.Actors.Services.getWorkItemIdByNumber repository 1677L "second-page-number"
                    Assert.That(found, Is.EqualTo(Some id))
                    Assert.That(lookup.PagesRead, Is.EqualTo 2)
                finally
                    Grace.Actors.Context.setActorStateStorageProvider provider
                    Grace.Actors.Context.setCosmosContainer previous
            })

    /// Only a complete query may supply Branches or reach ChangeCatalog.
    [<TestCase(true, 1)>]
    [<TestCase(true, 2)>]
    [<TestCase(true, 0)>]
    [<TestCase(false, 1)>]
    [<TestCase(false, 2)>]
    [<TestCase(false, 0)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.BranchQueryCompleteness(add: bool, failedPage: int) =
        task {
            let failure = Error(TimeoutException("scripted page failure") :> exn)

            let pages =
                match failedPage with
                | 0 -> [ Ok [||] ]
                | 1 -> [ failure ]
                | _ ->
                    [
                        Ok [| box (Grace.Actors.Services.BranchIdValue(branchId = Guid.NewGuid())) |]
                        failure
                    ]

            let container = RecordingCosmosContainer(fun _ -> pages)
            let repository = { RepositoryDto.Default with OwnerId = Guid.NewGuid(); OrganizationId = Guid.NewGuid(); RepositoryId = Guid.NewGuid() }
            let mutable catalogChecks = []
            let mutable unexpected = []

            let factory =
                ActorTestHarness.grainFactory (fun kind _ ->
                    if kind = typeof<IRepositoryActor> then
                        ActorTestHarness.dispatchProxy<IRepositoryActor>(fun methodInfo _ ->
                            if methodInfo.Name <> "Get" then
                                failwith methodInfo.Name

                            box (Task.FromResult repository))
                        |> box
                    elif kind = typeof<IRepositoryLibraryActor> then
                        ActorTestHarness.dispatchProxy<IRepositoryLibraryActor>(fun methodInfo args ->
                            if methodInfo.Name <> "ChangeCatalog" then
                                failwith methodInfo.Name

                            catalogChecks <- (unbox<bool> args[7]) :: catalogChecks
                            box (Task.FromResult<Result<Grace.Types.Library.LibraryCatalogChangeResultDto, string>>(Error "catalog reached")))
                        |> box
                    else
                        unexpected <- kind.Name :: unexpected
                        failwith kind.Name)

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let logger = ApplicationContext.loggerFactory
                        let provider = Grace.Actors.Context.actorStateStorageProvider
                        let previous = Grace.Actors.Context.cosmosContainer

                        try
                            ApplicationContext.loggerFactory <- NullLoggerFactory.Instance
                            Grace.Actors.Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                            Grace.Actors.Context.setCosmosContainer container
                            let context = EntityNotFoundAnswers.createContext []

                            context.Items[nameof GraceIds] <-
                                { GraceIds.Default with
                                    OwnerId = repository.OwnerId
                                    OrganizationId = repository.OrganizationId
                                    RepositoryId = repository.RepositoryId
                                    RepositoryIdString = string repository.RepositoryId
                                }

                            let body =
                                if add then
                                    """{"LibraryPath":"Notes","OperationId":"3f6d4ee0-7552-4607-abe6-000000001677"}"""
                                else
                                    """{"MaxCount":10}"""

                            context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
                            let! answer = EntityNotFoundAnswers.run (if add then Library.AddLibrary else Repository.GetBranches) context
                            Assert.That(container.PagesRead, Is.EqualTo(max 1 failedPage))
                            Assert.That(unexpected, Is.Empty)

                            if failedPage > 0 then
                                Assert.That(catalogChecks, Is.Empty)
                                Assert.That(answer.Status, Is.EqualTo 503, answer.Body)
                                Assert.That(answer.Body, Does.Contain("try again").IgnoreCase)
                            elif add then
                                Assert.That(catalogChecks, Is.EqualTo [ true ])
                                Assert.That(answer.Body, Does.Contain "catalog reached")
                            else
                                Assert.That(answer.Status, Is.EqualTo 200, answer.Body)
                                use json = System.Text.Json.JsonDocument.Parse answer.Body
                                Assert.That(json.RootElement.GetProperty("ReturnValue").GetArrayLength(), Is.Zero)
                        finally
                            Grace.Actors.Context.setActorStateStorageProvider provider
                            Grace.Actors.Context.setCosmosContainer previous
                            ApplicationContext.loggerFactory <- logger
                    })
        }
