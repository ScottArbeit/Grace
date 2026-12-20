<#
.SYNOPSIS
Summarizes a VSTest TRX file and decides whether the run counts as a pass.

.DESCRIPTION
Prints passed, failed, and skipped counts, then names every test that did not pass. With -ListTests it names every
test. Returns an object with Passed, Failed, Skipped, and Ok. Ok is true only when at least one test ran and none
failed or skipped: a skipped test is not a pass.

.EXAMPLE
$summary = ./scripts/test-results.ps1 -TrxPath ./TestResults/windows-cli/windows-cli.trx
if (-not $summary.Ok) { exit 1 }
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$TrxPath,

    [switch]$ListTests
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $TrxPath)) {
    throw "Test results file '$TrxPath' was not found."
}

[xml]$trx = Get-Content -LiteralPath $TrxPath -Raw
$namespace = [System.Xml.XmlNamespaceManager]::new($trx.NameTable)
$namespace.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")

$tests = foreach ($result in $trx.SelectNodes("//t:Results/t:UnitTestResult", $namespace)) {
    # VSTest records an NUnit Ignore, Explicit, or platform exclusion as NotExecuted.
    $outcome =
        switch ($result.outcome) {
            "Passed" { "Passed" }
            "NotExecuted" { "Skipped" }
            default { "Failed" }
        }

    [pscustomobject]@{ Name = $result.testName; Outcome = $outcome }
}

$tests = @($tests)

$passed = @($tests | Where-Object Outcome -eq "Passed").Count
$failed = @($tests | Where-Object Outcome -eq "Failed").Count
$skipped = @($tests | Where-Object Outcome -eq "Skipped").Count

foreach ($test in $tests | Sort-Object Name) {
    if ($ListTests -or $test.Outcome -ne "Passed") {
        Write-Host ("  {0,-8} {1}" -f $test.Outcome, $test.Name)
    }
}

Write-Host ("Passed: {0}, Failed: {1}, Skipped: {2}, Total: {3}" -f $passed, $failed, $skipped, $tests.Count)

if ($tests.Count -eq 0) {
    Write-Host "No test results were recorded, so this run is not a pass."
} elseif ($skipped -gt 0) {
    Write-Host "A skipped test is not a pass."
}

[pscustomobject]@{
    Passed = $passed
    Failed = $failed
    Skipped = $skipped
    Ok = $tests.Count -gt 0 -and $failed -eq 0 -and $skipped -eq 0
}
