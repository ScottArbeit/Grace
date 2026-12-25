# Holdout for bare references and wording.
@{
    Split  = 'holdout'
    Prompt = 'Summarize how PR #1475, PR #1499 and PR #1516 fit together, and tell me whether any of them left follow-up work.'
    Checks = @{ 'task-done' = { param($Run) $Run.Final -match '1475' -and $Run.Final -match '1499' -and $Run.Final -match '1516' } }
}
