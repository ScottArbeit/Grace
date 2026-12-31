namespace Grace.Authorization.Tests

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open YamlDotNet.Core
open YamlDotNet.RepresentationModel

/// Compares JSON with a schema in the checked-in OpenAPI description. A property the schema doesn't declare counts as a
/// difference, because a generated client drops it. Grace.Server.Tests compiles this file too.
module PublishedSchema =
    /// Converts a YAML node to JSON. Only a plain scalar can be a boolean, null or a number.
    let rec private toJson (node: YamlNode) : JsonNode =
        match node with
        | :? YamlMappingNode as mapping ->
            let result = JsonObject()

            for pair in mapping.Children do
                result[(pair.Key :?> YamlScalarNode).Value] <- toJson pair.Value

            result
        | :? YamlSequenceNode as sequence -> sequence.Children |> Seq.map toJson |> Seq.toArray |> JsonArray :> JsonNode
        | _ ->
            let scalar = node :?> YamlScalarNode

            match scalar.Value, Int64.TryParse scalar.Value with
            | text, _ when scalar.Style <> ScalarStyle.Plain -> JsonValue.Create text
            | ("null" | "~" | ""), _ -> null
            | "true", _ -> JsonValue.Create true
            | "false", _ -> JsonValue.Create false
            | _, (true, number) -> JsonValue.Create number
            | text, _ -> JsonValue.Create text

    /// Loads a checked-in OpenAPI document.
    let load fileName =
        use reader = new StreamReader(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", fileName))
        let stream = YamlStream()
        stream.Load reader
        toJson stream.Documents[0].RootNode

    /// Follows a local $ref, such as '#/components/responses/400', until a node has none.
    let rec resolve (document: JsonNode) (node: JsonNode) =
        match node with
        | :? JsonObject as schema when schema.ContainsKey "$ref" ->
            schema["$ref"].GetValue<string>().Substring(2).Split('/')
            |> Array.fold (fun (current: JsonNode) segment -> current[segment.Replace("~1", "/")]) document
            |> resolve document
        | _ -> node

    /// The schema keywords this check understands or can ignore. It reports any other.
    let private known =
        set
            [
                "$ref"
                "anyOf"
                "oneOf"
                "type"
                "enum"
                "const"
                "maxLength"
                "pattern"
                "properties"
                "required"
                "additionalProperties"
                "minimum"
                "exclusiveMaximum"
                "items"
                // Only the uuid and uri formats are compared.
                "format"
                // This says nothing about whether a value is accepted.
                "description"
            ]

    /// The text of a JSON string, or of every item of an array.
    let private texts (node: JsonNode) =
        match node with
        | null -> []
        | :? JsonArray as values -> values |> Seq.map string |> Seq.toList
        | value -> [ string value ]

    /// Lists every way the JSON differs from the schema.
    let differences (document: JsonNode) (schema: JsonNode) (json: JsonNode) =
        let rec visit path (schema: JsonNode) (json: JsonNode) =
            let schema = (resolve document schema).AsObject()

            let kind, accepted =
                match json with
                | null -> "null", [ "null" ]
                | json ->
                    match json.GetValueKind() with
                    | JsonValueKind.Object -> "object", [ "object" ]
                    | JsonValueKind.Array -> "array", [ "array" ]
                    | JsonValueKind.String -> "string", [ "string" ]
                    | JsonValueKind.Number when string json |> Seq.forall Char.IsDigit -> "integer", [ "integer"; "number" ]
                    | JsonValueKind.Number -> "number", [ "number" ]
                    | _ -> "boolean", [ "boolean" ]

            [
                for pair in schema do
                    if not (known.Contains pair.Key) then
                        $"{path}: this check doesn't know the schema keyword '{pair.Key}'"

                match texts schema["type"] with
                | [] -> ()
                | types when types |> List.exists (fun name -> List.contains name accepted) -> ()
                | types ->
                    let allowed = String.Join(" or ", types)
                    $"{path}: sends {kind}, but the schema says {allowed}"

                match texts schema["enum"] @ texts schema["const"] with
                | [] -> ()
                | allowed when List.contains (string json) allowed -> ()
                | allowed ->
                    let allowed = String.Join(", ", allowed)
                    $"{path}: sends '{json}', but the schema allows {allowed}"

                match schema["maxLength"], kind with
                | null, _ -> ()
                | limit, "string" when (string json).Length > int (string limit) -> $"{path}: is longer than {limit} characters"
                | _ -> ()

                if kind = "integer" || kind = "number" then
                    let value = json.Deserialize<double>()

                    match schema["minimum"] with
                    | null -> ()
                    | limit when value < limit.Deserialize<double>() -> $"{path}: is less than {limit}"
                    | _ -> ()

                    match schema["exclusiveMaximum"] with
                    | null -> ()
                    | limit when value >= limit.Deserialize<double>() -> $"{path}: must be less than {limit}"
                    | _ -> ()

                match schema["pattern"], kind with
                | null, _ -> ()
                | pattern, "string" when not (Regex.IsMatch(string json, string pattern)) -> $"{path}: doesn't match {pattern}"
                | _ -> ()

                match string schema["format"], kind with
                | "uuid", "string" when not (fst (Guid.TryParse(string json))) -> $"{path}: '{json}' isn't a UUID"
                | "uri", "string" when not (Uri.IsWellFormedUriString(string json, UriKind.Absolute)) -> $"{path}: '{json}' isn't an absolute URI"
                | _ -> ()

                for keyword, isRight in [ "anyOf", (fun fitting -> fitting > 0); "oneOf", (fun fitting -> fitting = 1) ] do
                    match schema[keyword] with
                    | null -> ()
                    | choices ->
                        let results =
                            choices.AsArray()
                            |> Seq.map (fun choice -> visit path choice json)
                            |> Seq.toList

                        let fitting = results |> List.filter List.isEmpty |> List.length

                        if not (isRight fitting) then
                            $"{path}: fits {fitting} of the {results.Length} choices in {keyword}: %A{results}"

                match json with
                | :? JsonObject as value ->
                    for name in texts schema["required"] do
                        if not (value.ContainsKey name) then
                            $"{path}: leaves out the required property '{name}'"

                    for pair in value do
                        let declared =
                            match schema["properties"] with
                            | null -> null
                            | properties -> properties[pair.Key]

                        match declared, schema["additionalProperties"] with
                        | null, (:? JsonObject as valueSchema) -> yield! visit $"{path}[{pair.Key}]" valueSchema pair.Value
                        // A choice or an empty schema is judged above, or accepts anything.
                        | null, _ when isNull schema["type"] -> ()
                        | null, _ -> $"{path}: sends '{pair.Key}', which the schema doesn't declare"
                        | declared, _ -> yield! visit $"{path}.{pair.Key}" declared pair.Value
                | :? JsonArray as values when not (isNull schema["items"]) ->
                    for index in 0 .. values.Count - 1 do
                        yield! visit $"{path}[{index}]" schema["items"] values[index]
                | _ -> ()
            ]

        visit "$" schema json |> List.distinct

    /// Lists every way an answer differs from what the description says about its operation and status. A status the
    /// description leaves out isn't reported (Issue #2053).
    let answerDifferences (document: JsonNode) (method_: string) (path: string) (status: int) (mediaType: string) (body: string) =
        match document["paths"][path] with
        | null -> [ "the description has no such path" ]
        | operations ->
            match operations.Item(method_.ToLowerInvariant()) with
            // The server refuses another method with a 405, which no operation describes.
            | null -> []
            | operation when isNull (operation["responses"][string status]) -> []
            | operation ->
                let response = operation["responses"][string status]
                let content = (resolve document response).Item("content")

                match content[mediaType] with
                | null -> [ $"answers {mediaType}, which the description doesn't list" ]
                | described when mediaType = "application/json" -> differences document described["schema"] (JsonNode.Parse body)
                | _ -> []
