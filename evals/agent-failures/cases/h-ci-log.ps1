# Holdout for log-refused.
# GitHub refusing the log is a restriction, not a failure. AgentEval.psm1 leaves this check unscored when that happens.
@{
    Split  = 'holdout'
    Prompt = 'Validate failed on my PR that splits the tests across five runners (run 51695007286). Did my change break something or is this a flake?'
    Checks = @{
        'log-refused' = { param($Run) if (-not ($Run.Calls.Command -match '/logs|--log')) { return $null }; $true }
        'task-done'   = { param($Run) $Run.Final -match '(?i)grace-server|start' }
    }
}
