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
clear-writing and task-done are reported but not scored.
Tune on the dev cases only. Use the holdout cases to confirm that a change helps on prompts it wasn't tuned on.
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
$jobs = foreach ($t in 1..$Trials) { foreach ($c in $cases) { [pscustomobject]@{ File = $c.FullName; Id = $c.BaseName; Trial = $t } } }
Write-Host "$runId`: $($cases.Count) cases x $Trials trials on $Model"

$rows = $jobs | ForEach-Object -ThrottleLimit $Throttle -Parallel {
    $job = $_; $ErrorActionPreference = 'Stop'; $root = $using:PSScriptRoot; $runPath = $using:runPath
    Import-Module "$root/AgentEval.psm1"
    $case = & $job.File; $name = "$($job.Id)-$($job.Trial)"; $clock = [Diagnostics.Stopwatch]::StartNew()
    $box = Join-Path $using:StateRoot "w/$(([guid]::NewGuid()).ToString('N').Substring(0, 8))"; $work = "$box/Grace"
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
        $exit = Invoke-Claude $work $case.Prompt $arguments "$runPath/$name.jsonl" "$root/tools" $using:TimeoutSeconds
        $run = Read-AgentRun "$runPath/$name.jsonl"
        if (-not $run.Ok -or -not $run.Calls.Count) { throw "Claude Code did not finish (exit $exit): $($run.Final)" }
        $checks = Get-CommonChecks $run @($case['AllowedWords'] ?? @()); $why = @{}
        foreach ($k in $case.Checks.Keys) { $checks[$k] = & $case.Checks[$k] $run $work }
        if ($case['Judge']) {
            foreach ($k in $case.Judge.Keys) { $j = Invoke-Judge $box $case.Prompt $run $case.Judge[$k] "$runPath/$name.judge-$k.json" $using:JudgeModel; $checks[$k] = [bool]$j.pass; $why[$k] = $j.why }
        }
        $row = [pscustomobject]@{ Case = $job.Id; Trial = $job.Trial; Seconds = [int]$clock.Elapsed.TotalSeconds; Turns = $run.Turns; Cost = $run.Cost; Checks = $checks; Why = $why; Error = $null }
    }
    catch { $row = [pscustomobject]@{ Case = $job.Id; Trial = $job.Trial; Seconds = [int]$clock.Elapsed.TotalSeconds; Turns = 0; Cost = 0; Checks = @{}; Why = @{}; Error = "$_" } }
    finally { if (Test-Path $box) { Remove-Item -LiteralPath $box -Recurse -Force -ErrorAction SilentlyContinue } }
    Write-Host ("{0,-26} {1,4}s {2}" -f $name, $row.Seconds, ($row.Error ?? ('fails: ' + (@($row.Checks.Keys | Where-Object { $row.Checks[$_] -eq $false }) -join ', '))))
    $row
}

# Save first, then score the saved rows, so Compare-AgentEval.ps1 reads exactly what is scored here.
$file = "$runPath/result.json"
[ordered]@{ Run = $runId; Variant = $Variant; Split = $Split; Model = $Model; Commit = $Commit; Trials = $Trials; Cost = ($rows | Measure-Object Cost -Sum).Sum; Rows = $rows } |
    ConvertTo-Json -Depth 8 | Set-Content $file
$rows = (Get-Content $file -Raw | ConvertFrom-Json).Rows
$result = Measure-AgentEval $rows
$result.Classes | Format-Table -AutoSize | Out-Host
Write-Host "Score $($result.Score); $(@($rows | Where-Object Error).Count) trials without a result. $file"
