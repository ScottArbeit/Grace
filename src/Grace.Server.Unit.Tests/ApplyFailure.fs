namespace Grace.Server.Tests

open System
open System.IO
open System.Text.RegularExpressions

/// Classifies a failed Watch Apply using only the log interval observed for that request.
module internal ApplyFailure =
    /// Keep the exception text and any identifiers out of the assertion.
    let private category (line: string) =
        if line.StartsWith("System.TimeoutException:", StringComparison.Ordinal) then
            "timeout"
        elif line.StartsWith("System.InvalidOperationException:", StringComparison.Ordinal) then
            "invalid-operation"
        else
            "unknown reason=unrecognized"

    /// Match the activity after its 16-digit span ID. Nested scopes may quote other traces.
    let private isApplyError (trace: string) (line: string) =
        let marker = "An unhandled exception occurred in the ValidateIdsMiddleware middleware. [Scope: SpanId:"
        let index = line.IndexOf(marker, StringComparison.Ordinal)
        let traceStart = index + marker.Length + 16

        index >= 0
        && line.Contains(" [Error] ValidateIdsMiddleware.Server: ")
        && traceStart <= line.Length
        && line
            .AsSpan(traceStart)
            .StartsWith(trace.AsSpan(), StringComparison.Ordinal)

    /// One grain call Orleans gave up waiting for: the caller's and callee's ids, then the interface and method called.
    /// Exception text can imitate this, so a captured name is printed only if `grainCalls` has it.
    let private unansweredCall =
        Regex(
            @"\[(?:\S+ )?(?<caller>\S+)\]->\[(?:\S+ )?(?<callee>\S+)\] Grace\.Actors\.Interfaces\.I(?<grain>[A-Za-z]+)Actor(?:\[[^\]]*\])?\.(?<method>[A-Za-z]+)\(",
            RegexOptions.CultureInvariant
            ||| RegexOptions.NonBacktracking
        )

    /// A stack frame in Grace's own server or actor source.
    let private graceFrame =
        Regex(
            @"^   at .* in .*[\\/]Grace\.(?:Actors|Server)[\\/](?:[A-Za-z]+[\\/])*(?<file>[A-Za-z.]+\.fs):line (?<line>[0-9]{1,5})$",
            RegexOptions.CultureInvariant
            ||| RegexOptions.NonBacktracking
        )

    /// Every call that may be printed: the methods Grace's grain interfaces declare.
    let private grainCalls =
        lazy
            (typeof<Grace.Actors.Interfaces.IBranchActor>.Assembly.GetTypes ()
             |> Seq.filter (fun candidate ->
                 candidate.IsInterface
                 && candidate.DeclaringType = typeof<Grace.Actors.Interfaces.IBranchActor>
                     .DeclaringType
                 && candidate.Name.EndsWith("Actor", StringComparison.Ordinal))
             |> Seq.collect (fun grain ->
                 Seq.append [ grain ] (grain.GetInterfaces())
                 |> Seq.collect (fun declaring -> declaring.GetMethods())
                 |> Seq.map (fun method ->
                     grain.Name.Substring(1, grain.Name.Length - 6)
                     + "."
                     + method.Name))
             |> set)

    /// Every source file that may be printed: those Apply can pass through. Any other reads as `other`.
    let private sourceFiles =
        set [ "ApprovalRequest.Actor.fs"
              "AuthorizationMiddleware.Server.fs"
              "Branch.Actor.fs"
              "DirectoryVersion.Actor.fs"
              "PermissionEvaluator.Server.fs"
              "PromotionQueue.Actor.fs"
              "PromotionSet.Actor.fs"
              "PromotionSet.Server.fs"
              "Reference.Actor.fs"
              "Repository.Actor.fs"
              "Services.Actor.fs"
              "Services.Server.fs"
              "ValidateIds.Decisions.fs"
              "ValidateIds.Middleware.fs" ]

    /// Names a call without the grain ids that identify it.
    let private callName (call: Match) =
        let name =
            call.Groups["grain"].Value
            + "."
            + call.Groups["method"].Value

        if grainCalls.Value.Contains name then name else "other"

    /// Names a source line without its path. Line numbers resolve only against the commit that was tested.
    let private sourceName (frame: Match) =
        let file = frame.Groups["file"].Value

        if sourceFiles.Contains file then
            file + ":" + frame.Groups["line"].Value
        else
            "other"

    /// Locates a failure from the matched exception. `source` is its deepest Grace frame. For an unanswered grain call,
    /// `inner` is the call that grain was itself waiting on. It shows where the request stopped, not why. `not-logged`
    /// means only that Orleans had not logged such a call when the log was sampled: it can do so after the response.
    let private stage (exceptionLine: string) (source: string) (unanswered: ResizeArray<struct (string * string)>) =
        let call = unansweredCall.Match exceptionLine

        let waiting =
            if
                exceptionLine.StartsWith("System.TimeoutException:", StringComparison.Ordinal)
                && call.Success
            then
                let inner =
                    unanswered
                    |> Seq.filter (fun struct (caller, _) -> caller = call.Groups["callee"].Value)
                    |> Seq.map (fun struct (_, name) -> name)
                    |> Seq.distinct
                    |> Seq.toList

                let innerName =
                    match inner with
                    | [] -> "not-logged"
                    | [ name ] -> name
                    | _ -> "ambiguous"

                $" call={callName call} inner={innerName}"
            else
                String.Empty

        if source = String.Empty then waiting else $"{waiting} source={source}"

    /// Scan complete lines up to the sampled EOF. Carry split UTF-8 bytes and pending headers across reads.
    let private scanAsync (stream: FileStream) (traceId: Diagnostics.ActivityTraceId) size =
        task {
            let trace = $", TraceId:{traceId}, ParentId:"
            let utf8 = Text.UTF8Encoding(false, true)
            let buffer = Array.zeroCreate<byte> 65536
            let mutable remaining = size
            let mutable carried = 0
            let mutable pending = false
            let mutable matches = 0
            let mutable result = "unknown reason=no-match"
            let mutable exceptionLine = String.Empty
            let mutable inException = false
            let mutable source = String.Empty
            let unanswered = ResizeArray<struct (string * string)>()

            while remaining > 0
                  && carried < buffer.Length
                  && matches < 2 do
                let count = min remaining (buffer.Length - carried)
                do! stream.ReadExactlyAsync(buffer.AsMemory(carried, count))
                remaining <- remaining - count
                let length = carried + count
                let mutable first = 0
                let mutable newline = Array.IndexOf(buffer, 10uy, carried, count)

                while newline >= 0 do
                    let line = utf8.GetString(buffer, first, newline - first)

                    if pending then
                        result <- category line
                        exceptionLine <- line
                        inException <- true
                    elif inException then
                        // Every record starts with its timestamp, which ends the exception before it.
                        if line.Length > 0 && Char.IsAsciiDigit line[0] then
                            inException <- false
                        elif source = String.Empty then
                            let frame = graceFrame.Match(line.TrimEnd())

                            if frame.Success then source <- sourceName frame

                    if line.Contains(" [Warning] Orleans.Runtime.CallbackData: Response did not arrive on time ") then
                        let call = unansweredCall.Match line

                        if call.Success then
                            unanswered.Add(struct (call.Groups["caller"].Value, callName call))

                    pending <- isApplyError trace line

                    if pending then matches <- matches + 1
                    first <- newline + 1
                    newline <- Array.IndexOf(buffer, 10uy, first, length - first)

                carried <- length - first
                Array.Copy(buffer, first, buffer, 0, carried)

            if matches > 1 then return "unknown reason=ambiguous"
            elif carried = buffer.Length then return "unknown reason=oversized"
            elif carried <> 0 || pending then return "unknown reason=incomplete"
            else return result + stage exceptionLine source unanswered
        }

    /// Bound failure-only I/O to 16 MiB plus one boundary byte. A partial interval cannot establish uniqueness.
    let applyFailureCategoryAsync (stream: FileStream) (traceId: Diagnostics.ActivityTraceId) =
        task {
            try
                if isNull stream then
                    return "unknown reason=log-unavailable"
                else
                    let start = stream.Position
                    let size = stream.Length - start

                    if size < 0L then
                        return "unknown reason=truncated"
                    elif size = 0L then
                        return "unknown reason=no-bytes"
                    elif size > 16L * 1024L * 1024L then
                        return "unknown reason=oversized"
                    else
                        if start > 0L then stream.Position <- start - 1L

                        if start > 0L && stream.ReadByte() <> 10 then
                            return "unknown reason=incomplete"
                        else
                            return! scanAsync stream traceId (int size)
            with
            | _ ->
                // An unreadable log must not replace the failed HTTP assertion.
                return "unknown reason=unreadable"
        }
