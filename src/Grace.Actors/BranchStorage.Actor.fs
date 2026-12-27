namespace Grace.Actors

open Grace.Types.Branch
open Grace.Types.Common
open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open System.Text.Json
open System.Text.Json.Serialization

/// Branch contracts for the first release (Issue #2202).
/// Directory.Build.props supplies 0.2.0 to NuGet pack. NuGet restore selects packages independently.
/// Grace.SDK.Branch.EnableSave writes X-Api-Version 2023-10-01 requests. Grace.Server.Branch.EnableSave
/// reads them and maps Enabled to a transient BranchCommand for BranchActor. The SDK reads the server's
/// response or error under that same date.
/// No command is saved by this path. A future saved command needs its own revision starting at 1.
/// Services.publishGraceEvent and Notification exchange GraceEvent.BranchEvent v1 using the shared serializer.
/// Only Cosmos uses the reader and writer below. Revision belongs to each Event case, not the entire State list.
module internal BranchStorage =

    /// Keep the original JSON for the lifetime of each loaded event. Branch appends retain these same
    /// record instances. Re-encoding their domain values could normalize timestamps or drop default values.
    type private Original(json: JsonElement) =
        member _.Json = json

    /// Reject ambiguous names before lookup, including in the open-ended metadata property bag.
    let rec private checkNames (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Object ->
            let names = HashSet<string>(StringComparer.Ordinal)
            for property in value.EnumerateObject() do
                if not (names.Add property.Name) then
                    raise (JsonException("Duplicate Branch field."))
                checkNames property.Value
        | JsonValueKind.Array ->
            for item in value.EnumerateArray() do
                checkNames item
        | _ -> ()

    /// A null value still occupies a required field.
    let private requireFields (value: JsonElement) (names: string list) =
        if value.ValueKind <> JsonValueKind.Object
           || (value.EnumerateObject() |> Seq.length) <> names.Length
           || (names |> List.exists (fun name -> not (fst (value.TryGetProperty name)))) then
            raise (JsonException("Missing or unknown Branch field."))

    /// Simple values use Grace's existing encodings. Case and metadata layouts are defined here.
    let private read<'T> (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Null then
            raise (JsonException("Unexpected null Branch field."))
        JsonSerializer.Deserialize<'T>(value, Grace.Shared.Constants.JsonSerializerOptions)

    /// Only explicitly nullable fields can be absent in the domain.
    let private optional<'T> (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Null then None else Some(read<'T> value)

    /// A Reveal either uses its metadata cutoff or copies one particular private Reference.
    let private validateReveal operationId all source =
        match all, source with
        | true, None when not (String.IsNullOrWhiteSpace operationId) -> ()
        | false, Some id when id <> Guid.Empty && not (String.IsNullOrWhiteSpace operationId) -> ()
        | _ -> raise (JsonException("Invalid Revealed v1 selection."))

    /// Read the metadata shared by v1 cases. Property names inside Properties belong to the caller.
    let private readMetadata (value: JsonElement) : EventMetadata =
        requireFields value [ "Timestamp"; "CorrelationId"; "Principal"; "ClientType"; "Properties" ]
        {
            Timestamp = read (value.GetProperty "Timestamp")
            CorrelationId = read (value.GetProperty "CorrelationId")
            Principal = read (value.GetProperty "Principal")
            ClientType = optional (value.GetProperty "ClientType")
            Properties = read (value.GetProperty "Properties")
        }

    /// Decode the stored tag explicitly, independently of F# union and argument names.
    let private readCase (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.String ->
            match value.GetString() with
            | "physicalDeleted" -> PhysicalDeleted
            | "undeleted" -> Undeleted
            | _ -> raise (JsonException("Unknown Branch case."))
        | JsonValueKind.Object when (value.EnumerateObject() |> Seq.length) = 1 ->
            let tag = value.EnumerateObject() |> Seq.head
            let body = tag.Value
            /// Read a required, non-null case argument.
            let field (name: string) = read (body.GetProperty name)

            match tag.Name with
            | "created" ->
                requireFields body [
                    "branchId"; "branchName"; "parentBranchId"; "basedOn"; "ownerId"; "organizationId"
                    "repositoryId"; "initialPermissions"; "visibility"; "ownership"; "creatorUserId"
                ]
                Created(
                    field "branchId", field "branchName", field "parentBranchId", field "basedOn", field "ownerId",
                    field "organizationId", field "repositoryId", field "initialPermissions", field "visibility",
                    field "ownership", field "creatorUserId"
                )
            | "revealed" ->
                requireFields body [ "operationId"; "revealAllReferences"; "sourceReferenceId" ]
                let operation = field "operationId"
                let all = field "revealAllReferences"
                let source = optional (body.GetProperty "sourceReferenceId")
                validateReveal operation all source
                Revealed(operation, all, source)
            | "logicalDeleted" ->
                requireFields body [ "force"; "DeleteReason"; "reassignedChildBranches"; "childrenReassignedTo" ]
                LogicalDeleted(field "force", field "DeleteReason", field "reassignedChildBranches", optional (body.GetProperty "childrenReassignedTo"))
            | "rebased" -> Rebased(read body)
            | "nameSet" -> NameSet(read body)
            | "visibilitySet" -> VisibilitySet(read body)
            | "enabledAssign" -> EnabledAssign(read body)
            | "enabledPromotion" -> EnabledPromotion(read body)
            | "enabledCommit" -> EnabledCommit(read body)
            | "enabledCheckpoint" -> EnabledCheckpoint(read body)
            | "enabledSave" -> EnabledSave(read body)
            | "enabledTag" -> EnabledTag(read body)
            | "enabledExternal" -> EnabledExternal(read body)
            | "enabledAutoRebase" -> EnabledAutoRebase(read body)
            | "promotionModeSet" -> PromotionModeSet(read body)
            | "referenceRemoved" -> ReferenceRemoved(read body)
            | "parentBranchUpdated" -> ParentBranchUpdated(read body)
            | name ->
                let construct =
                    match name with
                    | "assigned" -> Assigned
                    | "promoted" -> Promoted
                    | "committed" -> Committed
                    | "checkpointed" -> Checkpointed
                    | "saved" -> Saved
                    | "tagged" -> Tagged
                    | "externalCreated" -> ExternalCreated
                    | _ -> raise (JsonException("Unknown Branch case."))

                requireFields body [ "referenceDto"; "directoryVersionId"; "sha256Hash"; "blake3Hash"; "referenceText" ]
                construct (field "referenceDto", field "directoryVersionId", field "sha256Hash", field "blake3Hash", field "referenceText")
        | _ -> raise (JsonException("Expected one Branch event case."))

    /// Serialize a matching domain value without using the domain event serializer.
    let private scalar value = JsonSerializer.SerializeToElement(value, Grace.Shared.Constants.JsonSerializerOptions)

    /// JsonElement preserves false and explicit nulls even when the shared options omit default record fields.
    let private fields (items: (string * JsonElement) list) = scalar (dict items)

    /// Spell out v1 query paths and keep new domain cases subject to exhaustive matching.
    let private writeCase (event: BranchEventType) =
        /// Store one value directly below its tag, including false.
        let single name value = fields [ name, scalar value ]

        /// Reference-bearing cases share their argument layout.
        let reference name dto directory sha blake text =
            fields [
                name, fields [
                    "referenceDto", scalar dto
                    "directoryVersionId", scalar directory
                    "sha256Hash", scalar sha
                    "blake3Hash", scalar blake
                    "referenceText", scalar text
                ]
            ]

        match event with
        | Created (id, name, parent, basedOn, owner, organization, repository, permissions, visibility, ownership, creator) ->
            fields [
                "created", fields [
                    "branchId", scalar id
                    "branchName", scalar name
                    "parentBranchId", scalar parent
                    "basedOn", scalar basedOn
                    "ownerId", scalar owner
                    "organizationId", scalar organization
                    "repositoryId", scalar repository
                    "initialPermissions", scalar permissions
                    "visibility", scalar visibility
                    "ownership", scalar ownership
                    "creatorUserId", scalar creator
                ]
            ]
        | Revealed (operation, all, source) ->
            validateReveal operation all source
            fields [
                "revealed", fields [
                    "operationId", scalar operation
                    "revealAllReferences", scalar all
                    "sourceReferenceId", scalar source
                ]
            ]
        | LogicalDeleted (force, reason, reassign, parent) ->
            fields [
                "logicalDeleted", fields [
                    "force", scalar force
                    "DeleteReason", scalar reason
                    "reassignedChildBranches", scalar reassign
                    "childrenReassignedTo", scalar parent
                ]
            ]
        | Rebased id -> single "rebased" id
        | NameSet name -> single "nameSet" name
        | VisibilitySet visibility -> single "visibilitySet" visibility
        | EnabledAssign enabled -> single "enabledAssign" enabled
        | EnabledPromotion enabled -> single "enabledPromotion" enabled
        | EnabledCommit enabled -> single "enabledCommit" enabled
        | EnabledCheckpoint enabled -> single "enabledCheckpoint" enabled
        | EnabledSave enabled -> single "enabledSave" enabled
        | EnabledTag enabled -> single "enabledTag" enabled
        | EnabledExternal enabled -> single "enabledExternal" enabled
        | EnabledAutoRebase enabled -> single "enabledAutoRebase" enabled
        | PromotionModeSet mode -> single "promotionModeSet" mode
        | ReferenceRemoved id -> single "referenceRemoved" id
        | ParentBranchUpdated id -> single "parentBranchUpdated" id
        | Assigned (dto, directory, sha, blake, text) -> reference "assigned" dto directory sha blake text
        | Promoted (dto, directory, sha, blake, text) -> reference "promoted" dto directory sha blake text
        | Committed (dto, directory, sha, blake, text) -> reference "committed" dto directory sha blake text
        | Checkpointed (dto, directory, sha, blake, text) -> reference "checkpointed" dto directory sha blake text
        | Saved (dto, directory, sha, blake, text) -> reference "saved" dto directory sha blake text
        | Tagged (dto, directory, sha, blake, text) -> reference "tagged" dto directory sha blake text
        | ExternalCreated (dto, directory, sha, blake, text) -> reference "externalCreated" dto directory sha blake text
        | PhysicalDeleted -> scalar "physicalDeleted"
        | Undeleted -> scalar "undeleted"

    /// Orleans still owns the document, its partition keys and the outer State list.
    type private EventConverter() =
        inherit JsonConverter<BranchEvent>()
        let originals = ConditionalWeakTable<BranchEvent, Original>()

        override _.HandleNull = true

        override _.Read(reader, _, _) =
            let json = JsonElement.ParseValue(&reader)
            checkNames json
            requireFields json [ "Revision"; "Event"; "Metadata" ]
            let number = json.GetProperty "Revision"
            if number.ValueKind <> JsonValueKind.Number then
                raise (JsonException("Expected numeric Branch revision."))

            let revision = read<int> number
            if revision <> 1 then
                raise (JsonException($"Unsupported Branch revision {revision}."))

            let saved: BranchEvent = { Event = readCase (json.GetProperty "Event"); Metadata = readMetadata (json.GetProperty "Metadata") }
            originals.Add(saved, Original(json))
            saved

        override _.Write(writer, saved, _) =
            if isNull (box saved) then raise (JsonException("Null Branch event."))
            match originals.TryGetValue saved with
            | true, original -> original.Json.WriteTo writer
            | _ ->
                let metadata = saved.Metadata
                let json =
                    fields [
                        "Revision", scalar 1
                        "Event", writeCase saved.Event
                        "Metadata", fields [
                            "Timestamp", scalar metadata.Timestamp
                            "CorrelationId", scalar metadata.CorrelationId
                            "Principal", scalar metadata.Principal
                            "ClientType", scalar metadata.ClientType
                            "Properties", scalar metadata.Properties
                        ]
                    ]
                // Freeze new entries too. Publication can still use the mutable domain metadata afterwards.
                let original = originals.GetValue(saved, fun _ -> Original(json))
                original.Json.WriteTo writer

    /// Use these settings for both grain persistence and direct Cosmos projections, never HTTP or publication.
    let options =
        let settings = JsonSerializerOptions(Grace.Shared.Constants.JsonSerializerOptions)
        settings.Converters.Insert(0, EventConverter())
        settings
