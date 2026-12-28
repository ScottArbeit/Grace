[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [string]$Checkout,
    [string]$PullRequestHead
)
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Formats seconds the same way on every machine, whatever its culture.
function Format-Seconds([long]$Ticks, [string]$Format = "0.0") {
    ([timespan]$Ticks).TotalSeconds.ToString($Format, [cultureinfo]::InvariantCulture)
}

# Reads a TRX time as UTC ticks. Returns null when it is missing, unreadable, or a default such as year 1.
function Get-TrxTime([System.Xml.XmlElement]$Element, [string]$Attribute) {
    $value = [datetimeoffset]::MinValue
    $styles = [System.Globalization.DateTimeStyles]::AssumeUniversal
    if ($null -ne $Element -and
        [datetimeoffset]::TryParse($Element.GetAttribute($Attribute), [cultureinfo]::InvariantCulture, $styles, [ref]$value) -and
        $value.Year -ge 2000) { $value.UtcTicks }
}

# Makes a name safe to print. Everything from the first "(" is dropped, because an argument list may follow it.
function Get-NameWithoutArguments([string]$Name) {
    $clean = ($Name.Split("(")[0] -replace '\p{C}', '?').Trim()
    if ($clean.Length -gt 200) { $clean = $clean.Substring(0, 197) + "..." }
    if ($clean) { $clean } else { "(unnamed)" }
}

# Escapes a name for a Markdown table cell.
function Get-TableText([string]$Text) {
    [System.Net.WebUtility]::HtmlEncode($Text) -replace '([\\|`*_\[\]])', '\$1'
}

# Reads each Grace.Server.Tests result with its times. The adapter puts the full display name, including any argument
# values, in TestMethod/@name, so only the name before the arguments is kept. The test ID identifies the exact case.
function Get-TestTiming([System.Xml.XmlDocument]$Document) {
    $namespace = [System.Xml.XmlNamespaceManager]::new($Document.NameTable)
    $namespace.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
    $methods = @{}
    foreach ($test in $Document.SelectNodes("/t:TestRun/t:TestDefinitions/t:UnitTest", $namespace)) {
        $methods[$test.GetAttribute("id")] = $test.SelectSingleNode("t:TestMethod", $namespace)
    }
    $undefined = 0
    $rows = @(foreach ($result in $Document.SelectNodes("/t:TestRun/t:Results/t:UnitTestResult", $namespace)) {
        $method = $methods[$result.GetAttribute("testId")]
        if ($null -eq $method) { $undefined++; continue }
        if ($method.GetAttribute("codeBase") -notmatch '(?:^|[\\/])Grace\.Server\.Tests\.dll$') { continue }
        $start = Get-TrxTime $result "startTime"
        $end = Get-TrxTime $result "endTime"
        $usable = $null -ne $start -and $null -ne $end -and $end -ge $start
        $outcome = $result.GetAttribute("outcome")
        $skipped = $outcome -in "NotExecuted", "Skipped"
        $duration = [timespan]::Zero
        $elapsed = if ($usable) {
            $end - $start
        } elseif ([timespan]::TryParse($result.GetAttribute("duration"), [cultureinfo]::InvariantCulture, [ref]$duration) -and $duration -gt [timespan]::Zero) {
            $duration.Ticks
        }
        $id = [guid]::Empty
        $class = (Get-NameWithoutArguments $method.GetAttribute("className")) -replace '^Grace\.Server\.Tests\.', ''
        [pscustomobject]@{
            Name = "$class.$(Get-NameWithoutArguments $method.GetAttribute("name"))"
            Id = if ([guid]::TryParse($result.GetAttribute("testId"), [ref]$id)) { $id.ToString() } else { "(no ID)" }
            Outcome = if ($skipped) { "Skipped" } elseif ($outcome -in "Passed", "Failed") { $outcome } else { "Unrecognized" }
            Skipped = $skipped
            Usable = $usable
            Start = $start
            End = $end
            Elapsed = $elapsed
            Alone = [long]0
        }
    })
    [pscustomobject]@{ Rows = $rows; Undefined = $undefined }
}

# Splits one run's clock time into time with no test running, one test running, and several running. Time with one test
# running is charged to that test, so the three totals add up to the run. Skipped tests are left out. Returns the log
# lines and the Markdown for the job summary, or nothing when the file has no Grace.Server.Tests results.
function Get-TimingReport([System.Xml.XmlDocument]$Document) {
    $timing = Get-TestTiming $Document
    $rows = $timing.Rows
    if ($rows.Count -eq 0) { return }
    $skipped = @($rows | Where-Object Skipped)
    $executed = @($rows | Where-Object { -not $_.Skipped })
    $timed = @($executed | Where-Object Usable | Sort-Object Start, End)
    $unusable = $executed.Count - $timed.Count
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("$($rows.Count) tests: $($timed.Count) timed, $unusable without a usable interval, $($skipped.Count) skipped.")
    $gaps = [System.Collections.Generic.List[object]]::new()
    $origin = $null

    if ($timed.Count -gt 0) {
        $times = $Document.SelectSingleNode("/*[local-name()='TestRun']/*[local-name()='Times']")
        $runStart = Get-TrxTime $times "start"
        $runFinish = Get-TrxTime $times "finish"
        $origin = $timed[0].Start
        $finish = [long]($timed | Measure-Object End -Maximum).Maximum
        if ($null -ne $runStart -and $runStart -lt $origin) { $origin = $runStart }
        if ($null -ne $runFinish -and $runFinish -gt $finish) { $finish = $runFinish }

        # Visit every start and end in order. Between two neighbouring times the set of running tests is constant.
        $events = @(
            foreach ($row in $timed) {
                if ($row.End -eq $row.Start) { continue }
                [pscustomobject]@{ At = $row.Start; Order = 1; Row = $row }
                [pscustomobject]@{ At = $row.End; Order = 0; Row = $row }
            }
        ) | Sort-Object At, Order
        $running = [System.Collections.Generic.HashSet[object]]::new([System.Collections.Generic.ReferenceEqualityComparer]::Instance)
        $previous = $origin
        $before = $null
        [long]$none = 0
        [long]$one = 0
        [long]$several = 0
        foreach ($event in $events) {
            $length = $event.At - $previous
            if ($length -gt 0) {
                if ($running.Count -eq 0) {
                    $none += $length
                    $gaps.Add([pscustomobject]@{ Start = $previous; Length = $length; Before = $before; After = $event.Row })
                } elseif ($running.Count -eq 1) {
                    $one += $length
                    foreach ($row in $running) { $row.Alone += $length }
                } else {
                    $several += $length
                }
                $previous = $event.At
            }
            if ($event.Order -eq 1) { $null = $running.Add($event.Row) } else { $null = $running.Remove($event.Row); $before = $event.Row }
        }
        if ($finish -gt $previous) {
            $none += $finish - $previous
            $gaps.Add([pscustomobject]@{ Start = $previous; Length = $finish - $previous; Before = $before; After = $null })
        }
        $lines.Add("Run $(Format-Seconds ($finish - $origin)) s = no test running $(Format-Seconds $none) s + one test running $(Format-Seconds $one) s + several running $(Format-Seconds $several) s.")
        if ($null -eq $runStart -or $null -eq $runFinish) {
            $lines.Add("Incomplete: the run start or finish is missing, so time before the first test or after the last may be missing.")
        }
    }
    if ($unusable -gt 0) {
        $lines.Add("Incomplete: $unusable tests ran without a usable interval, so gap and alone times may be too high.")
    }
    if ($timing.Undefined -gt 0) {
        $lines.Add("Incomplete: $($timing.Undefined) results have no test definition, so their project is unknown and they are left out.")
    }
    $skippedWithTime = @($skipped | Where-Object { $_.Elapsed -gt 0 })
    if ($skippedWithTime.Count -gt 0) {
        $total = [long]($skippedWithTime | Measure-Object Elapsed -Sum).Sum
        $lines.Add("Left out: $($skippedWithTime.Count) skipped tests that reported $(Format-Seconds $total) s, which may appear as gap time.")
    }

    $slowest = @($executed | Where-Object { $_.Elapsed -gt 0 } | Sort-Object Elapsed -Descending | Select-Object -First 15)
    $alone = @($timed | Where-Object Alone -GT 0 | Sort-Object Alone -Descending | Select-Object -First 15)
    $longest = @($gaps | Sort-Object Length -Descending | Select-Object -First 15)

    $markdown = [System.Collections.Generic.List[string]]::new()
    $markdown.Add("### Grace.Server.Tests timing`n")
    foreach ($line in $lines) { $markdown.Add("- $line") }
    if ($null -ne $origin) {
        $markdown.Add("`nStart and From are seconds after $([datetime]::new($origin, 'Utc').ToString('o')). Alone is time when no other Grace.Server.Tests test was running. One-time fixture setup shows up as a gap only when no test was running.")
    }
    foreach ($table in @(@{ Title = "Longest tests"; Rows = $slowest }, @{ Title = "Most time alone"; Rows = $alone })) {
        if ($table.Rows.Count -eq 0) { continue }
        $markdown.Add("`n#### $($table.Title)`n`n| Elapsed (s) | Alone (s) | Start (s) | Outcome | Test | Test ID |`n| ---: | ---: | ---: | --- | --- | --- |")
        foreach ($row in $table.Rows) {
            $aloneText = if ($row.Usable) { Format-Seconds $row.Alone } else { "unknown" }
            $startText = if ($row.Usable) { Format-Seconds ($row.Start - $origin) } else { "unknown" }
            $markdown.Add("| $(Format-Seconds $row.Elapsed) | $aloneText | $startText | $($row.Outcome) | $(Get-TableText $row.Name) | $($row.Id) |")
        }
    }
    if ($longest.Count -gt 0) {
        $markdown.Add("`n#### Longest gaps with no test running`n`n| Gap (s) | From (s) | After | Before |`n| ---: | ---: | --- | --- |")
        foreach ($gap in $longest) {
            $after = if ($null -eq $gap.Before) { "(run start)" } else { "$(Get-TableText $gap.Before.Name) $($gap.Before.Id)" }
            $next = if ($null -eq $gap.After) { "(run end)" } else { "$(Get-TableText $gap.After.Name) $($gap.After.Id)" }
            $markdown.Add("| $(Format-Seconds $gap.Length) | $(Format-Seconds ($gap.Start - $origin)) | $after | $next |")
        }
    }

    foreach ($row in $slowest | Select-Object -First 5) { $lines.Add("Elapsed $(Format-Seconds $row.Elapsed) s: $($row.Name) $($row.Id)") }
    foreach ($row in $alone | Select-Object -First 5) { $lines.Add("Alone $(Format-Seconds $row.Alone) s: $($row.Name) $($row.Id)") }
    foreach ($gap in $longest | Select-Object -First 5) {
        $after = if ($null -eq $gap.Before) { "(run start)" } else { "$($gap.Before.Name) $($gap.Before.Id)" }
        $next = if ($null -eq $gap.After) { "(run end)" } else { "$($gap.After.Name) $($gap.After.Id)" }
        $lines.Add("Gap $(Format-Seconds $gap.Length) s: after $after, before $next")
    }
    $lines.Insert(0, "== Grace.Server.Tests timing ==")
    [pscustomobject]@{ Log = $lines; Markdown = ($markdown -join "`n") + "`n`n" }
}

# Writes the timing of every TRX file to the log and, on GitHub, to the job summary. All files share one limit of 60 log
# lines, and one summary limit that also counts what the summary already holds. GitHub rejects a summary over 1 MiB.
function Write-TestTiming([System.Xml.XmlDocument[]]$Documents) {
    $reports = @(foreach ($document in $Documents) { Get-TimingReport $document })
    if ($reports.Count -eq 0) { return }
    $lineCount = 0
    $leftOut = 0
    foreach ($report in $reports) {
        if ($lineCount + $report.Log.Count -gt 60) { $leftOut++; continue }
        $lineCount += $report.Log.Count
        $report.Log | ForEach-Object { Write-Host $_ }
    }
    if ($leftOut -gt 0) { Write-Host "$leftOut more timing reports were left out of this log." }

    $path = $env:GITHUB_STEP_SUMMARY
    if ([string]::IsNullOrWhiteSpace($path)) { return }
    $encoding = [System.Text.UTF8Encoding]::new($false)
    $limit = 512KB
    $size = if (Test-Path -LiteralPath $path -PathType Leaf) { (Get-Item -LiteralPath $path -Force).Length } else { 0 }
    $summary = [System.Text.StringBuilder]::new()
    $leftOut = 0
    foreach ($report in $reports) {
        $bytes = $encoding.GetByteCount($report.Markdown)
        # Keep 200 bytes for the note below.
        if ($size + $bytes + 200 -gt $limit) { $leftOut++; continue }
        $size += $bytes
        $null = $summary.Append($report.Markdown)
    }
    if ($leftOut -gt 0) {
        $note = "`n$leftOut more timing reports were left out to limit the summary size.`n"
        if ($size + $encoding.GetByteCount($note) -le $limit) { $null = $summary.Append($note) }
    }
    [System.IO.File]::AppendAllText($path, $summary.ToString(), $encoding)
}
# This listing shows only names that are plain identifiers. The adapter's names include argument values for
# parameterized tests and spaces for F# ``quoted names``, so those results are counted as unreportable, not listed.
$checkoutLabel = if ($Checkout -cmatch '^[0-9a-f]{40}$') { $Checkout } else { "unknown" }
$headLabel = if ($PullRequestHead -cmatch '^[0-9a-f]{40}$') { $PullRequestHead } else { "unknown" }
Write-Host "== Grace.Server.Tests outcomes (checkout $checkoutLabel; PR head $headLabel) =="

$files = @()
if (Test-Path -LiteralPath $ResultsDirectory -PathType Container) {
    $files = @(Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -File -Filter "*.trx")
}
$settings = [System.Xml.XmlReaderSettings]::new()
$settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
$settings.XmlResolver = $null
$outcomes = [System.Collections.Generic.List[string]]::new()
$unreadable = 0
$unspecified = 0
$documents = [System.Collections.Generic.List[System.Xml.XmlDocument]]::new()

foreach ($file in $files) {
    try {
        $reader = [System.Xml.XmlReader]::Create($file.FullName, $settings)
        try {
            $document = [System.Xml.XmlDocument]::new()
            $document.XmlResolver = $null
            $document.Load($reader)
        } finally {
            $reader.Dispose()
        }
        $namespace = [System.Xml.XmlNamespaceManager]::new($document.NameTable)
        $namespace.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
        $methods = @{}
        foreach ($test in $document.SelectNodes("/t:TestRun/t:TestDefinitions/t:UnitTest", $namespace)) {
            $method = $test.SelectSingleNode("t:TestMethod", $namespace)
            if ($null -eq $method -or $method.GetAttribute("codeBase") -notmatch '(?:^|[\\/])Grace\.Server\.Tests\.dll$') { continue }
            $name = $method.GetAttribute("name")
            if ($name -cmatch '^[A-Za-z_][A-Za-z0-9_.]{0,179}$') {
                $methods[$test.GetAttribute("id")] = $name
            } else {
                $unspecified++
            }
        }
        foreach ($result in $document.SelectNodes("/t:TestRun/t:Results/t:UnitTestResult", $namespace)) {
            $name = $methods[$result.GetAttribute("testId")]
            if ($null -eq $name) { continue }
            $outcome = switch ($result.GetAttribute("outcome")) {
                "Passed" { "Passed" }
                "Failed" { "Failed" }
                "NotExecuted" { "Skipped" }
                "Skipped" { "Skipped" }
                default { "Unrecognized" }
            }
            $outcomes.Add("$outcome $name")
        }
        $documents.Add($document)
    } catch {
        $unreadable++
    }
}

$outcomes | Sort-Object | ForEach-Object { Write-Host $_ }
Write-Host "Recorded: $($outcomes.Count); unreadable TRX files: $unreadable; unreportable method names: $unspecified."
if ($outcomes.Count -eq 0) { Write-Host "No named hosted test outcomes were recorded." }

# Timing is an extra. A problem here never hides the outcomes above or fails the caller.
try {
    if ($documents.Count -gt 0) { Write-TestTiming $documents }
} catch {
    Write-Host "Test timing could not be fully reported."
}
