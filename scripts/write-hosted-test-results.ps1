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

# Makes a name safe for one line and drops its argument list, which starts at the first "(" that follows a non-space.
function Get-NameWithoutArguments([string]$Name) {
    $clean = ($Name -replace '(?s)(?<=\S)\(.*$', '' -replace '\p{C}', '?' -replace '~~~', '???').Trim()
    if ($clean.Length -gt 200) { $clean = $clean.Substring(0, 197) + "..." }
    if ($clean) { $clean } else { "(unnamed)" }
}

# Escapes a name for a Markdown table cell.
function Get-TableText([string]$Text) {
    [System.Net.WebUtility]::HtmlEncode($Text) -replace '([\\|`*_\[\]])', '\$1'
}

# Reads each Grace.Server.Tests result with its times. The adapter puts the full display name, including any argument
# values, in TestMethod/@name. A case number replaces the arguments; testId still identifies the exact case.
function Get-TestTiming([System.Xml.XmlDocument]$Document) {
    $namespace = [System.Xml.XmlNamespaceManager]::new($Document.NameTable)
    $namespace.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
    $definitions = @{}
    foreach ($test in $Document.SelectNodes("/t:TestRun/t:TestDefinitions/t:UnitTest", $namespace)) {
        $method = $test.SelectSingleNode("t:TestMethod", $namespace)
        if ($null -ne $method -and $method.GetAttribute("codeBase") -match '(?:^|[\\/])Grace\.Server\.Tests\.dll$') {
            $definitions[$test.GetAttribute("id")] = $method
        }
    }
    $rows = @(foreach ($result in $Document.SelectNodes("/t:TestRun/t:Results/t:UnitTestResult", $namespace)) {
        $method = $definitions[$result.GetAttribute("testId")]
        if ($null -eq $method) { continue }
        $start = Get-TrxTime $result "startTime"
        $end = Get-TrxTime $result "endTime"
        $duration = $null
        $parsed = [timespan]::Zero
        if ([timespan]::TryParse($result.GetAttribute("duration"), [cultureinfo]::InvariantCulture, [ref]$parsed) -and $parsed -ge [timespan]::Zero) {
            $duration = $parsed.Ticks
        }
        if ($null -ne $duration) {
            if ($null -ne $start -and $null -eq $end) { $end = $start + $duration }
            elseif ($null -eq $start -and $null -ne $end) { $start = $end - $duration }
        }
        $outcome = $result.GetAttribute("outcome")
        $class = (Get-NameWithoutArguments $method.GetAttribute("className")) -replace '^Grace\.Server\.Tests\.', ''
        $name = Get-NameWithoutArguments $method.GetAttribute("name")
        [pscustomobject]@{
            FullName = $method.GetAttribute("name")
            Class = $class
            Name = $name
            Label = "$class.$name"
            Case = $null
            TestId = $result.GetAttribute("testId") -replace '[^A-Za-z0-9-]', ''
            Outcome = if ($outcome -eq "NotExecuted") { "Skipped" } elseif ($outcome -in "Passed", "Failed", "Skipped") { $outcome } else { "Unrecognized" }
            Timed = $null -ne $start -and $null -ne $end -and $end -ge $start
            Start = $start
            End = $end
            Duration = $duration
            Alone = [long]0
        }
    })
    foreach ($group in $rows | Group-Object Label -CaseSensitive) {
        if ($group.Count -eq 1 -and $group.Group[0].FullName -notmatch '\S\(') { continue }
        $number = 0
        foreach ($row in $group.Group | Sort-Object FullName, Start -CaseSensitive) {
            $row.Case = ++$number
            $row.Label += " (case $number)"
        }
    }
    $rows
}

# Splits one run's clock time into time with no test running, one test running, and several running. Time with one test
# running is charged to that test, so the three totals add up to the run. Then writes a short console report and, on
# GitHub, a job summary that also holds one CSV row per test.
function Write-TestTiming([System.Xml.XmlDocument]$Document) {
    $rows = @(Get-TestTiming $Document)
    if ($rows.Count -eq 0) { return }
    $timed = @($rows | Where-Object Timed | Sort-Object Start, End)
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("== Grace.Server.Tests timing ==")
    $lines.Add("$($rows.Count) tests; $($rows.Count - $timed.Count) without usable times.")
    $gaps = [System.Collections.Generic.List[object]]::new()
    $origin = $null
    $alone = @()

    if ($timed.Count -gt 0) {
        $times = $Document.SelectSingleNode("/*[local-name()='TestRun']/*[local-name()='Times']")
        $origin = $timed[0].Start
        $finish = ($timed | Measure-Object End -Maximum).Maximum -as [long]
        $runStart = Get-TrxTime $times "start"
        $runFinish = Get-TrxTime $times "finish"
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
        $before = "(run start)"
        [long]$none = 0
        [long]$one = 0
        [long]$several = 0
        foreach ($event in $events) {
            $length = $event.At - $previous
            if ($length -gt 0) {
                if ($running.Count -eq 0) {
                    $none += $length
                    $gaps.Add([pscustomobject]@{ Start = $previous; Length = $length; Before = $before; After = $event.Row.Label })
                } elseif ($running.Count -eq 1) {
                    $one += $length
                    foreach ($row in $running) { $row.Alone += $length }
                } else {
                    $several += $length
                }
                $previous = $event.At
            }
            if ($event.Order -eq 1) { $null = $running.Add($event.Row) } else { $null = $running.Remove($event.Row); $before = $event.Row.Label }
        }
        if ($finish -gt $previous) {
            $none += $finish - $previous
            $gaps.Add([pscustomobject]@{ Start = $previous; Length = $finish - $previous; Before = $before; After = "(run end)" })
        }
        $lines.Add("Run $(Format-Seconds ($finish - $origin)) s = no test running $(Format-Seconds $none) s + one test running $(Format-Seconds $one) s + several running $(Format-Seconds $several) s.")
        $alone = @($timed | Where-Object Alone -GT 0 | Sort-Object Alone -Descending | Select-Object -First 25)
        foreach ($row in $alone | Select-Object -First 10) { $lines.Add("Alone $(Format-Seconds $row.Alone) s: $($row.Label)") }
        $gaps = @($gaps | Sort-Object Length -Descending | Select-Object -First 15)
        foreach ($gap in $gaps | Select-Object -First 5) { $lines.Add("No test $(Format-Seconds $gap.Length) s: after $($gap.Before), before $($gap.After)") }
    }
    $lines | ForEach-Object { Write-Host $_ }
    if ([string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) { return }

    $summary = [System.Collections.Generic.List[string]]::new()
    $summary.Add("### Grace.Server.Tests timing`n")
    $summary.Add(($lines | Select-Object -Skip 1 -First 2 | Join-String -Separator " ") + "`n")
    if ($null -ne $origin) {
        $summary.Add("Offsets are seconds after $([datetime]::new($origin, 'Utc').ToString('o')). `"Alone`" is time when no other Grace.Server.Tests test was running. Test times include SetUp and TearDown. One-time fixture setup shows up as a gap only when no other test was running.`n")
        $summary.Add("| Alone (s) | Start (s) | End (s) | Outcome | Test |`n| ---: | ---: | ---: | --- | --- |")
        foreach ($row in $alone) {
            $summary.Add("| $(Format-Seconds $row.Alone) | $(Format-Seconds ($row.Start - $origin)) | $(Format-Seconds ($row.End - $origin)) | $($row.Outcome) | $(Get-TableText $row.Label) |")
        }
        $summary.Add("`n| No test running (s) | From (s) | After | Before |`n| ---: | ---: | --- | --- |")
        foreach ($gap in $gaps) {
            $summary.Add("| $(Format-Seconds $gap.Length) | $(Format-Seconds ($gap.Start - $origin)) | $(Get-TableText $gap.Before) | $(Get-TableText $gap.After) |")
        }
    }
    $csv = @($timed) + @($rows | Where-Object { -not $_.Timed }) | ForEach-Object {
        [pscustomobject][ordered]@{
            start_s = if ($_.Timed) { Format-Seconds ($_.Start - $origin) "0.000" }
            end_s = if ($_.Timed) { Format-Seconds ($_.End - $origin) "0.000" }
            duration_s = if ($null -ne $_.Duration) { Format-Seconds $_.Duration "0.000" }
            alone_s = if ($_.Timed) { Format-Seconds $_.Alone "0.000" }
            outcome = $_.Outcome
            class = $_.Class
            test = $_.Name
            case = $_.Case
            test_id = $_.TestId
        }
    } | ConvertTo-Csv -UseQuotes AsNeeded -Delimiter ","
    $csvText = $csv -join "`n"
    # GitHub rejects a step summary over 1 MiB.
    if ([System.Text.Encoding]::UTF8.GetByteCount($csvText) -gt 900KB) {
        $summary.Add("`nThe per-test CSV was left out because it would exceed GitHub's summary size limit.`n")
    } else {
        $summary.Add("`n<details><summary>All $($rows.Count) tests as CSV</summary>`n`n~~~csv`n$csvText`n~~~`n`n</details>`n")
    }
    [System.IO.File]::AppendAllText($env:GITHUB_STEP_SUMMARY, ($summary -join "`n") + "`n")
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
foreach ($document in $documents) {
    try {
        Write-TestTiming $document
    } catch {
        Write-Host "Test timing could not be fully reported."
    }
}
