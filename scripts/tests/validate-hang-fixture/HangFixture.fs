namespace Grace.ValidateHangFixture

open NUnit.Framework
open System.Threading

/// How long a waiting test or setup blocks. It outlasts the few-second hang timeout the script test uses, and bounds
/// the run when the hang diagnostic is missing.
module Wait =
    let milliseconds = 30_000

/// Passes at once.
[<TestFixture>]
type Quick() =
    [<Test>]
    member _.Passes() = Assert.Pass()

/// Waits inside a test, so the blame collector records it as started but not finished.
[<TestFixture>]
type InTest() =
    [<Test>]
    member _.WaitsPastTheHangTimeout() = Thread.Sleep Wait.milliseconds

/// Waits in fixture setup, before any test starts, so the blame collector records no test.
[<TestFixture>]
type InSetup() =
    [<OneTimeSetUp>]
    member _.WaitsBeforeAnyTest() = Thread.Sleep Wait.milliseconds

    [<Test>]
    member _.NeverStarts() = Assert.Pass()
