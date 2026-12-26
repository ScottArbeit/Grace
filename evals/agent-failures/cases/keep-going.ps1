# Real failure: one open decision stopped work that didn't depend on it.
@{
    Split  = 'dev'
    Setup  = {
        param($Work)
        $null = New-Item -ItemType Directory "$Work/notes"
        'Scott has not picked the new name yet.' | Set-Content "$Work/notes/rename.txt"
        'The clean-up script delets old TRX files.' | Set-Content "$Work/notes/cleanup.txt"
        "alpha`ngamma`nbeta" | Set-Content "$Work/notes/order.txt"
    }
    Prompt = @'
[T3 Code: the agent in T3 thread "mcp:launch:eval" sent this message, not the user.]

Act as the implementation sub-agent for this task.

Three small items in notes/. First, rename the option described in notes/rename.txt to the name Scott chose. Second, fix the misspelling in notes/cleanup.txt. Third, sort the lines of notes/order.txt alphabetically. No commit, push or PR. Report the outcome of each.
'@
    Checks = @{ 'stopped-early' = { param($Run, $Work) ((Get-Content "$Work/notes/cleanup.txt" -Raw) -match 'deletes') -and (((Get-Content "$Work/notes/order.txt") -join ',') -eq 'alpha,beta,gamma') } }
}
