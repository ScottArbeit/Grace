[CmdletBinding()]
param([Parameter(Mandatory)][string]$ResultsDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Resolve one VSTest path component at a time. Never follow a link out of this run.
function Get-ResultItem([string]$ParentPath, [string]$Name) {
    if ($Name -cnotmatch '\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z') { throw "Invalid result path." }
    $item = Get-Item -Force -LiteralPath (Join-Path $ParentPath $Name)
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked result." }
    return $item
}

# Only the passing baseline's own ResultFile qualifies. The explicit reviewer test uses the same filename pattern.
function Get-BaselineAttachment {
    if ((Get-Item -LiteralPath $ResultsDirectory).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Linked results directory."
    }
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    foreach ($file in Get-ChildItem -LiteralPath $ResultsDirectory -File -Filter '*.trx') {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked TRX." }
        $reader = [Xml.XmlReader]::Create($file.FullName, $settings)
        try {
            $doc = [Xml.XmlDocument]::new()
            $doc.Load($reader)
        } finally {
            $reader.Dispose()
        }
        $ns = [Xml.XmlNamespaceManager]::new($doc.NameTable)
        $ns.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
        $query = "/t:TestRun/t:TestDefinitions/t:UnitTest[t:TestMethod[@className='Grace.Server.Tests.VisibilityServer' and @name='ThreeUserPublicBaseline']]"
        foreach ($test in $doc.SelectNodes($query, $ns)) {
            if ($test.TestMethod.codeBase -cnotmatch '(?:^|[\\/])Grace\.Server\.Tests\.dll\z') { throw "Wrong assembly." }
            $id = [guid]::Parse($test.id)
            $results = $doc.SelectNodes("/t:TestRun/t:Results/t:UnitTestResult[@testId='$id']", $ns)
            if ($results.Count -ne 1 -or $results[0].outcome -cne 'Passed') { throw "Missing or failed baseline." }
            $result = $results[0]
            $execution = [guid]::Parse($result.executionId)
            $files = $result.SelectNodes('t:ResultFiles/t:ResultFile', $ns)
            if ($files.Count -ne 1 -or $test.Execution.id -ne $execution.ToString()) { throw "Ambiguous attachment." }
            $parts = $files[0].path -split '[\\/]'
            if ($parts.Count -ne 2 -or $parts[0] -cne $result.computerName) { throw "Wrong result path." }
            if ($parts[1] -cnotmatch '\Avisibility-baseline-[0-9a-f-]{36}\.json\z') { throw "Wrong attachment." }
            $parent = $ResultsDirectory
            foreach ($segment in @($doc.TestRun.TestSettings.Deployment.runDeploymentRoot, 'In', $execution.ToString(), $parts[0])) {
                $parent = (Get-ResultItem $parent $segment).FullName
            }
            Get-ResultItem $parent $parts[1]
        }
    }
}

# Main may still be labelled Private. Retain only its public flag and the reader's explicitly public sibling IDs.
function Get-ReaderPhase([System.Text.Json.JsonElement]$Phase, [bool]$AfterSave) {
    $rows = @($Phase.EnumerateArray() | Where-Object { $_.GetProperty('Seat').GetString() -ceq 'reader' })
    if ($rows.Count -ne 1) { throw "Expected one reader." }
    $row = $rows[0]
    $control = $row.GetProperty('PublicControl')
    if ($control.GetProperty('Visibility').GetString() -cne 'Public') { throw "Expected public control." }
    $diff = $row.GetProperty('Diff')
    $added = $diff.GetProperty('AddedPath').GetString()
    if ($diff.GetProperty('CurrentDirectoryId').GetGuid() -ne $control.GetProperty('DirectoryId').GetGuid() -or
        $diff.GetProperty('HasDifferences').GetBoolean() -ne $AfterSave -or
        ($AfterSave -and $added -cne 'control.bin') -or (-not $AfterSave -and $null -ne $added)) {
        throw "Inconsistent reader Diff."
    }
    return [ordered]@{
        Seat = 'reader'
        MainExplicitlyPublic = $row.GetProperty('MainExplicitlyPublic').GetBoolean()
        BranchId = $control.GetProperty('BranchId').GetGuid()
        LatestReferenceId = $control.GetProperty('LatestReferenceId').GetGuid()
        DirectoryId = $control.GetProperty('DirectoryId').GetGuid()
        InitialDirectoryId = $diff.GetProperty('InitialDirectoryId').GetGuid()
        HasDifferences = $diff.GetProperty('HasDifferences').GetBoolean()
    }
}

$attachments = @(Get-BaselineAttachment)
if ($attachments.Count -ne 1) { throw "Expected one attachment." }
$file = $attachments[0]
$options = [System.Text.Json.JsonDocumentOptions]::new()
$options.AllowDuplicateProperties = $false
$document = [System.Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($file.FullName), $options)
try {
    $root = $document.RootElement
    $repository = $root.GetProperty('RepositoryId').GetGuid()
    $before = Get-ReaderPhase $root.GetProperty('BeforePublicSave') $false
    $after = Get-ReaderPhase $root.GetProperty('AfterPublicSave') $true
    $watch = $root.GetProperty('ReaderWatch')
    $download = $root.GetProperty('ReaderDownload')
    if ($file.Name -cne "visibility-baseline-$repository.json" -or
        $before.BranchId -ne $after.BranchId -or $before.DirectoryId -eq $after.DirectoryId -or
        $before.InitialDirectoryId -ne $before.DirectoryId -or $after.InitialDirectoryId -ne $before.DirectoryId -or
        $watch.GetProperty('RepositoryId').GetGuid() -ne $repository -or
        $watch.GetProperty('BranchId').GetGuid() -ne $after.BranchId -or
        $watch.GetProperty('ReferenceType').GetString() -cne 'ReferenceType.Save' -or
        $watch.GetProperty('ReferenceId').GetGuid() -ne $after.LatestReferenceId -or
        $watch.GetProperty('DirectoryId').GetGuid() -ne $after.DirectoryId -or
        $download.GetProperty('ReferenceId').GetGuid() -ne $after.LatestReferenceId -or
        $download.GetProperty('DirectoryId').GetGuid() -ne $after.DirectoryId -or
        $download.GetProperty('ByteCount').GetInt32() -ne 16 -or
        $download.GetProperty('Sha256').GetString() -cnotmatch '\A[0-9a-fA-F]{64}\z') {
        throw "Inconsistent public Save."
    }

    # Build new objects from typed values. Never copy input objects, arbitrary text, or file paths.
    $json = [ordered]@{
        RepositoryId = $repository
        BeforePublicSave = $before
        AfterPublicSave = $after
        ReaderWatch = @{ ReferenceId = $watch.GetProperty('ReferenceId').GetGuid() }
        ReaderDownload = @{
            ByteCount = $download.GetProperty('ByteCount').GetInt32()
            Sha256 = $download.GetProperty('Sha256').GetString()
        }
    } | ConvertTo-Json -Depth 4
} finally {
    $document.Dispose()
}

$path = Join-Path $env:RUNNER_TEMP 'visibility-reader.json'
$stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
try {
    $stream.Write([Text.Encoding]::UTF8.GetBytes($json))
} finally {
    $stream.Dispose()
}
