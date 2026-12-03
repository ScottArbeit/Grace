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

    /// Resolves the top-level JSON request properties a bundled path accepts, including inline request schemas.
    let bundledPathRequestPropertyNames (lines: string array) (path: string) =
        lines
        |> Array.tryFindIndex (fun line -> yamlKey line = Some(path, 2))
        |> Option.map (fun pathIndex ->
            let pathLines = childLines lines pathIndex

            pathLines
            |> Array.indexed
            |> Array.filter (fun (_, line) -> line.Trim() = "requestBody:")
            |> Array.collect (fun (requestIndex, _) ->
                let requestLines = childLines pathLines requestIndex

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
        lines
        |> Array.tryFindIndex (fun line -> yamlKey line = Some(path, 2))
        |> Option.bind (fun pathIndex ->
            childLines lines pathIndex
            |> Array.skipWhile (fun line -> line.Trim() <> "requestBody:")
            |> Array.tryPick (fun line ->
                let matchItem = schemaRefRegex.Match(line)
                if matchItem.Success then Some matchItem.Groups["name"].Value else None))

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

    /// Verifies that the exported 200 response of each hash lookup route accepts the envelope Grace serializes for it,
    /// including the boolean and null parameter echoes in Properties and the numeric recursive size.
    [<Test>]
    member _.BranchHashLookupSuccessResponsesAcceptWhatGraceSerializes() =
        let branchId = "de7bf47d-23ae-4599-af68-68a317ea390d"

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
                "/branch/listContents",
                serializeBranchQueryEnvelope
                    "/branch/listContents"
                    contentsParameters
                    [|
                        Grace.Types.DirectoryVersion.DirectoryVersionDto.Default
                    |]
                "/branch/getRecursiveSize", serializeBranchQueryEnvelope "/branch/getRecursiveSize" sizeParameters 4096L
            ]

        for artifactPath in
            [
                openApiBundlePath
                openApiProjectionPath
            ] do
            let lines = File.ReadAllLines(artifactPath)
            let artifact = Path.GetFileName artifactPath

            for path, json in envelopes do
                match
                    bundledSuccessResponseSchemaName lines path
                    |> Option.bind (bundledComponent lines "schemas")
                    with
                | None -> Assert.Fail($"{artifact} must declare a 200 response schema for POST {path}.")
                | Some schemaBody ->
                    use document = JsonDocument.Parse(json)
                    let root = document.RootElement
                    let propertiesBody, fieldIndent = (childKeyBody schemaBody "properties" 6).Value

                    for field in
                        [
                            "ReturnValue"
                            "EventTime"
                            "CorrelationId"
                            "Properties"
                        ] do
                        match childKeyBody propertiesBody field fieldIndent with
                        | None -> Assert.Fail($"{artifact} 200 response for POST {path} must declare {field}.")
                        | Some (fieldBody, valueIndent) ->
                            let value = root.GetProperty(field)
                            let types = schemaBodyTypes lines fieldBody valueIndent

                            Assert.That(
                                jsonValueConforms types value,
                                Is.True,
                                $"{artifact} POST {path} {field} is {value.ValueKind}; the schema allows {types}."
                            )

                            if value.ValueKind = JsonValueKind.Array then
                                let itemsBody, itemsIndent = (childKeyBody fieldBody "items" valueIndent).Value
                                let itemTypes = schemaBodyTypes lines itemsBody itemsIndent

                                for item in value.EnumerateArray() do
                                    Assert.That(
                                        jsonValueConforms itemTypes item,
                                        Is.True,
                                        $"{artifact} POST {path} {field} item is {item.ValueKind}; the schema allows {itemTypes}."
                                    )

                            if field = "Properties" then
                                let resolvedBody, resolvedIndent = resolveSchemaBody lines fieldBody valueIndent

                                match childKeyBody resolvedBody "additionalProperties" resolvedIndent with
                                | None -> Assert.Fail($"{artifact} POST {path} Properties must declare its value types.")
                                | Some (valuesBody, valuesIndent) ->
                                    let valueTypes = schemaBodyTypes lines valuesBody valuesIndent

                                    for property in value.EnumerateObject() do
                                        Assert.That(
                                            jsonValueConforms valueTypes property.Value,
                                            Is.True,
                                            $"{artifact} POST {path} Properties.{property.Name} is {property.Value.ValueKind}; the schema allows {valueTypes}."
                                        )

                                Assert.That(
                                    value.EnumerateObject()
                                    |> Seq.exists (fun property ->
                                        property.Value.ValueKind = JsonValueKind.True
                                        || property.Value.ValueKind = JsonValueKind.False),
                                    Is.True,
                                    $"POST {path} must echo at least one boolean parameter, or this check proves nothing."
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

            use version = JsonDocument.Parse(snd envelopes[0])

            Assert.That(
                version
                    .RootElement
                    .GetProperty(
                        "Properties"
                    )
                    .GetProperty(
                    "parameter:Principal"
                )
                    .ValueKind,
                Is.EqualTo(JsonValueKind.Null)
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
