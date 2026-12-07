[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Checks the live gate (start-debuglocal-isolated.Live.ps1) offline: which stacks it owns and stops, and that a final
# stop that doesn't finish fails it. The launchers are stubs in a scratch folder, the run markers and PATs synthetic, and
# nothing reaches Docker, Service Bus, or a real credential.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1') -Force
$scratch = Join-Path ([IO.Path]::GetTempPath()) "grace-1258-gate-$([guid]::NewGuid().ToString('N'))"
$script:failures = [Collections.Generic.List[string]]::new()

function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  if ($Condition) { Write-Output "PASS: $Case" } else { $script:failures.Add("$Case $Detail"); Write-Output "FAIL: $Case $Detail" }
}

# ----- Ownership comes from the gate's own launch -----

$t0 = [datetime]::new(2026, 12, 6, 12, 0, 0, [DateTimeKind]::Utc)
$stackA = [pscustomobject]@{ Root = Join-Path $scratch 'ledger a'; RunId = Get-IsolatedRunId -RepoRoot (Join-Path $scratch 'ledger a') }
$markerA = Get-IsolatedRunMarker -RunId $stackA.RunId
$jobId = 4100
$started = [pscustomobject]@{ Ok = $true; Uri = 'http://127.0.0.1:9'; Token = 'synthetic'; Error = $null; JobProcessId = $jobId; JobStartedTicks = $t0.Ticks }
function New-Table([int] $Parent, [int] $Minute, [string] $CommandLine = "dotnet run -- $markerA") {
  return @([pscustomobject]@{ ProcessId = 4200; ParentProcessId = $Parent; CreationDate = $t0.AddMinutes($Minute); Name = 'dotnet.exe'; CommandLine = $CommandLine })
}

$cases = [ordered]@{
  'its launcher job failed'                                  = @{ Result = [pscustomobject]@{ Ok = $false; Uri = $null; Token = $null; Error = 'Another start or stop of this worktree is running.'; JobProcessId = $jobId; JobStartedTicks = $t0.Ticks }; Table = New-Table $jobId 1 }
  'its launcher job returned nothing'                        = @{ Result = $null; Table = New-Table $jobId 1 }
  'the job reused a stack someone else started'              = @{ Result = $started; Table = New-Table 9999 1 }
  'the job''s process id names an older process''s parent'  = @{ Result = $started; Table = New-Table $jobId -1 }
  'no process of the job carries the run''s marker'          = @{ Result = $started; Table = New-Table $jobId 1 'dotnet run -- --grace-isolated-run-id=wt-000000000000' }
}
foreach ($case in $cases.GetEnumerator()) {
  $ledger = New-GateLedger
  $registered = Register-GateStartedStack -Ledger $ledger -Stack $stackA -Result $case.Value.Result -ProcessTable $case.Value.Table
  Assert-That "the gate doesn't own a stack when $($case.Key)" (-not $registered -and @(Get-GateOwnedStacks -Ledger $ledger).Count -eq 0)
}

$ledger = New-GateLedger
$registered = Register-GateStartedStack -Ledger $ledger -Stack $stackA -Result $started -ProcessTable (New-Table $jobId 1)
Assert-That 'the gate owns a stack whose marked AppHost its own launcher job started' ($registered -and (@(Get-GateOwnedStacks -Ledger $ledger) | ForEach-Object RunId) -eq $stackA.RunId)
Unregister-GateStack -Ledger $ledger -Stack $stackA
Assert-That 'the gate forgets a stack once it stopped it' (@(Get-GateOwnedStacks -Ledger $ledger).Count -eq 0)

# ----- The gate, with stub launchers -----

# Stack A's launcher fails, as when another start of that worktree holds its lock. Stack B's launcher starts a process
# carrying B's run marker and hands back a synthetic endpoint and PAT, and B's stop doesn't finish. The gate must leave A
# alone, stop B, and fail on B's final stop.
$gateA = Join-Path $scratch 'gate a'
$gateB = Join-Path $scratch 'gate-b'
$idB = Get-IsolatedRunId -RepoRoot $gateB
foreach ($root in $gateA, $gateB) { New-Item -ItemType Directory -Path (Join-Path $root 'scripts') -Force | Out-Null }
$stubParameters = 'param([switch] $Isolated, [switch] $Stop, [switch] $NoBuild, [int] $StartupTimeoutSeconds)'
Set-Content -LiteralPath (Join-Path $gateA 'scripts/start-debuglocal.ps1') -Encoding utf8NoBOM -Value @(
  $stubParameters
  '$calls = Join-Path (Split-Path $PSScriptRoot -Parent) ''calls.log'''
  'if ($Stop) { Add-Content -LiteralPath $calls -Value ''stop''; return }'
  'Add-Content -LiteralPath $calls -Value ''start'''
  'throw ''Another start or stop of this worktree is running.'''
)
Set-Content -LiteralPath (Join-Path $gateB 'scripts/start-debuglocal.ps1') -Encoding utf8NoBOM -Value @(
  $stubParameters
  '$calls = Join-Path (Split-Path $PSScriptRoot -Parent) ''calls.log'''
  'if ($Stop) { Add-Content -LiteralPath $calls -Value ''stop''; throw "Stopping isolated DebugLocal stack didn''t finish; the steps above say what''s left." }'
  'Add-Content -LiteralPath $calls -Value ''start'''
  "`$apphost = Start-Process -FilePath (Get-Process -Id `$PID).Path -ArgumentList '-NoProfile -NonInteractive -Command ""Start-Sleep -Seconds 120 # $(Get-IsolatedRunMarker -RunId $idB)""' -WindowStyle Hidden -PassThru"
  'Set-Content -LiteralPath (Join-Path (Split-Path $PSScriptRoot -Parent) ''apphost.pid'') -Value $apphost.Id'
  '$env:GRACE_SERVER_URI = ''http://127.0.0.1:9'''
  '$env:GRACE_TOKEN = ''grace-pat-1258-synthetic'''
)

$gateOutput = Join-Path $scratch 'gate.out.log'
try {
  # The gate needs the Service Bus setting to be present; it gets a synthetic one, and the stubs never use it.
  $gate = Start-Process -FilePath (Get-Process -Id $PID).Path -NoNewWindow -Wait -PassThru `
    -ArgumentList (Join-CommandLine -Arguments @('-NoProfile', '-NonInteractive', '-File', (Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'), '-WorktreeA', $gateA, '-WorktreeB', $gateB, '-NoBuild', '-StartupTimeoutSeconds', '30')) `
    -Environment @{ GRACE_TEST_SERVICEBUS_CONNECTION_STRING = 'Endpoint=sb://grace-1258-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=ZmFrZQ==' } `
    -RedirectStandardOutput $gateOutput -RedirectStandardError "$gateOutput.err"
  $output = (Get-Content -Raw -LiteralPath $gateOutput) + (Get-Content -Raw -LiteralPath "$gateOutput.err")
  $callsA = @(Get-Content -LiteralPath (Join-Path $gateA 'calls.log') -ErrorAction SilentlyContinue)
  $callsB = @(Get-Content -LiteralPath (Join-Path $gateB 'calls.log') -ErrorAction SilentlyContinue)

  Assert-That 'the gate never stops a stack its launcher didn''t start' (($callsA -join ',') -eq 'start') "stack A's launcher calls: $($callsA -join ',')"
  Assert-That 'the gate stops the stack it started' (($callsB -join ',') -eq 'start,stop') "stack B's launcher calls: $($callsB -join ',')"
  Assert-That 'a final stop that doesn''t finish fails the gate' ($gate.ExitCode -ne 0 -and $output -match "FAIL: the final stop of stack $idB finishes incomplete: Stopping isolated DebugLocal stack didn't finish") "exit $($gate.ExitCode); output: $output"
} finally {
  $apphostPid = Join-Path $gateB 'apphost.pid'
  if (Test-Path -LiteralPath $apphostPid) {
    $stub = Get-Process -Id ([int] (Get-Content -LiteralPath $apphostPid)) -ErrorAction SilentlyContinue
    if ($null -ne $stub -and $stub.Path -eq (Get-Process -Id $PID).Path) { $stub.Kill() }
  }
}

if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }

if ($script:failures.Count -gt 0) {
  throw "$($script:failures.Count) check(s) failed:`n$($script:failures -join "`n")"
}

Write-Output 'All live gate ownership checks passed.'
