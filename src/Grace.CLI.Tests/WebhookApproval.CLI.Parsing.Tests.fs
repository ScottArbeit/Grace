namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.CommandOutputContract
open NUnit.Framework
open System
open System.CommandLine

/// Groups webhook approval command parsing coverage for the CLI test project.
[<Parallelizable(ParallelScope.All)>]
module WebhookApprovalCommandParsingTests =
    let private ownerId = Guid.NewGuid()
    let private organizationId = Guid.NewGuid()
    let private repositoryId = Guid.NewGuid()
    let private branchId = Guid.NewGuid()

    /// Runs the supplied action with ids applied.
    let private withIds (args: string array) =
        Array.append
            args
            [|
                "--owner-id"
                ownerId.ToString()
                "--organization-id"
                organizationId.ToString()
                "--repository-id"
                repositoryId.ToString()
            |]

    /// Asserts that parses matches the expected contract.
    let private assertParses (args: string array) =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIds args)
        parseResult.Errors |> should be Empty

    /// Asserts that does not parse matches the expected contract.
    let private assertDoesNotParse (args: string array) =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(args)

        parseResult.Errors.Count |> should be (greaterThan 0)

    /// Verifies that webhook command parses required verbs.
    [<TestCase("create")>]
    [<TestCase("rotate-secret")>]
    [<TestCase("list")>]
    [<TestCase("show")>]
    [<TestCase("update")>]
    [<TestCase("enable")>]
    [<TestCase("disable")>]
    [<TestCase("delete")>]
    [<TestCase("test")>]
    [<TestCase("deliveries")>]
    let ``webhook command parses required verbs`` verb =
        let webhookId = Guid.NewGuid().ToString()

        let args =
            match verb with
            | "create" ->
                [|
                    "webhook"
                    "create"
                    "--name"
                    "apply"
                    "--event"
                    "promotion-set.applied"
                    "--url"
                    "https://example.test/webhook"
                |]
            | "list" -> [| "webhook"; "list" |]
            | "show" -> [| "webhook"; "show"; "--webhook"; webhookId |]
            | "update" ->
                [|
                    "webhook"
                    "update"
                    "--webhook"
                    webhookId
                    "--event"
                    "promotion-set.applied"
                    "--url"
                    "https://example.test/webhook"
                |]
            | "test" -> [| "webhook"; "test"; "--webhook"; webhookId |]
            | "deliveries" -> [| "webhook"; "deliveries"; "--webhook"; webhookId |]
            | other -> [| "webhook"; other; "--webhook"; webhookId |]

        assertParses args

    /// Validate selectors before a command can issue a secret that its caller cannot retrieve again.
    [<Test>]
    let ``webhook selectors follow the one-time response and ordinary rule reads`` () =
        let allows command path =
            let entry =
                CommandOutputContract.entries
                |> List.find (fun item -> item.Identity.CommandId = command)

            CommandOutputContract.returnValueAllowsPath entry path

        for command in [ "webhook.create"; "webhook.rotate-secret" ] do
            Assert.That(allows command [ "SigningSecret" ], Is.True, command)
            Assert.That(allows command [ "Rule"; "WebhookRuleId" ], Is.True, command)
            Assert.That(allows command [ "WebhookRuleId" ], Is.False, command)

        for command in [ "webhook.show"; "webhook.update" ] do
            Assert.That(allows command [ "SigningSecret" ], Is.False, command)
            Assert.That(allows command [ "SigningSecretVersion" ], Is.True, command)

    /// Verifies that webhook delivery show parses.
    [<Test>]
    let ``webhook delivery show parses`` () = assertParses [| "webhook"; "delivery"; "show"; "--delivery"; Guid.NewGuid().ToString() |]

    /// Verifies that approval policy command parses required verbs.
    [<TestCase("create")>]
    [<TestCase("list")>]
    [<TestCase("show")>]
    [<TestCase("update")>]
    [<TestCase("enable")>]
    [<TestCase("disable")>]
    [<TestCase("delete")>]
    [<TestCase("evaluate")>]
    let ``approval policy command parses required verbs`` verb =
        let policyId = Guid.NewGuid().ToString()

        let args =
            match verb with
            | "create" ->
                [|
                    "approval"
                    "policy"
                    "create"
                    "--name"
                    "release"
                    "--subject"
                    Guid.NewGuid().ToString()
                    "--required-responder"
                    "maintainer"
                |]
            | "list" -> [| "approval"; "policy"; "list" |]
            | "show" -> [| "approval"; "policy"; "show"; "--policy"; policyId |]
            | "update" ->
                [|
                    "approval"
                    "policy"
                    "update"
                    "--policy"
                    policyId
                    "--name"
                    "release"
                    "--subject"
                    Guid.NewGuid().ToString()
                    "--required-responder"
                    "maintainer"
                |]
            | "evaluate" -> [| "approval"; "policy"; "evaluate"; "--subject"; Guid.NewGuid().ToString() |]
            | other -> [| "approval"; "policy"; other; "--policy"; policyId |]

        let nameOnly = GraceCommand.fullRootCommand.Value.Parse(Array.append args [| "--repository-name"; "other" |])

        nameOnly.Errors
        |> Seq.exists (fun error -> error.Message.Contains("--repository-id"))
        |> should equal true

        assertDoesNotParse (Array.append args [| "--repository-id"; Guid.Empty.ToString() |])
        assertParses (Array.append args [| "--repository-name"; "other" |])
        let configured = GraceCommand.fullRootCommand.Value.Parse(args)
        configured.Errors |> should be Empty
        assertParses args

        if verb = "create" || verb = "update" then
            let timed = Array.append args [| "--timeout-seconds"; "60" |]
            assertParses timed
            let valid = withIds timed
            assertDoesNotParse (Array.append valid [| "--on-timeout"; "Reject" |])
            assertDoesNotParse (Array.append valid [| "--notification-url"; "https://example.test/notify" |])
            assertDoesNotParse (Array.append valid [| "--allow-unsafe-local-development" |])
            assertDoesNotParse (Array.append valid [| "--acknowledge-unsafe-local-development" |])

    /// Verifies that approval request command parses required verbs.
    [<TestCase("list")>]
    [<TestCase("show")>]
    [<TestCase("approve")>]
    [<TestCase("reject")>]
    [<TestCase("wait")>]
    [<TestCase("history")>]
    let ``approval request command parses required verbs`` verb =
        let requestId = Guid.NewGuid().ToString()

        let args =
            match verb with
            | "list" -> [| "approval"; "request"; "list" |]
            | "reject" ->
                [|
                    "approval"
                    "request"
                    "reject"
                    "--request"
                    requestId
                    "--reason"
                    "needs more review"
                |]
            | other -> [| "approval"; "request"; other; "--request"; requestId |]

        assertParses args

    /// Verifies that the PromotionSet inspection commands parse.
    [<Test>]
    let ``promotion set approval commands parse`` () =
        let promotionSetId = Guid.NewGuid().ToString()

        assertParses [| "promotion-set"; "show"; "--promotion-set"; promotionSetId |]

        assertParses [| "promotion-set"; "list"; "--branch"; branchId.ToString() |]

    /// Uses the same scope and PromotionSet for both verbs without invoking either action.
    [<Test>]
    let ``approval command removal rejects request-approval and keeps apply`` () =
        let promotionSetId = Guid.NewGuid().ToString()

        /// Builds matching arguments for the removed verb and the positive control.
        let arguments verb = [| "promotion-set"; verb; "--promotion-set"; promotionSetId |]

        assertParses (arguments "apply")
        assertDoesNotParse (withIds (arguments "request-approval"))

    /// Checks that CLI introspection no longer offers the removed command.
    [<Test>]
    let ``approval command removal keeps only apply in the output contract`` () =
        let registered =
            CommandOutputContract.entries
            |> List.map (fun entry -> entry.Identity.CommandId)

        registered |> should contain "promotion-set.apply"
        registered |> should not' (contain "promotion-set.request-approval")

    /// Verifies that forbidden webhook and approval nouns do not parse.
    [<Test>]
    let ``forbidden webhook and approval nouns do not parse`` () =
        assertDoesNotParse [| "hook"; "list" |]

        assertDoesNotParse [| "subscription"; "list" |]

        assertDoesNotParse [| "notification"; "rule"; "list" |]

        assertDoesNotParse [| "approval"; "request"; "create" |]

    /// Verifies that webhook create requires event and url.
    [<Test>]
    let ``webhook create requires event and url`` () =
        assertDoesNotParse (withIds [| "webhook"; "create"; "--url"; "https://example.test/webhook" |])

        assertDoesNotParse (withIds [| "webhook"; "create"; "--event"; "promotion-set.applied" |])

    /// Verifies that webhook update requires url to match server update contract.
    [<Test>]
    let ``webhook update requires url to match server update contract`` () =
        assertDoesNotParse (
            withIds
                [|
                    "webhook"
                    "update"
                    "--webhook"
                    Guid.NewGuid().ToString()
                    "--event"
                    "promotion-set.applied"
                |]
        )

    /// Verifies that approval policy create requires name subject and required responder.
    [<Test>]
    let ``approval policy create requires name subject and required responder`` () =
        assertDoesNotParse (
            withIds
                [|
                    "approval"
                    "policy"
                    "create"
                    "--subject"
                    "promotion"
                    "--required-responder"
                    "maintainer"
                |]
        )

        assertDoesNotParse (
            withIds
                [|
                    "approval"
                    "policy"
                    "create"
                    "--name"
                    "release"
                    "--required-responder"
                    "maintainer"
                |]
        )

        assertDoesNotParse (
            withIds
                [|
                    "approval"
                    "policy"
                    "create"
                    "--name"
                    "release"
                    "--subject"
                    "promotion"
                |]
        )

    /// Verifies that every webhook and approval leaf command registers an output contract and common options.
    [<Test>]
    let ``webhook and approval commands register output contracts and common scope options`` () =
        let root = GraceCommand.fullRootCommand.Value

        let rootRecursiveOptionNames =
            root.Options
            |> Seq.filter (fun opt -> opt.Recursive)
            |> Seq.map (fun opt -> opt.Name)
            |> Set.ofSeq

        rootRecursiveOptionNames |> Set.contains "--output" |> should equal true

        rootRecursiveOptionNames |> Set.contains "--correlation-id" |> should equal true

        let registeredIds =
            CommandOutputContract.entries
            |> List.map (fun entry -> entry.Identity.CommandId)
            |> Set.ofList

        let webhookAndApprovalLeaves =
            CommandOutputContract.discoverLeafCommands root
            |> List.filter (fun identity ->
                match identity.CommandPath with
                | "webhook" :: _
                | "approval" :: _ -> true
                | _ -> false)

        Assert.That(webhookAndApprovalLeaves, Is.Not.Empty)

        let expectedCommonOptions =
            [
                "--owner-name"
                "--owner-id"
                "--organization-name"
                "--organization-id"
                "--repository-name"
                "--repository-id"
                "--branch-id"
            ]

        let findLeafCommand (path: string list) =
            let mutable current: Command = root :> Command

            for segment in path do
                current <-
                    current.Subcommands
                    |> Seq.find (fun sub -> sub.Name.Equals(segment, StringComparison.Ordinal))

            current

        let missingContracts = ResizeArray<string>()
        let missingOptions = ResizeArray<string>()

        for leaf in webhookAndApprovalLeaves do
            if not (registeredIds.Contains(leaf.CommandId)) then
                missingContracts.Add(leaf.CommandId)

            let command = findLeafCommand leaf.CommandPath

            let optionNames = command.Options |> Seq.map (fun opt -> opt.Name) |> Set.ofSeq

            for requiredCommonOption in expectedCommonOptions do
                if not (optionNames.Contains(requiredCommonOption)) then
                    missingOptions.Add($"{leaf.CommandId} missing {requiredCommonOption}")

        Assert.That(missingContracts, Is.Empty, $"""Webhook/approval commands missing from CommandOutputContract: {String.Join(", ", missingContracts)}""")

        Assert.That(missingOptions, Is.Empty, $"""Webhook/approval commands missing common scope options: {String.Join(", ", missingOptions)}""")
