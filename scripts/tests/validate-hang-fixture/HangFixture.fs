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

/// Waits inside a test whose full name is longer than the 300 characters the hang report keeps.
[<TestFixture>]
type LongName() =
    [<Test>]
    member _.``waits past the hang timeout with a name long enough that the hang report must shorten it, far longer than any real Grace test name, so this sentence keeps going with more and more words until it is safely past the limit, and the report has to cut it off and mark the cut with three dots at the very end of its line``
        ()
        =
        Thread.Sleep Wait.milliseconds
