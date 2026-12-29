# Check the restored local tool without changing tracked files or restoring anything.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$src = New-Item -ItemType Directory "$root/src"
try {
    New-Item -ItemType Directory "$root/scripts", "$root/.config" | Out-Null
    Copy-Item "$PSScriptRoot/fantomas.ps1" "$root/scripts"
    Copy-Item "$PSScriptRoot/../src/.editorconfig" $src
    $manifest = "$root/.config/dotnet-tools.json"
    Copy-Item "$PSScriptRoot/../.config/dotnet-tools.json" $manifest
    $pin = Get-Content $manifest -Raw | ConvertFrom-Json
    $file = "$src/Example file.fs"
    [IO.File]::WriteAllText($file, "module Example`nlet x=1`n")
    $before = (Get-FileHash $file).Hash
    $command = @('-NoProfile', '-File', "$root/scripts/fantomas.ps1")
    $version = & pwsh @command Version
    if ($LASTEXITCODE -ne 0 -or "$version" -notlike "Fantomas v$($pin.tools.fantomas.version)+*") {
        throw "Unexpected version output $version"
    }
    & pwsh @command Check 'Example file.fs'
    if ($LASTEXITCODE -ne 99 -or (Get-FileHash $file).Hash -ne $before) { throw 'Check must report drift without writing.' }

    # Let dotnet find the restored version in src while the wrapper expects a different pin.
    Copy-Item $manifest "$src/dotnet-tools.json"
    $expected = $pin.tools.fantomas.version
    $pin.tools.fantomas.version = '0.0.1'
    $pin | ConvertTo-Json -Depth 5 | Set-Content $manifest
    $failure = & pwsh @command Format 'Example file.fs' 2>&1
    if ($LASTEXITCODE -eq 0 -or "$failure" -notlike "*$expected*0.0.1*" -or (Get-FileHash $file).Hash -ne $before) {
        throw "Version mismatch must stop before formatting. $failure"
    }
    Copy-Item "$src/dotnet-tools.json" $manifest -Force
    & pwsh @command Format 'Example file.fs'
    if ($LASTEXITCODE -ne 0 -or (Get-Content $file -Raw) -cne "module Example`n`nlet x = 1`n") { throw 'Format failed.' }
    & pwsh @command Check 'Example file.fs'
    if ($LASTEXITCODE -ne 0) { throw 'Formatted file failed Check.' }
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
