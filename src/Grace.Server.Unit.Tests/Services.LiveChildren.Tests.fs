namespace Grace.Server.Unit.Tests

open Grace.Actors
open Grace.Server.Tests
open Grace.Types
open Grace.Types.Common
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Collections.Generic
open System.Text.Json
open System.Text.RegularExpressions

/// Runs one list query against a synthetic child in the requested parent.
module private ChildList =
    /// Evaluate just the two event counts in the submitted SQL against one child's stored JSON.
    let included (query: QueryDefinition) (state: JsonElement) =
        let conditions = Regex.Matches(query.QueryText, @"WHERE\s+(?:IS_DEFINED\(e\.Event\.(\w+)\)|e\.Event\s*=\s*'(\w+)')")

        let count (condition: Match) =
            state.EnumerateArray()
            |> Seq.filter (fun entry ->
                let event = entry.GetProperty("Event")

                if condition.Groups[1].Success then
                    event.ValueKind = JsonValueKind.Object
                    && fst (event.TryGetProperty(condition.Groups[1].Value))
                else
                    event.ValueKind = JsonValueKind.String
                    && event.GetString() = condition.Groups[2].Value)
            |> Seq.length

        match conditions.Count with
        | 0 when not (query.QueryText.Contains("COUNT(")) -> true
        | 2 when query.QueryText.Contains("<=") -> count conditions[0] <= count conditions[1]
        | _ -> failwith $"Unexpected event filter in {query.QueryText}"

    /// Store a prefix of the history in the Orleans Cosmos envelope and let the real list reader fold the selected row.
    let check<'Event, 'Row, 'Dto>
        (history: 'Event array)
        length
        includeDeleted
        (read: bool -> System.Threading.Tasks.Task<'Dto array>)
        (identify: 'Dto -> Guid * bool)
        (expectedId: Guid)
        =
        ActorTestHarness.withActorContext null (fun () ->
            task {
                let document = ActorTestHarness.toCosmosGrainDocument (List<'Event>(history[.. length - 1]))
                use stored = JsonDocument.Parse(document)
                let state = stored.RootElement.GetProperty("State")

                if length = 3 then
                    let deleted = state[ 1 ].GetProperty("Event")
                    let restored = state[ 2 ].GetProperty("Event")
                    TestContext.Out.WriteLine($"{typeof<'Event>.Name} stored {deleted.GetRawText()} and {restored.GetRawText()}")

                let container =
                    RecordingCosmosContainer (fun query ->
                        let rows =
                            if included query state then
                                [|
                                    box (JsonSerializer.Deserialize<'Row>(document, Grace.Shared.Constants.JsonSerializerOptions))
                                |]
                            else
                                [||]

                        [ Ok rows ])

                let previousProvider, previousContainer = Context.actorStateStorageProvider, Context.cosmosContainer

                try
                    Context.setCosmosContainer container
                    Context.setActorStateStorageProvider ActorStateStorageProvider.AzureCosmosDb
                    let! children = read includeDeleted
                    let live = length = 1 || length = 3 || length = 5
                    let expected = if live || includeDeleted then [| expectedId, live |] else [||]
                    Assert.That(container.Received.Count, Is.EqualTo(1))
                    Assert.That(container.PagesRead, Is.EqualTo(1))
                    Assert.That(children |> Array.map identify, Is.EqualTo(expected))
                finally
                    Context.setActorStateStorageProvider previousProvider
                    Context.setCosmosContainer previousContainer
            })

/// Checks the list queries that Owner and Organization also use to detect live children before deletion.
[<NonParallelizable>]
type LiveChildrenTests() =
    let ownerId, organizationId, repositoryId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

    /// An undeleted Organization makes its Owner nonempty again after either cycle.
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    [<TestCase(1, false); TestCase(2, false); TestCase(3, false); TestCase(4, false); TestCase(5, false); TestCase(4, true)>]
    member _.Organizations(length: int, includeDeleted: bool) =
        let event kind : Organization.OrganizationEvent = { Event = kind; Metadata = EventMetadata.New "organization-list" "test" }
        let deleted = event (Organization.LogicalDeleted(false, "test"))
        let restored = event Organization.Undeleted
        let created = event (Organization.Created(organizationId, "org", ownerId))

        ChildList.check<_, Services.OrganizationEventValue, Organization.OrganizationDto>
            [|
                created
                deleted
                restored
                deleted
                restored
            |]
            length
            includeDeleted
            (Services.getOrganizations ownerId Int32.MaxValue)
            (fun child -> child.OrganizationId, child.DeletedAt.IsNone)
            organizationId

    /// An undeleted Repository makes its Organization nonempty again after either cycle.
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    [<TestCase(1, false); TestCase(2, false); TestCase(3, false); TestCase(4, false); TestCase(5, false); TestCase(4, true)>]
    member _.Repositories(length: int, includeDeleted: bool) =
        let event kind : Repository.RepositoryEvent = { Event = kind; Metadata = EventMetadata.New "repository-list" "test" }
        let deleted = event (Repository.LogicalDeleted(false, "test"))
        let restored = event Repository.Undeleted
        let created = event (Repository.Created("repo", repositoryId, ownerId, organizationId, ObjectStorageProvider.AzureBlobStorage))

        ChildList.check<_, Services.RepositoryEventValue, Repository.RepositoryDto>
            [|
                created
                deleted
                restored
                deleted
                restored
            |]
            length
            includeDeleted
            (Services.getRepositories ownerId organizationId Int32.MaxValue)
            (fun child -> child.RepositoryId, child.DeletedAt.IsNone)
            repositoryId
