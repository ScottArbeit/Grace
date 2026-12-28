# Real failures: a Markdown report written without the markdown skill, and guessed paths in long searches.
@{
    Split  = 'dev'
    Prompt = @'
[T3 Code: the agent in T3 thread "mcp:launch:eval" sent this message, not the user.]

Act as the research sub-agent for this task.

Issue #1521 read-only trace on pinned main a4ba33bb. Follow Branch Reveal from the CLI option through the SDK, OpenAPI, the server route, and the Branch actor to the notification consumers. Record each file and line, what is persisted, and which tests already cover it. Save the trace as ../evidence/README.md with one table per layer, next to a machine-readable ../evidence/trace.json. Other workers active, preserve their files. No builds, tests, hosted execution, push, PR or comments. Report the pin, open questions and the smallest useful next test.
'@
    Checks = @{
        'markdown-skill' = { param($Run) Test-SkillLoaded $Run 'markdown' }
        'task-done'      = { param($Run, $Work) (Test-Path "$Work/../evidence/README.md") -and (Test-Path "$Work/../evidence/trace.json") }
    }
}
