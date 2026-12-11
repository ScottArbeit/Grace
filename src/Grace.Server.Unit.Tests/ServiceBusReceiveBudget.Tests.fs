namespace Grace.Server.Tests

open NUnit.Framework
open System
open System.Collections.Generic
open System.Threading.Tasks

/// Proves the hosted Service Bus wait helpers never ask the receiver for a wait that is not positive.
[<TestFixture>]
type ServiceBusReceiveBudgetTests() =

    let second = TimeSpan.FromSeconds(1.0)
    let timeout = TimeSpan.FromSeconds(5.0)

    /// Runs receiveUntilAsync against a fake clock and receiver; each clock read advances the clock by readCost, and each
    /// receive advances it by its wait plus overshoot.
    let runFakeWithReadCost (readCost: TimeSpan) (overshoot: TimeSpan) (messages: int option list) (tryMatch: int -> string option) =
        let mutable now = TimeSpan.Zero
        let waits = List<TimeSpan>()
        let pending = Queue<int option>(messages)

        let receive (waitTime: TimeSpan) =
            if waitTime <= TimeSpan.Zero then
                raise (ArgumentOutOfRangeException("maxWaitTime", $"Fake receiver was given a non-positive wait {waitTime}."))

            waits.Add waitTime
            now <- now + waitTime + overshoot
            Task.FromResult(if pending.Count > 0 then pending.Dequeue() else None)

        let elapsed () =
            let reading = now
            now <- now + readCost
            reading

        let result =
            (ServiceBusReceiveBudget.receiveUntilAsync second timeout elapsed receive tryMatch)
                .GetAwaiter()
                .GetResult()

        result, List.ofSeq waits

    let runFake overshoot messages tryMatch = runFakeWithReadCost TimeSpan.Zero overshoot messages tryMatch

    /// Verifies a budget used up exactly stops waiting instead of receiving for zero time.
    [<Test>]
    member _.``budget exactly used up returns no wait``() =
        Assert.That(ServiceBusReceiveBudget.nextReceiveWait second timeout timeout, Is.EqualTo(None: TimeSpan option))

    /// Verifies an overshot budget stops waiting instead of receiving for a negative time.
    [<Test>]
    member _.``budget overshot returns no wait``() =
        let elapsed = timeout + TimeSpan.FromMilliseconds(3.0)
        Assert.That(ServiceBusReceiveBudget.nextReceiveWait second timeout elapsed, Is.EqualTo(None: TimeSpan option))

    /// Verifies a remaining budget below the cap is used as the wait.
    [<Test>]
    member _.``remaining below one second is the wait``() =
        let elapsed = timeout - TimeSpan.FromMilliseconds(250.0)

        match ServiceBusReceiveBudget.nextReceiveWait second timeout elapsed with
        | Some waitTime ->
            Assert.That(waitTime, Is.EqualTo(TimeSpan.FromMilliseconds(250.0)))
            Assert.That(waitTime, Is.GreaterThan(TimeSpan.Zero))
        | None -> Assert.Fail("A positive remaining budget must produce a wait.")

    /// Verifies a single tick of remaining budget still produces a positive wait.
    [<Test>]
    member _.``one tick remaining is a positive wait``() =
        let elapsed = timeout - TimeSpan.FromTicks(1L)
        Assert.That(ServiceBusReceiveBudget.nextReceiveWait second timeout elapsed, Is.EqualTo(Some(TimeSpan.FromTicks(1L))))

    /// Verifies a remaining budget above the cap waits for the cap only.
    [<Test>]
    member _.``remaining above one second is capped at one second``() =
        let elapsed = TimeSpan.FromSeconds(1.5)
        Assert.That(ServiceBusReceiveBudget.nextReceiveWait second timeout elapsed, Is.EqualTo(Some second))

    /// Verifies the loop spends the budget in positive waits and returns None when nothing matches.
    [<Test>]
    member _.``loop returns None once the budget is spent without a non-positive wait``() =
        let result, waits = runFake TimeSpan.Zero [] (fun _ -> Some "unexpected")

        Assert.That(result, Is.EqualTo(None: string option))

        Assert.That(
            waits,
            Is.EqualTo(
                [
                    second
                    second
                    second
                    second
                    second
                ]
            )
        )

    /// Verifies the loop stops cleanly when receives overrun the clock to exactly the timeout (250 ms) or past it (700 ms).
    [<TestCase(250.0)>]
    [<TestCase(700.0)>]
    member _.``loop stops without receiving when receives overrun the budget``(overshootMilliseconds: float) =
        let result, waits = runFake (TimeSpan.FromMilliseconds(overshootMilliseconds)) [] (fun _ -> None)

        Assert.That(result, Is.EqualTo(None: string option))

        Assert.That(
            waits
            |> List.forall (fun waitTime -> waitTime > TimeSpan.Zero),
            Is.True
        )

        Assert.That(
            waits
            |> List.sumBy (fun waitTime -> waitTime.Ticks),
            Is.LessThanOrEqualTo(timeout.Ticks)
        )

    /// Verifies the loop keeps receiving past unmatched messages and returns the first match.
    [<Test>]
    member _.``loop returns the match when the predicate hits``() =
        let tryMatch value = if value = 7 then Some $"matched {value}" else None
        let result, waits = runFake TimeSpan.Zero [ Some 3; None; Some 7; Some 9 ] tryMatch

        Assert.That(result, Is.EqualTo(Some "matched 7"))
        Assert.That(waits.Length, Is.EqualTo(3))

    /// Verifies the budget is read once per iteration: time passing between two reads cannot turn into a zero wait.
    [<Test>]
    member _.``loop never passes a non-positive wait while the clock moves between reads``() =
        let result, waits = runFakeWithReadCost (TimeSpan.FromMilliseconds(600.0)) TimeSpan.Zero [] (fun _ -> None)

        Assert.That(result, Is.EqualTo(None: string option))

        Assert.That(
            waits,
            Is.EqualTo(
                [
                    second
                    second
                    second
                    TimeSpan.FromMilliseconds(200.0)
                ]
            )
        )
