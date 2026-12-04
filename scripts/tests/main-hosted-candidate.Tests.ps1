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
    if ($args[0] -ceq 'api') {
        $global:LASTEXITCODE = $global:graceCandidateTest.tipExit
        return $global:graceCandidateTest.tipLines
    }
    $global:LASTEXITCODE = $global:graceCandidateTest.cancelExit
}

# Replaces git so the default checkout lookup can be exercised.
function git {
    $global:LASTEXITCODE = 0
    if (($args -join ' ') -cne 'rev-parse HEAD') { throw 'Unexpected git call.' }
    return $global:graceCandidateTest.headSha
}

function Reset-Case {
    $global:graceCandidateTest = @{}
    $global:graceCandidateTest.calls = [Collections.Generic.List[string]]::new()
    $global:graceCandidateTest.tipLines = @($candidate)
    $global:graceCandidateTest.tipExit = 0
    $global:graceCandidateTest.cancelExit = 0
    $global:graceCandidateTest.headSha = $candidate
    [IO.File]::WriteAllText($summaryPath, '')
    [IO.File]::WriteAllText($outputPath, '')
}

function Invoke-Candidate {
    param([hashtable]$Parameters)
    $arguments = @{ CandidateSha = $candidate; CheckedOutSha = $candidate; Repository = 'owner/repo'; RunId = '42' }
    foreach ($key in $Parameters.Keys) { $arguments[$key] = $Parameters[$key] }
    foreach ($key in @($arguments.Keys)) { if ($null -eq $arguments[$key]) { $arguments.Remove($key) } }
    & $script:candidateScript @arguments
}

# Requires the run to stop with a message matching $Pattern and to have made no cancel request.
function Assert-Stops {
    param([string]$Case, [hashtable]$Parameters, [string]$Pattern, [switch]$Cancels)
    $message = $null
    try { Invoke-Candidate $Parameters } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "Expected a stop: $Case" }
    if ($message -notmatch $Pattern) { throw "Unexpected stop for ${Case}: $message" }
    $cancelled = @($global:graceCandidateTest.calls | Where-Object { $_ -clike 'run cancel*' })
    if ($Cancels) {
        if ($cancelled.Count -ne 1 -or $cancelled[0] -cne 'run cancel 42 --repo owner/repo') { throw "Expected one self-cancel: $Case" }
    } elseif ($cancelled.Count -ne 0) { throw "Unexpected cancel request: $Case" }
    Write-Output "PASS: $Case"
}

try {
    $env:GITHUB_STEP_SUMMARY = $summaryPath
    $env:GITHUB_OUTPUT = $outputPath

    Reset-Case
    Invoke-Candidate @{ CancelStaleRun = $true; CancelWaitSeconds = 0 }
    if ($global:graceCandidateTest.calls.Count -ne 1 -or $global:graceCandidateTest.calls[0] -cne 'api repos/owner/repo/git/ref/heads/main --jq .object.sha') { throw 'Tip lookup did not read the main ref.' }
    if ((Get-Content -LiteralPath $summaryPath -Raw) -notmatch "$candidate is the tip of main") { throw 'Current candidate was not reported.' }
    if ([IO.File]::ReadAllText($outputPath) -ne '') { throw 'The slot check wrote a job output.' }
    Write-Output 'PASS: the tip of main continues to hosted work without cancelling'

    Reset-Case
    Invoke-Candidate @{ CheckedOutSha = $null }
    Write-Output 'PASS: the default checkout lookup accepts the candidate checkout'

    Reset-Case
    $global:graceCandidateTest.tipLines = @($newer)
    Assert-Stops 'a stale candidate cancels its own run and never continues' @{ CancelStaleRun = $true; CancelWaitSeconds = 0 } 'was not cancelled' -Cancels
    if ((Get-Content -LiteralPath $summaryPath -Raw) -notmatch "$candidate is no longer the tip of main, which is now $newer") { throw 'Stale candidate was not reported.' }

    Reset-Case
    $global:graceCandidateTest.tipLines = @($newer)
    Assert-Stops 'a stale candidate without self-cancel still stops' @{} 'is stale'

    Reset-Case
    $global:graceCandidateTest.tipLines = @($newer)
    $global:graceCandidateTest.cancelExit = 1
    Assert-Stops 'a failed self-cancel stops the run' @{ CancelStaleRun = $true; CancelWaitSeconds = 0 } 'Could not cancel' -Cancels

    Reset-Case
    $global:graceCandidateTest.tipLines = @($newer)
    Assert-Stops 'a stale run with no run id stops without cancelling' @{ CancelStaleRun = $true; CancelWaitSeconds = 0; RunId = '' } 'No run id'

    Reset-Case
    Invoke-Candidate @{ WriteOutput = $true }
    if ((Get-Content -LiteralPath $outputPath -Raw).Trim() -cne 'current=true') { throw 'Current pre-check did not write current=true.' }
    Write-Output 'PASS: the pre-check reports a current candidate'

    Reset-Case
    $global:graceCandidateTest.tipLines = @($newer)
    Invoke-Candidate @{ WriteOutput = $true }
    if ((Get-Content -LiteralPath $outputPath -Raw).Trim() -cne 'current=false') { throw 'Stale pre-check did not write current=false.' }
    if (@($global:graceCandidateTest.calls | Where-Object { $_ -clike 'run cancel*' }).Count -ne 0) { throw 'The pre-check cancelled its run.' }
    Write-Output 'PASS: the pre-check reports a stale candidate without cancelling'

    Reset-Case
    $global:graceCandidateTest.tipExit = 1
    Assert-Stops 'a failed pre-check lookup stops without writing an output' @{ WriteOutput = $true } 'Could not read the tip'
    if ([IO.File]::ReadAllText($outputPath) -ne '') { throw 'A failed pre-check wrote an output.' }

    Reset-Case
    Assert-Stops 'self-cancel and output modes are exclusive' @{ WriteOutput = $true; CancelStaleRun = $true } 'not both'

    Reset-Case
    $global:graceCandidateTest.tipExit = 1
    Assert-Stops 'a failed tip lookup stops the run' @{ CancelStaleRun = $true; CancelWaitSeconds = 0 } 'Could not read the tip'

    foreach ($case in @(
            @{ Name = 'an empty tip'; Lines = @() },
            @{ Name = 'a blank tip'; Lines = @('') },
            @{ Name = 'an uppercase tip'; Lines = @($candidate.ToUpperInvariant()) },
            @{ Name = 'a short tip'; Lines = @($candidate.Substring(1)) },
            @{ Name = 'a padded tip'; Lines = @(" $candidate") },
            @{ Name = 'two tips'; Lines = @($candidate, $candidate) })) {
        Reset-Case
        $global:graceCandidateTest.tipLines = $case.Lines
        Assert-Stops "$($case.Name) stops the run" @{ CancelStaleRun = $true; CancelWaitSeconds = 0 } 'tip of main|returned \d+ lines'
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
