namespace Grace.CLI.Tests

/// Groups program coverage for the CLI test project.
module Program =
    /// Run the switch writer in a disposable process so abrupt exit cannot stop NUnit.
    [<EntryPoint>]
    let main argv =
        match argv with
        | [| "interrupt-manifest" |] ->
            ManifestDownloadSdkTests.CheckManifestRetry true true
            1
        | [| "interrupt-switch"; repository; branch; previous; reference; before |] ->
            LocalStateDbTests.interruptSwitch
                (System.Guid.Parse repository)
                (System.Guid.Parse branch)
                (System.Guid.Parse previous)
                (System.Guid.Parse reference)
                (System.Boolean.Parse before)
            |> fun work -> work.GetAwaiter().GetResult()

            1
        | _ -> 0
