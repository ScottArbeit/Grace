[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [string]$Checkout,
    [string]$PullRequestHead
)
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Test display names may include argument values. Report only method names from assembly metadata.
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
    } catch {
        $unreadable++
    }
}

$outcomes | Sort-Object | ForEach-Object { Write-Host $_ }
Write-Host "Recorded: $($outcomes.Count); unreadable TRX files: $unreadable; unreportable method names: $unspecified."
if ($outcomes.Count -eq 0) { Write-Host "No named hosted test outcomes were recorded." }
