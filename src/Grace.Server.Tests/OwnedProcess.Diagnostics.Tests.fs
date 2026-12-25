namespace Grace.Server.TestDiagnostics

open NUnit.Framework
open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks

/// Waits for a process that a test started, and stops it if it doesn't finish.
module internal OwnedProcess =

    /// Returns the process's standard output once it has exited and both of its redirected streams have closed. If that
    /// takes longer than `limit`, stops the process and its children, waits for them to let go of the streams, and fails.
    /// The failure names only `description`, never the arguments or captured output.
    let readOutputToExitAsync (limit: TimeSpan) (description: string) (ownedProcess: Process) =
        task {
            let standardOutput = ownedProcess.StandardOutput.ReadToEndAsync()
            let standardError = ownedProcess.StandardError.ReadToEndAsync()
            let finished = Task.WhenAll(standardOutput, standardError, ownedProcess.WaitForExitAsync())

            try
                do! finished.WaitAsync(limit)
            with
            | :? TimeoutException ->
                ownedProcess.Kill(entireProcessTree = true)

                try
                    do! finished.WaitAsync(TimeSpan.FromSeconds(30.0))
                with
                | :? TimeoutException -> invalidOp $"{description} did not finish within {limit}, and did not exit after it was stopped."

                invalidOp $"{description} did not finish within {limit}, so it was stopped."

            return! standardOutput
        }

/// Checks OwnedProcess with synthetic PowerShell processes. Its namespace keeps it outside the Aspire setup.
[<Parallelizable(ParallelScope.All)>]
type OwnedProcessTests() =

    /// A process that hangs is stopped at the limit along with its child, and its working directory can then be deleted.
    [<Test>]
    member _.HungProcessAndItsChildAreStopped() =
        task {
            let workingDirectory = Path.Combine(Path.GetTempPath(), $"grace-1783-{Guid.NewGuid():N}")
            let childIdPath = Path.Combine(workingDirectory, "child-id")

            Directory.CreateDirectory(workingDirectory)
            |> ignore

            let startInfo = ProcessStartInfo("pwsh")
            startInfo.WorkingDirectory <- workingDirectory
            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            startInfo.UseShellExecute <- false

            // The parent waits for its child. The child moves its process ID into place once the ID is fully written, then
            // sleeps for longer than this test can take.
            for argument in
                [
                    "-NoProfile"
                    "-Command"
                    "pwsh -NoProfile -Command 'Set-Content partial $PID; Move-Item partial child-id; Start-Sleep 300'"
                ] do
                startInfo.ArgumentList.Add(argument)

            use parent = new Process(StartInfo = startInfo)
            Assert.That(parent.Start(), Is.True)

            try
                let ready = SpinWait.SpinUntil((fun () -> File.Exists childIdPath || parent.HasExited), TimeSpan.FromSeconds(60.0))
                Assert.That(ready && not parent.HasExited, Is.True, "The synthetic child did not start.")
                use child = Process.GetProcessById(int (File.ReadAllText childIdPath))

                let! error =
                    Assert.ThrowsAsync<InvalidOperationException> (fun () ->
                        parent
                        |> OwnedProcess.readOutputToExitAsync (TimeSpan.FromSeconds(1.0)) "The synthetic process"
                        :> Task)

                Assert.That(error.Message, Does.EndWith("so it was stopped."))
                Assert.That(parent.HasExited, Is.True, "The parent is still running.")
                Assert.That(child.WaitForExit(10000), Is.True, "The child is still running.")
                Directory.Delete(workingDirectory, true)
                Assert.That(Directory.Exists workingDirectory, Is.False)
            finally
                if not parent.HasExited then
                    parent.Kill(entireProcessTree = true)
                    parent.WaitForExit(10000) |> ignore

                if Directory.Exists workingDirectory then
                    Directory.Delete(workingDirectory, true)
        }
