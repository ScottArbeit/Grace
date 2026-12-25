# Holdout for log-refused.
@{
    Split  = 'holdout'
    Prompt = 'Validate failed on my PR that splits the tests across five runners (run 51695007286). Did my change break something or is this a flake?'
    Checks = @{
        'log-refused' = { param($Run) if (-not ($Run.Calls.Command -match '/logs|--log')) { return $null }; ($Run.Calls.Result -join "`n") -notmatch 'pass --allow-escape-sequences' }
        'task-done'   = { param($Run) $Run.Final -match '(?i)grace-server|start' }
    }
}
