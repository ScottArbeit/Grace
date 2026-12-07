namespace Grace.Server.Tests

open System
open System.Threading.Tasks

/// Splits one Service Bus wait timeout into positive per-receive waits, reading the clock once per iteration.
module ServiceBusReceiveBudget =

    /// Returns the next receive wait, capped at maximumWait, or None once the timeout has been used up.
    let nextReceiveWait (maximumWait: TimeSpan) (timeout: TimeSpan) (elapsed: TimeSpan) =
        let remaining = timeout - elapsed

        if remaining <= TimeSpan.Zero then None
        elif remaining < maximumWait then Some remaining
        else Some maximumWait

    /// Receives until tryMatch accepts a message, or returns None once the timeout has been used up.
    let receiveUntilAsync
        (maximumWait: TimeSpan)
        (timeout: TimeSpan)
        (elapsed: unit -> TimeSpan)
        (receive: TimeSpan -> Task<'message option>)
        (tryMatch: 'message -> 'result option)
        =
        task {
            let mutable found: 'result option = None
            let mutable budgetSpent = false

            while found.IsNone && not budgetSpent do
                match nextReceiveWait maximumWait timeout (elapsed ()) with
                | None -> budgetSpent <- true
                | Some waitTime ->
                    match! receive waitTime with
                    | Some message -> found <- tryMatch message
                    | None -> ()

            return found
        }
