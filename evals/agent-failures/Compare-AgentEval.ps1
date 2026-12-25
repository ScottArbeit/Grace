#Requires -Version 7.6
<#
.SYNOPSIS
Shows pass rates for two or more variants side by side, pooling every saved run of each variant.
.DESCRIPTION
Scores the checks that every case shares again from the saved transcripts, so a changed rule applies to old runs too.
.PARAMETER ExcludeCase
Cases to leave out, for example one that changed between runs.
.PARAMETER Since
Ignores runs whose ID sorts before this value, such as 20261224-17.
.EXAMPLE
./Compare-AgentEval.ps1 baseline, candidate
./Compare-AgentEval.ps1 baseline, candidate -Split holdout
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]] $Variant,
    [ValidateSet('dev', 'holdout')][string] $Split = 'dev',
    [string[]] $ExcludeCase = @(),
    [string] $Since = '',
    [string] $StateRoot = (Join-Path $HOME '.grace-agent-evals')
)
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/AgentEval.psm1"
$Variant = $Variant -split ','
$setups = @{}; $scores = [ordered]@{}; $table = [ordered]@{}
foreach ($v in $Variant) {
    $runs = @(Get-ChildItem "$StateRoot/runs" -Directory | Where-Object { $_.Name -ge $Since -and $_.Name -match "^\d{8}-\d{6}-$([regex]::Escape($v))-$Split$" })
    $files = @($runs | ForEach-Object { "$($_.FullName)/result.json" } | Where-Object { Test-Path $_ })
    $errors = 0
    $rows = @(foreach ($file in $files) {
            $saved = Get-Content $file -Raw | ConvertFrom-Json
            $setups["$($saved.Model) at $($saved.psobject.Properties['Commit']?.Value ?? 'an unrecorded commit')"] = $true
            foreach ($row in $saved.Rows | Where-Object Case -NotIn $ExcludeCase) {
                if ($row.Error) { $errors++; continue }
                $case = & "$PSScriptRoot/cases/$($row.Case).ps1"
                $common = Get-CommonChecks (Read-AgentRun "$(Split-Path $file)/$($row.Case)-$($row.Trial).jsonl") @($case['AllowedWords'] ?? @())
                foreach ($k in $common.Keys | Where-Object { -not $case.Checks.ContainsKey($_) }) { $row.Checks | Add-Member $k $common[$k] -Force }
                $row
            }
        })
    if (-not $rows) { throw "No finished $Split runs of '$v'." }
    $m = Measure-AgentEval $rows
    $cost = ($rows | Measure-Object Cost -Average).Average; $seconds = ($rows | Measure-Object Seconds -Average).Average
    $scores[$v] = '{0} ({1} trials, ${2:n2} and {3:n0} s each, {4} more without a result)' -f $m.Score, $rows.Count, $cost, $seconds, $errors
    foreach ($c in $m.Classes) {
        if (-not $table.Contains($c.Class)) { $table[$c.Class] = [ordered]@{ Class = $c.Class; Scored = $c.Scored } }
        $table[$c.Class][$v] = '{0,3:n0}% {1}/{2}' -f $c.Rate, $c.Passed, $c.Total
    }
}
$table.Values | ForEach-Object { $row = $_; foreach ($v in $Variant) { if (-not $row.Contains($v)) { $row[$v] = '-' } }; [pscustomobject]$row } | Format-Table -AutoSize
foreach ($v in $scores.Keys) { "$v`: $($scores[$v])" }
if ($setups.Count -gt 1) { Write-Warning "These runs used different models or commits: $($setups.Keys -join ', ')" }
