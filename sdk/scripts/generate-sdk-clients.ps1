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
# All three clients use the first tag for the SDK class or module. Secondary tags such as Storage are for documentation.
$TypeScriptGeneratorOptions = @(
    '-g', 'typescript-fetch',
    '--openapi-normalizer', 'KEEP_ONLY_FIRST_TAG_IN_OPERATION=true',
    '--global-property', 'apiDocs=false,modelDocs=false,apiTests=false,modelTests=false',
    '--additional-properties', 'supportsES6=true,importFileExtension=.js,modelPropertyNaming=original',
    '--type-mappings', 'null=null',
    '--language-specific-primitives', 'null'
)
$TypeScriptGeneratedClientRelativePath = 'sdk/typescript/grace/src/internal/generated/openapi'
$TypeScriptGeneratedSourceEntries = @('apis', 'models', 'runtime.ts', 'index.ts')

# The Python client is generated as the grace_sdk._generated.openapi subpackage, so its absolute imports resolve inside
# the existing grace-sdk package. Its third-party runtime dependencies are declared in that package's pyproject.toml.
$PythonGeneratorOptions = @(
    '-g', 'python',
    '--openapi-normalizer', 'KEEP_ONLY_FIRST_TAG_IN_OPERATION=true',
    '--global-property', 'apiDocs=false,modelDocs=false,apiTests=false,modelTests=false',
    '--additional-properties', 'packageName=grace_sdk._generated.openapi'
)
$PythonGeneratedClientRelativePath = 'sdk/python/grace-sdk/src/grace_sdk/_generated/openapi'
$PythonGeneratedSourceEntries = @('api', 'models', '__init__.py', 'api_client.py', 'api_response.py', 'configuration.py', 'exceptions.py', 'rest.py')

# The Python generator reads a copy of the projection with these rewrites; the checked-in projection is unchanged.
# Each rewrite must match at least once, so one that is no longer needed fails generation instead of lingering.
$PythonProjectionTransforms = @(
    [ordered]@{
        # 7.22.0's Python generator throws on a property whose whole schema is the 3.1 `type: 'null'`. An empty schema
        # generates an Any field that still accepts the null Grace sends.
        name = 'null-only-property-to-empty-schema'
        pattern = "(?m)^(?<indent> +)(?<name>[A-Za-z0-9_]+):\n\k<indent>  type: 'null'\n"
        replacement = '${indent}${name}: {}' + "`n"
    },
    [ordered]@{
        # The Python generator types a uuid-format enum as UUID but checks the enum against strings, so no value can
        # pass. Without the format, the field is a string and the enum check works.
        name = 'drop-uuid-format-from-enums'
        pattern = "(?m)^(?<indent> +)format: uuid\n(?=\k<indent>enum:\n)"
        replacement = ''
    }
)

# The Rust reqwest client is copied into the private `openapi` module of grace-sdk: src/lib.rs becomes mod.rs and
# `crate::` paths are rewritten to `crate::openapi::`. The null type mapping turns 3.1 `type: 'null'` properties into
# `()`, which serde reads and writes as JSON null, instead of a nonexistent Null model. The crate's Cargo.toml and
# Cargo.lock stay handwritten; the generator's manifest, README, CI files and scripts are not copied.
$RustGeneratorOptions = @(
    '-g', 'rust',
    '--openapi-normalizer', 'KEEP_ONLY_FIRST_TAG_IN_OPERATION=true',
    '--global-property', 'apiDocs=false,modelDocs=false,apiTests=false,modelTests=false',
    '--additional-properties', 'packageName=grace_sdk_openapi,library=reqwest,supportAsync=true',
    '--type-mappings', 'null=()',
    '--language-specific-primitives', '()'
)
$RustGeneratedClientRelativePath = 'sdk/rust/grace-sdk/src/openapi'
$RustGeneratedModuleName = 'openapi'
$RustGeneratedSourceEntries = @('src/apis', 'src/models', 'src/lib.rs')

# The generated Rust oneOf decoder is serde-untagged and takes the first variant that fits. ReferenceApiDto also
# accepts the absence sentinel's zero IDs and empty hashes, so for Rust the strict ReferenceDefaultSentinel is listed
# first. oneOf order carries no meaning in the contract; this only makes an empty latest slot decode as the sentinel
# variant instead of a Reference.
$RustProjectionTransforms = @(
    [pscustomobject]@{
        name = 'TypedReferenceApiDto.oneOf: ReferenceDefaultSentinel before ReferenceApiDto'
        find = "    TypedReferenceApiDto:`n      description: A complete real Reference or the canonical absence sentinel for one type-specific latest slot.`n      oneOf:`n        - `$ref: '#/components/schemas/ReferenceApiDto'`n        - `$ref: '#/components/schemas/ReferenceDefaultSentinel'`n"
        replace = "    TypedReferenceApiDto:`n      description: A complete real Reference or the canonical absence sentinel for one type-specific latest slot.`n      oneOf:`n        - `$ref: '#/components/schemas/ReferenceDefaultSentinel'`n        - `$ref: '#/components/schemas/ReferenceApiDto'`n"
    }
)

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

# Validate caches this exact file before the harness verifies it.
function Get-OpenApiGeneratorJarPath {
    $cacheBase = [Environment]::GetFolderPath('LocalApplicationData')
    if ([string]::IsNullOrWhiteSpace($cacheBase)) {
        $cacheBase = [IO.Path]::GetTempPath()
    }

    $cacheDirectory = Join-Path $cacheBase "Grace/sdk-tools/openapi-generator-cli/$OpenApiGeneratorVersion"
    return Join-Path $cacheDirectory "openapi-generator-cli-$OpenApiGeneratorVersion.jar"
}

# Verify both cached and downloaded bytes before handing the JAR to Java.
function Get-OpenApiGeneratorJar {
    $jarPath = Get-OpenApiGeneratorJarPath
    $cacheDirectory = Split-Path -Parent $jarPath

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

# Generates the Python client outside the checkout from a transformed copy of the projection and returns the required
# source files, keyed by their path relative to the generated client directory.
function Invoke-PythonClientGeneration {
    param(
        [string] $ProjectionPath,
        [string] $StagingDirectory
    )

    $projectionText = ([IO.File]::ReadAllText($ProjectionPath)) -replace "`r`n", "`n"
    foreach ($transform in $PythonProjectionTransforms) {
        $matchCount = [regex]::Matches($projectionText, $transform.pattern).Count
        if ($matchCount -eq 0) {
            throw "Python projection transform $($transform.name) matched nothing; remove it or update it."
        }

        $projectionText = [regex]::Replace($projectionText, $transform.pattern, $transform.replacement)
    }

    $pythonProjection = Join-Path $StagingDirectory 'python-projection.yaml'
    Write-Utf8NoBomLfFile $pythonProjection $projectionText

    $java = Get-JavaCommand
    $jar = Get-OpenApiGeneratorJar
    $rawOutput = Join-Path $StagingDirectory 'python'
    $generatorArguments = @('-jar', $jar, 'generate', '-i', $pythonProjection, '-o', $rawOutput) + $PythonGeneratorOptions

    Write-Host "Generating Python client with OpenAPI Generator $OpenApiGeneratorVersion."
    $output = & $java @generatorArguments 2>&1
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        $output | ForEach-Object { Write-Host $_ }
        throw "OpenAPI Generator failed for python with exit code $exitCode."
    }

    $output | Where-Object { $_ -match '\b(WARN|ERROR)\b' } | ForEach-Object { Write-Host "  $_" }

    $packageOutput = Join-Path $rawOutput 'grace_sdk/_generated/openapi'
    $files = [System.Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $PythonGeneratedSourceEntries) {
        $entryPath = Join-Path $packageOutput $entry
        if (-not (Test-Path -LiteralPath $entryPath)) {
            throw "OpenAPI Generator did not produce $entry for python."
        }

        $entryFiles = if (Test-Path -LiteralPath $entryPath -PathType Leaf) {
            @(Get-Item -LiteralPath $entryPath)
        }
        else {
            @(Get-ChildItem -LiteralPath $entryPath -Recurse -File)
        }

        foreach ($file in $entryFiles) {
            $relative = [IO.Path]::GetRelativePath($packageOutput, $file.FullName).Replace('\', '/')
            if ($file.Extension -ne '.py') {
                throw "OpenAPI Generator produced a non-Python file in the required source: $relative"
            }

            $text = ([IO.File]::ReadAllText($file.FullName)) -replace "`r`n", "`n" -replace '(?m)[ \t]+$', ''
            $files[$relative] = $text.TrimEnd("`n") + "`n"
        }
    }

    return , $files
}

# Generates the Rust reqwest client outside the checkout from a Rust-only transformed copy of the projection and
# returns the module's source files, keyed by their path relative to the generated module directory.
function Invoke-RustClientGeneration {
    param(
        [string] $ProjectionPath,
        [string] $StagingDirectory
    )

    $projectionText = ([IO.File]::ReadAllText($ProjectionPath)) -replace "`r`n", "`n"
    foreach ($transform in $RustProjectionTransforms) {
        $matchCount = ([regex]::Matches($projectionText, [regex]::Escape($transform.find))).Count
        if ($matchCount -ne 1) {
            throw "Rust projection transform '$($transform.name)' expected 1 match, found $matchCount. Update the transform with the OpenAPI change."
        }

        $projectionText = $projectionText.Replace($transform.find, $transform.replace)
    }

    $rustProjectionPath = Join-Path $StagingDirectory 'rust-projection.yaml'
    Write-Utf8NoBomLfFile $rustProjectionPath $projectionText

    $java = Get-JavaCommand
    $jar = Get-OpenApiGeneratorJar
    $rawOutput = Join-Path $StagingDirectory 'rust'
    $generatorArguments = @('-jar', $jar, 'generate', '-i', $rustProjectionPath, '-o', $rawOutput) + $RustGeneratorOptions

    Write-Host "Generating Rust client with OpenAPI Generator $OpenApiGeneratorVersion."
    $output = & $java @generatorArguments 2>&1
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        $output | ForEach-Object { Write-Host $_ }
        throw "OpenAPI Generator failed for rust with exit code $exitCode."
    }

    $output | Where-Object { $_ -match '\bERROR\b' } | ForEach-Object { Write-Host "  $_" }

    $files = [System.Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $RustGeneratedSourceEntries) {
        $entryPath = Join-Path $rawOutput $entry
        if (-not (Test-Path -LiteralPath $entryPath)) {
            throw "OpenAPI Generator did not produce $entry for rust."
        }

        $entryFiles = if (Test-Path -LiteralPath $entryPath -PathType Leaf) {
            @(Get-Item -LiteralPath $entryPath)
        }
        else {
            @(Get-ChildItem -LiteralPath $entryPath -Recurse -File)
        }

        foreach ($file in $entryFiles) {
            $relative = [IO.Path]::GetRelativePath((Join-Path $rawOutput 'src'), $file.FullName).Replace('\', '/')
            if ($file.Extension -ne '.rs') {
                throw "OpenAPI Generator produced a non-Rust file in the required source: src/$relative"
            }

            if ($relative -ceq 'lib.rs') {
                $relative = 'mod.rs'
            }

            $text = ([IO.File]::ReadAllText($file.FullName)) -replace "`r`n", "`n" -replace '(?m)[ \t]+$', ''
            $text = $text -creplace '\bcrate::', "crate::$($RustGeneratedModuleName)::"
            if ($relative -ceq 'apis/mod.rs') {
                # Generator 7.22.0 compares response media types case-sensitively. Fold only the type and subtype,
                # keeping the original header for diagnostics and the response body untouched.
                $original = @'
        if content_type.starts_with("application") && content_type.contains("json") {
            return Self::Json;
        } else if content_type.starts_with("text/plain") {
'@
                $replacement = @'
        let media_type = content_type.split(';').next().unwrap_or_default().trim().to_ascii_lowercase();
        if media_type == "application/json" || (media_type.starts_with("application/") && media_type.ends_with("+json")) {
            return Self::Json;
        } else if media_type == "text/plain" {
'@
                $original = $original.Replace("`r`n", "`n")
                if ($text.IndexOf($original, [StringComparison]::Ordinal) -lt 0 -or
                    $text.IndexOf($original, [StringComparison]::Ordinal) -ne $text.LastIndexOf($original, [StringComparison]::Ordinal)) {
                    throw 'Expected exactly one Rust response media type classifier in apis/mod.rs.'
                }
                $text = $text.Replace($original, $replacement.Replace("`r`n", "`n"))
            }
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
        # Installed dependencies, caches and build output (such as __pycache__) are not generated source.
        $directories = @($relative.Split('/') | Select-Object -SkipLast 1)
        if (@($directories | Where-Object { $SdkScanExcludedDirectoryNames -contains $_ -or $_ -like '*.egg-info' }).Count -gt 0) {
            continue
        }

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

# Renames land at exactly the destination path or throw; they never move into an existing directory.
function Move-ExactFile {
    param([string] $Source, [string] $Destination)
    [IO.File]::Move($Source, $Destination)
}

function Move-ExactDirectory {
    param([string] $Source, [string] $Destination)
    [IO.Directory]::Move($Source, $Destination)
}

function Remove-ExactFile {
    param([string] $Path)
    [IO.File]::Delete($Path)
}

function Remove-ExactDirectory {
    param([string] $Path)
    [IO.Directory]::Delete($Path, $true)
}

function Get-PathKind {
    param([string] $Path)

    if ([IO.Directory]::Exists($Path)) {
        return 'directory'
    }

    if ([IO.File]::Exists($Path)) {
        return 'file'
    }

    return 'absent'
}

# Stages every client and metadata file next to its target, verifies them, then swaps them in by exact rename. Each
# client is one { directory; files } entry in $Clients, and all clients and files share one rollback scope: every
# target is checked before anything is written, and no backup is deleted until every swap has succeeded. If any step
# fails, each path is restored independently; any path that cannot be restored is reported with the backup that was
# kept, and the run fails.
function Publish-GeneratedOutputs {
    param(
        [object[]] $GeneratedFiles,
        [object[]] $Clients
    )

    $token = [guid]::NewGuid().ToString('N')
    $clients = @($Clients | ForEach-Object {
            [pscustomobject]@{
                target = $_.directory
                files = $_.files
                incoming = "$($_.directory).incoming-$token"
                previous = "$($_.directory).previous-$token"
                rejected = "$($_.directory).rejected-$token"
                hadPrevious = $false
                movedAside = $false
                swapped = $false
            }
        })
    $files = @($GeneratedFiles | ForEach-Object {
            [pscustomobject]@{
                target = $_.path
                text = $_.text -replace "`r`n", "`n"
                incoming = "$($_.path).incoming-$token"
                previous = "$($_.path).previous-$token"
                hadPrevious = $false
                movedAside = $false
                swapped = $false
            }
        })

    foreach ($client in $clients) {
        $clientKind = Get-PathKind $client.target
        if ($clientKind -eq 'file') {
            throw "Generated client path $($client.target) is a file; expected a directory or nothing."
        }

        $client.hadPrevious = $clientKind -eq 'directory'
    }

    foreach ($file in $files) {
        $kind = Get-PathKind $file.target
        if ($kind -eq 'directory') {
            throw "Generated file path $($file.target) is a directory; expected a file or nothing."
        }

        $file.hadPrevious = $kind -eq 'file'
    }

    $failures = New-Object System.Collections.Generic.List[string]
    $publishError = $null

    try {
        foreach ($client in $clients) {
            foreach ($relative in $client.files.Keys) {
                Write-Utf8NoBomLfFile (Join-Path $client.incoming $relative) $client.files[$relative]
            }

            Assert-StagedClient $client.incoming $client.files
        }

        foreach ($file in $files) {
            Write-Utf8NoBomLfFile $file.incoming $file.text
            if ([IO.File]::ReadAllText($file.incoming) -cne $file.text) {
                throw "Staged file $($file.incoming) does not match the generated content."
            }
        }

        foreach ($client in $clients) {
            if ($client.hadPrevious) {
                Move-ExactDirectory $client.target $client.previous
                $client.movedAside = $true
            }

            Move-ExactDirectory $client.incoming $client.target
            $client.swapped = $true
            Assert-StagedClient $client.target $client.files
        }

        foreach ($file in $files) {
            if ($file.hadPrevious) {
                Move-ExactFile $file.target $file.previous
                $file.movedAside = $true
            }

            Move-ExactFile $file.incoming $file.target
            $file.swapped = $true
            if ((Get-PathKind $file.target) -ne 'file' -or [IO.File]::ReadAllText($file.target) -cne $file.text) {
                throw "Published file $($file.target) is not the generated file."
            }
        }
    }
    catch {
        $publishError = $_
        $failures.Add("Publication failed: $($_.Exception.Message)")

        for ($index = $files.Count - 1; $index -ge 0; $index--) {
            $file = $files[$index]
            try {
                if ($file.swapped) {
                    Remove-ExactFile $file.target
                }

                if ($file.movedAside) {
                    Move-ExactFile $file.previous $file.target
                }
            }
            catch {
                $backup = if ($file.movedAside -and (Test-Path -LiteralPath $file.previous)) { "; previous copy kept at $($file.previous)" } else { '' }
                $failures.Add("Not restored: $($file.target) ($($_.Exception.Message))$backup")
            }
        }

        for ($index = $clients.Count - 1; $index -ge 0; $index--) {
            $client = $clients[$index]
            try {
                if ($client.swapped) {
                    Move-ExactDirectory $client.target $client.rejected
                }

                if ($client.movedAside) {
                    Move-ExactDirectory $client.previous $client.target
                }
            }
            catch {
                $backup = if ($client.movedAside -and (Test-Path -LiteralPath $client.previous)) { "; previous copy kept at $($client.previous)" } else { '' }
                $failures.Add("Not restored: $($client.target) ($($_.Exception.Message))$backup")
            }
        }
    }

    # Remove what this run created, path by path. A backup is deleted only after a successful publication.
    $cleanup = New-Object System.Collections.Generic.List[object]
    foreach ($client in $clients) {
        $cleanup.Add(@($client.incoming, 'directory'))
        $cleanup.Add(@($client.rejected, 'directory'))
    }

    foreach ($file in $files) {
        $cleanup.Add(@($file.incoming, 'file'))
    }

    if ($null -eq $publishError) {
        foreach ($client in $clients) {
            $cleanup.Add(@($client.previous, 'directory'))
        }

        foreach ($file in $files) {
            $cleanup.Add(@($file.previous, 'file'))
        }
    }

    foreach ($entry in $cleanup) {
        $path = $entry[0]
        try {
            switch (Get-PathKind $path) {
                'directory' { Remove-ExactDirectory $path }
                'file' { Remove-ExactFile $path }
            }
        }
        catch {
            $failures.Add("Not removed: $path ($($_.Exception.Message))")
        }
    }

    if ($failures.Count -gt 0) {
        $failures | ForEach-Object { Write-Host "[FAIL] $_" }
        throw "Generated SDK output publication did not finish cleanly. $($failures.Count) problem(s) listed above."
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

# Validate and the helper tests dot-source the pins and functions without running generation.
if ($MyInvocation.InvocationName -eq '.') {
    return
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
        },
        [ordered]@{
            path = $PythonGeneratedClientRelativePath
            kind = 'python-generated-client'
            generator = 'openapi-generator-cli'
            generatorVersion = $OpenApiGeneratorVersion
            generatorJarSha256 = $OpenApiGeneratorJarSha256
            generatorOptions = $PythonGeneratorOptions
            projectionTransforms = @($PythonProjectionTransforms | ForEach-Object { $_.name })
            sourceEntries = $PythonGeneratedSourceEntries
        },
        [ordered]@{
            path = $RustGeneratedClientRelativePath
            kind = 'rust-generated-client'
            generator = 'openapi-generator-cli'
            generatorVersion = $OpenApiGeneratorVersion
            generatorJarSha256 = $OpenApiGeneratorJarSha256
            generatorOptions = $RustGeneratorOptions
            sourceEntries = $RustGeneratedSourceEntries
            projectionTransforms = @($RustProjectionTransforms | ForEach-Object { $_.name })
        }
    )
}

$reportJson = $report | ConvertTo-Json -Depth 10
$generatedFiles[0].text = "$reportJson`n"
Write-ToolVersionDiagnostics $toolVersions

$typeScriptClientDirectory = Join-Path $repoRoot $TypeScriptGeneratedClientRelativePath
$pythonClientDirectory = Join-Path $repoRoot $PythonGeneratedClientRelativePath
$rustClientDirectory = Join-Path $repoRoot $RustGeneratedClientRelativePath
$stagingDirectory = New-StagingDirectory $repoRoot
try {
    # Generation finishes outside the checkout before anything is written, so a failure leaves the last good client.
    $typeScriptClientFiles = Invoke-TypeScriptClientGeneration $projectionPath $stagingDirectory
    $pythonClientFiles = Invoke-PythonClientGeneration $projectionPath $stagingDirectory
    $rustClientFiles = Invoke-RustClientGeneration $projectionPath $stagingDirectory
}
finally {
    Remove-Item -LiteralPath $stagingDirectory -Recurse -Force -ErrorAction SilentlyContinue
}

# Every generated client, published together with the metadata files as one rollback scope. Add a language here.
$generatedClients = @(
    [pscustomobject]@{ directory = $typeScriptClientDirectory; files = $typeScriptClientFiles },
    [pscustomobject]@{ directory = $pythonClientDirectory; files = $pythonClientFiles },
    [pscustomobject]@{ directory = $rustClientDirectory; files = $rustClientFiles }
)

if ($Mode -eq 'Generate') {
    # Refuse before writing anything, so a Markdown hit leaves the last good client and metadata in place.
    $markdownFiles = @(Get-SdkMarkdownFiles $repoRoot)
    if ($markdownFiles.Count -gt 0) {
        $markdownFiles | ForEach-Object { Write-Host "[FAIL] Markdown is not allowed under sdk/: $_." }
        throw 'Markdown files exist under sdk/. Remove them; generated SDK trees must not contain Markdown.'
    }

    Publish-GeneratedOutputs $generatedFiles $generatedClients

    foreach ($file in $generatedFiles) {
        Write-Host "Generated $([IO.Path]::GetRelativePath($repoRoot, $file.path))."
    }

    Write-Host "Generated $TypeScriptGeneratedClientRelativePath ($($typeScriptClientFiles.Count) files)."
    Write-Host "Generated $PythonGeneratedClientRelativePath ($($pythonClientFiles.Count) files)."
    Write-Host "Generated $RustGeneratedClientRelativePath ($($rustClientFiles.Count) files)."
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

    $trackedPythonClientFiles = Get-TrackedGeneratedClientFiles $pythonClientDirectory
    foreach ($relative in $pythonClientFiles.Keys) {
        $displayPath = "$PythonGeneratedClientRelativePath/$relative"
        if (-not $trackedPythonClientFiles.ContainsKey($relative)) {
            $mismatches.Add("Missing $displayPath.")
            continue
        }

        $actual = ([IO.File]::ReadAllText($trackedPythonClientFiles[$relative])) -replace "`r`n", "`n"
        if ($actual -cne $pythonClientFiles[$relative]) {
            $mismatches.Add("Stale $displayPath.")
        }
    }

    foreach ($relative in @($trackedPythonClientFiles.Keys | Sort-Object -CaseSensitive)) {
        if (-not $pythonClientFiles.ContainsKey($relative)) {
            $mismatches.Add("Unexpected $PythonGeneratedClientRelativePath/$relative.")
        }
    }

    $trackedRustClientFiles = Get-TrackedGeneratedClientFiles $rustClientDirectory
    foreach ($relative in $rustClientFiles.Keys) {
        $displayPath = "$RustGeneratedClientRelativePath/$relative"
        if (-not $trackedRustClientFiles.ContainsKey($relative)) {
            $mismatches.Add("Missing $displayPath.")
            continue
        }

        $actual = ([IO.File]::ReadAllText($trackedRustClientFiles[$relative])) -replace "`r`n", "`n"
        if ($actual -cne $rustClientFiles[$relative]) {
            $mismatches.Add("Stale $displayPath.")
        }
    }

    foreach ($relative in @($trackedRustClientFiles.Keys | Sort-Object -CaseSensitive)) {
        if (-not $rustClientFiles.ContainsKey($relative)) {
            $mismatches.Add("Unexpected $RustGeneratedClientRelativePath/$relative.")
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

        if ($actualNormalized -cne $expected) {
            $mismatches.Add("Stale $([IO.Path]::GetRelativePath($repoRoot, $file.path)).")
        }
    }

    if ($mismatches.Count -gt 0) {
        $mismatches | ForEach-Object { Write-Host "[FAIL] $_" }
        throw "SDK generated client harness freshness check failed. Run 'pwsh ./sdk/scripts/generate-sdk-clients.ps1 -Mode Generate'."
    }

    Write-Host 'SDK generated client harness freshness check passed.'
}
