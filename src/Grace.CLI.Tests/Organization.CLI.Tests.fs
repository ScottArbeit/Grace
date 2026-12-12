namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Types.Common
open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Covers which SDK operation the organization commands send.
[<NonParallelizable>]
module OrganizationCommandTests =

    /// Proves the registered `grace organization undelete` command sends an undelete for the organization it names, not
    /// a delete (#1254). It runs the command tree's own action, with the SDK call replaced, so a wrong registration fails.
    [<Test>]
    let ``organization undelete sends an undelete for the named organization`` () =
        let ownerId = Guid.NewGuid()
        let organizationId = Guid.NewGuid()
        let sent = ResizeArray<Parameters.Organization.UndeleteOrganizationParameters>()
        let originalSend = Organization.sendUndelete
        let originalServerUri = Environment.GetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri)

        try
            // A request that reaches the real SDK fails to resolve this host instead of reaching any server.
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, "http://organization-undelete.invalid")

            Organization.sendUndelete <-
                fun parameters ->
                    sent.Add parameters
                    Task.FromResult<GraceResult<string>>(Ok(GraceReturnValue.Create "undeleted" parameters.CorrelationId))

            let parseResult =
                GraceCommand.fullRootCommand.Value.Parse(
                    [|
                        "organization"
                        "undelete"
                        "--owner-id"
                        ownerId.ToString()
                        "--organization-id"
                        organizationId.ToString()
                        "--correlation-id"
                        "organization-undelete-test"
                        "--output"
                        "Silent"
                    |]
                )

            let exitCode = parseResult.Invoke()

            exitCode |> should equal 0
            sent.Count |> should equal 1

            sent[0].OwnerId
            |> should equal (ownerId.ToString())

            sent[0].OrganizationId
            |> should equal (organizationId.ToString())
        finally
            Organization.sendUndelete <- originalSend
            Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceServerUri, originalServerUri)

    /// Pins the SDK call that the undelete command sends outside tests. The test above replaces it, so this reads the
    /// source instead of calling a server.
    [<Test>]
    let ``organization undelete sends the SDK's undelete outside tests`` () =
        let source = File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.CLI", "Command", "Organization.CLI.fs"))

        let defaultSend = Regex.Match(source, @"let mutable internal sendUndelete\b[^=]*=\s*(?<body>[^\r\n]*)")

        defaultSend.Success |> should equal true

        defaultSend.Groups[ "body" ].Value.Trim()
        |> should equal "fun parameters -> Organization.Undelete(parameters)"
