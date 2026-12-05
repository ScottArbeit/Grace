<#
.SYNOPSIS
Reports whether a hosted Validate candidate on main is still the tip of main.

.DESCRIPTION
The script checks that the checkout is the candidate commit, reads the current tip of the branch from GitHub, and
writes current=true or current=false to GITHUB_OUTPUT. It succeeds either way and fails only when it can't confirm
something, so a caller that gates on current == 'true' starts no hosted work for a commit that isn't the tip.

Validate calls it twice. The hosted-candidate job calls it before queueing for the main-hosted slot, so a candidate
that is already stale is skipped instead of taking a place in the queue. The hosted job calls it again
after it holds the slot, just before the step that creates Azure resources, and skips that step when main has moved
on. Either way the step summary says which commit superseded the candidate and that no hosted validation ran.

The ref read and Azure provisioning are not atomic. A push that lands after the check doesn't stop the run: it still
tests and reports only its own commit. The newer commit gets its own hosted run only if it passes its own gates and tip
checks and isn't cancelled on arrival because 100 jobs are already waiting for the slot.

.EXAMPLE
./scripts/main-hosted-candidate.ps1 -CandidateSha $env:GITHUB_SHA
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$CandidateSha,

    [string]$CheckedOutSha,

    [string]$Repository = $env:GITHUB_REPOSITORY,

    [string]$Branch = "main"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Assert-CommitSha {
    param([string]$Value, [string]$Name)

    # GitHub reports a commit as 40 lowercase hex digits; anything else can't be compared safely.
    if ($null -eq $Value -or $Value -cnotmatch '\A[0-9a-f]{40}\z') {
        throw "$Name is not one full commit SHA: '$Value'."
    }
}

function Write-Summary {
    param([string]$Text)

    Write-Host $Text
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $Text
    }
}

if (-not $env:GITHUB_OUTPUT) { throw "GITHUB_OUTPUT is not set, so the result has nowhere to go." }

Assert-CommitSha $CandidateSha "The candidate commit"

if (-not $PSBoundParameters.ContainsKey("CheckedOutSha")) {
    $CheckedOutSha = (git rev-parse HEAD)
    if ($LASTEXITCODE -ne 0) { throw "Could not read the checked-out commit." }
}

Assert-CommitSha $CheckedOutSha "The checked-out commit"
if ($CheckedOutSha -cne $CandidateSha) {
    throw "The checkout is $CheckedOutSha, not the candidate $CandidateSha; refusing to test one commit and report another."
}

if ([string]::IsNullOrWhiteSpace($Repository)) { throw "No repository was given." }

$tipOutput = @(gh api "repos/$Repository/git/ref/heads/$Branch" --jq ".object.sha")
if ($LASTEXITCODE -ne 0) { throw "Could not read the tip of $Branch; no hosted work will start." }
if ($tipOutput.Count -ne 1) { throw "Reading the tip of $Branch returned $($tipOutput.Count) lines; no hosted work will start." }
$tipSha = [string]$tipOutput[0]
Assert-CommitSha $tipSha "The tip of $Branch"

$current = $tipSha -ceq $CandidateSha
Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "current=$($current.ToString().ToLowerInvariant())"

if ($current) {
    Write-Summary "$CandidateSha is the tip of $Branch."
} else {
    Write-Summary "Stale candidate: $CandidateSha superseded by $tipSha; no hosted validation ran."
}
