[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Checks the live gate (start-debuglocal-isolated.Live.ps1) offline: which launches it owns, that it stops only those
# and only while the launcher state still records them, and that a final stop that doesn't finish fails it. The
# launchers are stubs in scratch worktrees, the run markers and PATs synthetic, and nothing reaches Docker, Service Bus,
# or a real credential. The stubs write launcher state only under their own scratch run ids, and the checks remove it.

$isolationModule = (Resolve-Path (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1')).Path
Import-Module $isolationModule -Force
Import-Module (Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1') -Force
$scratch = Join-Path ([IO.Path]::GetTempPath()) "grace-1258-gate-$([guid]::NewGuid().ToString('N'))"
$script:failures = [Collections.Generic.List[string]]::new()

function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  if ($Condition) { Write-Output "PASS: $Case" } else { $script:failures.Add("$Case $Detail"); Write-Output "FAIL: $Case $Detail" }
}

# ----- A launch is the gate's only when its own job started it -----

$t0 = [datetime]::new(2026, 12, 6, 12, 0, 0, [DateTimeKind]::Utc)
$runA = Get-IsolatedRunId -RepoRoot (Join-Path $scratch 'ledger a')
$markerA = Get-IsolatedRunMarker -RunId $runA
$jobId = 4100
function New-Table([int] $Parent = $jobId, [int] $Minute = 1, [string] $CommandLine = "dotnet run -- $markerA") {
  return @([pscustomobject]@{ ProcessId = 4200; ParentProcessId = $Parent; CreationDate = $t0.AddMinutes($Minute); Name = 'dotnet.exe'; CommandLine = $CommandLine })
}
function New-State([string] $RunId = $runA, $StartedAtUtc = $t0.AddMinutes(1).ToString('o'), [int] $Minute = 1, [int] $ProcessId = 4200) {
  return [pscustomobject]@{ RunId = $RunId; StartedAtUtc = $StartedAtUtc; Processes = @([pscustomobject]@{ ProcessId = $ProcessId; CreatedTicks = $t0.AddMinutes($Minute).Ticks; Name = 'dotnet.exe' }) }
}

$notOwned = [ordered]@{
  'the launcher state is missing'                             = @{ State = $null; Table = New-Table }
  'the launcher state belongs to another run'                 = @{ State = New-State -RunId 'wt-000000000000'; Table = New-Table }
  'the job reused a launch that began before it'              = @{ State = New-State -StartedAtUtc $t0.AddMinutes(-5).ToString('o'); Table = New-Table }
  'the marked process isn''t the job''s child'                = @{ State = New-State; Table = New-Table -Parent 9999 }
  'the job''s process id names an older process''s parent'   = @{ State = New-State -Minute -1; Table = New-Table -Minute -1 }
  'no process of the job carries the run''s marker'           = @{ State = New-State; Table = New-Table -CommandLine 'dotnet run -- --grace-isolated-run-id=wt-000000000000' }
  'the launcher state doesn''t record the job''s process'     = @{ State = New-State -ProcessId 4300; Table = New-Table }
}
foreach ($case in $notOwned.GetEnumerator()) {
  $identity = Get-LaunchIdentity -RunId $runA -State $case.Value.State -ProcessTable $case.Value.Table -JobProcessId $jobId -JobStartedTicks $t0.Ticks
  Assert-That "a launch isn't the gate's when $($case.Key)" ($null -eq $identity)
}

$identity = Get-LaunchIdentity -RunId $runA -State (New-State) -ProcessTable (New-Table) -JobProcessId $jobId -JobStartedTicks $t0.Ticks
Assert-That 'a launch whose marked process the job started, and which the state records, is the gate''s' ($null -ne $identity -and $identity.StartedTicks -eq $t0.AddMinutes(1).Ticks -and $identity.LauncherProcessId -eq 4200)
$parsedState = New-State -StartedAtUtc $t0.AddMinutes(1)
Assert-That 'a recorded start time read back as a DateTime names the same launch' (Test-GateLaunchCurrent -Identity $identity -State $parsedState)
Assert-That 'a relaunch from the same worktree is no longer the gate''s launch' (-not (Test-GateLaunchCurrent -Identity $identity -State (New-State -StartedAtUtc $t0.AddMinutes(30).ToString('o'))))
Assert-That 'a launch with no launcher state left can''t be confirmed' (-not (Test-GateLaunchCurrent -Identity $identity -State $null))

$ledger = New-GateLedger
$stackA = [pscustomobject]@{ RunId = $runA }
Assert-That 'a launch without an identity isn''t recorded' (-not (Register-GateLaunch -Ledger $ledger -Stack $stackA -Identity $null) -and @(Get-GateOwnedLaunches -Ledger $ledger).Count -eq 0)
Assert-That 'a launch with an identity is recorded' ((Register-GateLaunch -Ledger $ledger -Stack $stackA -Identity $identity) -and @(Get-GateOwnedLaunches -Ledger $ledger).Count -eq 1)
Unregister-GateStack -Ledger $ledger -Stack $stackA
Assert-That 'the gate forgets a launch once it stopped it' (@(Get-GateOwnedLaunches -Ledger $ledger).Count -eq 0)

# ----- The gate, with stub launchers -----

<#
  Returns a stub start-debuglocal.ps1. -Start is 'fail' or 'ok'; an 'ok' start launches a process carrying the run's
  marker that lives -AppHostSeconds, records the launch in the run's launcher state, and hands back a synthetic endpoint
  and PAT. -Stop is 'ok' or 'fail'. -BeforeStart runs first, as script text.
#>
function New-StubLauncher([string] $Start, [string] $Stop, [int] $AppHostSeconds = 120, [string] $BeforeStart = '') {
  $stopBody = if ($Stop -eq 'fail') { 'throw "Stopping isolated DebugLocal stack didn''t finish; the steps above say what''s left."' } else { '' }
  $startBody = if ($Start -eq 'fail') { 'throw ''Another start or stop of this worktree is running.''' } else {
@"
`$apphost = Start-Process -FilePath (Get-Process -Id `$PID).Path -ArgumentList "-NoProfile -NonInteractive -Command ```"Start-Sleep -Seconds $AppHostSeconds # `$(Get-IsolatedRunMarker -RunId `$runId)```"" -WindowStyle Hidden -PassThru
Set-Content -LiteralPath (Join-Path `$root 'apphost.pid') -Value `$apphost.Id
`$process = Get-ProcessTable | Where-Object { `$_.ProcessId -eq `$apphost.Id }
Write-IsolatedLauncherState -Path (Get-IsolatedRunPaths -RunId `$runId).LauncherState -State ([pscustomobject]@{ RunId = `$runId; StartedAtUtc = (Get-Date).ToUniversalTime().ToString('o'); Processes = @(ConvertTo-ProcessRecord -Process `$process) })
`$env:GRACE_SERVER_URI = 'http://127.0.0.1:9'
`$env:GRACE_TOKEN = 'grace-pat-1258-synthetic'
"@
  }
  return @"
param([switch] `$Isolated, [switch] `$Stop, [switch] `$NoBuild, [int] `$StartupTimeoutSeconds)
`$ErrorActionPreference = 'Stop'
Import-Module '$isolationModule'
`$root = Split-Path `$PSScriptRoot -Parent
`$calls = Join-Path `$root 'calls.log'
`$runId = Get-IsolatedRunId -RepoRoot `$root
if (`$Stop) {
  Add-Content -LiteralPath `$calls -Value 'stop'
  $stopBody
  return
}
$BeforeStart
Add-Content -LiteralPath `$calls -Value 'start'
$startBody
"@
}

<# Runs the gate against two stub worktrees and returns its exit code, output, failed-check count, and launcher calls. #>
function Invoke-StubGate([string] $Name, [string] $LauncherA, [string] $LauncherB) {
  $roots = @((Join-Path $scratch "$Name a"), (Join-Path $scratch "$Name-b"))
  foreach ($pair in @(@($roots[0], $LauncherA), @($roots[1], $LauncherB))) {
    New-Item -ItemType Directory -Path (Join-Path $pair[0] 'scripts') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $pair[0] 'scripts/start-debuglocal.ps1') -Value $pair[1] -Encoding utf8NoBOM
  }
  $outputFile = Join-Path $scratch "$Name.gate.log"
  try {
    # The gate needs the Service Bus setting to be present; it gets a synthetic one, and the stubs never use it.
    $gate = Start-Process -FilePath (Get-Process -Id $PID).Path -NoNewWindow -Wait -PassThru `
      -ArgumentList (Join-CommandLine -Arguments @('-NoProfile', '-NonInteractive', '-File', (Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'), '-WorktreeA', $roots[0], '-WorktreeB', $roots[1], '-NoBuild', '-StartupTimeoutSeconds', '30')) `
      -Environment @{ GRACE_TEST_SERVICEBUS_CONNECTION_STRING = 'Endpoint=sb://grace-1258-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=ZmFrZQ==' } `
      -RedirectStandardOutput $outputFile -RedirectStandardError "$outputFile.err"
    $output = (Get-Content -Raw -LiteralPath $outputFile) + (Get-Content -Raw -LiteralPath "$outputFile.err")
    $failed = if ($output -match 'Failed live checks: (\d+)') { [int] $Matches[1] } else { -1 }
    return [pscustomobject]@{
      ExitCode = $gate.ExitCode; Output = $output; Failed = $failed
      RunA = Get-IsolatedRunId -RepoRoot $roots[0]; RunB = Get-IsolatedRunId -RepoRoot $roots[1]
      CallsA = (@(Get-Content -LiteralPath (Join-Path $roots[0] 'calls.log') -ErrorAction SilentlyContinue) -join ',')
      CallsB = (@(Get-Content -LiteralPath (Join-Path $roots[1] 'calls.log') -ErrorAction SilentlyContinue) -join ',')
    }
  } finally {
    foreach ($root in $roots) {
      $apphostPid = Join-Path $root 'apphost.pid'
      if (Test-Path -LiteralPath $apphostPid) {
        $stub = Get-Process -Id ([int] (Get-Content -LiteralPath $apphostPid)) -ErrorAction SilentlyContinue
        if ($null -ne $stub -and $stub.Path -eq (Get-Process -Id $PID).Path) { $stub.Kill() }
      }
      $stateRoot = (Get-IsolatedRunPaths -RunId (Get-IsolatedRunId -RepoRoot $root)).StateRoot
      if (Test-Path -LiteralPath $stateRoot) { Remove-Item -LiteralPath $stateRoot -Recurse -Force }
    }
  }
}

try {
  # A's launch fails, as when another start of that worktree holds its lock; B starts. The gate leaves A alone and stops
  # B. The same run twice, with B's final stop failing once, shows that the stop's result alone adds a failed check.
  $stopFails = Invoke-StubGate 'own-stop-fails' (New-StubLauncher 'fail' 'ok') (New-StubLauncher 'ok' 'fail')
  $stopWorks = Invoke-StubGate 'own-stop-works' (New-StubLauncher 'fail' 'ok') (New-StubLauncher 'ok' 'ok')
  Assert-That 'the gate never stops a stack its launcher didn''t start' ($stopFails.CallsA -eq 'start' -and $stopWorks.CallsA -eq 'start') "stack A's launcher calls: $($stopFails.CallsA) / $($stopWorks.CallsA)"
  Assert-That 'the gate stops the stack it started' ($stopFails.CallsB -eq 'start,stop' -and $stopWorks.CallsB -eq 'start,stop') "stack B's launcher calls: $($stopFails.CallsB) / $($stopWorks.CallsB)"
  Assert-That 'a final stop that doesn''t finish is a failed check of the gate' ($stopFails.Output -match "FAIL: the final stop of stack $($stopFails.RunB) finishes incomplete: Stopping isolated DebugLocal stack didn't finish" -and $stopFails.ExitCode -ne 0) "exit $($stopFails.ExitCode); output: $($stopFails.Output)"
  Assert-That 'the final stop''s result alone decides that failed check' ($stopWorks.Output -notmatch 'FAIL: the final stop' -and $stopWorks.Failed -ge 0 -and $stopFails.Failed -eq $stopWorks.Failed + 1) "failed checks: $($stopFails.Failed) when the stop fails, $($stopWorks.Failed) when it works"

  # A starts, and its AppHost exits while B is still starting; B's launch then fails. The gate still owns A's launch and
  # stops it.
  $waitForA = 'Start-Sleep -Seconds 20'
  $exited = Invoke-StubGate 'apphost-exits' (New-StubLauncher 'ok' 'ok' -AppHostSeconds 8) (New-StubLauncher 'fail' 'ok' -BeforeStart $waitForA)
  Assert-That 'the gate stops its own launch even after that launch''s AppHost exited' ($exited.CallsA -eq 'start,stop') "stack A's launcher calls: $($exited.CallsA); output: $($exited.Output)"

  # A starts; while B is still starting, A is relaunched from its worktree outside the gate. The gate must not stop the
  # replacement, and must fail.
  $relaunchA = @"
`$otherRoot = Join-Path (Split-Path `$root -Parent) 'relaunch a'
`$otherCalls = Join-Path `$otherRoot 'calls.log'
for (`$i = 0; `$i -lt 60 -and -not (Test-Path -LiteralPath `$otherCalls); `$i++) { Start-Sleep -Milliseconds 500 }
Start-Sleep -Seconds 10
`$otherState = (Get-IsolatedRunPaths -RunId (Get-IsolatedRunId -RepoRoot `$otherRoot)).LauncherState
`$state = Get-Content -Raw -LiteralPath `$otherState | ConvertFrom-Json
`$state.StartedAtUtc = (Get-Date).ToUniversalTime().ToString('o')
Write-IsolatedLauncherState -Path `$otherState -State `$state
"@
  $relaunched = Invoke-StubGate 'relaunch' (New-StubLauncher 'ok' 'ok') (New-StubLauncher 'fail' 'ok' -BeforeStart $relaunchA)
  Assert-That 'the gate never stops a stack relaunched outside it' ($relaunched.CallsA -eq 'start') "stack A's launcher calls: $($relaunched.CallsA)"
  Assert-That 'the gate fails when it can''t stop its launch because the stack was relaunched' ($relaunched.Output -match "FAIL: the final stop of stack $($relaunched.RunA) finishes incomplete: stack $($relaunched.RunA) was relaunched outside the gate") "output: $($relaunched.Output)"
} finally {
  if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

if ($script:failures.Count -gt 0) {
  throw "$($script:failures.Count) check(s) failed:`n$($script:failures -join "`n")"
}

Write-Output 'All live gate ownership checks passed.'
