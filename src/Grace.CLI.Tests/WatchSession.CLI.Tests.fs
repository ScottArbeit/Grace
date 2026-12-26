namespace Grace.CLI.Tests

open FsUnit
open Grace.CLI
open Grace.CLI.Command
open Grace.CLI.WatchSession
open Grace.Shared.Client.Configuration
open NUnit.Framework
open System
open System.IO
open System.Threading
open System.Threading.Tasks

/// Runs the Watch startup and command rules in memory. These tests open no lock, start no Watch, and run no command.
module WatchSessionTests =

    /// The configuration version that the stopped Watch and the command both loaded.
    let private version = Guid.NewGuid()

    /// Creates a disposable that runs one action when it is disposed.
    let private disposable onDispose =
        { new IDisposable with
            member _.Dispose() = onDispose ()
        }

    /// Waits for no time between attempts.
    let private noPause () = Task.FromResult(())

    /// Runs a start with three attempts for each file, then returns its result and the order of its steps.
    /// The status and the lock open on the given attempt.
    let private runStart statusOpensOn (observed: LockObservation) lockOpensOn =
        let calls = ResizeArray<string>()
        let mutable statusTries = 0
        let mutable lockTries = 0

        let operations: StartupOperations<IDisposable, string> =
            {
                TryOpenStatus =
                    fun () ->
                        statusTries <- statusTries + 1

                        if statusTries < statusOpensOn then
                            None
                        else
                            calls.Add "open status"
                            Some(disposable (fun () -> calls.Add "close status"))
                ObserveLock =
                    fun () ->
                        calls.Add "check lock"
                        observed
                WriteClaim =
                    fun _ ->
                        calls.Add "write claim"
                        Task.FromResult "previous status"
                TryTakeLock =
                    fun () ->
                        lockTries <- lockTries + 1

                        if lockTries < lockOpensOn then
                            None
                        else
                            calls.Add "take lock"
                            Some(disposable ignore)
                Pause = noPause
            }

        let result = (start 3 operations).Result
        result |> Option.map snd, List.ofSeq calls

    /// Verifies the approved startup order.
    [<Test>]
    let ``start writes the claim before it takes the lock and closes the status last`` () =
        let previous, calls = runStart 1 Free 1
        previous |> should equal (Some "previous status")

        calls
        |> should
            equal
            [
                "open status"
                "check lock"
                "write claim"
                "take lock"
                "close status"
            ]

    /// Verifies that a second Watch leaves the first one's status alone.
    [<Test>]
    let ``start changes nothing when the lock is held or cannot be checked`` () =
        for observed in [ Held; Unknown ] do
            let previous, calls = runStart 1 observed 1
            previous |> Option.isNone |> should equal true

            calls
            |> should
                equal
                [
                    "open status"
                    "check lock"
                    "close status"
                ]

    /// Verifies that a command's short look at a file does not stop Watch from starting.
    [<Test>]
    let ``start tries again when a command briefly has either file open`` () =
        runStart 3 Free 3
        |> fst
        |> should equal (Some "previous status")

        runStart 4 Free 1
        |> snd
        |> List.isEmpty
        |> should equal true

        runStart 1 Free 4
        |> fst
        |> Option.isNone
        |> should equal true

    /// Verifies every pair of moments at which a command can check the lock and then read the status.
    [<Test>]
    let ``no command uses the status of a killed Watch while the next Watch starts`` () =
        // A killed Watch left a healthy status with the command's own version. None means that the status file is open
        // exclusively. The startup claim is not healthy, so an empty version stands for it here.
        let mutable watchLock = Free
        let mutable status = Some version
        let mutable written = version
        let moments = ResizeArray [ (watchLock, status) ]
        let record () = moments.Add((watchLock, status))

        let operations: StartupOperations<IDisposable, unit> =
            {
                TryOpenStatus =
                    fun () ->
                        status <- None
                        record ()

                        Some(
                            disposable (fun () ->
                                status <- Some written
                                record ())
                        )
                ObserveLock = fun () -> watchLock
                WriteClaim =
                    fun _ ->
                        written <- Guid.Empty
                        record ()
                        Task.FromResult(())
                TryTakeLock =
                    fun () ->
                        watchLock <- Held
                        record ()
                        Some(disposable ignore)
                Pause = noPause
            }

        (start 1 operations).Result.IsSome
        |> should equal true

        moments.Count |> should equal 5

        for first in 0 .. moments.Count - 1 do
            for second in first .. moments.Count - 1 do
                let remaining =
                    Collections.Generic.Queue [ moments[first]
                                                moments[second] ]

                // Each read takes the next moment, so the production function decides which read comes first.
                let watchIsRunning, published =
                    (readStatusAfterLock (fun () -> fst (remaining.Dequeue())) (fun () -> Task.FromResult(snd (remaining.Dequeue()))))
                        .Result

                mayUseStatus watchIsRunning version (published |> Option.defaultValue Guid.Empty)
                |> should equal false

    /// Verifies that every other combination makes the command scan.
    [<Test>]
    let ``a command uses a status only from a running Watch with the same nonempty version`` () =
        mayUseStatus true version version
        |> should equal true

        mayUseStatus false version version
        |> should equal false

        mayUseStatus true (Guid.NewGuid()) version
        |> should equal false

        mayUseStatus true Guid.Empty Guid.Empty
        |> should equal false

        for observed, expected in
            [
                Held, true
                Free, false
                Unknown, false
            ] do
            (readStatusAfterLock (fun () -> observed) (fun () -> Task.FromResult(())))
                .Result
            |> fst
            |> should equal expected

    /// Verifies that only the empty version separates what Watch may confirm from what a command may use.
    [<Test>]
    let ``Watch confirms its own status without a version but never another version or a stopped Watch`` () =
        mayConfirmOwnStatus true Guid.Empty Guid.Empty
        |> should equal true

        mayUseStatus true Guid.Empty Guid.Empty
        |> should equal false

        mayConfirmOwnStatus true version version
        |> should equal true

        for watchIsRunning, selected, published in
            [
                false, version, version
                false, Guid.Empty, Guid.Empty
                true, version, Guid.Empty
                true, Guid.Empty, version
                true, version, Guid.NewGuid()
            ] do
            mayConfirmOwnStatus watchIsRunning selected published
            |> should equal false

    /// Verifies that a switch to another Branch and back does not bring an old status back into use.
    [<Test>]
    let ``every configuration save gets a new version`` () =
        let path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"watch-session-{Guid.NewGuid():N}.json")
        let configuration = GraceConfiguration()

        /// Saves once and returns the version in the file, after checking that memory has the same one.
        let save () =
            saveConfigFile path configuration
            let saved = Grace.Shared.Utilities.deserialize<GraceConfiguration> (File.ReadAllText path)

            saved.ConfigurationVersionId
            |> should equal configuration.ConfigurationVersionId

            saved.ConfigurationVersionId

        try
            let first = save ()
            let second = save ()
            let third = save ()

            [ Guid.Empty; first; second; third ]
            |> List.distinct
            |> List.length
            |> should equal 4
        finally
            File.Delete path

    /// Verifies the version that a status gets when the configuration changes between the Grace Status read and the write.
    [<Test>]
    let ``a status keeps the version that was current before its Grace Status read`` () =
        let hold = ConfigurationVersionHold()
        let older, newer = Guid.NewGuid(), Guid.NewGuid()
        hold.Renew newer
        hold.Held.IsNone |> should equal true

        let captured =
            use _ = hold.Start older
            hold.Held |> should equal (Some older)

            (task {
                use _ = hold.Start newer
                do! Task.Yield()
                hold.Held |> should equal (Some newer)
            })
                .Wait()

            hold.Held |> should equal (Some older)

            // A Branch reload inside awaited work moves the hold for the caller too.
            (task { hold.Renew newer }).Wait()
            hold.Held |> should equal (Some newer)
            ExecutionContext.Capture()

        hold.Held.IsNone |> should equal true

        // A file watcher enabled during the hold keeps this flow. It must not keep the old version.
        let mutable heldLater = Some older
        ExecutionContext.Run(captured, (fun _ -> heldLater <- hold.Held), null)
        heldLater.IsNone |> should equal true

    /// Verifies the Issue #1750 decision: a status file that stays open delays the move, and never cancels it.
    [<Test>]
    let ``Watch asks to move on a later tick when the old status file stays open`` () =
        let mutable activations = 0
        let activate () = activations <- activations + 1

        (activateBranchAfterRetireFailure false activate)
            .IsSome
        |> should equal true

        activations |> should equal 0

        (activateBranchAfterRetireFailure true activate)
            .IsNone
        |> should equal true

        activations |> should equal 1

        (activateBranchAfterRetireFailure true (fun () -> failwith "locked"))
            .IsSome
        |> should equal true

    /// Verifies which Connect results save the configuration a second time.
    [<Test>]
    let ``Connect saves its configuration again only after Grace Status is correct`` () =
        match WorkingDirectoryUpdateContracts.Failure.create "test failure" with
        | Error error -> Assert.Fail error
        | Ok failure ->
            let receipt = Unchecked.defaultof<WorkingDirectoryUpdateContracts.Receipt>

            for outcome, expected in
                [
                    WorkingDirectoryUpdateContracts.Outcome.Updated receipt, true
                    WorkingDirectoryUpdateContracts.Outcome.Unchanged receipt, true
                    WorkingDirectoryUpdateContracts.Outcome.FinalizationIncomplete(receipt, failure), true
                    WorkingDirectoryUpdateContracts.Outcome.Rejected failure, false
                    WorkingDirectoryUpdateContracts.Outcome.UpdateIncomplete failure, false
                ] do
                Connect.savesConfigurationAfterStatus outcome
                |> should equal expected
