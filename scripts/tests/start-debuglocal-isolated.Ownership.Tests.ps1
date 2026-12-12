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
Assert-Holds '11n: the launch creates one job, starts the AppHost in it, reads it only for readiness, the auth probe check, and the PAT check, records nothing by it, and disposes it' {
  $commands = @($startAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true))
  $newJob = @($commands | Where-Object { $_.GetCommandName() -eq 'New-IsolatedRunJob' })
  $startHost = @($commands | Where-Object { $_.GetCommandName() -eq 'Start-IsolatedAppHost' })
  $readiness = @($commands | Where-Object { $_.Extent.Text -match '^& \$readOwnedEndpoint ' })
  $startText = [IO.File]::ReadAllText($startPath)
  $newJob.Count -eq 1 -and $startHost.Count -eq 1 -and $startHost[0].Extent.Text -match '-Job \$runJob$' -and
  $newJob[0].Extent.StartOffset -lt $startHost[0].Extent.StartOffset -and
  $readiness.Count -eq 4 -and
  @($readiness | Where-Object { $_.Extent.Text -ceq '& $readOwnedEndpoint $probeState (& $readUtc $probeState.StartedAtUtc) $runJob' }).Count -eq 1 -and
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
  Read-IsolatedTcpListeners -Port 50080 -Query $query
}
$partial = @{ Rows = @(New-ListenerRow 104); Errors = @(New-ReadError 'ReadError') }
$noMatch = New-ReadError 'ObjectNotFound' 'CmdletizationQuery_NotFound_LocalPort,Get-NetTCPConnection'
function Test-UnknownRead($Read) { $Read.State -ceq 'Unknown' -and $null -eq $Read.ProcessIds }

Assert-Holds '12a: rows and an enumeration error make the read Unknown, not one listener' { Test-UnknownRead (Read-FakeListeners $partial.Rows $partial.Errors) }
Assert-Holds '12a: rows beside the no-match error make the read Unknown too' { Test-UnknownRead (Read-FakeListeners @(New-ListenerRow 104) @($noMatch)) }
Assert-Holds '12a: a read that throws is Unknown' { Test-UnknownRead (Read-FakeListeners @() @() -Throws) }
Assert-Holds '12a: Get-NetTCPConnection''s own no-match error alone is Free, with an empty list' {
  $read = Read-FakeListeners @() @($noMatch)
  $read.State -ceq 'Free' -and $null -ne $read.ProcessIds -and @($read.ProcessIds).Count -eq 0
}
Assert-Holds '12a: rows with no error are Occupied, each id once' { $read = Read-FakeListeners @((New-ListenerRow 104), (New-ListenerRow 104)) @(); $read.State -ceq 'Occupied' -and ($read.ProcessIds -join ',') -eq '104' }
Assert-FailsClosed '12b: readiness refuses when the first listener read wasn''t whole, though its rows show the member alone' {
  Test-PinOwned $liveShape (Read-FakeListeners $partial.Rows $partial.Errors).ProcessIds (New-Pin)
}
Assert-Holds '12b: a first read that wasn''t whole says why' {
  $verdict = Test-IsolatedEndpointOwned -RunId $runId -State $state -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $liveShape -ListenerProcessIds (Read-FakeListeners $partial.Rows $partial.Errors).ProcessIds -Pinned (New-Pin)
  -not $verdict.Owned -and $verdict.Reason -match "couldn't be read whole"
}
Assert-FailsClosed '12c: readiness refuses when the second listener read, inside the pin, wasn''t whole' {
  $pin = Get-IsolatedPinnedListener -Job ([pscustomobject]@{}) -ProcessId 104 -ReadListeners { (Read-FakeListeners $partial.Rows $partial.Errors).ProcessIds }.GetNewClosure() `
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
# $Exit is what the bounded wait on the same handle shows: 'exited', 'running', or 'throws'.
function Invoke-FakeResume([switch] $AssignThrows, [switch] $WatchThrows, [switch] $KillThrows, [string] $Exit = 'exited') {
  $log = [Collections.Generic.List[string]]::new()
  $suspended = New-FakeSuspended -KillThrows:$KillThrows -Log $log
  $message = $null
  $result = $null
  try {
    $result = Resume-IsolatedSuspendedAppHost -Suspended $suspended -Job ([pscustomobject]@{}) `
      -Assign { param($J, $H) $log.Add("assign $($H.ProcessId)"); if ($AssignThrows) { throw 'job refused' } }.GetNewClosure() `
      -Watch { param($H) $log.Add("watch $($H.ProcessId)"); if ($WatchThrows) { throw 'no process' }; [pscustomobject]@{ Id = $H.ProcessId } }.GetNewClosure() `
      -WaitForExit { param($H) $log.Add("wait $($H.ProcessId)"); if ($Exit -eq 'throws') { throw 'wait failed' }; $Exit -eq 'exited' }.GetNewClosure()
  } catch {
    $message = $_.Exception.Message
  }
  [pscustomobject]@{ Result = $result; Message = $message; Log = $log.ToArray() -join ';' }
}
Assert-Holds '12e: assignment fails and Kill throws: the start refuses, keeps both errors, says the AppHost may remain suspended, and doesn''t wait' {
  $run = Invoke-FakeResume -AssignThrows -KillThrows
  $null -eq $run.Result -and $run.Log -ceq 'assign 4242;kill' -and
  $run.Message -match "couldn't join this launch's job" -and $run.Message -match 'job refused' -and
  $run.Message -match 'may remain suspended \(PID 4242\): .*access denied' -and $run.Message -notmatch 'it ended|termination was requested'
}
Assert-Holds '13e: assignment fails, Kill returns, and the same handle shows the exit: the start refuses and says it ended' {
  $run = Invoke-FakeResume -AssignThrows -Exit exited
  $null -eq $run.Result -and $run.Log -ceq 'assign 4242;kill;wait 4242' -and $run.Message -match 'job refused' -and
  $run.Message -match 'Cleanup: it ended \(PID 4242\)\.' -and $run.Message -notmatch 'may remain|termination was requested'
}
Assert-Holds '13e: assignment fails, Kill returns, but the exit isn''t confirmed in time: the start refuses and says only that termination was requested' {
  $run = Invoke-FakeResume -AssignThrows -Exit running
  $null -eq $run.Result -and $run.Log -ceq 'assign 4242;kill;wait 4242' -and
  $run.Message -match "Cleanup: termination was requested \(PID 4242\), but its exit wasn't confirmed\." -and $run.Message -notmatch 'it ended'
}
Assert-Holds '13e: a wait that throws confirms nothing: termination was requested' {
  $run = Invoke-FakeResume -AssignThrows -Exit throws
  $run.Message -match 'termination was requested \(PID 4242\)' -and $run.Message -notmatch 'it ended'
}
Assert-Holds '12e: watching fails after the assignment: the start refuses, never resumes, and asks only this handle to end it' {
  $run = Invoke-FakeResume -WatchThrows
  $null -eq $run.Result -and $run.Log -ceq 'assign 4242;watch 4242;kill;wait 4242' -and $run.Message -match 'no process' -and $run.Message -match 'it ended \(PID 4242\)'
}
Assert-Holds '12e: a start that joins the job resumes the AppHost, ends nothing, and waits on nothing' {
  $run = Invoke-FakeResume
  $null -eq $run.Message -and $run.Result.Id -eq 4242 -and $run.Log -ceq 'assign 4242;watch 4242;resume'
}
Assert-Holds '13e: the default wait is bounded and on the same handle, and Resume-IsolatedSuspendedAppHost''s only Kill is on that handle' {
  $text = Get-FunctionText 'Resume-IsolatedSuspendedAppHost'
  $text.Contains('[scriptblock] $WaitForExit = { param($Handle) $status = $null; $Handle.TryWaitForExit([TimeSpan]::FromSeconds(5), [ref] $status) }') -and
  $text.Contains('(& $WaitForExit $Suspended)') -and ([regex]::Matches($text, '\.Kill\(\)')).Count -eq 1 -and $text.Contains('$Suspended.Kill()')
}
Assert-Holds '11o: with a job, readiness reads the listeners once, pins only an Occupied read''s one listener, reads them again inside the pin, and passes the pin, $null otherwise' {
  $block = @($startAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$readOwnedEndpoint' }, $true))[0].Right.Extent.Text
  $listeners = $block.IndexOf('$listenerRead = Read-IsolatedTcpListeners -Port $port')
  $ids = $block.IndexOf('$listenerProcessIds = $listenerRead.ProcessIds')
  $unknown = $block.IndexOf('$membership.Pinned = $null')
  $one = $block.IndexOf('$candidate = Get-IsolatedPinCandidate -Read $listenerRead')
  $pin = $block.IndexOf('$membership.Pinned = Get-IsolatedPinnedListener -Job $Job -ProcessId $candidate -ReadListeners { (Read-IsolatedTcpListeners -Port $port).ProcessIds }')
  $verdict = $block.IndexOf('Test-IsolatedEndpointOwned')
  $listeners -ge 0 -and $listeners -lt $ids -and $ids -lt $unknown -and $unknown -lt $one -and $one -lt $pin -and $pin -lt $verdict -and
  $block -match 'if \(\$null -ne \$candidate\) \{' -and $block -match '-ListenerProcessIds \$listenerProcessIds @membership'
}

# ----- 13. Round 5: every caller decides on the read's state; only the expected no-match error is Free -----

$freeQuery = { param($Port) [pscustomobject]@{ Rows = @(); Errors = @($noMatch) } }.GetNewClosure()
$occupiedQuery = { param($Port) [pscustomobject]@{ Rows = @((New-ListenerRow 104)); Errors = @() } }.GetNewClosure()
$errorQuery = { param($Port) [pscustomobject]@{ Rows = @(); Errors = @((New-ReadError 'ReadError')) } }.GetNewClosure()

# The recorded-port caller: the plan the launcher acts on, from the same read it takes.
Assert-Holds '13a: a free recorded port keeps the address file, as before' {
  $plan = Get-IsolatedRecordedPortPlan -Port 50080 -Read (Read-IsolatedTcpListeners -Port 50080 -Query $freeQuery)
  $plan.KeepAddress -and $plan.Message -match 'bind port 50080 again'
}
Assert-Holds '13a: an occupied recorded port drops the address file, as before' {
  $plan = Get-IsolatedRecordedPortPlan -Port 50080 -Read (Read-IsolatedTcpListeners -Port 50080 -Query $occupiedQuery)
  -not $plan.KeepAddress -and $plan.Message -match 'Another process now listens on port 50080'
}
Assert-FailsClosed '13a: a recorded port whose read failed is never treated as free' {
  (Get-IsolatedRecordedPortPlan -Port 50080 -Read (Read-IsolatedTcpListeners -Port 50080 -Query $errorQuery)).KeepAddress
}
Assert-Holds '13a: a recorded port whose read failed says so' { (Get-IsolatedRecordedPortPlan -Port 50080 -Read (Read-IsolatedTcpListeners -Port 50080 -Query $errorQuery)).Message -match "couldn't be read" }

# The readiness caller: the ids it passes on, and the one listener it pins.
Assert-Holds '13b: a free port reaches readiness as nothing listening, and nothing is pinned' {
  $read = Read-IsolatedTcpListeners -Port 50080 -Query $freeQuery
  $verdict = Test-IsolatedEndpointOwned -RunId $runId -State $state -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $liveShape -ListenerProcessIds $read.ProcessIds -Pinned $null
  $null -eq (Get-IsolatedPinCandidate -Read $read) -and -not $verdict.Owned -and $verdict.Reason -match 'nothing listens'
}
Assert-Holds '13b: an occupied port pins its one listener, which readiness then trusts with a matching pin' {
  $read = Read-IsolatedTcpListeners -Port 50080 -Query $occupiedQuery
  (Get-IsolatedPinCandidate -Read $read) -eq 104 -and (Test-PinOwned $liveShape $read.ProcessIds (New-Pin))
}
Assert-Holds '13b: an error read pins nothing and readiness calls it unknown' {
  $read = Read-IsolatedTcpListeners -Port 50080 -Query $errorQuery
  $verdict = Test-IsolatedEndpointOwned -RunId $runId -State $state -Address $address -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt `
    -ProcessTable $liveShape -ListenerProcessIds $read.ProcessIds -Pinned $null
  $null -eq (Get-IsolatedPinCandidate -Read $read) -and -not $verdict.Owned -and $verdict.Reason -match 'unknown'
}
Assert-Holds '13b: two listeners pin nothing' { $null -eq (Get-IsolatedPinCandidate -Read ([pscustomobject]@{ State = 'Occupied'; ProcessIds = [int[]] @(104, 400) })) }
Assert-FailsClosed '13b: a free read inside the pin is never a listener' {
  $pin = Get-IsolatedPinnedListener -Job ([pscustomobject]@{}) -ProcessId 104 -ReadListeners { (Read-IsolatedTcpListeners -Port 50080 -Query $freeQuery).ProcessIds }.GetNewClosure() `
    -Open { param($Id) [pscustomobject]@{ Name = 'fake-handle' } } -ReadCreation { param($H) $t0.AddMinutes(3).Ticks }.GetNewClosure() `
    -TestInJob { param($H, $J) $true } -TestRunning { param($H) $true } -Close { param($H) }
  Test-PinOwned $liveShape @(104) $pin
}

# Only Get-NetTCPConnection's own no-match error is Free.
Assert-Holds '13c: the no-match error for either filter is Free' {
  (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'CmdletizationQuery_NotFound_LocalPort,Get-NetTCPConnection')).State -ceq 'Free' -and
  (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'CmdletizationQuery_NotFound_State,Get-NetTCPConnection')).State -ceq 'Free'
}
Assert-Holds '13c: a different ObjectNotFound error, such as a missing command, is Unknown' {
  (Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'CommandNotFoundException'))) -and
  (Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'CmdletizationQuery_NotFound_LocalPort,Get-NetUDPEndpoint'))) -and
  (Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'Fake')))
}
Assert-Holds '13c: the no-match id in another category is Unknown' { Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ReadError' 'CmdletizationQuery_NotFound_LocalPort,Get-NetTCPConnection')) }
$unsuffixed = 'CmdletizationQuery_NotFound,Get-NetTCPConnection'
Assert-Holds '13c: the unsuffixed no-match id a two-filter query writes, with no rows and ObjectNotFound, is Free' {
  $read = Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' $unsuffixed)
  $read.State -ceq 'Free' -and @($read.ProcessIds).Count -eq 0
}
Assert-Holds '13c: the unsuffixed no-match id beside rows is Unknown' { Test-UnknownRead (Read-FakeListeners @(New-ListenerRow 104) @(New-ReadError 'ObjectNotFound' $unsuffixed)) }
Assert-Holds '13c: the unsuffixed no-match id in another category is Unknown' { Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ReadError' $unsuffixed)) }
Assert-Holds '13c: the unsuffixed no-match id for another command is Unknown' {
  (Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'CmdletizationQuery_NotFound,Get-NetUDPEndpoint'))) -and
  (Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' 'CmdletizationQuery_NotFound,Get-NetTCPConnectionX')))
}
Assert-Holds '13c: prefixed, extended, or differently cased variants of the unsuffixed id are Unknown' {
  @(
    "X$unsuffixed"
    "$unsuffixed,Extra"
    'CmdletizationQuery_NotFound_,Get-NetTCPConnection'
    'CmdletizationQuery_NotFound_RemotePort,Get-NetTCPConnection'
    'CmdletizationQuery_NotFoundX,Get-NetTCPConnection'
    'cmdletizationquery_notfound,get-nettcpconnection'
    "$unsuffixed "
  ) | ForEach-Object { Test-UnknownRead (Read-FakeListeners @() @(New-ReadError 'ObjectNotFound' $_)) } | Where-Object { -not $_ } | Measure-Object | ForEach-Object { $_.Count -eq 0 }
}
Assert-Holds '13c: the no-match error beside another error is Unknown' { Test-UnknownRead (Read-FakeListeners @() @($noMatch, (New-ReadError 'ObjectNotFound' 'Fake'))) }

# Every call site of the listener read, by source.
Assert-Holds '13d: the old helper is gone, and the launcher reads listeners at exactly three sites, each deciding on the read''s state' {
  $startText = [IO.File]::ReadAllText($startPath)
  $moduleText = [IO.File]::ReadAllText($modulePath)
  $calls = @($startAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Read-IsolatedTcpListeners' }, $true))
  # What each call's result goes into: an assignment, a property read, or the recorded-port plan.
  $texts = @($calls | ForEach-Object {
      $holder = $_.Parent.Parent
      if ($holder -is [System.Management.Automation.Language.ParenExpressionAst]) { $holder = $holder.Parent }
      $holder.Extent.Text
    })
  $startText -notmatch 'Get-TcpListenerProcessIds' -and $moduleText -notmatch 'Get-TcpListenerProcessIds' -and $calls.Count -eq 3 -and
  @($texts | Where-Object { $_ -ceq '$listenerRead = Read-IsolatedTcpListeners -Port $port' }).Count -eq 1 -and
  @($texts | Where-Object { $_ -ceq '(Read-IsolatedTcpListeners -Port $port).ProcessIds' }).Count -eq 1 -and
  @($texts | Where-Object { $_ -ceq 'Get-IsolatedRecordedPortPlan -Port $recordedPort -Read (Read-IsolatedTcpListeners -Port $recordedPort)' }).Count -eq 1 -and
  $startText.Contains('$portPlan = Get-IsolatedRecordedPortPlan -Port $recordedPort -Read (Read-IsolatedTcpListeners -Port $recordedPort)') -and
  $startText -match '(?s)if \(\$portPlan\.KeepAddress\) \{\s+Write-Detail \$portPlan\.Message\s+\} else \{\s+Remove-Item -LiteralPath \$isolatedPaths\.AddressFile -Force' -and
  $startText -notmatch '@\(\s*Read-IsolatedTcpListeners'
}

# 14. The isolated auth preflight asks /authenticate/me through TestAuth, with a fake GET; nothing here sends a request.
$probeCalls = [Collections.Generic.List[object]]::new()
function New-FakeGet($Status, [string] $Content, [string] $Throw) {
  $calls = $probeCalls
  {
    param([string] $Uri, [hashtable] $Headers)
    $calls.Add([pscustomobject]@{ Uri = $Uri; User = $Headers['x-grace-user-id']; Names = @($Headers.Keys) })
    if ($Throw) { throw $Throw }
    [pscustomobject]@{ StatusCode = $Status; Content = $Content }
  }.GetNewClosure()
}
# A genuine TestAuth Auth.Me answer to the probe's user-id-only request, as Grace writes it:
# - Auth.Me returns GraceReturnValue.Create of AuthInfo (Auth.Server.fs:92-112, Common.Types.fs:1098-1112), so the
#   envelope is ReturnValue, EventTime, CorrelationId, and an empty Properties, and AuthInfo is GraceUserId, Claims, and
#   RawClaims (Auth.Server.fs:25), all PascalCase: Grace sets no naming policy (Constants.Shared.fs:56).
# - Giraffe writes it with Constants.JsonSerializerOptions (Startup.Server.fs:2266-2267, Services.Server.fs:131), which
#   adds FSharp.SystemTextJson's converter, writing each (string * string) tuple as a two-string array, and NodaTime's,
#   writing EventTime as an ISO-8601 UTC Instant (Constants.Shared.fs:45-63).
# - TestAuth adds only grace_user_id for a request with no x-grace-claims or x-grace-groups header (TestAuth.Server.fs:39-61),
#   and the claims transformation adds no user id beside it (ClaimMapping.Server.fs:35-44), so the effective claims are
#   empty and RawClaims holds that one claim.
function New-MeBody([string] $UserId, [string] $ClaimUserId = $UserId) {
  $user = ConvertTo-Json -InputObject $UserId
  $claimUser = ConvertTo-Json -InputObject $ClaimUserId
  @"
{
  "ReturnValue": {
    "GraceUserId": $user,
    "Claims": [],
    "RawClaims": [
      [
        "grace_user_id",
        $claimUser
      ]
    ]
  },
  "EventTime": "2026-12-10T15:04:05.1234567Z",
  "CorrelationId": "0HNBQ3C9T1V2M:00000001",
  "Properties": {}
}
"@.Replace("`r`n", "`n")
}
# The genuine answer with one fragment replaced; throws if the fragment isn't there, so no case silently tests the good body.
function Edit-MeBody([string] $Old, [string] $New) {
  $Old = $Old.Replace("`r`n", "`n"); $New = $New.Replace("`r`n", "`n")
  if (-not $goodBody.Contains($Old)) { throw "fixture fragment not found: $Old" }
  $goodBody.Replace($Old, $New)
}
$probeUri = 'http://127.0.0.1:55221'
$goodBody = New-MeBody 'test-admin'
# The probe's arguments for an isolated stack at its owned endpoint; each case overrides what it needs.
function Get-ProbeArgs([hashtable] $Override = @{}) {
  $arguments = @{ Isolated = $true; GraceServerUri = $probeUri; OwnedServerUri = $probeUri; BootstrapUserId = 'test-admin' }
  foreach ($key in $Override.Keys) { $arguments[$key] = $Override[$key] }
  $arguments
}

Assert-Holds '14a: a 200 Auth.Me envelope for exactly the bootstrap user passes, with one TestAuth GET to /authenticate/me' {
  $probeCalls.Clear()
  $arguments = Get-ProbeArgs
  Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet 200 $goodBody)
  $probeCalls.Count -eq 1 -and $probeCalls[0].Uri -ceq "$probeUri/authenticate/me" -and $probeCalls[0].User -ceq 'test-admin' -and
  @($probeCalls[0].Names).Count -eq 1
}
Assert-Holds '14a: localhost and [::1] are local addresses too' {
  foreach ($address in 'http://localhost:55221', 'http://[::1]:55221/') {
    $arguments = Get-ProbeArgs @{ GraceServerUri = $address; OwnedServerUri = $address }
    Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet 200 $goodBody)
  }
  $true
}

# Each invalid input refuses, and, as its own case, sends no request.
$invalidInputs = [ordered]@{
  'not an isolated launch'                       = @{ Isolated = $false }
  '-SkipAuthProbe with -Isolated'                = @{ SkipAuthProbe = $true }
  'no owned endpoint'                            = @{ OwnedServerUri = $null }
  'an empty owned endpoint'                      = @{ OwnedServerUri = '' }
  'an endpoint the stack does not own'           = @{ OwnedServerUri = 'http://127.0.0.1:55222' }
  'an owned endpoint differing only by a slash'  = @{ GraceServerUri = "$probeUri/" }
  'an https endpoint'                            = @{ GraceServerUri = 'https://127.0.0.1:55221'; OwnedServerUri = 'https://127.0.0.1:55221' }
  'a remote host'                                = @{ GraceServerUri = 'http://example.com:55221'; OwnedServerUri = 'http://example.com:55221' }
  'a private address'                            = @{ GraceServerUri = 'http://10.0.0.5:55221'; OwnedServerUri = 'http://10.0.0.5:55221' }
  'the any address'                              = @{ GraceServerUri = 'http://0.0.0.0:55221'; OwnedServerUri = 'http://0.0.0.0:55221' }
  'a path'                                       = @{ GraceServerUri = 'http://127.0.0.1:55221/grace'; OwnedServerUri = 'http://127.0.0.1:55221/grace' }
  'a query'                                      = @{ GraceServerUri = 'http://127.0.0.1:55221/?x=1'; OwnedServerUri = 'http://127.0.0.1:55221/?x=1' }
  'user info'                                    = @{ GraceServerUri = 'http://user@127.0.0.1:55221'; OwnedServerUri = 'http://user@127.0.0.1:55221' }
  'no scheme'                                    = @{ GraceServerUri = '127.0.0.1:55221'; OwnedServerUri = '127.0.0.1:55221' }
  'an empty endpoint'                            = @{ GraceServerUri = ''; OwnedServerUri = '' }
  'no expected identity'                         = @{ BootstrapUserId = $null }
  'a blank expected identity'                    = @{ BootstrapUserId = ' ' }
}
foreach ($case in $invalidInputs.GetEnumerator()) {
  $arguments = Get-ProbeArgs $case.Value
  $get = New-FakeGet 200 $goodBody
  Assert-FailsClosed "14b: $($case.Key) refuses" { Invoke-IsolatedTestAuthProbe @arguments -Get $get; $true }.GetNewClosure()
  Assert-Holds "14b: $($case.Key) sends no request" {
    $probeCalls.Clear()
    try { Invoke-IsolatedTestAuthProbe @arguments -Get $get } catch { }
    $probeCalls.Count -eq 0
  }.GetNewClosure()
}

# Each bad first response refuses; the fake answers once, so nothing is followed.
$badResponses = [ordered]@{
  'a 302 redirect'                                  = @(302, '')
  'a 307 redirect carrying a good body'             = @(307, $goodBody)
  'a 401'                                           = @(401, '')
  'a 204'                                           = @(204, $goodBody)
  'a 500'                                           = @(500, $goodBody)
  'no status'                                       = @($null, $goodBody)
  'an unauthenticated error body'                   = @(200, '{"Error":"Authentication required.","CorrelationId":"c"}')
  'a null ReturnValue'                              = @(200, '{"ReturnValue":null}')
  'an empty ReturnValue'                            = @(200, '{"ReturnValue":{}}')
  'a different identity'                            = @(200, (New-MeBody 'someone-else'))
  'a differently cased identity'                    = @(200, (New-MeBody 'Test-Admin'))
  'a numeric identity'                              = @(200, (Edit-MeBody '"GraceUserId": "test-admin"' '"GraceUserId": 1'))
  'only ReturnValue.GraceUserId'                    = @(200, '{"ReturnValue":{"GraceUserId":"test-admin"}}')
  'an envelope without RawClaims'                   = @(200, (Edit-MeBody "`"Claims`": [],`n    `"RawClaims`": [`n      [`n        `"grace_user_id`",`n        `"test-admin`"`n      ]`n    ]" '"Claims": []'))
  'a raw user-id claim naming someone else'         = @(200, (New-MeBody 'test-admin' 'someone-else'))
  'a GraceUserId contradicting the raw claim'       = @(200, (New-MeBody 'someone-else' 'test-admin'))
  'no raw user-id claim'                            = @(200, (Edit-MeBody '"grace_user_id"' '"grace_claim"'))
  'a raw user-id claim type in another casing'      = @(200, (Edit-MeBody '"grace_user_id"' '"GRACE_USER_ID"'))
  'a second raw user-id claim'                      = @(200, (Edit-MeBody "      ]`n    ]" "      ],`n      [ `"grace_user_id`", `"someone-else`" ]`n    ]"))
  'a raw subject claim beside the user id'          = @(200, (Edit-MeBody "      ]`n    ]" "      ],`n      [ `"sub`", `"someone-else`" ]`n    ]"))
  'a raw claim as an Item1/Item2 object'            = @(200, ((Edit-MeBody '"RawClaims": [' '"RawClaims": [{"Item1": "grace_user_id", "Item2": "test-admin"}') -replace '(?s)\}\s*\[\s*"grace_user_id",\s*"test-admin"\s*\]', '}'))
  'a raw claim with a third element'                = @(200, (Edit-MeBody '"test-admin"
      ]' '"test-admin", "extra"
      ]'))
  'effective claims for a request that sent none'   = @(200, (Edit-MeBody '"Claims": []' '"Claims": [ "grace_claim" ]'))
  'an identity in Properties'                       = @(200, (Edit-MeBody '"Properties": {}' '"Properties": { "GraceUserId": "someone-else" }'))
  'an EventTime that is not an Instant'             = @(200, (Edit-MeBody '"2026-12-10T15:04:05.1234567Z"' '"yesterday"'))
  'no CorrelationId'                                = @(200, (Edit-MeBody '"CorrelationId": "0HNBQ3C9T1V2M:00000001",' ''))
  'an extra envelope property'                      = @(200, (Edit-MeBody '"Properties": {}' '"Properties": {}, "UserId": "someone-else"'))

  'a body that is not JSON'                         = @(200, '<html>ok</html>')
  'a JSON array'                                    = @(200, "[$goodBody]")
  'a lower-case envelope'                           = @(200, '{"returnValue":{"GraceUserId":"test-admin"}}')
  'a lower-case identity'                           = @(200, '{"ReturnValue":{"graceUserId":"test-admin"}}')
  'a repeated envelope'                             = @(200, '{"ReturnValue":{"GraceUserId":"test-admin"},"ReturnValue":{"GraceUserId":"test-admin"}}')
  'an envelope repeated under another casing'       = @(200, '{"ReturnValue":{"GraceUserId":"test-admin"},"returnvalue":{"GraceUserId":"other"}}')
  'a repeated identity'                             = @(200, '{"ReturnValue":{"GraceUserId":"other","GraceUserId":"test-admin"}}')
  'an identity repeated under another casing'       = @(200, '{"ReturnValue":{"GraceUserId":"test-admin","graceuserid":"other"}}')
  'a second identity property'                      = @(200, '{"ReturnValue":{"GraceUserId":"test-admin","UserId":"other"}}')
  'an identity property beside the envelope'        = @(200, '{"GraceUserId":"other","ReturnValue":{"GraceUserId":"test-admin"}}')
  'a subject beside the identity'                   = @(200, '{"ReturnValue":{"GraceUserId":"test-admin","sub":"other"}}')
  'a repeated key deeper in the answer'             = @(200, (Edit-MeBody '"Properties": {}' '"Properties": { "a": 1, "A": 2 }'))
}
foreach ($case in $badResponses.GetEnumerator()) {
  $arguments = Get-ProbeArgs
  $get = New-FakeGet $case.Value[0] $case.Value[1]
  Assert-FailsClosed "14c: $($case.Key) refuses" { Invoke-IsolatedTestAuthProbe @arguments -Get $get; $true }.GetNewClosure()
}
# Identities compare ordinally: precomposed e-acute (U+00E9) and e with a combining acute (U+0065 U+0301) differ.
$precomposed = "r$([char]0xE9)ne"
$decomposed = "r$([char]0x65)$([char]0x301)ne"
Assert-Holds '14c: a precomposed user matches the same precomposed answer (control)' {
  $arguments = Get-ProbeArgs @{ BootstrapUserId = $precomposed }
  Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet 200 (New-MeBody $precomposed)); $true
}
Assert-Holds '14c: the culture-aware comparison PowerShell''s -eq uses would call the two forms equal' { $precomposed -eq $decomposed -and -not [StringComparer]::Ordinal.Equals($precomposed, $decomposed) }
Assert-FailsClosed '14c: a precomposed user refuses a decomposed answer' {
  $arguments = Get-ProbeArgs @{ BootstrapUserId = $precomposed }
  Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet 200 (New-MeBody $decomposed)); $true
}
Assert-FailsClosed '14c: a decomposed user refuses a precomposed answer' {
  $arguments = Get-ProbeArgs @{ BootstrapUserId = $decomposed }
  Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet 200 (New-MeBody $precomposed)); $true
}
Assert-FailsClosed '14c: a precomposed GraceUserId with a decomposed raw claim refuses' {
  $arguments = Get-ProbeArgs @{ BootstrapUserId = $precomposed }
  Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet 200 (New-MeBody $precomposed $decomposed)); $true
}
Assert-Holds '14c: the body check compares identities only through StringComparer.Ordinal' {
  $bodyText = Get-FunctionText 'Test-IsolatedAuthMeBody'
  $bodyText -notmatch '-c?eq \$UserId|\$UserId -c?eq|GetString\(\) -c?eq' -and ([regex]::Matches($bodyText, '\$ordinal\.Equals\(')).Count -ge 4
}
Assert-FailsClosed '14c: a failed request (connection refused) refuses' {
  $arguments = Get-ProbeArgs
  Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet $null '' 'No connection could be made.'); $true
}
Assert-Holds '14c: a refused response was asked for exactly once' {
  $probeCalls.Clear()
  $arguments = Get-ProbeArgs
  try { Invoke-IsolatedTestAuthProbe @arguments -Get (New-FakeGet 302 '') } catch { }
  $probeCalls.Count -eq 1
}

# By source: the real GET follows no redirect, uses no proxy, and hands back the first response it gets.
Assert-Holds '14d: the default GET sets -MaximumRedirection 0, -NoProxy, and -SkipHttpErrorCheck' {
  $probeAst = @($moduleAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-IsolatedTestAuthProbe' }, $true))[0]
  $default = @($probeAst.Body.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'Get' })[0].DefaultValue.Extent.Text
  $requests = @($probeAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -in 'Invoke-WebRequest', 'Invoke-RestMethod' }, $true))
  $requests.Count -eq 1 -and $default -cmatch '-MaximumRedirection 0 ' -and $default -cmatch '-NoProxy ' -and $default -cmatch '-SkipHttpErrorCheck' -and
  $requests[0].Extent.Text -cmatch '^Invoke-WebRequest -Method Get -Uri \$Uri -Headers \$Headers -TimeoutSec 10 -MaximumRedirection 0 -NoProxy -SkipHttpErrorCheck$'
}
Assert-Holds '14d: the TestAuth probe never names oidc/config and sends only the x-grace-user-id header' {
  $probeText = Get-FunctionText 'Invoke-IsolatedTestAuthProbe'
  $probeText -notmatch 'oidc/config' -and $probeText -cmatch "@\{ 'x-grace-user-id' = \`$BootstrapUserId \}" -and $probeText -notmatch 'Authorization'
}

# By source: -Isolated refuses -SkipAuthProbe up front, the probe runs unconditionally before the PAT request, and the
# default launch keeps its OIDC preflight and its -SkipAuthProbe handling.
Assert-Holds '14e: -Isolated with -SkipAuthProbe stops before any stack work' {
  $startText = [IO.File]::ReadAllText($startPath)
  $guard = $startText.IndexOf('if ($Isolated -and $SkipAuthProbe) {')
  $guard -gt 0 -and $guard -lt $startText.IndexOf('$logRoot = Join-Path $repoRoot ".grace/logs"') -and
  $startText.Substring($guard, 200) -cmatch '\{\s+throw "-SkipAuthProbe doesn''t apply with -Isolated'
}
Assert-Holds '14e: the isolated probe is unconditional, gets the owned endpoint read just before it, and precedes the PAT request' {
  $startText = [IO.File]::ReadAllText($startPath)
  $probeCallSites = @($startAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -in 'Invoke-AuthProbe', 'Invoke-IsolatedTestAuthProbe' }, $true))
  $isolatedCall = @($probeCallSites | Where-Object { $_.GetCommandName() -eq 'Invoke-IsolatedTestAuthProbe' })
  $ancestorIfs = 0
  if ($isolatedCall.Count -eq 1) {
    $node = $isolatedCall[0].Parent
    while ($null -ne $node) { if ($node -is [System.Management.Automation.Language.IfStatementAst] -and @($node.Clauses | Where-Object { $_.Item1.Extent.Text -match 'SkipAuthProbe' }).Count -gt 0) { $ancestorIfs++ }; $node = $node.Parent }
  }
  $probeAt = $startText.IndexOf('Invoke-IsolatedTestAuthProbe -Isolated:$Isolated')
  $probeCallSites.Count -eq 2 -and $isolatedCall.Count -eq 1 -and $ancestorIfs -eq 0 -and
  $isolatedCall[0].Extent.Text -ceq 'Invoke-IsolatedTestAuthProbe -Isolated:$Isolated -SkipAuthProbe:$SkipAuthProbe -GraceServerUri $isolatedServerUri -OwnedServerUri $probeOwnedUri -BootstrapUserId $bootstrap.UserId' -and
  $startText -match '(?s)\$probeOwnedUri = & \$readOwnedEndpoint \$probeState \(& \$readUtc \$probeState\.StartedAtUtc\) \$runJob\s+Invoke-IsolatedTestAuthProbe -Isolated' -and
  $probeAt -gt 0 -and $probeAt -lt $startText.IndexOf('Invoke-TokenBootstrap -GraceServerUri $isolatedServerUri') -and
  $probeAt -lt $startText.IndexOf('Publish-IsolatedCliAccess -Paths $isolatedPaths')
}
Assert-Holds '14e: the default launch keeps Invoke-AuthProbe with oidc/config behind its own -SkipAuthProbe' {
  $startText = [IO.File]::ReadAllText($startPath)
  $authProbe = @($startAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-AuthProbe' }, $true))
  $authProbe.Count -eq 1 -and $authProbe[0].Extent.Text.Contains('$oidcConfigUri = "$GraceServerUri/authenticate/oidc/config"') -and
  $startText -match '(?s)if \(-not \$SkipAuthProbe\) \{\s+Invoke-AuthProbe -GraceServerUri \$GraceServerUri -BootstrapUserId \$resolvedBootstrapUserId\s+\} else \{\s+Write-Step "Auth readiness probe skipped by request \(-SkipAuthProbe\)\."'
}
# 15. Each gate CLI run gets a Grace configuration in its scratch folder before any owner command. The gate writes it
# itself: no CLI runs for it, since every CLI run creates the user's ~/.grace/userconfig.json as it exits.
Import-Module (Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1') -Force
$repoSrc = Join-Path $PSScriptRoot '../../src'
$configurationSource = [IO.File]::ReadAllText((Join-Path $repoSrc 'Grace.Shared/Client/Configuration.Shared.fs'))
$constantsSource = [IO.File]::ReadAllText((Join-Path $repoSrc 'Grace.Shared/Constants.Shared.fs'))
$stackUri = 'http://127.0.0.1:55221'
$secretNamePattern = '(?i)(token|pat\b|secret|password|key|connectionstring|credential)'

# What the CLI would load, derived from its source alone: GraceConfiguration's members (Configuration.Shared.fs:23-71),
# less the JsonIgnore ones, the ones the loader derives from the file's location (populateConfigurationPaths), the
# empty Guid ids Grace's serializer never writes (WhenWritingDefault), and the default themes. Each kept member's JSON
# kind and value come from its initializer.
$classStart = $configurationSource.IndexOf('type GraceConfiguration() =')
$classText = $configurationSource.Substring($classStart, $configurationSource.IndexOf('override this.ToString() = serialize this', $classStart) - $classStart)
$members = [ordered]@{}
foreach ($match in [regex]::Matches($classText, '(?m)^(\s*\[<JsonIgnore[^\n]*\]\s*\n)?\s*member val public (\w+)(?:\s*:\s*\w+)? = (.+?) with get, set')) {
  $members[$match.Groups[2].Value] = [pscustomobject]@{ Initializer = $match.Groups[3].Value.Trim(); Ignored = $match.Groups[1].Success }
}
$populateStart = $configurationSource.IndexOf('let private populateConfigurationPaths')
$populateText = $configurationSource.Substring($populateStart, $configurationSource.IndexOf('let private populateDerivedFields') - $populateStart)
$derived = @([regex]::Matches($populateText, 'graceConfiguration\.(\w+) <-') | ForEach-Object { $_.Groups[1].Value })
$configurationVersion = [regex]::Match($constantsSource, 'let CurrentConfigurationVersion = "([^"]*)"').Groups[1].Value
<# The expected JSON for one initializer, as Grace's serializer writes it, as kind and compact JSON. #>
function Get-ExpectedConfigValue([string] $Name, [string] $Initializer, [string] $Directory, [string] $ServerUri) {
  switch -CaseSensitive -Regex ($Initializer) {
    '^(\w+ )?String\.Empty$' { return 'String', '""' }
    '^\[\| String\.Empty \|\]$' { return 'Array', '[""]' }
    '^LineEndings\.(\w+)\.ToString\(\)$' { return 'String', (ConvertTo-Json -Compress $Matches[1]) }
    # A fieldless union case, its tag in camelCase (Constants.Shared.fs: WithUnionTagNamingPolicy, UnwrapFieldlessTags).
    '^ObjectStorageProvider\.(\w)(\w*)$' { return 'String', (ConvertTo-Json -Compress ($Matches[1].ToLowerInvariant() + $Matches[2])) }
    '^Constants\.CurrentConfigurationVersion$' { return 'String', (ConvertTo-Json -Compress $configurationVersion) }
    '^normalizeFilePath Environment\.CurrentDirectory$' { return 'String', (ConvertTo-Json -Compress ([IO.Path]::GetFullPath($Directory).Replace('\', '/'))) }
    '^@"http' { if ($Name -ceq 'ServerUri') { return 'String', (ConvertTo-Json -Compress $ServerUri) } }
  }
  return '<unmapped>', $Initializer
}
<# The members the configuration must hold, each with its expected kind and compact JSON, in source order. #>
function Get-ExpectedConfig([string] $Directory, [string] $ServerUri) {
  $expected = [ordered]@{}
  foreach ($name in $members.Keys) {
    $member = $members[$name]
    if ($member.Ignored -or $derived -ccontains $name -or $member.Initializer -cmatch '^\w+Id\.Empty$' -or $member.Initializer -ceq '[| Theme.DefaultTheme |]') { continue }
    $kind, $json = Get-ExpectedConfigValue $name $member.Initializer $Directory $ServerUri
    $expected[$name] = [pscustomobject]@{ Kind = $kind; Json = $json }
  }
  return $expected
}
<# The members of a configuration's JSON that differ from the source's expectation by name, kind, or value. #>
function Compare-ConfigJson([string] $Json, [string] $Directory, [string] $ServerUri) {
  $node = $null
  try { $node = [Text.Json.Nodes.JsonNode]::Parse($Json) } catch { return , @('<not JSON>') }
  if ($null -eq $node -or $node.GetValueKind() -ne [Text.Json.JsonValueKind]::Object) { return , @('<not an object>') }
  $expected = Get-ExpectedConfig $Directory $ServerUri
  # Member names compare ordinally: PowerShell's own dictionaries ignore case, and would take prefetch for Prefetch.
  $expectedNames = [Collections.Generic.HashSet[string]]::new([string[]] @($expected.Keys), [StringComparer]::Ordinal)
  $actual = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
  $actualNames = [Collections.Generic.List[string]]::new()
  foreach ($property in $node.AsObject()) { $actual[$property.Key] = $property.Value; $actualNames.Add($property.Key) }
  $wrong = [Collections.Generic.List[string]]::new()
  foreach ($name in $actualNames) { if (-not $expectedNames.Contains($name)) { $wrong.Add("$name (unexpected)") } }
  foreach ($name in $expectedNames) {
    if (-not $actual.ContainsKey($name)) { $wrong.Add("$name (missing)"); continue }
    $value = $actual[$name]
    $kind = if ($null -eq $value) { 'Null' } else { [string] $value.GetValueKind() }
    $json = if ($null -eq $value) { 'null' } else { $value.ToJsonString() }
    if ($kind -cne $expected[$name].Kind -or $json -cne $expected[$name].Json) { $wrong.Add("$name ($kind $json)") }
  }
  return , $wrong.ToArray()
}

# A synthetic sandbox: a parent folder holding the scratch folder, a sibling folder, and a file of its own. A snapshot
# records every file and folder under the parent, with each file's length, write time, and hash.
function New-ConfigSandbox([string] $Name) {
  $parent = Join-Path $scratch $Name
  # Each case gets its own sandbox, starting with no configuration.
  if (Test-Path -LiteralPath $parent) { throw "The sandbox $Name already exists." }
  $work = Join-Path $parent 'cli-wt-0000000000aa'
  $null = New-Item -ItemType Directory -Path $work, (Join-Path $parent 'sibling') -Force
  [IO.File]::WriteAllText((Join-Path $parent 'parent.txt'), 'parent')
  [IO.File]::WriteAllText((Join-Path (Join-Path $parent 'sibling') 'sibling.txt'), 'sibling')
  [IO.File]::WriteAllText((Join-Path $work 'existing.txt'), 'existing')
  return [pscustomobject]@{ Parent = $parent; Work = $work; Config = Join-Path (Join-Path $work '.grace') 'graceconfig.json' }
}
function Get-TreeSnapshot([string] $Root) {
  $snapshot = @{}
  foreach ($item in @(Get-ChildItem -LiteralPath $Root -Recurse -Force)) {
    $snapshot[$item.FullName] = if ($item.PSIsContainer) { 'folder' } else {
      "$($item.Length) $($item.LastWriteTimeUtc.Ticks) $((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)"
    }
  }
  return $snapshot
}
<# Every path under the parent that a run added, removed, or changed. #>
function Compare-TreeSnapshot($Before, $After) {
  $paths = @(@($Before.Keys) + @($After.Keys) | Sort-Object -Unique)
  return , @($paths | Where-Object { -not $Before.ContainsKey($_) -or -not $After.ContainsKey($_) -or $Before[$_] -cne $After[$_] } | ForEach-Object {
      $state = if (-not $Before.ContainsKey($_)) { 'added' } elseif (-not $After.ContainsKey($_)) { 'removed' } else { 'changed' }
      "$state $_"
    })
}
<# Runs a writer in a fresh sandbox and returns what changed under the parent. #>
function Invoke-InConfigSandbox([string] $Name, [scriptblock] $Writer) {
  $box = New-ConfigSandbox $Name
  $before = Get-TreeSnapshot $box.Parent
  $null = & $Writer $box.Work
  return [pscustomobject]@{ Box = $box; Changes = Compare-TreeSnapshot $before (Get-TreeSnapshot $box.Parent) }
}
<# Whether a sandbox run's only change is the scratch folder's new .grace folder and its one configuration file. #>
function Test-OnlyConfigAdded($Run) {
  $want = @("added $(Join-Path $Run.Box.Work '.grace')", "added $($Run.Box.Config)")
  ($Run.Changes -join "`n") -ceq ($want -join "`n")
}
$realWriter = { param($Work) Initialize-GateCliConfig -Directory $Work -ServerUri $stackUri }

Assert-Holds '15a: the source fixture found GraceConfiguration''s members, its derived paths, and the configuration version' {
  $members.Count -eq 28 -and ($derived -join ',') -ceq 'RootDirectory,GraceDirectory,ObjectDirectory,GraceStatusFile,GraceObjectCacheFile,DirectoryVersionCache,ConfigurationDirectory' -and
  $configurationVersion -ceq '0.1' -and $members['Prefetch'].Initializer -ceq '[| String.Empty |]' -and
  $constantsSource.Contains('JsonSerializerOptions.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingDefault') -and
  $constantsSource.Contains('.WithUnionTagNamingPolicy(JsonNamingPolicy.CamelCase)') -and $constantsSource.Contains('||| JsonUnionEncoding.UnwrapFieldlessTags') -and
  $constantsSource.Contains('//JsonSerializerOptions.PropertyNamingPolicy <- JsonNamingPolicy.CamelCase')
}
Assert-Holds '15a: every expected member maps from its initializer to a JSON kind and value' {
  $expected = Get-ExpectedConfig 'C:\scratch\x' $stackUri
  $expected.Count -eq 12 -and @($expected.Values | Where-Object { $_.Kind -ceq '<unmapped>' }).Count -eq 0 -and
  $expected['Prefetch'].Kind -ceq 'Array' -and $expected['Prefetch'].Json -ceq '[""]' -and $expected['ObjectStorageProvider'].Json -ceq '"unknown"'
}

# What the writer actually writes, against the source's expectation: the whole key set, each value's JSON kind, and
# each value.
$written = Invoke-InConfigSandbox 'config-written' $realWriter
$writtenJson = [IO.File]::ReadAllText($written.Box.Config)
Assert-Holds '15b: the written file has exactly the expected members, each of the expected JSON kind and value' {
  $wrong = Compare-ConfigJson $writtenJson $written.Box.Work $stackUri
  $wrong.Count -eq 0
}
<# The written configuration with one member replaced or removed, as a writer that got it wrong would write it. #>
function Edit-WrittenConfig([string] $Name, $Json, [string] $RenameTo = '') {
  $object = [Text.Json.Nodes.JsonNode]::Parse($writtenJson).AsObject()
  if ($RenameTo -ne '') { $value = $object[$Name]; $null = $object.Remove($Name); $object[$RenameTo] = $value }
  elseif ($null -eq $Json) { $null = $object.Remove($Name) } else { $object[$Name] = [Text.Json.Nodes.JsonNode]::Parse($Json) }
  return $object.ToJsonString()
}
$wrongConfigs = [ordered]@{
  'Prefetch as an empty string'        = Edit-WrittenConfig 'Prefetch' '""'
  'Prefetch as an empty array'         = Edit-WrittenConfig 'Prefetch' '[]'
  'Prefetch holding a number'          = Edit-WrittenConfig 'Prefetch' '[0]'
  'ProgramVersion as a number'         = Edit-WrittenConfig 'ProgramVersion' '0.1'
  'OwnerName as null'                  = Edit-WrittenConfig 'OwnerName' 'null'
  'ObjectStorageProvider as Unknown'   = Edit-WrittenConfig 'ObjectStorageProvider' '"Unknown"'
  'ServerUri for another stack'        = Edit-WrittenConfig 'ServerUri' '"http://127.0.0.1:5000"'
  'no ConfigurationVersion'            = Edit-WrittenConfig 'ConfigurationVersion' $null
  'an extra OwnerId'                   = Edit-WrittenConfig 'OwnerId' '"00000000-0000-0000-0000-000000000000"'
  'a derived RootDirectory'            = Edit-WrittenConfig 'RootDirectory' '"C:\\scratch"'
  'an array, not an object'            = '[]'
  'Prefetch named prefetch'            = Edit-WrittenConfig 'Prefetch' $null -RenameTo 'prefetch'
  'ServerUri named serverUri'          = Edit-WrittenConfig 'ServerUri' $null -RenameTo 'serverUri'
  'Prefetch beside a soft-hyphened Pre-fetch' = Edit-WrittenConfig "Pre$([char] 0xAD)fetch" '[""]'
}
foreach ($case in $wrongConfigs.GetEnumerator()) {
  $json = $case.Value; $work = $written.Box.Work
  Assert-FailsClosed "15b: a configuration with $($case.Key) is refused" { (Compare-ConfigJson $json $work $stackUri).Count -eq 0 }.GetNewClosure()
}
Assert-Holds '15b: the configuration names no secret field and holds no PAT or key' {
  @(([Text.Json.Nodes.JsonNode]::Parse($writtenJson)).AsObject() | ForEach-Object Key | Where-Object { $_ -match $secretNamePattern }).Count -eq 0 -and
  $writtenJson -notmatch 'grace-pat-|SharedAccessKey'
}

# What the writer does to the disk: in a sandbox, the only change under the parent is the one configuration file.
Assert-Holds '15c: in a sandbox, the writer adds only <scratch>/.grace/graceconfig.json; siblings and parent files are unchanged' { Test-OnlyConfigAdded $written }
Assert-Holds '15c: a later run in the same folder changes only that file, now pointed at the stack''s current endpoint' {
  $before = Get-TreeSnapshot $written.Box.Parent
  Start-Sleep -Milliseconds 20
  $null = Initialize-GateCliConfig -Directory $written.Box.Work -ServerUri 'http://127.0.0.1:55222'
  $changes = Compare-TreeSnapshot $before (Get-TreeSnapshot $written.Box.Parent)
  ($changes -join "`n") -ceq "changed $($written.Box.Config)" -and
  (Compare-ConfigJson ([IO.File]::ReadAllText($written.Box.Config)) $written.Box.Work 'http://127.0.0.1:55222').Count -eq 0
}
# Writers that would also touch the disk elsewhere, each in its own sandbox, each caught by the same sandbox check
# with its own stray change seen. Change names that change, relative to the sandbox's parent.
$strayWriters = [ordered]@{
  'a sibling file'          = @{ Change = 'added userconfig.json'; Writer = { param($Work) Initialize-GateCliConfig -Directory $Work -ServerUri $stackUri; [IO.File]::WriteAllText((Join-Path (Split-Path $Work) 'userconfig.json'), '{}') } }
  'a parent-level folder'   = @{ Change = 'added .grace'; Writer = { param($Work) Initialize-GateCliConfig -Directory $Work -ServerUri $stackUri; $null = New-Item -ItemType Directory -Path (Join-Path (Split-Path $Work) '.grace') } }
  'a changed sibling'       = @{ Change = 'changed sibling\sibling.txt'; Writer = { param($Work) Initialize-GateCliConfig -Directory $Work -ServerUri $stackUri; [IO.File]::AppendAllText((Join-Path (Join-Path (Split-Path $Work) 'sibling') 'sibling.txt'), 'x') } }
  'a removed scratch file'  = @{ Change = 'removed cli-wt-0000000000aa\existing.txt'; Writer = { param($Work) Initialize-GateCliConfig -Directory $Work -ServerUri $stackUri; [IO.File]::Delete((Join-Path $Work 'existing.txt')) } }
  'a second file in .grace' = @{ Change = 'added cli-wt-0000000000aa\.grace\history.jsonl'; Writer = { param($Work) Initialize-GateCliConfig -Directory $Work -ServerUri $stackUri; [IO.File]::WriteAllText((Join-Path (Join-Path $Work '.grace') 'history.jsonl'), '') } }
  'no configuration at all' = @{ Change = $null; Writer = { param($Work) } }
}
$strayIndex = 0
foreach ($case in $strayWriters.GetEnumerator()) {
  $strayIndex += 1
  $writer = $case.Value.Writer; $change = $case.Value.Change; $name = "config-stray-$strayIndex"
  Assert-Holds "15c: in its own sandbox, the check catches a writer that leaves $($case.Key), and sees that change" {
    $run = Invoke-InConfigSandbox $name $writer
    $seen = if ($null -eq $change) { $run.Changes.Count -eq 0 } else {
      $state, $relative = $change.Split(' ', 2)
      $run.Changes -ccontains "$state $(Join-Path $run.Box.Parent $relative)"
    }
    $seen -and -not (Test-OnlyConfigAdded $run)
  }.GetNewClosure()
}
Assert-Holds '15c: the stray writers ran in distinct sandboxes' { @(Get-ChildItem -LiteralPath $scratch -Directory -Filter 'config-stray-*').Count -eq $strayWriters.Count }
foreach ($bad in '', 'relative/path', 'ftp://127.0.0.1:55221', '127.0.0.1:55221') {
  $strayIndex += 1
  $name = "config-bad-$strayIndex"
  Assert-Holds "15c: the endpoint '$bad' refuses and writes nothing" {
    $box = New-ConfigSandbox $name
    $before = Get-TreeSnapshot $box.Parent
    $refused = try { $null = Initialize-GateCliConfig -Directory $box.Work -ServerUri $bad; $false } catch { $true }
    $refused -and (Compare-TreeSnapshot $before (Get-TreeSnapshot $box.Parent)).Count -eq 0
  }.GetNewClosure()
}

# By source: the gate's every CLI run goes through Invoke-Grace, which writes the configuration before it starts the
# command.
Assert-Holds '15d: Invoke-Grace writes the configuration before its one CLI run' {
  $invoke = @($liveAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-Grace' }, $true))
  if ($invoke.Count -ne 1) { return $false }
  $commands = @($invoke[0].Body.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true))
  $initialize = @($commands | Where-Object { $_.GetCommandName() -eq 'Initialize-GateCliConfig' })
  $starts = @($commands | Where-Object { $_.GetCommandName() -eq 'Start-Process' })
  $initialize.Count -eq 1 -and $starts.Count -eq 1 -and
  $initialize[0].Extent.Text -ceq 'Initialize-GateCliConfig -Directory $work -ServerUri $Access.Uri' -and
  $initialize[0].Extent.EndOffset -lt $starts[0].Extent.StartOffset -and $starts[0].Extent.Text -match '-WorkingDirectory \$work'
}
Assert-Holds '15d: every owner command and every run of a stack''s CLI goes through Invoke-Grace' {
  $ownerCalls = @($liveAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.ArrayLiteralAst] -and $n.Elements.Count -gt 0 -and $n.Elements[0].Extent.Text -ceq "'owner'" }, $true))
  $viaInvoke = @($ownerCalls | Where-Object { $p = $_.Parent; while ($null -ne $p -and $p -isnot [System.Management.Automation.Language.CommandAst]) { $p = $p.Parent }; $null -ne $p -and $p.GetCommandName() -eq 'Invoke-Grace' })
  $cliRuns = @($liveAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.Extent.Text -match '\$Stack\.Cli\b' }, $true))
  $outside = @($cliRuns | Where-Object { $p = $_.Parent; while ($null -ne $p -and -not ($p -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $p.Name -eq 'Invoke-Grace')) { $p = $p.Parent }; $null -eq $p })
  $ownerCalls.Count -ge 9 -and $viaInvoke.Count -eq $ownerCalls.Count -and $cliRuns.Count -eq 1 -and $outside.Count -eq 0
}
Assert-Holds '15d: the gate scans its scratch folders, configurations included, for PATs' {
  $invoke = @($liveAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-Grace' }, $true))[0].Extent.Text
  $scan = @($liveAst.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Assert-NoSecretInFiles' }, $true))[0].Extent.Text
  $invoke.Contains('$work = Join-Path $logRoot "cli-$($Stack.RunId)"') -and $scan.Contains('Get-ChildItem -LiteralPath $logRoot -Recurse -File -Force')
}

# 16. The gate's check that stack B's containers are gone reads each container, running or stopped, from a fake Docker:
# a failed read or a malformed record is never gone, and only an exact name counts.
$runB = 'wt-00000000000b'
$namesB = [string[]] (Get-IsolatedContainerNames -RunId $runB)
$idB = '0123456789ab'
<# A fake Docker query: each name's exit code and output records, no record when a name has none, or a throw. #>
function New-FakeContainerQuery([hashtable] $Lines = @{}, [hashtable] $ExitCodes = @{}, [string[]] $Throw = @()) {
  {
    param($Name)
    if ($Throw -ccontains $Name) { throw 'docker: command not found' }
    $code = if ($ExitCodes.ContainsKey($Name)) { $ExitCodes[$Name] } else { 0 }
    $records = if ($Lines.ContainsKey($Name)) { , @($Lines[$Name]) } else { , @() }
    [pscustomobject]@{ ExitCode = $code; Lines = $records }
  }.GetNewClosure()
}
function New-ContainerRow([string] $Name, [string] $State = 'running', [string] $Id = $idB) { "$Id`t$Name`t$State" }
function Read-FakeContainers([hashtable] $Lines = @{}, [hashtable] $ExitCodes = @{}, [string[]] $Throw = @()) {
  @(Read-GateContainers -Names $namesB -Query (New-FakeContainerQuery $Lines $ExitCodes $Throw))
}
$cosmosB = $namesB[0]
$malformedReason = "${cosmosB}: query failed, docker printed a record that does not parse"

Assert-Holds '16a: a successful query with no record for any name is gone' {
  $reads = Read-FakeContainers
  $gone = Get-GateContainersGone $reads
  @($reads | Where-Object Outcome -ceq 'Absent').Count -eq $namesB.Count -and $gone.Gone -and $gone.Detail -eq ''
}
Assert-Holds '16a: only valid containers with other names, which the name filter can also match, are gone' {
  $reads = Read-FakeContainers @{ $cosmosB = @((New-ContainerRow "$cosmosB-old"), (New-ContainerRow "x$cosmosB" 'exited')) }
  @($reads | Where-Object Outcome -ceq 'Absent').Count -eq $namesB.Count -and (Get-GateContainersGone $reads).Gone
}
foreach ($state in 'running', 'exited', 'created', 'paused', 'dead') {
  Assert-Holds "16b: a container present under its exact name, $state, isn't gone, and the detail gives only its id and state" {
    $reads = Read-FakeContainers @{ $cosmosB = @((New-ContainerRow "$cosmosB-old"), (New-ContainerRow $cosmosB $state)) }
    $gone = Get-GateContainersGone $reads
    $reads[0].Outcome -ceq 'Present' -and @($reads[0].Rows).Count -eq 1 -and $reads[0].Rows[0].Id -ceq $idB -and $reads[0].Rows[0].State -ceq $state -and
    -not $gone.Gone -and $gone.Detail -ceq "${cosmosB}: present, id $idB, state $state"
  }.GetNewClosure()
}
Assert-Holds '16c: a Docker query that exits non-zero is a failed read, not gone, and the detail gives the exit code' {
  $reads = Read-FakeContainers -ExitCodes @{ $cosmosB = 1 }
  $gone = Get-GateContainersGone $reads
  $reads[0].Outcome -ceq 'QueryFailed' -and $reads[0].ExitCode -eq 1 -and -not $gone.Gone -and $gone.Detail -ceq "${cosmosB}: query failed, docker exited with code 1"
}
Assert-Holds '16c: a Docker query that exits non-zero with no record is still a failed read' {
  $reads = Read-FakeContainers -ExitCodes @{ $cosmosB = 125 }
  $reads[0].Outcome -ceq 'QueryFailed' -and -not (Get-GateContainersGone $reads).Gone
}
Assert-Holds '16c: a query with no exit code is a failed read' {
  $reads = Read-FakeContainers -ExitCodes @{ $cosmosB = $null }
  $reads[0].Outcome -ceq 'QueryFailed' -and (Get-GateContainersGone $reads).Detail -ceq "${cosmosB}: query failed, docker gave no exit code"
}
Assert-Holds '16c: a bool exit code with no record is a failed read, not absent' {
  $reads = Read-FakeContainers -ExitCodes @{ $cosmosB = $false }
  $reads[0].Outcome -ceq 'QueryFailed' -and (Get-GateContainersGone $reads).Detail -ceq "${cosmosB}: query failed, docker gave no exit code"
}
Assert-Holds '16c: a result with no ExitCode property is a failed read, without throwing' {
  $reads = @(Read-GateContainers -Names $namesB -Query { param($Name) [pscustomobject]@{ Lines = @() } })
  @($reads | Where-Object Outcome -ceq 'QueryFailed').Count -eq $namesB.Count -and (Get-GateContainersGone $reads).Detail.StartsWith("${cosmosB}: query failed, docker gave no exit code")
}
Assert-Holds '16c: a Docker that cannot be run is a failed read, not gone' {
  $reads = Read-FakeContainers -Throw $namesB
  @($reads | Where-Object Outcome -ceq 'QueryFailed').Count -eq $namesB.Count -and -not (Get-GateContainersGone $reads).Gone
}
# Malformed records, each carrying a marker that must never reach the detail.
$marker = 'ROWTEXT-1258'
$malformed = [ordered]@{
  'a tab-only record'                       = "`t`t"
  'an empty record'                         = ''
  'a whitespace-only record'                = '   '
  'a record with a whitespace-only name'    = "$idB`t   `trunning"
  'a record with too few columns'           = "$idB`t$cosmosB"
  'a record with free text in an extra column' = "$idB`t$cosmosB`trunning`t$marker"
  'a record with no id'                     = "`t$cosmosB`trunning"
  'a record with an invalid id'             = "$marker`t$cosmosB`trunning"
  'a record with an uppercase hex id'       = "0123456789AB`t$cosmosB`trunning"
  'a record with an invalid state'          = "$idB`t$cosmosB`t$marker"
  'a record with an invalid name'           = "$idB`t$marker/$cosmosB`trunning"
  'a record that is free text'              = "Cannot connect to the Docker daemon $marker"
}
foreach ($case in $malformed.GetEnumerator()) {
  $line = $case.Value
  Assert-Holds "16c: $($case.Key) is a failed read, not gone, and the detail is the fixed message" {
    $reads = Read-FakeContainers @{ $cosmosB = @($line) }
    $gone = Get-GateContainersGone $reads
    $reads[0].Outcome -ceq 'QueryFailed' -and @($reads[0].Rows).Count -eq 0 -and -not $gone.Gone -and $gone.Detail -ceq $malformedReason -and -not $gone.Detail.Contains($marker)
  }.GetNewClosure()
  Assert-Holds "16c: $($case.Key) after a valid exact record is still a failed read" {
    $reads = Read-FakeContainers @{ $cosmosB = @((New-ContainerRow $cosmosB), $line) }
    $reads[0].Outcome -ceq 'QueryFailed' -and (Get-GateContainersGone $reads).Detail -ceq $malformedReason
  }.GetNewClosure()
}
Assert-Holds '16c: a null record is a failed read' {
  $reads = Read-FakeContainers @{ $cosmosB = @($null) }
  $reads[0].Outcome -ceq 'QueryFailed' -and -not (Get-GateContainersGone $reads).Gone
}
Assert-Holds '16c: two containers under the same exact name are a failed read' {
  $reads = Read-FakeContainers @{ $cosmosB = @((New-ContainerRow $cosmosB), (New-ContainerRow $cosmosB 'exited' 'ba9876543210')) }
  $reads[0].Outcome -ceq 'QueryFailed' -and -not (Get-GateContainersGone $reads).Gone
}
Assert-Holds '16c: one failed read keeps the rest from being gone, even when they are absent' {
  $reads = Read-FakeContainers -ExitCodes @{ $namesB[2] = 125 }
  @($reads | Where-Object Outcome -ceq 'Absent').Count -eq ($namesB.Count - 1) -and -not (Get-GateContainersGone $reads).Gone
}
Assert-Holds '16c: no reads at all are not gone' { -not (Get-GateContainersGone @()).Gone }
Assert-Holds '16d: the default query lists stopped containers too, by an anchored name, with only the id, names, and state, and reads Docker''s exit code' {
  $text = (Get-Command Read-GateContainers).ScriptBlock.Ast.Body.ParamBlock.Extent.Text
  $text.Contains('& docker ps -a --filter "name=^/$Name$" --format ''{{.ID}}\t{{.Names}}\t{{.State}}'' 2>$null') -and $text.Contains('ExitCode = $LASTEXITCODE')
}
Assert-Holds '16d: the gate decides stack B''s containers are gone only from Read-GateContainers and Get-GateContainersGone' {
  $liveText = $liveAst.Extent.Text
  $liveText.Contains('$goneB = Get-GateContainersGone (Read-GateContainers -Names (Get-IsolatedContainerNames -RunId $b.RunId))') -and
  $liveText.Contains('Assert-That ''stack B''''s containers are gone'' $goneB.Gone $goneB.Detail') -and
  $liveText -notmatch '\(Get-ContainerIds \$b\)\.Values'
}

if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }

$red =@($script:results | Where-Object { -not $_.Green })
Write-Output "$(@($script:results).Count - $red.Count) green, $($red.Count) red of $(@($script:results).Count) cases."
if ($red.Count -gt 0) {
  throw "$($red.Count) case(s) don't fail closed:`n$(($red | ForEach-Object { "$($_.Case) ($($_.Outcome))" }) -join "`n")"
}
