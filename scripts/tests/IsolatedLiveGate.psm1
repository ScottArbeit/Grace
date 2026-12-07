Set-StrictMode -Version 3.0

# Which isolated stacks the live gate (start-debuglocal-isolated.Live.ps1) owns, and when it may stop one. A launch
# belongs to the gate only when the gate's own launcher job started it. The job captures the launch's identity the moment
# its launch succeeds: the start time the launcher state records, and the marked process the job launched. The gate
# stops a stack only while the launcher state still records that same launch, so it never stops a stack someone
# relaunched from that worktree while the gate ran.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1')

<# Returns a launcher state's StartedAtUtc as UTC ticks, or $null; ConvertFrom-Json may already have made it a DateTime. #>
function Get-LaunchStartedTicks {
  param($State)
  if ($null -eq $State) { return $null }
  $property = $State.PSObject.Properties['StartedAtUtc']
  if ($null -eq $property -or $null -eq $property.Value) { return $null }
  if ($property.Value -is [datetime]) { return $property.Value.ToUniversalTime().Ticks }
  return [datetime]::Parse([string] $property.Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime().Ticks
}

<#
  Returns the identity of the launch a launcher job just finished, or $null when the job didn't start it. The job calls
  this right after its launch succeeded, with its own process id and start time. The launch is the job's only when a
  process carrying the run's marker is the job's child, started after the job, and the launcher state names a launch
  that began after the job started and records that process. A launch that reused a running stack has an older state.
#>
function Get-LaunchIdentity {
  param([Parameter(Mandatory)][string] $RunId, $State, [object[]] $ProcessTable, [int] $JobProcessId, [long] $JobStartedTicks)

  $startedTicks = Get-LaunchStartedTicks -State $State
  if ($null -eq $startedTicks -or [string] $State.RunId -ne $RunId -or $startedTicks -lt $JobStartedTicks) { return $null }

  $launched = @($ProcessTable | Where-Object {
      [int] $_.ParentProcessId -eq $JobProcessId -and
      (Get-CreationTicks $_.CreationDate) -ge $JobStartedTicks -and
      (Test-IsolatedRunMarker -CommandLine $_.CommandLine -RunId $RunId)
    })
  foreach ($process in $launched) {
    $record = ConvertTo-ProcessRecord -Process $process
    $recorded = @($State.Processes | Where-Object { [int] $_.ProcessId -eq $record.ProcessId -and (Test-SameCreation -Left ([long] $_.CreatedTicks) -Right $record.CreatedTicks) })
    if ($recorded.Count -gt 0) {
      return [pscustomobject]@{ RunId = $RunId; StartedTicks = $startedTicks; LauncherProcessId = $record.ProcessId; LauncherCreatedTicks = $record.CreatedTicks }
    }
  }
  return $null
}

<# Returns an empty ledger of the launches the gate owns, keyed by run id. #>
function New-GateLedger {
  return [Collections.Generic.Dictionary[string, object]]::new()
}

<# Records $Stack's launch as the gate's own when its job captured an identity, and returns whether it did. #>
function Register-GateLaunch {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)] $Stack, $Identity)
  if ($null -eq $Identity -or $Identity.RunId -ne $Stack.RunId) { return $false }
  $Ledger[$Stack.RunId] = [pscustomobject]@{ Stack = $Stack; Identity = $Identity }
  return $true
}

<#
  Returns why the gate must not stop its launch now, or $null when the launcher state still records that launch. Only a
  state the gate fully reads, that names the same run, and that has another valid start time is a relaunch. A state it
  can't read, one that is gone, or one without the same run or a valid start time leaves the launch unverifiable.
  Either way the gate leaves the stack running.
#>
function Get-GateStopRefusal {
  param([Parameter(Mandatory)] $Identity, [Parameter(Mandatory)][string] $LauncherStatePath)

  $unverifiable = "stack $($Identity.RunId)'s launch can't be verified, so the gate leaves it running"
  try {
    $state = Read-IsolatedLauncherState -Path $LauncherStatePath
    $startedTicks = Get-LaunchStartedTicks -State $state
  } catch {
    return "${unverifiable}: its launcher state couldn't be read: $($_.Exception.Message)"
  }
  if ($null -eq $state) { return "${unverifiable}: it has no launcher state" }
  $runId = $state.PSObject.Properties['RunId']
  if ($null -eq $runId -or [string] $runId.Value -cne $Identity.RunId) { return "${unverifiable}: its launcher state doesn't name run $($Identity.RunId)" }
  if ($null -eq $startedTicks) { return "${unverifiable}: its launcher state has no start time" }
  if ($startedTicks -ne $Identity.StartedTicks) { return "stack $($Identity.RunId) was relaunched outside the gate, so the gate leaves it running" }
  return $null
}

<#
  Runs the gate's final stop of every launch it still owns, one at a time, and returns one result per launch: RunId,
  Ok, and Error. A stop that throws becomes a failed result, so it never keeps the other launches from their stop.
#>
function Invoke-GateFinalStops {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)][scriptblock] $StopLaunch)

  foreach ($launch in @(Get-GateOwnedLaunches -Ledger $Ledger)) {
    try {
      $result = & $StopLaunch $launch
      [pscustomobject]@{ RunId = $launch.Stack.RunId; Ok = [bool] $result.Ok; Error = $result.Error }
    } catch {
      [pscustomobject]@{ RunId = $launch.Stack.RunId; Ok = $false; Error = $_.Exception.Message }
    }
  }
}

<# Forgets $Stack once the gate stopped it. #>
function Unregister-GateStack {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)] $Stack)
  [void] $Ledger.Remove($Stack.RunId)
}

<# Returns the launches the gate still owns, each with its Stack and Identity. #>
function Get-GateOwnedLaunches {
  param([Parameter(Mandatory)] $Ledger)
  return @($Ledger.Values)
}

Export-ModuleMember -Function *
