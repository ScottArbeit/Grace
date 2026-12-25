namespace Grace.Server.Tests

open Microsoft.Extensions.Logging
open NUnit.Framework
open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks

/// Exercises the Watch diagnostic on a shared file without starting the hosted suite.
[<TestFixture>]
type ApplyFailureTests() =
    /// Hold the reader at the request boundary while the server logger appends records.
    let capture prefix write =
        task {
            let path = Path.GetTempFileName()
            use file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite ||| FileShare.Delete, 4096, FileOptions.DeleteOnClose)
            use writer = new StreamWriter(file)
            writer.AutoFlush <- true
            writer.Write(prefix: string)
            use reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete, 1)
            reader.Seek(0L, SeekOrigin.End) |> ignore
            let trace = ActivityTraceId.CreateRandom()
            do! (write writer trace: Task)
            file.Flush()
            return! ApplyFailure.applyFailureCategoryAsync reader trace
        }

    /// Use the server's actual record formatting and lock across concurrent writers.
    let logWithScope detail writer (trace: ActivityTraceId) (error: exn) =
        let scopes = LoggerExternalScopeProvider() :> IExternalScopeProvider
        let logger = Grace.Server.Program.FileLogger("RequestFailure.Server", LogLevel.Error, writer, (fun () -> scopes)) :> ILogger
        use scope = scopes.Push($"SpanId:1234567890abcdef, TraceId:{trace}, ParentId:0123456789abcdef => {detail}")

        logger.LogError(
            error,
            "2026-12-12T12:36:29Z: Node: synthetic; CorrelationId: synthetic; Path: /promotion-set/apply; The request failed with an exception."
        )

    /// Write a request failure with private scope data.
    let log = logWithScope "private-scope"

    /// Orleans' warning or exception text for one call that got no response, as the server log records it.
    let unanswered (caller: string) (callee: string) (grain: string) (call: string) =
        $"for message: 'Request [S127.0.0.1:1:1 {caller}]->[S127.0.0.1:1:1 {callee}] Grace.Actors.Interfaces.I{grain}Actor"
        + $"[(Grace.Actors.Interfaces.I{grain}Actor)Grace.Actors.{grain}+{grain}Actor].{call}(System.String) #1'."

    /// Other traces can exceed the old budget on both sides of the target.
    [<TestCase(true, "timeout")>]
    [<TestCase(false, "invalid-operation")>]
    member _.ConcurrentErrorsRemainPrivate(timeout: bool, expected: string) =
        task {
            let! actual =
                capture "previous\n" (fun writer trace ->
                    let noise () =
                        let other = ActivityTraceId.CreateRandom()

                        for _ in 1..100 do
                            log writer other (Exception(String.replicate 512 "λ"))

                    noise ()
                    let concurrent = Task.Run(Action noise)
                    let message = $"private-message {trace} /private/path\n   at Private.Stack()"

                    log
                        writer
                        trace
                        (if timeout then
                             TimeoutException(message) :> exn
                         else
                             InvalidOperationException(message))

                    Task.WhenAll(concurrent, Task.Run(Action noise)))

            Assert.That(actual, Is.EqualTo(expected))
        }

    /// A second match outside the first buffer invalidates an otherwise usable exception.
    [<Test>]
    member _.DuplicateAcrossBuffersIsAmbiguous() =
        task {
            let! actual =
                capture "" (fun writer trace ->
                    log writer trace (TimeoutException())

                    for _ in 1..80 do
                        writer.WriteLine(String.replicate 1024 "x")

                    log writer trace (InvalidOperationException())
                    Task.CompletedTask)

            Assert.That(actual, Is.EqualTo("unknown reason=ambiguous"))
        }

    /// Never use a plausible match when the interval is incomplete or corrupt.
    [<TestCase("partial", "", "incomplete")>]
    [<TestCase("ok\n", "partial", "incomplete")>]
    [<TestCase("ok\n", "truncate", "truncated")>]
    [<TestCase("", "bad-utf8", "unreadable")>]
    [<TestCase("", "budget", "oversized")>]
    [<TestCase("", "long-line", "oversized")>]
    member _.LostEvidenceIsUnknown(prefix: string, tail: string, reason: string) =
        task {
            let! actual =
                capture prefix (fun writer trace ->
                    log writer trace (TimeoutException("private"))

                    match tail with
                    | "truncate" -> writer.BaseStream.SetLength(0L)
                    | "bad-utf8" -> writer.BaseStream.Write([| 255uy; 10uy |])
                    | "budget" -> writer.BaseStream.SetLength(16777217L)
                    | "long-line" -> writer.WriteLine(String.replicate 70000 "x")
                    | _ -> writer.Write(tail)

                    Task.CompletedTask)

            Assert.That(actual, Is.EqualTo($"unknown reason={reason}"))
        }

    /// A trace quoted in another request's nested scope or exception cannot identify this request.
    [<TestCase(true, "unrecognized")>]
    [<TestCase(false, "no-match")>]
    member _.UnverifiedExceptionsStayPrivate(sameTrace: bool, reason: string) =
        task {
            let! actual =
                capture "" (fun writer trace ->
                    logWithScope
                        ($"private, TraceId:{trace}, ParentId:private")
                        writer
                        (if sameTrace then trace else ActivityTraceId.CreateRandom())
                        (Exception($"private, TraceId:{trace}, ParentId:private\nSystem.TimeoutException: private"))

                    Task.CompletedTask)

            Assert.That(actual, Is.EqualTo($"unknown reason={reason}"))
        }

    /// Orleans logs each unanswered call separately, before or after the request's error. Only a call sent by the grain
    /// this request waited on may be reported. Its absence must be stated, because Orleans can log it after the response.
    [<TestCase("before", "Branch.MarkForRecompute")>]
    [<TestCase("after", "Branch.MarkForRecompute")>]
    [<TestCase("two", "ambiguous")>]
    [<TestCase("other", "not-logged")>]
    member _.TimeoutNamesOnlyTheCallItsGrainWaitedOn(order: string, inner: string) =
        task {
            let! actual =
                capture "" (fun writer trace ->
                    let orleans = Grace.Server.Program.FileLogger("Orleans.Runtime.CallbackData", LogLevel.Warning, writer, (fun () -> null)) :> ILogger

                    let warn caller grain call =
                        orleans.LogWarning(
                            "Response did not arrive on time in '00:01:00' {Call} About to break its promise.",
                            unanswered caller "privateactor/private-callee" grain call
                        )

                    let mark () = warn "promotionsetactor/private-key" "Branch" "MarkForRecompute"
                    warn "promotionsetactor/private-other" "Reference" "Handle"
                    if order = "before" || order = "two" then mark ()
                    let request = unanswered "sys.client/private" "promotionsetactor/private-key" "PromotionSet" "Handle"
                    log writer trace (TimeoutException($"Response did not arrive on time in 00:01:00 {request}"))
                    if order = "after" then mark ()

                    if order = "two" then
                        warn "promotionsetactor/private-key" "PromotionQueue" "Exists"

                    Task.CompletedTask)

            Assert.That(actual, Is.EqualTo($"timeout call=PromotionSet.Handle inner={inner}"))
        }

    /// The deepest Grace source line in this request's exception is reported without its path or message. Frames in
    /// another request's exception are ignored, on either side of this one.
    [<Test>]
    member _.ExceptionNamesItsDeepestGraceSourceLine() =
        task {
            /// An exception whose stack trace is text, as Orleans returns one from another grain.
            let thrown (frames: string list) =
                { new InvalidOperationException("private-message") with
                    member _.StackTrace = String.Join(Environment.NewLine, frames)
                }

            let frame file line = $"   at Grace.Private.Stack@1.MoveNext() in /private/src/{file}:line {line}"
            let other = thrown [ frame "Grace.Actors/Reference.Actor.fs" 7 ]

            let! actual =
                capture "" (fun writer trace ->
                    log writer (ActivityTraceId.CreateRandom()) other

                    log
                        writer
                        trace
                        (thrown [ "   at Orleans.Runtime.GrainMethodInvoker.Invoke() in /_/src/Orleans.Core/Core/GrainMethodInvoker.cs:line 94"
                                  frame "Grace.Actors/PromotionSet.Actor.fs" 2741
                                  frame "Grace.Server/PromotionSet.Server.fs" 487 ])

                    log writer (ActivityTraceId.CreateRandom()) other
                    Task.CompletedTask)

            // The object expression's type name is not System.InvalidOperationException, so the category stays unknown.
            Assert.That(actual, Is.EqualTo("unknown reason=unrecognized source=PromotionSet.Actor.fs:2741"))
        }

    /// Exception text can imitate a stack frame or an Orleans call. Only names from Grace's source and a short line
    /// number may reach public CI output, whatever the log contains.
    [<TestCase("private\n   at P.Q() in /home/private/src/Grace.Actors/PrivateCustomer.fs:line 42", "timeout source=other")>]
    [<TestCase("private\n   at P.Q() in /home/private/src/Grace.Actors/Branch.Actor.fs:line 4111111111111111", "timeout")>]
    [<TestCase("private\n   at P.Q() in /home/private/src/Grace.Actors/Branch.Actor.fs:line ٤٢", "timeout")>]
    [<TestCase("[a private/1]->[b private/2] Grace.Actors.Interfaces.IPrivateActor.Customer(", "timeout call=other inner=not-logged")>]
    [<TestCase("[a private/1]->[b private/2] Grace.Actors.Interfaces.IBranchActor.Customer(", "timeout call=other inner=not-logged")>]
    [<TestCase("[a private/1]->[b private/2] Grace.Actors.Interfaces.IBranchActor.Get", "timeout")>]
    member _.ImitatedEvidenceExposesNothingPrivate(message: string, expected: string) =
        task {
            let! actual =
                capture "" (fun writer trace ->
                    log writer trace (TimeoutException message)
                    Task.CompletedTask)

            Assert.That(actual, Is.EqualTo expected)
        }

    /// Lost evidence reports only its fixed reason, even when the readable part names a stage.
    [<TestCase(true, "ambiguous")>]
    [<TestCase(false, "incomplete")>]
    member _.UnusableIntervalsOmitTheStage(duplicate: bool, reason: string) =
        task {
            let! actual =
                capture "" (fun writer trace ->
                    let request = unanswered "sys.client/private" "promotionsetactor/private-key" "PromotionSet" "Handle"
                    log writer trace (TimeoutException request)

                    if duplicate then
                        log writer trace (TimeoutException request)
                    else
                        writer.Write "private partial"

                    Task.CompletedTask)

            Assert.That(actual, Is.EqualTo($"unknown reason={reason}"))
        }
