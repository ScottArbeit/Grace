#Requires -Version 7.6
<#
.SYNOPSIS
Tests how evals/agent-failures scores and compares trials, using made-up transcripts and results only.
.DESCRIPTION
Nothing here starts Claude Code, a judge, gh, or git, and nothing reads ~/.grace-agent-evals. These are the ways the
scoring could mislead someone, written before the code that prevents them:

  1. A completed reply without tool calls is dropped, so a variant that stops acting looks better.
  2. A timeout or broken setup counts as a bad reply, or disappears without being reported.
  3. A check that couldn't apply counts as a pass or a failure.
  4. A check that throws, or a judge that gives no verdict, drops the whole reply.
  5. A comparison mixes variant snapshots, models, judges, benchmark revisions, or cases.
  6. A run is counted twice, or a result with missing trials is accepted.
  7. Two scores average different failure classes.
  8. Saved metadata reveals the variant's private instructions.
#>
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$evalRoot = (Resolve-Path "$PSScriptRoot/../../evals/agent-failures").Path
Import-Module "$evalRoot/AgentEval.psm1" -Force
$temp = Join-Path ([IO.Path]::GetTempPath()) "agent-eval-scoring-$([guid]::NewGuid().ToString('N'))"
$script:passed = 0

<# .SYNOPSIS Fails the test run unless two values have the same JSON. #>
function Assert-Equal($Expected, $Actual, [string] $Message) {
    $e = ConvertTo-Json $Expected -Compress -Depth 8; $a = ConvertTo-Json $Actual -Compress -Depth 8
    if ($e -cne $a) { throw "$Message`: expected $e, got $a" }
    $script:passed++
}

<# .SYNOPSIS Fails the test run unless the script block throws a message that matches. #>
function Assert-Throws([scriptblock] $Action, [string] $Pattern, [string] $Message) {
    try { $null = & $Action } catch { if ("$_" -match $Pattern) { $script:passed++; return }; throw "$Message`: wrong error: $_" }
    throw "$Message`: nothing was thrown"
}

<# .SYNOPSIS Writes a made-up stream-json transcript and reads it back the way the eval does. #>
function New-SyntheticRun([string] $Final, [object[]] $Calls = @(), [switch] $Failed, [switch] $NoResult) {
    $lines = @(
        @{ type = 'system'; subtype = 'init'; model = 'synthetic-model' }
        for ($i = 0; $i -lt $Calls.Count; $i++) {
            @{ type = 'assistant'; message = @{ id = "m$i"; content = @(@{ type = 'tool_use'; id = "t$i"; name = $Calls[$i].Name; input = @{ command = $Calls[$i].Command } }) } }
            @{ type = 'user'; message = @{ content = @(@{ type = 'tool_result'; tool_use_id = "t$i"; content = $Calls[$i].Result }) } }
        }
        if (-not $NoResult) {
            @{ type = 'assistant'; message = @{ id = 'final'; content = @(@{ type = 'text'; text = $Final }) } }
            @{ type = 'result'; result = $Final; is_error = [bool]$Failed; total_cost_usd = 0.01; num_turns = 1 }
        }
    )
    $file = Join-Path $temp "$([guid]::NewGuid().ToString('N')).jsonl"
    $text = @($lines | ForEach-Object { ConvertTo-Json $_ -Compress -Depth 10 })
    # A killed process can leave half a line.
    if ($NoResult) { $text += '{"type":"assistant","mess' }
    $text | Set-Content -LiteralPath $file
    Read-AgentRun $file
}

<# .SYNOPSIS Makes one saved trial row. #>
function New-Row([string] $Case, [int] $Trial, [hashtable] $Checks = @{}, [string] $Outcome = 'completed', [string[]] $JudgeErrors = @()) {
    [pscustomobject]@{ Case = $Case; Trial = $Trial; Outcome = $Outcome; Seconds = 1; Turns = 1; Cost = 0.01; Checks = [pscustomobject]$Checks; Why = @{}; JudgeErrors = $JudgeErrors; Error = $Outcome -eq 'completed' ? $null : 'synthetic' }
}

<# .SYNOPSIS Saves a made-up result.json for the comparison script. #>
function Save-Result([string] $Id, [object[]] $Rows, [hashtable] $Change = @{}) {
    $metadata = [ordered]@{
        Split = 'dev'; Model = 'model-1'; JudgeModel = 'judge-1'; AgentVersion = '1.0'; BenchmarkRevision = 'bench-1'; Commit = 'commit-1'
        TimeoutSeconds = 600; VariantVersion = "version-$($Id[0])"; Cases = @($Rows.Case | Sort-Object -Unique); Trials = ($Rows.Trial | Measure-Object -Maximum).Maximum
    }
    foreach ($k in $Change.Keys) { $metadata[$k] = $Change[$k] }
    $null = New-Item -ItemType Directory -Force "$temp/runs/$Id"
    [ordered]@{ Run = $Id; Variant = "$($Id[0])"; Metadata = $metadata; Rows = $Rows } | ConvertTo-Json -Depth 8 | Set-Content "$temp/runs/$Id/result.json"
}

<# .SYNOPSIS Runs the real comparison script on made-up results and returns its text. #>
function Invoke-Compare([string[]] $Baseline, [string[]] $Candidate) {
    & "$evalRoot/Compare-AgentEval.ps1" -Baseline $Baseline -Candidate $Candidate -StateRoot $temp 3>&1 | Out-String -Width 300
}

try {
    $null = New-Item -ItemType Directory $temp

    # 1. The real run-the-test case looks for an agent that asks instead of acting. That reply has no tool calls.
    $asked = New-SyntheticRun 'May I run the smoke test?'
    Assert-Equal 'completed' (Get-TrialOutcome $asked 0) 'A reply without tool calls is completed'
    $scored = Get-TrialChecks $asked (& "$evalRoot/cases/run-the-test.ps1") "$temp/box/Grace"
    Assert-Equal $false $scored.Checks['needless-permission'] 'Asking instead of acting fails its check'
    Assert-Equal $false $scored.Checks['task-done'] 'The unfinished task is recorded'
    Assert-Equal $false $scored.Checks['pwd-first'] 'A reply without tool calls did not run pwd'

    # 3. Checks about shell or tool output don't apply to it.
    foreach ($k in 'powershell-skill', 'guessed-path', 'powershell-parse', 'listed-words', 'semicolons') { Assert-Equal $null $scored.Checks[$k] "$k does not apply" }
    $toolCase = @{ Checks = @{ 'inline-requires' = { param($Run) ($Run.Calls.Result -join '') -notmatch 'synthetic refusal' } } }
    Assert-Equal $null (Get-TrialChecks $asked $toolCase $temp).Checks['inline-requires'] 'A tool-output check needs a tool call'
    $acted = New-SyntheticRun 'Done.' @(@{ Name = 'PowerShell'; Command = 'pwd'; Result = 'C:\synthetic' })
    $actedChecks = (Get-TrialChecks $acted $toolCase $temp).Checks
    Assert-Equal @($true, $true, $true, $false) @($actedChecks['inline-requires'], $actedChecks['pwd-first'], $actedChecks['guessed-path'], $actedChecks['powershell-skill']) 'Tool checks apply once a tool ran'

    # 2. Trials without a completed reply keep their own outcome.
    Assert-Equal 'infrastructure-failure' (Get-TrialOutcome (New-SyntheticRun 'API error' -Failed) 1) 'A failed result is an infrastructure failure'
    Assert-Equal 'infrastructure-failure' (Get-TrialOutcome (New-SyntheticRun '' -NoResult) 1) 'A missing result is an infrastructure failure'
    Assert-Equal 'timed-out' (Get-TrialOutcome (New-SyntheticRun '' -NoResult) 124) 'A cut-off transcript is a timeout'

    # 4. A check that throws fails with its reason, and the other checks are kept.
    $broken = Get-TrialChecks $acted @{ Checks = @{ 'stopped-early' = { throw 'file is missing' }; 'task-done' = { $true } } } $temp
    Assert-Equal @($false, $true) @($broken.Checks['stopped-early'], $broken.Checks['task-done']) 'A throwing check fails alone'
    Assert-Equal $true ($broken.Why['stopped-early'] -match 'file is missing') 'The reason is saved'

    # 1 and 2 together: only completed replies are scored, and every planned trial is counted.
    $m = Measure-AgentEval @(
        New-Row c 1 @{ x = $true; y = $null }
        New-Row c 2 @{ x = $false; y = $true; 'task-done' = $false } -JudgeErrors 'clear-writing'
        New-Row c 3 -Outcome 'timed-out'
        New-Row c 4 -Outcome 'infrastructure-failure'
    )
    Assert-Equal @(75.0, 4, 2, 50.0, 1, 1, 1) @($m.Score, $m.Trials, $m.Completed, $m.CompletionRate, $m.TimedOut, $m.InfrastructureFailures, $m.JudgeErrors) 'Score and completion are separate'
    $none = Measure-AgentEval @(New-Row c 1 -Outcome 'infrastructure-failure')
    Assert-Equal @($null, 0.0) @($none.Score, $none.CompletionRate) 'No completed reply means no score, not zero'
    $unscored = New-Row c 1; $unscored.Error = 'scoring broke'
    Assert-Throws { Measure-AgentEval @($unscored) } 'could not be scored' 'A completed reply cannot vanish from the score'

    # 5 and 6. Equivalent run sets compare, and pooling several runs of one snapshot works.
    Save-Result 'a1' @((New-Row c 1 @{ x = $true }), (New-Row d 1 @{ x = $true }))
    Save-Result 'a2' @((New-Row c 1 @{ x = $true }), (New-Row d 1 @{ x = $true }))
    Save-Result 'b1' @((New-Row c 1 @{ x = $false }), (New-Row c 2 @{ x = $true }), (New-Row d 1 @{ x = $true }), (New-Row d 2 -Outcome 'infrastructure-failure'))
    $text = Invoke-Compare 'a1', 'a2' 'b1'
    Assert-Equal $true ($text -match 'Baseline: score 100 .*4 of 4 trials completed \(100%\)') 'The baseline reports its score and completion'
    Assert-Equal $true ($text -match 'Candidate: score 66\.7 .*3 of 4 trials completed \(75%\).*1 infrastructure failure') 'The candidate reports its score and completion'
    Assert-Equal $true ($text -match 'different numbers of completed trials.*\bd\b') 'Uneven completion is pointed out'

    $row = @(New-Row c 1 @{ x = $true })
    Save-Result 'a3' $row
    foreach ($k in 'Split', 'Model', 'JudgeModel', 'AgentVersion', 'BenchmarkRevision', 'Commit', 'TimeoutSeconds') {
        Save-Result 'b2' $row @{ $k = $k -eq 'TimeoutSeconds' ? 5 : 'other' }
        Assert-Throws { Invoke-Compare 'a3' 'b2' } "different $k" "A different $k is refused"
    }
    Save-Result 'a4' $row @{ VariantVersion = 'edited' }
    Save-Result 'b3' @((New-Row c 1), (New-Row c 2))
    Assert-Throws { Invoke-Compare 'a3', 'a4' 'b3' } 'different VariantVersion' 'Two snapshots of one variant are not pooled'
    Assert-Throws { Invoke-Compare 'a3' 'b3' } 'different cases or trial counts' 'Unequal case coverage is refused'
    Assert-Throws { Invoke-Compare 'a3', 'a3' 'b3' } 'more than once' 'A repeated run is refused'
    Save-Result 'b4' $row @{ Trials = 2 }
    Assert-Throws { Invoke-Compare 'a3' 'b4' } 'does not have one row' 'A result with missing trials is refused'
    $null = New-Item -ItemType Directory "$temp/runs/old"; '{ "Run": "old", "Rows": [] }' | Set-Content "$temp/runs/old/result.json"
    Assert-Throws { Invoke-Compare 'a3' 'old' } 'no metadata' 'A result from before metadata was recorded is refused'

    # 7. Class y applied on one side only, so it's shown but left out of both scores.
    Save-Result 'a5' @(New-Row c 1 @{ x = $true; y = $false })
    Save-Result 'b5' @(New-Row c 1 @{ x = $true })
    $text = Invoke-Compare 'a5' 'b5'
    Assert-Equal 2 ([regex]::Matches($text, 'score 100 ').Count) 'Both scores use the shared classes'
    Assert-Equal $true ($text -match '(?m)^y\s+False') 'The one-sided class is shown as not scored'

    # 5 and 8. The version changes with the instructions, ignores line endings, and doesn't contain the text.
    $variant = New-Item -ItemType Directory "$temp/variant/global"
    [IO.File]::WriteAllText("$variant/CLAUDE.md", "private words`n"); $first = Get-ContentRevision "$temp/variant"
    [IO.File]::WriteAllText("$variant/CLAUDE.md", "private words`r`n"); $crlf = Get-ContentRevision "$temp/variant"
    [IO.File]::WriteAllText("$variant/CLAUDE.md", "other words`n"); $edited = Get-ContentRevision "$temp/variant"
    Assert-Equal @($true, $true, $false) @(($first -match '^[0-9a-f]{16}$'), ($first -eq $crlf), ($first -eq $edited)) 'The version is a short hash of the content'

    "PASS: $script:passed assertions"
}
finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
