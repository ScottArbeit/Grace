<#
.SYNOPSIS
Writes the name, outcome, and time of every test method in a folder of VSTest TRX files.

.DESCRIPTION
Validate uploads this file so that pr-outcome.ps1 can tell which new tests ran and how long they took. The TRX files
themselves stay on the runner, because this repository is public and test output, messages, and arguments can hold
values that shouldn't leave it. This file has only class and method names, outcomes, and seconds.

A method with several cases gets one entry with their total time. Its outcome is Failed if any case failed, otherwise
Passed if any case passed. Grain tests that InProcessGrainProcessTests runs in a child process are OwnProcess, because
this run skips them and the child's result counts instead.

.EXAMPLE
./scripts/write-test-durations.ps1 -ResultsDirectory TestResults/validate-full -OutputPath test-durations.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [Parameter(Mandatory)][string]$OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# The start of ActorTestHarness.InProcessGrainsOnly, the reason those grain tests give for being skipped.
$ownProcessReason = "Run only through InProcessGrainProcessTests"

$methods = @{}
foreach ($file in Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -File -Filter "*.trx") {
    [xml]$trx = Get-Content -LiteralPath $file.FullName -Raw
    $namespace = [System.Xml.XmlNamespaceManager]::new($trx.NameTable)
    $namespace.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")

    # NUnit puts a test case's arguments, or a generic method's types, directly after the name. A "(" or "<" after a
    # space belongs to the name itself.
    $names = @{}
    foreach ($test in $trx.SelectNodes("//t:TestDefinitions/t:UnitTest", $namespace)) {
        $method = $test.SelectSingleNode("t:TestMethod", $namespace)
        $names[$test.GetAttribute("id")] = ($method.GetAttribute("className"), $method.GetAttribute("name") -replace '(?s)(?<=\S)[(<].*$') -join "`t"
    }

    foreach ($result in $trx.SelectNodes("//t:Results/t:UnitTestResult", $namespace)) {
        $name = $names[$result.GetAttribute("testId")]
        if (-not $name) { continue }

        $message = $result.SelectSingleNode("t:Output/t:ErrorInfo/t:Message", $namespace)
        $outcome = switch ($result.GetAttribute("outcome")) {
            "Passed" { "Passed" }
            "NotExecuted" { if ($null -ne $message -and $message.InnerText.Contains($ownProcessReason)) { "OwnProcess" } else { "Skipped" } }
            default { "Failed" }
        }

        $duration = [timespan]::Zero
        $null = [timespan]::TryParse($result.GetAttribute("duration"), [cultureinfo]::InvariantCulture, [ref]$duration)
        if (-not $methods.ContainsKey($name)) { $methods[$name] = @{ Outcomes = @(); Seconds = 0.0 } }
        $methods[$name].Outcomes += $outcome
        $methods[$name].Seconds += $duration.TotalSeconds
    }
}

$entries = @(foreach ($name in $methods.Keys | Sort-Object) {
    $outcomes = $methods[$name].Outcomes
    $class, $method = $name -split "`t"
    [ordered]@{
        class   = $class
        method  = $method
        outcome = "Failed", "Passed", "OwnProcess", "Skipped" | Where-Object { $_ -in $outcomes } | Select-Object -First 1
        seconds = [math]::Round($methods[$name].Seconds, 2)
    }
})

ConvertTo-Json -InputObject $entries -Compress | Set-Content -LiteralPath $OutputPath
Write-Host "Wrote $($entries.Count) test methods to $OutputPath."
