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
# Every isolated run folder these checks make, the stubs' and the gate's, sits under a scratch profile, never the real
# one: these checks, the stub launchers, and the gate's wrapper all default Get-IsolatedRunPaths to it.
$stubProfile = Join-Path $scratch 'stub-profile'
$PSDefaultParameterValues['Get-IsolatedRunPaths:UserProfile'] = $stubProfile

# The synthetic PATs and keys the checks plant. A failure's detail never repeats one.
$script:fixtureSecrets = @(
  'grace-pat-1258-synthetic', 'grace-pat-1258-scan-synthetic', 'grace-pat-1258-torn-synthetic', 'grace-pat-1258-first-synthetic',
  'grace-pat-1258-restart-synthetic', 'grace-pat-1258-inherited-synthetic', 'grace-pat-1258-probe-synthetic',
  'grace-pat-1258-relayed-synthetic', 'grace-pat-1258-sibling-synthetic', 'grace-pat-1258-errortext-synthetic',
  'grace-pat-1258-unredacted-synthetic', 'grace-pat-1258-sibling2-synthetic', 'ZmFrZQ==',
  'ZHVtbXkta2V5LTEyNTgvZ2F0ZT0='
)

function Hide-FixtureSecrets([string] $Text) {
  foreach ($secret in $script:fixtureSecrets) { $Text = $Text.Replace($secret, '<redacted>', [StringComparison]::Ordinal) }
  return $Text
}

function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  $Detail = Hide-FixtureSecrets $Detail
  if ($Condition) { Write-Output "PASS: $Case" } else { $script:failures.Add("$Case $Detail"); Write-Output "FAIL: $Case $Detail" }
}

<# Counts how often $Value appears in $Text, compared ordinally, so a check can report a count instead of the text. #>
function Get-Occurrences([string] $Text, [string] $Value) {
  $count = 0
  for ($at = $Text.IndexOf($Value, [StringComparison]::Ordinal); $at -ge 0; $at = $Text.IndexOf($Value, $at + $Value.Length, [StringComparison]::Ordinal)) { $count++ }
  return $count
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
<# Returns launcher-state JSON written by hand, so a field can have a type the launcher never writes. #>
function New-StateJson([string] $RunId = """$runA""", [string] $StartedAtUtc = """$($t0.AddMinutes(1).ToString('o'))""", [string] $Processes = "[{ ""ProcessId"": 4200, ""CreatedTicks"": $($t0.AddMinutes(1).Ticks) }]") {
  return "{ ""RunId"": $RunId, ""StartedAtUtc"": $StartedAtUtc, ""Processes"": $Processes }"
}
$stateFiles = Join-Path $scratch 'state-files'
New-Item -ItemType Directory -Path $stateFiles -Force | Out-Null
<# Saves a state as the launcher writes it, or JSON as given, and returns what the gate reads back, or what it threw. #>
function Read-SavedState($State, [string] $Json) {
  if ($null -eq $State -and -not $Json) { return $null }
  $path = Join-Path $stateFiles "$([guid]::NewGuid().ToString('N')).json"
  if ($Json) { Set-Content -LiteralPath $path -Value $Json -Encoding utf8NoBOM } else { Write-IsolatedLauncherState -Path $path -State $State }
  try { return Read-GateLauncherState -Path $path } catch { return "threw: $($_.Exception.Message)" }
}

$notOwned = [ordered]@{
  'the launcher state is missing'                             = @{ State = $null; Table = New-Table }
  'the launcher state belongs to another run'                 = @{ State = New-State -RunId 'wt-000000000000'; Table = New-Table }
  'the job reused a launch that began before it'              = @{ State = New-State -StartedAtUtc $t0.AddMinutes(-5).ToString('o'); Table = New-Table }
  'the marked process isn''t the job''s child'                = @{ State = New-State; Table = New-Table -Parent 9999 }
  'the job''s process id names an older process''s parent'   = @{ State = New-State -Minute -1; Table = New-Table -Minute -1 }
  'no process of the job carries the run''s marker'           = @{ State = New-State; Table = New-Table -CommandLine 'dotnet run -- --grace-isolated-run-id=wt-000000000000' }
  'the launcher state doesn''t record the job''s process'     = @{ State = New-State -ProcessId 4300; Table = New-Table }
  'the launcher state''s run id is an array, not a string'    = @{ Json = New-StateJson -RunId "[""$runA""]"; Table = New-Table }
  'the launcher state''s process id is a string, not a number' = @{ Json = New-StateJson -Processes "[{ ""ProcessId"": ""4200"", ""CreatedTicks"": $($t0.AddMinutes(1).Ticks) }]"; Table = New-Table }
  'the launcher state''s run id ends in a NUL'                = @{ Json = New-StateJson -RunId """$runA\u0000"""; Table = New-Table }
}
foreach ($case in $notOwned.GetEnumerator()) {
  $state = Read-SavedState -State $case.Value['State'] -Json $case.Value['Json']
  try {
    $identity = Get-LaunchIdentity -RunId $runA -State $state -ProcessTable $case.Value.Table -JobProcessId $jobId -JobStartedTicks $t0.Ticks
  } catch { $identity = "threw: $($_.Exception.Message)" }
  Assert-That "a launch isn't the gate's when $($case.Key)" ($null -eq $identity) "got: $identity"
}

$identity = Get-LaunchIdentity -RunId $runA -State (Read-SavedState -State (New-State)) -ProcessTable (New-Table) -JobProcessId $jobId -JobStartedTicks $t0.Ticks
Assert-That 'a launch whose marked process the job started, and which the state records, is the gate''s' ($null -ne $identity -and $identity.StartedTicks -eq $t0.AddMinutes(1).Ticks -and $identity.LauncherProcessId -eq 4200)
$handWritten = Get-LaunchIdentity -RunId $runA -State (Read-SavedState -Json (New-StateJson)) -ProcessTable (New-Table) -JobProcessId $jobId -JobStartedTicks $t0.Ticks
Assert-That 'the hand-written state the checks vary is one the gate accepts as written' ($null -ne $handWritten -and $handWritten.StartedTicks -eq $identity.StartedTicks)
# Before a stop, the gate reads the launcher state from disk. Only a state it fully reads, whose run id is the JSON string
# of the same run, and whose start time is a UTC string in a form the launcher writes, with another time, is a relaunch.
# Anything else leaves the launch unverifiable. Either way the gate refuses that stop.
$sameState = Join-Path $stateFiles 'same.json'
Write-IsolatedLauncherState -Path $sameState -State (New-State)
$relaunchedState = Join-Path $stateFiles 'relaunched.json'
Write-IsolatedLauncherState -Path $relaunchedState -State (New-State -StartedAtUtc $t0.AddMinutes(30).ToString('o'))
$tornState = Join-Path $stateFiles 'torn.json'
Set-Content -LiteralPath $tornState -Value '{ "RunId": "' -Encoding utf8NoBOM
$otherRunState = Join-Path $stateFiles 'other-run.json'
Write-IsolatedLauncherState -Path $otherRunState -State (New-State -RunId 'wt-000000000000')
$noStartState = Join-Path $stateFiles 'no-start.json'
Set-Content -LiteralPath $noStartState -Value (@{ RunId = $runA; Processes = @() } | ConvertTo-Json) -Encoding utf8NoBOM
$noRunState = Join-Path $stateFiles 'no-run.json'
Set-Content -LiteralPath $noRunState -Value (@{ StartedAtUtc = $t0.AddMinutes(1).ToString('o'); Processes = @() } | ConvertTo-Json) -Encoding utf8NoBOM
# The launcher's stop path reads the state back and rewrites it, and ConvertTo-Json then drops the start's trailing zeros.
$rewrittenState = Join-Path $stateFiles 'rewritten.json'
Write-IsolatedLauncherState -Path $rewrittenState -State (New-State)
Write-IsolatedLauncherState -Path $rewrittenState -State (Read-IsolatedLauncherState -Path $rewrittenState)
$runArrayState = Join-Path $stateFiles 'run-array.json'
Set-Content -LiteralPath $runArrayState -Value (New-StateJson -RunId "[""$runA""]") -Encoding utf8NoBOM
$runArrayRelaunchedState = Join-Path $stateFiles 'run-array-relaunched.json'
Set-Content -LiteralPath $runArrayRelaunchedState -Value (New-StateJson -RunId "[""$runA""]" -StartedAtUtc """$($t0.AddMinutes(30).ToString('o'))""") -Encoding utf8NoBOM
# JSON's \u0000 escape puts a NUL in the name or value, which PowerShell's culture-aware comparisons ignore.
$nulNameState = Join-Path $stateFiles 'nul-name.json'
Set-Content -LiteralPath $nulNameState -Value (New-StateJson).Replace('"RunId":', '"RunId\u0000":') -Encoding utf8NoBOM
$nulValueState = Join-Path $stateFiles 'nul-value.json'
Set-Content -LiteralPath $nulValueState -Value (New-StateJson -RunId """$runA\u0000""") -Encoding utf8NoBOM
$timeOnlyState = Join-Path $stateFiles 'time-only.json'
Set-Content -LiteralPath $timeOnlyState -Value (New-StateJson -StartedAtUtc '"12:30 PM"') -Encoding utf8NoBOM
$startArrayState = Join-Path $stateFiles 'start-array.json'
Set-Content -LiteralPath $startArrayState -Value (New-StateJson -StartedAtUtc "[""$($t0.AddMinutes(30).ToString('o'))""]") -Encoding utf8NoBOM

<# Returns the gate's refusal for the state at $Path, or what it threw, so a check reports instead of crashing. #>
function Get-RefusalOrError([string] $Path) {
  try { return Get-GateStopRefusal -Identity $identity -LauncherStatePath $Path } catch { return "threw: $($_.Exception.Message)" }
}

$unverifiable = "^stack $runA's launch can't be verified, so the gate leaves it running: "
Assert-That 'the gate may stop a launch its launcher state still records, read back from disk' ($null -eq (Get-RefusalOrError $sameState))
$refusal = Get-RefusalOrError $rewrittenState
$rewrittenStart = (Get-Content -Raw -LiteralPath $rewrittenState | ConvertFrom-Json -DateKind String).StartedAtUtc
Assert-That 'the gate may stop a launch whose state the launcher''s stop path read back and rewrote' ($rewrittenStart -ceq '2026-12-06T12:01:00Z' -and $null -eq $refusal) "start: $rewrittenStart; got: $refusal"
$refusal = Get-RefusalOrError $relaunchedState
Assert-That 'the gate refuses to stop a stack relaunched from the same worktree' ($refusal -eq "stack $runA was relaunched outside the gate, so the gate leaves it running") "got: $refusal"
$refusal = Get-RefusalOrError (Join-Path $stateFiles 'missing.json')
Assert-That 'a launch with no launcher state left is unverifiable' ($refusal -match "${unverifiable}it has no launcher state$") "got: $refusal"
$refusal = Get-RefusalOrError $tornState
Assert-That 'a launcher state the gate can''t read is unverifiable, not an error' ($refusal -match "${unverifiable}its launcher state couldn't be read: ") "got: $refusal"
$refusal = Get-RefusalOrError $otherRunState
Assert-That 'a launcher state naming another run with the same start time is unverifiable, not a relaunch' ($refusal -match "${unverifiable}its launcher state doesn't name run $runA$") "got: $refusal"
$refusal = Get-RefusalOrError $noStartState
Assert-That 'a launcher state with no start time is unverifiable, not a relaunch' ($refusal -match "${unverifiable}its launcher state has no start time$") "got: $refusal"
$refusal = Get-RefusalOrError $noRunState
Assert-That 'a launcher state with no run id is unverifiable, not an error' ($refusal -match "${unverifiable}its launcher state doesn't name run $runA$") "got: $refusal"
$refusal = Get-RefusalOrError $runArrayState
Assert-That 'a launcher state whose run id is an array, with the same start time, is unverifiable, not stoppable' ($refusal -match "${unverifiable}its launcher state doesn't name run $runA$") "got: $refusal"
$refusal = Get-RefusalOrError $runArrayRelaunchedState
Assert-That 'a launcher state whose run id is an array, with another start time, is unverifiable, not a relaunch' ($refusal -match "${unverifiable}its launcher state doesn't name run $runA$") "got: $refusal"
$refusal = Get-RefusalOrError $nulNameState
Assert-That 'a launcher state whose run id property name ends in a NUL is unverifiable, not stoppable' ((Get-Content -Raw -LiteralPath $nulNameState).Contains('"RunId\u0000":') -and $refusal -match "${unverifiable}its launcher state doesn't name run $runA$") "got: $refusal"
$refusal = Get-RefusalOrError $nulValueState
Assert-That 'a launcher state whose run id ends in a NUL is unverifiable, not stoppable' ($refusal -match "${unverifiable}its launcher state doesn't name run $runA$") "got: $refusal"
$refusal = Get-RefusalOrError $timeOnlyState
Assert-That 'a launcher state whose start time is only a time of day is unverifiable, not a relaunch' ($refusal -match "${unverifiable}its launcher state has no start time$") "got: $refusal"
$refusal = Get-RefusalOrError $startArrayState
Assert-That 'a launcher state whose start time is an array holding a timestamp is unverifiable, not a relaunch' ($refusal -match "${unverifiable}its launcher state has no start time$") "got: $refusal"

# The final stops run one launch at a time; one that throws becomes that launch's failed result, and the next still stops.
$finalLedger = New-GateLedger
foreach ($runId in 'wt-00000000000a', 'wt-00000000000b') {
  [void] (Register-GateLaunch -Ledger $finalLedger -Stack ([pscustomobject]@{ RunId = $runId }) -Identity ([pscustomobject]@{ RunId = $runId; StartedTicks = 1 }))
}
$stopCalls = [Collections.Generic.List[string]]::new()
$finalResults = try { @(Invoke-GateFinalStops -Ledger $finalLedger -StopLaunch {
    param($Launch)
    $stopCalls.Add($Launch.Stack.RunId)
    if ($Launch.Stack.RunId -eq 'wt-00000000000a') { throw 'the launcher state read failed mid-write' }
    [pscustomobject]@{ Ok = $true; Error = $null }
  }.GetNewClosure()) } catch { @([pscustomobject]@{ RunId = $null; Ok = $false; Error = "threw: $($_.Exception.Message)" }) }
Assert-That 'a final stop that throws doesn''t keep the other stack from its final stop' (($stopCalls -join ',') -eq 'wt-00000000000a,wt-00000000000b' -and $finalResults.Count -eq 2 -and -not $finalResults[0].Ok -and $finalResults[0].Error -eq 'the launcher state read failed mid-write' -and $finalResults[1].Ok) "calls: $($stopCalls -join ','); results: $($finalResults | ConvertTo-Json -Compress)"

$ledger = New-GateLedger
$stackA = [pscustomobject]@{ RunId = $runA }
Assert-That 'a launch without an identity isn''t recorded' (-not (Register-GateLaunch -Ledger $ledger -Stack $stackA -Identity $null) -and @(Get-GateOwnedLaunches -Ledger $ledger).Count -eq 0)
Assert-That 'a launch with an identity is recorded' ((Register-GateLaunch -Ledger $ledger -Stack $stackA -Identity $identity) -and @(Get-GateOwnedLaunches -Ledger $ledger).Count -eq 1)
Unregister-GateStack -Ledger $ledger -Stack $stackA
Assert-That 'the gate forgets a launch once it stopped it' (@(Get-GateOwnedLaunches -Ledger $ledger).Count -eq 0)

# ----- No file of a run holds a secret -----

$scanRoot = Join-Path $scratch 'scan worktree'
$scanRun = Get-IsolatedRunId -RepoRoot $scanRoot
$scanStack = [pscustomobject]@{ Root = $scanRoot; RunId = $scanRun; Paths = Get-IsolatedRunPaths -RunId $scanRun -UserProfile (Join-Path $scratch 'profile') }
$scanPat = 'grace-pat-1258-scan-synthetic'
# Every PAT the scan checks names is redacted from a failure's detail, so a scanner that regressed can't print one.
Assert-That 'a failure''s detail never repeats the scan checks'' PAT' (-not (Hide-FixtureSecrets "found: $scanPat in a log").Contains($scanPat, [StringComparison]::Ordinal))
$serverLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server.log'
$appHostLog = Join-Path $scanRoot ".grace/logs/start-debuglocal-$scanRun-20261206-120000.stdout.log"
$otherRunLog = Join-Path $scanRoot '.grace/logs/start-debuglocal-wt-000000000000-20261206-120000.stdout.log'
$requestLog = Join-Path $scanStack.Paths.StateRoot 'temp/u_ex261206.log'
$openLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-open.log'
$cleanFile = Join-Path $scanStack.Paths.StateRoot 'clean.json'
foreach ($file in $serverLog, $appHostLog, $requestLog, $cleanFile) { New-Item -ItemType Directory -Path (Split-Path -Parent $file) -Force | Out-Null }
Set-Content -LiteralPath $serverLog -Value "Authorization: Bearer $scanPat" -Encoding utf8NoBOM
Set-Content -LiteralPath $appHostLog -Value "token $scanPat" -Encoding utf8NoBOM
Set-Content -LiteralPath $otherRunLog -Value "token $scanPat" -Encoding utf8NoBOM
[IO.File]::WriteAllText($requestLog, "GET /owner token=$scanPat", [Text.Encoding]::Unicode)
Set-Content -LiteralPath $cleanFile -Value '{ "nothing": "secret" }' -Encoding utf8NoBOM

$scanFiles = @(Get-GateStackFiles -Stack $scanStack)
Assert-That 'the gate''s secret scan covers Grace.Server''s log folder' ($scanFiles -contains $serverLog) "files: $($scanFiles -join ', ')"
Assert-That 'the gate''s secret scan covers the launcher''s AppHost logs for the run' ($scanFiles -contains $appHostLog) "files: $($scanFiles -join ', ')"
Assert-That 'the gate''s secret scan leaves another run''s launcher logs to that run' ($scanFiles -notcontains $otherRunLog) "files: $($scanFiles -join ', ')"
$hits = @(Find-GateFilesHoldingSecrets -Path $scanFiles -Secrets @($scanPat))
Assert-That 'the gate''s secret scan finds a PAT in Grace.Server''s log, the AppHost''s log, and a UTF-16 request log, and nowhere else' ((($hits | Sort-Object) -join '|') -ceq ((@($serverLog, $appHostLog, $requestLog) | Sort-Object) -join '|')) "found: $($hits -join ', ')"

# A running Grace.Server keeps its log open for writing while the gate reads it.
$writer = [IO.File]::Open($openLog, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::Read)
try {
  $bytes = [Text.Encoding]::UTF8.GetBytes("Bearer $scanPat")
  $writer.Write($bytes, 0, $bytes.Length)
  $writer.Flush()
  $openHits = @(Find-GateFilesHoldingSecrets -Path @($openLog) -Secrets @($scanPat))
} finally {
  $writer.Dispose()
}
Assert-That 'the gate''s secret scan reads a log another process still has open for writing' ($openHits.Count -eq 1 -and $openHits[0] -ceq $openLog) "found: $($openHits -join ', ')"

$lockedFile = Join-Path $scanStack.Paths.StateRoot 'locked.log'
$lock = [IO.File]::Open($lockedFile, [IO.FileMode]::Create, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try { $lockedHits = @(Find-GateFilesHoldingSecrets -Path @($lockedFile) -Secrets @($scanPat)) } finally { $lock.Dispose() }
Assert-That 'the gate''s secret scan reports a file it can''t read by its path alone, since it can''t show that file holds no secret' ($lockedHits.Count -eq 1 -and $lockedHits[0] -ceq "$lockedFile (unreadable)") "found: $($lockedHits -join ', ')"

# The run id comes from the worktree's path, so an earlier run's logs sit in the same folders. The gate records what
# each file holds before it launches anything, and only what the run adds counts, whatever the clock or a file's write
# time says, and even while a writer still holds the file open.
$dummyKey = 'ZHVtbXkta2V5LTEyNTgvZ2F0ZT0='
$earlierKeyLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-earlier-key.log'
$earlierAppendedLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-earlier-appended.log'
$earlierCleanLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-earlier-clean.log'
$rewrittenLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-rewritten.log'
$backdatedLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-backdated.log'
Set-Content -LiteralPath $earlierKeyLog -Value "key $dummyKey" -Encoding utf8NoBOM
Set-Content -LiteralPath $earlierAppendedLog -Value "key $dummyKey" -Encoding utf8NoBOM
Set-Content -LiteralPath $earlierCleanLog -Value 'an earlier run, nothing secret' -Encoding utf8NoBOM
Set-Content -LiteralPath $rewrittenLog -Value 'an earlier run, nothing secret, and enough text that the key this run writes over it falls inside it' -Encoding utf8NoBOM
$before = New-GateFileSnapshot -Path @(Get-GateStackFiles -Stack $scanStack)
# A clock stepped back after the snapshot dates this run's new log before it; one stepped back between runs dates an
# earlier run's log after it.
Set-Content -LiteralPath $backdatedLog -Value "key $dummyKey" -Encoding utf8NoBOM
[IO.File]::SetLastWriteTimeUtc($backdatedLog, [datetime]::UtcNow.AddDays(-1))
[IO.File]::SetLastWriteTimeUtc($earlierKeyLog, [datetime]::UtcNow.AddDays(1))
Add-Content -LiteralPath $earlierAppendedLog -Value 'this run, nothing secret' -Encoding utf8NoBOM
Set-Content -LiteralPath $rewrittenLog -Value "key $dummyKey, then this run's text, which runs longer than the earlier run's text did, so the file grew" -Encoding utf8NoBOM
$appender = [IO.File]::Open($earlierCleanLog, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::Read)
try {
  $bytes = [Text.Encoding]::UTF8.GetBytes("this run: key $dummyKey")
  $appender.Write($bytes, 0, $bytes.Length)
  $appender.Flush()
  $runHits = @(Find-GateFilesHoldingSecrets -Path @(Get-GateStackFiles -Stack $scanStack) -Secrets @($dummyKey) -Before $before)
} finally {
  $appender.Dispose()
}
Assert-That 'an earlier run''s log holding the key passes the scan, even dated after the gate started and appended to' ($runHits -notcontains $earlierKeyLog -and $runHits -notcontains $earlierAppendedLog) "found: $($runHits -join ', ')"
Assert-That 'a log this run wrote holding the key fails the scan, even dated before the gate started' ($runHits -contains $backdatedLog) "found: $($runHits -join ', ')"
Assert-That 'the key this run appends to an earlier run''s log fails the scan while a writer still holds the log open' ($runHits -contains $earlierCleanLog) "found: $($runHits -join ', ')"
Assert-That 'the key in a log this run rewrote fails the scan' ($runHits -contains $rewrittenLog) "found: $($runHits -join ', ')"
Assert-That 'the scan with a snapshot finds this run''s keys and nothing else' ($runHits.Count -eq 3) "found: $($runHits -join ', ')"

# A key split across what a file held before the run and what the run added is this run's, in UTF-8 and in UTF-16.
# Logs rotated by renaming keep what they held: a renamed earlier log counts only for what the run added to it. A file
# locked while the gate took its snapshot wasn't recorded, so all of it counts.
$historyFolder = Join-Path $scratch 'history'
New-Item -ItemType Directory -Path $historyFolder -Force | Out-Null
$splitUtf8 = Join-Path $historyFolder 'split-utf8.log'
$splitUtf16 = Join-Path $historyFolder 'split-utf16.log'
$rotated = Join-Path $historyFolder 'rotated.log'
$rotatedAppended = Join-Path $historyFolder 'rotated-appended.log'
$lockedAtSnapshot = Join-Path $historyFolder 'locked-at-snapshot.log'
[IO.File]::WriteAllText($splitUtf8, "earlier text, then key $($dummyKey.Substring(0, 9))", [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText($splitUtf16, "earlier text, then key $($dummyKey.Substring(0, 9))", [Text.Encoding]::Unicode)
Set-Content -LiteralPath $rotated -Value "an earlier run's key $dummyKey" -Encoding utf8NoBOM
Set-Content -LiteralPath $rotatedAppended -Value "an earlier run's key $dummyKey" -Encoding utf8NoBOM
Set-Content -LiteralPath $lockedAtSnapshot -Value "key $dummyKey" -Encoding utf8NoBOM
$snapshotLock = [IO.File]::Open($lockedAtSnapshot, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try { $history = New-GateFileSnapshot -Path @(Get-ChildItem -LiteralPath $historyFolder -File | ForEach-Object FullName) } finally { $snapshotLock.Dispose() }
[IO.File]::AppendAllText($splitUtf8, "$($dummyKey.Substring(9)) and more", [Text.UTF8Encoding]::new($false))
[IO.File]::AppendAllText($splitUtf16, "$($dummyKey.Substring(9)) and more", [Text.Encoding]::Unicode)
Move-Item -LiteralPath $rotated -Destination "$rotated.1"
Set-Content -LiteralPath $rotated -Value 'this run, nothing secret' -Encoding utf8NoBOM
Move-Item -LiteralPath $rotatedAppended -Destination "$rotatedAppended.1"
Add-Content -LiteralPath "$rotatedAppended.1" -Value "this run's key $dummyKey" -Encoding utf8NoBOM
$historyHits = @(Find-GateFilesHoldingSecrets -Path @(Get-ChildItem -LiteralPath $historyFolder -File | ForEach-Object FullName) -Secrets @($dummyKey) -Before $history)
Assert-That 'a key split across what a file held before the run and what the run added fails the scan, in UTF-8 and UTF-16' ($historyHits -contains $splitUtf8 -and $historyHits -contains $splitUtf16) "found: $($historyHits -join ', ')"
Assert-That 'an earlier log renamed during the run passes the scan, and its new file at the old name too' ($historyHits -notcontains "$rotated.1" -and $historyHits -notcontains $rotated) "found: $($historyHits -join ', ')"
Assert-That 'a key the run appends to a renamed earlier log fails the scan' ($historyHits -contains "$rotatedAppended.1") "found: $($historyHits -join ', ')"
Assert-That 'a file locked while the gate took its snapshot counts whole' (-not $history.ContainsKey($lockedAtSnapshot) -and $historyHits -contains $lockedAtSnapshot) "recorded: $($history.ContainsKey($lockedAtSnapshot)); found: $($historyHits -join ', ')"
Assert-That 'the scan with renamed and split files finds exactly those keys' ($historyHits.Count -eq 4) "found: $($historyHits -join ', ')"

# The gate reads through a fixed buffer, so a large earlier file never sits in memory whole, and a key split across
# two reads is still found.
$largeLog = Join-Path $historyFolder 'large.log'
$filler = 'x' * 1023
$writerLarge = [IO.StreamWriter]::new($largeLog, $false, [Text.UTF8Encoding]::new($false))
try { for ($i = 0; $i -lt 256; $i++) { $writerLarge.WriteLine($filler) }; $writerLarge.Write("key $dummyKey") } finally { $writerLarge.Dispose() }
$largeLength = (Get-Item -LiteralPath $largeLog).Length
$null = Get-GateReadHighWater -Reset
$largeSnapshot = New-GateFileSnapshot -Path @($largeLog) -BufferSize 4096
$largeHits = @(Find-GateFilesHoldingSecrets -Path @($largeLog) -Secrets @($dummyKey) -BufferSize 4096)
$highWater = Get-GateReadHighWater -Reset
$longestNeedle = [Text.Encoding]::Unicode.GetByteCount($dummyKey)
Assert-That 'the gate reads a large file through a fixed buffer, never whole' ($largeSnapshot[$largeLog].Length -eq $largeLength -and $largeHits.Count -eq 1 -and $highWater -le 2 * 4096 + $longestNeedle) "file bytes: $largeLength; most held at once: $highWater; found: $($largeHits.Count)"
$boundaryLog = Join-Path $historyFolder 'boundary.log'
$boundaryMisses = @(foreach ($offset in 0..40) {
    [IO.File]::WriteAllText($boundaryLog, ('y' * $offset) + "key $dummyKey", [Text.UTF8Encoding]::new($false))
    foreach ($bufferSize in 7, 16) {
      if (@(Find-GateFilesHoldingSecrets -Path @($boundaryLog) -Secrets @($dummyKey) -BufferSize $bufferSize).Count -ne 1) { "$offset/$bufferSize" }
    }
  })
Assert-That 'a key split across two of the gate''s reads is found' ($boundaryMisses.Count -eq 0) "missed at offset/buffer: $($boundaryMisses -join ', ')"

# A log truncated and rewritten in place, shorter, after the scan checked its recorded bytes and before it searched it,
# is searched whole: its recorded length no longer marks where this run's bytes begin.
$replacedLog = Join-Path $historyFolder 'replaced.log'
Set-Content -LiteralPath $replacedLog -Value ("an earlier run, nothing secret, $('z' * 200)") -Encoding utf8NoBOM
$replacedBefore = New-GateFileSnapshot -Path @($replacedLog)
Add-Content -LiteralPath $replacedLog -Value 'this run, nothing secret' -Encoding utf8NoBOM
$replaceInPlace = { param($File) [IO.File]::WriteAllText($File, "key $dummyKey", [Text.UTF8Encoding]::new($false)) }.GetNewClosure()
$replacedHits = @(Find-GateFilesHoldingSecrets -Path @($replacedLog) -Secrets @($dummyKey) -Before $replacedBefore -BeforeSearch $replaceInPlace)
Assert-That 'a log rewritten shorter, holding the key, between the check of its recorded bytes and its search fails the scan' ((Get-Item -LiteralPath $replacedLog).Length -lt $replacedBefore[$replacedLog].Length -and $replacedHits.Count -eq 1 -and $replacedHits[0] -ceq $replacedLog) "found: $($replacedHits -join ', ')"

# A recorded file still at its path, starting with its recorded bytes, vouches only for itself. Even given both stacks'
# records, stack A's new log that starts with stack B's earlier log, key and all, still fails while B's log is there.
$crossA = Join-Path $scratch 'cross a'
$crossB = Join-Path $scratch 'cross b'
foreach ($folder in $crossA, $crossB) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
$crossBLog = Join-Path $crossB 'grace-server.log'
Set-Content -LiteralPath $crossBLog -Value "key $dummyKey, from stack B's earlier run" -Encoding utf8NoBOM
$crossBoth = New-GateFileSnapshot -Path @($crossBLog)
$crossALog = Join-Path $crossA 'grace-server.log'
Copy-Item -LiteralPath $crossBLog -Destination $crossALog
Add-Content -LiteralPath $crossALog -Value "stack A's run, nothing more" -Encoding utf8NoBOM
$crossHits = @(Find-GateFilesHoldingSecrets -Path @($crossALog) -Secrets @($dummyKey) -Before $crossBoth)
Assert-That 'a new log that starts with a still-present log''s recorded bytes counts whole' ($crossHits.Count -eq 1 -and $crossHits[0] -ceq $crossALog) "found: $($crossHits -join ', ')"

# Another process can lock a byte range of a file: opening it works, reading it fails. The snapshot leaves that file
# out, so all of it counts later, instead of failing.
$rangeLocked = Join-Path $historyFolder 'range-locked.log'
Set-Content -LiteralPath $rangeLocked -Value "key $dummyKey" -Encoding utf8NoBOM
$rangeSnapshot = $null
$rangeError = $null
$rangeHolder = [IO.File]::Open($rangeLocked, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::ReadWrite)
try {
  $rangeHolder.Lock(0, $rangeHolder.Length)
  try { $rangeSnapshot = New-GateFileSnapshot -Path @($rangeLocked) } catch { $rangeError = $_.Exception.GetType().Name }
  $rangeHolder.Unlock(0, $rangeHolder.Length)
} finally {
  $rangeHolder.Dispose()
}
$rangeHits = @(Find-GateFilesHoldingSecrets -Path @($rangeLocked) -Secrets @($dummyKey) -Before $rangeSnapshot)
Assert-That 'a file with a locked byte range during the snapshot is left out of it and counts whole' ($null -eq $rangeError -and $null -ne $rangeSnapshot -and -not $rangeSnapshot.ContainsKey($rangeLocked) -and $rangeHits.Count -eq 1) "snapshot error: $rangeError; recorded: $($null -ne $rangeSnapshot -and $rangeSnapshot.ContainsKey($rangeLocked)); found: $($rangeHits.Count)"

# The Service Bus key is read the way the Azure SDK reads it, so a key-only leak is found whatever the string's spacing.
$keyLeak = Join-Path $scratch 'key-leak.log'
Set-Content -LiteralPath $keyLeak -Value $dummyKey -Encoding utf8NoBOM
$keyForms = [ordered]@{
  'SharedAccessKey=<key>'      = "Endpoint=sb://grace-1258-dummy.servicebus.windows.net/;SharedAccessKeyName=dummy;SharedAccessKey=$dummyKey"
  'SharedAccessKey=<key> '     = "Endpoint=sb://grace-1258-dummy.servicebus.windows.net/;SharedAccessKeyName=dummy;SharedAccessKey=$dummyKey "
  'SharedAccessKey = <key> '   = "Endpoint=sb://grace-1258-dummy.servicebus.windows.net/;SharedAccessKeyName=dummy; SharedAccessKey = $dummyKey "
  'sharedaccesskey=<key>;'     = "Endpoint=sb://grace-1258-dummy.servicebus.windows.net/;SharedAccessKeyName=dummy;sharedaccesskey=$dummyKey;"
}
foreach ($form in $keyForms.GetEnumerator()) {
  $formSecrets = @(Get-GateServiceBusSecrets -ConnectionString $form.Value)
  $formHits = @(Find-GateFilesHoldingSecrets -Path @($keyLeak) -Secrets $formSecrets)
  Assert-That "the gate finds a key-only leak of a connection string written '$($form.Key)'" ($formSecrets.Count -eq 1 -and $formSecrets[0] -ceq $dummyKey -and $formHits.Count -eq 1) "secrets read: $($formSecrets.Count); exact key: $($formSecrets.Count -eq 1 -and $formSecrets[0] -ceq $dummyKey); found: $($formHits.Count)"
}

# ----- The gate's exit status comes from its own final stops -----

<#
  Runs the gate's own final block and closing statements, taken from start-debuglocal-isolated.Live.ps1's syntax tree,
  with one owned launch per entry of $Outcomes ('ok', 'fail', or 'throw') and stub stops and port checks, and nothing
  failed before it. Returns the exit code, the output, and the stops it made.
#>
function Invoke-GateExitCheck([string[]] $Outcomes) {
  $livePath = Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'
  $ast = [Management.Automation.Language.Parser]::ParseFile($livePath, [ref] $null, [ref] $null)
  $statements = @($ast.EndBlock.Statements)
  $main = @($statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })[-1]
  $after = @($statements | Where-Object { $_.Extent.StartOffset -gt $main.Extent.EndOffset } | ForEach-Object { $_.Extent.Text })
  $assert = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in 'Get-GatePrintableText', 'Assert-That' }, $false) | ForEach-Object { $_.Extent.Text })
  $calls = Join-Path $scratch "exit-check-$([guid]::NewGuid().ToString('N')).calls"
  $outcomeTable = @(for ($i = 0; $i -lt $Outcomes.Count; $i++) { "'wt-exitcheck$i' = '$($Outcomes[$i])'" }) -join '; '
  $check = Join-Path $scratch "exit-check-$([guid]::NewGuid().ToString('N')).ps1"
  Set-Content -LiteralPath $check -Encoding utf8NoBOM -Value @(
    'Set-StrictMode -Version 3.0'
    '$ErrorActionPreference = ''Stop'''
    "Import-Module '$(Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1')'"
    $assert
    '$script:failures = [Collections.Generic.List[string]]::new()'
    '$script:secrets = [Collections.Generic.List[string]]::new([string[]] @(''grace-pat-1258-errortext-synthetic''))'
    '$script:owned = New-GateLedger'
    "`$outcomes = [ordered]@{ $outcomeTable }"
    'foreach ($runId in $outcomes.Keys) { [void] (Register-GateLaunch -Ledger $script:owned -Stack ([pscustomobject]@{ RunId = $runId }) -Identity ([pscustomobject]@{ RunId = $runId; StartedTicks = 1 })) }'
    '$port1234Owner = ''stub''; $port5000Owner = ''stub''; $logRoot = ''stub''; $a = $null; $b = $null'
    'function Get-ListenerOwner($Port) { ''stub'' }'
    'function Assert-NoSecretInFiles($When) { }'
    'function Assert-NoSecretInStack($Stack, $When, [switch] $Last) { }'
    "function Stop-OwnedStack(`$Launch, `$Label) { Add-Content -LiteralPath '$calls' -Value `$Launch.Stack.RunId; `$outcome = `$outcomes[`$Launch.Stack.RunId]; if (`$outcome -eq 'throw') { throw 'the launcher state read failed mid-write' }; `$stopError = if (`$outcome -eq 'leak') { 'the stub stop failed after printing grace-pat-1258-errortext-synthetic' } else { 'the stub stop did not finish' }; [pscustomobject]@{ Ok = (`$outcome -eq 'ok'); Error = `$stopError } }"
    "try { } finally $($main.Finally.Extent.Text)"
    $after
  )
  $output = & pwsh -NoProfile -NonInteractive -File $check 2>&1 | Out-String
  return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output; Stops = (@(Get-Content -LiteralPath $calls -ErrorAction SilentlyContinue) -join ',') }
}

$exitOk = Invoke-GateExitCheck @('ok')
$exitFail = Invoke-GateExitCheck @('fail')
Assert-That 'with nothing else failed, a final stop that finishes lets the gate exit 0' ($exitOk.ExitCode -eq 0 -and $exitOk.Output -match 'All live isolated DebugLocal checks passed') "exit $($exitOk.ExitCode); output: $($exitOk.Output)"
Assert-That 'with nothing else failed, a final stop that doesn''t finish makes the gate exit nonzero' ($exitFail.ExitCode -ne 0 -and $exitFail.Output -match 'FAIL: the final stop of stack wt-exitcheck0 finishes incomplete: the stub stop did not finish') "exit $($exitFail.ExitCode); output: $($exitFail.Output)"
# A stop's error text can carry a PAT the gate knows; the gate's check detail redacts it.
$exitLeak = Invoke-GateExitCheck @('leak')
$errorPrinted = Get-Occurrences $exitLeak.Output 'grace-pat-1258-errortext-synthetic'
$leakReported = $exitLeak.Output.Contains('FAIL: the final stop of stack wt-exitcheck0 finishes incomplete: the stub stop failed after printing <redacted>', [StringComparison]::Ordinal)
Assert-That 'a check''s detail never prints a PAT the gate knows, even from an error''s text' ($leakReported -and $errorPrinted -eq 0 -and $exitLeak.ExitCode -ne 0) "reported: $leakReported; PATs in output: $errorPrinted; exit $($exitLeak.ExitCode)"
$exitThrow = Invoke-GateExitCheck @('throw', 'ok')
Assert-That 'a final stop that throws fails the gate, and the other stack still gets its final stop' ($exitThrow.ExitCode -ne 0 -and $exitThrow.Stops -eq 'wt-exitcheck0,wt-exitcheck1' -and $exitThrow.Output -match 'FAIL: the final stop of stack wt-exitcheck0 finishes incomplete: the launcher state read failed mid-write' -and $exitThrow.Output -match 'PASS: the final stop of stack wt-exitcheck1 finishes') "exit $($exitThrow.ExitCode); stops: $($exitThrow.Stops); output: $($exitThrow.Output)"

<#
  Runs the gate's own secret setup, launcher collection, secret check, final block, and closing statements, taken from
  start-debuglocal-isolated.Live.ps1's syntax tree, for two launched stacks whose folders sit in the scratch folder. The
  Service Bus string is written 'SharedAccessKey = <key> '. Stack A starts, hands back a first PAT, and restarts with a
  distinct one, which it appends to an earlier run's log; stack B's AppHost log holds the key.
  With -Relaunch, the gate owns both stacks and nothing leaks: it stops B, then A, and while it stops A, B is launched
  again from its worktree outside the gate, whose launcher holds B's lock file open to no one else.
  With -CrossStack, nothing is owned or handed back: B's log holds the key from an earlier run before the gate takes its
  snapshots, then during the run A's new log starts with a copy of B's log and B's log is renamed.
  Returns the exit code and the output.
#>
function Invoke-GateEndScanCheck([switch] $Relaunch, [switch] $CrossStack) {
  $livePath = Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'
  $ast = [Management.Automation.Language.Parser]::ParseFile($livePath, [ref] $null, [ref] $null)
  $statements = @($ast.EndBlock.Statements)
  $main = @($statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })[-1]
  $after = @($statements | Where-Object { $_.Extent.StartOffset -gt $main.Extent.EndOffset } | ForEach-Object { $_.Extent.Text })
  $setup = @($statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -in '$script:secrets', '$script:launched', '$script:scanned' } | ForEach-Object { $_.Extent.Text })
  $snapshot = @($statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -eq '$script:before' } | ForEach-Object { $_.Extent.Text })
  $functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in 'Get-GatePrintableText', 'Assert-That', 'Assert-NoSecretInStack', 'Assert-NoSecretInFiles', 'Wait-Launchers' }, $false) | ForEach-Object { $_.Extent.Text })
  $root = Join-Path $scratch "end-scan-$([guid]::NewGuid().ToString('N'))"
  $stacks = foreach ($name in 'a', 'b') {
    $stackRoot = Join-Path $root "worktree $name"
    [pscustomobject]@{ Root = $stackRoot; RunId = "wt-endscan$name"; Paths = [pscustomobject]@{ StateRoot = Join-Path $root "state-$name"; LogDirectory = Join-Path $root "logs-$name" } }
  }
  foreach ($folder in @($stacks | ForEach-Object { $_.Paths.StateRoot; $_.Paths.LogDirectory; (Join-Path $_.Root '.grace/logs') }) + @(Join-Path $root 'gate-logs')) {
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
  }
  $restartLog = Join-Path $stacks[0].Paths.LogDirectory 'grace-server-restart.log'
  $appHostLog = Join-Path $stacks[1].Root ".grace/logs/apphost-$($stacks[1].RunId).log"
  Set-Content -LiteralPath $restartLog -Value 'an earlier run, nothing secret' -Encoding utf8NoBOM
  $relaunchLock = Join-Path $stacks[1].Paths.StateRoot 'launcher.lock'
  $crossBLog = Join-Path $stacks[1].Paths.LogDirectory 'grace-server.log'
  $crossALog = Join-Path $stacks[0].Paths.LogDirectory 'grace-server-new.log'
  $scenario = if ($CrossStack) {
    Set-Content -LiteralPath $crossBLog -Value 'key ZHVtbXkta2V5LTEyNTgvZ2F0ZT0=, from stack B''s earlier run' -Encoding utf8NoBOM
    @(
      'function Stop-OwnedStack($Launch, $Label) { throw ''the end-scan check owns no launch'' }'
      "Copy-Item -LiteralPath '$crossBLog' -Destination '$crossALog'"
      "Add-Content -LiteralPath '$crossALog' -Value 'stack A''s run, nothing secret'"
      "Move-Item -LiteralPath '$crossBLog' -Destination '$crossBLog.1'"
    )
  } elseif ($Relaunch) {
    @(
      'foreach ($stack in $b, $a) { [void] (Register-GateLaunch -Ledger $script:owned -Stack $stack -Identity ([pscustomobject]@{ RunId = $stack.RunId; StartedTicks = 1 })) }'
      "function Stop-OwnedStack(`$Launch, `$Label) { if (`$Launch.Stack.RunId -ceq `$a.RunId) { `$global:relaunched = [IO.File]::Open('$relaunchLock', [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }; Unregister-GateStack -Ledger `$script:owned -Stack `$Launch.Stack; [pscustomobject]@{ Ok = `$true; Error = `$null } }"
      '$null = Wait-Launchers @((Start-Job { [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-first-synthetic''; Error = $null } }))'
    )
  } else {
    @(
      'function Stop-OwnedStack($Launch, $Label) { throw ''the end-scan check owns no launch'' }'
      '$null = Wait-Launchers @((Start-Job { [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-first-synthetic''; Error = $null } }))'
      '$null = Wait-Launchers @((Start-Job { [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-restart-synthetic''; Error = $null } }))'
      "Add-Content -LiteralPath '$restartLog' -Value 'Bearer grace-pat-1258-restart-synthetic'"
      "Set-Content -LiteralPath '$appHostLog' -Value 'key ZHVtbXkta2V5LTEyNTgvZ2F0ZT0='"
    )
  }
  $check = Join-Path $root 'end-scan.ps1'
  Set-Content -LiteralPath $check -Encoding utf8NoBOM -Value @(
    'Set-StrictMode -Version 3.0'
    '$ErrorActionPreference = ''Stop'''
    "Import-Module '$(Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1')'"
    '$env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = ''Endpoint=sb://grace-1258-dummy.servicebus.windows.net/;SharedAccessKeyName=dummy; SharedAccessKey = ZHVtbXkta2V5LTEyNTgvZ2F0ZT0= '''
    $setup
    $functions
    '$script:failures = [Collections.Generic.List[string]]::new()'
    '$script:owned = New-GateLedger'
    "`$logRoot = '$(Join-Path $root 'gate-logs')'"
    '$port1234Owner = ''stub''; $port5000Owner = ''stub'''
    'function Get-ListenerOwner($Port) { ''stub'' }'
    "`$a = [pscustomobject]@{ Root = '$($stacks[0].Root)'; RunId = '$($stacks[0].RunId)'; Paths = [pscustomobject]@{ StateRoot = '$($stacks[0].Paths.StateRoot)'; LogDirectory = '$($stacks[0].Paths.LogDirectory)' } }"
    "`$b = [pscustomobject]@{ Root = '$($stacks[1].Root)'; RunId = '$($stacks[1].RunId)'; Paths = [pscustomobject]@{ StateRoot = '$($stacks[1].Paths.StateRoot)'; LogDirectory = '$($stacks[1].Paths.LogDirectory)' } }"
    $snapshot
    'foreach ($stack in $a, $b) { [void] $script:launched.Add($stack.RunId) }'
    $scenario
    "try { } finally $($main.Finally.Extent.Text)"
    $after
  )
  $output = & pwsh -NoProfile -NonInteractive -File $check 2>&1 | Out-String
  return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output; RestartLog = $restartLog; AppHostLog = $appHostLog; CrossALog = $crossALog }
}

# The restart's PAT is not the first start's, and the key's string has spaces around '='; both leaks fail the last scan.
$endScan = Invoke-GateEndScanCheck
$restartNamed = $endScan.Output.Contains("FAIL: no file of stack wt-endscana holds a PAT or the Service Bus key at the end of the run found in: $($endScan.RestartLog)", [StringComparison]::Ordinal)
$keyNamed = $endScan.Output.Contains("FAIL: no file of stack wt-endscanb holds a PAT or the Service Bus key at the end of the run found in: $($endScan.AppHostLog)", [StringComparison]::Ordinal)
Assert-That 'the last scan finds the restarted stack''s own PAT in its log' ($restartNamed -and $endScan.ExitCode -ne 0) "file named: $restartNamed; exit $($endScan.ExitCode)"
Assert-That 'the last scan finds the Service Bus key alone in an AppHost log' ($keyNamed -and $endScan.ExitCode -ne 0) "file named: $keyNamed; exit $($endScan.ExitCode)"
$endScanLeaks = (Get-Occurrences $endScan.Output 'grace-pat-1258-restart-synthetic') + (Get-Occurrences $endScan.Output 'ZHVtbXkta2V5LTEyNTgvZ2F0ZT0=')
Assert-That 'the last scan names the files and never prints the PAT or the key' ($restartNamed -and $keyNamed -and $endScanLeaks -eq 0) "files named: $($restartNamed -and $keyNamed); secrets in output: $endScanLeaks"

# Once B had its last check, right after the gate stopped it, B may be launched again from its worktree, and that
# launcher holds B's lock file. That later launch doesn't fail the gate. This doesn't cover a launch that starts after
# B's launcher released its lock and before the gate's last check of B: the stub stop has no lock to release.
$relaunch = Invoke-GateEndScanCheck -Relaunch
$checkedAfterStop = $relaunch.Output.Contains('PASS: no file of stack wt-endscanb holds a PAT or the Service Bus key once the gate stopped it', [StringComparison]::Ordinal)
$relaunchFailures = Get-Occurrences $relaunch.Output 'FAIL: '
Assert-That 'a launcher that holds a stopped stack''s lock file after its last check doesn''t fail the gate''s checks' ($checkedAfterStop -and $relaunchFailures -eq 0 -and $relaunch.ExitCode -eq 0) "checked after its stop: $checkedAfterStop; failures: $relaunchFailures; exit $($relaunch.ExitCode)"

# Each stack is checked against its own snapshot only, so A's new log that starts with B's earlier log, key and all,
# fails even once B's log is renamed, while B's renamed log passes.
$cross = Invoke-GateEndScanCheck -CrossStack
$crossANamed = $cross.Output.Contains("FAIL: no file of stack wt-endscana holds a PAT or the Service Bus key at the end of the run found in: $($cross.CrossALog)", [StringComparison]::Ordinal)
$crossBPassed = $cross.Output.Contains('PASS: no file of stack wt-endscanb holds a PAT or the Service Bus key at the end of the run', [StringComparison]::Ordinal)
Assert-That 'a stack''s new log that starts with the other stack''s earlier log counts whole' ($crossANamed -and $crossBPassed -and $cross.ExitCode -ne 0) "A's log named: $crossANamed; B passed: $crossBPassed; exit $($cross.ExitCode)"

<#
  Runs the gate's own secret setup, Start-Launcher, and Wait-Launchers, taken from start-debuglocal-isolated.Live.ps1's
  syntax tree, in a process that already has a GRACE_TOKEN, as a developer's shell might. Three stub launchers run in
  launcher jobs: 'probe' sets its PAT, and the process table the job then reads reports a CIM error without throwing
  it; 'locked' fails, as on another start's worktree lock, before it sets a PAT; 'quiet' finishes without
  setting one. Then a job that reports an error and returns a PAT is collected beside a sibling that returns another.
  Last, with redaction made to throw, a failed launch whose error holds its PAT is collected beside a sibling. Returns what the gate made of them, as booleans and counts only.
#>
function Invoke-GateJobCheck {
  $livePath = Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'
  $gateModule = Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1'
  $ast = [Management.Automation.Language.Parser]::ParseFile($livePath, [ref] $null, [ref] $null)
  $setup = @($ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -in '$script:secrets', '$script:launched', '$script:serviceBusConnection' } | ForEach-Object { $_.Extent.Text })
  $functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in 'Get-GatePrintableText', 'Start-Launcher', 'Wait-Launchers' }, $false) | ForEach-Object { $_.Extent.Text.Replace("Join-Path `$PSScriptRoot 'IsolatedLiveGate.psm1'", "'$gateModule'") })
  $root = Join-Path $scratch "job-check-$([guid]::NewGuid().ToString('N'))"
  $stubParam = 'param([switch] $Isolated, [switch] $Stop, [switch] $NoBuild, [int] $StartupTimeoutSeconds)'
  $stubs = [ordered]@{
    probe  = @(
      $stubParam
      '$ErrorActionPreference = ''Stop'''
      '$env:GRACE_SERVER_URI = ''http://127.0.0.1:9'''
      '$env:GRACE_TOKEN = ''grace-pat-1258-probe-synthetic'''
      "Set-Content -LiteralPath '$(Join-Path $root 'state-probe.json')' -Value ('{ ""RunId"": ""wt-jobprobe"", ""StartedAtUtc"": ""' + (Get-Date).ToUniversalTime().ToString('o') + '"", ""Processes"": [] }')"
      # The launcher's process table reads Win32_Process through Get-CimInstance; this one reports a failure for one
      # process and still returns the rest, as a partial CIM failure does.
      'function global:Get-CimInstance { Write-Error ''the process table query failed for one process''; CimCmdlets\Get-CimInstance @args }'
    )
    locked = @($stubParam, 'throw ''Another start or stop of this worktree is running.''')
    quiet  = @($stubParam)
    # Fails after it issued a PAT, with that PAT in its error's text.
    leaky  = @($stubParam, '$env:GRACE_TOKEN = ''grace-pat-1258-errortext-synthetic''', 'throw ''the launch failed after issuing grace-pat-1258-errortext-synthetic''')
  }
  $stackLines = foreach ($name in $stubs.Keys) {
    $stackRoot = Join-Path $root "worktree $name"
    New-Item -ItemType Directory -Path (Join-Path $stackRoot 'scripts') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $stackRoot 'scripts/start-debuglocal.ps1') -Value $stubs[$name] -Encoding utf8NoBOM
    "`$$name = [pscustomobject]@{ Root = '$stackRoot'; RunId = 'wt-job$name'; Paths = [pscustomobject]@{ LauncherState = '$(Join-Path $root "state-$name.json")' } }"
  }
  $check = Join-Path $root 'job-check.ps1'
  Set-Content -LiteralPath $check -Encoding utf8NoBOM -Value @(
    'Set-StrictMode -Version 3.0'
    '$ErrorActionPreference = ''Stop'''
    "Import-Module '$gateModule'"
    '$env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = ''Endpoint=sb://grace-1258-dummy.servicebus.windows.net/;SharedAccessKeyName=dummy;SharedAccessKey=ZmFrZQ=='''
    $setup
    $functions
    "`$logRoot = '$root'; `$StartupTimeoutSeconds = 30"
    '$env:GRACE_TOKEN = ''grace-pat-1258-inherited-synthetic'''
    $stackLines
    '$summary = [ordered]@{ LaunchesThrew = $false; RelayedThrew = $false; BrokenThrew = $false }'
    'try {'
    '  $results = @(Wait-Launchers @((Start-Launcher $probe @(''-Isolated'') ''probe''), (Start-Launcher $locked @(''-Isolated'') ''locked''), (Start-Launcher $quiet @(''-Isolated'') ''quiet'')))'
    '  $summary.ProbeOk = [bool] $results[0].Ok'
    '  $summary.ProbeIdentityError = ([string] $results[0].Error).StartsWith(''the launch''''s identity couldn''''t be read'', [StringComparison]::Ordinal)'
    '  $summary.ProbeTokenKept = [string] $results[0].Token -ceq ''grace-pat-1258-probe-synthetic'''
    '  $summary.LockedTokenNone = $null -eq $results[1].Token'
    '  $summary.QuietTokenNone = $null -eq $results[2].Token'
    '} catch { $summary.LaunchesThrew = $true }'
    'try { $null = Wait-Launchers @(Start-Launcher $leaky @(''-Isolated'') ''leaky'') } catch { $summary.LeakyThrew = $true }'
    'try {'
    '  $relayed = @(Wait-Launchers @((Start-Job { Write-Error ''the identity probe reported an error''; [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-relayed-synthetic''; Error = $null } }), (Start-Job { [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-sibling-synthetic''; Error = $null } })))'
    '  $summary.RelayedResults = $relayed.Count'
    '} catch { $summary.RelayedThrew = $true }'
    '$summary.ProbeCollected = $script:secrets.Contains(''grace-pat-1258-probe-synthetic'')'
    '$summary.InheritedCollected = $script:secrets.Contains(''grace-pat-1258-inherited-synthetic'')'
    '$summary.RelayedCollected = $script:secrets.Contains(''grace-pat-1258-relayed-synthetic'')'
    '$summary.SiblingCollected = $script:secrets.Contains(''grace-pat-1258-sibling-synthetic'')'
    # From here on, redaction itself fails.
    'function Hide-GateSecrets { throw ''redaction broke'' }'
    'try {'
    '  $broken = @(Wait-Launchers @((Start-Job { [pscustomobject]@{ Ok = $false; Uri = $null; Token = ''grace-pat-1258-unredacted-synthetic''; Error = ''the launch failed after issuing grace-pat-1258-unredacted-synthetic'' } }), (Start-Job { [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-sibling2-synthetic''; Error = $null } })))'
    '  $summary.BrokenResults = $broken.Count'
    '  $summary.BrokenSiblingOk = [bool] $broken[1].Ok'
    '} catch { $summary.BrokenThrew = $true }'
    '$summary.BrokenSiblingCollected = $script:secrets.Contains(''grace-pat-1258-sibling2-synthetic'')'
    'Write-Output (''SUMMARY '' + ($summary | ConvertTo-Json -Compress))'
  )
  $output = & pwsh -NoProfile -NonInteractive -File $check 2>&1 | Out-String
  $line = @($output -split "`r?`n" | Where-Object { $_.StartsWith('SUMMARY ', [StringComparison]::Ordinal) })
  if ($line.Count -eq 0) { return [pscustomobject]@{ Ran = $false; ExitCode = $LASTEXITCODE } }
  $summary = $line[-1].Substring(8) | ConvertFrom-Json
  $summary | Add-Member -NotePropertyName Ran -NotePropertyValue $true
  $summary | Add-Member -NotePropertyName LeakyReported -NotePropertyValue $output.Contains('Launcher failed: the launch failed after issuing <redacted>', [StringComparison]::Ordinal)
  $summary | Add-Member -NotePropertyName ErrorTextPrinted -NotePropertyValue (Get-Occurrences $output 'grace-pat-1258-errortext-synthetic')
  $summary | Add-Member -NotePropertyName BrokenWithheld -NotePropertyValue $output.Contains('Launcher failed: <withheld: this text could not be redacted>', [StringComparison]::Ordinal)
  $summary | Add-Member -NotePropertyName UnredactedPrinted -NotePropertyValue (Get-Occurrences $output 'grace-pat-1258-unredacted-synthetic')
  return $summary
}

$jobs = Invoke-GateJobCheck
function Get-JobFact([string] $Name) { if ($jobs.PSObject.Properties[$Name]) { $jobs.$Name } else { 'missing' } }
Assert-That 'a launch whose identity probe reports an error without throwing fails, and the gate still keeps its PAT' ($jobs.Ran -and (Get-JobFact 'LaunchesThrew') -eq $false -and (Get-JobFact 'ProbeOk') -eq $false -and (Get-JobFact 'ProbeIdentityError') -eq $true -and (Get-JobFact 'ProbeTokenKept') -eq $true -and (Get-JobFact 'ProbeCollected') -eq $true) "ran: $($jobs.Ran); threw: $(Get-JobFact 'LaunchesThrew'); ok: $(Get-JobFact 'ProbeOk'); identity error: $(Get-JobFact 'ProbeIdentityError'); PAT kept: $(Get-JobFact 'ProbeTokenKept'); collected: $(Get-JobFact 'ProbeCollected')"
Assert-That 'an error a launcher job reports doesn''t stop the gate collecting its PAT and its sibling''s' ($jobs.Ran -and (Get-JobFact 'RelayedThrew') -eq $false -and (Get-JobFact 'RelayedResults') -eq 2 -and (Get-JobFact 'RelayedCollected') -eq $true -and (Get-JobFact 'SiblingCollected') -eq $true) "ran: $($jobs.Ran); threw: $(Get-JobFact 'RelayedThrew'); results: $(Get-JobFact 'RelayedResults'); collected: $(Get-JobFact 'RelayedCollected') $(Get-JobFact 'SiblingCollected')"
Assert-That 'a failed launch''s error is printed without the PAT it issued' ($jobs.Ran -and (Get-JobFact 'LeakyReported') -eq $true -and (Get-JobFact 'ErrorTextPrinted') -eq 0) "ran: $($jobs.Ran); reported: $(Get-JobFact 'LeakyReported'); PATs in output: $(Get-JobFact 'ErrorTextPrinted')"
Assert-That 'a launch that sets no PAT hands back none, even when the gate''s shell has a GRACE_TOKEN' ($jobs.Ran -and (Get-JobFact 'LockedTokenNone') -eq $true -and (Get-JobFact 'QuietTokenNone') -eq $true -and (Get-JobFact 'InheritedCollected') -eq $false) "ran: $($jobs.Ran); failed launch: $(Get-JobFact 'LockedTokenNone'); quiet launch: $(Get-JobFact 'QuietTokenNone'); inherited collected: $(Get-JobFact 'InheritedCollected')"
Assert-That 'when redaction itself fails, a launch''s error prints as a fixed placeholder and its sibling''s result still reaches the gate' ($jobs.Ran -and (Get-JobFact 'BrokenThrew') -eq $false -and (Get-JobFact 'BrokenResults') -eq 2 -and (Get-JobFact 'BrokenSiblingOk') -eq $true -and (Get-JobFact 'BrokenSiblingCollected') -eq $true -and (Get-JobFact 'BrokenWithheld') -eq $true -and (Get-JobFact 'UnredactedPrinted') -eq 0) "ran: $($jobs.Ran); threw: $(Get-JobFact 'BrokenThrew'); results: $(Get-JobFact 'BrokenResults'); sibling ok: $(Get-JobFact 'BrokenSiblingOk'); sibling collected: $(Get-JobFact 'BrokenSiblingCollected'); withheld: $(Get-JobFact 'BrokenWithheld'); PATs in output: $(Get-JobFact 'UnredactedPrinted')"

# ----- The gate, with stub launchers -----

<# Ends a stub's marked process, but only while its recorded id still names the process with its recorded start time. #>
function Stop-StubAppHost([string] $Root) {
  $recordPath = Join-Path $Root 'apphost.json'
  if (-not (Test-Path -LiteralPath $recordPath)) { return }
  $record = Get-Content -Raw -LiteralPath $recordPath | ConvertFrom-Json
  $null = Stop-OwnedProcess -Process ([pscustomobject]@{ ProcessId = [int] $record.ProcessId; CreationDate = [datetime]::new([long] $record.CreatedTicks, [DateTimeKind]::Utc) })
}

# The checks end a stub's process only while its recorded id still names that process: never one that reused the id.
$sleeper = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60' -PassThru -WindowStyle Hidden
try {
  $reusedRoot = Join-Path $scratch 'reused-id'
  New-Item -ItemType Directory -Path $reusedRoot -Force | Out-Null
  $sleeperTicks = $sleeper.StartTime.ToUniversalTime().Ticks
  [pscustomobject]@{ ProcessId = $sleeper.Id; CreatedTicks = $sleeperTicks - [TimeSpan]::FromMinutes(3).Ticks } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $reusedRoot 'apphost.json')
  Stop-StubAppHost -Root $reusedRoot
  Assert-That 'the checks leave a process that reused a stub''s process id' (-not $sleeper.HasExited)
  [pscustomobject]@{ ProcessId = $sleeper.Id; CreatedTicks = $sleeperTicks } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $reusedRoot 'apphost.json')
  Stop-StubAppHost -Root $reusedRoot
  $sleeper.WaitForExit(10000) | Out-Null
  Assert-That 'the checks end a stub''s own process' ($sleeper.HasExited)
} finally {
  if (-not $sleeper.HasExited) { $sleeper.Kill() }
}

<#
  Returns a stub start-debuglocal.ps1. -Start is 'fail' or 'ok'; an 'ok' start launches a process carrying the run's
  marker that lives -AppHostSeconds, records the launch in the run's launcher state, and hands back a synthetic endpoint
  and PAT. -Stop is 'ok', 'fail', or 'leak', an ok stop that writes the PAT to a log in Grace.Server's log folder.
  -BeforeStart runs first, and -AfterStart after an ok start, as script text. -Token is the PAT an ok start hands back.
#>
function New-StubLauncher([string] $Start, [string] $Stop, [int] $AppHostSeconds = 120, [string] $BeforeStart = '', [string] $AfterStart = '', [string] $Token = 'grace-pat-1258-synthetic') {
  $stopBody = switch ($Stop) {
    'fail' { 'throw "Stopping isolated DebugLocal stack didn''t finish; the steps above say what''s left."' }
    'leak' { '$logs = (Get-IsolatedRunPaths -RunId $runId).LogDirectory; New-Item -ItemType Directory -Path $logs -Force | Out-Null; Set-Content -LiteralPath (Join-Path $logs ''grace-server-shutdown.log'') -Value ''Bearer grace-pat-1258-synthetic''' }
    default { '' }
  }
  $startBody = if ($Start -eq 'fail') { 'throw ''Another start or stop of this worktree is running.''' } else {
@"
`$apphost = Start-Process -FilePath (Get-Process -Id `$PID).Path -ArgumentList "-NoProfile -NonInteractive -Command ```"Start-Sleep -Seconds $AppHostSeconds # `$(Get-IsolatedRunMarker -RunId `$runId)```"" -WindowStyle Hidden -PassThru
[pscustomobject]@{ ProcessId = `$apphost.Id; CreatedTicks = `$apphost.StartTime.ToUniversalTime().Ticks } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path `$root 'apphost.json')
`$process = Get-ProcessTable | Where-Object { `$_.ProcessId -eq `$apphost.Id }
Write-IsolatedLauncherState -Path (Get-IsolatedRunPaths -RunId `$runId).LauncherState -State ([pscustomobject]@{ RunId = `$runId; StartedAtUtc = (Get-Date).ToUniversalTime().ToString('o'); Processes = @(ConvertTo-ProcessRecord -Process `$process) })
`$env:GRACE_SERVER_URI = 'http://127.0.0.1:9'
`$env:GRACE_TOKEN = '$Token'
$AfterStart
"@
  }
  return @"
param([switch] `$Isolated, [switch] `$Stop, [switch] `$NoBuild, [int] `$StartupTimeoutSeconds)
`$ErrorActionPreference = 'Stop'
Import-Module '$isolationModule'
`$PSDefaultParameterValues['Get-IsolatedRunPaths:UserProfile'] = '$stubProfile'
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

<#
  Runs the gate against two stub worktrees and returns its exit code, output, run ids, and launcher calls. With -Build,
  the gate builds each worktree's CLI first; -Environment adds to the gate's environment. -BeforeCleanup runs before
  the stub worktrees' run folders are removed.
#>
function Invoke-StubGate([string] $Name, [string] $LauncherA, [string] $LauncherB, [switch] $Build, [hashtable] $Environment = @{}, [scriptblock] $BeforeCleanup = {}) {
  $roots = @((Join-Path $scratch "$Name a"), (Join-Path $scratch "$Name-b"))
  foreach ($pair in @(@($roots[0], $LauncherA), @($roots[1], $LauncherB))) {
    New-Item -ItemType Directory -Path (Join-Path $pair[0] 'scripts') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $pair[0] 'scripts/start-debuglocal.ps1') -Value $pair[1] -Encoding utf8NoBOM
  }
  $outputFile = Join-Path $scratch "$Name.gate.log"
  try {
    # The gate needs the Service Bus setting to be present; it gets a synthetic one, and the stubs never use it.
    $gateEnvironment = @{ GRACE_TEST_SERVICEBUS_CONNECTION_STRING = 'Endpoint=sb://grace-1258-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=ZmFrZQ==' }
    foreach ($key in $Environment.Keys) { $gateEnvironment[$key] = $Environment[$key] }
    # The gate runs through a wrapper that defaults its run folders to the scratch profile; the gate itself is unchanged.
    $wrapper = Join-Path $scratch "$Name.gate-wrapper.ps1"
    Set-Content -LiteralPath $wrapper -Encoding utf8NoBOM -Value @(
      'param([string] $WorktreeA, [string] $WorktreeB, [int] $StartupTimeoutSeconds, [switch] $NoBuild)'
      "`$global:PSDefaultParameterValues['Get-IsolatedRunPaths:UserProfile'] = '$stubProfile'"
      "& '$(Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1')' -WorktreeA `$WorktreeA -WorktreeB `$WorktreeB -StartupTimeoutSeconds `$StartupTimeoutSeconds -NoBuild:`$NoBuild"
    )
    $gateArguments = @('-NoProfile', '-NonInteractive', '-File', $wrapper, '-WorktreeA', $roots[0], '-WorktreeB', $roots[1], '-StartupTimeoutSeconds', '30')
    if (-not $Build) { $gateArguments += '-NoBuild' }
    $gate = Start-Process -FilePath (Get-Process -Id $PID).Path -NoNewWindow -Wait -PassThru `
      -ArgumentList (Join-CommandLine -Arguments $gateArguments) -Environment $gateEnvironment `
      -RedirectStandardOutput $outputFile -RedirectStandardError "$outputFile.err"
    $output = (Get-Content -Raw -LiteralPath $outputFile) + (Get-Content -Raw -LiteralPath "$outputFile.err")
    return [pscustomobject]@{
      ExitCode = $gate.ExitCode; Output = $output
      RunA = Get-IsolatedRunId -RepoRoot $roots[0]; RunB = Get-IsolatedRunId -RepoRoot $roots[1]
      CallsA = (@(Get-Content -LiteralPath (Join-Path $roots[0] 'calls.log') -ErrorAction SilentlyContinue) -join ',')
      CallsB = (@(Get-Content -LiteralPath (Join-Path $roots[1] 'calls.log') -ErrorAction SilentlyContinue) -join ',')
    }
  } finally {
    & $BeforeCleanup
    foreach ($root in $roots) {
      Stop-StubAppHost -Root $root
      $runPaths = Get-IsolatedRunPaths -RunId (Get-IsolatedRunId -RepoRoot $root)
      foreach ($runFolder in $runPaths.StateRoot, $runPaths.LogDirectory) {
        if (Test-Path -LiteralPath $runFolder) { Remove-Item -LiteralPath $runFolder -Recurse -Force }
      }
    }
  }
}

try {
  # A's launch fails, as when another start of that worktree holds its lock; B starts. The gate leaves A alone, stops B,
  # and fails on B's final stop.
  $stopFails = Invoke-StubGate 'own-stop-fails' (New-StubLauncher 'fail' 'ok') (New-StubLauncher 'ok' 'fail')
  Assert-That 'the gate never stops a stack its launcher didn''t start' ($stopFails.CallsA -eq 'start') "stack A's launcher calls: $($stopFails.CallsA)"
  Assert-That 'the gate stops the stack it started' ($stopFails.CallsB -eq 'start,stop') "stack B's launcher calls: $($stopFails.CallsB)"
  Assert-That 'a final stop that doesn''t finish is a failed check of the gate' ($stopFails.Output -match "FAIL: the final stop of stack $($stopFails.RunB) finishes incomplete: Stopping isolated DebugLocal stack didn't finish" -and $stopFails.ExitCode -ne 0) "exit $($stopFails.ExitCode); output: $($stopFails.Output)"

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

  # A starts and hands back its PAT; B's launch fails. A's final stop writes that PAT to a Grace.Server log, after the
  # gate's first scan would have run. The gate's last scan finds it and fails, naming the file and never the PAT.
  $leaked = Invoke-StubGate 'late-leak' (New-StubLauncher 'ok' 'leak') (New-StubLauncher 'fail' 'ok')
  $leakPattern = "FAIL: no file of stack $($leaked.RunA) holds a PAT or the Service Bus key once the gate stopped it found in: \S*grace-server-shutdown\.log"
  $leakNamed = $leaked.Output -match $leakPattern
  Assert-That 'a PAT a stop writes to Grace.Server''s log folder fails the gate''s last scan' ($leaked.CallsA -eq 'start,stop' -and $leakNamed -and $leaked.ExitCode -ne 0) "calls: $($leaked.CallsA); exit $($leaked.ExitCode); output: $($leaked.Output)"
  # The scan must have found the PAT for its absence from the output to mean anything.
  $patsPrinted = Get-Occurrences $leaked.Output 'grace-pat-1258-synthetic'
  Assert-That 'the gate names the file holding a PAT and never prints the PAT' ($leakNamed -and $patsPrinted -eq 0) "file named: $leakNamed; PATs in output: $patsPrinted"

  # A starts and hands back a distinct PAT, which its log then holds, but its launcher state is torn, so the job can't
  # read the launch's identity; B's launch fails. The gate doesn't own A, so it leaves A running, but it still knows
  # A's PAT and its last scan finds it.
  $tearState = @'
$logs = (Get-IsolatedRunPaths -RunId $runId).LogDirectory
New-Item -ItemType Directory -Path $logs -Force | Out-Null
Set-Content -LiteralPath (Join-Path $logs 'grace-server-startup.log') -Value 'Bearer grace-pat-1258-torn-synthetic'
Set-Content -LiteralPath (Get-IsolatedRunPaths -RunId $runId).LauncherState -Value '{ "RunId": ' -NoNewline
'@
  $torn = Invoke-StubGate 'torn-state' (New-StubLauncher 'ok' 'ok' -AfterStart $tearState -Token 'grace-pat-1258-torn-synthetic') (New-StubLauncher 'fail' 'ok')
  $tornNamed = $torn.Output -match "FAIL: no file of stack $($torn.RunA) holds a PAT or the Service Bus key at the end of the run found in: \S*grace-server-startup\.log"
  $tornPrinted = Get-Occurrences $torn.Output 'grace-pat-1258-torn-synthetic'
  Assert-That 'the gate leaves a launch whose identity it can''t read' ($torn.CallsA -eq 'start' -and $torn.Output.Contains('the launch''s identity couldn''t be read', [StringComparison]::Ordinal)) "stack A's launcher calls: $($torn.CallsA); output: $($torn.Output)"
  Assert-That 'a PAT handed back by a launch whose identity can''t be read still fails the last scan, unprinted' ($tornNamed -and $tornPrinted -eq 0 -and $torn.ExitCode -ne 0) "file named: $tornNamed; PATs in output: $tornPrinted; exit $($torn.ExitCode)"

  # A is already running when the gate starts, and a process outside the gate keeps writing the key to both stacks'
  # logs. The gate refuses before it launches anything, so nothing in those files is its run's, and it checks neither.
  $refusedLogs = @(foreach ($root in (Join-Path $scratch 'refused a'), (Join-Path $scratch 'refused-b')) { (Get-IsolatedRunPaths -RunId (Get-IsolatedRunId -RepoRoot $root)).LogDirectory })
  $refusedRunA = Get-IsolatedRunId -RepoRoot (Join-Path $scratch 'refused a')
  foreach ($logs in $refusedLogs) { New-Item -ItemType Directory -Path $logs -Force | Out-Null }
  $writes = ($refusedLogs | ForEach-Object { "'$(Join-Path $_ 'grace-server-outside.log')'" }) -join ','
  $running = Start-Process -FilePath (Get-Process -Id $PID).Path -PassThru -WindowStyle Hidden `
    -ArgumentList "-NoProfile -NonInteractive -Command `"while (`$true) { foreach (`$file in $writes) { Add-Content -LiteralPath `$file -Value 'key ZmFrZQ==' -ErrorAction SilentlyContinue }; Start-Sleep -Milliseconds 200 } # $(Get-IsolatedRunMarker -RunId $refusedRunA)`""
  # The writer stops before anything removes the folders it writes to.
  $stopWriter = { if (-not $running.HasExited) { $running.Kill(); $running.WaitForExit(10000) | Out-Null } }
  try {
    # The check means something only once the outside writer has written the key to both logs.
    $writerReady = $false
    for ($i = 0; $i -lt 100 -and -not $writerReady; $i++) {
      $writerReady = @($refusedLogs | Where-Object { (Get-Content -Raw -LiteralPath (Join-Path $_ 'grace-server-outside.log') -ErrorAction SilentlyContinue) -match 'key ' }).Count -eq 2
      if (-not $writerReady) { Start-Sleep -Milliseconds 200 }
    }
    $refused = Invoke-StubGate 'refused' (New-StubLauncher 'ok' 'ok') (New-StubLauncher 'ok' 'ok') -BeforeCleanup $stopWriter
  } finally {
    & $stopWriter
    foreach ($logs in $refusedLogs) { if (Test-Path -LiteralPath $logs) { Remove-Item -LiteralPath $logs -Recurse -Force } }
  }
  $refusedScans = Get-Occurrences $refused.Output 'no file of stack '
  Assert-That 'a gate that refuses a running stack launches nothing and checks no stack''s files' ($writerReady -and $refused.Output.Contains('is already running', [StringComparison]::Ordinal) -and $refused.CallsA -eq '' -and $refused.CallsB -eq '' -and $refusedScans -eq 0 -and $refused.ExitCode -ne 0) "outside writer wrote both logs: $writerReady; refused: $($refused.Output.Contains('is already running', [StringComparison]::Ordinal)); calls: '$($refused.CallsA)' '$($refused.CallsB)'; scans: $refusedScans; exit $($refused.ExitCode)"
  Assert-That 'a stack whose files hold no secret passes the gate''s last scan' ($stopFails.Output -match "PASS: no file of stack $($stopFails.RunB) holds a PAT or the Service Bus key at the end of the run") "output: $($stopFails.Output)"

  # The CLI build fails before the gate launches anything, and writes the key to its error output. All of the build's
  # output goes to the gate's build log, never to the gate's own output, and the gate's own files are all this run's,
  # so its last scan still checks them. The fake build also records its arguments, and which Service Bus connection
  # string names it inherited: the gate hands it neither, though the gate's own environment has both.
  $fakeBin = Join-Path $scratch 'fake-dotnet'
  New-Item -ItemType Directory -Path $fakeBin -Force | Out-Null
  $buildArgsFile = Join-Path $scratch 'fake-dotnet.args'
  $buildSawFile = Join-Path $scratch 'fake-dotnet.saw'
  Set-Content -LiteralPath (Join-Path $fakeBin 'dotnet.cmd') -Encoding ascii -Value @(
    '@echo off'
    "echo %* >> ""$buildArgsFile"""
    "if defined GRACE_TEST_SERVICEBUS_CONNECTION_STRING echo test namespace >> ""$buildSawFile"""
    "if defined grace__azure_service_bus__connectionstring echo grace-server >> ""$buildSawFile"""
    'echo restore failed: key ZmFrZQ== 1>&2'
    'exit /b 1'
  )
  $built = Invoke-StubGate 'build-fails' (New-StubLauncher 'ok' 'ok') (New-StubLauncher 'ok' 'ok') -Build -Environment @{ Path = "$fakeBin;$env:Path"; grace__azure_service_bus__connectionstring = 'grace-1258-synthetic-connection' }
  $buildNamed = $built.Output -match 'FAIL: no file of this gate holds a PAT or the Service Bus key at the end of the run found in: \S*build-cli-wt-[0-9a-f]+\.log'
  $keysPrinted = Get-Occurrences $built.Output 'ZmFrZQ=='
  Assert-That 'the key in the gate''s own build log fails its last scan, even when the build failed before any launch' ($built.CallsA -eq '' -and $built.CallsB -eq '' -and $buildNamed -and $keysPrinted -eq 0 -and $built.ExitCode -ne 0) "calls: '$($built.CallsA)' '$($built.CallsB)'; file named: $buildNamed; keys in output: $keysPrinted; exit $($built.ExitCode)"
  $buildArgsSeen = if (Test-Path -LiteralPath $buildArgsFile) { [string] (Get-Content -Raw -LiteralPath $buildArgsFile) } else { '' }
  $buildSaw = if (Test-Path -LiteralPath $buildSawFile) { (Get-Content -LiteralPath $buildSawFile | ForEach-Object Trim) -join ', ' } else { '' }
  Assert-That 'the gate''s CLI build gets no Service Bus connection string and starts no build server' ($buildArgsSeen.Contains('--disable-build-servers', [StringComparison]::Ordinal) -and $buildSaw -eq '') "build ran with --disable-build-servers: $($buildArgsSeen.Contains('--disable-build-servers', [StringComparison]::Ordinal)); inherited: '$buildSaw'"

  # The gate starts with both connection string names set. Each launcher job gets the test namespace's connection
  # string, which the launcher needs, and not Grace.Server's name; the stubs record only booleans, then fail.
  $recordHanded = @'
$expected = 'Endpoint=sb://grace-1258-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=ZmFrZQ=='
Set-Content -LiteralPath (Join-Path $root 'handed.txt') -Value ("test namespace: $($env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING -ceq $expected); grace-server name: $(-not [string]::IsNullOrEmpty($env:grace__azure_service_bus__connectionstring))")
'@
  $handedRun = Invoke-StubGate 'handed' (New-StubLauncher 'fail' 'ok' -BeforeStart $recordHanded) (New-StubLauncher 'fail' 'ok' -BeforeStart $recordHanded) -Environment @{ grace__azure_service_bus__connectionstring = 'grace-1258-synthetic-connection' }
  $handedSaw = @(foreach ($root in (Join-Path $scratch 'handed a'), (Join-Path $scratch 'handed-b')) { Get-Content -Raw -LiteralPath (Join-Path $root 'handed.txt') -ErrorAction SilentlyContinue })
  Assert-That 'each launcher job gets the test namespace''s connection string and not Grace.Server''s name' ($handedSaw.Count -eq 2 -and @($handedSaw | Where-Object { $_.Trim() -ceq 'test namespace: True; grace-server name: False' }).Count -eq 2) "launchers saw: $($handedSaw -join ' / '); exit $($handedRun.ExitCode)"
} finally {
  if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

if ($script:failures.Count -gt 0) {
  throw "$($script:failures.Count) check(s) failed:`n$($script:failures -join "`n")"
}

Write-Output 'All live gate ownership checks passed.'
