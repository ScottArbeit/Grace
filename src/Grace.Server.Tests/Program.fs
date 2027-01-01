namespace Grace.Server.Tests

open System

/// Dispatch only explicitly requested disposable recovery workers outside NUnit.
module Program =
    /// Redirect the test profile before loading any working-copy configuration.
    [<EntryPoint>]
    let main argv =
        match argv with
        | [| "retry-worker"; stage; request; branch; promotion |] when Environment.GetEnvironmentVariable("GRACE_1675_EXIT") = "1" ->
            try
                Grace.CLI.Tests.TestUserDirectory.redirectChild ()

                HostedRetry.worker stage (Guid.Parse request) (Guid.Parse branch) (Guid.Parse promotion)
                |> fun work -> work.GetAwaiter().GetResult()

                1
            with _ ->
                2
        | _ -> 0
