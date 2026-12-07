Set-StrictMode -Version 3.0

# Which isolated stacks the live gate (start-debuglocal-isolated.Live.ps1) owns. The gate owns a stack only once its own
# launcher job started it: the job reported success, and a process carrying the stack's run marker is a child of that
# job's process, created after the job started. Scheduling a launch, or a launch that reused a running stack, grants
# nothing.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1')

<# Returns an empty ledger of the stacks the gate owns, keyed by run id. #>
function New-GateLedger {
  return [Collections.Generic.Dictionary[string, object]]::new()
}

<#
  Records $Stack in $Ledger when $Result says the gate's launcher job started it, and returns whether it did. $Result
  is what the job handed back: Ok, JobProcessId (the job's $PID), and JobStartedTicks (that process's start time).
#>
function Register-GateStartedStack {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)] $Stack, $Result, [object[]] $ProcessTable)

  if ($null -eq $Result -or -not $Result.Ok) { return $false }
  $jobProcessId = $Result.PSObject.Properties['JobProcessId']
  $jobStartedTicks = $Result.PSObject.Properties['JobStartedTicks']
  if ($null -eq $jobProcessId -or $null -eq $jobStartedTicks -or $null -eq $jobProcessId.Value -or $null -eq $jobStartedTicks.Value) { return $false }

  $launched = @($ProcessTable | Where-Object {
      [int] $_.ParentProcessId -eq [int] $jobProcessId.Value -and
      (Get-CreationTicks $_.CreationDate) -ge [long] $jobStartedTicks.Value -and
      (Test-IsolatedRunMarker -CommandLine $_.CommandLine -RunId $Stack.RunId)
    } | Select-Object -First 1)
  if ($launched.Count -eq 0) { return $false }

  $Ledger[$Stack.RunId] = [pscustomobject]@{ Stack = $Stack; Launcher = ConvertTo-ProcessRecord -Process $launched[0] }
  return $true
}


<# Forgets $Stack once the gate stopped it, so no later stop reaches a stack someone else starts from that worktree. #>
function Unregister-GateStack {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)] $Stack)
  [void] $Ledger.Remove($Stack.RunId)
}

<# Returns the stacks the gate still owns, for its final stop. #>
function Get-GateOwnedStacks {
  param([Parameter(Mandatory)] $Ledger)
  return @($Ledger.Values | ForEach-Object { $_.Stack })
}

Export-ModuleMember -Function *
