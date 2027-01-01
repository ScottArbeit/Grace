# Runs run-bounded.ps1 as a real process around synthetic children and checks what its caller receives: stdout, stderr,
# and the exit code. Every value the children print is fake.
#
# Isolation: the suite runs only when its launcher started it with an environment built by
# fixtures/run-bounded-isolation.ps1 and passed the same nonce as -LaunchNonce. It reads the one marker variable by
# name, and only when that matches does it list its variable names (never values) and require exactly the allowed set.
# Otherwise it refuses before creating any folder or starting anything. Every process the suite starts gets a fresh
# isolated environment with the same nonce plus the case's synthetic variables, and the exact key set is checked
# before the process may start anything. The check runs only after PowerShell has started with whatever environment
# its launcher gave it, so it catches an accidental direct launch. The launcher provides the isolation.
#
# Containment: the suite starts every process through fixtures/run-bounded-shim.ps1. It puts each shim in a new job
# object of its own (the suite itself is not a member) before the shim starts anything. After a case it records the exit
# code, the output, and how many of the case's processes were still running; then it terminates the case's job, waits
# until the job is empty, and closes the job handle only once the job is empty. A job that won't empty, or a shim that
# couldn't be put in its job, is an infrastructure error and stops the remaining cases. The suite never looks processes
# up by name, command line, or file, and never stops a process that is not in one of its jobs or that it didn't start.
#
# Results: each assertion has an ID and is pass, fail, or incomplete. An assertion is incomplete, never fail, when the
# case lacks the evidence it depends on: the command started and, for most assertions, finished. Any other error in a
# case is an infrastructure error, recorded separately. With -ResultsFile, the suite replaces the results JSON
# atomically after every case and writes each case's output next to it. The suite exits 1 unless every assertion
# passed, no infrastructure error occurred, and the suite completed.
[CmdletBinding()]
param(
    [string]$ResultsFile,

    # The nonce the launcher put in GRACE_RUN_BOUNDED_ISOLATED.
    [string]$LaunchNonce,

    # The most memory any process of the huge-line and flood cases may commit. 0 measures without asserting.
    [int]$MemoryLimitMB = 750
)
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$script:wrapper = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../run-bounded.ps1'))
$script:fakeChild = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'fixtures/run-bounded-fake-child.ps1'))
$script:recordArgs = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'fixtures/run-bounded-record-args.ps1'))
$script:shim = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'fixtures/run-bounded-shim.ps1'))
. (Join-Path $PSScriptRoot 'fixtures/run-bounded-isolation.ps1')
$script:pwsh = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
$script:resultsPath = if ($ResultsFile) { [IO.Path]::GetFullPath($ResultsFile) } else { $null }
$script:caseOutputRoot = if ($script:resultsPath) { Join-Path ([IO.Path]::GetDirectoryName($script:resultsPath)) 'cases' } else { $null }
$script:assertions = [ordered]@{}
$script:measurements = [ordered]@{}
$script:infrastructureErrors = [Collections.Generic.List[object]]::new()
$script:incompleteCases = [Collections.Generic.List[string]]::new()
$script:skippedCases = [Collections.Generic.List[string]]::new()
$script:setupCompleted = $false
$script:suiteCompleted = $false
$script:stopCases = $false
$script:keptJobs = [Collections.Generic.List[IntPtr]]::new()
$script:currentCase = 'setup'
$script:evidence = $true
$script:isolatedEnvironment = $null

# Characters of each stream kept per case. The reader drains the rest.
$CaptureLimit = 1000000

#region Results

function Write-Line([string]$Text) { [Console]::Out.WriteLine($Text) }

# Replaces the results file atomically, so a stopped suite leaves the last complete results.
function Save-Results {
    if (-not $script:resultsPath) { return }
    $results = [ordered]@{
        setupCompleted = $script:setupCompleted
        suiteCompleted = $script:suiteCompleted
        memoryLimitMB = $MemoryLimitMB
        measurements = $script:measurements
        assertions = $script:assertions
        incompleteCases = @($script:incompleteCases)
        skippedCases = @($script:skippedCases)
        infrastructureErrors = @($script:infrastructureErrors)
    }
    $temporary = "$($script:resultsPath).$([guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($temporary, ($results | ConvertTo-Json -Depth 4))
    [IO.File]::Move($temporary, $script:resultsPath, $true)
}

# Records one assertion. Without the evidence it depends on (by default, the case's command started and finished) it
# is recorded incomplete. A failure is kept even if the same ID passes or is incomplete later.
function Assert-That([string]$Id, [bool]$Condition, [string]$Message, $Evidence = $null) {
    $observed = if ($null -eq $Evidence) { $script:evidence } else { [bool]$Evidence }
    if (-not $observed) {
        if ($script:assertions[$Id] -ne 'fail') { $script:assertions[$Id] = 'incomplete' }
        if (-not $script:incompleteCases.Contains($script:currentCase)) { $script:incompleteCases.Add($script:currentCase) }
        Write-Line "INCOMPLETE: $Id"
    } elseif ($Condition) {
        if (-not $script:assertions.Contains($Id)) { $script:assertions[$Id] = 'pass' }
        Write-Line "PASS: $Id"
    } else {
        $script:assertions[$Id] = 'fail'
        Write-Line "FAIL: ${Id}: $Message"
    }
}

function Add-InfrastructureError([string]$Case, [string]$Detail) {
    if ($Detail.Length -gt 300) { $Detail = $Detail.Substring(0, 300) + ' ...' }
    $script:infrastructureErrors.Add([ordered]@{ case = $Case; detail = $Detail })
    Write-Line "INFRASTRUCTURE: ${Case}: $Detail"
}

# Sets the evidence later assertions in the case depend on: the command started and finished.
function Use-Evidence($Result) { $script:evidence = $Result.Started -and $Result.Finished }

# Runs one case. An exception is an infrastructure error, not an assertion. After a cleanup that couldn't be verified,
# the remaining cases are skipped.
function Invoke-Case([string]$Case, [scriptblock]$Body) {
    if ($script:stopCases) {
        $script:skippedCases.Add($Case)
        Write-Line "SKIPPED: $Case"
        Save-Results
        return
    }

    $script:currentCase = $Case
    $script:evidence = $true
    try {
        $null = & $Body
    } catch {
        Add-InfrastructureError $Case ("unexpected {0}: {1}" -f $_.Exception.GetType().Name, $_.Exception.Message)
    } finally {
        Save-Results
    }
}

#endregion

#region Owned jobs and bounded capture

$nativeSource = @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class GraceRunBoundedTestJob
{
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicAccountingInformation
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    const int JobObjectBasicAccountingInformation = 1;
    const int JobObjectExtendedLimitInformation = 9;
    const uint KillOnJobClose = 0x2000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int informationClass, ref ExtendedLimitInformation information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryInformationJobObject")]
    static extern bool QueryAccounting(IntPtr job, int informationClass, out BasicAccountingInformation information, int length, IntPtr returned);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryInformationJobObject")]
    static extern bool QueryLimits(IntPtr job, int informationClass, out ExtendedLimitInformation information, int length, IntPtr returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    // A new job that stops its members when its last handle closes, so a suite that dies still leaves nothing behind.
    public static IntPtr Create()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var limits = new ExtendedLimitInformation();
        limits.BasicLimitInformation.LimitFlags = KillOnJobClose;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf(typeof(ExtendedLimitInformation))))
        {
            int error = Marshal.GetLastWin32Error();
            CloseHandle(job);
            throw new Win32Exception(error);
        }

        return job;
    }

    public static void Assign(IntPtr job, IntPtr process)
    {
        if (!AssignProcessToJobObject(job, process)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static int ActiveProcesses(IntPtr job)
    {
        BasicAccountingInformation information;
        if (!QueryAccounting(job, JobObjectBasicAccountingInformation, out information, Marshal.SizeOf(typeof(BasicAccountingInformation)), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (int)information.ActiveProcesses;
    }

    // How many processes have ever been members.
    public static int TotalProcesses(IntPtr job)
    {
        BasicAccountingInformation information;
        if (!QueryAccounting(job, JobObjectBasicAccountingInformation, out information, Marshal.SizeOf(typeof(BasicAccountingInformation)), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (int)information.TotalProcesses;
    }

    // The most memory any one member has committed.
    public static long PeakProcessMemory(IntPtr job)
    {
        ExtendedLimitInformation information;
        if (!QueryLimits(job, JobObjectExtendedLimitInformation, out information, Marshal.SizeOf(typeof(ExtendedLimitInformation)), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return (long)information.PeakProcessMemoryUsed.ToUInt64();
    }

    public static void Terminate(IntPtr job)
    {
        if (!TerminateJobObject(job, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // Whether the handle was closed.
    public static bool Close(IntPtr job)
    {
        return CloseHandle(job);
    }
}

// Reads the entire stream on its own thread and keeps at most limit characters.
public sealed class GraceRunBoundedTestCapture
{
    readonly StringBuilder text = new StringBuilder();
    readonly ManualResetEventSlim done = new ManualResetEventSlim(false);
    readonly int limit;

    public GraceRunBoundedTestCapture(Stream stream, int limit)
    {
        this.limit = limit;
        var thread = new Thread(() => Pump(stream));
        thread.IsBackground = true;
        thread.Start();
    }

    void Pump(Stream stream)
    {
        var buffer = new char[8192];
        try
        {
            var reader = new StreamReader(stream, new UTF8Encoding(false));
            int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                lock (text)
                {
                    int room = limit - text.Length;
                    if (room > 0) text.Append(buffer, 0, Math.Min(room, count));
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            done.Set();
        }
    }

    public bool Wait(int milliseconds) { return done.Wait(milliseconds); }
    public string Text { get { lock (text) return text.ToString(); } }
}
'@

function New-CaseDirectory([string]$Case) {
    $directory = Join-Path $script:workRoot ($Case -replace '[^A-Za-z0-9]+', '-')
    [void](New-Item -ItemType Directory -Path $directory)
    $directory
}

# Terminates a job, waits until it is empty, and closes its handle only then. Returns whether the job was emptied. A job
# that can't be emptied keeps its handle and stops the remaining cases.
function Stop-OwnedJob([string]$Case, [IntPtr]$Job) {
    try {
        [GraceRunBoundedTestJob]::Terminate($Job)
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ([GraceRunBoundedTestJob]::ActiveProcesses($Job) -gt 0 -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if ([GraceRunBoundedTestJob]::ActiveProcesses($Job) -eq 0) {
            if ([GraceRunBoundedTestJob]::Close($Job)) { return $true }
            Add-InfrastructureError $Case 'its job was empty but its handle could not be closed; the job handle is kept.'
        } else {
            Add-InfrastructureError $Case 'its job still had running processes after it was terminated; the job handle is kept.'
        }
    } catch {
        Add-InfrastructureError $Case "its job could not be terminated or checked ($($_.Exception.GetType().Name)); the job handle is kept."
    }

    $script:keptJobs.Add($Job)
    $script:stopCases = $true
    $false
}

# Starts $Command through the shim with the isolated environment plus $Synthetic, inside a new job this suite owns, or
# inside $Job when given. The exact environment keys are checked before the shim starts. The shim starts nothing until
# the go file exists, and the go file is created only after the shim is in the job.
function Start-Owned {
    param([string]$Case, [string[]]$Command, [hashtable]$Synthetic = @{}, [IntPtr]$Job = [IntPtr]::Zero,
        [string]$WorkingDirectory)

    $directory = New-CaseDirectory "$Case-shim"
    $commandFile = Join-Path $directory 'command.json'
    $goFile = Join-Path $directory 'go'
    $killFile = Join-Path $directory 'kill'
    $startedFile = Join-Path $directory 'started'
    [IO.File]::WriteAllText($commandFile, (ConvertTo-Json -InputObject @($Command) -Compress))

    $startInfo = [Diagnostics.ProcessStartInfo]::new($script:pwsh)
    if ($WorkingDirectory) { $startInfo.WorkingDirectory = $WorkingDirectory }
    foreach ($argument in '-NoProfile', '-NonInteractive', '-File', $script:shim, '-GoFile', $goFile, '-KillFile', $killFile, '-CommandFile', $commandFile, '-StartedFile', $startedFile) {
        $startInfo.ArgumentList.Add($argument)
    }

    Set-RunBoundedEnvironment $startInfo $script:isolatedEnvironment $Synthetic
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true

    $ownsJob = $Job -eq [IntPtr]::Zero
    if ($ownsJob) { $Job = [GraceRunBoundedTestJob]::Create() }
    $process = [Diagnostics.Process]::Start($startInfo)
    try {
        [GraceRunBoundedTestJob]::Assign($Job, $process.Handle)
    } catch {
        # The shim started nothing: it waits for the go file. Stop it through the handle from starting it, confirm it
        # exited, and stop the remaining cases.
        $script:stopCases = $true
        $process.Kill()
        $exited = $process.WaitForExit(30000)
        if ($ownsJob) { [void](Stop-OwnedJob $Case $Job) }
        throw "the shim could not be put in its job; it was stopped through its own handle (exited: $exited)."
    }

    $process.StandardInput.Close()
    $stdout = [GraceRunBoundedTestCapture]::new($process.StandardOutput.BaseStream, $CaptureLimit)
    $stderr = [GraceRunBoundedTestCapture]::new($process.StandardError.BaseStream, $CaptureLimit)
    [IO.File]::WriteAllText($goFile, '')

    [pscustomobject]@{
        Case = $Case
        Job = $Job
        OwnsJob = $ownsJob
        Process = $process
        Stdout = $stdout
        Stderr = $stderr
        KillFile = $killFile
        StartedFile = $startedFile
        Watch = [Diagnostics.Stopwatch]::StartNew()
    }
}

# Waits for a run, records what it returned and how many of its processes were still running, then empties its job.
# The run started when the shim started its command and, with $StateDirectory, the fake child created a .started file.
# With $Prefix it also records <Prefix>.finishes (evidence: started), and <Prefix>.streamsclosed and <Prefix>.noleak
# (evidence: started and finished). Each observation and measurement is its own step: a failure is an infrastructure
# error and leaves its value unknown, and an owned job is terminated in a finally block whatever failed before it.
function Complete-Owned($Run, [string]$Prefix, [int]$WaitSeconds = 120, [string]$StateDirectory) {
    $finished = $false
    $seconds = $null
    $exitCode = $null
    $streamsClosed = $false
    $shimStarted = $false
    $started = $false
    $leaked = -1
    $peakMB = $null
    try {
        try {
            $finished = $Run.Process.WaitForExit($WaitSeconds * 1000)
            $seconds = $Run.Watch.Elapsed.TotalSeconds
            # Align the cross-process ticks to the existing watch only after its verdict time has been sampled.
            if ($Prefix -eq 'SPAWN') { $script:spawnOrigin = [Diagnostics.Stopwatch]::GetTimestamp() - $Run.Watch.ElapsedTicks }
            if ($finished) { $exitCode = $Run.Process.ExitCode }
            $streamsClosed = $finished -and $Run.Stdout.Wait(30000) -and $Run.Stderr.Wait(30000)
            $shimStarted = Test-Path -LiteralPath $Run.StartedFile
            $childStarted = (-not $StateDirectory) -or @(Get-ChildItem -LiteralPath $StateDirectory -Filter *.started).Count -gt 0
            $started = $shimStarted -and $childStarted
        } catch {
            Add-InfrastructureError $Run.Case "observing its run failed ($($_.Exception.GetType().Name))."
        }

        if ($finished) {
            try {
                $deadline = [DateTime]::UtcNow.AddSeconds(10)
                while ([GraceRunBoundedTestJob]::ActiveProcesses($Run.Job) -gt 0 -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
                $leaked = [GraceRunBoundedTestJob]::ActiveProcesses($Run.Job)
            } catch {
                Add-InfrastructureError $Run.Case "counting its running processes failed ($($_.Exception.GetType().Name))."
            }
        }

        try {
            $peakMB = [int]([GraceRunBoundedTestJob]::PeakProcessMemory($Run.Job) / 1MB)
        } catch {
            Add-InfrastructureError $Run.Case "reading its peak memory failed ($($_.Exception.GetType().Name))."
        }

        if ($Run.OwnsJob) {
            try {
                # Every process that ever joined this case's job, including the shim.
                $script:measurements["$($Run.Case).processes"] = [GraceRunBoundedTestJob]::TotalProcesses($Run.Job)
            } catch {
                Add-InfrastructureError $Run.Case "counting the processes that joined its job failed ($($_.Exception.GetType().Name))."
            }
        }
    } finally {
        # Always attempted. Stop-OwnedJob records any failure, keeps the handle, and stops the remaining cases.
        if ($Run.OwnsJob) {
            $emptied = Stop-OwnedJob $Run.Case $Run.Job
            if ($emptied -and -not ($Run.Stdout.Wait(10000) -and $Run.Stderr.Wait(10000))) {
                $script:stopCases = $true
                Add-InfrastructureError $Run.Case 'its output streams stayed open after its job was emptied.'
            }
        }
    }

    if ($finished -and -not $shimStarted) {
        Add-InfrastructureError $Run.Case "the shim exited with $exitCode without starting its command."
    }

    $stdout = $Run.Stdout.Text
    $stderr = $Run.Stderr.Text
    if ($script:caseOutputRoot) {
        [void][IO.Directory]::CreateDirectory($script:caseOutputRoot)
        $name = $Run.Case -replace '[^A-Za-z0-9]+', '-'
        [IO.File]::WriteAllText((Join-Path $script:caseOutputRoot "$name.stdout.txt"), $stdout)
        [IO.File]::WriteAllText((Join-Path $script:caseOutputRoot "$name.stderr.txt"), $stderr)
    }

    if ($Prefix) {
        Assert-That "$Prefix.finishes" $finished "did not finish within ${WaitSeconds}s" $started
        Assert-That "$Prefix.streamsclosed" $streamsClosed 'its output streams stayed open after it exited' ($started -and $finished)
        Assert-That "$Prefix.noleak" ($leaked -eq 0) "$leaked of its processes were still running after it exited" ($started -and $finished)
    }

    [pscustomobject]@{
        Started = $started
        Finished = $finished
        ExitCode = $exitCode
        Stdout = $stdout
        Stderr = $stderr
        Seconds = $seconds
        PeakMB = $peakMB
    }
}

#endregion

#region Runs and checks

# Runs the wrapper around the fake child. $WhileRunning gets the run and the child's state directory.
function Invoke-Bounded {
    param(
        [string]$Case,
        [string]$Prefix,
        [string[]]$WrapperOptions = @(),
        [string[]]$ChildArguments,
        [hashtable]$Synthetic = @{},
        [scriptblock]$WhileRunning,
        [int]$WaitSeconds = 120
    )

    $stateDirectory = New-CaseDirectory "$Case-state"
    $command = @($script:pwsh, '-NoProfile', '-NonInteractive', '-File', $script:wrapper) + $WrapperOptions +
        @('--', $script:pwsh, '-NoProfile', '-NonInteractive', '-File', $script:fakeChild, '-StateDirectory', $stateDirectory) + $ChildArguments
    $run = Start-Owned -Case $Case -Command $command -Synthetic $Synthetic
    if ($WhileRunning) {
        try {
            $null = & $WhileRunning $run $stateDirectory
        } catch {
            # Setup inside the case failed: empty the job without recording assertions, then report the error.
            [void](Complete-Owned $run $null 0)
            throw
        }
    }

    Complete-Owned $run $Prefix $WaitSeconds $stateDirectory
}

# Runs pwsh with $Arguments through the shim.
function Invoke-Pwsh {
    param([string]$Case, [string]$Prefix, [string[]]$Arguments, [hashtable]$Synthetic = @{}, [int]$WaitSeconds = 120)
    $run = Start-Owned -Case $Case -Command (@($script:pwsh) + $Arguments) -Synthetic $Synthetic
    Complete-Owned $run $Prefix $WaitSeconds
}

function Wait-Started([string]$StateDirectory, [int]$Count) {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while (@(Get-ChildItem -LiteralPath $StateDirectory -Filter *.started).Count -lt $Count) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "only $(@(Get-ChildItem -LiteralPath $StateDirectory -Filter *.started).Count) of $Count fake processes started." }
        Start-Sleep -Milliseconds 100
    }
}

# Sends Ctrl+C to the case's private console from a sender inside the case's own job. The sender refuses unless every
# process on that console is a member of its job, and any failure to attach, install its handler, or send is an
# infrastructure error.
function Send-CtrlC($Run) {
    $sender = Start-Owned -Case "$($Run.Case)-sender" -Job $Run.Job -Command @($script:pwsh, '-NoProfile', '-NonInteractive', '-File', $script:ctrlCSender, '-TargetProcessId', "$($Run.Process.Id)")
    if (-not $sender.Process.WaitForExit(30000)) { throw 'the Ctrl+C sender did not finish within 30s.' }
    switch ($sender.Process.ExitCode) {
        0 { return }
        2 { throw 'the Ctrl+C sender could not attach to the case console.' }
        3 { throw 'the Ctrl+C sender could not install its own handler.' }
        4 { throw 'the case console has a process outside the case job, or its process list could not be read.' }
        5 { throw 'the Ctrl+C sender could not send the signal.' }
        default { throw "the Ctrl+C sender exited with $($sender.Process.ExitCode)." }
    }
}

function Assert-ChildExit($Result, [string]$Prefix, [int]$Code) {
    Assert-That "$Prefix.exit" ($Result.ExitCode -eq $Code) "returned $($Result.ExitCode), not $Code"
    Assert-That "$Prefix.result" $Result.Stdout.Contains("Result: the command exited with code $Code; exit code $Code.") 'stdout has no matching Result line'
    Assert-That "$Prefix.noreason" (-not $Result.Stderr.Contains('run-bounded:')) 'stderr has a run-bounded reason line'
}

# Every fake secret either stream printed, ignoring case.
function Get-PrintedSecrets($Result, [string[]]$Secrets) {
    $all = $Result.Stdout + "`n" + $Result.Stderr
    @($Secrets | Where-Object { $all.IndexOf($_, [StringComparison]::OrdinalIgnoreCase) -ge 0 })
}

function Assert-NoSecrets([string]$Id, $Result, [string[]]$Secrets) {
    # @() keeps an empty result (nothing printed, the passing case) a zero-length array instead of $null.
    $printed = @(Get-PrintedSecrets $Result $Secrets)
    Assert-That $Id ($printed.Count -eq 0) "printed the fake secret(s) $($printed -join ', ')"
}

function Assert-Lines([string]$Id, $Result) {
    $longest = (@(($Result.Stdout + "`n" + $Result.Stderr) -split "`r?`n" | ForEach-Object Length) + 0 | Measure-Object -Maximum).Maximum
    Assert-That $Id ($longest -le 440) "printed a line of $longest characters"
}

# A peak that couldn't be read is no evidence: nothing is recorded and the assertion is incomplete.
function Assert-Memory([string]$Id, $Result) {
    $measured = $script:evidence -and $null -ne $Result.PeakMB
    if ($measured) { $script:measurements[$Id.Replace('.memory', '.peakMB')] = $Result.PeakMB }
    if ($MemoryLimitMB -gt 0) { Assert-That $Id ($measured -and $Result.PeakMB -lt $MemoryLimitMB) "a process committed $($Result.PeakMB) MB, over $MemoryLimitMB MB" $measured }
}

function Assert-AllContained([string]$Id, [string]$Text, [string[]]$Expected) {
    $missing = @($Expected | Where-Object { -not $Text.Contains($_) })
    Assert-That $Id ($missing.Count -eq 0) "missing: $($missing -join ' | ')"
}

function Assert-NoneContained([string]$Id, [string]$Text, [string[]]$Unexpected) {
    $found = @($Unexpected | Where-Object { $Text.Contains($_) })
    Assert-That $Id ($found.Count -eq 0) "found: $($found -join ' | ')"
}

function Read-FloodProgress([string]$Path) {
    try { [long][IO.File]::ReadAllText($Path) } catch { $null }
}

#endregion

if (-not $IsWindows) { throw 'These checks require Windows.' }

if (-not (Test-RunBoundedIsolated $LaunchNonce)) {
    # Not started by a launcher that built this process's environment: refuse before creating anything or starting any
    # process. Nothing but the one marker variable was read.
    Add-InfrastructureError 'setup' 'the suite was not started in a verified isolated environment; run it through its launcher.'
    Save-Results
    Write-Line 'run-bounded tests: refused: not started in a verified isolated environment.'
    exit 1
}

# From here on the environment is the launcher's synthetic one, so its temp folder is the isolated one.
$script:workRoot = Join-Path ([IO.Path]::GetTempPath()) "grace-run-bounded-$([guid]::NewGuid().ToString('N'))"
[void](New-Item -ItemType Directory -Path $script:workRoot)
Add-Type -TypeDefinition $nativeSource -Language CSharp
$script:isolatedEnvironment = New-RunBoundedIsolatedEnvironment (Join-Path $script:workRoot 'isolated') $LaunchNonce

$sentinel = $null
try {
    $script:ctrlCSender = Join-Path $script:workRoot 'send-ctrl-c.ps1'
    [IO.File]::WriteAllText($script:ctrlCSender, @'
# Attaches to the console of -TargetProcessId and sends Ctrl+C to it, only when every process on that console is a
# member of this process's own job. Exit codes: 2 attach failed, 3 handler failed, 4 a foreign or unreadable member,
# 5 send failed.
param([int]$TargetProcessId)
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class GraceRunBoundedCtrlC
{
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint GetConsoleProcessList(uint[] list, uint count);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int informationClass, IntPtr information, int length, out int returned);

    public static uint[] ConsoleProcesses()
    {
        var list = new uint[1024];
        uint count = GetConsoleProcessList(list, (uint)list.Length);
        if (count == 0 || count > list.Length) return null;
        Array.Resize(ref list, (int)count);
        return list;
    }

    // Members of the job this process belongs to.
    public static uint[] OwnJobProcesses()
    {
        int size = 8 + 4096 * IntPtr.Size;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            int returned;
            if (!QueryInformationJobObject(IntPtr.Zero, 3, buffer, size, out returned)) return null;
            int listed = Marshal.ReadInt32(buffer, 4);
            var ids = new uint[listed];
            for (int i = 0; i < listed; i++) ids[i] = (uint)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64();
            return ids;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
"@
[void][GraceRunBoundedCtrlC]::FreeConsole()
if (-not [GraceRunBoundedCtrlC]::AttachConsole($TargetProcessId)) { [Environment]::Exit(2) }
if (-not [GraceRunBoundedCtrlC]::SetConsoleCtrlHandler([IntPtr]::Zero, $true)) { [Environment]::Exit(3) }
$console = [GraceRunBoundedCtrlC]::ConsoleProcesses()
$job = [GraceRunBoundedCtrlC]::OwnJobProcesses()
if ($null -eq $console -or $null -eq $job) { [Environment]::Exit(4) }
foreach ($id in $console) {
    if ($job -notcontains $id) { [Environment]::Exit(4) }
}

if (-not [GraceRunBoundedCtrlC]::GenerateConsoleCtrlEvent(0, 0)) { [Environment]::Exit(5) }
[Environment]::Exit(0)
'@)

    # A process the suite starts outside any run, in a job of its own. No run may stop it.
    $sentinel = Start-Owned -Case 'sentinel' -Command @($script:pwsh, '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 900')
    $script:setupCompleted = $true
} catch {
    Add-InfrastructureError 'setup' ("unexpected {0}: {1}" -f $_.Exception.GetType().Name, $_.Exception.Message)
}

Save-Results

if ($script:setupCompleted) {
    try {
        # Positive control: status lines get through as fixed text on the stream they came from; everything else is held
        # back and counted; the command's own exit code comes back.
        Invoke-Case 'interleaved output that fails with exit code 7' {
            $result = Invoke-Bounded -Case 'interleaved-7' -Prefix 'INT7' -ChildArguments @('-Mode', 'interleaved', '-ExitCode', '7')
            Use-Evidence $result
            Assert-ChildExit $result 'INT7' 7
            Assert-That 'INT7.header' $result.Stdout.StartsWith('== run-bounded ==') 'stdout does not start with the fixed header'
            Assert-AllContained 'INT7.started' $result.Stdout @('Started: pwsh.exe with 10 argument(s); process ', '; time limit none.')
            Assert-AllContained 'INT7.fields' $result.Stdout @(
                '[out] Grace pub-sub: provider AzureServiceBus; names not shown; authentication connection string.'
                '[out] Using CosmosDB database and container (names not shown).'
                '[out] A test failed (name not shown).'
                '[out] Failed! - Failed: 1, Passed: 3, Skipped: 0, Total: 4'
            )
            Assert-AllContained 'INT7.fields' $result.Stderr @(
                '[err] Now listening on: http://127.0.0.1:5999'
                '[err] Compiler error FS0039.'
            )
            Assert-That 'INT7.streams' (-not $result.Stdout.Contains('[err]') -and -not $result.Stderr.Contains('[out]')) 'a line was printed on the other stream'
            Assert-NoneContained 'INT7.nonoise' ($result.Stdout + $result.Stderr) @('noise:', 'Error Message', 'Expected: 503', 'Stack Trace', 'at Grace.Fake', 'fakeValue', 'is not defined')
            Assert-NoneContained 'INT7.nonames' ($result.Stdout + $result.Stderr) @('fake-db-1256', 'fake-container-1256', 'fake-topic-1256', 'fake-sub-1256', 'ReturnsServiceUnavailable', 'fake.fsproj', 'Grace.Fake.Tests.dll', 'net11.0')
            Assert-AllContained 'INT7.heldback' $result.Stdout @('Held back: 7 stdout line(s), 3 stderr line(s); 0 line(s) longer than 400 characters.')
            Assert-AllContained 'INT7.teardown' $result.Stdout @('Teardown: stopped 0 owned process(es); 0 remain.')
        }

        foreach ($code in 0, 124, 125, 130) {
            Invoke-Case "a child's own exit code $code passes through unchanged" {
                $result = Invoke-Bounded -Case "exit-$code" -Prefix "EXIT$code" -ChildArguments @('-Mode', 'interleaved', '-ExitCode', "$code")
                Use-Evidence $result
                Assert-ChildExit $result "EXIT$code" $code
            }
        }

        foreach ($stage in 'startup', 'cleanup') {
            Invoke-Case "isolated validation $stage failure" {
                # Resolve the documented relative command only inside this case's private directory.
                $case = "validation-$stage"
                $directory = New-CaseDirectory $case
                $scripts = New-Item -ItemType Directory -Path (Join-Path $directory 'scripts')
                $launcher = Join-Path $scripts.FullName 'start-debuglocal.ps1'
                @'
param([switch]$Isolated, [switch]$Validation)
[Console]::Out.WriteLine('Isolated DebugLocal validation startup failed. PRIVATEOUT')
[Console]::Out.WriteLine('Isolated DebugLocal validation startup failed.')
[Console]::Error.WriteLine('PRIVATEERR Isolated DebugLocal validation startup failed.')
[Console]::Error.WriteLine("Isolated DebugLocal validation startup failed.`e[0m")
[Console]::Error.WriteLine("Isolated DebugLocal validation start`rup failed.")
'@ | Set-Content -LiteralPath $launcher
                $signal = 'Isolated DebugLocal validation startup failed.'
                if ($stage -eq 'startup') {
                    Add-Content -LiteralPath $launcher -Value "[Console]::Error.WriteLine('$signal')"
                }
                Add-Content -LiteralPath $launcher -Value 'exit 1'
                $command = @($script:pwsh, '-NoProfile', '-File', $script:wrapper, '--',
                    $script:pwsh, '-NoProfile', '-File', './scripts/start-debuglocal.ps1', '-Isolated', '-Validation')
                $run = Start-Owned -Case $case -Command $command -WorkingDirectory $directory
                $result = Complete-Owned $run $case 30
                Use-Evidence $result
                Assert-ChildExit $result $case 1
                Assert-AllContained "$case.summary" $result.Stdout @(
                    'Requested profile: isolated DebugLocal validation'
                    'Resource startup and cleanup are unverified.'
                    'Held back: 2 stdout line(s), 3 stderr line(s)'
                )
                Assert-NoneContained "$case.private" ($result.Stdout + $result.Stderr) @('PRIVATEOUT', 'PRIVATEERR')
                $expected = if ($stage -eq 'startup') { "[err] $signal" } else { '' }
                Assert-That "$case.stage" ($result.Stderr.TrimEnd() -ceq $expected -and !$result.Stdout.Contains($signal)) 'incorrect startup failure signal'
            }
        }

        Invoke-Case 'a startup failure' {
            $result = Invoke-Bounded -Case 'startup-failure' -Prefix 'STARTUP' -ChildArguments @('-Mode', 'startup-failure')
            Use-Evidence $result
            Assert-ChildExit $result 'STARTUP' 3
            Assert-AllContained 'STARTUP.exception' $result.Stderr @('[err] Unhandled exception. System.InvalidOperationException')
            Assert-NoneContained 'STARTUP.nomessage' ($result.Stdout + $result.Stderr) @('Fake startup failure', 'storage emulator', '10000', 'Grace.Fake.Startup')
        }

        Invoke-Case 'an unhandled exception' {
            $result = Invoke-Bounded -Case 'throw' -Prefix 'THROW' -ChildArguments @('-Mode', 'throw')
            Use-Evidence $result
            Assert-ChildExit $result 'THROW' 1
            Assert-NoneContained 'THROW.nomessage' ($result.Stdout + $result.Stderr) @('Fake unhandled failure', 'about to fail')
        }

        Invoke-Case 'a child that is force-killed' {
            $result = Invoke-Bounded -Case 'kill-self' -Prefix 'KILL' -ChildArguments @('-Mode', 'kill-self')
            Use-Evidence $result
            Assert-ChildExit $result 'KILL' -1
            Assert-AllContained 'KILL.started' $result.Stdout @('[out] Application started.')
        }

        Invoke-Case 'grandchildren that outlive a successful child' {
            # Five Int64 slots, in transition order. The existing elapsed seconds supply the sixth observation.
            $map = $null
            try {
                $map = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew("Local\$([IO.Path]::GetFileName($script:workRoot))", 40)
            } catch { } # Diagnostics are optional. Always run the case.
            try {
                $result = Invoke-Bounded -Case 'spawn' -Prefix 'SPAWN' -ChildArguments @('-Mode', 'spawn') -WrapperOptions @('-GraceSeconds', '2')
                Use-Evidence $result
                Assert-ChildExit $result 'SPAWN' 0
                Assert-AllContained 'SPAWN.teardown' $result.Stdout @('Teardown: stopped 2 owned process(es); 0 remain.')
                Assert-That 'SPAWN.quick' ($result.Seconds -lt 40) "took $([int]$result.Seconds)s"
                if ($script:assertions['SPAWN.quick'] -eq 'fail') {
                    $script:measurements['SPAWN.shimExitMs'] = [math]::Round($result.Seconds * 1000, 3)
                    if ($map) {
                        try {
                            $view = $map.CreateViewAccessor(0, 40, [IO.MemoryMappedFiles.MemoryMappedFileAccess]::Read)
                            try {
                                $offset = 0
                                foreach ($phase in 'grandchildrenReady', 'childExit', 'initialDrainEnd', 'teardownEnd', 'finalDrainEnd') {
                                    $tick = $view.ReadInt64($offset)
                                    if ($tick -gt 0) {
                                        $ms = [Diagnostics.Stopwatch]::GetElapsedTime($script:spawnOrigin, $tick).TotalMilliseconds
                                        $script:measurements["SPAWN.${phase}Ms"] = [math]::Round($ms, 3)
                                    }
                                    $offset += 8
                                }
                            } finally { $view.Dispose() }
                        } catch { } # Missing samples must not replace the original failure.
                    }
                }
            } finally { if ($map) { $map.Dispose() } }
        }

        Invoke-Case 'a hang that reaches the time limit' {
            $result = Invoke-Bounded -Case 'time-limit' -Prefix 'TIMELIMIT' -ChildArguments @('-Mode', 'spawn-hang') -WrapperOptions @('-TimeoutSeconds', '15', '-GraceSeconds', '2')
            Use-Evidence $result
            Assert-That 'TIMELIMIT.exit' ($result.ExitCode -eq 124) "returned $($result.ExitCode), not 124"
            Assert-AllContained 'TIMELIMIT.reason' $result.Stderr @('run-bounded: stopped: the time limit was reached.')
            Assert-AllContained 'TIMELIMIT.result' $result.Stdout @('Result: timed out after 15s; exit code 124.')
            Assert-AllContained 'TIMELIMIT.teardown' $result.Stdout @('Teardown: stopped 3 owned process(es); 0 remain.')
        }

        Invoke-Case 'a flood of output that never ends still reaches the time limit, in bounded memory' {
            # The runner's own limit is 5 seconds. The case watches for 30 seconds after the child started: the runner
            # must have exited by then, and the child's progress file must show output still flowing meanwhile.
            $script:floodObservation = @{ ExitedInTime = $false; Flowing = $false }
            $result = Invoke-Bounded -Case 'flood-forever' -Prefix 'FLOODFOREVER' -ChildArguments @('-Mode', 'flood-forever') -WrapperOptions @('-TimeoutSeconds', '5', '-GraceSeconds', '1') -WaitSeconds 10 -WhileRunning {
                param($Run, $StateDirectory)
                Wait-Started $StateDirectory 1
                $progressFile = Join-Path $StateDirectory 'flood.progress'
                # The job contains the shim, runner and fake child. Once the child stops, only teardown remains.
                $childStopped = $null
                $pairs = 0L
                $samples = 0
                $first = $last = [DateTime]::UtcNow
                $maxGap = 0
                $deadline = $first.AddSeconds(30)
                while (-not $Run.Process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
                    if ([GraceRunBoundedTestJob]::ActiveProcesses($Run.Job) -lt 3) {
                        $childStopped = [DateTime]::UtcNow
                        break
                    }
                    $reading = Read-FloodProgress $progressFile
                    if ($reading -gt $pairs) {
                        $written = [IO.File]::GetLastWriteTimeUtc($progressFile)
                        if ($samples -eq 0) { $first = $written }
                        else { $maxGap = [Math]::Max([double]$maxGap, ($written - $last).TotalMilliseconds) }
                        $last = $written
                        $pairs = $reading
                        $samples++
                    }
                    Start-Sleep -Milliseconds 250
                }

                # The shim exits immediately after the runner. Its exit time includes teardown and the final pipe drain.
                $remaining = [Math]::Max(0, [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds)
                $exited = $Run.Process.WaitForExit($remaining)
                $end = if ($exited) { $Run.Process.ExitTime.ToUniversalTime() } else { [DateTime]::UtcNow }
                $span = ($last - $first).TotalMilliseconds
                $tail = ($end - $last).TotalMilliseconds
                $activeTail = if ($null -eq $childStopped) { $tail } else { ($childStopped - $last).TotalMilliseconds }
                $script:measurements['FLOODFOREVER.activeTailMs'] = $activeTail
                $script:measurements['FLOODFOREVER.pairs'] = $pairs
                $script:measurements['FLOODFOREVER.samples'] = $samples
                $script:measurements['FLOODFOREVER.spanMs'] = $span
                $script:measurements['FLOODFOREVER.maxGapMs'] = $maxGap
                $script:measurements['FLOODFOREVER.tailMs'] = $tail
                # A burst can fill the 1,024-line queue without a reader. Require continued advances beyond that burst,
                # spanning at least a second. Allow six polls without progress while the child is alive, plus the
                # runner's two-second drain budget from the last advance to exit.
                $flowing = $pairs -gt 512 -and $samples -ge 3 -and $span -ge 1000 -and $maxGap -le 1500 -and
                    $activeTail -ge 0 -and $activeTail -le 1500 -and $tail -ge 0 -and $tail -le 3500
                $script:floodObservation = @{ ExitedInTime = $exited -and $end -le $deadline; Flowing = $flowing }
            }
            Use-Evidence $result
            Assert-That 'FLOODFOREVER.deadline' $script:floodObservation.ExitedInTime 'the runner did not exit within 30s of child startup' ($result.Started -and (-not $script:floodObservation.ExitedInTime -or $script:floodObservation.Flowing))
            Assert-That 'FLOODFOREVER.sustained' $script:floodObservation.Flowing 'output did not keep advancing near exit; see FLOODFOREVER measurements'
            Assert-That 'FLOODFOREVER.exit' ($result.ExitCode -eq 124) "returned $($result.ExitCode), not 124"
            Assert-AllContained 'FLOODFOREVER.reason' $result.Stderr @('run-bounded: stopped: the time limit was reached.')
            Assert-Memory 'FLOODFOREVER.memory' $result
            Assert-Lines 'FLOODFOREVER.linelength' $result
        }

        Invoke-Case 'a 200-million-character line is read in bounded memory' {
            $result = Invoke-Bounded -Case 'huge-line' -Prefix 'HUGE' -ChildArguments @('-Mode', 'huge-line') -WaitSeconds 90
            Use-Evidence $result
            Assert-ChildExit $result 'HUGE' 0
            Assert-AllContained 'HUGE.started' $result.Stdout @('[out] Application started.')
            Assert-AllContained 'HUGE.longcount' $result.Stdout @('; 1 line(s) longer than 400 characters.')
            Assert-Memory 'HUGE.memory' $result
            Assert-Lines 'HUGE.linelength' $result
        }

        Invoke-Case 'a run interrupted with Ctrl+C' {
            $result = Invoke-Bounded -Case 'ctrl-c' -Prefix 'CTRLC' -ChildArguments @('-Mode', 'spawn-hang') -WrapperOptions @('-GraceSeconds', '3') -WhileRunning {
                param($Run, $StateDirectory)
                Wait-Started $StateDirectory 3
                Start-Sleep -Milliseconds 500
                Send-CtrlC $Run
            }
            Use-Evidence $result
            Assert-That 'CTRLC.exit' ($result.ExitCode -eq 130) "returned $($result.ExitCode), not 130"
            Assert-AllContained 'CTRLC.result' $result.Stdout @('Result: interrupted; exit code 130.')
            Assert-AllContained 'CTRLC.reason' $result.Stderr @('run-bounded: stopped: interrupted with Ctrl+C.')
            Assert-AllContained 'CTRLC.teardown' $result.Stdout @('; 0 remain.')
        }

        Invoke-Case 'the runner itself force-killed' {
            $result = Invoke-Bounded -Case 'runner-killed' -Prefix 'RUNNERKILLED' -ChildArguments @('-Mode', 'spawn-hang') -WhileRunning {
                param($Run, $StateDirectory)
                Wait-Started $StateDirectory 3
                [IO.File]::WriteAllText($Run.KillFile, '')
            }
            Use-Evidence $result
            Assert-AllContained 'RUNNERKILLED.started' $result.Stdout @('Started: pwsh.exe')
            Assert-NoneContained 'RUNNERKILLED.noresult' $result.Stdout @('Result:')
        }

        Invoke-Case 'a descendant the runner cannot open is not reported stopped' {
            $result = Invoke-Bounded -Case 'locked' -Prefix 'LOCKED' -ChildArguments @('-Mode', 'spawn-locked') -WrapperOptions @('-GraceSeconds', '1')
            Use-Evidence $result
            Assert-That 'LOCKED.exit' ($result.ExitCode -eq 125) "returned $($result.ExitCode), not 125"
            Assert-AllContained 'LOCKED.unconfirmed' $result.Stdout @('Teardown: could not confirm that every owned process stopped.')
            Assert-NoneContained 'LOCKED.unconfirmed' $result.Stdout @('0 remain')
            Assert-AllContained 'LOCKED.reason' $result.Stderr @('run-bounded: failed: teardown could not confirm that every owned process stopped.')
        }

        Invoke-Case 'fake secrets and plain words in allowed fields, held-back lines, arguments, and the environment' {
            $result = Invoke-Bounded -Case 'secrets' -Prefix 'SEC' -ChildArguments @('-Mode', 'secrets', '-Marker', 'SharedAccessKey=FAKEargument1256secret') `
                -Synthetic @{ FAKE1256_SERVICE_TOKEN = 'fake1256envtokenvalue' }
            Use-Evidence $result
            Assert-That 'SEC.exit' ($result.ExitCode -eq 1) "returned $($result.ExitCode), not 1"
            Assert-AllContained 'SEC.placeholders' $result.Stdout @(
                '[out] A test failed (name not shown).'
                '[out] Using CosmosDB database and container (names not shown).'
                '[out] Now listening on: <address not shown>'
                '[out] Failed! - Failed: 1, Passed: 0, Skipped: 0, Total: 1'
            )
            Assert-AllContained 'SEC.placeholders' $result.Stderr @(
                '[err] Unhandled exception (type not shown).'
                '[err] Compiler error (code not shown).'
                '[err] Grace pub-sub: provider <not shown>; names not shown; authentication managed identity.'
            )
            Assert-AllContained 'SEC.argcount' $result.Stdout @(' with 10 argument(s); ')
            Assert-NoSecrets 'SEC.nosecrets' $result @(
                'passphrase', 'FAKEgithub1256', 'fake1256envtokenvalue', 'FAKEcontainerKey1256', 'fake1256hostsecret', 'grace_pat_',
                'FAKEpat1256', 'FAKEfileKey1256', 'FAKEKEY1256', 'FAKEmessage1256', 'eyJhbGciOiJIUzI1NiJ9', 'fakeframework1256',
                'FAKEprovider1256', 'FAKEtopic1256', 'FAKEsubKey1256', 'fake1256.servicebus', 'FAKEsak1256', 'FAKEbearer1256',
                'ZmFrZXNpZ25hdHVyZTEyNTY', 'FAKEaccountKey1256', 'FAKEgraceToken1256', 'FAKEapikey1256', 'FAKEsig1256',
                'Q0FGRWtleTEyNTZG', 'FAKEargument1256', 'noise:'
            )
        }

        Invoke-Case 'URL userinfo, query and parameter values, and quoted, split, and PEM values' {
            $result = Invoke-Bounded -Case 'more-secrets' -Prefix 'MORE' -ChildArguments @('-Mode', 'more-secrets')
            Use-Evidence $result
            Assert-That 'MORE.exit' ($result.ExitCode -eq 1) "returned $($result.ExitCode), not 1"
            Assert-AllContained 'MORE.listening' $result.Stdout @('[out] Now listening on: http://127.0.0.1:5999')
            Assert-AllContained 'MORE.params' $result.Stdout @('[out] A test failed (name not shown).')
            Assert-AllContained 'MORE.exception' $result.Stderr @(
                '[err] Unhandled exception. System.Exception'
                '[err] Grace pub-sub: provider AzureServiceBus; names not shown; authentication connection string.'
            )
            Assert-NoSecrets 'MORE.nosecrets' $result @(
                'fakeuser1256', 'FAKEuserinfo1256', 'FAKEquery1256', 'fake-path', 'FAKEparam1256', 'quoted1256', 'FAKEsplit1256',
                'FAKEmulti1256', 'FAKEpem1256', 'PRIVATE KEY', 'fake.example', 'noise:'
            )
        }

        Invoke-Case 'invalid options get fixed diagnostics that echo nothing' {
            $stateDirectory = New-CaseDirectory 'invalid-options-state'
            $child = @('--', $script:pwsh, '-NoProfile', '-NonInteractive', '-File', $script:fakeChild, '-StateDirectory', $stateDirectory, '-Mode', 'interleaved')
            $options = @(
                @{ Id = 'OPTS.unknown'; Options = @('-FAKEoption1256secret', 'x'); Reason = 'run-bounded: failed: option 1 is not -TimeoutSeconds or -GraceSeconds.' }
                @{ Id = 'OPTS.badnumber'; Options = @('-TimeoutSeconds', 'FAKEnumber1256'); Reason = 'run-bounded: failed: option 1 needs a whole number from 0 to 86400.' }
                @{ Id = 'OPTS.missing'; Options = @('-TimeoutSeconds', '5', '-GraceSeconds'); Reason = 'run-bounded: failed: option 3 needs a value.' }
            )
            foreach ($option in $options) {
                $result = Invoke-Pwsh -Case $option.Id -Prefix 'OPTS' -Arguments (@('-NoProfile', '-NonInteractive', '-File', $script:wrapper) + $option.Options + $child)
                Use-Evidence $result
                Assert-That $option.Id ($result.ExitCode -eq 125 -and $result.Stderr.Contains($option.Reason) -and $result.Stdout.Contains('Result: the run did not start; exit code 125.')) "returned $($result.ExitCode) without the fixed reason and Result lines"
                Assert-NoSecrets 'OPTS.nosecrets' $result @('FAKEoption1256', 'FAKEnumber1256')
            }

            Assert-That 'OPTS.nostart' (@(Get-ChildItem -LiteralPath $stateDirectory -Filter *.started).Count -eq 0) 'an invalid run started the child'
        }

        Invoke-Case 'a command that does not exist' {
            $result = Invoke-Pwsh -Case 'missing-command' -Prefix 'MISSING' -Arguments @('-NoProfile', '-NonInteractive', '-File', $script:wrapper, '--', 'grace-run-bounded-no-such-command-FAKEoption1256')
            Use-Evidence $result
            Assert-That 'MISSING.exit' ($result.ExitCode -eq 125) "returned $($result.ExitCode), not 125"
            Assert-AllContained 'MISSING.reason' $result.Stderr @('run-bounded: failed: the command could not be started.')
            Assert-AllContained 'MISSING.reason' $result.Stdout @('Result: the run did not start; exit code 125.')
            Assert-NoSecrets 'MISSING.nosecrets' $result @('FAKEoption1256', 'no-such-command')
        }

        Invoke-Case 'arguments reach the command unchanged' {
            $directory = New-CaseDirectory 'record-args-state'
            $argsFile = Join-Path $directory 'args.json'
            $expected = @('-p:GraceSourceRevisionId=abc123', 'two words', '', '--filter', 'FullyQualifiedName~A|B', '-c', 'Release', '"quoted"', '--', '2026-01-01T00:00:00Z')
            $result = Invoke-Pwsh -Case 'record-args' -Prefix 'ARGS' -Arguments (@('-NoProfile', '-NonInteractive', '-File', $script:wrapper, '--', $script:pwsh, '-NoProfile', '-NonInteractive', '-File', $script:recordArgs) + $expected) `
                -Synthetic @{ RUN_BOUNDED_FAKE_ARGS_FILE = $argsFile }
            Use-Evidence $result
            Assert-ChildExit $result 'ARGS' 0
            $received = if (Test-Path -LiteralPath $argsFile) { [Text.Json.JsonSerializer]::Deserialize([IO.File]::ReadAllText($argsFile), [string[]], [Text.Json.JsonSerializerOptions]::Default) } else { $null }
            $same = $null -ne $received -and $received.Count -eq $expected.Count
            for ($index = 0; $same -and $index -lt $expected.Count; $index++) { $same = $received[$index] -ceq $expected[$index] }
            Assert-That 'ARGS.received' $same 'the command did not receive the arguments unchanged'
        }

        Invoke-Case 'a run inside the caller''s session is refused' {
            $result = Invoke-Pwsh -Case 'in-session' -Prefix 'INSESSION' -Arguments @('-NoProfile', '-NonInteractive', '-Command', "[Console]::Out.WriteLine('caller reached the runner'); [Console]::Out.Flush(); & '$($script:wrapper)' -- pwsh; 'caller still running'; exit `$LASTEXITCODE")
            Use-Evidence $result
            $script:evidence = $script:evidence -and $result.Stdout.Contains('caller reached the runner')
            Assert-That 'INSESSION.exit' ($result.ExitCode -eq 125) "returned $($result.ExitCode), not 125"
            Assert-AllContained 'INSESSION.refusal' $result.Stderr @('run-bounded: failed: run this script as its own process')
            Assert-AllContained 'INSESSION.continues' $result.Stdout @('caller still running')
        }

        Invoke-Case 'a -File driver that passes the runner''s path as an argument is refused' {
            $directory = New-CaseDirectory 'driver-state'
            $driver = Join-Path $directory 'driver.ps1'
            [IO.File]::WriteAllText($driver, @'
[Console]::Out.WriteLine('driver reached the runner')
[Console]::Out.Flush()
$runner = $args[0]
& $runner -- pwsh -NoProfile -Command "exit 0"
"driver still running after exit code $LASTEXITCODE"
'@)
            $result = Invoke-Pwsh -Case 'driver' -Prefix 'DRIVER' -Arguments @('-NoProfile', '-NonInteractive', '-File', $driver, $script:wrapper, '--', 'pwsh')
            Use-Evidence $result
            $script:evidence = $script:evidence -and $result.Stdout.Contains('driver reached the runner')
            Assert-That 'DRIVER.exit' ($result.ExitCode -eq 0) "returned $($result.ExitCode), not 0"
            Assert-AllContained 'DRIVER.refusal' $result.Stderr @('run-bounded: failed: run this script as its own process')
            Assert-AllContained 'DRIVER.continues' $result.Stdout @('driver still running after exit code 125')
        }

        Invoke-Case 'a flood of allowed and long lines' {
            $result = Invoke-Bounded -Case 'flood' -Prefix 'FLOOD' -ChildArguments @('-Mode', 'flood')
            Use-Evidence $result
            Assert-ChildExit $result 'FLOOD' 0
            $printed = @($result.Stdout -split "`r?`n" | Where-Object { $_.StartsWith('[out] ') }).Count
            Assert-That 'FLOOD.count' ($printed -eq 200) "printed $printed allowed lines, not 200"
            Assert-AllContained 'FLOOD.limit' $result.Stdout @('Allowed-line limit of 200 reached; 51 more allowed line(s) held back.')
            Assert-Lines 'FLOOD.linelength' $result
        }

        Invoke-Case 'a process started outside the runs is still running' {
            Assert-That 'SENTINEL.alive' (-not $sentinel.Process.HasExited -and [GraceRunBoundedTestJob]::ActiveProcesses($sentinel.Job) -ge 2) 'a process started outside the runs was stopped'
        }
    } finally {
        if ($null -ne $sentinel) {
            $script:currentCase = 'sentinel'
            try { [void](Complete-Owned $sentinel $null 0) } catch { Add-InfrastructureError 'sentinel' "unexpected $($_.Exception.GetType().Name)" }
        }

        $script:suiteCompleted = $script:skippedCases.Count -eq 0
        Save-Results
    }
}

if ($script:keptJobs.Count -eq 0) {
    Remove-Item -LiteralPath $script:workRoot -Recurse -ErrorAction SilentlyContinue
}

$failedCount = @($script:assertions.Values | Where-Object { $_ -eq 'fail' }).Count
$incompleteCount = @($script:assertions.Values | Where-Object { $_ -eq 'incomplete' }).Count
$passedCount = @($script:assertions.Values | Where-Object { $_ -eq 'pass' }).Count
Write-Line ("{0} assertion(s) passed, {1} failed, {2} incomplete; {3} infrastructure error(s); {4} case(s) skipped; setup completed: {5}; suite completed: {6}." -f $passedCount, $failedCount, $incompleteCount, $script:infrastructureErrors.Count, $script:skippedCases.Count, $script:setupCompleted, $script:suiteCompleted)
if ($failedCount -gt 0 -or $incompleteCount -gt 0 -or $script:infrastructureErrors.Count -gt 0 -or -not $script:suiteCompleted) { exit 1 }
exit 0
