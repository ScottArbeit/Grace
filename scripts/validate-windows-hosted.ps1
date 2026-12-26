<#
.SYNOPSIS
Runs Grace.Server.Tests' Windows-only hosted tests on one commit and posts the windows-hosted commit status.

.DESCRIPTION
GitHub's Validate runs on Linux, where every Windows filesystem test in Grace.Server.Tests skips. Those tests need a
Windows host and the Aspire emulators, which are Linux containers, so they run here: on a Windows machine with Docker
Desktop in Linux-container mode.

The script resolves the commit (a pull request's head, or a SHA), builds it in a fresh worktree so no earlier build's
binaries are reused, runs the LibrarySynchronizationWindowsServerTests fixture, prints the SHA, every test name, and
the counts, and posts a windows-hosted status on that SHA. Any failed or skipped test, or no tests at all, posts
failure. The worktree, which also holds the tests' temp files, is removed afterward, unless the tests kept their user
directory in it or the script can't tell; the TRX file is kept and its path printed.

.EXAMPLE
pwsh ./scripts/validate-windows-hosted.ps1 -PullRequest 1170

.EXAMPLE
pwsh ./scripts/validate-windows-hosted.ps1 -Sha 32f94b88ae4a7f92a5c94cab1ce86c306dbce2cf
#>
[CmdletBinding(DefaultParameterSetName = "PullRequest")]
param(
    [Parameter(Mandatory, ParameterSetName = "PullRequest", Position = 0)]
    [int]$PullRequest,

    [Parameter(Mandatory, ParameterSetName = "Sha")]
    [string]$Sha,

    # Keeps the worktree for diagnosis instead of removing it.
    [switch]$KeepWorktree
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
# Native exit codes are checked explicitly below. A caller's profile that turns them into errors would skip the
# missing-SHA fetch and the worktree removal retries.
$PSNativeCommandUseErrorActionPreference = $false

$statusContext = "windows-hosted"
$testFilter = "FullyQualifiedName~Grace.Server.Tests.LibrarySynchronizationWindowsServerTests"

function Invoke-Native([string]$Label, [scriptblock]$Command) {
    $output = & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "$Label failed with exit code $LASTEXITCODE."
    }

    $output
}

function Set-CommitStatus([string]$Repository, [string]$CommitSha, [string]$State, [string]$Description) {
    # GitHub limits a status description to 140 characters.
    if ($Description.Length -gt 140) {
        $Description = $Description.Substring(0, 137) + "..."
    }

    Invoke-Native "Posting the $statusContext status" {
        gh api --method POST "repos/$Repository/statuses/$CommitSha" `
            -f state=$State -f context=$statusContext -f description=$Description --jq ".state"
    } | Out-Null

    Write-Host ("Posted {0} = {1} on {2}: {3}" -f $statusContext, $State, $CommitSha, $Description)
}

# Says whether the launcher left a test run's user directory in the worktree. It also says so when it can't look, because
# removing the worktree would delete that directory.
function Test-KeptUserDirectory([string]$Worktree) {
    try {
        # .NET fails when it can't list a directory. Get-ChildItem -Filter doesn't.
        $kept = [IO.Directory]::GetDirectories($Worktree, 'TestResults') |
            ForEach-Object { [IO.Directory]::GetDirectories($_) } |
            ForEach-Object { [IO.Directory]::GetFileSystemEntries($_, 'grace-tests-user-*') }
        @($kept).Count -gt 0
    } catch {
        Write-Warning "Could not look for a kept user directory: $($_.Exception.Message)"
        $true
    }
}

if (-not $IsWindows) {
    throw "The Windows-only hosted tests must run on Windows."
}

$repoRoot = Invoke-Native "git rev-parse" { git -C $PSScriptRoot rev-parse --show-toplevel }
Push-Location $repoRoot
try {
    $repository = Invoke-Native "gh repo view" { gh repo view --json nameWithOwner --jq ".nameWithOwner" }
} finally {
    Pop-Location
}

$dockerOs = & docker info --format "{{.OSType}}" 2>$null
if ($LASTEXITCODE -ne 0 -or $dockerOs -ne "linux") {
    throw "Docker must be running Linux containers for the Aspire emulators (docker info reported '$dockerOs')."
}

if ($PSCmdlet.ParameterSetName -eq "PullRequest") {
    $commitSha = Invoke-Native "gh pr view" { gh pr view $PullRequest --repo $repository --json headRefOid --jq ".headRefOid" }
    Invoke-Native "Fetching pull request $PullRequest" { git -C $repoRoot fetch --quiet --no-tags origin "pull/$PullRequest/head" }
    $label = "PR #$PullRequest head"
} else {
    & git -C $repoRoot cat-file -e "$Sha^{commit}" 2>$null
    if ($LASTEXITCODE -ne 0) {
        Invoke-Native "Fetching $Sha" { git -C $repoRoot fetch --quiet --no-tags origin $Sha }
    }

    $commitSha = Invoke-Native "git rev-parse" { git -C $repoRoot rev-parse --verify "$Sha^{commit}" }
    $label = "commit"
}

& git -C $repoRoot cat-file -e "$commitSha^{commit}" 2>$null
if ($LASTEXITCODE -ne 0) {
    throw "Commit $commitSha is not available locally after fetching; the pull request head may have moved. Run again."
}

$stamp = (Get-Date -Format "yyyyMMdd-HHmmss") + '-' + [guid]::NewGuid().ToString('N')
$createdWorktree = $false
$resultLease = $null
$workRoot = Join-Path (& (Join-Path $PSScriptRoot "test-directory.ps1")) "grace-windows-hosted"
$worktree = Join-Path $workRoot ("{0}-{1}" -f $commitSha.Substring(0, 12), $stamp)
$resultsDirectory = Join-Path $workRoot "results/$stamp"
$trxName = "{0}-{1}.trx" -f $commitSha.Substring(0, 12), $stamp
$trxPath = Join-Path $resultsDirectory $trxName
$finalStatusPosted = $false
$startTime = Get-Date

Write-Host ("Validating {0} {1} on {2}" -f $label, $commitSha, $repository)
Set-CommitStatus $repository $commitSha "pending" "Building and running the Windows-only hosted tests."

try {
    Invoke-Native "git worktree add" { git -C $repoRoot worktree add --quiet --detach $worktree $commitSha }
    $createdWorktree = $true
    New-Item -ItemType Directory -Path $resultsDirectory -ErrorAction Stop | Out-Null
    # Keep the results in use even if a long build writes nothing for a day.
    $resultLease = [IO.File]::Open((Join-Path $resultsDirectory '.active'),'CreateNew','Write','None')
    $project = Join-Path $worktree "src/Grace.Server.Tests/Grace.Server.Tests.fsproj"

    Write-Host ""
    Write-Host "== Build ($worktree) =="
    # Build servers (MSBuild nodes, the compiler server) would keep files in the worktree open after the run.
    dotnet build $project --configuration Release --disable-build-servers -p:GraceSourceRevisionId=$commitSha | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE."
    }

    Write-Host ""
    Write-Host "== Test ($testFilter) =="
    # The worktree's own launcher puts the tests' temp files (working copies, client state, tool scratch) inside the
    # worktree, so its removal below takes them and -KeepWorktree keeps what the launcher didn't remove. A commit without
    # the launcher can't run its tests safely, so it fails here.
    & (Join-Path $worktree "scripts/dotnet-test.ps1") $project --configuration Release --no-build --filter $testFilter `
        --logger "trx;LogFileName=$trxName" --results-directory $resultsDirectory | Out-Host
    $testExit = $LASTEXITCODE

    if (-not (Test-Path -LiteralPath $trxPath)) {
        throw "dotnet test exited with $testExit and wrote no results file."
    }

    Write-Host ""
    Write-Host ("== Results for {0} ==" -f $commitSha)
    $summary = & (Join-Path $PSScriptRoot "test-results.ps1") -TrxPath $trxPath -ListTests
    Write-Host ("Results file: {0}" -f $trxPath)
    Write-Host ("Elapsed: {0:hh\:mm\:ss}" -f ((Get-Date) - $startTime))

    $counts = "{0} passed, {1} failed, {2} skipped" -f $summary.Passed, $summary.Failed, $summary.Skipped
    if ($testExit -eq 0 -and $summary.Ok) {
        Set-CommitStatus $repository $commitSha "success" "$counts on Windows."
    } elseif ($summary.Skipped -gt 0) {
        Set-CommitStatus $repository $commitSha "failure" "$counts on Windows. A skipped test is not a pass."
    } else {
        Set-CommitStatus $repository $commitSha "failure" "$counts on Windows."
    }

    $finalStatusPosted = $true

    if ($testExit -ne 0 -or -not $summary.Ok) {
        exit 1
    }
} catch {
    if (-not $finalStatusPosted) {
        $finalStatusPosted = $true
        try {
            Set-CommitStatus $repository $commitSha "failure" ("Did not finish: {0}" -f $_.Exception.Message)
        } catch {
            Write-Warning "Could not post the $statusContext failure status: $($_.Exception.Message)"
        }
    }

    throw
} finally {
    if ($null -ne $resultLease) {
        $resultLease.Dispose()
        [IO.Directory]::SetLastWriteTimeUtc($resultsDirectory,[DateTime]::UtcNow)
    }
    if ($createdWorktree -and ($KeepWorktree -or (Test-KeptUserDirectory $worktree))) {
        Write-Host "Kept worktree: $worktree"
    } elseif ($createdWorktree) {
        # Only Git should remove the checkout we successfully registered. Never prune other registrations.
        for ($attempt = 1; $attempt -le 10; $attempt++) {
            & git -C $repoRoot -c core.longpaths=true worktree remove --force $worktree 2>$null
            if ($LASTEXITCODE -eq 0) { break }
            if ($attempt -lt 10) { Start-Sleep -Seconds 3 }
        }
        if ($LASTEXITCODE -ne 0) { Write-Warning "Git could not remove the validation worktree: $worktree" }
    }

    # Reached only when the run was stopped (Ctrl+C) before any final status was posted.
    if (-not $finalStatusPosted) {
        try {
            Set-CommitStatus $repository $commitSha "error" "Stopped before the hosted tests finished."
        } catch {
            Write-Warning "Could not post the $statusContext error status: $($_.Exception.Message)"
        }
    }
}
