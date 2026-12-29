namespace Grace.CLI.Tests

open Grace.CLI.Command
open Grace.Types.Common
open NUnit.Framework
open System.CommandLine

/// Parses synthetic arguments without invoking the command action.
[<Parallelizable(ParallelScope.All)>]
module RepositoryVisibilityTests =
    /// Checks the typed value and the spelling sent by SetVisibility.
    [<TestCase("--visibility Private", "Private")>]
    [<TestCase("--visibility Public", "Public")>]
    [<TestCase("--visibility pRiVaTe", "Private")>]
    [<TestCase("--visibility pUbLiC", "Public")>]
    [<TestCase("--visibility=pRiVaTe", "Private")>]
    [<TestCase("--visibility=pUbLiC", "Public")>]
    [<TestCase("--visibility:pRiVaTe", "Private")>]
    [<TestCase("--visibility:pUbLiC", "Public")>]
    let visibilityBinds (arguments: string) (expected: string) =
        let result = Repository.Build.Parse("set-visibility " + arguments)
        Assert.That(result.Errors, Is.Empty)
        let bound = result.GetValue<RepositoryType>("--visibility")
        Assert.That(bound.ToString(), Is.EqualTo(expected))

    /// Refuses undeclared choices, missing arguments and an omitted option.
    [<TestCase("--visibility unknown")>]
    [<TestCase("--visibility=PrivateX")>]
    [<TestCase("--visibility:Pub")>]
    [<TestCase("--visibility")>]
    [<TestCase("")>]
    let visibilityRejected (arguments: string) =
        let result = Repository.Build.Parse("set-visibility " + arguments)
        Assert.That(result.Errors, Is.Not.Empty)
