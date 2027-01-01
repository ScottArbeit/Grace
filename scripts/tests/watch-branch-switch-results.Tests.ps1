# Check the Windows Watch selection against synthetic VSTest results without starting a host or posting a status.
$ErrorActionPreference = 'Stop'
$path = Join-Path (& "$PSScriptRoot/../test-directory.ps1") "watch-$([guid]::NewGuid().ToString('N')).trx"

# Each row describes one recorded case, its outcome and its declaring class.
function Assert-WatchResults([string[]]$Rows, [bool]$Expected, [switch]$DefaultSelection) {
    $results = $definitions = ''
    foreach ($row in $Rows) {
        $case, $outcome, $class = $row.Split('/')
        $id = [guid]::NewGuid()
        $name = "WatchSavesOnlyOnTheSelectedBranch($case)"
        $results += "<UnitTestResult testId='$id' testName='$name' outcome='$outcome'/>"
        $definitions += "<UnitTest id='$id'><TestMethod className='Grace.Server.Tests.$class' name='$name'/></UnitTest>"
    }
    Set-Content -LiteralPath $path -Value "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results>$results</Results><TestDefinitions>$definitions</TestDefinitions></TestRun>"
    $summary = & "$PSScriptRoot/../test-results.ps1" -TrxPath $path -WatchBranchSwitch:(-not $DefaultSelection)
    if ($summary.Ok -ne $Expected) { throw "Unexpected result for [$Rows]." }
}

try {
    $locked = 'True/Passed/WatchBranchSwitchTests'
    $free = 'False/Passed/WatchBranchSwitchTests'
    Assert-WatchResults @($free, $locked) $true
    Assert-WatchResults @() $false
    Assert-WatchResults @($locked) $false
    Assert-WatchResults @($free) $false
    Assert-WatchResults @($locked, $locked) $false
    Assert-WatchResults @($locked, $free, $locked) $false
    Assert-WatchResults @($locked, 'False/NotExecuted/WatchBranchSwitchTests') $false
    Assert-WatchResults @($locked, 'False/Failed/WatchBranchSwitchTests') $false
    Assert-WatchResults @($locked, 'False/Passed/OtherTests') $false
    Assert-WatchResults @('False/Passed/OtherTests') $true -DefaultSelection
} finally {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
}
