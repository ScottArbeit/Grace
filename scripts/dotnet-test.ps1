<#
.SYNOPSIS
Runs dotnet test with a temporary directory that was chosen before dotnet starts. Use it for every Grace test run.

.DESCRIPTION
Takes the same arguments as dotnet test and exits with its exit code. When a PowerShell script or prompt calls it, put quotes
around '--', because PowerShell removes a plain one.

dotnet, MSBuild and the test host all use the temporary directory before any test code can check it, so a check inside the
tests is too late. This script doesn't use the caller's temporary directory. On Windows it creates a new one in this checkout's
TestResults directory. Elsewhere it uses /tmp itself, because a longer path would exceed the limit on Unix socket paths. It
fails before dotnet starts when /tmp is a link or isn't a directory.

UserDirectoryIsolation.targets then names a throwaway user directory in it for each project, and refuses to start the tests
without this script. The real HOME and USERPROFILE stay, so dotnet, NuGet and user secrets work as usual.

On Windows, run pwsh -File ./scripts/dotnet-test.ps1 in a separate process to capture dotnet output.
In-process PowerShell redirection misses the output because dotnet inherits the process handles.

On Windows the directory is removed when dotnet returns, unless a test run kept its user directory there or this script can't tell.

When dotnet returns, this script compares each test process's cleanup record with what is on disk. Locally it prints the
outcome and reason. On GitHub Actions it reports selection, test host creation and cleanup by run ID and profile number,
without paths or record details. The lines never change the exit code. If Ctrl+C interrupts the launcher during dotnet test,
it reports the records location locally or the run ID on GitHub Actions, skips cleanup
and requests exit code 130 for pwsh -File. On Windows a private job stops the test processes when the launcher closes its handle. A forced process kill can leave records without a message.

.EXAMPLE
pwsh ./scripts/dotnet-test.ps1 src/Grace.CLI.Tests/Grace.CLI.Tests.fsproj -c Release --no-build --filter "Name~Watch"
#>

# There is no param block on purpose: PowerShell would bind dotnet's arguments, such as -c, to this script's parameters.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

# Returns the arguments as they were written. PowerShell splits one such as -p:Name=Value in two.
function Get-WrittenArguments([object[]]$Received, [bool]$StartedByProcess) {
    if ($StartedByProcess) {
        # pwsh started this script, so the process still has the arguments after the script's path.
        $all = [Environment]::GetCommandLineArgs()
        for ($i = 1; $i -lt $all.Count; $i++) {
            if ($all[$i].EndsWith('.ps1') -and [IO.Path]::GetFullPath($all[$i], $PWD.Path) -eq $PSCommandPath) {
                return @($all | Select-Object -Skip ($i + 1))
            }
        }
    }

    for ($i = 0; $i -lt $Received.Count; $i++) {
        if ($Received[$i] -match '^-[^:]+:$' -and $i + 1 -lt $Received.Count) {
            "$($Received[$i])$($Received[++$i])"
        } else {
            "$($Received[$i])"
        }
    }
}

# Says whether anything has this path: yes, no, or unknown when the system doesn't answer. It doesn't follow a link.
function Get-Presence([string]$Path) {
    try {
        $null = [IO.File]::GetAttributes($Path)
        'yes'
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        'no'
    } catch {
        'unknown'
    }
}

# Compare each profile's own record with the disk. Only inspect names in $Records and $Found because runs share /tmp.
function Write-CleanupReport([string]$Directory, [string]$Records, [string[]]$Found) {
    $recorded = if ([IO.Directory]::Exists($Records)) { [IO.Directory]::GetFiles($Records) | ForEach-Object { [IO.Path]::GetFileName($_) } }
    $profiles = @(@($recorded) + @($Found) | Where-Object { $_ -cmatch '^grace-tests-user-[0-9a-f]{32}\z' } | Sort-Object -Unique)
    if ($profiles.Count -eq 0) {
        if ($githubActions) { Write-Host "Test profile evidence: run=$cleanupId profilesFound=False" }
        else { Write-Host 'Test user directory cleanup: no user directory was recorded, so none was checked.' }
        return
    }

    $number = 0
    foreach ($name in $profiles) {
        $number++
        $lines = @()
        if ($recorded -ccontains $name) { $lines = [IO.File]::ReadAllLines([IO.Path]::Combine($Records, $name)) }
        $presence = Get-Presence ([IO.Path]::Combine($Directory, $name))
        if ($githubActions) {
            Write-Host (& $evidenceScript $cleanupId $number $lines $presence)
            continue
        }

        $line = if ($lines.Count) { $lines[-1] }
        $state, $detail = "$line" -split ' ', 2
        $said = switch -CaseSensitive ($state) {
            'selected' { 'the test process did not say that it created it' }
            'created' { 'the test process created it and stopped before cleanup' }
            'removed' { 'the test process said that it removed it' }
            'kept' { "the test process kept it ($detail)" }
            'failed' { "the test process could not remove all of it ($detail)" }
            default { 'it has no readable record' }
        }
        $outcome = switch ($presence) {
            'yes' { 'kept' }
            'no' { $state -ceq 'removed' ? 'removed' : 'missing' }
            default { 'unknown' }
        }
        $disk = @{ kept = 'It is still on disk.'; unknown = 'This script could not check the disk.' }[$outcome] ?? 'It is not on disk.'
        Write-Host "Test user directory cleanup: $outcome $name, because $said. $disk"
    }
}

# This comes first because reading the arguments can look up short names in this script's path on disk.
if ($IsWindows) {
    $results = & (Join-Path $PSScriptRoot 'test-directory.ps1') -Path ([IO.Path]::Combine((Split-Path $PSScriptRoot), 'TestResults'))
}

# A script that calls this one has a name. A prompt or pwsh itself doesn't.
$arguments = @(Get-WrittenArguments $args (-not $MyInvocation.ScriptName))

if ($IsWindows) {
    # The name is short because some tests create long paths. New-Item fails if the directory already exists.
    $directory = [IO.Path]::Combine($results, [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $directory | Out-Null
} else {
    $directory = & (Join-Path $PSScriptRoot 'test-directory.ps1') -Path '/tmp'
    # test-directory.ps1 has refused a link by now, so this looks at /tmp itself. It allows a path where nothing exists yet.
    if (-not [IO.Directory]::Exists($directory)) { throw "Refusing to run Grace tests: '$directory' isn't a directory." }
}

# UserDirectoryIsolation.targets creates this directory when it selects the first user directory.
$cleanupId = [guid]::NewGuid().ToString('N')
$records = [IO.Path]::Combine($directory, "grace-tests-cleanup-$cleanupId")
$githubActions = $env:GITHUB_ACTIONS -eq 'true'
$interruption = "Test run interrupted. Cleanup was skipped. Check for records in '$records'."
if ($githubActions) {
    # The output pipeline can already be stopped when the finally block runs.
    $evidenceScript = Join-Path $PSScriptRoot 'test-profile-evidence.ps1'
    $interruption = "Test run interrupted. Cleanup was skipped. Run $cleanupId."
    try { $interruption = & $evidenceScript $cleanupId -Interrupted }
    catch { Write-Warning 'Could not prepare test profile evidence.' }
}

$settings = @{
    TMP = $directory
    TEMP = $directory
    TMPDIR = $directory
    # UserDirectoryIsolation.targets reads this one.
    GRACE_TEST_TEMPORARY_DIRECTORY = $directory
    # UserDirectoryIsolation.targets and ProfileCleanup.fs read this one.
    GRACE_TEST_CLEANUP_ID = $cleanupId
    # An MSBuild process left by an earlier command would still have that command's temporary directory.
    MSBUILDDISABLENODEREUSE = '1'
    DOTNET_CLI_USE_MSBUILD_SERVER = 'false'
}

# A compiler server started in the Windows job could accept other builds before the job closes.
if ($IsWindows) { $settings.UseSharedCompilation = 'false' }

$previous = @{}
foreach ($name in $settings.Keys) { $previous[$name] = [Environment]::GetEnvironmentVariable($name) }
$running = $false
try {
    foreach ($name in $settings.Keys) { [Environment]::SetEnvironmentVariable($name, $settings[$name]) }
    $running = $true
    if ($IsWindows) {
        # Only this invocation owns the unnamed job. Closing its last handle stops even separate-console descendants.
        if (-not ('GraceTestJob' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

/// <summary>Contains one Windows test invocation before it can start dotnet.</summary>
public static class GraceTestJob {
    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION with its embedded basic limits and IO counters.
    [StructLayout(LayoutKind.Sequential)]
    private struct Limits {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WrittenBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    /// <summary>Fail before starting dotnet if kill-on-close is unavailable.</summary>
    public static SafeFileHandle Create() {
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        var limits = new Limits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>())) {
            var error = new Win32Exception();
            job.Dispose();
            throw error;
        }
        return job;
    }

    // Win32 STARTUPINFO and PROCESS_INFORMATION for a console child using inherited standard handles.
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Child {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string path, System.Text.StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory, ref Startup startup, out Child child);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool member);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int code);

    /// <summary>Quote one Windows argument, doubling backslashes before quotes and the closing quote.</summary>
    private static string Quote(string value) {
        return "\"" + System.Text.RegularExpressions.Regex.Replace(value, @"(\\*)(""|\z)",
            m => m.Groups[1].Value + m.Groups[1].Value + (m.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
    }

    /// <summary>Run no application code until Windows confirms membership in this invocation's job.</summary>
    public static SafeProcessHandle Start(SafeFileHandle job, string path, string directory, string[] arguments) {
        var command = new System.Text.StringBuilder(Quote(path) + " test");
        foreach (var argument in arguments) command.Append(' ').Append(Quote(argument));
        var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
        if (!CreateProcessW(path, command, IntPtr.Zero, IntPtr.Zero, true, 4 /* CREATE_SUSPENDED */, IntPtr.Zero, directory, ref startup, out var child))
            throw new Win32Exception();
        using var thread = new SafeFileHandle(child.Thread, true);
        var process = new SafeProcessHandle(child.Process, true);
        try {
            if (!AssignProcessToJobObject(job, process) || !IsProcessInJob(process, job, out var member))
                throw new Win32Exception();
            if (!member) throw new InvalidOperationException("Test process outside its job.");
            if (ResumeThread(thread) == uint.MaxValue) throw new Win32Exception();
            return process;
        } catch {
            using (process) {
                if (!TerminateProcess(process, 1) && WaitForSingleObject(process, 0) != 0)
                    throw new Win32Exception();
                if (WaitForSingleObject(process, 10000) != 0)
                    throw new InvalidOperationException("Could not confirm suspended test process exit.");
            }
            throw;
        }
    }

    /// <summary>Return to PowerShell between waits so Ctrl+C can unwind the launcher.</summary>
    public static int? Poll(SafeProcessHandle process) {
        uint result = WaitForSingleObject(process, 100);
        if (result == 258) return null;
        if (result != 0 || !GetExitCodeProcess(process, out int code)) throw new Win32Exception();
        return code;
    }
}
'@
        }
        $exe = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        $job = [GraceTestJob]::Create()
        $testProcess = $null
        try {
            $testProcess = [GraceTestJob]::Start($job, $exe, $PWD.ProviderPath, $arguments)
            do {
                $exitCode = [GraceTestJob]::Poll($testProcess)
                if ($null -eq $exitCode) { Start-Sleep -Milliseconds 10 }
            } while ($null -eq $exitCode)
            # Windows can report STATUS_CONTROL_C_EXIT before PowerShell stops the pipeline.
            if ($exitCode -eq -1073741510) { exit 130 }
        } finally {
            $job.Dispose()
            if ($testProcess) { $testProcess.Dispose() }
        }
    } else {
        & dotnet test @arguments
        $exitCode = $LASTEXITCODE
    }
    $running = $false
} catch {
    # A launch error reaches catch. Ctrl+C skips it and goes straight to finally.
    $running = $false
    throw
} finally {
    # Remove a variable that was absent: PowerShell passes $null to a .NET string as "", which would set it empty.
    foreach ($name in $previous.Keys) {
        if ($null -eq $previous[$name]) {
            Remove-Item -LiteralPath "Env:$name" -ErrorAction Ignore
        } else {
            [Environment]::SetEnvironmentVariable($name, $previous[$name])
        }
    }
    if ($running) {
        & "$PSScriptRoot/report-test-interruption.ps1" $interruption
    }
}

# This comes before anything is removed. A problem here must not hide the tests' exit code.
try {
    $found = if ($IsWindows) { [IO.Directory]::GetFileSystemEntries($directory, 'grace-tests-user-*') | ForEach-Object { [IO.Path]::GetFileName($_) } }
    Write-CleanupReport $directory $records $found
} catch {
    if ($githubActions) { Write-Warning "Could not report test profile cleanup for run $cleanupId." }
    else { Write-Warning "Could not report the cleanup of this run's user directories: $($_.Exception.Message)" }
}

if ($IsWindows) {
    # .NET reads the directory's path literally, even with a [ in it. It also fails when it can't list the directory, which
    # Get-ChildItem -Filter doesn't.
    $keep = $true
    try {
        $keep = [IO.Directory]::GetFileSystemEntries($directory, 'grace-tests-user-*').Count -gt 0
    } catch {
        if ($githubActions) { Write-Warning "Could not check for a kept profile for run $cleanupId." }
        else { Write-Warning "Could not look for a kept user directory: $($_.Exception.Message)" }
    }

    if ($keep) {
        if ($githubActions) { Write-Host "Test temporary directory: run=$cleanupId kept=True" }
        else { Write-Host "Kept this test run's temporary directory: $directory" }
    } else {
        try {
            Remove-Item -LiteralPath $directory -Recurse -Force
            $presence = Get-Presence $directory
            if ($githubActions) { Write-Host "Test temporary directory: run=$cleanupId absent=$($presence -eq 'no')" }
            else { Write-Host "Removed this test run's temporary directory: $directory (on disk now: $presence)" }
        } catch {
            if ($githubActions) { Write-Warning "Could not remove temporary directory for run $cleanupId." }
            else { Write-Warning "Could not remove this test run's temporary directory, ${directory}: $($_.Exception.Message)" }
        }
    }
} elseif ([IO.Directory]::Exists($records)) {
    # The directory is /tmp itself, so only this run's records go.
    try {
        Remove-Item -LiteralPath $records -Recurse -Force
    } catch {
        if ($githubActions) { Write-Warning "Could not remove cleanup records for run $cleanupId." }
        else { Write-Warning "Could not remove this test run's cleanup records, ${records}: $($_.Exception.Message)" }
    }
}

exit $exitCode
