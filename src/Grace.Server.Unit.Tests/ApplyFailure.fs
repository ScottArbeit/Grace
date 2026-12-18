namespace Grace.Server.Tests

open System
open System.IO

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
                    if pending then result <- category line

                    pending <- isApplyError trace line

                    if pending then matches <- matches + 1
                    first <- newline + 1
                    newline <- Array.IndexOf(buffer, 10uy, first, length - first)

                carried <- length - first
                Array.Copy(buffer, first, buffer, 0, carried)

            if matches > 1 then return "unknown reason=ambiguous"
            elif carried = buffer.Length then return "unknown reason=oversized"
            elif carried <> 0 || pending then return "unknown reason=incomplete"
            else return result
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
