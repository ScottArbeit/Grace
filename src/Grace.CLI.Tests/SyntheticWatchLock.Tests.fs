namespace Grace.CLI.Tests

open Grace.CLI
open Grace.CLI.Command
open NUnit.Framework
open NUnit.Framework.Interfaces
open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO

/// Replaces the Watch lock with an in-memory one, so no test in this assembly opens a real lock file.
module SyntheticWatchLock =

    /// Makes the lock look held by another Watch until the current test ends.
    let mutable anotherWatchIsRunning = false

    /// The locks that claims in the current test hold, by path. The value identifies the claim that took the lock.
    let private taken = ConcurrentDictionary<string, obj>()

    /// Reports a running Watch when a claim holds the lock. Many tests write a Watch status without a claim, so a status file
    /// that is present and closed also counts. A starting Watch keeps that file open, so its own check sees a free lock.
    let private observe (lockPath: string) =
        let statusPath = Path.Combine(Path.GetDirectoryName(lockPath), Grace.Shared.Constants.IpcFileName)

        if anotherWatchIsRunning
           || taken.ContainsKey lockPath then
            WatchSession.Held
        else
            try
                use _ = new FileStream(statusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
                WatchSession.Held
            with
            | :? IOException -> WatchSession.Free

    /// Gives the lock to one caller at a time without opening a file. Disposing the result releases only that caller's lock.
    let private tryTake (lockPath: string) =
        let owner = obj ()

        if taken.TryAdd(lockPath, owner) then
            Some
                { new IDisposable with
                    member _.Dispose() =
                        taken.TryRemove(KeyValuePair(lockPath, owner))
                        |> ignore
                }
        else
            None

    /// Installs the in-memory lock, with nothing held, before each test.
    let internal install () =
        anotherWatchIsRunning <- false
        taken.Clear()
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
