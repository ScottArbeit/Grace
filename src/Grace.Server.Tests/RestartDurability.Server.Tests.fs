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
            blobUriWithSasToken
                .AbsolutePath
                .Trim('/')
                .Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map Uri.UnescapeDataString

        let isPathStyleAzurite =
            blobUriWithSasToken.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(blobUriWithSasToken.Host)
               |> fst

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
            Assert.That(uploadUriResponse.Content.Headers.ContentType, Is.Null)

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
    let pendingOperationIds (counter: RepositoryContentCounterDto) =
        counter.PendingRemovals
        |> List.map (fun pending -> pending.OperationId)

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

                    if firstRemoval.IsNone then firstRemoval <- Some decision

                    withheld.Add operationId
                    index <- index + 1

                let! saturated = counter.Get(generateCorrelationId ())

                use _ = Assert.EnterMultipleScope()
                Assert.That(saturated.PendingRemovals, Has.Length.EqualTo 128, "The pending list holds exactly 128.")
                Assert.That(pendingOperationIds saturated, Is.EqualTo(List.ofSeq withheld), "The pending list holds exactly the withheld removals.")
                Assert.That(saturated.Count, Is.EqualTo(before.Count + 1L), "One synthetic holder stays counted.")

                Assert.That(
                    saturated.Revision,
                    Is.EqualTo(
                        before.Revision
                        + int64 (holders.Length + ExpectedPendingRemovalCap)
                    ),
                    "Every add and every withheld removal moves the revision once."
                )

                // The last withheld removal lowered the count from the unreleased holder plus one to that holder alone.
                let lastStagedRemoval =
                    {
                        OperationId = withheld[withheld.Count - 1]
                        Operation = RepositoryContentCounterChangeOperation.Removed
                        PreviousCount = before.Count + 2L
                        CurrentCount = before.Count + 1L
                        Revision =
                            before.Revision
                            + int64 (holders.Length + ExpectedPendingRemovalCap)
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
            with
            | ex -> return raise (InvalidOperationException("Shared Grace.Server restart pending-removal preparation failed.", ex))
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
            with
            | ex -> return raise (InvalidOperationException("Shared Grace.Server restart durable actor preparation failed.", ex))
        }

    /// Confirms the prepared actor state rehydrates and continues correctly after restart.
    let verifyAfterRestartAsync context =
        task {
            let! ownerAfterRestart = RestartDurabilityHelpers.getOwnerAsync ()
            Assert.That(ownerAfterRestart.OwnerId, Is.EqualTo(Guid.Parse(ownerId)))

            let! repositoryAfterRestart = RestartDurabilityHelpers.getRepositoryAsync context.RepositoryId
            Assert.That(repositoryAfterRestart.RepositoryId, Is.EqualTo(context.RepositoryBeforeRestart.RepositoryId))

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

/// Exercises ordinary restart expectations around one deliberate Grace.Server stop/start window.
[<TestFixture>]
[<NonParallelizable>]
[<FixtureLifeCycle(LifeCycle.SingleInstance)>]
type SharedGraceServerRestartScenarios() =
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
            with
            | ex -> return raise (InvalidOperationException("Shared Grace.Server restart server-health preparation failed.", ex))

            let! preparedAgentSession = AgentSessionRestartScenario.prepareAsync ()
            agentSessionContext <- Some preparedAgentSession

            let! preparedApproval = ApprovalRestartScenario.prepareAsync ()
            approvalContext <- Some preparedApproval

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

            /// Edits expiry and visibility-gap documents only after observing Grace.Server stopped.
            let prepareWhileStopped () =
                task {
                    do! expiry.PrepareWhileStoppedAsync()
                    do! gap.PrepareWhileStoppedAsync()
                }

            let! observedRestart =
                task {
                    try
                        return!
                            AspireTestHost.restartGraceServerWithOfflinePreparationAsync
                                (RestartDurabilityHelpers.getSharedHostState ())
                                "SharedGraceServerRestartScenarios.PrepareAndRestartAsync"
                                prepareWhileStopped
                    with
                    | ex -> return raise (InvalidOperationException("Shared Grace.Server restart phase failed.", ex))
                }

            restartEvidence <- Some observedRestart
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

    /// Verifies Approval policies are lost while generated requests remain actor-backed across the shared restart.
    [<Test>]
    member _.ApprovalPolicyStoreIsProcessLocalWhileGeneratedRequestsRemainActorBackedAcrossRestart() =
        ApprovalRestartScenario.verifyAfterRestartAsync (requireContext "Approval" approvalContext)

    /// Verifies Webhook rules and HTTP-observable deliveries remain process-local across the shared restart.
    [<Test>]
    member _.WebhookRuleAndHttpObservableDeliveriesAreProcessLocalAcrossRestart() =
        WebhookRestartScenario.verifyAfterRestartAsync (requireContext "Webhook" webhookContext)

    /// Verifies durable actor state rehydrates and continues across the shared restart.
    [<Test>]
    member _.DurableActorStateRehydratesAcrossGraceServerProjectRestart() =
        RestartDurabilityScenario.verifyAfterRestartAsync (requireContext "durable actor state" durabilityContext)

    /// Rejects expired preparations while replaying the already accepted operation unchanged.
    [<Test>]
    member _.LibraryPreparationExpiryPreservesRejectionAndAcceptedReplay() =
        (requireContext "Library preparation expiry" libraryExpiry)
            .VerifyAfterRestartAsync()

    /// Recovers the retained decision after a real intervening counter add without repeating accounting.
    [<Test>]
    member _.LibraryPendingRecoveryPreservesInterveningCounterAndReceipt() =
        (requireContext "Library pending recovery" libraryPending)
            .VerifyAfterRestartAsync()

    /// Replays accepted content and baseline continuation without changing durable accounting snapshots.
    [<Test>]
    member _.LibraryUploadAcceptReadAndRestartReplayUseOneTrackedManifestReference() =
        (requireContext "Library accepted content" libraryAccepted)
            .VerifyAfterRestartAsync()

    /// Holds the change cursor at a missing document and resumes from the retained continuation token.
    [<Test>]
    member _.LibraryVisibilityGapPreservesChangePageContinuation() =
        (requireContext "Library change-page visibility gap" libraryGap)
            .VerifyAfterRestartAsync()

    /// #1157: a counter's full pending-removal list survives the restart; a new removal is refused, a withheld removal
    /// replays and confirms once without a second decrement, and a drained slot admits a new removal.
    [<Test>]
    member _.ManifestCounterPendingRemovalsSurviveRestartAndReplayOnce() =
        task {
            do! PendingRemovalRestartScenario.verifyAfterRestartAsync (requireContext "manifest counter pending removals" pendingRemovalContext)
            ManifestCounterFixtures.writeReceipt "ManifestCounterPendingRemovalsSurviveRestartAndReplayOnce passed"
        }
