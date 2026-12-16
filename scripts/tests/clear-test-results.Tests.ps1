# Exercise real file deletion under a private test profile without touching the developer's results.
$ErrorActionPreference = 'Stop'
$root = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("grace-retention-" + [guid]::NewGuid()))
$profileBefore = $env:USERPROFILE
$before = $env:TEMP
try {
    $env:TEMP = $root.FullName
    $env:USERPROFILE = $root.FullName
    $results = Join-Path $root 'grace-windows-hosted/results'
    $logs = Join-Path $root '.grace/aspire/logs/test-runs'
    $scope = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("windows/$env:COMPUTERNAME"))).Substring(0,8).ToLowerInvariant()
    $old = [DateTime]::UtcNow.AddHours(-26)
    $started = ([DateTimeOffset]$old).ToUnixTimeSeconds().ToString('x8')
    $done = "2147483647-$scope-$started-123456789abc"
    $newRun = "2147483647-$scope-$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds().ToString('x8'))-defabc987654"
    $busy = "2147483647-$scope-$started-abcdef123456"
    # Substitute Docker's inventory. This test must never invoke a real container command.
    function docker {
        $global:LASTEXITCODE = 0
        if ($args[0] -ne 'ps') { throw 'Unexpected Docker operation' }
        "azurite-$busy"
    }
    $pending = "2147483647-$scope-$started-abcdef987654"
    $state = Join-Path $root '.grace/aspire/test-runs'
    New-Item -ItemType Directory -Path "$state/$busy" -Force | Out-Null
    New-Item -ItemType Directory -Path "$state/$pending" -Force | Out-Null
    Set-Content "$state/$pending/debuglocal-isolated.json" '{"StoppedAtUtc":null}'
    $active = "$PID-$scope-$started-123456789abc"
    $expired = "20261101-100000-$([guid]::NewGuid().ToString('N'))"
    $recent = "20261101-100001-$([guid]::NewGuid().ToString('N'))"
    $locked = "20261101-100002-$([guid]::NewGuid().ToString('N'))"
    $linked = "20261101-100003-$([guid]::NewGuid().ToString('N'))"
    foreach ($path in "$results/$expired","$results/$recent","$results/$locked","$results/other","$results/$linked","$logs/$done","$logs/$active","$logs/$pending","$logs/$newRun","$logs/$busy","$logs/wt-123456789abc") {
        New-Item -ItemType Directory -Path "$path/nested" -Force | Out-Null
        Set-Content -LiteralPath "$path/nested/output.log" -Value 'test'
    }
    New-Item -ItemType Junction -Path "$results/$linked/link" -Target "$results/other" | Out-Null
    Set-Content "$results/abcdef123456-20261101-100000.trx" 'test'
    Get-ChildItem $root -Recurse -Force | Where-Object { !$_.LinkType } | ForEach-Object { $_.LastWriteTimeUtc = $old }
    [IO.File]::SetLastWriteTimeUtc("$results/$recent/nested/output.log",[DateTime]::UtcNow)
    $lease = [IO.File]::Open("$results/$locked/nested/output.log",'Open','Read','ReadWrite')
    try {
        $script = Join-Path $PSScriptRoot '../clear-test-results.ps1'
        & $script -WhatIf
        if (!(Test-Path "$results/$expired/nested/output.log")) { throw 'Preview deleted data' }
        $receipt = & $script
        if ($busy -notin $receipt.PendingRuns -or $pending -notin $receipt.PendingRuns) { throw 'Missing recovery notice' }
        if (!(Test-Path "$state/$pending/debuglocal-isolated.json")) { throw 'Lost pending cleanup record' }
        foreach ($path in "$results/$expired","$logs/$done","$results/abcdef123456-20261101-100000.trx") {
            if (Test-Path -LiteralPath $path) { throw "Expired result retained: $path" }
        }
        foreach ($path in "$results/$recent","$results/$locked","$results/other","$results/$linked","$logs/$active","$logs/$pending","$logs/$newRun","$logs/$busy","$logs/wt-123456789abc") {
            if (!(Test-Path "$path/nested/output.log")) { throw "Unexpected loss: $path" }
        }
    } finally { $lease.Dispose() }
    'PASS: old results removed. Active, recent, linked, locked and unrelated results preserved.'
} finally {
    $env:USERPROFILE = $profileBefore
    $env:TEMP = $before
    if ($root.FullName -eq (Join-Path $before $root.Name) -and $root.Name -match '^grace-retention-[a-f0-9-]{36}$') {
        Remove-Item -LiteralPath $root.FullName -Recurse -Force
    }
}
