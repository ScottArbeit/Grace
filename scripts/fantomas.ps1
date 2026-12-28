# Run only the restored manifest tool. All file names are relative to src.
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('Version', 'Check', 'Format')]
    [string] $Mode,
    [Parameter(Position = 1, ValueFromRemainingArguments)]
    [string[]] $Files
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$manifest = Get-Content "$PSScriptRoot/../.config/dotnet-tools.json" -Raw | ConvertFrom-Json
$pin = $manifest.tools.fantomas.version
if ($pin -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected an exact Fantomas version in .config/dotnet-tools.json.' }

Push-Location "$PSScriptRoot/../src"
try {
    if (-not (Test-Path -LiteralPath .editorconfig -PathType Leaf)) { throw 'Missing src/.editorconfig.' }
    $actual = & dotnet tool run fantomas --version
    if ($LASTEXITCODE -ne 0) { throw "Cannot run local Fantomas $pin. Run dotnet tool restore from the repo root." }
    Write-Host "$actual"
    if ("$actual" -notmatch '^Fantomas v(\d+\.\d+\.\d+)(?:\+[\w.-]+)?$' -or $Matches[1] -cne $pin) {
        throw "Expected Fantomas $pin. Run dotnet tool restore from the repo root."
    }
    if ($Mode -eq 'Version') { exit 0 }
    if (-not $Files) { throw "$Mode requires F# files relative to src." }
    [string[]] $paths = foreach ($file in $Files) {
        $item = Get-Item -LiteralPath $file
        if ($item.PSIsContainer -or $item.Extension -notin '.fs', '.fsi', '.fsx' -or
            [IO.Path]::GetRelativePath($PWD.Path, $item.FullName) -match '^\.\.[\\/]') {
            throw "Expected an F# file under src. Received '$file'."
        }
        $item.FullName
    }
    if ($Mode -eq 'Check') {
        & dotnet tool run fantomas check @paths
    } else {
        & dotnet tool run fantomas @paths
    }
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
