#Requires -Version 7.4
<#
.SYNOPSIS
Deletes finished Grace Windows hosted-test result trees after 24 hours of inactivity.
.DESCRIPTION
Use -WhatIf to preview. Never removes worktrees, developer stacks, shared logs or containers.
#>
[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Run locally on the Windows test machine.' }
$cutoff = [DateTime]::UtcNow.AddHours(-24)
$scope = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("windows/$env:COMPUTERNAME"))).Substring(0,8).ToLowerInvariant()
$aspire = Join-Path $env:USERPROFILE '.grace/aspire'
$results = Join-Path $env:TEMP 'grace-windows-hosted/results'
$deleted = 0
$deferred = 0
$bytes = 0L
$failures = 0
$containers = $null
$pendingRuns = [Collections.Generic.List[string]]::new()

# Reject redirected ancestors and paths outside the selected, local result root.
function Test-DirectGracePath([string]$Path) {
    $directory = [IO.DirectoryInfo]::new($Path)
    while ($null -ne $directory) {
        if (!$directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
        $directory = $directory.Parent
    }
    return $true
}

# Inspect every descendant, including hidden files. A single new, linked or busy item keeps the whole run.
function Get-GraceExpiredSize([IO.FileSystemInfo]$Entry) {
    $size = 0L
    $queue = [Collections.Generic.Stack[IO.FileSystemInfo]]::new()
    $queue.Push($Entry)
    while ($queue.Count) {
        $item = $queue.Pop()
        $item.Refresh()
        if (!$item.Exists -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LastWriteTimeUtc -ge $cutoff) { return -1 }
        if ($item -is [IO.DirectoryInfo]) {
            foreach ($child in $item.EnumerateFileSystemInfos()) { $queue.Push($child) }
        } else {
            try { $handle = $item.Open('Open','Read','None') } catch [IO.IOException] { return -1 }
            try {
                $size += $handle.Length
                # A forced exit can leave this file as the only record of which resources still need a stop.
                if ($item.Name -eq 'debuglocal-isolated.json') {
                    $reader = [IO.StreamReader]::new($handle)
                    try {
                        $state = $reader.ReadToEnd() | ConvertFrom-Json -ErrorAction Stop
                        if (!$state.StoppedAtUtc) { return -1 }
                    } finally { $reader.Dispose() }
                }
            } finally { $handle.Dispose() }
        }
    }
    return $size
}

# Group logs and state so fresh activity in either directory protects both.
$groups = @{}
foreach ($base in (Join-Path $aspire 'test-runs'),(Join-Path $aspire 'logs/test-runs'),$results) {
    if (!(Test-Path -LiteralPath $base)) { continue }
    if (!(Test-DirectGracePath $base)) { throw 'Refusing a redirected results root.' }
    foreach ($entry in Get-ChildItem -LiteralPath $base -Force) {
        if ($base -eq $results) {
            if ($entry.PSIsContainer) {
                if ($entry.Name -cnotmatch '^\d{8}-\d{6}-[a-f0-9]{32}$') { continue }
            } elseif ($entry.Name -cnotmatch '^[a-f0-9]{12}-\d{8}-\d{6}\.trx$') { continue }
        } else {
            if (!$entry.PSIsContainer -or $entry.Name -cnotmatch "^([1-9]\d{0,9})-$scope-([a-f0-9]{8})-[a-f0-9]{12}$") { continue }
            if ([DateTimeOffset]::FromUnixTimeSeconds([Convert]::ToInt64($Matches[2],16)).UtcDateTime -ge $cutoff) { continue }
            try { $process = [Diagnostics.Process]::GetProcessById([int]$Matches[1]); $process.Dispose(); continue }
            catch [ArgumentException] { } # No such local process.
            catch { $deferred++; continue }
        }
        if (!$groups.ContainsKey($entry.Name)) { $groups[$entry.Name] = @() }
        $groups[$entry.Name] += $entry
    }
}

foreach ($name in $groups.Keys) {
    try {
        $total = 0L
        foreach ($entry in $groups[$name]) {
            $size = Get-GraceExpiredSize $entry
            if ($size -lt 0) { $total = -1; break }
            $total += $size
        }
        if ($total -lt 0) {
            if ($name -match "^\d+-$scope-" -and (Test-Path -LiteralPath (Join-Path $aspire "test-runs/$name/debuglocal-isolated.json"))) {
                $pendingRuns.Add($name)
            }
            $deferred++
            continue
        }
        # Never erase an emulator's backing directory after a forced exit. Report the exact run for recovery.
        if ($name -match "^\d+-$scope-" -and (Test-Path -LiteralPath (Join-Path $aspire "test-runs/$name"))) {
            if ($null -eq $containers) {
                $inventory = @(docker ps -a --format '{{.Names}}' 2>$null)
                if ($LASTEXITCODE -ne 0) { throw 'Cannot verify emulator ownership.' }
                $containers = $inventory
            }
            if ($containers -cmatch "^(azurite|cosmosdb-emulator|redis|operations-sql)-$name$") {
                $pendingRuns.Add($name)
                $deferred++
                continue
            }
        }
        foreach ($entry in $groups[$name]) {
            $root = if ($entry.PSIsContainer) { $entry.Parent.FullName } else { $entry.DirectoryName }
            $absolute = [IO.Path]::GetFullPath((Join-Path $root $name))
            if ($absolute -cne $entry.FullName -or !(Test-DirectGracePath $root) -or (Get-GraceExpiredSize $entry) -lt 0) {
                throw 'Result path changed during cleanup.'
            }
            if ($PSCmdlet.ShouldProcess($absolute,'Permanently delete expired Grace test results')) {
                Remove-Item -LiteralPath $absolute -Force -Recurse -ErrorAction Stop
                $deleted++
            }
        }
        if (!$WhatIfPreference) { $bytes += $total }
    } catch {
        Write-Verbose $_.Exception.Message
        $failures++
        Write-Warning "Could not expire Grace result $name. Check ownership and open files."
    }
}
[pscustomobject]@{ Machine=$env:COMPUTERNAME; CheckedUtc=[DateTime]::UtcNow; Deleted=$deleted; Bytes=$bytes; Retained=$deferred; PendingRuns=$pendingRuns.ToArray(); Errors=$failures }
if ($failures) { throw 'Some expired results could not be removed.' }
