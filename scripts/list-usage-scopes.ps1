#Requires -Version 7.6
<#
.SYNOPSIS
Lists the Repositories of every Owner, or of the Owners you name, and saves the list as one report.
.DESCRIPTION
Requires GRACE_SERVER_URI and a SystemAdmin GRACE_TOKEN. The command only reads. It asks Grace Server for one page at a
time and saves the report only after it has read every page.

The report compares nothing and has no sizes. Every Repository in it is notCompared, with the reason. Run
compare-manifest-contribution.ps1 to compare one Repository that isn't deleted. The comparison refuses a deleted
Repository, whose content Grace may still be keeping.

The pages are separate reads, so a Repository created or deleted during the run may or may not show that change. A
permanent deletion removes a Repository's IDs from its saved record. The report counts those records in
ErasedRepositories, whichever Owners you select, and can't name them.

Exit codes:
0  Every page was read.
2  Every page was read, but there were no Repositories, or an Owner you named has none.
4  The command failed, and OutputPath is unchanged. This includes a failed page and reaching MaximumPages.
.PARAMETER OwnerId
The Owners whose Repositories to list.
.PARAMETER AllOwners
Lists the Repositories of every Owner.
.PARAMETER RepositoriesPerPage
The most Repository records in one page.
.PARAMETER MaximumPages
The most pages to read. A page can have fewer records than RepositoriesPerPage, even none, so allow extra pages.
.PARAMETER OutputPath
The JSON file to write. An existing file is replaced.
.EXAMPLE
./scripts/list-usage-scopes.ps1 -AllOwners -RepositoriesPerPage 100 -MaximumPages 50 -OutputPath ./usage-scopes.json
.EXAMPLE
./scripts/list-usage-scopes.ps1 -OwnerId $firstOwnerId, $secondOwnerId -RepositoriesPerPage 100 -MaximumPages 50 -OutputPath ./usage-scopes.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, ParameterSetName = 'Owners')][guid[]] $OwnerId,
    [Parameter(Mandatory, ParameterSetName = 'AllOwners')][switch] $AllOwners,
    [Parameter(Mandatory)][ValidateRange(1, 1000)][int] $RepositoriesPerPage,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int] $MaximumPages,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $OutputPath
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Throws the reason that a page can't be used, unless the condition holds.
function Assert-Page {
    param([bool] $Condition, [string] $Reason)

    if (-not $Condition) { throw $Reason }
}

# Requires an object that has every named field. A field may still be null.
function Assert-Field {
    param([object] $InputObject, [string] $Owner, [string[]] $Name)

    Assert-Page ($InputObject -is [Management.Automation.PSCustomObject]) "$Owner isn't an object."
    foreach ($field in $Name) {
        Assert-Page ($null -ne $InputObject.PSObject.Properties[$field]) "$Owner has no $field."
    }
}

# Requires a UTC time.
function Assert-Time {
    param([object] $Value, [string] $Name)

    $parsed = [DateTimeOffset]::MinValue
    Assert-Page ($Value -is [string] -and $Value -cmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?Z\z' -and
        [DateTimeOffset]::TryParse($Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref] $parsed)) `
        "$Name isn't a UTC time."
}

# Parses one page and throws the first problem that would make the listing wrong. $Seen has the Repositories of earlier
# pages, and $Selected has the named Owners, or is empty for every Owner.
function ConvertTo-UsageScopePage {
    param([string] $Json, [int] $RepositoriesPerPage, [Collections.Generic.HashSet[guid]] $Seen, [guid[]] $Selected)

    # Without -DateKind, times would lose digits.
    try { $page = $Json | ConvertFrom-Json -NoEnumerate -DateKind String }
    catch { throw "It isn't valid JSON." }

    Assert-Field $page 'The page' @('SchemaVersion', 'ReadAt', 'Repositories', 'ErasedRepositories', 'ContinuationToken')
    Assert-Page ($page.SchemaVersion -is [string] -and $page.SchemaVersion -ceq 'grace.usage-scope-page.v1') 'SchemaVersion is unknown.'
    Assert-Time $page.ReadAt 'ReadAt'
    Assert-Page ($page.Repositories -is [array]) "Repositories isn't a list."
    Assert-Page ($page.ErasedRepositories -is [long] -and $page.ErasedRepositories -ge 0) "ErasedRepositories isn't a count."
    Assert-Page ($page.Repositories.Count + $page.ErasedRepositories -le $RepositoriesPerPage) 'It has more records than one page can hold.'
    Assert-Page ($null -eq $page.ContinuationToken -or
        ($page.ContinuationToken -is [string] -and -not [string]::IsNullOrWhiteSpace($page.ContinuationToken))) `
        "ContinuationToken isn't text or null."

    foreach ($repository in $page.Repositories) {
        Assert-Field $repository 'A Repository' @('Scope', 'DeletedAt')
        Assert-Field $repository.Scope 'A Scope' @('OwnerId', 'OrganizationId', 'RepositoryId')
        $ids = @{}
        foreach ($name in 'OwnerId', 'OrganizationId', 'RepositoryId') {
            $id = [guid]::Empty
            Assert-Page ($repository.Scope.$name -is [string] -and [guid]::TryParse($repository.Scope.$name, [ref] $id) -and
                $id -ne [guid]::Empty) "A Scope's $name isn't a non-empty GUID."
            $ids[$name] = $id
        }
        if ($null -ne $repository.DeletedAt) { Assert-Time $repository.DeletedAt 'DeletedAt' }
        Assert-Page ($Selected.Count -eq 0 -or $ids.OwnerId -in $Selected) "Owner $($ids.OwnerId) wasn't selected."
        Assert-Page $Seen.Add($ids.RepositoryId) "Repository $($ids.RepositoryId) is listed twice."
    }

    return $page
}

# Reads every page, saves the report, tells the operator what it doesn't cover, and returns the exit code.
function Invoke-UsageScopeListing {
    param([guid[]] $Selected, [int] $RepositoriesPerPage, [int] $MaximumPages, [string] $OutputPath)

    if ($Selected -contains [guid]::Empty) { throw 'OwnerId must be a non-empty GUID.' }

    $serverUri = $null
    if (-not [uri]::TryCreate($env:GRACE_SERVER_URI, [UriKind]::Absolute, [ref] $serverUri) -or
        $serverUri.Scheme -notin @('http', 'https')) {
        throw 'GRACE_SERVER_URI must contain the Grace Server HTTP(S) base URI.'
    }
    if ([string]::IsNullOrWhiteSpace($env:GRACE_TOKEN)) { throw 'GRACE_TOKEN must contain a SystemAdmin bearer token.' }

    $destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
    $parent = [IO.Path]::GetDirectoryName($destination)
    if (-not [IO.Directory]::Exists($parent) -or [IO.Directory]::Exists($destination)) {
        throw 'OutputPath must name a file in an existing directory.'
    }

    $request = @{ RepositoriesPerPage = $RepositoriesPerPage; ContinuationToken = $null }
    if ($Selected.Count -gt 0) { $request.OwnerIds = @($Selected | ForEach-Object ToString) } else { $request.AllOwners = $true }

    $pages = [Collections.Generic.List[object]]::new()
    $seen = [Collections.Generic.HashSet[guid]]::new()
    do {
        if ($pages.Count -eq $MaximumPages) { throw "The listing has more than $MaximumPages pages. Raise MaximumPages and run it again." }

        $number = $pages.Count + 1
        $response = Invoke-WebRequest -Uri ([uri]::new($serverUri, '/admin/usage/scopes/list')) -Method Post `
            -Headers @{ Authorization = "Bearer $($env:GRACE_TOKEN)" } -ContentType 'application/json' `
            -Body ($request | ConvertTo-Json -Compress) -SkipHttpErrorCheck
        if ($response.StatusCode -ne 200) { throw "Grace Server returned HTTP $($response.StatusCode) for page $number of the listing." }

        try { $page = ConvertTo-UsageScopePage $response.Content $RepositoriesPerPage $seen $Selected }
        catch { throw "Grace Server did not return a usable page $number. $($_.Exception.Message)" }

        $pages.Add($page)
        $request.ContinuationToken = $page.ContinuationToken
    } while ($null -ne $page.ContinuationToken)

    $repositories = @($pages | ForEach-Object { $_.Repositories } | ForEach-Object {
        [ordered] @{
            Scope = $_.Scope
            DeletedAt = $_.DeletedAt
            Comparison = 'notCompared'
            Reason = $null -eq $_.DeletedAt ?
                'This command only lists Repositories. Compare this one with compare-manifest-contribution.ps1.' :
                'The Repository is deleted, and the comparison refuses deleted Repositories. Its content may still be kept.'
        }
    })
    $listedOwners = @($repositories | ForEach-Object { [guid] $_.Scope.OwnerId })
    $missing = @($Selected | Where-Object { $_ -notin $listedOwners } | Select-Object -Unique | ForEach-Object ToString)
    $erased = [long] ($pages | Measure-Object -Property ErasedRepositories -Sum).Sum
    $report = [ordered] @{
        SchemaVersion = 'grace.usage-scope-report.v1'
        AllOwners = $Selected.Count -eq 0
        OwnerIds = @($Selected | ForEach-Object ToString)
        FirstPageReadAt = $pages[0].ReadAt
        LastPageReadAt = $pages[-1].ReadAt
        Pages = $pages.Count
        ErasedRepositories = $erased
        OwnersWithoutRepositories = $missing
        Repositories = $repositories
    }
    $temporary = Join-Path $parent ".$([IO.Path]::GetFileName($destination)).$([guid]::NewGuid().ToString('N')).tmp"

    try {
        [IO.File]::WriteAllText($temporary, ($report | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
        Move-Item -LiteralPath $temporary -Destination $destination -Force
    }
    finally {
        if ([IO.File]::Exists($temporary)) { Remove-Item -LiteralPath $temporary -Force }
    }

    $deleted = @($repositories | Where-Object { $null -ne $_.DeletedAt }).Count
    Write-Host "Saved $($repositories.Count) Repositories, $deleted of them deleted, to '$destination'. None of them is compared."
    if ($erased -gt 0) { Write-Host "$erased more records belonged to permanently deleted Repositories and no longer name them." }
    if ($repositories.Count -eq 0) { Write-Host 'The listing found no Repositories. Check the server and the Owner IDs.' }
    if ($missing.Count -gt 0) { Write-Host "These Owners have no Repositories, or don't exist: $($missing -join ', ')." }

    return ($repositories.Count -eq 0 -or $missing.Count -gt 0) ? 2 : 0
}

try {
    exit (Invoke-UsageScopeListing -Selected @($OwnerId | Where-Object { $null -ne $_ }) -RepositoriesPerPage $RepositoriesPerPage -MaximumPages $MaximumPages -OutputPath $OutputPath)
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 4
}
