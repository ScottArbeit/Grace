namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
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
/// resolved the same names for another owner (#1176). Also checks which names resolve after a rename (#1683).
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

    /// Writes one line naming the checks a test passed. The two scope tests call it last, so it is written only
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

    /// Renames the scope's owner, organization or repository, identified by its IDs, and requires 200. `kind` is "Owner",
    /// "Organization" or "Repository", as in Grace's property names.
    let renameAsync (kind: string) (scope: NamedScope) (newName: string) =
        match kind with
        | "Owner" ->
            requireOkAsync
                "/owner/setName"
                (Parameters.Owner.SetOwnerNameParameters(OwnerId = scope.OwnerId, NewName = newName, CorrelationId = generateCorrelationId ()))
        | "Organization" ->
            requireOkAsync
                "/organization/setName"
                (Parameters.Organization.SetOrganizationNameParameters(
                    OwnerId = scope.OwnerId,
                    OrganizationId = scope.OrganizationId,
                    NewName = newName,
                    CorrelationId = generateCorrelationId ()
                ))
        | "Repository" ->
            requireOkAsync
                "/repository/setName"
                (Parameters.Repository.SetRepositoryNameParameters(
                    OwnerId = scope.OwnerId,
                    OrganizationId = scope.OrganizationId,
                    RepositoryId = scope.RepositoryId,
                    NewName = newName,
                    CorrelationId = generateCorrelationId ()
                ))
        | _ -> invalidArg (nameof kind) $"Unknown kind {kind}."

    /// Gets an owner, organization or repository by `requestedName` without its own ID, and requires the scope's own
    /// entity, showing `currentName` in its exact letter case. Parents are identified by ID, so only one name is looked up.
    let assertFoundByNameAsync (kind: string) (scope: NamedScope) (requestedName: string) (currentName: string) =
        task {
            let expectedId, request =
                match kind with
                | "Owner" ->
                    scope.OwnerId,
                    requireOkAsync "/owner/get" (Parameters.Owner.GetOwnerParameters(OwnerName = requestedName, CorrelationId = generateCorrelationId ()))
                | "Organization" ->
                    scope.OrganizationId,
                    requireOkAsync
                        "/organization/get"
                        (Parameters.Organization.GetOrganizationParameters(
                            OwnerId = scope.OwnerId,
                            OrganizationName = requestedName,
                            CorrelationId = generateCorrelationId ()
                        ))
                | "Repository" ->
                    scope.RepositoryId,
                    requireOkAsync
                        "/repository/get"
                        (Parameters.Repository.GetRepositoryParameters(
                            OwnerId = scope.OwnerId,
                            OrganizationId = scope.OrganizationId,
                            RepositoryName = requestedName,
                            CorrelationId = generateCorrelationId ()
                        ))
                | _ -> invalidArg (nameof kind) $"Unknown kind {kind}."

            let! body = request

            Assert.That(returnValueProperty body $"{kind}Id", Is.EqualTo(expectedId).IgnoreCase, body)
            Assert.That(returnValueProperty body $"{kind}Name", Is.EqualTo(currentName), body)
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

    /// After a rename, a request that uses only the new name finds the same entity, in any letter case (#1683).
    [<TestCase("Owner")>]
    [<TestCase("Organization")>]
    [<TestCase("Repository")>]
    member _.``a renamed entity is found by its current name``(kind: string) =
        task {
            let! scope = createNamedScopeAsync ()
            let newName = $"renamed-{Guid.NewGuid():N}"
            let! _ = renameAsync kind scope newName

            do! assertFoundByNameAsync kind scope newName newName
            do! assertFoundByNameAsync kind scope (newName.ToUpperInvariant()) newName
        }

    /// Changing only the letter case of a name is accepted, and either casing finds the same entity (#1683).
    [<TestCase("Owner")>]
    [<TestCase("Organization")>]
    [<TestCase("Repository")>]
    member _.``a case-only rename is accepted and found in either case``(kind: string) =
        task {
            let! scope = createNamedScopeAsync ()

            let createdName =
                match kind with
                | "Owner" -> scope.OwnerName
                | "Organization" -> organizationName
                | "Repository" -> repositoryName
                | _ -> invalidArg (nameof kind) $"Unknown kind {kind}."

            let recasedName = createdName.ToUpperInvariant()
            let! _ = renameAsync kind scope recasedName

            do! assertFoundByNameAsync kind scope recasedName recasedName
            do! assertFoundByNameAsync kind scope createdName recasedName
        }

    /// The name an organization was created with still finds it after a rename while nobody else holds that name (#1683).
    /// PhysicalDeletion.Server.Tests covers the same behavior for a repository.
    [<Test>]
    member _.``a renamed organization is still found by its created name while nobody else holds it``() =
        task {
            let! scope = createNamedScopeAsync ()
            let newName = $"renamed-{Guid.NewGuid():N}"
            let! _ = renameAsync "Organization" scope newName

            do! assertFoundByNameAsync "Organization" scope organizationName newName
        }

    /// A new holder must replace the cached created-name fallback in the same scope.
    [<TestCase("Organization")>]
    [<TestCase("Repository")>]
    member _.``a new holder replaces a cached created name``(kind: string) =
        task {
            let! scope = createNamedScopeAsync ()
            let name = if kind = "Organization" then organizationName else repositoryName
            let newName = $"renamed-{Guid.NewGuid():N}"
            let! _ = renameAsync kind scope newName
            do! assertFoundByNameAsync kind scope name newName

            let id = $"{Guid.NewGuid()}"

            let holder, create =
                if kind = "Organization" then
                    { scope with OrganizationId = id },
                    requireOkAsync
                        "/organization/create"
                        (Parameters.Organization.CreateOrganizationParameters(
                            OwnerId = scope.OwnerId,
                            OrganizationId = id,
                            OrganizationName = name,
                            CorrelationId = generateCorrelationId ()
                        ))
                else
                    { scope with RepositoryId = id },
                    requireOkAsync
                        "/repository/create"
                        (Parameters.Repository.CreateRepositoryParameters(
                            OwnerId = scope.OwnerId,
                            OrganizationId = scope.OrganizationId,
                            RepositoryId = id,
                            RepositoryName = name,
                            CorrelationId = generateCorrelationId ()
                        ))

            let! _ = create
            do! assertFoundByNameAsync kind holder (name.ToUpperInvariant()) name
            do! assertFoundByNameAsync kind scope newName newName
        }

    /// Both Owner commands must refuse a name another Owner acquired by rename.
    [<TestCase("create")>]
    [<TestCase("setName")>]
    member _.``a renamed Owner keeps its name when another Owner asks for it``(command: string) =
        task {
            let! scope = createNamedScopeAsync ()
            let name = $"renamed-{Guid.NewGuid():N}"
            let! _ = renameAsync "Owner" scope name
            let requested = name.ToUpperInvariant()

            let! parameters =
                task {
                    if command = "create" then
                        return
                            Parameters.Owner.CreateOwnerParameters(
                                OwnerId = $"{Guid.NewGuid()}",
                                OwnerName = requested,
                                CorrelationId = generateCorrelationId ()
                            )
                            :> obj
                    else
                        let! other = createNamedScopeAsync ()

                        return
                            Parameters.Owner.SetOwnerNameParameters(OwnerId = other.OwnerId, NewName = requested, CorrelationId = generateCorrelationId ())
                            :> obj
                }

            use! response = Client.PostAsync($"/owner/{command}", createJsonContent parameters)
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo HttpStatusCode.BadRequest, body)
            use error = JsonDocument.Parse body
            Assert.That(error.RootElement.GetProperty("Error").GetString(), Is.EqualTo(OwnerError.getErrorMessage OwnerError.OwnerNameAlreadyExists))
            do! assertFoundByNameAsync "Owner" scope name name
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
