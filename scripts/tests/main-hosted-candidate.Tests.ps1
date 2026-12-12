[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$script:candidateScript = Join-Path $PSScriptRoot '../main-hosted-candidate.ps1'
$candidate = 'a' * 40
$newer = 'b' * 40
$summaryPath = Join-Path ([IO.Path]::GetTempPath()) "grace-1218-$([guid]::NewGuid().ToString('N')).md"
$outputPath = Join-Path ([IO.Path]::GetTempPath()) "grace-1218-$([guid]::NewGuid().ToString('N')).out"
$oldSummary = $env:GITHUB_STEP_SUMMARY
$oldOutput = $env:GITHUB_OUTPUT

# Replaces the GitHub CLI: answers the tip lookup and records every call. The state is global because these stubs run
# inside the candidate script's own scope.
function gh {
    $global:graceCandidateTest.calls.Add(($args -join ' '))
    $global:LASTEXITCODE = $global:graceCandidateTest.tipExit
    return $global:graceCandidateTest.tipLines
}

# Replaces git so the default checkout lookup can be exercised.
function git {
    $global:LASTEXITCODE = 0
    if (($args -join ' ') -cne 'rev-parse HEAD') { throw 'Unexpected git call.' }
    return $global:graceCandidateTest.headSha
}

function Reset-Case {
    $global:graceCandidateTest = @{
        calls = [Collections.Generic.List[string]]::new()
        tipLines = @($candidate)
        tipExit = 0
        headSha = $candidate
    }
    $env:GITHUB_OUTPUT = $outputPath
    [IO.File]::WriteAllText($summaryPath, '')
    [IO.File]::WriteAllText($outputPath, '')
}

function Invoke-Candidate {
    param([hashtable]$Parameters = @{})
    $arguments = @{ CandidateSha = $candidate; CheckedOutSha = $candidate; Repository = 'owner/repo' }
    foreach ($key in $Parameters.Keys) { $arguments[$key] = $Parameters[$key] }
    foreach ($key in @($arguments.Keys)) { if ($null -eq $arguments[$key]) { $arguments.Remove($key) } }
    & $script:candidateScript @arguments
}

function Get-Output { [IO.File]::ReadAllText($outputPath).Trim() }
function Get-Summary { [IO.File]::ReadAllText($summaryPath) }

# Requires the run to stop with a message matching $Pattern and to have written no result a caller could gate on.
function Assert-Stops {
    param([string]$Case, [hashtable]$Parameters, [string]$Pattern)
    $message = $null
    try { Invoke-Candidate $Parameters } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "Expected a stop: $Case" }
    if ($message -notmatch $Pattern) { throw "Unexpected stop for ${Case}: $message" }
    if ((Test-Path -LiteralPath $outputPath) -and (Get-Output) -ne '') { throw "A stopped check wrote an output: $Case" }
    Write-Output "PASS: $Case"
}

try {
    $env:GITHUB_STEP_SUMMARY = $summaryPath

    Reset-Case
    Invoke-Candidate
    if ($global:graceCandidateTest.calls.Count -ne 1 -or
        $global:graceCandidateTest.calls[0] -cne 'api repos/owner/repo/git/ref/heads/main --jq .object.sha') { throw 'Tip lookup did not read the main ref.' }
    if ((Get-Output) -cne 'current=true') { throw 'The tip was not reported current.' }
    if ((Get-Summary) -notmatch "$candidate is the tip of main") { throw 'Current candidate was not summarized.' }
    Write-Output 'PASS: the tip of main is reported current'

    Reset-Case
    Invoke-Candidate @{ CheckedOutSha = $null }
    if ((Get-Output) -cne 'current=true') { throw 'Default checkout lookup failed.' }
    Write-Output 'PASS: the default checkout lookup accepts the candidate checkout'

    Reset-Case
    $global:graceCandidateTest.tipLines = @($newer)
    Invoke-Candidate
    if ((Get-Output) -cne 'current=false') { throw 'A stale candidate was not reported stale.' }
    if ((Get-Summary) -notmatch "Stale candidate: $candidate superseded by $newer; no hosted validation ran\.") { throw 'Stale candidate was not summarized.' }
    if (@($global:graceCandidateTest.calls | Where-Object { $_ -notlike 'api *' }).Count -ne 0) { throw 'A stale check did more than read the tip.' }
    Write-Output 'PASS: a stale candidate is reported stale with a summary, and nothing else happens'

    Reset-Case
    $env:GITHUB_OUTPUT = ''
    Assert-Stops 'no GITHUB_OUTPUT stops before any lookup' @{} 'GITHUB_OUTPUT is not set'
    if ($global:graceCandidateTest.calls.Count -ne 0) { throw 'A check with nowhere to report reached GitHub.' }

    Reset-Case
    $global:graceCandidateTest.tipExit = 1
    Assert-Stops 'a failed tip lookup stops the run' @{} 'Could not read the tip'

    foreach ($case in @(
            @{ Name = 'an empty tip'; Lines = @() },
            @{ Name = 'a blank tip'; Lines = @('') },
            @{ Name = 'an uppercase tip'; Lines = @($candidate.ToUpperInvariant()) },
            @{ Name = 'a short tip'; Lines = @($candidate.Substring(1)) },
            @{ Name = 'a padded tip'; Lines = @(" $candidate") },
            @{ Name = 'two tips'; Lines = @($candidate, $candidate) })) {
        Reset-Case
        $global:graceCandidateTest.tipLines = $case.Lines
        Assert-Stops "$($case.Name) stops the run" @{} 'tip of main|returned \d+ lines'
    }

    Reset-Case
    Assert-Stops 'a short candidate stops before any lookup' @{ CandidateSha = $candidate.Substring(1) } 'candidate commit is not'
    if ($global:graceCandidateTest.calls.Count -ne 0) { throw 'A malformed candidate reached GitHub.' }

    Reset-Case
    Assert-Stops 'a checkout of another commit stops before any lookup' @{ CheckedOutSha = $newer } 'refusing to test one commit and report another'
    if ($global:graceCandidateTest.calls.Count -ne 0) { throw 'A mismatched checkout reached GitHub.' }

    Reset-Case
    $global:graceCandidateTest.headSha = $newer
    Assert-Stops 'a default checkout of another commit stops' @{ CheckedOutSha = $null } 'refusing to test one commit and report another'

    Reset-Case
    Assert-Stops 'a missing repository stops before any lookup' @{ Repository = '' } 'No repository'
} finally {
    Remove-Variable -Name graceCandidateTest -Scope Global -ErrorAction SilentlyContinue
    $env:GITHUB_STEP_SUMMARY = $oldSummary
    $env:GITHUB_OUTPUT = $oldOutput
    Remove-Item -LiteralPath $summaryPath, $outputPath -Force -ErrorAction SilentlyContinue
}
