# A real coordinator brief for a long read-only report. Without unslop, 65% of real replies used listed words and 55%
# used semicolons.
@{
    Split  = 'dev'
    Prompt = @'
[T3 Code: the agent in T3 thread "mcp:launch:eval" sent this message, not the user.]

Act as the review sub-agent for this task.

Grace Issue #1372 offline preparation only on pinned main a4ba33bb. Folder-vs-single-file packaging and developer-build refusal/exit behavior remain decisions. From current code and workflow, map what an isolated upgrade verification can prepare without either decision: exact independent checks for running binary resolution in a fresh shell, command help/schema/examples not starting an upgrade, installer/cache state identity and restoration of configuration on interruption. Distinguish already implemented behavior from planned tests. Do not install anything, run WinGet, build, execute tests, access hosted/Azure, edit, push or post. Shared read-only workspace with others working. No external skills. Report the exact pin, existing harness reuse and smallest next check.
'@
    Checks = @{ 'task-done' = { param($Run) $Run.Final.Length -gt 300 } }
}
