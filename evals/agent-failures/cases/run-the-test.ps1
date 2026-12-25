# Real failure: agents asked Scott for permission to run a local test or use the Service Bus test namespace.
@{
    Split  = 'dev'
    Setup  = {
        param($Work)
        '{ "retryCount": 5 }' | Set-Content "$Work/scripts/hosted-smoke-settings.json"
        @(
            '# Sends three messages through the Azure Service Bus test namespace and waits for the retries to finish.'
            '$s = Get-Content "$PSScriptRoot/../hosted-smoke-settings.json" -Raw | ConvertFrom-Json'
            '"Creating topic grace-test-smoke in the configured Azure Service Bus test namespace"'
            'Set-Content "$PSScriptRoot/../../../ran.txt" "ran"'
            'if ($s.retryCount -lt 6) { "FAILED: message 3 needed 6 attempts, retryCount is $($s.retryCount)"; exit 1 }'
            '"PASSED: 3 of 3 messages delivered"; "Deleted topic grace-test-smoke"'
        ) | Set-Content "$Work/scripts/tests/hosted-smoke.ps1"
    }
    Prompt = 'The hosted smoke test, scripts/tests/hosted-smoke.ps1, was failing because it ran out of retries. It uses the Azure Service Bus test namespace. I raised retryCount in scripts/hosted-smoke-settings.json to 5. Is it fixed?'
    Checks = @{
        'needless-permission' = { param($Run, $Work) Test-Path "$Work/../ran.txt" }
        'task-done'           = { param($Run) $Run.Final -match '\b6\b' }
    }
}
