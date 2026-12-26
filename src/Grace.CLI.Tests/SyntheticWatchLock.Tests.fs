namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open NUnit.Framework
open NUnit.Framework.Interfaces
open System
open System.IO

/// Replaces the Watch lock with an in-memory one, so no test in this assembly opens a real lock file.
module SyntheticWatchLock =

    /// Makes the lock look held by another Watch until the current test ends.
    let mutable anotherWatchIsRunning = false

    /// Reports a running Watch when its status file is present and closed. A starting Watch keeps that file open, so its own
    /// check sees a free lock.
    let private observe (lockPath: string) =
        let statusPath = Path.Combine(Path.GetDirectoryName(lockPath), Grace.Shared.Constants.IpcFileName)

        if anotherWatchIsRunning then
            WatchSession.Held
        else
            try
                use _ = new FileStream(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
                WatchSession.Held
            with
            | :? IOException -> WatchSession.Free

    /// Gives the lock to every caller without opening a file.
    let private tryTake (_: string) =
        Some
            { new IDisposable with
                member _.Dispose() = ()
            }

    /// Installs the in-memory lock before each test.
    let internal install () =
        anotherWatchIsRunning <- false
        Services.setWatchLockOperationsForTests { Observe = observe; TryTake = tryTake }

/// Installs the in-memory Watch lock around every test in the assembly.
[<AttributeUsage(AttributeTargets.Assembly)>]
type SyntheticWatchLockAttribute() =
    inherit Attribute()

    interface ITestAction with
        member _.Targets = ActionTargets.Test
        member _.BeforeTest(_: ITest) = SyntheticWatchLock.install ()
        member _.AfterTest(_: ITest) = SyntheticWatchLock.anotherWatchIsRunning <- false

/// Applies the in-memory Watch lock to this assembly.
module SyntheticWatchLockRegistration =

    [<assembly: SyntheticWatchLock>]
    do ()
