namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open NUnit.Framework
open System
open System.Diagnostics
open System.IO
open System.Net
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Threading

/// Cleans up a test's own temporary directory without hiding a failure from the test's body. Its messages name exception
/// types only, never paths or captured output.
module internal OwnedTestDirectory =

    /// Deletes the directory, or describes why it couldn't. A directory that's already gone needs no cleanup.
    let tryDelete (path: string) =
        try
            Directory.Delete(path, true)
            None
        with
        | :? DirectoryNotFoundException -> None
        | :? IOException as ex -> Some $"The test's temporary directory could not be deleted ({ex.GetType().Name})."
        | :? UnauthorizedAccessException as ex -> Some $"The test's temporary directory could not be deleted ({ex.GetType().Name})."

    /// Rethrows the body's failure, if any, so it stays primary, and writes any cleanup problem to the test's error output
    /// beside it. When the body passed, a cleanup problem fails the test.
    let finish (bodyFailure: ExceptionDispatchInfo option) (cleanupProblem: string option) =
        match bodyFailure, cleanupProblem with
        | Some failure, problem ->
            problem
            |> Option.iter (fun problem -> TestContext.Error.WriteLine(problem))

            failure.Throw()
        | None, Some problem -> Assert.Fail(problem)
        | None, None -> ()

/// One owner holding an organization named `sandbox` that holds a repository named `hello`.
type internal NamedScope = { OwnerId: string; OwnerName: string; OrganizationId: string; RepositoryId: string }

/// Shows that organization and repository names resolve to the named owner's own records after the server has already
/// resolved the same names for another owner (#1176). Each test creates two owners of the test user's own, each holding
/// `sandbox/hello`, resolves the first owner's names, then resolves the second owner's names.
[<Parallelizable(ParallelScope.Self)>]
type NameResolutionAspireTests() =

    let organizationName = "sandbox"
    let repositoryName = "hello"

    /// Sends a JSON POST that must succeed, and returns its body.
    let requireOkAsync (path: string) (parameters: obj) =
        task {
            use! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.OK, $"{path}: {body}")
            return body
        }

    /// Creates an owner with a unique name, holding `sandbox/hello`.
    let createNamedScopeAsync () =
        task {
            let ownerParameters = Parameters.Owner.CreateOwnerParameters()
            ownerParameters.OwnerId <- $"{Guid.NewGuid()}"
            ownerParameters.OwnerName <- $"NameScope{Guid.NewGuid():N}"
            ownerParameters.CorrelationId <- generateCorrelationId ()
            let! _ = requireOkAsync "/owner/create" ownerParameters

            let organizationParameters = Parameters.Organization.CreateOrganizationParameters()
            organizationParameters.OwnerId <- ownerParameters.OwnerId
            organizationParameters.OrganizationId <- $"{Guid.NewGuid()}"
            organizationParameters.OrganizationName <- organizationName
            organizationParameters.CorrelationId <- generateCorrelationId ()
            let! _ = requireOkAsync "/organization/create" organizationParameters

            let repositoryParameters = Parameters.Repository.CreateRepositoryParameters()
            repositoryParameters.OwnerId <- ownerParameters.OwnerId
            repositoryParameters.OrganizationId <- organizationParameters.OrganizationId
            repositoryParameters.RepositoryId <- $"{Guid.NewGuid()}"
            repositoryParameters.RepositoryName <- repositoryName
            repositoryParameters.CorrelationId <- generateCorrelationId ()
            let! _ = requireOkAsync "/repository/create" repositoryParameters

            return
                ({
                     OwnerId = ownerParameters.OwnerId
                     OwnerName = ownerParameters.OwnerName
                     OrganizationId = organizationParameters.OrganizationId
                     RepositoryId = repositoryParameters.RepositoryId
                 }: NamedScope)
        }

    /// Reads a string property of the answer's ReturnValue.
    let returnValueProperty (body: string) (name: string) =
        use document = JsonDocument.Parse body

        document
            .RootElement
            .GetProperty("ReturnValue")
            .GetProperty(name)
            .GetString()

    /// Writes one line naming the checks a test passed. Each test calls it as its last statement, so it is written only
    /// when every assertion before it held; Validate's console otherwise lists only failed and skipped tests. Like
    /// AspireTestHost's logProgress, it also writes to standard error, which the default console logger shows for a
    /// passing test. Callers pass only fixed text, never names, identifiers or process output.
    let writeReceipt (testCase: string) (checks: string) =
        let receipt = $"Grace.Server.Tests progress: #1176 receipt {testCase}: {checks}"
        TestContext.Progress.WriteLine(receipt)
        TestContext.Progress.Flush()
        Console.Error.WriteLine(receipt)
        Console.Error.Flush()

    /// Calls `POST /repository/get` with owner, organization and repository names, and checks that it answers with this
    /// scope's own repository.
    let assertRepositoryByNamesAsync (scope: NamedScope) =
        task {
            let parameters = Parameters.Repository.GetRepositoryParameters()
            parameters.OwnerName <- scope.OwnerName
            parameters.OrganizationName <- organizationName
            parameters.RepositoryName <- repositoryName
            parameters.CorrelationId <- generateCorrelationId ()
            let! body = requireOkAsync "/repository/get" parameters

            Assert.That(returnValueProperty body "RepositoryId", Is.EqualTo(scope.RepositoryId).IgnoreCase, body)
            Assert.That(returnValueProperty body "OrganizationId", Is.EqualTo(scope.OrganizationId).IgnoreCase, body)
            Assert.That(returnValueProperty body "OwnerId", Is.EqualTo(scope.OwnerId).IgnoreCase, body)
        }

    [<Test>]
    member _.``grace connect by name connects to the named owner's repository after another owner's names resolved``() =
        task {
            // Windows resolves the user profile through its known-folder API rather than HOME or USERPROFILE, so the
            // child CLI's user configuration and history can't be kept inside the test's directory there.
            if OperatingSystem.IsWindows() then
                Assert.Ignore("The child CLI's user profile can't be isolated on Windows.")

            let! first = createNamedScopeAsync ()
            let! second = createNamedScopeAsync ()

            do! assertRepositoryByNamesAsync first

            let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()

            // The CLI runs as a child process, as in Repository.FreshRepositoryGraceConnectLeavesEmptyWorkingCopy, so it
            // can't change this test process's console or configuration. The token reaches only the child's environment.
            let testRoot = Path.Combine(Path.GetTempPath(), $"grace-1176-connect-{Guid.NewGuid():N}")
            let workingCopy = Path.Combine(testRoot, "work")
            let home = Path.Combine(testRoot, "home")
            let mutable cliProcess: Process = null
            let mutable bodyFailure: ExceptionDispatchInfo option = None

            try
                Directory.CreateDirectory(home) |> ignore

                // Seed the child's configuration in its own working copy, as withExplicitSdkConfigurationForServerAsync
                // does, so the CLI finds it there instead of searching parent directories for another one.
                let configurationDirectory = Path.Combine(workingCopy, Constants.GraceConfigDirectory)

                Directory.CreateDirectory(configurationDirectory)
                |> ignore

                let configuration = GraceConfiguration()
                configuration.ServerUri <- graceServerBaseAddress
                saveConfigFile (Path.Combine(configurationDirectory, Constants.GraceConfigFileName)) configuration

                let cliAssembly =
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))

                let startInfo = ProcessStartInfo("dotnet")
                startInfo.WorkingDirectory <- workingCopy
                startInfo.RedirectStandardOutput <- true
                startInfo.RedirectStandardError <- true
                startInfo.UseShellExecute <- false

                startInfo.Environment[
                    Constants.EnvironmentVariables.GraceToken
                ] <- token

                startInfo.Environment[
                    Constants.EnvironmentVariables.GraceServerUri
                ] <- graceServerBaseAddress

                // The CLI keeps its user configuration and command history under the user profile's .grace directory
                // (UserConfiguration.getUserGraceDirectory). On Linux and macOS, .NET resolves the profile from HOME, so
                // this gives the child a profile of its own inside the test's directory. USERPROFILE is set too, as in
                // Doctor.CLI.Tests' withIsolatedHome.
                startInfo.Environment[ "HOME" ] <- home
                startInfo.Environment[ "USERPROFILE" ] <- home

                for argument in
                    [
                        cliAssembly
                        "--output"
                        "Json"
                        "connect"
                        $"{second.OwnerName}/{organizationName}/{repositoryName}"
                        "--retrieve-default-branch"
                        "false"
                        "--server-address"
                        graceServerBaseAddress
                    ] do
                    startInfo.ArgumentList.Add(argument)

                let child = new Process(StartInfo = startInfo)

                if child.Start() then
                    cliProcess <- child
                else
                    child.Dispose()
                    Assert.Fail("grace connect did not start.")

                // One deadline covers the exit and both stream reads.
                use deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2.0))

                let! output =
                    task {
                        try
                            let standardOutput = cliProcess.StandardOutput.ReadToEndAsync(deadline.Token)
                            let standardError = cliProcess.StandardError.ReadToEndAsync(deadline.Token)
                            do! cliProcess.WaitForExitAsync(deadline.Token)
                            let! output = standardOutput
                            let! _ = standardError
                            return output
                        with
                        | :? OperationCanceledException ->
                            Assert.Fail("grace connect did not finish within two minutes.")
                            return String.Empty
                    }

                Assert.That(cliProcess.ExitCode, Is.Zero, "grace connect exited unsuccessfully.")
                Assert.That(returnValueProperty output "OwnerId", Is.EqualTo(second.OwnerId).IgnoreCase, "grace connect reported another OwnerId.")

                Assert.That(
                    returnValueProperty output "OrganizationId",
                    Is.EqualTo(second.OrganizationId).IgnoreCase,
                    "grace connect reported another OrganizationId."
                )

                Assert.That(
                    returnValueProperty output "RepositoryId",
                    Is.EqualTo(second.RepositoryId).IgnoreCase,
                    "grace connect reported another RepositoryId."
                )
            with
            | ex -> bodyFailure <- Some(ExceptionDispatchInfo.Capture ex)

            // Stop the child if it's still running, and delete the test's directory only once the child has exited.
            let childExited =
                if isNull cliProcess then
                    true
                else
                    if not cliProcess.HasExited then
                        try
                            cliProcess.Kill(entireProcessTree = true)
                        with
                        | :? InvalidOperationException -> () // It exited between the check and the kill.

                        cliProcess.WaitForExit(TimeSpan.FromSeconds(30.0))
                        |> ignore

                    cliProcess.HasExited

            let cleanupProblem =
                if childExited then
                    if not (isNull cliProcess) then cliProcess.Dispose()
                    OwnedTestDirectory.tryDelete testRoot
                else
                    Some "grace connect did not exit after it was stopped, so its temporary directory was left in place."

            OwnedTestDirectory.finish bodyFailure cleanupProblem

            writeReceipt
                "grace connect by name"
                "first owner's names resolved over HTTP; connect to second owner exited 0 with the second owner's OwnerId, OrganizationId and RepositoryId; temporary directory removed"
        }

    [<Test>]
    member _.``POST repository get by names answers with the named owner's repository after another owner's names resolved``() =
        task {
            let! first = createNamedScopeAsync ()
            let! second = createNamedScopeAsync ()

            do! assertRepositoryByNamesAsync first
            do! assertRepositoryByNamesAsync second

            writeReceipt
                "POST repository get by names"
                "first owner answered with its own IDs, then second owner answered 200 with the second owner's OwnerId, OrganizationId and RepositoryId"
        }

namespace Grace.Server.TestDiagnostics

open Grace.Server.Tests
open NUnit.Framework
open System
open System.IO
open System.Runtime.ExceptionServices

/// Checks the connect test's cleanup handling offline. These tests sit outside the Grace.Server.Tests namespace, so the
/// hosted suite's setup doesn't run for them. Each uses only a temporary directory it creates.
type OwnedTestDirectoryTests() =

    [<Test>]
    member _.``a directory that can't be deleted is reported by exception type``() =
        if
            not (OperatingSystem.IsWindows())
            && Environment.UserName = "root"
        then
            Assert.Ignore("The root user can delete inside a read-only directory.")

        let testRoot = Path.Combine(Path.GetTempPath(), $"grace-1176-cleanup-{Guid.NewGuid():N}")
        let locked = Path.Combine(testRoot, "locked")

        // Releases the held file or restores the directory's permission. It's cleared before it's released, so it's
        // released at most once, even if the release throws.
        let mutable held: IDisposable = null

        try
            Directory.CreateDirectory(locked) |> ignore
            let heldFile = Path.Combine(locked, "held.txt")
            File.WriteAllText(heldFile, "synthetic")

            // Windows can't delete a file that's held open; Linux and macOS can't delete inside a read-only directory.
            // The restore is in place before the permission changes, so a partial setup is still undone.
            if OperatingSystem.IsWindows() then
                held <- new FileStream(heldFile, FileMode.Open, FileAccess.Read, FileShare.None)
            else
                held <-
                    { new IDisposable with
                        member _.Dispose() =
                            File.SetUnixFileMode(
                                locked,
                                UnixFileMode.UserRead
                                ||| UnixFileMode.UserWrite
                                ||| UnixFileMode.UserExecute
                            )
                    }

                File.SetUnixFileMode(locked, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

            let problem =
                try
                    OwnedTestDirectory.tryDelete locked
                finally
                    let toRelease = held
                    held <- null
                    toRelease.Dispose()

            Assert.That(problem.IsSome, Is.True, "A failed deletion was not reported.")
            Assert.That(problem.Value, Does.Contain("Exception"))
            Assert.That(problem.Value, Does.Not.Contain(testRoot))
            Assert.That(OwnedTestDirectory.tryDelete testRoot, Is.EqualTo(None), "A deletion that succeeded was reported.")
        finally
            // The deletion runs even if this release throws.
            try
                if not (isNull held) && Directory.Exists(locked) then
                    let toRelease = held
                    held <- null
                    toRelease.Dispose()
            finally
                if Directory.Exists(testRoot) then Directory.Delete(testRoot, true)

    [<Test>]
    member _.``a cleanup problem fails a test whose body passed``() =
        Assert.Throws<AssertionException>(fun () -> OwnedTestDirectory.finish None (Some "synthetic cleanup problem"))
        |> ignore

    [<Test>]
    member _.``a cleanup problem doesn't hide the body's failure``() =
        let bodyFailure = ExceptionDispatchInfo.Capture(InvalidOperationException("synthetic body failure"))

        let thrown = Assert.Throws<InvalidOperationException>(fun () -> OwnedTestDirectory.finish (Some bodyFailure) (Some "synthetic cleanup problem"))

        Assert.That(thrown.Message, Is.EqualTo("synthetic body failure"))
