[CmdletBinding()]
param(
    [ValidateSet('Generate', 'Check')]
    [string] $Mode = 'Generate'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$HarnessName = 'grace-sdk-harness'
$HarnessVersion = '0.1.0'
$HarnessSchemaVersion = 1

# OpenAPI Generator is fetched from Maven Central into a cache outside the checkout and must match this SHA-256.
# Maven Central publishes SHA-1 aa154752b82c9b84151cd4998ce2a86ed21f5bd3 and MD5 24803a056bc36a4f8824612fb31c8133
# for this artifact; both matched the download whose SHA-256 is pinned here.
$OpenApiGeneratorVersion = '7.22.0'
$OpenApiGeneratorJarUrl = "https://repo1.maven.org/maven2/org/openapitools/openapi-generator-cli/$OpenApiGeneratorVersion/openapi-generator-cli-$OpenApiGeneratorVersion.jar"
$OpenApiGeneratorJarSha256 = '3f1e6ce5c6ad4f15242c6170ab43aad4bad771622617eeece4a7d4f72ffaf329'

# Spec validation stays on. modelPropertyNaming=original keeps Grace's PascalCase wire names so the generated oneOf
# decoders match raw JSON keys. The null type mapping keeps 3.1 `type: 'null'` properties from importing a
# nonexistent Null model.
$TypeScriptGeneratorOptions = @(
    '-g', 'typescript-fetch',
    '--global-property', 'apiDocs=false,modelDocs=false,apiTests=false,modelTests=false',
    '--additional-properties', 'supportsES6=true,importFileExtension=.js,modelPropertyNaming=original',
    '--type-mappings', 'null=null',
    '--language-specific-primitives', 'null'
)
$TypeScriptGeneratedClientRelativePath = 'sdk/typescript/grace/src/internal/generated/openapi'
$TypeScriptGeneratedSourceEntries = @('apis', 'models', 'runtime.ts', 'index.ts')

# Directories under sdk/ that hold installed dependencies, caches or build output, skipped by the Markdown check.
$SdkScanExcludedDirectoryNames = @(
    'node_modules', 'dist', 'target', 'bin', 'obj', 'build', '__pycache__', '.pytest_cache', '.mypy_cache',
    '.ruff_cache', '.venv', 'venv', '.tox'
)

function Get-RepoRoot {
    $root = git rev-parse --show-toplevel
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($root)) {
        throw 'Unable to resolve repository root with git rev-parse.'
    }

    return $root.Trim()
}

function Get-FileSha256 {
    param([string] $Path)
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Write-Utf8NoBomLfFile {
    param(
        [string] $Path,
        [string] $Text
    )

    $directory = Split-Path -Parent $Path
    if (-not [string]::IsNullOrWhiteSpace($directory)) {
        New-Item -ItemType Directory -Force -Path $directory | Out-Null
    }

    $normalizedText = $Text -replace "`r`n", "`n"
    $encoding = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($Path, $normalizedText, $encoding)
}

function Get-CommandVersion {
    param(
        [string] $Command,
        [string[]] $Arguments
    )

    $resolved = Get-Command $Command -ErrorAction SilentlyContinue
    if ($null -eq $resolved) {
        return [ordered]@{
            command = $Command
            available = $false
            version = $null
        }
    }

    $versionOutput = & $Command @Arguments 2>&1
    $exitCode = $LASTEXITCODE
    $version = ($versionOutput | Select-Object -First 1)
    if ($null -ne $version) {
        $version = $version.ToString().Trim()
    }

    return [ordered]@{
        command = $Command
        available = $true
        version = $version
        exitCode = $exitCode
    }
}

function Write-ToolVersionDiagnostics {
    param([object[]] $ToolVersions)

    Write-Host 'Observed SDK harness tool versions (diagnostic only; not part of freshness):'
    foreach ($tool in $ToolVersions) {
        if ($tool.available) {
            Write-Host "  $($tool.command): $($tool.version)"
        }
        else {
            Write-Host "  $($tool.command): unavailable"
        }
    }
}

function Get-RelativeRepoPath {
    param(
        [string] $RepoRoot,
        [string] $Path
    )

    return [IO.Path]::GetRelativePath($RepoRoot, $Path).Replace('\', '/')
}

function Get-JavaCommand {
    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($env:JAVA_HOME)) {
        $candidates += Join-Path $env:JAVA_HOME 'bin/java.exe'
        $candidates += Join-Path $env:JAVA_HOME 'bin/java'
    }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return $candidate
        }
    }

    $java = Get-Command 'java' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $java) {
        return $java.Source
    }

    throw 'OpenAPI Generator needs Java 11 or later. Set JAVA_HOME or put java on PATH.'
}

function Get-OpenApiGeneratorJar {
    $cacheBase = [Environment]::GetFolderPath('LocalApplicationData')
    if ([string]::IsNullOrWhiteSpace($cacheBase)) {
        $cacheBase = [IO.Path]::GetTempPath()
    }

    $cacheDirectory = Join-Path $cacheBase "Grace/sdk-tools/openapi-generator-cli/$OpenApiGeneratorVersion"
    $jarPath = Join-Path $cacheDirectory "openapi-generator-cli-$OpenApiGeneratorVersion.jar"

    if (Test-Path -LiteralPath $jarPath -PathType Leaf) {
        $cachedSha256 = Get-FileSha256 $jarPath
        if ($cachedSha256 -eq $OpenApiGeneratorJarSha256) {
            return $jarPath
        }

        throw "Cached OpenAPI Generator jar at $jarPath has SHA-256 $cachedSha256, expected $OpenApiGeneratorJarSha256. Delete it to download again."
    }

    New-Item -ItemType Directory -Force -Path $cacheDirectory | Out-Null
    $downloadPath = "$jarPath.$([guid]::NewGuid().ToString('N')).download"
    try {
        Write-Host "Downloading OpenAPI Generator $OpenApiGeneratorVersion from $OpenApiGeneratorJarUrl."
        Invoke-WebRequest -Uri $OpenApiGeneratorJarUrl -OutFile $downloadPath -UseBasicParsing
        $downloadedSha256 = Get-FileSha256 $downloadPath
        if ($downloadedSha256 -ne $OpenApiGeneratorJarSha256) {
            throw "Downloaded OpenAPI Generator jar has SHA-256 $downloadedSha256, expected $OpenApiGeneratorJarSha256."
        }

        Move-Item -LiteralPath $downloadPath -Destination $jarPath -Force
    }
    finally {
        if (Test-Path -LiteralPath $downloadPath) {
            Remove-Item -LiteralPath $downloadPath -Force
        }
    }

    return $jarPath
}

function New-StagingDirectory {
    param([string] $RepoRoot)

    $staging = Join-Path ([IO.Path]::GetTempPath()) "grace-sdk-generate-$([guid]::NewGuid().ToString('N'))"
    $resolvedRoot = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if ([IO.Path]::GetFullPath($staging).StartsWith($resolvedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to stage generated output inside the checkout: $staging"
    }

    New-Item -ItemType Directory -Force -Path $staging | Out-Null
    return $staging
}

# Generates the TypeScript Fetch client outside the checkout and returns the required source files, keyed by their
# path relative to the generated client directory.
function Invoke-TypeScriptClientGeneration {
    param(
        [string] $ProjectionPath,
        [string] $StagingDirectory
    )

    $java = Get-JavaCommand
    $jar = Get-OpenApiGeneratorJar
    $rawOutput = Join-Path $StagingDirectory 'typescript-fetch'
    $generatorArguments = @('-jar', $jar, 'generate', '-i', $ProjectionPath, '-o', $rawOutput) + $TypeScriptGeneratorOptions

    Write-Host "Generating TypeScript client with OpenAPI Generator $OpenApiGeneratorVersion."
    $output = & $java @generatorArguments 2>&1
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        $output | ForEach-Object { Write-Host $_ }
        throw "OpenAPI Generator failed for typescript-fetch with exit code $exitCode."
    }

    $output | Where-Object { $_ -match '\b(WARN|ERROR)\b' } | ForEach-Object { Write-Host "  $_" }

    # Ordinal keys keep case-only differences distinct on every platform.
    $files = [System.Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $TypeScriptGeneratedSourceEntries) {
        $entryPath = Join-Path $rawOutput $entry
        if (-not (Test-Path -LiteralPath $entryPath)) {
            throw "OpenAPI Generator did not produce $entry for typescript-fetch."
        }

        $entryFiles = if (Test-Path -LiteralPath $entryPath -PathType Leaf) {
            @(Get-Item -LiteralPath $entryPath)
        }
        else {
            @(Get-ChildItem -LiteralPath $entryPath -Recurse -File)
        }

        foreach ($file in $entryFiles) {
            $relative = [IO.Path]::GetRelativePath($rawOutput, $file.FullName).Replace('\', '/')
            if ($file.Extension -ne '.ts') {
                throw "OpenAPI Generator produced a non-TypeScript file in the required source: $relative"
            }

            # Normalize to LF, no trailing whitespace and one final newline so the client passes git diff --check.
            $text = ([IO.File]::ReadAllText($file.FullName)) -replace "`r`n", "`n" -replace '(?m)[ \t]+$', ''
            $files[$relative] = $text.TrimEnd("`n") + "`n"
        }
    }

    return , $files
}

function Get-TrackedGeneratedClientFiles {
    param([string] $ClientDirectory)

    $files = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    if (-not (Test-Path -LiteralPath $ClientDirectory -PathType Container)) {
        return , $files
    }

    foreach ($file in Get-ChildItem -LiteralPath $ClientDirectory -Recurse -File -Force) {
        $relative = [IO.Path]::GetRelativePath($ClientDirectory, $file.FullName).Replace('\', '/')
        $files[$relative] = $file.FullName
    }

    return , $files
}

function Assert-StagedClient {
    param(
        [string] $Directory,
        $ExpectedFiles
    )

    $staged = Get-TrackedGeneratedClientFiles $Directory
    if ($staged.Count -ne $ExpectedFiles.Count) {
        throw "Staged client at $Directory has $($staged.Count) files, expected $($ExpectedFiles.Count)."
    }

    foreach ($relative in $ExpectedFiles.Keys) {
        if (-not $staged.ContainsKey($relative)) {
            throw "Staged client at $Directory is missing $relative."
        }

        if ([IO.File]::ReadAllText($staged[$relative]) -cne $ExpectedFiles[$relative]) {
            throw "Staged client file $relative does not match the generated content."
        }

        if ($relative -match '\.(md|markdown)$') {
            throw "Staged client contains Markdown: $relative"
        }
    }
}

# Stages the client and every metadata file next to its target, verifies them, then swaps them in by rename. Until
# every swap succeeds the previous client and metadata stay on disk, and any failure restores them.
function Publish-GeneratedOutputs {
    param(
        [object[]] $GeneratedFiles,
        [string] $ClientDirectory,
        $ClientFiles
    )

    $token = [guid]::NewGuid().ToString('N')
    $incomingClient = "$ClientDirectory.incoming-$token"
    $previousClient = "$ClientDirectory.previous-$token"
    $clientMovedAside = $false
    $clientSwapped = $false
    $stagedFiles = New-Object System.Collections.Generic.List[object]
    $swappedFiles = New-Object System.Collections.Generic.List[object]

    try {
        foreach ($relative in $ClientFiles.Keys) {
            Write-Utf8NoBomLfFile (Join-Path $incomingClient $relative) $ClientFiles[$relative]
        }

        Assert-StagedClient $incomingClient $ClientFiles

        foreach ($file in $GeneratedFiles) {
            $staged = [pscustomobject]@{
                target = $file.path
                incoming = "$($file.path).incoming-$token"
                previous = "$($file.path).previous-$token"
                hadPrevious = Test-Path -LiteralPath $file.path -PathType Leaf
            }
            $stagedFiles.Add($staged)
            Write-Utf8NoBomLfFile $staged.incoming $file.text
            if ([IO.File]::ReadAllText($staged.incoming) -cne ($file.text -replace "`r`n", "`n")) {
                throw "Staged file $($staged.incoming) does not match the generated content."
            }
        }

        if (Test-Path -LiteralPath $ClientDirectory) {
            Move-Item -LiteralPath $ClientDirectory -Destination $previousClient
            $clientMovedAside = $true
        }

        Move-Item -LiteralPath $incomingClient -Destination $ClientDirectory
        $clientSwapped = $true

        foreach ($staged in $stagedFiles) {
            if ($staged.hadPrevious) {
                Move-Item -LiteralPath $staged.target -Destination $staged.previous
            }

            $swappedFiles.Add($staged)
            Move-Item -LiteralPath $staged.incoming -Destination $staged.target
        }
    }
    catch {
        for ($index = $swappedFiles.Count - 1; $index -ge 0; $index--) {
            $staged = $swappedFiles[$index]
            if (Test-Path -LiteralPath $staged.previous) {
                Move-Item -LiteralPath $staged.previous -Destination $staged.target -Force
            }
            elseif (-not $staged.hadPrevious -and (Test-Path -LiteralPath $staged.target)) {
                Remove-Item -LiteralPath $staged.target -Force
            }
        }

        if ($clientSwapped) {
            Remove-Item -LiteralPath $ClientDirectory -Recurse -Force
        }

        if ($clientMovedAside) {
            Move-Item -LiteralPath $previousClient -Destination $ClientDirectory
        }

        throw
    }
    finally {
        if (Test-Path -LiteralPath $incomingClient) {
            Remove-Item -LiteralPath $incomingClient -Recurse -Force -ErrorAction SilentlyContinue
        }

        foreach ($staged in $stagedFiles) {
            if (Test-Path -LiteralPath $staged.incoming) {
                Remove-Item -LiteralPath $staged.incoming -Force -ErrorAction SilentlyContinue
            }
        }
    }

    if (Test-Path -LiteralPath $previousClient) {
        Remove-Item -LiteralPath $previousClient -Recurse -Force
    }

    foreach ($staged in $stagedFiles) {
        if (Test-Path -LiteralPath $staged.previous) {
            Remove-Item -LiteralPath $staged.previous -Force
        }
    }
}

function Get-SdkMarkdownFiles {
    param([string] $RepoRoot)

    $found = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Generic.Stack[string]
    $pending.Push((Join-Path $RepoRoot 'sdk'))

    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($child in Get-ChildItem -LiteralPath $directory -Force) {
            if ($child.PSIsContainer) {
                if ($SdkScanExcludedDirectoryNames -notcontains $child.Name -and $child.Name -notlike '*.egg-info') {
                    $pending.Push($child.FullName)
                }
            }
            elseif ($child.Extension -ieq '.md' -or $child.Extension -ieq '.markdown') {
                $found.Add((Get-RelativeRepoPath $RepoRoot $child.FullName))
            }
        }
    }

    return @($found | Sort-Object)
}

function Get-OpenApiMetadata {
    param([string] $ProjectionPath)

    $text = Get-Content -LiteralPath $ProjectionPath -Raw
    $openApiVersion = [regex]::Match($text, '(?m)^openapi:\s*[''"]?([^''"\r\n]+)[''"]?\s*$').Groups[1].Value.Trim()
    $apiContractVersion = [regex]::Match($text, '(?m)^\s*version:\s*[''"]?([^''"\r\n]+)[''"]?\s*$').Groups[1].Value.Trim()
    $title = [regex]::Match($text, '(?m)^\s*title:\s*[''"]?([^''"\r\n]+)[''"]?\s*$').Groups[1].Value.Trim()
    $pathCount = ([regex]::Matches($text, '(?m)^  /')).Count

    if ([string]::IsNullOrWhiteSpace($openApiVersion)) {
        throw "Unable to read OpenAPI version from $ProjectionPath."
    }

    if ([string]::IsNullOrWhiteSpace($apiContractVersion)) {
        throw "Unable to read API contract version from $ProjectionPath."
    }

    return [ordered]@{
        openApiVersion = $openApiVersion
        apiContractVersion = $apiContractVersion
        title = $title
        pathCount = $pathCount
    }
}

function Get-GeneratedFiles {
    param(
        [string] $RepoRoot,
        [object] $Metadata,
        [string] $ProjectionRelativePath,
        [string] $ProjectionSha256
    )

    $banner = "Generated by $HarnessName $HarnessVersion from $ProjectionRelativePath ($ProjectionSha256). Do not edit by hand."

    return @(
        [pscustomobject]@{
            path = Join-Path $RepoRoot 'sdk/generated/generator-report.json'
            text = $null
            kind = 'generator-report'
        },
        [pscustomobject]@{
            path = Join-Path $RepoRoot 'sdk/typescript/grace/src/internal/generated/grace-raw-client-metadata.ts'
            text = @"
// $banner

export const rawClientMetadata = {
  apiContractVersion: "$($Metadata.apiContractVersion)",
  openApiVersion: "$($Metadata.openApiVersion)",
  openApiProjection: "$ProjectionRelativePath",
  openApiProjectionSha256: "$ProjectionSha256",
  generator: "$HarnessName",
  generatorVersion: "$HarnessVersion",
} as const;
"@
            kind = 'typescript-generated-metadata'
        },
        [pscustomobject]@{
            path = Join-Path $RepoRoot 'sdk/python/grace-sdk/src/grace_sdk/_generated/grace_raw_client_metadata.py'
            text = @"
# $banner

API_CONTRACT_VERSION = "$($Metadata.apiContractVersion)"
OPENAPI_VERSION = "$($Metadata.openApiVersion)"
OPENAPI_PROJECTION = "$ProjectionRelativePath"
OPENAPI_PROJECTION_SHA256 = "$ProjectionSha256"
GENERATOR = "$HarnessName"
GENERATOR_VERSION = "$HarnessVersion"
"@
            kind = 'python-generated-metadata'
        },
        [pscustomobject]@{
            path = Join-Path $RepoRoot 'sdk/python/grace-sdk/src/grace_sdk/_generated/__init__.py'
            text = @"
# $banner
"@
            kind = 'python-generated-package'
        },
        [pscustomobject]@{
            path = Join-Path $RepoRoot 'sdk/rust/grace-sdk/src/generated.rs'
            text = @"
// $banner

pub(crate) const API_CONTRACT_VERSION: &str = "$($Metadata.apiContractVersion)";
pub(crate) const OPENAPI_VERSION: &str = "$($Metadata.openApiVersion)";
pub(crate) const OPENAPI_PROJECTION: &str = "$ProjectionRelativePath";
pub(crate) const OPENAPI_PROJECTION_SHA256: &str = "$ProjectionSha256";
pub(crate) const GENERATOR: &str = "$HarnessName";
pub(crate) const GENERATOR_VERSION: &str = "$HarnessVersion";
"@
            kind = 'rust-generated-metadata'
        },
        [pscustomobject]@{
            path = Join-Path $RepoRoot 'sdk/dotnet/Grace.Sdk.Harness/Internal/Generated/GraceRawClientMetadata.cs'
            text = @"
// $banner

namespace Grace.Sdk.Harness.Internal.Generated;

internal static class GraceRawClientMetadata
{
    public const string ApiContractVersion = "$($Metadata.apiContractVersion)";
    public const string OpenApiVersion = "$($Metadata.openApiVersion)";
    public const string OpenApiProjection = "$ProjectionRelativePath";
    public const string OpenApiProjectionSha256 = "$ProjectionSha256";
    public const string Generator = "$HarnessName";
    public const string GeneratorVersion = "$HarnessVersion";
}
"@
            kind = 'dotnet-generated-metadata'
        }
    )
}

$repoRoot = Get-RepoRoot
$projectionRelativePath = 'src/OpenAPI/Grace.OpenAPI.3.1.2.yaml'
$projectionPath = Join-Path $repoRoot $projectionRelativePath

if (-not (Test-Path -LiteralPath $projectionPath -PathType Leaf)) {
    throw "OpenAPI projection not found at $projectionPath."
}

$projectionSha256 = Get-FileSha256 $projectionPath
$metadata = Get-OpenApiMetadata $projectionPath
$generatedFiles = @(Get-GeneratedFiles $repoRoot $metadata $projectionRelativePath $projectionSha256)
$toolVersions = @(
    Get-CommandVersion 'pwsh' @('--version')
    Get-CommandVersion 'dotnet' @('--version')
    Get-CommandVersion 'node' @('--version')
    Get-CommandVersion 'npm' @('--version')
    Get-CommandVersion 'python' @('--version')
    Get-CommandVersion 'cargo' @('--version')
    Get-CommandVersion 'rustc' @('--version')
)

$reportPath = Join-Path $repoRoot 'sdk/generated/generator-report.json'
$report = [ordered]@{
    schemaVersion = $HarnessSchemaVersion
    generatedBy = $HarnessName
    generatorVersion = $HarnessVersion
    generatorPinned = $true
    generatedClientBoundary = 'internal-behind-facades'
    sourceProjection = $projectionRelativePath
    sourceProjectionSha256 = $projectionSha256
    openApiVersion = $metadata.openApiVersion
    apiContractVersion = $metadata.apiContractVersion
    pathCount = $metadata.pathCount
    toolVersionDiagnostics = 'console-only'
    toolVersionCommands = @($toolVersions | ForEach-Object { $_.command })
    generatedFiles = @($generatedFiles |
        Where-Object { $_.kind -ne 'generator-report' } |
        ForEach-Object {
            [ordered]@{
                path = [IO.Path]::GetRelativePath($repoRoot, $_.path).Replace('\', '/')
                kind = $_.kind
            }
        })
    generatedClients = @(
        [ordered]@{
            path = $TypeScriptGeneratedClientRelativePath
            kind = 'typescript-generated-client'
            generator = 'openapi-generator-cli'
            generatorVersion = $OpenApiGeneratorVersion
            generatorJarSha256 = $OpenApiGeneratorJarSha256
            generatorOptions = $TypeScriptGeneratorOptions
            sourceEntries = $TypeScriptGeneratedSourceEntries
        }
    )
}

$reportJson = $report | ConvertTo-Json -Depth 10
$generatedFiles[0].text = "$reportJson`n"
Write-ToolVersionDiagnostics $toolVersions

$typeScriptClientDirectory = Join-Path $repoRoot $TypeScriptGeneratedClientRelativePath
$stagingDirectory = New-StagingDirectory $repoRoot
try {
    # Generation finishes outside the checkout before anything is written, so a failure leaves the last good client.
    $typeScriptClientFiles = Invoke-TypeScriptClientGeneration $projectionPath $stagingDirectory
}
finally {
    Remove-Item -LiteralPath $stagingDirectory -Recurse -Force -ErrorAction SilentlyContinue
}

if ($Mode -eq 'Generate') {
    # Refuse before writing anything, so a Markdown hit leaves the last good client and metadata in place.
    $markdownFiles = @(Get-SdkMarkdownFiles $repoRoot)
    if ($markdownFiles.Count -gt 0) {
        $markdownFiles | ForEach-Object { Write-Host "[FAIL] Markdown is not allowed under sdk/: $_." }
        throw 'Markdown files exist under sdk/. Remove them; generated SDK trees must not contain Markdown.'
    }

    Publish-GeneratedOutputs $generatedFiles $typeScriptClientDirectory $typeScriptClientFiles

    foreach ($file in $generatedFiles) {
        Write-Host "Generated $([IO.Path]::GetRelativePath($repoRoot, $file.path))."
    }

    Write-Host "Generated $TypeScriptGeneratedClientRelativePath ($($typeScriptClientFiles.Count) files)."
}
else {
    $mismatches = New-Object System.Collections.Generic.List[string]

    $trackedClientFiles = Get-TrackedGeneratedClientFiles $typeScriptClientDirectory
    foreach ($relative in $typeScriptClientFiles.Keys) {
        $displayPath = "$TypeScriptGeneratedClientRelativePath/$relative"
        if (-not $trackedClientFiles.ContainsKey($relative)) {
            $mismatches.Add("Missing $displayPath.")
            continue
        }

        $actual = ([IO.File]::ReadAllText($trackedClientFiles[$relative])) -replace "`r`n", "`n"
        if ($actual -cne $typeScriptClientFiles[$relative]) {
            $mismatches.Add("Stale $displayPath.")
        }
    }

    foreach ($relative in @($trackedClientFiles.Keys | Sort-Object -CaseSensitive)) {
        if (-not $typeScriptClientFiles.ContainsKey($relative)) {
            $mismatches.Add("Unexpected $TypeScriptGeneratedClientRelativePath/$relative.")
        }
    }

    foreach ($markdownFile in Get-SdkMarkdownFiles $repoRoot) {
        $mismatches.Add("Markdown is not allowed under sdk/: $markdownFile.")
    }

    foreach ($file in $generatedFiles) {
        if (-not (Test-Path -LiteralPath $file.path -PathType Leaf)) {
            $mismatches.Add("Missing $([IO.Path]::GetRelativePath($repoRoot, $file.path)).")
            continue
        }

        $actual = Get-Content -LiteralPath $file.path -Raw
        $expected = $file.text -replace "`r`n", "`n"
        $actualNormalized = $actual -replace "`r`n", "`n"

        if ($actualNormalized -ne $expected) {
            $mismatches.Add("Stale $([IO.Path]::GetRelativePath($repoRoot, $file.path)).")
        }
    }

    if ($mismatches.Count -gt 0) {
        $mismatches | ForEach-Object { Write-Host "[FAIL] $_" }
        throw "SDK generated client harness freshness check failed. Run 'pwsh ./sdk/scripts/generate-sdk-clients.ps1 -Mode Generate'."
    }

    Write-Host 'SDK generated client harness freshness check passed.'
}
