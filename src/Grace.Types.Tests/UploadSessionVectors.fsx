// Run from the repository root after building Grace.Types.Tests in Release.
// dotnet fsi --lib:src/Grace.Types.Tests/bin/Release/net11.0 src/Grace.Types.Tests/UploadSessionVectors.fsx
#r "Grace.Types.dll"
#r "Grace.Shared.dll"
#r "NodaTime.dll"

open Grace.Shared
open Grace.Types.Common
open Grace.Types.ContentBlockMetadata
open Grace.Types.UploadSession
open Grace.Types.Webhooks
open NodaTime
open System
open System.Text.Json.Nodes

let id = Guid.Parse "12345678-1234-4234-8234-123456789abc"
let now = Instant.FromUtc(2026, 1, 1, 0, 0)
let bytes = "Hello Grace!"B
let size = int64 bytes.Length
let hash = ContentAddress.computeBlake3Hex bytes

let block =
    match ContentBlockFormat.encode [ ContentBlockFormat.createChunk 0L bytes ] with
    | Ok value -> value
    | Error error -> failwithf "%A" error

let payloadSize = int64 block.Payload.Length

let start: StartUploadSession =
    {
        UploadSessionId = id
        OwnerId = id
        OrganizationId = id
        RepositoryId = id
        StoragePoolId = "pool"
        AuthorizedScope = "/src"
        FileContentHash = hash
        ExpectedSize = size
        ChunkingSuiteId = RabinChunking.SuiteName
        SamplingPolicySnapshot = "sparse-key-v1"
        OperationId = "start"
        LibraryPreparation = None
        BranchId = None
    }

let manifest =
    let value =
        FileManifest.Create(
            "",
            start.ChunkingSuiteId,
            hash,
            size,
            start.StoragePoolId,
            [ ContentBlock.Create(block.Address, 0L, size) ]
        )

    { value with
        ManifestAddress = ContentAddress.computeManifestAddressForManifest value
    }

/// Project events with a fixed clock so SDK tests can compare serialized timestamps.
let apply (seconds: int64) event session =
    let metadata =
        { EventMetadata.New "test" "test" with
            Timestamp = now.Plus(Duration.FromSeconds seconds)
        }

    UploadSessionDto.UpdateDto { Event = event; Metadata = metadata } session

let started =
    UploadSessionDto.Default |> apply 0L (UploadSessionEventType.Started start)

let discovery: DedupeDiscoverySnapshot =
    {
        OperationId = "discover"
        ExpiresAt = now.Plus(Duration.FromMinutes 10L)
        MinimumReuseRunLength = 1
        Hints = [||]
    }

let intent =
    {
        ContentBlockAddress = block.Address
        LogicalOffset = 0L
        LogicalLength = size
        ExpectedPayloadLength = payloadSize
        RegisteredAt = now.Plus(Duration.FromSeconds 20L)
    }

let placement: ContentBlockStoragePlacement =
    {
        StorageAccountName = "storageaccount"
        StorageContainerName = "container"
        ObjectKey = block.Address
        ETag = None
    }

let confirmed =
    {
        ContentBlockAddress = block.Address
        PayloadLength = payloadSize
        StoragePlacement = placement
        Ranges =
            [|
                {
                    OrdinalStart = 0
                    OrdinalCount = 1
                    ActiveManifestCount = 0
                    PhysicalOffset = 0L
                    PhysicalLength = size
                }
            |]
        ConfirmedAt = now.Plus(Duration.FromSeconds 30L)
    }

let finalized =
    started
    |> apply 10L (UploadSessionEventType.DedupeDiscoveryIssued("discover", discovery))
    |> apply 20L (UploadSessionEventType.BlockUploadIntentRegistered("register", intent))
    |> apply 30L (UploadSessionEventType.BlockUploadConfirmed("confirm", confirmed))
    |> apply 60L (UploadSessionEventType.Finalized("finish", manifest))

let pending =
    finalized
    |> apply 61L (UploadSessionEventType.CleanupReminderScheduled("cleanup", now.Plus(Duration.FromDays 1)))

/// Check committed wire values by default. Pass --write to regenerate them.
let check name values =
    let path =
        IO.Path.Combine(__SOURCE_DIRECTORY__, "../../test-vectors/sdk", name + ".json")

    let json = JsonObject()

    for key, value in values do
        json.Add(key, JsonNode.Parse(Utilities.serialize value))

    if fsi.CommandLineArgs |> Array.contains "--write" then
        IO.File.WriteAllText(
            path,
            json.ToJsonString(System.Text.Json.JsonSerializerOptions(WriteIndented = true))
            + "\n"
        )
    elif not (JsonNode.DeepEquals(json, JsonNode.Parse(IO.File.ReadAllText path))) then
        failwithf "Grace serializer output differs from %s" path

// The unset case exercises a nullable operation ID separately from the Started event.
check
    "upload-sessions"
    [
        "new", started
        "unset", { started with LastOperationId = None }
        "final", finalized
        "pending", pending
    ]

check "upload-placements" [ "null", placement; "tagged", { placement with ETag = Some "tag" } ]

/// Use a fixed response time so both generated clients can share complete response examples.
let envelope value =
    box
        { GraceReturnValue.Create value "synthetic" with
            EventTime = now
        }

/// Include the event that produced the session snapshot in the command response.
let decision session operation event =
    let metadata =
        { EventMetadata.New "test" "test" with
            Timestamp = now
            ClientType = Some(ClientType.CLI "1.0.0")
        }

    {
        Session = session
        OperationId = operation
        Events = [ { Event = event; Metadata = metadata } ]
        WasIdempotentReplay = false
        Message = "OK"
    }

/// Supply each optional value so the list example tests the array wrapper independently of nullable fields.
let policy =
    { ApprovalPolicy.Default with
        Scope =
            { ApprovalScope.Default with
                PromotionSetId = Some id
                StepsComputationAttempt = Some 1
                ApprovalPolicyId = Some id
                ApprovalPolicyVersion = Some 1
            }
        NotificationUrl =
            Some
                { ScopedOutboundUrl.Default with
                    Url = "https://example.invalid/notify"
                }
        TimeoutSeconds = Some 60
        UpdatedAt = Some now
    }

check
    "response-envelopes"
    [
        "start", envelope (decision started "start" (UploadSessionEventType.Started start))
        "finish", envelope (decision finalized "finish" (UploadSessionEventType.Finalized("finish", manifest)))
        "policies", envelope [ policy ]
    ]
