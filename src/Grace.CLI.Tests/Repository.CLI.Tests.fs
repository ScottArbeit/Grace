namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI.Command
open Grace.Shared.Client.Configuration
open Grace.Shared.Parameters.Repository
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Covers which Repository `grace repository init` accepts from the current directory's configuration. The disk and the
/// server are replaced, so these tests read no configuration file, scan no files and send nothing.
[<TestFixture>]
module RepositoryInitConfigurationTests =

    /// Builds the configuration of a connected working directory, with IDs and names that no other one shares.
    let private connected name =
        GraceConfiguration(
            OwnerId = Guid.NewGuid(),
            OwnerName = $"{name}Owner",
            OrganizationId = Guid.NewGuid(),
            OrganizationName = $"{name}Organization",
            RepositoryId = Guid.NewGuid(),
            RepositoryName = $"{name}Repository",
            BranchId = Guid.NewGuid(),
            BranchName = "main"
        )

    /// What one run of the handler returned, and what it asked the fake server for.
    type private Run = { Error: string; Sent: IsEmptyParameters list }

    /// Runs the real init handler with this configuration. The fake server always answers that the Repository is already
    /// initialized, so an accepted configuration sends exactly one request and stops before any file is read.
    let private run (configuration: Result<GraceConfiguration, GraceConfigurationInspectionError>) (arguments: string list) =
        let sent = List<IsEmptyParameters>()

        let environment: Repository.InitEnvironment =
            {
                LoadConfiguration = fun () -> configuration
                DescribeFilteredRefusal =
                    fun configuration ->
                        Task.FromResult(
                            if configuration.FilteredReferenceId = Guid.Empty then
                                None
                            else
                                Some "This filtered working directory is read-only."
                        )
                IsRepositoryEmpty =
                    fun parameters ->
                        sent.Add parameters
                        Task.FromResult<GraceResult<bool>>(Ok(GraceReturnValue.Create false parameters.CorrelationId))
            }

        let parseResult = Repository.Build.Parse("init" :: arguments |> List.toArray)
        parseResult.Errors.Count |> should equal 0

        let result =
            (Repository.initHandler environment parseResult)
                .GetAwaiter()
                .GetResult()

        match result with
        | Ok _ -> failwith "The fake server reports an initialized Repository, so init can't succeed."
        | Error error -> { Error = error.Error; Sent = List.ofSeq sent }

    /// Checks that init asked the server about exactly the Repository that this configuration names, then refused it
    /// because it is already initialized.
    let private shouldUse (configuration: GraceConfiguration) (run: Run) =
        run.Error
        |> should equal (RepositoryError.getErrorMessage RepositoryIsAlreadyInitialized)

        run.Sent.Length |> should equal 1

        run.Sent.Head.OwnerId
        |> should equal $"{configuration.OwnerId}"

        run.Sent.Head.OrganizationId
        |> should equal $"{configuration.OrganizationId}"

        run.Sent.Head.RepositoryId
        |> should equal $"{configuration.RepositoryId}"

    /// Checks that init refused without asking the server anything, and that the error says why.
    let private shouldRefuse (reason: string) (run: Run) =
        run.Error |> should contain reason
        run.Sent |> should be Empty

    /// Without any ID or name, init uses the Repository that the current directory is connected to.
    [<Test>]
    let ``init uses the current directory's Repository`` () =
        let first = connected "First"
        run (Ok first) [] |> shouldUse first

    /// A directory with no configuration is refused.
    [<Test>]
    let ``init refuses a directory that isn't connected`` () =
        run (Error(ConfigurationFileNotFound "No graceconfig.json file found along current path.")) []
        |> shouldRefuse "isn't connected"

    /// A configuration that can't be read is refused, and the error names the file.
    [<Test>]
    let ``init refuses a malformed configuration`` () =
        run (Error(ConfigurationFileMalformed("broken/graceconfig.json", "Invalid JSON."))) []
        |> shouldRefuse "broken/graceconfig.json"

    /// `grace config write` leaves every ID empty, and a partly filled configuration can't identify a Repository.
    [<TestCase("OwnerId")>]
    [<TestCase("OrganizationId")>]
    [<TestCase("RepositoryId")>]
    [<TestCase("BranchId")>]
    let ``init refuses a configuration with a missing ID`` (missing: string) =
        let first = connected "First"

        match missing with
        | "OwnerId" -> first.OwnerId <- Guid.Empty
        | "OrganizationId" -> first.OrganizationId <- Guid.Empty
        | "RepositoryId" -> first.RepositoryId <- Guid.Empty
        | _ -> first.BranchId <- Guid.Empty

        run (Ok first) []
        |> shouldRefuse "isn't connected"

    /// A filtered directory holds only part of the tree, so it can't supply a complete root.
    [<Test>]
    let ``init refuses a filtered directory`` () =
        let first = connected "First"
        first.FilteredReferenceId <- Guid.NewGuid()
        run (Ok first) [] |> shouldRefuse "read-only"

    /// Naming the configured Repository works by ID, by name, or both, and the server ignores case in names. The request
    /// always carries the configured IDs.
    [<Test>]
    let ``init accepts names and IDs that match the configuration`` () =
        let first = connected "First"

        let name =
            [
                "--repository-name"
                "FirstRepository"
            ]

        let otherCase =
            [
                "--repository-name"
                "firstREPOSITORY"
            ]

        let id =
            [
                "--repository-id"
                $"{first.RepositoryId}"
            ]

        let parents =
            [
                "--owner-name"
                "FirstOwner"
                "--organization-id"
                $"{first.OrganizationId}"
            ]

        for arguments in
            [
                name
                otherCase
                id
                name @ id
                parents @ name
            ] do
            run (Ok first) arguments |> shouldUse first

    /// Any ID or name that differs is refused, even next to one that matches. An explicit empty ID differs too.
    [<TestCase("--owner-id", "11111111-1111-1111-1111-111111111111")>]
    [<TestCase("--owner-name", "SecondOwner")>]
    [<TestCase("--organization-id", "11111111-1111-1111-1111-111111111111")>]
    [<TestCase("--organization-name", "SecondOrganization")>]
    [<TestCase("--repository-id", "11111111-1111-1111-1111-111111111111")>]
    [<TestCase("--repository-id", "00000000-0000-0000-0000-000000000000")>]
    [<TestCase("--repository-name", "SecondRepository")>]
    let ``init refuses an ID or name that isn't the configured one`` (option: string, value: string) =
        let first = connected "First"

        let matching =
            match option with
            | "--repository-id" ->
                [
                    "--repository-name"
                    "FirstRepository"
                ]
            | _ ->
                [
                    "--repository-id"
                    $"{first.RepositoryId}"
                ]

        run (Ok first) (matching @ [ option; value ])
        |> shouldRefuse option
