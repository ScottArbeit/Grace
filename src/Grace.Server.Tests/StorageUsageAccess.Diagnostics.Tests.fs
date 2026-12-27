namespace Grace.Server.TestDiagnostics

open Giraffe
open Grace.CLI
open Grace.Server
open Grace.Server.Security
open Grace.Shared
open Grace.Shared.Parameters.Repository
open Grace.Shared.Utilities
open Grace.Types.Authorization
open Grace.Types.Common
open Grace.Types.Usage
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open NodaTime
open NUnit.Framework
open System
open System.IO
open System.Security.Claims
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

/// Checks, offline, what each administrator gets from `Grace.SDK` and `grace repository usage` when the real
/// `GET /usage/storage` handler and permission evaluator answer. The test supplies role assignments, recorded
/// Repositories, and meter bytes, and maps each caller's token to a user, so no actor or Azure service is involved.
/// Its namespace keeps it outside the Aspire setup that Grace.Server.Tests' fixtures share. It changes this process's
/// server URI, SDK token provider, and console output, so nothing may run beside it.
[<NonParallelizable>]
type StorageUsageAccessTests() =
    let ownerId = Guid.NewGuid()
    let organizationId = Guid.NewGuid()
    let peerOrganizationId = Guid.NewGuid()
    let grantedId = Guid.NewGuid()
    let siblingId = Guid.NewGuid()
    let peerId = Guid.NewGuid()
    let missingId = Guid.NewGuid()

    /// The Organization Grace recorded for each Repository, and the bytes its meter holds. All share one Owner.
    let recorded =
        Map.ofList [ grantedId, (organizationId, 2765L)
                     siblingId, (organizationId, 4123L)
                     peerId, (peerOrganizationId, 6397L) ]

    /// Finds the Repository that a test case names.
    let repositoryNamed name =
        match name with
        | "granted" -> grantedId
        | "sibling" -> siblingId
        | "peer" -> peerId
        | "missing" -> missingId
        | _ -> invalidArg (nameof name) name

    /// The one assignment a role's holder has, at the scope the role applies to.
    let assignmentFor principal role =
        let scope =
            match role with
            | "OrganizationAdmin" -> Some(Scope.Organization(ownerId, organizationId))
            | "RepositoryAdmin" -> Some(Scope.Repository(ownerId, organizationId, grantedId))
            | "None" -> None
            | _ -> invalidArg (nameof role) role

        scope
        |> Option.map (fun scope ->
            { Principal = principal; Scope = scope; RoleId = role; Source = "test"; SourceDetail = None; CreatedAt = Instant.FromUnixTimeSeconds 0L })

    /// Runs `grace repository usage` in this process and returns its exit code and the JSON it printed.
    let runCommand (organization: Guid) (repository: Guid) =
        let savedOut = Console.Out
        use output = new StringWriter()

        try
            Console.SetOut output

            let exitCode =
                GraceCommand
                    .fullRootCommand
                    .Value
                    .Parse(
                        [|
                            "repository"
                            "usage"
                            "--owner-id"
                            string ownerId
                            "--organization-id"
                            string organization
                            "--repository-id"
                            string repository
                            "--output"
                            "Json"
                        |]
                    )
                    .Invoke()

            exitCode, output.ToString()
        finally
            Console.SetOut savedOut

    /// Hosts the handler on loopback, reads one Repository as the role's holder through the SDK and then the CLI, and
    /// returns both answers with the statuses sent, the Repositories looked up, and the meters read.
    let readAs role (organization: Guid) (repository: Guid) =
        task {
            let principal = { PrincipalType = PrincipalType.User; PrincipalId = $"usage-{role}" }
            let token = Grace.Types.PersonalAccessToken.formatToken principal.PrincipalId (Guid.NewGuid()) (Array.zeroCreate 32)
            let grant = assignmentFor principal role
            let statuses = ResizeArray<int>()
            let lookups = ResizeArray<Guid>()
            let meters = ResizeArray<Guid>()

            let assignmentsAt (scope, _) =
                grant
                |> Option.filter (fun assignment -> assignment.Scope = scope)
                |> Option.toList
                |> Task.FromResult

            let lookup _ (scope: UsageScope) (_: CancellationToken) =
                lookups.Add scope.RepositoryId

                recorded.TryFind scope.RepositoryId
                |> Option.map (fun (organization, _) -> ownerId, organization)
                |> Task.FromResult

            let readBytes _ (scope: UsageScope) (_: CancellationToken) =
                meters.Add scope.RepositoryId
                Task.FromResult(snd recorded[scope.RepositoryId])

            let handler =
                GET
                >=> route "/usage/storage"
                >=> StorageUsage.handleWith StorageUsage.RouteBudget lookup readBytes

            /// Signs in the caller only when the request carries that caller's token.
            let respond (context: HttpContext) : Task =
                task {
                    if string context.Request.Headers.Authorization = $"Bearer {token}" then
                        context.User <-
                            ClaimsPrincipal(
                                ClaimsIdentity(
                                    [
                                        Claim(PrincipalMapper.GraceUserIdClaim, principal.PrincipalId)
                                    ],
                                    "test"
                                )
                            )

                    let! _ = handler (Some >> Task.FromResult) context
                    statuses.Add context.Response.StatusCode
                }

            let builder = WebApplication.CreateSlimBuilder()
            builder.Logging.ClearProviders() |> ignore

            builder
                .Services
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Constants.JsonSerializerOptions))
                .AddSingleton<IGracePermissionEvaluator>(GracePermissionEvaluator(assignmentsAt, (fun _ -> Task.FromResult [])))
            |> ignore

            use app = builder.Build()
            app.Urls.Add "http://127.0.0.1:0"
            app.Run(RequestDelegate respond)
            do! app.StartAsync()
            let savedServer = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.GraceServerUri

            try
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, Seq.head app.Urls)
                Grace.SDK.Auth.setTokenProvider (fun () -> Task.FromResult(Some token))

                let! sdk =
                    Grace.SDK.Usage.GetStorage(
                        GetRepositoryParameters(OwnerId = string ownerId, OrganizationId = string organization, RepositoryId = string repository)
                    )

                let command = runCommand organization repository
                return sdk, command, List.ofSeq statuses, List.ofSeq lookups, List.ofSeq meters
            finally
                Grace.SDK.Auth.clearTokenProvider ()
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, savedServer)
        }

    /// On failure, show the exact snapshot NUnit compared and both callers' answers.
    let statusFailure (statuses: int list) (sdk: GraceResult<RepositoryStorageUsage>) (output: string) =
        Func<string> (fun () ->
            let result =
                match sdk with
                | Ok returned -> sprintf "Ok %A" returned.ReturnValue
                | Error error -> $"Error {error.Error}"

            sprintf "HTTP statuses: %A\nSDK: %s\nCLI: %s" statuses result output)

    /// Reads a Repository the caller must not get, and returns the message after checking that the SDK and the CLI
    /// both failed with it, that the command printed no usage, and that no meter was read.
    let refusalFor role organization repository (expectedStatus: int) (expectedLookups: Guid list) =
        task {
            let! sdk, (exitCode, output), statuses, lookups, meters = readAs role organization repository

            Assert.That(
                statuses,
                Is.EqualTo [ expectedStatus
                             expectedStatus ],
                statusFailure statuses sdk output
            )

            Assert.That(lookups, Is.EqualTo expectedLookups)
            Assert.That(meters, Is.Empty)
            Assert.That(exitCode, Is.Not.Zero, output)
            let printed = JsonNode.Parse(output).AsObject()
            Assert.That(printed.ContainsKey "ReturnValue", Is.False, output)
            let message = printed[ "Error" ].GetValue<string>()

            match sdk with
            | Ok usage -> Assert.Fail $"The SDK returned usage: {serialize usage}"
            | Error error -> Assert.That(error.Error, Is.EqualTo message)

            return message
        }

    let mutable savedLoggerFactory: ILoggerFactory = null
    let savedDebugEnvironment = Environment.GetEnvironmentVariable Constants.EnvironmentVariables.DebugEnvironment

    /// The handler and the permission guard log through the server's logger factory, which only a started server sets.
    [<OneTimeSetUp>]
    member _.SetUp() =
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, "Local")
        savedLoggerFactory <- ApplicationContext.loggerFactory
        ApplicationContext.loggerFactory <- Abstractions.NullLoggerFactory.Instance

    [<OneTimeTearDown>]
    member _.TearDown() =
        ApplicationContext.loggerFactory <- savedLoggerFactory
        Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.DebugEnvironment, savedDebugEnvironment)

    /// A RepositoryAdmin reads its Repository, and an OrganizationAdmin reads each Repository in its Organization. Both
    /// get that Repository's bytes, partial coverage, and the time of the read, and only that Repository's meter is read.
    [<TestCase("RepositoryAdmin", "granted")>]
    [<TestCase("OrganizationAdmin", "granted")>]
    [<TestCase("OrganizationAdmin", "sibling")>]
    member _.``an administrator reads a Repository in scope through the SDK and CLI``(role: string, name: string) =
        task {
            let repository = repositoryNamed name
            let started = getCurrentInstant ()
            let! sdk, (exitCode, output), statuses, lookups, meters = readAs role organizationId repository
            let finished = getCurrentInstant ()
            Assert.That(statuses, Is.EqualTo [ 200; 200 ], statusFailure statuses sdk output)
            Assert.That(lookups, Is.EqualTo [ repository; repository ])
            Assert.That(meters, Is.EqualTo [ repository; repository ])
            Assert.That(exitCode, Is.Zero, output)

            let assertReading (usage: RepositoryStorageUsage) =
                Assert.That(usage.Scope, Is.EqualTo { OwnerId = ownerId; OrganizationId = organizationId; RepositoryId = repository })
                Assert.That(usage.Coverage, Is.EqualTo StorageUsageCoverage.Partial)
                Assert.That(usage.MeasuredAt, Is.InRange(started, finished))

                Assert.That(
                    usage.ContentClasses
                    |> List.map (fun item -> item.ContentClass, item.Counted, item.RetainedLogicalBytes),
                    Is.EqualTo [ StorageContentClass.ManifestBackedFiles, true, Some(snd recorded[repository])
                                 StorageContentClass.WholeFiles, false, None
                                 StorageContentClass.WorkItemText, false, None
                                 StorageContentClass.ArtifactPayloads, false, None ]
                )

            match sdk with
            | Ok returned -> assertReading returned.ReturnValue
            | Error error -> Assert.Fail error.Error

            let printed = JsonNode.Parse output
            let reading = printed[ "ReturnValue" ].ToJsonString()
            assertReading (deserialize<RepositoryStorageUsage> reading)
        }

    /// Outside the grant, an existing Repository and a missing one give the same 403 and message, and neither is looked
    /// up. The OrganizationAdmin case names the peer Repository's own Organization.
    [<TestCase("RepositoryAdmin", "sibling")>]
    [<TestCase("OrganizationAdmin", "peer")>]
    [<TestCase("None", "granted")>]
    member _.``a caller outside the grant can't tell an existing Repository from a missing one``(role: string, name: string) =
        task {
            let repository = repositoryNamed name
            let organization = fst recorded[repository]
            let! existing = refusalFor role organization repository 403 []
            let! missing = refusalFor role organization missingId 403 []
            Assert.That(existing, Is.Not.Empty)
            Assert.That(missing, Is.EqualTo existing)
        }

    /// An OrganizationAdmin who names a peer Organization's Repository under their own Organization gets the 404 that a
    /// missing Repository gets.
    [<Test>]
    member _.``an OrganizationAdmin sees a peer Organization's Repository as missing``() =
        task {
            let! peer = refusalFor "OrganizationAdmin" organizationId peerId 404 [ peerId; peerId ]
            let! missing = refusalFor "OrganizationAdmin" organizationId missingId 404 [ missingId; missingId ]
            Assert.That(peer, Is.EqualTo "Repository was not found.")
            Assert.That(missing, Is.EqualTo peer)
        }
