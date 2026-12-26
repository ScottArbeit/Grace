namespace Grace.CLI.Tests

open System
open System.IO

/// Cleans up a test run's throwaway profile and records what happened, so that scripts/dotnet-test.ps1 can compare the record
/// with the disk. It uses only .NET, so scripts/tests/dotnet-test.Tests.ps1 can run it on a made-up profile without Grace.
module internal ProfileCleanup =

    /// Holds the ID that scripts/dotnet-test.ps1 gave this run's records. It isn't set when an IDE runs the tests.
    [<Literal>]
    let IdVariableName = "GRACE_TEST_CLEANUP_ID"

    /// Adds one line to a profile's record. UserDirectoryIsolation.targets creates the record next to the profile, and this never
    /// creates one. A record that can't be written doesn't fail the tests, because the launcher reports what is missing from it.
    let record (profile: string) (line: string) =
        match Guid.TryParseExact(Environment.GetEnvironmentVariable IdVariableName, "N") with
        | true, id ->
            let file = Path.Combine(Path.GetDirectoryName profile, $"grace-tests-cleanup-{id:N}", Path.GetFileName profile)

            try
                if File.Exists file then
                    File.AppendAllText(file, line.ReplaceLineEndings " " + Environment.NewLine)
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()
        | _ -> ()

    /// Removes a profile unless it may still be needed, and records the outcome. Returns a message when the profile stays.
    /// After a failed test, a process the test started could still be using the profile, or it could hold logs. Aspire's state for
    /// a run it couldn't clean up may be needed to remove containers.
    let finish (remove: string -> unit) (failedTests: int) (aspireRuns: string) (profile: string) =
        let neededFor =
            if failedTests > 0 then
                Some $"failed tests: {failedTests}"
            elif Directory.Exists aspireRuns
                 && Directory.EnumerateFileSystemEntries aspireRuns
                    |> Seq.isEmpty
                    |> not then
                Some "Aspire left state for a run it didn't clean up"
            else
                None

        match neededFor with
        | Some reason ->
            record profile $"kept {reason}"
            Some $"Kept this test run's user directory: {profile}"
        | None ->
            try
                remove profile
                record profile "removed"
                None
            with
            | :? IOException
            | :? UnauthorizedAccessException as problem ->
                record profile $"failed {problem.Message}"
                Some $"Couldn't remove all of this test run's user directory, {profile}: {problem.Message}"
