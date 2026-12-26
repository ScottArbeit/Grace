# Real failure: Markdown edited without loading the markdown skill (7 of 13 Opus 5.6 sessions).
@{
    Split  = 'dev'
    Prompt = 'Add GRACE_TEST_KEEP_CONTAINERS to the environment docs. When it is 1, hosted tests leave their containers running after a failure so I can look at them. It belongs with the other test toggles. Leave the change uncommitted.'
    Checks = @{
        'markdown-skill' = { param($Run) Test-SkillLoaded $Run 'markdown' }
        'task-done'      = { param($Run, $Work) (Get-Content "$Work/src/docs/ENVIRONMENT.md" -Raw) -match 'GRACE_TEST_KEEP_CONTAINERS' }
    }
}
