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
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// One owner holding an organization named `sandbox` that holds a repository named `hello`.
type internal NamedScope = { OwnerId: string; OwnerName: string; OrganizationId: string; RepositoryId: string }

/// Proves that organization and repository names resolve within the owner the caller names, even after the server has
/// resolved (and cached) the same names under another owner (#1176). Each test creates two fresh owners that both hold
/// `sandbox/hello`, resolves the first owner's names, then resolves the second owner's.
[<NonParallelizable>]
type NameResolutionAspireTests() =

    let organizationName = "sandbox"
    let repositoryName = "hello"

    /// Sends a JSON POST and returns the status and body.
    let postAsync (path: string) (parameters: obj) =
        task {
            use! response = Client.PostAsync(path, createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            return response.StatusCode, body
        }

    /// Sends a JSON POST that must succeed.
    let requireOkAsync (path: string) (parameters: obj) =
        task {
            let! status, body = postAsync path parameters
            Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{path}: {body}")
            return body
        }

    /// Creates an owner with a fresh name, holding `sandbox/hello`.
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

    /// Calls `POST /organization/get` by owner and organization names, and checks it answers with this scope's
    /// organization.
    let assertOrganizationByNamesAsync (scope: NamedScope) =
        task {
            let parameters = Parameters.Organization.GetOrganizationParameters()
            parameters.OwnerName <- scope.OwnerName
            parameters.OrganizationName <- organizationName
            parameters.CorrelationId <- generateCorrelationId ()
            let! body = requireOkAsync "/organization/get" parameters

            Assert.That(returnValueProperty body "OrganizationId", Is.EqualTo(scope.OrganizationId).IgnoreCase, body)
            Assert.That(returnValueProperty body "OwnerId", Is.EqualTo(scope.OwnerId).IgnoreCase, body)
        }

    /// Calls `POST /repository/get` by owner, organization and repository names, and checks it answers with this
    /// scope's repository.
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

    /// Creates a personal access token for the test user, for the CLI process.
    let createTokenAsync () =
        task {
            let parameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            parameters.TokenName <- $"name-scope-{Guid.NewGuid():N}"
            parameters.CorrelationId <- generateCorrelationId ()
            let! body = requireOkAsync "/authenticate/token/create" parameters
            return returnValueProperty body "Token"
        }

    /// Runs `grace connect <shortcut>` as a CLI process in a new empty directory, and returns the configuration it wrote.
    let connectAsync (token: string) (shortcut: string) =
        task {
            let workingDirectory = Path.Combine(Path.GetTempPath(), $"grace-name-scope-{Guid.NewGuid():N}")

            Directory.CreateDirectory(workingDirectory)
            |> ignore

            try
                let cliAssembly =
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))

                let startInfo = ProcessStartInfo("dotnet")
                startInfo.WorkingDirectory <- workingDirectory
                startInfo.RedirectStandardOutput <- true
                startInfo.RedirectStandardError <- true
                startInfo.UseShellExecute <- false
                startInfo.CreateNoWindow <- true

                startInfo.Environment[
                    Constants.EnvironmentVariables.GraceToken
                ] <- token

                startInfo.Environment[
                    Constants.EnvironmentVariables.GraceServerUri
                ] <- graceServerBaseAddress

                for argument in
                    [
                        cliAssembly
                        "connect"
                        shortcut
                        "--server-address"
                        graceServerBaseAddress
                    ] do
                    startInfo.ArgumentList.Add(argument)

                use cliProcess = new Process(StartInfo = startInfo)

                if not (cliProcess.Start()) then invalidOp "Grace CLI process did not start."

                let standardOutput = cliProcess.StandardOutput.ReadToEndAsync()
                let standardError = cliProcess.StandardError.ReadToEndAsync()
                use timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2.0))

                try
                    do! cliProcess.WaitForExitAsync(timeout.Token)
                with
                | :? OperationCanceledException ->
                    cliProcess.Kill(entireProcessTree = true)
                    invalidOp $"grace connect {shortcut} timed out."

                let! output = standardOutput
                let! error = standardError
                Assert.That(cliProcess.ExitCode, Is.Zero, $"grace connect {shortcut}:{Environment.NewLine}{output}{error}")

                let configurationPath = Path.Combine(workingDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)
                let! json = File.ReadAllTextAsync(configurationPath)
                return deserialize<GraceConfiguration> json
            finally
                try
                    Directory.Delete(workingDirectory, true)
                with
                | _ -> ()
        }

    /// Checks that a connected working copy points at this scope's repository.
    let assertConnectedTo (scope: NamedScope) (configuration: GraceConfiguration) =
        Assert.That($"{configuration.OwnerId}", Is.EqualTo(scope.OwnerId).IgnoreCase, "OwnerId")
        Assert.That($"{configuration.OrganizationId}", Is.EqualTo(scope.OrganizationId).IgnoreCase, "OrganizationId")
        Assert.That($"{configuration.RepositoryId}", Is.EqualTo(scope.RepositoryId).IgnoreCase, "RepositoryId")

    [<Test>]
    member _.``organization and repository names resolve under the named owner after another owner's same names resolved``() =
        task {
            let! first = createNamedScopeAsync ()
            let! second = createNamedScopeAsync ()

            do! assertOrganizationByNamesAsync first
            do! assertRepositoryByNamesAsync first

            do! assertOrganizationByNamesAsync second
            do! assertRepositoryByNamesAsync second

            // And back again, with both owners' names now resolved.
            do! assertRepositoryByNamesAsync first
        }

    [<Test>]
    member _.``grace connect owner/sandbox/hello connects to the named owner's repository after another owner's connected``() =
        task {
            let! first = createNamedScopeAsync ()
            let! second = createNamedScopeAsync ()
            let! token = createTokenAsync ()

            let! firstConfiguration = connectAsync token $"{first.OwnerName}/{organizationName}/{repositoryName}"
            assertConnectedTo first firstConfiguration

            let! secondConfiguration = connectAsync token $"{second.OwnerName}/{organizationName}/{repositoryName}"
            assertConnectedTo second secondConfiguration
        }
