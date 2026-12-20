[CmdletBinding()]
param(
    # The interpreter that builds the wheel and creates the clean virtual environment.
    [string] $Python = 'python'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Builds the grace-sdk wheel from the checked-in source without running a generator, installs it in a new virtual
# environment outside the checkout, and runs the package tests with that environment's interpreter in isolated mode, so
# grace_sdk can only be imported from the installed wheel.

function Invoke-NativeCommand {
    param(
        [string] $FilePath,
        [string[]] $ArgumentList
    )

    & $FilePath @ArgumentList
    if ($LASTEXITCODE -ne 0) {
        $commandText = @($FilePath) + $ArgumentList -join ' '
        throw "Native command failed with exit code $LASTEXITCODE`: $commandText"
    }
}

$packageRoot = Split-Path -Parent $PSScriptRoot
$testsDirectory = Join-Path $packageRoot 'tests'
$workDirectory = Join-Path ([IO.Path]::GetTempPath()) "grace-sdk-python-$([guid]::NewGuid().ToString('N'))"
$wheelDirectory = Join-Path $workDirectory 'dist'
$venvDirectory = Join-Path $workDirectory 'venv'

New-Item -ItemType Directory -Force -Path $workDirectory | Out-Null
try {
    Write-Host '==> Build the grace-sdk wheel from checked-in source'
    Invoke-NativeCommand $Python @('-m', 'pip', 'wheel', '--no-deps', '--wheel-dir', $wheelDirectory, $packageRoot)
    $wheels = @(Get-ChildItem -LiteralPath $wheelDirectory -Filter 'grace_sdk-*.whl')
    if ($wheels.Count -ne 1) {
        throw "Expected one grace_sdk wheel in $wheelDirectory, found $($wheels.Count)."
    }

    Write-Host '==> Install the wheel in a clean virtual environment'
    Invoke-NativeCommand $Python @('-m', 'venv', $venvDirectory)
    $venvPython = if ($IsWindows) { Join-Path $venvDirectory 'Scripts/python.exe' } else { Join-Path $venvDirectory 'bin/python' }
    Invoke-NativeCommand $venvPython @('-m', 'pip', 'install', '--disable-pip-version-check', $wheels[0].FullName)

    Write-Host '==> Run the package tests against the installed client'
    Push-Location $workDirectory
    try {
        Invoke-NativeCommand $venvPython @('-I', '-B', '-m', 'unittest', 'discover', '--start-directory', $testsDirectory, '--top-level-directory', $testsDirectory, '--verbose')
    }
    finally {
        Pop-Location
    }
}
finally {
    Remove-Item -LiteralPath $workDirectory -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host 'Installed Python client tests passed.'
