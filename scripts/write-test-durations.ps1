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
    [Parameter(Mandatory)][string]$OutputPath,
    [switch]$DiscoverExplicitUnitTests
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

# A filtered NUnit run omits explicit cases from TRX. Ask NUnit for their declared methods and skip reasons.
# Discovery has no elapsed time. Keep every measured result and never turn a skipped test into a pass.
if ($DiscoverExplicitUnitTests) {
    $parent = "Grace.Server.Tests.InProcessGrainProcessTests`tGrainTestsPassInTheirOwnProcess"
    if (!$methods.ContainsKey($parent) -or !($methods[$parent].Outcomes -match '^(Passed|Failed)$')) {
        throw "The unit results contain no completed grain parent."
    }
    $assembly = "src/Grace.Server.Unit.Tests/bin/Release/net11.0/Grace.Server.Unit.Tests.dll"
    $dump = Join-Path (Split-Path $assembly) "Dump/D_Grace.Server.Unit.Tests.dll.dump"
    if (Test-Path -LiteralPath $dump) { throw "A prior NUnit discovery file already exists." }
    try {
        # Discovery includes arguments and machine details. Neither the list nor the XML belongs in CI output.
        dotnet test $assembly --list-tests -- NUnit.DumpXmlTestDiscovery=true *> $null
        if ($LASTEXITCODE -ne 0) { throw "NUnit discovery failed." }
        $discovery = [xml]::new()
        $discovery.Load((Resolve-Path -LiteralPath $dump).Path)
        # NUnit puts Explicit on the enclosing method for TestCase attributes.
        $cases = $discovery.SelectNodes("/NUnitXml/test-run//test-case[ancestor-or-self::*[@runstate='Explicit']]")
        if ($cases.Count -eq 0) { throw "NUnit reported no explicit unit tests." }
        foreach ($case in $cases) {
            $name = $case.GetAttribute("classname"), $case.GetAttribute("methodname") -join "`t"
            if ($methods.ContainsKey($name)) { continue }
            $reason = $case.SelectSingleNode("ancestor-or-self::*[@runstate='Explicit'][1]/properties/property[@name='_SKIPREASON']")
            $ownProcess = $null -ne $reason -and $reason.GetAttribute("value").Contains($ownProcessReason)
            $methods[$name] = @{ Outcomes = @($ownProcess ? "OwnProcess" : "Skipped"); Seconds = 0.0 }
        }
    } catch {
        throw "Could not read explicit unit tests from NUnit discovery."
    } finally {
        if (Test-Path -LiteralPath $dump) { Remove-Item -LiteralPath $dump }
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
