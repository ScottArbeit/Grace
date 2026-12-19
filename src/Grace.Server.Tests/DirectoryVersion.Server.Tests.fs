namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text.Json.Nodes

/// Groups shared helpers for directory version server test helpers.
module DirectoryVersionServerTestHelpers =
    /// Captures directory version model values used by the test suite.
    type DirectoryVersionModel = Grace.Types.Common.DirectoryVersion

    /// Normalizes d directory size for hash for stable assertions.
    let normalizedDirectorySizeForHash (directoryVersion: DirectoryVersionModel) =
        if directoryVersion.Size = Constants.InitialDirectorySize then
            0L
        else
            directoryVersion.Size

    let createDirectoryVersion
        (directoryVersionId: DirectoryVersionId)
        (repositoryId: string)
        (relativePath: RelativePath)
        (childDirectoryVersions: DirectoryVersionModel seq)
        : DirectoryVersionModel
        =
        let childDirectoryVersions = childDirectoryVersions |> Seq.toArray

        let childDirectoryIds =
            childDirectoryVersions
            |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)

        let entries =
            childDirectoryVersions
            |> Seq.map (fun directoryVersion ->
                DirectoryVersionPreimageEntry.Directory
                    directoryVersion.RelativePath
                    (normalizedDirectorySizeForHash directoryVersion)
                    directoryVersion.Blake3Hash
                    directoryVersion.Sha256Hash)
            |> Seq.toArray

        let sha256Hash = computeSha256ForDirectoryEntries relativePath entries
        let blake3Hash = computeBlake3ForDirectory relativePath entries

        DirectoryVersionModel.CreateWithHashes
            directoryVersionId
            (Guid.Parse ownerId)
            (Guid.Parse organizationId)
            (Guid.Parse repositoryId)
            relativePath
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>(childDirectoryIds))
            (List<FileVersion>())
            Constants.InitialDirectorySize

    /// Builds create parameters for route calls.
    let createParameters (directoryVersion: DirectoryVersionModel) =
        let index = Array.findIndex ((=) (string directoryVersion.RepositoryId)) repositoryIds
        let parameters = Parameters.DirectoryVersion.CreateParameters(BranchId = repositoryDefaultBranchIds[index])
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- $"{directoryVersion.RepositoryId}"
        parameters.DirectoryVersionId <- $"{directoryVersion.DirectoryVersionId}"
        parameters.DirectoryVersion <- directoryVersion
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get parameters for route calls.
    let getParameters (repositoryId: string) (directoryVersionId: DirectoryVersionId) =
        let parameters = Parameters.DirectoryVersion.GetParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.DirectoryVersionId <- $"{directoryVersionId}"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get by SHA256 hash parameters for route calls.
    let getBySha256HashParameters (repositoryId: string) (directoryVersionId: DirectoryVersionId) (sha256Hash: Sha256Hash) =
        let parameters = Parameters.DirectoryVersion.GetBySha256HashParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.DirectoryVersionId <- $"{directoryVersionId}"
        parameters.Sha256Hash <- sha256Hash
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get by BLAKE3 hash parameters for route calls.
    let getByBlake3HashParameters (repositoryId: string) (blake3Hash: Blake3Hash) =
        let parameters = Parameters.DirectoryVersion.GetByBlake3HashParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.Blake3Hash <- blake3Hash
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds save parameters for route calls.
    let saveParameters (repositoryId: string) (directoryVersions: DirectoryVersionModel seq) =
        let index = Array.findIndex ((=) repositoryId) repositoryIds
        let parameters = Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(BranchId = repositoryDefaultBranchIds[index])
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- generateCorrelationId ()

        for directoryVersion in directoryVersions do
            parameters.DirectoryVersions.Add(directoryVersion)

        parameters

    /// Builds a deterministic same SHA256 prefix directory pair for integration setup fixture for the server integration directory Version assertions.
    let createSameSha256PrefixDirectoryPair repositoryId pathPrefix =
        let candidates =
            [|
                for index in 0..512 -> createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath $"/{pathPrefix}/{index}/") []
            |]

        candidates
        |> Array.groupBy (fun directoryVersion ->
            (string directoryVersion.Sha256Hash)
                .Substring(0, 2))
        |> Array.tryPick (fun (sharedPrefix, matches) -> if matches.Length >= 2 then Some(matches[0], matches[1], sharedPrefix) else None)
        |> function
            | Some pair -> pair
            | None -> failwith "Could not generate same-prefix SHA-256 directory versions for directory route tests."

    /// Asserts ok for integration responses.
    let assertOk (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"))
        }

    /// Asserts bad request grace error for integration responses.
    let assertBadRequestGraceError (expectedError: string) (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(expectedError))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Builds a deterministic directory version for integration setup fixture for the server integration directory Version assertions.
    let createDirectoryVersionAsync (directoryVersion: DirectoryVersionModel) =
        task {
            let! response = Client.PostAsync("/directory/create", createJsonContent (createParameters directoryVersion))
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            Assert.That(returnValue.ReturnValue, Is.EqualTo("Directory version command succeeded."))
            Assert.That(returnValue.Properties.ContainsKey(nameof DirectoryVersionId), Is.True)
        }

    /// Gets directory version from the running test server.
    let getDirectoryVersionAsync (repositoryId: string) (directoryVersionId: DirectoryVersionId) =
        task {
            let! response = Client.PostAsync("/directory/get", createJsonContent (getParameters repositoryId directoryVersionId))
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<DirectoryVersionDto>> response
            return returnValue.ReturnValue
        }

    /// Asserts directory version DTO for integration responses.
    let assertDirectoryVersionDto (expected: DirectoryVersionModel) (actual: DirectoryVersionDto) =
        Assert.That(actual.DirectoryVersion.DirectoryVersionId, Is.EqualTo(expected.DirectoryVersionId))
        Assert.That(actual.DirectoryVersion.OwnerId, Is.EqualTo(expected.OwnerId))
        Assert.That(actual.DirectoryVersion.OrganizationId, Is.EqualTo(expected.OrganizationId))
        Assert.That(actual.DirectoryVersion.RepositoryId, Is.EqualTo(expected.RepositoryId))
        Assert.That(actual.DirectoryVersion.RelativePath, Is.EqualTo(expected.RelativePath))
        Assert.That(actual.DirectoryVersion.Sha256Hash, Is.EqualTo(expected.Sha256Hash))
        Assert.That(actual.DirectoryVersion.Blake3Hash, Is.EqualTo(expected.Blake3Hash))
        Assert.That(actual.DirectoryVersion.HashesValidated, Is.True)

    /// Asserts directory version for integration responses.
    let assertDirectoryVersion (expected: DirectoryVersionModel) (actual: DirectoryVersionModel) =
        Assert.That(actual.DirectoryVersionId, Is.EqualTo(expected.DirectoryVersionId))
        Assert.That(actual.OwnerId, Is.EqualTo(expected.OwnerId))
        Assert.That(actual.OrganizationId, Is.EqualTo(expected.OrganizationId))
        Assert.That(actual.RepositoryId, Is.EqualTo(expected.RepositoryId))
        Assert.That(actual.RelativePath, Is.EqualTo(expected.RelativePath))
        Assert.That(actual.Sha256Hash, Is.EqualTo(expected.Sha256Hash))
        Assert.That(actual.Blake3Hash, Is.EqualTo(expected.Blake3Hash))
        Assert.That(actual.HashesValidated, Is.True)

/// Covers directory version server scenarios.
[<Parallelizable(ParallelScope.Self)>]
type DirectoryVersionServer() =

    /// Verifies the create get get by SHA and recursive routes preserve directory DTO shape and identity scenario.
    [<Test>]
    member _.CreateGetGetByShaAndRecursiveRoutesPreserveDirectoryDtoShapeAndIdentity() =
        task {
            let repositoryId = repositoryIds[0]
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "/src/" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "/" [ child ]

            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync child
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync root

            let! fetched = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rootId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto root fetched

            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId rootId root.Sha256Hash

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)
            do! DirectoryVersionServerTestHelpers.assertOk getByShaResponse
            let! getBySha = deserializeContent<GraceReturnValue<DirectoryVersionServerTestHelpers.DirectoryVersionModel>> getByShaResponse

            DirectoryVersionServerTestHelpers.assertDirectoryVersion root getBySha.ReturnValue

            let getByBlake3Parameters = DirectoryVersionServerTestHelpers.getByBlake3HashParameters repositoryId root.Blake3Hash

            let! getByBlake3Response = Client.PostAsync("/directory/getByBlake3Hash", createJsonContent getByBlake3Parameters)
            do! DirectoryVersionServerTestHelpers.assertOk getByBlake3Response
            let! getByBlake3 = deserializeContent<GraceReturnValue<DirectoryVersionServerTestHelpers.DirectoryVersionModel>> getByBlake3Response

            DirectoryVersionServerTestHelpers.assertDirectoryVersion root getByBlake3.ReturnValue

            let! recursiveResponse =
                Client.PostAsync(
                    "/directory/getDirectoryVersionsRecursive",
                    createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId rootId)
                )

            do! DirectoryVersionServerTestHelpers.assertOk recursiveResponse
            let! recursive = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> recursiveResponse

            let recursiveDirectories =
                recursive.ReturnValue
                |> Seq.map (fun dto -> dto.DirectoryVersion)
                |> Seq.toArray

            Assert.That(recursiveDirectories, Has.Length.EqualTo(2))

            Assert.That(
                recursiveDirectories
                |> Array.exists (fun directoryVersion -> directoryVersion.DirectoryVersionId = rootId),
                Is.True
            )

            Assert.That(
                recursiveDirectories
                |> Array.exists (fun directoryVersion -> directoryVersion.DirectoryVersionId = childId),
                Is.True
            )
        }

    /// Verifies the get by SHA returns Grace's normal not-found error when no directory version matches.
    [<Test>]
    member _.GetByShaReturnsNotFoundErrorWhenNoDirectoryVersionMatches() =
        task {
            let repositoryId = repositoryIds[0]
            let missingDirectoryId = Guid.NewGuid()
            let missingSha256Hash = Sha256Hash "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId missingDirectoryId missingSha256Hash

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)
                    getByShaResponse
        }

    /// Verifies the get by SHA rejects malformed prefixes before lookup scenario.
    [<TestCase("not-a-sha")>]
    [<TestCase("f")>]
    member _.GetByShaRejectsMalformedPrefixesBeforeLookup(sha256Hash: string) =
        task {
            let repositoryId = repositoryIds[0]
            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId (Guid.NewGuid()) (Sha256Hash sha256Hash)

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)
            let! getByShaBody = getByShaResponse.Content.ReadAsStringAsync()

            Assert.That(getByShaResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), getByShaBody)
            Assert.That((deserialize<GraceError> getByShaBody).Error, Is.EqualTo(DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidSha256Hash))
        }

    /// Verifies the get by SHA rejects ambiguous prefix instead of returning default sentinel scenario.
    [<Test>]
    member _.GetByShaRejectsAmbiguousPrefixInsteadOfReturningDefaultSentinel() =
        task {
            let repositoryId = repositoryIds[0]

            /// Defines first behavior for the surrounding tests used by the server integration directory Version scenario.
            let first, second, sharedPrefix =
                DirectoryVersionServerTestHelpers.createSameSha256PrefixDirectoryPair repositoryId $"ambiguous-directory-sha/{Guid.NewGuid():N}"

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters repositoryId [ first; second ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse

            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId first.DirectoryVersionId (Sha256Hash sharedPrefix)

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)
            let! getByShaBody = getByShaResponse.Content.ReadAsStringAsync()

            Assert.That(getByShaResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), getByShaBody)
            Assert.That((deserialize<GraceError> getByShaBody).Error, Does.Contain("ambiguous"))
        }

    /// Verifies the save directory versions creates missing directories and keeps missing get as grace error scenario.
    [<Test>]
    member _.SaveDirectoryVersionsCreatesMissingDirectoriesAndKeepsMissingGetAsGraceError() =
        task {
            let repositoryId = repositoryIds[1]
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "/docs/" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "/" [ child ]

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters repositoryId [ child; root ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse
            let! saveReturnValue = deserializeContent<GraceReturnValue<string>> saveResponse
            Assert.That(saveReturnValue.ReturnValue, Is.EqualTo("Uploaded new directory versions."))

            let! fetchedRoot = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rootId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto root fetchedRoot
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Has.Count.EqualTo(1))
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Does.Contain(childId))

            let! fetchedChild = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId childId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto child fetchedChild

            let missingId = Guid.NewGuid()

            let! missingResponse =
                Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId missingId))

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)
                    missingResponse
        }

    /// Verifies the save directory versions orders dot root after direct children when input is root first scenario.
    [<Test>]
    member _.SaveDirectoryVersionsOrdersDotRootAfterDirectChildrenWhenInputIsRootFirst() =
        task {
            let repositoryId = repositoryIds[2]
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "src" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "." [ child ]

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters repositoryId [ root; child ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse
            let! saveReturnValue = deserializeContent<GraceReturnValue<string>> saveResponse
            Assert.That(saveReturnValue.ReturnValue, Is.EqualTo("Uploaded new directory versions."))

            let! fetchedRoot = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rootId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto root fetchedRoot
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Has.Count.EqualTo(1))
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Does.Contain(childId))

            let! fetchedChild = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId childId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto child fetchedChild
        }

    /// Verifies that a directory whose own files total 0 bytes keeps Size = 0 through Cosmos grain storage: in the stored
    /// event, over HTTP, in the recursive graph that `grace connect` checks, and after a grain activates from the stored
    /// document. Also pins the compatibility limit: an event stored before Size was always written reads back as -1.
    [<Test>]
    member _.ZeroSizeDirectoryVersionSurvivesCosmosStorageAndRehydration() =
        task {
            let repositoryId = repositoryIds[1]
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "assets" []
            child.Size <- 0L

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "." [ child ]
            root.Size <- 0L

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters repositoryId [ child; root ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse

            let! fetchedChild = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId childId
            Assert.That(fetchedChild.DirectoryVersion.Size, Is.EqualTo(0L))

            let! recursiveResponse =
                Client.PostAsync(
                    "/directory/getDirectoryVersionsRecursive",
                    createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId rootId)
                )

            do! DirectoryVersionServerTestHelpers.assertOk recursiveResponse
            let! recursive = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> recursiveResponse

            let recursiveChild =
                recursive.ReturnValue
                |> Array.find (fun dto -> dto.DirectoryVersion.DirectoryVersionId = childId)

            Assert.That(recursiveChild.DirectoryVersion.Size, Is.EqualTo(0L))

            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)


            let query =
                QueryDefinition(
                    "SELECT * FROM c WHERE c.PartitionKey = @repo AND c.PartitionKey2 = @type AND c.State[0].Event.created.DirectoryVersionId = @directoryVersionId"
                )
                    .WithParameter("@repo", repositoryId)
                    .WithParameter("@type", Grace.Actors.Constants.StateName.DirectoryVersion)
                    .WithParameter("@directoryVersionId", $"{childId}")

            use iterator = container.GetItemQueryIterator<JsonNode>(query)
            let storedDocuments = List<JsonNode>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()
                storedDocuments.AddRange(page)

            Assert.That(storedDocuments, Has.Count.EqualTo(1), "Expected exactly one stored DirectoryVersion grain document for the child.")

            /// Returns the DirectoryVersion carried by the first (Created) event in a stored grain document.
            let createdEventOf (document: JsonNode) =
                let state = document["State"]
                let first = state[0]
                let event = first["Event"]
                event["created"]

            let storedJson = storedDocuments[ 0 ].ToJsonString()
            let storedCreated = createdEventOf storedDocuments[0]

            Assert.That(storedCreated.AsObject().ContainsKey("Size"), Is.True, storedJson)
            Assert.That(storedCreated[ "Size" ].GetValue<int64>(), Is.EqualTo(0L), storedJson)

            /// Copies the server-written grain document to a never-activated DirectoryVersionId, so the next read
            /// activates that grain from Cosmos storage rather than from memory.
            let copyStoredDocumentAsync (removeSize: bool) =
                task {
                    let copyId = Guid.NewGuid()
                    let copy = JsonNode.Parse(storedJson).AsObject()

                    for systemProperty in
                        copy
                        |> Seq.map (fun property -> property.Key)
                        |> Seq.filter (fun key -> key.StartsWith("_", StringComparison.Ordinal))
                        |> Seq.toArray do
                        copy.Remove(systemProperty) |> ignore

                    copy["id"] <- JsonValue.Create(
                        copy["id"]
                            .GetValue<string>()
                            .Replace($"{childId}", $"{copyId}")
                            .Replace($"{childId:N}", $"{copyId:N}")
                    )

                    let created = (createdEventOf copy).AsObject()
                    created["DirectoryVersionId"] <- JsonValue.Create($"{copyId}")

                    if removeSize then created.Remove("Size") |> ignore

                    copy["PartitionKey3"] <- JsonValue.Create($"{copyId:N}")

                    let partitionKey =
                        PartitionKeyBuilder()
                            .Add(repositoryId)
                            .Add(Grace.Actors.Constants.StateName.DirectoryVersion)
                            .Add($"{copyId:N}")
                            .Build()

                    let! _ = container.UpsertItemAsync<JsonNode>(copy, partitionKey)
                    return copyId
                }

            let! rehydratedId = copyStoredDocumentAsync false
            let! rehydrated = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rehydratedId
            Assert.That(rehydrated.DirectoryVersion.DirectoryVersionId, Is.EqualTo(rehydratedId))
            Assert.That(rehydrated.DirectoryVersion.Size, Is.EqualTo(0L))

            let! preFixId = copyStoredDocumentAsync true
            let! preFix = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId preFixId
            Assert.That(preFix.DirectoryVersion.DirectoryVersionId, Is.EqualTo(preFixId))
            Assert.That(preFix.DirectoryVersion.Size, Is.EqualTo(Constants.InitialDirectorySize))
        }

    /// Verifies a rejected save names the DirectoryVersions entry and field that failed, and saves nothing from the request.
    [<Test>]
    member _.SaveDirectoryVersionsNamesTheEntryAndFieldOfAnEmptyRepositoryId() =
        task {
            let repositoryId = repositoryIds[2]
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "src" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "." [ child ]
            root.RepositoryId <- RepositoryId.Empty

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters repositoryId [ child; root ])
                )

            let invalidRepositoryId = DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidRepositoryId

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    $"DirectoryVersions[1].RepositoryId (RelativePath \".\", DirectoryVersionId {rootId}): {invalidRepositoryId}"
                    saveResponse

            let! childResponse = Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId childId))

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)
                    childResponse
        }
