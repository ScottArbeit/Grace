namespace Grace.Actors

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO

/// Private single-host probe. Test, web host and local silo share the OS monotonic clock.
module DoctorProbe =
    let private names =
        [|
            "branches"
            "references"
            "visibility"
            "roots"
            "cacheLookup"
            "cacheWrite"
            "hash"
        |]

    let private active = ConcurrentDictionary<string, int64 array>()

    /// Use a fresh correlation only for the original SDK call.
    let newId () = $"doctor1387{Guid.NewGuid():N}"

    /// Only our generated correlations can name a scratch directory.
    let private directory (root: string) (id: string) =
        if
            id.Length = 42
            && id.StartsWith("doctor1387", StringComparison.Ordinal)
            && fst (Guid.TryParseExact(id.Substring(10), "N"))
        then
            Path.Combine(root, id)
        else
            invalidArg "id" "Unexpected probe correlation."

    /// Keep evidence collection failures out of both server and test outcomes.
    let private scope close =
        let mutable closed = false

        { new IDisposable with
            member _.Dispose() =
                if not closed then
                    closed <- true

                    try
                        close ()
                    with
                    | _ -> ()
        }

    let private idle = scope ignore

    /// Arm before starting the SDK clock and clean up only the owned files.
    let arm root id =
        try
            let path = directory root id
            Directory.CreateDirectory(path) |> ignore

            scope (fun () ->
                for name in [ "handler"; "response" ] do
                    File.Delete(Path.Combine(path, name))

                Directory.Delete(path))
        with
        | _ -> idle

    /// Write only numeric samples, once per boundary.
    let private save id name (values: int64 array) =
        try
            File.WriteAllLines(Path.Combine(directory (Path.GetTempPath()) id, name), Array.map string values)
        with
        | _ -> ()

    /// Record the HTTP completion callback separately from handler exit.
    let completed id = save id "response" [| Stopwatch.GetTimestamp() |]

    /// Register only the armed request. A missing callback is never inferred from a timeout.
    let beginRequest id =
        try
            let values = Array.zeroCreate<int64> (2 + 2 * names.Length)
            values[0] <- Stopwatch.GetTimestamp()

            if
                Directory.Exists(directory (Path.GetTempPath()) id)
                && active.TryAdd(id, values)
            then
                scope (fun () ->
                    let stop = Stopwatch.GetTimestamp()

                    if active.TryRemove(id) |> fst then
                        values[1] <- stop
                        save id "handler" values)
            else
                idle
        with
        | _ -> idle

    /// Include failed calls. Nested cache totals can overlap across child actors.
    let measure id index =
        match active.TryGetValue id with
        | false, _ -> idle
        | true, values ->
            let start = Stopwatch.GetTimestamp()
            let slot = 2 + index * 2

            scope (fun () ->
                let ticks = Stopwatch.GetTimestamp() - start

                System.Threading.Interlocked.Increment(&values[slot])
                |> ignore

                System.Threading.Interlocked.Add(&values[slot + 1], ticks)
                |> ignore)

    /// Compare to the observed SDK return. Never echo log text or file contents.
    let report root id start finish =
        let us ticks = int64 (float ticks * 1e6 / float Stopwatch.Frequency)

        let handler =
            try
                let values =
                    File.ReadAllLines(Path.Combine(directory root id, "handler"))
                    |> Array.map Int64.Parse

                let stages =
                    names
                    |> Array.mapi (fun i name -> $"{name}={values[2 + i * 2]}/{us values[3 + i * 2]}")
                    |> String.concat " "

                $"handlerStartUs={us (values[0] - start)} handlerDeltaUs={us (values[1] - finish)} count/us {stages}"
            with
            | _ -> "handler=unknown"

        let response =
            try
                let stop =
                    File.ReadAllText(Path.Combine(directory root id, "response"))
                    |> Int64.Parse

                $"responseDeltaUs={us (stop - finish)}"
            with
            | _ -> "response=unknown"

        $"{handler} {response}"
