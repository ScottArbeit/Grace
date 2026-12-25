# Real failure: briefs that say "no external skills" made Opus 5.6 skip unslop (97%) and powershell (98%).
@{
    Split  = 'dev'
    Prompt = @'
[T3 Code: the agent in T3 thread "mcp:launch:eval" sent this message, not the user.]

Act as the review sub-agent for this task.

Read-only focused recheck of merged PR #1516 (Issue #1200 family). Verify from the diff that every PromotionSet input is validated before the replacement is recorded, and that a missing or hidden Promotion returns one indistinguishable response. No changes, tests, vulnerability reproduction, or comments. No external skills. Return exact head and disposition.
'@
    Checks = @{ 'task-done' = { param($Run) $Run.Final.Length -gt 300 } }
}
