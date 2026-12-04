namespace Grace.Server.Tests

open Grace.Types.Common
open NUnit.Framework
open System
open System.Reflection
open System.Reflection.Emit
open System.Text.RegularExpressions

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

    /// Enforces that Services.result200Ok<'T> and returnResult<'T> callers wrap responses in GraceReturnValue<_> or GraceError, matching Grace.SDK.Common.postServer and OpenAPI contracts.
    [<Test>]
    member _.ServerResult200OkCallsWrapGraceReturnValue() =
        let serverAssembly = Assembly.Load("Grace.Server")
        let servicesType = serverAssembly.GetType("Grace.Server.Services", true)
        let graceErrorType = typeof<GraceError>
        let result200OkDefinition = typeof<GraceReturnValue<_>>.GetGenericTypeDefinition ()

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

        let bindingFlags =
            BindingFlags.Public
            ||| BindingFlags.NonPublic
            ||| BindingFlags.Instance
            ||| BindingFlags.Static
            ||| BindingFlags.DeclaredOnly

        let mutable envelopeCallCount = 0

        let findBareResult200OkCalls (methodBase: MethodBase) =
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

                    let matches = ResizeArray<string>()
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

                            if not (isNull callee)
                               && callee.DeclaringType = servicesType
                               && (callee.Name = "returnResult"
                                   || callee.Name = "result200Ok")
                               && callee.IsGenericMethod then
                                let payloadType = callee.GetGenericArguments()[0]

                                let isEnvelope =
                                    payloadType = graceErrorType
                                    || (payloadType.IsGenericType
                                        && payloadType.GetGenericTypeDefinition() = result200OkDefinition)

                                if isEnvelope then
                                    envelopeCallCount <- envelopeCallCount + 1
                                else
                                    let owner = normalizeOwnerName methodBase.DeclaringType methodBase
                                    let payloadName = formatTypeName payloadType
                                    matches.Add($"{owner} -> {payloadName}")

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

        let isServicesType (declaredType: Type) =
            declaredType = servicesType
            || (not (isNull declaredType.FullName)
                && declaredType.FullName.StartsWith($"{servicesType.FullName}+", StringComparison.Ordinal))

        let actual =
            [
                for declaredType in serverAssembly.GetTypes() do
                    if not (isServicesType declaredType) then
                        let methods =
                            declaredType.GetMethods(bindingFlags)
                            |> Array.map (fun m -> m :> MethodBase)

                        let constructors =
                            declaredType.GetConstructors(bindingFlags)
                            |> Array.map (fun c -> c :> MethodBase)

                        for methodBase in Array.append methods constructors do
                            yield! findBareResult200OkCalls methodBase
            ]
            |> Set.ofList

        Assert.That(
            envelopeCallCount,
            Is.GreaterThan(0),
            "Expected Grace.Server to invoke Services.returnResult/result200Ok with GraceReturnValue<_> or GraceError."
        )

        let unexpected = Set.difference actual expectedLegacyBareDtoAllowlist
        let removed = Set.difference expectedLegacyBareDtoAllowlist actual
        let unexpectedText = String.Join(Environment.NewLine, unexpected)
        let removedText = String.Join(Environment.NewLine, removed)

        Assert.That(unexpected, Is.Empty, $"New Services.result200Ok calls must wrap responses in GraceReturnValue<_>:{Environment.NewLine}{unexpectedText}")

        Assert.That(removed, Is.Empty, $"expectedLegacyBareDtoAllowlist contains resolved handlers that must be removed:{Environment.NewLine}{removedText}")
