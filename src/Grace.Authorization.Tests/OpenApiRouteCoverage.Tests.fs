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

    /// Returns the lines of one bundled block that starts at an exact line and ends before the next line at its indent or less.
    let bundledBlock (lines: string array) (startLine: string) =
        let indent = startLine.Length - startLine.TrimStart().Length

        match lines
              |> Array.tryFindIndex (fun line -> String.Equals(line, startLine, StringComparison.Ordinal))
            with
        | None -> None
        | Some startIndex ->
            let bodyEnd =
                lines
                |> Array.indexed
                |> Array.skip (startIndex + 1)
                |> Array.tryFind (fun (_, line) ->
                    not (String.IsNullOrWhiteSpace line)
                    && line.Length - line.TrimStart().Length <= indent)
                |> Option.map fst
                |> Option.defaultValue lines.Length

            Some lines[startIndex + 1 .. bodyEnd - 1]

    /// Resolves the request property names a bundled components.schemas entry exposes, following its allOf chain.
    let rec bundledSchemaPropertyNames (lines: string array) (schemaName: string) : Set<string> =
        match bundledBlock lines $"    {schemaName}:" with
        | None -> invalidOp $"Bundled OpenAPI is missing components.schemas.{schemaName}."
        | Some block ->
            let allOfRefRegex = Regex(@"^        - \$ref: '#/components/schemas/(?<name>[A-Za-z0-9]+)'\s*$")
            let propertyNameRegex = Regex(@"^(?<indent>\s+)(?<name>[A-Za-z0-9]+):")

            let inherited =
                block
                |> Array.choose (fun line ->
                    let matchItem = allOfRefRegex.Match(line)
                    if matchItem.Success then Some matchItem.Groups["name"].Value else None)
                |> Array.map (bundledSchemaPropertyNames lines)
                |> Set.unionMany

            // Own properties sit under a schema-level "properties:" (indent 6) or an allOf object item's (indent 10).
            let own =
                block
                |> Array.indexed
                |> Array.filter (fun (_, line) ->
                    line = "      properties:"
                    || line = "          properties:")
                |> Array.collect (fun (index, propertiesLine) ->
                    let nameIndent =
                        propertiesLine.Length
                        - propertiesLine.TrimStart().Length
                        + 2

                    block[index + 1 ..]
                    |> Array.takeWhile (fun line ->
                        String.IsNullOrWhiteSpace line
                        || line.Length - line.TrimStart().Length
                           >= nameIndent)
                    |> Array.choose (fun line ->
                        let matchItem = propertyNameRegex.Match(line)

                        if matchItem.Success
                           && matchItem.Groups["indent"].Value.Length = nameIndent then
                            Some matchItem.Groups["name"].Value
                        else
                            None))
                |> Set.ofArray

            Set.union inherited own

    /// Returns the bundled text a schema declares for one of its own properties, or None when it declares none.
    let bundledOwnPropertyText (lines: string array) (schemaName: string) (propertyName: string) =
        bundledBlock lines $"    {schemaName}:"
        |> Option.bind (fun block ->
            block
            |> Array.tryFindIndex (fun line ->
                line = $"        {propertyName}:"
                || line = $"            {propertyName}:")
            |> Option.map (fun index ->
                let indent =
                    block[index].Length
                    - block[index].TrimStart().Length

                block[index + 1 ..]
                |> Array.takeWhile (fun line ->
                    String.IsNullOrWhiteSpace line
                    || line.Length - line.TrimStart().Length > indent)
                |> String.concat " "
                |> fun text -> Regex.Replace(text, @"\s+", " ")))

    /// Reads the components.schemas name of the JSON request body a bundled path operation declares.
    let bundledRequestSchemaName (lines: string array) (path: string) =
        match bundledBlock lines $"  {path}:" with
        | None -> None
        | Some block ->
            let requestRefRegex = Regex(@"^\s+\$ref: '#/components/schemas/(?<name>[A-Za-z0-9]+)'\s*$")

            block
            |> Array.skipWhile (fun line -> line.Trim() <> "requestBody:")
            |> Array.tryPick (fun line ->
                let matchItem = requestRefRegex.Match(line)
                if matchItem.Success then Some matchItem.Groups["name"].Value else None)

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

                match bundledRequestSchemaName lines path with
                | None -> Assert.Fail($"{artifact} must declare a JSON request schema for POST {path}.")
                | Some schemaName ->
                    let exported = bundledSchemaPropertyNames lines schemaName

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

                    let legacy =
                        lookupRoute.ExportedLegacyUnreadFields
                        |> Map.keys
                        |> Set.ofSeq

                    Assert.That(
                        bound - exported,
                        Is.EquivalentTo(omitted),
                        $"{artifact} {schemaName} must export every field POST {path} binds except the deliberately omitted unread fields ({describe lookupRoute.OmittedUnreadFields})."
                    )

                    Assert.That(Set.intersect omitted legacy, Is.Empty, $"POST {path} cannot both omit and keep the same unread field.")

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
                    "/branch/getReference"
                    "/branch/getReferenceMaterializationBoundary"
                ] do
                match bundledRequestSchemaName lines path with
                | None -> Assert.Fail($"{artifact} must declare a JSON request schema for POST {path}.")
                | Some schemaName ->
                    let exported = bundledSchemaPropertyNames lines schemaName

                    Assert.That(exported, Does.Contain("Sha256Hash"), $"{artifact} {schemaName} must keep its inherited Sha256Hash for client compatibility.")

                    let schemaText =
                        bundledBlock lines $"    {schemaName}:"
                        |> Option.map (fun block -> Regex.Replace(String.concat " " block, @"\s+", " "))
                        |> Option.defaultValue String.Empty

                    Assert.That(schemaText, Does.Contain("not read"), $"{artifact} {schemaName} must say POST {path} does not read its inherited Sha256Hash.")

                    Assert.That(
                        exported,
                        Does.Not.Contain("Blake3Hash"),
                        $"{artifact} {schemaName} must not export a BLAKE3 locator POST {path} does not read."
                    )

                    Assert.That(boundPropertyNames boundTypes[path], Does.Not.Contain("Blake3Hash"), $"POST {path} must not bind a BLAKE3 locator.")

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
