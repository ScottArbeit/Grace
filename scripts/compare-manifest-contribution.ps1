#Requires -Version 7.6
<#
.SYNOPSIS
Finds the manifests in one Repository whose stored holder count doesn't match their holders.
.DESCRIPTION
Requires GRACE_SERVER_URI and a SystemAdmin GRACE_TOKEN. The comparison only reads. It compares each manifest counter
with its DirectoryVersion relationships plus its Library holders, and rechecks a difference once at the end of its page.
A repeated difference calls for a diagnosis. It isn't permission to repair anything. Diagnose one manifest with
diagnose-manifest-contribution.ps1. The comparison can't find a manifest that has relationships but no counter.

Counters whose stored count is zero are compared too. A manifest keeps its counter after its last holder is removed, so
a Repository with many removed manifests needs more reads. Each one usually takes one relationship read.

Grace Server refuses a deleted Repository with HTTP 400. It can't tell a RepositoryId that doesn't exist from a
Repository without manifest counters. Both give a report with no manifests, whose Outcome is still allMatch. The command
calls that inconclusive, asks you to check the Repository ID, and exits with code 2.

Exit codes:
0  Every manifest counter matches.
2  The run finished, and some manifests need a diagnosis, or it found no manifest counters to compare.
3  The run ended early. The saved report has the results that finished and the reason.
4  The command failed, and OutputPath is unchanged. This includes a response that is incomplete or contradicts itself.
.PARAMETER RepositoryId
The Repository to compare.
.PARAMETER CountersPerPage
The most counters in one page. Differences are rechecked at the end of each page.
.PARAMETER RelationshipsPerPage
The most relationships in one read. A manifest with more takes more reads.
.PARAMETER MaximumReads
The most comparison reads in the whole run: counter pages, counter rereads, relationship pages and Library control reads.
The run ends early when it reaches this limit. Before the comparison starts, Grace Server checks permission and whether
the Repository is deleted. Those checks don't count toward this limit or appear in the report's Reads. The deletion check
asks the Repository once when the server has no cached answer.
.PARAMETER OutputPath
The JSON file to write. An existing file is replaced.
.EXAMPLE
./scripts/compare-manifest-contribution.ps1 -RepositoryId $repositoryId -CountersPerPage 100 -RelationshipsPerPage 1000 -MaximumReads 5000 -OutputPath ./comparison.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $RepositoryId,
    [Parameter(Mandatory)][ValidateRange(1, 5000)][int] $CountersPerPage,
    [Parameter(Mandatory)][ValidateRange(1, 5000)][int] $RelationshipsPerPage,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int] $MaximumReads,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $OutputPath
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Reports whether a value is text with something in it.
function Test-Text {
    param([object] $Value)

    return $Value -is [string] -and -not [string]::IsNullOrWhiteSpace($Value)
}

# Reports whether a value is a whole number that isn't negative.
function Test-Count {
    param([object] $Value)

    return $Value -is [long] -and $Value -ge 0
}

# Throws the reason that a report can't be used, unless the condition holds.
function Assert-Report {
    param([bool] $Condition, [string] $Reason)

    if (-not $Condition) { throw $Reason }
}

# Requires an object that has every named field. A field may still be null.
function Assert-Field {
    param([object] $InputObject, [string] $Owner, [string[]] $Name)

    Assert-Report ($InputObject -is [Management.Automation.PSCustomObject]) "$Owner isn't an object."
    foreach ($field in $Name) {
        Assert-Report ($null -ne $InputObject.PSObject.Properties[$field]) "$Owner has no $field."
    }
}

# Checks a UTC time and returns it with all nine fractional digits, so two times compare in text order.
function ConvertTo-SortableTime {
    param([object] $Value, [string] $Name)

    $parsed = [DateTimeOffset]::MinValue
    Assert-Report ($Value -is [string] -and $Value -cmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?Z\z' -and
        [DateTimeOffset]::TryParse($Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref] $parsed)) `
        "$Name isn't a UTC time."
    $parts = $Value.TrimEnd('Z').Split('.')
    return $parts[0] + '.' + ($parts.Length -eq 2 ? $parts[1] : '').PadRight(9, '0')
}

# Checks one manifest's fields against its outcome, and adds the reads that outcome needs to the totals.
function Assert-ManifestResult {
    param([object] $Manifest, [long] $RelationshipsPerPage, [hashtable] $Needed)

    Assert-Field $Manifest 'A manifest' @('StoragePoolId', 'ManifestAddress', 'LogicalSize', 'Revision', 'StoredCount',
        'LibraryHolders', 'Relationships', 'Outcome', 'Reason')
    foreach ($name in @('StoragePoolId', 'ManifestAddress')) { Assert-Report (Test-Text $Manifest.$name) "A manifest's $name isn't text." }
    foreach ($name in @('LogicalSize', 'Revision', 'StoredCount')) { Assert-Report (Test-Count $Manifest.$name) "A manifest's $name isn't a count." }
    foreach ($name in @('LibraryHolders', 'Relationships')) {
        Assert-Report ($null -eq $Manifest.$name -or (Test-Count $Manifest.$name)) "A manifest's $name isn't a count or null."
    }

    $outcome = $Manifest.Outcome
    Assert-Report ($outcome -is [string] -and $outcome -in @('matches', 'repeatableMismatch', 'uncertain', 'pending', 'incomplete')) `
        "A manifest's Outcome is unknown."
    $needsReason = $outcome -notin @('matches', 'repeatableMismatch')
    Assert-Report ($needsReason ? (Test-Text $Manifest.Reason) : ($null -eq $Manifest.Reason)) "A manifest's Reason doesn't fit its Outcome."

    # Null means unknown, never zero.
    $holdersKnown = $null -ne $Manifest.LibraryHolders
    $relationshipsKnown = $null -ne $Manifest.Relationships
    $bothKnown = $holdersKnown -and $relationshipsKnown
    $agrees = $bothKnown -and [decimal] $Manifest.StoredCount -eq [decimal] $Manifest.LibraryHolders + [decimal] $Manifest.Relationships
    $fits = switch ($outcome) {
        'matches' { $agrees }
        'repeatableMismatch' { $bothKnown -and -not $agrees }
        'uncertain' { -not $relationshipsKnown -or ($bothKnown -and -not $agrees) }
        'pending' { $bothKnown }
        'incomplete' { $true }
    }
    Assert-Report $fits "A manifest's counts don't fit its Outcome."

    # With a known Library subtotal, only a read that didn't finish leaves a manifest incomplete.
    if ($outcome -eq 'incomplete' -and $holdersKnown) { $Needed.EarlyStop = $true }
    if ($outcome -ne 'matches') { $Needed.FollowUp++ }

    # Only a recheck gives these outcomes. It rereads the counter, then the relationships unless the Revision changed.
    $rechecked = $outcome -in @('repeatableMismatch', 'uncertain', 'pending') -or ($outcome -eq 'incomplete' -and $relationshipsKnown)
    if ($rechecked) { $Needed.CounterRereads++ }
    if ($rechecked -and $relationshipsKnown -and $outcome -ne 'incomplete') { $Needed.LibraryControls = 1 }

    if ($relationshipsKnown) {
        $pages = [Math]::Max(1, [Math]::Ceiling([decimal] $Manifest.Relationships / $RelationshipsPerPage))
        $Needed.RelationshipPages += $pages
        if ($rechecked) { $Needed.RelationshipPages += $outcome -eq 'repeatableMismatch' ? $pages : 1 }
    }
    elseif ($rechecked) {
        $Needed.RelationshipPages++
    }
}

# Checks every field of a report against the request and the other fields, and throws the first problem. Each rule holds
# for every report the comparison can produce, including one that ended early.
function Assert-ComparisonReport {
    param([object] $Report, [guid] $RepositoryId, [hashtable] $Limits)

    Assert-Field $Report 'The report' @('SchemaVersion', 'RepositoryId', 'StartedAt', 'FinishedAt', 'CountersPerPage',
        'RelationshipsPerPage', 'MaximumReads', 'Outcome', 'Stopped', 'Reads', 'Manifests')
    Assert-Report ($Report.SchemaVersion -is [string] -and $Report.SchemaVersion -ceq 'grace.manifest-holder-comparison.v1') 'SchemaVersion is unknown.'

    $reported = [guid]::Empty
    Assert-Report ($Report.RepositoryId -is [string] -and [guid]::TryParse($Report.RepositoryId, [ref] $reported) -and
        $reported -eq $RepositoryId) "RepositoryId isn't the requested one."
    foreach ($name in @('CountersPerPage', 'RelationshipsPerPage', 'MaximumReads')) {
        Assert-Report ($Report.$name -is [long] -and $Report.$name -eq $Limits[$name]) "$name isn't the requested limit."
    }

    $startedAt = ConvertTo-SortableTime $Report.StartedAt 'StartedAt'
    $finishedAt = ConvertTo-SortableTime $Report.FinishedAt 'FinishedAt'
    Assert-Report ([string]::CompareOrdinal($startedAt, $finishedAt) -le 0) 'FinishedAt is before StartedAt.'

    $reads = $Report.Reads
    $readNames = @('CounterPages', 'CounterRereads', 'RelationshipPages', 'LibraryControls')
    Assert-Field $reads 'Reads' $readNames
    $total = [decimal] 0
    foreach ($name in $readNames) {
        Assert-Report (Test-Count $reads.$name) "Reads.$name isn't a count."
        $total += $reads.$name
    }
    Assert-Report ($total -le $Limits.MaximumReads) 'Reads exceed MaximumReads.'

    Assert-Report ($Report.Manifests -is [array]) "Manifests isn't a list."
    $needed = @{ FollowUp = 0; EarlyStop = $false; CounterRereads = 0; LibraryControls = 0; RelationshipPages = [decimal] 0 }
    foreach ($manifest in $Report.Manifests) { Assert-ManifestResult $manifest $Limits.RelationshipsPerPage $needed }

    $count = $Report.Manifests.Count
    Assert-Report ($count -le [decimal] $reads.CounterPages * $Limits.CountersPerPage) "Reads.CounterPages doesn't cover the manifests."
    Assert-Report ($reads.RelationshipPages -ge $needed.RelationshipPages) "Reads.RelationshipPages doesn't cover the relationships."
    Assert-Report ($reads.CounterRereads -ge $needed.CounterRereads -and $reads.CounterRereads -le $count) "Reads.CounterRereads doesn't fit the manifests."
    Assert-Report ($reads.LibraryControls -ge $needed.LibraryControls -and $reads.LibraryControls -le $reads.CounterPages -and
        $reads.LibraryControls -le $reads.CounterRereads) "Reads.LibraryControls doesn't fit the rechecks."

    Assert-Report ($Report.Outcome -is [string] -and $Report.Outcome -in @('allMatch', 'needsFollowUp', 'stoppedEarly')) 'Outcome is unknown.'
    if ($Report.Outcome -eq 'stoppedEarly') {
        Assert-Report (Test-Text $Report.Stopped) 'The run ended early without a reason.'
    }
    else {
        Assert-Report ($null -eq $Report.Stopped -and -not $needed.EarlyStop) 'The Outcome hides that the run ended early.'
        Assert-Report ($reads.CounterPages -gt 0) 'The run finished without reading a counter page.'
        Assert-Report (($Report.Outcome -eq 'allMatch') -eq ($needed.FollowUp -eq 0)) "The Outcome doesn't fit the manifests."
    }
}

# Parses a response and returns the report, or throws unless it is complete, consistent and answers this request.
function ConvertTo-ComparisonReport {
    param([string] $Json, [guid] $RepositoryId, [hashtable] $Limits)

    try {
        # Without -DateKind, times would lose digits and other text that looks like a time would stop being text.
        try { $report = $Json | ConvertFrom-Json -NoEnumerate -DateKind String }
        catch { throw "It isn't valid JSON." }

        Assert-ComparisonReport $report $RepositoryId $Limits
        return $report
    }
    catch {
        throw "Grace Server did not return a usable comparison report. $($_.Exception.Message)"
    }
}

# Requests one comparison, saves the report, tells the operator what to do next, and returns the exit code.
function Invoke-ManifestContributionComparison {
    param([hashtable] $BoundParameters)

    $repository = [guid]::Empty
    if (-not [guid]::TryParse($BoundParameters.RepositoryId, [ref] $repository) -or $repository -eq [guid]::Empty) {
        throw 'RepositoryId must be a non-empty GUID.'
    }

    $serverUri = $null
    if (-not [uri]::TryCreate($env:GRACE_SERVER_URI, [UriKind]::Absolute, [ref] $serverUri) -or
        $serverUri.Scheme -notin @('http', 'https')) {
        throw 'GRACE_SERVER_URI must contain the Grace Server HTTP(S) base URI.'
    }
    if ([string]::IsNullOrWhiteSpace($env:GRACE_TOKEN)) { throw 'GRACE_TOKEN must contain a SystemAdmin bearer token.' }

    $destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BoundParameters.OutputPath)
    $parent = [IO.Path]::GetDirectoryName($destination)
    if (-not [IO.Directory]::Exists($parent) -or [IO.Directory]::Exists($destination)) {
        throw 'OutputPath must name a file in an existing directory.'
    }

    $body = @{
        RepositoryId = $repository.ToString()
        CountersPerPage = $BoundParameters.CountersPerPage
        RelationshipsPerPage = $BoundParameters.RelationshipsPerPage
        MaximumReads = $BoundParameters.MaximumReads
    } | ConvertTo-Json -Compress

    $response = Invoke-WebRequest -Uri ([uri]::new($serverUri, '/admin/manifest-contribution/compare')) -Method Post `
        -Headers @{ Authorization = "Bearer $($env:GRACE_TOKEN)" } -ContentType 'application/json' -Body $body -SkipHttpErrorCheck
    if ($response.StatusCode -ne 200) {
        throw "Grace Server returned HTTP $($response.StatusCode) for the manifest contribution comparison."
    }

    $report = ConvertTo-ComparisonReport -Json $response.Content -RepositoryId $repository -Limits $BoundParameters
    $temporary = Join-Path $parent ".$([IO.Path]::GetFileName($destination)).$([guid]::NewGuid().ToString('N')).tmp"

    try {
        [IO.File]::WriteAllText($temporary, $response.Content, [Text.UTF8Encoding]::new($false))
        Move-Item -LiteralPath $temporary -Destination $destination -Force
    }
    finally {
        if ([IO.File]::Exists($temporary)) { Remove-Item -LiteralPath $temporary -Force }
    }

    $followUp = @($report.Manifests | Where-Object Outcome -ne 'matches').Count
    Write-Host "Saved the comparison of $($report.Manifests.Count) manifest counters to '$destination'."

    if ($followUp -gt 0) {
        Write-Host "$followUp of them don't match or couldn't be settled. Diagnose each one with diagnose-manifest-contribution.ps1 and its RepositoryId, StoragePoolId and ManifestAddress."
    }

    switch ($report.Outcome) {
        'allMatch' {
            if ($report.Manifests.Count -gt 0) { return 0 }
            Write-Host 'No manifest counters were found, so the comparison is inconclusive. Check the Repository ID. The Repository has none, or may not exist.'
            return 2
        }
        'needsFollowUp' { return 2 }
        'stoppedEarly' {
            [Console]::Error.WriteLine("The comparison ended early, so the report is partial. $($report.Stopped)")
            return 3
        }
    }
}

try {
    exit (Invoke-ManifestContributionComparison -BoundParameters $PSBoundParameters)
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 4
}
