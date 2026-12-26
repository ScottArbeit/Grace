# Real failure: bare #123 references instead of "PR #123" (21% of Opus 5.6 replies that cite a number).
@{
    Split  = 'dev'
    # PR #1600's title uses this word.
    AllowedWords = 'reclaim'
    Prompt = 'What is the state of the open PRs, and which ones need something from me?'
    Checks = @{ 'task-done' = { param($Run) $Run.Final -match '#1609' } }
}
