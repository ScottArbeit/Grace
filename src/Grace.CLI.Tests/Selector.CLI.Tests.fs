namespace Grace.CLI.Tests

open Grace.CLI.Command
open NUnit.Framework
open System.CommandLine

/// Exercises enumerated string options without starting Grace or loading its configuration.
module SelectorTests =
    /// Checks the spelling passed to handlers, including options with attached values.
    [<Test>]
    let ``ordinary choices return their declared spelling`` () =
        for supplied, expected in
            [
                "pHySiCaLdeletion", "PhysicalDeletion"
                "DeViCe", "device"
                "pRiVaTe", "Private"
                "contributorOWNED", "ContributorOwned"
                "cHeCkPoInT", "Checkpoint"
                "LAST-changed", "last-changed"
                "groupONLY", "GroupOnly"
                "pUbLiC", "Public"
                "notVISIBLE", "NotVisible"
                "SuSpEnDeD", "Suspended"
                "v2022-02-01", "V2022-02-01"
                "conflictsALLOWED", "ConflictsAllowed"
                "inREVIEW", "InReview"
            ] do
            let root = RootCommand()

            let choice =
                Option<string>("--choice", [| "-s" |])
                |> Selector.option [| "Other"; expected |]

            root.Add choice

            for tokens in
                [
                    [| "--choice"; supplied |]
                    [| "-s=" + supplied |]
                    [| "--choice:" + supplied |]
                    [| "-s" + supplied |]
                ] do
                let result = root.Parse tokens
                Assert.That(result.Errors, Is.Empty)
                Assert.That(result.GetValue choice, Is.EqualTo expected)

    /// Ensures a selector does not reinterpret literal text or change another option's alias.
    [<Test>]
    let ``only the chosen option binds enumerated values`` () =
        let root = RootCommand()

        let mode =
            Option<string>("--show", [| "-s" |], DefaultValueFactory = (fun _ -> "last-changed"))
            |> Selector.option [| "last-changed"
                                  "introduced"
                                  "both" |]

        let literal = Option<string>("--message", [| "-S" |])
        root.Add mode
        root.Add literal

        let result =
            root.Parse(
                [|
                    "-s"
                    "BoTH"
                    "-S"
                    "--Force now works on Windows"
                |]
            )

        Assert.That(result.Errors, Is.Empty)
        Assert.That(result.GetValue mode, Is.EqualTo "both")
        Assert.That(result.GetValue literal, Is.EqualTo "--Force now works on Windows")

        let defaults =
            root.Parse(
                [|
                    "--message:Fix=Login"
                    "--"
                    "--show=both"
                |]
            )

        Assert.That(defaults.GetValue mode, Is.EqualTo "last-changed")
        Assert.That(defaults.GetValue literal, Is.EqualTo "Fix=Login")
        Assert.That(defaults.UnmatchedTokens, Does.Contain "--show=both")

        for token in
            [
                "--show=unknown"
                "--show"
                "--bogus"
            ] do
            Assert.That(root.Parse([| token |]).Errors, Is.Not.Empty)
