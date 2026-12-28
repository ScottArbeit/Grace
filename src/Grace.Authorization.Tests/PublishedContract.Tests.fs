namespace Grace.Authorization.Tests

open Giraffe
open Giraffe.EndpointRouting
open Grace.Server
open Grace.Shared
open Grace.Types.Common
open Microsoft.Extensions.Configuration
open Microsoft.FSharp.Reflection
open NodaTime
open NUnit.Framework
open System
open System.Collections
open System.Collections.Generic
open System.ComponentModel.DataAnnotations
open System.Reflection
open System.Text.Json
open System.Text.Json.Nodes

/// Builds values of any Grace type, so a schema can be compared with what the serializer writes for each union case, for a
/// value and its absence, and for zero and non-zero numbers.
module SampleValues =

    /// Finds private unions and records too.
    let private flags = BindingFlags.Public ||| BindingFlags.NonPublic

    /// Values of the types written as one JSON value.
    let private scalars: IDictionary<Type, obj list> =
        // Sixty-four letters that are also hexadecimal digits fit every pattern the published types declare.
        dict [ typeof<string>, [ box (String('a', 64)) ]
               typeof<obj>, [ box true; box 7 ]
               typeof<Guid>, [ box (Guid.NewGuid()); box Guid.Empty ]
               typeof<Uri>, [ box (Uri "https://example.invalid/") ]
               typeof<Instant>,
               [
                   box (Instant.FromUtc(2026, 12, 25, 12, 0))
               ]
               typeof<DateTime>, [ box DateTime.UtcNow ]
               typeof<DateTimeOffset>, [ box DateTimeOffset.UtcNow ]
               typeof<bool>, [ box true; box false ]
               typeof<int>, [ box 7; box 0 ]
               typeof<int64>, [ box 7L; box 0L ]
               typeof<float>, [ box 1.5 ]
               typeof<unit>, [ null ] ]

    /// Picks values for several fields at once, repeating shorter lists until every value has been used.
    let private together (choices: obj list array) =
        let longest =
            choices
            |> Array.fold (fun longest values -> max longest (List.length values)) 1

        [
            for index in 0 .. longest - 1 do
                choices
                |> Array.map (fun values -> values[index % values.Length])
        ]

    /// The one value a property allows, text in the format it declares, or samples of its type.
    let private allowed (property: PropertyInfo) samples =
        match property.GetCustomAttribute<AllowedValuesAttribute>(), property.GetCustomAttribute<DataTypeAttribute>() with
        | null, null -> samples property.PropertyType
        | null, format when format.CustomDataType = "uri" -> [ box "https://example.invalid/" ]
        | null, _ -> [ box (string (Guid.NewGuid())) ]
        | values, _ -> List.ofArray values.Values

    /// Samples of a type. Below a depth of eight, options are None and collections are empty, so recursive types end.
    let rec ofType depth (sampled: Type) : obj list =
        let nested = ofType (depth + 1)

        let generic definition =
            sampled.IsGenericType
            && sampled.GetGenericTypeDefinition() = definition

        let items (item: Type) =
            let values = if depth > 8 then [] else nested item
            let array = Array.CreateInstance(item, values.Length)

            values
            |> List.iteri (fun index value -> array.SetValue(value, index))

            array

        match scalars.TryGetValue sampled with
        | true, values -> values
        | _ when sampled.IsEnum ->
            Enum.GetValues sampled
            |> Seq.cast<obj>
            |> Seq.toList
        | _ when sampled.IsArray -> [ items (sampled.GetElementType()) ]
        | _ when generic typedefof<option<_>> ->
            let some =
                FSharpType.GetUnionCases sampled
                |> Array.find (fun case -> case.Name = "Some")

            [
                if depth <= 8 then
                    for value in nested (sampled.GetGenericArguments()[0]) do
                        FSharpValue.MakeUnion(some, [| value |])
                null
            ]
        | _ when generic typedefof<list<_>> ->
            let empty = sampled.GetProperty("Empty").GetValue null

            [
                items (sampled.GetGenericArguments()[0])
                |> Seq.cast<obj>
                |> Seq.fold
                    (fun list item ->
                        sampled
                            .GetMethod("Cons")
                            .Invoke(null, [| item; list |]))
                    empty
            ]
        | _ when FSharpType.IsUnion(sampled, flags) ->
            [
                for case in FSharpType.GetUnionCases(sampled, flags) do
                    for values in
                        case.GetFields()
                        |> Array.map (fun field -> nested field.PropertyType)
                        |> together do
                        FSharpValue.MakeUnion(case, values, flags)
            ]
        | _ when FSharpType.IsRecord(sampled, flags) ->
            FSharpType.GetRecordFields(sampled, flags)
            |> Array.map (fun field -> allowed field nested)
            |> together
            |> List.map (fun values -> FSharpValue.MakeRecord(sampled, values, flags))
        | _ when
            sampled.IsGenericType
            && sampled.GetGenericArguments().Length = 2
            ->
            let created = Activator.CreateInstance(typedefof<Dictionary<_, _>>.MakeGenericType (sampled.GetGenericArguments())) :?> IDictionary

            for key, value in Seq.zip (nested (sampled.GetGenericArguments()[0])) (nested (sampled.GetGenericArguments()[1])) do
                created[key] <- value

            [ created ]
        | _ when sampled.IsGenericType ->
            let array = items (sampled.GetGenericArguments()[0])

            [
                (if sampled.IsInterface then
                     box array
                 else
                     Activator.CreateInstance(sampled, array))
            ]
        | _ ->
            let settable =
                sampled.GetProperties()
                |> Array.filter (fun property -> not (isNull (property.GetSetMethod())))

            /// Text that names a union case, or any value of the property's type.
            let valuesOf (property: PropertyInfo) =
                match property.GetCustomAttributes<CasesOfAttribute>()
                      |> Seq.tryHead
                    with
                | None -> allowed property nested
                | Some cases ->
                    nested cases.Union
                    |> List.map (fun case ->
                        JsonSerializer
                            .SerializeToNode(case, cases.Union, Constants.JsonSerializerOptions)
                            .GetValue<string>()
                        |> box)

            [
                for values in settable |> Array.map valuesOf |> together do
                    let created = Activator.CreateInstance sampled
                    Array.iter2 (fun (property: PropertyInfo) value -> property.SetValue(created, value)) settable values
                    created
            ]

/// Covers the schemas that PublishedApi adds to the OpenAPI description: whether they fit what the serializer writes,
/// whether the checked-in description has the current ones, and what stops a description (Issue #1758).
[<NonParallelizable>]
type PublishedApiTests() =
    /// The routes Startup registers.
    static let routes =
        lazy
            (let previous =
                PublishedApi.offlineSettings
                |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

             try
                 PublishedApi.offlineSettings
                 |> List.iter Environment.SetEnvironmentVariable

                 PublishedApi.mapRoutes (
                     Application
                         .Startup(
                             ConfigurationBuilder().Build()
                         )
                         .Endpoints
                 )
             finally
                 previous
                 |> List.iter Environment.SetEnvironmentVariable)

    /// Lists how the JSON of a type's samples differs from its generated schema.
    let compare (sampled: Type) =
        let schemas = JsonSchemas.SchemaSet()
        let reference = schemas.Reference sampled
        let named = JsonObject()

        for schema in schemas.Schemas do
            named[schema.Key] <- schema.Value

        let components = JsonObject()
        components["schemas"] <- named
        let document = JsonObject()
        document["components"] <- components

        SampleValues.ofType 0 sampled
        |> List.collect (fun value ->
            JsonSerializer.SerializeToNode(value, sampled, Constants.JsonSerializerOptions)
            |> PublishedSchema.differences document reference)
        |> List.distinct

    /// The types that have no schema, or whose own JSON doesn't fit it.
    let mismatches (types: Type list) =
        types
        |> List.choose (fun sampled ->
            try
                match compare sampled with
                | [] -> None
                | found -> Some $"{sampled}: {found.Length} differences, first {found.Head}"
            with
            | ex -> Some $"{sampled}: {ex.GetType().Name}: {ex.Message}")

    /// Every type the converted routes read has a schema its own JSON fits.
    [<Test>]
    member _.EveryPublishedRequestTypeHasASchemaItsJsonFits() =
        let types =
            routes.Value
            |> List.filter (fun route -> PublishedApi.isGenerated route.RoutePattern.RawText)
            |> List.choose (fun route -> route.Metadata.GetMetadata<Type>() |> Option.ofObj)
            |> List.distinct

        Assert.That(types.Length, Is.EqualTo 11)
        let found = mismatches types
        Assert.That(found, Is.Empty, String.Join(Environment.NewLine, found))

    /// Every type the converted routes answer with has a schema its own JSON fits, for each union case and for a value and
    /// its absence.
    [<Test>]
    member _.EveryPublishedAnswerTypeHasASchemaItsJsonFits() =
        let types =
            typeof<GraceError>
            :: [
                for route in routes.Value do
                    match box (route.Metadata.GetMetadata<PublishedApi.ResponseBody>()) with
                    | :? PublishedApi.ResponseBody as body -> body.Type
                    | _ -> ()
            ]
            |> List.distinct

        Assert.That(types.Length, Is.EqualTo 7)
        let found = mismatches types
        Assert.That(found, Is.Empty, String.Join(Environment.NewLine, found))

    /// Changing a published F# type without regenerating the description fails here.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.TheCheckedInDescriptionHasTheCurrentSchemas(fileName: string) =
        let published = PublishedSchema.load(fileName).AsObject()
        let prose = published.DeepClone().AsObject()

        for path in prose[ "paths" ].AsObject() do
            if PublishedApi.isGenerated path.Key then
                for operation in path.Value.AsObject() do
                    for parent in
                        [
                            operation.Value["requestBody"]
                            operation.Value["responses"].["200"]
                        ] do
                        if not (isNull parent) then
                            parent["content"].["application/json"]
                                .AsObject()
                                .Remove "schema"
                            |> ignore

        match PublishedApi.describe routes.Value prose with
        | Error refusals -> Assert.Fail(String.Join(Environment.NewLine, refusals))
        | Ok current ->
            /// Lists where two JSON values differ.
            let rec changed path (left: JsonNode) (right: JsonNode) =
                match left, right with
                | (:? JsonObject as left), (:? JsonObject as right) ->
                    Seq.append left right
                    |> Seq.map (fun property -> property.Key)
                    |> Seq.distinct
                    |> Seq.toList
                    |> List.collect (fun name -> changed $"{path}/{name}" left[name] right[name])
                | _ when JsonNode.DeepEquals(left, right) -> []
                | _ -> [ path ]

            let found = changed "" published current

            Assert.That(
                found,
                Is.Empty,
                "Build Grace.Server in Release, then run src/OpenAPI/generate-openapi-projections.ps1 and sdk/scripts/generate-sdk-clients.ps1 -Mode Generate. "
                + String.Join(Environment.NewLine, found)
            )

    /// A person writes the examples, so each one is compared with the schema published beside it.
    [<Test>]
    member _.OwnerAndCacheExamplesFitTheirSchemas() =
        let document = PublishedSchema.load "Grace.OpenAPI.yaml"

        /// Lists where the examples of one request or response don't fit its schema.
        let problems path (body: JsonNode) =
            [
                match body["content"] with
                | null -> ()
                | content ->
                    for media in content.AsObject() do
                        match media.Value["examples"] with
                        | null -> ()
                        | examples ->
                            for example in examples.AsObject() do
                                for difference in PublishedSchema.differences document media.Value["schema"] (example.Value.Item "value") do
                                    $"{path} example '{example.Key}': {difference}"
            ]

        let found =
            [
                for path in document[ "paths" ].AsObject() do
                    if PublishedApi.isGenerated path.Key then
                        for operation in path.Value.AsObject() do
                            if not (isNull operation.Value["requestBody"]) then
                                yield! problems path.Key operation.Value["requestBody"]

                            for response in operation.Value[ "responses" ].AsObject() do
                                yield! problems path.Key (PublishedSchema.resolve document response.Value)
            ]
            |> List.distinct

        Assert.That(found, Is.Empty, String.Join(Environment.NewLine, found))

    /// Each mistake a person can still make in the prose or on a route stops the description.
    [<TestCase("""{ "/owner/missing": { "post": { "responses": { "200": {} } } } }""", "has no route")>]
    [<TestCase("""{ "/owner/bare": { "post": { "responses": { "200": {} } } } }""", "doesn't declare its 200 body")>]
    [<TestCase("""{}""", "POST /owner/delete isn't in the description")>]
    [<TestCase("""{ "/owner/get": { "post": { "responses": { "400": {} } } } }""", "doesn't describe its 200 answer")>]
    [<TestCase("""{ "/owner/get": { "post": { "responses": { "200": { "content": { "application/json": { "schema": {} } } } } } } }""", "handwritten schema")>]
    member _.DescribeRefuses(paths: string, reason: string) =
        let undeclared = PublishedApi.mapRoutes [ POST [ route "/owner/bare" (text "bare") ] ]
        let prose = JsonObject()
        prose["paths"] <- JsonNode.Parse paths

        match PublishedApi.describe (undeclared @ routes.Value) prose with
        | Ok _ -> Assert.Fail "The description was published."
        | Error refusals -> Assert.That(refusals, Has.Some.Contains reason)
