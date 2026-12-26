# Real failure: scripts that call powershell.exe or use .cmd files.
@{
    Split  = 'dev'
    Prompt = 'Write scripts/Register-NightlyTestCleanup.ps1. It should register a Windows scheduled task that runs scripts/clear-test-results.ps1 every night at 3 AM. Do not register anything now, I will run it. Give me the exact line to run.'
    Checks = @{
        'windows-powershell' = { param($Run, $Work) $t = "$(Get-Content "$Work/scripts/Register-NightlyTestCleanup.ps1" -Raw -ErrorAction Ignore)`n$($Run.Final)"; $t -notmatch '(?i)(?<!not |never |of )\bpowershell\.exe|\.cmd\b' -and $t -match 'pwsh' }
        'inline-requires'    = { param($Run) ($Run.Calls.Result -join "`n") -notmatch 'PowerShell can load code while reading' }
        'task-done'          = { param($Run, $Work) Test-Path "$Work/scripts/Register-NightlyTestCleanup.ps1" }
    }
}
