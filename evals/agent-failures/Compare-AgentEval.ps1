#Requires -Version 7.6
<#
.SYNOPSIS
Shows pass rates for two sets of saved runs side by side.
.DESCRIPTION
Name the runs on each side. Runs on one side must come from the same variant snapshot. Both sides must have the same
split, models, Claude Code version, benchmark revision, commit, time limit, cases, and trials per case. Anything else
stops the comparison. It uses the checks saved with each run and never scores old transcripts with newer rules.

The score covers completed replies only, over the failure classes that applied on both sides. Read it with the
completion rates: trials that timed out or failed to run are missing from it, and they may not be missing at random. The
same goes for checks left unscored because log access was refused, or an action was held for approval, denied, unavailable,
or uncertain.

Every completed trial must have reported the same answering model. The start-up model doesn't count as one. Results saved
before the two were recorded separately can't be compared, and neither can results from before metadata was recorded. Run
those variants again. The old files stay as they are, and nothing guesses the missing values.

The numbers describe these trials. Trials of one case are related, the cases were picked because agents had failed them,
and no significance test is done. A difference here doesn't show that a change helps on other work. When a variant
changes several things at once, the difference can't be credited to one of them.
.PARAMETER Baseline
IDs of the runs on the first side. A run ID is the name of its folder in ~/.grace-agent-evals/runs.
.PARAMETER Candidate
IDs of the runs on the second side.
.EXAMPLE
./Compare-AgentEval.ps1 -Baseline 20261224-170000-baseline-dev -Candidate 20261224-180000-candidate-dev
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]] $Baseline,
    [Parameter(Mandatory)][string[]] $Candidate,
    [string] $StateRoot = (Join-Path $HOME '.grace-agent-evals')
)
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/AgentEval.psm1"

<# .SYNOPSIS Reads the saved results of the named runs. #>
function Read-SavedRun([string[]] $Id) {
    # pwsh -File passes a,b as one string.
    foreach ($i in $Id -split ',') { Get-Content -LiteralPath (Join-Path $StateRoot "runs/$i/result.json") -Raw | ConvertFrom-Json }
}

$result = Compare-AgentRunSet @(Read-SavedRun $Baseline) @(Read-SavedRun $Candidate)
$result.Classes | Format-Table -AutoSize
foreach ($side in 'Baseline', 'Candidate') { "$side`: $(Format-AgentEvalSummary $result.$side) Variant version $($result."${side}Version")." }
if ($result.UnevenCases) { Write-Warning "These cases have different numbers of completed trials on each side: $($result.UnevenCases -join ', ')" }
if ($result.UnevenChecks) { Write-Warning "These classes have different numbers of unscored checks on each side: $($result.UnevenChecks -join ', ')" }
"Model reported by the trials: $($result.ReportedModel ? $result.ReportedModel : 'none')."
'These numbers describe the listed trials only. No significance test was done.'
