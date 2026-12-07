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

# The synthetic PATs and keys the checks plant. A failure's detail never repeats one.
$script:fixtureSecrets = @('grace-pat-1258-synthetic', 'grace-pat-1258-torn-synthetic', 'grace-pat-1258-first-synthetic', 'grace-pat-1258-restart-synthetic', 'ZmFrZQ==', 'ZHVtbXkta2V5LTEyNTgvZ2F0ZT0=')

function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  foreach ($secret in $script:fixtureSecrets) { $Detail = $Detail.Replace($secret, '<redacted>', [StringComparison]::Ordinal) }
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
$scanSince = [datetime]::UtcNow.AddMinutes(-1)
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

$scanFiles = @(Get-GateStackFiles -Stack $scanStack -WrittenSinceUtc $scanSince)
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

# The run id comes from the worktree's path, so an earlier run's logs sit in the same folders. Only this run's count.
$dummyKey = 'ZHVtbXkta2V5LTEyNTgvZ2F0ZT0='
$oldLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-earlier-run.log'
Set-Content -LiteralPath $oldLog -Value "key $dummyKey" -Encoding utf8NoBOM
[IO.File]::SetLastWriteTimeUtc($oldLog, $scanSince.AddDays(-1))
$currentFiles = @(Get-GateStackFiles -Stack $scanStack -WrittenSinceUtc $scanSince)
$staleHits = @(Find-GateFilesHoldingSecrets -Path $currentFiles -Secrets @($dummyKey))
Assert-That 'an earlier run''s log holding the key, beside this run''s clean logs, passes the scan' ((Get-Content -Raw -LiteralPath $oldLog).Contains($dummyKey) -and $currentFiles -contains $cleanFile -and $staleHits.Count -eq 0) "found: $($staleHits -join ', ')"
$currentLog = Join-Path $scanStack.Paths.LogDirectory 'grace-server-this-run.log'
Set-Content -LiteralPath $currentLog -Value "key $dummyKey" -Encoding utf8NoBOM
$currentHits = @(Find-GateFilesHoldingSecrets -Path @(Get-GateStackFiles -Stack $scanStack -WrittenSinceUtc $scanSince) -Secrets @($dummyKey))
Assert-That 'a log this run wrote holding the key fails the scan' ($currentHits.Count -eq 1 -and $currentHits[0] -ceq $currentLog) "found: $($currentHits -join ', ')"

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
  $assert = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-That' }, $false))[0].Extent.Text
  $calls = Join-Path $scratch "exit-check-$([guid]::NewGuid().ToString('N')).calls"
  $outcomeTable = @(for ($i = 0; $i -lt $Outcomes.Count; $i++) { "'wt-exitcheck$i' = '$($Outcomes[$i])'" }) -join '; '
  $check = Join-Path $scratch "exit-check-$([guid]::NewGuid().ToString('N')).ps1"
  Set-Content -LiteralPath $check -Encoding utf8NoBOM -Value @(
    'Set-StrictMode -Version 3.0'
    '$ErrorActionPreference = ''Stop'''
    "Import-Module '$(Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1')'"
    $assert
    '$script:failures = [Collections.Generic.List[string]]::new()'
    '$script:owned = New-GateLedger'
    "`$outcomes = [ordered]@{ $outcomeTable }"
    'foreach ($runId in $outcomes.Keys) { [void] (Register-GateLaunch -Ledger $script:owned -Stack ([pscustomobject]@{ RunId = $runId }) -Identity ([pscustomobject]@{ RunId = $runId; StartedTicks = 1 })) }'
    '$port1234Owner = ''stub''; $port5000Owner = ''stub''; $logRoot = ''stub''; $a = $null; $b = $null'
    'function Get-ListenerOwner($Port) { ''stub'' }'
    'function Assert-NoSecretInFiles($Stack, $When) { }'
    "function Stop-OwnedStack(`$Launch, `$Label) { Add-Content -LiteralPath '$calls' -Value `$Launch.Stack.RunId; `$outcome = `$outcomes[`$Launch.Stack.RunId]; if (`$outcome -eq 'throw') { throw 'the launcher state read failed mid-write' }; [pscustomobject]@{ Ok = (`$outcome -eq 'ok'); Error = 'the stub stop did not finish' } }"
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
$exitThrow = Invoke-GateExitCheck @('throw', 'ok')
Assert-That 'a final stop that throws fails the gate, and the other stack still gets its final stop' ($exitThrow.ExitCode -ne 0 -and $exitThrow.Stops -eq 'wt-exitcheck0,wt-exitcheck1' -and $exitThrow.Output -match 'FAIL: the final stop of stack wt-exitcheck0 finishes incomplete: the launcher state read failed mid-write' -and $exitThrow.Output -match 'PASS: the final stop of stack wt-exitcheck1 finishes') "exit $($exitThrow.ExitCode); stops: $($exitThrow.Stops); output: $($exitThrow.Output)"

<#
  Runs the gate's own secret setup, launcher collection, secret check, final block, and closing statements, taken from
  start-debuglocal-isolated.Live.ps1's syntax tree, for two launched stacks whose folders sit in the scratch folder. The
  Service Bus string is written 'SharedAccessKey = <key> '. Stack A starts, hands back a first PAT, and restarts with a
  distinct one, which its log then holds; stack B's AppHost log holds the key. Returns the exit code and the output.
#>
function Invoke-GateEndScanCheck {
  $livePath = Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1'
  $ast = [Management.Automation.Language.Parser]::ParseFile($livePath, [ref] $null, [ref] $null)
  $statements = @($ast.EndBlock.Statements)
  $main = @($statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })[-1]
  $after = @($statements | Where-Object { $_.Extent.StartOffset -gt $main.Extent.EndOffset } | ForEach-Object { $_.Extent.Text })
  $setup = @($statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -in '$script:startedUtc', '$script:secrets', '$script:launched' } | ForEach-Object { $_.Extent.Text })
  $functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in 'Assert-That', 'Assert-NoSecretInFiles', 'Wait-Launchers' }, $false) | ForEach-Object { $_.Extent.Text })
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
    'function Stop-OwnedStack($Launch, $Label) { throw ''the end-scan check owns no launch'' }'
    "`$a = [pscustomobject]@{ Root = '$($stacks[0].Root)'; RunId = '$($stacks[0].RunId)'; Paths = [pscustomobject]@{ StateRoot = '$($stacks[0].Paths.StateRoot)'; LogDirectory = '$($stacks[0].Paths.LogDirectory)' } }"
    "`$b = [pscustomobject]@{ Root = '$($stacks[1].Root)'; RunId = '$($stacks[1].RunId)'; Paths = [pscustomobject]@{ StateRoot = '$($stacks[1].Paths.StateRoot)'; LogDirectory = '$($stacks[1].Paths.LogDirectory)' } }"
    'foreach ($stack in $a, $b) { [void] $script:launched.Add($stack.RunId) }'
    '$null = Wait-Launchers @((Start-Job { [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-first-synthetic''; Error = $null } }))'
    '$null = Wait-Launchers @((Start-Job { [pscustomobject]@{ Ok = $true; Uri = ''http://127.0.0.1:9''; Token = ''grace-pat-1258-restart-synthetic''; Error = $null } }))'
    "Set-Content -LiteralPath '$restartLog' -Value 'Bearer grace-pat-1258-restart-synthetic'"
    "Set-Content -LiteralPath '$appHostLog' -Value 'key ZHVtbXkta2V5LTEyNTgvZ2F0ZT0='"
    "try { } finally $($main.Finally.Extent.Text)"
    $after
  )
  $output = & pwsh -NoProfile -NonInteractive -File $check 2>&1 | Out-String
  return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output; RestartLog = $restartLog; AppHostLog = $appHostLog }
}

# The restart's PAT is not the first start's, and the key's string has spaces around '='; both leaks fail the last scan.
$endScan = Invoke-GateEndScanCheck
$restartNamed = $endScan.Output.Contains("FAIL: no file of stack wt-endscana or of this gate holds a PAT or the Service Bus key at the end of the run found in: $($endScan.RestartLog)", [StringComparison]::Ordinal)
$keyNamed = $endScan.Output.Contains("FAIL: no file of stack wt-endscanb or of this gate holds a PAT or the Service Bus key at the end of the run found in: $($endScan.AppHostLog)", [StringComparison]::Ordinal)
Assert-That 'the last scan finds the restarted stack''s own PAT in its log' ($restartNamed -and $endScan.ExitCode -ne 0) "file named: $restartNamed; exit $($endScan.ExitCode)"
Assert-That 'the last scan finds the Service Bus key alone in an AppHost log' ($keyNamed -and $endScan.ExitCode -ne 0) "file named: $keyNamed; exit $($endScan.ExitCode)"
$endScanLeaks = (Get-Occurrences $endScan.Output 'grace-pat-1258-restart-synthetic') + (Get-Occurrences $endScan.Output 'ZHVtbXkta2V5LTEyNTgvZ2F0ZT0=')
Assert-That 'the last scan names the files and never prints the PAT or the key' ($restartNamed -and $keyNamed -and $endScanLeaks -eq 0) "files named: $($restartNamed -and $keyNamed); secrets in output: $endScanLeaks"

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

<# Runs the gate against two stub worktrees and returns its exit code, output, run ids, and launcher calls. #>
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
    return [pscustomobject]@{
      ExitCode = $gate.ExitCode; Output = $output
      RunA = Get-IsolatedRunId -RepoRoot $roots[0]; RunB = Get-IsolatedRunId -RepoRoot $roots[1]
      CallsA = (@(Get-Content -LiteralPath (Join-Path $roots[0] 'calls.log') -ErrorAction SilentlyContinue) -join ',')
      CallsB = (@(Get-Content -LiteralPath (Join-Path $roots[1] 'calls.log') -ErrorAction SilentlyContinue) -join ',')
    }
  } finally {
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
  $leakPattern = "FAIL: no file of stack $($leaked.RunA) or of this gate holds a PAT or the Service Bus key at the end of the run found in: \S*grace-server-shutdown\.log"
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
  $tornNamed = $torn.Output -match "FAIL: no file of stack $($torn.RunA) or of this gate holds a PAT or the Service Bus key at the end of the run found in: \S*grace-server-startup\.log"
  $tornPrinted = Get-Occurrences $torn.Output 'grace-pat-1258-torn-synthetic'
  Assert-That 'the gate leaves a launch whose identity it can''t read' ($torn.CallsA -eq 'start' -and $torn.Output.Contains('the launch''s identity couldn''t be read', [StringComparison]::Ordinal)) "stack A's launcher calls: $($torn.CallsA); output: $($torn.Output)"
  Assert-That 'a PAT handed back by a launch whose identity can''t be read still fails the last scan, unprinted' ($tornNamed -and $tornPrinted -eq 0 -and $torn.ExitCode -ne 0) "file named: $tornNamed; PATs in output: $tornPrinted; exit $($torn.ExitCode)"

  # A is already running when the gate starts, so the gate refuses before it launches anything. It checks no stack's
  # files, even a file dated after it started that holds the key.
  $refusedA = Join-Path $scratch 'refused a'
  $refusedRunA = Get-IsolatedRunId -RepoRoot $refusedA
  $refusedRunB = Get-IsolatedRunId -RepoRoot (Join-Path $scratch 'refused-b')
  $running = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList "-NoProfile -NonInteractive -Command `"Start-Sleep -Seconds 120 # $(Get-IsolatedRunMarker -RunId $refusedRunA)`"" -PassThru -WindowStyle Hidden
  try {
    foreach ($runId in $refusedRunA, $refusedRunB) {
      $logs = (Get-IsolatedRunPaths -RunId $runId).LogDirectory
      New-Item -ItemType Directory -Path $logs -Force | Out-Null
      $planted = Join-Path $logs 'grace-server-planted.log'
      Set-Content -LiteralPath $planted -Value 'key ZmFrZQ==' -Encoding utf8NoBOM
      [IO.File]::SetLastWriteTimeUtc($planted, [datetime]::UtcNow.AddHours(1))
    }
    $refused = Invoke-StubGate 'refused' (New-StubLauncher 'ok' 'ok') (New-StubLauncher 'ok' 'ok')
  } finally {
    if (-not $running.HasExited) { $running.Kill() }
  }
  $refusedScans = Get-Occurrences $refused.Output 'no file of stack '
  Assert-That 'a gate that refuses a running stack launches nothing and checks no stack''s files' ($refused.Output.Contains('is already running', [StringComparison]::Ordinal) -and $refused.CallsA -eq '' -and $refused.CallsB -eq '' -and $refusedScans -eq 0 -and $refused.ExitCode -ne 0) "refused: $($refused.Output.Contains('is already running', [StringComparison]::Ordinal)); calls: '$($refused.CallsA)' '$($refused.CallsB)'; scans: $refusedScans; exit $($refused.ExitCode)"
  Assert-That 'a stack whose files hold no secret passes the gate''s last scan' ($stopFails.Output -match "PASS: no file of stack $($stopFails.RunB) or of this gate holds a PAT or the Service Bus key at the end of the run") "output: $($stopFails.Output)"
} finally {
  if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

if ($script:failures.Count -gt 0) {
  throw "$($script:failures.Count) check(s) failed:`n$($script:failures -join "`n")"
}

Write-Output 'All live gate ownership checks passed.'
