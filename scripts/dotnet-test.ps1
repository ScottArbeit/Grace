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

On Windows the directory is removed when dotnet returns, unless a test run kept its user directory there or this script can't tell.

When dotnet returns, this script also prints one "Test user directory cleanup" line for each of those user directories: removed,
kept, missing or unknown, and why. It compares what the test process recorded with what is on disk. The lines never change the
exit code. If Ctrl+C interrupts the launcher during dotnet test, it reports where to look for records, skips cleanup
and requests exit code 130 for pwsh -File. A forced process kill can leave records without a message.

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

# Prints what happened to each user directory of this run. $Records has one file for each, named after its profile. The last line
# of the file is the last thing that MSBuild or the test process said about it. Only the names in $Records and $Found are looked at,
# because other runs use the same /tmp.
function Write-CleanupReport([string]$Directory, [string]$Records, [string[]]$Found) {
    $recorded = if ([IO.Directory]::Exists($Records)) { [IO.Directory]::GetFiles($Records) | ForEach-Object { [IO.Path]::GetFileName($_) } }
    $profiles = @(@($recorded) + @($Found) | Where-Object { $_ -cmatch '^grace-tests-user-[0-9a-f]{32}\z' } | Sort-Object -Unique)
    if ($profiles.Count -eq 0) {
        Write-Host 'Test user directory cleanup: no user directory was recorded, so none was checked.'
    }

    foreach ($name in $profiles) {
        $line = if ($recorded -ccontains $name) { [IO.File]::ReadAllLines([IO.Path]::Combine($Records, $name)) | Select-Object -Last 1 }
        $state, $detail = "$line" -split ' ', 2
        $said = switch -CaseSensitive ($state) {
            'selected' { 'the test process did not say that it created it' }
            'created' { 'the test process created it and stopped before cleanup' }
            'removed' { 'the test process said that it removed it' }
            'kept' { "the test process kept it ($detail)" }
            'failed' { "the test process could not remove all of it ($detail)" }
            default { 'it has no readable record' }
        }
        $outcome = switch (Get-Presence ([IO.Path]::Combine($Directory, $name))) {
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

$previous = @{}
foreach ($name in $settings.Keys) { $previous[$name] = [Environment]::GetEnvironmentVariable($name) }
$running = $false
try {
    foreach ($name in $settings.Keys) { [Environment]::SetEnvironmentVariable($name, $settings[$name]) }
    $running = $true
    & dotnet test @arguments
    $exitCode = $LASTEXITCODE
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
        & "$PSScriptRoot/report-test-interruption.ps1" "Test run interrupted. Cleanup was skipped. Check for records in '$records'."
    }
}

# This comes before anything is removed. A problem here must not hide the tests' exit code.
try {
    $found = if ($IsWindows) { [IO.Directory]::GetFileSystemEntries($directory, 'grace-tests-user-*') | ForEach-Object { [IO.Path]::GetFileName($_) } }
    Write-CleanupReport $directory $records $found
} catch {
    Write-Warning "Could not report the cleanup of this run's user directories: $($_.Exception.Message)"
}

if ($IsWindows) {
    # .NET reads the directory's path literally, even with a [ in it. It also fails when it can't list the directory, which
    # Get-ChildItem -Filter doesn't.
    $keep = $true
    try {
        $keep = [IO.Directory]::GetFileSystemEntries($directory, 'grace-tests-user-*').Count -gt 0
    } catch {
        Write-Warning "Could not look for a kept user directory: $($_.Exception.Message)"
    }

    if ($keep) {
        Write-Host "Kept this test run's temporary directory: $directory"
    } else {
        try {
            Remove-Item -LiteralPath $directory -Recurse -Force
            Write-Host "Removed this test run's temporary directory: $directory (on disk now: $(Get-Presence $directory))"
        } catch {
            Write-Warning "Could not remove this test run's temporary directory, ${directory}: $($_.Exception.Message)"
        }
    }
} elseif ([IO.Directory]::Exists($records)) {
    # The directory is /tmp itself, so only this run's records go.
    try {
        Remove-Item -LiteralPath $records -Recurse -Force
    } catch {
        Write-Warning "Could not remove this test run's cleanup records, ${records}: $($_.Exception.Message)"
    }
}

exit $exitCode
