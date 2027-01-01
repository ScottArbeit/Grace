<#
.SYNOPSIS
Runs Grace.Server.Tests' Windows-only hosted tests on one commit and posts the windows-hosted commit status.

.DESCRIPTION
GitHub's Validate runs on Linux, where every Windows filesystem test in Grace.Server.Tests skips. Those tests need a
Windows host and the Aspire emulators, which are Linux containers, so they run here: on a Windows machine with Docker
Desktop in Linux-container mode.

The script resolves the commit (a pull request's head, or a SHA), builds it in a fresh worktree so no earlier build's
binaries are reused, runs LibrarySynchronizationWindowsServerTests by default, prints the SHA, every test name, and
the counts, and posts a windows-hosted status on that SHA. Any failed or skipped test, or no tests at all, posts
failure. The worktree, which also holds the tests' temp files, is removed afterward, unless the tests kept their user
directory in it, the script can't tell, or Ctrl+C interrupted the tests. The TRX file is kept and its path printed.

Before starting Git or any other program, the script checks both run paths and gives child processes a fresh home and
temporary directory under the results directory. It removes that home, including NuGet's package copies, even with
-KeepWorktree. It warns and leaves the home alone if it finds a link or can't verify ownership. The test launcher
still selects the test process's own Grace profile in the worktree.

Use -WatchBranchSwitch only for the approved Watch-only scope. Both locked and unlocked cases must pass.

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

    [switch]$WatchBranchSwitch,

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
if ($WatchBranchSwitch) {
    $testFilter = 'FullyQualifiedName~Grace.Server.Tests.WatchBranchSwitchTests.WatchSavesOnlyOnTheSelectedBranch'
}

function Invoke-Native([string]$Label, [scriptblock]$Command) {
    # A previous program may have replaced a directory. This also covers posting a failure after a refusal.
    $null = & $checkDirectory -Path $temporary -Require Existing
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

$checkDirectory = Join-Path $PSScriptRoot 'test-directory.ps1'
$stamp = (Get-Date -Format "yyyyMMdd-HHmmss") + '-' + [guid]::NewGuid().ToString('N')
# Neither name depends on a SHA we would have to start a program to look up.
$workRoot = [IO.Path]::Combine((& $checkDirectory), 'grace-windows-hosted')
$worktree = [IO.Path]::Combine($workRoot, $stamp)
$resultsDirectory = [IO.Path]::Combine($workRoot, 'results', $stamp)
$runHome = [IO.Path]::Combine($resultsDirectory, 'home')
$homeMarker = [IO.Path]::Combine($runHome, ".$stamp")
$temporary = [IO.Path]::Combine($runHome, 't')
$testResults = [IO.Path]::Combine($worktree, 'TestResults')
$projectDirectory = [IO.Path]::Combine($worktree, 'src', 'Grace.Server.Tests')
$launcherDirectory = [IO.Path]::Combine($worktree, 'scripts')
$launcher = [IO.Path]::Combine($launcherDirectory, 'dotnet-test.ps1')
$project = [IO.Path]::Combine($projectDirectory, 'Grace.Server.Tests.fsproj')

# Read the entry's own attributes only after checking its parent.
function Assert-RegularFile([string]$Path) {
    $attributes = [IO.File]::GetAttributes($Path)
    if ($attributes -band ([IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to run Grace tests: '$Path' isn't a regular file."
    }
}

# Git can populate the worktree with links. Check again before the build, tests and any worktree removal.
function Assert-RunDirectories {
    $null = & $checkDirectory -Path $temporary -Require Existing
    $null = & $checkDirectory -Path $worktree -Require Existing
    foreach ($path in $testResults, $projectDirectory, $launcherDirectory) {
        $null = & $checkDirectory -Path $path
    }
}

# Check the whole home before deleting anything. A child may have replaced it or linked part of its cache elsewhere.
function Remove-RunHome {
    $null = & $checkDirectory -Path $runHome -Require Existing
    Assert-RegularFile $homeMarker
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($runHome))
    while ($pending.Count) {
        foreach ($entry in $pending.Pop().EnumerateFileSystemInfos()) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Found a link at '$($entry.FullName)'." }
            if ($entry -is [IO.DirectoryInfo]) { $pending.Push($entry) }
        }
    }
    $null = & $checkDirectory -Path $runHome -Require Existing
    Assert-RegularFile $homeMarker
    [IO.Directory]::Delete($runHome, $true)
}

$null = & $checkDirectory -Path $worktree -Require New
$null = & $checkDirectory -Path $resultsDirectory -Require New
$null = & $checkDirectory -Path $temporary -Require New
New-Item -ItemType Directory -Path $resultsDirectory | Out-Null

$settings = @{
    HOME = $runHome
    USERPROFILE = $runHome
    DOTNET_CLI_HOME = $runHome
    TMP = $temporary
    TEMP = $temporary
    TMPDIR = $temporary
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    # The fresh CLI home triggers first-run setup, but the Windows certificate store outlives this run.
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
}
$previous = @{}
$resultLease = $null
New-Item -ItemType Directory -Path $runHome | Out-Null
try {
    $null = & $checkDirectory -Path $runHome -Require Existing
    [IO.File]::Open($homeMarker, 'CreateNew', 'Write', 'None').Dispose()
    New-Item -ItemType Directory -Path $temporary | Out-Null
    $null = & $checkDirectory -Path $temporary -Require Existing
    foreach ($name in $settings.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $settings[$name])
    }
    # Keep the results in use even if a long build writes nothing for a day.
    $resultLease = [IO.File]::Open((Join-Path $resultsDirectory '.active'),'CreateNew','Write','None')

    $repoRoot = Invoke-Native "git rev-parse" { git -C $PSScriptRoot rev-parse --show-toplevel }
    Push-Location $repoRoot
    try {
        $repository = Invoke-Native "gh repo view" { gh repo view --json nameWithOwner --jq ".nameWithOwner" }
    } finally {
        Pop-Location
    }

    $null = & $checkDirectory -Path $temporary -Require Existing
    $dockerOs = & docker info --format "{{.OSType}}" 2>$null
    if ($LASTEXITCODE -ne 0 -or $dockerOs -ne "linux") {
        throw "Docker must be running Linux containers for the Aspire emulators (docker info reported '$dockerOs')."
    }

    if ($PSCmdlet.ParameterSetName -eq "PullRequest") {
        $commitSha = Invoke-Native "gh pr view" { gh pr view $PullRequest --repo $repository --json headRefOid --jq ".headRefOid" }
        Invoke-Native "Fetching pull request $PullRequest" { git -C $repoRoot fetch --quiet --no-tags origin "pull/$PullRequest/head" }
        $label = "PR #$PullRequest head"
    } else {
        $null = & $checkDirectory -Path $temporary -Require Existing
        & git -C $repoRoot cat-file -e "$Sha^{commit}" 2>$null
        if ($LASTEXITCODE -ne 0) {
            Invoke-Native "Fetching $Sha" { git -C $repoRoot fetch --quiet --no-tags origin $Sha }
        }

        $commitSha = Invoke-Native "git rev-parse" { git -C $repoRoot rev-parse --verify "$Sha^{commit}" }
        $label = "commit"
    }

    $null = & $checkDirectory -Path $temporary -Require Existing
    & git -C $repoRoot cat-file -e "$commitSha^{commit}" 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "Commit $commitSha is not available locally after fetching; the pull request head may have moved. Run again."
    }

    $createdWorktree = $false
    if ($commitSha -cnotmatch '^[0-9a-f]{40}\z') { throw 'Expected a full commit SHA.' }
    $trxName = "{0}-{1}.trx" -f $commitSha.Substring(0, 12), $stamp
    $trxPath = Join-Path $resultsDirectory $trxName
    $finalStatusPosted = $false
    $testing = $false
    $startTime = Get-Date

    Write-Host ("Validating {0} {1} on {2}" -f $label, $commitSha, $repository)
    Set-CommitStatus $repository $commitSha "pending" "Building and running the Windows-only hosted tests."

    try {
        $null = & $checkDirectory -Path $worktree -Require New
        Invoke-Native "git worktree add" { git -C $repoRoot -c core.longpaths=true worktree add --quiet --detach $worktree $commitSha }
        $createdWorktree = $true
        Assert-RunDirectories
        Assert-RegularFile $launcher
        Assert-RegularFile $project
        $null = & $checkDirectory -Path $trxPath -Require New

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
        # worktree, so its removal below takes them and -KeepWorktree keeps what the launcher didn't remove.
        Assert-RunDirectories
        Assert-RegularFile $launcher
        Assert-RegularFile $project
        $null = & $checkDirectory -Path $trxPath -Require New
        $testing = $true
        & $launcher $project --configuration Release --no-build --filter $testFilter `
            --logger "trx;LogFileName=$trxName" --results-directory $resultsDirectory | Out-Host
        $testExit = $LASTEXITCODE
        $testing = $false

        Assert-RunDirectories
        try {
            Assert-RegularFile $trxPath
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            throw "dotnet test exited with $testExit and wrote no results file."
        }

        Write-Host ""
        Write-Host ("== Results for {0} ==" -f $commitSha)
        $summary = & (Join-Path $PSScriptRoot "test-results.ps1") -TrxPath $trxPath -ListTests -WatchBranchSwitch:$WatchBranchSwitch
        Write-Host ("Results file: {0}" -f $trxPath)
        Write-Host ("Elapsed: {0:hh\:mm\:ss}" -f ((Get-Date) - $startTime))

        $counts = "{0} passed, {1} failed, {2} skipped" -f $summary.Passed, $summary.Failed, $summary.Skipped
        if ($WatchBranchSwitch) { $counts = "Watch Branch switch only (both required): $counts" }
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
        $interrupted = -not $finalStatusPosted
        if ($createdWorktree) { Assert-RunDirectories }
        # The launcher may have recorded selection before the test process created a profile.
        if ($createdWorktree -and ($KeepWorktree -or ($testing -and $interrupted) -or (Test-KeptUserDirectory $worktree))) {
            Write-Host "Kept worktree: $worktree"
        } elseif ($createdWorktree) {
            # Only Git should remove the checkout we successfully registered. Never prune other registrations.
            for ($attempt = 1; $attempt -le 10; $attempt++) {
                $null = & $checkDirectory -Path $temporary -Require Existing
                $null = & $checkDirectory -Path $worktree -Require Existing
                & git -C $repoRoot -c core.longpaths=true worktree remove --force $worktree 2>$null
                if ($LASTEXITCODE -eq 0) { break }
                if ($attempt -lt 10) { Start-Sleep -Seconds 3 }
            }
            if ($LASTEXITCODE -ne 0) { Write-Warning "Git could not remove the validation worktree: $worktree" }
        }

        # Reached only when the run was stopped (Ctrl+C) before any final status was posted.
        if ($interrupted) {
            & "$PSScriptRoot/report-test-interruption.ps1" "Windows hosted validation interrupted. Results directory: $resultsDirectory"
            try {
                Set-CommitStatus $repository $commitSha "error" "Stopped before the hosted tests finished."
            } catch {
                Write-Warning "Could not post the $statusContext error status: $($_.Exception.Message)"
            }
        }
    }
} finally {
    foreach ($name in $previous.Keys) {
        if ($null -eq $previous[$name]) {
            Remove-Item -LiteralPath "Env:$name" -ErrorAction Ignore
        } else {
            [Environment]::SetEnvironmentVariable($name, $previous[$name])
        }
    }
    # Keep the results lease until cleanup finishes. A cleanup failure must not hide the build or test result.
    try {
        Remove-RunHome
    } catch {
        Write-Warning "Could not remove the run home '$runHome'. $($_.Exception.Message)"
    }
    if ($null -ne $resultLease) {
        $resultLease.Dispose()
        $null = & $checkDirectory -Path $resultsDirectory -Require Existing
        [IO.Directory]::SetLastWriteTimeUtc($resultsDirectory,[DateTime]::UtcNow)
    }
}
