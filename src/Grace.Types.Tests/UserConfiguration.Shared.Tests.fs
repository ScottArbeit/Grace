namespace Grace.Types.Tests

open Grace.Shared
open Grace.Shared.Client.UserConfiguration
open NUnit.Framework
open System
open System.IO
open System.Text.Json

/// Verifies what the user configuration file keeps when it is saved. These tests use only their own temporary files.
[<Parallelizable(ParallelScope.All)>]
type UserConfigurationSharedTests() =

    /// Verifies that limits of 0, which mean no limit, survive the two saves made by grace history on and grace history off.
    [<Test>]
    member _.ZeroHistoryLimitsSurviveTurningHistoryOnAndOff() =
        let directory = Path.Combine(Path.GetTempPath(), $"grace-user-configuration-{Guid.NewGuid():N}")
        Directory.CreateDirectory(directory) |> ignore

        try
            let path = Path.Combine(directory, "userconfig.json")
            File.WriteAllText(path, """{ "History": { "RetentionDays": 0, "MaxEntries": 0, "MaxFileBytes": 0 } }""")

            /// Reads the file with the same options loadUserConfiguration uses.
            let read () = JsonSerializer.Deserialize<UserConfiguration>(File.ReadAllText(path), Constants.JsonSerializerOptions)

            for enabled in [ true; false ] do
                let configuration = read ()
                configuration.History.Enabled <- enabled
                writeUserConfigurationFile path configuration

                let saved = (read ()).History

                Assert.That(
                    (saved.Enabled, saved.RetentionDays, saved.MaxEntries, saved.MaxFileBytes),
                    Is.EqualTo((enabled, 0, 0, 0L)),
                    $"Enabled, RetentionDays, MaxEntries and MaxFileBytes after saving with history enabled = {enabled}."
                )
        finally
            Directory.Delete(directory, true)
