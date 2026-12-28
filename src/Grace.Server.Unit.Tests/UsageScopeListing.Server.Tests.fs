namespace Grace.Server.Unit.Tests

open Giraffe
open Grace.Server
open Grace.Server.Tests
open Grace.Server.UsageScopeListing
open Grace.Shared
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Repository
open Grace.Types.Usage
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

// Issue #1367: the ways this listing could mislead an operator, listed before the code was written.
//
//  1. An administrator of an Owner, Organization or Repository, or a SystemOperator, gets a page, or learns from the
//     refusal whether the body was valid.
//  2. It returns some Repositories after a failed read, so an incomplete listing looks complete or empty.
//  3. It stops at the first page, or at a page without Repositories, although more pages remain.
//  4. It leaves out a deleted Repository, or gives the time of the listing as the time of the deletion.
//  5. It still calls a Repository deleted after an undelete.
//  6. It skips a record it can't read, or fails every listing because a permanent deletion left an emptied record.
//  7. It lists another Owner when the operator selected Owners, or lists every Owner when the operator selected none.
//  8. It writes, or asks a grain, whose activation or usage read could write.
//
// The command, `scripts/list-usage-scopes.ps1`, adds these.
//
//  9. It replaces the earlier report when a page fails, is refused, contradicts itself or the page limit is reached.
// 10. It reports a deleted Repository as compared, or gives any Repository a size.
// 11. It succeeds without saying that a selected Owner has no Repositories.

/// Saved Repository records, served to the production query. It stores each record as Cosmos grain storage does. It
/// doesn't run the SQL: it applies the same Owner selection itself. Any write or other query throws.
type StoredRepositories() =
    let records = List<string>()

    /// Every page read, as the position it started from.
    member val Reads = List<int>()
    /// Runs before a page is answered, given its position.
    member val OnRead: int -> unit = ignore with get, set
    /// The saved records, in order.
    member _.Records = records

    /// Saves one Repository's events, with a time for each.
    member _.Store(events: (RepositoryEventType * Instant) list) =
        events
        |> List.map (fun (event, timestamp) -> { Event = event; Metadata = { EventMetadata.New "listing" "unit-test" with Timestamp = timestamp } })
        |> List
        |> ActorTestHarness.toCosmosGrainDocument<List<RepositoryEvent>>
        |> records.Add

    /// Saves the record that a permanent deletion leaves, which is the grain document without its state.
    member _.StoreErased() =
        Unchecked.defaultof<List<RepositoryEvent>>
        |> ActorTestHarness.toCosmosGrainDocument
        |> records.Add

    /// The container that serves these records. The continuation token is the position of the next page.
    member this.Container =
        { new RecordingCosmosContainer(fun _ -> []) with
            override _.GetItemQueryIterator<'T>(query: QueryDefinition, continuationToken: string, options: QueryRequestOptions) : FeedIterator<'T> =
                let parameters =
                    query.GetQueryParameters()
                    |> Seq.map (fun struct (name, value) -> name, value)
                    |> dict

                Assert.That(parameters["@grainType"], Is.EqualTo Grace.Actors.Constants.StateName.Repository)

                let selected =
                    match parameters.TryGetValue "@ownerIds" with
                    | true, owners -> Some(owners :?> string array)
                    | _ -> None

                /// The Owner a record was created for, or None when the record doesn't say.
                let owner (record: string) =
                    try
                        let state = JsonNode.Parse(record)["State"]
                        let first = state[0]
                        let event = first["Event"]
                        let created = event["created"]
                        Some(string created["ownerId"])
                    with
                    | _ -> None

                let matching =
                    records
                    |> Seq.filter (fun record ->
                        match selected, owner record with
                        | Some selected, Some owner -> Array.contains owner selected
                        | _ -> true)
                    |> Seq.toArray

                let start = if isNull continuationToken then 0 else int continuationToken

                { new FeedIterator<'T>() with
                    override _.HasMoreResults = true

                    override _.ReadNextAsync(cancellationToken: CancellationToken) =
                        task {
                            this.Reads.Add start
                            this.OnRead start
                            cancellationToken.ThrowIfCancellationRequested()
                            let next = start + options.MaxItemCount.Value

                            let rows =
                                matching
                                |> Array.skip start
                                |> Array.truncate options.MaxItemCount.Value
                                |> Array.map (fun record ->
                                    // `SELECT c.State` leaves out a State that the record doesn't have.
                                    let row = JsonObject()
                                    let source = JsonNode.Parse(record).AsObject()

                                    if source.ContainsKey "State" then
                                        let state = source["State"]
                                        source.Remove "State" |> ignore
                                        row["State"] <- state

                                    JsonSerializer.Deserialize<'T>(row.ToJsonString(), Constants.JsonSerializerOptions))

                            return new RecordingCosmosFeedResponse<'T>(rows, (if next < matching.Length then string next else null)) :> FeedResponse<'T>
                        }
                }
        }

/// Two Owners with four Repositories in three Organizations. One Repository is deleted, one was deleted and undeleted,
/// and a permanent deletion emptied a fifth record.
module UsageScopeExample =

    let time seconds = Instant.FromUnixTimeSeconds seconds
    let ownerA = Guid.Parse "13670000-0000-4000-8000-00000000000a"
    let ownerB = Guid.Parse "13670000-0000-4000-8000-00000000000b"

    /// Names one Repository by its Owner, Organization and own number.
    let scope ownerId (organization: int) (repository: int) =
        {
            OwnerId = ownerId
            OrganizationId = Guid.Parse $"13670000-0000-4000-8001-{organization:D12}"
            RepositoryId = Guid.Parse $"13670000-0000-4000-8002-{repository:D12}"
        }

    let first = scope ownerA 1 1
    let deleted = scope ownerA 2 2
    let undeleted = scope ownerB 3 3
    let last = scope ownerB 3 4

    /// The event that created a Repository.
    let created (scope: UsageScope) =
        RepositoryEventType.Created("example", scope.RepositoryId, scope.OwnerId, scope.OrganizationId, ObjectStorageProvider.AzureBlobStorage), time 1L

    /// Saves the example in an order where the emptied record is between the two Owners.
    let store () =
        let stored = StoredRepositories()
        stored.Store [ created first ]

        stored.Store [ created deleted
                       RepositoryEventType.LogicalDeleted(false, "earlier"), time 10L
                       RepositoryEventType.Undeleted, time 20L
                       RepositoryEventType.LogicalDeleted(false, "current"), time 30L ]

        stored.StoreErased()

        stored.Store [ created undeleted
                       RepositoryEventType.LogicalDeleted(false, "mistake"), time 10L
                       RepositoryEventType.Undeleted, time 20L ]

        stored.Store [ created last ]
        stored

    /// The whole example as a listing should report it.
    let expected =
        [
            { Scope = first; DeletedAt = None }
            { Scope = deleted; DeletedAt = Some(time 30L) }
            { Scope = undeleted; DeletedAt = None }
            { Scope = last; DeletedAt = None }
        ]

/// Sends requests through Startup's route, permission check and middleware to the production handler and query.
type UsageScopeListingRouteTests() =

    let systemAdmin = Some("SystemAdmin", Scope.System)

    /// Sends one body to the route. No request may ask any grain.
    let send (stored: StoredRepositories) grant (body: string) =
        task {
            let mutable answer = 0, String.Empty

            do!
                AdminRouteRequest.run
                    grant
                    CancellationToken.None
                    ignore
                    (ActorTestHarness.grainFactory (fun grainInterface _ -> failwith $"The listing requested {grainInterface.Name}."))
                    stored.Container
                    (fun context ->
                        task {
                            let! response = AdminRouteRequest.send "/admin/usage/scopes/list" body context
                            answer <- response
                        })

            return answer
        }

    /// Builds a request for one page.
    let request (ownerIds: OwnerId list) (repositoriesPerPage: int) (continuationToken: string option) =
        let body = JsonObject()

        if ownerIds.IsEmpty then
            body["AllOwners"] <- JsonValue.Create true
        else
            body["OwnerIds"] <- JsonArray(
                ownerIds
                |> List.map (fun owner -> JsonValue.Create(string owner) :> JsonNode)
                |> List.toArray
            )

        body["RepositoriesPerPage"] <- JsonValue.Create repositoriesPerPage

        continuationToken
        |> Option.iter (fun token -> body["ContinuationToken"] <- JsonValue.Create token)

        body.ToJsonString()

    /// Reads a page from a successful answer.
    let page (status: int, body: string) =
        Assert.That(status, Is.EqualTo 200, body)
        JsonSerializer.Deserialize<UsageScopePage>(body, Constants.JsonSerializerOptions)

    /// Drops the time of an error, which differs between two equal refusals.
    let withoutTime (body: string) = Text.RegularExpressions.Regex.Replace(body, "\"EventTime\": \"[^\"]+\"", String.Empty)

    /// Only a SystemAdmin gets a page. An administrator of the listed Owner, Organization or Repository gets the same
    /// refusal for a valid and a malformed body, with no ID in it, and nothing is read.
    [<TestCase("SystemAdmin", 200)>]
    [<TestCase("SystemOperator", 403)>]
    [<TestCase("OwnerAdmin", 403)>]
    [<TestCase("OrganizationAdmin", 403)>]
    [<TestCase("RepositoryAdmin", 403)>]
    [<TestCase("unavailable", 503)>]
    [<TestCase("", 401)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.OnlyASystemAdminGetsAPage(role: string, expectedStatus: int) =
        task {
            let stored = UsageScopeExample.store ()
            let scope = UsageScopeExample.first

            let grant =
                match role with
                | "" -> None
                | "OwnerAdmin" -> Some(role, Scope.Owner scope.OwnerId)
                | "OrganizationAdmin" -> Some(role, Scope.Organization(scope.OwnerId, scope.OrganizationId))
                | "RepositoryAdmin" -> Some(role, Scope.Repository(scope.OwnerId, scope.OrganizationId, scope.RepositoryId))
                | _ -> Some(role, Scope.System)

            let! status, body = send stored grant (request [ scope.OwnerId ] 10 None)
            Assert.That(status, Is.EqualTo expectedStatus, body)

            if expectedStatus = 200 then
                Assert.That(stored.Reads, Is.EqualTo<int list>([ 0 ]))
            else
                let! malformedStatus, malformedBody = send stored grant "{"
                Assert.That(malformedStatus, Is.EqualTo expectedStatus)
                Assert.That(withoutTime malformedBody, Is.EqualTo(withoutTime body))
                Assert.That(body, Does.Not.Contain "13670000")
                Assert.That(body, Does.Not.Contain "private detail")
                Assert.That(stored.Reads, Is.Empty)
        }

    /// Following the tokens lists every Repository of both Owners once, whatever the page size. With one record per page,
    /// the emptied record gives a page without Repositories in the middle of the listing.
    [<TestCase(1, 5)>]
    [<TestCase(2, 3)>]
    [<TestCase(5, 1)>]
    [<TestCase(1000, 1)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.PagesListEveryRepositoryOfEveryOwner(repositoriesPerPage: int, expectedPages: int) =
        task {
            let stored = UsageScopeExample.store ()
            let before = stored.Records.ToArray()
            let pages = List<UsageScopePage>()
            let mutable token = None
            let mutable more = true

            while more do
                let! answer = send stored systemAdmin (request [] repositoriesPerPage token)
                let page = page answer
                pages.Add page
                token <- page.ContinuationToken
                more <- token.IsSome && pages.Count < 10

            Assert.That(pages.Count, Is.EqualTo expectedPages)
            Assert.That(stored.Reads.Count, Is.EqualTo expectedPages, "Each request reads one page.")

            Assert.That(
                pages
                |> Seq.collect (fun page -> page.Repositories)
                |> Seq.toList,
                Is.EqualTo<UsageScopeListItem list> UsageScopeExample.expected
            )

            Assert.That(
                pages
                |> Seq.sumBy (fun page -> page.ErasedRepositories),
                Is.EqualTo 1
            )

            Assert.That(stored.Records, Is.EqualTo<string array> before)
        }

    /// Selecting one Owner leaves the other out. The emptied record can't say whose it was, so it is still counted.
    [<Test>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.SelectedOwnersLimitTheListing() =
        task {
            let stored = UsageScopeExample.store ()
            let! answer = send stored systemAdmin (request [ UsageScopeExample.ownerB ] 10 None)
            let page = page answer

            Assert.That(
                page.Repositories
                |> Array.map (fun item -> item.Scope),
                Is.EqualTo [| UsageScopeExample.undeleted
                              UsageScopeExample.last |]
            )

            Assert.That(page.ErasedRepositories, Is.EqualTo 1)
        }

    /// A failed read answers with an error and no Repositories. The same request works once the read does.
    [<TestCase("timeout", 503)>]
    [<TestCase("throttled", 503)>]
    [<TestCase("token refused", 400)>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AFailedPageListsNothing(failure: string, expectedStatus: int) =
        task {
            let stored = UsageScopeExample.store ()
            let! answer = send stored systemAdmin (request [] 2 None)
            let first = page answer
            let second = request [] 2 first.ContinuationToken

            stored.OnRead <-
                fun _ ->
                    match failure with
                    | "timeout" -> raise (TimeoutException "private detail")
                    | "throttled" -> raise (CosmosException("private detail", HttpStatusCode.TooManyRequests, 0, "", 0.0))
                    | _ -> raise (CosmosException("private detail", HttpStatusCode.BadRequest, 0, "", 0.0))

            let! status, body = send stored systemAdmin second
            Assert.That(status, Is.EqualTo expectedStatus, body)
            Assert.That(body, Does.Not.Contain "Repositories\"")
            Assert.That(body, Does.Not.Contain "13670000")
            Assert.That(body, Does.Not.Contain "private detail")

            stored.OnRead <- ignore
            let! retried = send stored systemAdmin second
            Assert.That((page retried).Repositories.Length, Is.EqualTo 1)
        }

    /// One record that can't be read fails its page, for every Owner selection, because the record might be a selected
    /// Owner's. The records around it aren't listed as if they were the whole page.
    [<TestCase("state is null")>]
    [<TestCase("no events")>]
    [<TestCase("a null event")>]
    [<TestCase("an unknown event")>]
    [<TestCase("doesn't start with Created")>]
    [<TestCase("created twice")>]
    [<TestCase("no Owner")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUnreadableRecordFailsThePage(damage: string) =
        task {
            let stored = UsageScopeExample.store ()
            let scope = UsageScopeExample.scope UsageScopeExample.ownerA 1 9
            let created = UsageScopeExample.created scope

            /// Saves a record whose State is this JSON.
            let storeState (state: string) = stored.Records.Add $"""{{"State":{state}}}"""

            match damage with
            | "state is null" -> storeState "null"
            | "no events" -> storeState "[]"
            | "a null event" -> storeState "[null]"
            | "an unknown event" -> storeState """[{"Event":{"unheard":{}},"Metadata":{}}]"""
            | "doesn't start with Created" ->
                stored.Store [ RepositoryEventType.Initialized, UsageScopeExample.time 1L
                               created ]
            | "created twice" -> stored.Store [ created; created ]
            | _ -> stored.Store [ UsageScopeExample.created { scope with OwnerId = Guid.Empty } ]

            // The fake serves a record by its Owner, so select the Owner that these records name, if they name one.
            let owners =
                match damage with
                | "no Owner" -> []
                | _ -> [ UsageScopeExample.ownerA ]

            let! status, body = send stored systemAdmin (request owners 10 None)
            Assert.That(status, Is.EqualTo 500, body)
            Assert.That(body, Does.Not.Contain "13670000")
        }

    /// An unusable request is refused with a reason and reads nothing.
    [<TestCase("{", "valid JSON")>]
    [<TestCase("null", "request body")>]
    [<TestCase("""{"RepositoriesPerPage":10}""", "AllOwners")>]
    [<TestCase("""{"OwnerIds":[],"RepositoriesPerPage":10}""", "AllOwners")>]
    [<TestCase("""{"OwnerIds":["13670000-0000-4000-8000-00000000000a"],"AllOwners":true,"RepositoriesPerPage":10}""", "AllOwners")>]
    [<TestCase("""{"OwnerIds":["example"],"RepositoriesPerPage":10}""", "OwnerIds")>]
    [<TestCase("""{"OwnerIds":["00000000-0000-0000-0000-000000000000"],"RepositoriesPerPage":10}""", "OwnerIds")>]
    [<TestCase("""{"AllOwners":true}""", "RepositoriesPerPage")>]
    [<TestCase("""{"AllOwners":true,"RepositoriesPerPage":1001}""", "RepositoriesPerPage")>]
    [<Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.AnUnusableRequestReadsNothing(body: string, named: string) =
        task {
            let stored = UsageScopeExample.store ()
            let! status, response = send stored systemAdmin body
            Assert.That(status, Is.EqualTo 400, response)
            Assert.That(response, Does.Contain named)
            Assert.That(stored.Reads, Is.Empty)
        }

/// Runs `scripts/list-usage-scopes.ps1` as its own process against a loopback server that answers with the route's own
/// handler over the example's saved records.
[<Parallelizable(ParallelScope.All)>]
type UsageScopeListingCommandTests() =

    /// The command saves a report only after it has read every page. Every other ending keeps the earlier report. An Owner
    /// without Repositories is named and gives exit code 2.
    [<TestCase("every Owner", 0)>]
    [<TestCase("both Owners", 0)>]
    [<TestCase("an Owner without Repositories", 2)>]
    [<TestCase("no records", 2)>]
    [<TestCase("page limit", 4)>]
    [<TestCase("failed page", 4)>]
    [<TestCase("refused", 4)>]
    [<TestCase("repeated Repository", 4)>]
    [<TestCase("unselected Owner", 4)>]
    [<TestCase("page without Repositories", 4)>]
    [<TestCase("page without DeletedAt", 4)>]
    member _.TheCommandSavesOnlyAWholeListing(scenario: string, expectedExit: int) =
        task {
            let token = "listing-operator-token"
            let earlierReport = "earlier report"
            let requests = List<string>()
            let missingOwner = Guid.Parse "13670000-0000-4000-8000-00000000000c"

            let stored =
                if scenario = "no records" then
                    StoredRepositories()
                else
                    UsageScopeExample.store ()

            if scenario = "failed page" then
                stored.OnRead <- fun start -> if start > 0 then raise (TimeoutException "private detail")

            let handler = handleWith Utilities.getCurrentInstant (fun () -> stored.Container)

            /// Damages a page the way a scenario needs.
            let damage (page: JsonObject) =
                let repositories = page[ "Repositories" ].AsArray()

                match scenario with
                | "repeated Repository" -> repositories[1] <- repositories[ 0 ].DeepClone()
                | "unselected Owner" ->
                    let scope = repositories[0]["Scope"]
                    scope["OwnerId"] <- JsonValue.Create(string missingOwner)
                | "page without Repositories" -> page.Remove "Repositories" |> ignore
                | "page without DeletedAt" ->
                    repositories[ 0 ].AsObject().Remove "DeletedAt"
                    |> ignore
                | _ -> ()

            let respond (context: HttpContext) : Task =
                task {
                    requests.Add $"{context.Request.Method} {context.Request.Path} {context.Request.Headers.Authorization}"

                    if scenario = "refused" then
                        context.Response.StatusCode <- 403
                    else
                        let network = context.Response.Body
                        use buffer = new MemoryStream()
                        context.Response.Body <- buffer
                        let! _ = handler (Some >> Task.FromResult) context
                        context.Response.Body <- network
                        let mutable sent = buffer.ToArray()

                        if context.Response.StatusCode = 200 then
                            let page = JsonNode.Parse(sent).AsObject()
                            if stored.Reads.Count = 1 then damage page
                            sent <- Text.Encoding.UTF8.GetBytes(page.ToJsonString())
                            context.Response.ContentLength <- Nullable()

                        do! network.WriteAsync(ReadOnlyMemory sent)
                }

            let builder = WebApplication.CreateSlimBuilder()
            builder.Logging.ClearProviders() |> ignore

            builder
                .Services
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
            |> ignore

            use app = builder.Build()
            app.Urls.Add "http://127.0.0.1:0"
            app.Run(RequestDelegate respond)
            do! app.StartAsync()

            let root = Path.Combine(Path.GetTempPath(), $"grace-usage-scopes-{Guid.NewGuid():N}")
            Directory.CreateDirectory root |> ignore

            try
                let outputPath = Path.Combine(root, "report.json")
                File.WriteAllText(outputPath, earlierReport)
                let script = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "scripts", "list-usage-scopes.ps1"))

                let selection =
                    match scenario with
                    | "both Owners"
                    | "unselected Owner" -> $"-OwnerId {UsageScopeExample.ownerA}, {UsageScopeExample.ownerB}"
                    | "an Owner without Repositories" -> $"-OwnerId {UsageScopeExample.ownerA}, {missingOwner}"
                    | _ -> "-AllOwners"

                let maximumPages = if scenario = "page limit" then 2 else 3

                let start =
                    Diagnostics.ProcessStartInfo(
                        "pwsh",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                start.Environment[ "GRACE_SERVER_URI" ] <- Seq.head app.Urls
                start.Environment[ "GRACE_TOKEN" ] <- token

                [
                    "-NoProfile"
                    "-NonInteractive"
                    "-Command"
                    $"& '{script}' {selection} -RepositoriesPerPage 2 -MaximumPages {maximumPages} -OutputPath '{outputPath}'; exit $LASTEXITCODE"
                ]
                |> List.iter start.ArgumentList.Add

                use operator = Diagnostics.Process.Start start
                let output = operator.StandardOutput.ReadToEndAsync()
                let error = operator.StandardError.ReadToEndAsync()

                try
                    do!
                        operator
                            .WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds 60.0)
                finally
                    if not operator.HasExited then operator.Kill true

                let! output = output
                let! error = error
                TestContext.Out.WriteLine $"exit {operator.ExitCode}\n{output}{error}"
                Assert.That(operator.ExitCode, Is.EqualTo expectedExit, $"{output}{error}")
                Assert.That(requests, Has.All.EqualTo $"POST /admin/usage/scopes/list Bearer {token}")
                Assert.That(requests, Is.Not.Empty)
                Assert.That(Directory.GetFiles root, Is.EqualTo [| outputPath |], "Only the report may remain.")
                Assert.That($"{output}{error}", Does.Not.Contain token)
                Assert.That($"{output}{error}", Does.Not.Contain "private detail")

                if expectedExit = 4 then
                    Assert.That(File.ReadAllText outputPath, Is.EqualTo earlierReport)
                    Assert.That(error, Is.Not.Empty)

                    Assert.That(
                        error,
                        Does.Contain(
                            match scenario with
                            | "page limit" -> "2 pages"
                            | "failed page" -> "page 2"
                            | "refused" -> "HTTP 403"
                            | "repeated Repository" -> "twice"
                            | "unselected Owner" -> "wasn't selected"
                            | "page without Repositories" -> "has no Repositories"
                            | _ -> "has no DeletedAt"
                        )
                    )
                else
                    let text = File.ReadAllText outputPath
                    TestContext.Out.WriteLine text
                    let report = JsonNode.Parse(text)

                    /// Describes one listed Repository by its number, deletion time and comparison.
                    let rows =
                        report[ "Repositories" ].AsArray()
                        |> Seq.map (fun row ->
                            Assert.That(string row["Reason"], Is.Not.Empty)
                            let deletedAt = if isNull row["DeletedAt"] then "live" else string row["DeletedAt"]
                            let scope = JsonSerializer.Deserialize<UsageScope>(row[ "Scope" ].ToJsonString(), Constants.JsonSerializerOptions)
                            scope, deletedAt, string row["Comparison"])
                        |> Seq.toList

                    let expected =
                        UsageScopeExample.expected
                        |> List.filter (fun item ->
                            scenario <> "no records"
                            && (scenario <> "an Owner without Repositories"
                                || item.Scope.OwnerId = UsageScopeExample.ownerA))
                        |> List.map (fun item ->
                            item.Scope,
                            (match item.DeletedAt with
                             | Some deletedAt -> NodaTime.Text.InstantPattern.ExtendedIso.Format deletedAt
                             | None -> "live"),
                            "notCompared")

                    Assert.That(rows, Is.EqualTo<(UsageScope * string * string) list> expected)
                    Assert.That(text, Does.Not.Contain "Bytes", "This listing measures nothing, so it must not show a size.")

                    let missing =
                        report[ "OwnersWithoutRepositories" ].AsArray()
                        |> Seq.map string
                        |> Seq.toList

                    if scenario = "an Owner without Repositories" then
                        Assert.That(missing, Is.EqualTo<string list>([ string missingOwner ]))
                        Assert.That(output, Does.Contain(string missingOwner))
                    else
                        Assert.That(missing, Is.Empty)

                    if scenario = "no records" then
                        Assert.That(output, Does.Contain "found no Repositories")
            finally
                Directory.Delete(root, true)
        }
