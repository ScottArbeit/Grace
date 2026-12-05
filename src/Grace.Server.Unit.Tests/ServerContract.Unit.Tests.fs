namespace Grace.Server.Tests

open Grace.Types.Common
open NUnit.Framework
open System
open System.Reflection
open System.Reflection.Emit
open System.Text.RegularExpressions

// Matches the type-owned generic parameter and Invoke signature of the audited callbacks,
// but belongs to an unrelated call site and must never inherit their exception.
type private UnexpectedRawMapCallback<'U>() =
    member _.Invoke(payload: 'U, context: Microsoft.AspNetCore.Http.HttpContext) = Grace.Server.Services.result200Ok payload context

/// Executable server contract tests enforcing wire envelope invariants across HTTP handlers.
[<Parallelizable(ParallelScope.All)>]
type ServerContractUnitTests() =

    static let singleByteOpCodes, multiByteOpCodes =
        let single = Array.zeroCreate<OpCode> 256
        let multi = Array.zeroCreate<OpCode> 256

        for field in typeof<OpCodes>.GetFields (BindingFlags.Public ||| BindingFlags.Static) do
            if field.FieldType = typeof<OpCode> then
                let opCode = field.GetValue(null) :?> OpCode
                let value = uint16 opCode.Value

                if value < 0x100us then
                    single[int value] <- opCode
                elif (value &&& 0xff00us) = 0xfe00us then
                    multi[int (value &&& 0xffus)] <- opCode

        single, multi

    static let normalizeOwnerName (declaringType: Type) (methodBase: MethodBase) =
        let rawTypeName =
            if isNull declaringType then
                String.Empty
            elif not (String.IsNullOrEmpty declaringType.FullName) then
                declaringType.FullName
            else
                declaringType.Name

        // Collapse F# compiler-generated closure and state-machine type suffixes into DeclaringModule.MemberName.
        let cleaned = Regex.Replace(rawTypeName, @"\+([^+@]+?)(?:@\d+(?:-\d+)?)?(?:\+.*)?$", ".$1")

        if cleaned = rawTypeName then $"{cleaned}.{methodBase.Name}" else cleaned

    static let rec formatTypeName (t: Type) : string =
        if t.IsGenericType then
            let baseName = t.Name.Split('`')[0]

            let argNames: string array =
                t.GetGenericArguments()
                |> Array.map formatTypeName

            let joinedArgs = String.Join(", ", argNames)
            $"{baseName}<{joinedArgs}>"
        elif t.IsArray then
            let elementName = formatTypeName (t.GetElementType())
            $"{elementName}[]"
        else
            t.Name

    static let serverAssembly = Assembly.Load("Grace.Server")
    static let servicesType = serverAssembly.GetType("Grace.Server.Services", true)

    static let bindingFlags =
        BindingFlags.Public
        ||| BindingFlags.NonPublic
        ||| BindingFlags.Instance
        ||| BindingFlags.Static
        ||| BindingFlags.DeclaredOnly

    static let isEnvelope (payloadType: Type) =
        payloadType = typeof<GraceError>
        || (payloadType.IsGenericType
            && payloadType.GetGenericTypeDefinition() = typeof<GraceReturnValue<_>>.GetGenericTypeDefinition ())

    // #1153 deliberately returns raw maps from these two helpers. Match the actual nested
    // response callback and its signature, not every method in Owner/Organization or every U.
    static let isAuditedRawMapCall (methodBase: MethodBase) (payloadType: Type) =
        let declaringType = methodBase.DeclaringType

        let expectedOwner =
            if isNull declaringType
               || isNull declaringType.DeclaringType then
                None
            else
                match declaringType.DeclaringType.FullName with
                | "Grace.Server.Owner" -> Some "Grace.Server.Owner.processRawQuery"
                | "Grace.Server.Organization" -> Some "Grace.Server.Organization.processRawQuery"
                | _ -> None

        match expectedOwner with
        | None -> false
        | Some owner ->
            let parameters = methodBase.GetParameters()

            declaringType.Assembly = serverAssembly
            && normalizeOwnerName declaringType methodBase = owner
            && methodBase.Name = "Invoke"
            && not methodBase.IsStatic
            && declaringType.IsGenericType
            && declaringType.GetGenericArguments().Length = 1
            && payloadType.IsGenericParameter
            && payloadType.DeclaringType = declaringType
            && payloadType.GenericParameterPosition = 0
            && parameters.Length = 2
            && parameters[0].ParameterType = payloadType
            && parameters[1].ParameterType = typeof<Microsoft.AspNetCore.Http.HttpContext>
            && (match methodBase with
                | :? MethodInfo as methodInfo -> methodInfo.ReturnType = typeof<System.Threading.Tasks.Task<Microsoft.AspNetCore.Http.HttpContext option>>
                | _ -> false)

    static let isAllowedResponse methodBase payloadType =
        isEnvelope payloadType
        || isAuditedRawMapCall methodBase payloadType

    static let findCalledMethods (methodBase: MethodBase) =
        let body = methodBase.GetMethodBody()

        if isNull body then
            []
        else
            let il = body.GetILAsByteArray()

            if isNull il || il.Length = 0 then
                []
            else
                let typeArgs =
                    if
                        not (isNull methodBase.DeclaringType)
                        && methodBase.DeclaringType.IsGenericType
                    then
                        methodBase.DeclaringType.GetGenericArguments()
                    else
                        Array.empty

                let methodArgs =
                    if methodBase.IsGenericMethod then
                        methodBase.GetGenericArguments()
                    else
                        Array.empty

                let matches = ResizeArray<MethodBase>()
                let mutable pos = 0

                while pos < il.Length do
                    let b = il[pos]
                    pos <- pos + 1

                    let opCode =
                        if b = 0xfeuy then
                            let b2 = il[pos]
                            pos <- pos + 1
                            multiByteOpCodes[int b2]
                        else
                            singleByteOpCodes[int b]

                    if opCode = OpCodes.Call
                       || opCode = OpCodes.Callvirt
                       || opCode = OpCodes.Ldftn
                       || opCode = OpCodes.Ldvirtftn then
                        let metadataToken = BitConverter.ToInt32(il, pos)
                        let callee = methodBase.Module.ResolveMethod(metadataToken, typeArgs, methodArgs)

                        if not (isNull callee) then matches.Add(callee)

                    match opCode.OperandType with
                    | OperandType.InlineNone -> ()
                    | OperandType.ShortInlineBrTarget
                    | OperandType.ShortInlineI
                    | OperandType.ShortInlineVar -> pos <- pos + 1
                    | OperandType.InlineVar -> pos <- pos + 2
                    | OperandType.InlineI
                    | OperandType.ShortInlineR
                    | OperandType.InlineBrTarget
                    | OperandType.InlineField
                    | OperandType.InlineMethod
                    | OperandType.InlineSig
                    | OperandType.InlineString
                    | OperandType.InlineTok
                    | OperandType.InlineType -> pos <- pos + 4
                    | OperandType.InlineI8
                    | OperandType.InlineR -> pos <- pos + 8
                    | OperandType.InlineSwitch ->
                        let count = BitConverter.ToInt32(il, pos)
                        pos <- pos + 4 + (count * 4)
                    | other -> failwith $"Unsupported IL OperandType {other} in {methodBase.Name}"

                matches |> Seq.toList


    static let resultPayload (callee: MethodBase) =
        if callee.DeclaringType = servicesType
           && (callee.Name = "returnResult"
               || callee.Name = "result200Ok")
           && callee.IsGenericMethod then
            Some(callee.GetGenericArguments()[0])
        else
            None

    static let findResultPayloads methodBase =
        findCalledMethods methodBase
        |> List.choose resultPayload

    static let methodCalls (assembly: Assembly) =
        [
            for declaredType in assembly.GetTypes() do
                let isServicesType =
                    declaredType = servicesType
                    || (not (isNull declaredType.FullName)
                        && declaredType.FullName.StartsWith($"{servicesType.FullName}+", StringComparison.Ordinal))

                if not isServicesType then
                    let methods =
                        declaredType.GetMethods(bindingFlags)
                        |> Array.map (fun m -> m :> MethodBase)

                    let constructors =
                        declaredType.GetConstructors(bindingFlags)
                        |> Array.map (fun c -> c :> MethodBase)

                    for caller in Array.append methods constructors do
                        for callee in findCalledMethods caller do
                            yield caller, callee
        ]

    static let responseCalls assembly =
        methodCalls assembly
        |> List.choose (fun (caller, callee) ->
            resultPayload callee
            |> Option.map (fun payload -> caller, payload))

    static let rawHelpers =
        [
            serverAssembly
                .GetType("Grace.Server.Owner", true)
                .GetMethod("processRawQuery", bindingFlags),
            "Grace.Server.Owner.ListOrganizations"
            serverAssembly
                .GetType("Grace.Server.Organization", true)
                .GetMethod("processRawQuery", bindingFlags),
            "Grace.Server.Organization.ListRepositories"
        ]

    static let rawHelperRoute (callee: MethodBase) =
        match callee with
        | :? MethodInfo as methodInfo when methodInfo.IsGenericMethod ->
            rawHelpers
            |> List.tryPick (fun (definition, route) ->
                if methodInfo.GetGenericMethodDefinition() = definition then
                    Some route
                else
                    None)
        | _ -> None

    static let isAuditedRawHelperUse (caller: MethodBase) (callee: MethodBase) =
        match rawHelperRoute callee with
        | Some route ->
            normalizeOwnerName caller.DeclaringType caller = route
            && callee.GetGenericArguments()[1] = typeof<System.Collections.Generic.IReadOnlyDictionary<Guid, string>>
        | None -> false

    static let describeCall (methodBase: MethodBase, payloadType: Type) =
        $"{normalizeOwnerName methodBase.DeclaringType methodBase} -> {formatTypeName payloadType}"

    // Never invoked: their IL is a negative control for the same scanner/policy used on Grace.Server.
    static member private UnexpectedBareDto(context: Microsoft.AspNetCore.Http.HttpContext) =
        Grace.Server.Services.result200Ok (Unchecked.defaultof<Grace.Types.Owner.OwnerDto>) context

    static member private UnexpectedGeneric<'T>(payload: 'T, context: Microsoft.AspNetCore.Http.HttpContext) = Grace.Server.Services.result200Ok payload context

    static member private UnexpectedRawHelperReuse(context: Microsoft.AspNetCore.Http.HttpContext) =
        Grace.Server.Owner.processRawQuery
            context
            (Grace.Shared.Parameters.Owner.GetOwnerParameters())
            (fun _ -> Array.empty)
            1
            (fun _ _ _ -> System.Threading.Tasks.Task.FromResult(Unchecked.defaultof<System.Collections.Generic.IReadOnlyDictionary<Guid, string>>))

    [<Test>]
    member _.OnlyAuditedListRoutesUseRawMapHelpers() =
        let calls =
            methodCalls serverAssembly
            |> List.filter (fun (_, callee) -> rawHelperRoute callee |> Option.isSome)

        Assert.That(calls.Length, Is.EqualTo 2, "Only the two audited list routes may call the raw helpers.")

        let routes =
            calls
            |> List.map (fun (_, callee) -> rawHelperRoute callee |> Option.get)
            |> Set.ofList

        Assert.That(
            routes,
            Is.EqualTo(
                set [ "Grace.Server.Owner.ListOrganizations"
                      "Grace.Server.Organization.ListRepositories" ]
            )
        )

        for caller, callee in calls do
            Assert.That(isAuditedRawHelperUse caller callee, Is.True, normalizeOwnerName caller.DeclaringType caller)

        let unexpectedCaller = typeof<ServerContractUnitTests>.GetMethod ("UnexpectedRawHelperReuse", bindingFlags)

        let reusedHelper =
            findCalledMethods unexpectedCaller
            |> List.filter (rawHelperRoute >> Option.isSome)
            |> List.exactlyOne

        Assert.That(
            isAuditedRawHelperUse unexpectedCaller reusedHelper,
            Is.False,
            "A different caller must not reuse the raw-map exception, even with the same payload type."
        )

    [<Test>]
    member _.AuditedRawMapCallbacksAreRecognizedPrecisely() =
        let rawCallbacks =
            responseCalls serverAssembly
            |> List.filter (fun (methodBase, _) ->
                let owner = normalizeOwnerName methodBase.DeclaringType methodBase

                owner = "Grace.Server.Owner.processRawQuery"
                || owner = "Grace.Server.Organization.processRawQuery")

        Assert.That(rawCallbacks.Length, Is.EqualTo 2, "Expect exactly one raw response callback in each audited helper.")

        let owners =
            rawCallbacks
            |> List.map (fun (methodBase, _) -> normalizeOwnerName methodBase.DeclaringType methodBase)
            |> Set.ofList

        Assert.That(
            owners,
            Is.EqualTo(
                set [ "Grace.Server.Owner.processRawQuery"
                      "Grace.Server.Organization.processRawQuery" ]
            )
        )

        for methodBase, payloadType in rawCallbacks do
            Assert.That(isAuditedRawMapCall methodBase payloadType, Is.True, describeCall (methodBase, payloadType))
            Assert.That(isAuditedRawMapCall methodBase typeof<Grace.Types.Owner.OwnerDto>, Is.False)

    [<Test>]
    member _.UnexpectedBareDtoAndGenericCallSitesRemainRejected() =
        let typeOwnedCallback = typedefof<UnexpectedRawMapCallback<_>>.GetMethod ("Invoke", bindingFlags)

        let typeOwnedPayload =
            findResultPayloads typeOwnedCallback
            |> List.exactlyOne

        Assert.That(typeOwnedPayload.IsGenericParameter, Is.True)
        Assert.That(typeOwnedPayload.DeclaringMethod, Is.Null)
        Assert.That(typeOwnedPayload.DeclaringType, Is.EqualTo typeOwnedCallback.DeclaringType)

        let negativeControls =
            [
                typeof<ServerContractUnitTests>.GetMethod ("UnexpectedBareDto", bindingFlags)
                typeof<ServerContractUnitTests>.GetMethod ("UnexpectedGeneric", bindingFlags)
                typeOwnedCallback
            ]

        for methodBase in negativeControls do
            Assert.That(methodBase, Is.Not.Null)
            let methodName = $"{methodBase.DeclaringType.FullName}.{methodBase.Name}"
            let payloads = findResultPayloads methodBase
            Assert.That(payloads.Length, Is.EqualTo 1, $"Negative control {methodName} must contain a real response call.")

            Assert.That(
                payloads
                |> List.exists (isAllowedResponse methodBase),
                Is.False,
                methodName
            )

    /// Enforces envelope responses apart from individually audited raw-map callbacks and tracked legacy DTO handlers.
    [<Test>]
    member _.ServerResult200OkCallsWrapGraceReturnValue() =
        // Pre-existing bare-DTO handlers tracked in #1225; remove entries as those endpoints migrate to GraceReturnValue<_>.
        let expectedLegacyBareDtoAllowlist =
            set [ "Grace.Server.ApprovalPolicy.Create -> ApprovalPolicy"
                  "Grace.Server.ApprovalPolicy.Evaluate -> IReadOnlyList<ApprovalPolicy>"
                  "Grace.Server.ApprovalPolicy.List -> IReadOnlyList<ApprovalPolicy>"
                  "Grace.Server.ApprovalPolicy.Show -> ApprovalPolicy"
                  "Grace.Server.ApprovalPolicy.Update -> ApprovalPolicy"
                  "Grace.Server.ApprovalPolicy.setStatus -> ApprovalPolicy"
                  "Grace.Server.ApprovalRequest.History -> IReadOnlyList<ApprovalRequest>"
                  "Grace.Server.ApprovalRequest.List -> IReadOnlyList<ApprovalRequest>"
                  "Grace.Server.ApprovalRequest.SeedGenerated -> ApprovalRequest"
                  "Grace.Server.ApprovalRequest.Show -> ApprovalRequest"
                  "Grace.Server.ApprovalRequest.respond -> ApprovalRequest"
                  "Grace.Server.WebhookDelivery.List -> IReadOnlyList<WebhookDelivery>"
                  "Grace.Server.WebhookDelivery.Show -> WebhookDelivery"
                  "Grace.Server.WebhookRule.Create -> WebhookRule"
                  "Grace.Server.WebhookRule.List -> IReadOnlyList<WebhookRule>"
                  "Grace.Server.WebhookRule.Show -> WebhookRule"
                  "Grace.Server.WebhookRule.Test -> WebhookDelivery"
                  "Grace.Server.WebhookRule.Update -> WebhookRule"
                  "Grace.Server.WebhookRule.setStatus -> WebhookRule" ]

        let calls = responseCalls serverAssembly

        Assert.That(
            calls
            |> List.filter (snd >> isEnvelope)
            |> List.length,
            Is.GreaterThan 0,
            "Expected actual envelope response calls in Grace.Server."
        )

        let actual =
            calls
            |> List.filter (fun (methodBase, payloadType) -> not (isAllowedResponse methodBase payloadType))
            |> List.map describeCall
            |> Set.ofList

        let unexpected = Set.difference actual expectedLegacyBareDtoAllowlist
        let removed = Set.difference expectedLegacyBareDtoAllowlist actual
        let unexpectedText = String.Join(Environment.NewLine, unexpected)
        let removedText = String.Join(Environment.NewLine, removed)
        Assert.That(unexpected, Is.Empty, $"New Services.result200Ok calls must wrap responses in GraceReturnValue<_>:{Environment.NewLine}{unexpectedText}")
        Assert.That(removed, Is.Empty, $"expectedLegacyBareDtoAllowlist contains resolved handlers that must be removed:{Environment.NewLine}{removedText}")
