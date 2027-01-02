namespace Grace.Server.Tests

open Azure.Storage.Blobs
open Azure.Storage.Blobs.Models
open Azure.Storage.Blobs.Specialized
open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Grace.Types.Reminder
open Grace.Types.UploadSession
open Grace.Types.WorkItem
open NodaTime
open NodaTime.Text
open NUnit.Framework
open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions

/// Groups shared helpers for restart durability helpers.
module RestartDurabilityHelpers =
    /// Requires ok and fails the test when missing.
    let requireOkAsync (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            return body
        }

    /// Defines content block placement from URI behavior for the surrounding tests used by the server integration restart Durability scenario.
    let contentBlockPlacementFromUri (blobUriWithSasToken: Uri) eTag =
        let pathSegments =
            blobUriWithSasToken.AbsolutePath.Trim('/').Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map Uri.UnescapeDataString

        let isPathStyleAzurite =
            blobUriWithSasToken.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(blobUriWithSasToken.Host) |> fst

        let accountName =
            if isPathStyleAzurite && pathSegments.Length >= 3 then
                pathSegments[0]
            else
                let host = blobUriWithSasToken.Host
                let firstDot = host.IndexOf('.')

                if firstDot > 0 then host.Substring(0, firstDot) else host

        let containerIndex = if isPathStyleAzurite then 1 else 0

        {
            StorageAccountName = accountName
            StorageContainerName = StorageContainerName pathSegments[containerIndex]
            ObjectKey = String.Join("/", pathSegments |> Array.skip (containerIndex + 1))
            ETag = eTag
        }

    /// Gets shared host state from the running test server.
    let getSharedHostState () =
        match App with
        | Some app ->
            {
                App = app
                Client = Client
                GraceServerBaseAddress = graceServerBaseAddress
                CosmosConnectionString = String.Empty
                CosmosDatabaseName = String.Empty
                CosmosContainerName = String.Empty
                ServiceBusConnectionString = serviceBusConnectionString
                ServiceBusTopic = serviceBusTopic
                ServiceBusServerSubscription = serviceBusServerSubscription
                Run = None
                ServiceBusTestSubscription = serviceBusTestSubscription
            }
        | None ->
            Assert.Fail("Aspire test host was not started by the shared setup fixture.")
            Unchecked.defaultof<TestHostState>

    /// Creates a repository with the given id, for a test that needs the one repository the hosted server treats
    /// specially.
    let createRepositoryWithIdAsync (repositoryId: string) repositoryNamePrefix =
        task {
            let parameters = Parameters.Repository.CreateRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.RepositoryName <- $"{repositoryNamePrefix}-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/create", createJsonContent parameters)
            let! _ = requireOkAsync response

            let storageConnectionString = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.AzureStorageConnectionString)

            if not (String.IsNullOrWhiteSpace storageConnectionString) then
                let serviceClient = BlobServiceClient(storageConnectionString)
                let containerClient = serviceClient.GetBlobContainerClient(repositoryId.ToLowerInvariant())
                let! _ = containerClient.CreateIfNotExistsAsync()
                ()

            return repositoryId
        }

    /// Builds a deterministic repository for integration setup fixture for the server integration restart Durability assertions.
    let createRepositoryAsync repositoryNamePrefix = createRepositoryWithIdAsync $"{Guid.NewGuid()}" repositoryNamePrefix

    /// Gets owner from the running test server.
    let getOwnerAsync () =
        task {
            let parameters = Parameters.Owner.GetOwnerParameters()
            parameters.OwnerId <- ownerId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/owner/get", createJsonContent parameters)
            let! body = requireOkAsync response
            let returnValue = deserialize<GraceReturnValue<Owner.OwnerDto>> body
            return returnValue.ReturnValue
        }

    /// Gets repository from the running test server.
    let getRepositoryAsync repositoryId =
        task {
            let parameters = Parameters.Repository.GetRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/repository/get", createJsonContent parameters)
            let! body = requireOkAsync response
            let returnValue = deserialize<GraceReturnValue<Repository.RepositoryDto>> body
            return returnValue.ReturnValue
        }

    /// Builds a deterministic work item for integration setup fixture for the server integration restart Durability assertions.
    let createWorkItemAsync repositoryId title =
        task {
            let workItemId = $"{Guid.NewGuid()}"
            let parameters = Parameters.WorkItem.CreateWorkItemParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemId
            parameters.Title <- title
            parameters.Description <- "restart durability integration test"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/work/create", createJsonContent parameters)
            let! _ = requireOkAsync response
            return workItemId
        }

    /// Gets work item from the running test server.
    let getWorkItemAsync repositoryId workItemIdentifier =
        task {
            let parameters = Parameters.WorkItem.GetWorkItemParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.WorkItemId <- workItemIdentifier
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/work/get", createJsonContent parameters)
            let! body = requireOkAsync response
            let returnValue = deserialize<GraceReturnValue<WorkItemDto>> body
            return returnValue.ReturnValue
        }

    /// Defines pseudo random bytes behavior for the surrounding tests used by the server integration restart Durability scenario.
    let pseudoRandomBytes length =
        let bytes = Array.zeroCreate<byte> length
        let mutable state = 0x6284A1D7u

        for index in 0 .. length - 1 do
            state <- state ^^^ (state <<< 13)
            state <- state ^^^ (state >>> 17)
            state <- state ^^^ (state <<< 5)
            bytes[index] <- byte (state &&& 0xffu)

        bytes

    /// Defines encode block behavior for the surrounding tests used by the server integration restart Durability scenario.
    let encodeBlock bytes =
        match ContentBlockFormat.encode [ { PhysicalOffset = 0L; Bytes = bytes } ] with
        | Ok block -> block
        | Error error ->
            Assert.Fail($"Expected test ContentBlock to encode, got {error}.")
            Unchecked.defaultof<ContentBlockFormat.EncodedContentBlock>

    /// Defines manifest for storage pool behavior for the surrounding tests used by the server integration restart Durability scenario.
    let manifestForStoragePool storagePoolId (bytes: byte array) (block: ContentBlockFormat.EncodedContentBlock) =
        let contentBlock = ContentBlock.Create(block.Address, 0L, int64 bytes.Length)

        let manifest =
            FileManifest.Create(
                ManifestAddress String.Empty,
                ChunkingSuiteId RabinChunking.SuiteName,
                FileContentHash(ContentAddress.computeBlake3Hex bytes),
                int64 bytes.Length,
                storagePoolId,
                [ contentBlock ]
            )

        { manifest with ManifestAddress = ContentAddress.computeManifestAddressForManifest manifest }

    /// Defines manifest for behavior for the surrounding tests used by the server integration restart Durability scenario.
    let manifestFor bytes block = manifestForStoragePool (StoragePoolId Constants.DefaultStoragePoolId) bytes block

    /// Defines exact upload scope behavior for the surrounding tests used by the server integration restart Durability scenario.
    let exactUploadScope (sessionId: Guid) = $"/restart-durability/upload-sessions/{sessionId:N}/content.bin"

    /// Builds set storage parameters for route calls.
    let setStorageParameters (parameters: Parameters.Storage.StorageParameters) repositoryId correlationId =
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- correlationId

    /// Posts upload session decision to the running test server.
    let postUploadSessionDecisionAsync (route: string) parameters =
        task {
            let! response = Client.PostAsync(route, createJsonContent parameters)
            let! body = requireOkAsync response
            return deserialize<GraceReturnValue<UploadSessionDecision>> body
        }

    /// Uploads content block with SAS through storage test infrastructure.
    let uploadContentBlockWithSasAsync (payload: byte array) (uploadUri: Uri) =
        task {
            let blockBlobClient = BlockBlobClient(uploadUri)
            use payloadStream = new MemoryStream(payload, writable = false)
            let options = BlobUploadOptions()
            options.Conditions <- BlobRequestConditions(IfNoneMatch = Azure.ETag.All)
            let! response = blockBlobClient.UploadAsync(payloadStream, options)
            return response.Value.ETag.ToString()
        }

    /// Builds a deterministic confirmed upload session whose content starts with `firstByte`, so a test can upload two
    /// files with different manifests.
    let createConfirmedUploadSessionWithFirstByteAsync repositoryId (firstByte: byte) =
        task {
            let correlationId = generateCorrelationId ()
            let sessionId = Guid.NewGuid()
            let payload = pseudoRandomBytes 220000
            payload[0] <- firstByte
            let block = encodeBlock payload
            let manifest = manifestFor payload block

            let start = Parameters.Storage.StartManifestUploadSessionParameters()
            setStorageParameters start repositoryId correlationId
            start.UploadSessionId <- sessionId
            start.AuthorizedScope <- exactUploadScope sessionId
            start.FileContentHash <- manifest.FileContentHash
            start.ExpectedSize <- manifest.Size
            start.ChunkingSuiteId <- manifest.ChunkingSuiteId
            start.SamplingPolicySnapshot <- "restart-durability-proof"
            start.OperationId <- "start"

            let! startResult = postUploadSessionDecisionAsync "/storage/startManifestUploadSession" start
            Assert.That(startResult.ReturnValue.Session.UploadSessionId, Is.EqualTo(sessionId))
            let manifest = manifestForStoragePool startResult.ReturnValue.Session.StoragePoolId payload block

            let register = Parameters.Storage.RegisterContentBlockUploadParameters()
            setStorageParameters register repositoryId correlationId
            register.UploadSessionId <- sessionId
            register.AuthorizedScope <- exactUploadScope sessionId
            register.OperationId <- "register-0"
            register.ContentBlockAddress <- block.Address
            register.LogicalOffset <- 0L
            register.LogicalLength <- int64 payload.Length
            register.ExpectedPayloadLength <- int64 block.Payload.Length

            let! _ = postUploadSessionDecisionAsync "/storage/registerContentBlockUpload" register

            let uploadUriParameters = Parameters.Storage.GetContentBlockUploadUriParameters()
            setStorageParameters uploadUriParameters repositoryId correlationId
            uploadUriParameters.UploadSessionId <- sessionId
            uploadUriParameters.ContentBlockAddress <- block.Address
            uploadUriParameters.AuthorizedScope <- exactUploadScope sessionId

            let! uploadUriResponse = Client.PostAsync("/storage/getContentBlockUploadUri", createJsonContent uploadUriParameters)
            let! uploadUriBody = requireOkAsync uploadUriResponse
            Assert.That(uploadUriResponse.Content.Headers.ContentType, Is.Not.Null)
            Assert.That(uploadUriResponse.Content.Headers.ContentType.MediaType, Is.EqualTo("text/plain"))

            let uploadUri = Uri uploadUriBody
            let! uploadETag = uploadContentBlockWithSasAsync block.Payload uploadUri

            let confirm = Parameters.Storage.ConfirmContentBlockUploadParameters()
            setStorageParameters confirm repositoryId correlationId
            confirm.UploadSessionId <- sessionId
            confirm.AuthorizedScope <- exactUploadScope sessionId
            confirm.OperationId <- "confirm-0"
            confirm.ContentBlockAddress <- block.Address
            confirm.Payload <- block.Payload
            confirm.StoragePlacement <- contentBlockPlacementFromUri uploadUri (Some uploadETag)

            let! confirmResult = postUploadSessionDecisionAsync "/storage/confirmContentBlockUpload" confirm
            Assert.That(confirmResult.ReturnValue.Session.ConfirmedBlockUploads.Length, Is.EqualTo(1))

            return correlationId, sessionId, block, manifest
        }

    /// Builds a deterministic confirmed upload session for integration setup fixture for the server integration restart Durability assertions.
    let createConfirmedUploadSessionAsync repositoryId = createConfirmedUploadSessionWithFirstByteAsync repositoryId 11uy

    /// Defines finalize manifest upload behavior for the surrounding tests used by the server integration restart Durability scenario.
    let finalizeManifestUploadAsync repositoryId correlationId sessionId manifest =
        task {
            let finalize = Parameters.Storage.FinalizeManifestUploadParameters()
            setStorageParameters finalize repositoryId correlationId
            finalize.UploadSessionId <- sessionId
            finalize.AuthorizedScope <- exactUploadScope sessionId
            finalize.OperationId <- "finalize"
            finalize.Manifest <- manifest

            let! finalizeResult = postUploadSessionDecisionAsync "/storage/finalizeManifestUpload" finalize
            return finalizeResult.ReturnValue.Session
        }

    /// Formats instant for diagnostics.
    let formatInstant (instant: Instant) = InstantPattern.ExtendedIso.Format instant

    /// Builds a deterministic reminder for integration setup fixture for the server integration restart Durability assertions.
    let createReminderAsync actorName actorId fireAt =
        task {
            let parameters = Parameters.Reminder.CreateReminderParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryIds[0]
            parameters.ActorName <- actorName
            parameters.ActorId <- actorId
            parameters.ReminderType <- "Maintenance"
            parameters.FireAt <- formatInstant fireAt
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/reminder/create", createJsonContent parameters)
            let! body = requireOkAsync response
            let returnValue = deserialize<GraceReturnValue<string>> body

            let matchResult = Regex.Match(returnValue.ReturnValue, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")

            if matchResult.Success then
                return Guid.Parse(matchResult.Value)
            else
                Assert.Fail($"Could not find a reminder id in message: {returnValue.ReturnValue}")
                return Guid.Empty
        }

    /// Gets reminder from the running test server.
    let getReminderAsync reminderId =
        task {
            let parameters = Parameters.Reminder.GetReminderParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryIds[0]
            parameters.ReminderId <- $"{reminderId}"
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/reminder/get", createJsonContent parameters)
            let! body = requireOkAsync response
            let returnValue = deserialize<GraceReturnValue<ReminderDto>> body
            return returnValue.ReturnValue
        }

/// Drives one manifest's repository content counter through a real Orleans client connected to the hosted silo, for the
/// #1157 hosted fixtures. They hold removal confirmations back on purpose, through the counter's own supported grain
/// operations, so the counter's pending list really is full; no route reaches that state, and nothing here is a test
/// switch in production code.
module ManifestCounterFixtures =
    open Grace.Actors.Interfaces
    open Grace.Types.RepositoryContentCounter
    open System.Threading.Tasks

    /// The pending-removal cap #1157 decided, written as a literal so a change to the production constant fails these
    /// fixtures instead of moving their boundary with it.
    [<Literal>]
    let ExpectedPendingRemovalCap = 128

    /// A counter whose pending list holds exactly `ExpectedPendingRemovalCap` unconfirmed removals from synthetic
    /// DirectoryVersion holders, plus one synthetic holder that is never released, so the count stays above zero.
    type Saturation =
        {
            RepositoryId: Guid
            StoragePoolId: StoragePoolId
            ManifestAddress: ManifestAddress
            /// The counter as stored before this fixture touched it.
            Before: RepositoryContentCounterDto
            /// The removals applied and deliberately left unconfirmed, in the order they were applied.
            WithheldRemovals: RepositoryContentCounterOperationId list
            /// The decision the first withheld removal returned when it was applied.
            FirstRemoval: RepositoryContentCounterDecision
            /// The completed change the last withheld removal recorded, which the counter must reload exactly.
            LastStagedRemoval: RepositoryContentCounterCompletedChange
            /// The counter as stored once the pending list is full.
            Saturated: RepositoryContentCounterDto
        }

    /// Writes a fixed, value-free receipt that a #1157 hosted fixture passed, to NUnit progress and standard error, so
    /// default `dotnet test` output names each passing case. Call it only after every assertion in the test.
    let writeReceipt (message: string) =
        let receipt = $"Grace.Server.Tests progress: #1157 fixture {message}"
        TestContext.Progress.WriteLine(receipt)
        TestContext.Progress.Flush()
        Console.Error.WriteLine(receipt)
        Console.Error.Flush()

    /// Builds metadata for one fixture call to the counter.
    let metadata () = EventMetadata.New (generateCorrelationId ()) "manifest-counter-fixture"

    /// Builds the operation id a DirectoryVersion uses for one manifest edge, for a synthetic holder, so the pending list
    /// holds the same shape of ids production writes.
    let holderOperationId (holderId: Guid) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) (suffix: string) =
        $"directory-version:{holderId:N}:{storagePoolId}:{manifestAddress}:{suffix}"

    /// Unwraps a counter answer, failing the test with the counter's own error.
    let expectOk description (result: GraceResult<'T>) =
        match result with
        | Ok returnValue -> returnValue.ReturnValue
        | Error error ->
            Assert.Fail($"{description} failed: {error.Error}")
            Unchecked.defaultof<'T>

    /// Unwraps a removal the counter applied or replayed, failing the test on `AtCapacity`.
    let expectRemoved description (result: GraceResult<RepositoryContentCounterRemoval>) =
        match expectOk description result with
        | RepositoryContentCounterRemoval.Removed decision -> decision
        | RepositoryContentCounterRemoval.AtCapacity pendingRemovalCount ->
            Assert.Fail($"{description} answered AtCapacity with {pendingRemovalCount} pending removals.")
            Unchecked.defaultof<RepositoryContentCounterDecision>

    /// Runs `useCounter` against one manifest's counter grain through a real Orleans client, and returns its result.
    let withCounterAsync
        (state: TestHostState)
        (repositoryId: Guid)
        (storagePoolId: StoragePoolId)
        (manifestAddress: ManifestAddress)
        (useCounter: IRepositoryContentCounterActor -> Task<'T>)
        =
        task {
            let result = ref Unchecked.defaultof<'T>

            do!
                AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                    task {
                        let counter =
                            client.GetGrain<IRepositoryContentCounterActor>(
                                Grace.Actors.RepositoryContentCounter.primaryKey repositoryId storagePoolId manifestAddress
                            )

                        let! value = useCounter counter
                        result.Value <- value
                    }
                    :> Task)

            return result.Value
        }

    /// Reads one manifest's counter as stored.
    let getCounterAsync state repositoryId storagePoolId manifestAddress =
        withCounterAsync state repositoryId storagePoolId manifestAddress (fun counter -> counter.Get(generateCorrelationId ()))

    /// Lists the operation ids of a counter's pending removals, in order.
    let pendingOperationIds (counter: RepositoryContentCounterDto) = counter.PendingRemovals |> List.map (fun pending -> pending.OperationId)

    /// Requires the counter's durable accounting fields to match `expected` exactly. Pending storage-meter changes are left
    /// out, because the repository's storage meter releases them on its own schedule.
    let assertSameAccounting description (expected: RepositoryContentCounterDto) (actual: RepositoryContentCounterDto) =
        use _ = Assert.EnterMultipleScope()
        Assert.That(actual.Count, Is.EqualTo(expected.Count), $"{description}: count")
        Assert.That(actual.Revision, Is.EqualTo(expected.Revision), $"{description}: revision")
        Assert.That(pendingOperationIds actual, Is.EqualTo(pendingOperationIds expected), $"{description}: pending removal ids")
        Assert.That(actual.PendingRemovals, Is.EqualTo(expected.PendingRemovals), $"{description}: pending removal entries")
        Assert.That(actual.LastCompletedChange, Is.EqualTo(expected.LastCompletedChange), $"{description}: last completed change")
        Assert.That(actual.PendingTrackedAdd, Is.EqualTo(expected.PendingTrackedAdd), $"{description}: pending tracked add")

    /// Fills one manifest's pending list: adds `ExpectedPendingRemovalCap + 1` synthetic holders through the counter's
    /// ordinary add command, then releases `ExpectedPendingRemovalCap` of them through `RemoveTrackedReference` and never
    /// calls `CompleteRelationshipChange` for them. Asserts the exact count, revision and pending list it leaves.
    let saturateAsync (state: TestHostState) (repositoryId: Guid) (storagePoolId: StoragePoolId) (manifestAddress: ManifestAddress) (logicalSize: int64) =
        withCounterAsync state repositoryId storagePoolId manifestAddress (fun counter ->
            task {
                Assert.That(MaximumPendingRemovals, Is.EqualTo 128, "The production cap is the decided 128.")
                let! before = counter.Get(generateCorrelationId ())
                let holders = Array.init (ExpectedPendingRemovalCap + 1) (fun _ -> Guid.NewGuid())
                let mutable index = 0

                while index < holders.Length do
                    let add =
                        RepositoryContentCounterCommand.AddReference(
                            holderOperationId holders[index] storagePoolId manifestAddress "add",
                            repositoryId,
                            storagePoolId,
                            manifestAddress,
                            logicalSize
                        )

                    let! added = counter.Handle add (metadata ())
                    let addDecision = expectOk $"Synthetic holder add {index}" added
                    Assert.That(addDecision.WasIdempotentReplay, Is.False, $"Synthetic holder add {index} must be new.")
                    index <- index + 1

                let withheld = ResizeArray<RepositoryContentCounterOperationId>()
                let mutable firstRemoval = None
                index <- 0

                while index < ExpectedPendingRemovalCap do
                    let operationId = holderOperationId holders[index] storagePoolId manifestAddress "remove"
                    let! removed = counter.RemoveTrackedReference operationId repositoryId storagePoolId manifestAddress (metadata ())
                    let decision = expectRemoved $"Withheld removal {index}" removed
                    Assert.That(decision.WasIdempotentReplay, Is.False, $"Withheld removal {index} must be new.")

                    if firstRemoval.IsNone then
                        firstRemoval <- Some decision

                    withheld.Add operationId
                    index <- index + 1

                let! saturated = counter.Get(generateCorrelationId ())

                use _ = Assert.EnterMultipleScope()
                Assert.That(saturated.PendingRemovals, Has.Length.EqualTo 128, "The pending list holds exactly 128.")
                Assert.That(pendingOperationIds saturated, Is.EqualTo(List.ofSeq withheld), "The pending list holds exactly the withheld removals.")
                Assert.That(saturated.Count, Is.EqualTo(before.Count + 1L), "One synthetic holder stays counted.")

                Assert.That(
                    saturated.Revision,
                    Is.EqualTo(before.Revision + int64 (holders.Length + ExpectedPendingRemovalCap)),
                    "Every add and every withheld removal moves the revision once."
                )

                // The last withheld removal lowered the count from the unreleased holder plus one to that holder alone.
                let lastStagedRemoval =
                    {
                        OperationId = withheld[withheld.Count - 1]
                        Operation = RepositoryContentCounterChangeOperation.Removed
                        PreviousCount = before.Count + 2L
                        CurrentCount = before.Count + 1L
                        Revision = before.Revision + int64 (holders.Length + ExpectedPendingRemovalCap)
                    }

                Assert.That(saturated.LastCompletedChange, Is.EqualTo(Some lastStagedRemoval), "The last withheld removal is the last completed change.")
                Assert.That(List.last saturated.PendingRemovals, Is.EqualTo lastStagedRemoval, "The last pending entry is the last withheld removal.")

                return
                    {
                        RepositoryId = repositoryId
                        StoragePoolId = storagePoolId
                        ManifestAddress = manifestAddress
                        Before = before
                        WithheldRemovals = List.ofSeq withheld
                        FirstRemoval = firstRemoval.Value
                        LastStagedRemoval = lastStagedRemoval
                        Saturated = saturated
                    }
            })

/// Carries a full pending-removal list across the shared Grace.Server restart. The restart falls between persisted
/// removals and their confirmations; it is not a lost transport acknowledgement, which the in-process ETag tests cover.
module internal PendingRemovalRestartScenario =
    open Grace.Types.RepositoryContentCounter

    /// Identifies the saturated counter prepared before the restart.
    type Context = { Saturation: ManifestCounterFixtures.Saturation }

    /// Fills one synthetic manifest's counter in a fresh repository before the shared restart.
    let prepareAsync () =
        task {
            try
                let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "restart-pending-removals"
                let state = RestartDurabilityHelpers.getSharedHostState ()

                let manifestAddress = ContentAddress.computeBlake3Hex (Encoding.UTF8.GetBytes $"restart-pending-removals-{Guid.NewGuid():N}")

                let! saturation =
                    ManifestCounterFixtures.saturateAsync state (Guid.Parse repositoryId) (StoragePoolId Constants.DefaultStoragePoolId) manifestAddress 2765L

                return { Saturation = saturation }
            with ex ->
                return raise (InvalidOperationException("Shared Grace.Server restart pending-removal preparation failed.", ex))
        }

    /// After the restart, the full pending list is still there; a new removal is refused before any change; a withheld
    /// removal replays its original answer and confirms once without a second decrement or a revision change; and a new
    /// removal is admitted once a confirmation frees a slot.
    let verifyAfterRestartAsync context =
        task {
            let saturation = context.Saturation
            let state = RestartDurabilityHelpers.getSharedHostState ()

            let withCounter useCounter =
                ManifestCounterFixtures.withCounterAsync state saturation.RepositoryId saturation.StoragePoolId saturation.ManifestAddress useCounter

            let operation suffix = ManifestCounterFixtures.holderOperationId (Guid.NewGuid()) saturation.StoragePoolId saturation.ManifestAddress suffix

            let replayedOperationId = saturation.WithheldRemovals.Head

            do!
                withCounter (fun counter ->
                    task {
                        let! afterRestart = counter.Get(generateCorrelationId ())

                        Assert.That(
                            afterRestart.LastCompletedChange,
                            Is.EqualTo(Some saturation.LastStagedRemoval),
                            "The last staged removal reloads exactly after the restart."
                        )

                        ManifestCounterFixtures.assertSameAccounting "Reloaded after restart" saturation.Saturated afterRestart

                        let! refused =
                            counter.RemoveTrackedReference
                                (operation "remove")
                                saturation.RepositoryId
                                saturation.StoragePoolId
                                saturation.ManifestAddress
                                (ManifestCounterFixtures.metadata ())

                        match ManifestCounterFixtures.expectOk "New removal at capacity" refused with
                        | RepositoryContentCounterRemoval.AtCapacity pendingRemovalCount -> Assert.That(pendingRemovalCount, Is.EqualTo 128)
                        | RepositoryContentCounterRemoval.Removed decision ->
                            Assert.Fail($"A new removal against a full pending list was applied: {decision.OperationId}.")

                        let! afterRefusal = counter.Get(generateCorrelationId ())
                        ManifestCounterFixtures.assertSameAccounting "After the refused removal" saturation.Saturated afterRefusal

                        let! replayed =
                            counter.RemoveTrackedReference
                                replayedOperationId
                                saturation.RepositoryId
                                saturation.StoragePoolId
                                saturation.ManifestAddress
                                (ManifestCounterFixtures.metadata ())

                        let replay = ManifestCounterFixtures.expectRemoved "Replay of a withheld removal at capacity" replayed

                        use _ = Assert.EnterMultipleScope()
                        Assert.That(replay.WasIdempotentReplay, Is.True, "A withheld removal replays after the restart.")
                        Assert.That(replay.OperationId, Is.EqualTo(saturation.FirstRemoval.OperationId))
                        Assert.That(replay.Intents, Is.EqualTo(saturation.FirstRemoval.Intents), "The replay keeps its original crossing intent.")

                        let! afterReplay = counter.Get(generateCorrelationId ())
                        ManifestCounterFixtures.assertSameAccounting "After the replay" saturation.Saturated afterReplay

                        let! confirmed = counter.CompleteRelationshipChange replayedOperationId (ManifestCounterFixtures.metadata ())

                        ManifestCounterFixtures.expectOk "Confirmation of the replayed removal" confirmed
                        |> ignore

                        let! afterConfirm = counter.Get(generateCorrelationId ())

                        let expectedAfterConfirm =
                            { saturation.Saturated with
                                PendingRemovals =
                                    saturation.Saturated.PendingRemovals
                                    |> List.filter (fun pending -> pending.OperationId <> replayedOperationId)
                            }

                        ManifestCounterFixtures.assertSameAccounting "After one confirmation" expectedAfterConfirm afterConfirm

                        let! confirmedAgain = counter.CompleteRelationshipChange replayedOperationId (ManifestCounterFixtures.metadata ())

                        let repeated = ManifestCounterFixtures.expectOk "Repeated confirmation" confirmedAgain
                        Assert.That(repeated.WasIdempotentReplay, Is.True, "A repeated confirmation changes nothing.")
                        let! afterRepeat = counter.Get(generateCorrelationId ())
                        ManifestCounterFixtures.assertSameAccounting "After the repeated confirmation" expectedAfterConfirm afterRepeat

                        let admittedOperationId = operation "remove"

                        let! admitted =
                            counter.RemoveTrackedReference
                                admittedOperationId
                                saturation.RepositoryId
                                saturation.StoragePoolId
                                saturation.ManifestAddress
                                (ManifestCounterFixtures.metadata ())

                        let admission = ManifestCounterFixtures.expectRemoved "New removal after one slot drained" admitted
                        Assert.That(admission.WasIdempotentReplay, Is.False, "The drained slot admits a new removal.")
                        let! afterAdmission = counter.Get(generateCorrelationId ())
                        Assert.That(afterAdmission.Count, Is.EqualTo(saturation.Saturated.Count - 1L))
                        Assert.That(afterAdmission.Revision, Is.EqualTo(saturation.Saturated.Revision + 1L))

                        Assert.That(
                            ManifestCounterFixtures.pendingOperationIds afterAdmission,
                            Is.EqualTo(
                                (ManifestCounterFixtures.pendingOperationIds expectedAfterConfirm)
                                @ [ admittedOperationId ]
                            ),
                            "Admission appends one entry and evicts none."
                        )
                    })
        }

/// Reads what the hosted silo stored, straight from the emulator's Cosmos container, and calls its grains through a real
/// Orleans client. Shared by the physical-deletion restart scenarios and #1160's expiry checks.
module HostedGrainProbes =
    open Grace.Types.ManifestContributionAccounting
    open Microsoft.Azure.Cosmos
    open Orleans
    open System.Text.Json
    open System.Threading.Tasks

    /// Bounds one read or call, so no single step can hang a test.
    let bounded (work: Task<'T>) = work.WaitAsync(TimeSpan.FromSeconds(30.0))

    /// Bounds one call that returns no value.
    let boundedAction (work: Task) = work.WaitAsync(TimeSpan.FromSeconds(30.0))

    /// Runs `useClient` with a real Orleans client connected to the hosted silo, and returns its result.
    let withClusterClientAsync (state: TestHostState) (useClient: IClusterClient -> Task<'T>) =
        task {
            let result = ref Unchecked.defaultof<'T>

            do!
                AspireTestHost.OrleansClient.withClientAsync state (fun client ->
                    task {
                        let! value = useClient client
                        result.Value <- value
                    }
                    :> Task)

            return result.Value
        }

    /// Reads whether one exact relationship is stored, from the emulator's Cosmos container.
    let relationshipPresentAsync (state: TestHostState) relationship =
        task {
            let key =
                match ExactRelationshipKey.create relationship with
                | Ok key -> key
                | Error error -> invalidOp error

            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            try
                let! _ =
                    bounded (
                        container.ReadItemAsync<JsonElement>(
                            key.ItemId,
                            PartitionKeyBuilder().Add(key.PartitionKey).Add("ExactRelationship").Add(key.ItemId).Build()
                        )
                    )

                return true
            with :? CosmosException as ex when ex.StatusCode = HttpStatusCode.NotFound ->
                return false
        }

    /// Waits up to `timeout` for one exact relationship to be present or absent, and reports whether it got there.
    let waitForRelationshipAsync state relationship (expectedPresent: bool) (timeout: TimeSpan) =
        task {
            let deadline = DateTime.UtcNow + timeout
            let! first = relationshipPresentAsync state relationship
            let mutable present = first

            while present <> expectedPresent && DateTime.UtcNow < deadline do
                do! Task.Delay(TimeSpan.FromMilliseconds(250.0))
                let! next = relationshipPresentAsync state relationship
                present <- next

            return present = expectedPresent
        }

    /// Holds the host's reminder-service lock while `work` runs, so its ReminderService delivers no Reminder until the
    /// test has delivered its own (#1220). The service runs only while it holds this lock, and retries each second.
    /// One client acquires, runs `work` and releases; once an acquire has been sent, release runs whatever happens, and
    /// a failure of `work` wins over a failed release. Release is holder-checked, so it changes nothing unless this
    /// holder holds the lock.
    let withReminderServicePausedAsync (state: TestHostState) (work: unit -> Task) =
        AspireTestHost.OrleansClient.withClientAsync state (fun client ->
            task {
                let reminderLock = client.GetGrain<Grace.Actors.Interfaces.IGlobalLockActor>(Grace.Actors.Constants.LockName.ReminderLock)
                let holder = $"physical-deletion-test-{Guid.NewGuid():N}"
                let acquireSent = ref false
                let acquired = ref false
                let failure = ref None

                try
                    let giveUpAt = DateTime.UtcNow.AddMinutes(2.0)

                    while not acquired.Value && DateTime.UtcNow < giveUpAt do
                        acquireSent.Value <- true
                        let! locked = reminderLock.AcquireLock(holder)
                        acquired.Value <- locked

                        if not locked then
                            do! Task.Delay(TimeSpan.FromSeconds(1.0))

                    Assert.That(acquired.Value, Is.True, "The reminder service's lock was not acquired.")
                    do! work ()
                with ex ->
                    failure.Value <- Some ex

                // The finally: release on the same client, before withClientAsync stops and disposes it. The lock has no
                // expiry, so release tries up to 3 times, 1 s apart, within 30 s in all. `releaseFailure` holds a fixed
                // name for the last failure: an exception's type name, or "Error" for a confirmed holder's Error answer.
                let releaseFailure = ref None

                if acquireSent.Value then
                    let releaseDeadline = DateTime.UtcNow.AddSeconds(30.0)
                    let timeLeft () = max TimeSpan.Zero (releaseDeadline - DateTime.UtcNow)
                    let attempts = ref 0
                    let finished = ref false
                    let faulted = ref false

                    while not finished.Value && attempts.Value < 3 && timeLeft () > TimeSpan.Zero do
                        attempts.Value <- attempts.Value + 1

                        try
                            let! released = reminderLock.ReleaseLock(holder).WaitAsync(timeLeft ())

                            finished.Value <- true

                            match released with
                            | Ok() -> releaseFailure.Value <- None
                            // An Error means this holder doesn't hold the lock (GlobalLock.Actor.fs:47-58). That's harmless
                            // unless this holder's acquire confirmed and no earlier attempt may have released it.
                            | Error _ when acquired.Value && not faulted.Value -> releaseFailure.Value <- Some "Error"
                            | Error _ -> releaseFailure.Value <- None
                        with ex ->
                            faulted.Value <- true
                            releaseFailure.Value <- Some(ex.GetType().Name)

                        if not finished.Value && attempts.Value < 3 then
                            do! Task.Delay(min (TimeSpan.FromSeconds(1.0)) (timeLeft ()))

                let releaseMessage = "The reminder service's lock was not released; later tests may see delayed Reminder processing."

                match failure.Value, releaseFailure.Value with
                | Some ex, releaseError ->
                    if releaseError.IsSome then
                        TestContext.Progress.WriteLine(releaseMessage)
                        TestContext.Progress.Flush()

                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()
                | None, Some failureName -> Assert.Fail($"{releaseMessage} ({failureName})")
                | None, None -> ()
            })

    /// What Cosmos holds for one DirectoryVersion grain: its stored events, or no events (cleared or never written).
    type StoredRecord =
        | Events of count: int
        | NoEvents of documents: int

    /// Reports whether a stored DirectoryVersion record holds no events.
    let isCleared record =
        match record with
        | NoEvents _ -> true
        | Events _ -> false

    /// Reads one DirectoryVersion grain's persisted record from its repository's partition, where DirectoryVersion state
    /// is stored, and counts its events. Strict reads reject unexpected state shapes.
    let readDirectoryVersionRecordAsync requireEventArray (state: TestHostState) (repositoryId: RepositoryId) (directoryVersionId: DirectoryVersionId) =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            let query =
                QueryDefinition("SELECT * FROM c WHERE c.PartitionKey = @scope AND c.PartitionKey2 = @grainType")
                    .WithParameter("@scope", string repositoryId)
                    .WithParameter("@grainType", Grace.Actors.Constants.StateName.DirectoryVersion)

            use iterator = container.GetItemQueryIterator<JsonElement>(query)

            let names = [ $"{directoryVersionId:N}"; $"{directoryVersionId:D}" ]

            let counts = ResizeArray<int>()

            while iterator.HasMoreResults do
                let! page = bounded (iterator.ReadNextAsync())

                page
                |> Seq.filter (fun document ->
                    let id = document.GetProperty("id").GetString()

                    names
                    |> List.exists (fun name -> id.Contains(name, StringComparison.OrdinalIgnoreCase)))
                |> Seq.map (fun document ->
                    match document.TryGetProperty "State" with
                    | true, stored when stored.ValueKind = JsonValueKind.Array -> stored.GetArrayLength()
                    | true, stored when stored.ValueKind = JsonValueKind.Null -> 0
                    | false, _ -> 0
                    | true, stored when requireEventArray ->
                        invalidOp $"DirectoryVersion {directoryVersionId}'s stored record has a {stored.ValueKind} State, not an event array."
                    | _ -> 0)
                |> counts.AddRange

            let events = Seq.sum counts
            return if events > 0 then Events events else NoEvents counts.Count
        }

/// #1157 physical deletion delivered through the production Reminder grain, interrupted before the shared restart and
/// retried after it by Grace.Server's own reminder service. Each scenario saves a root DirectoryVersion holding one
/// manifest, removes its reference root through the Reference's own physical-deletion reminder, and schedules the
/// DirectoryVersion's physical-deletion reminder a day out. Neither interruption defers that reminder, so the reminder
/// service cannot deliver it before the stopped-server edit makes it due.
///
/// - `LostOk`: the whole pass completes and answers Ok; a test-only decorator withholds that Ok from the delivering
///   caller, so the reminder stays stored, and the redelivery after the restart must change nothing.
/// - `FailsBetweenCounterDecrementAndEdgeRemoval`: the test stages a workflow record that refuses the DirectoryVersion's
///   own release workflow start. On a 1-to-0 crossing that start runs after the counter's durable decrement and pending
///   write and before the edge removal (`ReleaseManifestContribution`, then `EnsureAbsent`), so the real caller's turn
///   throws between the two. It is a fault inside that turn, not a process crash, and a release that does not cross
///   1 to 0 starts no workflow there. While Grace.Server is stopped, the original workflow record is put back.
module internal PhysicalDeletionRestartScenarios =
    open Grace.Actors.Interfaces
    open Grace.Types.ManifestContributionAccounting
    open Grace.Types.ManifestContributionWorkflow
    open Grace.Types.RepositoryContentCounter
    open Microsoft.Azure.Cosmos
    open Orleans
    open System.Text.Json
    open System.Threading.Tasks
    open HostedGrainProbes

    /// How the first physical-deletion pass is interrupted before the shared restart.
    type Interruption =
        | LostOk
        | FailsBetweenCounterDecrementAndEdgeRemoval

    /// Raised by the reply-loss boundary in place of the reply it withheld from the delivering caller.
    exception ReminderReplyLost of string

    /// Test-only decorator at the reply boundary between a reminder delivery and the Reminder grain. `Remind` runs to
    /// completion in the hosted silo; the boundary records the reply and raises `ReminderReplyLost` to the caller instead.
    type ReminderReplyLossBoundary(inner: IReminderActor) =
        let withheld = ResizeArray<Result<unit, GraceError>>()

        /// The replies the boundary withheld, in order.
        member _.WithheldReplies = List.ofSeq withheld

        interface IReminderActor with
            member _.Create reminder correlationId = inner.Create reminder correlationId
            member _.GetOrAdd reminder correlationId = inner.GetOrAdd reminder correlationId
            member _.Delete correlationId = inner.Delete correlationId
            member _.DeleteIfUnchanged delivered correlationId = inner.DeleteIfUnchanged delivered correlationId
            member _.Exists correlationId = inner.Exists correlationId
            member _.Get correlationId = inner.Get correlationId

            member _.Remind correlationId =
                task {
                    let! reply = inner.Remind correlationId
                    withheld.Add reply
                    return raise (ReminderReplyLost $"The reply to Remind {correlationId} was withheld at the test boundary.")
                }

    /// What a reminder delivery recorded, following the production reminder service: an `Ok` reply deletes the
    /// reminder, an error keeps it, and a lost reply records nothing.
    type DeliveryOutcome =
        | Completed
        | Kept of GraceError
        | ReplyLost

    /// Delivers one reminder the way `ReminderService` does.
    let private deliverAsync (reminder: IReminderActor) (correlationId: CorrelationId) =
        task {
            try
                match! (reminder.Remind correlationId).WaitAsync(TimeSpan.FromMinutes(2.0)) with
                | Ok() ->
                    do! boundedAction (reminder.Delete correlationId)
                    return Completed
                | Error error -> return Kept error
            with ReminderReplyLost _ ->
                return ReplyLost
        }

    /// Fails preparation with a plain exception, so the shared restart fixture keeps running and the scenario's own
    /// test reports the failure.
    let private require condition (message: string) =
        if not condition then
            invalidOp message

    /// Everything the interrupted pass left, read before the restart.
    type Prepared =
        {
            Interruption: Interruption
            RepositoryId: RepositoryId
            DirectoryVersionId: DirectoryVersionId
            Edge: DirectoryVersionManifestRelationship
            /// The workflow operation id the DirectoryVersion's release uses (`StartManifestReleaseWorkflow`).
            ReleaseWorkflowOperationId: string
            ReminderId: ReminderId
            ReminderTimeAsCreated: Instant
            Outcome: DeliveryOutcome
            WithheldReplies: Result<unit, GraceError> list
            RecordBeforePass: StoredRecord
            CounterBeforePass: RepositoryContentCounterDto
            /// The manifest's workflow as the save left it; the stopped-server edit restores it in the fault scenario.
            WorkflowBeforePass: ManifestContributionWorkflowDto
            StagedWorkflow: ManifestContributionWorkflowDto option
            CounterAfterPass: RepositoryContentCounterDto
            EdgePresentAfterPass: bool
            WorkflowAfterPass: ManifestContributionWorkflowDto
            RecordAfterPass: StoredRecord
            ReminderAfterPass: ReminderDto
            InterveningAddOperationId: RepositoryContentCounterOperationId
            CounterAfterInterveningAdd: RepositoryContentCounterDto
        }

    /// The prepared scenario or the exception that stopped it, and the outcome of its stopped-server edit.
    type Context = { Prepared: Result<Prepared, exn>; mutable StoppedEdit: Result<unit, exn> option }

    /// Saves the root, removes its reference root, runs the interrupted pass, and adds a new holder of the manifest.
    let prepareAsync (interruption: Interruption) =
        task {
            try
                let! state = AspireTestHost.startAsync testUserId
                let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "restart-physical-deletion"
                let repositoryGuid = Guid.Parse repositoryId
                let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
                let mainBranch = branches |> Seq.head

                let enableSave = Parameters.Branch.EnableFeatureParameters()
                enableSave.OwnerId <- ownerId
                enableSave.OrganizationId <- organizationId
                enableSave.RepositoryId <- repositoryId
                enableSave.BranchId <- string mainBranch.BranchId
                enableSave.Enabled <- true
                enableSave.CorrelationId <- generateCorrelationId ()
                let! enableResponse = Client.PostAsync("/branch/enableSave", createJsonContent enableSave)
                let! _ = RestartDurabilityHelpers.requireOkAsync enableResponse

                let! uploadCorrelationId, uploadSessionId, _, manifest =
                    RestartDurabilityHelpers.createConfirmedUploadSessionWithFirstByteAsync repositoryId 61uy

                let! _ = RestartDurabilityHelpers.finalizeManifestUploadAsync repositoryId uploadCorrelationId uploadSessionId manifest

                let fileVersion =
                    FileVersion.CreateWithHashes
                        (RelativePath(RestartDurabilityHelpers.exactUploadScope uploadSessionId))
                        (Sha256Hash(String.replicate 64 "c"))
                        (Blake3Hash manifest.FileContentHash)
                        String.Empty
                        true
                        manifest.Size

                fileVersion.ContentReference <- FileContentReference.FileManifest manifest
                let root = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath Constants.RootDirectoryPath) fileVersion
                do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ root ]

                let referenceId = Guid.NewGuid()
                let save = Parameters.Branch.CreateReferenceParameters()
                save.OwnerId <- ownerId
                save.OrganizationId <- organizationId
                save.RepositoryId <- repositoryId
                save.BranchId <- string mainBranch.BranchId
                save.ReferenceId <- referenceId
                save.DirectoryVersionId <- root.DirectoryVersionId
                save.Sha256Hash <- root.Sha256Hash
                save.Message <- "#1157 physical deletion restart save"
                save.CorrelationId <- generateCorrelationId ()
                let! saveResponse = Client.PostAsync("/branch/save", createJsonContent save)
                let! _ = RestartDurabilityHelpers.requireOkAsync saveResponse

                let edge: DirectoryVersionManifestRelationship =
                    {
                        RepositoryId = repositoryGuid
                        StoragePoolId = manifest.StoragePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = root.DirectoryVersionId
                    }

                let referenceRoot =
                    ExactRelationship.ReferenceRoot
                        { RepositoryId = repositoryGuid; RootDirectoryVersionId = root.DirectoryVersionId; ReferenceId = referenceId }

                let! rootWritten = waitForRelationshipAsync state referenceRoot true (TimeSpan.FromSeconds(60.0))
                require rootWritten "The save did not write the reference-root edge within 60 seconds."
                let! edgeWritten = waitForRelationshipAsync state (ExactRelationship.DirectoryVersionManifest edge) true (TimeSpan.FromSeconds(60.0))
                require edgeWritten "The save did not write the manifest edge within 60 seconds."
                let! recordBeforePass = readDirectoryVersionRecordAsync false state repositoryGuid root.DirectoryVersionId

                require
                    (match recordBeforePass with
                     | Events _ -> true
                     | NoEvents _ -> false)
                    $"The saved DirectoryVersion has no persisted events: {recordBeforePass}."

                let releaseWorkflowOperationId = $"directory-version:{root.DirectoryVersionId:N}:{manifest.StoragePoolId}:{manifest.ManifestAddress}:release"

                let farFuture = getCurrentInstant().Plus(Duration.FromDays(1.0))

                return!
                    withClusterClientAsync state (fun client ->
                        task {
                            let counter =
                                client.GetGrain<IRepositoryContentCounterActor>(
                                    Grace.Actors.RepositoryContentCounter.primaryKey repositoryGuid manifest.StoragePoolId manifest.ManifestAddress
                                )

                            let workflow =
                                client.GetGrain<IManifestContributionWorkflowActor>(
                                    Grace.Actors.ManifestContributionWorkflow.primaryKey repositoryGuid manifest.StoragePoolId manifest.ManifestAddress
                                )

                            let getCounterAsync () = bounded (counter.Get(generateCorrelationId ()))
                            let getWorkflowAsync () = bounded (workflow.Get(generateCorrelationId ()))

                            // The save's own increment workflow finishes before the scenario reads or stages the record.
                            let workflowDeadline = DateTime.UtcNow.AddSeconds(60.0)
                            let! firstWorkflow = getWorkflowAsync ()
                            let mutable workflowBeforePass = firstWorkflow

                            while workflowBeforePass.LifecycleState
                                  <> ManifestContributionWorkflowLifecycleState.Completed
                                  && DateTime.UtcNow < workflowDeadline do
                                do! Task.Delay(TimeSpan.FromMilliseconds(250.0))
                                let! nextWorkflow = getWorkflowAsync ()
                                workflowBeforePass <- nextWorkflow

                            require
                                (workflowBeforePass.LifecycleState = ManifestContributionWorkflowLifecycleState.Completed)
                                $"The save's manifest workflow did not complete within 60 seconds: {serialize workflowBeforePass}"

                            let! counterBeforePass = getCounterAsync ()
                            require (counterBeforePass.Count = 1L) $"The save should leave one holder; the counter has {counterBeforePass.Count}."

                            // The root's reclaim reminder, under the id the Save's expiry hands off to, due a day out so
                            // only this test delivers it before the restart. The expiry's hand-off keeps a reminder
                            // already stored under that id, so the scenario runs the DirectoryVersion's pass itself.
                            let reminderId = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid referenceId root.DirectoryVersionId
                            let correlationId = generateCorrelationId ()

                            let reminder =
                                ReminderDto.CreateWithId
                                    reminderId
                                    Grace.Actors.Constants.ActorName.DirectoryVersion
                                    $"directoryversion/{root.DirectoryVersionId:N}"
                                    (Guid.Parse ownerId)
                                    (Guid.Parse organizationId)
                                    repositoryGuid
                                    ReminderTypes.PhysicalDeletion
                                    farFuture
                                    (ReminderState.DirectoryVersionPhysicalDeletion(
                                        { DeleteReason = "restart-physical-deletion"; CorrelationId = correlationId; ReclaimPosition = 0 }
                                        : Grace.Types.DirectoryVersion.PhysicalDeletionReminderState
                                    ))
                                    correlationId

                            let reminderActor = client.GetGrain<IReminderActor>(reminderId)
                            do! boundedAction (reminderActor.Create reminder correlationId)

                            // The Save's automatic expiry, fired now, deletes the Reference and its reference-root edge, so
                            // nothing points at the root any more, and hands the root to reclaim. A physical-deletion
                            // reminder under any other id comes only from a logical delete, and the Reference keeps itself
                            // when that delete isn't stored.
                            let referenceReminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryGuid referenceId
                            let referenceCorrelationId = generateCorrelationId ()

                            let referenceReminder =
                                ReminderDto.CreateWithId
                                    referenceReminderId
                                    Grace.Actors.Constants.ActorName.Reference
                                    $"reference/{referenceId:N}"
                                    (Guid.Parse ownerId)
                                    (Guid.Parse organizationId)
                                    repositoryGuid
                                    ReminderTypes.PhysicalDeletion
                                    farFuture
                                    (ReminderState.ReferencePhysicalDeletion(
                                        {
                                            RepositoryId = repositoryGuid
                                            BranchId = mainBranch.BranchId
                                            DirectoryVersionId = root.DirectoryVersionId
                                            Sha256Hash = root.Sha256Hash
                                            Blake3Hash = root.Blake3Hash
                                            DeleteReason = "restart-physical-deletion"
                                            CorrelationId = referenceCorrelationId
                                        }
                                        : Reference.PhysicalDeletionReminderState
                                    ))
                                    referenceCorrelationId

                            let referenceReminderActor = client.GetGrain<IReminderActor>(referenceReminderId)
                            do! boundedAction (referenceReminderActor.Create referenceReminder referenceCorrelationId)
                            let! referenceOutcome = deliverAsync referenceReminderActor referenceCorrelationId
                            require (referenceOutcome = Completed) $"The reference's physical deletion did not complete: {referenceOutcome}."
                            let! rootGone = waitForRelationshipAsync state referenceRoot false (TimeSpan.FromSeconds(30.0))
                            require rootGone "The reference-root edge is still present after the reference's physical deletion."

                            // The fault: the DirectoryVersion's own release operation id with a different counter revision.
                            // `Handle` writes the record without applying any range, and the real start is then refused as
                            // the same operation id with a different payload.
                            let! stagedWorkflow =
                                match interruption with
                                | LostOk -> Task.FromResult None
                                | FailsBetweenCounterDecrementAndEdgeRemoval ->
                                    task {
                                        let ranges =
                                            manifest.Blocks
                                            |> Seq.distinctBy (fun block -> block.Address)
                                            |> Seq.map (fun block ->
                                                ({ StoragePoolId = manifest.StoragePoolId; ContentBlockAddress = block.Address }
                                                : ManifestContributionWorkflowRange))
                                            |> Seq.toArray

                                        let! staged =
                                            bounded (
                                                workflow.Handle
                                                    (ManifestContributionWorkflowCommand.Start(
                                                        releaseWorkflowOperationId,
                                                        repositoryGuid,
                                                        manifest.StoragePoolId,
                                                        manifest.ManifestAddress,
                                                        ManifestContributionDirection.Decrement,
                                                        ranges,
                                                        counterBeforePass.Revision + 1000L
                                                    ))
                                                    (ManifestCounterFixtures.metadata ())
                                            )

                                        require (Result.isOk staged) $"The conflicting workflow record was not staged: {staged}."
                                        let! stagedRecord = getWorkflowAsync ()
                                        return Some stagedRecord
                                    }

                            let! asCreated = bounded (reminderActor.Get correlationId)

                            require
                                (asCreated.ReminderId = reminderId
                                 && asCreated.CorrelationId = correlationId
                                 && asCreated.ReminderTime > getCurrentInstant ())
                                $"The expiry's hand-off replaced the root's reclaim reminder: {serialize asCreated}."

                            let boundary = ReminderReplyLossBoundary(reminderActor)

                            let! outcome =
                                match interruption with
                                | LostOk -> deliverAsync boundary correlationId
                                | FailsBetweenCounterDecrementAndEdgeRemoval -> deliverAsync reminderActor correlationId

                            let! counterAfterPass = getCounterAsync ()
                            let! edgePresentAfterPass = relationshipPresentAsync state (ExactRelationship.DirectoryVersionManifest edge)
                            let! workflowAfterPass = getWorkflowAsync ()
                            let! recordAfterPass = readDirectoryVersionRecordAsync false state repositoryGuid root.DirectoryVersionId
                            let! reminderAfterPass = bounded (reminderActor.Get correlationId)

                            // A new holder reaches the same manifest between the interrupted pass and its retry.
                            let interveningAddOperationId =
                                ManifestCounterFixtures.holderOperationId (Guid.NewGuid()) manifest.StoragePoolId manifest.ManifestAddress "add"

                            let! interveningAdd =
                                bounded (
                                    counter.Handle
                                        (RepositoryContentCounterCommand.AddReference(
                                            interveningAddOperationId,
                                            repositoryGuid,
                                            manifest.StoragePoolId,
                                            manifest.ManifestAddress,
                                            manifest.Size
                                        ))
                                        (ManifestCounterFixtures.metadata ())
                                )

                            require (Result.isOk interveningAdd) "The intervening add on the manifest was not applied."
                            let! counterAfterInterveningAdd = getCounterAsync ()

                            return
                                {
                                    Prepared =
                                        Ok
                                            {
                                                Interruption = interruption
                                                RepositoryId = repositoryGuid
                                                DirectoryVersionId = root.DirectoryVersionId
                                                Edge = edge
                                                ReleaseWorkflowOperationId = releaseWorkflowOperationId
                                                ReminderId = reminderId
                                                ReminderTimeAsCreated = asCreated.ReminderTime
                                                Outcome = outcome
                                                WithheldReplies = boundary.WithheldReplies
                                                RecordBeforePass = recordBeforePass
                                                CounterBeforePass = counterBeforePass
                                                WorkflowBeforePass = workflowBeforePass
                                                StagedWorkflow = stagedWorkflow
                                                CounterAfterPass = counterAfterPass
                                                EdgePresentAfterPass = edgePresentAfterPass
                                                WorkflowAfterPass = workflowAfterPass
                                                RecordAfterPass = recordAfterPass
                                                ReminderAfterPass = reminderAfterPass
                                                InterveningAddOperationId = interveningAddOperationId
                                                CounterAfterInterveningAdd = counterAfterInterveningAdd
                                            }
                                    StoppedEdit = None
                                }
                        })
            with ex ->
                return { Prepared = Error ex; StoppedEdit = None }
        }

    /// While Grace.Server is stopped: in the fault scenario, puts back the workflow record the save left; in both, makes
    /// the reminder due so the reminder service delivers it after the restart. Never raises; the outcome is kept for the
    /// scenario's own test. `state` is captured before the restart: the restart holds the shared host lock while this
    /// runs, so nothing here may call `AspireTestHost.startAsync` or any other lock-taking host function.
    let prepareWhileStoppedAsync (state: TestHostState) (context: Context) =
        task {
            match context.Prepared with
            | Error _ -> ()
            | Ok prepared ->
                try
                    match prepared.Interruption with
                    | LostOk -> ()
                    | FailsBetweenCounterDecrementAndEdgeRemoval ->
                        let! _ =
                            LibraryActorSnapshots.rewriteFrom<ManifestContributionWorkflowDto>
                                state
                                state.CosmosContainerName
                                Grace.Actors.Constants.StateName.ManifestContributionWorkflow
                                (fun workflow ->
                                    not (isNull (box workflow))
                                    && workflow.RepositoryId = prepared.RepositoryId
                                    && workflow.ManifestAddress = prepared.Edge.ManifestAddress)
                                (fun _ -> prepared.WorkflowBeforePass)
                                $"the staged workflow record for manifest {prepared.Edge.ManifestAddress}"

                        ()

                    let due = getCurrentInstant().Minus(Duration.FromMinutes(1.0))

                    let! _ =
                        LibraryActorSnapshots.rewriteFrom<ReminderWrapper>
                            state
                            state.CosmosContainerName
                            Grace.Actors.Constants.StateName.Reminder
                            (fun wrapper ->
                                not (isNull (box wrapper))
                                && not (isNull (box wrapper.Reminder))
                                && wrapper.Reminder.ReminderId = prepared.ReminderId)
                            (fun wrapper ->
                                let next = ReminderWrapper()
                                next.Reminder <- { wrapper.Reminder with ReminderTime = due }
                                next)
                            $"the due time of reminder {prepared.ReminderId}"

                    context.StoppedEdit <- Some(Ok())
                with ex ->
                    context.StoppedEdit <- Some(Error ex)
        }

    /// Requires the manifest's workflow to be the DirectoryVersion's release, started at the 1-to-0 crossing's revision.
    let private assertReleaseWorkflow description (prepared: Prepared) (workflow: ManifestContributionWorkflowDto) =
        Assert.That(
            workflow.StartOperationId,
            Is.EqualTo(Some prepared.ReleaseWorkflowOperationId),
            $"{description}: the DirectoryVersion's release started the workflow."
        )

        Assert.That(workflow.Direction, Is.EqualTo ManifestContributionDirection.Decrement, $"{description}: the workflow decrements.")

        Assert.That(
            workflow.CounterRevision,
            Is.EqualTo(prepared.CounterBeforePass.Revision + 1L),
            $"{description}: the workflow carries the revision of the 1-to-0 crossing."
        )

    /// Checks the interrupted pass, waits for Grace.Server's reminder service to retry it after the restart, and checks
    /// that the manifest was released exactly once, the intervening add kept, and the DirectoryVersion's record cleared.
    let verifyAfterRestartAsync (context: Context) =
        task {
            let prepared =
                match context.Prepared with
                | Ok prepared -> prepared
                | Error ex ->
                    Assert.Fail($"Preparing the physical-deletion restart scenario failed before the restart: {ex}")
                    Unchecked.defaultof<Prepared>

            let! state = AspireTestHost.startAsync testUserId
            let before = prepared.CounterBeforePass
            let releaseOperationId = Grace.Actors.DirectoryVersion.manifestReleaseOperationId prepared.Edge

            let crossing =
                {
                    OperationId = releaseOperationId
                    Operation = RepositoryContentCounterChangeOperation.Removed
                    PreviousCount = 1L
                    CurrentCount = 0L
                    Revision = before.Revision + 1L
                }

            // The interrupted pass, observed before the restart. The outcome under test is checked first, and before the
            // stopped-server edit's own result, so a pass that was not interrupted fails here rather than on that edit.
            do!
                task {
                    use _ = Assert.EnterMultipleScope()

                    match prepared.Interruption with
                    | LostOk ->
                        Assert.That(prepared.Outcome, Is.EqualTo ReplyLost, "The delivering caller saw a lost reply.")

                        Assert.That(
                            prepared.WithheldReplies,
                            Is.EqualTo([ Ok() ]: Result<unit, GraceError> list),
                            "The pass answered Ok, and the boundary withheld it."
                        )

                        Assert.That(prepared.CounterAfterPass.PendingRemovals, Is.Empty, "The pass confirmed its release.")
                        Assert.That(prepared.EdgePresentAfterPass, Is.False, "The pass removed the manifest edge.")
                        assertReleaseWorkflow "After the pass" prepared prepared.WorkflowAfterPass
                        Assert.That(isCleared prepared.RecordAfterPass, Is.True, $"The pass cleared the DirectoryVersion's record: {prepared.RecordAfterPass}.")
                    | FailsBetweenCounterDecrementAndEdgeRemoval ->
                        match prepared.Outcome with
                        | Kept error ->
                            Assert.That(error.Error, Is.EqualTo "Failed to execute reminder.", "The DirectoryVersion's turn threw.")

                            match error.Properties.TryGetValue "exception" with
                            | true, details ->
                                Assert.That(string details, Does.Contain "already used with a different payload", "The workflow refused the release's start.")
                            | _ -> Assert.Fail("The failed delivery carries no exception details.")
                        | other -> Assert.Fail($"Expected the pass to fail, got {other}.")

                        Assert.That(
                            ManifestCounterFixtures.pendingOperationIds prepared.CounterAfterPass,
                            Is.EqualTo [ releaseOperationId ],
                            "The decrement is durable and its pending entry unconfirmed."
                        )

                        Assert.That(
                            ManifestCounterFixtures.pendingOperationIds prepared.CounterAfterInterveningAdd,
                            Is.EqualTo [ releaseOperationId ],
                            "The release's pending entry is still the only one after the intervening add."
                        )

                        Assert.That(prepared.EdgePresentAfterPass, Is.True, "The pass stopped before removing the manifest edge.")
                        Assert.That(Some prepared.WorkflowAfterPass, Is.EqualTo prepared.StagedWorkflow, "The refused start changed no workflow state.")
                        Assert.That(isCleared prepared.RecordAfterPass, Is.False, "The DirectoryVersion's record was not cleared.")

                    Assert.That(isCleared prepared.RecordBeforePass, Is.False, "The saved DirectoryVersion had persisted events before the pass.")
                    Assert.That(prepared.CounterAfterPass.Count, Is.EqualTo 0L, "The pass released the only holder.")
                    Assert.That(prepared.CounterAfterPass.Revision, Is.EqualTo(before.Revision + 1L), "The release moved the revision once.")

                    Assert.That(
                        prepared.CounterAfterPass.LastCompletedChange,
                        Is.EqualTo(Some crossing),
                        "The release is the DirectoryVersion's own 1-to-0 crossing."
                    )

                    Assert.That(prepared.ReminderAfterPass.ReminderId, Is.EqualTo prepared.ReminderId, "The reminder is still stored.")

                    Assert.That(
                        prepared.ReminderAfterPass.ReminderTime,
                        Is.EqualTo prepared.ReminderTimeAsCreated,
                        "The reminder was not deferred, so the reminder service could not deliver it before the stopped-server edit."
                    )

                    Assert.That(prepared.CounterAfterInterveningAdd.Count, Is.EqualTo 1L, "The intervening add holds the manifest again.")

                    Assert.That(
                        prepared.CounterAfterInterveningAdd.LastCompletedChange
                        |> Option.map (fun change -> change.OperationId),
                        Is.EqualTo(Some prepared.InterveningAddOperationId),
                        "The intervening add is the counter's last change."
                    )
                }

            match context.StoppedEdit with
            | Some(Ok()) -> ()
            | Some(Error ex) -> Assert.Fail($"The stopped-server edit failed: {ex}")
            | None -> Assert.Fail("The stopped-server edit did not run.")

            // The retry is Grace.Server's own reminder service, which polls every five seconds in hosted runs and deletes a
            // reminder only when its delivery answers Ok. Waits at most four minutes; each check is bounded by the time
            // left, at least one second, so the wait can overrun by at most one poll delay plus one second.
            let! retryCompleted, counterFinal, workflowFinal =
                withClusterClientAsync state (fun client ->
                    task {
                        let reminderActor = client.GetGrain<IReminderActor>(prepared.ReminderId)
                        let deadline = DateTime.UtcNow.AddMinutes(4.0)

                        /// Bounds one existence check to the time left before the deadline.
                        let existsAsync () =
                            let remaining = (deadline - DateTime.UtcNow).TotalSeconds

                            reminderActor.Exists(generateCorrelationId ()).WaitAsync(TimeSpan.FromSeconds(Math.Clamp(remaining, 1.0, 30.0)))

                        let! first = existsAsync ()
                        let mutable exists = first

                        while exists && DateTime.UtcNow < deadline do
                            do! Task.Delay(TimeSpan.FromSeconds(2.0))
                            let! next = existsAsync ()
                            exists <- next

                        let edge = prepared.Edge

                        let! counter =
                            bounded (
                                client
                                    .GetGrain<IRepositoryContentCounterActor>(
                                        Grace.Actors.RepositoryContentCounter.primaryKey prepared.RepositoryId edge.StoragePoolId edge.ManifestAddress
                                    )
                                    .Get(generateCorrelationId ())
                            )

                        let! workflow =
                            bounded (
                                client
                                    .GetGrain<IManifestContributionWorkflowActor>(
                                        Grace.Actors.ManifestContributionWorkflow.primaryKey prepared.RepositoryId edge.StoragePoolId edge.ManifestAddress
                                    )
                                    .Get(generateCorrelationId ())
                            )

                        return not exists, counter, workflow
                    })

            let! edgePresentFinal = relationshipPresentAsync state (ExactRelationship.DirectoryVersionManifest prepared.Edge)
            let! recordFinal = readDirectoryVersionRecordAsync false state prepared.RepositoryId prepared.DirectoryVersionId

            // After the retry: no second decrement, the intervening add kept, the pending entry confirmed, the edge gone,
            // the workflow the DirectoryVersion's release, the record cleared, and the reminder deleted.
            do!
                task {
                    use _ = Assert.EnterMultipleScope()

                    Assert.That(
                        retryCompleted,
                        Is.True,
                        $"The reminder service's retry did not complete within four minutes. Counter: {serialize counterFinal}"
                    )

                    Assert.That(counterFinal.Count, Is.EqualTo 1L, "No second decrement: the intervening add still holds the manifest.")

                    ManifestCounterFixtures.assertSameAccounting
                        "After the retry"
                        { prepared.CounterAfterInterveningAdd with PendingRemovals = [] }
                        counterFinal

                    Assert.That(edgePresentFinal, Is.False, "The manifest edge is gone.")
                    assertReleaseWorkflow "After the retry" prepared workflowFinal
                    Assert.That(isCleared recordFinal, Is.True, $"The DirectoryVersion's persisted record is cleared: {recordFinal}.")
                }
        }

/// Exercises continuation and eligibility independently of emulator page boundaries.
type MigratedLookupTests() =
    /// A continuation can precede a hit or run out without returning any rows.
    [<Test>]
    member _.TopOneReadsThroughEmptyPages() =
        task {
            for pages, expected in [ [ []; [ "match" ]; [ "unused" ] ], Some "match"; [ []; [] ], None ] do
                let pending = Collections.Generic.Queue<string list>(pages)

                let! actual =
                    Grace.Actors.Services.firstQueryRow (fun () -> pending.Count > 0) (fun () ->
                        System.Threading.Tasks.Task.FromResult(pending.Dequeue() :> seq<string>))

                Assert.That(actual, Is.EqualTo(expected))
                Assert.That(pages.Length - pending.Count, Is.EqualTo(2))
        }

    /// A failed continuation must never return even a previously populated accumulator.
    [<TestCase(0)>]
    [<TestCase(1)>]
    member _.IncompleteValidationReadFails(successfulPages: int) =
        task {
            let mutable reads = 0

            /// Supply a finite sequence ending in a timeout.
            let read () =
                reads <- reads + 1

                if reads > successfulPages then
                    System.Threading.Tasks.Task.FromException<int list>(TimeoutException())
                else
                    System.Threading.Tasks.Task.FromResult([ 1 ])

            try
                let! _ = Grace.Actors.Services.foldValidationPages (fun () -> reads <= successfulPages) read List.append []
                Assert.Fail("A partial read returned successfully.")
            with :? TimeoutException ->
                Assert.That(reads, Is.EqualTo(successfulPages + 1))
        }

    /// Empty continuations and successful empty exhaustion are ordinary results.
    [<Test>]
    member _.EmptyValidationPagesComplete() =
        task {
            let pages = Collections.Generic.Queue<int list>([ []; [] ])

            let! rows =
                Grace.Actors.Services.foldValidationPages
                    (fun () -> pages.Count > 0)
                    (fun () -> System.Threading.Tasks.Task.FromResult(pages.Dequeue()))
                    List.append
                    []

            Assert.That(rows, Is.Empty)
            Assert.That(pages.Count, Is.Zero)
        }

    /// Deleted and unrelated sets consume no space. Matching ties are deterministic.
    [<Test>]
    member _.EligibleValidationSetsSurvivePageBoundaries() =
        let first, second = Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-000000000002")
        let branch = Guid.NewGuid()
        let live = { Validation.ValidationSetDto.Default with ValidationSetId = first; TargetBranchId = branch }
        let select = Grace.Actors.Services.collectValidationSets (fun dto -> dto.TargetBranchId = branch)
        let unrelated = { live with TargetBranchId = Guid.NewGuid(); CreatedAt = SystemClock.Instance.GetCurrentInstant() }

        let previous =
            select
                []
                ({ live with DeletedAt = Some unrelated.CreatedAt }
                 :: List.replicate 500 unrelated)

        Assert.That(previous, Is.Empty)

        let actual = select (select previous [ { live with ValidationSetId = second } ]) [ live ]

        Assert.That(
            actual
            |> Grace.Actors.Services.orderValidationSets
            |> List.map (fun dto -> dto.ValidationSetId),
            Is.EqualTo([ first; second ])
        )

        let matches = [ for _ in 1..501 -> { live with ValidationSetId = Guid.NewGuid() } ]

        Assert.That(select [] matches |> List.length, Is.EqualTo(501))

    /// A populated projection must belong to the requested grain and query scope.
    [<Test>]
    member _.ValidationPageRejectsUnusableOrMismatchedState() =
        task {
            let repository, id, promotion = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

            let page = [ Grace.Actors.Services.ActorIdValue(id = string id) ]

            /// Exercise the same page boundary as the actor-backed readers.
            let reject matches row =
                task {
                    try
                        let! _ = Grace.Actors.Services.loadValidationPage matches (fun _ -> System.Threading.Tasks.Task.FromResult(Some row)) page
                        Assert.Fail("Invalid state reached aggregation.")
                    with :? InvalidOperationException ->
                        ()
                }

            let setMatches = Grace.Actors.Services.matchesValidationSet repository
            let resultMatches = Grace.Actors.Services.matchesValidationResult repository promotion 1
            do! reject setMatches Validation.ValidationSetDto.Default
            do! reject resultMatches Validation.ValidationResultDto.Default
            let live = { Validation.ValidationSetDto.Default with RepositoryId = repository; ValidationSetId = id; TargetBranchId = Guid.NewGuid() }

            let result =
                { Validation.ValidationResultDto.Default with
                    RepositoryId = repository
                    ValidationResultId = id
                    PromotionSetId = Some promotion
                    StepsComputationAttempt = Some 1
                    ValidationName = "build"
                    ValidationVersion = "1"
                }

            do! reject setMatches { live with ValidationSetId = Guid.NewGuid() }
            do! reject setMatches { live with RepositoryId = Guid.NewGuid() }
            do! reject setMatches { live with TargetBranchId = Guid.Empty }
            do! reject resultMatches { result with ValidationResultId = Guid.NewGuid() }
            do! reject resultMatches { result with RepositoryId = Guid.NewGuid() }
            do! reject resultMatches { result with PromotionSetId = Some(Guid.NewGuid()) }
            do! reject resultMatches { result with StepsComputationAttempt = Some 2 }
        }

    /// A complete result page retains entries already accepted by the write contract.
    [<TestCase(" ", "1")>]
    [<TestCase("build", " ")>]
    member _.ValidationPagePreservesAcceptedResultNamesAndVersions(name: string, version: string) =
        task {
            let repository, id, promotion = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()

            let row =
                { Validation.ValidationResultDto.Default with
                    RepositoryId = repository
                    ValidationResultId = id
                    PromotionSetId = Some promotion
                    StepsComputationAttempt = Some 1
                    ValidationName = name
                    ValidationVersion = version
                }

            let matches = Grace.Actors.Services.matchesValidationResult repository promotion 1
            let load _ = System.Threading.Tasks.Task.FromResult(Some row)

            let page = [ Grace.Actors.Services.ActorIdValue(id = string id) ]

            let! actual = Grace.Actors.Services.loadValidationPage matches load page
            Assert.That(actual, Is.EqualTo([ row ]))
        }

    /// Each projected id is loaded once. Repeated requirements take one slot across pages.
    [<Test>]
    member _.ValidationReadsScaleWithProjectedIds() =
        task {
            let repository = Guid.NewGuid()
            let branch = Guid.NewGuid()

            let requirement: Validation.Validation =
                { Name = "build"; Version = "1"; RequiredForApply = true; ExecutionMode = Validation.ValidationExecutionMode.AsyncCallback }

            let ids = [ for _ in 1..501 -> Guid.NewGuid() ]
            let pages = Collections.Generic.Queue<_>(ids |> List.chunkBySize 100)
            let calls = Collections.Concurrent.ConcurrentBag<Guid>()

            /// Resolve a synthetic live set without accessing a store.
            let load id =
                calls.Add id

                System.Threading.Tasks.Task.FromResult(
                    Some
                        { Validation.ValidationSetDto.Default with
                            RepositoryId = repository
                            ValidationSetId = id
                            TargetBranchId = branch
                            Validations = [ requirement ]
                        }
                )

            /// Supply one projection page per read.
            let read () =
                let page =
                    pages.Dequeue()
                    |> List.map (fun id -> Grace.Actors.Services.ActorIdValue(id = string id))

                Grace.Actors.Services.loadValidationPage (Grace.Actors.Services.matchesValidationSet repository) load page

            let mutable reads = 0

            let! requirements =
                Grace.Actors.Services.foldValidationPages
                    (fun () -> pages.Count > 0)
                    (fun () ->
                        reads <- reads + 1
                        read ())
                    (Grace.Actors.Services.collectRequirements branch)
                    []

            Assert.That(reads, Is.EqualTo(6))
            Assert.That(calls.ToArray(), Is.EquivalentTo(ids))
            Assert.That(requirements |> List.map (fun (_, _, v) -> v), Is.EqualTo([ requirement ]))
        }

    /// Only a pass on the requested attempt discharges a requirement, even across many later results.
    [<Test>]
    member _.AnyMatchingPassSurvivesLaterResults() =
        let promotion = Guid.NewGuid()
        let template = Validation.ValidationResultDto.Default

        let required: Validation.Validation =
            { Name = "Build"; Version = "V1"; ExecutionMode = Validation.ValidationExecutionMode.AsyncCallback; RequiredForApply = true }

        let passing =
            { template with
                PromotionSetId = Some promotion
                StepsComputationAttempt = Some 2
                ValidationName = "build"
                ValidationVersion = "v1"
                Output = { template.Output with Status = Validation.ValidationStatus.Pass }
            }

        let check = Grace.Actors.Services.remainingValidations promotion 2

        let others =
            [
                { passing with StepsComputationAttempt = Some 1 }
                { passing with PromotionSetId = Some(Guid.NewGuid()) }
                { passing with ValidationVersion = "v2" }
                { passing with Output = { passing.Output with Status = Validation.ValidationStatus.Fail } }
            ]

        let additional = { required with Name = "Package" }
        let pending = check [ required; additional ] others
        Assert.That(pending, Is.EqualTo([ required; additional ]))
        let later = List.replicate 100 { passing with ValidationName = "lint"; CreatedAt = SystemClock.Instance.GetCurrentInstant() }

        let actual =
            [ 1..50 ]
            |> List.fold (fun state _ -> check state later) (check pending [ passing ])

        Assert.That(actual, Is.EqualTo([ additional ]))

        Assert.That(check actual [ { passing with ValidationName = "Package" } ], Is.Empty)

/// #1401 15A: a reclaim that stopped at its limit continues after a Server restart from the position its reminder
/// saved. A Save's `wide` directory holds one file and 100 child links: 101 items, so its reclaim walks 202 positions
/// (101 to work through, 101 to verify) over three deliveries at the default limit of 100. One child, `shared`, is also
/// reached by a live Checkpoint. Before the restart the test delivers `wide`'s reminder once itself: that delivery
/// releases the file and unlinks 99 children, the reminder saves position 100, and the test moves it a day out so the
/// reminder service can't deliver it. While Grace.Server is stopped the reminder is made due, its position kept. After
/// the restart the reminder service delivers it from 100, saves 200, and its third delivery clears `wide`.
module internal WideReclaimRestartScenario =
    open Grace.Actors.Interfaces
    open Grace.Types.ManifestContributionAccounting
    open Orleans
    open System.Collections.Generic
    open System.Text.Json
    open System.Threading.Tasks
    open HostedGrainProbes

    /// Fails preparation with a plain exception, so the shared restart fixture keeps running and this scenario's own
    /// test reports the failure.
    let private require condition (message: string) =
        if not condition then
            invalidOp message

    /// What the tree and the first delivery left, read before the restart.
    type Prepared =
        {
            RepositoryId: string
            Wide: DirectoryVersionId
            EmptyChildren: DirectoryVersionId list
            Shared: DirectoryVersionId
            /// `wide`'s file edge, then its 100 child links, the order its reclaim walks them.
            WideEdges: ExactRelationship list
            SharedManifestEdge: ExactRelationship
            CheckpointToShared: ExactRelationship
            SharedManifestSize: int64
            ReminderId: ReminderId
            FirstAnswer: string
            PositionAfterFirstDelivery: int
            WideEdgesLeftAfterFirstDelivery: int
        }

    /// The prepared scenario or the exception that stopped it, and the outcome of its stopped-server edit.
    type Context = { Prepared: Result<Prepared, exn>; mutable StoppedEdit: Result<unit, exn> option }

    /// The position a DirectoryVersion reclaim reminder holds, or -1 for any other reminder.
    let private reclaimPosition (reminder: ReminderDto) =
        match reminder.State with
        | ReminderState.DirectoryVersionPhysicalDeletion deletion -> deletion.ReclaimPosition
        | _ -> -1

    /// Counts the listed edges that are stored.
    let private presentCount (state: TestHostState) (relationships: ExactRelationship list) =
        task {
            let mutable count = 0

            for relationship in relationships do
                let! present = relationshipPresentAsync state relationship

                if present then
                    count <- count + 1

            return count
        }

    /// Reads the repository's manifest-backed bytes through `GET /usage/storage`; `None` while the route answers 503.
    let private tryReadManifestBytesAsync (repositoryId: string) =
        task {
            use! response = Client.GetAsync($"/usage/storage?OwnerId={ownerId}&OrganizationId={organizationId}&RepositoryId={repositoryId}")
            let! body = response.Content.ReadAsStringAsync()

            if response.StatusCode = HttpStatusCode.ServiceUnavailable then
                return None
            else
                Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, body)
                use document = JsonDocument.Parse body

                let manifestClass = document.RootElement.GetProperty("ReturnValue").GetProperty("ContentClasses")[0]

                return Some(manifestClass.GetProperty("RetainedLogicalBytes").GetInt64())
        }

    /// Saves the tree, expires the Save, reclaims its root, and delivers `wide`'s reclaim once.
    let prepareAsync () =
        task {
            try
                let! state = AspireTestHost.startAsync testUserId
                let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "restart-wide-reclaim"
                let repositoryGuid = Guid.Parse repositoryId
                let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
                let branch = branches |> Seq.head

                for route in [ "/branch/enableSave"; "/branch/enableCheckpoint" ] do
                    let enable = Parameters.Branch.EnableFeatureParameters()
                    enable.OwnerId <- ownerId
                    enable.OrganizationId <- organizationId
                    enable.RepositoryId <- repositoryId
                    enable.BranchId <- string branch.BranchId
                    enable.Enabled <- true
                    enable.CorrelationId <- generateCorrelationId ()
                    let! response = Client.PostAsync(route, createJsonContent enable)
                    let! _ = RestartDurabilityHelpers.requireOkAsync response
                    ()

                let manifestFile (firstByte: byte) =
                    task {
                        let! uploadCorrelationId, uploadSessionId, _, manifest =
                            RestartDurabilityHelpers.createConfirmedUploadSessionWithFirstByteAsync repositoryId firstByte

                        let! _ = RestartDurabilityHelpers.finalizeManifestUploadAsync repositoryId uploadCorrelationId uploadSessionId manifest

                        let fileVersion =
                            FileVersion.CreateWithHashes
                                (RelativePath(RestartDurabilityHelpers.exactUploadScope uploadSessionId))
                                (Sha256Hash(String.replicate 64 "e"))
                                (Blake3Hash manifest.FileContentHash)
                                String.Empty
                                true
                                manifest.Size

                        fileVersion.ContentReference <- FileContentReference.FileManifest manifest
                        return manifest, fileVersion
                    }

                let! wideManifest, wideFile = manifestFile 71uy
                let! sharedManifest, sharedFile = manifestFile 72uy

                /// A directory holding `files` and `children`, hashed the way the server checks it.
                let directoryWith (relativePath: RelativePath) (files: FileVersion list) (children: Grace.Types.Common.DirectoryVersion list) =
                    let entries =
                        Seq.append
                            (children
                             |> Seq.map (fun child ->
                                 Services.DirectoryVersionPreimageEntry.Directory
                                     child.RelativePath
                                     (if child.Size = Constants.InitialDirectorySize then 0L else child.Size)
                                     child.Blake3Hash
                                     child.Sha256Hash))
                            (files
                             |> Seq.map (fun file -> Services.DirectoryVersionPreimageEntry.File file.RelativePath file.Size file.Blake3Hash file.Sha256Hash))
                        |> Seq.toArray

                    Grace.Types.Common.DirectoryVersion.CreateWithHashes
                        (Guid.NewGuid())
                        (Guid.Parse ownerId)
                        (Guid.Parse organizationId)
                        repositoryGuid
                        relativePath
                        (Services.computeSha256ForDirectoryEntries relativePath entries)
                        (Services.computeBlake3ForDirectory relativePath entries)
                        (List<DirectoryVersionId>(children |> Seq.map (fun child -> child.DirectoryVersionId)))
                        (List<FileVersion>(files))
                        (if files.IsEmpty then
                             Constants.InitialDirectorySize
                         else
                             files |> List.sumBy (fun file -> file.Size))

                let shared = BranchServerTestHelpers.createDirectoryVersionWithFile repositoryId (RelativePath "wide/shared") sharedFile

                let emptyChildren =
                    [
                        for index in 1..99 -> directoryWith (RelativePath $"wide/empty-{index:D3}") [] []
                    ]

                let wideChildren = emptyChildren @ [ shared ]
                let wide = directoryWith (RelativePath "wide") [ wideFile ] wideChildren
                let saveRoot = directoryWith (RelativePath Constants.RootDirectoryPath) [] [ wide ]
                let checkpointWide = directoryWith (RelativePath "wide") [] [ shared ]
                let checkpointRoot = directoryWith (RelativePath Constants.RootDirectoryPath) [] [ checkpointWide ]

                do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId (wideChildren @ [ wide; saveRoot; checkpointWide; checkpointRoot ])

                let createReference (route: string) (root: Grace.Types.Common.DirectoryVersion) =
                    task {
                        let referenceId = Guid.NewGuid()
                        let parameters = Parameters.Branch.CreateReferenceParameters()
                        parameters.OwnerId <- ownerId
                        parameters.OrganizationId <- organizationId
                        parameters.RepositoryId <- repositoryId
                        parameters.BranchId <- string branch.BranchId
                        parameters.ReferenceId <- referenceId
                        parameters.DirectoryVersionId <- root.DirectoryVersionId
                        parameters.Sha256Hash <- root.Sha256Hash
                        parameters.Blake3Hash <- root.Blake3Hash
                        parameters.Message <- "#1401 wide reclaim restart"
                        parameters.CorrelationId <- generateCorrelationId ()
                        let! response = Client.PostAsync(route, createJsonContent parameters)
                        let! _ = RestartDurabilityHelpers.requireOkAsync response
                        return referenceId
                    }

                let! saveReferenceId = createReference "/branch/save" saveRoot
                let! checkpointReferenceId = createReference "/branch/checkpoint" checkpointRoot

                let parentChild (parent: Grace.Types.Common.DirectoryVersion) (child: Grace.Types.Common.DirectoryVersion) : ParentChildRelationship =
                    { RepositoryId = repositoryGuid; ParentDirectoryVersionId = parent.DirectoryVersionId; ChildDirectoryVersionId = child.DirectoryVersionId }

                let manifestEdge (directory: Grace.Types.Common.DirectoryVersion) (manifest: FileManifest) =
                    ExactRelationship.DirectoryVersionManifest
                        {
                            RepositoryId = repositoryGuid
                            StoragePoolId = manifest.StoragePoolId
                            ManifestAddress = manifest.ManifestAddress
                            DirectoryVersionId = directory.DirectoryVersionId
                        }

                let wideEdges =
                    manifestEdge wide wideManifest
                    :: (wideChildren
                        |> List.map (fun child -> ExactRelationship.ParentChild(parentChild wide child)))

                let sharedManifestEdge = manifestEdge shared sharedManifest
                let checkpointToShared = ExactRelationship.ParentChild(parentChild checkpointWide shared)

                let saveRootEdge =
                    ExactRelationship.ReferenceRoot
                        { RepositoryId = repositoryGuid; RootDirectoryVersionId = saveRoot.DirectoryVersionId; ReferenceId = saveReferenceId }

                let checkpointRootEdge =
                    ExactRelationship.ReferenceRoot
                        { RepositoryId = repositoryGuid; RootDirectoryVersionId = checkpointRoot.DirectoryVersionId; ReferenceId = checkpointReferenceId }

                for relationship in
                    [
                        saveRootEdge
                        checkpointRootEdge
                        sharedManifestEdge
                        checkpointToShared
                        ExactRelationship.ParentChild(parentChild saveRoot wide)
                    ]
                    @ wideEdges do
                    let! written = waitForRelationshipAsync state relationship true (TimeSpan.FromSeconds(60.0))
                    require written $"Accounting did not write {relationship} within 60 seconds."

                let farFuture = getCurrentInstant().Plus(Duration.FromDays(1.0))

                return!
                    withClusterClientAsync state (fun client ->
                        task {
                            /// Stores a DirectoryVersion reclaim reminder under `reminderId`, a day out.
                            let storeFarOut (reminderId: ReminderId) (directoryVersionId: DirectoryVersionId) =
                                task {
                                    let correlationId = generateCorrelationId ()

                                    let reminder =
                                        ReminderDto.CreateWithId
                                            reminderId
                                            Grace.Actors.Constants.ActorName.DirectoryVersion
                                            $"directoryversion/{directoryVersionId:N}"
                                            (Guid.Parse ownerId)
                                            (Guid.Parse organizationId)
                                            repositoryGuid
                                            ReminderTypes.PhysicalDeletion
                                            farFuture
                                            (ReminderState.DirectoryVersionPhysicalDeletion(
                                                { DeleteReason = "restart-wide-reclaim"; CorrelationId = correlationId; ReclaimPosition = 0 }
                                                : Grace.Types.DirectoryVersion.PhysicalDeletionReminderState
                                            ))
                                            correlationId

                                    let actor = client.GetGrain<IReminderActor>(reminderId)
                                    do! boundedAction (actor.Create reminder correlationId)
                                    return actor, correlationId
                                }

                            // The root's and `wide`'s reclaim reminders, under the ids the hand-offs use, a day out: each
                            // hand-off keeps a reminder already stored under its id, so only this test delivers them.
                            let rootReminderId = Grace.Actors.DirectoryVersion.rootReclaimReminderId repositoryGuid saveReferenceId saveRoot.DirectoryVersionId
                            let wideReminderId = Grace.Actors.DirectoryVersion.childReclaimReminderId (parentChild saveRoot wide)
                            let! rootActor, rootCorrelationId = storeFarOut rootReminderId saveRoot.DirectoryVersionId
                            let! wideActor, wideCorrelationId = storeFarOut wideReminderId wide.DirectoryVersionId

                            // The Save's automatic expiry, fired now: it deletes the Save and its reference-root edge.
                            let referenceReminderId = Grace.Actors.Reference.automaticPhysicalDeletionReminderId repositoryGuid saveReferenceId
                            let referenceCorrelationId = generateCorrelationId ()

                            let referenceReminder =
                                ReminderDto.CreateWithId
                                    referenceReminderId
                                    Grace.Actors.Constants.ActorName.Reference
                                    $"reference/{saveReferenceId:N}"
                                    (Guid.Parse ownerId)
                                    (Guid.Parse organizationId)
                                    repositoryGuid
                                    ReminderTypes.PhysicalDeletion
                                    farFuture
                                    (ReminderState.ReferencePhysicalDeletion(
                                        {
                                            RepositoryId = repositoryGuid
                                            BranchId = branch.BranchId
                                            DirectoryVersionId = saveRoot.DirectoryVersionId
                                            Sha256Hash = saveRoot.Sha256Hash
                                            Blake3Hash = saveRoot.Blake3Hash
                                            DeleteReason = "restart-wide-reclaim"
                                            CorrelationId = referenceCorrelationId
                                        }
                                        : Reference.PhysicalDeletionReminderState
                                    ))
                                    referenceCorrelationId

                            let referenceReminderActor = client.GetGrain<IReminderActor>(referenceReminderId)
                            do! boundedAction (referenceReminderActor.Create referenceReminder referenceCorrelationId)

                            let! expiry = referenceReminderActor.Remind(referenceCorrelationId).WaitAsync(TimeSpan.FromMinutes(2.0))

                            require (Result.isOk expiry) $"The Save's expiry answered {expiry}."
                            do! boundedAction (referenceReminderActor.Delete referenceCorrelationId)
                            let! rootEdgeGone = waitForRelationshipAsync state saveRootEdge false (TimeSpan.FromSeconds(30.0))
                            require rootEdgeGone "The Save's reference-root edge is still present after its expiry."

                            // The root's reclaim: one child link, so one delivery clears it and hands `wide` its reclaim.
                            let! rootAnswer = rootActor.Remind(rootCorrelationId).WaitAsync(TimeSpan.FromMinutes(2.0))

                            require (Result.isOk rootAnswer) $"The Save's root reclaim answered {rootAnswer}."
                            do! boundedAction (rootActor.Delete rootCorrelationId)

                            let! wideBefore = bounded (wideActor.Get wideCorrelationId)

                            require
                                (wideBefore.ReminderTime = farFuture && reclaimPosition wideBefore = 0)
                                $"The root's hand-off replaced `wide`'s reclaim reminder: {serialize wideBefore}."

                            // `wide`'s first delivery: the file and 99 child links, the limit, then a retryable answer.
                            let! firstAnswer = wideActor.Remind(wideCorrelationId).WaitAsync(TimeSpan.FromMinutes(2.0))

                            let! wideAfter = bounded (wideActor.Get wideCorrelationId)
                            let! edgesLeft = presentCount state wideEdges

                            // A day out again, its saved position kept, so only the restarted server delivers it.
                            do! boundedAction (wideActor.Create { wideAfter with ReminderTime = farFuture } wideCorrelationId)

                            return
                                {
                                    Prepared =
                                        Ok
                                            {
                                                RepositoryId = repositoryId
                                                Wide = wide.DirectoryVersionId
                                                EmptyChildren = emptyChildren |> List.map (fun child -> child.DirectoryVersionId)
                                                Shared = shared.DirectoryVersionId
                                                WideEdges = wideEdges
                                                SharedManifestEdge = sharedManifestEdge
                                                CheckpointToShared = checkpointToShared
                                                SharedManifestSize = sharedManifest.Size
                                                ReminderId = wideReminderId
                                                FirstAnswer =
                                                    (match firstAnswer with
                                                     | Ok() -> "Ok"
                                                     | Error error -> error.Error)
                                                PositionAfterFirstDelivery = reclaimPosition wideAfter
                                                WideEdgesLeftAfterFirstDelivery = edgesLeft
                                            }
                                    StoppedEdit = None
                                }
                        })
            with ex ->
                return { Prepared = Error ex; StoppedEdit = None }
        }

    /// While Grace.Server is stopped: makes `wide`'s reminder due, keeping its saved position. Never raises; the outcome
    /// is kept for the scenario's own test. `state` is captured before the restart, which holds the shared host lock.
    let prepareWhileStoppedAsync (state: TestHostState) (context: Context) =
        task {
            match context.Prepared with
            | Error _ -> ()
            | Ok prepared ->
                try
                    let due = getCurrentInstant().Minus(Duration.FromMinutes(1.0))

                    let! _ =
                        LibraryActorSnapshots.rewriteFrom<ReminderWrapper>
                            state
                            state.CosmosContainerName
                            Grace.Actors.Constants.StateName.Reminder
                            (fun wrapper ->
                                not (isNull (box wrapper))
                                && not (isNull (box wrapper.Reminder))
                                && wrapper.Reminder.ReminderId = prepared.ReminderId)
                            (fun wrapper ->
                                let next = ReminderWrapper()
                                next.Reminder <- { wrapper.Reminder with ReminderTime = due }
                                next)
                            $"the due time of reminder {prepared.ReminderId}"

                    context.StoppedEdit <- Some(Ok())
                with ex ->
                    context.StoppedEdit <- Some(Error ex)
        }

    /// Checks the first delivery, then watches Grace.Server's reminder service continue `wide`'s reclaim after the
    /// restart from the saved position and clear it, and checks every child was reclaimed and `shared` kept.
    let verifyAfterRestartAsync (context: Context) =
        task {
            let prepared =
                match context.Prepared with
                | Ok prepared -> prepared
                | Error ex ->
                    Assert.Fail($"Preparing the wide reclaim restart scenario failed before the restart: {ex}")
                    Unchecked.defaultof<Prepared>

            let! state = AspireTestHost.startAsync testUserId
            let repositoryGuid = Guid.Parse prepared.RepositoryId

            do!
                task {
                    use _ = Assert.EnterMultipleScope()
                    Assert.That(prepared.FirstAnswer, Does.Contain "limit of files and child links", "The first delivery stops at the limit.")
                    Assert.That(prepared.PositionAfterFirstDelivery, Is.EqualTo 100, "Its reminder saves position 100.")
                    Assert.That(prepared.WideEdgesLeftAfterFirstDelivery, Is.EqualTo 1, "It released the file and unlinked 99 children.")
                }

            match context.StoppedEdit with
            | Some(Ok()) -> ()
            | Some(Error ex) -> Assert.Fail($"The stopped-server edit failed: {ex}")
            | None -> Assert.Fail("The stopped-server edit did not run.")

            let watchStarted = DateTime.UtcNow
            let positions = ResizeArray<int>()

            let! cleared =
                withClusterClientAsync state (fun client ->
                    task {
                        let actor = client.GetGrain<IReminderActor>(prepared.ReminderId)
                        let deadline = DateTime.UtcNow.AddMinutes(5.0)
                        let mutable gone = false

                        while not gone && DateTime.UtcNow < deadline do
                            let! reminder = bounded (actor.Get(generateCorrelationId ()))

                            if reminder.ReminderTime = Instant.MinValue then
                                gone <- true
                            else
                                let position = reclaimPosition reminder

                                if positions.Count = 0 || positions[positions.Count - 1] <> position then
                                    positions.Add position

                                do! Task.Delay(TimeSpan.FromMilliseconds(500.0))

                        return gone
                    })

            let secondsToClear = int (DateTime.UtcNow - watchStarted).TotalSeconds
            let! wideRecord = readDirectoryVersionRecordAsync true state repositoryGuid prepared.Wide
            let! wideEdgesLeft = presentCount state prepared.WideEdges
            let seen = String.Join(",", positions)

            TestContext.Out.WriteLine(
                $"#1401 15A restart: saved-before-restart={prepared.PositionAfterFirstDelivery}; positions-seen-after-restart={seen}; reminder-gone={cleared}; seconds-to-clear={secondsToClear}; wide-edges-left={wideEdgesLeft}/101; wide-cleared={isCleared wideRecord}"
            )

            Assert.That(cleared, Is.True, $"`wide`'s reclaim reminder is still stored five minutes after the restart; positions seen: {seen}.")

            Assert.That(
                positions |> Seq.forall (fun position -> position >= 100),
                Is.True,
                $"After the restart the reclaim never starts over: positions seen {seen}."
            )

            Assert.That(positions, Does.Contain 200, "The first delivery after the restart continues from 100 and saves 200.")
            Assert.That(isCleared wideRecord, Is.True, "`wide` is cleared.")
            Assert.That(wideEdgesLeft, Is.Zero, "Its file edge and every child link are gone.")

            // Every empty child was handed its reclaim, and the reminder service clears it.
            let childDeadline = DateTime.UtcNow.AddMinutes(3.0)
            let pending = HashSet<DirectoryVersionId>(prepared.EmptyChildren)

            while pending.Count > 0 && DateTime.UtcNow < childDeadline do
                for child in List.ofSeq pending do
                    let! record = readDirectoryVersionRecordAsync true state repositoryGuid child

                    if isCleared record then
                        pending.Remove child |> ignore

                if pending.Count > 0 then
                    do! Task.Delay(TimeSpan.FromSeconds(2.0))

            Assert.That(pending, Is.Empty, "Every empty child of `wide` is reclaimed.")

            let! sharedRecord = readDirectoryVersionRecordAsync true state repositoryGuid prepared.Shared
            let! sharedEdgePresent = relationshipPresentAsync state prepared.SharedManifestEdge
            let! checkpointEdgePresent = relationshipPresentAsync state prepared.CheckpointToShared
            Assert.That(isCleared sharedRecord, Is.False, "`shared` is kept: the live Checkpoint still reaches it.")
            Assert.That(sharedEdgePresent, Is.True, "The shared file stays counted.")
            Assert.That(checkpointEdgePresent, Is.True, "The Checkpoint still reaches `shared`.")

            use! sharedResponse =
                Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters prepared.RepositoryId prepared.Shared))

            let! sharedBody = sharedResponse.Content.ReadAsStringAsync()
            Assert.That(sharedResponse.StatusCode, Is.EqualTo HttpStatusCode.OK, $"The Checkpoint's `shared` directory is still readable: {sharedBody}")

            let usageDeadline = DateTime.UtcNow.AddMinutes(2.0)
            let! firstUsage = tryReadManifestBytesAsync prepared.RepositoryId
            let mutable usage = firstUsage

            while usage <> Some prepared.SharedManifestSize && DateTime.UtcNow < usageDeadline do
                do! Task.Delay(TimeSpan.FromMilliseconds(500.0))
                let! next = tryReadManifestBytesAsync prepared.RepositoryId
                usage <- next

            Assert.That($"%A{usage}", Is.EqualTo($"%A{Some prepared.SharedManifestSize}"), "Only the shared file stays counted.")
        }

/// Owns durable actor state carried across the shared Grace.Server restart fixture.
module internal RestartDurabilityScenario =

    /// Identifies the durable values that must remain usable after restart.
    type Context =
        {
            RepositoryId: string
            RepositoryBeforeRestart: Repository.RepositoryDto
            FirstWorkItemId: string
            FirstWorkItem: WorkItemDto
            UploadCorrelationId: string
            UploadSessionId: Guid
            Block: ContentBlockFormat.EncodedContentBlock
            Manifest: FileManifest
            ReminderActorName: string
            ReminderActorId: string
            ReminderFireAt: Instant
            ReminderId: Guid
        }

    /// Creates and observes durable actor state before the shared Grace.Server restart.
    let prepareAsync () =
        task {
            try
                let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "restart-proof"
                let! repositoryBeforeRestart = RestartDurabilityHelpers.getRepositoryAsync repositoryId
                let! firstWorkItemId = RestartDurabilityHelpers.createWorkItemAsync repositoryId "before restart"
                let! firstWorkItem = RestartDurabilityHelpers.getWorkItemAsync repositoryId firstWorkItemId

                let! uploadCorrelationId, uploadSessionId, block, manifest = RestartDurabilityHelpers.createConfirmedUploadSessionAsync repositoryId

                let reminderActorName = "DirectoryVersionActor"
                let reminderActorId = $"{Guid.NewGuid()}"
                let reminderFireAt = Instant.FromUtc(2035, 6, 1, 12, 0, 0)
                let! reminderId = RestartDurabilityHelpers.createReminderAsync reminderActorName reminderActorId reminderFireAt

                return
                    {
                        RepositoryId = repositoryId
                        RepositoryBeforeRestart = repositoryBeforeRestart
                        FirstWorkItemId = firstWorkItemId
                        FirstWorkItem = firstWorkItem
                        UploadCorrelationId = uploadCorrelationId
                        UploadSessionId = uploadSessionId
                        Block = block
                        Manifest = manifest
                        ReminderActorName = reminderActorName
                        ReminderActorId = reminderActorId
                        ReminderFireAt = reminderFireAt
                        ReminderId = reminderId
                    }
            with ex ->
                return raise (InvalidOperationException("Shared Grace.Server restart durable actor preparation failed.", ex))
        }

    /// Confirms the prepared actor state rehydrates and continues correctly after restart.
    let verifyAfterRestartAsync context =
        task {
            let! ownerAfterRestart = RestartDurabilityHelpers.getOwnerAsync ()
            Assert.That(ownerAfterRestart.OwnerId, Is.EqualTo(Guid.Parse(ownerId)))

            let! repositoryAfterRestart = RestartDurabilityHelpers.getRepositoryAsync context.RepositoryId
            Assert.That(repositoryAfterRestart.RepositoryId, Is.EqualTo(context.RepositoryBeforeRestart.RepositoryId))

            // Resolve by number before any id lookup can warm the restarted server.
            let! byNumber = RestartDurabilityHelpers.getWorkItemAsync context.RepositoryId (string context.FirstWorkItem.WorkItemNumber)
            TestContext.Out.WriteLine($"WorkItem {byNumber.WorkItemNumber} resolved to {byNumber.WorkItemId}")
            Assert.That(byNumber.WorkItemId, Is.EqualTo(context.FirstWorkItem.WorkItemId))

            let! firstWorkItemAfterRestart = RestartDurabilityHelpers.getWorkItemAsync context.RepositoryId context.FirstWorkItemId

            Assert.That(firstWorkItemAfterRestart.WorkItemId, Is.EqualTo(context.FirstWorkItem.WorkItemId))
            Assert.That(firstWorkItemAfterRestart.WorkItemNumber, Is.EqualTo(context.FirstWorkItem.WorkItemNumber))

            let! secondWorkItemId = RestartDurabilityHelpers.createWorkItemAsync context.RepositoryId "after restart"
            let! secondWorkItem = RestartDurabilityHelpers.getWorkItemAsync context.RepositoryId secondWorkItemId
            Assert.That(secondWorkItem.WorkItemNumber, Is.EqualTo(context.FirstWorkItem.WorkItemNumber + 1L))

            let! finalizedSession =
                RestartDurabilityHelpers.finalizeManifestUploadAsync context.RepositoryId context.UploadCorrelationId context.UploadSessionId context.Manifest

            Assert.That(finalizedSession.FinalizedManifestAddress, Is.EqualTo(Some context.Manifest.ManifestAddress))
            Assert.That(finalizedSession.LifecycleState, Is.EqualTo(UploadSessionLifecycleState.RetentionPending))

            Assert.That(
                finalizedSession.ConfirmedBlockUploads
                |> Array.exists (fun confirmedBlock -> confirmedBlock.ContentBlockAddress = context.Block.Address),
                Is.True
            )

            let! reminderAfterRestart = RestartDurabilityHelpers.getReminderAsync context.ReminderId
            Assert.That(reminderAfterRestart.ReminderId, Is.EqualTo(context.ReminderId))
            Assert.That(reminderAfterRestart.ActorName, Is.EqualTo(context.ReminderActorName))
            Assert.That(reminderAfterRestart.ActorId, Is.EqualTo(context.ReminderActorId))
            Assert.That(reminderAfterRestart.ReminderType, Is.EqualTo(ReminderTypes.Maintenance))
            Assert.That(reminderAfterRestart.ReminderTime, Is.EqualTo(context.ReminderFireAt))
        }

/// Verifies the exact documents reached by a public Save after the server has restarted.
module private SavedPoints =
    open Microsoft.Azure.Cosmos
    open System.Text.Json

    /// Creates a Branch and saves a nested file through the public routes.
    let prepareAsync () =
        task {
            let! repo = RestartDurabilityHelpers.createRepositoryAsync "restart-points"
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repo
            let! branch, file, reference = BranchServerTestHelpers.createAnnotatableReferenceAsync repo (Seq.head branches)
            return repo, branch.BranchId, branch.LatestSave.DirectoryId, reference, file.RelativePath
        }

    /// Check each component independently, keeping the actual Orleans document id fixed.
    let verifyAsync (repo: string, branch: Guid, directory: Guid, reference: Guid, path: RelativePath) =
        task {
            let! result = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repo directory

            Assert.That(result.DirectoryVersion.Files |> Seq.map (fun file -> file.RelativePath), Does.Contain(path))

            let! references = BranchServerTestHelpers.getBranchReferencesAsync repo (string branch)

            Assert.That((references |> Array.find (fun r -> r.ReferenceId = reference)).DirectoryId, Is.EqualTo(directory))

            let! state = AspireTestHost.startAsync testUserId
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)

            for kind, grain in
                [
                    Grace.Actors.Constants.StateName.DirectoryVersion, directory
                    Grace.Actors.Constants.StateName.Reference, reference
                ] do
                let key = $"{grain:N}"

                let query =
                    QueryDefinition("SELECT * FROM c WHERE c.PartitionKey = @repo AND c.PartitionKey2 = @kind AND c.PartitionKey3 = @key")
                        .WithParameter("@repo", repo)
                        .WithParameter("@kind", kind)
                        .WithParameter("@key", key)

                use iterator = container.GetItemQueryIterator<JsonElement>(query)
                let rows = ResizeArray<JsonElement>()

                while iterator.HasMoreResults do
                    let! page = iterator.ReadNextAsync()
                    rows.AddRange(page)
                    TestContext.Out.WriteLine($"query {kind} count={page.Count} RU={page.RequestCharge}")

                Assert.That(rows.Count, Is.EqualTo(1))
                let id = rows[0].GetProperty("id").GetString()
                Assert.That(rows[0].GetProperty("GrainType").GetString(), Is.EqualTo(kind))
                Assert.That(id, Is.Not.EqualTo(key))

                for scope, name, value, expected in
                    [
                        repo, kind, key, HttpStatusCode.OK
                        repositoryIds[0], kind, key, HttpStatusCode.NotFound
                        repo, "wrong", key, HttpStatusCode.NotFound
                        repo, kind, "wrong", HttpStatusCode.NotFound
                    ] do
                    let point = PartitionKeyBuilder().Add(scope).Add(name).Add(value).Build()

                    use! read = container.ReadItemStreamAsync(id, point)
                    let bytes = if read.IsSuccessStatusCode then read.Content.Length else 0L
                    TestContext.Out.WriteLine($"id={id} point={point} status={read.StatusCode} RU={read.Headers.RequestCharge} bytes={bytes}")
                    Assert.That(read.StatusCode, Is.EqualTo(expected))
        }

/// #1405 restart before resend. A Branch delete in the send-fault repository stores its LogicalDeleted event and its
/// physical-deletion reminder, and Service Bus refuses the event, so no Reference follows it. Another repository's
/// Branch delete is delivered normally. Both reminders are due only after the repository's retention, so the reminder
/// service cannot deliver either before the restart; the stopped-server edit reads each stored reminder back and makes
/// it due, the refused one first, so it heads the service's due batch.
///
/// After the restart the new process refuses its first resend of the event (the fault counts per event and per server
/// process), and the reminder service then resends, waits for the cascade, and erases the Branch. Every server process
/// writes its own file in the run's log directory, and each line begins with its time, so the test reads all of them.
/// The refusal baseline is taken while Grace.Server is stopped, before any resumed delivery can run.
///
/// At this volume the other reminder would be delivered with or without the deferral; the scenario proves that the
/// pending reminder doesn't stop it and that the next attempt waits for the deferred due time, not the 1,000-reminder
/// batch limit, which the direct test's due-query check covers.
module internal BranchDeletionResendRestartScenario =
    open Grace.Actors.Constants
    open Microsoft.Azure.Cosmos
    open System.Threading.Tasks

    /// Fails preparation with a plain exception, so the shared restart fixture keeps running and the scenario's own
    /// test reports the failure.
    let private require condition (message: string) =
        if not condition then
            invalidOp message

    /// What preparation recorded with Grace.Server running.
    type Prepared =
        {
            RepositoryId: string
            BranchId: Guid
            DeleteCorrelationId: string
            ReminderId: Guid
            ReferenceIds: string list
            /// Each Reference's stored CorrelationIds before the delete.
            ReferencesBefore: (string * string list) list
            OtherBranchId: Guid
            OtherDeleteCorrelationId: string
            OtherReminderId: Guid
            LogDirectory: string
            RefusalsBeforeStop: int
        }

    /// What the stopped-server phase read back before it made the reminders due.
    type WhileStopped =
        {
            StoredReminder: ReminderDto
            BranchEventCounts: int list
            References: (string * string list) list
            /// Refusals of the event logged by every server process so far; no resumed delivery can add to it yet.
            RefusalBaseline: int
        }

    /// The prepared scenario or the exception that stopped it, and the outcome of its stopped-server phase.
    type Context = { Prepared: Result<Prepared, exn>; mutable WhileStopped: Result<WhileStopped, exn> option }

    /// Runs a Cosmos query that returns one value per matching document.
    let private queryAsync<'T> (state: TestHostState) (query: QueryDefinition) : Task<'T list> =
        task {
            use client = AspireTestHost.createCosmosClient state
            let container = client.GetContainer(state.CosmosDatabaseName, state.CosmosContainerName)
            use iterator = container.GetItemQueryIterator<'T>(query)
            let values = ResizeArray<'T>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()
                values.AddRange page

            return List.ofSeq values
        }

    /// The event count of each stored record of the Branch; an erased Branch has none.
    let private branchEventCountsAsync state (branchId: Guid) =
        QueryDefinition("SELECT VALUE ARRAY_LENGTH(c.State) FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.branchId = @id")
            .WithParameter("@grainType", StateName.Branch)
            .WithParameter("@id", $"{branchId}")
        |> queryAsync<int> state

    /// The IDs of the stored References created on a Branch.
    let private referenceIdsAsync state (branchId: Guid) =
        QueryDefinition(
            "SELECT VALUE c.State[0].Event.created.ReferenceId FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.BranchId = @branchId"
        )
            .WithParameter("@grainType", StateName.Reference)
            .WithParameter("@branchId", $"{branchId}")
        |> queryAsync<string> state

    /// Each Reference's stored CorrelationIds, in order; a Reference with no stored record has an empty list.
    let private referenceSnapshotAsync state (referenceIds: string list) =
        task {
            let snapshot = ResizeArray<string * string list>()

            for referenceId in referenceIds do
                let! rows =
                    QueryDefinition(
                        "SELECT VALUE ARRAY(SELECT VALUE e.Metadata.CorrelationId FROM e IN c.State) FROM c WHERE c.PartitionKey2 = @grainType AND c.State[0].Event.created.ReferenceId = @id"
                    )
                        .WithParameter("@grainType", StateName.Reference)
                        .WithParameter("@id", referenceId)
                    |> queryAsync<string[]> state

                snapshot.Add((referenceId, rows |> List.collect List.ofArray))

            return List.ofSeq snapshot
        }

    /// The physical-deletion reminder a Branch delete stored, or None.
    let private branchReminderIdAsync state (deleteCorrelationId: string) =
        task {
            let! reminderIds =
                QueryDefinition(
                    "SELECT VALUE c.State.Reminder.ReminderId FROM c WHERE c.PartitionKey2 = @grainType AND c.State.Reminder.ActorName = @actorName AND c.State.Reminder.CorrelationId = @correlationId"
                )
                    .WithParameter("@grainType", StateName.Reminder)
                    .WithParameter("@actorName", ActorName.Branch)
                    .WithParameter("@correlationId", deleteCorrelationId)
                |> queryAsync<string> state

            return
                match reminderIds with
                | [ reminderId ] -> Some(Guid.Parse reminderId)
                | _ -> None
        }

    /// Whether a reminder record is still stored.
    let private reminderStoredAsync state (reminderId: Guid) =
        task {
            let! rows =
                QueryDefinition("SELECT VALUE c.id FROM c WHERE c.PartitionKey2 = @grainType AND c.State.Reminder.ReminderId = @id")
                    .WithParameter("@grainType", StateName.Reminder)
                    .WithParameter("@id", $"{reminderId}")
                |> queryAsync<string> state

            return not rows.IsEmpty
        }

    /// The MessageIds of the Branch events with the CorrelationId on the server subscription's dead-letter queue.
    let private deadLetteredAsync (state: TestHostState) (correlationId: string) =
        task {
            use client = new Azure.Messaging.ServiceBus.ServiceBusClient(state.ServiceBusConnectionString)
            let options = Azure.Messaging.ServiceBus.ServiceBusReceiverOptions(SubQueue = Azure.Messaging.ServiceBus.SubQueue.DeadLetter)
            let receiver = client.CreateReceiver(state.ServiceBusTopic, state.ServiceBusServerSubscription, options)
            let found = ResizeArray<string>()
            let mutable more = true

            while more do
                let! batch = receiver.PeekMessagesAsync(250)

                for message in batch do
                    match message.ApplicationProperties.TryGetValue "graceEventType" with
                    | true, eventType when
                        (string eventType).Contains("BranchEvent")
                        && message.CorrelationId = correlationId
                        ->
                        found.Add message.MessageId
                    | _ -> ()

                more <- batch.Count > 0

            do! receiver.DisposeAsync()
            return List.ofSeq found
        }

    /// Every line of every server process's log file in the run's log directory.
    let private logLines (logDirectory: string) =
        Directory.EnumerateFiles(logDirectory, "*.log")
        |> Seq.collect (fun path ->
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
            use reader = new StreamReader(stream)
            reader.ReadToEnd().Split('\n') |> Array.toList)
        |> Seq.toList

    /// How many refused sends of the event with the CorrelationId every server process logged.
    let private refusals (logDirectory: string) (correlationId: string) =
        logLines logDirectory
        |> List.filter (fun line ->
            line.Contains(Grace.Actors.Services.BranchDeletionSendFault.RefusedMarker)
            && line.Contains(correlationId))
        |> List.length

    /// The time at the start of each log line that contains every fragment, in order.
    let private loggedTimes (logDirectory: string) (fragments: string list) =
        logLines logDirectory
        |> List.filter (fun line -> fragments |> List.forall (fun (fragment: string) -> line.Contains fragment))
        |> List.map (fun line -> DateTimeOffset.Parse(line.Substring(0, line.IndexOf(' '))))
        |> List.sort

    /// Posts JSON with an explicit CorrelationId and fails preparation on anything but 200.
    let private postAsync (path: string) (parameters: obj) (correlationId: string) =
        task {
            use request = new HttpRequestMessage(HttpMethod.Post, path)
            request.Content <- createJsonContent parameters
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            use! response = Client.SendAsync request
            let! body = response.Content.ReadAsStringAsync()
            require (response.StatusCode = HttpStatusCode.OK) $"{path} answered {response.StatusCode}: {body}"
            return body
        }

    /// Polls until `isDone` holds or `within` passes, and returns the last read.
    let private pollAsync (within: TimeSpan) (read: unit -> Task<'T>) (isDone: 'T -> bool) =
        task {
            let deadline = DateTime.UtcNow.Add within
            let! first = read ()
            let mutable last = first

            while not (isDone last) && DateTime.UtcNow < deadline do
                do! Task.Delay(1000)
                let! next = read ()
                last <- next

            return last
        }

    /// The repository's Branches.
    let private branchesAsync (repositoryId: string) =
        task {
            let parameters = Parameters.Repository.GetBranchesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.MaxCount <- 100
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId
            let! body = postAsync "/repository/getBranches" parameters correlationId

            return (deserialize<GraceReturnValue<Branch.BranchDto array>> body).ReturnValue
        }

    /// Creates a repository with the ID, and returns its initial Branch.
    let private createRepositoryAsync (repositoryId: string) =
        task {
            let parameters = Parameters.Repository.CreateRepositoryParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.RepositoryName <- $"restart-1405-{Guid.NewGuid():N}"
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId
            let! _ = postAsync "/repository/create" parameters correlationId
            let! branches = branchesAsync repositoryId

            return
                branches
                |> Array.find (fun branch -> branch.BranchName = Grace.Shared.Constants.InitialBranchName)
        }

    /// Creates a child Branch and returns it once the repository lists it.
    let private createBranchAsync (repositoryId: string) (parent: Branch.BranchDto) =
        task {
            let branchId = Guid.NewGuid()
            let parameters = Parameters.Branch.CreateBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.BranchName <- $"restart-1405-{Guid.NewGuid():N}"
            parameters.ParentBranchId <- $"{parent.BranchId}"
            parameters.ParentBranchName <- $"{parent.BranchName}"
            parameters.ReferenceId <- Guid.NewGuid()
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId
            let! _ = postAsync "/branch/create" parameters correlationId

            let! branches =
                pollAsync (TimeSpan.FromSeconds 60.0) (fun () -> branchesAsync repositoryId) (Array.exists (fun branch -> branch.BranchId = branchId))

            let branch = branches |> Array.tryFind (fun branch -> branch.BranchId = branchId)

            require branch.IsSome $"Branch {branchId} was not listed within 60 seconds."
            return branch.Value
        }

    /// Saves the Branch's based-on content as a new Reference.
    let private saveAsync (repositoryId: string) (branch: Branch.BranchDto) =
        task {
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- Guid.NewGuid()
            parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
            parameters.Sha256Hash <- $"{branch.BasedOn.Sha256Hash}"
            parameters.Message <- "#1405 restart before resend save"
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId
            let! _ = postAsync "/branch/save" parameters correlationId
            ()
        }

    /// Deletes the Branch with Force, and returns the delete's CorrelationId.
    let private deleteBranchAsync (repositoryId: string) (branchId: Guid) =
        task {
            let parameters = Parameters.Branch.DeleteBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.Force <- true
            parameters.DeleteReason <- "#1405 restart before resend"
            let correlationId = generateCorrelationId ()
            parameters.CorrelationId <- correlationId
            let! _ = postAsync "/branch/delete" parameters correlationId
            return correlationId
        }

    /// Deletes a Branch in each repository with Grace.Server running. Never raises; a failure is kept in the context.
    let prepareAsync () =
        task {
            try
                let! state = AspireTestHost.startAsync testUserId
                let! logPath = AspireTestHost.tryGetGraceServerLogPathAsync state
                require logPath.IsSome "Grace.Server has no file log."
                let logDirectory = Path.GetDirectoryName logPath.Value

                // The send-fault repository: its default retention keeps the reminder from coming due before the restart.
                let repositoryId = AspireTestHost.branchDeletionSendFaultRestartRepositoryId.ToString("D")
                let! main = createRepositoryAsync repositoryId
                let! feature = createBranchAsync repositoryId main
                do! saveAsync repositoryId feature
                do! saveAsync repositoryId feature
                let! referenceIds = referenceIdsAsync state feature.BranchId
                require (referenceIds.Length >= 2) $"Expected the saves' References, found {referenceIds.Length}."
                let! referencesBefore = referenceSnapshotAsync state referenceIds

                let otherRepositoryId = $"{Guid.NewGuid()}"
                let! otherMain = createRepositoryAsync otherRepositoryId
                let! other = createBranchAsync otherRepositoryId otherMain

                let! deleteCorrelationId = deleteBranchAsync repositoryId feature.BranchId
                let! reminderId = branchReminderIdAsync state deleteCorrelationId
                require reminderId.IsSome "The Branch delete did not store exactly one physical-deletion reminder."

                let! refusedBeforeStop =
                    pollAsync (TimeSpan.FromSeconds 30.0) (fun () -> Task.FromResult(refusals logDirectory deleteCorrelationId)) (fun count -> count >= 1)

                // The other Branch's event is delivered; its cascade finishes before the restart.
                let! otherDeleteCorrelationId = deleteBranchAsync otherRepositoryId other.BranchId
                let! otherReminderId = branchReminderIdAsync state otherDeleteCorrelationId
                require otherReminderId.IsSome "The other Branch delete did not store exactly one physical-deletion reminder."
                let! otherReferenceIds = referenceIdsAsync state other.BranchId

                let! otherReferences =
                    pollAsync
                        (TimeSpan.FromSeconds 60.0)
                        (fun () -> referenceSnapshotAsync state otherReferenceIds)
                        (List.forall (fun (_, correlations) -> correlations |> List.contains otherDeleteCorrelationId))

                require
                    (otherReferences
                     |> List.forall (fun (_, correlations) -> correlations |> List.contains otherDeleteCorrelationId))
                    $"The other Branch's cascade did not finish within 60 seconds: {otherReferences}."

                return
                    {
                        Prepared =
                            Ok
                                {
                                    RepositoryId = repositoryId
                                    BranchId = feature.BranchId
                                    DeleteCorrelationId = deleteCorrelationId
                                    ReminderId = reminderId.Value
                                    ReferenceIds = referenceIds
                                    ReferencesBefore = referencesBefore
                                    OtherBranchId = other.BranchId
                                    OtherDeleteCorrelationId = otherDeleteCorrelationId
                                    OtherReminderId = otherReminderId.Value
                                    LogDirectory = logDirectory
                                    RefusalsBeforeStop = refusedBeforeStop
                                }
                        WhileStopped = None
                    }
            with ex ->
                return { Prepared = Error ex; WhileStopped = None }
        }

    /// Makes the stored reminder due and returns it as it was stored.
    let private makeDueAsync (state: TestHostState) (reminderId: Guid) =
        task {
            let due = getCurrentInstant().Minus(Duration.FromMinutes(1.0))

            let! stored, _ =
                LibraryActorSnapshots.rewriteFrom<ReminderWrapper>
                    state
                    state.CosmosContainerName
                    StateName.Reminder
                    (fun wrapper ->
                        not (isNull (box wrapper))
                        && not (isNull (box wrapper.Reminder))
                        && wrapper.Reminder.ReminderId = reminderId)
                    (fun wrapper ->
                        let next = ReminderWrapper()
                        next.Reminder <- { wrapper.Reminder with ReminderTime = due }
                        next)
                    $"the due time of reminder {reminderId}"

            return stored.Reminder
        }

    /// While Grace.Server is stopped: reads back the stored reminder, the Branch and its References, takes the refusal
    /// baseline, and makes both reminders due, this one first. Never raises; the outcome is kept for the scenario's own
    /// test. `state` is captured before the restart, which holds the shared host lock while this runs.
    let prepareWhileStoppedAsync (state: TestHostState) (context: Context) =
        task {
            match context.Prepared with
            | Error _ -> ()
            | Ok prepared ->
                try
                    let! branchEventCounts = branchEventCountsAsync state prepared.BranchId
                    let! references = referenceSnapshotAsync state prepared.ReferenceIds
                    let refusalBaseline = refusals prepared.LogDirectory prepared.DeleteCorrelationId
                    let! storedReminder = makeDueAsync state prepared.ReminderId
                    let! _ = makeDueAsync state prepared.OtherReminderId

                    context.WhileStopped <-
                        Some(
                            Ok
                                {
                                    StoredReminder = storedReminder
                                    BranchEventCounts = branchEventCounts
                                    References = references
                                    RefusalBaseline = refusalBaseline
                                }
                        )
                with ex ->
                    context.WhileStopped <- Some(Error ex)
        }

    /// Logs one named outcome for Issue #1405 and asserts it.
    let private named (name: string) (holds: bool) (detail: string) =
        let verdict = if holds then "PASS" else "FAIL"
        logToTestConsole $"Grace.Server.Tests progress: #1405 ASSERT {name}: {verdict}; {detail}"
        Assert.That(holds, Is.True, $"{name}: {detail}")

    /// Checks what the stopped server held, waits for the reminder service to finish the delete after the restart,
    /// and checks the order of what it did from every server process's log.
    let verifyAfterRestartAsync (context: Context) =
        task {
            let prepared =
                match context.Prepared with
                | Ok prepared -> prepared
                | Error ex ->
                    Assert.Fail($"Preparing the #1405 restart scenario failed before the restart: {ex}")
                    Unchecked.defaultof<Prepared>

            let stopped =
                match context.WhileStopped with
                | Some(Ok stopped) -> stopped
                | Some(Error ex) ->
                    Assert.Fail($"The #1405 stopped-server phase failed: {ex}")
                    Unchecked.defaultof<WhileStopped>
                | None ->
                    Assert.Fail("The #1405 stopped-server phase did not run.")
                    Unchecked.defaultof<WhileStopped>

            let! state = AspireTestHost.startAsync testUserId
            let correlation = prepared.DeleteCorrelationId
            named "original-send-refused" (prepared.RefusalsBeforeStop = 1) $"refusals={prepared.RefusalsBeforeStop}"

            named
                "reminder-record-survives-stop"
                (stopped.StoredReminder.ReminderId = prepared.ReminderId
                 && stopped.StoredReminder.CorrelationId = correlation
                 && stopped.StoredReminder.ReminderTime > getCurrentInstant ())
                $"stored reminder {stopped.StoredReminder.ReminderId}, correlation {stopped.StoredReminder.CorrelationId}, due {stopped.StoredReminder.ReminderTime}"

            named "branch-kept-while-stopped" (stopped.BranchEventCounts.Length = 1) $"stored counts={stopped.BranchEventCounts}"
            named "references-live-while-stopped" (stopped.References = prepared.ReferencesBefore) $"while stopped={stopped.References}"
            named "refusal-baseline-taken-while-stopped" (stopped.RefusalBaseline = 1) $"baseline={stopped.RefusalBaseline}"

            let! branchCounts = pollAsync (TimeSpan.FromMinutes 8.0) (fun () -> branchEventCountsAsync state prepared.BranchId) List.isEmpty

            let! reminderStored = pollAsync (TimeSpan.FromMinutes 2.0) (fun () -> reminderStoredAsync state prepared.ReminderId) not
            let! otherCounts = branchEventCountsAsync state prepared.OtherBranchId
            let! otherReminderStored = reminderStoredAsync state prepared.OtherReminderId

            named
                "branch-erased-and-reminder-deleted-by-service"
                (branchCounts.IsEmpty && not reminderStored)
                $"stored counts={branchCounts}; reminder stored={reminderStored}"

            let kept = [ correlation; "Kept a deleted branch whose References still need its delete" ]

            let refusedAttempts = loggedTimes prepared.LogDirectory (kept @ [ "did not accept it" ])
            let acceptedAttempts = loggedTimes prepared.LogDirectory (kept @ [ "Service Bus accepted it" ])

            let erased = loggedTimes prepared.LogDirectory [ correlation; "Deleted physical state for branch" ]

            let otherErased = loggedTimes prepared.LogDirectory [ prepared.OtherDeleteCorrelationId; "Deleted physical state for branch" ]

            let total = refusals prepared.LogDirectory correlation

            named
                "first-resend-after-restart-refused"
                (total - stopped.RefusalBaseline = 1 && refusedAttempts.Length = 1)
                $"refusals since the stop={total - stopped.RefusalBaseline}; refused attempts={refusedAttempts}"

            named
                "other-due-reminder-progresses-while-this-one-is-pending"
                (otherCounts.IsEmpty
                 && not otherReminderStored
                 && otherErased.Length = 1
                 && erased.Length = 1
                 && otherErased.Head < erased.Head)
                $"other stored counts={otherCounts}; other reminder stored={otherReminderStored}; other erased at {otherErased}; this Branch erased at {erased}"

            // The deferral moves the due time a minute past the refused attempt; the service delivers nothing sooner.
            let laterAttempts =
                acceptedAttempts @ erased
                |> List.filter (fun time -> refusedAttempts.Length = 1 && time > refusedAttempts.Head)
                |> List.sort

            named
                "next-attempt-waits-for-the-deferred-due-time"
                (refusedAttempts.Length = 1
                 && not laterAttempts.IsEmpty
                 && laterAttempts.Head - refusedAttempts.Head >= TimeSpan.FromMinutes 1.0)
                $"refused at {refusedAttempts}; later attempts={laterAttempts}"

            named "resend-accepted-before-erase" (not acceptedAttempts.IsEmpty && acceptedAttempts.Head < erased.Head) $"accepted at {acceptedAttempts}"

            let! finals = referenceSnapshotAsync state prepared.ReferenceIds

            let deletedOnce =
                List.zip prepared.ReferencesBefore finals
                |> List.forall (fun ((_, before), (_, after)) -> after = before @ [ correlation ])

            named "each-reference-deleted-once" deletedOnce $"References={finals}"
            let! deadLettered = deadLetteredAsync state correlation
            named "restart-nothing-dead-lettered" deadLettered.IsEmpty $"dead-lettered={deadLettered.Length}"
        }

/// Checks SaveEnabled and its event across the shared restart using API version 2023-10-01.
module internal BranchSaveRestartScenario =
    /// Pins each request independently so other scenarios retain their own client defaults.
    let private postAsync<'T> (route: string) (correlationId: string) (parameters: obj) =
        task {
            use request = new HttpRequestMessage(HttpMethod.Post, route)
            request.Headers.Add(Constants.ServerApiVersionHeaderKey, "2023-10-01")
            request.Headers.Add(Constants.CorrelationIdHeaderKey, correlationId)
            request.Content <- createJsonContent parameters
            use! response = Client.SendAsync(request)
            let! body = RestartDurabilityHelpers.requireOkAsync response

            return (deserialize<GraceReturnValue<'T>> body).ReturnValue
        }

    /// Sends each Save setting change with its own CorrelationId.
    let private setSaveAsync (repositoryId: string) (branchId: string) enabled =
        task {
            let change = Parameters.Branch.EnableFeatureParameters()
            change.OwnerId <- ownerId
            change.OrganizationId <- organizationId
            change.RepositoryId <- repositoryId
            change.BranchId <- branchId
            change.Enabled <- enabled
            change.CorrelationId <- generateCorrelationId ()
            let! _ = postAsync<string> "/branch/enableSave" change.CorrelationId change
            return change
        }

    /// Retains the ordered history before changing SaveEnabled on a child Branch.
    let private prepareBranchAsync repositoryId (branch: Branch.BranchDto) =
        task {
            let branchId = string branch.BranchId

            /// Reads the serialized events in the order returned by the Branch actor.
            let historyAsync () =
                let query = BranchServerTestHelpers.getBranchParameters repositoryId branchId
                postAsync<string array> "/branch/getEvents" query.CorrelationId query

            let! prior = historyAsync ()
            Assert.That(prior, Is.Not.Empty)
            let! change = setSaveAsync repositoryId branchId (not branch.SaveEnabled)

            /// Resolve each key independently and check the prior events and the one appended by this command.
            let verifyAsync () =
                task {
                    for id, name in [ branchId, ""; "", branch.BranchName ] do
                        let query = BranchServerTestHelpers.getBranchParameters repositoryId id
                        query.BranchName <- name
                        let! actual = postAsync<Branch.BranchDto> "/branch/get" query.CorrelationId query
                        Assert.That(actual.RepositoryId, Is.EqualTo(Guid.Parse repositoryId))
                        Assert.That(actual.BranchId, Is.EqualTo(branch.BranchId))
                        Assert.That(actual.BranchName, Is.EqualTo(branch.BranchName))
                        Assert.That(actual.SaveEnabled, Is.EqualTo(change.Enabled))

                    let! events = historyAsync ()
                    Assert.That(events.Length, Is.EqualTo(prior.Length + 1))
                    Assert.That(events |> Array.take prior.Length, Is.EqualTo(prior))
                    let appended = deserialize<Branch.BranchEvent> events[prior.Length]
                    Assert.That(appended.Metadata.CorrelationId, Is.EqualTo(change.CorrelationId))
                    Assert.That(appended.Event, Is.EqualTo(Branch.BranchEventType.EnabledSave change.Enabled))
                }

            return verifyAsync
        }

    /// Changes Save in both directions so a reset to either constant fails after the shared restart.
    let prepareAsync () =
        task {
            let! repositoryId = RestartDurabilityHelpers.createRepositoryAsync "restart-save-setting"
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let parent = Seq.head branches
            let! first = BranchServerTestHelpers.createBranchAsync repositoryId parent "save-setting"
            Assert.That(first.SaveEnabled, Is.True)
            let! verifyDisabled = prepareBranchAsync repositoryId first

            let! second = BranchServerTestHelpers.createBranchAsync repositoryId parent "save-setting-enable"
            let branchId = string second.BranchId
            let! _ = setSaveAsync repositoryId branchId false
            let query = BranchServerTestHelpers.getBranchParameters repositoryId branchId
            let! disabled = postAsync<Branch.BranchDto> "/branch/get" query.CorrelationId query
            Assert.That(disabled.BranchId, Is.EqualTo(second.BranchId))
            Assert.That(disabled.SaveEnabled, Is.False)
            let! verifyEnabled = prepareBranchAsync repositoryId disabled

            /// Checks each Branch against its own history and final command.
            let verifyBothAsync () =
                task {
                    do! verifyDisabled ()
                    do! verifyEnabled ()
                }

            return verifyBothAsync
        }

/// Issue #34: an Apply succeeds but its caller never reads the reply, and Grace.Server restarts before the caller retries.
/// The retry after the restart names the terminal that the first Apply recorded (Decision 34R1A), and publishes nothing
/// twice: the set keeps one Applied event and the receiving Branch keeps the same Promotion and References.
module internal LostApplyReplyRestartScenario =

    /// What the stores held after the first Apply, before the restart.
    type Context = { RepositoryId: string; BranchId: string; PromotionSetId: Guid; Terminal: ReferenceId; EventCount: int; References: ReferenceId array }

    /// Posts one PromotionSet route call for the fixture Repository and returns its status and body.
    let private postPromotionSetAsync (route: string) (parameters: Parameters.PromotionSet.PromotionSetParameters) repositoryId (promotionSetId: Guid) =
        task {
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.PromotionSetId <- $"{promotionSetId}"
            parameters.CorrelationId <- generateCorrelationId ()
            use! response = Client.PostAsync(route, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Reads the set's stored events through the ordinary route.
    let private readEventsAsync repositoryId promotionSetId =
        task {
            let! status, body =
                postPromotionSetAsync "/promotion-set/get-events" (Parameters.PromotionSet.GetPromotionSetEventsParameters()) repositoryId promotionSetId

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
            return (deserialize<GraceReturnValue<Grace.Types.PromotionSet.PromotionSetEvent array>> body).ReturnValue
        }

    /// The terminals named by the set's Applied events.
    let private appliedTerminals (events: Grace.Types.PromotionSet.PromotionSetEvent array) =
        events
        |> Array.choose (fun item ->
            match item.Event with
            | Grace.Types.PromotionSet.PromotionSetEventType.Applied terminal -> Some terminal
            | _ -> None)

    /// Applies a ready public PromotionSet and drops the reply, as a caller whose connection failed would. Then records
    /// what the stores hold, read through ordinary routes.
    let prepareAsync () =
        task {
            try
                let repositoryId = repositoryIds[0]
                let! target, promotionSetId = EventingIntegrationHelpers.createVisiblePromotionSetAsync ()
                let branchId = string target.BranchId

                // The caller discards the reply, so only the stores say what happened. It is written to the test output
                // only so a failed setup shows the server's answer.
                let! firstStatus, firstBody =
                    postPromotionSetAsync "/promotion-set/apply" (Parameters.PromotionSet.ApplyPromotionSetParameters()) repositoryId promotionSetId

                TestContext.Out.WriteLine($"#34 lost Apply reply: discarded first reply {int firstStatus}: {firstBody}")

                let! events = readEventsAsync repositoryId promotionSetId
                let terminal = appliedTerminals events |> Array.exactlyOne
                let! branch = BranchServerTestHelpers.getBranchAsync repositoryId branchId
                Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo terminal)
                let! references = BranchServerTestHelpers.getBranchReferencesAsync repositoryId branchId

                return
                    {
                        RepositoryId = repositoryId
                        BranchId = branchId
                        PromotionSetId = promotionSetId
                        Terminal = terminal
                        EventCount = events.Length
                        References = references |> Array.map (fun reference -> reference.ReferenceId) |> Array.sort
                    }
            with ex ->
                return raise (InvalidOperationException("Shared Grace.Server restart lost-Apply-reply preparation failed.", ex))
        }

    /// Retries the Apply on the restarted server with a new correlation, as the caller does, and checks that it reports
    /// the recorded terminal and changes nothing.
    let verifyAfterRestartAsync (context: Context) =
        task {
            let! status, body =
                postPromotionSetAsync "/promotion-set/apply" (Parameters.PromotionSet.ApplyPromotionSetParameters()) context.RepositoryId context.PromotionSetId

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body)
            let retried = deserialize<GraceReturnValue<string>> body
            Assert.That(retried.ReturnValue, Does.Contain("already applied"), body)
            Assert.That(string retried.Properties[nameof ReferenceId], Is.EqualTo(string context.Terminal), body)

            let! events = readEventsAsync context.RepositoryId context.PromotionSetId
            Assert.That(events.Length, Is.EqualTo context.EventCount, "The retry stores no PromotionSet event.")
            Assert.That(appliedTerminals events, Is.EqualTo [| context.Terminal |])

            let! branch = BranchServerTestHelpers.getBranchAsync context.RepositoryId context.BranchId
            Assert.That(branch.LatestPromotion.ReferenceId, Is.EqualTo context.Terminal)
            let! references = BranchServerTestHelpers.getBranchReferencesAsync context.RepositoryId context.BranchId

            Assert.That(
                references |> Array.map (fun reference -> reference.ReferenceId) |> Array.sort,
                Is.EqualTo context.References,
                "The retry creates no Reference."
            )

            TestContext.Out.WriteLine(
                $"#34 lost Apply reply across restart: set={context.PromotionSetId} terminal={context.Terminal} events={events.Length} references={references.Length}"
            )
        }

/// Exercises ordinary restart expectations around one deliberate Grace.Server stop/start window.
[<TestFixture>]
[<NonParallelizable>]
[<FixtureLifeCycle(LifeCycle.SingleInstance)>]
type SharedGraceServerRestartScenarios() =
    let mutable savedPoints = None
    let mutable agentSessionContext: AgentSessionRestartScenario.Context option = None
    let mutable approvalContext: ApprovalRestartScenario.Context option = None
    let mutable webhookContext: WebhookRestartScenario.Context option = None
    let mutable durabilityContext: RestartDurabilityScenario.Context option = None
    let mutable restartEvidence: GraceServerRestartEvidence option = None
    let mutable libraryExpiry: LibraryRestartScenarios.Context option = None
    let mutable libraryPending: LibraryRestartScenarios.Context option = None
    let mutable libraryAccepted: LibraryRestartScenarios.Context option = None
    let mutable libraryGap: LibraryRestartScenarios.Context option = None
    let mutable pendingRemovalContext: PendingRemovalRestartScenario.Context option = None
    let mutable lostOkContext: PhysicalDeletionRestartScenarios.Context option = None
    let mutable failedPassContext: PhysicalDeletionRestartScenarios.Context option = None
    let mutable wideReclaimContext: WideReclaimRestartScenario.Context option = None
    let mutable branchSaveAfterRestart: (unit -> System.Threading.Tasks.Task<unit>) option = None
    let mutable accessControlAfterRestart: (unit -> System.Threading.Tasks.Task<unit>) option = None
    let mutable branchDeletionResendContext: BranchDeletionResendRestartScenario.Context option = None
    let mutable lostApplyReplyContext: LostApplyReplyRestartScenario.Context option = None

    /// Requires preparation state produced by this fixture's one-time setup.
    let requireContext scenarioName context =
        context
        |> Option.defaultWith (fun () -> invalidOp $"Shared Grace.Server restart context was unavailable for {scenarioName} post-restart verification.")

    /// Prepares every scenario against one server process, then performs the fixture's only restart.
    [<OneTimeSetUp>]
    member _.PrepareAndRestartAsync() =
        task {
            try
                let! beforeRestartHealth = Client.GetAsync("/healthz")
                let! beforeRestartHealthBody = beforeRestartHealth.Content.ReadAsStringAsync()
                Assert.That(beforeRestartHealth.StatusCode, Is.EqualTo(HttpStatusCode.OK), beforeRestartHealthBody)
            with ex ->
                return raise (InvalidOperationException("Shared Grace.Server restart server-health preparation failed.", ex))

            let! privateSave = PrivateDirectorySave.prepareAsync "RepositoryContributor"
            do! PrivateDirectorySave.verifyAsync privateSave
            let! points = SavedPoints.prepareAsync ()
            savedPoints <- Some(points, privateSave)

            let! preparedAgentSession = AgentSessionRestartScenario.prepareAsync ()
            agentSessionContext <- Some preparedAgentSession

            let! receiving, promotionSetId = EventingIntegrationHelpers.createVisiblePromotionSetAsync ()
            let! preparedApproval = ApprovalRestartScenario.prepareAsync (string receiving.BranchId) promotionSetId
            approvalContext <- Some preparedApproval
            let! _, unprotected = EventingIntegrationHelpers.createVisiblePromotionSetAsync ()
            let! _ = EventingIntegrationHelpers.applyVisiblePromotionSetAsync unprotected
            let! preparedLostApplyReply = LostApplyReplyRestartScenario.prepareAsync ()
            lostApplyReplyContext <- Some preparedLostApplyReply

            let! preparedWebhook = WebhookRestartScenario.prepareAsync ()
            webhookContext <- Some preparedWebhook

            let! preparedDurability = RestartDurabilityScenario.prepareAsync ()
            durabilityContext <- Some preparedDurability

            let! expiryRepository = RestartDurabilityHelpers.createRepositoryAsync "restart-library-expiry"
            let! expiry = LibraryRestartScenarios.prepareContentAsync expiryRepository LibraryRestartScenarios.Expiry
            libraryExpiry <- Some expiry
            let! acceptedRepository = RestartDurabilityHelpers.createRepositoryAsync "restart-library-accepted"
            let! accepted = LibraryRestartScenarios.prepareContentAsync acceptedRepository LibraryRestartScenarios.AcceptedReplay
            libraryAccepted <- Some accepted
            let! gapRepository = RestartDurabilityHelpers.createRepositoryAsync "restart-library-gap"
            let! gap = LibraryRestartScenarios.prepareVisibilityGapAsync gapRepository
            libraryGap <- Some gap
            let! pendingRepository = RestartDurabilityHelpers.createRepositoryAsync "restart-library-pending"
            let! pending = LibraryRestartScenarios.prepareContentAsync pendingRepository LibraryRestartScenarios.PendingRecovery
            libraryPending <- Some pending

            let! preparedPendingRemovals = PendingRemovalRestartScenario.prepareAsync ()
            pendingRemovalContext <- Some preparedPendingRemovals

            // Never raise: a preparation or stopped-server failure is kept in the context and reported by its own test.
            let! preparedLostOk = PhysicalDeletionRestartScenarios.prepareAsync PhysicalDeletionRestartScenarios.LostOk
            lostOkContext <- Some preparedLostOk

            let! preparedFailedPass = PhysicalDeletionRestartScenarios.prepareAsync PhysicalDeletionRestartScenarios.FailsBetweenCounterDecrementAndEdgeRemoval

            failedPassContext <- Some preparedFailedPass

            let! preparedWideReclaim = WideReclaimRestartScenario.prepareAsync ()
            wideReclaimContext <- Some preparedWideReclaim

            try
                let! verifyAccessControl = AccessControlRepositoryPartitionScenario.prepareAsync ()
                accessControlAfterRestart <- Some verifyAccessControl
            with ex ->
                accessControlAfterRestart <- Some(fun () -> System.Threading.Tasks.Task.FromException<unit>(ex))

            try
                let! verifyBranchSave = BranchSaveRestartScenario.prepareAsync ()
                branchSaveAfterRestart <- Some verifyBranchSave
            with ex ->
                branchSaveAfterRestart <- Some(fun () -> System.Threading.Tasks.Task.FromException<unit>(ex))

            let! preparedBranchDeletionResend = BranchDeletionResendRestartScenario.prepareAsync ()
            branchDeletionResendContext <- Some preparedBranchDeletionResend

            // Captured before the restart: the restart holds the shared host lock while the stopped-server callback runs,
            // so the callback must not ask `AspireTestHost.startAsync` for it.
            let! hostState = AspireTestHost.startAsync testUserId

            /// Edits expiry, visibility-gap, workflow and reminder documents, and reads the #1405 reminder back, only after
            /// observing Grace.Server stopped.
            let prepareWhileStopped () =
                task {
                    do! expiry.PrepareWhileStoppedAsync()
                    do! gap.PrepareWhileStoppedAsync()
                    do! PhysicalDeletionRestartScenarios.prepareWhileStoppedAsync hostState preparedLostOk
                    do! PhysicalDeletionRestartScenarios.prepareWhileStoppedAsync hostState preparedFailedPass
                    do! WideReclaimRestartScenario.prepareWhileStoppedAsync hostState preparedWideReclaim
                    do! BranchDeletionResendRestartScenario.prepareWhileStoppedAsync hostState preparedBranchDeletionResend
                }

            let! observedRestart =
                task {
                    try
                        return!
                            AspireTestHost.restartGraceServerWithOfflinePreparationAsync
                                (RestartDurabilityHelpers.getSharedHostState ())
                                "SharedGraceServerRestartScenarios.PrepareAndRestartAsync"
                                prepareWhileStopped
                    with ex ->
                        return raise (InvalidOperationException("Shared Grace.Server restart phase failed.", ex))
                }

            restartEvidence <- Some observedRestart
        }

    /// Checks both Branch lookups and ordered event history after restart using API version 2023-10-01.
    [<Test>]
    member _.V1BranchSaveSettingSurvivesRestartByIdAndName() = (requireContext "v1 Branch Save setting" branchSaveAfterRestart) ()

    /// Verifies persisted Branch grants and the paged query after the shared server restart.
    [<Test>]
    member _.PersistedScopesAndPagedBranchGrantQueryAgree() = (requireContext "AccessControl repository partition" accessControlAfterRestart) ()

    /// Reads the saved file and Reference and verifies full point routing against the retained store.
    [<Test>]
    member _.SavedPointsSurviveRestart() =
        task {
            let points, privateSave = requireContext "Saved points" savedPoints
            do! SavedPoints.verifyAsync points
            do! PrivateDirectorySave.verifyAsync privateSave
        }

    /// Verifies fresh restart transitions, HTTP readiness, and `/healthz` after the shared restart.
    [<Test>]
    member _.GraceServerRestartRetainsFreshReadinessAndHealthEvidence() =
        task {
            let restart = requireContext "server health" restartEvidence
            use _ = Assert.EnterMultipleScope()

            Assert.That(restart.CommandCompletedAt, Is.GreaterThanOrEqualTo(restart.CommandStartedAt))
            Assert.That(restart.NonReadyEventObservedAt, Is.GreaterThan(restart.CommandCompletedAt))

            Assert.That(
                String.Equals(restart.NonReadyResourceState, "Running", StringComparison.OrdinalIgnoreCase)
                && String.Equals(restart.NonReadyHealthStatus, "Healthy", StringComparison.OrdinalIgnoreCase),
                Is.False,
                $"Expected a fresh non-ready observation, got state={restart.NonReadyResourceState}; health={restart.NonReadyHealthStatus}."
            )

            Assert.That(restart.ResourceEventObservedAt, Is.GreaterThan(restart.NonReadyEventObservedAt))
            Assert.That(restart.ResourceState, Is.EqualTo("Healthy"))
            Assert.That(restart.HttpReadyObservedAt, Is.GreaterThan(restart.ResourceEventObservedAt))

            let! afterRestartHealth = Client.GetAsync("/healthz")
            let! afterRestartHealthBody = afterRestartHealth.Content.ReadAsStringAsync()
            Assert.That(afterRestartHealth.StatusCode, Is.EqualTo(HttpStatusCode.OK), afterRestartHealthBody)
        }

    /// Verifies active Agent Sessions remain process-local across the shared restart.
    [<Test>]
    member _.ActiveAgentSessionsAreProcessLocalAcrossRestart() =
        AgentSessionRestartScenario.verifyAfterRestartAsync (requireContext "Agent Session" agentSessionContext)

    /// Issue #34: an Apply whose caller never read the reply reports its recorded terminal when retried after the
    /// shared restart, and stores nothing new.
    [<Test>]
    member _.AnApplyWhoseReplyWasLostReportsItsRecordedTerminalAfterRestart() =
        LostApplyReplyRestartScenario.verifyAfterRestartAsync (requireContext "#34 lost Apply reply" lostApplyReplyContext)

    /// Verifies Approval policies and generated requests survive across the shared restart.
    [<Test>]
    member _.ApprovalPoliciesAndRequestsSurviveRestartAndApplyStillRequiresApproval() =
        ApprovalRestartScenario.verifyAfterRestartAsync (requireContext "Approval" approvalContext)

    /// Verifies Webhook rules survive the shared restart and deliveries remain process-local.
    [<Test>]
    member _.WebhookRuleSurvivesRestartAndDeliveriesAreProcessLocal() = WebhookRestartScenario.verifyAfterRestartAsync (requireContext "Webhook" webhookContext)

    /// Verifies durable actor state rehydrates and continues across the shared restart.
    [<Test>]
    member _.DurableActorStateRehydratesAcrossGraceServerProjectRestart() =
        RestartDurabilityScenario.verifyAfterRestartAsync (requireContext "durable actor state" durabilityContext)

    /// Rejects expired preparations while replaying the already accepted operation unchanged. Its last statement writes a
    /// fixed, value-free line to NUnit progress and standard error, so default `dotnet test` output names the pass.
    [<Test>]
    member _.LibraryPreparationExpiryPreservesRejectionAndAcceptedReplay() =
        task {
            do! (requireContext "Library preparation expiry" libraryExpiry).VerifyAfterRestartAsync()

            let receipt = "Grace.Server.Tests progress: #1145 receipt LibraryPreparationExpiryPreservesRejectionAndAcceptedReplay passed"
            TestContext.Progress.WriteLine(receipt)
            TestContext.Progress.Flush()
            Console.Error.WriteLine(receipt)
            Console.Error.Flush()
        }

    /// Recovers the retained decision after a real intervening counter add without repeating accounting.
    [<Test>]
    member _.LibraryPendingRecoveryPreservesInterveningCounterAndReceipt() =
        (requireContext "Library pending recovery" libraryPending).VerifyAfterRestartAsync()

    /// Replays accepted content and baseline continuation without changing durable accounting snapshots.
    [<Test>]
    member _.LibraryUploadAcceptReadAndRestartReplayUseOneTrackedManifestReference() =
        (requireContext "Library accepted content" libraryAccepted).VerifyAfterRestartAsync()

    /// Holds the change cursor at a missing document and resumes from the retained continuation token.
    [<Test>]
    member _.LibraryVisibilityGapPreservesChangePageContinuation() = (requireContext "Library change-page visibility gap" libraryGap).VerifyAfterRestartAsync()

    /// #1157: a counter's full pending-removal list survives the restart; a new removal is refused, a withheld removal
    /// replays and confirms once without a second decrement, and a drained slot admits a new removal.
    [<Test>]
    member _.ManifestCounterPendingRemovalsSurviveRestartAndReplayOnce() =
        task {
            do! PendingRemovalRestartScenario.verifyAfterRestartAsync (requireContext "manifest counter pending removals" pendingRemovalContext)
            ManifestCounterFixtures.writeReceipt "ManifestCounterPendingRemovalsSurviveRestartAndReplayOnce passed"
        }

    /// #1157 lost Ok: a DirectoryVersion's whole physical-deletion pass answers Ok through the Reminder grain, the reply is
    /// withheld from the delivering caller, and the reminder service's redelivery after the restart changes nothing.
    [<Test>]
    member _.PhysicalDeletionWhoseOkReplyIsLostIsRedeliveredAfterRestartAndChangesNothing() =
        task {
            do! PhysicalDeletionRestartScenarios.verifyAfterRestartAsync (requireContext "physical deletion lost Ok" lostOkContext)
            ManifestCounterFixtures.writeReceipt "PhysicalDeletionWhoseOkReplyIsLostIsRedeliveredAfterRestartAndChangesNothing passed"
        }

    /// #1157 real caller interrupted between the counter's durable decrement and the edge removal, by a staged workflow
    /// record that refuses the release's workflow start; the reminder service's retry after the restart replays the
    /// pending removal once and finishes the deletion.
    [<Test>]
    member _.PhysicalDeletionThatFailsBetweenCounterDecrementAndEdgeRemovalReplaysThePendingRemovalOnceAfterRestart() =
        task {
            do! PhysicalDeletionRestartScenarios.verifyAfterRestartAsync (requireContext "physical deletion failed pass" failedPassContext)

            ManifestCounterFixtures.writeReceipt "PhysicalDeletionThatFailsBetweenCounterDecrementAndEdgeRemovalReplaysThePendingRemovalOnceAfterRestart passed"
        }

    /// #1401 15A: a reclaim stopped at its limit of 100 before the restart continues after it from the position its
    /// reminder saved, under Grace.Server's own reminder service, and clears the directory; every child is reclaimed and
    /// the Checkpoint's shared content is kept.
    [<Test>]
    member _.AReclaimStoppedAtItsLimitContinuesFromItsSavedPositionAfterRestart() =
        task {
            do! WideReclaimRestartScenario.verifyAfterRestartAsync (requireContext "wide reclaim" wideReclaimContext)
            ManifestCounterFixtures.writeReceipt "AReclaimStoppedAtItsLimitContinuesFromItsSavedPositionAfterRestart passed"
        }

    /// #1405: a Branch delete whose event Service Bus refused keeps its stored reminder and Branch across the restart;
    /// the reminder service then resends the event, lets another due reminder finish while this one waits, and erases
    /// the Branch once its References follow the delete.
    [<Test>]
    member _.RefusedBranchDeleteEventIsResentByTheReminderServiceAfterRestart() =
        BranchDeletionResendRestartScenario.verifyAfterRestartAsync (requireContext "#1405 Branch delete resend" branchDeletionResendContext)

/// Checks a shared ContentBlock through one isolated restart and a real Reminder delivery.
[<TestFixture; NonParallelizable>]
type UploadHoldRestartScenario() =
    /// Expires A without sending it a command, then completes B and reads its saved bytes.
    [<Test; Explicit("Run alone to reuse the original staging SAS across a dedicated server restart.")>]
    member _.SharedBlockSurvivesIdleSessionExpiry() =
        task {
            let! state = AspireTestHost.startAsync testUserId
            let! repo = RestartDurabilityHelpers.createRepositoryAsync "hold-restart"
            let rid = Guid.Parse repo
            let run = Environment.GetEnvironmentVariable("GRACE_TEST_RUN_ID")
            TestContext.Out.WriteLine($"run={run} topic={state.ServiceBusTopic} db={state.CosmosDatabaseName} repo={repo}")
            let a, b = Guid.NewGuid(), Guid.NewGuid()
            let correlation = generateCorrelationId ()

            let bytes = RandomNumberGenerator.GetBytes(int ManifestEligibilityPolicy.Default.ThresholdBytes + 4096)

            let split = bytes.Length / 2
            let shared = StorageManifestUploadHelpers.encodeBlock bytes[.. split - 1]
            let last = StorageManifestUploadHelpers.encodeBlock bytes[split..]

            let blocks = [| shared, 0L, int64 split; last, int64 split, int64 (bytes.Length - split) |]

            let manifest = StorageManifestUploadHelpers.manifestForBlocks StoragePoolRouting.defaultStoragePoolId bytes blocks
            let scope id = $"/{id}.mp4"

            /// Each session uploads its own staging copy.
            let prepare id =
                task {
                    let! _ = StorageManifestUploadHelpers.startManifestUploadSession repo correlation id (scope id) "start" manifest "restart"

                    let! _, request, uri =
                        StorageManifestUploadHelpers.confirmUploadedBlockWithRequest repo correlation id (scope id) shared 0L (int64 split) "register" "confirm"

                    return request, uri
                }

            let! delayed, uri = prepare a
            let! _ = prepare b
            let blob = StorageManifestUploadHelpers.finalContentBlockClientFromUploadUri uri shared.Address
            let! original = blob.GetPropertiesAsync()

            /// Before finalization the shared hold pair identifies the block even when Metadata is empty.
            let readHolds () =
                task {
                    let! histories = LibraryActorSnapshots.read<ContentBlockMetadataEvent array> state Grace.Actors.Constants.StateName.ContentBlockMetadata

                    return
                        histories
                        |> Array.map (Array.fold (fun dto e -> ContentBlockMetadataDto.UpdateDto e dto) ContentBlockMetadataDto.Empty)
                        |> Array.filter (fun dto -> dto.UploadHolds.Contains(rid, b) || dto.RetiredUploadHolds.Contains(rid, b))
                        |> Array.exactlyOne
                }

            let! before = readHolds ()
            Assert.That(before.UploadHolds, Is.EqualTo(set [ rid, a; rid, b ]))

            let belongs id (events: UploadSessionEvent array) =
                events
                |> Array.exists (fun e ->
                    match e.Event with
                    | UploadSessionEventType.Started s -> s.RepositoryId = rid && s.UploadSessionId = id
                    | _ -> false)

            /// Move each event by the same duration, preserving progress order.
            let offline () =
                task {
                    for id, minutes in [ a, 75L; b, 5L ] do
                        let! _ =
                            LibraryActorSnapshots.rewriteFrom<UploadSessionEvent array>
                                state
                                state.CosmosContainerName
                                Grace.Actors.Constants.StateName.UploadSession
                                (belongs id)
                                (Array.map (fun e ->
                                    { e with Metadata = { e.Metadata with Timestamp = e.Metadata.Timestamp.Minus(Duration.FromMinutes minutes) } }))
                                $"progress {id}"

                        ()

                    let! _ =
                        LibraryActorSnapshots.rewriteFrom<ReminderWrapper>
                            state
                            state.CosmosContainerName
                            Grace.Actors.Constants.StateName.Reminder
                            (fun w ->
                                match w.Reminder.State with
                                | ReminderState.UploadSessionPhysicalDeletion s -> s.RepositoryId = rid && s.UploadSessionId = a
                                | _ -> false)
                            (fun w ->
                                let next = ReminderWrapper()

                                next.Reminder <- { w.Reminder with ReminderTime = (getCurrentInstant ()).Minus(Duration.FromMinutes 1L) }

                                next)
                            $"wake {a}"

                    ()
                }

            let! restart =
                AspireTestHost.restartGraceServerWithOfflinePreparationAsync
                    (RestartDurabilityHelpers.getSharedHostState ())
                    "SharedBlockSurvivesIdleSessionExpiry"
                    offline

            let timer = Diagnostics.Stopwatch.StartNew()
            let mutable expired = false
            let mutable observation = "No snapshot read"

            while not expired && timer.Elapsed < TimeSpan.FromMinutes 2. do
                do! Threading.Tasks.Task.Delay 1500
                let! sessions = LibraryActorSnapshots.read<UploadSessionEvent array> state Grace.Actors.Constants.StateName.UploadSession
                let! holds = readHolds ()

                let history = sessions |> Array.tryFind (belongs a)

                let sawExpiry =
                    history
                    |> Option.exists (
                        Array.exists (fun e ->
                            match e.Event with
                            | UploadSessionEventType.Expired _ -> true
                            | _ -> false)
                    )

                observation <- $"A={a} present={history.IsSome} Expired={sawExpiry} B={b} active={holds.UploadHolds} retired={holds.RetiredUploadHolds}"

                expired <- sawExpiry && holds.RetiredUploadHolds.Contains(rid, a)

            Assert.That(expired, Is.True, $"Reminder timeout after {timer.Elapsed} repo={repo} {observation}")
            let! after = readHolds ()
            Assert.That(after.UploadHolds, Is.EqualTo(set [ rid, b ]))
            Assert.That(after.RetiredUploadHolds, Is.EqualTo(set [ rid, a ]))
            let! stagedETag = StorageManifestUploadHelpers.restageForConfirmation delayed uri "delayed"
            TestContext.Out.WriteLine($"expired={a} active={b} stagedETag={stagedETag}")
            let! refusal = StorageManifestUploadHelpers.postUploadSessionBadRequest "/storage/confirmContentBlockUpload" delayed
            use body = System.Text.Json.JsonDocument.Parse refusal

            Assert.That(
                body.RootElement.GetProperty("Error").GetString(),
                Is.EqualTo("UploadSession must be active before confirming a ContentBlock upload; current state is RetentionPending.")
            )
            // The final ETag detects an overwrite. It cannot tell us whether materialization was attempted.
            let! post = blob.GetPropertiesAsync()
            Assert.That(post.Value.ETag, Is.EqualTo original.Value.ETag)
            let! refused = readHolds ()
            Assert.That(refused.UploadHolds, Is.EqualTo after.UploadHolds)
            Assert.That(refused.RetiredUploadHolds, Is.EqualTo after.RetiredUploadHolds)

            let! _ =
                StorageManifestUploadHelpers.confirmUploadedBlock
                    repo
                    correlation
                    b
                    (scope b)
                    last
                    (int64 split)
                    (int64 (bytes.Length - split))
                    "register2"
                    "confirm2"

            let! _ = StorageManifestUploadHelpers.finalizeManifestUpload repo correlation b (scope b) "finish" manifest
            let file = StorageManifestUploadHelpers.manifestBackedFileVersion (RelativePath $"{b}.mp4") bytes manifest
            let! reference, root = StorageManifestUploadHelpers.saveManifestReferenceWithRoot repo file

            do!
                AspireTestHost.waitForExactRelationshipAsync
                    state
                    (Grace.Types.ManifestContributionAccounting.ExactRelationship.DirectoryVersionManifest
                        { RepositoryId = rid; StoragePoolId = manifest.StoragePoolId; ManifestAddress = manifest.ManifestAddress; DirectoryVersionId = root })

            let! download = StorageManifestUploadHelpers.getManifestFileDownloadUri repo correlation reference file
            let! actual = StorageManifestUploadHelpers.downloadFileWithSas download
            Assert.That(actual, Is.EqualTo bytes)

            TestContext.Out.WriteLine(
                $"repo={repo} A={a} B={b} stopped={restart.NonReadyResourceState} block={shared.Address} ETag={post.Value.ETag} bytes={actual.Length}"
            )
        }
