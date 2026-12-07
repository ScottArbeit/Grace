[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Runs validate.ps1 -Full in a child pwsh, as CI does, with a native dotnet shim first on PATH (dotnet.cmd on Windows,
# an executable dotnet script elsewhere) that runs dotnet-shim.ps1 in its own pwsh. The shim records the arguments
# validate.ps1 passed, then runs the real dotnet test against the small fixture project in validate-hang-fixture instead
# of src/Grace.slnx, with a 3-second hang timeout instead of 10 minutes, and turns a failure into exit code 42. After
# the run it can leave a hidden file or a folder no one may read in the results folder. The fixture is not in
# Grace.slnx, so no suite runs it. Nothing here needs credentials, Aspire, or hosted resources.

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$validateScript = Join-Path $repoRoot 'scripts/validate.ps1'
$work = Join-Path ([IO.Path]::GetTempPath()) "grace-validate-hang-$([guid]::NewGuid().ToString('N'))"
$fixture = Join-Path $work 'fixture'
$shimDirectory = Join-Path $work 'shim'
$runDirectory = Join-Path $work 'run'
$argumentsPath = Join-Path $work 'arguments.txt'
$nativeExitPath = Join-Path $work 'native-exit.txt'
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

$shim = @'
$received = [string[]]$args
[IO.File]::WriteAllLines($env:GRACE_VALIDATE_TEST_ARGUMENTS, $received)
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
    $locked = Join-Path $resultsDirectory 'locked'
    New-Item -ItemType Directory -Path $locked | Out-Null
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
    Remove-Item -LiteralPath $argumentsPath, $nativeExitPath -Force -ErrorAction SilentlyContinue
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_FILTER' $Filter
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_AFTER_RUN' $AfterRun
    Push-Location $runDirectory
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

    $nativeExit = if (Test-Path -LiteralPath $nativeExitPath) { [int](Get-Content -LiteralPath $nativeExitPath -Raw) } else { $null }
    $arguments = if (Test-Path -LiteralPath $argumentsPath) { @(Get-Content -LiteralPath $argumentsPath) } else { @() }
    [pscustomobject]@{ Output = $output; Exit = $exit; NativeExit = $nativeExit; Arguments = $arguments }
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
    $expectedRoot = Join-Path $runDirectory 'TestResults'
    if (-not [IO.Path]::IsPathRooted($resultsDirectory) -or -not $resultsDirectory.StartsWith($expectedRoot)) {
        throw "${Case}: the results directory '$resultsDirectory' is not under '$expectedRoot'."
    }

    $resultsDirectory
}

function Assert-NoRawOrDumpOutput([string]$Case, $Run) {
    if (($Run.Output -join "`n") -match '<TestSequence|<Test |Completed=') { throw "${Case}: raw sequence XML was printed." }
    $dumps = @(Get-ChildItem -LiteralPath $runDirectory -Recurse -Force -File -Filter '*.dmp' -ErrorAction SilentlyContinue)
    if ($dumps.Count -ne 0) { throw "${Case}: a dump was written." }
}

function Assert-Named([string]$Case, $Run, [string]$Name) {
    $named = "Hang diagnostic: incomplete test: $Name (project $fixtureName)"
    if ($Run.Output -cnotcontains $named) { throw "${Case}: the output did not contain '$named'." }
}

# Gives back read access to any folder the shim locked, so the work folder can be removed.
function Unlock-TestFolders {
    $lockedFolders = @(Get-ChildItem -LiteralPath $runDirectory -Recurse -Force -Directory -Filter 'locked' -ErrorAction SilentlyContinue)
    foreach ($folder in $lockedFolders) {
        if ($IsWindows) { icacls $folder.FullName /remove:d '*S-1-1-0' | Out-Null } else { chmod 700 $folder.FullName }
    }
}

function Assert-NativeFailure([string]$Case, $Run) {
    if ($null -eq $Run.NativeExit -or $Run.NativeExit -eq 0) { throw "${Case}: dotnet test did not fail (exit '$($Run.NativeExit)')." }
    if ($Run.Exit -ne $failureExit) { throw "${Case}: validate.ps1 exited $($Run.Exit), not the native exit $failureExit." }
}

try {
    New-Item -ItemType Directory -Path $shimDirectory, $runDirectory | Out-Null
    Copy-Item -Path (Join-Path $PSScriptRoot 'validate-hang-fixture') -Destination $fixture -Recurse
    [IO.File]::WriteAllText((Join-Path $shimDirectory 'dotnet-shim.ps1'), $shim)
    if ($IsWindows) {
        [IO.File]::WriteAllText((Join-Path $shimDirectory 'dotnet.cmd'),
            "@pwsh -NoProfile -File `"%~dp0dotnet-shim.ps1`" %*`r`n@exit /b %ERRORLEVEL%`r`n")
    } else {
        $launcher = Join-Path $shimDirectory 'dotnet'
        [IO.File]::WriteAllText($launcher, "#!/bin/sh`nexec pwsh -NoProfile -File `"`$(dirname `"`$0`")/dotnet-shim.ps1`" `"`$@`"`n")
        chmod +x $launcher
    }
    [IO.File]::WriteAllText($strictNativeWrapper, $strictNative)

    Push-Location $repoRoot
    try {
        & $realDotnet build $fixtureProject -c Release --nologo -v quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The hang fixture failed to build (exit $LASTEXITCODE)." }
    } finally {
        Pop-Location
    }

    Set-TestEnvironment 'PATH' ($shimDirectory + [IO.Path]::PathSeparator + $env:PATH)
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_ARGUMENTS' $argumentsPath
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_NATIVE_EXIT' $nativeExitPath
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_PROJECT' $fixtureProject
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_HANG_TIMEOUT' '3s'
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_REPO' $repoRoot
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_DOTNET' $realDotnet
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_FAILURE_EXIT' "$failureExit"

    $failures = 0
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
            $null = Assert-HangArguments $Case $run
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
            if ($run.Exit -ne 0) { throw "${Case}: validate.ps1 exited $($run.Exit)." }
            if (-not (Test-Path -LiteralPath (Join-Path $resultsDirectory 'locked'))) { throw "${Case}: the locked folder was removed." }
            $kept = 'Test results folder kept: it holds files or could not be fully read.'
            if ($run.Output -cnotcontains $kept) { throw "${Case}: the output did not contain '$kept'." }
        }
    }

    foreach ($case in $cases.Keys) {
        try {
            & $cases[$case] $case
            Write-Output "PASS: $case"
        } catch {
            $failures++
            Write-Output "FAIL: $($_.Exception.Message)"
        }
    }

    if ($failures -gt 0) { throw "$failures of $($cases.Count) validate.ps1 hang cases failed." }
} finally {
    foreach ($name in $savedEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name])
    }

    Unlock-TestFolders
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
