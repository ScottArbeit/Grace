namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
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
            let! first = createNamedScopeAsync ()
            let! second = createNamedScopeAsync ()

            do! assertRepositoryByNamesAsync first

            let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()

            // The CLI runs as a child process, as in Repository.FreshRepositoryGraceConnectLeavesEmptyWorkingCopy, so it
            // can't change this test process's console or configuration. The token reaches only the child's environment.
            let workingCopy = Path.Combine(Path.GetTempPath(), $"grace-1176-connect-{Guid.NewGuid():N}")

            try
                Directory.CreateDirectory(workingCopy) |> ignore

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

                use cliProcess = new Process(StartInfo = startInfo)
                Assert.That(cliProcess.Start(), Is.True)
                let standardOutput = cliProcess.StandardOutput.ReadToEndAsync()
                let standardError = cliProcess.StandardError.ReadToEndAsync()
                use timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2.0))

                try
                    do! cliProcess.WaitForExitAsync(timeout.Token)
                with
                | :? OperationCanceledException ->
                    cliProcess.Kill(entireProcessTree = true)
                    Assert.Fail("grace connect did not exit within two minutes.")

                let! output = standardOutput
                let! _ = standardError

                Assert.That(cliProcess.ExitCode, Is.Zero, output)
                Assert.That(returnValueProperty output "OwnerId", Is.EqualTo(second.OwnerId).IgnoreCase, output)
                Assert.That(returnValueProperty output "OrganizationId", Is.EqualTo(second.OrganizationId).IgnoreCase, output)
                Assert.That(returnValueProperty output "RepositoryId", Is.EqualTo(second.RepositoryId).IgnoreCase, output)
            finally
                try
                    Directory.Delete(workingCopy, true)
                with
                | _ -> ()
        }

    [<Test>]
    member _.``POST repository get by names answers with the named owner's repository after another owner's names resolved``() =
        task {
            let! first = createNamedScopeAsync ()
            let! second = createNamedScopeAsync ()

            do! assertRepositoryByNamesAsync first
            do! assertRepositoryByNamesAsync second
        }
