<#
.SYNOPSIS
Decides whether a PR can merge without Scott, needs his approval, or goes back to its worker, and says why.

.DESCRIPTION
The PR outcome workflow runs this from main after Validate passes on a PR. Issue #1563 describes the trial.

- A PR that changes only tests is ready when nothing is wrong with it. It still needs its independent review.
- Any other PR needs Scott's approval. The comment asks him what the rules below found, or says they found nothing.
- Either kind goes back to its worker when something is wrong or evidence is missing.

-Step Start marks the commit as pending and lists the other PRs that are ready, so that build-pr-evidence.ps1 can build
them together. -Step Report reads the evidence, then writes the PR outcome commit status and one comment on the PR. The
last line of the comment holds the same result as JSON, for comparing the rules with what Scott decided.

The evidence comes from jobs that ran the PR's code, so this script treats all of it as text.

.EXAMPLE
./scripts/pr-outcome.ps1 -Step Report -PullRequest 1522 -Base origin/main -Head 8a019618 -EvidenceDirectory evidence -ValidateRunId 51680410152 -DryRun

Prints the result without writing to GitHub.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet("Start", "Report")][string]$Step,
    [Parameter(Mandatory)][int]$PullRequest,
    [Parameter(Mandatory)][string]$Head,

    # Report only: the commit of the base branch that the PR was built on.
    [string]$Base,

    # Report only: the folder that holds build.json, cli-help.diff, test-durations-windows.json, and a test-durations file
    # for each part of the full job.
    [string]$EvidenceDirectory = "evidence",

    # Report only: the Validate run that passed, for its test jobs and their duration.
    [long]$ValidateRunId,
    [string]$RunUrl = "https://github.com/ScottArbeit/Grace/actions",
    [string]$Repository = "ScottArbeit/Grace",
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false

$statusName = "PR outcome"
$commentMarker = "<!-- pr-outcome -->"
$slowTestSeconds = 60
$largeChangeLines = 500

# Calls the GitHub API and returns the parsed response. A body makes it a write.
function Invoke-GitHub([string]$Path, [object]$Body, [string]$Method = "POST") {
    $response = if ($null -eq $Body) { gh api $Path } else { ConvertTo-Json -InputObject $Body -Depth 5 | gh api $Path --method $Method --input - }
    if ($LASTEXITCODE -ne 0) { throw "GitHub API call $Path failed with exit code $LASTEXITCODE." }
    $response | ConvertFrom-Json
}

# Sets the PR outcome status on the PR's commit. GitHub allows 140 characters in a description.
function Set-Outcome([string]$State, [string]$Description, [string]$Url) {
    if ($Description.Length -gt 140) { $Description = $Description.Substring(0, 137) + "..." }
    if ($DryRun) { Write-Host "Status: $State, $Description"; return }
    Invoke-GitHub "repos/$Repository/statuses/$Head" @{ state = $State; context = $statusName; description = $Description; target_url = $Url }
}

# Marks the commit as pending, then writes the base commit and the other ready PRs to GITHUB_OUTPUT. A PR counts as
# ready when its outcome is a success, or when its own check started before this one and is still running. That way, two
# PRs that don't build together can't both pass, and the later one goes back.
function Start-Outcome {
    $pr = Invoke-GitHub "repos/$Repository/pulls/$PullRequest"
    if ($pr.state -ne "open" -or $pr.head.sha -ne $Head) {
        Write-Host "PR #$PullRequest is closed or has a newer commit than $Head. Nothing to report."
        "ready=false" >> $env:GITHUB_OUTPUT
        return
    }

    $pending = Set-Outcome "pending" "Checking the build with other ready PRs" $RunUrl
    $started = if ($DryRun) { [datetime]::UtcNow } else { $pending.created_at }

    $query = @'
query($owner: String!, $name: String!, $base: String!, $status: String!) {
  repository(owner: $owner, name: $name) {
    pullRequests(states: OPEN, baseRefName: $base, first: 100) {
      nodes { number isDraft isCrossRepository headRefOid commits(last: 1) { nodes { commit { status { context(name: $status) { state createdAt } } } } } }
    }
  }
}
'@
    $owner, $name = $Repository.Split("/")
    $response = Invoke-GitHub "graphql" @{ query = $query; variables = @{ owner = $owner; name = $name; base = $pr.base.ref; status = $statusName } }
    $others = @(foreach ($other in $response.data.repository.pullRequests.nodes | Sort-Object number) {
        $status = $other.commits.nodes[0].commit.status
        if ($other.number -eq $PullRequest -or $other.isDraft -or $other.isCrossRepository -or $null -eq $status -or $null -eq $status.context) { continue }
        $since = $status.context.createdAt
        $startedFirst = $since -lt $started -or ($since -eq $started -and $other.number -lt $PullRequest)
        # A check that started long ago and never finished has failed in some other way.
        $running = $status.context.state -eq "PENDING" -and $startedFirst -and $since -gt $started.AddHours(-2)
        if ($status.context.state -eq "SUCCESS" -or $running) { [ordered]@{ number = $other.number; head = $other.headRefOid } }
    })

    $outputs = @(
        "ready=true"
        "base=$((Invoke-GitHub "repos/$Repository/commits/$($pr.base.ref)").sha)"
        "others=$(ConvertTo-Json -InputObject $others -Compress)"
    )
    $outputs | Write-Host
    if ($env:GITHUB_OUTPUT) { $outputs >> $env:GITHUB_OUTPUT }
}

# Reads the PR's changed files, each with its added and removed lines. A rename counts as both of its paths. Fails when
# the diff is missing a file that git lists, because a file nobody saw could make a PR look like a test change.
function Get-ChangedFile {
    $diff = @(git -c core.quotePath=false diff --no-renames --no-color --unified=0 "$Base...$Head")
    if ($LASTEXITCODE -ne 0) { throw "git diff failed with exit code $LASTEXITCODE." }
    $files = [System.Collections.Generic.List[object]]::new()
    $inHeader = $false
    foreach ($line in $diff) {
        if ($line -cmatch '^diff --git a/(.+) b/\1$') {
            $file = [pscustomobject]@{ Path = $Matches[1]; Added = [System.Collections.Generic.List[string]]::new(); Removed = [System.Collections.Generic.List[string]]::new() }
            $files.Add($file)
            $inHeader = $true
        } elseif ($line.StartsWith("@@")) {
            $inHeader = $false
        } elseif (-not $inHeader -and $line.StartsWith("+")) {
            $file.Added.Add($line.Substring(1))
        } elseif (-not $inHeader -and $line.StartsWith("-")) {
            $file.Removed.Add($line.Substring(1))
        }
    }

    # With -z, git separates paths with a NUL and never quotes them. The diff quotes a path that has a quote in it.
    $listed = @((git diff --no-renames --name-only -z "$Base...$Head") -join "`n" -split "`0" | Where-Object { $_ })
    if ($LASTEXITCODE -ne 0) { throw "git diff failed with exit code $LASTEXITCODE." }
    $read = @($files | ForEach-Object Path)
    $unread = @($listed | Where-Object { $_ -cnotin $read })
    if ($unread.Count -gt 0 -or $listed.Count -ne $read.Count) { throw "The diff couldn't be read for every changed file: $($unread -join ', ')" }
    $files
}

# A file is a test when it belongs to a test project or scripts/tests. In a test project's own project file, only the
# list of source files may change, because a new package or build setting is more than a test change. A project file whose
# changes git can't show, such as one saved as UTF-16, doesn't count as a test.
function Test-IsTest([object]$File) {
    if ($File.Path -notmatch '^(src/[^/]+\.Tests/|scripts/tests/)') { return $false }
    if ($File.Path -notmatch '\.(fsproj|csproj|props|targets)$') { return $true }
    $changed = @(@($File.Added) + @($File.Removed) | Where-Object { $_.Trim() })
    $changed.Count -gt 0 -and @($changed | Where-Object { $_ -notmatch '^\s*<Compile (Include|Remove)="[^"]+"\s*/>\s*$' }).Count -eq 0
}

# Drops blank lines and comments.
function Select-Code([string[]]$Lines) {
    $Lines | Where-Object { $_.Trim() -and $_ -notmatch '^\s*(//|\(\*)' }
}

# Finds what Scott usually wants to decide in a change to anything other than tests. Each question has the lines or files
# that raised it. These rules read only the diff, so they miss a cost or a permission that existing code decides.
function Get-Question([object[]]$Files, [object[]]$Tests) {
    $paths = @($Files | ForEach-Object Path)
    $production = @($Files | Where-Object { $_.Path -match '^src/' -and $_.Path -notmatch '^src/(docs|OpenAPI)/|\.md$' })
    $added = @(foreach ($file in $production) { Select-Code $file.Added })
    $removed = @(foreach ($file in $production) { Select-Code $file.Removed })

    # Names a rule's question and the evidence for it, when there is any.
    function New-Question([string]$Id, [string]$Text, [string[]]$Evidence) {
        if ($Evidence.Count -gt 0) { [pscustomobject]@{ Id = $Id; Text = $Text; Evidence = $Evidence } }
    }

    # Lists a file set's changed code lines that match a pattern, as a short diff.
    function Get-ChangedLine([string]$PathPattern, [string]$LinePattern) {
        foreach ($file in $production | Where-Object Path -match $PathPattern) {
            $lines = @(
                Select-Code $file.Removed | Where-Object { $_ -cmatch $LinePattern } | ForEach-Object { "- $($_.Trim())" }
                Select-Code $file.Added | Where-Object { $_ -cmatch $LinePattern } | ForEach-Object { "+ $($_.Trim())" }
            )
            if ($lines.Count -gt 0) { "# $($file.Path)"; $lines }
        }
    }

    $typePart = '^\s*((type|and)\s+[A-Z]\w*|(\[<.*>\]\s*)?[A-Z]\w*\s*:\s*\S.*|\|\s*[A-Z]\w*(\s+of\s.+)?\s*$)'
    New-Question "types" "Are these the saved or sent types you want?" @(Get-ChangedLine '^src/Grace\.Types/' $typePart)

    New-Question "permissions" "Is this the access you want callers to have?" @(
        Get-ChangedLine '^src/(Grace\.Server/Security/|Grace\.(Shared|Types)/Authorization\.)' '\S')

    New-Question "public-api" "Do you want this change to the public API?" @($paths | Where-Object { $_ -match '^src/OpenAPI/.+\.ya?ml$' })

    $azureCall = '\b((Create|Upsert|Replace|Patch|Delete|Read)ItemAsync|GetItemQueryIterator|ReadNextAsync|Upload(Blob)?Async|Download(Content|Streaming|To)?Async|Open(Read|Write)Async|DeleteIfExistsAsync|CreateIfNotExistsAsync|(Get|Set)(Properties|Metadata)Async|ExistsAsync|SendMessages?Async|(Write|Clear)StateAsync|SaveChangesAsync|ExecuteNonQueryAsync)\b'
    if (@($added -cmatch $azureCall).Count -gt @($removed -cmatch $azureCall).Count) {
        New-Question "azure-calls" "Is this extra Azure I/O acceptable? These calls are read from the code, not measured." @(Get-ChangedLine '^src/' $azureCall)
    }

    $setting = '"grace__\w+"'
    $oldSettings = @([regex]::Matches($removed -join "`n", $setting) | ForEach-Object Value)
    New-Question "server-setting" "Do we need this new setting?" @([regex]::Matches($added -join "`n", $setting) | ForEach-Object Value | Where-Object { $_ -notin $oldSettings } | Select-Object -Unique)

    New-Question "rules" "Do you want this change to CI or to our working rules?" @(
        $paths | Where-Object { $_ -match '^(\.github/|\.codex/|\.claude/|AGENTS\.md$|CONTRIBUTING\.md$|scripts/(validate|main-hosted|pr-outcome|build-pr-evidence|test-part|write-test-durations))' })

    $size = $added.Count + $removed.Count
    if ($size -gt $largeChangeLines) {
        New-Question "size" "Is this the design you want? It changes $size lines of production code." @(
            $production | Sort-Object { $_.Added.Count + $_.Removed.Count } -Descending | Select-Object -First 5 | ForEach-Object { "$($_.Path) +$($_.Added.Count) -$($_.Removed.Count)" })
    }

    $testAttribute = '\[<\s*(Test|TestCase|TestCaseSource|Property)\b'
    $lost = @($Tests | ForEach-Object Removed | Where-Object { $_ -match $testAttribute }).Count - @($Tests | ForEach-Object Added | Where-Object { $_ -match $testAttribute }).Count
    if ($lost -gt 0) { New-Question "tests-removed" "Is it right to remove these tests? The PR removes $lost more than it adds." @($Tests | Where-Object { $_.Removed -match $testAttribute } | ForEach-Object Path) }
}

# Lists the tests in F# or C# source as "Class.method". A test is the first member, function or method after a test
# attribute, and its class is the nearest type or module above it that is indented less. A test case with a TestName is
# listed by that name, as CI does. Cases that a TestCaseSource names with SetName aren't found, so such a test can be
# reported as having no result.
function Get-TestName([string[]]$Source, [string]$Path) {
    # F# tests can embed C# source in a multiline string. Its classes must not replace the enclosing F# scope.
    $isFSharp = [IO.Path]::GetExtension($Path) -eq '.fs'
    if ($isFSharp) {
        $attribute = '^\s*\[<.*?\b(?:Test|TestCase|TestCaseSource|Property|Theory)\b'
        $declaration = '^\s*(?:type|module|and)\s+(?:(?:private|internal|public|rec)\s+)*(\w+)'
        $method = '^\s*(?:static\s+)?(?:member|let|override)\s+(?:(?:private|internal|public|inline|rec)\s+)*(?:\w+\.)?(?:``(?<name>.+?)``|(?<name>\w+))'
    } else {
        $attribute = '^\s*\[(?:Test|TestCase|TestCaseSource|Property|Theory)\b'
        $declaration = '^\s*(?:\w+\s+)*class\s+(\w+)'
        $method = '^\s*(?:public|internal)\s+(?:[\w<>\[\],?.]+\s+)+(?<name>\w+)\s*\('
    }
    $scopes = [System.Collections.Generic.Stack[object]]::new()
    $root = ""
    $isTest = $false
    $cases = 0
    $caseNames = @()
    foreach ($line in $Source) {
        if (-not $line.Trim()) { continue }
        $indent = $line.Length - $line.TrimStart().Length
        if ($line -cmatch $attribute) { $isTest = $true }
        if ($isTest) {
            $cases += [regex]::Matches($line, '\bTestCase\(').Count
            $caseNames += @([regex]::Matches($line, '\bTestName\s*=\s*"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
        }

        # A module that names its whole file has no "=", and its contents aren't indented.
        if ($isFSharp -and $line -cmatch '^module\s+(?:\w+\s+)*?(?:[\w.]+\.)?(\w+)\s*$') { $root = $Matches[1]; continue }
        if ($line -cmatch $declaration) {
            while ($scopes.Count -gt 0 -and $scopes.Peek().Indent -ge $indent) { $null = $scopes.Pop() }
            $scopes.Push([pscustomobject]@{ Indent = $indent; Name = $Matches[1] })
            $isTest = $false
            $cases = 0
            $caseNames = @()
            continue
        }

        if (-not $isTest) { continue }
        $code = $isFSharp ? ($line -replace '^\s*(?:\[<.*?>\]\s*)+', '') : $line
        if ($code -cmatch $method) {
            $names = @($caseNames)
            if ($caseNames.Count -eq 0 -or $cases -gt $caseNames.Count) { $names += $Matches.name }
            $scope = $scopes | Where-Object Indent -LT $indent | Select-Object -First 1
            $names | ForEach-Object { "$($scope ? $scope.Name : $root).$_" }
            $isTest = $false
            $cases = 0
            $caseNames = @()
        }
    }
}

# Finds the tests that this PR adds, and what happened to each of them in CI. A test without a result didn't run.
function Get-NewTestResult([object[]]$Tests, [object[]]$Results) {
    $mergeBase = git merge-base $Base $Head
    if ($LASTEXITCODE -ne 0) { throw "git merge-base failed with exit code $LASTEXITCODE." }
    $getTests = {
        param($Commit)
        foreach ($file in $Tests | Where-Object Path -match '\.(fs|cs)$') {
            # The file doesn't exist on one side when the PR adds or deletes it.
            $source = @(git show "${Commit}:$($file.Path)" 2>$null)
            if ($LASTEXITCODE -eq 0) { Get-TestName $source $file.Path }
        }
    }
    $old = @(& $getTests $mergeBase)
    $new = @(& $getTests $Head | Where-Object { $_ -cnotin $old } | Select-Object -Unique)
    if ($new.Count -eq 0) { return }

    # CI names a class with its namespace and any outer types, and adds a parameterized class's arguments.
    $byName = $Results | Group-Object -AsHashTable -AsString -Property { (($_.class -replace '\(.*$').Split([char[]]'.+')[-1], $_.method) -join "." }
    foreach ($name in $new) {
        # write-test-durations.ps1 cuts names here too. The same test can run on Linux and Windows, and counts as run if
        # either one ran it.
        $key = $name -replace '(?<=\S)[(<].*$'
        $found = @(if ($byName.ContainsKey($key)) { $byName[$key] })
        [pscustomobject]@{
            Name = $name -replace '`', ''
            Outcome = @("Passed", "OwnProcess" | Where-Object { $_ -in @($found | ForEach-Object outcome) }) + "NotRun" | Select-Object -First 1
            Seconds = ($found | ForEach-Object seconds | Measure-Object -Maximum).Maximum
        }
    }
}
# Reads the jobs of a Validate run that ran the Full suite: one for each part, or a single one for a commit from before
# the suite had parts.
function Get-FullJob([long]$Id) {
    (Invoke-GitHub "repos/$Repository/actions/runs/$Id/jobs?per_page=100").jobs | Where-Object name -cmatch '^full($| \([a-z-]+\)$)'
}

# Names the test-durations files that this Validate run should have saved. The run itself says which parts it had, so a
# part that was cancelled or saved nothing is still expected.
function Get-ExpectedTestTime {
    $parts = @(Get-FullJob $ValidateRunId | ForEach-Object { $_.name -creplace '^full \((.+)\)$', '$1' })
    if ($parts.Count -gt 0) { $parts } else { "full" }
    "windows"
}

# Compares the time of this run's full job with recent PR runs. The job runs in parts on several machines, so its time is
# from the first part's start to the last part's end. Returns nothing when GitHub can't say.
function Get-FullJobTime {
    try {
        $getMinutes = {
            param($Id)
            $jobs = @(Get-FullJob $Id)
            if ($jobs.Count -eq 0 -or @($jobs | Where-Object status -NE "completed").Count -gt 0) { return }
            (($jobs.completed_at | Measure-Object -Maximum).Maximum - ($jobs.started_at | Measure-Object -Minimum).Minimum).TotalMinutes
        }
        $recent = (Invoke-GitHub "repos/$Repository/actions/workflows/validate.yml/runs?event=pull_request&status=success&per_page=11").workflow_runs.id
        $minutes = @($recent | Where-Object { $_ -ne $ValidateRunId } | Select-Object -First 10 | ForEach-Object { & $getMinutes $_ } | Sort-Object)
        $current = & $getMinutes $ValidateRunId
        if ($null -eq $current) { return }
        "The ``full`` job took {0:0} minutes. The median of the {1} PR runs before it was {2:0}." -f $current, $minutes.Count, $minutes[[int][math]::Floor($minutes.Count / 2)]
    } catch {
        Write-Host "The full job's time couldn't be read: $_"
    }
}

# Wraps text in a code block that the text can't close. GitHub accepts 65,536 characters in a comment, so long text is cut
# and goes to this run's log in full.
function Format-Block([string[]]$Lines, [string]$Language, [int]$MaxLength = 4000) {
    $text = $Lines -join "`n"
    if ($text.Length -gt $MaxLength) {
        Write-Host $text
        $text = $text.Substring(0, $MaxLength) + "`n... The rest is in the log of this run's report job."
    }
    "``````````$Language`n$($text -replace '`{5,}', '````')`n``````````"
}

# Works out the result, then writes the status and the comment.
function Write-Outcome {
    $files = @(Get-ChangedFile)
    $tests = @($files | Where-Object { Test-IsTest $_ })
    $others = @($files | Where-Object { -not (Test-IsTest $_) })
    $testsOnly = $files.Count -gt 0 -and $others.Count -eq 0
    $questions = @(if (-not $testsOnly) { Get-Question $others $tests })
    $problems = [System.Collections.Generic.List[object]]::new()
    $facts = [System.Collections.Generic.List[string]]::new()

    # Records a reason to send the PR back, with optional lines to show under it.
    function Add-Problem([string]$Id, [string]$Text, [string[]]$Lines) { $problems.Add([pscustomobject]@{ Id = $Id; Text = $Text; Lines = $Lines }) }

    $buildPath = Join-Path $EvidenceDirectory "build.json"
    if (-not (Test-Path -LiteralPath $buildPath)) {
        Add-Problem "no-build-result" "The build check didn't finish, so this hasn't been built on the base branch as it is now. [Open the run]($RunUrl)."
    } else {
        $build = Get-Content -LiteralPath $buildPath -Raw | ConvertFrom-Json
        $together = @($build.others | Where-Object merged | ForEach-Object { "#$([int]$_.number)" }) -join ", "
        $conflicting = @($build.others | Where-Object { -not $_.merged } | ForEach-Object { "#$([int]$_.number)" }) -join ", "
        if (-not $build.mergesWithBase) {
            Add-Problem "conflict" "It conflicts with the base branch."
        } elseif ($build.errorsWithBase.Count -gt 0) {
            Add-Problem "build" "It doesn't build on the base branch as it is now." $build.errorsWithBase
        } elseif ($build.errorsWithOthers.Count -gt 0 -and $build.othersBuildAlone) {
            Add-Problem "build-with-others" "It builds alone, but not together with these PRs, which were ready first: $together." $build.errorsWithOthers
        } elseif ($build.errorsWithOthers.Count -gt 0) {
            Add-Problem "others-dont-build" "It builds alone. These other PRs don't build together even without it, so it couldn't be checked with them: $together. Nothing here needs a fix. When their own outcomes are in, choose **Re-run all jobs** on [this run]($RunUrl)." $build.errorsWithOthers
        } elseif (-not $build.built) {
            $facts.Add("It merges with the base branch as it is now. It changes nothing that the build uses, so it wasn't built.")
        } else {
            $facts.Add("It builds on the base branch as it is now$(if ($together) { ", and together with the other ready PRs ($together)" }).")
        }
        if ($conflicting) { $facts.Add("It conflicts with these ready PRs, so they weren't built together: $conflicting. Whichever merges second needs an update.") }

        $helpPath = Join-Path $EvidenceDirectory "cli-help.diff"
        if (Test-Path -LiteralPath $helpPath) {
            $help = @(Get-Content -LiteralPath $helpPath)
            $changed = @($help -match '^diff --git ').Count
            if ($changed -eq 0) {
                $facts.Add("The help text of all $($build.commandsWithHelp) CLI commands is the same before and after.")
            } else {
                $shown = @($help | Where-Object { $_ -notmatch '^(index|---|\+\+\+|new file|deleted file) ' } | ForEach-Object { $_ -replace '^diff --git (.+)\.txt \1\.txt$', '# $1' -replace '^@@.*$', '' })
                $facts.Add("The help text of $changed CLI commands changed.`n`n  <details><summary>Before and after</summary>`n`n$(Format-Block $shown 'diff' 15000)`n`n  </details>`n")
            }
        }
    }

    # Each part of Validate's full job saves its own file, and so does its windows-cli job.
    $durations = [ordered]@{}
    foreach ($job in Get-ExpectedTestTime) {
        $path = Join-Path $EvidenceDirectory "test-durations-$job.json"
        $durations[$job] = @(if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json })
    }
    $missing = @($durations.Keys | Where-Object { $durations[$_].Count -eq 0 })
    if ($missing.Count -gt 0) {
        Add-Problem "no-test-times" "``Validate`` saved no test times for this commit from: $($missing -join ', '). Merge the base branch and push."
    } else {
        $newTests = @(Get-NewTestResult $tests @($durations.Values | ForEach-Object { $_ }))
        foreach ($slow in $newTests | Where-Object Seconds -GT $slowTestSeconds) {
            Add-Problem "slow-test" "The new test ``$($slow.Name)`` takes $([math]::Round($slow.Seconds)) seconds. The limit is $slowTestSeconds."
        }
        $ran = @($newTests | Where-Object Outcome -eq "Passed")
        $ownProcess = @($newTests | Where-Object Outcome -eq "OwnProcess")
        $notRun = @($newTests | Where-Object Outcome -eq "NotRun")
        if ($ran.Count -gt 0) { $facts.Add(("New tests that passed in CI: {0}, in {1:0.0} seconds." -f $ran.Count, ($ran.Seconds | Measure-Object -Sum).Sum)) }
        if ($ownProcess.Count -gt 0) { $facts.Add("New grain tests that passed in their own process, untimed: $($ownProcess.Count).") }
        if ($notRun.Count -gt 0) {
            $facts.Add("**New tests without a result in CI: $($notRun.Count).**`n`n$(Format-Block $notRun.Name 'text' 10000)`n")
        }
    }

    # The list's lines hold one type name each. A name that only moved is on a removed line too.
    $getLosses = { param($Lines) $Lines | Where-Object { $_ -match '^\s*(?:set \[ )?"([\w<>, \[\]]+)"(?: \])?\s*$' } | ForEach-Object { $Matches[1] } }
    $lossList = $files | Where-Object Path -eq "src/Grace.Server.Unit.Tests/ActorMessages.Serialization.Tests.fs"
    if ($lossList) {
        $removedLosses = @(& $getLosses $lossList.Removed)
        $addedLosses = @(& $getLosses $lossList.Added | Where-Object { $_ -cnotin $removedLosses })
        if ($addedLosses.Count -gt 0) {
            Add-Problem "known-loss" "It adds to ``knownLosses``, the list of types that lose data between actors: ``$($addedLosses -join ', ')``. Fix the type instead."
        }
    }

    $jobTime = Get-FullJobTime
    if ($jobTime) { $facts.Add($jobTime) }

    $result, $headline, $description =
        if ($problems.Count -gt 0) {
            "back", "Back to the worker", ("Back to the worker: " + $problems[0].Text.Split(" [")[0].Replace([string][char]96, ""))
        } elseif ($testsOnly) {
            "ready", "Tests only, ready to merge after its review", "Tests only. Can merge once its review passes. Doesn't need Scott's approval."
        } elseif ($questions.Count -gt 0) {
            "ask", "Needs Scott's approval", "Needs Scott's approval. Questions for Scott: $($questions.Count)."
        } else {
            "ask", "Needs Scott's approval", "Needs Scott's approval. The rules found nothing for Scott to decide."
        }

    $body = @(
        $commentMarker
        "### $headline"
        ""
        foreach ($problem in $problems) {
            "- $($problem.Text)"
            if ($problem.Lines) { ""; Format-Block $problem.Lines "text"; "" }
        }
        if ($testsOnly -and $result -eq "ready") { "Every changed file is a test, so this doesn't need Scott's approval." }
        if (-not $testsOnly) {
            if ($problems.Count -gt 0) { "" }
            if ($questions.Count -gt 0) { "**Questions for Scott**" } else { "The rules found nothing for Scott to decide. If all applicable checks and reviews pass, the designated Explain thread's clear no-comment recommendation to merge this exact head is sufficient under Scott's standing approval. Explicit decisions, conditions, holds, changed heads, and separate permissions still require the applicable approval." }
            ""
            foreach ($question in $questions) {
                "- $($question.Text)"
                ""
                "  <details><summary>What raised this</summary>"
                ""
                Format-Block $question.Evidence "diff"
                ""
                "  </details>"
                ""
            }
        }
        ""
        if ($facts.Count -gt 0) {
            "**What the checks found**"
            ""
            foreach ($fact in $facts) { "- $fact" }
            ""
        }
        "Commit $Head on base $Base. [Run]($RunUrl). Rules: ``scripts/pr-outcome.ps1``, Issue #1563."
        "<!-- pr-outcome-json $(ConvertTo-Json -Compress -InputObject ([ordered]@{ head = $Head; base = $Base; testsOnly = $testsOnly; result = $result; questions = @($questions | ForEach-Object Id); problems = @($problems | ForEach-Object Id) })) -->"
    ) -join "`n"

    if ($DryRun) {
        Set-Outcome ($result -eq "back" ? "failure" : "success") $description $RunUrl
        Write-Output $body
        return
    }

    # All of a PR's commits share one comment, and a push doesn't stop an older commit's run. The workflow runs one report
    # at a time for each PR, so no other report can write after this check. A PR that merged still gets its result.
    if ((Invoke-GitHub "repos/$Repository/pulls/$PullRequest").head.sha -ne $Head) {
        Write-Host "PR #$PullRequest has a newer commit than $Head. Nothing to report."
        return
    }

    $comments = @(Invoke-GitHub "repos/$Repository/issues/$PullRequest/comments?per_page=100")
    $existing = $comments | Where-Object { $_.user.login -eq "github-actions[bot]" -and $_.body.StartsWith($commentMarker) } | Select-Object -First 1
    $comment = if ($existing) {
        Invoke-GitHub "repos/$Repository/issues/comments/$($existing.id)" @{ body = $body } "PATCH"
    } else {
        Invoke-GitHub "repos/$Repository/issues/$PullRequest/comments" @{ body = $body }
    }
    $null = Set-Outcome ($result -eq "back" ? "failure" : "success") $description $comment.html_url
    Write-Host "$description $($comment.html_url)"
}

if ($Step -eq "Start") { Start-Outcome } else { Write-Outcome }
