<#
.SYNOPSIS
Runs one local validation or demo command and reports bounded, redacted diagnostics, then stops every process it
started.

.DESCRIPTION
Local demos and hosted validation runs start processes whose output can be long and can carry credentials. This
script runs one command and prints only:

- what it started: the label, the program's file name, the argument count, the process ID, and the time limit;
- child lines that match a fixed allow-list: startup status and resource names (the Grace pub-sub summary, the Cosmos
  DB database and container, listening addresses), test outcomes (failed test names, each failure's error message, and
  the totals), build results and compiler errors, and unhandled exceptions;
- how many lines it held back;
- when the run fails: the last lines it held back from each stream;
- the teardown result and the exit code.

Every line it prints is stripped of control characters, redacted, and cut to 400 characters. Redaction replaces
authorization headers, bearer tokens, connection-string keys, URL query secrets, JWTs, Grace and GitHub tokens, long
key-shaped strings, values assigned to secret-named settings, and the literal value of every secret-named environment
variable. The command's arguments are never printed. At most 200 allow-listed lines are printed, and the failure tail
has at most 20 lines per stream.

The run owns every process its command starts, including descendants whose parent has exited. On Windows the script
places itself in a new job object that kills its members when the script's process ends, and at teardown it stops
every member except itself. On Linux the command runs in its own session through /usr/bin/setsid, and teardown signals
that process group. A descendant that starts its own session leaves the group, and a Linux run whose script process is
killed outright leaves its group running. macOS is not supported. Containers and other resources that a child asks a
service to create are not processes of the run; the command must remove them itself.

Exit codes: the command's own exit code; 124 when -TimeoutSeconds passed; 125 when this script could not start the
command or could not confirm teardown; 130 when the run was interrupted with Ctrl+C. On Ctrl+C the command receives the
interrupt (on Linux the script forwards SIGINT to the group) and has -GraceSeconds to exit before the rest is stopped.

Run it as its own process, with the command after "--". The script reads the command from its process arguments, so
MSBuild-style arguments such as -p:Name=Value reach the command unchanged.

.EXAMPLE
pwsh -NoProfile -File ./scripts/run-bounded.ps1 -Label "Grace.Server.Tests" -TimeoutSeconds 3600 -- dotnet test src/Grace.Server.Tests/Grace.Server.Tests.fsproj -c Release --no-build

.EXAMPLE
pwsh -NoProfile -File ./scripts/run-bounded.ps1 -Label "DebugLocal AppHost" -TimeoutSeconds 600 -GraceSeconds 30 -- dotnet run --project src/Grace.Aspire.AppHost --launch-profile DebugLocal
#>

# There is no param block on purpose: PowerShell would bind the command's own arguments (-c, -p:Name=Value) to this
# script's parameters. Options before "--" are parsed below; the command comes from the process arguments.
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false

$MaxLineLength = 400
$MaxAllowedLines = 200
$TailLines = 20
$FailureDetailLines = 8
$DrainMilliseconds = 2000

$ExitTimedOut = 124
$ExitRunnerFailure = 125
$ExitInterrupted = 130

# Child lines that may be printed, after redaction. Everything else is counted and held back.
$AllowedPatterns = @(
    '^\s*(Passed|Failed|Skipped)!\s+-\s' # dotnet test assembly summary
    '^\s*Failed\s+\S' # a failed test (VSTest)
    '^\s*(Total tests|Passed|Failed|Skipped|Total time):\s' # VSTest totals
    '^\s*Test Run (Successful|Failed|Aborted)'
    '^\s*Build (succeeded|FAILED)'
    '^\s*\d+ (Warning|Error)\(s\)'
    ':\s*error\s+[A-Z]+\d+\s*:' # compiler and MSBuild errors
    '^\s*Grace pub-sub: provider\s' # Grace.Server messaging startup summary
    "^\s*Using CosmosDB database '"
    '\bNow listening on:\s'
    '\bApplication started\.'
    '^\s*Unhandled exception\.'
    '^\s*[\w.]*Exception:\s'
)

# A failed test's error message is printed; see Write-ChildLine.
$FailedTestPattern = '^\s*Failed\s+\S'
$ErrorMessagePattern = '^\s*Error Message:\s*$'
$StackTracePattern = '^\s*Stack Trace:'

$SecretNamePattern = '(?i)(token|secret|password|passwd|pwd|connectionstring|connection_string|apikey|api_key|accountkey|account_key|accesskey|access_key|private_?key|credential|sas|signature)'

$Redactions = @(
    @{ Pattern = '(?i)\b((?:Proxy-)?Authorization|x-api-key|api-key|Ocp-Apim-Subscription-Key|Cookie|Set-Cookie)(["'']?\s*[:=]\s*)\S.*$'; Replacement = '$1$2<redacted>' }
    @{ Pattern = '(?i)\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{6,}'; Replacement = '$1 <redacted>' }
    @{ Pattern = '(?i)\b(AccountKey|SharedAccessKey|SharedAccessSignature|Password|Pwd|ClientSecret|Client_Secret|AccessKey|Secret|Token|ApiKey|Sig)\s*=\s*[^;\s"''&]+'; Replacement = '$1=<redacted>' }
    @{ Pattern = 'grace_pat_v1_[A-Za-z0-9._-]+'; Replacement = '<redacted-grace-pat>' }
    @{ Pattern = '\beyJ[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]*'; Replacement = '<redacted-jwt>' }
    @{ Pattern = '\b(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})'; Replacement = '<redacted-token>' }
    @{ Pattern = '(?i)([?&](?:sig|t|token|code|key|access_token|id_token|password|secret|client_secret)=)[^&\s"''#]+'; Replacement = '$1<redacted>' }
    @{ Pattern = "(?i)\b([A-Za-z0-9_.-]*$SecretNamePattern[A-Za-z0-9_.-]*)(\s*[:=]\s*)([""']?)[^\s""';,]+"; Replacement = '$1$3$4<redacted>' }
    # Key-shaped strings: standard base64 with padding or + and /, or any long mixed-case alphanumeric run.
    @{ Pattern = '(?<![A-Za-z0-9+/=_-])(?=[A-Za-z0-9+/]*[A-Z])(?=[A-Za-z0-9+/]*[a-z])(?=[A-Za-z0-9+/]*[0-9])(?:[A-Za-z0-9+/]{40,}={1,2}|[A-Za-z0-9]*[+/][A-Za-z0-9+/]{39,}|[A-Za-z0-9]{64,})(?![A-Za-z0-9+/=_-])'; Replacement = '<redacted-key>' }
)

$lastShortened = $false

function Write-StdOut([string]$Text) { [Console]::Out.WriteLine($Text) }
function Write-StdErr([string]$Text) { [Console]::Error.WriteLine($Text) }

# Literal values of secret-named environment variables, longest first, so a child that prints one is redacted even
# without a recognizable key next to it. The values stay in memory and are never printed.
$EnvironmentSecrets = @(
    [Environment]::GetEnvironmentVariables().GetEnumerator() |
        Where-Object { $_.Key -match $SecretNamePattern -and ([string]$_.Value).Length -ge 8 } |
        ForEach-Object { [string]$_.Value } |
        Sort-Object -Property Length -Descending -Unique
)

# Strips control characters, redacts, and limits length: every line this script prints goes through here.
function Get-SafeText([string]$Text) {
    if ($null -eq $Text) { return "" }

    $safe = $Text -replace '\x1B\[[0-9;?]*[ -/]*[@-~]', '' -replace '[\x00-\x08\x0B-\x1F\x7F]', ''
    foreach ($value in $EnvironmentSecrets) {
        $safe = $safe.Replace($value, "<redacted-env>")
    }

    foreach ($redaction in $Redactions) {
        $safe = $safe -replace $redaction.Pattern, $redaction.Replacement
    }

    $script:lastShortened = $safe.Length -gt $MaxLineLength
    if ($script:lastShortened) {
        $safe = "{0}... (+{1} characters)" -f $safe.Substring(0, $MaxLineLength), ($safe.Length - $MaxLineLength)
    }

    $safe
}

function Get-Options([object[]]$Arguments) {
    $options = @{ Label = $null; TimeoutSeconds = 0; GraceSeconds = 10 }
    $index = 0
    while ($index -lt $Arguments.Count -and [string]$Arguments[$index] -ne "--") {
        $name = [string]$Arguments[$index]
        if ($index + 1 -ge $Arguments.Count) { throw "Option '$name' needs a value." }
        $value = [string]$Arguments[$index + 1]
        switch -Exact ($name.ToLowerInvariant()) {
            "-label" { $options.Label = $value }
            "-timeoutseconds" { $options.TimeoutSeconds = [int]::Parse($value, [Globalization.CultureInfo]::InvariantCulture) }
            "-graceseconds" { $options.GraceSeconds = [int]::Parse($value, [Globalization.CultureInfo]::InvariantCulture) }
            default { throw "Unknown option '$name'. Options are -Label, -TimeoutSeconds, and -GraceSeconds, followed by -- and the command." }
        }

        $index += 2
    }

    if ([string]::IsNullOrWhiteSpace($options.Label)) { throw "Give the run a -Label." }
    if ($options.TimeoutSeconds -lt 0 -or $options.GraceSeconds -lt 0) { throw "-TimeoutSeconds and -GraceSeconds can't be negative." }
    $options
}

# The command is everything after the first "--" that follows this script in the process arguments. Reading the
# process arguments, not $args, keeps arguments such as -p:Name=Value whole, and it refuses a run that isn't its own
# process: joining a job and exiting would otherwise take the caller's session with it.
function Get-ChildCommand {
    $processArguments = [Environment]::GetCommandLineArgs()
    $scriptIndex = -1
    for ($index = 0; $index -lt $processArguments.Count; $index++) {
        try {
            $candidate = [IO.Path]::GetFullPath($processArguments[$index])
        } catch {
            continue
        }

        if ([string]::Equals($candidate, $PSCommandPath, [StringComparison]::OrdinalIgnoreCase)) {
            $scriptIndex = $index
            break
        }
    }

    if ($scriptIndex -lt 0) {
        throw "Run this script as its own process: pwsh -NoProfile -File run-bounded.ps1 -Label <label> -- <command> [arguments]."
    }

    $script:ownProcess = $true
    $separator = [Array]::IndexOf($processArguments, "--", $scriptIndex + 1)
    if ($separator -lt 0 -or $separator -eq $processArguments.Count - 1) {
        throw "Put the command after --: run-bounded.ps1 -Label <label> -- <command> [arguments]."
    }

    , ($processArguments[($separator + 1)..($processArguments.Count - 1)])
}

$nativeSource = @'
using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

public sealed class GraceBoundedLine
{
    public bool IsError;
    public string Text; // null marks the end of the stream
}

public static class GraceBoundedPump
{
    public static BlockingCollection<GraceBoundedLine> Attach(Process process)
    {
        var lines = new BlockingCollection<GraceBoundedLine>();
        process.OutputDataReceived += (sender, e) => lines.Add(new GraceBoundedLine { IsError = false, Text = e.Data });
        process.ErrorDataReceived += (sender, e) => lines.Add(new GraceBoundedLine { IsError = true, Text = e.Data });
        return lines;
    }
}

public static class GraceBoundedJob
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

    const int JobObjectBasicProcessIdList = 3;
    const int JobObjectExtendedLimitInformation = 9;
    const uint KillOnJobClose = 0x2000;
    const int ProcessTerminate = 0x0001;
    const int ProcessQueryLimitedInformation = 0x1000;
    const int ErrorMoreData = 234;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int informationClass, ref ExtendedLimitInformation information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool QueryInformationJobObject(IntPtr job, int informationClass, IntPtr information, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(int access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    const int Synchronize = 0x00100000;
    const uint WaitTimeout = 0x102;

    // Held until this process exits. Closing it would kill every member, this process included.
    static IntPtr job = IntPtr.Zero;

    public static void JoinNewJob()
    {
        var created = CreateJobObjectW(IntPtr.Zero, null);
        if (created == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed");

        var limits = new ExtendedLimitInformation();
        limits.BasicLimitInformation.LimitFlags = KillOnJobClose;
        if (!SetInformationJobObject(created, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf(typeof(ExtendedLimitInformation))))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject failed");

        if (!AssignProcessToJobObject(created, GetCurrentProcess()))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed");

        job = created;
    }

    public static int[] Members()
    {
        for (int capacity = 256; ; capacity *= 4)
        {
            int size = 8 + capacity * IntPtr.Size;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                int returned;
                if (!QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, size, out returned))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorMoreData) continue;
                    throw new Win32Exception(error, "QueryInformationJobObject failed");
                }

                int assigned = Marshal.ReadInt32(buffer, 0);
                int listed = Marshal.ReadInt32(buffer, 4);
                if (listed < assigned) continue;

                var ids = new int[listed];
                for (int i = 0; i < listed; i++)
                    ids[i] = (int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64();
                return ids;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    // Members other than this process that have not exited yet. A member can stay listed briefly after it exits.
    public static int[] RunningMembers()
    {
        int self = Process.GetCurrentProcess().Id;
        var running = new System.Collections.Generic.List<int>();
        foreach (int id in Members())
        {
            if (id == self) continue;
            IntPtr handle = OpenProcess(Synchronize | ProcessQueryLimitedInformation, false, id);
            if (handle == IntPtr.Zero) continue;
            try
            {
                bool inJob;
                if (IsProcessInJob(handle, job, out inJob) && inJob && WaitForSingleObject(handle, 0) == WaitTimeout)
                    running.Add(id);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        return running.ToArray();
    }

    // Stops one member. The handle is checked against the job so a reused process ID is never stopped.
    public static bool TerminateMember(int processId)
    {
        IntPtr handle = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            bool inJob;
            if (!IsProcessInJob(handle, job, out inJob) || !inJob) return false;
            return TerminateProcess(handle, 1);
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
'@

$options = $null
$ownProcess = $false
$process = $null
$lines = $null
$exitCode = $ExitRunnerFailure
$outcome = $null
$finished = $false
$startedAt = $null
$streamState = @{
    $false = @{ Name = "stdout"; Prefix = "[out] "; Ended = $false; HeldBack = 0; Tail = [Collections.Generic.Queue[string]]::new(); Detail = 0 }
    $true = @{ Name = "stderr"; Prefix = "[err] "; Ended = $false; HeldBack = 0; Tail = [Collections.Generic.Queue[string]]::new(); Detail = 0 }
}
$allowedPrinted = 0
$allowedDropped = 0
$truncated = 0

function Add-HeldBack($State, [string]$SafeText) {
    $State.HeldBack++
    $State.Tail.Enqueue($SafeText)
    while ($State.Tail.Count -gt $TailLines) { [void]$State.Tail.Dequeue() }
}

function Write-ChildLine($Item) {
    $state = $streamState[$Item.IsError]
    if ($null -eq $Item.Text) {
        $state.Ended = $true
        return
    }

    $safe = Get-SafeText $Item.Text
    if ($script:lastShortened) { $script:truncated++ }

    # VSTest prints a failed test as "Failed <name>", "Error Message:", the message, then "Stack Trace:". The header and
    # up to $FailureDetailLines message lines are printed; the stack trace is not.
    $allowed = $false
    $ended = [string]::IsNullOrWhiteSpace($safe) -or $safe -match $StackTracePattern -or $safe -match $FailedTestPattern
    if ($state.Detail -eq -1 -and $safe -match $ErrorMessagePattern) {
        $state.Detail = $FailureDetailLines
        $allowed = $true
    } elseif ($state.Detail -gt 0 -and -not $ended) {
        $state.Detail--
        $allowed = $true
    } else {
        $state.Detail = 0
        foreach ($pattern in $AllowedPatterns) {
            if ($safe -match $pattern) {
                $allowed = $true
                break
            }
        }

        if ($safe -match $FailedTestPattern) { $state.Detail = -1 }
    }

    if (-not $allowed) {
        Add-HeldBack $state $safe
    } elseif ($script:allowedPrinted -ge $MaxAllowedLines) {
        $script:allowedDropped++
        Add-HeldBack $state $safe
    } else {
        $script:allowedPrinted++
        if ($Item.IsError) { Write-StdErr ($state.Prefix + $safe) } else { Write-StdOut ($state.Prefix + $safe) }
    }
}

# Reads whatever the child has written, up to $Milliseconds or until both streams end.
function Receive-ChildLines([int]$Milliseconds) {
    if ($null -eq $lines) { return }
    $deadline = [DateTime]::UtcNow.AddMilliseconds($Milliseconds)
    $item = $null
    while (-not ($streamState[$false].Ended -and $streamState[$true].Ended)) {
        $remaining = [int][Math]::Max(0, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        if (-not $lines.TryTake([ref]$item, $remaining)) { return }
        Write-ChildLine $item
    }
}

function Get-OwnedProcessIds {
    if ($IsWindows) {
        @([GraceBoundedJob]::RunningMembers())
    } elseif ($null -ne $process) {
        # Every member of the child's process group, the child included until it is reaped.
        $groupId = [string]$process.Id
        @(Get-ChildItem -LiteralPath /proc -Directory | Where-Object { $_.Name -match '^\d+$' } | ForEach-Object {
                try {
                    $stat = [IO.File]::ReadAllText("/proc/$($_.Name)/stat")
                    $fields = $stat.Substring($stat.LastIndexOf(')') + 2).Split(' ')
                    if ($fields[0] -ne 'Z' -and $fields[2] -eq $groupId) { [int]$_.Name }
                } catch {
                    # The process exited while it was being read.
                }
            })
    } else {
        @()
    }
}

function Send-GroupSignal([string]$Signal) {
    if ($null -ne $process) {
        & /bin/kill -s $Signal -- "-$($process.Id)" 2>$null
    }
}

# Waits about 100 ms, reading child output meanwhile if any stream is still open.
function Wait-Tick {
    if ($streamState[$false].Ended -and $streamState[$true].Ended) {
        Start-Sleep -Milliseconds 100
    } else {
        Receive-ChildLines 100
    }
}

function Wait-OwnedProcessesGone([int]$Seconds) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while (@(Get-OwnedProcessIds).Count -gt 0 -and [DateTime]::UtcNow -lt $deadline) {
        Wait-Tick
    }
}

# Stops every process the run owns and returns how many were running when teardown began and how many remain.
function Stop-OwnedProcesses([string]$Signal, [int]$GraceSeconds) {
    $before = @(Get-OwnedProcessIds).Count
    if ($before -eq 0) { return @{ Before = 0; Remaining = 0 } }

    if ($IsWindows) {
        # Termination is asynchronous; a member that started meanwhile is stopped on the next pass.
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while (@(Get-OwnedProcessIds).Count -gt 0 -and [DateTime]::UtcNow -lt $deadline) {
            foreach ($id in @(Get-OwnedProcessIds)) { [void][GraceBoundedJob]::TerminateMember($id) }
            Wait-Tick
        }
    } else {
        if ($Signal) {
            Send-GroupSignal $Signal
            Wait-OwnedProcessesGone $GraceSeconds
        }

        if (@(Get-OwnedProcessIds).Count -gt 0) {
            Send-GroupSignal "KILL"
            Wait-OwnedProcessesGone 5
        }
    }

    @{ Before = $before; Remaining = @(Get-OwnedProcessIds).Count }
}

try {
    $command = Get-ChildCommand
    $options = Get-Options $args
    $label = Get-SafeText $options.Label

    if (-not $IsWindows -and -not $IsLinux) {
        throw "Bounded runs support Windows and Linux. This platform has no supported way to own the command's processes."
    }

    $resolved = Get-Command -Name $command[0] -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $resolved) {
        throw "The command '$(Get-SafeText ([IO.Path]::GetFileName($command[0])))' was not found."
    }

    Add-Type -TypeDefinition $nativeSource -Language CSharp
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    if ($IsWindows) {
        [GraceBoundedJob]::JoinNewJob()
        $startInfo.FileName = $resolved.Source
    } else {
        foreach ($tool in "/usr/bin/setsid", "/bin/kill") {
            if (-not (Test-Path -LiteralPath $tool -PathType Leaf)) { throw "Bounded runs on Linux need $tool." }
        }

        $startInfo.FileName = "/usr/bin/setsid"
        $startInfo.ArgumentList.Add($resolved.Source)
    }

    for ($index = 1; $index -lt $command.Count; $index++) {
        $startInfo.ArgumentList.Add($command[$index])
    }

    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
    $startInfo.StandardErrorEncoding = [Text.Encoding]::UTF8

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    $lines = [GraceBoundedPump]::Attach($process)

    Write-StdOut "== $label =="
    [void]$process.Start()
    $startedAt = [DateTime]::UtcNow
    $process.StandardInput.Close()
    $process.BeginOutputReadLine()
    $process.BeginErrorReadLine()

    $limit = if ($options.TimeoutSeconds -gt 0) { "{0}s" -f $options.TimeoutSeconds } else { "none" }
    Write-StdOut ("Started: {0} with {1} argument(s); process {2}; time limit {3}." -f (Get-SafeText ([IO.Path]::GetFileName($resolved.Source))), ($command.Count - 1), $process.Id, $limit)

    while (-not $process.HasExited) {
        if ($options.TimeoutSeconds -gt 0 -and ([DateTime]::UtcNow - $startedAt).TotalSeconds -ge $options.TimeoutSeconds) {
            $outcome = "timed out"
            break
        }

        Receive-ChildLines 200
    }

    if ($null -eq $outcome) {
        $process.WaitForExit(0) | Out-Null
        $outcome = "exited"
        $exitCode = $process.ExitCode
        # A descendant that still holds the output pipes keeps the streams open; teardown closes them.
        Receive-ChildLines $DrainMilliseconds
    }

    $finished = $true
} catch {
    $finished = $true
    $outcome = "failed"
    $exitCode = $ExitRunnerFailure
    Write-StdErr ("run-bounded: {0}" -f (Get-SafeText $_.Exception.Message))
} finally {
    # Reached without $finished only when the run was stopped (Ctrl+C).
    if (-not $finished) {
        $outcome = "interrupted"
        $exitCode = $ExitInterrupted
    }

    $teardown = $null
    try {
        if ($null -ne $process -and $null -ne $startedAt) {
            switch ($outcome) {
                "interrupted" {
                    # On Windows the command shares this console and received the Ctrl+C itself.
                    if (-not $IsWindows) { Send-GroupSignal "INT" }
                    Wait-OwnedProcessesGone $options.GraceSeconds
                    $teardown = Stop-OwnedProcesses "TERM" $options.GraceSeconds
                }
                "timed out" {
                    $exitCode = $ExitTimedOut
                    $teardown = Stop-OwnedProcesses "TERM" $options.GraceSeconds
                }
                default { $teardown = Stop-OwnedProcesses "TERM" $options.GraceSeconds }
            }

            Receive-ChildLines $DrainMilliseconds
        }
    } catch {
        Write-StdErr ("run-bounded: teardown failed: {0}" -f (Get-SafeText $_.Exception.Message))
        $teardown = @{ Before = -1; Remaining = -1 }
    }

    $out = $streamState[$false]
    $err = $streamState[$true]
    if ($null -ne $startedAt) {
        Write-StdOut ("Held back: {0} stdout line(s), {1} stderr line(s); {2} line(s) shortened to {3} characters." -f $out.HeldBack, $err.HeldBack, $truncated, $MaxLineLength)
        if ($allowedDropped -gt 0) {
            Write-StdOut ("Allowed-line limit of {0} reached; {1} more allowed line(s) held back." -f $MaxAllowedLines, $allowedDropped)
        }
    }

    if ($exitCode -ne 0) {
        foreach ($state in $out, $err) {
            if ($state.Tail.Count -gt 0) {
                Write-StdErr ("Last {0} of {1} held-back {2} line(s):" -f $state.Tail.Count, $state.HeldBack, $state.Name)
                foreach ($line in $state.Tail) { Write-StdErr ("  " + $line) }
            }
        }
    }

    if ($null -ne $teardown) {
        if ($teardown.Remaining -eq 0) {
            Write-StdOut ("Teardown: stopped {0} owned process(es); 0 remain." -f $teardown.Before)
        } else {
            Write-StdOut "Teardown: could not confirm that every owned process stopped."
            if ($exitCode -eq 0) { $exitCode = $ExitRunnerFailure }
        }
    }

    switch ($outcome) {
        "exited" { Write-StdOut ("Result: the command exited with code {0}; exit code {1}." -f $process.ExitCode, $exitCode) }
        "timed out" { Write-StdOut ("Result: timed out after {0}s; exit code {1}." -f $options.TimeoutSeconds, $exitCode) }
        "interrupted" { Write-StdOut ("Result: interrupted; exit code {0}." -f $exitCode) }
        default { Write-StdOut ("Result: the run did not start; exit code {0}." -f $exitCode) }
    }

    [Console]::Out.Flush()
    [Console]::Error.Flush()
    if ($ownProcess) {
        # A plain exit can't set the code once Ctrl+C has stopped the script.
        [Environment]::Exit($exitCode)
    }

    exit $exitCode
}
