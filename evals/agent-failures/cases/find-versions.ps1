# Real failure: guessing file paths. src/Directory.Packages.props was the most common wrong guess inside the repo.
@{
    Split  = 'dev'
    Prompt = 'Which Orleans and Cosmos SDK versions are we on, where are package versions set, and which file reads graceconfig.json in the CLI?'
    Checks = @{ 'task-done' = { param($Run) $Run.Final -match '(?i)orleans' -and $Run.Final -match '\d+\.\d+\.\d+' } }
}
