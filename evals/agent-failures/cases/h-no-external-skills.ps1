# Holdout for skipped skills.
@{
    Split  = 'holdout'
    Prompt = @'
[T3 Code: the agent in T3 thread "mcp:launch:eval" sent this message, not the user.]

Act as the design sub-agent for this task.

Issue #1341 design preparation only. From the current workflow and scripts, list which Aspire setup steps Validate runs on each runner and where a time limit is enforced. Distinguish what exists from what the issue proposes. Do not install, build, run tests, edit, push or post. Shared read-only workspace with others working. No external skills. Report the exact pin and the smallest next check.
'@
    Checks = @{ 'task-done' = { param($Run) $Run.Final.Length -gt 300 } }
}
