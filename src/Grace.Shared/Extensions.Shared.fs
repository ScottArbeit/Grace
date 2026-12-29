namespace Grace.Shared

open System.Collections.Generic
open System.Runtime.CompilerServices

[<assembly: InternalsVisibleTo("Host")>]
do ()

/// Contains extensions helpers.
module Extensions =

    /// Represents dictionary.
    type Dictionary<'T, 'U> with
        /// Adds a range of key-value pairs to the dictionary.
        member this.AddRange(items: seq<KeyValuePair<'T, 'U>>) =
            items
            |> Seq.iter (fun kvp -> this.Add(kvp.Key, kvp.Value))
