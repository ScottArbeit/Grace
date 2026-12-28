namespace Grace.Shared

open Microsoft.FSharp.Reflection
open NodaTime
open System
open System.Collections.Generic
open System.Reflection
open System.Runtime.CompilerServices
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.Json.Serialization.Metadata

/// Names the F# union whose case names a text property of a request accepts, so its schema can list them.
[<AttributeUsage(AttributeTargets.Property)>]
type CasesOfAttribute(union: Type) =
    inherit Attribute()

    /// The union the text names a case of.
    member _.Union = union

/// Describes, as JSON Schema, the JSON that Constants.JsonSerializerOptions writes for a type.
///
/// Names, enum values and required properties are read from JSON the serializer writes for a sample value, so this module
/// doesn't repeat the serializer's rules. A type it can't describe stops it, because an empty schema would say that any
/// value is accepted.
module JsonSchemas =

    /// The options every Grace answer is written with, made readable so property names can be asked of them.
    let private options = JsonSerializerOptions(Constants.JsonSerializerOptions, TypeInfoResolver = DefaultJsonTypeInfoResolver())

    /// Finds private unions and records too.
    let private flags = BindingFlags.Public ||| BindingFlags.NonPublic

    /// The types written as one JSON value, with their JSON Schema type and format.
    let private scalars =
        dict [ typeof<string>, ("string", None)
               typeof<Guid>, ("string", Some "uuid")
               typeof<Uri>, ("string", Some "uri")
               typeof<Instant>, ("string", Some "date-time")
               typeof<DateTime>, ("string", Some "date-time")
               typeof<DateTimeOffset>, ("string", Some "date-time")
               typeof<bool>, ("boolean", None)
               typeof<byte array>, ("string", Some "byte")
               typeof<byte>, ("integer", None)
               typeof<int16>, ("integer", None)
               typeof<int>, ("integer", Some "int32")
               typeof<int64>, ("integer", Some "int64")
               typeof<float32>, ("number", Some "float")
               typeof<float>, ("number", Some "double")
               typeof<unit>, ("null", None) ]

    /// Builds a JSON object from its properties.
    let private jsonObject (properties: (string * JsonNode) list) = properties |> List.map KeyValuePair |> JsonObject

    /// Text as a JSON value.
    let private text (value: string) : JsonNode = JsonValue.Create value

    /// A JSON array of text.
    let private texts (values: string seq) : JsonNode = values |> Seq.map text |> Seq.toArray |> JsonArray :> JsonNode

    /// Whether a type was made from a generic type definition, such as option<_>.
    let private isGeneric definition (candidate: Type) =
        candidate.IsGenericType
        && candidate.GetGenericTypeDefinition() = definition

    /// The arguments of the first generic interface in `definitions` that a type is or implements.
    let private tryArguments definitions (candidate: Type) =
        Array.append [| candidate |] (candidate.GetInterfaces())
        |> Array.tryFind (fun implemented ->
            definitions
            |> List.exists (fun definition -> isGeneric definition implemented))
        |> Option.map (fun implemented -> implemented.GetGenericArguments())

    /// The smallest value a record or case field can hold: null, zero, or for a union its case with the fewest fields, because
    /// the serializer fails on a null union.
    let rec private smallest (valueType: Type) : obj =
        if isGeneric typedefof<option<_>> valueType then
            null
        elif FSharpType.IsUnion(valueType, flags) then
            FSharpType.GetUnionCases(valueType, flags)
            |> Array.minBy (fun case -> case.GetFields().Length)
            |> makeCase
        elif valueType.IsValueType then
            RuntimeHelpers.GetUninitializedObject valueType
        else
            null

    /// A union case whose fields hold their smallest values.
    and private makeCase case =
        FSharpValue.MakeUnion(
            case,
            case.GetFields()
            |> Array.map (fun field -> smallest field.PropertyType),
            flags
        )

    /// The JSON Grace writes for a value.
    let private write (valueType: Type) (value: obj) = JsonSerializer.SerializeToNode(value, valueType, options)

    /// The schema name of a type, such as GraceReturnValueOfOwnerDto.
    let rec nameOf (schemaType: Type) : string =
        if schemaType.IsGenericType then
            let arguments: string array =
                schemaType.GetGenericArguments()
                |> Array.map nameOf

            let argumentNames: string = String.Join("And", arguments)
            $"{schemaType.Name.Substring(0, schemaType.Name.IndexOf '`')}Of{argumentNames}"
        elif schemaType.IsArray then
            nameOf (schemaType.GetElementType()) + "Array"
        else
            schemaType.Name

    /// Lets a schema also accept null.
    let private orNull (schema: JsonObject) =
        match schema["type"] with
        | _ when schema.Count = 0 -> schema
        | null -> jsonObject [ "anyOf", JsonArray(schema, jsonObject [ "type", text "null" ]) ]
        | single ->
            let name = single.GetValue<string>()
            schema["type"] <- texts [ name; "null" ]
            schema

    /// Collects a named schema for every record, union, enum and class in the types it is asked about.
    type SchemaSet() =
        let schemas = SortedDictionary<string, JsonNode>(StringComparer.Ordinal)
        let described = Dictionary<string, Type>()
        let requests = HashSet<Type>()

        /// Describes an object from its declared properties and the JSON written for its smallest value. The serializer leaves
        /// out a zero, false or null field of a class and writes one of a record, so what it wrote is what a reader can count
        /// on. Nothing written says what a request may leave out, so a person adds [<Required>] to those properties.
        let objectSchema isRequest owner (properties: (string * JsonObject * MemberInfo) list) (sample: JsonNode) =
            let written =
                sample.AsObject()
                |> Seq.map (fun property -> property.Key)
                |> Set.ofSeq

            let declared =
                properties
                |> List.map (fun (name, _, _) -> name)
                |> Set.ofList

            if not (Set.isSubset written declared) then
                invalidOp $"The serializer writes properties of {owner} that its type doesn't declare: %A{Set.difference written declared}."

            let required =
                properties
                |> List.filter (fun (name, _, declaration) ->
                    (written.Contains name && not isRequest)
                    || (not (isNull declaration)
                        && declaration.IsDefined(typeof<ComponentModel.DataAnnotations.RequiredAttribute>, true)))
                |> List.map (fun (name, _, _) -> name)

            jsonObject [ "type", text "object"
                         "properties",
                         properties
                         |> List.map (fun (name, schema, _) -> name, schema :> JsonNode)
                         |> jsonObject
                         :> JsonNode
                         if not required.IsEmpty then "required", texts required ]

        /// The schema of a type as a property or an item uses it: written in place, or a $ref to its named schema.
        member this.Reference(schemaType: Type) : JsonObject =
            match scalars.TryGetValue schemaType with
            | true, (name, format) ->
                jsonObject [ "type", text name
                             match format with
                             | Some format -> "format", text format
                             | None -> () ]
            | _ when schemaType = typeof<obj> -> JsonObject()
            // A Skippable field is written as its value or left out.
            | _ when isGeneric typedefof<System.Text.Json.Serialization.Skippable<_>> schemaType -> this.Reference(schemaType.GetGenericArguments()[0])
            | _ when FSharpType.IsTuple schemaType ->
                let items =
                    FSharpType.GetTupleElements schemaType
                    |> Array.distinct
                    |> Array.map (fun item -> this.Reference item :> JsonNode)

                jsonObject [ "type", text "array"
                             "items", (if items.Length = 1 then items[0] else jsonObject [ "anyOf", JsonArray items ]) ]
            | _ when
                isGeneric typedefof<option<_>> schemaType
                || isGeneric typedefof<Nullable<_>> schemaType
                ->
                this.Reference(schemaType.GetGenericArguments()[0])
                |> orNull
            | _ ->
                match tryArguments
                          [
                              typedefof<IDictionary<_, _>>
                              typedefof<IReadOnlyDictionary<_, _>>
                          ]
                          schemaType,
                      tryArguments [ typedefof<IEnumerable<_>> ] schemaType
                    with
                | Some [| key; value |], _ when key = typeof<string> || key = typeof<Guid> ->
                    jsonObject [ "type", text "object"
                                 "additionalProperties", this.Reference value ]
                | None, Some [| item |] ->
                    jsonObject [ "type", text "array"
                                 "items", this.Reference item ]
                | None, None ->
                    match this.UnwrappedCase schemaType with
                    | Some field -> this.Reference field
                    | None ->
                        this.Describe schemaType
                        jsonObject [ "$ref", text $"#/components/schemas/{nameOf schemaType}" ]
                | _ -> invalidOp $"The published schemas can't describe {schemaType}."

        /// The schema of the type a route reads its request body as.
        member this.Request(requestType: Type) =
            requests.Add requestType |> ignore
            this.Reference requestType

        /// The field type of a union with one case and one field, which the serializer writes as that field alone.
        member private _.UnwrappedCase(schemaType: Type) =
            if FSharpType.IsUnion(schemaType, flags) then
                match
                    FSharpType.GetUnionCases(schemaType, flags)
                    |> Array.map (fun case -> case.GetFields())
                    with
                | [| [| field |] |] -> Some field.PropertyType
                | _ -> None
            else
                None

        /// Adds the named schema of a type once. The name is taken first, so a type can contain itself.
        member private this.Describe(schemaType: Type) =
            let name = nameOf schemaType

            match described.TryGetValue name with
            | true, existing when existing = schemaType -> ()
            | true, existing -> invalidOp $"{existing} and {schemaType} would both be published as {name}."
            | _ ->
                described[name] <- schemaType

                /// A record field as objectSchema takes it.
                let propertyOf (property: PropertyInfo) = property.Name, this.Reference property.PropertyType, property :> MemberInfo

                schemas[name] <- if schemaType.IsEnum then
                                     jsonObject [ "type", text "string"
                                                  "enum",
                                                  Enum.GetValues schemaType
                                                  |> Seq.cast<obj>
                                                  |> Seq.map (fun value -> (write schemaType value).GetValue<string>())
                                                  |> texts ]
                                 elif FSharpType.IsUnion(schemaType, flags) then
                                     this.UnionSchema schemaType
                                 elif FSharpType.IsRecord(schemaType, flags) then
                                     let fields =
                                         FSharpType.GetRecordFields(schemaType, flags)
                                         |> Array.map propertyOf
                                         |> Array.toList

                                     let values =
                                         FSharpType.GetRecordFields(schemaType, flags)
                                         |> Array.map (fun field -> smallest field.PropertyType)

                                     objectSchema false name fields (write schemaType (FSharpValue.MakeRecord(schemaType, values, flags)))
                                 else
                                     let contract = options.GetTypeInfo schemaType

                                     if contract.Kind <> JsonTypeInfoKind.Object then
                                         invalidOp $"The published schemas can't describe {schemaType}."

                                     let properties =
                                         [
                                             for property in contract.Properties do
                                                 if not (isNull property.Get) then
                                                     let declaration = property.AttributeProvider :?> MemberInfo

                                                     let propertyType =
                                                         declaration.GetCustomAttributes<CasesOfAttribute>()
                                                         |> Seq.tryHead
                                                         |> Option.map (fun cases -> cases.Union)
                                                         |> Option.defaultValue property.PropertyType

                                                     property.Name, this.Reference propertyType, declaration
                                         ]

                                     // The constructor's text and collections stay, because a computed property may read them.
                                     let sample = Activator.CreateInstance schemaType

                                     for property in contract.Properties do
                                         // Computed properties may read a path, which must not be empty.
                                         if
                                             property.PropertyType = typeof<string>
                                             && not (isNull property.Set)
                                         then
                                             property.Set.Invoke(sample, "text")

                                         if
                                             property.PropertyType.IsValueType
                                             && not (isNull property.Set)
                                         then
                                             property.Set.Invoke(sample, smallest property.PropertyType)

                                     objectSchema (requests.Contains schemaType) name properties (write schemaType sample)

        /// Describes a union from the JSON written for each case: text for a case without fields, and otherwise an object
        /// whose one property is the case's name.
        member private this.UnionSchema(schemaType: Type) =
            let cases =
                FSharpType.GetUnionCases(schemaType, flags)
                |> Array.map (fun case -> case.GetFields(), write schemaType (makeCase case))
                |> Array.toList

            let names =
                [
                    for fields, sample in cases do
                        if Array.isEmpty fields then sample.GetValue<string>()
                ]

            let choices =
                [
                    if not names.IsEmpty then
                        jsonObject [ "type", text "string"
                                     "enum", texts names ]

                    for fields, sample in cases do
                        if not (Array.isEmpty fields) then
                            let written = sample.AsObject() |> Seq.exactlyOne

                            let content =
                                match fields with
                                | [| field |] -> this.Reference field.PropertyType
                                | _ ->
                                    let properties =
                                        fields
                                        |> Array.map (fun field -> field.Name, this.Reference field.PropertyType, null)
                                        |> Array.toList

                                    objectSchema false $"{nameOf schemaType}.{written.Key}" properties written.Value

                            jsonObject [ "type", text "object"
                                         "properties", jsonObject [ written.Key, content ]
                                         "required", texts [ written.Key ] ]
                ]

            match choices with
            | [ only ] -> only
            | _ ->
                jsonObject [ "oneOf",
                             JsonArray(
                                 choices
                                 |> List.map (fun choice -> choice :> JsonNode)
                                 |> List.toArray
                             ) ]

        /// The named schemas collected so far, in name order.
        member _.Schemas = schemas :> IReadOnlyDictionary<string, JsonNode>
