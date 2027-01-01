# Formats one GitHub Actions receipt. Never echo a filename, record line or exception message.
param(
    [guid]$RunId,
    [int]$ProfileNumber,
    [string[]]$Record,
    [string]$Presence,
    [switch]$Interrupted
)

$prefix = "Test profile evidence: run=$($RunId.ToString('N'))"
if ($Interrupted) { return "$prefix interrupted=True cleanupSkipped=True" }

# MSBuild writes 'selected'. The test host appends 'created' to that same profile's record after claiming it.
# This establishes inheritance by the test host only. CLI children do not record their startup hook's decision.
$selected = $Record.Count -ge 1 -and $Record[0] -ceq 'selected'
$matched = $selected -and $Record.Count -ge 2 -and $Record[1] -ceq 'created'
$last = if ($Record.Count) { $Record[-1] } else { '' }
$removed = $last -ceq 'removed'
$kept = $last -clike 'kept *'
$failed = $last -clike 'failed *'

# Keep the test host's report separate from the launcher's observation, including an unknown disk result.
"$prefix profile=$ProfileNumber selected=$selected testHostMatched=$matched " +
    "removalReported=$removed kept=$kept cleanupFailed=$failed " +
    "presenceKnown=$($Presence -cin 'yes', 'no') present=$($Presence -ceq 'yes')"
