[CmdletBinding()]
param(
    [ValidateSet('All', 'Freshness', 'CanonicalVersion', 'Projections', 'Quality', 'GeneratedSdkMetadata', 'SdkPackage', 'ProtocolVectors')]
    [string] $Check = 'All',

    [switch] $AllowPending
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Failures = [System.Collections.Generic.List[string]]::new()
$script:Pending = [System.Collections.Generic.List[string]]::new()

function Add-Failure {
    param([string] $Message)
    $script:Failures.Add($Message)
    Write-Host "[FAIL] $Message"
}

function Add-Pending {
    param([string] $Message)
    $script:Pending.Add($Message)

    if ($AllowPending) {
        Write-Host "[PENDING] $Message"
    }
    else {
        Add-Failure $Message
    }
}

function Add-Pass {
    param([string] $Message)
    Write-Host "[PASS] $Message"
}

function Get-RepoRoot {
    $root = git rev-parse --show-toplevel
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($root)) {
        throw 'Unable to resolve repository root with git rev-parse.'
    }

    return $root.Trim()
}

function Get-OpenApiRoot {
    param([string] $RepoRoot)
    return Join-Path $RepoRoot 'src/OpenAPI'
}

function Get-FileSha256 {
    param([string] $Path)
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Get-StringSha256 {
    param([string] $Text)

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
        return [System.Convert]::ToHexString($sha.ComputeHash($bytes)).ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Get-OpenApiManifest {
    param([string] $OpenApiRoot)

    $manifestPath = Join-Path $OpenApiRoot 'OpenAPI.ProofManifest.json'

    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        Add-Failure "Missing OpenAPI proof manifest: $manifestPath"
        return $null
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest.schemaVersion -notin @(1, 2)) {
        Add-Failure "Unsupported OpenAPI proof manifest schemaVersion '$($manifest.schemaVersion)'."
    }

    return $manifest
}

function Get-GeneratedArtifactPaths {
    param([object] $Manifest)

    $artifactPaths = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    if ($null -eq $Manifest) {
        return $artifactPaths
    }

    $generatedArtifactsProperty = $Manifest.PSObject.Properties['generatedArtifacts']
    if ($null -eq $generatedArtifactsProperty -or $null -eq $generatedArtifactsProperty.Value) {
        return $artifactPaths
    }

    foreach ($artifact in $Manifest.generatedArtifacts) {
        [void] $artifactPaths.Add([string] $artifact.path)
    }

    return $artifactPaths
}

function Get-CanonicalSourceDigest {
    param([object[]] $CanonicalSourceFiles)

    $digestInput = ($CanonicalSourceFiles |
        Sort-Object path |
        ForEach-Object { "$($_.path):$($_.sha256)" }) -join "`n"

    return Get-StringSha256 $digestInput
}

function Get-OpenApiVersion {
    param([string] $Path)

    $firstLine = Get-Content -LiteralPath $Path -TotalCount 1
    $match = [regex]::Match($firstLine, '^openapi:\s*(?<version>\S+)\s*$')
    if (-not $match.Success) {
        return $null
    }

    return $match.Groups['version'].Value
}

function Test-OpenApiFreshness {
    param([string] $RepoRoot)

    Write-Host '== OpenAPI freshness =='
    $openApiRoot = Get-OpenApiRoot $RepoRoot
    $manifest = Get-OpenApiManifest $openApiRoot
    if ($null -eq $manifest) {
        return
    }

    $expectedFiles = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $manifest.canonicalSourceFiles) {
        [void] $expectedFiles.Add([string] $entry.path)
        $sourcePath = Join-Path $openApiRoot ([string] $entry.path)

        if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
            Add-Failure "Manifest source file is missing: $($entry.path)"
            continue
        }

        $actualHash = Get-FileSha256 $sourcePath
        if ($actualHash -ne ([string] $entry.sha256).ToLowerInvariant()) {
            Add-Failure "OpenAPI source hash is stale for $($entry.path). Expected $($entry.sha256), actual $actualHash."
        }
    }

    $generatedArtifactPaths = Get-GeneratedArtifactPaths $manifest
    $actualFiles = Get-ChildItem -LiteralPath $openApiRoot -Filter '*.OpenAPI.yaml' -File |
        Where-Object { -not $generatedArtifactPaths.Contains($_.Name) } |
        Sort-Object Name |
        ForEach-Object { $_.Name }

    foreach ($actualFile in $actualFiles) {
        if (-not $expectedFiles.Contains($actualFile)) {
            Add-Failure "OpenAPI source file is not represented in the proof manifest: $actualFile"
        }
    }

    if ($manifest.generatedArtifacts.Count -eq 0) {
        Write-Host '[INFO] No generated OpenAPI/client artifacts are declared; this scaffold accepts no generated-client freshness.'
    }
    else {
        $canonicalSourceDigest = Get-CanonicalSourceDigest @($manifest.canonicalSourceFiles)
        foreach ($artifact in $manifest.generatedArtifacts) {
            $artifactPath = Join-Path $openApiRoot ([string] $artifact.path)
            if (-not (Test-Path -LiteralPath $artifactPath -PathType Leaf)) {
                Add-Failure "Generated OpenAPI artifact is missing: $($artifact.path)"
                continue
            }

            $actualHash = Get-FileSha256 $artifactPath
            if ($actualHash -ne ([string] $artifact.sha256).ToLowerInvariant()) {
                Add-Failure "Generated OpenAPI artifact hash is stale for $($artifact.path). Expected $($artifact.sha256), actual $actualHash."
            }

            if ($null -eq $artifact.sourceDigest -or [string]::IsNullOrWhiteSpace([string] $artifact.sourceDigest)) {
                Add-Failure "Generated OpenAPI artifact is missing sourceDigest provenance: $($artifact.path)"
            }
            elseif (([string] $artifact.sourceDigest).ToLowerInvariant() -ne $canonicalSourceDigest) {
                Add-Failure "Generated OpenAPI artifact sourceDigest is stale for $($artifact.path). Expected $($artifact.sourceDigest), actual $canonicalSourceDigest."
            }

            if ($null -eq $artifact.generator -or [string]::IsNullOrWhiteSpace([string] $artifact.generator)) {
                Add-Failure "Generated OpenAPI artifact is missing generator provenance: $($artifact.path)"
            }

            if ($null -eq $artifact.generatorVersion -or [string]::IsNullOrWhiteSpace([string] $artifact.generatorVersion)) {
                Add-Failure "Generated OpenAPI artifact is missing generatorVersion provenance: $($artifact.path)"
            }

            if ($null -eq $artifact.command -or [string]::IsNullOrWhiteSpace([string] $artifact.command)) {
                Add-Failure "Generated OpenAPI artifact is missing regeneration command provenance: $($artifact.path)"
            }
        }
    }

    Add-Pass "OpenAPI proof manifest covers $($expectedFiles.Count) canonical source files."
}

function Test-OpenApiCanonicalVersion {
    param([string] $RepoRoot)

    Write-Host '== OpenAPI canonical version =='
    $openApiRoot = Get-OpenApiRoot $RepoRoot
    $manifest = Get-OpenApiManifest $openApiRoot
    if ($null -eq $manifest) {
        return
    }

    $canonicalOpenApiVersionProperty = $manifest.PSObject.Properties['canonicalOpenApiVersion']
    if ($null -eq $canonicalOpenApiVersionProperty) {
        Add-Failure 'OpenAPI manifest is missing canonicalOpenApiVersion.'
    }
    elseif ($canonicalOpenApiVersionProperty.Value -ne '3.2.0') {
        Add-Failure "OpenAPI manifest canonicalOpenApiVersion is '$($canonicalOpenApiVersionProperty.Value)' instead of '3.2.0'."
    }

    foreach ($entry in $manifest.canonicalSourceFiles) {
        $sourcePath = Join-Path $openApiRoot ([string] $entry.path)
        if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
            continue
        }

        $version = Get-OpenApiVersion $sourcePath
        if ($null -ne $version -and $version -ne '3.2.0') {
            Add-Failure "Canonical OpenAPI entrypoint $($entry.path) declares '$version' instead of '3.2.0'."
        }
    }

    Add-Pass 'Canonical OpenAPI source declares OpenAPI 3.2.0.'
}

function Test-OpenApiProjections {
    param([string] $RepoRoot)

    Write-Host '== OpenAPI projections =='
    $openApiRoot = Get-OpenApiRoot $RepoRoot
    $manifest = Get-OpenApiManifest $openApiRoot
    if ($null -eq $manifest) {
        return
    }

    $bundlePath = Join-Path $openApiRoot 'Grace.OpenAPI.yaml'
    $projectionPath = Join-Path $openApiRoot 'Grace.OpenAPI.3.1.2.yaml'
    $lossReportPath = Join-Path $openApiRoot 'Grace.OpenAPI.3.1.2.loss-report.json'
    $generatedArtifactPaths = Get-GeneratedArtifactPaths $manifest
    $requiredDerivedArtifacts = @(
        'Grace.OpenAPI.yaml',
        'Grace.OpenAPI.3.1.2.yaml',
        'Grace.OpenAPI.3.1.2.loss-report.json'
    )

    foreach ($requiredPath in @($bundlePath, $projectionPath, $lossReportPath)) {
        if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
            Add-Failure "Missing required OpenAPI derived artifact: $requiredPath"
            return
        }
    }

    foreach ($requiredArtifact in $requiredDerivedArtifacts) {
        if (-not $generatedArtifactPaths.Contains($requiredArtifact)) {
            Add-Failure "Required OpenAPI derived artifact is not represented in generatedArtifacts: $requiredArtifact"
        }
    }

    $bundleVersion = Get-OpenApiVersion $bundlePath
    if ($bundleVersion -ne '3.2.0') {
        Add-Failure "Canonical OpenAPI bundle declares '$bundleVersion' instead of '3.2.0'."
    }

    $projectionVersion = Get-OpenApiVersion $projectionPath
    if ($projectionVersion -ne '3.1.2') {
        Add-Failure "Generator compatibility projection declares '$projectionVersion' instead of '3.1.2'."
    }

    $bundleText = Get-Content -LiteralPath $bundlePath -Raw
    $projectionText = Get-Content -LiteralPath $projectionPath -Raw
    $reconstitutedCanonical = $projectionText -replace '\Aopenapi:\s*3\.1\.2', 'openapi: 3.2.0'
    if ($reconstitutedCanonical -ne $bundleText) {
        Add-Failure 'Generator projection drifted beyond the recorded OpenAPI version downgrade.'
    }

    $lossReport = Get-Content -LiteralPath $lossReportPath -Raw | ConvertFrom-Json
    $downgrade = @($lossReport.transformations | Where-Object { $_.kind -eq 'openapi-version-downgrade' })
    if ($downgrade.Count -ne 1) {
        Add-Failure 'Projection loss report must record exactly one openapi-version-downgrade transformation.'
    }

    if ($lossReport.projectionArtifact -ne 'Grace.OpenAPI.3.1.2.yaml') {
        Add-Failure "Projection loss report points at '$($lossReport.projectionArtifact)' instead of 'Grace.OpenAPI.3.1.2.yaml'."
    }

    if ($lossReport.lostSemantics.Count -lt 1) {
        Add-Failure 'Projection loss report must describe lost semantics.'
    }

    Add-Pass 'OpenAPI derived bundle, generator projection, and loss report are present and loss-aware.'
}

function Get-OpenApiOperations {
    param([string] $OpenApiRoot)

    $operations = [System.Collections.Generic.List[object]]::new()
    $methods = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($method in @('get', 'put', 'post', 'delete', 'patch', 'head', 'options', 'trace')) {
        [void] $methods.Add($method)
    }

    $pathFiles = Get-ChildItem -LiteralPath $OpenApiRoot -Filter '*.Paths.OpenAPI.yaml' -File | Sort-Object Name
    $mainPath = Join-Path $OpenApiRoot 'Main.OpenAPI.yaml'
    $files = @($pathFiles) + @(Get-Item -LiteralPath $mainPath)

    foreach ($file in $files) {
        $lines = Get-Content -LiteralPath $file.FullName
        $currentPath = $null
        $currentPathIndent = -1
        for ($index = 0; $index -lt $lines.Count; $index++) {
            $line = $lines[$index]
            $pathMatch = [regex]::Match($line, "^(?<indent>\s*)'?(?<path>/[^']*)'?:\s*$")
            if ($pathMatch.Success) {
                $currentPath = $pathMatch.Groups['path'].Value
                $currentPathIndent = $pathMatch.Groups['indent'].Value.Length
                continue
            }

            $methodMatch = [regex]::Match($line, '^(?<indent>\s+)(?<method>get|put|post|delete|patch|head|options|trace):\s*$')
            if (-not $methodMatch.Success -or $null -eq $currentPath) {
                continue
            }

            $methodIndent = $methodMatch.Groups['indent'].Value.Length
            if ($methodIndent -le $currentPathIndent) {
                continue
            }

            $method = $methodMatch.Groups['method'].Value
            if (-not $methods.Contains($method)) {
                continue
            }

            $operationLines = [System.Collections.Generic.List[string]]::new()
            for ($cursor = $index + 1; $cursor -lt $lines.Count; $cursor++) {
                $nextLine = $lines[$cursor]
                $nextPathMatch = [regex]::Match($nextLine, "^(?<indent>\s*)'?(?<path>/[^']*)'?:\s*$")
                if ($nextPathMatch.Success -and $nextPathMatch.Groups['indent'].Value.Length -le $currentPathIndent) {
                    break
                }

                $nextMethodMatch = [regex]::Match($nextLine, '^(?<indent>\s+)(get|put|post|delete|patch|head|options|trace):\s*$')
                if ($nextMethodMatch.Success -and $nextMethodMatch.Groups['indent'].Value.Length -eq $methodIndent) {
                    break
                }

                $operationLines.Add($nextLine)
            }

            $operationText = $operationLines -join [Environment]::NewLine
            $operationIdMatch = [regex]::Match($operationText, '(?m)^\s+operationId:\s*(?<id>[A-Za-z][A-Za-z0-9_]*)\s*$')
            $responsesMatch = [regex]::Match($operationText, '(?m)^\s+responses:\s*$')

            $operations.Add([pscustomobject]@{
                File = $file.Name
                Path = $currentPath
                Method = $method
                LineNumber = $index + 1
                OperationId = if ($operationIdMatch.Success) { $operationIdMatch.Groups['id'].Value } else { $null }
                OperationText = $operationText
                HasTag = $operationText -match "(?m)^\s+tags:\s*$" -and $operationText -match "(?m)^\s+-\s+[A-Za-z][A-Za-z0-9 ._-]*\s*$"
                HasResponses = $responsesMatch.Success
                Has400 = $operationText -match "(?m)^\s+'400':\s*$"
                Has500 = $operationText -match "(?m)^\s+'500':\s*$"
            })
        }
    }

    return $operations
}

function Get-OpenApiMethodDeclarationCount {
    param([string] $OpenApiRoot)

    $count = 0
    $pathFiles = Get-ChildItem -LiteralPath $OpenApiRoot -Filter '*.Paths.OpenAPI.yaml' -File | Sort-Object Name
    $mainPath = Join-Path $OpenApiRoot 'Main.OpenAPI.yaml'
    $files = @($pathFiles) + @(Get-Item -LiteralPath $mainPath)

    foreach ($file in $files) {
        $lines = Get-Content -LiteralPath $file.FullName
        $currentPathIndent = -1

        foreach ($line in $lines) {
            $pathMatch = [regex]::Match($line, "^(?<indent>\s*)'?(?<path>/[^']*)'?:\s*$")
            if ($pathMatch.Success) {
                $currentPathIndent = $pathMatch.Groups['indent'].Value.Length
                continue
            }

            $methodMatch = [regex]::Match($line, '^(?<indent>\s+)(get|put|post|delete|patch|head|options|trace):\s*$')
            if ($methodMatch.Success -and $methodMatch.Groups['indent'].Value.Length -gt $currentPathIndent) {
                $count++
            }
        }
    }

    return $count
}

function Assert-TextContains {
    param(
        [string] $Text,
        [string] $Needle,
        [string] $Message
    )

    if (-not $Text.Contains($Needle, [StringComparison]::Ordinal)) {
        Add-Failure $Message
    }
}

function Get-RequiredOpenApiOperation {
    param(
        [object[]] $Operations,
        [string] $File,
        [string] $OperationId
    )

    $matches = @($Operations | Where-Object { $_.File -eq $File -and $_.OperationId -eq $OperationId })
    if ($matches.Count -eq 1) {
        return $matches[0]
    }

    Add-Failure "Expected exactly one OpenAPI operation '$OperationId' in $File, found $($matches.Count)."
    return $null
}

function Assert-OperationTextMatches {
    param(
        [object] $Operation,
        [string] $Pattern,
        [string] $Message
    )

    if ($null -eq $Operation) {
        return
    }

    if ([string] $Operation.OperationText -notmatch $Pattern) {
        Add-Failure $Message
    }
}

function Get-OpenApiNamedBlock {
    param(
        [string] $Text,
        [string] $Name
    )

    $lines = [regex]::Split($Text, '\r?\n')
    $blockLinePattern = "^(?<indent>\s*)$([regex]::Escape($Name)):\s*(?:#.*)?$"
    $blockStart = -1
    $blockIndent = -1

    for ($i = 0; $i -lt $lines.Count; $i++) {
        $match = [regex]::Match($lines[$i], $blockLinePattern)
        if ($match.Success) {
            $blockStart = $i
            $blockIndent = $match.Groups['indent'].Value.Length
            break
        }
    }

    if ($blockStart -lt 0) {
        return $null
    }

    $blockEnd = $lines.Count
    for ($i = $blockStart + 1; $i -lt $lines.Count; $i++) {
        if ([string]::IsNullOrWhiteSpace($lines[$i])) {
            continue
        }

        $indent = Get-YamlIndentLength $lines[$i]
        if ($indent -le $blockIndent) {
            $blockEnd = $i
            break
        }
    }

    return [pscustomobject]@{
        Lines = @($lines[$blockStart..($blockEnd - 1)])
        Text = ($lines[$blockStart..($blockEnd - 1)] -join [Environment]::NewLine)
        Indent = $blockIndent
    }
}

function Assert-OpenApiResponseIsRawStringDictionary {
    param(
        [string] $Text,
        [string] $ResponseName,
        [string] $MessagePrefix
    )

    $responseBlock = Get-OpenApiNamedBlock $Text $ResponseName
    if ($null -eq $responseBlock) {
        Add-Failure "$MessagePrefix response component is missing."
        return
    }

    $responseText = [string] $responseBlock.Text
    foreach ($forbiddenProperty in @('ReturnValue', 'EventTime', 'CorrelationId', 'Properties')) {
        if ($responseText -match "(?m)^\s+$([regex]::Escape($forbiddenProperty)):\s*") {
            Add-Failure "$MessagePrefix response must be a raw id-to-name dictionary, not an envelope or DTO array."
            return
        }
    }

    foreach ($forbiddenReference in @('OrganizationDto', 'RepositoryDto')) {
        if ($responseText.Contains($forbiddenReference, [StringComparison]::Ordinal)) {
            Add-Failure "$MessagePrefix response must be a raw id-to-name dictionary, not an envelope or DTO array."
            return
        }
    }

    if ($responseText -notmatch "(?m)^\s+schema:\s*$" -or
        $responseText -notmatch "(?m)^\s+type:\s*object\s*$" -or
        $responseText -notmatch "(?m)^\s+additionalProperties:\s*$" -or
        $responseText -notmatch "(?m)^\s+type:\s*string\s*$") {
        Add-Failure "$MessagePrefix response must model application/json as a raw object with string additionalProperties."
    }
}

function Assert-OpenApiNamedBlockDoesNotContain {
    param(
        [string] $Text,
        [string] $BlockName,
        [string] $ForbiddenNeedle,
        [string] $Message
    )

    $block = Get-OpenApiNamedBlock $Text $BlockName
    if ($null -eq $block) {
        Add-Failure "OpenAPI block '$BlockName' is missing."
        return
    }

    if ([string] $block.Text -match "(?m)^\s+$([regex]::Escape($ForbiddenNeedle)):\s*") {
        Add-Failure $Message
    }
}

function Assert-OpenApiSchemaHasProperty {
    param(
        [string] $Text,
        [string] $SchemaName,
        [string] $PropertyName,
        [string] $Message
    )

    $propertyBlock = Get-OpenApiSchemaPropertyBlock $Text $SchemaName $PropertyName
    if ($null -eq $propertyBlock) {
        Add-Failure $Message
    }
}

function Get-YamlIndentLength {
    param([string] $Line)

    $match = [regex]::Match($Line, '^(?<indent>\s*)')
    return $match.Groups['indent'].Value.Length
}

function Get-OpenApiSchemaPropertyBlock {
    param(
        [string] $Text,
        [string] $SchemaName,
        [string] $PropertyName
    )

    $lines = [regex]::Split($Text, '\r?\n')
    $schemaLinePattern = "^(?<indent>\s*)$([regex]::Escape($SchemaName)):\s*(?:#.*)?$"
    $schemaStart = -1
    $schemaIndent = -1

    for ($i = 0; $i -lt $lines.Count; $i++) {
        $match = [regex]::Match($lines[$i], $schemaLinePattern)
        if ($match.Success) {
            $schemaStart = $i
            $schemaIndent = $match.Groups['indent'].Value.Length
            break
        }
    }

    if ($schemaStart -lt 0) {
        return $null
    }

    $schemaEnd = $lines.Count
    for ($i = $schemaStart + 1; $i -lt $lines.Count; $i++) {
        if ([string]::IsNullOrWhiteSpace($lines[$i])) {
            continue
        }

        $indent = Get-YamlIndentLength $lines[$i]
        if ($indent -le $schemaIndent) {
            $schemaEnd = $i
            break
        }
    }

    $propertiesStart = -1
    $propertiesIndent = $schemaIndent + 2
    $propertiesLinePattern = "^\s{$propertiesIndent}properties:\s*(?:#.*)?$"
    for ($i = $schemaStart + 1; $i -lt $schemaEnd; $i++) {
        if ([regex]::IsMatch($lines[$i], $propertiesLinePattern)) {
            $propertiesStart = $i
            break
        }
    }

    if ($propertiesStart -lt 0) {
        return $null
    }

    $propertiesEnd = $schemaEnd
    for ($i = $propertiesStart + 1; $i -lt $schemaEnd; $i++) {
        if ([string]::IsNullOrWhiteSpace($lines[$i])) {
            continue
        }

        $indent = Get-YamlIndentLength $lines[$i]
        if ($indent -le $propertiesIndent) {
            $propertiesEnd = $i
            break
        }
    }

    $propertyStart = -1
    $propertyIndent = $propertiesIndent + 2
    $propertyLinePattern = "^\s{$propertyIndent}$([regex]::Escape($PropertyName)):\s*(?:#.*)?$"
    for ($i = $propertiesStart + 1; $i -lt $propertiesEnd; $i++) {
        if ([regex]::IsMatch($lines[$i], $propertyLinePattern)) {
            $propertyStart = $i
            break
        }
    }

    if ($propertyStart -lt 0) {
        return $null
    }

    $propertyEnd = $propertiesEnd
    for ($i = $propertyStart + 1; $i -lt $propertiesEnd; $i++) {
        if ([string]::IsNullOrWhiteSpace($lines[$i])) {
            continue
        }

        $indent = Get-YamlIndentLength $lines[$i]
        if ($indent -le $propertyIndent) {
            $propertyEnd = $i
            break
        }
    }

    return [pscustomobject]@{
        Lines = @($lines[$propertyStart..($propertyEnd - 1)])
        PropertyIndent = $propertyIndent
    }
}

function Assert-OpenApiSchemaPropertyIsString {
    param(
        [string] $Text,
        [string] $SchemaName,
        [string] $PropertyName,
        [string] $Message
    )

    $propertyBlock = Get-OpenApiSchemaPropertyBlock $Text $SchemaName $PropertyName
    if ($null -eq $propertyBlock) {
        Add-Failure $Message
        return
    }

    $directChildIndent = $propertyBlock.PropertyIndent + 2
    $directTypeValues = [System.Collections.Generic.List[string]]::new()
    $hasDirectRef = $false

    foreach ($line in @($propertyBlock.Lines | Select-Object -Skip 1)) {
        if ([string]::IsNullOrWhiteSpace($line)) {
            continue
        }

        $indent = Get-YamlIndentLength $line
        if ($indent -ne $directChildIndent) {
            continue
        }

        $typeMatch = [regex]::Match($line, "^\s{$directChildIndent}type:\s*['""]?(?<type>[^'""\s#]+)['""]?\s*(?:#.*)?$")
        if ($typeMatch.Success) {
            $directTypeValues.Add($typeMatch.Groups['type'].Value)
        }

        if ([regex]::IsMatch($line, "^\s{$directChildIndent}\`$ref:\s*")) {
            $hasDirectRef = $true
        }
    }

    if ($directTypeValues.Count -ne 1 -or $directTypeValues[0] -ne 'string' -or $hasDirectRef) {
        Add-Failure $Message
    }
}

function Assert-OperationHasJsonRequestExample {
    param(
        [object] $Operation,
        [string] $Message
    )

    if ($null -eq $Operation) {
        return
    }

    if ([string] $Operation.OperationText -match '(?m)^\s+requestBody:\s*$') {
        Assert-OperationTextMatches `
            $Operation `
            '(?s)requestBody:\s*.*?content:\s*.*?application/json:\s*.*?examples:' `
            $Message
    }
}

function Assert-OperationSha256ExamplesAreValid {
    param(
        [object] $Operation,
        [string[]] $RequiredFields,
        [string] $Pattern = '^[A-Fa-f0-9]{64}$',
        [string] $ValidationLabel = 'valid 64-character SHA-256 hex value'
    )

    if ($null -eq $Operation) {
        return
    }

    $usesDefaultValidation = -not $PSBoundParameters.ContainsKey('Pattern')
    $isSha256PrefixLookup = $Operation.OperationId -in @('GetDiffBySha256Hash', 'GetDirectoryVersionBySha256Hash', 'GetBranchVersion')
    if ($usesDefaultValidation -and $isSha256PrefixLookup) {
        $Pattern = '^[A-Fa-f0-9]{2,64}$'
        $ValidationLabel = 'valid 2- to 64-character SHA-256 prefix'
    }

    $location = "$($Operation.File):$($Operation.LineNumber) $($Operation.Method.ToUpperInvariant()) $($Operation.Path)"
    $exampleMatches = [regex]::Matches(
        [string] $Operation.OperationText,
        "(?m)^\s+(?<name>Sha256Hash(?:1|2)?):\s*(?<value>['""]?[A-Za-z0-9]+['""]?)\s*$"
    )
    $fieldsSeen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

    foreach ($match in $exampleMatches) {
        $fieldName = $match.Groups['name'].Value
        $fieldValue = $match.Groups['value'].Value.Trim("'`"")
        [void] $fieldsSeen.Add($fieldName)

        if ($fieldValue -notmatch $Pattern) {
            Add-Failure ("OpenAPI example field '{0}' must be a {1}: {2} has '{3}'." -f $fieldName, $ValidationLabel, $location, $fieldValue)
        }
    }

    foreach ($requiredField in $RequiredFields) {
        if (-not $fieldsSeen.Contains($requiredField)) {
            Add-Failure "OpenAPI operation '$($Operation.OperationId)' must include a literal '$requiredField' example for S05 SHA-256 proof coverage: $location"
        }
    }
}

function Test-OpenApiBranchReferenceDiffDetails {
    param(
        [string] $OpenApiRoot,
        [object[]] $Operations
    )

    $expectedOperations = @(
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'CreateBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'RebaseBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'PromoteBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'CommitBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'CheckpointBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'SaveBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'TagBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'EnableBranchPromotion'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'EnableBranchCommit'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'EnableBranchCheckpoint'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'EnableBranchSave'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'EnableBranchTag'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'DeleteBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'GetBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'GetParentBranch'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'GetBranchReference'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'ListBranchReferences'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'ListBranchPromotions'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'ListBranchCommits'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'ListBranchCheckpoints'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'ListBranchSaves'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'ListBranchTags'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'GetBranchVersion'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'ListBranchContents'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Branch.Paths.OpenAPI.yaml'; OperationId = 'GetBranchRecursiveSize'; Tag = 'Branches' },
        [pscustomobject]@{ File = 'Diff.Paths.OpenAPI.yaml'; OperationId = 'PopulateDiff'; Tag = 'Diffs' },
        [pscustomobject]@{ File = 'Diff.Paths.OpenAPI.yaml'; OperationId = 'GetDiff'; Tag = 'Diffs' },
        [pscustomobject]@{ File = 'Diff.Paths.OpenAPI.yaml'; OperationId = 'GetDiffBySha256Hash'; Tag = 'Diffs' },
        [pscustomobject]@{ File = 'Diff.Paths.OpenAPI.yaml'; OperationId = 'GetDiffByBlake3Hash'; Tag = 'Diffs' }
    )

    $branchCommandOperationIds = @(
        'CreateBranch',
        'RebaseBranch',
        'PromoteBranch',
        'CommitBranch',
        'CheckpointBranch',
        'SaveBranch',
        'TagBranch',
        'EnableBranchPromotion',
        'EnableBranchCommit',
        'EnableBranchCheckpoint',
        'EnableBranchSave',
        'EnableBranchTag',
        'DeleteBranch'
    )

    $branchQueryResponses = @(
        [pscustomobject]@{ OperationId = 'GetBranch'; Response = 'BranchResponse' },
        [pscustomobject]@{ OperationId = 'GetParentBranch'; Response = 'BranchResponse' },
        [pscustomobject]@{ OperationId = 'GetBranchReference'; Response = 'ReferenceResponse' },
        [pscustomobject]@{ OperationId = 'ListBranchReferences'; Response = 'ReferenceListResponse' },
        [pscustomobject]@{ OperationId = 'ListBranchPromotions'; Response = 'ReferenceListResponse' },
        [pscustomobject]@{ OperationId = 'ListBranchCommits'; Response = 'ReferenceListResponse' },
        [pscustomobject]@{ OperationId = 'ListBranchCheckpoints'; Response = 'ReferenceListResponse' },
        [pscustomobject]@{ OperationId = 'ListBranchSaves'; Response = 'ReferenceListResponse' },
        [pscustomobject]@{ OperationId = 'ListBranchTags'; Response = 'ReferenceListResponse' },
        [pscustomobject]@{ OperationId = 'GetBranchVersion'; Response = 'BranchVersionResponse' },
        [pscustomobject]@{ OperationId = 'ListBranchContents'; Response = 'BranchContentsResponse' },
        [pscustomobject]@{ OperationId = 'GetBranchRecursiveSize'; Response = 'BranchRecursiveSizeResponse' }
    )

    $familyFiles = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in @('Branch.Paths.OpenAPI.yaml', 'Diff.Paths.OpenAPI.yaml')) {
        [void] $familyFiles.Add($file)
    }

    $familyOperations = @($Operations | Where-Object { $familyFiles.Contains($_.File) })
    $genericOperationIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($operationId in @('Create', 'Get', 'Delete', 'List', 'Update', 'Enable', 'Disable', 'Promote', 'Rebase')) {
        [void] $genericOperationIds.Add($operationId)
    }

    foreach ($operation in $familyOperations) {
        $location = "$($operation.File):$($operation.LineNumber) $($operation.Method.ToUpperInvariant()) $($operation.Path)"

        if ([string]::IsNullOrWhiteSpace([string] $operation.OperationId)) {
            Add-Failure "Branch/diff OpenAPI operation is missing an SDK-friendly operationId: $location"
            continue
        }

        if ($genericOperationIds.Contains([string] $operation.OperationId)) {
            Add-Failure "Branch/diff OpenAPI operationId '$($operation.OperationId)' is too generic for SDK generation: $location"
        }

        if (-not $operation.HasTag) {
            Add-Failure "Branch/diff OpenAPI operation is missing its primary SDK tag: $location"
        }

        if (-not ($operation.Has400 -and $operation.Has500)) {
            Add-Failure "Branch/diff OpenAPI operation is missing reusable 400/500 error responses: $location"
        }

        Assert-OperationTextMatches `
            $operation `
            "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./(?:Branch|Diff)\.Components\.OpenAPI\.yaml#/" `
            "Branch/diff OpenAPI operation must use a family success response component: $location"

        Assert-OperationHasJsonRequestExample `
            $operation `
            "Branch/diff OpenAPI operation with a JSON request body must include an example: $location"

        Assert-OperationSha256ExamplesAreValid $operation @()
    }

    foreach ($expected in $expectedOperations) {
        $operation = Get-RequiredOpenApiOperation $Operations $expected.File $expected.OperationId

        Assert-OperationTextMatches `
            $operation `
            "(?s)tags:\s*-\s+$($expected.Tag)\b" `
            "Operation '$($expected.OperationId)' must carry primary SDK tag '$($expected.Tag)'."
    }

    $promoteBranchOperation = Get-RequiredOpenApiOperation $Operations 'Branch.Paths.OpenAPI.yaml' 'PromoteBranch'
    Assert-OperationSha256ExamplesAreValid $promoteBranchOperation @('Sha256Hash')

    $getDiffBySha256HashOperation = Get-RequiredOpenApiOperation $Operations 'Diff.Paths.OpenAPI.yaml' 'GetDiffBySha256Hash'
    Assert-OperationSha256ExamplesAreValid $getDiffBySha256HashOperation @('Sha256Hash1', 'Sha256Hash2')

    $getDiffByBlake3HashOperation = Get-RequiredOpenApiOperation $Operations 'Diff.Paths.OpenAPI.yaml' 'GetDiffByBlake3Hash'

    foreach ($operationId in $branchCommandOperationIds) {
        $operation = Get-RequiredOpenApiOperation $Operations 'Branch.Paths.OpenAPI.yaml' $operationId

        Assert-OperationTextMatches `
            $operation `
            "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./Branch\.Components\.OpenAPI\.yaml#/BranchCommandResponse'" `
            "Branch command operation '$operationId' must use the string-returning BranchCommandResponse envelope."

        if ($null -ne $operation -and [string] $operation.OperationText -match 'Branch\.Components\.OpenAPI\.yaml#/BranchResponse') {
            Add-Failure "Branch command operation '$operationId' must not use the BranchApiDto BranchResponse envelope."
        }
    }

    foreach ($expectedResponse in $branchQueryResponses) {
        $operation = Get-RequiredOpenApiOperation $Operations 'Branch.Paths.OpenAPI.yaml' $expectedResponse.OperationId

        Assert-OperationTextMatches `
            $operation `
            "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./Branch\.Components\.OpenAPI\.yaml#/$($expectedResponse.Response)'" `
            "Branch query operation '$($expectedResponse.OperationId)' must use '$($expectedResponse.Response)' instead of a command string envelope."

        if ($null -ne $operation -and [string] $operation.OperationText -match 'Branch\.Components\.OpenAPI\.yaml#/BranchCommandResponse') {
            Add-Failure "Branch query operation '$($expectedResponse.OperationId)' must not use the string-returning BranchCommandResponse envelope."
        }
    }

    $populateDiffOperation = Get-RequiredOpenApiOperation $Operations 'Diff.Paths.OpenAPI.yaml' 'PopulateDiff'
    Assert-OperationTextMatches `
        $populateDiffOperation `
        "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./Diff\.Components\.OpenAPI\.yaml#/DiffPopulateResponse'" `
        "PopulateDiff must use the string-returning DiffPopulateResponse envelope."

    $branchComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Branch.Components.OpenAPI.yaml') -Raw
    foreach ($requiredBranchContract in @(
            'DirectoryVersionId:',
            'BranchCommandReturnValue:',
            'BranchCommandResponse:',
            'BranchReturnValue:',
            'ReferenceReturnValue:',
            'ReferenceListReturnValue:'
        )) {
        Assert-TextContains $branchComponentsText $requiredBranchContract "Branch OpenAPI components are missing '$requiredBranchContract'."
    }

    Assert-OpenApiSchemaPropertyIsString `
        $branchComponentsText `
        'BranchCommandReturnValue' `
        'ReturnValue' `
        'BranchCommandReturnValue must model command success ReturnValue as a string.'

    Assert-OperationTextMatches `
        ([pscustomobject]@{ OperationText = $branchComponentsText }) `
        "(?s)BranchReturnValue:\s*.*?ReturnValue:\s*.*?\`$ref:\s*'#/BranchApiDto'" `
        'BranchReturnValue must keep branch query ReturnValue as BranchApiDto.'

    $diffComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Diff.Components.OpenAPI.yaml') -Raw
    foreach ($requiredDiffContract in @(
            'DirectoryVersionId1:',
            'DirectoryVersionId2:',
            'DiffReturnValue:',
            'DiffPopulateReturnValue:'
        )) {
        Assert-TextContains $diffComponentsText $requiredDiffContract "Diff OpenAPI components are missing '$requiredDiffContract'."
    }

    Assert-OpenApiSchemaPropertyIsString `
        $diffComponentsText `
        'DiffPopulateReturnValue' `
        'ReturnValue' `
        'DiffPopulateReturnValue must model populate success ReturnValue as a string.'

    if ($diffComponentsText -match '(?s)DiffPopulateReturnValue:\s*.*?ReturnValue:\s*.*?type:\s*boolean') {
        Add-Failure 'DiffPopulateReturnValue must not model populate success ReturnValue as boolean.'
    }

    $referenceComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Reference.Components.OpenAPI.yaml') -Raw
    foreach ($requiredReferenceContract in @(
            'ReferenceParameters:',
            'ReferenceId:',
            'ReferenceType:',
            'ReferenceText:'
        )) {
        Assert-TextContains $referenceComponentsText $requiredReferenceContract "Reference OpenAPI components are missing '$requiredReferenceContract'."
    }

    if ($referenceComponentsText -match '(RepositoryText|ReferenceCommand|ReferenceEvent|Actor)') {
        Add-Failure 'Reference OpenAPI components must expose public selector fields, not internal actor command/event shapes or stale RepositoryText naming.'
    }
}

# Reads one YAML mapping key (plain, single-quoted, or double-quoted; a list item's key counts two columns deeper).
# OpenAPI keywords, path keys, and component names are case-sensitive, so the walker below compares them with -c operators.
function Get-YamlKey {
    param([string] $Line)

    $match = [regex]::Match($Line, "^(?<indent> *)(?<dash>- )?(?:'(?<single>(?:[^']|'')*)'|""(?<double>[^""]*)""|(?<plain>[^\s'""#\-][^:]*?)):(?:\s|$)")
    if (-not $match.Success) {
        return $null
    }

    $name = if ($match.Groups['single'].Success) {
        $match.Groups['single'].Value.Replace("''", "'")
    }
    elseif ($match.Groups['double'].Success) {
        $match.Groups['double'].Value
    }
    else {
        $match.Groups['plain'].Value
    }

    $indent = $match.Groups['indent'].Value.Length
    if ($match.Groups['dash'].Success) {
        $indent += 2
    }

    return [pscustomobject]@{ Name = $name; Indent = $indent }
}

# Returns the lines nested under the line at StartIndex.
function Get-YamlChildLines {
    param(
        [string[]] $Lines,
        [int] $StartIndex
    )

    $indent = Get-YamlIndentLength $Lines[$StartIndex]
    $end = $Lines.Count
    for ($i = $StartIndex + 1; $i -lt $Lines.Count; $i++) {
        if (-not [string]::IsNullOrWhiteSpace($Lines[$i]) -and (Get-YamlIndentLength $Lines[$i]) -le $indent) {
            $end = $i
            break
        }
    }

    if ($end -le $StartIndex + 1) {
        return , @()
    }

    return , @($Lines[($StartIndex + 1)..($end - 1)])
}

# Resolves the top-level property names of a bundled schema body: own properties, allOf members, and a whole-schema $ref.
function Get-BundledSchemaBodyPropertyNames {
    param(
        [string[]] $BundleLines,
        [string[]] $Body,
        [int] $BaseIndent,
        [System.Collections.Generic.HashSet[string]] $Visited
    )

    $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    for ($i = 0; $i -lt $Body.Count; $i++) {
        $refMatch = [regex]::Match($Body[$i], "^(?<indent> *)(?<dash>- )?\`$ref: ['""]?#/components/schemas/(?<name>[^'""]+)['""]?\s*$")
        if ($refMatch.Success) {
            $isWholeSchemaRef = -not $refMatch.Groups['dash'].Success -and $refMatch.Groups['indent'].Value.Length -eq $BaseIndent
            $isAllOfItemRef = $refMatch.Groups['dash'].Success -and $refMatch.Groups['indent'].Value.Length -eq $BaseIndent + 2
            if ($isWholeSchemaRef -or $isAllOfItemRef) {
                foreach ($name in (Get-BundledSchemaPropertyNames $BundleLines $refMatch.Groups['name'].Value $Visited)) {
                    [void] $names.Add($name)
                }
            }

            continue
        }

        $key = Get-YamlKey $Body[$i]
        # Schema-level properties sit at the base indent; an allOf object item's properties sit two levels deeper.
        if ($null -eq $key -or $key.Name -cne 'properties' -or ($key.Indent -ne $BaseIndent -and $key.Indent -ne $BaseIndent + 4)) {
            continue
        }

        $nameIndent = $key.Indent + 2
        for ($j = $i + 1; $j -lt $Body.Count; $j++) {
            if ([string]::IsNullOrWhiteSpace($Body[$j])) {
                continue
            }

            if ((Get-YamlIndentLength $Body[$j]) -lt $nameIndent) {
                break
            }

            $propertyKey = Get-YamlKey $Body[$j]
            if ($null -ne $propertyKey -and $propertyKey.Indent -eq $nameIndent -and -not $Body[$j].TrimStart().StartsWith('- ')) {
                [void] $names.Add($propertyKey.Name)
            }
        }
    }

    return , $names
}

# Resolves the top-level property names of one bundled components.schemas entry.
function Get-BundledSchemaPropertyNames {
    param(
        [string[]] $BundleLines,
        [string] $SchemaName,
        [System.Collections.Generic.HashSet[string]] $Visited
    )

    if ($null -eq $Visited) {
        $Visited = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    }

    if (-not $Visited.Add($SchemaName)) {
        return , ([System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal))
    }

    $schemasStart = [Array]::IndexOf($BundleLines, '  schemas:')
    for ($i = $schemasStart + 1; $i -lt $BundleLines.Count; $i++) {
        if ($BundleLines[$i] -match '^  \S') {
            break
        }

        $key = Get-YamlKey $BundleLines[$i]
        # Component names are case-sensitive JSON pointer segments.
        if ($null -ne $key -and $key.Indent -eq 4 -and $key.Name -ceq $SchemaName) {
            return , (Get-BundledSchemaBodyPropertyNames $BundleLines (Get-YamlChildLines $BundleLines $i) 6 $Visited)
        }
    }

    Add-Failure "Bundled Grace.OpenAPI.yaml is missing components.schemas.$SchemaName."
    return , ([System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal))
}

# Follows a requestBody $ref chain through local components.requestBodies entries. A non-local pointer, an unresolved
# entry, or a cycle is a proof failure and returns $null, so the caller never silently skips the body.
function Resolve-BundledRequestBody {
    param(
        [string[]] $BundleLines,
        [string[]] $Body,
        [int] $BodyIndent,
        [string] $Location
    )

    $visited = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $prefix = '#/components/requestBodies/'
    while ($true) {
        $pointer = $null
        foreach ($line in $Body) {
            $refMatch = [regex]::Match($line, "^(?<indent> *)\`$ref: ['""]?(?<pointer>[^'""]+)['""]?\s*$")
            if ($refMatch.Success -and $refMatch.Groups['indent'].Value.Length -eq $BodyIndent) {
                $pointer = $refMatch.Groups['pointer'].Value
                break
            }
        }

        if ($null -eq $pointer) {
            return , $Body
        }

        if (-not $pointer.StartsWith($prefix, [StringComparison]::Ordinal)) {
            Add-Failure "$Location requestBody `$ref '$pointer' is not a local components.requestBodies pointer."
            return $null
        }

        $name = $pointer.Substring($prefix.Length).Replace('~1', '/').Replace('~0', '~')
        if (-not $visited.Add($name)) {
            Add-Failure "$Location requestBody `$ref chain has a cycle through '$name'."
            return $null
        }

        $requestBodiesStart = [Array]::IndexOf($BundleLines, '  requestBodies:')
        $resolvedIndex = -1
        if ($requestBodiesStart -ge 0) {
            for ($i = $requestBodiesStart + 1; $i -lt $BundleLines.Count; $i++) {
                if ($BundleLines[$i] -match '^  \S|^\S') {
                    break
                }

                $key = Get-YamlKey $BundleLines[$i]
                # Component names are case-sensitive JSON pointer segments.
                if ($null -ne $key -and $key.Indent -eq 4 -and $key.Name -ceq $name) {
                    $resolvedIndex = $i
                    break
                }
            }
        }

        if ($resolvedIndex -lt 0) {
            Add-Failure "$Location requestBody `$ref '$pointer' does not resolve to a components.requestBodies entry."
            return $null
        }

        $Body = Get-YamlChildLines $BundleLines $resolvedIndex
        $BodyIndent = 6
    }
}

# Lists each bundled path matching PathPattern with its operation count and the top-level JSON request properties it accepts.
function Get-BundledPathRequestProperties {
    param(
        [string[]] $BundleLines,
        [string] $PathPattern
    )

    $results = [System.Collections.Generic.List[object]]::new()
    $pathsStart = [Array]::IndexOf($BundleLines, 'paths:')
    for ($i = $pathsStart + 1; $i -lt $BundleLines.Count; $i++) {
        if ($BundleLines[$i] -match '^\S') {
            break
        }

        $key = Get-YamlKey $BundleLines[$i]
        if ($null -eq $key -or $key.Indent -ne 2 -or $key.Name -cnotmatch $PathPattern) {
            continue
        }

        $pathLines = Get-YamlChildLines $BundleLines $i
        $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $operationCount = 0
        for ($j = 0; $j -lt $pathLines.Count; $j++) {
            # Only lowercase OpenAPI method keys open an operation; path-level keys such as parameters are skipped, and a
            # method key in another case is not an operation, so its body is never credited.
            $operationKey = Get-YamlKey $pathLines[$j]
            if ($null -eq $operationKey -or $operationKey.Indent -ne 4) {
                continue
            }

            if ($operationKey.Name -cnotmatch '^(get|put|post|delete|options|head|patch|trace)$') {
                if ($operationKey.Name -match '^(get|put|post|delete|options|head|patch|trace)$') {
                    Add-Failure "Bundled $($key.Name) has operation key '$($operationKey.Name)'; OpenAPI method keys are lowercase."
                }

                continue
            }

            # An operation is a block mapping: nothing after the colon and a nested mapping key at operation-field depth.
            # A null, scalar, flow, sequence, or empty value is not an operation object, so it withholds proof.
            $operationLines = Get-YamlChildLines $pathLines $j
            $firstOperationLine = @($operationLines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1)
            $firstOperationField = if ($firstOperationLine.Count -eq 1) { Get-YamlKey $firstOperationLine[0] } else { $null }
            $isOperationObject = $pathLines[$j] -cmatch '^\s+[a-z]+:\s*$' -and
                $null -ne $firstOperationField -and
                $firstOperationField.Indent -eq 6 -and
                -not $firstOperationLine[0].TrimStart().StartsWith('- ')
            if (-not $isOperationObject) {
                Add-Failure "Bundled $($key.Name) operation '$($operationKey.Name)' is not an operation object; its value must be a mapping."
                continue
            }

            $operationCount++
            for ($r = 0; $r -lt $operationLines.Count; $r++) {
                $operationField = Get-YamlKey $operationLines[$r]
                if ($null -eq $operationField -or $operationField.Indent -ne 6 -or $operationField.Name -cne 'requestBody') {
                    continue
                }

                $requestLines = Resolve-BundledRequestBody `
                    $BundleLines `
                    (Get-YamlChildLines $operationLines $r) `
                    8 `
                    "Bundled $($key.Name)"
                if ($null -eq $requestLines) {
                    continue
                }

                for ($k = 0; $k -lt $requestLines.Count; $k++) {
                    if ($requestLines[$k] -cmatch '^\s+schema:\s*$') {
                        $schemaLines = Get-YamlChildLines $requestLines $k
                        $schemaIndent = (Get-YamlIndentLength $requestLines[$k]) + 2
                        foreach ($name in (Get-BundledSchemaBodyPropertyNames $BundleLines $schemaLines $schemaIndent $null)) {
                            [void] $names.Add($name)
                        }
                    }
                }
            }
        }

        $results.Add([pscustomobject]@{ Path = $key.Name; OperationCount = $operationCount; Properties = $names })
    }

    return $results.ToArray()
}

# Issue #395: the branch version lookup routes that really read paired SHA-256/BLAKE3 locators are public, their
# exported request schemas carry both hashes, ID-only routes gain no hash knobs, and CAS schemas gain no version locators.
function Test-OpenApiBranchHashLookupContract {
    param(
        [string] $OpenApiRoot,
        [object[]] $Operations
    )

    $failureCountBefore = $script:Failures.Count

    $hashLookupOperations = @(
        [pscustomobject]@{ OperationId = 'GetBranchVersion'; Path = '/branch/getVersion'; RequestSchema = 'GetBranchVersionParameters' },
        [pscustomobject]@{ OperationId = 'ListBranchContents'; Path = '/branch/listContents'; RequestSchema = 'ListContentsParameters' },
        [pscustomobject]@{ OperationId = 'GetBranchRecursiveSize'; Path = '/branch/getRecursiveSize'; RequestSchema = 'GetBranchRecursiveSizeParameters' }
    )

    foreach ($expected in $hashLookupOperations) {
        $operation = Get-RequiredOpenApiOperation $Operations 'Branch.Paths.OpenAPI.yaml' $expected.OperationId
        if ($null -eq $operation) {
            continue
        }

        if ($operation.Path -ne $expected.Path) {
            Add-Failure "Operation '$($expected.OperationId)' must document $($expected.Path), found $($operation.Path)."
        }

        Assert-OperationTextMatches `
            $operation `
            "(?s)requestBody:\s*.*?schema:\s*\`$ref:\s*'\./Branch\.Components\.OpenAPI\.yaml#/$($expected.RequestSchema)'" `
            "Operation '$($expected.OperationId)' must use the '$($expected.RequestSchema)' request schema."

        foreach ($hashField in @('Sha256Hash', 'Blake3Hash')) {
            $hashExamples = @([regex]::Matches([string] $operation.OperationText, "(?m)^\s+$($hashField):\s*(?<value>\S+)\s*$"))
            if ($hashExamples.Count -eq 0) {
                Add-Failure "Operation '$($expected.OperationId)' must include a literal '$hashField' request example."
            }

            foreach ($hashExample in $hashExamples) {
                $value = $hashExample.Groups['value'].Value.Trim("'`"")
                if ($value -notmatch '^[A-Fa-f0-9]{2,64}$') {
                    Add-Failure "Operation '$($expected.OperationId)' has '$hashField' example '$value', which is not a 2- to 64-character hex prefix."
                }
            }
        }
    }

    $branchComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Branch.Components.OpenAPI.yaml') -Raw

    # Positive parity: every hash lookup request schema inherits both locators through BranchHashQueryParameters.
    foreach ($schemaName in @('GetBranchVersionParameters', 'ListContentsParameters', 'GetBranchRecursiveSizeParameters')) {
        $block = Get-OpenApiNamedBlock $branchComponentsText $schemaName
        if ($null -eq $block) {
            Add-Failure "Branch hash lookup request schema '$schemaName' is missing."
        }
        elseif ([string] $block.Text -notmatch "(?m)^\s+-\s+\`$ref:\s*'#/BranchHashQueryParameters'\s*$") {
            Add-Failure "Branch hash lookup request schema '$schemaName' must inherit BranchHashQueryParameters."
        }
    }

    $hashQueryBlock = Get-OpenApiNamedBlock $branchComponentsText 'BranchHashQueryParameters'
    if ($null -eq $hashQueryBlock -or
        [string] $hashQueryBlock.Text -notmatch "(?m)^\s+-\s+\`$ref:\s*'#/BranchQueryParameters'\s*$" -or
        [string] $hashQueryBlock.Text -notmatch "(?s)Blake3Hash:\s*\`$ref:\s*'Shared\.Components\.OpenAPI\.yaml#/components/schemas/Blake3HashOptionalPrefix'") {
        Add-Failure 'BranchHashQueryParameters must inherit BranchQueryParameters and declare Blake3Hash as a Blake3HashOptionalPrefix.'
    }

    # SHA-256 regression: the shared base keeps the SHA-256 and ReferenceId locators.
    $queryBlock = Get-OpenApiNamedBlock $branchComponentsText 'BranchQueryParameters'
    if ($null -eq $queryBlock -or
        [string] $queryBlock.Text -notmatch "(?s)Sha256Hash:\s*\`$ref:\s*'Shared\.Components\.OpenAPI\.yaml#/components/schemas/Sha256HashOptionalPrefix'" -or
        [string] $queryBlock.Text -notmatch '(?m)^\s+ReferenceId:\s*$') {
        Add-Failure 'BranchQueryParameters must keep Sha256Hash as a Sha256HashOptionalPrefix and keep ReferenceId.'
    }

    # Boundary: ID-only routes keep their inherited SHA-256 field for client compatibility but gain no BLAKE3 knob.
    foreach ($schemaName in @('GetBranchParameters', 'GetReferenceParameters', 'GetReferenceMaterializationBoundaryParameters')) {
        $block = Get-OpenApiNamedBlock $branchComponentsText $schemaName
        if ($null -eq $block) {
            Add-Failure "ID-only branch request schema '$schemaName' is missing."
            continue
        }

        if ([string] $block.Text -match "BranchHashQueryParameters|(?m)^\s+Blake3Hash:") {
            Add-Failure "ID-only branch request schema '$schemaName' must not expose a BLAKE3 locator its route does not read."
        }

        if ([string] $block.Text -notmatch "(?m)^\s+-\s+\`$ref:\s*'#/BranchQueryParameters'\s*$") {
            Add-Failure "ID-only branch request schema '$schemaName' must keep its inherited BranchQueryParameters fields for client compatibility."
        }
    }

    # New public schemas export only the fields their routes read.
    foreach ($unreadField in @('Pattern', 'ShowDirectories', 'ShowFiles')) {
        Assert-OpenApiNamedBlockDoesNotContain `
            $branchComponentsText `
            'ListContentsParameters' `
            $unreadField `
            "ListContentsParameters must not export '$unreadField'; /branch/listContents does not read it."
    }

    foreach ($unreadField in @('Pattern', 'ShowDirectories', 'ShowFiles', 'ForceRecompute')) {
        Assert-OpenApiNamedBlockDoesNotContain `
            $branchComponentsText `
            'GetBranchRecursiveSizeParameters' `
            $unreadField `
            "GetBranchRecursiveSizeParameters must not export '$unreadField'; /branch/getRecursiveSize does not read it."
    }

    # Negative: CAS and Library storage contracts gain no version-graph locators.
    foreach ($casFile in @(
            'Storage.Components.OpenAPI.yaml',
            'Storage.Paths.OpenAPI.yaml',
            'Cache.Components.OpenAPI.yaml',
            'Cache.Paths.OpenAPI.yaml',
            'Libraries.Components.OpenAPI.yaml',
            'Libraries.Paths.OpenAPI.yaml'
        )) {
        $casText = Get-Content -LiteralPath (Join-Path $OpenApiRoot $casFile) -Raw
        foreach ($versionLocator in @('Blake3HashOptionalPrefix', 'Sha256HashOptionalPrefix', 'BranchHashQueryParameters', 'BranchQueryParameters')) {
            if ($casText.Contains($versionLocator, [StringComparison]::Ordinal)) {
                Add-Failure "CAS contract $casFile must not reference the version-graph locator '$versionLocator'."
            }
        }
    }

    # The bundled export carries the same operations and schemas as the source.
    $bundleText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Grace.OpenAPI.yaml') -Raw
    foreach ($expected in $hashLookupOperations) {
        if ($bundleText -notmatch "(?m)^  $([regex]::Escape($expected.Path)):\s*$") {
            Add-Failure "Bundled Grace.OpenAPI.yaml is missing $($expected.Path); regenerate with generate-openapi-projections.ps1."
        }

        $bundledSchema = Get-OpenApiNamedBlock $bundleText $expected.RequestSchema
        if ($null -eq $bundledSchema -or
            [string] $bundledSchema.Text -notmatch "(?m)^\s+-\s+\`$ref:\s*'#/components/schemas/BranchHashQueryParameters'\s*$") {
            Add-Failure "Bundled Grace.OpenAPI.yaml schema '$($expected.RequestSchema)' must inherit BranchHashQueryParameters."
        }
    }

    if ($script:Failures.Count -eq $failureCountBefore) {
        Add-Pass 'Branch hash lookup routes export paired SHA-256/BLAKE3 locators; ID-only routes and CAS schemas gain none.'
    }

    Test-OpenApiBranchHashLookupBundleShapes $OpenApiRoot $Operations
}

# Issue #395: checks the exported request and response shapes that a generated client actually sees.
function Test-OpenApiBranchHashLookupBundleShapes {
    param(
        [string] $OpenApiRoot,
        [object[]] $Operations
    )

    $failureCountBefore = $script:Failures.Count
    $bundleLines = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Grace.OpenAPI.yaml')

    # ID-only routes: each operation keeps its ID-only request schema, and the resolved request carries the inherited
    # SHA-256 field but no BLAKE3 locator, however the schema is composed.
    $idOnlyOperations = @(
        [pscustomobject]@{ OperationId = 'GetBranch'; Path = '/branch/get'; RequestSchema = 'GetBranchParameters' },
        [pscustomobject]@{ OperationId = 'GetParentBranch'; Path = '/branch/getParentBranch'; RequestSchema = 'GetBranchParameters' },
        [pscustomobject]@{ OperationId = 'GetBranchReference'; Path = '/branch/getReference'; RequestSchema = 'GetReferenceParameters' },
        [pscustomobject]@{ OperationId = 'GetReferenceMaterializationBoundary'; Path = '/branch/getReferenceMaterializationBoundary'; RequestSchema = 'GetReferenceMaterializationBoundaryParameters' }
    )

    foreach ($expected in $idOnlyOperations) {
        $operation = Get-RequiredOpenApiOperation $Operations 'Branch.Paths.OpenAPI.yaml' $expected.OperationId
        Assert-OperationTextMatches `
            $operation `
            "(?s)requestBody:\s*.*?schema:\s*\`$ref:\s*'\./Branch\.Components\.OpenAPI\.yaml#/$($expected.RequestSchema)'" `
            "ID-only operation '$($expected.OperationId)' must keep the '$($expected.RequestSchema)' request schema."

        $bundled = @(Get-BundledPathRequestProperties $bundleLines "^$([regex]::Escape($expected.Path))$")
        if ($bundled.Count -ne 1) {
            Add-Failure "Bundled Grace.OpenAPI.yaml must export $($expected.Path) exactly once."
            continue
        }

        if ($bundled[0].Properties.Contains('Blake3Hash')) {
            Add-Failure "Bundled $($expected.Path) request must not accept a BLAKE3 locator its route does not read."
        }

        if (-not $bundled[0].Properties.Contains('Sha256Hash')) {
            Add-Failure "Bundled $($expected.Path) request must keep its inherited Sha256Hash for client compatibility."
        }
    }

    # Hash lookup routes: the resolved bundled request carries both locators.
    foreach ($path in @('/branch/getVersion', '/branch/listContents', '/branch/getRecursiveSize')) {
        $bundled = @(Get-BundledPathRequestProperties $bundleLines "^$([regex]::Escape($path))$")
        if ($bundled.Count -ne 1 -or -not $bundled[0].Properties.Contains('Sha256Hash') -or -not $bundled[0].Properties.Contains('Blake3Hash')) {
            Add-Failure "Bundled $path request must accept both Sha256Hash and Blake3Hash."
        }
    }

    # Success responses: Grace echoes request parameters into Properties with their JSON types, so the published
    # Properties values must allow strings, booleans, and null.
    $branchComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Branch.Components.OpenAPI.yaml') -Raw
    foreach ($returnValue in @('BranchVersionReturnValue', 'BranchContentsReturnValue', 'BranchRecursiveSizeReturnValue')) {
        $block = Get-OpenApiNamedBlock $branchComponentsText $returnValue
        if ($null -eq $block -or [string] $block.Text -notmatch "(?s)Properties:\s*\`$ref:\s*'#/BranchLookupResponseProperties'") {
            Add-Failure "$returnValue must describe Properties with BranchLookupResponseProperties."
        }
    }

    $propertiesBlock = Get-OpenApiNamedBlock $branchComponentsText 'BranchLookupResponseProperties'
    if ($null -eq $propertiesBlock -or
        [string] $propertiesBlock.Text -notmatch "(?m)^\s+additionalProperties:\s*$" -or
        [string] $propertiesBlock.Text -notmatch "(?m)^\s+type:\s*\[string,\s*boolean,\s*'null'\]\s*$") {
        Add-Failure "BranchLookupResponseProperties must allow string, boolean, and null values, which Grace's serializer emits."
    }

    # listContents items: an active directory version serializes DeletedAt as null, a deleted one as an Instant string.
    $contentsBlock = Get-OpenApiNamedBlock $branchComponentsText 'BranchContentsReturnValue'
    if ($null -eq $contentsBlock -or [string] $contentsBlock.Text -notmatch "(?s)items:\s*oneOf:\s*-\s*\`$ref:\s*'#/BranchContentsDirectoryVersion'\s*-\s*\`$ref:\s*'#/BranchContentsMissingDirectoryVersion'") {
        Add-Failure 'BranchContentsReturnValue items must be oneOf the branch-owned BranchContentsDirectoryVersion and BranchContentsMissingDirectoryVersion.'
    }

    # The missing-Reference placeholder must match only Grace's serialized default DirectoryVersionDto: closed objects,
    # empty hashes and path, no children, and -1 sizes, so it cannot admit a real item with invalid fields.
    $sentinelBlock = Get-OpenApiNamedBlock $branchComponentsText 'BranchContentsMissingDirectoryVersion'
    $sentinelText = if ($null -eq $sentinelBlock) { '' } else { [string] $sentinelBlock.Text }
    $sentinelRules = @(
        @{ Pattern = '(?m)^\s+additionalProperties:\s*false\s*$'; Count = 2; Rule = 'close both objects with additionalProperties: false' },
        @{ Pattern = '(?m)^\s+maxItems:\s*0\s*$'; Count = 2; Rule = 'allow no Directories and no Files' },
        @{ Pattern = "(?m)^\s+enum:\s*\[''\]\s*$"; Count = 4; Rule = 'pin RelativePath, both hashes, and DeleteReason to empty strings' },
        @{ Pattern = '(?m)^\s+enum:\s*\[-1\]\s*$'; Count = 2; Rule = 'pin Size and RecursiveSize to -1' }
    )

    foreach ($rule in $sentinelRules) {
        if ([regex]::Matches($sentinelText, $rule.Pattern).Count -ne $rule.Count) {
            Add-Failure "BranchContentsMissingDirectoryVersion must $($rule.Rule)."
        }
    }

    $deletedAtBlock = Get-OpenApiSchemaPropertyBlock $branchComponentsText 'BranchContentsDirectoryVersion' 'DeletedAt'
    $deletedAtText = if ($null -eq $deletedAtBlock) { '' } else { $deletedAtBlock.Lines -join "`n" }
    if ($deletedAtText -notmatch "(?m)^\s+type:\s*\[string,\s*'null'\]\s*$" -or
        $deletedAtText -match '(?m)^\s+(\$ref|nullable):') {
        Add-Failure "BranchContentsDirectoryVersion.DeletedAt must be type [string, 'null'] without a `$ref or the nullable keyword."
    }

    # listContents nested leaves: Grace omits class fields that hold their default values and writes enum names in
    # camelCase, so the branch-owned schemas must not require those fields and must list the wire enum values.
    $nestedRequirements = @(
        [pscustomobject]@{ Schema = 'BranchContentsDirectoryVersion'; Ref = 'DirectoryVersion:\s*\$ref:\s*''#/BranchContentsDirectoryVersionDetail'''; NotRequired = @(); MustRequire = @() },
        [pscustomobject]@{ Schema = 'BranchContentsDirectoryVersionDetail'; Ref = 'Files:\s*type:\s*array\s*items:\s*\$ref:\s*''#/BranchContentsFileVersion'''; NotRequired = @('HashesValidated'); MustRequire = @('DirectoryVersionId', 'OwnerId', 'OrganizationId', 'RepositoryId', 'Sha256Hash', 'Blake3Hash', 'Size') },
        [pscustomobject]@{ Schema = 'BranchContentsFileVersion'; Ref = 'ContentReference:\s*\$ref:\s*''#/BranchContentsFileContentReference'''; NotRequired = @('IsBinary', 'Size'); MustRequire = @('Sha256Hash', 'Blake3Hash') }
    )

    foreach ($expected in $nestedRequirements) {
        $block = Get-OpenApiNamedBlock $branchComponentsText $expected.Schema
        if ($null -eq $block) {
            Add-Failure "Branch-owned listContents schema '$($expected.Schema)' is missing."
            continue
        }

        if ([string] $block.Text -notmatch "(?s)$($expected.Ref)") {
            Add-Failure "$($expected.Schema) must nest the branch-owned listContents schema it describes."
        }

        $requiredMatch = [regex]::Match([string] $block.Text, '(?m)^\s+required:\s*\[(?<names>[^\]]*)\]\s*$')
        $required = @($requiredMatch.Groups['names'].Value.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        foreach ($omittedWhenDefault in $expected.NotRequired) {
            if ($required -ccontains $omittedWhenDefault) {
                Add-Failure "$($expected.Schema) must not require $omittedWhenDefault; Grace omits it when it holds its default value."
            }
        }

        # A real item always carries its ids and hashes, which keeps it distinct from the missing-Reference placeholder.
        foreach ($alwaysWritten in $expected.MustRequire) {
            if ($required -cnotcontains $alwaysWritten) {
                Add-Failure "$($expected.Schema) must require $alwaysWritten; Grace always writes it for a real directory version or file."
            }
        }
    }

    # DirectoryVersion.Size is always written, including 0, because a parent's hash preimage depends on it (#1215). The
    # directory detail must not describe it as defaulted or omitted at zero; -1 still means "not computed".
    $directorySizeBlock = Get-OpenApiSchemaPropertyBlock $branchComponentsText 'BranchContentsDirectoryVersionDetail' 'Size'
    $directorySizeText = if ($null -eq $directorySizeBlock) { '' } else { $directorySizeBlock.Lines -join "`n" }
    if ($directorySizeText -notmatch '(?m)^\s+type:\s*integer\s*$' -or
        $directorySizeText -notmatch '(?m)^\s+minimum:\s*-1\s*$' -or
        $directorySizeText -match '(?m)^\s+default:' -or
        $directorySizeText -match '(?i)absent') {
        Add-Failure 'BranchContentsDirectoryVersionDetail.Size must be an integer with minimum -1, no default, and no omitted-at-zero wording; Grace always writes it.'
    }

    # Every required entry in the branch-owned listContents and lookup schemas must name a property the schema declares,
    # exactly: JSON Schema property names are case-sensitive, so 'sha256Hash' cannot satisfy 'Sha256Hash'.
    foreach ($schemaName in @(
            'BranchContentsDirectoryVersion',
            'BranchContentsDirectoryVersionDetail',
            'BranchContentsFileVersion',
            'BranchContentsFileContentReference',
            'BranchContentsMissingDirectoryVersion',
            'BranchVersionReturnValue',
            'BranchContentsReturnValue',
            'BranchRecursiveSizeReturnValue'
        )) {
        $block = Get-OpenApiNamedBlock $branchComponentsText $schemaName
        if ($null -eq $block) {
            Add-Failure "Branch-owned schema '$schemaName' is missing."
            continue
        }

        $blockLines = @($block.Lines)
        $declared = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $requiredNames = [System.Collections.Generic.List[string]]::new()
        for ($i = 0; $i -lt $blockLines.Count; $i++) {
            $blockKey = Get-YamlKey $blockLines[$i]
            if ($null -eq $blockKey -or $blockKey.Indent -ne $block.Indent + 2) {
                continue
            }

            if ($blockKey.Name -ceq 'properties') {
                foreach ($propertyLine in (Get-YamlChildLines $blockLines $i)) {
                    $propertyKey = Get-YamlKey $propertyLine
                    if ($null -ne $propertyKey -and $propertyKey.Indent -eq $block.Indent + 4 -and -not $propertyLine.TrimStart().StartsWith('- ')) {
                        [void] $declared.Add($propertyKey.Name)
                    }
                }
            }
            elseif ($blockKey.Name -ceq 'required') {
                $inline = [regex]::Match($blockLines[$i], '\[(?<names>[^\]]*)\]')
                $entries = if ($inline.Success) {
                    $inline.Groups['names'].Value.Split(',')
                }
                else {
                    @(Get-YamlChildLines $blockLines $i | ForEach-Object { $_.Trim().TrimStart('-') })
                }

                foreach ($entry in $entries) {
                    $name = $entry.Trim().Trim("'", '"')
                    if ($name) {
                        $requiredNames.Add($name)
                    }
                }
            }
        }

        if ($requiredNames.Count -eq 0) {
            Add-Failure "$schemaName must list its required properties."
        }

        foreach ($requiredName in $requiredNames) {
            if (-not $declared.Contains($requiredName)) {
                Add-Failure "$schemaName requires '$requiredName', which it does not declare; property names are case-sensitive."
            }
        }
    }
    $contentReferenceBlock = Get-OpenApiSchemaPropertyBlock $branchComponentsText 'BranchContentsFileContentReference' 'ReferenceType'
    $contentReferenceText = if ($null -eq $contentReferenceBlock) { '' } else { $contentReferenceBlock.Lines -join "`n" }
    if ($contentReferenceText -cnotmatch '(?m)^\s+enum:\s*\[wholeFileContent,\s*fileManifest\]\s*$') {
        Add-Failure 'BranchContentsFileContentReference.ReferenceType must list the camelCase wire values wholeFileContent and fileManifest.'
    }

    Assert-TextContains `
        $branchComponentsText `
        "    BranchContentsResponse:`n      description: OK`n      content:`n        application/json:`n          schema:`n            `$ref: '#/BranchContentsReturnValue'" `
        'BranchContentsResponse must use the branch-owned BranchContentsReturnValue, not the string-only Directory envelope.'

    # CAS and Library requests: hash-named top-level request fields are exactly the existing content-hash payload
    # fields. A new inline hash locator fails, and so does losing a content hash (SHA-256 regression).
    # Path keys and property names are case-sensitive, so the allowlist and the comparison are ordinal. The hash-name
    # filter stays case-insensitive on purpose: Grace binds request JSON case-insensitively, so any casing is an input.
    $expectedCasHashFields = [System.Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::Ordinal)
    $expectedCasHashFields['/storage/startManifestUploadSession'] = @('FileContentHash')
    $expectedCasHashFields['/libraries/content/prepare'] = @('Blake3Hash', 'Sha256Hash')
    # Visibility download proof: the caller names the reachable file by reference, path, and content hash before
    # Grace issues a download credential, so these two routes accept exactly the file's content hashes.
    $expectedCasHashFields['/storage/getDownloadUri'] = @('Blake3Hash', 'Sha256Hash')
    $expectedCasHashFields['/storage/getContentBlockDownloadUri'] = @('Blake3Hash', 'Sha256Hash')

    $casPaths = @(Get-BundledPathRequestProperties $bundleLines '^/(storage|cache|libraries)/')
    if ($casPaths.Count -ne 27) {
        Add-Failure "Expected 27 Storage, Cache, and Library paths in the bundled export, found $($casPaths.Count)."
    }

    foreach ($casPath in $casPaths) {
        if ($casPath.OperationCount -lt 1) {
            Add-Failure "CAS path $($casPath.Path) has no lowercase OpenAPI operation, so its request cannot be checked."
        }

        $hashFields = @($casPath.Properties | Where-Object { $_ -match '(?i)sha256|blake3|hash' } | Sort-Object)
        $expectedFields = if ($expectedCasHashFields.ContainsKey($casPath.Path)) { @($expectedCasHashFields[$casPath.Path] | Sort-Object) } else { @() }
        if (($hashFields -join ',') -cne ($expectedFields -join ',')) {
            Add-Failure "CAS request $($casPath.Path) must accept exactly the content-hash fields [$($expectedFields -join ', ')], found [$($hashFields -join ', ')]."
        }
    }

    foreach ($allowlistedPath in $expectedCasHashFields.Keys) {
        if (@($casPaths | Where-Object { $_.Path -ceq $allowlistedPath }).Count -ne 1) {
            Add-Failure "CAS allowlisted path $allowlistedPath must appear exactly once in the bundled export."
        }
    }

    if ($script:Failures.Count -eq $failureCountBefore) {
        Add-Pass 'Bundled ID-only, hash lookup, CAS request, and branch success response shapes match what the routes bind and emit.'
    }
}

function Test-OpenApiOwnerOrganizationRepositoryDirectoryDetails {
    param(
        [string] $OpenApiRoot,
        [object[]] $Operations
    )

    $expectedOperations = @(
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'CreateOwner'; Tag = 'Owners'; Response = 'OwnerCommandResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'SetOwnerName'; Tag = 'Owners'; Response = 'OwnerCommandResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'SetOwnerType'; Tag = 'Owners'; Response = 'OwnerCommandResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'SetOwnerSearchVisibility'; Tag = 'Owners'; Response = 'OwnerCommandResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'SetOwnerDescription'; Tag = 'Owners'; Response = 'OwnerCommandResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'ListOwnerOrganizations'; Tag = 'Owners'; Response = 'OwnerOrganizationsResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'DeleteOwner'; Tag = 'Owners'; Response = 'OwnerCommandResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'UndeleteOwner'; Tag = 'Owners'; Response = 'OwnerCommandResponse' },
        [pscustomobject]@{ File = 'Owner.Paths.OpenAPI.yaml'; OperationId = 'GetOwner'; Tag = 'Owners'; Response = 'OwnerResponse' },

        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'CreateOrganization'; Tag = 'Organizations'; Response = 'OrganizationCommandResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'SetOrganizationName'; Tag = 'Organizations'; Response = 'OrganizationCommandResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'SetOrganizationType'; Tag = 'Organizations'; Response = 'OrganizationCommandResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'SetOrganizationSearchVisibility'; Tag = 'Organizations'; Response = 'OrganizationCommandResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'SetOrganizationDescription'; Tag = 'Organizations'; Response = 'OrganizationCommandResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'ListOrganizationRepositories'; Tag = 'Organizations'; Response = 'OrganizationRepositoriesResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'DeleteOrganization'; Tag = 'Organizations'; Response = 'OrganizationCommandResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'UndeleteOrganization'; Tag = 'Organizations'; Response = 'OrganizationCommandResponse' },
        [pscustomobject]@{ File = 'Organization.Paths.OpenAPI.yaml'; OperationId = 'GetOrganization'; Tag = 'Organizations'; Response = 'OrganizationResponse' },

        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'CreateRepository'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositoryVisibility'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositoryName'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositorySaveDays'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositoryCheckpointDays'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositoryStatus'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositoryDefaultServerApiVersion'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositoryRecordSaves'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'SetRepositoryDescription'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'DeleteRepository'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'UndeleteRepository'; Tag = 'Repositories'; Response = 'RepositoryCommandResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'RepositoryExists'; Tag = 'Repositories'; Response = 'RepositoryBooleanResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'RepositoryIsEmpty'; Tag = 'Repositories'; Response = 'RepositoryBooleanResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'GetRepository'; Tag = 'Repositories'; Response = 'RepositoryResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'ListRepositoryBranches'; Tag = 'Repositories'; Response = 'RepositoryBranchesResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'ListRepositoryReferencesByReferenceId'; Tag = 'Repositories'; Response = 'RepositoryReferencesResponse' },
        [pscustomobject]@{ File = 'Repository.Paths.OpenAPI.yaml'; OperationId = 'ListRepositoryBranchesByBranchId'; Tag = 'Repositories'; Response = 'RepositoryBranchesResponse' },

        [pscustomobject]@{ File = 'Directory.Paths.OpenAPI.yaml'; OperationId = 'CreateDirectoryVersion'; Tag = 'Directories'; Response = 'DirectoryCommandResponse' },
        [pscustomobject]@{ File = 'Directory.Paths.OpenAPI.yaml'; OperationId = 'GetDirectoryVersion'; Tag = 'Directories'; Response = 'DirectoryVersionResponse' },
        [pscustomobject]@{ File = 'Directory.Paths.OpenAPI.yaml'; OperationId = 'ListDirectoryVersionsRecursive'; Tag = 'Directories'; Response = 'DirectoryVersionListResponse' },
        [pscustomobject]@{ File = 'Directory.Paths.OpenAPI.yaml'; OperationId = 'ListDirectoryVersionsById'; Tag = 'Directories'; Response = 'DirectoryVersionListResponse' },
        [pscustomobject]@{ File = 'Directory.Paths.OpenAPI.yaml'; OperationId = 'GetDirectoryVersionBySha256Hash'; Tag = 'Directories'; Response = 'DirectoryVersionSha256HashLookupResponse' },
        [pscustomobject]@{ File = 'Directory.Paths.OpenAPI.yaml'; OperationId = 'GetDirectoryVersionByBlake3Hash'; Tag = 'Directories'; Response = 'DirectoryVersionHashLookupResponse' },
        [pscustomobject]@{ File = 'Directory.Paths.OpenAPI.yaml'; OperationId = 'SaveDirectoryVersions'; Tag = 'Directories'; Response = 'DirectoryCommandResponse' }
    )

    $familyFiles = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in @('Owner.Paths.OpenAPI.yaml', 'Organization.Paths.OpenAPI.yaml', 'Repository.Paths.OpenAPI.yaml', 'Directory.Paths.OpenAPI.yaml')) {
        [void] $familyFiles.Add($file)
    }

    $genericOperationIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($operationId in @('Create', 'Get', 'Delete', 'List', 'Update', 'Set', 'Exists', 'IsEmpty', 'Save')) {
        [void] $genericOperationIds.Add($operationId)
    }

    foreach ($operation in @($Operations | Where-Object { $familyFiles.Contains($_.File) })) {
        $location = "$($operation.File):$($operation.LineNumber) $($operation.Method.ToUpperInvariant()) $($operation.Path)"

        if ([string]::IsNullOrWhiteSpace([string] $operation.OperationId)) {
            Add-Failure "Owner/organization/repository/directory OpenAPI operation is missing an SDK-friendly operationId: $location"
            continue
        }

        if ($genericOperationIds.Contains([string] $operation.OperationId)) {
            Add-Failure "Owner/organization/repository/directory OpenAPI operationId '$($operation.OperationId)' is too generic for SDK generation: $location"
        }

        if (-not $operation.HasTag) {
            Add-Failure "Owner/organization/repository/directory OpenAPI operation is missing its primary SDK tag: $location"
        }

        if (-not ($operation.Has400 -and $operation.Has500)) {
            Add-Failure "Owner/organization/repository/directory OpenAPI operation is missing reusable 400/500 error responses: $location"
        }

        Assert-OperationTextMatches `
            $operation `
            "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./(?:Owner|Organization|Repository|Directory)\.Components\.OpenAPI\.yaml#/" `
            "Owner/organization/repository/directory operation must use a family success response component: $location"

        Assert-OperationHasJsonRequestExample `
            $operation `
            "Owner/organization/repository/directory operation with a JSON request body must include an example: $location"

        Assert-OperationSha256ExamplesAreValid $operation @()
    }

    foreach ($expected in $expectedOperations) {
        $operation = Get-RequiredOpenApiOperation $Operations $expected.File $expected.OperationId

        Assert-OperationTextMatches `
            $operation `
            "(?s)tags:\s*-\s+$($expected.Tag)\b" `
            "Operation '$($expected.OperationId)' must carry primary SDK tag '$($expected.Tag)'."

        $componentFilePrefix = $expected.File -replace '\.Paths\.OpenAPI\.yaml$', ''
        Assert-OperationTextMatches `
            $operation `
            "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./$([regex]::Escape($componentFilePrefix))\.Components\.OpenAPI\.yaml#/$($expected.Response)'" `
            "Operation '$($expected.OperationId)' must use '$($expected.Response)' for its 200 envelope."
    }

    foreach ($commandExpectation in @(
            [pscustomobject]@{ File = 'Owner.Components.OpenAPI.yaml'; Schema = 'OwnerCommandReturnValue' },
            [pscustomobject]@{ File = 'Organization.Components.OpenAPI.yaml'; Schema = 'OrganizationCommandReturnValue' },
            [pscustomobject]@{ File = 'Repository.Components.OpenAPI.yaml'; Schema = 'RepositoryCommandReturnValue' },
            [pscustomobject]@{ File = 'Directory.Components.OpenAPI.yaml'; Schema = 'DirectoryCommandReturnValue' }
        )) {
        $componentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot $commandExpectation.File) -Raw
        Assert-OpenApiSchemaPropertyIsString `
            $componentsText `
            $commandExpectation.Schema `
            'ReturnValue' `
            "$($commandExpectation.Schema) must model command success ReturnValue as a string."
    }

    $repositoryComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Repository.Components.OpenAPI.yaml') -Raw
    foreach ($requiredRepositoryContract in @(
            'ObjectStorageProvider:',
            'RepositoryBooleanReturnValue:',
            'RepositoryBranchesReturnValue:',
            'RepositoryReferencesReturnValue:'
        )) {
        Assert-TextContains $repositoryComponentsText $requiredRepositoryContract "Repository OpenAPI components are missing '$requiredRepositoryContract'."
    }

    Assert-OperationTextMatches `
        ([pscustomobject]@{ OperationText = $repositoryComponentsText }) `
        "(?s)RepositoryBooleanReturnValue:\s*.*?ReturnValue:\s*.*?type:\s*boolean" `
        'RepositoryBooleanReturnValue must keep exists/isEmpty ReturnValue as boolean.'

    $directoryComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Directory.Components.OpenAPI.yaml') -Raw
    $branchComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Branch.Components.OpenAPI.yaml') -Raw
    $dtoComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Dto.Components.OpenAPI.yaml') -Raw

    Assert-TextContains $branchComponentsText 'ReferenceDefaultSentinel:' 'Type-specific latest Reference fields must expose the canonical ReferenceDto.Default sentinel.'
    Assert-TextContains $branchComponentsText 'TypedReferenceApiDto:' 'Type-specific latest Reference fields must distinguish complete References from the canonical sentinel.'
    Assert-TextContains $branchComponentsText 'enum: [00000000-0000-0000-0000-000000000000]' 'The canonical sentinel must use empty identifiers.'
    Assert-TextContains $branchComponentsText "enum: ['']" 'The canonical sentinel must use empty hashes and text.'
    Assert-TextContains $branchComponentsText 'additionalProperties: false' 'The canonical sentinel must reject arbitrary partial Reference properties.'

    foreach ($auditField in @('CreatedBy', 'UpdatedAt', 'DeletedAt')) {
        Assert-OperationTextMatches `
            ([pscustomobject]@{ OperationText = $branchComponentsText }) `
            "(?s)ReferenceDefaultSentinel:\s*.*?${auditField}:\s*.*?nullable:\s*true\s*.*?minLength:\s*1\s*.*?pattern:\s*'\^\$'" `
            "ReferenceDefaultSentinel.${auditField} must admit only the null audit value from ReferenceDto.Default."
    }

    $typedReferenceCount = ([regex]::Matches($branchComponentsText, [regex]::Escape("`$ref: '#/TypedReferenceApiDto'"))).Count
    if ($typedReferenceCount -ne 4) {
        Add-Failure "BranchApiDto must use TypedReferenceApiDto for exactly four type-specific latest slots; found $typedReferenceCount."
    }
    else {
        Add-Pass 'BranchApiDto confines the sentinel-capable union to exactly four type-specific latest slots.'
    }

    $sharedContractText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Shared.Components.OpenAPI.yaml') -Raw
    $rawDirectoryRequired = [regex]::Match($sharedContractText, '(?s)DirectoryVersion:\s*.*?required:\s*(?<required>.*?)\s*example:').Groups['required'].Value
    if ($rawDirectoryRequired -match '(?m)^\s*-\s+RecursiveSize\s*$') {
        Add-Failure 'Raw DirectoryVersion must not require the DTO-only RecursiveSize field.'
    }
    else {
        Add-Pass 'Raw DirectoryVersion leaves the DTO-only RecursiveSize field optional.'
    }
    foreach ($requiredDirectoryContract in @(
            'DirectoryVersionId:',
            'DirectoryVersionApiDto:',
            'DirectoryVersionReturnValue:',
            'DirectoryVersionHashLookupReturnValue:',
            'DirectoryVersionListReturnValue:'
        )) {
        Assert-TextContains $directoryComponentsText $requiredDirectoryContract "Directory OpenAPI components are missing '$requiredDirectoryContract'."
    }

    if ($directoryComponentsText -match '(DirectoryVersionCommand|DirectoryVersionEvent|DirectoryEvent|Actor)') {
        Add-Failure 'Directory OpenAPI components must expose public parameter/DTO shapes, not internal actor command/event shapes.'
    }

    $ownerComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Owner.Components.OpenAPI.yaml') -Raw
    $organizationComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Organization.Components.OpenAPI.yaml') -Raw
    $dtoComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Dto.Components.OpenAPI.yaml') -Raw

    Assert-OpenApiResponseIsRawStringDictionary `
        $ownerComponentsText `
        'OwnerOrganizationsResponse' `
        '/owner/listOrganizations'

    Assert-OpenApiResponseIsRawStringDictionary `
        $organizationComponentsText `
        'OrganizationRepositoriesResponse' `
        '/organization/listRepositories'

    Assert-OpenApiNamedBlockDoesNotContain `
        $ownerComponentsText `
        'OwnerReturnValue' `
        'Organizations' `
        'OwnerReturnValue examples must not include non-existent OwnerDto.Organizations.'

    Assert-OpenApiNamedBlockDoesNotContain `
        $organizationComponentsText `
        'OrganizationReturnValue' `
        'Repositories' `
        'OrganizationReturnValue examples must not include non-existent OrganizationDto.Repositories.'

    Assert-OpenApiNamedBlockDoesNotContain `
        $dtoComponentsText `
        'OwnerDto' `
        'Organizations' `
        'OwnerDto schema must not include non-existent Organizations.'

    Assert-OpenApiNamedBlockDoesNotContain `
        $dtoComponentsText `
        'OrganizationDto' `
        'Repositories' `
        'OrganizationDto schema must not include non-existent Repositories.'

    $getBySha256HashOperation = Get-RequiredOpenApiOperation $Operations 'Directory.Paths.OpenAPI.yaml' 'GetDirectoryVersionBySha256Hash'
    Assert-OperationSha256ExamplesAreValid $getBySha256HashOperation @('Sha256Hash')
    Assert-OperationTextMatches `
        $getBySha256HashOperation `
        "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./Directory\.Components\.OpenAPI\.yaml#/DirectoryVersionSha256HashLookupResponse'" `
        'GetDirectoryVersionBySha256Hash must use the strict SHA lookup envelope; no-match is an error response.'

    $getByBlake3HashOperation = Get-RequiredOpenApiOperation $Operations 'Directory.Paths.OpenAPI.yaml' 'GetDirectoryVersionByBlake3Hash'
    Assert-OperationTextMatches `
        $getByBlake3HashOperation `
        "(?s)responses:\s*.*?'200':\s*.*?\`$ref:\s*'\./Directory\.Components\.OpenAPI\.yaml#/DirectoryVersionHashLookupResponse'" `
        'GetDirectoryVersionByBlake3Hash must use the strict raw directory-version envelope.'
}

function Test-OpenApiSharedContractDetails {
    param(
        [string] $OpenApiRoot,
        [object[]] $Operations
    )

    $headersFile = Join-Path $OpenApiRoot 'Transport.Headers.OpenAPI.yaml'
    if (-not (Test-Path -LiteralPath $headersFile -PathType Leaf)) {
        Add-Failure 'Reusable transport header components are not represented yet; no header contract is accepted.'
        return
    }

    $headersText = Get-Content -LiteralPath $headersFile -Raw
    foreach ($requiredHeader in @(
            'name: X-Correlation-Id',
            'name: X-Api-Version',
            'name: X-Grace-Client-Type',
            'name: X-Grace-Client-Version',
            'UploadSessionLifecycleState:',
            'name: x-grace-webhook-delivery-id',
            'name: x-grace-webhook-event-name',
            'name: x-grace-webhook-event-version',
            'name: x-grace-webhook-timestamp',
            'name: x-grace-webhook-signature-key-id',
            'name: x-grace-webhook-payload-sha256',
            'name: x-grace-webhook-signature',
            'not authentication proof'
        )) {
        Assert-TextContains $headersText $requiredHeader "Reusable header contract is missing '$requiredHeader'."
    }

    if ($headersText -match '(?m)^\s+Webhook(?:DeliveryId|EventName|EventVersion|Timestamp|SignatureKeyId|PayloadSha256|Signature):\s*$') {
        Add-Failure 'Outbound webhook headers must not be represented only as components.headers aliases without exact wire names.'
    }

    $sharedText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Shared.Components.OpenAPI.yaml') -Raw
    foreach ($requiredHashContract in @(
            [pscustomobject]@{ Schema = 'FileVersion'; Property = 'Sha256Hash' },
            [pscustomobject]@{ Schema = 'FileVersion'; Property = 'Blake3Hash' },
            [pscustomobject]@{ Schema = 'DirectoryVersion'; Property = 'DirectoryVersionId' },
            [pscustomobject]@{ Schema = 'DirectoryVersion'; Property = 'Sha256Hash' },
            [pscustomobject]@{ Schema = 'DirectoryVersion'; Property = 'Blake3Hash' },
            [pscustomobject]@{ Schema = 'DirectoryVersion'; Property = 'HashesValidated' }
        )) {
        Assert-OpenApiSchemaHasProperty `
            $sharedText `
            $requiredHashContract.Schema `
            $requiredHashContract.Property `
            "$($requiredHashContract.Schema) must expose $($requiredHashContract.Property) in the public OpenAPI schema."
    }

    # Read only this property's own lines. A search of the whole file also matches Sha256Hash fields in later schemas.
    $directorySha256Block = Get-OpenApiSchemaPropertyBlock $sharedText 'DirectoryVersion' 'Sha256Hash'
    if ($null -eq $directorySha256Block -or
        ($directorySha256Block.Lines -join "`n") -notmatch "(?m)^\s+\`$ref:\s*'#/components/schemas/Sha256Hash'\s*$") {
        Add-Failure 'Persisted DirectoryVersion.Sha256Hash must stay a strict full SHA-256 hash.'
    }

    $directoryComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Directory.Components.OpenAPI.yaml') -Raw
    $branchComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Branch.Components.OpenAPI.yaml') -Raw
    $dtoComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Dto.Components.OpenAPI.yaml') -Raw
    Assert-OperationTextMatches `
        ([pscustomobject]@{ OperationText = $directoryComponentsText }) `
        "(?s)DirectoryVersionHashLookupResult:\s*.*?Sha256Hash:\s*.*?\`$ref:\s*'Shared\.Components\.OpenAPI\.yaml#/components/schemas/Sha256Hash'" `
        'Directory hash lookup success responses must carry a strict SHA-256 hash.'

    Assert-OperationTextMatches `
        ([pscustomobject]@{ OperationText = $directoryComponentsText }) `
        "(?s)DirectoryVersionSha256HashLookupReturnValue:\s*.*?ReturnValue:\s*.*?\`$ref:\s*'#/DirectoryVersionHashLookupResult'" `
        'SHA directory hash lookup responses must use the complete current directory result schema.'

    $shaLookupRequired = [regex]::Match(
        $directoryComponentsText,
        '(?s)DirectoryVersionHashLookupResult:\s*.*?required:\s*(?<required>.*?)\s*DirectoryCommandReturnValue:'
    ).Groups['required'].Value

    if ($shaLookupRequired -match '(?m)^\s*-\s+RecursiveSize\s*$') {
        Add-Failure 'SHA-256 directory lookup results must not require the DTO-only RecursiveSize field.'
    }
    else {
        Add-Pass 'SHA-256 directory lookup results leave the raw DirectoryVersion RecursiveSize field optional.'
    }

    foreach ($requiredSchemaProof in @(
            [pscustomobject]@{ Text = $sharedText; Schema = 'FileVersion'; Properties = @('RelativePath', 'Sha256Hash', 'Blake3Hash', 'ContentReference') },
            [pscustomobject]@{ Text = $sharedText; Schema = 'DirectoryVersion'; Properties = @('DirectoryVersionId', 'Sha256Hash', 'Blake3Hash', 'HashesValidated') },
            [pscustomobject]@{ Text = $directoryComponentsText; Schema = 'DirectoryVersionHashLookupResult'; Properties = @('DirectoryVersionId', 'Sha256Hash', 'Blake3Hash', 'HashesValidated') },
            [pscustomobject]@{ Text = $branchComponentsText; Schema = 'ReferenceApiDto'; Properties = @('ReferenceId', 'DirectoryId', 'Sha256Hash', 'Blake3Hash') },
            [pscustomobject]@{ Text = $dtoComponentsText; Schema = 'ReferenceDto'; Properties = @('ReferenceId', 'DirectoryId', 'Sha256Hash', 'Blake3Hash') }
        )) {
        foreach ($property in $requiredSchemaProof.Properties) {
            Assert-OperationTextMatches `
                ([pscustomobject]@{ OperationText = $requiredSchemaProof.Text }) `
                "(?s)$($requiredSchemaProof.Schema):\s*.*?required:\s*(?:\[[^\]]*\b$property\b[^\]]*\]|(?:\s*-\s+\w+)*\s*-\s+$property\b)" `
                "$($requiredSchemaProof.Schema).$property must be required in the public OpenAPI schema."
        }
    }

    Assert-OperationTextMatches `
        ([pscustomobject]@{ OperationText = $directoryComponentsText }) `
        "(?s)DirectoryVersionHashLookupReturnValue:\s*.*?ReturnValue:\s*.*?\`$ref:\s*'Shared\.Components\.OpenAPI\.yaml#/components/schemas/DirectoryVersion'" `
        'BLAKE3 directory hash lookup responses must keep the strict persisted DirectoryVersion schema.'

    foreach ($requiredGraceErrorPart in @(
            'Grace domain error envelope',
            'Authentication challenges and framework authorization',
            'required:',
            '- Error',
            '- EventTime',
            '- CorrelationId',
            '- Properties'
        )) {
        Assert-TextContains $sharedText $requiredGraceErrorPart "GraceError contract is missing '$requiredGraceErrorPart'."
    }

    $directoryPathsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Directory.Paths.OpenAPI.yaml') -Raw
    Assert-TextContains $directoryPathsText 'Blake3Hash: 9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d' `
        'Directory create/save examples must show BLAKE3 alongside SHA-256.'

    Assert-TextContains $sharedText 'distinct from the X-Correlation-Id transport header' 'Body CorrelationId must be documented as distinct from the transport header.'

    $responsesText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Responses.OpenAPI.yaml') -Raw
    Assert-TextContains $responsesText "Shared.Components.OpenAPI.yaml#/components/schemas/GraceError" 'Reusable 400/500 responses must reference GraceError.'
    Assert-TextContains $responsesText "'401':" 'Reusable 401 authentication response must be present.'
    Assert-TextContains $responsesText 'WWW-Authenticate:' 'Reusable 401 response must document the auth challenge header.'
    Assert-TextContains $responsesText "'403':" 'Reusable 403 authorization response must be present.'
    Assert-TextContains $responsesText 'value: Forbidden.' 'Reusable 403 response must stay distinct from GraceError.'

    foreach ($operationId in @('GetDownloadUri', 'GetContentBlockUploadUri', 'GetContentBlockDownloadUri')) {
        $operation = Get-RequiredOpenApiOperation $Operations 'Storage.Paths.OpenAPI.yaml' $operationId
        Assert-OperationTextMatches `
            $operation `
            "(?s)responses:\s*.*?'200':\s*.*?content:\s*.*?text/plain:" `
            "Storage raw URI operation '$operationId' must keep its own 200 response as text/plain."
    }

    $storageComponentsText = Get-Content -LiteralPath (Join-Path $OpenApiRoot 'Storage.Components.OpenAPI.yaml') -Raw
    Assert-TextContains $storageComponentsText 'x-grace-required-one-of:' 'GetDownloadUri must keep the Grace-specific generator compatibility marker for hash proof fields.'
    Assert-OperationTextMatches `
        ([pscustomobject]@{ OperationText = $storageComponentsText }) `
        "(?s)GetDownloadUriParameters:\s*.*?if:\s*.*?not:\s*.*?required:\s*.*?-\s*Sha256Hash\s*.*?then:\s*.*?required:\s*.*?-\s*Blake3Hash" `
        'GetDownloadUriParameters must express the hash proof requirement with standard JSON Schema if/then required clauses.'

    foreach ($operationId in @('CreateApprovalPolicy', 'ApproveApprovalRequest')) {
        $operation = Get-RequiredOpenApiOperation $Operations 'Approval.Paths.OpenAPI.yaml' $operationId
        Assert-OperationTextMatches `
            $operation `
            "(?s)requestBody:\s*.*?content:\s*.*?application/json:\s*.*?examples:" `
            "Approval operation '$operationId' must include an application/json example in its own request body."
    }

    foreach ($operationId in @('CreateWebhookRule', 'TestWebhookRule')) {
        $operation = Get-RequiredOpenApiOperation $Operations 'Webhook.Paths.OpenAPI.yaml' $operationId
        Assert-OperationTextMatches `
            $operation `
            "(?s)requestBody:\s*.*?content:\s*.*?application/json:\s*.*?examples:" `
            "Webhook operation '$operationId' must include an application/json example in its own request body."
    }

    Test-OpenApiBranchReferenceDiffDetails $OpenApiRoot $Operations
    Test-OpenApiBranchHashLookupContract $OpenApiRoot $Operations
    Test-OpenApiOwnerOrganizationRepositoryDirectoryDetails $OpenApiRoot $Operations
}

function Test-OpenApiQuality {
    param([string] $RepoRoot)

    Write-Host '== OpenAPI quality =='
    $openApiRoot = Get-OpenApiRoot $RepoRoot
    $operations = Get-OpenApiOperations $openApiRoot
    $methodDeclarationCount = Get-OpenApiMethodDeclarationCount $openApiRoot

    if ($operations.Count -eq 0) {
        Add-Failure 'No OpenAPI operations were found.'
        return
    }

    if ($operations.Count -ne $methodDeclarationCount) {
        Add-Failure "OpenAPI operation parser scanned $($operations.Count) operations but found $methodDeclarationCount represented HTTP method declarations."
    }

    $missingOperationId = @($operations | Where-Object { [string]::IsNullOrWhiteSpace($_.OperationId) })
    if ($missingOperationId.Count -gt 0) {
        $examples = ($missingOperationId | Select-Object -First 10 | ForEach-Object {
            "$($_.File):$($_.LineNumber) $($_.Method.ToUpperInvariant()) $($_.Path)"
        }) -join '; '
        Add-Pending "OperationId coverage is not yet accepted. Missing operationId values: $($missingOperationId.Count). Examples: $examples"
    }

    $duplicates = @($operations |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_.OperationId) } |
        Group-Object OperationId |
        Where-Object { $_.Count -gt 1 })

    foreach ($duplicate in $duplicates) {
        $locations = ($duplicate.Group | ForEach-Object { "$($_.File):$($_.LineNumber)" }) -join ', '
        Add-Failure "Duplicate operationId '$($duplicate.Name)': $locations"
    }

    $missingTags = @($operations | Where-Object { -not $_.HasTag })
    if ($missingTags.Count -gt 0) {
        $examples = ($missingTags | Select-Object -First 10 | ForEach-Object {
            "$($_.File):$($_.LineNumber) $($_.Method.ToUpperInvariant()) $($_.Path)"
        }) -join '; '
        Add-Pending "Operation tag coverage is not yet accepted. Missing tags: $($missingTags.Count). Examples: $examples"
    }

    $missingResponses = @($operations | Where-Object { -not $_.HasResponses })
    foreach ($operation in $missingResponses) {
        Add-Failure "Missing responses block: $($operation.File):$($operation.LineNumber) $($operation.Method.ToUpperInvariant()) $($operation.Path)"
    }

    $missingErrorResponses = @($operations | Where-Object { -not ($_.Has400 -and $_.Has500) })
    if ($missingErrorResponses.Count -gt 0) {
        $examples = ($missingErrorResponses | Select-Object -First 10 | ForEach-Object {
            "$($_.File):$($_.LineNumber) $($_.Method.ToUpperInvariant()) $($_.Path)"
        }) -join '; '
        Add-Pending "Error response coverage is not yet accepted. Missing 400/500 pairs: $($missingErrorResponses.Count). Examples: $examples"
    }

    Test-OpenApiSharedContractDetails $openApiRoot $operations

    Add-Pass "Scanned $($operations.Count) OpenAPI operations for operationId, tag, response, and header proof scaffolding."
}

function Test-SdkPackageProof {
    param([string] $RepoRoot)

    Write-Host '== SDK package export/import proof =='
    $packageProofPath = Join-Path $RepoRoot 'sdk/package-proof.json'
    if (-not (Test-Path -LiteralPath $packageProofPath -PathType Leaf)) {
        Add-Pending 'SDK package export and import verification is pending. Evidence is missing for package metadata, facade exports, import execution, and generator isolation.'
        return
    }

    Add-Pending "SDK package export/import proof is not accepted yet. A future verifier must validate package metadata, exported facade surface, import execution evidence, and generator isolation before this gate can pass. Placeholder path: $packageProofPath"
}

function Get-RequiredJsonProperty {
    param(
        [object] $Object,
        [string] $PropertyName,
        [string] $Context
    )

    if ($null -eq $Object) {
        Add-Failure "$Context is missing; expected property '$PropertyName'."
        return $null
    }

    $property = $Object.PSObject.Properties[$PropertyName]
    if ($null -eq $property) {
        Add-Failure "$Context is missing required property '$PropertyName'."
        return $null
    }

    return $property.Value
}

function Test-GeneratedSdkMetadataFreshness {
    param(
        [string] $RepoRoot,
        [string] $ProjectionRelativePath,
        [string] $ProjectionSha256
    )

    $failureCountBefore = $script:Failures.Count
    $reportPath = Join-Path $RepoRoot 'sdk/generated/generator-report.json'
    if (-not (Test-Path -LiteralPath $reportPath -PathType Leaf)) {
        Add-Failure "Missing SDK generator report: $reportPath"
    }
    else {
        $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
        $reportProjection = [string] (Get-RequiredJsonProperty $report 'sourceProjection' 'SDK generator report')
        $reportProjectionSha256 = [string] (Get-RequiredJsonProperty $report 'sourceProjectionSha256' 'SDK generator report')

        if ($reportProjection -ne $ProjectionRelativePath) {
            Add-Failure "SDK generator report sourceProjection is stale. Expected $ProjectionRelativePath, actual $reportProjection."
        }

        if ($reportProjectionSha256.ToLowerInvariant() -ne $ProjectionSha256) {
            Add-Failure "SDK generator report sourceProjectionSha256 is stale for $ProjectionRelativePath. Expected $ProjectionSha256, actual $reportProjectionSha256."
        }
    }

    $facadeMetadataFiles = @(
        @{ Path = 'sdk/typescript/grace/src/internal/generated/grace-raw-client-metadata.ts'; SourceHashCount = 2 },
        @{ Path = 'sdk/python/grace-sdk/src/grace_sdk/_generated/grace_raw_client_metadata.py'; SourceHashCount = 2 },
        @{ Path = 'sdk/python/grace-sdk/src/grace_sdk/_generated/__init__.py'; SourceHashCount = 1 },
        @{ Path = 'sdk/rust/grace-sdk/src/generated.rs'; SourceHashCount = 2 },
        @{ Path = 'sdk/dotnet/Grace.Sdk.Harness/Internal/Generated/GraceRawClientMetadata.cs'; SourceHashCount = 2 }
    )

    foreach ($metadataFile in $facadeMetadataFiles) {
        $metadataPath = Join-Path $RepoRoot $metadataFile.Path
        if (-not (Test-Path -LiteralPath $metadataPath -PathType Leaf)) {
            Add-Failure "Missing generated SDK facade metadata: $($metadataFile.Path)"
            continue
        }

        $sourceHashClaims = @([regex]::Matches((Get-Content -LiteralPath $metadataPath -Raw), '(?i)\b[0-9a-f]{64}\b') |
            ForEach-Object { $_.Value.ToLowerInvariant() })
        if ($sourceHashClaims.Count -ne $metadataFile.SourceHashCount) {
            Add-Failure "Generated SDK facade metadata has an unexpected source-hash claim count for $($metadataFile.Path). Expected $($metadataFile.SourceHashCount), actual $($sourceHashClaims.Count)."
            continue
        }

        foreach ($sourceHashClaim in $sourceHashClaims) {
            if ($sourceHashClaim -ne $ProjectionSha256) {
                Add-Failure "Generated SDK facade metadata is stale for $($metadataFile.Path). Expected $ProjectionSha256, actual $sourceHashClaim."
            }
        }
    }

    if ($script:Failures.Count -eq $failureCountBefore) {
        Add-Pass 'SDK generator report and every generated facade metadata source-hash claim match the current OpenAPI projection.'
    }
}

# The 3.1.2 compatibility projection feeds sdk/scripts/generate-sdk-clients.ps1. Every committed SDK metadata hash
# claim must match it, so an OpenAPI change cannot land without regenerating the language-lane metadata.
function Test-GeneratedSdkMetadataProof {
    param([string] $RepoRoot)

    Write-Host '== Generated SDK metadata proof =='
    $projectionRelativePath = 'src/OpenAPI/Grace.OpenAPI.3.1.2.yaml'
    $projectionPath = Join-Path $RepoRoot $projectionRelativePath
    if (-not (Test-Path -LiteralPath $projectionPath -PathType Leaf)) {
        Add-Failure "Generator compatibility projection is missing: $projectionRelativePath"
        return
    }

    Test-GeneratedSdkMetadataFreshness $RepoRoot $projectionRelativePath (Get-FileSha256 $projectionPath)
}

function Test-ProtocolVectorProof {
    param([string] $RepoRoot)

    Write-Host '== Protocol vector proof =='
    $vectorRoot = Join-Path $RepoRoot 'test-vectors/protocol'
    if (-not (Test-Path -LiteralPath $vectorRoot -PathType Container)) {
        Add-Pending 'No protocol vector suite exists; no Tier 3 or Tier 4 protocol parity is accepted by this slice.'
        return
    }

    Add-Pending "Protocol vector proof is not accepted yet. A future verifier must validate vector schema, required coverage, and parity execution results before this gate can pass. Placeholder root: $vectorRoot"
}

$repoRoot = Get-RepoRoot

switch ($Check) {
    'All' {
        Test-OpenApiFreshness $repoRoot
        Test-OpenApiCanonicalVersion $repoRoot
        Test-OpenApiProjections $repoRoot
        Test-OpenApiQuality $repoRoot
        Test-GeneratedSdkMetadataProof $repoRoot
        Test-SdkPackageProof $repoRoot
        Test-ProtocolVectorProof $repoRoot
    }
    'Freshness' { Test-OpenApiFreshness $repoRoot }
    'CanonicalVersion' { Test-OpenApiCanonicalVersion $repoRoot }
    'Projections' { Test-OpenApiProjections $repoRoot }
    'Quality' { Test-OpenApiQuality $repoRoot }
    'GeneratedSdkMetadata' { Test-GeneratedSdkMetadataProof $repoRoot }
    'SdkPackage' { Test-SdkPackageProof $repoRoot }
    'ProtocolVectors' { Test-ProtocolVectorProof $repoRoot }
}

if ($script:Failures.Count -gt 0) {
    Write-Error "OpenAPI proof checks failed: $($script:Failures.Count) failure(s), $($script:Pending.Count) pending gate(s)."
    exit 1
}

if ($script:Pending.Count -gt 0) {
    Write-Host "OpenAPI proof checks completed with $($script:Pending.Count) pending gate(s)."
}
else {
    Write-Host 'OpenAPI proof checks completed with no pending gates.'
}
