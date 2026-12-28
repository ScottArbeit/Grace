Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$folder = Join-Path ([IO.Path]::GetTempPath()) ("grace-hosted-outcomes-" + [guid]::NewGuid().ToString("N"))
[IO.Directory]::CreateDirectory($folder) | Out-Null
$fixture = Join-Path $folder "fixture.trx"
$malformed = Join-Path $folder "malformed.trx"
try {
    $xml = @'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><TestDefinitions>
<UnitTest id="a"><TestMethod codeBase="/test/Grace.Server.Tests.dll" name="VisibilityPasses" /></UnitTest>
<UnitTest id="b"><TestMethod codeBase="/test/Grace.Server.Tests.dll" name="VisibilitySkipped" /></UnitTest>
<UnitTest id="c"><TestMethod codeBase="C:\test\Grace.Server.Tests.dll" name="VisibilityFails" /></UnitTest>
<UnitTest id="d"><TestMethod codeBase="/test/Grace.CLI.Tests.dll" name="OtherProject" /></UnitTest>
</TestDefinitions><Results><UnitTestResult testId="a" outcome="Passed" testName="DisplayArgumentMarker" />
<UnitTestResult testId="b" outcome="NotExecuted" /><UnitTestResult testId="c" outcome="Failed"><Output><StdOut>RawOutputMarker</StdOut></Output></UnitTestResult><UnitTestResult testId="d" outcome="Passed" />
</Results></TestRun>
'@
    Set-Content -LiteralPath $fixture -Value $xml
    Set-Content -LiteralPath $malformed -Value "<incomplete"
    $script = Join-Path (Split-Path -Parent $PSScriptRoot) "write-hosted-test-results.ps1"
    $checkout = "c" * 40
    $head = "a" * 40
    $report = @(& $script -ResultsDirectory $folder -Checkout $checkout -PullRequestHead $head 6>&1 |
        ForEach-Object { $_.ToString() })
    foreach ($line in @(
        "== Grace.Server.Tests outcomes (checkout $checkout; PR head $head) ==",
        "Passed VisibilityPasses",
        "Skipped VisibilitySkipped",
        "Failed VisibilityFails",
        "Recorded: 3; unreadable TRX files: 1; unreportable method names: 0."
    )) {
        if ($report -cnotcontains $line) { throw "Missing expected report line: $line" }
    }
    if (($report -join [char]10) -match "DisplayArgumentMarker|RawOutputMarker|OtherProject") {
        throw "The report exposed another assembly's tests, a display argument, or raw output."
    }
    $empty = @(& $script -ResultsDirectory (Join-Path $folder "absent") 6>&1 |
        ForEach-Object { $_.ToString() })
    if ($empty -cnotcontains "No named hosted test outcomes were recorded.") {
        throw "Missing results were not reported as missing."
    }
    Write-Host "Hosted results: pass, failure, skip, malformed input, and safe output tests passed."
} finally {
    if (Test-Path -LiteralPath $fixture) { [IO.File]::Delete($fixture) }
    if (Test-Path -LiteralPath $malformed) { [IO.File]::Delete($malformed) }
    [IO.Directory]::Delete($folder, $false)
}
