namespace Grace.Types.Tests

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
/// (scalar type, enum member, omitted required property), so a test can fail on the first kind and pin the second.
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
        let values = SortedSet<string>(StringComparer.Ordinal)

        let rootSchema = YamlMappingNode()
        rootSchema.Add("$ref", $"{schemaPrefix}{rootSchemaName}")

        let rec visit (location: string) (schemaName: string) (schemaNode: YamlNode) (json: JsonElement) =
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
                                match properties |> Option.bind (tryChild property.Name), additionalProperties with
                                | Some propertySchema, _ -> visit $"{owner}.{property.Name}" owner propertySchema property.Value
                                | None, Some (:? YamlMappingNode as valueSchema) -> visit $"{owner}[{property.Name}]" owner valueSchema property.Value
                                | None, _ -> structural.Add($"{location}: sends property '{property.Name}', which schema {owner} does not declare")

                            match tryChild "required" schema with
                            | Some (:? YamlSequenceNode as required) ->
                                for requiredName in required.Children |> Seq.choose scalarText do
                                    match json.TryGetProperty(requiredName) with
                                    | true, _ -> ()
                                    | _ ->
                                        values.Add($"{owner}: omits required property '{requiredName}'")
                                        |> ignore
                            | _ -> ()
                    | JsonValueKind.Array ->
                        match typeName, items with
                        | Some "array", Some itemSchema ->
                            for element in json.EnumerateArray() do
                                visit $"{location}[]" owner itemSchema element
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
                                values.Add($"{location}: sends {kind} {json.GetRawText()}, but schema {owner} has type {shownType}")
                                |> ignore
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

                                        values.Add($"{location}: sends {json.GetRawText()}, but schema {owner} allows [{allowed}]")
                                        |> ignore
                                | _ -> ()

        visit rootSchemaName rootSchemaName rootSchema payload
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
    /// a GraceReturnValue and serialized with Constants.JsonSerializerOptions.
    let serializedDiffResponse () =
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

        let response: GraceReturnValue<Grace.Types.Diff.DiffDto> =
            { ReturnValue = diffDto; EventTime = createdAt2; CorrelationId = "cli-20260604T181500Z-0001"; Properties = properties }

        JsonSerializer.Serialize(response, Constants.JsonSerializerOptions)

    /// The value mismatches every current export inherits from main: response enums are camelCase while the schema
    /// lists PascalCase members, ChangeType is written as a camelCase string while the schema says integer, and an
    /// Unchanged DiffPiece omits Type and an Imaginary DiffPiece omits its null Text because the serializer skips
    /// default values. They are outside the structural repair and are pinned here so a change to any of them is seen,
    /// not silently absorbed.
    let inheritedValueMismatches =
        [
            "DiffPiece.Type: sends string \"deleted\", but schema ChangeType has type integer"
            "DiffPiece.Type: sends string \"imaginary\", but schema ChangeType has type integer"
            "DiffPiece.Type: sends string \"inserted\", but schema ChangeType has type integer"
            "DiffPiece.Type: sends string \"modified\", but schema ChangeType has type integer"
            "DiffPiece: omits required property 'Text'"
            "DiffPiece: omits required property 'Type'"
            "FileSystemDifference.DifferenceType: sends \"add\", but schema DifferenceType allows [Add, Change, Delete]"
            "FileSystemDifference.DifferenceType: sends \"change\", but schema DifferenceType allows [Add, Change, Delete]"
            "FileSystemDifference.FileSystemEntryType: sends \"directory\", but schema FileSystemEntryType allows [Directory, File]"
            "FileSystemDifference.FileSystemEntryType: sends \"file\", but schema FileSystemEntryType allows [Directory, File]"
        ]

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

    /// Checks that every serialized Diff field reaches a resolvable schema with the same object and array nesting.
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
        Assert.That(result.Values, Is.EqualTo(inheritedValueMismatches), String.Join(Environment.NewLine, result.Values))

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
