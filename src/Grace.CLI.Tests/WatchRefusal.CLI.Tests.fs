namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.WatchSession
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Utilities
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO

/// Checks when Doctor's repair and journal clearing refuse because of Watch. These tests ask only for the decision. They use a
/// scripted lock and a temporary repository, start no Watch, run no command, and clear no journal.
[<NonParallelizable>]
module WatchRefusalTests =

    /// Runs an action in a temporary repository, then removes the repository and its Watch status directory.
    let private withTempRepo (action: unit -> unit) =
        let root = Path.Combine(Path.GetTempPath(), $"grace-watch-refusal-{Guid.NewGuid():N}")
        let graceDirectory = Path.Combine(root, Constants.GraceConfigDirectory)
        Directory.CreateDirectory graceDirectory |> ignore

        GraceConfiguration(OwnerId = Guid.NewGuid(), OrganizationId = Guid.NewGuid(), RepositoryId = Guid.NewGuid(), BranchId = Guid.NewGuid())
        |> saveConfigFile (Path.Combine(graceDirectory, Constants.GraceConfigFileName))

        let originalDirectory = Environment.CurrentDirectory
        let mutable statusDirectory = None

        try
            Environment.CurrentDirectory <- root
            resetConfiguration ()
            let directory = Path.GetDirectoryName(Services.IpcFileName())
            Directory.CreateDirectory directory |> ignore
            statusDirectory <- Some directory
            action ()
        finally
            resetConfiguration ()
            Environment.CurrentDirectory <- originalDirectory

            statusDirectory
            |> Option.iter (fun directory -> Directory.Delete(directory, true))

            Directory.Delete(root, true)

    /// Writes the healthy status that a Watch for this repository and Branch published a moment ago.
    let private writeFreshStatus () =
        let current = Current()

        { Services.GraceWatchStatus.Default with
            UpdatedAt = getCurrentInstant ()
            IsStartupClaim = false
            RepositoryId = current.RepositoryId
            BranchId = current.BranchId
            ConfigurationVersionId = current.ConfigurationVersionId
            RootDirectory = current.RootDirectory
            IsWorkingTreeClean = true
            RootDirectoryId = Guid.NewGuid()
        }
        |> serialize
        |> fun json -> File.WriteAllText(Services.IpcFileName(), json)

    /// Makes each look at this repository's lock return the next scripted observation.
    let private scriptLock observations =
        let remaining = Queue<LockObservation>(observations: LockObservation list)
        let expectedPath = Path.Combine(Path.GetDirectoryName(Services.IpcFileName()), Constants.WatchLockFileName)

        Services.setWatchLockOperationsForTests
            {
                Observe =
                    fun path ->
                        path |> should equal expectedPath
                        remaining.Dequeue()
                TryTake = fun _ -> failwith "These commands must not take the Watch lock."
            }

    /// Reports whether Doctor's repair refuses.
    let private doctorRefuses () =
        (Services.captureOperationalConfigurationSnapshot "Doctor" (Current())
         |> Doctor.watchBlocksRepair)
            .Result

    /// Verifies each lock history around the read of a fresh status. The first look comes before the read and the second after it.
    [<Test>]
    let ``Doctor and journal clearing refuse for a fresh status unless its Watch has stopped`` () =
        withTempRepo (fun () ->
            writeFreshStatus ()

            for description, observations, expected in
                [
                    "Watch is running", [ Held; Held ], true
                    "Watch was killed", [ Free; Free ], false
                    "Watch took its lock while the status was read", [ Free; Held ], true
                    "Watch stopped while the status was read", [ Held; Free ], false
                    "the lock can't be checked", [ Unknown; Unknown ], true
                ] do
                scriptLock observations
                Assert.That(doctorRefuses (), Is.EqualTo(expected), $"Doctor, when {description}")

                scriptLock observations
                let refusal = Maintenance.journalClearRefusal().Result
                Assert.That(refusal.IsSome, Is.EqualTo(expected), $"Journal clearing, when {description}")

                refusal
                |> Option.iter (fun reason -> reason |> should contain "Grace Watch is running"))

    /// Verifies that journal clearing still refuses while the status can't be read. A starting Watch holds it open before it
    /// takes the lock, so a free lock doesn't make this case safe.
    [<Test>]
    let ``journal clearing refuses an unreadable status even when the lock is free`` () =
        withTempRepo (fun () ->
            File.WriteAllText(Services.IpcFileName(), "{")
            scriptLock [ Free; Free ]

            Maintenance.journalClearRefusal().Result.Value
            |> should contain "could not be read")
