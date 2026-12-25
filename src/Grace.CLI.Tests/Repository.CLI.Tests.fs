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
open System.IO
open System.Threading.Tasks

/// Covers which working directory and Repository `grace repository init` selects. The disk and the server are replaced,
/// so these tests read no configuration file, scan no files and send nothing.
[<TestFixture>]
module RepositoryInitSelectionTests =

    /// A path that is never created. Only the fakes below give it meaning.
    let private root = Path.GetFullPath(Path.Combine(string Path.DirectorySeparatorChar, "repository-init-selection"))

    let private firstDirectory = Path.Combine(root, "first")
    let private secondDirectory = Path.Combine(root, "second")
    let private unconnectedDirectory = Path.Combine(root, "unconnected")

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

    /// What one run of the handler returned, and what it asked the fake disk and the fake server for.
    type private Run = { Error: string; Loaded: string list; Sent: IsEmptyParameters list }

    /// Runs the real init handler from firstDirectory. The fake server always answers that the Repository is already
    /// initialized, so an accepted selection sends exactly one request and stops before any file is read.
    let private run (configurations: (string * GraceConfiguration) list) (arguments: string list) =
        let configurations = dict configurations
        let loaded = List<string>()
        let sent = List<IsEmptyParameters>()

        let environment: Repository.InitEnvironment =
            {
                CurrentDirectory = firstDirectory
                DirectoryExists =
                    fun directory ->
                        configurations.ContainsKey directory
                        || directory = unconnectedDirectory
                LoadConfiguration =
                    fun directory ->
                        loaded.Add directory

                        match configurations.TryGetValue directory with
                        | true, configuration -> Ok configuration
                        | _ -> Error(ConfigurationFileNotFound "No graceconfig.json file found along current path.")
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
        | Error error -> { Error = error.Error; Loaded = List.ofSeq loaded; Sent = List.ofSeq sent }

    /// Checks that init asked the server about exactly the Repository that this configuration names, then refused it
    /// because it is already initialized.
    let private shouldSelect (configuration: GraceConfiguration) (run: Run) =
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

    /// A named directory selects its own Repository, whether the path is absolute or relative to where init started.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``init selects the named directory's Repository`` isRelative =
        let second = connected "Second"

        let argument = if isRelative then Path.Combine("..", "second") else secondDirectory

        let run =
            run [
                    firstDirectory, connected "First"
                    secondDirectory, second
                ] [
                "--directory"
                argument
            ]

        run |> shouldSelect second
        run.Loaded |> should equal [ secondDirectory ]

    /// Without --directory, and with ".", init uses the directory it was started from.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``init selects the current directory by default`` isExplicit =
        let first = connected "First"

        run
            [
                firstDirectory, first
                secondDirectory, connected "Second"
            ]
            (if isExplicit then [ "--directory"; "." ] else [])
        |> shouldSelect first

    /// A missing directory is refused before any configuration is loaded. An empty path isn't the same as no option.
    [<TestCase("missing")>]
    [<TestCase("")>]
    let ``init refuses a directory that doesn't exist`` (directory: string) =
        let run =
            run [ firstDirectory, connected "First" ] [
                "--directory"
                directory
            ]

        run
        |> shouldRefuse (RepositoryError.getErrorMessage InvalidDirectory)

        run.Loaded |> should be Empty

    /// A directory with no configuration is refused. The connected starting directory isn't used instead.
    [<Test>]
    let ``init refuses a named directory that isn't connected`` () =
        let run =
            run [ firstDirectory, connected "First" ] [
                "--directory"
                unconnectedDirectory
            ]

        run |> shouldRefuse unconnectedDirectory
        run |> shouldRefuse "isn't connected"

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

        run [ firstDirectory, first ] [
            "--directory"
            "."
        ]
        |> shouldRefuse "isn't connected"

    /// A filtered directory holds only part of the tree. Program checks the starting directory, so init has to check the
    /// one that --directory names.
    [<Test>]
    let ``init refuses a named directory that is filtered`` () =
        let second = connected "Second"
        second.FilteredReferenceId <- Guid.NewGuid()

        run [
                firstDirectory, connected "First"
                secondDirectory, second
            ] [
            "--directory"
            secondDirectory
        ]
        |> shouldRefuse "read-only"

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
            run [ firstDirectory, first ] ([ "--directory"; "." ] @ arguments)
            |> shouldSelect first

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

        run
            [ firstDirectory, first ]
            ([ "--directory"; "." ]
             @ matching @ [ option; value ])
        |> shouldRefuse option

    /// The starting directory's Repository isn't accepted for another directory, so the two can't be mixed.
    [<Test>]
    let ``init refuses the starting directory's Repository for another directory`` () =
        run [
                firstDirectory, connected "First"
                secondDirectory, connected "Second"
            ] [
            "--directory"
            secondDirectory
            "--repository-name"
            "FirstRepository"
        ]
        |> shouldRefuse "--repository-name"
