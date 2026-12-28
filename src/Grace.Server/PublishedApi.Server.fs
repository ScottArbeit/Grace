namespace Grace.Server

open Giraffe
open Giraffe.EndpointRouting
open Grace.Shared
open Grace.Types.Common
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Routing
open Microsoft.Extensions.DependencyInjection
open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

/// Completes the published OpenAPI description. A person writes the summaries, examples and refusals in the YAML files, and
/// this module adds the schema of each request body and 200 body from the types on the server's routes.
module PublishedApi =

    /// The type of the 200 body a route publishes. It isn't a bare Type in the route's metadata, because ValidateIds takes the
    /// first Type it finds there as the request body.
    type ResponseBody = { Type: Type }

    /// Records that a route answers 200 with a GraceReturnValue holding this type.
    let returns<'T> = addMetadata { Type = typeof<GraceReturnValue<'T>> }

    /// Records that a route answers 200 with this type itself, for the few routes that don't wrap it in a GraceReturnValue.
    let returnsUnwrapped<'T> = addMetadata { Type = typeof<'T> }

    /// Settings that let the server's modules and Startup's constructor load on a machine with no Azure account. They create
    /// clients that never connect, because describing the routes sends nothing.
    let offlineSettings =
        [
            Constants.EnvironmentVariables.DebugEnvironment, "Local"
            Constants.EnvironmentVariables.AzureStorageConnectionString, "UseDevelopmentStorage=true"
            Constants.EnvironmentVariables.GracePubSubSystem, "none"
        ]

    /// Whether a path is in a route group whose bodies are generated. The other groups still have handwritten schemas.
    let isGenerated (path: string) =
        path.StartsWith("/owner/", StringComparison.Ordinal)
        || path.StartsWith("/cache/", StringComparison.Ordinal)

    /// Maps routes without starting a host, because Giraffe attaches a route's metadata only when it is mapped.
    let mapRoutes (endpoints: Routers.Endpoint list) =
        let services =
            ServiceCollection()
                .AddLogging()
                .AddRouting()
                .AddGiraffe()
                .BuildServiceProvider()

        let dataSources = List<EndpointDataSource>()

        let builder =
            { new IEndpointRouteBuilder with
                member _.CreateApplicationBuilder() = ApplicationBuilder(services)
                member _.DataSources = dataSources
                member _.ServiceProvider = services
            }

        builder.MapGiraffeEndpoints endpoints

        dataSources
        |> Seq.collect (fun dataSource -> dataSource.Endpoints)
        |> Seq.choose (function
            | :? RouteEndpoint as endpoint -> Some endpoint
            | _ -> None)
        |> Seq.toList

    /// The object under a property, added when it is missing.
    let private child (name: string) (node: JsonObject) =
        if isNull node[name] then node[name] <- JsonObject()
        node[ name ].AsObject()

    /// Adds the generated schemas to the handwritten document. Returns every reason to refuse it instead: a path without a
    /// route, a route that doesn't declare its 200 body, a handwritten copy of a generated schema, or a request example that
    /// the server's own request type doesn't describe.
    let describe (routes: RouteEndpoint list) (prose: JsonObject) =
        let document = prose.DeepClone().AsObject()
        let schemas = JsonSchemas.SchemaSet()
        let refusals = List<string>()

        /// Sets the JSON schema of a request or answer that must not have one yet.
        let setSchema location (parent: JsonObject) (schema: JsonObject) =
            let body =
                parent
                |> child "content"
                |> child "application/json"

            if body.ContainsKey "schema" then
                refusals.Add $"{location} has a handwritten schema."
            else
                body["schema"] <- schema

        /// Compares an example's properties and enum values with the generated request schema.
        let checkExample location (requestType: Type) (example: JsonObject) =
            let schema = schemas.Schemas[JsonSchemas.nameOf requestType]

            for property in example do
                match schema["properties"][property.Key] with
                | null -> refusals.Add $"{location} has '{property.Key}', which {requestType.Name} doesn't have."
                | propertySchema when not (isNull propertySchema["$ref"]) ->
                    let name = propertySchema[ "$ref" ].GetValue<string>()

                    match schemas.Schemas[name.Substring(name.LastIndexOf '/' + 1)]["enum"] with
                    | null -> ()
                    | allowed ->
                        if
                            not
                                (
                                    allowed.AsArray()
                                    |> Seq.exists (fun value -> JsonNode.DeepEquals(value, property.Value))
                                )
                        then
                            refusals.Add $"{location} sets {property.Key} to {property.Value}, which isn't in {allowed.ToJsonString()}."
                | _ -> ()

            match schema["required"] with
            | null -> ()
            | required ->
                for name in required.AsArray() do
                    if not (example.ContainsKey(name.GetValue<string>())) then
                        refusals.Add $"{location} leaves out the required property '{name}'."

        /// Adds the request and 200 schemas of one published operation.
        let describeOperation location (operation: JsonObject) (route: RouteEndpoint) =
            match route.Metadata.GetMetadata<Type>() with
            | null -> ()
            | requestType ->
                let request = operation |> child "requestBody"
                request["required"] <- JsonValue.Create true
                setSchema $"The request of {location}" request (schemas.Request requestType)

                match request["content"].["application/json"].["examples"] with
                | null -> ()
                | examples ->
                    for example in examples.AsObject() do
                        checkExample $"Example '{example.Key}' of {location}" requestType (example.Value[ "value" ].AsObject())

            match box (route.Metadata.GetMetadata<ResponseBody>()), operation["responses"].["200"] with
            | null, _ -> refusals.Add $"{location} doesn't declare its 200 body. Add returns to its route."
            | _, null -> refusals.Add $"{location} doesn't describe its 200 answer."
            | declared, answer -> setSchema $"The 200 answer of {location}" (answer.AsObject()) (schemas.Reference (declared :?> ResponseBody).Type)

        for path in document[ "paths" ].AsObject() do
            if isGenerated path.Key then
                for operation in path.Value.AsObject() do
                    let method_ = operation.Key.ToUpperInvariant()
                    let location = $"{method_} {path.Key}"

                    routes
                    |> List.tryFind (fun route ->
                        route.RoutePattern.RawText = path.Key
                        && (route
                               .Metadata
                               .GetMetadata<HttpMethodMetadata>()
                                .HttpMethods
                            |> Seq.contains method_))
                    |> function
                        | None -> refusals.Add $"{location} has no route."
                        | Some route -> describeOperation location (operation.Value.AsObject()) route

        // Every documented JSON error is a GraceError, including those a person describes.
        schemas.Reference typeof<GraceError> |> ignore

        let published = document |> child "components" |> child "schemas"

        for schema in schemas.Schemas do
            published[schema.Key] <- schema.Value.DeepClone()

        if refusals.Count = 0 then Ok document else Error(List.ofSeq refusals)

    /// Runs `describe` over a JSON document on disk for generate-openapi-projections.ps1. Returns the process exit code.
    let describeFile endpoints (inputPath: string) (outputPath: string) =
        match
            describe
                (mapRoutes endpoints)
                (JsonNode
                    .Parse(File.ReadAllText inputPath)
                    .AsObject())
            with
        | Ok document ->
            File.WriteAllText(outputPath, document.ToJsonString(JsonSerializerOptions(WriteIndented = true)))
            0
        | Error refusals ->
            refusals |> List.iter (eprintfn "%s")
            1
