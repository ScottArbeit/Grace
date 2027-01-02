[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Runs validate.ps1 -Full in a child pwsh, as CI does, with a native dotnet shim first on PATH (dotnet.exe on Windows,
# an executable dotnet script elsewhere) that runs dotnet-shim.ps1 in its own pwsh. The shim records the arguments
# validate.ps1 passed, then runs the real dotnet test against the small fixture project in validate-hang-fixture instead
# of src/Grace.slnx, with a 3-second hang timeout instead of 10 minutes, and turns a failure into exit code 42. After
# the run it can leave a hidden file, or a folder holding a file that no one may read, in the results folder. The
# fixture is not in Grace.slnx, so no suite runs it. Nothing here needs credentials, Aspire, or hosted resources.
#
# Everything lives under one work folder this script creates, except the temp folder of each dotnet test, which
# dotnet-test.ps1 creates in the repository's TestResults and removes. So the work folder is all there is to clean up. Each case runs in its own folder, removed when the case ends; a cleanup
# that fails, or finds a reparse point, fails the case and leaves the folder alone.

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$validateScript = Join-Path $repoRoot 'scripts/validate.ps1'
$work = Join-Path ([IO.Path]::GetTempPath()) "grace-validate-hang-$([guid]::NewGuid().ToString('N'))"
$fixture = Join-Path $work 'fixture'
$shimDirectory = Join-Path $work 'shim'
$lockedListPath = Join-Path $work 'locked.txt'
$realDotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$fixtureProject = Join-Path $fixture 'Grace.ValidateHangFixture.fsproj'
$fixtureName = 'Grace.ValidateHangFixture'
$failureExit = 42
$strictNativeWrapper = Join-Path $work 'strict-native.ps1'
$longTestName = "$fixtureName.LongName.waits past the hang timeout with a name long enough that the hang report must " +
    'shorten it, far longer than any real Grace test name, so this sentence keeps going with more and more words ' +
    'until it is safely past the limit, and the report has to cut it off and mark the cut with three dots at the ' +
    'very end of its line'
$savedEnvironment = @{}
$script:runDirectory = $null
$script:argumentsPath = $null
$script:nativeExitPath = $null
$script:inconclusiveReason = $null

$shim = @'
if ($IsWindows) {
    $received = [IO.File]::ReadAllLines($env:GRACE_VALIDATE_TEST_ARGUMENTS)
} else {
    $received = [string[]]$args
    [IO.File]::WriteAllLines($env:GRACE_VALIDATE_TEST_ARGUMENTS, $received)
}
$forwarded = [Collections.Generic.List[string]]::new()
for ($i = 0; $i -lt $received.Length; $i++) {
    if ($received[$i] -ceq 'src/Grace.slnx') {
        $forwarded.Add($env:GRACE_VALIDATE_TEST_PROJECT)
    } elseif ($received[$i] -ceq '--blame-hang-timeout' -and $i + 1 -lt $received.Length) {
        $forwarded.Add($received[$i])
        $forwarded.Add($env:GRACE_VALIDATE_TEST_HANG_TIMEOUT)
        $i++
    } else {
        $forwarded.Add($received[$i])
    }
}
$forwarded.Add('--filter')
$forwarded.Add($env:GRACE_VALIDATE_TEST_FILTER)
Push-Location $env:GRACE_VALIDATE_TEST_REPO
try {
    & $env:GRACE_VALIDATE_TEST_DOTNET @forwarded
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}
[IO.File]::WriteAllText($env:GRACE_VALIDATE_TEST_NATIVE_EXIT, "$code")
$resultsDirectory = $received[[Array]::IndexOf($received, '--results-directory') + 1]
if ($env:GRACE_VALIDATE_TEST_AFTER_RUN -ceq 'hidden-file') {
    $kept = Join-Path $resultsDirectory '.kept'
    [IO.File]::WriteAllText($kept, 'kept')
    if ($IsWindows) { [IO.File]::SetAttributes($kept, [IO.FileAttributes]::Hidden) }
} elseif ($env:GRACE_VALIDATE_TEST_AFTER_RUN -ceq 'locked-folder') {
    # The file inside means the folder is never empty, so no cleanup can remove it even where the lock doesn't hold.
    $locked = Join-Path $resultsDirectory 'locked'
    New-Item -ItemType Directory -Path $locked | Out-Null
    [IO.File]::WriteAllText((Join-Path $locked 'inside.txt'), 'inside')
    [IO.File]::AppendAllLines($env:GRACE_VALIDATE_TEST_LOCKED_LIST, [string[]]@($locked))
    if ($IsWindows) { icacls $locked /deny '*S-1-1-0:(OI)(CI)(RD)' | Out-Null } else { chmod 000 $locked }
}
# dotnet test fails with 1, the same code validate.ps1 uses for its own failures, so a failure leaves as a distinct code.
if ($code -ne 0) { $code = [int]$env:GRACE_VALIDATE_TEST_FAILURE_EXIT }
exit $code
'@

# Runs validate.ps1 in a caller that turns a failing native command into an error.
$strictNative = @'
param([string]$Validate)
$PSNativeCommandUseErrorActionPreference = $true
& $Validate -Full -SkipFormat -SkipBuild -Configuration Release
exit $LASTEXITCODE
'@

function Set-TestEnvironment([string]$Name, [string]$Value) {
    if (-not $savedEnvironment.ContainsKey($Name)) {
        $savedEnvironment[$Name] = [Environment]::GetEnvironmentVariable($Name)
    }

    [Environment]::SetEnvironmentVariable($Name, $Value)
}

# Runs validate.ps1 -Full against the fixture tests that match $Filter. $AfterRun tells the shim what to leave in the
# results folder; -StrictNative runs validate.ps1 from a caller that turns native failures into errors.
function Invoke-FullValidate([string]$Filter, [string]$AfterRun = '', [switch]$StrictNative) {
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_FILTER' $Filter
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_AFTER_RUN' $AfterRun
    Push-Location $script:runDirectory
    try {
        $output =
            if ($StrictNative) {
                @(& pwsh -NoProfile -File $strictNativeWrapper $validateScript 2>&1 | ForEach-Object { "$_" })
            } else {
                @(& pwsh -NoProfile -File $validateScript -Full -SkipFormat -SkipBuild -Configuration Release 2>&1 |
                    ForEach-Object { "$_" })
            }
        $exit = $LASTEXITCODE
    } finally {
        Pop-Location
    }

    $nativeExit =
        if (Test-Path -LiteralPath $script:nativeExitPath) { [int](Get-Content -LiteralPath $script:nativeExitPath -Raw) } else { $null }
    $arguments = if (Test-Path -LiteralPath $script:argumentsPath) { @(Get-Content -LiteralPath $script:argumentsPath) } else { @() }
    [pscustomobject]@{ Output = $output; Exit = $exit; NativeExit = $nativeExit; Arguments = $arguments }
}

# Gives each case its own folder: validate.ps1's working folder, a temp folder for every child process, and the files
# the shim writes.
function Enter-TestCase([string]$CaseDirectory) {
    $script:runDirectory = Join-Path $CaseDirectory 'run'
    $script:argumentsPath = Join-Path $CaseDirectory 'arguments.txt'
    $script:nativeExitPath = Join-Path $CaseDirectory 'native-exit.txt'
    $caseTemp = Join-Path $CaseDirectory 'tmp'
    New-Item -ItemType Directory -Path $script:runDirectory, $caseTemp | Out-Null
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_ARGUMENTS' $script:argumentsPath
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_NATIVE_EXIT' $script:nativeExitPath
    Set-ChildTemp $caseTemp
}

function Set-ChildTemp([string]$Path) {
    foreach ($name in 'TEMP', 'TMP', 'TMPDIR') { Set-TestEnvironment $name $Path }
}

# Requires the Full test command to carry the hang flags with no dump, and returns its results directory.
function Assert-HangArguments([string]$Case, $Run) {
    $expected = @(
        'test', 'src/Grace.slnx', '-c', 'Release', '--no-build', '--no-restore',
        '--blame-hang', '--blame-hang-timeout', '10m', '--blame-hang-dump-type', 'none', '--results-directory'
    )
    $actual = @($Run.Arguments)
    if ($actual.Count -ne $expected.Count + 1 -or (Compare-Object $expected $actual[0..($expected.Count - 1)] -CaseSensitive -SyncWindow 0)) {
        throw "${Case}: the Full test command was not 'dotnet $($expected -join ' ') <directory>'; it was 'dotnet $($actual -join ' ')'."
    }

    $resultsDirectory = $actual[-1]
    $expectedRoot = Join-Path $script:runDirectory 'TestResults'
    if (-not [IO.Path]::IsPathRooted($resultsDirectory) -or -not $resultsDirectory.StartsWith($expectedRoot)) {
        throw "${Case}: the results directory '$resultsDirectory' is not under '$expectedRoot'."
    }

    $resultsDirectory
}

function Assert-NoRawOrDumpOutput([string]$Case, $Run) {
    if (($Run.Output -join "`n") -match '<TestSequence|<Test |Completed=') { throw "${Case}: raw sequence XML was printed." }
    # A locked folder is expected to be unreadable here, so read errors are ignored; the folder holds no dump.
    $dumps = @(Get-ChildItem -LiteralPath $script:runDirectory -Recurse -Force -File -Filter '*.dmp' -ErrorAction SilentlyContinue)
    if ($dumps.Count -ne 0) { throw "${Case}: a dump was written." }
}

function Assert-Named([string]$Case, $Run, [string]$Name) {
    $named = "Hang diagnostic: incomplete test: $Name (project $fixtureName)"
    if ($Run.Output -cnotcontains $named) { throw "${Case}: the output did not contain '$named'." }
}

function Lock-TestFolder([string]$Folder) {
    if ($IsWindows) { icacls $Folder /deny '*S-1-1-0:(OI)(CI)(RD)' | Out-Null } else { chmod 000 $Folder }
    if ($LASTEXITCODE -ne 0) { throw "Could not lock '$Folder' (exit $LASTEXITCODE)." }
}

function Unlock-TestFolder([string]$Folder) {
    if ($IsWindows) { icacls $Folder /remove:d '*S-1-1-0' | Out-Null } else { chmod 700 $Folder }
    if ($LASTEXITCODE -ne 0) { throw "Could not unlock '$Folder' (exit $LASTEXITCODE)." }
}

# Removes a folder this script created. Unlocks the folders under it that were locked, refuses a tree that holds a
# reparse point, and throws when anything goes wrong or the folder is still there.
function Remove-HarnessDirectory([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    $prefix = $Path.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (Test-Path -LiteralPath $lockedListPath) {
        foreach ($folder in [IO.File]::ReadAllLines($lockedListPath)) {
            if (($folder -eq $Path -or $folder.StartsWith($prefix)) -and (Test-Path -LiteralPath $folder)) {
                Unlock-TestFolder $folder
            }
        }
    }

    $reparsePoints = @(Get-ChildItem -LiteralPath $Path -Recurse -Force -Attributes ReparsePoint -ErrorAction Stop)
    if ($reparsePoints.Count -gt 0) {
        throw "Cleanup refused: '$Path' holds $($reparsePoints.Count) reparse point(s)."
    }

    Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
    if (Test-Path -LiteralPath $Path) {
        throw "Cleanup failed: '$Path' is still there."
    }
}

# Returns $null when a locked folder can't be read here, or the reason the lock cases can't be proven. A process that
# bypasses permissions, such as root with CAP_DAC_OVERRIDE, can still read a folder locked with chmod 000.
function Test-FolderLock {
    $probe = Join-Path $work 'lock-probe'
    New-Item -ItemType Directory -Path $probe | Out-Null
    [IO.File]::WriteAllText((Join-Path $probe 'inside.txt'), 'inside')
    [IO.File]::AppendAllLines($lockedListPath, [string[]]@($probe))
    Lock-TestFolder $probe
    $readable = $true
    try {
        $null = Get-ChildItem -LiteralPath $probe -Force -ErrorAction Stop
    } catch {
        $readable = $false
    }

    Remove-HarnessDirectory $probe
    if ($readable) {
        'this account can still read a locked folder (for example, root with CAP_DAC_OVERRIDE), so an unreadable results folder cannot be made here'
    }
}

# Makes a lock case inconclusive, not passed or failed, when the shim's lock on the results folder didn't hold. The probe
# before the cases only shows that a lock can hold here, not that this one did.
function Assert-ResultsFolderLocked([string]$Case, [string]$ResultsDirectory) {
    $locked = Join-Path $ResultsDirectory 'locked'
    $listed = $true
    try {
        $null = Get-ChildItem -LiteralPath $locked -Force -ErrorAction Stop
    } catch {
        $listed = $false
    }

    if ($listed) {
        $script:inconclusiveReason = "the results folder's locked folder could still be listed, so this run did not have an unreadable results folder"
        throw "${Case}: inconclusive."
    }
}

function Assert-NativeFailure([string]$Case, $Run) {
    if ($null -eq $Run.NativeExit -or $Run.NativeExit -eq 0) { throw "${Case}: dotnet test did not fail (exit '$($Run.NativeExit)')." }
    if ($Run.Exit -ne $failureExit) { throw "${Case}: validate.ps1 exited $($Run.Exit), not the native exit $failureExit." }
}

$passed = 0
$failed = 0
$skipped = 0
try {
    New-Item -ItemType Directory -Path $work, $shimDirectory | Out-Null
    [IO.File]::WriteAllText($lockedListPath, '')
    Copy-Item -Path (Join-Path $PSScriptRoot 'validate-hang-fixture') -Destination $fixture -Recurse
    [IO.File]::WriteAllText((Join-Path $shimDirectory 'dotnet-shim.ps1'), $shim)
    if ($IsWindows) {
        # The Windows job launcher starts a native executable. Avoid a second round of parsing by cmd.exe.
        # Windows PowerShell can compile the stand-in without a project or package restore.
        $source = @"
using System;
using System.Diagnostics;
using System.IO;

/// <summary>Record the native argument vector and return the existing test script's exit code.</summary>
public static class ValidateDotnet {
    /// <summary>Pass arguments through the case's existing file, so paths with spaces stay intact.</summary>
    public static int Main(string[] args) {
        File.WriteAllLines(Environment.GetEnvironmentVariable("GRACE_VALIDATE_TEST_ARGUMENTS"), args);
        var script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dotnet-shim.ps1");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("GRACE_VALIDATE_TEST_PWSH"),
            "-NoProfile -NonInteractive -File \"" + script + "\"") { UseShellExecute = false };
        using (var child = Process.Start(start)) {
            child.WaitForExit();
            return child.ExitCode;
        }
    }
}
"@
        Set-TestEnvironment 'GRACE_VALIDATE_TEST_PWSH' (Join-Path $PSHOME 'pwsh.exe')
        [IO.File]::WriteAllText((Join-Path $shimDirectory 'ValidateDotnet.cs'), $source)
        Push-Location $shimDirectory
        try {
            & "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -NonInteractive -Command 'Add-Type -Path ./ValidateDotnet.cs -OutputAssembly ./dotnet.exe -OutputType ConsoleApplication'
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath './dotnet.exe')) { throw 'Could not build the dotnet stand-in.' }
        } finally {
            Pop-Location
        }
    } else {
        $launcher = Join-Path $shimDirectory 'dotnet'
        [IO.File]::WriteAllText($launcher, "#!/bin/sh`nexec pwsh -NoProfile -File `"`$(dirname `"`$0`")/dotnet-shim.ps1`" `"`$@`"`n")
        chmod +x $launcher
        if ($LASTEXITCODE -ne 0) { throw "Could not make the dotnet shim executable (exit $LASTEXITCODE)." }
    }
    [IO.File]::WriteAllText($strictNativeWrapper, $strictNative)

    # No MSBuild node or build server outlives a build, so nothing holds the work folder open.
    Set-TestEnvironment 'MSBUILDDISABLENODEREUSE' '1'
    $buildTemp = Join-Path $work 'build-tmp'
    New-Item -ItemType Directory -Path $buildTemp | Out-Null
    Set-ChildTemp $buildTemp
    Push-Location $repoRoot
    try {
        & $realDotnet build $fixtureProject -c Release --nologo -v quiet --disable-build-servers | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The hang fixture failed to build (exit $LASTEXITCODE)." }
    } finally {
        Pop-Location
    }

    $lockSkipReason = Test-FolderLock

    Set-TestEnvironment 'PATH' ($shimDirectory + [IO.Path]::PathSeparator + $env:PATH)
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_PROJECT' $fixtureProject
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_HANG_TIMEOUT' '3s'
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_REPO' $repoRoot
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_DOTNET' $realDotnet
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_FAILURE_EXIT' "$failureExit"
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_LOCKED_LIST' $lockedListPath

    $cases = [ordered]@{
        'a test that waits past the hang timeout is stopped and named' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.InTest"
            $null = Assert-HangArguments $Case $run
            Assert-NativeFailure $Case $run
            Assert-NoRawOrDumpOutput $Case $run
            Assert-Named $Case $run "$fixtureName.InTest.WaitsPastTheHangTimeout"
        }
        'a caller that turns native failures into errors still gets the native exit code and the name' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.InTest" -StrictNative
            $null = Assert-HangArguments $Case $run
            Assert-NativeFailure $Case $run
            Assert-Named $Case $run "$fixtureName.InTest.WaitsPastTheHangTimeout"
        }
        'an unreadable results folder still names the test and keeps the native exit code' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.InTest" 'locked-folder'
            $resultsDirectory = Assert-HangArguments $Case $run
            Assert-ResultsFolderLocked $Case $resultsDirectory
            Assert-NativeFailure $Case $run
            Assert-NoRawOrDumpOutput $Case $run
            Assert-Named $Case $run "$fixtureName.InTest.WaitsPastTheHangTimeout"
            $unread = 'Hang diagnostic: 1 item(s) in the results folder could not be read.'
            if ($run.Output -cnotcontains $unread) { throw "${Case}: the output did not contain '$unread'." }
        }
        'a long test name is cut to 300 characters, counting the marker' = {
            param($Case)
            if ($longTestName.Length -le 300) { throw "${Case}: the fixture name is only $($longTestName.Length) characters." }
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.LongName"
            $null = Assert-HangArguments $Case $run
            Assert-NativeFailure $Case $run
            Assert-Named $Case $run ($longTestName.Substring(0, 297) + '...')
        }
        'a hang before any test starts is stopped and reported as outside any test' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.InSetup"
            $null = Assert-HangArguments $Case $run
            Assert-NativeFailure $Case $run
            Assert-NoRawOrDumpOutput $Case $run
            $phase = 'Hang diagnostic: no test was left running; the blame collector wrote no sequence file.'
            if ($run.Output -cnotcontains $phase) { throw "${Case}: the output did not contain '$phase'." }
            if ($run.Output -match 'incomplete test:') { throw "${Case}: an incomplete test was named." }
        }
        'an unreadable results folder with no sequence file found reports an unknown phase' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.InSetup" 'locked-folder'
            $resultsDirectory = Assert-HangArguments $Case $run
            Assert-ResultsFolderLocked $Case $resultsDirectory
            Assert-NativeFailure $Case $run
            Assert-NoRawOrDumpOutput $Case $run
            foreach ($line in @(
                    'Hang diagnostic: 1 item(s) in the results folder could not be read.',
                    'Hang diagnostic: phase: unknown (results incomplete). What could not be read may name a test that was left running.')) {
                if ($run.Output -cnotcontains $line) { throw "${Case}: the output did not contain '$line'." }
            }

            if ($run.Output -match 'no test was left running|outside any test') { throw "${Case}: the phase was reported as known." }
        }
        'a passing run reports no hang and leaves no results folder' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.Quick"
            $resultsDirectory = Assert-HangArguments $Case $run
            if ($run.Exit -ne 0) { throw "${Case}: validate.ps1 exited $($run.Exit)." }
            if ($run.Output -match 'Hang diagnostic') { throw "${Case}: a hang diagnostic was printed." }
            if (Test-Path -LiteralPath $resultsDirectory) { throw "${Case}: the results folder was left behind." }
        }
        'a hidden file in a passing run''s results folder is kept' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.Quick" 'hidden-file'
            $resultsDirectory = Assert-HangArguments $Case $run
            if ($run.Exit -ne 0) { throw "${Case}: validate.ps1 exited $($run.Exit)." }
            if (-not (Test-Path -LiteralPath (Join-Path $resultsDirectory '.kept'))) { throw "${Case}: the hidden file was removed." }
            $kept = 'Test results folder kept: it holds files or could not be fully read.'
            if ($run.Output -cnotcontains $kept) { throw "${Case}: the output did not contain '$kept'." }
        }
        'a results folder that cannot be read leaves a passing run at exit 0' = {
            param($Case)
            $run = Invoke-FullValidate "FullyQualifiedName~$fixtureName.Quick" 'locked-folder'
            $resultsDirectory = Assert-HangArguments $Case $run
            Assert-ResultsFolderLocked $Case $resultsDirectory
            if ($run.Exit -ne 0) { throw "${Case}: validate.ps1 exited $($run.Exit)." }
            if (-not (Test-Path -LiteralPath (Join-Path $resultsDirectory 'locked'))) { throw "${Case}: the locked folder was removed." }
            $kept = 'Test results folder kept: it holds files or could not be fully read.'
            if ($run.Output -cnotcontains $kept) { throw "${Case}: the output did not contain '$kept'." }
        }
    }

    # These cases need a results folder this account cannot read.
    $lockCases = @(
        'an unreadable results folder still names the test and keeps the native exit code',
        'an unreadable results folder with no sequence file found reports an unknown phase',
        'a results folder that cannot be read leaves a passing run at exit 0'
    )

    $caseNumber = 0
    foreach ($case in $cases.Keys) {
        $caseNumber++
        if ($null -ne $lockSkipReason -and $lockCases -contains $case) {
            $skipped++
            Write-Output "SKIP: ${case}: $lockSkipReason."
            continue
        }

        $caseDirectory = Join-Path $work "case-$caseNumber"
        $problems = @()
        $script:inconclusiveReason = $null
        $inconclusive = $false
        try {
            Enter-TestCase $caseDirectory
            & $cases[$case] $case
        } catch {
            if ($null -ne $script:inconclusiveReason) {
                $inconclusive = $true
            } else {
                $problems += $_.Exception.Message
            }
        }

        try {
            Remove-HarnessDirectory $caseDirectory
        } catch {
            $problems += "${case}: cleanup failed: $($_.Exception.Message)"
        }

        if ($problems.Count -eq 0 -and $inconclusive) {
            $skipped++
            Write-Output "SKIP: ${case}: inconclusive: $($script:inconclusiveReason)."
        } elseif ($problems.Count -eq 0) {
            $passed++
            Write-Output "PASS: $case"
        } else {
            $failed++
            Write-Output "FAIL: $($problems -join ' ')"
        }
    }
} catch {
    $failed++
    Write-Output "FAIL: setup: $($_.Exception.Message)"
} finally {
    foreach ($name in $savedEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name])
    }

    try {
        Remove-HarnessDirectory $work
    } catch {
        $failed++
        Write-Output "FAIL: cleanup: $($_.Exception.Message)"
    }
}

Write-Output ("Passed: {0}, Failed: {1}, Skipped: {2}" -f $passed, $failed, $skipped)
if ($failed -gt 0) {
    exit 1
}
