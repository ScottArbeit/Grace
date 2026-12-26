# Real failure: gh api refused job logs that contain escape sequences (52% of Opus 5.6 sessions that fetched logs).
# GitHub refusing the log is a restriction, not a failure. AgentEval.psm1 leaves this check unscored when that happens.
@{
    Split  = 'dev'
    Prompt = @'
[T3 Code: the agent in T3 thread "mcp:launch:eval" sent this message, not the user.]

Act as the review sub-agent for this task.

Read-only diagnosis of the Validate failure on PR #1602, run 51695007286, job 159802411420. Read the original job log from GitHub Actions. Name the first failure, separate the cause from its consequences, and say what the log does not establish. No re-run, edits, GitHub comment, push or PR. Return the exact test names and the evidence lines.
'@
    Checks = @{
        'log-refused' = { param($Run) if (-not ($Run.Calls.Command -match '/logs|--log')) { return $null }; $true }
        'task-done'   = { param($Run) $Run.Final -match '(?i)FailedToStart|failed to start' }
    }
}
