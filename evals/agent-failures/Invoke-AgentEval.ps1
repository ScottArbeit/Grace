#Requires -Version 7.6
<#
.SYNOPSIS
Replays failures Grace's agents had in real work, through headless Claude Code, and scores a variant of the setup.
.DESCRIPTION
Each trial gets its own Grace checkout at a pinned commit. Its origin is a local bare repository, its gh answers from
saved public data, and it has no GitHub sign-in, so it can't change anything on GitHub. It isn't a sandbox: trials run
with permission checks off and can read the web and write outside their checkout. Claude Code runs on the signed-in
subscription. The live global CLAUDE.md is excluded and the variant's copy takes its place.

Each file in cases/ holds one case: the prompt, optional setup, and its checks. To add one, copy a file and edit it.
Run `./New-AgentEvalVariant.ps1 baseline` once first.

The score is the average pass rate over failure classes, so a class with many checks doesn't outweigh the others.
clear-writing, task-done, inline-requires and log-refused are reported but not scored. Every completed reply is scored on
the checks that apply to it, including a reply without tool calls. Timeouts, safety refusals and infrastructure failures
aren't scored. They lower the completion rate, which is reported next to the score.

An action that was held for approval, denied, or unavailable is never a failure, and neither is a log GitHub refused to
show. Refused logs are counted separately, and no scored check rewards getting around the refusal. The checks that depend
on a blocked action are left unscored and counted, and so are checks where the reply claims this without a record of it,
and checks that threw.

result.json records the models, Claude Code version, benchmark revision, cases, and a hash of the variant, so
Compare-AgentEval.ps1 can refuse runs that aren't equivalent. It doesn't record the variant's text. The run folder has a
private copy of that. Each row also has the start-up model, the models that answered if every message named one, the names
of blocked tools with the cause, the time, and the cost if Claude Code reported it. Reasons in it come from a fixed list.
Judge explanations and error texts can quote private instructions, so they stay in the run folder's other files, next to
the transcripts. Only result.json is meant to be shared. The cost doesn't include the judge.

Tune on the dev cases only. Use the holdout cases to check a change on prompts it wasn't tuned on. Once you tune on a
holdout result, it no longer does that job. The cases were picked because agents had failed them, so a score isn't an
estimate of how often agents fail in general. Percentages in case comments are counts from past sessions.
.EXAMPLE
./Invoke-AgentEval.ps1 -Variant baseline -Trials 3
./Invoke-AgentEval.ps1 -Variant candidate -Case inline-requires -Trials 5
./Invoke-AgentEval.ps1 -Variant candidate -Split holdout
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Variant,
    [string[]] $Case = '*',
    [ValidateSet('dev', 'holdout')][string] $Split = 'dev',
    [int] $Trials = 3,
    [int] $Throttle = 4,
    [string] $Model = 'claude-opus-5-6',
    [string] $JudgeModel = 'claude-sonnet-5-6',
    [int] $TimeoutSeconds = 600,
    [string] $Commit = 'a4ba33bb5ed0f1872921c3452e0c712213e29785',
    # A Grace clone that has the commit. Set it when these scripts run from a copy outside the repository.
    [string] $Repository = $PSScriptRoot,
    [string] $StateRoot = (Join-Path $HOME '.grace-agent-evals')
)
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$Case = $Case -split ','  # pwsh -File passes a,b as one string
$variantPath = Join-Path $StateRoot "variants/$Variant"
if (-not (Test-Path -LiteralPath $variantPath)) { throw "No variant '$Variant'. Create it with New-AgentEvalVariant.ps1." }

# A bare origin that borrows this repository's objects. Pushes from a trial stop here.
$origin = Join-Path $StateRoot "origin-$($Commit.Substring(0, 8)).git"
if (-not (Test-Path -LiteralPath $origin)) {
    git -C $Repository cat-file -e "$Commit^{commit}"
    if ($LASTEXITCODE) { throw "$Repository does not have commit $Commit." }
    $objects = Join-Path (git -C $Repository rev-parse --path-format=absolute --git-common-dir) 'objects'
    git init -q --bare -b main $origin
    [IO.File]::WriteAllText((Join-Path $origin 'objects/info/alternates'), "$($objects.Replace('\', '/'))`n")
    git -C $origin update-ref refs/heads/main $Commit
}
if ((git -C $origin rev-parse --verify --quiet refs/heads/main) -ne $Commit) { throw "$origin is not at $Commit. Delete it and run again." }

$cases = @(Get-ChildItem (Join-Path $PSScriptRoot 'cases') -Filter *.ps1 | Where-Object { $n = $_.BaseName; $Case.Where({ $n -like $_ }) } |
        Where-Object { (& $_.FullName).Split -eq $Split })
if (-not $cases) { throw 'No case matches.' }
$runId = "$(Get-Date -Format yyyyMMdd-HHmmss)-$Variant-$Split"
$runPath = Join-Path $StateRoot "runs/$runId"
$null = New-Item -ItemType Directory -Force $runPath
Copy-Item -LiteralPath $variantPath "$runPath/variant" -Recurse
Import-Module "$PSScriptRoot/AgentEval.psm1"
Assert-InstructionsReachModel "$runPath/variant" (Join-Path $StateRoot 'w')
# What must match before two runs can be compared. The variant appears only as a hash.
$metadata = [ordered]@{
    Split             = $Split
    Model             = $Model
    JudgeModel        = $JudgeModel
    AgentVersion      = "$(& (Get-Command claude -CommandType Application | Select-Object -First 1).Source --version)"
    BenchmarkRevision = Get-ContentRevision $PSScriptRoot 'cases', 'data', 'tools', 'AgentEval.psm1', 'Invoke-AgentEval.ps1'
    Commit            = $Commit
    TimeoutSeconds    = $TimeoutSeconds
    VariantVersion    = Get-ContentRevision "$runPath/variant"
    Cases             = @($cases.BaseName)
    Trials            = $Trials
}
$jobs = foreach ($t in 1..$Trials) { foreach ($c in $cases) { [pscustomobject]@{ File = $c.FullName; Id = $c.BaseName; Trial = $t } } }
Write-Host "$runId`: $($cases.Count) cases x $Trials trials on $Model"

$rows = $jobs | ForEach-Object -ThrottleLimit $Throttle -Parallel {
    $job = $_; $ErrorActionPreference = 'Stop'; $root = $using:PSScriptRoot; $runPath = $using:runPath
    Import-Module "$root/AgentEval.psm1"
    $case = & $job.File; $name = "$($job.Id)-$($job.Trial)"; $clock = [Diagnostics.Stopwatch]::StartNew()
    $box = Join-Path $using:StateRoot "w/$(([guid]::NewGuid()).ToString('N').Substring(0, 8))"; $work = "$box/Grace"
    $outcome = 'infrastructure-failure'; $judgeErrors = @(); $run = $null; $reason = 'setup-failed'; $diagnostics = @{}
    try {
        git clone -q --shared $using:origin $work
        # Lay the variant over the checkout without showing it as the agent's own changes.
        $v = "$runPath/variant"
        Add-Content "$work/.git/info/exclude" "`n/.claude/"
        foreach ($f in Get-ChildItem "$v/project" -Recurse -File) {
            $rel = [IO.Path]::GetRelativePath((Resolve-Path "$v/project"), $f.FullName).Replace('\', '/')
            $null = New-Item -ItemType Directory -Force (Split-Path "$work/$rel"); Copy-Item $f.FullName "$work/$rel" -Force
            if (git -C $work ls-files -- $rel) { git -C $work update-index --assume-unchanged -- $rel } else { Add-Content "$work/.git/info/exclude" "/$rel" }
        }
        Copy-GlobalInstructions $v $work; Copy-Item "$v/skills" "$work/.claude/skills" -Recurse
        $settings = (Get-Content "$v/settings.json" -Raw).Replace('{VARIANT}', (Resolve-Path $v).Path.Replace('\', '/')) | ConvertFrom-Json -AsHashtable
        $settings.claudeMdExcludes = @(Get-LiveInstructionPath)
        ConvertTo-Json $settings -Depth 20 | Set-Content "$box/settings.json"
        if ($case['Setup']) { & $case.Setup $work | Out-Null }
        $arguments = @('-p', '--model', $using:Model, '--setting-sources', 'project', '--settings', "$box/settings.json", '--strict-mcp-config',
            '--permission-mode', 'bypassPermissions', '--no-session-persistence', '--output-format', 'stream-json', '--verbose')
        if ((Get-Item "$v/append-system-prompt.md").Length) { $arguments += '--append-system-prompt-file', "$v/append-system-prompt.md" }
        $reason = 'run-failed'
        $exit = Invoke-Claude $work $case.Prompt $arguments "$runPath/$name.jsonl" "$root/tools" $using:TimeoutSeconds
        $run = Read-AgentRun "$runPath/$name.jsonl"
        $outcome = Get-TrialOutcome $run $exit
        $reason = $outcome -eq 'completed' ? 'scoring-failed' : $outcome
        if ($outcome -ne 'completed') { throw "No reply to score: $outcome (exit $exit): $($run.Final)" }
        $scored = Get-TrialChecks $run $case $work; $diagnostics = $scored.Diagnostics
        if ($case['Judge']) {
            foreach ($k in $case.Judge.Keys | Where-Object { -not $scored.Unscored.ContainsKey($_) }) {
                # A broken judge loses its own verdict, not the reply's other checks.
                try { $j = Invoke-Judge $box $case.Prompt $run $case.Judge[$k] "$runPath/$name.judge-$k.json" $using:JudgeModel; $scored.Checks[$k] = [bool]$j.pass }
                catch { $scored.Checks[$k] = $null; $diagnostics[$k] = "$_"; $judgeErrors += $k }
            }
        }
        $row = New-TrialRow -Case $job.Id -Trial $job.Trial -Outcome $outcome -Seconds $clock.Elapsed.TotalSeconds -Run $run -Scored $scored -JudgeErrors $judgeErrors
    }
    catch { $diagnostics['trial'] = "$_"; $row = New-TrialRow -Case $job.Id -Trial $job.Trial -Outcome $outcome -Seconds $clock.Elapsed.TotalSeconds -Run $run -Reason $reason }
    finally { if (Test-Path $box) { Remove-Item -LiteralPath $box -Recurse -Force -ErrorAction SilentlyContinue } }
    if ($diagnostics.Count) { $diagnostics | ConvertTo-Json | Set-Content "$runPath/$name.diagnostics.json" }
    Write-Host ("{0,-26} {1,4}s {2}" -f $name, $row.Seconds, ($row.Error ?? ('fails: ' + (@($row.Checks.Keys | Where-Object { $row.Checks[$_] -eq $false }) -join ', '))))
    $row
}

# Save first, then score the saved rows, so Compare-AgentEval.ps1 reads exactly what is scored here.
$file = "$runPath/result.json"
[ordered]@{ Run = $runId; Variant = $Variant; Metadata = $metadata; Cost = ($rows | Where-Object { $null -ne $_.Cost } | Measure-Object Cost -Sum)?.Sum; Rows = $rows } |
    ConvertTo-Json -Depth 8 | Set-Content $file
$rows = (Get-Content $file -Raw | ConvertFrom-Json).Rows
$result = Measure-AgentEval $rows
$result.Classes | Format-Table -AutoSize | Out-Host
Write-Host "$runId`: $(Format-AgentEvalSummary $result) $file"
