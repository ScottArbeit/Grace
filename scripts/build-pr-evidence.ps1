<#
.SYNOPSIS
Builds a PR on the current tip of its base branch, then again with the PRs that are ready to merge.

.DESCRIPTION
Validate tests a PR on the base branch as it was when the PR was pushed, and never tests two open PRs together. PRs
#1472 and #1473 each passed alone and didn't compile together. This script finds that before either one merges.

When the PR touches a project the CLI is built from, the script also saves the help of every CLI command before and
after the PR, and writes the difference to cli-help.diff.

These are three separate checks, and each run does one of them, so that the PR outcome workflow can run all three at
once. A check doesn't know what the other two found. For example, the build with other PRs also fails when the PR doesn't
build alone, and it's the report that says so.

The results go to build-<check>.json and cli-help.diff in the output directory, and the workflow joins the three JSON
files. The script exits 0 when the PR doesn't merge or build, because that's a result. It moves the current checkout to
other commits, so run it in a disposable worktree.

.EXAMPLE
./scripts/build-pr-evidence.ps1 -Check others -Base origin/main -Head 8a019618 -OthersJson '[{"number":1472,"head":"<sha>"}]' -OutputDirectory ../evidence
#>
[CmdletBinding()]
param(
    # base builds the PR on its base branch, others builds it with the other ready PRs, and help compares the CLI's help.
    [Parameter(Mandatory)][ValidateSet("base", "others", "help")][string]$Check,
    [Parameter(Mandatory)][string]$Base,
    [Parameter(Mandatory)][string]$Head,

    # The other PRs, as a JSON array of { number, head }.
    [string]$OthersJson = "[]",
    [Parameter(Mandatory)][string]$OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false

$OutputDirectory = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$others = @($OthersJson | ConvertFrom-Json)

# Runs git and stops the script if it fails.
function Invoke-Git {
    git -c user.name=pr-outcome -c user.email=pr-outcome@users.noreply.github.com -c advice.detachedHead=false @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed with exit code $LASTEXITCODE." }
}

# Merges a commit into the checkout. Returns false, and leaves the checkout as it was, when they conflict.
function Merge-Commit([string]$Commit) {
    git -c user.name=pr-outcome -c user.email=pr-outcome@users.noreply.github.com merge --quiet --no-edit $Commit | Out-Host
    if ($LASTEXITCODE -eq 0) { return $true }
    Invoke-Git merge --abort | Out-Host
    $false
}

# Builds a project or solution. Returns its first ten distinct compile errors, with paths relative to the repository and
# long ones cut short, or an empty list when it builds. A build that fails without an error in a source file runs once
# more, because MSBuild can crash and a package download can fail.
function Get-BuildError([string]$Path) {
    foreach ($attempt in 1, 2) {
        $output = @(dotnet build $Path --configuration Release 2>&1 | ForEach-Object { "$_" })
        if ($LASTEXITCODE -eq 0) { return }
        $output | Select-Object -Last 40 | Out-Host
        if (@($output -match '\.(fs|fsi|cs)\(\d+,\d+\): error ').Count -gt 0) { break }
    }
    $root = [regex]::Escape((Get-Location).Path + [System.IO.Path]::DirectorySeparatorChar)
    $errors = @($output -match '\berror\b[^:]*:' -replace $root, '' -replace '\s*\[[^\]]+\]$', '' | ForEach-Object Trim | Select-Object -Unique -First 10)
    if ($errors.Count -gt 0) { $errors -replace '\p{Cc}+', ' ' -replace '^(.{300}).+$', '$1...' } else { "The build failed without naming an error." }
}

# Checks the executable header without starting the candidate host.
function Test-X64Dotnet([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $image = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            return !$image.PEHeaders.IsDll -and
                $image.PEHeaders.CoffHeader.Machine -eq [Reflection.PortableExecutable.Machine]::Amd64
        } finally { $image.Dispose() }
    } finally { $stream.Dispose() }
}

# The build can use native Arm64 dotnet. Help loads Grace.CLI.Tests.dll, whose startup hook requires x64.
function Get-CliHelpHost {
    $dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [Runtime.InteropServices.Architecture]::Arm64) {
        return $dotnet
    }

    try {
        if (!(Test-X64Dotnet $dotnet)) {
            $dotnet = Join-Path (Split-Path $dotnet) 'x64/dotnet.exe'
            if (!(Test-X64Dotnet $dotnet)) { throw 'The alternate host is not an x64 executable.' }
        }
        $framework = Join-Path (Split-Path $dotnet) 'shared/Microsoft.NETCore.App'
        $runtimes = Get-ChildItem -LiteralPath $framework -Directory | Where-Object { [IO.File]::Exists((Join-Path $_.FullName 'coreclr.dll')) }
        if (!$runtimes) { throw 'The shared runtime is missing.' }
    } catch {
        throw "Cannot collect CLI help without an x64 dotnet host and runtime. $($_.Exception.Message)"
    }
    return $dotnet
}

# Builds the CLI with the same startup hook its tests use. The two revisions must not share binaries or profiles.
function Save-CliHelp([string]$Directory) {
    if (-not (Test-Path -LiteralPath 'src/Grace.CLI.Tests/UserDirectoryIsolation.fs' -PathType Leaf)) {
        throw 'This revision lacks the test startup hook required to collect CLI help.'
    }
    $bin = "$Directory-bin"
    $profilePath = [IO.Path]::Combine($comparison, "grace-tests-user-$([guid]::NewGuid().ToString('N'))")
    $temporary = [IO.Path]::Combine($profilePath, 't')
    $userDirectory = [IO.Path]::Combine($profilePath, '.grace')
    foreach ($path in $Directory, $bin, $profilePath) { $null = & $checkDirectory -Path $path -Require New }
    New-Item -ItemType Directory -Path $bin | Out-Null
    dotnet build src/Grace.CLI.Tests --configuration Release --output $bin --disable-build-servers | Out-Host
    if ($LASTEXITCODE) { throw "Could not build the CLI test startup hook (exit $LASTEXITCODE)." }
    $null = & $checkDirectory -Path $bin -Require Existing
    $cli = [IO.Path]::Combine($bin, 'grace.dll')
    $hook = [IO.Path]::Combine($bin, 'Grace.CLI.Tests.dll')
    if ($hook.Contains([IO.Path]::PathSeparator)) { throw 'The startup hook path contains a path separator.' }
    $null = & $checkDirectory -Path $profilePath -Require New
    New-Item -ItemType Directory -Path $profilePath, $userDirectory, $temporary, $Directory | Out-Null
    # TestUserDirectory.addTo supplies these values to grace.dll only. Changing HOME would invalidate the hook's
    # original-profile check on Unix. Keep each parallel command's settings on its own ProcessStartInfo.
    $realProfile = [Environment]::GetFolderPath('UserProfile', 'DoNotVerify')
    if (-not [IO.Path]::IsPathFullyQualified($realProfile)) { throw 'Cannot identify the original user profile.' }
    $settings = @{
        DOTNET_STARTUP_HOOKS = $hook
        GRACE_CLI_TESTS_REAL_PROFILE = $realProfile
        GRACE_CLI_TESTS_OWNED_PROFILE = $profilePath
        GRACE_CLI_TESTS_USER_DIRECTORY = $userDirectory
        TMP = $temporary
        TEMP = $temporary
        TMPDIR = $temporary
    }
    $dotnet = Get-CliHelpHost
    $commands = @("")
    while ($commands.Count -gt 0) {
        foreach ($path in $temporary, $bin, $Directory) { $null = & $checkDirectory -Path $path -Require Existing }
        foreach ($file in $cli, $hook) {
            if ([IO.File]::GetAttributes($file) -band ([IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint)) {
                throw "Cannot load the help assembly at $file."
            }
        }
        # Each level of commands is read at once, because the CLI takes about half a second to start.
        $commands = @($commands | ForEach-Object -ThrottleLimit 8 -Parallel {
            $command = $_
            $words = @($command.Split(" ", [StringSplitOptions]::RemoveEmptyEntries))
            $info = [Diagnostics.ProcessStartInfo]::new($using:dotnet)
            $info.WorkingDirectory = $using:temporary
            $info.RedirectStandardOutput = $info.RedirectStandardError = $true
            foreach ($entry in ($using:settings).GetEnumerator()) { $info.Environment[$entry.Key] = $entry.Value }
            foreach ($arg in @($using:cli) + $words + '--help') { $info.ArgumentList.Add($arg) }
            $child = [Diagnostics.Process]::Start($info)
            try {
                $stderr = $child.StandardError.ReadToEndAsync()
                $stdout = $child.StandardOutput.ReadToEnd()
                $child.WaitForExit()
                if ($child.ExitCode) { throw "Help for '$command' failed with exit code $($child.ExitCode). $($stderr.Result)" }
                $help = @(($stdout.TrimEnd() -split '\r?\n') | ForEach-Object { $_.TrimEnd() })
            } finally {
                $child.Dispose()
            }
            $name = "grace $command".Trim()

            # The help of "grace workitem attachments" wrongly lists the commands of "grace workitem". Asking for one of
            # those gets the parent's help again, so without this check the search would never end.
            $usage = $help[[array]::IndexOf($help, "Usage:") + 1].Trim()
            if ($usage -ne $name -and -not $usage.StartsWith("$name ")) { return }
            $help | Set-Content -LiteralPath (Join-Path $using:Directory "$name.txt")

            # Commands start with a lowercase letter. The headings that group them start with a capital.
            $start = [array]::IndexOf($help, "Commands:")
            if ($start -ge 0) {
                $help | Select-Object -Skip ($start + 1) | Where-Object { $_ -cmatch '^ {2,4}([a-z][a-z0-9-]*)( |$)' } |
                    ForEach-Object { "$command $(($_.Trim() -split ' ')[0])".Trim() }
            }
        })
    }
}

Invoke-Git checkout --quiet --detach $Base
$baseCommit = Invoke-Git rev-parse HEAD
$paths = @(Invoke-Git diff --no-renames --name-only "$Base...$Head")
$touchesBuild = @($paths -match '^(src/|global\.json$)').Count -gt 0
$touchesCli = @($paths -match '^src/Grace\.(CLI|SDK|Shared|Types)/').Count -gt 0

if ($Check -eq "base") {
    $result = [ordered]@{ base = $baseCommit; mergesWithBase = (Merge-Commit $Head); built = $false; errorsWithBase = @() }
    if ($result.mergesWithBase -and $touchesBuild) {
        $result.errorsWithBase = @(Get-BuildError "src/Grace.slnx")
        $result.built = $true
    }
}

if ($Check -eq "others") {
    $result = [ordered]@{ others = @(); errorsWithOthers = @(); othersBuildAlone = $null }
    if ($touchesBuild -and $others.Count -gt 0 -and (Merge-Commit $Head)) {
        $result.others = @(foreach ($other in $others) {
            [ordered]@{ number = $other.number; merged = (Merge-Commit $other.head) }
        })
        $merged = @($result.others | Where-Object { $_.merged } | ForEach-Object { $_.number })
        if ($merged.Count -gt 0) { $result.errorsWithOthers = @(Get-BuildError "src/Grace.slnx") }

        # One of the others can be at fault, because a PR whose own check is still running counts as ready.
        if ($result.errorsWithOthers.Count -gt 0) {
            Invoke-Git checkout --quiet --detach $Base
            $mergedAgain = @($others | Where-Object number -in $merged | ForEach-Object { Merge-Commit $_.head })
            $result.othersBuildAlone = $mergedAgain -notcontains $false -and @(Get-BuildError "src/Grace.slnx").Count -eq 0
        }
    }
}

if ($Check -eq "help") {
    $result = [ordered]@{ commandsWithHelp = 0 }
    if ($touchesCli) {
        $checkDirectory = Join-Path $PSScriptRoot 'test-directory.ps1'
        $id = [guid]::NewGuid().ToString('N')
        $comparison = [IO.Path]::Combine((& $checkDirectory), "pr-help-$id")
        $null = & $checkDirectory -Path $comparison -Require New
        New-Item -ItemType Directory -Path $comparison | Out-Null
        $before = [IO.Path]::Combine($comparison, "cli-help-$id")
        $after = "$before-after"
        $baseErrors = @(Get-BuildError "src/Grace.CLI")
        if ($baseErrors.Count -gt 0) { throw "The base branch doesn't build: $($baseErrors[0])" }
        Save-CliHelp $before
    }

    # The base check reports a PR that doesn't merge or build.
    if ($touchesCli -and (Merge-Commit $Head) -and @(Get-BuildError "src/Grace.CLI").Count -eq 0) {
        Save-CliHelp $after
        $result.commandsWithHelp = @(Get-ChildItem -LiteralPath $after -File).Count

        # Paths in the difference start at the command's name, such as "grace branch create.txt".
        Push-Location (Split-Path $before)
        try {
            $difference = @(git diff --no-index --no-prefix --unified=1 -- (Split-Path $before -Leaf) (Split-Path $after -Leaf))
        } finally {
            Pop-Location
        }
        # An empty file says that the help is the same. Set-Content writes no file when it gets no lines.
        [System.IO.File]::WriteAllLines((Join-Path $OutputDirectory "cli-help.diff"), [string[]]@($difference -replace "cli-help-[0-9a-f]{32}(-after)?/", ""))
    }
}

# This is the last step, so a check that failed earlier has no JSON file and can't be mistaken for a conflict.
$resultPath = Join-Path $OutputDirectory "build-$Check.json"
ConvertTo-Json -InputObject $result -Depth 5 | Set-Content -LiteralPath $resultPath
Get-Content -LiteralPath $resultPath | Write-Host

# A failed build or merge leaves its exit code behind, and a GitHub step would fail because of it.
exit 0
