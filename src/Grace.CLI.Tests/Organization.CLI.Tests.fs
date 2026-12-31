namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.Shared
open Grace.Shared.Client.Configuration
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

/// Covers which Owner and Organization the owner and organization commands save (#1744). Configurations and server responses are in-memory objects. These
/// tests read and write no files and send no requests.
module OwnerAndOrganizationConfigurationTests =

    let private ownerA = Guid.Parse("a0000000-0000-0000-0000-000000000001")
    let private ownerB = Guid.Parse("b0000000-0000-0000-0000-000000000002")
    let private organizationA = Guid.Parse("a0000000-0000-0000-0000-000000000003")
    let private organizationB = Guid.Parse("b0000000-0000-0000-0000-000000000004")

    /// Creates a configuration for Organization A under Owner A.
    let private configurationA () =
        GraceConfiguration(OwnerId = ownerA, OwnerName = "OwnerA", OrganizationId = organizationA, OrganizationName = "OrganizationA")

    /// Creates a successful server response with the given properties.
    let private response (properties: (string * obj) list) =
        properties
        |> List.fold (fun (returnValue: GraceReturnValue<string>) (key, value) -> returnValue.enhance (key, value)) (GraceReturnValue.Create "ok" "test")

    /// Returns the Owner and Organization fields that must belong together.
    let private identity (configuration: GraceConfiguration) =
        configuration.OwnerId, configuration.OwnerName, configuration.OrganizationId, configuration.OrganizationName

    /// Runs one configuration update in memory. Returns its result, the resulting identity and the number of saves.
    let private run update =
        let configuration = configurationA ()
        let mutable saves = 0
        let result: Result<unit, string> = update (fun () -> configuration) (fun (_: GraceConfiguration) -> saves <- saves + 1)
        result, identity configuration, saves

    let private unchanged = identity (configurationA ())

    /// Builds a request for the new Organization B. A blank Owner ID means that the Owner was identified by name.
    let private createRequest ownerId ownerName =
        Parameters.Organization.CreateOrganizationParameters(
            OwnerId = ownerId,
            OwnerName = ownerName,
            OrganizationId = string organizationB,
            OrganizationName = "OrganizationB"
        )

    /// Checks that an update was refused before anything was changed or saved.
    let private shouldBeRefused (result, actual, saves) =
        Result.isError result |> should equal true
        actual |> should equal unchanged
        saves |> should equal 0

    /// The server returns the name the request used to find the Owner, so the response's OwnerName is the old name.
    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``renaming the configured Owner saves its new name`` byId =
        let returned =
            response [ nameof OwnerId, box ownerA
                       nameof OwnerName, box "OwnerA" ]

        let requestedId = if byId then string ownerA else String.Empty

        run (fun read save -> Owner.saveRenamedOwner read save requestedId "Renamed" returned)
        |> should equal (Result<unit, string>.Ok (), (ownerA, "Renamed", organizationA, "OrganizationA"), 1)

    [<TestCase(true)>]
    [<TestCase(false)>]
    let ``renaming another Owner saves nothing`` byId =
        let returned = response [ nameof OwnerId, box ownerB ]
        let requestedId = if byId then string ownerB else String.Empty

        run (fun read save -> Owner.saveRenamedOwner read save requestedId "Renamed" returned)
        |> should equal (Result<unit, string>.Ok (), unchanged, 0)

    /// Lists responses that don't identify the Owner the request named, which was Owner A.
    let private unusableOwnerIds: obj option list =
        [
            None
            Some null
            Some(box "not-an-id")
            Some(box Guid.Empty)
            Some(box ownerB)
        ]

    [<Test>]
    let ``a rename response without the requested Owner saves nothing`` () =
        for returnedId in unusableOwnerIds do
            let returned = response [ for value in Option.toList returnedId -> nameof OwnerId, value ]

            run (fun read save -> Owner.saveRenamedOwner read save (string ownerA) "Renamed" returned)
            |> shouldBeRefused

    [<Test>]
    let ``creating an Organization under another Owner by name saves that Owner's ID and name`` () =
        let returned =
            response [ nameof OwnerId, box ownerB
                       nameof OrganizationId, box organizationB ]

        run (fun read save -> Organization.saveCreatedOrganization false read save (createRequest String.Empty "OwnerB") returned)
        |> should equal (Result<unit, string>.Ok (), (ownerB, "OwnerB", organizationB, "OrganizationB"), 1)

    /// The server ignores a name sent with an ID, so "Unchecked" could belong to any Owner.
    [<TestCase(null)>]
    [<TestCase("Unchecked")>]
    let ``creating an Organization under another Owner by ID clears the old Owner name`` (ownerName: string) =
        let returned =
            response [ nameof OwnerId, box ownerB
                       nameof OrganizationId, box organizationB ]

        run (fun read save -> Organization.saveCreatedOrganization false read save (createRequest (string ownerB) ownerName) returned)
        |> should equal (Result<unit, string>.Ok (), (ownerB, String.Empty, organizationB, "OrganizationB"), 1)

    [<Test>]
    let ``creating an Organization under the configured Owner keeps its name`` () =
        let returned =
            response [ nameof OwnerId, box ownerA
                       nameof OrganizationId, box organizationB ]

        run (fun read save -> Organization.saveCreatedOrganization false read save (createRequest (string ownerA) null) returned)
        |> should equal (Result<unit, string>.Ok (), (ownerA, "OwnerA", organizationB, "OrganizationB"), 1)

    [<Test>]
    let ``creating an Organization with do-not-switch saves nothing`` () =
        let returned =
            response [ nameof OwnerId, box ownerB
                       nameof OrganizationId, box organizationB ]

        run (fun read save -> Organization.saveCreatedOrganization true read save (createRequest (string ownerB) null) returned)
        |> should equal (Result<unit, string>.Ok (), unchanged, 0)

    [<Test>]
    let ``a create response without the requested Owner or Organization saves nothing`` () =
        for returnedId in unusableOwnerIds do
            let returned =
                response [ nameof OrganizationId, box organizationB
                           for value in Option.toList returnedId do
                               nameof OwnerId, value ]

            run (fun read save -> Organization.saveCreatedOrganization false read save (createRequest (string ownerA) null) returned)
            |> shouldBeRefused

        let otherOrganization =
            response [ nameof OwnerId, box ownerA
                       nameof OrganizationId, box organizationA ]

        run (fun read save -> Organization.saveCreatedOrganization false read save (createRequest (string ownerA) null) otherOrganization)
        |> shouldBeRefused
