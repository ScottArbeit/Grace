namespace Grace.Types.Tests

open DiffPlex.DiffBuilder.Model
open FSharp.Reflection
open Grace.Shared
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open YamlDotNet.RepresentationModel

/// Walks a serialized Grace payload through a bundled OpenAPI schema. Structural defects (a $ref that does not resolve,
/// object or array nesting the schema does not describe, an undeclared property) are kept apart from value mismatches
/// (scalar type, enum member, omitted required property), so a test can check either kind on its own.
module OpenApiStructureWalker =

    /// Holds what one walk found.
    type WalkResult = { Structural: string list; Values: string list }

    /// Returns a mapping child by key, matching the key's scalar text.
    let tryChild (name: string) (node: YamlNode) =
        match node with
        | :? YamlMappingNode as mapping ->
            mapping.Children
            |> Seq.tryPick (fun pair ->
                match pair.Key with
                | :? YamlScalarNode as key when key.Value = name -> Some pair.Value
                | _ -> None)
        | _ -> None

    /// Returns the text of a scalar node.
    let scalarText (node: YamlNode) =
        match node with
        | :? YamlScalarNode as scalar -> Some scalar.Value
        | _ -> None

    /// Loads the first YAML document in a file.
    let loadDocument (path: string) =
        let stream = YamlStream()
        use reader = new StreamReader(path)
        stream.Load(reader)
        stream.Documents[0].RootNode

    let private schemaPrefix = "#/components/schemas/"

    /// Follows local component $refs to a concrete schema, returning the schema and its component name.
    let rec resolve (root: YamlNode) (depth: int) (schemaName: string) (node: YamlNode) : Result<YamlNode * string, string> =
        match tryChild "$ref" node with
        | None -> Ok(node, schemaName)
        | Some refNode ->
            match scalarText refNode with
            | Some value when
                value.StartsWith(schemaPrefix, StringComparison.Ordinal)
                && depth < 32
                ->
                let name = value.Substring(schemaPrefix.Length)

                match
                    root
                    |> tryChild "components"
                    |> Option.bind (tryChild "schemas")
                    |> Option.bind (tryChild name)
                    with
                | Some target -> resolve root (depth + 1) name target
                | None -> Error $"$ref '{value}' names no schema in components.schemas"
            | Some value -> Error $"$ref '{value}' is not a resolvable component reference"
            | None -> Error "$ref is not a scalar"

    /// Names the JSON kind of a scalar value in OpenAPI type terms.
    let private jsonKind (json: JsonElement) =
        match json.ValueKind with
        | JsonValueKind.String -> "string"
        | JsonValueKind.Number ->
            match json.TryGetInt64() with
            | true, _ -> "integer"
            | _ -> "number"
        | JsonValueKind.True
        | JsonValueKind.False -> "boolean"
        | JsonValueKind.Null -> "null"
        | other -> string other

    /// Walks a JSON payload against the named component schema in a bundled OpenAPI document.
    let walk (root: YamlNode) (rootSchemaName: string) (payload: JsonElement) =
        let structural = List<string>()
        let values = List<string>()

        let rootSchema = YamlMappingNode()
        rootSchema.Add("$ref", $"{schemaPrefix}{rootSchemaName}")

        /// Visits one payload value. `location` names the schema path for structural messages; `jsonPath` names the exact
        /// payload position, so every value mismatch is recorded once per occurrence.
        let rec visit (location: string) (jsonPath: string) (schemaName: string) (schemaNode: YamlNode) (json: JsonElement) =
            match resolve root 0 schemaName schemaNode with
            | Error message -> structural.Add($"{location}: {message}")
            | Ok (schema, owner) ->
                let typeName = tryChild "type" schema |> Option.bind scalarText
                let shownType = typeName |> Option.defaultValue "<none>"
                let properties = tryChild "properties" schema
                let additionalProperties = tryChild "additionalProperties" schema
                let items = tryChild "items" schema

                let composition =
                    [ "oneOf"; "anyOf"; "allOf" ]
                    |> List.filter (fun keyword -> (tryChild keyword schema).IsSome)

                if not composition.IsEmpty then
                    structural.Add($"{location}: schema {owner} uses {composition}, which this walker does not cover")
                else
                    match json.ValueKind with
                    | JsonValueKind.Object ->
                        if typeName <> Some "object"
                           && properties.IsNone
                           && additionalProperties.IsNone then
                            structural.Add($"{location}: sends an object, but schema {owner} has type {shownType}")
                        else
                            for property in json.EnumerateObject() do
                                let propertyPath =
                                    if String.IsNullOrEmpty(jsonPath) then
                                        property.Name
                                    else
                                        $"{jsonPath}.{property.Name}"

                                match properties |> Option.bind (tryChild property.Name), additionalProperties with
                                | Some propertySchema, _ -> visit $"{owner}.{property.Name}" propertyPath owner propertySchema property.Value
                                | None, Some (:? YamlMappingNode as valueSchema) ->
                                    visit $"{owner}[{property.Name}]" propertyPath owner valueSchema property.Value
                                | None, _ -> structural.Add($"{location}: sends property '{property.Name}', which schema {owner} does not declare")

                            match tryChild "required" schema with
                            | Some (:? YamlSequenceNode as required) ->
                                for requiredName in required.Children |> Seq.choose scalarText do
                                    match json.TryGetProperty(requiredName) with
                                    | true, _ -> ()
                                    | _ -> values.Add($"{jsonPath}: omits required property '{requiredName}' of schema {owner}")
                            | _ -> ()
                    | JsonValueKind.Array ->
                        match typeName, items with
                        | Some "array", Some itemSchema ->
                            json.EnumerateArray()
                            |> Seq.iteri (fun index element -> visit $"{location}[]" $"{jsonPath}[{index}]" owner itemSchema element)
                        | _ -> structural.Add($"{location}: sends an array, but schema {owner} has type {shownType}")
                    | _ ->
                        let kind = jsonKind json

                        match typeName with
                        | Some "object"
                        | Some "array" -> structural.Add($"{location}: sends a {kind}, but schema {owner} has type {shownType}")
                        | _ when properties.IsSome -> structural.Add($"{location}: sends a {kind}, but schema {owner} declares properties")
                        | _ ->
                            let nullable =
                                tryChild "nullable" schema
                                |> Option.bind scalarText = Some "true"

                            let compatible =
                                match typeName with
                                | None -> true
                                | Some _ when kind = "null" && nullable -> true
                                | Some "number" -> kind = "integer" || kind = "number"
                                | Some expected -> expected = kind

                            if not compatible then
                                values.Add($"{jsonPath}: sends {kind} {json.GetRawText()}, but schema {owner} has type {shownType}")
                            else
                                match tryChild "enum" schema with
                                | Some (:? YamlSequenceNode as members) ->
                                    let memberTexts =
                                        members.Children
                                        |> Seq.choose scalarText
                                        |> List.ofSeq

                                    let text =
                                        if json.ValueKind = JsonValueKind.String then
                                            json.GetString()
                                        else
                                            json.GetRawText()

                                    if not (memberTexts |> List.contains text) then
                                        let allowed = String.Join(", ", memberTexts)

                                        values.Add($"{jsonPath}: sends {json.GetRawText()}, but schema {owner} allows [{allowed}]")
                                | _ -> ()

        visit rootSchemaName String.Empty rootSchemaName rootSchema payload
        { Structural = List.ofSeq structural; Values = List.ofSeq values }

/// Covers the Diff response contract in both checked-in OpenAPI exports, using a Diff produced by Grace's own diff code
/// and serialized with the server's JSON options.
[<Parallelizable(ParallelScope.All)>]
type OpenApiDiffStructureTests() =

    /// Reads a named property of a JSON node.
    let property (name: string) (node: JsonNode) = node[name]

    /// Reads an element of a JSON array node.
    let element (index: int) (node: JsonNode) = node[index]

    let openApiPath fileName = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", fileName))

    /// Builds a Diff response the way the server does: DiffPlex sections from Grace.Shared.Diff.diffTwoFiles, wrapped in
    /// a GraceReturnValue.
    let diffResponse () : GraceReturnValue<Grace.Types.Diff.DiffDto> =
        let oldText = "alpha\nbeta\ngamma\ndelta\n"
        let newText = "alpha\nbeta changed\ngamma\ndelta\nepsilon\n"

        let sections =
            (Grace.Shared.Diff.diffTwoFiles (new MemoryStream(Encoding.UTF8.GetBytes(oldText))) (new MemoryStream(Encoding.UTF8.GetBytes(newText))))
                .GetAwaiter()
                .GetResult()

        let createdAt1 = Instant.FromUtc(2026, 6, 4, 18, 14)
        let createdAt2 = Instant.FromUtc(2026, 6, 4, 18, 15)

        let fileDiff =
            FileDiff.Create
                "src/readme.txt"
                "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243"
                createdAt1
                "3f1d0a7c2b9e4d5f6a8b7c6d5e4f3a2b1c0d9e8f7a6b5c4d3e2f1a0b9c8d7e6f"
                createdAt2
                false
                sections.InlineDiff
                sections.SideBySideOld
                sections.SideBySideNew

        let diffDto =
            { Grace.Types.Diff.DiffDto.Default with
                OwnerId = Guid.Parse("9dd5f81f-dc43-4839-9173-85d09394f30f")
                OrganizationId = Guid.Parse("e35d64a9-b990-44f5-bf02-32ad7d15630c")
                RepositoryId = Guid.Parse("ab6f35ef-6e01-440b-8f9b-c343a5272095")
                DirectoryVersionId1 = Guid.Parse("33a4e36b-828f-4fae-9343-50b6560dc842")
                Directory1CreatedAt = createdAt1
                DirectoryVersionId2 = Guid.Parse("66b7b8c2-8d2f-4f04-951c-6b3486c4e5d1")
                Directory2CreatedAt = createdAt2
                HasDifferences = true
                Differences =
                    List<FileSystemDifference>(
                        [
                            FileSystemDifference.Create DifferenceType.Change FileSystemEntryType.File "src/readme.txt"
                            FileSystemDifference.Create DifferenceType.Add FileSystemEntryType.Directory "src/docs"
                        ]
                    )
                FileDiffs = List<FileDiff>([ fileDiff ])
            }

        let properties = Dictionary<string, obj>()
        properties["DirectoryVersionId1"] <- "33a4e36b-828f-4fae-9343-50b6560dc842"

        { ReturnValue = diffDto; EventTime = createdAt2; CorrelationId = "cli-20260604T181500Z-0001"; Properties = properties }

    /// Serializes a Diff response with the server's JSON options.
    let serializedDiffResponse () = JsonSerializer.Serialize(diffResponse (), Constants.JsonSerializerOptions)

    /// Walks the serialized Diff response through one export's DiffReturnValue schema.
    let walkDiffResponse (exportFileName: string) (json: string) =
        let root = OpenApiStructureWalker.loadDocument (openApiPath exportFileName)
        use document = JsonDocument.Parse(json)
        OpenApiStructureWalker.walk root "DiffReturnValue" document.RootElement

    /// The 13 shared Diff references, as (schema, path to the $ref, component it must name).
    let sharedDiffReferences =
        [
            "FileSystemDifference", [ "properties"; "DifferenceType" ], "DifferenceType"
            "FileSystemDifference", [ "properties"; "FileSystemEntryType" ], "FileSystemEntryType"
            "FileSystemDifference", [ "properties"; "RelativePath" ], "RelativePath"
            "FileDiff", [ "properties"; "RelativePath" ], "RelativePath"
            "FileDiff", [ "properties"; "FileSha1" ], "Sha256Hash"
            "FileDiff", [ "properties"; "CreatedAt1" ], "Instant"
            "FileDiff", [ "properties"; "FileSha2" ], "Sha256Hash"
            "FileDiff", [ "properties"; "CreatedAt2" ], "Instant"
            "FileDiff",
            [
                "properties"
                "InlineDiff"
                "items"
                "items"
            ],
            "DiffPiece"
            "FileDiff",
            [
                "properties"
                "SideBySideOld"
                "items"
                "items"
            ],
            "DiffPiece"
            "FileDiff",
            [
                "properties"
                "SideBySideNew"
                "items"
                "items"
            ],
            "DiffPiece"
            "DiffPiece", [ "properties"; "SubPieces"; "items" ], "DiffPiece"
            "DiffPiece", [ "properties"; "Type" ], "ChangeType"
        ]

    /// Checks that every serialized Diff field reaches a resolvable schema with the same nesting, type and enum values.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.``serialized Diff response follows the DiffReturnValue schema structure``(exportFileName: string) =
        let json = serializedDiffResponse ()

        // The Diff must exercise the nested and recursive shapes the repair restored.
        let returnValue = JsonNode.Parse(json) |> property "ReturnValue"
        let fileDiff = returnValue |> property "FileDiffs" |> element 0
        Assert.That(returnValue["Differences"].AsArray().Count, Is.EqualTo(2))

        for section in
            [
                "InlineDiff"
                "SideBySideOld"
                "SideBySideNew"
            ] do
            let firstSection = fileDiff |> property section |> element 0
            Assert.That(firstSection.AsArray().Count, Is.GreaterThan(0), $"{section} has no first section")

        let hasSubPieces =
            fileDiff[ "SideBySideNew" ].AsArray()
            |> Seq.collect (fun sectionNode -> sectionNode.AsArray())
            |> Seq.exists (fun piece -> piece["SubPieces"].AsArray().Count > 0)

        Assert.That(hasSubPieces, Is.True, "No DiffPiece carries SubPieces")

        let result = walkDiffResponse exportFileName json

        Assert.That(result.Structural, Is.Empty, String.Join(Environment.NewLine, result.Structural))

        Assert.That(result.Values, Is.Empty, String.Join(Environment.NewLine, result.Values))

    /// Checks that each shared Diff reference names its intended component, and that the component exists.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.``shared Diff references name their intended components``(exportFileName: string) =
        let root = OpenApiStructureWalker.loadDocument (openApiPath exportFileName)

        let schemas =
            root
            |> OpenApiStructureWalker.tryChild "components"
            |> Option.bind (OpenApiStructureWalker.tryChild "schemas")

        let problems =
            sharedDiffReferences
            |> List.choose (fun (schemaName, path, expected) ->
                let location = String.Join(".", schemaName :: path)

                let reference =
                    (schemas
                     |> Option.bind (OpenApiStructureWalker.tryChild schemaName),
                     path @ [ "$ref" ])
                    ||> List.fold (fun node key ->
                        node
                        |> Option.bind (OpenApiStructureWalker.tryChild key))
                    |> Option.bind OpenApiStructureWalker.scalarText

                match reference with
                | Some value when value = $"#/components/schemas/{expected}" ->
                    match
                        schemas
                        |> Option.bind (OpenApiStructureWalker.tryChild expected)
                        with
                    | Some _ -> None
                    | None -> Some $"{location}: names {expected}, which is not in components.schemas"
                | other -> Some $"{location}: expected $ref '#/components/schemas/{expected}', found {other}")

        Assert.That(problems, Is.Empty, String.Join(Environment.NewLine, problems))

    /// Checks that GraceResult offers its two alternatives as schema objects that resolve.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.``GraceResult alternatives are resolvable schema objects``(exportFileName: string) =
        let root = OpenApiStructureWalker.loadDocument (openApiPath exportFileName)

        let alternatives =
            root
            |> OpenApiStructureWalker.tryChild "components"
            |> Option.bind (OpenApiStructureWalker.tryChild "schemas")
            |> Option.bind (OpenApiStructureWalker.tryChild "GraceResult")
            |> Option.bind (OpenApiStructureWalker.tryChild "oneOf")

        match alternatives with
        | Some (:? YamlSequenceNode as entries) ->
            let resolved =
                entries.Children
                |> Seq.map (fun entry ->
                    match entry with
                    | :? YamlMappingNode ->
                        OpenApiStructureWalker.resolve root 0 "GraceResult" entry
                        |> Result.map snd
                    | other -> Error $"oneOf entry is a {other.NodeType}, not a schema object")
                |> Seq.map (fun result ->
                    match result with
                    | Ok schemaName -> schemaName
                    | Error message -> $"error: {message}")
                |> List.ofSeq

            Assert.That(resolved, Is.EqualTo([ "GraceReturnValue"; "GraceError" ]), String.Join(Environment.NewLine, resolved))
        | other -> Assert.Fail($"GraceResult.oneOf is missing or not a sequence: {other}")

    /// Checks that the walker reports a Diff whose nesting no longer matches the schema.
    [<Test>]
    member _.``walker reports a FileDiff section that loses a level of nesting``() =
        let payload = JsonNode.Parse(serializedDiffResponse ())

        let fileDiff =
            payload
            |> property "ReturnValue"
            |> property "FileDiffs"
            |> element 0

        let firstSection =
            (fileDiff |> property "InlineDiff" |> element 0)
                .AsArray()

        let flattened = JsonArray()

        for piece in List.ofSeq firstSection do
            firstSection.Remove(piece) |> ignore
            flattened.Add(piece)

        fileDiff.AsObject()["InlineDiff"] <- flattened

        let result = walkDiffResponse "Grace.OpenAPI.yaml" (payload.ToJsonString())

        Assert.That(result.Structural, Has.Some.StartsWith("FileDiff.InlineDiff[]: sends an object, but schema FileDiff has type array"))

    /// Checks that the walker reports a Diff field the schema does not declare.
    [<Test>]
    member _.``walker reports a DiffPiece property the schema does not declare``() =
        let payload = JsonNode.Parse(serializedDiffResponse ())

        let piece =
            payload
            |> property "ReturnValue"
            |> property "FileDiffs"
            |> element 0
            |> property "SideBySideNew"
            |> element 0
            |> element 0

        piece.AsObject()["Undeclared"] <- JsonValue.Create(1)

        let result = walkDiffResponse "Grace.OpenAPI.yaml" (payload.ToJsonString())

        Assert.That(
            result.Structural,
            Is.EqualTo(
                [
                    "FileDiff.SideBySideNew[][]: sends property 'Undeclared', which schema DiffPiece does not declare"
                ]
            ),
            String.Join(Environment.NewLine, result.Structural)
        )

/// Reads the values Grace writes for its enum-like types.
module OpenApiWireValues =

    /// Returns every case of a union without fields.
    let unionCases<'T> () =
        FSharpType.GetUnionCases typeof<'T>
        |> Array.map (fun case -> case.Name, (FSharpValue.MakeUnion(case, [||]) :?> 'T))
        |> List.ofArray

    /// Returns the text the server writes for a value that serializes to a JSON string.
    let wireText (value: 'T) = JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(value, Constants.JsonSerializerOptions))

    /// Pairs an OpenAPI component with the text the server writes for each case of a union.
    let union<'T> schemaName = schemaName, unionCases<'T> () |> List.map (snd >> wireText)

/// Compares the enum values in both checked-in OpenAPI exports with the values Grace's own types produce through
/// Constants.JsonSerializerOptions, which Grace Server uses for its responses.
[<Parallelizable(ParallelScope.All)>]
type OpenApiEnumWireTests() =

    /// Loads one checked-in export.
    let loadExport (fileName: string) = OpenApiStructureWalker.loadDocument (Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", fileName)))

    /// Every named OpenAPI enum that describes a Grace type, with the values the server writes for that type.
    let wireEnums () =
        [
            OpenApiWireValues.union<OwnerType> "OwnerType"
            OpenApiWireValues.union<OrganizationType> "OrganizationType"
            OpenApiWireValues.union<SearchVisibility> "SearchVisibility"
            OpenApiWireValues.union<ReferenceType> "ReferenceType"
            OpenApiWireValues.union<FileSystemEntryType> "FileSystemEntryType"
            OpenApiWireValues.union<DifferenceType> "DifferenceType"
            "ChangeType",
            Enum.GetValues<ChangeType>()
            |> Seq.map OpenApiWireValues.wireText
            |> List.ofSeq
            OpenApiWireValues.union<ObjectStorageProvider> "ObjectStorageProvider"
            OpenApiWireValues.union<RepositoryType> "RepositoryVisibility"
            OpenApiWireValues.union<Grace.Types.Visibility.ResourceVisibility> "ResourceVisibility"
            OpenApiWireValues.union<Grace.Types.Visibility.ResourceOwnership> "ResourceOwnership"
            OpenApiWireValues.union<RepositoryStatus> "RepositoryStatus"
            OpenApiWireValues.union<Grace.Types.UploadSession.UploadSessionLifecycleState> "UploadSessionLifecycleState"
            OpenApiWireValues.union<Grace.Types.Webhooks.OutboundUrlSafety> "OutboundUrlSafety"
            OpenApiWireValues.union<Grace.Types.Webhooks.ApprovalTimeoutAction> "ApprovalTimeoutAction"
            OpenApiWireValues.union<Grace.Types.Webhooks.ApprovalPolicyStatus> "ApprovalPolicyStatus"
            OpenApiWireValues.union<Grace.Types.Webhooks.ApprovalRequestStatus> "ApprovalRequestStatus"
            OpenApiWireValues.union<Grace.Types.Webhooks.ApprovalDecision> "ApprovalDecision"
            OpenApiWireValues.union<Grace.Types.Webhooks.PromotionSetApprovalState> "PromotionSetApprovalState"
            OpenApiWireValues.union<Grace.Types.Webhooks.WebhookRuleStatus> "WebhookRuleStatus"
            OpenApiWireValues.union<Grace.Types.Webhooks.WebhookDeliveryStatus> "WebhookDeliveryStatus"
        ]

    /// Builds an annotation that names every ReferenceType in its filter and in one source Reference.
    let annotation () =
        let referenceTypes =
            OpenApiWireValues.unionCases<ReferenceType> ()
            |> List.map snd
            |> Array.ofList

        Grace.Types.Annotation.BranchAnnotationDto.Create(
            Grace.Types.Annotation.AnnotationLineRange.Default,
            Guid.Parse("c8f9bac8-d489-46c7-917f-b36b7d9efa9a"),
            "src/App.fs",
            referenceTypes,
            Grace.Types.Annotation.DefaultMaxReferences,
            false,
            Array.empty,
            Array.empty,
            Array.empty,
            Array.empty,
            [|
                Grace.Types.Annotation.AnnotationSourceReference.Default
            |]
        )

    /// Checks each named enum against every case of its type, so a missing, extra or misspelled value fails.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.``named enums list exactly the values the server writes``(exportFileName: string) =
        let schemas =
            loadExport exportFileName
            |> OpenApiStructureWalker.tryChild "components"
            |> Option.bind (OpenApiStructureWalker.tryChild "schemas")

        let problems =
            wireEnums ()
            |> List.choose (fun (schemaName, written) ->
                let schema =
                    schemas
                    |> Option.bind (OpenApiStructureWalker.tryChild schemaName)

                let schemaType =
                    schema
                    |> Option.bind (OpenApiStructureWalker.tryChild "type")
                    |> Option.bind OpenApiStructureWalker.scalarText

                let listed =
                    match
                        schema
                        |> Option.bind (OpenApiStructureWalker.tryChild "enum")
                        with
                    | Some (:? YamlSequenceNode as members) ->
                        members.Children
                        |> Seq.choose OpenApiStructureWalker.scalarText
                        |> List.ofSeq
                    | _ -> []

                if schemaType = Some "string"
                   && List.sort listed = List.sort written then
                    None
                else
                    let listedText = String.Join(", ", listed)
                    let writtenText = String.Join(", ", written)
                    Some $"{schemaName}: type {schemaType} lists [{listedText}], but the server writes [{writtenText}]")

        Assert.That(problems, Is.Empty, String.Join(Environment.NewLine, problems))

    /// Checks that whole responses use only enum values their schemas list. Missing and undeclared fields are ignored
    /// here because Issue #1757 owns them.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.``serialized responses use only enum values their schemas list``(exportFileName: string) =
        let root = loadExport exportFileName

        let approvalPolicy = { Grace.Types.Webhooks.ApprovalPolicy.Default with NotificationUrl = Some Grace.Types.Webhooks.ScopedOutboundUrl.Default }

        let fileVersion =
            FileVersion.CreateWithHashes
                "src/large.bin"
                (Sha256Hash "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243")
                (Blake3Hash "9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d")
                "https://example.test/blob"
                true
                4096L

        let payloads: (string * obj) list =
            [
                "RepositoryDto", box Grace.Types.Repository.RepositoryDto.Default
                "ReferenceApiDto", box Grace.Types.Reference.ReferenceDto.Default
                "ReferenceDefaultSentinel", box Grace.Types.Reference.ReferenceDto.Default
                "ApprovalPolicy", box approvalPolicy
                "UploadSessionDto", box Grace.Types.UploadSession.UploadSessionDto.Default
                "FileVersion", box fileVersion
                "BranchAnnotationApiDto", box (annotation ())
            ]

        let problems =
            payloads
            |> List.collect (fun (schemaName, payload) ->
                use document = JsonDocument.Parse(JsonSerializer.Serialize(payload, payload.GetType(), Constants.JsonSerializerOptions))

                (OpenApiStructureWalker.walk root schemaName document.RootElement)
                    .Values
                |> List.filter (fun problem -> problem.Contains(" allows [", StringComparison.Ordinal))
                |> List.map (fun problem -> $"{schemaName} {problem}"))

        Assert.That(problems, Is.Empty, String.Join(Environment.NewLine, problems))

    /// Checks that clients generated from the older PascalCase files can still send requests. The server reads some
    /// fields through the serializer and parses others from strings, so both ways must accept both spellings.
    [<Test>]
    member _.``requests accept the older PascalCase spelling and the listed one``() =
        for name, expected in OpenApiWireValues.unionCases<ReferenceType> () do
            for spelling in
                [
                    name
                    OpenApiWireValues.wireText expected
                ] do
                Assert.That(JsonSerializer.Deserialize<ReferenceType>($"\"{spelling}\"", Constants.JsonSerializerOptions), Is.EqualTo(expected))
                Assert.That(Utilities.discriminatedUnionFromString<ReferenceType> spelling, Is.EqualTo(Some expected))

        for expected in Enum.GetValues<FileContentReferenceType>() do
            for spelling in
                [
                    string expected
                    OpenApiWireValues.wireText expected
                ] do
                Assert.That(JsonSerializer.Deserialize<FileContentReferenceType>($"\"{spelling}\"", Constants.JsonSerializerOptions), Is.EqualTo(expected))
