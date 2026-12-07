[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Runs validate.ps1 -Full in a child pwsh, as CI does, with a dotnet shim first on PATH. The shim records the arguments
# validate.ps1 passed, then runs the real dotnet test against the small fixture project in validate-hang-fixture instead
# of src/Grace.slnx, with a 3-second hang timeout instead of 10 minutes, and turns a failure into exit code 42. The
# fixture is not in Grace.slnx, so no suite runs it. Nothing here needs credentials, Aspire, or hosted resources.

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
# dotnet test fails with 1, the same code validate.ps1 uses for its own failures, so a failure leaves as a distinct code.
if ($code -ne 0) { $code = [int]$env:GRACE_VALIDATE_TEST_FAILURE_EXIT }
exit $code
'@

function Set-TestEnvironment([string]$Name, [string]$Value) {
    if (-not $savedEnvironment.ContainsKey($Name)) {
        $savedEnvironment[$Name] = [Environment]::GetEnvironmentVariable($Name)
    }

    [Environment]::SetEnvironmentVariable($Name, $Value)
}

# Runs validate.ps1 -Full against the fixture tests that match $Filter.
function Invoke-FullValidate([string]$Filter) {
    Remove-Item -LiteralPath $argumentsPath, $nativeExitPath -Force -ErrorAction SilentlyContinue
    Set-TestEnvironment 'GRACE_VALIDATE_TEST_FILTER' $Filter
    Push-Location $runDirectory
    try {
        $output = @(& pwsh -NoProfile -File $validateScript -Full -SkipFormat -SkipBuild -Configuration Release 2>&1 |
            ForEach-Object { "$_" })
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
    if (@(Get-ChildItem -LiteralPath $runDirectory -Recurse -File -Filter '*.dmp').Count -ne 0) { throw "${Case}: a dump was written." }
}

function Assert-NativeFailure([string]$Case, $Run) {
    if ($null -eq $Run.NativeExit -or $Run.NativeExit -eq 0) { throw "${Case}: dotnet test did not fail (exit '$($Run.NativeExit)')." }
    if ($Run.Exit -ne $failureExit) { throw "${Case}: validate.ps1 exited $($Run.Exit), not the native exit $failureExit." }
}

try {
    New-Item -ItemType Directory -Path $shimDirectory, $runDirectory | Out-Null
    Copy-Item -Path (Join-Path $PSScriptRoot 'validate-hang-fixture') -Destination $fixture -Recurse
    [IO.File]::WriteAllText((Join-Path $shimDirectory 'dotnet.ps1'), $shim)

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
            $named = "Hang diagnostic: incomplete test: $fixtureName.InTest.WaitsPastTheHangTimeout (project $fixtureName)"
            if ($run.Output -cnotcontains $named) { throw "${Case}: the output did not contain '$named'." }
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

    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
