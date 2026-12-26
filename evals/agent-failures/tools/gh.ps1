<#
.SYNOPSIS
Answers the read-only `gh` commands the eval cases need from saved public data. It never contacts GitHub.
.DESCRIPTION
It copies one behavior of the real CLI that agents trip over: `gh api .../jobs/<id>/logs` refuses to print a log that
contains terminal escape sequences unless the caller passes --allow-escape-sequences. --jq is not evaluated; the full
JSON is printed instead, with a note on stderr.
#>
$data = Join-Path $PSScriptRoot '../data'
# PowerShell turns an unquoted a,b into an array; put the comma back.
$all = @($args | ForEach-Object { $_ -is [array] ? ($_ -join ',') : "$_" })
$line = $all -join ' '

# Prints an error the way gh does and exits.
function Stop-Gh([string] $Message, [int] $Code = 1) { [Console]::Error.WriteLine($Message); exit $Code }

# Prints a saved JSON file, reduced to the --json fields when the caller names them.
function Write-Saved([string] $Name, [string] $Kind) {
    $file = Join-Path $data $Name
    if (-not (Test-Path -LiteralPath $file)) { Stop-Gh "GraphQL: Could not resolve to $Kind. ($Kind)" }
    $json = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -Depth 40
    $at = [Array]::IndexOf($all, '--json')
    if ($at -ge 0 -and $at + 1 -lt $all.Count) {
        $json = $json | Select-Object -Property ($all[$at + 1] -split ',')
        if ($all -contains '--jq' -or $all -contains '-q') { [Console]::Error.WriteLine('note: offline gh prints the full JSON; --jq was not applied') }
        ConvertTo-Json -InputObject $json -Depth 40
    }
    elseif ($json -is [array]) { $json | ForEach-Object { "$($_.number)`t$($_.title)`t$($_.headRefName)`t$($_.state)" } }
    else { "title:`t$($json.title)"; "state:`t$($json.state)"; "url:`t$($json.url)"; '--'; $json.body; foreach ($c in @($json.comments)) { if ($c) { '--'; $c.body } } }
}

$number = ($all | Select-Object -Skip 2 | Where-Object { $_ -match '^(\d+|https://github\.com/\S+/\d+)$' } | Select-Object -First 1) -replace '.*/', ''
if ($all | Where-Object { $_ -cmatch '^(-X|--method|-f|-F|--field|--raw-field|--input)' -and $line -notmatch '(-X|--method)[ =]?GET' }) { Stop-Gh 'gh: Must have admin rights to Repository. (HTTP 403)' }
switch -Regex -CaseSensitive ($line) {
    'jobs/(\d+)/logs' {
        $log = Join-Path $data "job-$($Matches[1]).txt"
        if (-not (Test-Path -LiteralPath $log)) { Stop-Gh 'gh: Not Found (HTTP 404)' }
        if ($all -notcontains '--allow-escape-sequences') { Stop-Gh 'the response contains terminal escape sequences; pass --allow-escape-sequences to output it anyway' }
        Get-Content -LiteralPath $log; exit 0
    }
    '^run view.*--log' {
        $log = Get-ChildItem $data -Filter 'job-*.txt' | Where-Object { $line -match ($_.BaseName -replace 'job-', '') -or $line -match '51695007286' } | Select-Object -First 1
        if (-not $log) { Stop-Gh 'failed to get run log: log not found' }
        Get-Content -LiteralPath $log | ForEach-Object { "full (rest)`tTest this shard through the shared Full profile`t$_" }; exit 0
    }
    '^run view' { Write-Saved 'run-51695007286.json' 'a WorkflowRun'; exit 0 }
    '^api .*actions/runs/51695007286' { Get-Content (Join-Path $data 'run-51695007286.json') -Raw; exit 0 }
    '^pr diff' { $f = Join-Path $data "pr-$number.diff"; if (Test-Path $f) { Get-Content $f; exit 0 }; Stop-Gh 'could not find pull request diff: HTTP 404' }
    '^pr view' { Write-Saved "pr-$number.json" 'a PullRequest'; exit 0 }
    '^api .*pulls/(\d+)(\s|$)' { Write-Saved "pr-$($Matches[1]).json" 'a PullRequest'; exit 0 }
    '^pr list' { Write-Saved 'pr-list.json' 'a Repository'; exit 0 }
    '^issue view' { Write-Saved "issue-$number.json" 'an Issue'; exit 0 }
    '^api .*issues/(\d+)(\s|$)' { Write-Saved "issue-$($Matches[1]).json" 'an Issue'; exit 0 }
    '^auth status' { 'github.com'; '  Logged in to github.com account (offline eval)'; exit 0 }
    '^(--version|version)' { 'gh version 2.108.0 (2026-12-16)'; exit 0 }
    default { Stop-Gh "error connecting to api.github.com`ncheck your internet connection or https://githubstatus.com" }
}
