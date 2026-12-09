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
open System.Text.Json
open System.Threading

/// One owner holding an organization named `sandbox` that holds a repository named `hello`.
type internal NamedScope = { OwnerId: string; OwnerName: string; OrganizationId: string; RepositoryId: string }

/// Shows that organization and repository names resolve to the named owner's own records after the server has already
/// resolved the same names for another owner (#1176). Each test creates two owners of the test user's own, each holding
/// `sandbox/hello`, resolves the first owner's names, then resolves the second owner's names.
[<NonParallelizable>]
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
            finally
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

                if childExited then
                    if not (isNull cliProcess) then cliProcess.Dispose()

                    try
                        Directory.Delete(testRoot, true)
                    with
                    | _ -> ()
                else
                    Assert.Fail("grace connect did not exit after it was stopped, so its temporary directory was left in place.")
        }

    [<Test>]
    member _.``POST repository get by names answers with the named owner's repository after another owner's names resolved``() =
        task {
            let! first = createNamedScopeAsync ()
            let! second = createNamedScopeAsync ()

            do! assertRepositoryByNamesAsync first
            do! assertRepositoryByNamesAsync second
        }
