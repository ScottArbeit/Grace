#Requires -Version 7.6
<#
.SYNOPSIS
Tests how compare-manifest-contribution.ps1 fails, without a server.
.DESCRIPTION
The ways the command could mislead an operator, listed before it was written or changed:
it sends a request with a bad RepositoryId or limit, or without a server address or token;
it hides a connection failure;
it saves a truncated response, another Repository's report, or a report whose outcome it doesn't know;
it saves a report that is missing any field, or has a count, time, limit or read total of the wrong kind;
it saves a report for other limits, or one whose times, reads, manifests, reasons and outcome contradict each other;
it reports success when it found nothing to compare, which is also what a mistyped RepositoryId gives;
it rejects a report the comparison can really produce, which ManifestHolderComparison.Server.Tests.fs checks;
it replaces the earlier report, or leaves a temporary file, when it fails;
it prints the token.
ManifestHolderComparison.Server.Tests.fs runs the command against the route's own handler for the other outcomes.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$scriptPath = Join-Path $PSScriptRoot '..' 'compare-manifest-contribution.ps1'
$repositoryId = '11111111-1111-1111-1111-111111111111'

# Replaces the web request in a child process with one saved answer, then runs the command.
$wrapper = @'
param([string] $ScriptPath, [string] $Mode, [string] $RepositoryId, [string] $ResponsePath, [string] $OutputPath)

function global:Invoke-WebRequest {
    if ($Mode -eq 'Transport') { throw 'Focused connection failure.' }
    return [pscustomobject] @{ StatusCode = ($Mode -eq 'ServerError' ? 500 : 200); Content = [IO.File]::ReadAllText($ResponsePath) }
}

if ($Mode -eq 'FileWrite') { function global:Move-Item { throw 'Focused file replacement failure.' } }

& $ScriptPath -RepositoryId $RepositoryId -CountersPerPage 10 -RelationshipsPerPage 10 -MaximumReads 10 -OutputPath $OutputPath
exit $LASTEXITCODE
'@

# Builds a report with one match and one repeated mismatch, applies one change to it, and returns its JSON. The first page
# takes one counter page, one relationship page for A, and two relationship pages, a counter reread and a Library control
# read for B.
function New-Response {
    param([scriptblock] $Change = {})

    $report = [ordered] @{
        SchemaVersion = 'grace.manifest-holder-comparison.v1'; RepositoryId = $repositoryId
        StartedAt = '2026-12-24T10:00:00.123456789Z'; FinishedAt = '2026-12-24T10:00:01Z'
        CountersPerPage = 10; RelationshipsPerPage = 10; MaximumReads = 10; Outcome = 'needsFollowUp'; Stopped = $null
        Reads = [ordered] @{ CounterPages = 1; CounterRereads = 1; RelationshipPages = 3; LibraryControls = 1 }
        Manifests = @(
            [ordered] @{ StoragePoolId = 'pool'; ManifestAddress = 'A'; LogicalSize = 5; Revision = 2; StoredCount = 2
                LibraryHolders = 0; Relationships = 2; Outcome = 'matches'; Reason = $null }
            [ordered] @{ StoragePoolId = 'pool'; ManifestAddress = 'B'; LogicalSize = 5; Revision = 3; StoredCount = 3
                LibraryHolders = 1; Relationships = 1; Outcome = 'repeatableMismatch'; Reason = $null }
        )
    }
    $a, $b = $report.Manifests
    . $Change
    return $report | ConvertTo-Json -Depth 5 -Compress
}

# Changes that turn the report above into another kind of valid report.
$onlyMatch = { $report.Manifests = @($a); $report.Outcome = 'allMatch'; $report.Reads = @{ CounterPages = 1; CounterRereads = 0; RelationshipPages = 1; LibraryControls = 0 } }
$noManifests = { . $onlyMatch; $report.Manifests = @(); $report.Reads.RelationshipPages = 0 }
$early = { $report.Outcome = 'stoppedEarly'; $report.Stopped = 'Canceled.' }
$uncertain = { $b.Outcome = 'uncertain'; $b.Reason = 'Changed.' }

$valid = New-Response

# Every invalid response must exit 4 and give this reason, which shows that the intended check caught it.
$invalid = @(
    , @('empty body', '', "isn't an object")
    , @('null', 'null', "isn't an object")
    , @('text', '"A"', "isn't an object")
    , @('not JSON', '<html>', "isn't valid JSON")
    , @('truncated', $valid.Substring(0, $valid.Length - 5), "isn't valid JSON")
    , @('array around the report', "[$valid]", "isn't an object")

    foreach ($name in 'SchemaVersion', 'RepositoryId', 'StartedAt', 'FinishedAt', 'CountersPerPage', 'RelationshipsPerPage', 'MaximumReads', 'Outcome', 'Stopped', 'Reads', 'Manifests') {
        , @("no $name", (New-Response { $report.Remove($name) }), "The report has no $name.")
    }
    foreach ($name in 'CounterPages', 'CounterRereads', 'RelationshipPages', 'LibraryControls') {
        , @("no Reads.$name", (New-Response { $report.Reads.Remove($name) }), "Reads has no $name.")
        , @("null Reads.$name", (New-Response { $report.Reads[$name] = $null }), "Reads.$name isn't a count.")
        , @("negative Reads.$name", (New-Response { $report.Reads[$name] = -1 }), "Reads.$name isn't a count.")
        , @("Reads.$name is text", (New-Response { $report.Reads[$name] = '1' }), "Reads.$name isn't a count.")
        , @("Reads.$name is a fraction", (New-Response { $report.Reads[$name] = 1.5 }), "Reads.$name isn't a count.")
    }
    foreach ($name in 'StoragePoolId', 'ManifestAddress', 'LogicalSize', 'Revision', 'StoredCount', 'LibraryHolders', 'Relationships', 'Outcome', 'Reason') {
        , @("manifest without $name", (New-Response { $b.Remove($name) }), "A manifest has no $name.")
    }
    foreach ($name in 'LogicalSize', 'Revision', 'StoredCount') {
        , @("manifest with null $name", (New-Response { $b[$name] = $null }), "A manifest's $name isn't a count.")
        , @("manifest with negative $name", (New-Response { $b[$name] = -1 }), "A manifest's $name isn't a count.")
    }
    foreach ($name in 'LibraryHolders', 'Relationships') {
        , @("manifest with negative $name", (New-Response { $b[$name] = -1 }), "A manifest's $name isn't a count or null.")
        , @("manifest with $name as text", (New-Response { $b[$name] = '1' }), "A manifest's $name isn't a count or null.")
        , @("mismatch with unknown $name", (New-Response { $b[$name] = $null }), "counts don't fit its Outcome")
        , @("match with unknown $name", (New-Response { $a[$name] = $null }), "counts don't fit its Outcome")
    }
    foreach ($name in 'CountersPerPage', 'RelationshipsPerPage', 'MaximumReads') {
        , @("other $name", (New-Response { $report[$name] = 11 }), "$name isn't the requested limit.")
        , @("$name is text", (New-Response { $report[$name] = '10' }), "$name isn't the requested limit.")
    }
    foreach ($name in 'StartedAt', 'FinishedAt') {
        foreach ($time in $null, '', '2026-12-24', '2026-13-24T10:00:00Z', '2026-12-24T10:00:00+01:00', 1) {
            , @("$name is '$time'", (New-Response { $report[$name] = $time }), "$name isn't a UTC time.")
        }
    }
    , @('times reversed by one nanosecond', (New-Response { $report.FinishedAt = '2026-12-24T10:00:00.123456788Z' }), 'FinishedAt is before StartedAt')

    , @('other SchemaVersion', (New-Response { $report.SchemaVersion = 'grace.manifest-holder-comparison.v9' }), 'SchemaVersion is unknown')
    , @('SchemaVersion is a list', (New-Response { $report.SchemaVersion = @($report.SchemaVersion) }), 'SchemaVersion is unknown')
    , @('RepositoryId is not a GUID', (New-Response { $report.RepositoryId = 'A' }), "RepositoryId isn't the requested one")
    , @('RepositoryId is a list', (New-Response { $report.RepositoryId = @($report.RepositoryId) }), "RepositoryId isn't the requested one")
    , @('other RepositoryId', (New-Response { $report.RepositoryId = '22222222-1111-1111-1111-111111111111' }), "RepositoryId isn't the requested one")
    , @('unknown Outcome', (New-Response { $report.Outcome = 'unheard' }), 'Outcome is unknown')
    , @('Outcome is a list', (New-Response { $report.Outcome = @('needsFollowUp') }), 'Outcome is unknown')
    , @('null Reads', (New-Response { $report.Reads = $null }), "Reads isn't an object")
    , @('null Manifests', (New-Response { $report.Manifests = $null }), "Manifests isn't a list")
    , @('Manifests is an object', (New-Response { $report.Manifests = $a }), "Manifests isn't a list")
    , @('null manifest', (New-Response { $report.Manifests = @($null) }), "A manifest isn't an object")
    , @('manifest is text', (New-Response { $report.Manifests = @('A') }), "A manifest isn't an object")
    , @('blank ManifestAddress', (New-Response { $b.ManifestAddress = ' ' }), "ManifestAddress isn't text")
    , @('null StoragePoolId', (New-Response { $b.StoragePoolId = $null }), "StoragePoolId isn't text")
    , @('unknown manifest Outcome', (New-Response { $b.Outcome = 'unheard' }), "A manifest's Outcome is unknown")

    , @('match whose counts differ', (New-Response { $a.StoredCount = 3 }), "counts don't fit its Outcome")
    , @('mismatch whose counts agree', (New-Response { $b.StoredCount = 2 }), "counts don't fit its Outcome")
    , @('uncertain whose counts agree', (New-Response { . $uncertain; $b.StoredCount = 2 }), "counts don't fit its Outcome")
    , @('pending without relationships', (New-Response { $b.Outcome = 'pending'; $b.Reason = 'Running.'; $b.Relationships = $null }), "counts don't fit its Outcome")
    , @('match with a reason', (New-Response { $a.Reason = 'Why.' }), "Reason doesn't fit")
    , @('mismatch with a reason', (New-Response { $b.Reason = 'Why.' }), "Reason doesn't fit")
    , @('uncertain without a reason', (New-Response { $b.Outcome = 'uncertain' }), "Reason doesn't fit")

    , @('more reads than the limit', (New-Response { $report.Reads.RelationshipPages = 8 }), 'Reads exceed MaximumReads')
    , @('read total that overflows', (New-Response { $report.Reads.CounterPages = $report.Reads.RelationshipPages = [long]::MaxValue }), 'Reads exceed MaximumReads')
    , @('manifests without a counter page', (New-Response { $report.Reads.CounterPages = 0 }), "CounterPages doesn't cover")
    , @('more manifests than the pages hold', (New-Response { . $onlyMatch; $report.Manifests = @($a) * 11 }), "CounterPages doesn't cover")
    , @('unread relationships', (New-Response { $report.Reads.RelationshipPages = 2 }), "RelationshipPages doesn't cover")
    , @('too few pages for many relationships', (New-Response { $a.StoredCount = $a.Relationships = 11 }), "RelationshipPages doesn't cover")
    , @('mismatch without a reread', (New-Response { $report.Reads.CounterRereads = 0 }), "CounterRereads doesn't fit")
    , @('more rereads than manifests', (New-Response { $report.Reads.CounterRereads = 3 }), "CounterRereads doesn't fit")
    , @('mismatch without a Library control read', (New-Response { $report.Reads.LibraryControls = 0 }), "LibraryControls doesn't fit")
    , @('more Library control reads than pages', (New-Response { $report.Reads.LibraryControls = 2 }), "LibraryControls doesn't fit")

    , @('allMatch with a mismatch', (New-Response { $report.Outcome = 'allMatch' }), "Outcome doesn't fit the manifests")
    , @('needsFollowUp without a difference', (New-Response { . $onlyMatch; $report.Outcome = 'needsFollowUp' }), "Outcome doesn't fit the manifests")
    , @('allMatch that stopped', (New-Response { . $onlyMatch; $report.Stopped = 'Canceled.' }), 'hides that the run ended early')
    , @('needsFollowUp that stopped', (New-Response { $report.Stopped = 'Canceled.' }), 'hides that the run ended early')
    , @('unfinished read in a finished run', (New-Response { $b.Outcome = 'incomplete'; $b.Reason = 'Failed.'; $b.Relationships = $null }), 'hides that the run ended early')
    , @('finished run without a page', (New-Response { . $noManifests; $report.Reads.CounterPages = 0 }), 'without reading a counter page')
    foreach ($reason in $null, ' ', @{ a = 1 }) {
        , @("early stop with reason '$reason'", (New-Response { . $early; $report.Stopped = $reason }), 'ended early without a reason')
    }
)

$cases = @(
    @{ Name = 'bad RepositoryId'; Id = 'not-a-guid'; Exit = 4; Message = 'RepositoryId must be a non-empty GUID' }
    @{ Name = 'empty RepositoryId'; Id = [guid]::Empty.ToString(); Exit = 4; Message = 'RepositoryId must be a non-empty GUID' }
    @{ Name = 'no server'; ServerUri = ' '; Exit = 4; Message = 'GRACE_SERVER_URI' }
    @{ Name = 'no token'; Token = ' '; Exit = 4; Message = 'GRACE_TOKEN' }
    @{ Name = 'connection failure'; Mode = 'Transport'; Exit = 4; Message = 'Focused connection failure' }
    @{ Name = 'server error'; Mode = 'ServerError'; Exit = 4; Message = 'HTTP 500' }
    @{ Name = 'file replacement'; Mode = 'FileWrite'; Exit = 4; Message = 'Focused file replacement failure' }
    foreach ($entry in $invalid) { @{ Name = $entry[0]; Response = $entry[1]; Exit = 4; Message = $entry[2] } }
    # A limit outside its range never reaches the server.
    foreach ($limits in @('0', '10', '10'), @('5001', '10', '10'), @('10', '0', '10'), @('10', '5001', '10'), @('10', '10', '0')) {
        @{ Name = "limits $limits"; Limits = $limits; Exit = 1; Message = 'Cannot validate argument' }
    }
    # The same stand-in succeeds with complete reports, so the failures above come from what each case changed.
    @{ Name = 'complete match'; Response = New-Response $onlyMatch; Exit = 0; Saved = $true; Message = 'Saved the comparison of 1 ' }
    @{ Name = 'no manifests'; Response = New-Response $noManifests; Exit = 2; Saved = $true; Message = 'inconclusive. Check the Repository ID' }
    @{ Name = 'complete follow-up'; Exit = 2; Saved = $true; Message = '1 of them' }
    @{ Name = 'complete early stop'; Response = New-Response $early; Exit = 3; Saved = $true; Message = 'Canceled.' }
    @{ Name = 'canceled before any read'; Response = New-Response { . $noManifests; . $early; $report.Reads.CounterPages = 0 }; Exit = 3; Saved = $true; Message = 'Canceled.' }
    @{ Name = 'equal times'; Response = New-Response { $report.FinishedAt = $report.StartedAt }; Exit = 2; Saved = $true; Message = '1 of them' }
    @{ Name = 'text that looks like a time'; Response = New-Response { $b.ManifestAddress = '2026-12-24T10:00:00Z' }; Exit = 2; Saved = $true; Message = '1 of them' }
)

$directory = Join-Path ([IO.Path]::GetTempPath()) "grace-comparison-$([guid]::NewGuid().ToString('N'))"
[IO.Directory]::CreateDirectory($directory) | Out-Null

try {
    $wrapperPath = Join-Path $directory 'wrapper.ps1'
    [IO.File]::WriteAllText($wrapperPath, $wrapper)
    $pwsh = (Get-Process -Id $PID).Path

    # Each case has its own directory and process, so a few can run at once.
    $failures = @($cases | ForEach-Object -ThrottleLimit 4 -Parallel {
        $case = $_
        $token = 'focused-system-admin-token'
        $caseDirectory = [IO.Directory]::CreateDirectory((Join-Path $using:directory ([guid]::NewGuid().ToString('N')))).FullName
        $reports = [IO.Directory]::CreateDirectory((Join-Path $caseDirectory 'reports')).FullName
        $responsePath = Join-Path $caseDirectory 'response.json'
        $outputPath = Join-Path $reports 'report.json'
        $response = $case.ContainsKey('Response') ? $case.Response : $using:valid
        [IO.File]::WriteAllText($responsePath, $response)
        [IO.File]::WriteAllText($outputPath, 'earlier report')

        $arguments = if ($case.ContainsKey('Limits')) {
            @($using:scriptPath, '-RepositoryId', $using:repositoryId, '-CountersPerPage', $case.Limits[0],
                '-RelationshipsPerPage', $case.Limits[1], '-MaximumReads', $case.Limits[2], '-OutputPath', $outputPath)
        }
        else {
            @($using:wrapperPath, $using:scriptPath, ($case.Mode ?? 'Respond'), ($case.Id ?? $using:repositoryId), $responsePath, $outputPath)
        }

        $start = [Diagnostics.ProcessStartInfo]::new($using:pwsh)
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.Environment['GRACE_SERVER_URI'] = $case.ServerUri ?? 'https://comparison.invalid'
        $start.Environment['GRACE_TOKEN'] = $case.Token ?? $token
        foreach ($argument in @('-NoProfile', '-NonInteractive', '-File') + $arguments) { $start.ArgumentList.Add($argument) }
        $process = [Diagnostics.Process]::Start($start)
        $standardError = $process.StandardError.ReadToEndAsync()
        $text = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        $text += $standardError.Result

        if ($process.ExitCode -ne $case.Exit) { "$($case.Name): expected exit $($case.Exit), got $($process.ExitCode). $text" }
        if (-not $text.Contains($case.Message)) { "$($case.Name): expected '$($case.Message)', got: $text" }
        if ($text.Contains($token)) { "$($case.Name): printed the token." }
        $expected = $case.ContainsKey('Saved') ? $response : 'earlier report'
        if ([IO.File]::ReadAllText($outputPath) -cne $expected) { "$($case.Name): the saved file is wrong." }
        if (@(Get-ChildItem -LiteralPath $reports -Force).Count -ne 1) { "$($case.Name): left a temporary file." }
    })

    if ($failures.Count -gt 0) { throw "$($failures.Count) checks failed:`n$($failures -join "`n")" }
}
finally {
    Remove-Item -LiteralPath $directory -Recurse -Force
}

Write-Output "compare-manifest-contribution.ps1 passed $($cases.Count) focused cases."
