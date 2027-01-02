namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open NUnit.Framework
open System

/// Groups queue command parsing coverage for the CLI test project.
[<Parallelizable(ParallelScope.All)>]
module QueueCommandParsingTests =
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

    /// Check the supported command and each retired spelling without invoking the handler.
    [<TestCase("--work")>]
    [<TestCase("--work-item-id")>]
    [<TestCase("-w")>]
    let ``queue enqueue rejects retired work item options`` (name: string) =
        let args =
            withIds
                [|
                    "queue"
                    "enqueue"
                    "--branch-id"
                    branchId.ToString()
                    "--promotion-set"
                    "db51f945-2443-4a4e-a7c6-525dceef293d"
                |]

        let root = GraceCommand.fullRootCommand.Value
        root.Parse(args).Errors.Count |> should equal 0
        let result = root.Parse(Array.append args [| name; "42" |])

        Assert.That(
            result.Errors
            |> Seq.exists (fun error -> error.Message.Contains($"Unrecognized command or argument '{name}'")),
            Is.True
        )

    /// Verifies that enqueue without a PromotionSet stops at parsing and names the option to add.
    [<Test>]
    let ``queue enqueue requires a promotion set`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse(withIds [| "queue"; "enqueue"; "--branch-id"; branchId.ToString() |])

        parseResult.Errors
        |> Seq.exists (fun error -> error.Message.Contains("--promotion-set", StringComparison.Ordinal))
        |> should equal true

    /// Verifies that queue retry command is unavailable.
    [<Test>]
    let ``queue retry command is unavailable`` () =
        let parseResult = GraceCommand.fullRootCommand.Value.Parse([| "queue"; "retry" |])

        Assert.That(parseResult.Errors.Count, Is.GreaterThan(0))

        let hasRetryError =
            parseResult.Errors
            |> Seq.exists (fun error -> error.Message.Contains("Unrecognized command or argument 'retry'", StringComparison.OrdinalIgnoreCase))

        Assert.That(hasRetryError, Is.True)
