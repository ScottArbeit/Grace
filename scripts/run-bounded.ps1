<#
.SYNOPSIS
Runs one local validation or demo command and reports bounded, fixed-field diagnostics, then stops every process it
started.

.DESCRIPTION
Local demos and hosted validation runs start processes whose output can be long and can carry credentials. This
script runs one command on Windows and prints only fixed text, names from lists in this script, and measured numbers.
It never prints its own arguments, the command's arguments, or any text taken from child output, and it reads no
environment variable's value.

- What it started: the program (dotnet.exe, pwsh.exe, or powershell.exe; otherwise "<program not shown>"), the
  argument count, the process ID, and the time limit.
- For the DebugLocal example below, the requested profile, expected resources, and optional cache. These fixed
  names describe the request only. The runner cannot verify resource startup or cleanup.
- One fixed status line for each child line on the allow-list:
  - isolated DebugLocal validation: the launcher's startup failure message on stderr;
  - startup: the Grace pub-sub provider and authentication mode, that a Cosmos DB database and container are in use,
    listening addresses on a loopback or any-address host (scheme, host, and port), and "Application started.";
  - build: "Build succeeded." or "Build FAILED.", warning and error counts, and each compiler error's code when its
    prefix is FS, CS, MSB, NU, NETSDK, or BC;
  - tests: that a test failed, assembly outcome counts, and totals;
  - unhandled exceptions: the exception's type when it is a common System exception.
  A child value that isn't on its list is replaced by fixed text such as "<not shown>". The runner never copies
  test, resource, file, or assembly names from child output. At most 200 such lines are printed.
- How many lines it held back from each stream, and how many were longer than 400 characters.
- The teardown result and the exit code. When teardown can't be confirmed, also why: the type of the runner's own
  exception or how many processes were not shown to have stopped, then the numbers from its last query for the run's
  processes.

The run owns every process its command starts, including descendants whose parent has exited: the script places itself
in a new job object that kills its members when the script's process ends, and at teardown it stops every member except
itself. A member it can't open or stop counts as still running. Containers and other resources that a child asks a
service to create are not processes of the run; the command must remove them itself. Other platforms are refused,
because none of them gives the script a way to confirm teardown.

Exit codes: the command's own exit code, whatever it is. When the script ends the run itself it prints a fixed
"run-bounded:" reason line on stderr and exits 124 (the -TimeoutSeconds limit), 130 (Ctrl+C), or 125 (an invalid
option, a command that could not be started, or a teardown it could not confirm). A command that exits 0 still yields
125 when teardown can't be confirmed. On Ctrl+C the command receives the interrupt and has -GraceSeconds to exit before
the rest is stopped.

Run it as its own process with "pwsh -File", with the command after "--". The script reads the command from its process
arguments, so arguments such as -p:Name=Value, empty arguments, and arguments with spaces reach the command unchanged.

.EXAMPLE
pwsh -NoProfile -File ./scripts/run-bounded.ps1 -TimeoutSeconds 3600 -- pwsh -NoProfile -File ./scripts/dotnet-test.ps1 src/Grace.Server.Tests/Grace.Server.Tests.fsproj -c Release --no-build

.EXAMPLE
pwsh -NoProfile -File ./scripts/run-bounded.ps1 -TimeoutSeconds 600 -GraceSeconds 30 -- pwsh -NoProfile -File ./scripts/start-debuglocal.ps1 -Isolated -Validation

.EXAMPLE
pwsh -NoProfile -File ./scripts/run-bounded.ps1 -TimeoutSeconds 600 -GraceSeconds 30 -- dotnet run --project src/Grace.Aspire.AppHost --launch-profile DebugLocal
#>

# There is no param block on purpose: PowerShell would bind the command's own arguments (-c, -p:Name=Value) to this
# script's parameters. Options and the command are read from the process arguments below.
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false

$MaxLineLength = 400
$MaxCaptureLength = 4096
$QueueCapacity = 1024
$MaxAllowedLines = 200
$DrainMilliseconds = 2000

$ExitTimedOut = 124
$ExitRunnerFailure = 125
$ExitInterrupted = 130

# A run that this script ends or refuses. Its message is fixed text and is the only exception text ever printed.
class RunBoundedFailure : System.Exception {
    RunBoundedFailure([string]$Reason) : base($Reason) {}
}

function Stop-Run([string]$Reason) { throw [RunBoundedFailure]::new($Reason) }

function Write-StdOut([string]$Text) { [Console]::Out.WriteLine($Text) }
function Write-StdErr([string]$Text) { [Console]::Error.WriteLine($Text) }

#region Fixed status projection of allowed lines

# Recognize only the documented argument order. Extra options or application arguments can change the request.
function Write-RequestedProfile([string]$Program, [string[]]$Command) {
    if ($Program -eq 'pwsh.exe' -and $Command.Count -eq 6 -and
        $Command[1] -ceq '-NoProfile' -and $Command[2] -ceq '-File' -and
        $Command[3].Replace('\','/') -ceq './scripts/start-debuglocal.ps1' -and
        $Command[4] -ceq '-Isolated' -and $Command[5] -ceq '-Validation') {
        $script:isolatedValidation = $true
        Write-StdOut 'Requested profile: isolated DebugLocal validation'
        Write-StdOut 'Expected resources: grace-server, redis, azurite, cosmos'
        Write-StdOut 'Resource startup and cleanup are unverified.'
        return
    }
    if ($Program -ne 'dotnet.exe' -or $Command.Count -ne 6 -or
        -not $Command[1].Equals('run') -or -not $Command[2].Equals('--project') -or
        -not $Command[4].Equals('--launch-profile') -or -not $Command[5].Equals('DebugLocal')) { return }

    $project = $Command[3].Replace('\', '/')
    if ($project.StartsWith('./', [StringComparison]::Ordinal)) { $project = $project.Substring(2) }
    if (-not $project.Equals('src/Grace.Aspire.AppHost') -and
        -not $project.Equals('src/Grace.Aspire.AppHost/Grace.Aspire.AppHost.csproj')) { return }

    Write-StdOut 'Requested profile: DebugLocal'
    Write-StdOut 'Expected resources: grace-server, redis, azurite, cosmos'
    Write-StdOut 'Optional resource: grace-cache'
    Write-StdOut 'Resource startup and cleanup are unverified.'
}

# Every name in child status lines comes from these lists, never from child output. A child line can only select a name;
# a value that isn't on its list is replaced by fixed text. Counts, ports, and compiler error numbers are printed as
# the digits they matched.
$TrustedNames = @{
    Outcome = @("Passed", "Failed", "Skipped")
    TestRun = @("Successful", "Failed", "Aborted")
    Build = @("succeeded", "FAILED")
    Count = @("Total tests", "Passed", "Failed", "Skipped")
    Severity = @("Warning", "Error")
    CompilerPrefix = @("FS", "CS", "MSB", "NU", "NETSDK", "BC")
    # The cases of GracePubSubSystem in Grace.Types.
    PubSubProvider = @("UnknownPubSubProvider", "AzureEventHubs", "AzureServiceBus", "AwsSqs", "GoogleCloudPubSub")
    Authentication = @("managed identity", "connection string")
    Scheme = @("http", "https")
    Host = @("localhost", "127.0.0.1", "[::1]", "0.0.0.0", "[::]")
    ExceptionType = @(
        "System.Exception", "System.AggregateException", "System.ArgumentException", "System.ArgumentNullException",
        "System.ArgumentOutOfRangeException", "System.FormatException", "System.InvalidOperationException",
        "System.NotImplementedException", "System.NotSupportedException", "System.NullReferenceException",
        "System.ObjectDisposedException", "System.OperationCanceledException", "System.TimeoutException",
        "System.UnauthorizedAccessException", "System.Collections.Generic.KeyNotFoundException", "System.IO.IOException",
        "System.IO.FileNotFoundException", "System.IO.DirectoryNotFoundException", "System.Net.Http.HttpRequestException",
        "System.Net.Sockets.SocketException", "System.Threading.Tasks.TaskCanceledException")
    Program = @("dotnet.exe", "pwsh.exe", "powershell.exe")
}

# Returns the entry of trusted list $Set that equals $Value, or $null.
function Select-Trusted([string]$Value, [string]$Set) {
    foreach ($name in $TrustedNames[$Set]) {
        if ([string]::Equals($name, $Value, [StringComparison]::Ordinal)) { return $name }
    }

    $null
}

function Get-TrustedOrText([string]$Value, [string]$Set, [string]$Text) {
    $name = Select-Trusted $Value $Set
    if ($null -eq $name) { $Text } else { $name }
}

# Returns the line to print for an allowed child line, built only from fixed text, trusted names, and matched digits,
# or $null when the line is not on the allow-list.
function Get-StatusLine([string]$Line) {
    if ($Line -match '^\s*(?<outcome>\w+)!\s+-\s+Failed:\s*(?<f>\d{1,9}),\s*Passed:\s*(?<p>\d{1,9}),\s*Skipped:\s*(?<s>\d{1,9}),\s*Total:\s*(?<t>\d{1,9})\b') {
        $outcome = Get-TrustedOrText $Matches.outcome "Outcome" "<outcome not shown>"
        return "{0}! - Failed: {1}, Passed: {2}, Skipped: {3}, Total: {4}" -f $outcome, [long]$Matches.f, [long]$Matches.p, [long]$Matches.s, [long]$Matches.t
    }

    if ($Line -match '^\s*(?<key>Total tests|Passed|Failed|Skipped):\s*(?<value>\d{1,9})\s*$') {
        return "{0}: {1}" -f (Get-TrustedOrText $Matches.key "Count" "<count not shown>"), [long]$Matches.value
    }

    if ($Line -match '^\s*Failed\s+[^\s:!]') { return "A test failed (name not shown)." }

    if ($Line -match '^\s*Test Run (?<result>\w+)') {
        $result = Select-Trusted $Matches.result "TestRun"
        if ($null -ne $result) { return "Test Run $result." }
        return $null
    }

    if ($Line -match '^\s*Build (?<result>\w+)\.?\s*$') {
        $result = Select-Trusted $Matches.result "Build"
        if ($null -ne $result) { return "Build $result." }
        return $null
    }

    if ($Line -match '^\s*(?<count>\d{1,9}) (?<kind>\w+)\(s\)\s*$') {
        $kind = Select-Trusted $Matches.kind "Severity"
        if ($null -ne $kind) { return "{0} {1}(s)" -f [long]$Matches.count, $kind }
        return $null
    }

    if ($Line -match ':\s*error\s+(?<prefix>[A-Z]{1,10})(?<number>\d{1,6})\s*:') {
        $prefix = Select-Trusted $Matches.prefix "CompilerPrefix"
        if ($null -eq $prefix) { return "Compiler error (code not shown)." }
        return "Compiler error {0}{1}." -f $prefix, $Matches.number
    }

    if ($Line -match '^\s*Grace pub-sub: provider (?<provider>[^;.\s]+)(?<rest>.*)$') {
        $provider = Get-TrustedOrText $Matches.provider "PubSubProvider" "<not shown>"
        if ($Matches.rest -match '; authentication (?<auth>[a-z ]+)\.\s*$') {
            return "Grace pub-sub: provider {0}; names not shown; authentication {1}." -f $provider, (Get-TrustedOrText $Matches.auth "Authentication" "<not shown>")
        }

        return "Grace pub-sub: provider $provider."
    }

    if ($Line -match '^\s*Using CosmosDB database ') { return "Using CosmosDB database and container (names not shown)." }

    if ($Line -match '\bNow listening on:\s*(?<url>\S+)') {
        $url = $Matches.url
        $uri = $null
        if ([Uri]::TryCreate($url, [UriKind]::Absolute, [ref]$uri)) {
            $scheme = Select-Trusted $uri.Scheme "Scheme"
            $hostName = Select-Trusted $uri.Host "Host"
            if ($null -ne $scheme -and $null -ne $hostName) {
                $address = "{0}://{1}:{2}" -f $scheme, $hostName, $uri.Port
                return "Now listening on: $address"
            }
        }

        return "Now listening on: <address not shown>"
    }

    if ($Line -match '\bApplication started\.') { return "Application started." }

    if ($Line -match '^\s*Unhandled exception\.\s*(?:(?<type>[^\s:]{1,200})\s*:)?') {
        $type = Select-Trusted $Matches['type'] "ExceptionType"
        if ($null -eq $type) { return "Unhandled exception (type not shown)." }
        return "Unhandled exception. $type"
    }

    $null
}

#endregion

#region Arguments

# The process arguments must be "pwsh [options] -File <this script> [runner options] -- <command> [arguments]", and no
# other script may be on the call stack. Anything else is refused: joining a job and exiting would otherwise take the
# caller's process with it.
function Get-Invocation {
    foreach ($frame in Get-PSCallStack) {
        if ($frame.ScriptName -and -not [string]::Equals($frame.ScriptName, $PSCommandPath, [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Run "run this script as its own process: pwsh -NoProfile -File run-bounded.ps1 [options] -- <command> [arguments]."
        }
    }

    $processArguments = [Environment]::GetCommandLineArgs()
    $valueOptions = @("config", "configurationname", "configurationfile", "custompipename", "encodedarguments", "ea", "ep", "ex",
        "executionpolicy", "if", "inp", "inputformat", "o", "of", "outputformat", "settings", "settingsfile", "w",
        "windowstyle", "wd", "workingdirectory")
    $commandOptions = @("c", "command", "cwa", "commandwithargs", "e", "ec", "encodedcommand")
    $operand = -1
    for ($index = 1; $index -lt $processArguments.Count; $index++) {
        $argument = $processArguments[$index]
        if ($argument -match '^(?:-|--|/)(?<name>[A-Za-z]+)$') {
            $name = $Matches.name.ToLowerInvariant()
            if ($name -in "f", "fi", "fil", "file") { $operand = $index + 1; break }
            if ($name -in $commandOptions) { break }
            if ($name -in $valueOptions) { $index++ }
            continue
        }

        $operand = $index
        break
    }

    $isThisScript = $false
    if ($operand -gt 0 -and $operand -lt $processArguments.Count) {
        try {
            $isThisScript = [string]::Equals([IO.Path]::GetFullPath($processArguments[$operand]), $PSCommandPath, [StringComparison]::OrdinalIgnoreCase)
        } catch {
            $isThisScript = $false
        }
    }

    if (-not $isThisScript) {
        Stop-Run "run this script as its own process: pwsh -NoProfile -File run-bounded.ps1 [options] -- <command> [arguments]."
    }

    $script:ownProcess = $true
    if (-not $IsWindows) { Stop-Run "bounded runs support Windows only." }

    $separator = [Array]::IndexOf($processArguments, "--", $operand + 1)
    if ($separator -lt 0 -or $separator -eq $processArguments.Count - 1) {
        Stop-Run "put the command after --: run-bounded.ps1 [options] -- <command> [arguments]."
    }

    $options = @{ TimeoutSeconds = 0; GraceSeconds = 10 }
    $runnerArguments = @(if ($separator -gt $operand + 1) { $processArguments[($operand + 1)..($separator - 1)] })
    for ($index = 0; $index -lt $runnerArguments.Count; $index += 2) {
        $position = $index + 1
        $name = $runnerArguments[$index].ToLowerInvariant()
        if ($name -notin "-timeoutseconds", "-graceseconds") {
            Stop-Run "option $position is not -TimeoutSeconds or -GraceSeconds."
        }

        if ($index + 1 -ge $runnerArguments.Count) { Stop-Run "option $position needs a value." }
        $value = $runnerArguments[$index + 1]
        $number = 0
        $limit = if ($name -eq "-timeoutseconds") { 86400 } else { 3600 }
        if (-not [int]::TryParse($value, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$number) -or $number -gt $limit) {
            Stop-Run ("option {0} needs a whole number from 0 to {1}." -f $position, $limit)
        }

        if ($name -eq "-timeoutseconds") { $options.TimeoutSeconds = $number } else { $options.GraceSeconds = $number }
    }

    @{ Options = $options; Command = @($processArguments[($separator + 1)..($processArguments.Count - 1)]) }
}

#endregion

$nativeSource = @'
using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public sealed class GraceBoundedLine
{
    public bool IsError;
    public bool HasEmbeddedReturn;
    public string Text; // null marks the end of the stream
    public long Length; // the line's full length; Text keeps at most the first maxCapture characters
}

// Reads both streams on their own threads into a bounded queue. A full queue stops the readers, so the child blocks on
// its next write instead of growing this process's memory, and no line keeps more than maxCapture characters.
public static class GraceBoundedPump
{
    public static BlockingCollection<GraceBoundedLine> Start(Process process, int maxCapture, int capacity)
    {
        var lines = new BlockingCollection<GraceBoundedLine>(capacity);
        Read(process.StandardOutput, false, lines, maxCapture);
        Read(process.StandardError, true, lines, maxCapture);
        return lines;
    }

    static void Read(StreamReader reader, bool isError, BlockingCollection<GraceBoundedLine> lines, int maxCapture)
    {
        var thread = new Thread(() =>
        {
            var buffer = new char[8192];
            var current = new StringBuilder();
            long length = 0;
            bool pendingReturn = false, embeddedReturn = false;
            try
            {
                int count;
                while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        char c = buffer[i];
                        if (c == '\n')
                        {
                            lines.Add(new GraceBoundedLine { IsError = isError, Text = current.ToString(), Length = length, HasEmbeddedReturn = embeddedReturn });
                            pendingReturn = embeddedReturn = false;
                            current.Clear();
                            length = 0;
                        }
                        else
                        {
                            // Ignore CR as before, but only CRLF can terminate an exact launcher message.
                            embeddedReturn |= pendingReturn;
                            pendingReturn = c == '\r';
                            if (pendingReturn) continue;
                            length++;
                            if (current.Length < maxCapture) current.Append(c);
                        }
                    }
                }

                if (length > 0) lines.Add(new GraceBoundedLine { IsError = isError, Text = current.ToString(), Length = length, HasEmbeddedReturn = embeddedReturn || pendingReturn });
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                lines.Add(new GraceBoundedLine { IsError = isError, Text = null });
            }
        });
        thread.IsBackground = true;
        thread.Start();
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
    const int Synchronize = 0x00100000;
    const int ErrorInvalidParameter = 87;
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

    // Held until this process exits. Closing it would kill every member, this process included.
    static IntPtr job = IntPtr.Zero;

    public static void JoinNewJob()
    {
        var created = CreateJobObjectW(IntPtr.Zero, null);
        if (created == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

        var limits = new ExtendedLimitInformation();
        limits.BasicLimitInformation.LimitFlags = KillOnJobClose;
        if (!SetInformationJobObject(created, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf(typeof(ExtendedLimitInformation))))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        if (!AssignProcessToJobObject(created, GetCurrentProcess()))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        job = created;
    }

    // The last completed member query, kept only to explain a teardown that can't be confirmed: its Windows error (0 when
    // it succeeded), how many processes Windows said the job has, how many it listed, and how many the buffer could
    // hold. -1 means unknown. A larger buffer helps only after ErrorMoreData; a query that succeeds but lists fewer
    // processes than the job has already had room for them.
    public static int LastError = -1, LastAssigned = -1, LastListed = -1, LastCapacity = -1;

    static int[] Members()
    {
        for (int capacity = 256; ; capacity *= 4)
        {
            int size = 8 + capacity * IntPtr.Size;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                int returned;
                int error = QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, size, out returned) ? 0 : Marshal.GetLastWin32Error();
                bool answered = error == 0 || error == ErrorMoreData;
                int assigned = answered ? Marshal.ReadInt32(buffer, 0) : -1;
                int listed = answered ? Marshal.ReadInt32(buffer, 4) : -1;
                LastError = error;
                LastAssigned = assigned;
                LastListed = listed;
                LastCapacity = capacity;
                if (!answered) throw new Win32Exception(error);
                if (error == ErrorMoreData || listed < assigned) continue;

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

    // Members other than this process that may still be running. A member that has exited can stay listed briefly and
    // is left out. A member this process can't open or check is counted as running: it can't be shown to have stopped.
    public static int[] RunningMembers()
    {
        int self = Process.GetCurrentProcess().Id;
        var running = new System.Collections.Generic.List<int>();
        foreach (int id in Members())
        {
            if (id == self) continue;
            IntPtr handle = OpenProcess(Synchronize | ProcessQueryLimitedInformation, false, id);
            if (handle == IntPtr.Zero)
            {
                if (Marshal.GetLastWin32Error() != ErrorInvalidParameter) running.Add(id);
                continue;
            }

            try
            {
                bool inJob;
                if (!IsProcessInJob(handle, job, out inJob)) { running.Add(id); continue; }
                if (inJob && WaitForSingleObject(handle, 0) != 0) running.Add(id);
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

$invocation = $null
$options = $null
$ownProcess = $false
$process = $null
$lines = $null
$exitCode = $ExitRunnerFailure
$outcome = $null
$finished = $false
$startedAt = $null
$spawnTicks = $null
$streamState = @{
    $false = @{ Prefix = "[out] "; Ended = $false; HeldBack = 0 }
    $true = @{ Prefix = "[err] "; Ended = $false; HeldBack = 0 }
}
$allowedPrinted = 0
$allowedDropped = 0
$longLines = 0
$isolatedValidation = $false
$startupFailure = 'Isolated DebugLocal validation startup failed.'

# Prints an allowed line's fixed-field projection on the stream it came from, or counts the line as held back.
function Write-ChildLine($Item) {
    $state = $streamState[$Item.IsError]
    if ($null -eq $Item.Text) {
        $state.Ended = $true
        return
    }

    if ($Item.Length -gt $MaxLineLength) { $script:longLines++ }
    $clean = $Item.Text -replace '\x1B\[[0-9;?]*[ -/]*[@-~]', '' -replace '[\x00-\x08\x0B-\x1F\x7F]', ''
    $printed = if ($isolatedValidation -and $Item.IsError -and !$Item.HasEmbeddedReturn -and $Item.Text.Equals($startupFailure)) {
        $startupFailure
    } else {
        Get-StatusLine $clean
    }

    if ($null -eq $printed) {
        $state.HeldBack++
    } elseif ($script:allowedPrinted -ge $MaxAllowedLines) {
        $script:allowedDropped++
        $state.HeldBack++
    } else {
        $script:allowedPrinted++
        if ($Item.IsError) { Write-StdErr ($state.Prefix + $printed) } else { Write-StdOut ($state.Prefix + $printed) }
    }
}

# Reads what the child has written for up to $Milliseconds, or until both streams end. It always returns by the
# deadline, however fast the child writes.
function Receive-ChildLines([int]$Milliseconds) {
    if ($null -eq $lines) { return }
    $deadline = [DateTime]::UtcNow.AddMilliseconds($Milliseconds)
    $item = $null
    do {
        if ($streamState[$false].Ended -and $streamState[$true].Ended) { return }
        $remaining = [int][Math]::Max(0, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        if (-not $lines.TryTake([ref]$item, $remaining)) { return }
        Write-ChildLine $item
    } while ([DateTime]::UtcNow -lt $deadline)
}

function Get-OwnedProcessIds { @([GraceBoundedJob]::RunningMembers()) }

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
function Stop-OwnedProcesses {
    $before = @(Get-OwnedProcessIds).Count
    if ($before -eq 0) { return @{ Before = 0; Remaining = 0 } }

    # Termination is asynchronous; a member that started meanwhile is stopped on the next pass.
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (@(Get-OwnedProcessIds).Count -gt 0 -and [DateTime]::UtcNow -lt $deadline) {
        foreach ($id in @(Get-OwnedProcessIds)) { [void][GraceBoundedJob]::TerminateMember($id) }
        Wait-Tick
    }

    @{ Before = $before; Remaining = @(Get-OwnedProcessIds).Count }
}

try {
    $invocation = Get-Invocation
    $options = $invocation.Options
    $command = $invocation.Command

    # Only the suite's spawn fixture uses this session-local, test-owned buffer. Never open a path from the command.
    if ($command.Count -eq 9 -and $command[4] -eq "$PSScriptRoot\tests\fixtures\run-bounded-fake-child.ps1" -and
        $command[5] -eq '-StateDirectory' -and $command[7] -eq '-Mode' -and $command[8] -eq 'spawn' -and
        $command[6] -cmatch '\\(grace-run-bounded-[0-9a-f]{32})\\spawn-state\z') {
        $spawnMapName = "Local\$($Matches[1])"
        $spawnTicks = [long[]]::new(4)
    }

    $resolved = Get-Command -Name $command[0] -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $resolved) { Stop-Run "the command could not be started." }

    Add-Type -TypeDefinition $nativeSource -Language CSharp
    try {
        [GraceBoundedJob]::JoinNewJob()
    } catch {
        Stop-Run "the job object that owns the command's processes could not be created."
    }

    $startInfo = [Diagnostics.ProcessStartInfo]::new($resolved.Source)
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
    Write-StdOut "== run-bounded =="
    try {
        [void]$process.Start()
    } catch {
        Stop-Run "the command could not be started."
    }

    $startedAt = [DateTime]::UtcNow
    $lines = [GraceBoundedPump]::Start($process, $MaxCaptureLength, $QueueCapacity)
    $process.StandardInput.Close()

    $program = Get-TrustedOrText ([IO.Path]::GetFileName($resolved.Source)) "Program" "<program not shown>"
    $limit = if ($options.TimeoutSeconds -gt 0) { "{0}s" -f $options.TimeoutSeconds } else { "none" }
    Write-StdOut ("Started: {0} with {1} argument(s); process {2}; time limit {3}." -f $program, ($command.Count - 1), $process.Id, $limit)
    Write-RequestedProfile $program $command

    while (-not $process.HasExited) {
        if ($options.TimeoutSeconds -gt 0 -and ([DateTime]::UtcNow - $startedAt).TotalSeconds -ge $options.TimeoutSeconds) {
            $outcome = "timed out"
            break
        }

        Receive-ChildLines 200
    }

    if ($null -eq $outcome) {
        $process.WaitForExit()
        if ($spawnTicks) { $spawnTicks[0] = [Diagnostics.Stopwatch]::GetTimestamp() }
        $outcome = "exited"
        $exitCode = $process.ExitCode
        # A descendant that still holds the output pipes keeps the streams open; teardown closes them.
        Receive-ChildLines $DrainMilliseconds
        if ($spawnTicks) { $spawnTicks[1] = [Diagnostics.Stopwatch]::GetTimestamp() }
    }

    $finished = $true
} catch [RunBoundedFailure] {
    $finished = $true
    $outcome = "failed"
    $exitCode = $ExitRunnerFailure
    Write-StdErr ("run-bounded: failed: {0}" -f $_.Exception.Message)
} catch {
    $finished = $true
    $outcome = "failed"
    $exitCode = $ExitRunnerFailure
    Write-StdErr ("run-bounded: failed: unexpected {0}." -f $_.Exception.GetType().Name)
} finally {
    # Reached without $finished only when the run was stopped (Ctrl+C).
    if (-not $finished) {
        $outcome = "interrupted"
        $exitCode = $ExitInterrupted
    }

    $teardown = $null
    $teardownFailure = $null
    try {
        if ($null -ne $startedAt) {
            if ($outcome -eq "interrupted") {
                # The command shares this console and received the Ctrl+C itself.
                Wait-OwnedProcessesGone $options.GraceSeconds
            }

            $teardown = Stop-OwnedProcesses
            if ($spawnTicks) { $spawnTicks[2] = [Diagnostics.Stopwatch]::GetTimestamp() }
            Receive-ChildLines $DrainMilliseconds
            if ($spawnTicks) { $spawnTicks[3] = [Diagnostics.Stopwatch]::GetTimestamp() }
        }
    } catch {
        $teardown = @{ Before = -1; Remaining = -1 }
        $teardownFailure = $_.Exception.GetBaseException().GetType().Name
    }

    if ($null -ne $startedAt) {
        Write-StdOut ("Held back: {0} stdout line(s), {1} stderr line(s); {2} line(s) longer than {3} characters." -f $streamState[$false].HeldBack, $streamState[$true].HeldBack, $longLines, $MaxLineLength)
        if ($allowedDropped -gt 0) {
            Write-StdOut ("Allowed-line limit of {0} reached; {1} more allowed line(s) held back." -f $MaxAllowedLines, $allowedDropped)
        }
    }

    $confirmed = $null -eq $teardown -or $teardown.Remaining -eq 0
    if ($null -ne $teardown) {
        if ($confirmed) {
            Write-StdOut ("Teardown: stopped {0} owned process(es); 0 remain." -f $teardown.Before)
        } else {
            Write-StdOut "Teardown: could not confirm that every owned process stopped."
            $why = if ($null -ne $teardownFailure) { $teardownFailure } else { "{0} process(es) not shown to have stopped" -f $teardown.Remaining }
            Write-StdOut ("Teardown check: {0}; last process query: error {1}, assigned {2}, listed {3}, room for {4}." -f $why,
                [GraceBoundedJob]::LastError, [GraceBoundedJob]::LastAssigned, [GraceBoundedJob]::LastListed, [GraceBoundedJob]::LastCapacity)
            if ($exitCode -eq 0) { $exitCode = $ExitRunnerFailure }
        }
    }

    switch ($outcome) {
        "timed out" {
            $exitCode = $ExitTimedOut
            Write-StdErr "run-bounded: stopped: the time limit was reached."
        }
        "interrupted" { Write-StdErr "run-bounded: stopped: interrupted with Ctrl+C." }
    }

    if (-not $confirmed) { Write-StdErr "run-bounded: failed: teardown could not confirm that every owned process stopped." }

    switch ($outcome) {
        "exited" { Write-StdOut ("Result: the command exited with code {0}; exit code {1}." -f $process.ExitCode, $exitCode) }
        "timed out" { Write-StdOut ("Result: timed out after {0}s; exit code {1}." -f $options.TimeoutSeconds, $exitCode) }
        "interrupted" { Write-StdOut ("Result: interrupted; exit code {0}." -f $exitCode) }
        default { Write-StdOut ("Result: the run did not start; exit code {0}." -f $exitCode) }
    }

    # Copy the four ticks after all observations. Slot zero belongs to the fake child.
    if ($spawnTicks) {
        try {
            $map = [IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting($spawnMapName, [IO.MemoryMappedFiles.MemoryMappedFileRights]::Write)
            try {
                $view = $map.CreateViewAccessor(0, 40, [IO.MemoryMappedFiles.MemoryMappedFileAccess]::Write)
                try {
                    for ($i = 0; $i -lt $spawnTicks.Length; $i++) {
                        $view.Write(8 + 8 * $i, $spawnTicks[$i])
                    }
                } finally { $view.Dispose() }
            } finally { $map.Dispose() }
        } catch { } # Missing diagnostics must never change the runner's output or exit code.
    }
    [Console]::Out.Flush()
    [Console]::Error.Flush()
    if ($ownProcess) {
        # A plain exit can't set the code once Ctrl+C has stopped the script.
        [Environment]::Exit($exitCode)
    }

    exit $exitCode
}
