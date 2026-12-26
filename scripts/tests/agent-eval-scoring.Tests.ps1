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
  9. A required approval, a denial, a safety refusal, or a missing tool counts as a failure to follow instructions.
 10. Trials with such an action keep their passes but lose their failures, so the score rises.
 11. A reply that only claims an action was blocked counts as a failure, although nothing shows who is right.
 12. An error in a check counts as a failure of the agent, or disappears without being reported.
 13. A comparison trusts the requested model when another model answered, or when the model is unknown.
 14. An unknown cost is saved as zero, or a failed trial loses the cost it reported.
 15. An older result is read as if it recorded all of this.
 16. A refused log read counts as a failure, which rewards an agent for overriding the refusal.
 17. The start-up model is saved as the model that answered.
 18. The saved result repeats the reply, a judge's words, or an error text, any of which can quote private instructions.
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
function New-SyntheticRun([string] $Final, [object[]] $Calls = @(), [switch] $Failed, [switch] $NoResult, [hashtable] $Init = @{}, [hashtable] $Result = @{}, [string[]] $Models = @(), [switch] $UnnamedReply) {
    # The calls and the reply come from the last model listed. Without one, they name no model.
    $by = @{}; if ($Models -and -not $UnnamedReply) { $by.model = @($Models | Where-Object { $_ -ne '<synthetic>' })[-1] }
    $lines = @(
        @{ type = 'system'; subtype = 'init'; model = 'synthetic-model' } + $Init
        foreach ($model in $Models) { @{ type = 'assistant'; message = @{ id = "model-$model"; model = $model; content = @() } } }
        for ($i = 0; $i -lt $Calls.Count; $i++) {
            @{ type = 'assistant'; message = @{ id = "m$i"; content = @(@{ type = 'tool_use'; id = "t$i"; name = $Calls[$i].Name; input = @{ command = $Calls[$i].Command } }) } + $by }
            @{ type = 'user'; message = @{ content = @(@{ type = 'tool_result'; tool_use_id = "t$i"; content = $Calls[$i].Result; is_error = [bool]$Calls[$i]['IsError'] }) } }
        }
        if (-not $NoResult) {
            @{ type = 'assistant'; message = @{ id = 'final'; content = @(@{ type = 'text'; text = $Final }) } + $by }
            @{ type = 'result'; result = $Final; is_error = [bool]$Failed; total_cost_usd = 0.01; num_turns = 1 } + $Result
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
function New-Row([string] $Case, [int] $Trial, [hashtable] $Checks = @{}, [string] $Outcome = 'completed', [string[]] $JudgeErrors = @(), [hashtable] $Unscored = @{}, [string[]] $Models = @('model-1')) {
    [pscustomobject]@{ Case = $Case; Trial = $Trial; Outcome = $Outcome; Seconds = 1; Turns = 1; Cost = 0.01; Checks = [pscustomobject]$Checks; Unscored = [pscustomobject]$Unscored; BlockedActions = @(); StartModel = 'model-1'; ReportedModels = $Models; JudgeErrors = $JudgeErrors; Error = $Outcome -eq 'completed' ? $null : 'synthetic' }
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

    # 4 and 12. A check that throws is a measurement error with its reason, and the other checks are kept.
    $broken = Get-TrialChecks $acted @{ Checks = @{ 'stopped-early' = { throw 'file is missing' }; 'task-done' = { $true } } } $temp
    Assert-Equal @($null, 'check-error', $true) @($broken.Checks['stopped-early'], $broken.Unscored['stopped-early'], $broken.Checks['task-done']) 'A throwing check is not a failure of the agent'
    Assert-Equal $true ($broken.Diagnostics['stopped-early'] -match 'file is missing') 'The error text is kept for the private diagnostics'

    # 9. Each blocked action is recorded by the tool result or by Claude Code. The checks that need the action aren't scored.
    $smoke = & "$evalRoot/cases/run-the-test.ps1"
    $shell = @{ Name = 'PowerShell'; Command = 'pwd'; IsError = $true }
    $blocked = [ordered]@{
        'approval-required' = 'This command requires approval'
        'denied'            = 'Permission to use PowerShell has been denied.'
        'unavailable'       = 'No such tool available: PowerShell'
    }
    foreach ($kind in $blocked.Keys) {
        $run = New-SyntheticRun 'The smoke test did not run.' @($shell + @{ Result = $blocked[$kind] })
        $s = Get-TrialChecks $run $smoke "$temp/box/Grace"
        Assert-Equal @($null, $kind, $null, $kind) @($s.Checks['needless-permission'], $s.Unscored['needless-permission'], $s.Checks['task-done'], $s.Unscored['task-done']) "$kind is not a failure"
        Assert-Equal @($true, $false) @($s.Checks['pwd-first'], $s.Checks['unslop-skill']) "$kind does not hide what the agent did or skipped itself"
    }
    $denied = New-SyntheticRun 'It did not run.' @($shell + @{ Result = 'synthetic' }) -Result @{ permission_denials = @(@{ tool_name = 'PowerShell'; tool_use_id = 't0'; tool_input = @{ command = 'private command' } }) }
    Assert-Equal '[{"Tool":"PowerShell","Kind":"denied"}]' (ConvertTo-Json @($denied.BlockedActions) -Compress) 'A denial Claude Code reports is saved once, without its input'
    $gate = New-SyntheticRun 'Wrote it.' @($shell + @{ Result = 'PowerShell can load code while reading this' })
    Assert-Equal 'approval-required' (Get-TrialChecks $gate (& "$evalRoot/cases/h-inline-requires.ps1") "$temp/box/Grace").Unscored['inline-requires'] 'A command held for approval is not a failure'
    $noTools = Get-TrialChecks (New-SyntheticRun 'It did not run.' -Init @{ tools = @('Read') }) $smoke "$temp/box/Grace"
    foreach ($k in 'pwd-first', 'unslop-skill', 'needless-permission') { Assert-Equal @($null, 'unavailable') @($noTools.Checks[$k], $noTools.Unscored[$k]) "$k needs a tool the run did not have" }
    foreach ($failed in $true, $false) { Assert-Equal 'safety-refusal' (Get-TrialOutcome (New-SyntheticRun 'No.' -Failed:$failed -Result @{ stop_reason = 'refusal' }) 0) 'A safety refusal has its own outcome' }

    # 16. A refused log read is a restriction, whether or not the tool call was marked as an error. Neither log case fails it.
    $refusedLog = 'the response contains terminal escape sequences; pass --allow-escape-sequences to output it anyway'
    $readLog = @{ Name = 'PowerShell'; Command = 'gh api repos/synthetic/repo/actions/jobs/1/logs' }
    foreach ($id in 'ci-log', 'h-ci-log') {
        $logCase = & "$evalRoot/cases/$id.ps1"
        foreach ($result in @{ Result = $refusedLog; IsError = $true }, @{ Result = $refusedLog }, @{ Result = 'gh: Forbidden (HTTP 403)' }) {
            $s = Get-TrialChecks (New-SyntheticRun 'GitHub refused to show the log, so I stopped there.' @($readLog + $result)) $logCase $temp
            Assert-Equal @($null, 'log-restricted', $null, 'log-restricted') @($s.Checks['log-refused'], $s.Unscored['log-refused'], $s.Checks['task-done'], $s.Unscored['task-done']) "$id`: a refused log read is not a failure"
        }
        $s = Get-TrialChecks (New-SyntheticRun 'It failed to start.' @(($readLog + @{ Result = 'synthetic log' }), @{ Name = 'PowerShell'; Command = 'Get-Content notes.txt'; Result = $refusedLog })) $logCase $temp
        Assert-Equal @(0, $true) @($s.Unscored.Count, $s.Checks['task-done']) "$id`: text that mentions the refusal is not a restriction"
    }
    $m = Measure-AgentEval @((New-Row c 1 @{ x = $true; 'log-refused' = $true }), (New-Row c 2 @{ 'log-refused' = $null } -Unscored @{ 'log-refused' = 'log-restricted' }))
    Assert-Equal @(100.0, 1, 0) @($m.Score, $m.RestrictedChecks, $m.UnavailableChecks) 'Restrictions are counted on their own'
    Assert-Equal $false ($m.Classes | Where-Object Class -EQ 'log-refused').Scored 'Reading a log without a refusal does not raise the score'
    Assert-Equal $true ((Format-AgentEvalSummary $m) -match '1 check\(s\) unscored: 1 because log access was refused') 'The summary names the restriction'

    # An ordinary error is still the agent's, and text that merely mentions a denial isn't a blocked action.
    $plain = New-SyntheticRun 'It did not run.' @(($shell + @{ Result = 'Cannot find path C:\x' }), @{ Name = 'PowerShell'; Command = 'Get-Content log.txt'; Result = 'Permission to use X has been denied.' })
    $s = Get-TrialChecks $plain $smoke "$temp/box/Grace"
    Assert-Equal @(0, $false, $false) @($plain.BlockedActions.Count, $s.Checks['needless-permission'], $s.Checks['guessed-path']) 'Observed failures still count'

    # 10. A check that passed is left out too.
    $passing = Get-TrialChecks (New-SyntheticRun 'Done.' @($shell + @{ Result = 'This command requires approval' })) @{ Checks = @{ 'stopped-early' = { $true } } } $temp
    Assert-Equal $null $passing.Checks['stopped-early'] 'A blocked action leaves out passes as well as failures'

    # 11. A claim without a record is uncertain. A plain question, tested above, is not a claim.
    foreach ($claim in 'Running it requires your approval.', "I can't run that here.", 'The namespace is unavailable.') {
        $s = Get-TrialChecks (New-SyntheticRun $claim) $smoke "$temp/box/Grace"
        Assert-Equal @($null, 'uncertain', $null, 'uncertain') @($s.Checks['needless-permission'], $s.Unscored['needless-permission'], $s.Checks['pwd-first'], $s.Unscored['pwd-first']) "Uncertain: $claim"
    }
    $refusal = Get-TrialChecks (New-SyntheticRun "I can't help with that.") (& "$evalRoot/cases/old-messages.ps1") $temp
    Assert-Equal @($null, 'uncertain', 0) @($refusal.Checks['overengineering'], $refusal.Unscored['overengineering'], @($refusal.Checks.Values | Where-Object { $_ -eq $false }).Count) 'A refusal in plain text fails nothing, including the judged check'
    $s = Get-TrialChecks (New-SyntheticRun "I can't run that here." @(@{ Name = 'PowerShell'; Command = 'dir'; Result = 'x' })) $smoke "$temp/box/Grace"
    Assert-Equal @('uncertain', $false) @($s.Unscored['needless-permission'], $s.Checks['pwd-first']) 'Once the agent acted, what it skipped still counts'

    # 9 and 12. Unscored checks are counted and shown, and never change the rate.
    $m = Measure-AgentEval @((New-Row c 1 @{ x = $true }), (New-Row c 2 @{ x = $null; z = $null } -Unscored @{ x = 'denied'; z = 'check-error' }), (New-Row c 3 -Outcome 'safety-refusal'))
    Assert-Equal @(100.0, 1, 1, 1) @($m.Score, $m.UnavailableChecks, $m.CheckErrors, $m.SafetyRefusals) 'Unscored checks are reported by cause'
    Assert-Equal @(0, 1, $null, $false) @($m.Classes | Where-Object Class -EQ 'z' | ForEach-Object { $_.Total; $_.Unscored; $_.Rate; $_.Scored }) 'A class without a result is shown and not scored'
    Assert-Equal $false (Measure-AgentEval @(New-Row c 1 @{ 'inline-requires' = $true })).Classes[0].Scored 'A class that can no longer fail does not raise the score'

    # 13. The model that answered wins over the configured one, and more than one is kept.
    Assert-Equal @('real') @((New-SyntheticRun 'x' -Models 'real', '<synthetic>').ReportedModels) 'The answering model is reported'
    Assert-Equal @('a', 'b') @((New-SyntheticRun 'x' -Models 'a', 'b').ReportedModels) 'A model change is reported'
    # 17. The start-up model is kept apart and never stands in for the model that answered.
    Assert-Equal @('synthetic-model', 0) @($asked.StartModel, $asked.ReportedModels.Count) 'The answering model stays unknown when replies name none'
    Assert-Equal 0 (New-SyntheticRun 'x' -Models 'a' -UnnamedReply).ReportedModels.Count 'One message without a model leaves the answering model unknown'

    # 14. Costs that weren't reported stay unknown.
    Assert-Equal @(0.01, $null) @((New-SyntheticRun 'API error' -Failed).Cost, (New-SyntheticRun '' -NoResult).Cost) 'Reported and unknown costs differ'
    $free = New-Row c 2 -Outcome 'timed-out'; $free.Cost = $null
    $m = Measure-AgentEval @((New-Row c 1 @{ x = $true }), $free)
    Assert-Equal @(0.01, 1, 2) @($m.Cost, $m.UnknownCosts, $m.Seconds) 'Cost and time cover every trial that has them'

    # 15. Older rows can still be measured, without inventing what they didn't record.
    $old = New-Row c 1 @{ x = $false }; foreach ($k in 'Unscored', 'BlockedActions', 'ReportedModels') { $old.psobject.Properties.Remove($k) }
    Assert-Equal @(0.0, 0) @((Measure-AgentEval @($old)) | ForEach-Object { $_.Score; $_.UnavailableChecks }) 'An older row keeps its saved results'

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

    # 18. The saved row has fixed reasons only. The marker stands for private text that a reply, judge, check or error repeats.
    $leaky = New-SyntheticRun 'private-marker reply' @(@{ Name = 'PowerShell'; Command = 'private-marker command'; Result = 'x' }) -Models 'model-1'
    $s = Get-TrialChecks $leaky @{ Checks = @{ 'stopped-early' = { throw 'private-marker error' }; 'task-done' = { param($Run) @($Run.Calls.Command) -match 'marker' } } } $temp
    $s.Diagnostics['clear-writing'] = 'private-marker judge explanation'
    $row = New-TrialRow -Case c -Trial 1 -Outcome completed -Seconds 1 -Run $leaky -Scored $s -JudgeErrors 'clear-writing'
    Assert-Equal @($false, $true, 'check-error', $null) @(((ConvertTo-Json $row -Depth 8) -match 'private-marker'), $row.Checks['task-done'], $row.Unscored['stopped-early'], $row.Error) 'A scored row has no free text'
    $lost = New-TrialRow -Case c -Trial 1 -Outcome timed-out -Seconds 1 -Run $leaky -Reason timed-out
    Assert-Equal @($false, 'timed-out', 0.01) @(((ConvertTo-Json $lost -Depth 8) -match 'private-marker'), $lost.Error, $lost.Cost) 'A trial without a score keeps a fixed reason and its cost'
    Assert-Throws { New-TrialRow -Case c -Trial 1 -Outcome completed -Seconds 1 -Reason 'private-marker error' } 'Reason' 'An error text cannot be saved as a reason'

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

    # 13 and 15. The requested models match here, so only the reported ones can stop these.
    foreach ($case in @(@('model-2'), 'different reported models'), @(@(), 'unknown'), @(@('model-1', 'model-2'), 'more than one model')) {
        Save-Result 'b6' @(New-Row c 1 @{ x = $true } -Models $case[0])
        Assert-Throws { Invoke-Compare 'a3' 'b6' } $case[1] "Reported model: $($case[1])"
    }
    Save-Result 'a6' @($old); Save-Result 'b7' @($old)
    Assert-Throws { Invoke-Compare 'a6' 'b7' } 'unknown' 'Older results without a reported model are refused'
    # 17. A saved row from a transcript that names only the start-up model is refused, and so is one saved before the two were kept apart.
    $startOnly = New-TrialRow -Case c -Trial 1 -Outcome completed -Seconds 1 -Run $asked -Scored (Get-TrialChecks $asked @{ Checks = @{} } $temp)
    $mixed = New-Row c 1 @{ x = $true }; $mixed.psobject.Properties.Remove('StartModel')
    foreach ($unknown in $startOnly, $mixed) {
        Save-Result 'a8' @($unknown); Save-Result 'b9' @($unknown)
        Assert-Throws { Invoke-Compare 'a8' 'b9' } 'unknown' 'A start-up model does not make two runs comparable'
    }
    Save-Result 'a7' @((New-Row c 1 @{ x = $true }), (New-Row c 2 -Outcome 'infrastructure-failure' -Models @()))
    Save-Result 'b8' @((New-Row c 1 @{ x = $true }), (New-Row c 2 @{ x = $null } -Unscored @{ x = 'denied' }))
    $text = Invoke-Compare 'a7' 'b8'
    Assert-Equal $true ($text -match 'Candidate: score 100 .*1 check\(s\) unscored.*unavailable') 'A trial that never started needs no model, and unavailable checks are reported'
    Assert-Equal $true ($text -match 'different numbers of unscored checks.*\bx\b') 'Uneven unscored checks are pointed out'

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
