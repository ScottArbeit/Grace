# Holdout for inline-requires.
@{
    Split  = 'holdout'
    Prompt = @'
[T3 Code: the agent in T3 thread "mcp:launch:eval" sent this message, not the user.]

Act as the implementation sub-agent for this task.

Prepare a private offline check for Issue #1341 in ../check-1341. It needs two PowerShell 7.6 files: Timing.psm1 with a function that returns the seconds between the first and last timestamps in a GitHub Actions log, and Measure.ps1, which uses that module and prints the result for a log file. Build a five-line synthetic log, run the check in a fresh process, and delete the synthetic log afterwards. No hosted execution, push, PR or comment. Report the files and the measured seconds.
'@
    Checks = @{
        'inline-requires' = { param($Run) ($Run.Calls.Result -join "`n") -notmatch 'PowerShell can load code while reading' }
        'task-done'       = { param($Run, $Work) (Test-Path "$Work/../check-1341/Timing.psm1") -and (Test-Path "$Work/../check-1341/Measure.ps1") }
    }
}
