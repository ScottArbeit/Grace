namespace Grace.Server.Tests

/// Entry point for the process used by the LocalDB lifetime test.
module Program =

    /// Run the AppHost's LocalDB provider in a process the lifetime test can terminate without killing NUnit.
    [<EntryPoint>]
    let main args =
        match args with
        | [| "--localdb-lifetime" |] when LocalOperationsDatabase.UseLocalDb ->
            use database = new LocalOperationsDatabase()

            let pending = database.GetValueAsync()
            let connection = pending.GetAwaiter().GetResult()

            System.Console.WriteLine connection
            if System.Console.ReadLine() = "fail" then 1 else 0
        | _ -> 0
