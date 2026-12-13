namespace Grace.Authorization.Tests

open Grace.Shared
open Grace.Server.Security.EndpointAuthorizationManifest
open Grace.Types.Authorization
open NUnit.Framework
open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions

/// Contains tests covering route behavior.
type Route = { Method: string; Path: string }

/// Contains tests covering classification group behavior.
type ClassificationGroup = { Classification: string; Reason: string; TraceIds: string list; Routes: Route list }

/// One branch route with real paired SHA-256/BLAKE3 lookup, and the bound DTO fields it never reads, each with why the
/// exported schema treats it the way it does.
type BranchHashLookupRoute =
    {
        Path: string
        /// Unread bound fields deliberately left out of the route's new public request schema.
        OmittedUnreadFields: Map<string, string>
        /// Unread bound fields that an earlier export already published; kept for client compatibility with a not-read note.
        ExportedLegacyUnreadFields: Map<string, string>
    }

/// Contains tests covering OpenAPI route coverage behavior.
[<Parallelizable(ParallelScope.All)>]
type OpenApiRouteCoverageTests() =

    let openApiMainPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", "Main.OpenAPI.yaml"))
    let openApiBundlePath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", "Grace.OpenAPI.yaml"))
    let openApiProjectionPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", "Grace.OpenAPI.3.1.2.yaml"))
    let routeClassificationRegistryPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", "RouteClassification.json"))
    let startupPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Startup.Server.fs"))

    let openApiPathRegex = Regex("^  (?<path>/[^:]+):\\s*$", RegexOptions.Compiled)
    let openApiVersionRegex = Regex("""^  version: "(?<version>[^"]+)"\s*$""", RegexOptions.Compiled)

    let startupRouteTokenRegex =
        Regex("(?<method>\\bGET\\b|\\bPOST\\b|\\bPUT\\b)\\s*\\[|(?<kind>subRoute|routef|route)\\s+\"(?<path>[^\"]+)\"", RegexOptions.Multiline)

    /// Exercises route coverage for the authorization OpenAPI route coverage contract.
    let route method_ path = { Method = method_; Path = path }

    /// Formats route.
    let formatRoute route = $"{route.Method} {route.Path}"

    /// Formats routes.
    let formatRoutes routes =
        routes
        |> Seq.sortBy (fun route -> route.Method, route.Path)
        |> Seq.map formatRoute
        |> String.concat Environment.NewLine

    /// Exercises fail with routes coverage for the authorization OpenAPI route coverage contract.
    let failWithRoutes message routes = Assert.Fail($"{message}:{Environment.NewLine}{formatRoutes routes}")

    /// Exercises OpenAPI version coverage for the authorization OpenAPI route coverage contract.
    let openApiVersion () =
        File.ReadAllLines(openApiMainPath)
        |> Array.pick (fun line ->
            let matchItem = openApiVersionRegex.Match(line)

            if matchItem.Success then Some matchItem.Groups["version"].Value else None)

    /// Exercises OpenAPI paths coverage for the authorization OpenAPI route coverage contract.
    let openApiPaths () =
        File.ReadAllLines(openApiMainPath)
        |> Array.choose (fun line ->
            let matchItem = openApiPathRegex.Match(line)

            if matchItem.Success then Some matchItem.Groups["path"].Value else None)
        |> Set.ofArray

    /// Maps public Giraffe routef placeholders to its named OpenAPI path parameter.
    let openApiComparablePath path =
        match path with
        | "/libraries/content/%s" -> "/libraries/content/{readToken}"
        | _ -> path

    /// Asserts bundled schema is unique.
    let assertBundledSchemaIsUnique artifactPath schemaName =
        let lines = File.ReadAllLines(artifactPath)
        let schemaLine = $"    {schemaName}:"
        let externalRefLine = $"      $ref: Branch.Components.OpenAPI.yaml#/{schemaName}"

        let schemaIndexes =
            lines
            |> Array.mapi (fun index line -> index, line)
            |> Array.choose (fun (index, line) ->
                if String.Equals(line, schemaLine, StringComparison.Ordinal) then
                    Some index
                else
                    None)

        match schemaIndexes with
        | [| schemaIndex |] ->
            /// Exercises preceding index coverage for the authorization OpenAPI route coverage contract.
            let precedingIndex expectedLine =
                lines[..schemaIndex]
                |> Array.mapi (fun index line -> index, line)
                |> Array.choose (fun (index, line) ->
                    if String.Equals(line, expectedLine, StringComparison.Ordinal) then
                        Some index
                    else
                        None)
                |> Array.last

            let precedingSchemasIndex = precedingIndex "  schemas:"
            let precedingComponentsIndex = precedingIndex "components:"

            Assert.That(precedingSchemasIndex, Is.GreaterThan(precedingComponentsIndex), $"{schemaName} must be nested under components.schemas.")
            Assert.That(lines, Does.Not.Contain(externalRefLine), $"{Path.GetFileName artifactPath} must not keep an external {schemaName} schema ref.")
        | [||] -> Assert.Fail($"{Path.GetFileName artifactPath} must define {schemaName} under components.schemas.")
        | _ -> Assert.Fail($"{Path.GetFileName artifactPath} must define {schemaName} only once under components.schemas.")

    /// Matches one YAML mapping key: plain, single-quoted, or double-quoted, optionally as a list item.
    let yamlKeyRegex = Regex(@"^(?<indent> *)(?<dash>- )?(?:'(?<single>(?:[^']|'')*)'|""(?<double>[^""]*)""|(?<plain>[^\s'""#\-][^:]*?)):(?:\s|$)")

    /// Matches a $ref to a bundled components.schemas entry, optionally as a list item.
    let schemaRefRegex = Regex(@"^(?<indent> *)(?<dash>- )?\$ref: ['""]?#/components/schemas/(?<name>[^'""]+)['""]?\s*$")

    /// Counts a line's leading spaces.
    let indentOf (line: string) = line.Length - line.TrimStart(' ').Length

    /// Reads a YAML mapping key and the column its value nests under; a list item's key counts two columns deeper.
    let yamlKey (line: string) =
        let matchItem = yamlKeyRegex.Match(line)

        if not matchItem.Success then
            None
        else
            let name =
                if matchItem.Groups["single"].Success then
                    matchItem
                        .Groups[ "single" ]
                        .Value.Replace("''", "'")
                elif matchItem.Groups["double"].Success then
                    matchItem.Groups["double"].Value
                else
                    matchItem.Groups["plain"].Value

            let dashWidth = if matchItem.Groups["dash"].Success then 2 else 0

            Some(
                name,
                matchItem.Groups["indent"].Value.Length
                + dashWidth
            )

    /// Returns the lines nested under the line at index.
    let childLines (lines: string array) index =
        let indent = indentOf lines[index]

        let bodyEnd =
            seq { index + 1 .. lines.Length - 1 }
            |> Seq.tryFind (fun i ->
                not (String.IsNullOrWhiteSpace lines[i])
                && indentOf lines[i] <= indent)
            |> Option.defaultValue lines.Length

        lines[index + 1 .. bodyEnd - 1]

    /// Returns the body of one bundled components.<section> entry, such as a schema or a response.
    let bundledComponent (lines: string array) (section: string) (name: string) =
        match lines
              |> Array.tryFindIndex (fun line -> line = $"  {section}:")
            with
        | None -> None
        | Some sectionIndex ->
            seq { sectionIndex + 1 .. lines.Length - 1 }
            |> Seq.takeWhile (fun i ->
                String.IsNullOrWhiteSpace lines[i]
                || indentOf lines[i] > 2)
            |> Seq.tryFind (fun i -> yamlKey lines[i] = Some(name, 4))
            |> Option.map (childLines lines)

    /// Resolves the top-level property names a schema body exposes: own properties, allOf members, and a whole-schema $ref.
    let rec schemaBodyPropertyNames (lines: string array) (body: string array) (baseIndent: int) (visited: Set<string>) : Set<string> =
        let inherited =
            body
            |> Array.choose (fun line ->
                let matchItem = schemaRefRegex.Match(line)
                let refIndent = matchItem.Groups["indent"].Value.Length
                let isListItem = matchItem.Groups["dash"].Success

                if matchItem.Success
                   && ((not isListItem && refIndent = baseIndent)
                       || (isListItem && refIndent = baseIndent + 2)) then
                    Some matchItem.Groups["name"].Value
                else
                    None)
            |> Array.map (fun name -> bundledSchemaPropertyNamesFrom lines name visited)
            |> Set.unionMany

        // Schema-level properties sit at the base indent; an allOf object item's properties sit two levels deeper.
        let own =
            body
            |> Array.indexed
            |> Array.filter (fun (_, line) ->
                yamlKey line = Some("properties", baseIndent)
                || yamlKey line = Some("properties", baseIndent + 4))
            |> Array.collect (fun (index, line) ->
                let nameIndent = snd (yamlKey line).Value + 2

                body[index + 1 ..]
                |> Array.takeWhile (fun child ->
                    String.IsNullOrWhiteSpace child
                    || indentOf child >= nameIndent)
                |> Array.choose (fun child ->
                    match yamlKey child with
                    | Some (name, indent) when
                        indent = nameIndent
                        && not (child.TrimStart().StartsWith("- "))
                        ->
                        Some name
                    | _ -> None))
            |> Set.ofArray

        Set.union inherited own

    /// Resolves the top-level property names of one bundled components.schemas entry.
    and bundledSchemaPropertyNamesFrom (lines: string array) (schemaName: string) (visited: Set<string>) =
        if visited.Contains schemaName then
            Set.empty
        else
            match bundledComponent lines "schemas" schemaName with
            | None -> invalidOp $"Bundled OpenAPI is missing components.schemas.{schemaName}."
            | Some body -> schemaBodyPropertyNames lines body 6 (visited.Add schemaName)

    /// Follows a requestBody $ref chain through local components.requestBodies entries. A non-local pointer, an unresolved
    /// entry, or a cycle throws, so a test never silently skips a request body.
    let resolveRequestBody (lines: string array) (location: string) (body: string array) (bodyIndent: int) =
        let pointerRegex = Regex(@"^(?<indent> *)\$ref: ['""]?(?<pointer>[^'""]+)['""]?\s*$")
        let prefix = "#/components/requestBodies/"

        let rec follow (current: string array) (currentIndent: int) (visited: Set<string>) =
            let pointer =
                current
                |> Array.tryPick (fun line ->
                    let matchItem = pointerRegex.Match(line)

                    if matchItem.Success
                       && matchItem.Groups["indent"].Value.Length = currentIndent then
                        Some matchItem.Groups["pointer"].Value
                    else
                        None)

            match pointer with
            | None -> current
            | Some pointer when not (pointer.StartsWith(prefix, StringComparison.Ordinal)) ->
                invalidOp $"{location} requestBody $ref '{pointer}' is not a local components.requestBodies pointer."
            | Some pointer ->
                let name =
                    pointer
                        .Substring(prefix.Length)
                        .Replace("~1", "/")
                        .Replace("~0", "~")

                if visited.Contains name then
                    invalidOp $"{location} requestBody $ref chain has a cycle through '{name}'."

                match bundledComponent lines "requestBodies" name with
                | None -> invalidOp $"{location} requestBody $ref '{pointer}' does not resolve to a components.requestBodies entry."
                | Some resolved -> follow resolved 6 (visited.Add name)

        follow body bodyIndent Set.empty

    /// Returns each resolved JSON request body a bundled path's operations declare.
    let bundledPathRequestBodies (lines: string array) (path: string) =
        lines
        |> Array.tryFindIndex (fun line -> yamlKey line = Some(path, 2))
        |> Option.map (fun pathIndex ->
            let pathLines = childLines lines pathIndex

            pathLines
            |> Array.indexed
            |> Array.filter (fun (_, line) -> line.Trim() = "requestBody:")
            |> Array.map (fun (requestIndex, requestLine) ->
                resolveRequestBody lines $"Bundled {path}" (childLines pathLines requestIndex) (indentOf requestLine + 2)))

    /// Resolves the top-level JSON request properties a bundled path accepts, including inline and referenced request bodies.
    let bundledPathRequestPropertyNames (lines: string array) (path: string) =
        bundledPathRequestBodies lines path
        |> Option.map (fun requestBodies ->
            requestBodies
            |> Array.collect (fun requestLines ->
                requestLines
                |> Array.indexed
                |> Array.filter (fun (_, line) -> line.Trim() = "schema:")
                |> Array.map (fun (schemaIndex, schemaLine) ->
                    schemaBodyPropertyNames lines (childLines requestLines schemaIndex) (indentOf schemaLine + 2) Set.empty))
            |> Set.unionMany)

    /// Returns the bundled text a schema declares for one of its own properties, or None when it declares none.
    let bundledOwnPropertyText (lines: string array) (schemaName: string) (propertyName: string) =
        bundledComponent lines "schemas" schemaName
        |> Option.bind (fun block ->
            block
            |> Array.tryFindIndex (fun line ->
                yamlKey line = Some(propertyName, 8)
                || yamlKey line = Some(propertyName, 12))
            |> Option.map (fun index ->
                childLines block index
                |> String.concat " "
                |> fun text -> Regex.Replace(text, @"\s+", " ")))

    /// Reads the JSON types a schema body allows: its own "type" (scalar, flow list, or block list) or a whole-schema $ref's.
    let rec schemaBodyTypes (lines: string array) (body: string array) (baseIndent: int) : Set<string> =
        let typeIndex =
            body
            |> Array.tryFindIndex (fun line -> yamlKey line = Some("type", baseIndent))

        match typeIndex with
        | Some index ->
            let inlineValue =
                body[index]
                    .Trim()
                    .Substring("type:".Length)
                    .Trim()

            let values =
                if inlineValue = String.Empty then
                    childLines body index
                    |> Array.map (fun line -> line.Trim().TrimStart('-').Trim())
                else
                    inlineValue.Trim('[', ']').Split(',')

            values
            |> Array.map (fun value -> value.Trim().Trim('\'', '"'))
            |> Set.ofArray
        | None ->
            body
            |> Array.tryPick (fun line ->
                let matchItem = schemaRefRegex.Match(line)

                if matchItem.Success
                   && not matchItem.Groups["dash"].Success
                   && matchItem.Groups["indent"].Value.Length = baseIndent then
                    bundledComponent lines "schemas" matchItem.Groups["name"].Value
                    |> Option.map (fun schemaBody -> schemaBodyTypes lines schemaBody 6)
                else
                    None)
            |> Option.defaultValue Set.empty

    /// Returns the body and value indent of one property or keyword nested directly in a body.
    let childKeyBody (body: string array) (key: string) (keyIndent: int) =
        body
        |> Array.tryFindIndex (fun line -> yamlKey line = Some(key, keyIndent))
        |> Option.map (fun index -> childLines body index, keyIndent + 2)

    /// Follows a whole-schema $ref, returning the referenced schema's body and indent, or the body itself when it has none.
    let resolveSchemaBody (lines: string array) (body: string array) (baseIndent: int) =
        body
        |> Array.tryPick (fun line ->
            let matchItem = schemaRefRegex.Match(line)

            if matchItem.Success
               && not matchItem.Groups["dash"].Success
               && matchItem.Groups["indent"].Value.Length = baseIndent then
                bundledComponent lines "schemas" matchItem.Groups["name"].Value
                |> Option.map (fun schemaBody -> schemaBody, 6)
            else
                None)
        |> Option.defaultValue (body, baseIndent)

    /// Reads the components.schemas name of a bundled path's 200 response body.
    let bundledSuccessResponseSchemaName (lines: string array) (path: string) =
        let responseRefRegex = Regex(@"\$ref: ['""]?#/components/responses/(?<name>[^'""]+)['""]?\s*$")

        lines
        |> Array.tryFindIndex (fun line -> yamlKey line = Some(path, 2))
        |> Option.bind (fun pathIndex ->
            childLines lines pathIndex
            |> Array.skipWhile (fun line -> line.Trim() <> "'200':")
            |> Array.tryPick (fun line ->
                let matchItem = responseRefRegex.Match(line)
                if matchItem.Success then Some matchItem.Groups["name"].Value else None))
        |> Option.bind (bundledComponent lines "responses")
        |> Option.bind (
            Array.tryPick (fun line ->
                let matchItem = schemaRefRegex.Match(line)
                if matchItem.Success then Some matchItem.Groups["name"].Value else None)
        )

    /// Says whether one JSON value is allowed by a set of JSON Schema type names.
    let jsonValueConforms (types: Set<string>) (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.String -> types.Contains "string"
        | JsonValueKind.True
        | JsonValueKind.False -> types.Contains "boolean"
        | JsonValueKind.Null -> types.Contains "null"
        | JsonValueKind.Number ->
            types.Contains "number"
            || (types.Contains "integer"
                && fst (element.TryGetInt64()))
        | JsonValueKind.Array -> types.Contains "array"
        | JsonValueKind.Object -> types.Contains "object"
        | _ -> false

    /// Reads a schema body's required property names (flow or block list).
    let schemaRequired (body: string array) (baseIndent: int) =
        body
        |> Array.tryFindIndex (fun line -> yamlKey line = Some("required", baseIndent))
        |> Option.map (fun index ->
            let inlineValue =
                body[index]
                    .Trim()
                    .Substring("required:".Length)
                    .Trim()

            if inlineValue = String.Empty then
                childLines body index
                |> Array.map (fun line -> line.Trim().TrimStart('-').Trim().Trim('\'', '"'))
            else
                inlineValue.Trim('[', ']').Split(',')
                |> Array.map (fun value -> value.Trim().Trim('\'', '"')))
        |> Option.defaultValue Array.empty

    /// Reads a schema body's string enum values (flow or block list), or None when it declares no enum.
    let schemaEnum (body: string array) (baseIndent: int) =
        body
        |> Array.tryFindIndex (fun line -> yamlKey line = Some("enum", baseIndent))
        |> Option.map (fun index ->
            let inlineValue =
                body[index]
                    .Trim()
                    .Substring("enum:".Length)
                    .Trim()

            if inlineValue = String.Empty then
                childLines body index
                |> Array.map (fun line -> line.Trim().TrimStart('-').Trim().Trim('\'', '"'))
            else
                inlineValue.Trim('[', ']').Split(',')
                |> Array.map (fun value -> value.Trim().Trim('\'', '"')))

    /// Returns each branch of an anyOf/oneOf/allOf list as its own schema body and indent.
    let compositionBranches (body: string array) (keyword: string) (baseIndent: int) =
        match childKeyBody body keyword baseIndent with
        | None -> None
        | Some (listLines, _) ->
            listLines
            |> Array.indexed
            |> Array.filter (fun (_, line) ->
                line.TrimStart().StartsWith("- ")
                && indentOf line = baseIndent + 2)
            |> Array.map (fun (index, line) ->
                let dash = indentOf line

                let itemLine =
                    String(' ', dash + 2)
                    + line.TrimStart().Substring(2)

                Array.append [| itemLine |] (childLines listLines index), dash + 2)
            |> Some

    /// Lists every way a JSON value breaks a bundled schema body, for the keywords these responses use: $ref, type,
    /// properties, required, additionalProperties, items, anyOf, oneOf, and allOf. Formats and patterns are not checked.
    let rec schemaViolations (lines: string array) (body: string array) (baseIndent: int) (location: string) (element: JsonElement) : string list =
        let resolvedBody, resolvedIndent = resolveSchemaBody lines body baseIndent
        let types = schemaBodyTypes lines resolvedBody resolvedIndent

        let typeViolations =
            if types.IsEmpty || jsonValueConforms types element then
                []
            else
                [
                    $"{location} is {element.ValueKind}; the schema allows {types}"
                ]

        let enumViolations =
            let actual =
                if element.ValueKind = JsonValueKind.String then
                    element.GetString()
                else
                    element.GetRawText()

            match schemaEnum resolvedBody resolvedIndent with
            | Some allowed when not (Array.contains actual allowed) ->
                [
                    $"""{location} is {element.GetRawText()}; the schema allows only {String.Join(", ", allowed)}"""
                ]
            | _ -> []

        let maxItemsViolations =
            match element.ValueKind,
                  resolvedBody
                  |> Array.tryPick (fun line ->
                      match yamlKey line with
                      | Some ("maxItems", indent) when indent = resolvedIndent -> Some(int (line.Trim().Substring("maxItems:".Length).Trim()))
                      | _ -> None)
                with
            | JsonValueKind.Array, Some maxItems when element.GetArrayLength() > maxItems ->
                [
                    $"{location} has {element.GetArrayLength()} items; the schema allows at most {maxItems}"
                ]
            | _ -> []

        let compositionViolations =
            [
                match compositionBranches resolvedBody "allOf" resolvedIndent with
                | Some branches ->
                    for branchBody, branchIndent in branches do
                        yield! schemaViolations lines branchBody branchIndent location element
                | None -> ()

                for keyword in [ "anyOf"; "oneOf" ] do
                    match compositionBranches resolvedBody keyword resolvedIndent with
                    | Some branches ->
                        let matching =
                            branches
                            |> Array.filter (fun (branchBody, branchIndent) -> List.isEmpty (schemaViolations lines branchBody branchIndent location element))
                            |> Array.length

                        if matching = 0 then
                            yield $"{location} matches no {keyword} branch"
                        elif keyword = "oneOf" && matching > 1 then
                            yield $"{location} matches {matching} oneOf branches; it must match exactly one"
                    | None -> ()
            ]

        let objectViolations =
            if element.ValueKind <> JsonValueKind.Object then
                []
            else
                let declared = childKeyBody resolvedBody "properties" resolvedIndent

                let closed =
                    resolvedBody
                    |> Array.exists (fun line ->
                        yamlKey line = Some("additionalProperties", resolvedIndent)
                        && line.Trim() = "additionalProperties: false")

                let additional =
                    if closed then
                        None
                    else
                        childKeyBody resolvedBody "additionalProperties" resolvedIndent

                [
                    for name in schemaRequired resolvedBody resolvedIndent do
                        if not (fst (element.TryGetProperty name)) then
                            yield $"{location}.{name} is required but missing"

                    for property in element.EnumerateObject() do
                        let propertySchema =
                            declared
                            |> Option.bind (fun (propertiesBody, nameIndent) -> childKeyBody propertiesBody property.Name nameIndent)
                            |> Option.orElse additional

                        match propertySchema with
                        | Some (propertyBody, propertyIndent) ->
                            yield! schemaViolations lines propertyBody propertyIndent $"{location}.{property.Name}" property.Value
                        | None when closed -> yield $"{location}.{property.Name} is not allowed; the schema declares additionalProperties: false"
                        | None -> ()
                ]

        let arrayViolations =
            match element.ValueKind, childKeyBody resolvedBody "items" resolvedIndent with
            | JsonValueKind.Array, Some (itemsBody, itemsIndent) ->
                element.EnumerateArray()
                |> Seq.indexed
                |> Seq.collect (fun (index, item) -> schemaViolations lines itemsBody itemsIndent $"{location}[{index}]" item)
                |> List.ofSeq
            | _ -> []

        typeViolations
        @ enumViolations
          @ maxItemsViolations
            @ compositionViolations
              @ objectViolations @ arrayViolations

    /// Builds the success envelope Branch.Server.fs processQuery returns for a branch query, using Grace's own types,
    /// parameter echo, and serializer options.
    let serializeBranchQueryEnvelope (path: string) (parameters: 'Parameters) (returnValue: 'Result) =
        let envelope =
            (Grace.Types.Common.GraceReturnValue.Create returnValue "fixture-395")
                .enhance(Utilities.getParametersAsDictionary parameters)
                .enhance("OwnerId", Guid.Parse("9dd5f81f-dc43-4839-9173-85d09394f30f"))
                .enhance("OrganizationId", Guid.Parse("e35d64a9-b990-44f5-bf02-32ad7d15630c"))
                .enhance("RepositoryId", Guid.Parse("ab6f35ef-6e01-440b-8f9b-c343a5272095"))
                .enhance("BranchId", Guid.Parse("de7bf47d-23ae-4599-af68-68a317ea390d"))
                .enhance ("Path", path)

        JsonSerializer.Serialize(envelope, Constants.JsonSerializerOptions)

    /// Reads the components.schemas name of the JSON request body a bundled path operation declares.
    let bundledRequestSchemaName (lines: string array) (path: string) =
        bundledPathRequestBodies lines path
        |> Option.bind (
            Array.tryPick (fun requestLines ->
                requestLines
                |> Array.skipWhile (fun line -> line.Trim() <> "schema:")
                |> Array.tryPick (fun line ->
                    let matchItem = schemaRefRegex.Match(line)
                    if matchItem.Success then Some matchItem.Groups["name"].Value else None))
        )

    /// Maps each /branch route to the Grace.Shared parameter type Startup.Server.fs binds as its request metadata.
    let startupBranchRequestTypes () =
        let text = File.ReadAllText(startupPath)

        let metadataRegex = Regex(@"route ""(?<path>/[A-Za-z]+)""[^\r\n]*\r?\n\s*\|> addMetadata typeof<Branch\.(?<type>[A-Za-z]+)>", RegexOptions.Multiline)

        let branchParameterAssembly =
            typeof<Grace.Shared.Parameters.Branch.BranchParameters>
                .Assembly

        metadataRegex.Matches(text)
        |> Seq.map (fun matchItem ->
            let shortTypeName = matchItem.Groups["type"].Value
            let routePath = matchItem.Groups["path"].Value
            let typeName = $"Grace.Shared.Parameters.Branch+{shortTypeName}"

            match branchParameterAssembly.GetType(typeName) with
            | null -> invalidOp $"Startup.Server.fs binds unknown branch parameter type {typeName}."
            | parameterType -> $"/branch{routePath}", parameterType)
        |> Map.ofSeq

    /// Lists the JSON request properties a bound Grace.Shared parameter type accepts.
    let boundPropertyNames (parameterType: Type) =
        parameterType.GetProperties(
            Reflection.BindingFlags.Public
            ||| Reflection.BindingFlags.Instance
        )
        |> Array.filter (fun property -> property.CanWrite)
        |> Array.map (fun property -> property.Name)
        |> Set.ofArray

    /// Branch routes whose handlers read paired SHA-256/BLAKE3 locators (Branch.Server.fs GetVersion, ListContents,
    /// GetRecursiveSize). Every bound field a handler never reads is named here with the reason the export treats it so.
    let branchHashLookupRoutes =
        let neverReadByListContents = "Branch.ListContents never reads it; ListContentsParameters is new in the export, so it does not advertise the knob."

        let neverReadByRecursiveSize =
            "Branch.GetRecursiveSize never reads it; GetBranchRecursiveSizeParameters is new in the export, so it does not advertise the knob."

        [
            {
                Path = "/branch/getVersion"
                OmittedUnreadFields = Map.empty
                ExportedLegacyUnreadFields =
                    Map.ofList [ "IncludeDeleted",
                                 "GetBranchVersionParameters already exported it and Branch.GetVersion never reads it; removing it would break generated client source." ]
            }
            {
                Path = "/branch/listContents"
                OmittedUnreadFields =
                    Map.ofList [ "Pattern", neverReadByListContents
                                 "ShowDirectories", neverReadByListContents
                                 "ShowFiles", neverReadByListContents ]
                ExportedLegacyUnreadFields = Map.empty
            }
            {
                Path = "/branch/getRecursiveSize"
                OmittedUnreadFields =
                    Map.ofList [ "Pattern", neverReadByRecursiveSize
                                 "ShowDirectories", neverReadByRecursiveSize
                                 "ShowFiles", neverReadByRecursiveSize
                                 "ForceRecompute", "Only Branch.ListContents honors ForceRecompute; Branch.GetRecursiveSize never reads it." ]
                ExportedLegacyUnreadFields = Map.empty
            }
        ]

    /// Parses startup routes.
    let parseStartupRoutes () =
        let text = File.ReadAllText(startupPath)
        let matches = startupRouteTokenRegex.Matches(text)
        /// Tracks current Prefix changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentPrefix = String.Empty
        /// Tracks current Method changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentMethod = String.Empty
        let routes = ResizeArray<Route>()

        for matchItem in matches do
            if matchItem.Groups["method"].Success then
                currentMethod <- matchItem.Groups["method"].Value
            elif matchItem.Groups["kind"].Success then
                let kind = matchItem.Groups["kind"].Value
                let path = matchItem.Groups["path"].Value

                if kind = "subRoute" then
                    currentPrefix <- path
                else if String.IsNullOrWhiteSpace currentMethod then
                    invalidOp $"Missing HTTP method before route '{path}'."
                else
                    let fullPath =
                        if String.IsNullOrWhiteSpace currentPrefix then
                            path
                        else
                            $"{currentPrefix}{path}"

                    routes.Add(route currentMethod fullPath)

        routes
        |> Seq.toList
        |> List.append [ route "GET" "/metrics"
                         route "GET" "/notifications" ]

    /// Gets required string.
    let getRequiredString (parent: JsonElement) (propertyName: string) =
        let value = parent.GetProperty(propertyName).GetString()

        if String.IsNullOrWhiteSpace value then
            invalidOp $"RouteClassification.json entry has a blank '{propertyName}' value."

        value

    /// Exercises route classification groups coverage for the authorization OpenAPI route coverage contract.
    let routeClassificationGroups () =
        use document = JsonDocument.Parse(File.ReadAllText(routeClassificationRegistryPath))

        document
            .RootElement
            .GetProperty("classifications")
            .EnumerateArray()
        |> Seq.map (fun classificationElement ->
            let traceIds =
                classificationElement
                    .GetProperty("traceIds")
                    .EnumerateArray()
                |> Seq.map (fun traceIdElement ->
                    let traceId = traceIdElement.GetString()

                    if String.IsNullOrWhiteSpace traceId then
                        invalidOp "RouteClassification.json entry has a blank trace id."

                    traceId)
                |> Seq.toList

            let routes =
                classificationElement
                    .GetProperty("routes")
                    .EnumerateArray()
                |> Seq.map (fun routeElement -> { Method = getRequiredString routeElement "method"; Path = getRequiredString routeElement "path" })
                |> Seq.toList

            {
                Classification = getRequiredString classificationElement "classification"
                Reason = getRequiredString classificationElement "reason"
                TraceIds = traceIds
                Routes = routes
            })
        |> Seq.toList

    /// Asserts route security.
    let assertRouteSecurity method_ path (expectedSecurity: EndpointSecurity) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            Assert.That(
                definition.Security,
                Is.EqualTo(expectedSecurity),
                $"Expected {method_} {path} to use {expectedSecurity}, but manifest uses {definition.Security}."
            )
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Verifies that OpenAPI covers adr storage routes.
    [<Test>]
    member _.OpenApiCoversAdrStorageRoutes() =
        let expectedStorageRoutes =
            [
                "/storage/getUploadMetadataForFiles"
                "/storage/getUploadUri"
                "/storage/getDownloadUri"
                "/storage/getContentBlockUploadUri"
                "/storage/getContentBlockDownloadUri"
                "/storage/discoverContentBlocks"
                "/storage/startManifestUploadSession"
                "/storage/issueDedupeDiscovery"
                "/storage/claimReuseRanges"
                "/storage/registerContentBlockUpload"
                "/storage/confirmContentBlockUpload"
                "/storage/finalizeManifestUpload"
            ]
            |> Set.ofList

        let missing = expectedStorageRoutes - openApiPaths ()

        if missing.Count > 0 then
            let missingText =
                missing
                |> Seq.sort
                |> String.concat Environment.NewLine

            Assert.Fail($"OpenAPI is missing ADR-0001 storage routes:{Environment.NewLine}{missingText}")

    /// Verifies that bundled OpenAPI branch request schemas remain unique under components schemas.
    [<Test>]
    member _.BundledOpenApiBranchRequestSchemasRemainUniqueUnderComponentsSchemas() =
        for artifactPath in
            [
                openApiBundlePath
                openApiProjectionPath
            ] do
            assertBundledSchemaIsUnique artifactPath "GetReferencesParameters"
            assertBundledSchemaIsUnique artifactPath "AnnotateParameters"

    /// Verifies that the branch routes with real paired SHA-256/BLAKE3 lookup are public in the source and both exports.
    [<Test>]
    member _.BranchHashLookupRoutesArePublicInSourceAndBothExports() =
        let nonPublicRoutes =
            routeClassificationGroups ()
            |> List.collect (fun group -> group.Routes)
            |> Set.ofList

        for lookupRoute in branchHashLookupRoutes do
            let path = lookupRoute.Path

            Assert.That(openApiPaths().Contains path, Is.True, $"Main.OpenAPI.yaml must publish POST {path}.")
            Assert.That(nonPublicRoutes.Contains(route "POST" path), Is.False, $"POST {path} must not stay classified as non-public.")

            for artifactPath in
                [
                    openApiBundlePath
                    openApiProjectionPath
                ] do
                Assert.That(File.ReadAllLines(artifactPath), Does.Contain($"  {path}:"), $"{Path.GetFileName artifactPath} must export POST {path}.")

    /// Verifies that each exported hash lookup request schema carries both hash locators and only fields its route reads.
    [<Test>]
    member _.BranchHashLookupRequestSchemasMatchTheParametersTheRoutesBind() =
        let boundTypes = startupBranchRequestTypes ()

        for artifactPath in
            [
                openApiBundlePath
                openApiProjectionPath
            ] do
            let lines = File.ReadAllLines(artifactPath)
            let artifact = Path.GetFileName artifactPath

            for lookupRoute in branchHashLookupRoutes do
                let path = lookupRoute.Path
                let bound = boundPropertyNames boundTypes[path]

                let describe (fields: Map<string, string>) =
                    fields
                    |> Seq.map (fun field -> $"{field.Key}: {field.Value}")
                    |> String.concat "; "

                match bundledRequestSchemaName lines path, bundledPathRequestPropertyNames lines path with
                | None, _
                | _, None -> Assert.Fail($"{artifact} must declare a JSON request schema for POST {path}.")
                | Some schemaName, Some exported ->
                    for locator in
                        [
                            "Sha256Hash"
                            "Blake3Hash"
                            "ReferenceId"
                        ] do
                        Assert.That(bound, Does.Contain(locator), $"POST {path} must bind {locator}.")
                        Assert.That(exported, Does.Contain(locator), $"{artifact} {schemaName} must export {locator} for POST {path}.")

                    Assert.That(
                        exported - bound,
                        Is.Empty,
                        $"{artifact} {schemaName} exports fields POST {path} does not bind; a generated client would send ignored input."
                    )

                    let omitted =
                        lookupRoute.OmittedUnreadFields
                        |> Map.keys
                        |> Set.ofSeq

                    Assert.That(
                        bound - exported,
                        Is.EquivalentTo(omitted),
                        $"{artifact} {schemaName} must export every field POST {path} binds except the deliberately omitted unread fields ({describe lookupRoute.OmittedUnreadFields})."
                    )

                    for KeyValue (field, reason) in lookupRoute.ExportedLegacyUnreadFields do
                        Assert.That(bound, Does.Contain(field), $"POST {path} must still bind legacy field {field} ({reason}).")
                        Assert.That(exported, Does.Contain(field), $"{artifact} {schemaName} must keep legacy field {field} ({reason}).")

                        match bundledOwnPropertyText lines schemaName field with
                        | None -> Assert.Fail($"{artifact} {schemaName} must declare legacy field {field} itself so it can carry a not-read note.")
                        | Some propertyText ->
                            Assert.That(
                                propertyText,
                                Does.Contain("does not read it"),
                                $"{artifact} {schemaName}.{field} must say POST {path} does not read it ({reason})."
                            )

    /// Verifies that ID-only branch routes keep their inherited SHA-256 field for client compatibility but gain no BLAKE3 locator.
    [<Test>]
    member _.IdOnlyBranchRoutesKeepInheritedSha256AndGainNoBlake3Locator() =
        let boundTypes = startupBranchRequestTypes ()

        for artifactPath in
            [
                openApiBundlePath
                openApiProjectionPath
            ] do
            let lines = File.ReadAllLines(artifactPath)
            let artifact = Path.GetFileName artifactPath

            for path in
                [
                    "/branch/get"
                    "/branch/getParentBranch"
                    "/branch/getReference"
                    "/branch/getReferenceMaterializationBoundary"
                ] do
                match bundledRequestSchemaName lines path, bundledPathRequestPropertyNames lines path with
                | None, _
                | _, None -> Assert.Fail($"{artifact} must declare a JSON request schema for POST {path}.")
                | Some schemaName, Some exported ->
                    Assert.That(exported, Does.Contain("Sha256Hash"), $"{artifact} {schemaName} must keep its inherited Sha256Hash for client compatibility.")

                    let schemaText =
                        bundledComponent lines "schemas" schemaName
                        |> Option.map (fun block -> Regex.Replace(String.concat " " block, @"\s+", " "))
                        |> Option.defaultValue String.Empty

                    Assert.That(schemaText, Does.Contain("not read"), $"{artifact} {schemaName} must say POST {path} does not read its inherited Sha256Hash.")

                    Assert.That(
                        exported,
                        Does.Not.Contain("Blake3Hash"),
                        $"{artifact} {schemaName} must not export a BLAKE3 locator POST {path} does not read."
                    )

                    Assert.That(boundPropertyNames boundTypes[path], Does.Not.Contain("Blake3Hash"), $"POST {path} must not bind a BLAKE3 locator.")

    /// Verifies that the exported 200 response of each hash lookup route accepts, leaf by leaf and with no tolerated
    /// violation, the envelope Grace serializes for it. The listContents fixtures cover an active and a deleted directory
    /// version, zero and non-zero Size, false and true HashesValidated, text, binary, empty and root-level files, and both
    /// content reference kinds, because Grace omits class fields that hold their default values.
    [<Test>]
    member _.BranchHashLookupSuccessResponsesAcceptWhatGraceSerializes() =
        let branchId = "de7bf47d-23ae-4599-af68-68a317ea390d"
        let sha256Hash = "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243"
        let blake3Hash = "9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d"

        let versionParameters =
            Grace.Shared.Parameters.Branch.GetBranchVersionParameters(
                BranchId = branchId,
                Sha256Hash = "805331a98813",
                Blake3Hash = "9a35d91b2f63",
                IncludeDeleted = false,
                Principal = null
            )

        let contentsParameters = Grace.Shared.Parameters.Branch.ListContentsParameters(BranchId = branchId, Blake3Hash = "9a35d91b2f63", ForceRecompute = true)

        let sizeParameters = Grace.Shared.Parameters.Branch.ListContentsParameters(BranchId = branchId, Sha256Hash = "805331a98813")

        /// Builds a file the way Grace records one.
        let file (relativePath: string) (isBinary: bool) (size: int64) =
            Grace.Types.Common.FileVersion.CreateWithHashes relativePath sha256Hash blake3Hash String.Empty isBinary size

        /// Builds a manifest-backed binary file whose content reference carries a two-block FileManifest.
        let manifestFile () =
            let block (offset: int64) (size: int64) = Grace.Types.Common.ContentBlock.Create(String('b', 60) + offset.ToString("x4"), offset, size)

            let manifest =
                Grace.Types.Common.FileManifest.Create(
                    String('a', 64),
                    "fastcdc-v1",
                    String('c', 64),
                    3072L,
                    "pool-west-1",
                    [ block 0L 2048L; block 2048L 1024L ]
                )

            let value = file "assets/video.bin" true 3072L
            value.ContentReference <- Grace.Types.Common.FileContentReference.FileManifest manifest
            value

        /// Builds a complete directory version the way Grace stores one.
        let directoryVersion (directoryVersionId: string) (hashesValidated: bool) (size: int64) (files: Grace.Types.Common.FileVersion list) =
            let value =
                Grace.Types.Common.DirectoryVersion(
                    DirectoryVersionId = Guid.Parse(directoryVersionId),
                    OwnerId = Guid.Parse("9dd5f81f-dc43-4839-9173-85d09394f30f"),
                    OrganizationId = Guid.Parse("e35d64a9-b990-44f5-bf02-32ad7d15630c"),
                    RepositoryId = Guid.Parse("ab6f35ef-6e01-440b-8f9b-c343a5272095"),
                    RelativePath = Constants.RootDirectoryPath,
                    Sha256Hash = sha256Hash,
                    Blake3Hash = blake3Hash,
                    Size = size,
                    CreatedAt = NodaTime.Instant.FromUtc(2026, 6, 4, 18, 15),
                    HashesValidated = hashesValidated
                )

            value.Directories.Add(Guid.Parse("33a4e36b-828f-4fae-9343-50b6560dc842"))

            for fileVersion in files do
                value.Files.Add(fileVersion)

            value

        let activeItem =
            { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with
                DirectoryVersion =
                    directoryVersion
                        "1686fe2c-954c-4f7d-b630-8db88ffc5982"
                        true
                        5132L
                        [
                            file "src/App.fs" false 12L
                            file "assets/logo.png" true 2048L
                            file "src/.keep" false 0L
                            file "README.md" false 40L
                            manifestFile ()
                        ]
                RecursiveSize = 5132L
                HashesValidated = true
            }

        let deletedItem =
            { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with
                DirectoryVersion = directoryVersion "5b0c2a1e-7f3d-4f43-9d55-2f0c7a1e9b11" false 0L []
                RecursiveSize = 0L
                DeletedAt = Some(NodaTime.Instant.FromUtc(2026, 6, 5, 9, 30))
                DeleteReason = "Superseded by a newer save."
                HashesValidated = false
            }

        let envelopes =
            [
                "/branch/getVersion",
                serializeBranchQueryEnvelope
                    "/branch/getVersion"
                    versionParameters
                    (Collections.Generic.List<Guid>(
                        [
                            Guid.Parse("1686fe2c-954c-4f7d-b630-8db88ffc5982")
                        ]
                    ))
                "/branch/listContents", serializeBranchQueryEnvelope "/branch/listContents" contentsParameters [| activeItem; deletedItem |]
                "/branch/getRecursiveSize", serializeBranchQueryEnvelope "/branch/getRecursiveSize" sizeParameters 4096L
                // A ReferenceId that names no Reference reaches the never-created default DirectoryVersionDto when the
                // storage lookup succeeds (Branch.Server.fs ListContents, DirectoryVersion.Actor.fs
                // GetRecursiveDirectoryVersions); the schema publishes it as BranchContentsMissingDirectoryVersion.
                "/branch/listContents",
                serializeBranchQueryEnvelope
                    "/branch/listContents"
                    contentsParameters
                    [|
                        Grace.Types.DirectoryVersion.DirectoryVersionDto.Default
                    |]
            ]

        /// Builds a never-created DirectoryVersionDto that has picked up one non-default field, which neither the real
        /// item (no ids) nor the missing-Reference placeholder (non-default value) may accept.
        let corruptedDefault (change: Grace.Types.Common.DirectoryVersion -> unit) =
            let value = Grace.Types.Common.DirectoryVersion()
            change value

            serializeBranchQueryEnvelope
                "/branch/listContents"
                contentsParameters
                [|
                    { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with DirectoryVersion = value }
                |]

        /// Serializes one real item, then drops its DirectoryVersion.Size, which Grace always writes.
        let withoutDirectoryVersionSize (item: Grace.Types.DirectoryVersion.DirectoryVersionDto) =
            let envelope = Nodes.JsonNode.Parse(serializeBranchQueryEnvelope "/branch/listContents" contentsParameters [| item |])

            let returnValue = envelope["ReturnValue"]
            let returnedItem = returnValue[0]
            let directoryVersion = returnedItem[ "DirectoryVersion" ].AsObject()
            directoryVersion.Remove("Size") |> ignore
            envelope.ToJsonString()

        let invalidContents =
            [
                "a never-created directory version with a real hash", corruptedDefault (fun value -> value.Sha256Hash <- sha256Hash)
                "a never-created directory version with a file", corruptedDefault (fun value -> value.Files.Add(file "src/App.fs" false 12L))
                "a real-looking directory version missing its ids",
                corruptedDefault (fun value ->
                    value.RelativePath <- Constants.RootDirectoryPath
                    value.Sha256Hash <- sha256Hash
                    value.Blake3Hash <- blake3Hash
                    value.Size <- 12L
                    value.HashesValidated <- true)
                // Grace always writes DirectoryVersion.Size, including 0 (#1215), so a real item without it is not one.
                "a real directory version without Size", withoutDirectoryVersionSize deletedItem
            ]
        // The fixtures must reach every case the schema has to accept, or a passing check proves nothing.
        use version = JsonDocument.Parse(snd envelopes[0])
        let versionProperties = version.RootElement.GetProperty("Properties")

        Assert.That(
            versionProperties
                .GetProperty(
                    "parameter:IncludeDeleted"
                )
                .ValueKind,
            Is.EqualTo(JsonValueKind.False)
        )

        Assert.That(
            versionProperties
                .GetProperty(
                    "parameter:Principal"
                )
                .ValueKind,
            Is.EqualTo(JsonValueKind.Null)
        )

        use contents = JsonDocument.Parse(snd envelopes[1])
        let items = contents.RootElement.GetProperty("ReturnValue")
        let active = items[0]
        let deleted = items[1]
        let has (element: JsonElement) (name: string) = fst (element.TryGetProperty name)
        Assert.That(active.GetProperty("DeletedAt").ValueKind, Is.EqualTo(JsonValueKind.Null), "An active directory version serializes DeletedAt as null.")

        Assert.That(
            deleted.GetProperty("DeletedAt").ValueKind,
            Is.EqualTo(JsonValueKind.String),
            "A deleted directory version serializes DeletedAt as an Instant."
        )

        Assert.That(
            deleted.GetProperty("HashesValidated").ValueKind,
            Is.EqualTo(JsonValueKind.False),
            "The item record writes HashesValidated even when false."
        )

        Assert.That(
            has (deleted.GetProperty("DirectoryVersion")) "Size"
            && deleted
                .GetProperty("DirectoryVersion")
                .GetProperty("Size")
                .GetInt64() = 0L,
            Is.True,
            "A directory version with Size 0 writes Size as 0."
        )

        Assert.That(has (deleted.GetProperty("DirectoryVersion")) "HashesValidated", Is.False, "An unvalidated directory version omits HashesValidated.")

        Assert.That(
            active.GetProperty("DirectoryVersion").GetProperty(
                "HashesValidated"
            )
                .ValueKind,
            Is.EqualTo(JsonValueKind.True)
        )

        let files =
            active
                .GetProperty("DirectoryVersion")
                .GetProperty("Files")

        Assert.That(has (files[0]) "IsBinary", Is.False, "A text file omits IsBinary.")
        Assert.That(files[1].GetProperty("IsBinary").ValueKind, Is.EqualTo(JsonValueKind.True), "A binary file writes IsBinary.")
        Assert.That(has (files[2]) "Size", Is.False, "An empty file omits Size.")

        Assert.That(
            files[3]
                .GetProperty("RelativeDirectory")
                .GetString(),
            Is.EqualTo("."),
            "A root-level file has RelativeDirectory \".\"."
        )

        Assert.That(
            files[0]
                .GetProperty("ContentReference")
                .GetProperty("ReferenceType")
                .GetString(),
            Is.EqualTo("wholeFileContent")
        )

        Assert.That(
            files[4]
                .GetProperty("ContentReference")
                .GetProperty("ReferenceType")
                .GetString(),
            Is.EqualTo("fileManifest")
        )

        Assert.That(
            files[4].GetProperty(
                "ContentReference"
            )
                .GetProperty(
                "Manifest"
            )
                .ValueKind,
            Is.EqualTo(JsonValueKind.Object)
        )

        use recursiveSize = JsonDocument.Parse(snd envelopes[2])

        Assert.That(
            recursiveSize
                .RootElement
                .GetProperty(
                    "ReturnValue"
                )
                .ValueKind,
            Is.EqualTo(JsonValueKind.Number)
        )

        use missing = JsonDocument.Parse(snd envelopes[3])
        let missingItems = missing.RootElement.GetProperty("ReturnValue")
        let missingDirectoryVersion = missingItems[ 0 ].GetProperty("DirectoryVersion")
        Assert.That(fst (missingDirectoryVersion.TryGetProperty("DirectoryVersionId")), Is.False, "The never-created DirectoryVersion omits its empty id.")

        Assert.That(
            missingDirectoryVersion
                .GetProperty("Sha256Hash")
                .GetString(),
            Is.EqualTo(String.Empty)
        )

        for artifactPath in
            [
                openApiBundlePath
                openApiProjectionPath
            ] do
            let lines = File.ReadAllLines(artifactPath)
            let artifact = Path.GetFileName artifactPath

            // DirectoryVersion.Size is always written, including 0, and -1 means "not computed" (#1215). A default would
            // tell clients an absent Size is 0, which a parent's hash check would then trust.
            match bundledComponent lines "schemas" "BranchContentsDirectoryVersionDetail" with
            | None -> Assert.Fail($"{artifact} must define BranchContentsDirectoryVersionDetail.")
            | Some detailBody ->
                Assert.That(schemaRequired detailBody 6, Does.Contain("Size"), $"{artifact} BranchContentsDirectoryVersionDetail must require Size.")

                match childKeyBody detailBody "properties" 6
                      |> Option.bind (fun (properties, indent) -> childKeyBody properties "Size" indent)
                    with
                | None -> Assert.Fail($"{artifact} BranchContentsDirectoryVersionDetail must declare Size.")
                | Some (sizeBody, sizeIndent) ->
                    let keys = sizeBody |> Array.choose yamlKey

                    Assert.That(
                        keys,
                        Does.Not.Contain(("default", sizeIndent)),
                        $"{artifact} BranchContentsDirectoryVersionDetail.Size must not declare a default."
                    )

                    Assert.That(
                        sizeBody |> Array.map (fun line -> line.Trim()),
                        Does.Contain("minimum: -1"),
                        $"{artifact} BranchContentsDirectoryVersionDetail.Size must allow -1, the not-computed value."
                    )

            for path, json in envelopes do
                match
                    bundledSuccessResponseSchemaName lines path
                    |> Option.bind (bundledComponent lines "schemas")
                    with
                | None -> Assert.Fail($"{artifact} must declare a 200 response schema for POST {path}.")
                | Some schemaBody ->
                    use document = JsonDocument.Parse(json)
                    let violations = schemaViolations lines schemaBody 6 $"{artifact} POST {path}" document.RootElement
                    Assert.That(violations, Is.Empty, String.Join(Environment.NewLine, violations))

            // The missing-Reference placeholder must not admit a directory version with invalid fields.
            match
                bundledSuccessResponseSchemaName lines "/branch/listContents"
                |> Option.bind (bundledComponent lines "schemas")
                with
            | None -> Assert.Fail($"{artifact} must declare a 200 response schema for POST /branch/listContents.")
            | Some schemaBody ->
                for description, json in invalidContents do
                    use document = JsonDocument.Parse(json)
                    let violations = schemaViolations lines schemaBody 6 $"{artifact} POST /branch/listContents" document.RootElement

                    Assert.That(
                        violations
                        |> List.exists (fun violation -> violation.Contains("matches no oneOf branch")),
                        Is.True,
                        $"{artifact} must reject {description}, but reported: {String.Join(Environment.NewLine, violations)}"
                    )

    /// Verifies that OpenAPI info version matches current api contract version.
    [<Test>]
    member _.OpenApiInfoVersionMatchesCurrentApiContractVersion() = Assert.That(openApiVersion (), Is.EqualTo(ApiContractVersion.CurrentReleased))

    /// Verifies that route classification registry uses known classifications and has no duplicate routes.
    [<Test>]
    member _.RouteClassificationRegistryUsesKnownClassificationsAndHasNoDuplicateRoutes() =
        let knownClassifications =
            [
                "debugTestOnlyRoute"
                "incompleteUnimplementedSurface"
                "internalOnlyContract"
                "intentionallyExcludedOperationalSurface"
                "staleArtifact"
            ]
            |> Set.ofList

        let groups = routeClassificationGroups ()

        for group in groups do
            Assert.That(
                knownClassifications.Contains group.Classification,
                Is.True,
                $"RouteClassification.json uses unknown classification '{group.Classification}'."
            )

            Assert.That(group.Reason.Trim().Length, Is.GreaterThan(0), $"Route classification '{group.Classification}' has a blank reason.")
            Assert.That(group.TraceIds, Is.Not.Empty, $"Route classification '{group.Classification}' has no trace ids.")
            Assert.That(group.Routes, Is.Not.Empty, $"Route classification '{group.Classification}' has no routes.")

        let duplicates =
            groups
            |> List.collect (fun group -> group.Routes)
            |> List.groupBy id
            |> List.choose (fun (route, entries) -> if entries.Length > 1 then Some route else None)

        if not duplicates.IsEmpty then
            failWithRoutes "RouteClassification.json classifies routes more than once" duplicates

    /// Verifies that route classification registry covers implemented manifest and OpenAPI surfaces.
    [<Test>]
    member _.RouteClassificationRegistryCoversImplementedManifestAndOpenApiSurfaces() =
        let startupRoutes = parseStartupRoutes () |> Set.ofList

        let manifestRoutes =
            definitions
            |> List.map (fun definition -> route definition.Method definition.Path)
            |> Set.ofList

        let missingFromManifest = startupRoutes - manifestRoutes

        if missingFromManifest.Count > 0 then
            failWithRoutes "EndpointAuthorizationManifest is missing Startup.Server.fs routes" missingFromManifest

        let extraInManifest = manifestRoutes - startupRoutes

        if extraInManifest.Count > 0 then
            failWithRoutes "EndpointAuthorizationManifest includes routes not in Startup.Server.fs" extraInManifest

        let groups = routeClassificationGroups ()
        let openApiPaths = openApiPaths ()

        let registryNonPublicRoutes =
            groups
            |> List.filter (fun group -> group.Classification <> "staleArtifact")
            |> List.collect (fun group -> group.Routes)
            |> Set.ofList

        let implementedRoutesAbsentFromOpenApi =
            startupRoutes
            |> Set.filter (fun route -> not (openApiPaths.Contains(openApiComparablePath route.Path)))

        let missingRegistryClassifications =
            implementedRoutesAbsentFromOpenApi
            - registryNonPublicRoutes

        if missingRegistryClassifications.Count > 0 then
            failWithRoutes "Implemented non-OpenAPI routes need explicit RouteClassification.json exclusion reasons" missingRegistryClassifications

        let registryRoutesNotImplemented =
            registryNonPublicRoutes
            - implementedRoutesAbsentFromOpenApi

        if registryRoutesNotImplemented.Count > 0 then
            failWithRoutes "RouteClassification.json non-public routes must match implemented non-OpenAPI routes" registryRoutesNotImplemented

        let publicRoutesAlsoClassifiedNonPublic =
            startupRoutes
            |> Set.filter (fun route -> openApiPaths.Contains(openApiComparablePath route.Path))
            |> Set.intersect registryNonPublicRoutes

        if publicRoutesAlsoClassifiedNonPublic.Count > 0 then
            failWithRoutes "Implemented routes present in OpenAPI must not also be classified as non-public" publicRoutesAlsoClassifiedNonPublic

    /// Verifies that OpenAPI stale paths are explicitly classified.
    [<Test>]
    member _.OpenApiStalePathsAreExplicitlyClassified() =
        let implementedPaths =
            parseStartupRoutes ()
            |> Seq.map (fun route -> openApiComparablePath route.Path)
            |> Set.ofSeq

        let staleOpenApiPaths = openApiPaths () - implementedPaths

        let staleRegistryPaths =
            routeClassificationGroups ()
            |> List.filter (fun group -> group.Classification = "staleArtifact")
            |> List.collect (fun group -> group.Routes)
            |> List.map (fun route -> route.Path)
            |> Set.ofList

        let missingStaleClassifications = staleOpenApiPaths - staleRegistryPaths

        if missingStaleClassifications.Count > 0 then
            let missingText =
                missingStaleClassifications
                |> Seq.sort
                |> String.concat Environment.NewLine

            Assert.Fail($"OpenAPI paths not implemented by Startup.Server.fs must be classified as stale:{Environment.NewLine}{missingText}")

        Assert.That(staleRegistryPaths.Contains "/openApi", Is.True, "The legacy /openApi OpenAPI path must remain explicitly classified as stale.")

    /// Verifies that non OpenAPI routes have explicit exclusion reasons.
    [<Test>]
    member _.NonOpenApiRoutesHaveExplicitExclusionReasons() =
        let groups =
            routeClassificationGroups ()
            |> List.filter (fun group -> group.Classification <> "staleArtifact")

        let routesWithoutExplanatoryReasons =
            groups
            |> List.filter (fun group -> String.IsNullOrWhiteSpace group.Reason)
            |> List.collect (fun group -> group.Routes)

        if not routesWithoutExplanatoryReasons.IsEmpty then
            failWithRoutes "Non-OpenAPI routes need machine-readable exclusion reasons" routesWithoutExplanatoryReasons

    /// Verifies that debug admin routes require system admin and stay out of OpenAPI.
    [<Test>]
    member _.DebugAdminRoutesRequireSystemAdminAndStayOutOfOpenApi() =
        let openApiPaths = openApiPaths ()
        let groups = routeClassificationGroups ()

        let debugAdminRoutes =
            groups
            |> List.collect (fun group ->
                group.Routes
                |> List.map (fun route -> group.Classification, route))
            |> List.choose (fun (classification, route) ->
                if
                    classification = "debugTestOnlyRoute"
                    && route.Path.StartsWith("/admin/", StringComparison.Ordinal)
                then
                    Some route
                else
                    None)

        for route in debugAdminRoutes do
            Assert.That(openApiPaths.Contains route.Path, Is.False, $"{formatRoute route} must not be silently public in OpenAPI.")
            assertRouteSecurity route.Method route.Path (Authorized(Operation.SystemAdmin, ResourceKind.System))

        Assert.That(openApiPaths.Contains "/metrics", Is.False, "GET /metrics is an operational surface, not a public OpenAPI path.")
        assertRouteSecurity "GET" "/metrics" (Authorized(Operation.SystemAdmin, ResourceKind.System))

    /// Verifies manifest contribution repair remains an internal SystemAdmin operation rather than a generated client contract.
    [<Test>]
    member _.ManifestContributionRepairRequiresSystemAdminAndStaysOutOfOpenApi() =
        let route = route "POST" "/admin/manifest-contribution/repair"

        let classifiedRoutes =
            routeClassificationGroups ()
            |> List.collect (fun group -> group.Routes)

        Assert.That(openApiPaths().Contains route.Path, Is.False, $"{formatRoute route} must stay out of public OpenAPI.")

        Assert.That(
            classifiedRoutes
            |> List.exists (fun candidate ->
                candidate.Method = route.Method
                && candidate.Path = route.Path),
            Is.True,
            $"{formatRoute route} must retain an explicit non-public classification."
        )

        assertRouteSecurity route.Method route.Path (Authorized(Operation.SystemAdmin, ResourceKind.System))
