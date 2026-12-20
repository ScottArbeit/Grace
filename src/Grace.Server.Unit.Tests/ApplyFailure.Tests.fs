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
        let logger = Grace.Server.Program.FileLogger("ValidateIdsMiddleware.Server", LogLevel.Error, writer, (fun () -> scopes)) :> ILogger
        use scope = scopes.Push($"SpanId:1234567890abcdef, TraceId:{trace}, ParentId:0123456789abcdef => {detail}")
        logger.LogError(error, "2026-12-12T12:36:29Z: An unhandled exception occurred in the ValidateIdsMiddleware middleware.")

    /// Write a middleware failure with private scope data.
    let log = logWithScope "private-scope"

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
