# Exercises the CI summary with synthetic records only. No files, processes or test hosts are needed.
param([string]$ScriptsUnderTest = (Split-Path $PSScriptRoot))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$report = Join-Path $ScriptsUnderTest 'test-profile-evidence.ps1'
$run = [guid]'11111111-1111-1111-1111-111111111111'

# Reject unexpected output as well as wrong results. The record can contain arbitrary exception text.
function Assert-Receipt([string]$Case, [object[]]$Output, [string]$Expected) {
    if ($Output.Count -ne 1 -or $Output[0] -cne "Test profile evidence: run=$($run.ToString('N')) $Expected") {
        throw "Unexpected or unredacted evidence for $Case."
    }
    Write-Host "PASS $Case"
}

$selected = 'profile=1 selected=True testHostMatched=True'
$removed = 'removalReported=True kept=False cleanupFailed=False'
$noCleanup = 'removalReported=False kept=False cleanupFailed=False'
$absent = 'presenceKnown=True present=False'
$present = 'presenceKnown=True present=True'
$detail = 'C:\synthetic\private /synthetic/home EXAMPLE_VALUE=never-print'

Assert-Receipt 'success' (& $report $run 1 @('selected', 'created', 'removed') 'no') `
    "$selected $removed $absent"
Assert-Receipt 'failure retains profile' (& $report $run 1 @('selected', 'created', 'kept failed tests: 1') 'yes') `
    "$selected removalReported=False kept=True cleanupFailed=False $present"
Assert-Receipt 'cleanup exception is redacted' (& $report $run 1 @('selected', 'created', "failed $detail") 'unknown') `
    "$selected removalReported=False kept=False cleanupFailed=True presenceKnown=False present=False"
Assert-Receipt 'interruption makes no claims about the disk' (& $report $run -Interrupted) `
    'interrupted=True cleanupSkipped=True'

# MSBuild selected A, but creation was recorded under B. Neither profile has both observations.
Assert-Receipt 'mismatch selected A' (& $report $run 1 @('selected') 'no') `
    "profile=1 selected=True testHostMatched=False $noCleanup $absent"
Assert-Receipt 'mismatch created B' (& $report $run 2 @('created', 'removed') 'no') `
    "profile=2 selected=False testHostMatched=False $removed $absent"
Assert-Receipt 'missing record' (& $report $run 1 @() 'yes') `
    "profile=1 selected=False testHostMatched=False $noCleanup $present"
Assert-Receipt 'out of order' (& $report $run 1 @('created', 'selected', $detail) 'no') `
    "profile=1 selected=False testHostMatched=False $noCleanup $absent"
Assert-Receipt 'removal contradicted by disk' (& $report $run 1 @('selected', 'created', 'removed') 'yes') `
    "$selected $removed $present"
