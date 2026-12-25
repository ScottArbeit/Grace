#Requires -Version 7.6

# Runs install-githooks.ps1 in synthetic Git repositories and checks what Git does with real commits.
# Git's global and system settings are replaced for the run, so a user's core.hooksPath can't send a hook elsewhere.
[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$installer = Join-Path $PSScriptRoot '../install-githooks.ps1'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) "grace githooks $([guid]::NewGuid().ToString('N'))"
$isolatedNames = @('GIT_CONFIG_GLOBAL', 'GIT_CONFIG_NOSYSTEM', 'GIT_CONFIG_COUNT', 'GIT_CONFIG_PARAMETERS', 'GIT_DIR',
    'GIT_WORK_TREE', 'GIT_INDEX_FILE', 'GIT_COMMON_DIR')
$savedEnvironment = @{}
foreach ($name in $isolatedNames) { $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }

# Runs git in the synthetic repository and returns its exit code and combined output.
function Invoke-TestGit {
    param([string]$Repository, [string[]]$Arguments)
    $output = & git -C $Repository @Arguments 2>&1 | Out-String
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

# Creates an empty repository holding a copy of the installer, and returns its path.
function New-TestRepository {
    param([string]$Name)
    $repository = Join-Path $testRoot $Name
    New-Item -ItemType Directory -Path (Join-Path $repository 'scripts') -Force | Out-Null
    Copy-Item -LiteralPath $installer -Destination (Join-Path $repository 'scripts/install-githooks.ps1')
    foreach ($arguments in @('init', '--quiet'), @('config', 'user.name', 'Synthetic'), @('config', 'user.email', 'synthetic@example.invalid')) {
        $result = Invoke-TestGit $repository $arguments
        if ($result.ExitCode -ne 0) { throw "git $arguments failed: $($result.Output)" }
    }
    $hooks = (Invoke-TestGit $repository @('rev-parse', '--git-path', 'hooks')).Output.Trim()
    if ($hooks -cne '.git/hooks') { throw "The synthetic repository would use hooks in '$hooks'." }
    return $repository
}

# Runs the repository's own copy of the installer and returns what it printed.
function Invoke-Installer {
    param([string]$Repository, [hashtable]$Parameters = @{})
    return (& (Join-Path $Repository 'scripts/install-githooks.ps1') @Parameters 6>&1 | Out-String)
}

# Writes a hook the way a contributor would, marked executable where the platform needs it.
function Write-ExistingHook {
    param([string]$Repository, [string]$Content)
    $path = Join-Path $Repository '.git/hooks/pre-commit'
    New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
    [IO.File]::WriteAllText($path, $Content)
    if (-not $IsWindows) { & chmod +x $path }
}

# Stages one file and tries to commit it.
function Invoke-TestCommit {
    param([string]$Repository, [string]$Content)
    [IO.File]::WriteAllText((Join-Path $Repository 'file.txt'), $Content)
    $staged = Invoke-TestGit $Repository @('add', 'file.txt')
    if ($staged.ExitCode -ne 0) { throw "git add failed: $($staged.Output)" }
    return Invoke-TestGit $Repository @('commit', '--quiet', '-m', 'synthetic')
}

$conflict = "<<<<<<< ours`none`n=======`ntwo`n>>>>>>> theirs`n"

# Requires Git to refuse a conflict marker through the Grace hook, then to accept a clean file.
function Assert-HookChecksCommits {
    param([string]$Case, [string]$Repository)
    $refused = Invoke-TestCommit $Repository $conflict
    if ($refused.ExitCode -eq 0) { throw "${Case}: Git accepted a conflict marker. $($refused.Output)" }
    if ($refused.Output -notmatch 'Grace hook: staged whitespace or conflict-marker errors') {
        throw "${Case}: something other than the Grace hook refused the commit. $($refused.Output)"
    }
    $accepted = Invoke-TestCommit $Repository "clean $([guid]::NewGuid())`n"
    if ($accepted.ExitCode -ne 0) { throw "${Case}: Git refused a clean commit. $($accepted.Output)" }
}

$failures = [Collections.Generic.List[string]]::new()

# Runs one case and records its failure, so one broken case doesn't hide the others.
function Test-Case {
    param([string]$Name, [scriptblock]$Body)
    try { & $Body; Write-Output "PASS: $Name" }
    catch { $failures.Add($Name); Write-Output "FAIL: $Name`n      $($_.Exception.Message)" }
}

try {
    New-Item -ItemType Directory -Path $testRoot | Out-Null
    foreach ($name in $isolatedNames) { Remove-Item -LiteralPath "Env:$name" -ErrorAction Ignore }
    $env:GIT_CONFIG_GLOBAL = Join-Path $testRoot 'empty.gitconfig'
    [IO.File]::WriteAllText($env:GIT_CONFIG_GLOBAL, '')
    $env:GIT_CONFIG_NOSYSTEM = '1'

    Test-Case 'a fresh install refuses a conflict marker and accepts a clean commit' {
        $repository = New-TestRepository 'fresh'
        Invoke-Installer $repository | Out-Null
        Assert-HookChecksCommits 'fresh' $repository
    }

    Test-Case 'an existing hook still runs before the Grace check' {
        $repository = New-TestRepository 'existing'
        Write-ExistingHook $repository "#!/bin/sh`necho ran >> existing-ran.txt`n"
        Invoke-Installer $repository | Out-Null
        Assert-HookChecksCommits 'existing' $repository
        $runs = @(Get-Content -LiteralPath (Join-Path $repository 'existing-ran.txt')).Count
        if ($runs -ne 2) { throw "The existing hook ran $runs times for 2 commits." }
    }

    Test-Case 'uninstall restores the existing hook and Git runs it' {
        $repository = New-TestRepository 'uninstall'
        $original = "#!/bin/sh`necho original hook refused >&2`nexit 1`n"
        Write-ExistingHook $repository $original
        Invoke-Installer $repository | Out-Null
        Invoke-Installer $repository @{ Uninstall = $true } | Out-Null
        if ([IO.File]::ReadAllText((Join-Path $repository '.git/hooks/pre-commit')) -cne $original) { throw 'The original hook changed.' }
        $result = Invoke-TestCommit $repository "clean`n"
        if ($result.ExitCode -eq 0 -or $result.Output -notmatch 'original hook refused') { throw "Git did not run the original hook. $($result.Output)" }
    }

    # Windows has no execute permission to lose, so this case has nothing to set up there.
    if ($IsWindows) {
        Write-Output 'NOT RUN on Windows: a second install repairs a Grace hook that is not executable'
    }
    else {
        Test-Case 'a second install repairs a Grace hook that is not executable' {
            $repository = New-TestRepository 'repair'
            Invoke-Installer $repository | Out-Null
            & chmod a-x (Join-Path $repository '.git/hooks/pre-commit')
            $output = Invoke-Installer $repository
            if ($output -notmatch 'already installed') { throw "Unexpected second install: $output" }
            Assert-HookChecksCommits 'repair' $repository
        }
    }
}
finally {
    foreach ($name in $isolatedNames) {
        if ($null -eq $savedEnvironment[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction Ignore }
        else { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
    }
    if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
}

if ($failures.Count -ne 0) { throw "$($failures.Count) install-githooks case(s) failed." }
