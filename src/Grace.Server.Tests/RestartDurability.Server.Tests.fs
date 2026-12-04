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

/// #1157 real-caller interruption. A saved root DirectoryVersion holds two manifests. Its physical deletion is delivered
/// through the production Reminder grain, which reaches the DirectoryVersion grain and the manifest counters inside the
/// hosted silo. The first delivery releases manifest A (counter write, edge removal and confirmation all complete) and
/// stops at manifest B, whose counter already holds 128 unconfirmed removals. Its reply is lost at the delivering
/// caller: a test-only decorator lets `Remind` finish in the silo, records the reply, and hands the caller
/// `ReminderReplyLost` instead. A new holder of manifest A is added, and Grace.Server restarts. Afterwards one slot of B
/// drains, and Grace.Server's own reminder service redelivers the reminder. The interruption sits at the reply boundary
/// of the reminder delivery, after a partial durable pass; it is not between the counter's write and the edge removal,
/// which only an in-silo seam could reach.
module internal PhysicalDeletionReplyLossRestartScenario =
    open Grace.Actors.Interfaces
    open Grace.Types.ManifestContributionAccounting
    open Grace.Types.RepositoryContentCounter
    open Microsoft.Azure.Cosmos
    open Orleans
    open System.Text.Json
    open System.Threading.Tasks

    /// Raised by the reply-loss boundary in place of the reply it withheld from the delivering caller.
    exception ReminderReplyLost of string

    /// Test-only decorator at the reply boundary between a reminder delivery and the Reminder grain. `Remind` runs to
    /// completion in the hosted silo; the boundary records the reply and raises `ReminderReplyLost` to the caller instead.
    /// Every other member passes straight through.
    type ReminderReplyLossBoundary(inner: IReminderActor) =
        let withheld = ResizeArray<Result<unit, GraceError>>()

        /// The replies the boundary withheld, in order.
        member _.WithheldReplies = List.ofSeq withheld

        interface IReminderActor with
            member _.Create reminder correlationId = inner.Create reminder correlationId
            member _.GetOrAdd reminder correlationId = inner.GetOrAdd reminder correlationId
            member _.Delete correlationId = inner.Delete correlationId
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

    /// Delivers one reminder the way `ReminderService` does, bounded to two minutes.
    let deliverAsync (reminder: IReminderActor) (correlationId: CorrelationId) =
        task {
            try
                match! (reminder.Remind correlationId)
                           .WaitAsync(TimeSpan.FromMinutes(2.0))
                    with
                | Ok () ->
                    do! reminder.Delete correlationId
                    return Completed
                | Error error -> return Kept error
            with
            | ReminderReplyLost _ -> return ReplyLost
        }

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
                let! _ = container.ReadItemAsync<JsonElement>(key.ItemId, PartitionKey key.PartitionKey)
                return true
            with
            | :? CosmosException as ex when ex.StatusCode = HttpStatusCode.NotFound -> return false
        }

    /// Waits up to `timeout` for one exact relationship to be present or absent, and reports whether it got there.
    let waitForRelationshipAsync state relationship (expectedPresent: bool) (timeout: TimeSpan) =
        task {
            let deadline = DateTime.UtcNow + timeout
            let! first = relationshipPresentAsync state relationship
            let mutable present = first

            while present <> expectedPresent
                  && DateTime.UtcNow < deadline do
                do! Task.Delay(TimeSpan.FromMilliseconds(250.0))
                let! next = relationshipPresentAsync state relationship
                present <- next

            return present = expectedPresent
        }

    /// Fails preparation with a plain exception, so the shared restart fixture keeps running and this scenario's own
    /// test reports the failure.
    let require condition (message: string) = if not condition then invalidOp message

    /// Everything the interrupted delivery left, read before the restart.
    type Prepared =
        {
            RepositoryId: Guid
            RootDirectoryVersionId: DirectoryVersionId
            /// Manifest A: released and confirmed by the interrupted delivery.
            ReleasedEdge: DirectoryVersionManifestRelationship
            /// Manifest B: its full counter refused the interrupted delivery before any change.
            WaitingEdge: DirectoryVersionManifestRelationship
            ReminderId: ReminderId
            ReminderTimeAsCreated: Instant
            /// What the delivering caller recorded for the interrupted delivery.
            Outcome: DeliveryOutcome
            /// The replies the boundary withheld from the caller.
            WithheldReplies: Result<unit, GraceError> list
            ReleasedBeforeInterruption: RepositoryContentCounterDto
            ReleasedAfterInterruption: RepositoryContentCounterDto
            ReleasedEdgePresentAfterInterruption: bool
            WaitingSaturation: ManifestCounterFixtures.Saturation
            WaitingAfterInterruption: RepositoryContentCounterDto
            WaitingEdgePresentAfterInterruption: bool
            ReminderAfterInterruption: ReminderDto
            InterveningAddOperationId: RepositoryContentCounterOperationId
            ReleasedAfterInterveningAdd: RepositoryContentCounterDto
        }

    /// The prepared scenario, or the exception that stopped its preparation.
    type Context = { Prepared: Result<Prepared, exn> }

    /// Saves a root DirectoryVersion holding two manifests, removes its reference root through the Reference's own
    /// physical-deletion reminder, fills manifest B's counter, and runs the interrupted delivery before the restart.
    let prepareAsync () =
        task {
            try
                let state = RestartDurabilityHelpers.getSharedHostState ()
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

                /// Uploads one manifest and returns the file that holds it.
                let uploadFileAsync (firstByte: byte) =
                    task {
                        let! uploadCorrelationId, uploadSessionId, _, manifest =
                            RestartDurabilityHelpers.createConfirmedUploadSessionWithFirstByteAsync repositoryId firstByte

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
                        return fileVersion, manifest
                    }

                let! first = uploadFileAsync 61uy
                let! second = uploadFileAsync 62uy

                // Physical deletion walks the manifests in the DirectoryVersion's file order, so the files are kept in
                // ordinal path order: the first is released before the second is refused.
                let files =
                    [| first; second |]
                    |> Array.sortWith (fun (left, _) (right, _) -> String.CompareOrdinal(left.RelativePath, right.RelativePath))

                let releasedFile, releasedManifest = files[0]
                let waitingFile, waitingManifest = files[1]

                let entries =
                    files
                    |> Array.map (fun (fileVersion, _) ->
                        Grace.Shared.Services.DirectoryVersionPreimageEntry.File
                            fileVersion.RelativePath
                            fileVersion.Size
                            fileVersion.Blake3Hash
                            fileVersion.Sha256Hash)

                let rootPath = RelativePath Constants.RootDirectoryPath

                let root =
                    DirectoryVersion.CreateWithHashes
                        (Guid.NewGuid())
                        (Guid.Parse ownerId)
                        (Guid.Parse organizationId)
                        repositoryGuid
                        rootPath
                        (Grace.Shared.Services.computeSha256ForDirectoryEntries rootPath entries)
                        (Grace.Shared.Services.computeBlake3ForDirectory rootPath entries)
                        (Collections.Generic.List<DirectoryVersionId>())
                        (Collections.Generic.List<FileVersion>([ releasedFile; waitingFile ]))
                        (releasedFile.Size + waitingFile.Size)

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
                save.Message <- "#1157 physical deletion reply-loss save"
                save.CorrelationId <- generateCorrelationId ()
                let! saveResponse = Client.PostAsync("/branch/save", createJsonContent save)
                let! _ = RestartDurabilityHelpers.requireOkAsync saveResponse

                let edgeFor (manifest: FileManifest) : DirectoryVersionManifestRelationship =
                    {
                        RepositoryId = repositoryGuid
                        StoragePoolId = manifest.StoragePoolId
                        ManifestAddress = manifest.ManifestAddress
                        DirectoryVersionId = root.DirectoryVersionId
                    }

                let releasedEdge = edgeFor releasedManifest
                let waitingEdge = edgeFor waitingManifest

                let referenceRoot =
                    ExactRelationship.ReferenceRoot
                        { RepositoryId = repositoryGuid; RootDirectoryVersionId = root.DirectoryVersionId; ReferenceId = referenceId }

                // The save's subscriber adds each manifest to its counter before it writes the manifest edge.
                for relationship in
                    [
                        referenceRoot
                        ExactRelationship.DirectoryVersionManifest releasedEdge
                        ExactRelationship.DirectoryVersionManifest waitingEdge
                    ] do
                    let! present = waitForRelationshipAsync state relationship true (TimeSpan.FromSeconds(60.0))
                    require present $"The save did not write {relationship} within 60 seconds."

                // A second holder keeps manifest A's count above zero, so its release crosses no 1-to-0 boundary.
                let releasedHolder = Guid.NewGuid()

                let! releasedBefore =
                    ManifestCounterFixtures.withCounterAsync
                        state
                        repositoryGuid
                        releasedManifest.StoragePoolId
                        releasedManifest.ManifestAddress
                        (fun counter ->
                            task {
                                let! held = counter.Get(generateCorrelationId ())
                                require (held.Count = 1L) $"Manifest A should have one holder after the save; it has {held.Count}."

                                let! added =
                                    counter.Handle
                                        (RepositoryContentCounterCommand.AddReference(
                                            ManifestCounterFixtures.holderOperationId
                                                releasedHolder
                                                releasedManifest.StoragePoolId
                                                releasedManifest.ManifestAddress
                                                "add",
                                            repositoryGuid,
                                            releasedManifest.StoragePoolId,
                                            releasedManifest.ManifestAddress,
                                            releasedManifest.Size
                                        ))
                                        (ManifestCounterFixtures.metadata ())

                                require (Result.isOk added) "The second holder of manifest A was not added."
                                return! counter.Get(generateCorrelationId ())
                            })

                let! saturation =
                    ManifestCounterFixtures.saturateAsync
                        state
                        repositoryGuid
                        waitingManifest.StoragePoolId
                        waitingManifest.ManifestAddress
                        waitingManifest.Size

                let farFuture = getCurrentInstant().Plus(Duration.FromDays(1.0))

                return!
                    withClusterClientAsync state (fun client ->
                        task {
                            // Reclaiming the reference runs through the Reference's own physical-deletion reminder, which
                            // removes the reference-root edge, so nothing points at the root any more.
                            let referenceReminderId = Guid.NewGuid()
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
                                        }: Reference.PhysicalDeletionReminderState
                                    ))
                                    referenceCorrelationId

                            let referenceReminderActor = client.GetGrain<IReminderActor>(referenceReminderId)
                            do! referenceReminderActor.Create referenceReminder referenceCorrelationId
                            let! referenceOutcome = deliverAsync referenceReminderActor referenceCorrelationId
                            require (referenceOutcome = Completed) $"The reference's physical deletion did not complete: {referenceOutcome}."
                            let! rootGone = waitForRelationshipAsync state referenceRoot false (TimeSpan.FromSeconds(30.0))
                            require rootGone "The reference-root edge is still present after the reference's physical deletion."

                            // The DirectoryVersion's physical-deletion reminder, as its logical delete schedules it. It is
                            // not due yet, so only this test delivers it before the deferral.
                            let reminderId = Guid.NewGuid()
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
                                        { DeleteReason = "restart-physical-deletion"; CorrelationId = correlationId }: Grace.Types.DirectoryVersion.PhysicalDeletionReminderState
                                    ))
                                    correlationId

                            let reminderActor = client.GetGrain<IReminderActor>(reminderId)
                            do! reminderActor.Create reminder correlationId
                            let! asCreated = reminderActor.Get correlationId

                            let boundary = ReminderReplyLossBoundary(reminderActor)
                            let! outcome = deliverAsync boundary correlationId

                            let releasedCounter =
                                client.GetGrain<IRepositoryContentCounterActor>(
                                    Grace.Actors.RepositoryContentCounter.primaryKey
                                        repositoryGuid
                                        releasedManifest.StoragePoolId
                                        releasedManifest.ManifestAddress
                                )

                            let waitingCounter =
                                client.GetGrain<IRepositoryContentCounterActor>(
                                    Grace.Actors.RepositoryContentCounter.primaryKey
                                        repositoryGuid
                                        waitingManifest.StoragePoolId
                                        waitingManifest.ManifestAddress
                                )

                            let! releasedAfterInterruption = releasedCounter.Get(generateCorrelationId ())
                            let! waitingAfterInterruption = waitingCounter.Get(generateCorrelationId ())
                            let! releasedEdgePresent = relationshipPresentAsync state (ExactRelationship.DirectoryVersionManifest releasedEdge)
                            let! waitingEdgePresent = relationshipPresentAsync state (ExactRelationship.DirectoryVersionManifest waitingEdge)
                            let! reminderAfterInterruption = reminderActor.Get correlationId

                            // A new holder reaches manifest A between the interrupted delivery and its retry.
                            let interveningAddOperationId =
                                ManifestCounterFixtures.holderOperationId (Guid.NewGuid()) releasedManifest.StoragePoolId releasedManifest.ManifestAddress "add"

                            let! interveningAdd =
                                releasedCounter.Handle
                                    (RepositoryContentCounterCommand.AddReference(
                                        interveningAddOperationId,
                                        repositoryGuid,
                                        releasedManifest.StoragePoolId,
                                        releasedManifest.ManifestAddress,
                                        releasedManifest.Size
                                    ))
                                    (ManifestCounterFixtures.metadata ())

                            require (Result.isOk interveningAdd) "The intervening add on manifest A was not applied."
                            let! releasedAfterInterveningAdd = releasedCounter.Get(generateCorrelationId ())

                            return
                                {
                                    Prepared =
                                        Ok
                                            {
                                                RepositoryId = repositoryGuid
                                                RootDirectoryVersionId = root.DirectoryVersionId
                                                ReleasedEdge = releasedEdge
                                                WaitingEdge = waitingEdge
                                                ReminderId = reminderId
                                                ReminderTimeAsCreated = asCreated.ReminderTime
                                                Outcome = outcome
                                                WithheldReplies = boundary.WithheldReplies
                                                ReleasedBeforeInterruption = releasedBefore
                                                ReleasedAfterInterruption = releasedAfterInterruption
                                                ReleasedEdgePresentAfterInterruption = releasedEdgePresent
                                                WaitingSaturation = saturation
                                                WaitingAfterInterruption = waitingAfterInterruption
                                                WaitingEdgePresentAfterInterruption = waitingEdgePresent
                                                ReminderAfterInterruption = reminderAfterInterruption
                                                InterveningAddOperationId = interveningAddOperationId
                                                ReleasedAfterInterveningAdd = releasedAfterInterveningAdd
                                            }
                                }
                        })
            with
            | ex -> return { Prepared = Error ex }
        }

    /// Reads one counter through a real Orleans client.
    let private getCounterAsync state repositoryId (edge: DirectoryVersionManifestRelationship) =
        ManifestCounterFixtures.getCounterAsync state repositoryId edge.StoragePoolId edge.ManifestAddress

    /// Checks the interrupted delivery, then drains one slot of manifest B, waits for Grace.Server's reminder service to
    /// retry the delivery, and checks that each manifest was released exactly once with the intervening add kept.
    let verifyAfterRestartAsync (context: Context) =
        task {
            let prepared =
                match context.Prepared with
                | Ok prepared -> prepared
                | Error ex ->
                    Assert.Fail($"Preparing the physical-deletion reply-loss scenario failed before the restart: {ex}")
                    Unchecked.defaultof<Prepared>

            let state = RestartDurabilityHelpers.getSharedHostState ()
            let saturation = prepared.WaitingSaturation
            let releasedOperationId = Grace.Actors.DirectoryVersion.manifestReleaseOperationId prepared.ReleasedEdge
            let waitingOperationId = Grace.Actors.DirectoryVersion.manifestReleaseOperationId prepared.WaitingEdge
            let before = prepared.ReleasedBeforeInterruption

            // (a) The boundary was reached: the delivery ran in the silo, its reply was withheld, and the caller recorded
            // nothing.
            do!
                task {
                    use _ = Assert.EnterMultipleScope()
                    Assert.That(prepared.Outcome, Is.EqualTo ReplyLost, "The delivering caller saw a lost reply.")
                    Assert.That(prepared.WithheldReplies, Has.Length.EqualTo 1, "The boundary withheld exactly one Remind reply.")

                    match prepared.WithheldReplies with
                    | [ Error error ] ->
                        Assert.That(error.Error, Does.Contain "waiting for a manifest counter", "The withheld reply is the typed capacity wait.")

                        match error.Properties.TryGetValue "IsRetryable" with
                        | true, value -> Assert.That(string value, Is.EqualTo "true", "The withheld reply is retryable.")
                        | _ -> Assert.Fail("The withheld reply carries no IsRetryable property.")
                    | other -> Assert.Fail($"Expected one withheld retryable error, got {other}.")
                }

            // (b) The interrupted delivery's durable work completed: manifest A was released once and confirmed, its edge
            // is gone, manifest B and its edge are untouched, and the reminder deferred itself.
            do!
                task {
                    use _ = Assert.EnterMultipleScope()
                    let afterInterruption = prepared.ReleasedAfterInterruption
                    Assert.That(afterInterruption.Count, Is.EqualTo(before.Count - 1L), "Manifest A was released once.")
                    Assert.That(afterInterruption.Revision, Is.EqualTo(before.Revision + 1L))

                    Assert.That(
                        afterInterruption.LastCompletedChange,
                        Is.EqualTo(
                            Some
                                {
                                    OperationId = releasedOperationId
                                    Operation = RepositoryContentCounterChangeOperation.Removed
                                    PreviousCount = before.Count
                                    CurrentCount = before.Count - 1L
                                    Revision = before.Revision + 1L
                                }
                        ),
                        "Manifest A's release is the DirectoryVersion's own operation."
                    )

                    Assert.That(
                        ManifestCounterFixtures.pendingOperationIds afterInterruption,
                        Does.Not.Contain releasedOperationId,
                        "The interrupted delivery confirmed manifest A's release."
                    )

                    Assert.That(prepared.ReleasedEdgePresentAfterInterruption, Is.False, "Manifest A's edge was removed.")

                    ManifestCounterFixtures.assertSameAccounting
                        "Manifest B after the interrupted delivery"
                        saturation.Saturated
                        prepared.WaitingAfterInterruption

                    Assert.That(prepared.WaitingEdgePresentAfterInterruption, Is.True, "Manifest B's edge was kept.")
                    Assert.That(prepared.ReminderAfterInterruption.ReminderId, Is.EqualTo prepared.ReminderId, "The reminder is still stored.")

                    Assert.That(
                        prepared.ReminderAfterInterruption.ReminderTime,
                        Is.LessThan prepared.ReminderTimeAsCreated,
                        "The reminder deferred itself to the capacity retry delay."
                    )

                    Assert.That(prepared.ReleasedAfterInterveningAdd.Count, Is.EqualTo(before.Count), "The intervening add restored manifest A's count.")
                }

            // (c) After the restart both counters reload as the interrupted delivery and the intervening add left them.
            // Any delivery the reminder service made while manifest B was still full changed nothing.
            let! releasedAfterRestart = getCounterAsync state prepared.RepositoryId prepared.ReleasedEdge
            ManifestCounterFixtures.assertSameAccounting "Manifest A after the restart" prepared.ReleasedAfterInterveningAdd releasedAfterRestart
            let! waitingAfterRestart = getCounterAsync state prepared.RepositoryId prepared.WaitingEdge
            ManifestCounterFixtures.assertSameAccounting "Manifest B after the restart" saturation.Saturated waitingAfterRestart

            // One confirmation drains one slot of manifest B, so the next delivery can release it.
            let! drained =
                ManifestCounterFixtures.withCounterAsync state prepared.RepositoryId saturation.StoragePoolId saturation.ManifestAddress (fun counter ->
                    counter.CompleteRelationshipChange saturation.WithheldRemovals.Head (ManifestCounterFixtures.metadata ()))

            ManifestCounterFixtures.expectOk "Draining one slot of manifest B" drained
            |> ignore

            // The retry is Grace.Server's own reminder service: it delivers due reminders every minute and deletes one
            // only when its delivery answers Ok. Waits at most four minutes.
            let! reminderGone =
                withClusterClientAsync state (fun client ->
                    task {
                        let reminderActor = client.GetGrain<IReminderActor>(prepared.ReminderId)
                        let deadline = DateTime.UtcNow.AddMinutes(4.0)
                        let! first = reminderActor.Exists(generateCorrelationId ())
                        let mutable exists = first

                        while exists && DateTime.UtcNow < deadline do
                            do! Task.Delay(TimeSpan.FromSeconds(2.0))
                            let! next = reminderActor.Exists(generateCorrelationId ())
                            exists <- next

                        return not exists
                    })

            let! releasedFinal = getCounterAsync state prepared.RepositoryId prepared.ReleasedEdge
            let! waitingFinal = getCounterAsync state prepared.RepositoryId prepared.WaitingEdge
            let! releasedEdgePresent = relationshipPresentAsync state (ExactRelationship.DirectoryVersionManifest prepared.ReleasedEdge)
            let! waitingEdgePresent = relationshipPresentAsync state (ExactRelationship.DirectoryVersionManifest prepared.WaitingEdge)

            // (d) The retried delivery completed; manifest A was not released again and kept the intervening add;
            // manifest B was released once, with its own crossing and revision, and confirmed.
            do!
                task {
                    use _ = Assert.EnterMultipleScope()

                    Assert.That(
                        reminderGone,
                        Is.True,
                        $"The reminder service's retry did not complete within four minutes. Manifest B: {serialize waitingFinal}"
                    )

                    ManifestCounterFixtures.assertSameAccounting "Manifest A after the retry" prepared.ReleasedAfterInterveningAdd releasedFinal

                    Assert.That(
                        releasedFinal.LastCompletedChange
                        |> Option.map (fun change -> change.OperationId),
                        Is.EqualTo(Some prepared.InterveningAddOperationId),
                        "Manifest A's last change is still the intervening add: the retry did not release it again."
                    )

                    Assert.That(releasedFinal.Count, Is.EqualTo(before.Count), "Manifest A: two holders, one release, one intervening add.")
                    Assert.That(releasedEdgePresent, Is.False, "Manifest A's edge stays removed.")
                    Assert.That(waitingFinal.Count, Is.EqualTo(saturation.Saturated.Count - 1L), "Manifest B was released once.")
                    Assert.That(waitingFinal.Revision, Is.EqualTo(saturation.Saturated.Revision + 1L), "Manifest B's revision moved once.")

                    Assert.That(
                        waitingFinal.LastCompletedChange,
                        Is.EqualTo(
                            Some
                                {
                                    OperationId = waitingOperationId
                                    Operation = RepositoryContentCounterChangeOperation.Removed
                                    PreviousCount = saturation.Saturated.Count
                                    CurrentCount = saturation.Saturated.Count - 1L
                                    Revision = saturation.Saturated.Revision + 1L
                                }
                        ),
                        "Manifest B's release is the DirectoryVersion's own operation, with its own crossing and revision."
                    )

                    Assert.That(
                        ManifestCounterFixtures.pendingOperationIds waitingFinal,
                        Is.EqualTo saturation.WithheldRemovals.Tail,
                        "The retry confirmed manifest B's release; only the other withheld removals wait."
                    )

                    Assert.That(waitingEdgePresent, Is.False, "Manifest B's edge was removed by the retry.")
                }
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
    let mutable physicalDeletionContext: PhysicalDeletionReplyLossRestartScenario.Context option = None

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

            // Never raises: a preparation failure is kept in the context and reported by this scenario's own test.
            let! preparedPhysicalDeletion = PhysicalDeletionReplyLossRestartScenario.prepareAsync ()
            physicalDeletionContext <- Some preparedPhysicalDeletion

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

    /// #1157 real caller: a DirectoryVersion's physical deletion, delivered through the Reminder grain, loses its reply
    /// after releasing one manifest and stopping at a full counter; after the restart, Grace.Server's reminder service
    /// retries it, and each manifest is released exactly once with an intervening add kept.
    [<Test>]
    member _.PhysicalDeletionWithALostReplyIsRetriedAfterRestartAndReleasesEachManifestOnce() =
        task {
            do! PhysicalDeletionReplyLossRestartScenario.verifyAfterRestartAsync (requireContext "physical deletion reply loss" physicalDeletionContext)

            ManifestCounterFixtures.writeReceipt "PhysicalDeletionWithALostReplyIsRetriedAfterRestartAndReleasesEachManifestOnce passed"
        }
