<#
.SYNOPSIS
Lets hosted Validate work on main continue only while its exact commit is still the tip of main.

.DESCRIPTION
The script checks that the checkout is the candidate commit and reads the current tip of the branch from GitHub.

With -WriteOutput it writes current=true or current=false to GITHUB_OUTPUT and succeeds either way. Validate's
hosted-candidate job uses it before queueing for the main-hosted slot, so a candidate that is already stale is skipped
and can't replace a newer candidate waiting for that slot.

Otherwise it exits normally only when the two match. The hosted job runs it after it holds the main-hosted slot and
before it creates any Azure resources.

When main has moved on, the candidate is stale. With -CancelStaleRun the script cancels its own workflow run, so the
hosted check reports cancelled rather than passed or failed, and waits for that cancellation. If the cancellation
hasn't landed after -CancelWaitSeconds, or anything can't be confirmed, the script fails, so no hosted work starts for
a commit that is not the tip.

The ref read and Azure provisioning are not atomic. A push that lands after this check doesn't stop the run: it still
tests and reports only its own commit, and the newer commit waits for the slot.

.EXAMPLE
./scripts/main-hosted-candidate.ps1 -CandidateSha $env:GITHUB_SHA -CancelStaleRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$CandidateSha,

    [string]$CheckedOutSha,

    [string]$Repository = $env:GITHUB_REPOSITORY,

    [string]$Branch = "main",

    [string]$RunId = $env:GITHUB_RUN_ID,

    [switch]$CancelStaleRun,

    [switch]$WriteOutput,

    [int]$CancelWaitSeconds = 300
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

if ($CancelStaleRun -and $WriteOutput) { throw "Use -CancelStaleRun or -WriteOutput, not both." }
if ($WriteOutput -and -not $env:GITHUB_OUTPUT) { throw "-WriteOutput needs GITHUB_OUTPUT." }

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
if ($WriteOutput) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "current=$($current.ToString().ToLowerInvariant())"
}

if ($current) {
    Write-Summary "$CandidateSha is the tip of $Branch."
    return
}

Write-Summary "Skipping hosted validation: $CandidateSha is no longer the tip of $Branch, which is now $tipSha. The newer commit gets its own hosted run."

if ($WriteOutput) { return }

if (-not $CancelStaleRun) {
    throw "$CandidateSha is stale; no hosted work will start."
}

if ([string]::IsNullOrWhiteSpace($RunId)) { throw "No run id was given, so the stale run can't cancel itself." }

gh run cancel $RunId --repo $Repository
if ($LASTEXITCODE -ne 0) { throw "Could not cancel stale run $RunId; failing so no hosted work starts." }

# Cancellation is asynchronous. Wait for it here so no later step starts; the runner stops this step when it lands.
$deadline = [DateTimeOffset]::UtcNow.AddSeconds($CancelWaitSeconds)
while ([DateTimeOffset]::UtcNow -lt $deadline) {
    Start-Sleep -Seconds 5
}

throw "Stale run $RunId was not cancelled within $CancelWaitSeconds seconds; failing so no hosted work starts."
