namespace Grace.Server.TestDiagnostics

open Grace.Shared
open Grace.Shared.Client
open NUnit.Framework
open System
open System.IO

/// Verifies that the hosted suite keeps out of the real per-user .grace directory. This sits outside the
/// Grace.Server.Tests namespace, so the hosted suite's setup doesn't run for it.
[<NonParallelizable>]
module UserDirectoryIsolationDiagnosticsTests =

    /// Verifies the CLI's user files and Aspire's run state both leave the real directory. It compares paths only, so it
    /// never opens the real directory.
    [<Test>]
    let ``CLI files and Aspire state stay out of the real user directory`` () =
        let realDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Constants.GraceConfigDirectory)

        Assert.Multiple(
            Action (fun () ->
                Assert.That(UserConfiguration.getUserGraceDirectory (), Is.Not.EqualTo(realDirectory).IgnoreCase)

                for path in
                    [
                        Program.LocalStateRoot
                        Program.GetTestRunStateRoot "synthetic"
                        Program.GetTestRunLogDirectory "synthetic"
                    ] do
                    Assert.That(
                        path,
                        Does
                            .Not
                            .StartWith(
                                realDirectory + string Path.DirectorySeparatorChar
                            )
                            .IgnoreCase
                    ))
        )
