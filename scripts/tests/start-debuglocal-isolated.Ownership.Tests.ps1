[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Checks that the isolated launcher's ownership decisions fail closed, calling the module's own functions with process
# tables, listener ids, launcher state, and address files written here. Nothing here lists, queries, or stops a real
# process or port: Stop gets fake process-table, stop, container, and wait steps. Each fail-closed case reports GREEN
# when the code refuses (or throws, which ends the launch) and RED when it accepts. Ownership comes only from the
# launcher's record and the ancestry below it: neither the run's marker nor the address file proves anything.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Force
$script:results = [Collections.Generic.List[object]]::new()

function Assert-FailsClosed([string] $Case, [scriptblock] $Accepted) {
  $outcome = try { if (& $Accepted) { 'accepted' } else { 'refused' } } catch { "threw: $($_.Exception.Message.Split([Environment]::NewLine)[0])" }
  $green = $outcome -ne 'accepted'
  $script:results.Add([pscustomobject]@{ Case = $Case; Green = $green; Outcome = $outcome })
  Write-Output "$(if ($green) { 'GREEN' } else { 'RED' }): $Case ($outcome)"
}

# The normal path the fail-closed cases must not break: GREEN when it holds.
function Assert-Holds([string] $Case, [scriptblock] $Holds) {
  $outcome = try { if (& $Holds) { 'holds' } else { 'does not hold' } } catch { "threw: $($_.Exception.Message.Split([Environment]::NewLine)[0])" }
  $green = $outcome -eq 'holds'
  $script:results.Add([pscustomobject]@{ Case = $Case; Green = $green; Outcome = $outcome })
  Write-Output "$(if ($green) { 'GREEN' } else { 'RED' }): $Case ($outcome)"
}

$runId = 'wt-0000000000aa'
$marker = "--grace-isolated-run-id=$runId"
$t0 = [datetime]::new(2026, 12, 9, 12, 0, 0, [DateTimeKind]::Utc)
$launchedAt = $t0.AddMinutes(1)
$address = 'http://127.0.0.1:50080'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "grace-1258-ownership-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $scratch -Force | Out-Null

function New-Process([int] $Id, [int] $Parent, $Minute, [string] $Name, [string] $CommandLine = '') {
  $created = if ($Minute -is [datetime]) { $Minute } elseif ($null -eq $Minute) { $null } else { $t0.AddMinutes($Minute) }
  [pscustomobject]@{ ProcessId = $Id; ParentProcessId = $Parent; CreationDate = $created; Name = $Name; CommandLine = $CommandLine }
}

# The launcher's state records the AppHost it started, by id and creation time, without the marker on the record.
$state = [pscustomobject]@{
  RunId           = $runId
  ServiceBusTopic = $null
  Processes       = @([pscustomobject]@{ ProcessId = 102; CreatedTicks = $t0.AddMinutes(1).Ticks; Name = 'Grace.Aspire.AppHost.exe' })
}

function Test-Owned($Table, [int[]] $Listeners, [datetime] $WrittenAt = $t0.AddMinutes(5)) {
  (Test-IsolatedEndpointOwned -RunId $runId -State $state -Address $address -AddressWrittenAtUtc $WrittenAt -LaunchedAtUtc $launchedAt `
      -ProcessTable $Table -ListenerProcessIds $Listeners).Owned
}

# What the launcher writes after a stop (start-debuglocal.ps1's stop step): the remaining owned processes, and the
# unresolved ones kept apart from them.
function Update-FakeLauncherState($Before, $Result) {
  [pscustomobject]@{ RunId = $Before.RunId; ServiceBusTopic = $null; Processes = @($Result.RemainingProcesses); UnresolvedProcesses = @($Result.UnresolvedProcesses) }
}

# The launcher state and process table each case leaves, for the launch-state sweep at the end (section 9).
$script:launchSnapshots = [Collections.Generic.List[object]]::new()
function Save-LaunchSnapshot([string] $Label, $State, $Table) {
  $script:launchSnapshots.Add([pscustomobject]@{ Label = $Label; State = $State; Table = @($Table) })
}
# A recorded AppHost without its marker on the command line, so only the launcher's record and ancestry can own things.
$appHost = New-Process 102 1 1 'Grace.Aspire.AppHost.exe' 'Grace.Aspire.AppHost.exe'
$dcp = New-Process 103 102 2 'dcp.exe' 'dcp.exe start-apiserver'
$server = New-Process 104 103 3 'Grace.Server.exe' 'Grace.Server.exe'

# The baseline the fail-closed cases depart from: an intact chain is owned.
$baselineOwned = Test-Owned @($appHost, $dcp, $server) @(104)
Write-Output "baseline: an intact recorded chain is $(if ($baselineOwned) { 'owned' } else { 'NOT owned' })"
if (-not $baselineOwned) { throw 'The baseline intact chain should be owned; the cases below would prove nothing.' }

# ----- 0. The normal path: a recorded tree whose processes carry no marker is owned, and Stop selects exactly it -----

Assert-Holds '0a: an unmarked recorded tree''s single listener is owned' { Test-Owned @($appHost, $dcp, $server) @(104) }
Assert-Holds '0b: Stop stops the unmarked recorded tree and nothing beside it' {
  $stopped = [Collections.Generic.List[int]]::new()
  $table = @($appHost, $dcp, $server, (New-Process 400 1 0 'LM Studio.exe' 'LM Studio.exe'))
  $null = Stop-IsolatedDebugLocal -RunId $runId -State $state -GetProcessTable { $table }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  ((@($stopped) | Sort-Object -Unique) -join ',') -eq '102,103,104'
}

# ----- 1. A reused process id: the creation time doesn't match the recorded root or the ancestor -----

Assert-FailsClosed '1a: the recorded AppHost id now names a newer process' {
  $reusedRoot = New-Process 102 1 9 'notepad.exe' 'notepad.exe'
  Test-Owned @($reusedRoot, $dcp, $server) @(104)
}
Assert-FailsClosed '1b: an ancestor''s id now names a newer process' {
  $reusedDcp = New-Process 103 102 5 'notepad.exe' 'notepad.exe'
  Test-Owned @($appHost, $reusedDcp, $server) @(104)
}

# ----- 2. A child created before its parent -----

Assert-FailsClosed '2: a child created before its parent' {
  $early = New-Process 104 103 $t0.AddMinutes(2).AddSeconds(-30) 'Grace.Server.exe' 'Grace.Server.exe'
  Test-Owned @($appHost, $dcp, $early) @(104)
}

# ----- 3. A broken chain: the parent is missing or has exited -----

Assert-FailsClosed '3: the listener''s parent has exited' { Test-Owned @($appHost, $server) @(104) }

# ----- 4. A listener outside the owned tree -----

$foreign = New-Process 400 1 0 'LM Studio.exe' 'LM Studio.exe'
Assert-FailsClosed '4a: only a foreign process listens' { Test-Owned @($appHost, $dcp, $server, $foreign) @(400) }
Assert-FailsClosed '4b: a foreign process listens beside the owned server' { Test-Owned @($appHost, $dcp, $server, $foreign) @(104, 400) }

# ----- 5. The address file: written before the launch, missing, or unreadable -----

Assert-FailsClosed '5a: the address file was written before the launch' { Test-Owned @($appHost, $dcp, $server) @(104) $t0 }
Assert-FailsClosed '5b: the address file is missing' { $null -ne (Read-IsolatedServerAddress -AddressFile (Join-Path $scratch 'missing.address')) }
Assert-FailsClosed '5c: the address file can''t be read' {
  $locked = Join-Path $scratch 'locked.address'
  Set-Content -LiteralPath $locked -Value $address
  $handle = [IO.File]::Open($locked, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
  try { $null -ne (Read-IsolatedServerAddress -AddressFile $locked) } finally { $handle.Dispose() }
}

# ----- 6. Self-assertion: the run marker, or an address file naming a process id, outside the owned tree -----

$markedStranger = New-Process 500 1 0 'Grace.Server.exe' "Grace.Server.exe $marker"
Assert-FailsClosed '6a: a process outside the tree carrying the run marker listens' { Test-Owned @($appHost, $markedStranger) @(500) }
Assert-FailsClosed '6b: Stop must not stop a process outside the tree that only carries the run marker' {
  $stopped = [Collections.Generic.List[int]]::new()
  $table = @($appHost, $markedStranger)
  $null = Stop-IsolatedDebugLocal -RunId $runId -State $state -GetProcessTable { $table }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  $stopped.Contains(500)
}
Assert-FailsClosed '6c: an address file that names a foreign listener''s process id' {
  $claiming = Join-Path $scratch 'claiming.address'
  Set-Content -LiteralPath $claiming -Value @('pid=400', $address)
  $read = Read-IsolatedServerAddress -AddressFile $claiming
  $read -eq $address -and (Test-Owned @($appHost, $dcp, $server, $foreign) @(400))
}

# ----- 7. Ambiguity: two candidates, or a process table that can't be read -----

Assert-FailsClosed '7a: two owned processes listen on the address' {
  $secondServer = New-Process 105 103 4 'Grace.Server.exe' 'Grace.Server.exe'
  Test-Owned @($appHost, $dcp, $server, $secondServer) @(104, 105)
}
Assert-FailsClosed '7b: the process table couldn''t be read' { Test-Owned $null @(104) }
Assert-FailsClosed '7c: a process in the tree has an unreadable creation time' {
  $unreadable = New-Process 104 103 $null 'Grace.Server.exe' 'Grace.Server.exe'
  Test-Owned @($appHost, $dcp, $unreadable) @(104)
}
Assert-FailsClosed '7d: no listener was found' { Test-Owned @($appHost, $dcp, $server) @() }

# ----- 8. An unresolved launch: a process carries the run marker, but no launcher state records it -----

# The launcher died after starting the AppHost and before recording it: the state names no process.
$unrecordedState = [pscustomobject]@{ RunId = $runId; ServiceBusTopic = $null; Processes = @() }
$unrecordedAppHost = New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
$unrecordedTable = @($unrecordedAppHost, (New-Process 103 102 2 'dcp.exe' 'dcp.exe start-apiserver'), $foreign)

Assert-FailsClosed '8a: an unrecorded marked process is owned' {
  Save-LaunchSnapshot '8a' $unrecordedState $unrecordedTable
  @(Select-IsolatedOwnedProcesses -RunId $runId -State $unrecordedState -ProcessTable $unrecordedTable).Count -gt 0
}
Assert-Holds '8b: an unrecorded marked process is classified as an unresolved launch, and nothing else is' {
  $unresolved = @(Select-IsolatedUnresolvedProcesses -RunId $runId -ProcessTable $unrecordedTable)
  (@($unresolved | ForEach-Object ProcessId) -join ',') -eq '102'
}
Assert-Holds '8c: a recorded marked process is owned, not unresolved' {
  $markedAppHost = New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  $table = @($markedAppHost, $dcp, $server)
  Save-LaunchSnapshot '8c' $state $table
  $owned = @(Select-IsolatedOwnedProcesses -RunId $runId -State $state -ProcessTable $table | ForEach-Object { [int] $_.ProcessId })
  @(Select-IsolatedUnresolvedProcesses -RunId $runId -ProcessTable $table -OwnedProcessIds $owned).Count -eq 0
}
Assert-Holds '8d: preflight refuses a launch beside an unrecorded marked process, naming it' {
  $unresolved = @(Select-IsolatedUnresolvedProcesses -RunId $runId -ProcessTable $unrecordedTable)
  $blocker = Get-IsolatedUnresolvedBlocker -RunId $runId -UnresolvedProcesses $unresolved
  $null -ne $blocker -and $blocker.StartsWith("An unresolved launch of this worktree's isolated stack $runId is running: process(es) 102 (Grace.Aspire.AppHost.exe) may still be this stack's", [StringComparison]::Ordinal)
}
Assert-Holds '8e: Stop reports an unrecorded marked process, leaves it running, and doesn''t claim a clean teardown' {
  $stopped = [Collections.Generic.List[int]]::new()
  $table = $unrecordedTable
  $result = Stop-IsolatedDebugLocal -RunId $runId -State $unrecordedState -GetProcessTable { $table }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  Save-LaunchSnapshot '8e' (Update-FakeLauncherState $unrecordedState $result) $table
  $reported = @($result.Actions | Where-Object { $_ -like 'left process 102 (Grace.Aspire.AppHost.exe) running*' }).Count -eq 1
  $stopped.Count -eq 0 -and -not $result.Complete -and $reported -and
  (@($result.UnresolvedProcesses | ForEach-Object ProcessId) -join ',') -eq '102' -and @($result.RemainingProcesses).Count -eq 0
}

# Runs Stop over a fixed fake process table and returns its result with the ids it tried to stop.
function Invoke-FakeStop($StopState, $Table) {
  $stopped = [Collections.Generic.List[int]]::new()
  $result = Stop-IsolatedDebugLocal -RunId $runId -State $StopState -GetProcessTable { $Table }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  [pscustomobject]@{ Result = $result; Stopped = @($stopped) }
}

Assert-Holds '8f: once Stop ends the recorded AppHost, a newer marked process reusing its id is reported, not stopped, and Stop isn''t complete' {
  # Stop's first look finds the recorded AppHost; every later look finds a newer process holding its id.
  $reused = New-Process 102 1 9 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  $looks = [Collections.Generic.List[int]]::new()
  $stoppedCreations = [Collections.Generic.List[object]]::new()
  $result = Stop-IsolatedDebugLocal -RunId $runId -State $state `
    -GetProcessTable { $looks.Add(1); if ($looks.Count -eq 1) { @($appHost, $foreign) } else { @($reused, $foreign) } }.GetNewClosure() `
    -StopProcess { param($Process) $stoppedCreations.Add($Process.CreationDate); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  Save-LaunchSnapshot '8f' (Update-FakeLauncherState $state $result) @($reused, $foreign)
  $onlyOriginalStopped = @($stoppedCreations | Where-Object { $_ -ne $appHost.CreationDate }).Count -eq 0
  $onlyOriginalStopped -and -not $result.Complete -and (@($result.UnresolvedProcesses | ForEach-Object ProcessId) -join ',') -eq '102' -and
  @($result.Actions | Where-Object { $_ -like 'left process 102 (Grace.Aspire.AppHost.exe) running*' }).Count -eq 1
}
Assert-Holds '8g: an unrecorded marked process with an unreadable creation time is still reported by id and name' {
  $timeless = New-Process 102 1 $null 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  $run = Invoke-FakeStop $unrecordedState @($timeless, $foreign)
  Save-LaunchSnapshot '8g' (Update-FakeLauncherState $unrecordedState $run.Result) @($timeless, $foreign)
  $record = @($run.Result.UnresolvedProcesses)
  $run.Stopped.Count -eq 0 -and -not $run.Result.Complete -and $record.Count -eq 1 -and $record[0].ProcessId -eq 102 -and $record[0].Name -eq 'Grace.Aspire.AppHost.exe'
}
Assert-Holds '8h: a marked process reusing the recorded AppHost''s id with an unreadable creation time is reported with unknown status, not stopped' {
  # Stop's looks find the recorded AppHost until Stop ends it; every later look finds a replacement with its id and no
  # creation time.
  $replacement = New-Process 102 1 $null 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  $stoppedCreations = [Collections.Generic.List[object]]::new()
  $result = Stop-IsolatedDebugLocal -RunId $runId -State $state `
    -GetProcessTable { if ($stoppedCreations.Count -eq 0) { @($appHost, $foreign) } else { @($replacement, $foreign) } }.GetNewClosure() `
    -StopProcess { param($Process) $stoppedCreations.Add($Process.CreationDate); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  Save-LaunchSnapshot '8h' (Update-FakeLauncherState $state $result) @($replacement, $foreign)
  $onlyOriginalStopped = $stoppedCreations.Count -ge 1 -and @($stoppedCreations | Where-Object { $_ -ne $appHost.CreationDate }).Count -eq 0
  $record = @($result.UnresolvedProcesses)
  $onlyOriginalStopped -and -not $result.Complete -and $record.Count -eq 1 -and $record[0].ProcessId -eq 102 -and $record[0].Name -eq 'Grace.Aspire.AppHost.exe' -and
  @($result.Actions | Where-Object { $_ -like 'left process 102 (Grace.Aspire.AppHost.exe) with unknown status*' }).Count -eq 1
}
Assert-Holds '8i: an unmarked descendant Stop found, whose creation time later can''t be read, is reported with unknown status, not stopped, and Stop isn''t complete' {
  # Stop's first look reads the whole recorded tree; later looks read the server's id with no creation time. A process
  # Stop ends leaves the table.
  $timelessServer = New-Process 104 103 $null 'Grace.Server.exe' 'Grace.Server.exe'
  $looks = [Collections.Generic.List[int]]::new()
  $stopped = [Collections.Generic.List[int]]::new()
  $result = Stop-IsolatedDebugLocal -RunId $runId -State $state `
    -GetProcessTable {
      $looks.Add(1)
      $table = if ($looks.Count -eq 1) { @($appHost, $dcp, $server, $foreign) } else { @($appHost, $dcp, $timelessServer, $foreign) }
      @($table | Where-Object { -not $stopped.Contains([int] $_.ProcessId) })
    }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  Save-LaunchSnapshot '8i' (Update-FakeLauncherState $state $result) @($timelessServer, $foreign)
  $record = @($result.UnresolvedProcesses)
  -not $stopped.Contains(104) -and -not $result.Complete -and $record.Count -eq 1 -and $record[0].ProcessId -eq 104 -and $record[0].Name -eq 'Grace.Server.exe' -and
  @($result.Actions | Where-Object { $_ -like 'left process 104 (Grace.Server.exe) with unknown status*' }).Count -eq 1 -and
  @($result.Actions | Where-Object { $_ -like 'process 104 * exited' }).Count -eq 0
}
Assert-Holds '8j: readiness refuses, without throwing, when a recorded process''s creation time can''t be read' {
  $twoRecords = [pscustomobject]@{
    RunId           = $runId
    ServiceBusTopic = $null
    Processes       = @($state.Processes[0], [pscustomobject]@{ ProcessId = 200; CreatedTicks = $t0.AddMinutes(1).Ticks; Name = 'dotnet.exe' })
  }
  $timelessRecorded = New-Process 200 1 $null 'dotnet.exe' 'dotnet.exe'
  Save-LaunchSnapshot '8j' $twoRecords @($appHost, $dcp, $server, $timelessRecorded)
  $readiness = Test-IsolatedEndpointOwned -RunId $runId -State $twoRecords -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable @($appHost, $dcp, $server, $timelessRecorded) -ListenerProcessIds @(104)
  -not $readiness.Owned -and $readiness.Reason -like '*200*creation times couldn''t be read*'
}


Assert-Holds '8k: a retried Stop still reports an unverifiable process it left, isn''t complete, and the next launch refuses' {
  $timelessServer = New-Process 104 103 $null 'Grace.Server.exe' 'Grace.Server.exe'
  $looks = [Collections.Generic.List[int]]::new()
  $stopped = [Collections.Generic.List[int]]::new()
  $first = Stop-IsolatedDebugLocal -RunId $runId -State $state `
    -GetProcessTable {
      $looks.Add(1)
      $table = if ($looks.Count -eq 1) { @($appHost, $dcp, $server, $foreign) } else { @($appHost, $dcp, $timelessServer, $foreign) }
      @($table | Where-Object { -not $stopped.Contains([int] $_.ProcessId) })
    }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  $afterFirst = Update-FakeLauncherState $state $first
  # The retry sees the same table the first stop ended with.
  $second = Invoke-FakeStop $afterFirst @($timelessServer, $foreign)
  $afterSecond = Update-FakeLauncherState $afterFirst $second.Result
  $blocker = Get-IsolatedStartBlocker -RunId $runId -State $afterSecond -ListContainers { , @() }
  $ownedAfter = @(Select-IsolatedOwnedProcesses -RunId $runId -State $afterSecond -ProcessTable @($timelessServer, $foreign))
  Save-LaunchSnapshot '8k' $afterSecond @($timelessServer, $foreign)
  -not $first.Complete -and -not $second.Result.Complete -and $second.Stopped.Count -eq 0 -and
  (@($second.Result.UnresolvedProcesses | ForEach-Object ProcessId) -join ',') -eq '104' -and
  @($second.Result.Actions | Where-Object { $_ -like 'left process 104 (Grace.Server.exe) with unknown status*' }).Count -eq 1 -and
  $null -ne $blocker -and $blocker.Contains('unresolved process(es) 104 (Grace.Server.exe)', [StringComparison]::Ordinal) -and $ownedAfter.Count -eq 0
}
Assert-Holds '8l: a kept unresolved entry clears only once its id is gone or verifiably names another process' {
  $kept = [pscustomobject]@{
    RunId = $runId; ServiceBusTopic = $null; Processes = @()
    UnresolvedProcesses = @([pscustomobject]@{ ProcessId = 104; Name = 'Grace.Server.exe'; CreatedTicks = $t0.AddMinutes(3).Ticks })
  }
  $outcome = @{}
  $tables = @{
    gone      = @($foreign)
    different = @((New-Process 104 1 9 'notepad.exe' 'notepad.exe'), $foreign)
    same      = @($server, $foreign)
    unknown   = @((New-Process 104 103 $null 'Grace.Server.exe' 'Grace.Server.exe'), $foreign)
  }
  foreach ($name in $tables.Keys) {
    $run = Invoke-FakeStop $kept $tables[$name]
    Save-LaunchSnapshot "8l ($name)" (Update-FakeLauncherState $kept $run.Result) $tables[$name]
    $outcome[$name] = [pscustomobject]@{ Complete = $run.Result.Complete; Kept = @($run.Result.UnresolvedProcesses).Count; Stopped = $run.Stopped.Count }
  }
  $outcome.gone.Complete -and $outcome.gone.Kept -eq 0 -and $outcome.different.Complete -and $outcome.different.Kept -eq 0 -and
  -not $outcome.same.Complete -and $outcome.same.Kept -eq 1 -and -not $outcome.unknown.Complete -and $outcome.unknown.Kept -eq 1 -and
  @($outcome.Values | Where-Object { $_.Stopped -gt 0 }).Count -eq 0
}
Assert-Holds '8m: a reused id whose time was unreadable stays unresolved after a state round trip, once its time reads but its command line doesn''t' {
  # The first stop ends the recorded AppHost; later looks find a marked replacement with its id and no creation time.
  $replacement = New-Process 102 1 $null 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  $stopped = [Collections.Generic.List[int]]::new()
  $first = Stop-IsolatedDebugLocal -RunId $runId -State $state `
    -GetProcessTable { if ($stopped.Count -eq 0) { @($appHost, $foreign) } else { @($replacement, $foreign) } }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  # The launcher writes its state to disk and the retry reads it back.
  $statePath = Join-Path $scratch '8m-launcher-state.json'
  Write-IsolatedLauncherState -Path $statePath -State (Update-FakeLauncherState $state $first)
  $readBack = Read-IsolatedLauncherState -Path $statePath
  # On the retry the replacement's creation time reads, but its command line doesn't.
  $readable = New-Process 102 1 9 'Grace.Aspire.AppHost.exe' ''
  $second = Invoke-FakeStop $readBack @($readable, $foreign)
  Write-IsolatedLauncherState -Path $statePath -State (Update-FakeLauncherState $readBack $second.Result)
  $afterSecond = Read-IsolatedLauncherState -Path $statePath
  $blocker = Get-IsolatedStartBlocker -RunId $runId -State $afterSecond -ListContainers { , @() }
  $kept = @($afterSecond.UnresolvedProcesses)
  Save-LaunchSnapshot '8m' $afterSecond @($readable, $foreign)
  (@($stopped) -join ',') -eq '102' -and -not $first.Complete -and $null -eq @($first.UnresolvedProcesses)[0].CreatedTicks -and
  -not $second.Result.Complete -and $second.Stopped.Count -eq 0 -and (@($second.Result.UnresolvedProcesses | ForEach-Object ProcessId) -join ',') -eq '102' -and
  $kept.Count -eq 1 -and $kept[0].ProcessId -eq 102 -and $null -eq $kept[0].CreatedTicks -and
  $null -ne $blocker -and $blocker.Contains('unresolved process(es) 102 (Grace.Aspire.AppHost.exe)', [StringComparison]::Ordinal) -and
  @(Select-IsolatedOwnedProcesses -RunId $runId -State $afterSecond -ProcessTable @($readable, $foreign)).Count -eq 0
}

# Writes a launcher state to disk and reads it back, as a restarted launcher would.
function Invoke-StateRoundTrip($State) {
  $path = Join-Path $scratch "round-trip-$([guid]::NewGuid().ToString('N')).json"
  Write-IsolatedLauncherState -Path $path -State $State
  Read-IsolatedLauncherState -Path $path
}

$noRecords = [pscustomobject]@{ RunId = $runId; ServiceBusTopic = $null; Processes = @(); UnresolvedProcesses = @() }
Assert-Holds '8n: a marked process kept with a readable time, then replaced at its id with no readable time, stays unresolved once the replacement''s time reads without a command line' {
  $first = Invoke-FakeStop $noRecords @((New-Process 300 1 3 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"), $foreign)
  $afterFirst = Invoke-StateRoundTrip (Update-FakeLauncherState $noRecords $first.Result)
  $second = Invoke-FakeStop $afterFirst @((New-Process 300 1 $null 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"), $foreign)
  $afterSecond = Invoke-StateRoundTrip (Update-FakeLauncherState $afterFirst $second.Result)
  $thirdTable = @((New-Process 300 1 9 'Grace.Aspire.AppHost.exe' ''), $foreign)
  $third = Invoke-FakeStop $afterSecond $thirdTable
  $afterThird = Invoke-StateRoundTrip (Update-FakeLauncherState $afterSecond $third.Result)
  Save-LaunchSnapshot '8n' $afterThird $thirdTable
  $blocker = Get-IsolatedStartBlocker -RunId $runId -State $afterThird -ListContainers { , @() }
  @($first.Stopped + $second.Stopped + $third.Stopped).Count -eq 0 -and -not $third.Result.Complete -and
  (@($afterThird.UnresolvedProcesses | ForEach-Object ProcessId) -join ',') -eq '300' -and $null -eq @($afterThird.UnresolvedProcesses)[0].CreatedTicks -and
  $null -ne $blocker -and $blocker.Contains('unresolved process(es) 300 (Grace.Aspire.AppHost.exe)', [StringComparison]::Ordinal)
}

# ----- 8o. One Stop over a kept unresolved entry: kept time x observed time x command line x a state round trip -----

$keptTicks = $t0.AddMinutes(3).Ticks
foreach ($kept in 'known', 'unknown') {
  foreach ($observed in 'readable-equal', 'readable-different', 'unreadable') {
    foreach ($commandLine in 'available', 'unavailable') {
      foreach ($restart in $false, $true) {
        $minute = switch ($observed) { 'readable-equal' { 3 } 'readable-different' { 9 } default { $null } }
        # Only a verifiably different process clears the entry; a marked one is then a new unresolved process.
        $differs = $kept -eq 'known' -and $observed -eq 'readable-different'
        $expectRetained = -not ($differs -and $commandLine -eq 'unavailable')
        $expectTicks = if ($kept -eq 'known' -and $observed -eq 'readable-equal') { $keptTicks } elseif ($differs) { $t0.AddMinutes(9).Ticks } else { $null }
        $label = "8o: kept $kept, observed $observed, command line $commandLine, $(if ($restart) { 'after a restart' } else { 'no restart' }): $(if ($expectRetained) { "retained, time $(if ($null -eq $expectTicks) { 'unknown' } else { 'known' })" } else { 'cleared' })"
        $row = @{ Label = $label; Kept = $kept; Minute = $minute; CommandLine = $commandLine; Restart = $restart; ExpectRetained = $expectRetained; ExpectTicks = $expectTicks }
        Assert-Holds $label {
          $entry = [pscustomobject]@{ ProcessId = 300; Name = 'Grace.Aspire.AppHost.exe'; CreatedTicks = $(if ($row.Kept -eq 'known') { $keptTicks } else { $null }) }
          $before = [pscustomobject]@{ RunId = $runId; ServiceBusTopic = $null; Processes = @(); UnresolvedProcesses = @($entry) }
          if ($row.Restart) { $before = Invoke-StateRoundTrip $before }
          $line = if ($row.CommandLine -eq 'available') { "Grace.Aspire.AppHost.exe $marker" } else { '' }
          $observedTable = @((New-Process 300 1 $row.Minute 'Grace.Aspire.AppHost.exe' $line), $foreign)
          $run = Invoke-FakeStop $before $observedTable
          $after = Update-FakeLauncherState $before $run.Result
          if ($row.Restart) { $after = Invoke-StateRoundTrip $after }
          Save-LaunchSnapshot $row.Label $after $observedTable
          $keptAfter = @($after.UnresolvedProcesses | Where-Object { $null -ne $_ })
          $blocker = Get-IsolatedStartBlocker -RunId $runId -State $after -ListContainers { , @() }
          $shape = if ($row.ExpectRetained) {
            $keptAfter.Count -eq 1 -and [int] $keptAfter[0].ProcessId -eq 300 -and $(if ($null -eq $row.ExpectTicks) { $null -eq $keptAfter[0].CreatedTicks } else { [long] $keptAfter[0].CreatedTicks -eq $row.ExpectTicks }) -and $null -ne $blocker
          } else {
            $keptAfter.Count -eq 0 -and $null -eq $blocker
          }
          $run.Stopped.Count -eq 0 -and $run.Result.Complete -eq (-not $row.ExpectRetained) -and $shape
        }.GetNewClosure()
      }
    }
  }
}

# ----- 9. The launch-state predicate: one input at a time, then every snapshot above against today's Start -----

# Start's preflight today (start-debuglocal.ps1, the isolated preflight before a launch), over the same inputs: unresolved
# processes refuse; owned ones go to the reuse path; otherwise what a stop left refuses; otherwise it launches.
function Get-StartTodayDecision($State, $Table, [string[]] $Containers = @()) {
  $owned = @(Select-IsolatedOwnedProcesses -RunId $runId -State $State -ProcessTable $Table)
  $unresolvedNow = @(Select-IsolatedUnresolvedProcesses -RunId $runId -ProcessTable $Table -OwnedProcessIds @($owned | ForEach-Object { [int] $_.ProcessId }))
  $kept = if ($null -ne $State -and $null -ne $State.PSObject.Properties['UnresolvedProcesses']) { @($State.UnresolvedProcesses) } else { @() }
  $unresolvedNow = @($unresolvedNow) + @($kept | Where-Object { $null -ne $_ -and @($unresolvedNow | ForEach-Object { [int] $_.ProcessId }) -notcontains [int] $_.ProcessId })
  if ($null -ne (Get-IsolatedUnresolvedBlocker -RunId $runId -UnresolvedProcesses $unresolvedNow)) { return 'Refuse' }
  if ($owned.Count -gt 0) { return 'Reuse' }
  if ($null -ne (Get-IsolatedStartBlocker -RunId $runId -State $State -ListContainers { , @($Containers) }.GetNewClosure())) { return 'Refuse' }
  return 'Launch'
}

# The predicate agrees with today's Start: it allows a fresh launch exactly when Start would launch, it allows reuse
# only when Start would reuse, and it names a blocker whenever it refuses a fresh launch.
function Test-AgreesWithStart($State, $Table, [string[]] $Containers = @()) {
  $launch = Get-IsolatedLaunchState -RunId $runId -State $State -ProcessTable $Table -ContainerNames $Containers
  $start = Get-StartTodayDecision $State $Table $Containers
  $launch.MayLaunch -eq ($start -eq 'Launch') -and (-not $launch.MayReuse -or $start -eq 'Reuse') -and
  ($launch.MayLaunch -eq (@($launch.Blockers).Count -eq 0))
}

$keptOnly = [pscustomobject]@{ RunId = $runId; ServiceBusTopic = $null; Processes = @(); UnresolvedProcesses = @([pscustomobject]@{ ProcessId = 300; Name = 'Grace.Aspire.AppHost.exe'; CreatedTicks = $null }) }
$topicOnly = [pscustomobject]@{ RunId = $runId; ServiceBusTopic = 'grace-test-0000'; Processes = @() }
$emptyState = [pscustomobject]@{ RunId = $runId; ServiceBusTopic = $null; Processes = @() }
$blockingInputs = [ordered]@{
  '9a: a kept unresolved entry only'                = @{ State = $keptOnly; Table = @($foreign); Containers = @(); Expect = 'neither'; Part = { param($s) $s.Kept.Count -eq 1 } }
  '9b: an unverifiable recorded process only'       = @{ State = $state; Table = @((New-Process 102 1 $null 'Grace.Aspire.AppHost.exe' 'Grace.Aspire.AppHost.exe'), $foreign); Containers = @(); Expect = 'neither'; Part = { param($s) $s.Unverifiable.Count -eq 1 -and $s.Owned.Count -eq 0 } }
  '9c: a recorded process with no match only'       = @{ State = $state; Table = @($foreign); Containers = @(); Expect = 'neither'; Part = { param($s) @($s.Leftovers) -contains '1 process(es)' } }
  '9d: a recorded topic only'                       = @{ State = $topicOnly; Table = @($foreign); Containers = @(); Expect = 'neither'; Part = { param($s) @($s.Leftovers) -contains 'Service Bus topic grace-test-0000' } }
  '9e: one of the run''s containers only'           = @{ State = $emptyState; Table = @($foreign); Containers = @("azurite-$runId", 'azurite-wt-ffffffffffff'); Expect = 'neither'; Part = { param($s) @($s.Leftovers) -contains "container(s) azurite-$runId" } }
  '9f: the owned stack runs, with nothing beside it' = @{ State = $state; Table = @($appHost, $dcp, $server, $foreign); Containers = @(); Expect = 'reuse'; Part = { param($s) $s.Owned.Count -eq 3 } }
  '9g: nothing at all'                              = @{ State = $emptyState; Table = @($foreign); Containers = @('azurite-wt-ffffffffffff'); Expect = 'launch'; Part = { param($s) @($s.Blockers).Count -eq 0 } }
}
foreach ($name in $blockingInputs.Keys) {
  $case = $blockingInputs[$name]
  Assert-Holds "$name -> $($case.Expect)" {
    $s = Get-IsolatedLaunchState -RunId $runId -State $case.State -ProcessTable $case.Table -ContainerNames $case.Containers
    $shape = switch ($case.Expect) { 'launch' { $s.MayLaunch -and -not $s.MayReuse } 'reuse' { $s.MayReuse -and -not $s.MayLaunch } default { -not $s.MayLaunch -and -not $s.MayReuse } }
    $shape -and (& $case.Part $s) -and (Test-AgreesWithStart $case.State $case.Table $case.Containers)
  }.GetNewClosure()
}
Assert-Holds '9h: the predicate reads nothing itself: the same inputs give the same answer, and the inputs are unchanged' {
  $before = ($state | ConvertTo-Json -Depth 10)
  $one = Get-IsolatedLaunchState -RunId $runId -State $state -ProcessTable @($appHost, $dcp, $server) -ContainerNames @()
  $two = Get-IsolatedLaunchState -RunId $runId -State $state -ProcessTable @($appHost, $dcp, $server) -ContainerNames @()
  ($one | ConvertTo-Json -Depth 10) -eq ($two | ConvertTo-Json -Depth 10) -and ($state | ConvertTo-Json -Depth 10) -eq $before
}
Assert-Holds '9i: the start blocker reads the launcher state before it lists containers, so a listing that clears the state''s processes still blocks' {
  $mutable = [pscustomobject]@{ RunId = $runId; ServiceBusTopic = $null; Processes = @($state.Processes[0]) }
  $clearing = { $mutable.Processes = @(); , @() }.GetNewClosure()
  $blocker = Get-IsolatedStartBlocker -RunId $runId -State $mutable -ListContainers $clearing
  $null -ne $blocker -and $blocker.Contains('(1 process(es))', [StringComparison]::Ordinal) -and @($mutable.Processes).Count -eq 0
}

# Every snapshot the cases above left, as-is and after a JSON round trip.
foreach ($snapshot in @($script:launchSnapshots)) {
  Assert-Holds "9 sweep: $($snapshot.Label)" {
    $sweepState = $snapshot.State
    (Test-AgreesWithStart $sweepState $snapshot.Table) -and (Test-AgreesWithStart (Invoke-StateRoundTrip $sweepState) $snapshot.Table)
  }.GetNewClosure()
}

# ----- 10. The live gate's running check: the shared decision over fake inputs, and Live.ps1's wiring by its source -----

# The decision the gate's preflight and its teardown check share: how many of a run's processes keep a fresh launch from
# starting. The preflight refuses when it isn't zero; the teardown check requires it to be zero.
function Get-GateRunningCount($GateState, $GateTable) {
  @(Select-IsolatedBlockingProcesses -RunId $runId -State $GateState -ProcessTable $GateTable).Count
}

function Find-LaunchSnapshot([string] $Label) { $script:launchSnapshots | Where-Object { $_.Label -eq $Label } | Select-Object -First 1 }
$gateRows = [ordered]@{
  '10a: a kept unresolved entry only'                          = @{ State = $keptOnly; Table = @($foreign); Blocks = $true }
  '10b: an unverifiable recorded process only'                 = @{ State = $state; Table = @((New-Process 102 1 $null 'Grace.Aspire.AppHost.exe' 'Grace.Aspire.AppHost.exe'), $foreign); Blocks = $true }
  '10c: the r9 case (8m) after its retry'                      = @{ State = (Find-LaunchSnapshot '8m').State; Table = (Find-LaunchSnapshot '8m').Table; Blocks = $true }
  '10d: the r10 case (8n) after its third stop'                = @{ State = (Find-LaunchSnapshot '8n').State; Table = (Find-LaunchSnapshot '8n').Table; Blocks = $true }
  '10e: an unverifiable server Stop left (8k) after its retry' = @{ State = (Find-LaunchSnapshot '8k').State; Table = (Find-LaunchSnapshot '8k').Table; Blocks = $true }
  '10f: a marked process with no record (8e)'                  = @{ State = (Find-LaunchSnapshot '8e').State; Table = (Find-LaunchSnapshot '8e').Table; Blocks = $true }
  '10g: the owned stack runs'                                  = @{ State = $state; Table = @($appHost, $dcp, $server, $foreign); Blocks = $true }
  '10h: nothing of the run at all'                             = @{ State = $emptyState; Table = @($foreign); Blocks = $false }
}
foreach ($name in $gateRows.Keys) {
  $row = $gateRows[$name]
  $expected = if ($row.Blocks) { 'the shared decision refuses the preflight and fails the teardown check' } else { 'the shared decision allows the preflight and passes the teardown check' }
  Assert-Holds "${name}: $expected" {
    $count = Get-GateRunningCount $row.State $row.Table
    if ($row.Blocks) { $count -gt 0 } else { $count -eq 0 }
  }.GetNewClosure()
}

# Says, from a parsed definition alone, whether Get-RunningProcesses has exactly the gate's shape: its body is three
# top-level statements, `$table = @(Get-ProcessTable)`, then `$state = Read-IsolatedLauncherState -Path ...`, then
# `return @(Select-IsolatedBlockingProcesses ... -State $state -ProcessTable $table)` taking those two variables. Nothing
# else in it calls a command, assigns, or holds a script block.
function Test-GateReadOrder($Definition) {
  $ast = [System.Management.Automation.Language.Ast]
  $body = $Definition.Body
  if ($null -ne $body.BeginBlock -or $null -ne $body.ProcessBlock -or $null -ne $body.DynamicParamBlock -or $null -eq $body.EndBlock) { return $false }
  $statements = @($body.EndBlock.Statements)
  if ($statements.Count -ne 3) { return $false }
  if (@($Definition.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] }, $true)).Count -ne 2) { return $false }
  if (@($Definition.Body.FindAll({ param($n) $n -is [System.Management.Automation.Language.ScriptBlockExpressionAst] }, $true)).Count -ne 0) { return $false }
  if (@($Definition.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)).Count -ne 3) { return $false }

  # The single command a pipeline runs, or $null when it runs anything else.
  $only = {
    param($Pipeline)
    if ($Pipeline -isnot [System.Management.Automation.Language.PipelineAst] -or @($Pipeline.PipelineElements).Count -ne 1) { return $null }
    $element = $Pipeline.PipelineElements[0]
    if ($element -is [System.Management.Automation.Language.CommandAst]) { return $element }
    return $null
  }
  # The single command inside `@( ... )`, or $null.
  $inArray = {
    param($Statement)
    $pipeline = $Statement
    if ($pipeline -is [System.Management.Automation.Language.PipelineAst] -and @($pipeline.PipelineElements).Count -eq 1) { $pipeline = $pipeline.PipelineElements[0] }
    if ($pipeline -isnot [System.Management.Automation.Language.CommandExpressionAst] -or $pipeline.Expression -isnot [System.Management.Automation.Language.ArrayExpressionAst]) { return $null }
    $inner = @($pipeline.Expression.SubExpression.Statements)
    if ($inner.Count -ne 1) { return $null }
    return & $only $inner[0]
  }
  # The argument a command gives a parameter, or $null.
  $argument = {
    param($Command, [string] $Parameter)
    $elements = @($Command.CommandElements)
    for ($i = 1; $i -lt $elements.Count; $i++) {
      if ($elements[$i] -is [System.Management.Automation.Language.CommandParameterAst] -and $elements[$i].ParameterName -eq $Parameter) {
        if ($null -ne $elements[$i].Argument) { return $elements[$i].Argument }
        if ($i + 1 -lt $elements.Count) { return $elements[$i + 1] }
      }
    }
    return $null
  }

  $first, $second, $third = $statements
  if ($first -isnot [System.Management.Automation.Language.AssignmentStatementAst] -or $first.Left -isnot [System.Management.Automation.Language.VariableExpressionAst]) { return $false }
  $tableRead = & $inArray $first.Right
  if ($null -eq $tableRead -or $tableRead.GetCommandName() -ne 'Get-ProcessTable' -or @($tableRead.CommandElements).Count -ne 1) { return $false }

  if ($second -isnot [System.Management.Automation.Language.AssignmentStatementAst] -or $second.Left -isnot [System.Management.Automation.Language.VariableExpressionAst]) { return $false }
  $stateRead = & $only $second.Right
  if ($null -eq $stateRead -or $stateRead.GetCommandName() -ne 'Read-IsolatedLauncherState') { return $false }

  $tableName = $first.Left.VariablePath.UserPath
  $stateName = $second.Left.VariablePath.UserPath
  if ($tableName -eq $stateName) { return $false }

  if ($third -isnot [System.Management.Automation.Language.ReturnStatementAst]) { return $false }
  $decision = & $inArray $third.Pipeline
  if ($null -eq $decision -or $decision.GetCommandName() -ne 'Select-IsolatedBlockingProcesses') { return $false }
  $stateArgument = & $argument $decision 'State'
  $tableArgument = & $argument $decision 'ProcessTable'
  return $stateArgument -is [System.Management.Automation.Language.VariableExpressionAst] -and $stateArgument.VariablePath.UserPath -eq $stateName -and
    $tableArgument -is [System.Management.Automation.Language.VariableExpressionAst] -and $tableArgument.VariablePath.UserPath -eq $tableName
}

# Parses a fixture's source; nothing here runs it.
function Get-FixtureDefinition([string] $Source) {
  $ast = [System.Management.Automation.Language.Parser]::ParseInput($Source, [ref] $null, [ref] $null)
  $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)
}

$readTable = '$table = @(Get-ProcessTable)'
$readState = '$launcherState = Read-IsolatedLauncherState -Path $Stack.Paths.LauncherState'
$decide = 'return @(Select-IsolatedBlockingProcesses -RunId $Stack.RunId -State $launcherState -ProcessTable $table)'
$guardFixtures = [ordered]@{
  'f3072255 production shape'                          = @{ Accept = $true; Body = "$readTable`n$readState`n$decide" }
  '7b5d8198 order: both reads inside the helper call'   = @{ Accept = $false; Body = 'return @(Select-IsolatedBlockingProcesses -RunId $Stack.RunId -State (Read-IsolatedLauncherState -Path $Stack.Paths.LauncherState) -ProcessTable (Get-ProcessTable))' }
  'state read before the table read'                    = @{ Accept = $false; Body = "$readState`n$readTable`n$decide" }
  'table read inside the helper call'                   = @{ Accept = $false; Body = "$readState`nreturn @(Select-IsolatedBlockingProcesses -RunId `$Stack.RunId -State `$launcherState -ProcessTable (Get-ProcessTable))" }
  'helper given an inline state read'                   = @{ Accept = $false; Body = "$readTable`n$readState`nreturn @(Select-IsolatedBlockingProcesses -RunId `$Stack.RunId -State (Read-IsolatedLauncherState -Path `$Stack.Paths.LauncherState) -ProcessTable `$table)" }
  'helper given the two variables swapped'              = @{ Accept = $false; Body = "$readTable`n$readState`nreturn @(Select-IsolatedBlockingProcesses -RunId `$Stack.RunId -State `$table -ProcessTable `$launcherState)" }
  'helper called before either read'                    = @{ Accept = $false; Body = "`$blocking = @(Select-IsolatedBlockingProcesses -RunId `$Stack.RunId -State `$launcherState -ProcessTable `$table)`n$readTable`n$readState`nreturn `$blocking" }
  'table assignment nested in a script block'           = @{ Accept = $false; Body = "& { $readTable }`n$readState`n$decide" }
  'table assignment nested in a pipeline'               = @{ Accept = $false; Body = "@(Get-ProcessTable) | ForEach-Object { `$table = `$_ }`n$readState`n$decide" }
  'table assignment nested in an if'                    = @{ Accept = $false; Body = "if (`$true) { $readTable }`n$readState`n$decide" }
  'state assignment nested in the helper''s arguments'  = @{ Accept = $false; Body = "$readTable`nreturn @(Select-IsolatedBlockingProcesses -RunId `$Stack.RunId -State `$($readState; `$launcherState) -ProcessTable `$table)" }
}
foreach ($fixture in $guardFixtures.Keys) {
  $case = $guardFixtures[$fixture]
  Assert-Holds "10t: the read-order guard $(if ($case.Accept) { 'accepts' } else { 'rejects' }) $fixture" {
    $definition = Get-FixtureDefinition "function Get-RunningProcesses(`$Stack) {`n$($case.Body)`n}"
    $null -ne $definition -and (Test-GateReadOrder $definition) -eq $case.Accept
  }.GetNewClosure()
}

# Live.ps1 is parsed, never run.
$liveAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'), [ref] $null, [ref] $null)
Assert-Holds '10s: Live.ps1''s Get-RunningProcesses has exactly the gate''s shape, and its preflight and its teardown check are its only two callers' {
  $definitions = @($liveAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Get-RunningProcesses' }, $true))
  $lines = [IO.File]::ReadAllLines((Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'))
  $calls = @($liveAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Get-RunningProcesses' }, $true))
  $preflight = @($calls | Where-Object { $at = $_.Extent.StartLineNumber; @($lines[($at - 1)..([Math]::Min($at + 2, $lines.Count - 1))] | Where-Object { $_ -match 'is already running' }).Count -gt 0 }).Count -eq 1
  $teardown = @($calls | Where-Object { $lines[$_.Extent.StartLineNumber - 1] -match 'processes are gone' }).Count -eq 1
  $definitions.Count -eq 1 -and (Test-GateReadOrder $definitions[0]) -and $preflight -and $teardown -and $calls.Count -eq 2
}

# ----- 11. The launch's job: fake pins and handles fed to the decisions, and the job's wiring by its source -----

# The live failure's shape: Grace.Server's DCP parent has exited, so ancestry from the recorded AppHost is lost.
$orphanedServer = New-Process 104 103 3 'Grace.Server.exe' 'Grace.Server.exe'
$liveShape = @($appHost, $orphanedServer)
# What one held handle showed about the one listener: its id, the creation time read from the handle, whether the
# launch's job holds it, the listeners read again while the handle was open, and whether it still ran after that read.
function New-Pin([int] $Id = 104, $Created = $t0.AddMinutes(3).Ticks, $InJob = $true, $After = @(104), $Running = $true) {
  [pscustomobject]@{ ProcessId = $Id; CreatedTicks = $Created; InJob = $InJob; ListenersAfter = $(if ($null -eq $After) { $null } else { [int[]] @($After) }); RunningAfter = $Running }
}
function Test-PinOwned($Table, [int[]] $Listeners, $Pin, $State = $state, [datetime] $WrittenAt = $t0.AddMinutes(5)) {
  (Test-IsolatedEndpointOwned -RunId $runId -State $State -Address $address -AddressWrittenAtUtc $WrittenAt -LaunchedAtUtc $launchedAt `
      -ProcessTable $Table -ListenerProcessIds $Listeners -Pinned $Pin).Owned
}

# Match: trusted.
Assert-Holds '11a: one held handle shows the listener in the job, with the table''s creation time, alone and running after a second read: owned although its DCP parent has exited' { Test-PinOwned $liveShape @(104) (New-Pin) }
Assert-Holds '11a: without the job, the same orphaned listener is still refused, as before' { -not (Test-Owned $liveShape @(104)) }

# Unknown: refused.
Assert-FailsClosed '11b: the listener couldn''t be pinned, even with an intact chain' { Test-PinOwned @($appHost, $dcp, $server) @(104) $null }
Assert-Holds '11b: an unknown pin says why' {
  $verdict = Test-IsolatedEndpointOwned -RunId $runId -State $state -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $liveShape -ListenerProcessIds @(104) -Pinned $null
  -not $verdict.Owned -and $verdict.Reason -match 'unknown'
}
Assert-FailsClosed '11b: the handle''s creation time couldn''t be read' { Test-PinOwned $liveShape @(104) (New-Pin -Created $null) }
Assert-FailsClosed '11b: the handle couldn''t say whether the job holds it' { Test-PinOwned $liveShape @(104) (New-Pin -InJob $null) }
Assert-FailsClosed '11b: the second listener read gave nothing' { Test-PinOwned $liveShape @(104) (New-Pin -After $null) }
Assert-FailsClosed '11b: the handle couldn''t say whether it still runs' { Test-PinOwned $liveShape @(104) (New-Pin -Running $null) }
Assert-FailsClosed '11b: the table has no creation time at the listener''s id' { Test-PinOwned @($appHost, (New-Process 104 103 $null 'Grace.Server.exe')) @(104) (New-Pin) }
Assert-FailsClosed '11b: the table has no process at the listener''s id' { Test-PinOwned @($appHost) @(104) (New-Pin) }

# Mismatch: refused.
Assert-FailsClosed '11c: the handle''s creation time differs from the table''s at that id' { Test-PinOwned $liveShape @(104) (New-Pin -Created $t0.AddMinutes(9).Ticks) }
Assert-Holds '11c: a mismatch says so' {
  $verdict = Test-IsolatedEndpointOwned -RunId $runId -State $state -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $liveShape -ListenerProcessIds @(104) -Pinned (New-Pin -Created $t0.AddMinutes(9).Ticks)
  -not $verdict.Owned -and $verdict.Reason -match "isn't the one the process table names"
}
Assert-FailsClosed '11c: the pinned process isn''t the listener' { Test-PinOwned @($appHost, $orphanedServer, (New-Process 400 1 0 'LM Studio.exe')) @(400) (New-Pin) }
Assert-FailsClosed '11d: the handle shows the listener outside the job, even with an intact chain' { Test-PinOwned @($appHost, $dcp, $server) @(104) (New-Pin -InJob $false) }
Assert-FailsClosed '11e: two processes listen in the first read' { Test-PinOwned @($appHost, $orphanedServer, (New-Process 400 1 0 'LM Studio.exe')) @(104, 400) (New-Pin) }
Assert-FailsClosed '11e: another process listens too in the second read' { Test-PinOwned $liveShape @(104) (New-Pin -After @(104, 400)) }
Assert-FailsClosed '11e: only another process listens in the second read' { Test-PinOwned $liveShape @(104) (New-Pin -After @(400)) }
Assert-FailsClosed '11e: the pinned process exited by the end of the check' { Test-PinOwned $liveShape @(104) (New-Pin -Running $false) }
Assert-FailsClosed '11f: the listener is pinned, but a recorded process''s creation time can''t be read' {
  $timeless = New-Process 102 1 $null 'Grace.Aspire.AppHost.exe'
  Test-PinOwned @($timeless, $orphanedServer) @(104) (New-Pin)
}
Assert-FailsClosed '11g: the listener is pinned, but the address file predates the launch' { Test-PinOwned $liveShape @(104) (New-Pin) -WrittenAt $t0 }
Assert-FailsClosed '11g: no listener was found, whatever a pin says' { Test-PinOwned $liveShape @() (New-Pin) }

# Two stacks: each launch asks only its own job, so neither owns the other's listener.
$otherRunId = 'wt-0000000000bb'
$otherState = [pscustomobject]@{ RunId = $otherRunId; ServiceBusTopic = $null; Processes = @([pscustomobject]@{ ProcessId = 202; CreatedTicks = $t0.AddMinutes(1).Ticks; Name = 'Grace.Aspire.AppHost.exe' }) }
$twoStacks = @($appHost, $orphanedServer, (New-Process 202 1 1 'Grace.Aspire.AppHost.exe'), (New-Process 204 203 3 'Grace.Server.exe'))
Assert-FailsClosed '11h: stack A''s launch refuses stack B''s Grace.Server, which A''s job doesn''t hold' { Test-PinOwned $twoStacks @(204) (New-Pin -Id 204 -InJob $false -After @(204)) }
Assert-Holds '11h: each stack''s launch owns its own listener through its own job' {
  (Test-PinOwned $twoStacks @(104) (New-Pin)) -and
  (Test-IsolatedEndpointOwned -RunId $otherRunId -State $otherState -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $twoStacks -ListenerProcessIds @(204) -Pinned (New-Pin -Id 204 -After @(204))).Owned
}

# Job membership grants readiness only: the record and Stop's reach stay what the run owns by its record and ancestry.
$recordedState = [pscustomobject]@{
  RunId           = $runId
  ServiceBusTopic = $null
  Processes       = @(Select-IsolatedOwnedProcesses -RunId $runId -State $state -ProcessTable $liveShape | ForEach-Object { ConvertTo-ProcessRecord -Process $_ })
}
Assert-Holds '11i: the record after a job-ready launch holds only the owned AppHost, not the orphaned job member' { (@($recordedState.Processes | ForEach-Object ProcessId) -join ',') -eq '102' }
Assert-FailsClosed '11i: Stop doesn''t reach the orphaned Grace.Server, though the launch''s job held it' {
  $stopped = [Collections.Generic.List[int]]::new()
  $null = Stop-IsolatedDebugLocal -RunId $runId -State $recordedState -GetProcessTable { $liveShape }.GetNewClosure() `
    -StopProcess { param($Process) $stopped.Add([int] $Process.ProcessId); 'killed' }.GetNewClosure() -ListContainers { , @() } -RemoveContainer { param($Name) } `
    -Wait { param($Seconds) } -ExitWaitSeconds 0 -KillWaitSeconds 1
  @($stopped) -contains 104
}
Assert-FailsClosed '11j: a later look, with no job, doesn''t own the orphaned Grace.Server' {
  Test-IsolatedEndpointOwned -RunId $runId -State $recordedState -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $liveShape -ListenerProcessIds @(104) | ForEach-Object Owned
}
# The pin's steps, with fake handles and results: one open, every read on that handle, the second listener read while
# it's open, the running check after that read, and one close of that same handle.
function Invoke-FakePin([hashtable] $Fake) {
  $log = [Collections.Generic.List[string]]::new()
  $handle = [pscustomobject]@{ Name = 'fake-handle' }
  $fakeJob = [pscustomobject]@{ Name = 'fake-job' }
  $result = Get-IsolatedPinnedListener -Job $fakeJob -ProcessId 104 `
    -Open { param($Id) $log.Add("open $Id"); if ($Fake.OpenFails) { $null } else { $handle } }.GetNewClosure() `
    -ReadCreation { param($H) $log.Add("creation $($H.Name)"); if ($Fake.Throw -eq 'creation') { throw 'unreadable' }; $Fake.Created }.GetNewClosure() `
    -TestInJob { param($H, $J) $log.Add("injob $($H.Name) $($J.Name)"); $Fake.InJob }.GetNewClosure() `
    -ReadListeners { $log.Add('listeners'); $Fake.After }.GetNewClosure() `
    -TestRunning { param($H) $log.Add("running $($H.Name)"); $Fake.Running }.GetNewClosure() `
    -Close { param($H) $log.Add("close $($H.Name)") }.GetNewClosure()
  [pscustomobject]@{ Result = $result; Log = $log.ToArray() -join ';' }
}
$pinMatch = @{ Created = $t0.AddMinutes(3).Ticks; InJob = $true; After = @(104); Running = $true }
Assert-Holds '11k: the pin opens once, reads creation and membership on that handle, reads the listeners again, checks it still runs, and closes that handle' {
  $run = Invoke-FakePin $pinMatch
  $run.Log -ceq 'open 104;creation fake-handle;injob fake-handle fake-job;listeners;running fake-handle;close fake-handle'
}
Assert-Holds '11k: a matching pin is trusted by readiness' { Test-PinOwned $liveShape @(104) (Invoke-FakePin $pinMatch).Result }
Assert-FailsClosed '11k: a pin whose handle shows another creation time is refused by readiness' {
  Test-PinOwned $liveShape @(104) (Invoke-FakePin @{ Created = $t0.AddMinutes(9).Ticks; InJob = $true; After = @(104); Running = $true }).Result
}
Assert-Holds '11k: a process that can''t be opened gives no pin and no other step' {
  $run = Invoke-FakePin @{ OpenFails = $true }
  $null -eq $run.Result -and $run.Log -ceq 'open 104'
}
Assert-Holds '11k: a step that throws gives no pin, and the handle is still closed' {
  $run = Invoke-FakePin @{ Throw = 'creation' }
  $null -eq $run.Result -and $run.Log -ceq 'open 104;creation fake-handle;close fake-handle'
}
Assert-FailsClosed '11k: a pin from a step that threw is refused by readiness' { Test-PinOwned $liveShape @(104) (Invoke-FakePin @{ Throw = 'creation' }).Result }
Assert-FailsClosed '11k: a pin whose second listener read is empty is refused by readiness' {
  Test-PinOwned $liveShape @(104) (Invoke-FakePin @{ Created = $t0.AddMinutes(3).Ticks; InJob = $true; After = $null; Running = $true }).Result
}

# The job's wiring, read from source and never run: no job is created here.
$modulePath = Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1'
$startPath = Join-Path $PSScriptRoot '../start-debuglocal.ps1'
$moduleAst = [System.Management.Automation.Language.Parser]::ParseFile($modulePath, [ref] $null, [ref] $null)
$startAst = [System.Management.Automation.Language.Parser]::ParseFile($startPath, [ref] $null, [ref] $null)
$jobSource = @($moduleAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$script:RunJobSource' }, $true))
function Get-FunctionText([string] $Name) {
  @($moduleAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $Name }.GetNewClosure(), $true))[0].Extent.Text
}

Assert-Holds '11l: the Win32 calls live in one place: an unnamed job with no limits, no breakaway, no reopening, and a process handle that can only query and wait' {
  $text = $jobSource[0].Right.Extent.Text
  $moduleText = [IO.File]::ReadAllText($modulePath)
  $startText = [IO.File]::ReadAllText($startPath)
  $imports = @([regex]::Matches($text, 'static extern \S+ (\w+)\(') | ForEach-Object { $_.Groups[1].Value }) -join ','
  $jobSource.Count -eq 1 -and
  ([regex]::Matches($text, 'DllImport')).Count -eq 6 -and ([regex]::Matches($moduleText, 'DllImport')).Count -eq 6 -and $startText -notmatch 'DllImport|Add-Type' -and
  $imports -ceq 'CreateJobObjectW,AssignProcessToJobObject,OpenProcess,IsProcessInJob,GetProcessTimes,WaitForSingleObject' -and
  $text -match 'CreateJobObjectW\(IntPtr\.Zero, null\)' -and
  $text -match 'OpenProcess\(ProcessQueryLimitedInformation \| Synchronize, false, processId\)' -and
  $text -notmatch 'SetInformationJobObject|QueryInformationJobObject|BREAKAWAY|KILL_ON_JOB_CLOSE|OpenJobObject|TerminateJobObject|TerminateProcess|LimitFlags'
}
Assert-Holds '11m: Start-IsolatedAppHost starts the AppHost suspended and hands only that handle to Resume-IsolatedSuspendedAppHost, which assigns, then resumes, and ends it only on failure' {
  $text = Get-FunctionText 'Start-IsolatedAppHost'
  $resumeText = Get-FunctionText 'Resume-IsolatedSuspendedAppHost'
  $suspend = $text.IndexOf('$start.StartSuspended = $true')
  $create = $text.IndexOf('$suspended = [Microsoft.Win32.SafeHandles.SafeProcessHandle]::Start($start)')
  $finish = $text.IndexOf('return Resume-IsolatedSuspendedAppHost -Suspended $suspended -Job $Job')
  $assign = $resumeText.IndexOf('& $Assign $Job $Suspended')
  $resume = $resumeText.IndexOf('$Suspended.Resume()')
  $catch = $resumeText.IndexOf('$failure = $_.Exception.Message')
  $kill = $resumeText.IndexOf('$Suspended.Kill()')
  $suspend -ge 0 -and $suspend -lt $create -and $create -lt $finish -and $text -notmatch '\.Kill\(' -and
  $assign -ge 0 -and $assign -lt $resume -and $resume -lt $catch -and $catch -lt $kill -and ([regex]::Matches($resumeText, '\.Kill\(\)')).Count -eq 1
}
Assert-Holds '11n: the launch creates one job, starts the AppHost in it, reads it only for readiness and the PAT check, records nothing by it, and disposes it' {
  $commands = @($startAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true))
  $newJob = @($commands | Where-Object { $_.GetCommandName() -eq 'New-IsolatedRunJob' })
  $startHost = @($commands | Where-Object { $_.GetCommandName() -eq 'Start-IsolatedAppHost' })
  $readiness = @($commands | Where-Object { $_.Extent.Text -match '^& \$readOwnedEndpoint ' })
  $startText = [IO.File]::ReadAllText($startPath)
  $newJob.Count -eq 1 -and $startHost.Count -eq 1 -and $startHost[0].Extent.Text -match '-Job \$runJob$' -and
  $newJob[0].Extent.StartOffset -lt $startHost[0].Extent.StartOffset -and
  $readiness.Count -eq 3 -and
  @($readiness | Where-Object { $_.Extent.Text -ceq '& $readOwnedEndpoint $newState $launchedAtUtc $runJob' }).Count -eq 1 -and
  @($readiness | Where-Object { $_.Extent.Text -match '\$currentState .* \$runJob$' }).Count -eq 1 -and
  @($readiness | Where-Object { $_.Extent.Text -match '^& \$readOwnedEndpoint \$isolatedState ' -and $_.Extent.Text -notmatch 'runJob' }).Count -eq 1 -and
  @($commands | Where-Object { $_.GetCommandName() -eq 'Get-IsolatedPinnedListener' }).Count -eq 1 -and
  @($commands | Where-Object { $_.GetCommandName() -eq 'Get-IsolatedJobMembers' }).Count -eq 0 -and
  $startText -notmatch 'Select-IsolatedRecordedProcesses|JobMembers \$recordMembers' -and
  $startText -match '\$newState\.Processes = @\(Select-IsolatedOwnedProcesses -RunId \$isolatedRunId -State \$newState -ProcessTable \(Get-ProcessTable\) \|' -and
  $startText -match 'if \(\$null -ne \$runJob\) \{ \$runJob\.Dispose\(\) \}'
}
Assert-Holds '11p: the job grants nothing outside readiness: only Test-IsolatedEndpointOwned reads membership, and the only Kill in the job path is on the handle this start created' {
  $moduleText = [IO.File]::ReadAllText($modulePath)
  $readers = @($moduleAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Body.Extent.Text -match '\$Pinned\b' }, $true) | ForEach-Object Name)
  $startHostText = Get-FunctionText 'Start-IsolatedAppHost'
  $pinText = Get-FunctionText 'Get-IsolatedPinnedListener'
  ($readers -join ',') -eq 'Test-IsolatedEndpointOwned' -and $moduleText -notmatch 'Select-IsolatedRecordedProcesses|function Get-IsolatedJobMembers' -and
  $pinText -notmatch 'Kill|Stop-|Terminate' -and
  $startHostText -match '\$suspended = \[Microsoft\.Win32\.SafeHandles\.SafeProcessHandle\]::Start\(\$start\)' -and
  $startHostText -notmatch '\.Kill\(' -and ([regex]::Matches((Get-FunctionText 'Resume-IsolatedSuspendedAppHost'), '\.Kill\(\)')).Count -eq 1 -and
  (Get-FunctionText 'Resume-IsolatedSuspendedAppHost').Contains('$Suspended.Kill()')
}

# ----- 12. Round 4: a listener read that isn't whole, the creation time at the shared precision, and an honest cleanup -----

function New-ReadError([string] $Category, [string] $Id = 'Fake') {
  [Management.Automation.ErrorRecord]::new([Exception]::new("fake $Category"), $Id, [Management.Automation.ErrorCategory] $Category, $null)
}
function New-ListenerRow([int] $Id) { [pscustomobject]@{ OwningProcess = $Id } }
function Read-FakeListeners($Rows, $Errors, [switch] $Throws) {
  $query = { param($Port) if ($Throws) { throw 'provider failed' }; [pscustomobject]@{ Rows = @($Rows); Errors = @($Errors) } }.GetNewClosure()
  Get-TcpListenerProcessIds -Port 50080 -Query $query
}
$partial = @{ Rows = @(New-ListenerRow 104); Errors = @(New-ReadError 'ReadError') }

Assert-Holds '12a: rows and an enumeration error make the read unknown, not one listener' { $null -eq (Read-FakeListeners $partial.Rows $partial.Errors) }
Assert-Holds '12a: rows beside a "none found" error make the read unknown too' { $null -eq (Read-FakeListeners @(New-ListenerRow 104) @(New-ReadError 'ObjectNotFound')) }
Assert-Holds '12a: a read that throws is unknown' { $null -eq (Read-FakeListeners @() @() -Throws) }
Assert-Holds '12a: "none found" alone is an empty list, not unknown' {
  $ids = Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'CmdletizationQuery_NotFound_LocalPort,Get-NetTCPConnection')
  $null -ne $ids -and @($ids).Count -eq 0
}
Assert-Holds '12a: rows with no error give their ids, once each' { ((Read-FakeListeners @((New-ListenerRow 104), (New-ListenerRow 104)) @()) -join ',') -eq '104' }
Assert-FailsClosed '12b: readiness refuses when the first listener read wasn''t whole, though its rows show the member alone' {
  Test-PinOwned $liveShape (Read-FakeListeners $partial.Rows $partial.Errors) (New-Pin)
}
Assert-Holds '12b: a first read that wasn''t whole says why' {
  $verdict = Test-IsolatedEndpointOwned -RunId $runId -State $state -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $liveShape -ListenerProcessIds (Read-FakeListeners $partial.Rows $partial.Errors) -Pinned (New-Pin)
  -not $verdict.Owned -and $verdict.Reason -match "couldn't be read whole"
}
Assert-FailsClosed '12c: readiness refuses when the second listener read, inside the pin, wasn''t whole' {
  $pin = Get-IsolatedPinnedListener -Job ([pscustomobject]@{}) -ProcessId 104 -ReadListeners { Read-FakeListeners $partial.Rows $partial.Errors }.GetNewClosure() `
    -Open { param($Id) [pscustomobject]@{ Name = 'fake-handle' } } -ReadCreation { param($H) $t0.AddMinutes(3).Ticks }.GetNewClosure() `
    -TestInJob { param($H, $J) $true } -TestRunning { param($H) $true } -Close { param($H) }
  Test-PinOwned $liveShape @(104) $pin
}

# The table's time is the server's creation time at minute 3, in whole microseconds.
$serverTicks = $t0.AddMinutes(3).Ticks
Assert-Holds '12d: the same time, 0 ms apart, is trusted' { Test-PinOwned $liveShape @(104) (New-Pin -Created $serverTicks) }
Assert-FailsClosed '12d: 5 ms apart is refused, though it''s inside the 10 ms tolerance other checks use' { Test-PinOwned $liveShape @(104) (New-Pin -Created ($serverTicks + 50000)) }
Assert-FailsClosed '12d: 5 ms earlier is refused' { Test-PinOwned $liveShape @(104) (New-Pin -Created ($serverTicks - 50000)) }
Assert-FailsClosed '12d: one microsecond apart is refused' { Test-PinOwned $liveShape @(104) (New-Pin -Created ($serverTicks + 10)) }
Assert-Holds '12d: 700 ns past the same microsecond is the same time at the shared precision' { Test-PinOwned $liveShape @(104) (New-Pin -Created ($serverTicks + 7)) }
Assert-FailsClosed '12d: a missing handle time is refused' { Test-PinOwned $liveShape @(104) (New-Pin -Created $null) }
Assert-FailsClosed '12d: a missing table time is refused' { Test-PinOwned @($appHost, (New-Process 104 103 $null 'Grace.Server.exe')) @(104) (New-Pin) }
Assert-FailsClosed '12d: a table time that isn''t a whole microsecond can''t be compared exactly' {
  Test-PinOwned @($appHost, (New-Process 104 103 ([datetime]::new($serverTicks + 3, [DateTimeKind]::Utc)) 'Grace.Server.exe')) @(104) (New-Pin -Created ($serverTicks + 3))
}
Assert-Holds '12d: the 10 ms tolerance is unchanged for the other callers' { (Test-SameCreation $serverTicks ($serverTicks + 50000)) -and -not (Test-SameCreation $serverTicks ($serverTicks + 100000)) }

# Fake suspended handles: only this start's handle is asked to end the AppHost, and the message says what happened.
function New-FakeSuspended([switch] $KillThrows, [System.Collections.Generic.List[string]] $Log) {
  $handle = [pscustomobject]@{ ProcessId = 4242 }
  $handle | Add-Member -MemberType ScriptMethod -Name Resume -Value { $Log.Add('resume') }.GetNewClosure()
  $handle | Add-Member -MemberType ScriptMethod -Name Kill -Value { $Log.Add('kill'); if ($KillThrows) { throw 'access denied' } }.GetNewClosure()
  $handle
}
function Invoke-FakeResume([switch] $AssignThrows, [switch] $WatchThrows, [switch] $KillThrows) {
  $log = [Collections.Generic.List[string]]::new()
  $suspended = New-FakeSuspended -KillThrows:$KillThrows -Log $log
  $message = $null
  $result = $null
  try {
    $result = Resume-IsolatedSuspendedAppHost -Suspended $suspended -Job ([pscustomobject]@{}) `
      -Assign { param($J, $H) $log.Add("assign $($H.ProcessId)"); if ($AssignThrows) { throw 'job refused' } }.GetNewClosure() `
      -Watch { param($H) $log.Add("watch $($H.ProcessId)"); if ($WatchThrows) { throw 'no process' }; [pscustomobject]@{ Id = $H.ProcessId } }.GetNewClosure()
  } catch {
    $message = $_.Exception.Message
  }
  [pscustomobject]@{ Result = $result; Message = $message; Log = $log.ToArray() -join ';' }
}
Assert-Holds '12e: assignment and the cleanup both throw: the start refuses, keeps both errors, and says the AppHost may remain suspended' {
  $run = Invoke-FakeResume -AssignThrows -KillThrows
  $null -eq $run.Result -and $run.Log -ceq 'assign 4242;kill' -and
  $run.Message -match "couldn't join this launch's job" -and $run.Message -match 'job refused' -and
  $run.Message -match 'may remain suspended \(PID 4242\): .*access denied' -and $run.Message -notmatch 'it was ended'
}
Assert-Holds '12e: assignment throws and the cleanup succeeds: the start refuses and says the AppHost was ended' {
  $run = Invoke-FakeResume -AssignThrows
  $null -eq $run.Result -and $run.Log -ceq 'assign 4242;kill' -and $run.Message -match 'job refused' -and $run.Message -match 'Cleanup: it was ended\.' -and $run.Message -notmatch 'may remain'
}
Assert-Holds '12e: watching fails after the assignment: the start refuses, never resumes, and asks only this handle to end it' {
  $run = Invoke-FakeResume -WatchThrows
  $null -eq $run.Result -and $run.Log -ceq 'assign 4242;watch 4242;kill' -and $run.Message -match 'no process' -and $run.Message -match 'it was ended'
}
Assert-Holds '12e: a start that joins the job resumes the AppHost and ends nothing' {
  $run = Invoke-FakeResume
  $null -eq $run.Message -and $run.Result.Id -eq 4242 -and $run.Log -ceq 'assign 4242;watch 4242;resume'
}
Assert-Holds '11o: with a job, readiness pins the one listener after the first listener read, reads the listeners again inside the pin, and passes the pin, $null unless there is exactly one' {
  $block = @($startAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$readOwnedEndpoint' }, $true))[0].Right.Extent.Text
  $listeners = $block.IndexOf('$listenerProcessIds = Get-TcpListenerProcessIds -Port $port')
  $unknown = $block.IndexOf('$membership.Pinned = $null')
  $one = $block.IndexOf('if (@($listenerProcessIds).Count -eq 1) {')
  $pin = $block.IndexOf('$membership.Pinned = Get-IsolatedPinnedListener -Job $Job -ProcessId @($listenerProcessIds)[0] -ReadListeners { Get-TcpListenerProcessIds -Port $port }')
  $verdict = $block.IndexOf('Test-IsolatedEndpointOwned')
  $listeners -ge 0 -and $listeners -lt $unknown -and $unknown -lt $one -and $one -lt $pin -and $pin -lt $verdict -and
  $block -match 'if \(\$null -ne \$Job\) \{' -and $block -match '-ListenerProcessIds \$listenerProcessIds @membership'
}

if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }

$red = @($script:results | Where-Object { -not $_.Green })
Write-Output "$(@($script:results).Count - $red.Count) green, $($red.Count) red of $(@($script:results).Count) cases."
if ($red.Count -gt 0) {
  throw "$($red.Count) case(s) don't fail closed:`n$(($red | ForEach-Object { "$($_.Case) ($($_.Outcome))" }) -join "`n")"
}
