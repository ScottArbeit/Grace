namespace Grace.Server.Tests

open FSharp.Reflection
open Grace.Actors.Interfaces
open Grace.Shared
open Grace.Types.DirectoryVersion
open Microsoft.Extensions.DependencyInjection
open NodaTime
open NUnit.Framework
open Orleans
open Orleans.Serialization
open Orleans.Serialization.NodaTime
open System
open System.Collections
open System.Collections.Generic
open System.Reflection
open System.Text.Json
open System.Threading.Tasks

/// Builds filled-in sample values of any type that appears in an actor interface.
module private ActorMessageSamples =

    /// Collections stop at this depth so a type that contains itself gives a finite sample.
    let maxDepth = 6

    let mutable private counter = 0

    /// Returns a different number each time, so a value that lands in the wrong field is visible.
    let private next () =
        counter <- counter + 1
        counter

    /// Samples of types that have no parts of their own. No sample equals its type's default value.
    let private simpleSamples: IDictionary<Type, unit -> obj> =
        dict [ typeof<string>, (fun () -> box $"text{next ()}")
               typeof<obj>, (fun () -> box $"text{next ()}")
               typeof<Guid>, (fun () -> box (Guid.NewGuid()))
               typeof<bool>, (fun () -> box true)
               typeof<byte>, (fun () -> box 7uy)
               typeof<int>, (fun () -> box (next ()))
               typeof<int64>, (fun () -> box (int64 (next ())))
               typeof<uint32>, (fun () -> box (uint32 (next ())))
               typeof<uint64>, (fun () -> box (uint64 (next ())))
               typeof<float>, (fun () -> box (float (next ())))
               typeof<decimal>, (fun () -> box (decimal (next ())))
               typeof<unit>, (fun () -> box ())
               typeof<Instant>, (fun () -> box (Instant.FromUnixTimeSeconds(1_700_000_000L + int64 (next ()))))
               typeof<Duration>, (fun () -> box (Duration.FromSeconds(int64 (next ()))))
               typeof<DateTime>, (fun () -> box (DateTime(2026, 12, 24, 0, 0, next () % 60, DateTimeKind.Utc)))
               typeof<Uri>, (fun () -> box (Uri $"https://example.test/{next ()}")) ]

    let private listInterfaces =
        [
            typedefof<IReadOnlyList<_>>
            typedefof<IEnumerable<_>>
            typedefof<IList<_>>
            typedefof<ICollection<_>>
            typedefof<IReadOnlyCollection<_>>
        ]

    let private dictionaryInterfaces =
        [
            typedefof<IReadOnlyDictionary<_, _>>
            typedefof<IDictionary<_, _>>
        ]

    /// Fills in one value of the type, with one item in each collection.
    let rec create depth (sampleType: Type) : obj =
        let definition = if sampleType.IsGenericType then sampleType.GetGenericTypeDefinition() else null

        let arguments =
            if sampleType.IsGenericType then
                sampleType.GetGenericArguments()
            else
                Array.empty

        let itemCount = if depth < maxDepth then 1 else 0
        let part partType = create (depth + 1) partType

        /// Holds one item, or none once the sample is deep enough.
        let items (itemType: Type) =
            let array = Array.CreateInstance(itemType, itemCount)
            if itemCount = 1 then array.SetValue(part itemType, 0)
            array

        if simpleSamples.ContainsKey sampleType then
            simpleSamples[sampleType]()
        elif sampleType.IsEnum then
            let values = Enum.GetValues sampleType
            values.GetValue(values.Length - 1)
        elif sampleType.IsArray then
            box (items (sampleType.GetElementType()))
        elif definition = typedefof<Nullable<_>> then
            part arguments[0]
        elif definition = typedefof<option<_>> then
            let cases = FSharpType.GetUnionCases sampleType

            if itemCount = 0 then
                FSharpValue.MakeUnion(cases[0], Array.empty)
            else
                FSharpValue.MakeUnion(cases[1], [| part arguments[0] |])
        elif definition = typedefof<list<_>> then
            let cases = FSharpType.GetUnionCases sampleType
            let empty = FSharpValue.MakeUnion(cases[0], Array.empty)

            if itemCount = 0 then
                empty
            else
                FSharpValue.MakeUnion(cases[1], [| part arguments[0]; empty |])
        elif definition = typedefof<Dictionary<_, _>>
             || List.contains definition dictionaryInterfaces then
            let dictionary = Activator.CreateInstance(typedefof<Dictionary<_, _>>.MakeGenericType arguments) :?> IDictionary

            if itemCount = 1 then dictionary.Add(part arguments[0], part arguments[1])

            box dictionary
        elif definition = typedefof<List<_>>
             || List.contains definition listInterfaces then
            Activator.CreateInstance(typedefof<List<_>>.MakeGenericType arguments, items arguments[0])
        elif definition = typedefof<HashSet<_>>
             || definition = typedefof<Set<_>> then
            Activator.CreateInstance(sampleType, items arguments[0])
        elif definition = typedefof<Map<_, _>> then
            Activator.CreateInstance(sampleType, items (typedefof<Tuple<_, _>>.MakeGenericType arguments))
        elif FSharpType.IsTuple sampleType then
            FSharpValue.MakeTuple(
                FSharpType.GetTupleElements sampleType
                |> Array.map part,
                sampleType
            )
        elif FSharpType.IsRecord(sampleType, true) then
            let fields = FSharpType.GetRecordFields(sampleType, true)

            FSharpValue.MakeRecord(
                sampleType,
                fields
                |> Array.map (fun field -> part field.PropertyType),
                true
            )
        elif FSharpType.IsUnion(sampleType, true) then
            // Search from the last case. When Orleans loses a union's tag, the value turns into the first case.
            let cases =
                FSharpType.GetUnionCases(sampleType, true)
                |> Array.rev

            let fieldCount (unionCase: UnionCaseInfo) = unionCase.GetFields().Length

            let chosen =
                if itemCount = 1 then
                    Array.maxBy fieldCount cases
                else
                    Array.minBy fieldCount cases

            createCase depth chosen
        elif depth > 2 * maxDepth then
            failwith $"{sampleType} needs a sample that never ends."
        elif sampleType.IsAbstract then
            failwith $"{sampleType} needs a sample. Add one to ActorMessageSamples."
        else
            let instance = Activator.CreateInstance sampleType

            for property in sampleType.GetProperties(BindingFlags.Public ||| BindingFlags.Instance) do
                if property.CanWrite
                   && property.GetIndexParameters().Length = 0 then
                    property.SetValue(instance, part property.PropertyType)

            instance

    /// Fills in one value of the given union case.
    and createCase depth (unionCase: UnionCaseInfo) =
        let fields =
            unionCase.GetFields()
            |> Array.map (fun field -> create (depth + 1) field.PropertyType)

        FSharpValue.MakeUnion(unionCase, fields, true)

    /// Returns a sample for each case of a union, and one sample of any other type. The cases of a generic union hold each
    /// sample of the type inside, so Result<DiffDto, GraceError> option gives None, Some(Ok ...) and Some(Error ...).
    let rec all (messageType: Type) : obj array =
        if FSharpType.IsUnion(messageType, true) then
            FSharpType.GetUnionCases(messageType, true)
            |> Array.collect (fun unionCase ->
                match unionCase.GetFields() with
                | [| field |] when messageType.IsGenericType ->
                    all field.PropertyType
                    |> Array.map (fun value -> FSharpValue.MakeUnion(unionCase, [| value |], true))
                | _ -> [| createCase 0 unionCase |])
        else
            [| create 0 messageType |]

/// Checks that every value Grace actors send each other arrives unchanged. Orleans copies arguments and results within
/// one server and serializes them between servers. A type that has [<GenerateSerializer>] and no [<Id>] on its fields
/// arrives empty, with no error. Issue #1383 and PRs #1474, #1494 and #1495 fixed earlier cases of that.
[<Parallelizable(ParallelScope.All)>]
type ActorMessageSerializationTests() =

    /// Types that lose data today. Issue #1562 covers the ApprovalRequest types. When you fix a type, remove it from this
    /// list. Don't add to the list. Give the new type [<Id>] on each field, or leave out [<GenerateSerializer>] so that
    /// Orleans uses Grace's JSON serializer.
    let knownLosses =
        set [ "Appearance"
              "ApprovalRequest"
              "ApprovalRequestCommand"
              "ApprovalRequestDecision"
              "ApprovalRequestIndexCommand"
              "ContentBlockMetadataCommand"
              "ContentBlockRangePresence"
              "FSharpOption<ApprovalRequest>"
              "FSharpOption<ConflictInspection>"
              "FSharpOption<PolicySnapshot>"
              "FSharpOption<ReviewNotes>"
              "IReadOnlyList<ApprovalRequestEvent>"
              "IReadOnlyList<ContentBlockMetadataEvent>"
              "IReadOnlyList<ManifestContributionWorkflowEvent>"
              "IReadOnlyList<PolicyAcknowledgement>"
              "IReadOnlyList<PolicySnapshot>"
              "List<FileVersion>"
              "ObjectStorageProvider"
              "PromotionQueue"
              "ReferenceType"
              "ReminderState"
              "ReminderTypes" ]

    /// Builds Orleans serialization with the registration Grace.Server uses.
    let buildServiceProvider () =
        let services = ServiceCollection()

        services.AddSerializer (fun builder ->
            builder.AddAssembly(typeof<DirectoryVersionDto>.Assembly)
            |> ignore

            builder.AddAssembly(Assembly.Load "Grace.Orleans.CodeGen")
            |> ignore

            builder.AddNodaTimeSerializers() |> ignore

            builder.AddJsonSerializer(
                isSupported =
                    (fun candidateType ->
                        not (String.IsNullOrEmpty candidateType.Namespace)
                        && candidateType.Namespace.StartsWith("Grace", StringComparison.InvariantCulture)),
                jsonSerializerOptions = Constants.JsonSerializerOptions
            )
            |> ignore)
        |> ignore

        services.BuildServiceProvider()

    /// Finds each type that an actor interface takes or returns, with one method that uses it.
    let messageTypes () =
        /// Removes the Task around a result.
        let withoutTask (resultType: Type) =
            if resultType.IsGenericType
               && (resultType.GetGenericTypeDefinition() = typedefof<Task<_>>
                   || resultType.GetGenericTypeDefinition() = typedefof<ValueTask<_>>) then
                resultType.GetGenericArguments()[0]
            else
                resultType

        typeof<IBranchActor>.Assembly.GetTypes ()
        |> Array.filter (fun candidate ->
            candidate.IsInterface
            && typeof<IGrain>.IsAssignableFrom candidate)
        |> Array.collect (fun actorInterface ->
            actorInterface.GetMethods()
            |> Array.collect (fun actorMethod ->
                [|
                    yield withoutTask actorMethod.ReturnType

                    for parameter in actorMethod.GetParameters() do
                        yield parameter.ParameterType
                |]
                |> Array.map (fun messageType -> messageType, $"{actorInterface.Name}.{actorMethod.Name}")))
        |> Array.filter (fun (messageType, _) ->
            messageType <> typeof<Task>
            && messageType <> typeof<ValueTask>
            && not messageType.ContainsGenericParameters)
        |> Array.distinctBy fst

    /// Names a type the way F# source does, without namespaces.
    let rec displayName (messageType: Type) =
        if messageType.IsArray then
            $"{displayName (messageType.GetElementType())}[]"
        elif messageType.IsGenericType then
            let arguments =
                messageType.GetGenericArguments()
                |> Array.map displayName
                |> String.concat ", "

            $"{messageType.Name.Split('`')[0]}<{arguments}>"
        else
            messageType.Name

    /// Every actor argument and result survives a copy and a round trip, apart from the known losses.
    [<Test>]
    member _.ActorMessagesArriveUnchanged() =
        use serviceProvider = buildServiceProvider ()
        let serializer = serviceProvider.GetRequiredService<Serializer>()
        let copier = serviceProvider.GetRequiredService<DeepCopier>()
        let types = messageTypes ()

        /// Shows a value as the JSON that Grace itself would store or send.
        let show (messageType: Type) (value: obj) =
            try
                JsonSerializer.Serialize(value, messageType, Constants.JsonSerializerOptions)
            with
            | ex -> $"unreadable: {ex.Message}"

        /// Sends a value through Orleans and shows what arrives.
        let received messageType (send: unit -> obj) =
            try
                show messageType (send ())
            with
            | ex -> $"{ex.GetType().Name}: {ex.Message}"

        let losses =
            types
            |> Array.choose (fun (messageType, usedBy) ->
                ActorMessageSamples.all messageType
                |> Array.tryPick (fun sent ->
                    let expected = show messageType sent
                    Assert.That(expected, Does.Not.StartWith("unreadable"), $"The sample of {messageType} can't be shown.")

                    [
                        "copied within one server", (fun () -> copier.Copy<obj> sent)
                        "sent between servers", (fun () -> serializer.Deserialize<obj>(serializer.SerializeToArray<obj> sent))
                    ]
                    |> List.tryPick (fun (path, send) ->
                        let actual = received messageType send

                        if actual = expected then
                            None
                        else
                            Some(displayName messageType, $"{displayName messageType} ({usedBy}) changed when {path}.\nSent: {expected}\nReceived: {actual}"))))

        let lossyNames = losses |> Array.map fst |> set
        TestContext.Out.WriteLine $"Checked {types.Length} types. {lossyNames.Count} lose data."

        let unexpected =
            losses
            |> Array.filter (fun (name, _) -> not (knownLosses.Contains name))
            |> Array.map snd

        use scope = Assert.EnterMultipleScope()
        Assert.That(types.Length, Is.GreaterThan 100, "The actor interfaces were not found.")
        Assert.That(unexpected.Length, Is.Zero, String.Join("\n\n", unexpected))
        Assert.That(Set.difference knownLosses lossyNames, Is.Empty, "These types no longer lose data. Remove them from knownLosses.")
