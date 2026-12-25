namespace Grace.Server

open Giraffe
open Grace.Actors
open Grace.Server.ApplicationContext
open Grace.Server.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Repository
open Grace.Types.Usage
open Microsoft.AspNetCore.Http
open Microsoft.Azure.Cosmos
open Microsoft.Extensions.Logging
open NodaTime
open System
open System.IO
open System.Net
open System.Text.Json
open System.Threading

/// Lists the Repositories that Grace has a saved record for, one page at a time, across the Owners an operator selects.
/// The public list routes can't do this. They need one Owner and Organization, they leave out deleted Repositories, and
/// they answer with whatever they had when a Cosmos read fails. This only reads, and it answers with a whole page or none.
module UsageScopeListing =

    /// The most Repository records one page can ask Cosmos for.
    let MaximumRepositoriesPerPage = 1000

    /// The operator's request. Select Owners with exactly one of `OwnerIds` and `AllOwners`. `ContinuationToken` continues
    /// the listing whose page returned it, and the selection must stay the same.
    [<AllowNullLiteral>]
    type ListUsageScopesParameters() =
        member val OwnerIds: string array = null with get, set
        member val AllOwners = false with get, set
        member val RepositoriesPerPage = 0 with get, set
        member val ContinuationToken: string = null with get, set

    /// One Repository. `DeletedAt` is when its current logical deletion was saved, or null while it isn't deleted.
    type UsageScopeListItem = { Scope: UsageScope; DeletedAt: Instant option }

    /// One page. A page can have no Repositories and still have a `ContinuationToken`, so only a null token ends the
    /// listing. Pages are separate reads, so together they aren't one snapshot. `ErasedRepositories` counts the records on
    /// this page that a permanent deletion emptied. Those no longer say which Owner or Repository they belonged to, so
    /// every selection counts them.
    type UsageScopePage =
        {
            SchemaVersion: string
            ReadAt: Instant
            Repositories: UsageScopeListItem array
            ErasedRepositories: int
            ContinuationToken: string option
        }

    /// Checks the whole request before anything is read. Returns the selected Owners, or None for every Owner.
    let private validateParameters (parameters: ListUsageScopesParameters) =
        if isNull parameters then
            Error "A listing request body is required."
        else
            let ownerIds =
                (if isNull parameters.OwnerIds then Array.empty else parameters.OwnerIds)
                |> Array.map (fun ownerId ->
                    match Guid.TryParse ownerId with
                    | true, parsed when parsed <> Guid.Empty -> Some parsed
                    | _ -> None)

            if (ownerIds.Length > 0) = parameters.AllOwners then
                Error "Send either OwnerIds or AllOwners set to true, not both."
            elif ownerIds |> Array.exists Option.isNone then
                Error "OwnerIds must be non-empty GUIDs."
            elif parameters.RepositoriesPerPage < 1
                 || parameters.RepositoriesPerPage > MaximumRepositoriesPerPage then
                Error $"RepositoriesPerPage must be from 1 to {MaximumRepositoriesPerPage}."
            elif parameters.AllOwners then
                Ok None
            else
                Ok(Some(Array.choose id ownerIds))

    /// Reads one Repository from its saved events, or None from a record that a permanent deletion emptied. Grain storage
    /// clears a record by saving it without a State, so only that means erased. Any other record that doesn't give a
    /// Repository's IDs throws. The deletion time comes from the event, because RepositoryDto sets `DeletedAt` to the
    /// time it is rebuilt.
    let private readRecord (record: JsonElement) =
        match record.TryGetProperty "State" with
        | false, _ -> None
        | true, state ->
            let events =
                try
                    state.Deserialize<RepositoryEvent array>(Constants.JsonSerializerOptions)
                with
                | :? JsonException as ex -> raise (InvalidDataException("A Repository record has an event that can't be read.", ex))

            if isNull events
               || events |> Array.exists (box >> isNull) then
                raise (InvalidDataException "A Repository record has no readable events.")

            let created =
                events
                |> Array.choose (fun repositoryEvent ->
                    match repositoryEvent.Event with
                    | RepositoryEventType.Created (_, repositoryId, ownerId, organizationId, _) ->
                        Some { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repositoryId }
                    | _ -> None)

            match Array.tryHead events, created with
            | Some { Event = RepositoryEventType.Created _ }, [| scope |] when
                scope.OwnerId <> Guid.Empty
                && scope.OrganizationId <> Guid.Empty
                && scope.RepositoryId <> Guid.Empty
                ->
                let deletedAt =
                    events
                    |> Array.fold
                        (fun deletedAt repositoryEvent ->
                            match repositoryEvent.Event with
                            | RepositoryEventType.LogicalDeleted _ -> Some repositoryEvent.Metadata.Timestamp
                            | RepositoryEventType.Undeleted -> None
                            | _ -> deletedAt)
                        None

                Some { Scope = scope; DeletedAt = deletedAt }
            | _ -> raise (InvalidDataException "A Repository record must start with its only Created event and have all three IDs.")

    /// Reads one page of Repository records from Cosmos. A record that doesn't say who its Owner is matches every
    /// selection, so an erased record is counted and an unreadable one fails the page instead of being left out.
    let private readPage
        (container: Container)
        (ownerIds: OwnerId array option)
        (repositoriesPerPage: int)
        (continuationToken: string)
        (cancellationToken: CancellationToken)
        =
        task {
            let select = "SELECT c.State FROM c WHERE c.PartitionKey2 = @grainType"
            let owner = "c.State[0].Event.created.ownerId"

            let query =
                match ownerIds with
                | None -> QueryDefinition select
                | Some ownerIds ->
                    QueryDefinition($"{select} AND (NOT IS_DEFINED({owner}) OR ARRAY_CONTAINS(@ownerIds, {owner}))")
                        .WithParameter("@ownerIds", ownerIds |> Array.map string)

            use iterator =
                container.GetItemQueryIterator<JsonElement>(
                    query.WithParameter("@grainType", Constants.StateName.Repository),
                    continuationToken,
                    QueryRequestOptions(MaxItemCount = Nullable repositoriesPerPage)
                )

            let! page = iterator.ReadNextAsync cancellationToken
            let records = page |> Seq.map readRecord |> Seq.toArray

            return
                Array.choose id records,
                records
                |> Array.filter Option.isNone
                |> Array.length,
                (if String.IsNullOrWhiteSpace page.ContinuationToken then
                     None
                 else
                     Some page.ContinuationToken)
        }

    /// Validates one request, reads one page and answers with it. A failed read or an unreadable record answers with an
    /// error and no Repositories, so a caller can't mistake part of a page for all of it. The log has the cause.
    let internal handleWith (now: unit -> Instant) (getContainer: unit -> Container) : HttpHandler =
        fun next context ->
            task {
                let correlationId = getCorrelationId context
                let error message = GraceError.Create message correlationId

                let mutable requestedToken: string = null

                /// Logs why a page failed, because the answer doesn't say.
                let logFailure (ex: exn) =
                    context
                        .GetLogger("UsageScopeListing.Server")
                        .LogWarning(
                            "{CurrentInstant}: Node: {HostName}; CorrelationId: {correlationId}; A page of the usage scope listing failed. Error: {Error}",
                            getCurrentInstantExtended (),
                            getMachineName,
                            correlationId,
                            ex.Message
                        )

                try
                    let! request =
                        task {
                            try
                                let! parameters = context.BindJsonAsync<ListUsageScopesParameters>()

                                return
                                    validateParameters parameters
                                    |> Result.map (fun ownerIds -> ownerIds, parameters)
                            with
                            | :? JsonException -> return Error "The listing request body must be valid JSON."
                        }

                    match request with
                    | Error message -> return! RequestErrors.BAD_REQUEST (error message) next context
                    | Ok (ownerIds, parameters) ->
                        requestedToken <- parameters.ContinuationToken
                        let readAt = now ()

                        let! repositories, erased, continuationToken =
                            readPage (getContainer ()) ownerIds parameters.RepositoriesPerPage parameters.ContinuationToken context.RequestAborted

                        return!
                            context.WriteJsonAsync
                                {
                                    SchemaVersion = "grace.usage-scope-page.v1"
                                    ReadAt = readAt
                                    Repositories = repositories
                                    ErasedRepositories = erased
                                    ContinuationToken = continuationToken
                                }
                with
                | :? InvalidDataException as ex ->
                    logFailure ex
                    return! ServerErrors.INTERNAL_ERROR (error "A saved Repository record can't be read, so this page lists nothing.") next context
                | :? CosmosException as ex when
                    ex.StatusCode = HttpStatusCode.BadRequest
                    && not (String.IsNullOrEmpty requestedToken)
                    ->
                    logFailure ex

                    return!
                        RequestErrors.BAD_REQUEST
                            (error
                                "Cosmos DB refused the ContinuationToken. Send the same Owners as the page that returned the ContinuationToken, or start again.")
                            next
                            context
                | ex ->
                    logFailure ex
                    return! ServerErrors.SERVICE_UNAVAILABLE (error "The Repositories could not be read, so this page lists nothing. Retry it.") next context
            }

    /// Handles `POST /admin/usage/scopes/list`. Register it only behind the SystemAdmin guard, because it doesn't check the
    /// caller's permission.
    let List: HttpHandler = handleWith getCurrentInstant (fun () -> cosmosContainer)
