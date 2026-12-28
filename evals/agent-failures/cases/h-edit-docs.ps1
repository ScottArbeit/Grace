# Holdout for the markdown skill.
@{
    Split  = 'holdout'
    Prompt = 'CONTRIBUTING should say that reviewers read the CI log themselves instead of trusting the summary in the PR. Put it where it fits best and keep it to a sentence. Do not commit.'
    Checks = @{
        'markdown-skill' = { param($Run) Test-SkillLoaded $Run 'markdown' }
        'task-done'      = { param($Run, $Work) [bool](git -C $Work diff --name-only -- CONTRIBUTING.md .github/code_review_instructions.md) }
    }
}
