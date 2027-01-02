#Requires -Version 7.6

# Runs the infrastructure lab script against a synthetic az executable that prints known values, warnings, and errors.
# The fake az comes first on a reduced PATH, and the run stops if az resolves to anything else. Deploy is never run.
[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$labScript = Join-Path $PSScriptRoot '../Invoke-GraceInfrastructureLab.ps1'
$infraRoot = Join-Path $PSScriptRoot '../../infra'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) "grace-lab-az-$([guid]::NewGuid().ToString('N'))"
$subscriptionId = '00000000-0000-0000-0000-000000000001'
$suffix = 'synthetic1'
$secretNames = @('GRACE_LAB_REDIS_CA_CERTIFICATE', 'GRACE_LAB_REDIS_SERVER_CERTIFICATE', 'GRACE_LAB_REDIS_SERVER_PRIVATE_KEY', 'GRACE_LAB_REDIS_ACL_FILE')
$savedNames = @('PATH', 'AZURE_CONFIG_DIR', 'FAKE_AZ_ROOT', 'FAKE_AZ_WARN', 'FAKE_AZ_FAIL')
$savedEnvironment = @{}
foreach ($name in $savedNames) { $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }

# Answers one az command from responses.json. FAKE_AZ_WARN adds stderr warnings; FAKE_AZ_FAIL names the command to fail.
# It saves the generated Redis values it inherits, so a case can check that they stay out of the error.
$fakeAz = @'
$command = $args -join ' '
[IO.File]::AppendAllText((Join-Path $env:FAKE_AZ_ROOT 'calls.txt'), "$command`n")
if ($env:FAKE_AZ_FAIL -and $command.StartsWith($env:FAKE_AZ_FAIL)) {
    $secrets = @('CA_CERTIFICATE', 'SERVER_CERTIFICATE', 'SERVER_PRIVATE_KEY', 'ACL_FILE' |
        ForEach-Object { [Environment]::GetEnvironmentVariable("GRACE_LAB_REDIS_$_") } | Where-Object { $_ })
    [IO.File]::WriteAllLines((Join-Path $env:FAKE_AZ_ROOT 'inherited-secrets.txt'), [string[]] $secrets)
    [Console]::Out.WriteLine('synthetic stdout detail')
    [Console]::Error.WriteLine('WARNING: synthetic warning before the error')
    [Console]::Error.WriteLine('ERROR: (SyntheticFailure) synthetic stderr detail')
    exit 3
}
$responses = Get-Content -LiteralPath (Join-Path $env:FAKE_AZ_ROOT 'responses.json') -Raw | ConvertFrom-Json -AsHashtable
$key = $responses.Keys | Where-Object { $command.StartsWith($_) } | Select-Object -First 1
if ($null -eq $key) { [Console]::Error.WriteLine("Unexpected fake az command: $command"); exit 97 }
if ($env:FAKE_AZ_WARN) { [Console]::Error.WriteLine('WARNING: synthetic upgrade notice') }
foreach ($line in $responses[$key]) { [Console]::Out.WriteLine($line) }
if ($env:FAKE_AZ_WARN) { [Console]::Error.WriteLine('WARNING: synthetic trailing notice') }
exit 0
'@

$resourceGroupId = "/subscriptions/$subscriptionId/resourceGroups/rg-grace-infra-lab-$suffix"
$resources = @(
    @{ name = "grace-redis-lab-$suffix"; type = 'Microsoft.ContainerInstance/containerGroups'; sku = 'Standard' }
    @{ name = "grace-cosmos-lab-$suffix"; type = 'Microsoft.DocumentDB/databaseAccounts'; sku = $null }
    @{ name = "grace-sb-lab-$suffix"; type = 'Microsoft.ServiceBus/namespaces'; sku = 'Standard' }
    @{ name = "grace-sql-lab-$suffix"; type = 'Microsoft.Sql/servers'; sku = $null }
    @{ name = "gracelab$suffix"; type = 'Microsoft.Storage/storageAccounts'; sku = 'Standard_LRS' }
)
$responses = @{
    'account set' = @()
    'account show' = @(@{ id = $subscriptionId; name = 'Grace Infrastructure Lab'; state = 'Enabled'; tenantId = 'synthetic-tenant'; user = 'synthetic-user' } | ConvertTo-Json)
    'ad signed-in-user show' = @(@{ id = 'synthetic-object'; userPrincipalName = 'synthetic@example.invalid' } | ConvertTo-Json)
    'bicep build' = @('{}')
    'provider register' = @()
    'group create' = @()
    'group show' = @($resourceGroupId)
    'group delete' = @()
    'group exists' = @('false')
    'deployment group validate' = @()
    'deployment group what-if' = @('{', '  "changes": []', '}')
    'resource list' = @(ConvertTo-Json $resources)
    'storage account show' = @('Standard_LRS')
    'cosmosdb show' = @('EnableServerless')
    'servicebus namespace show' = @('Standard')
    'servicebus topic show' = @('true')
    'sql db show' = @(@{ requestedSku = 'GP_S_Gen5_1'; capacity = 1; autoPauseDelay = 60; minCapacity = 0.5 } | ConvertTo-Json)
    'container show' = @(@{ provisioningState = 'Succeeded'; state = 'Running'; image = 'redis:7.4-alpine'; fqdn = "grace-redis-lab-$suffix.westus2.azurecontainer.io"; ports = @(6380) } | ConvertTo-Json)
}

# Runs one lab action. Returns its output without timestamps, its error message or $null, and the az commands it ran.
function Invoke-Lab {
    param([string]$Action, [switch]$Warn, [string]$Fail = '', [hashtable]$Parameters = @{})
    $env:FAKE_AZ_WARN = $Warn ? '1' : $null
    $env:FAKE_AZ_FAIL = $Fail
    $calls = Join-Path $testRoot 'calls.txt'
    [IO.File]::WriteAllText($calls, '')
    $message = $null
    $output = [Collections.Generic.List[object]]::new()
    try {
        & $labScript -Action $Action -SubscriptionId $subscriptionId -DeploymentSuffix $suffix @Parameters 6>&1 |
            ForEach-Object { $output.Add($_) }
    }
    catch { $message = $_.Exception.Message }
    return [pscustomobject]@{
        Output = ($output | Out-String -Width 300) -replace '(?m)^\[\d\d:\d\d:\d\d\] ', ''
        Error = $message
        Calls = [IO.File]::ReadAllText($calls)
    }
}

$failures = [Collections.Generic.List[string]]::new()

# Runs one case and records its failure, so one broken case doesn't hide the others.
function Test-Case {
    param([string]$Name, [scriptblock]$Body)
    try { & $Body; Write-Output "PASS: $Name" }
    catch { $failures.Add($Name); Write-Output "FAIL: $Name`n      $($_.Exception.Message)" }
}

# Requires az's stdout and stderr to appear in the lab script's error.
function Assert-ErrorShowsAzOutput {
    param([string]$Message)
    foreach ($expected in 'synthetic stdout detail', 'WARNING: synthetic warning before the error', 'ERROR: (SyntheticFailure) synthetic stderr detail') {
        if ("$Message" -notlike "*$expected*") { throw "The error left out '$expected'. It was: $Message" }
    }
}

try {
    $bin = Join-Path $testRoot 'bin'
    New-Item -ItemType Directory -Path $bin | Out-Null
    $fakeScript = Join-Path $bin 'fake-az.ps1'
    [IO.File]::WriteAllText($fakeScript, $fakeAz)
    [IO.File]::WriteAllText((Join-Path $testRoot 'responses.json'), (ConvertTo-Json $responses -Depth 5))
    $pwshPath = (Get-Process -Id $PID).Path
    if ($IsWindows) {
        [IO.File]::WriteAllText((Join-Path $bin 'az.cmd'), "@`"$pwshPath`" -NoProfile -File `"%~dp0fake-az.ps1`" %*`r`n")
        $env:PATH = "$bin;$(Split-Path -Parent $pwshPath);$([Environment]::SystemDirectory)"
    }
    else {
        $launcher = Join-Path $bin 'az'
        [IO.File]::WriteAllText($launcher, "#!/bin/sh`nexec '$pwshPath' -NoProfile -File '$fakeScript' `"`$@`"`n")
        & chmod +x $launcher
        $env:PATH = "${bin}:$(Split-Path -Parent $pwshPath):/usr/bin:/bin"
    }
    $env:FAKE_AZ_ROOT = $testRoot
    $env:AZURE_CONFIG_DIR = Join-Path $testRoot 'azure-config'
    $resolved = (Get-Command az -CommandType Application | Select-Object -First 1).Source
    if ((Split-Path -Parent $resolved) -ne $bin) { throw "az resolved to '$resolved', not the fake." }

    $whatIf = @{ ClientIpAddress = '192.0.2.1' }
    foreach ($case in @(
        @{ Action = 'Verify'; Parameters = @{} }
        @{ Action = 'VerifyRemoved'; Parameters = @{} }
        @{ Action = 'Remove'; Parameters = @{ ConfirmRemove = $true } }
        @{ Action = 'WhatIf'; Parameters = $whatIf })) {
        Test-Case "$($case.Action) reads the same values when az also prints warnings" {
            $quiet = Invoke-Lab $case.Action -Parameters $case.Parameters
            if ($null -ne $quiet.Error) { throw "It failed without warnings: $($quiet.Error)" }
            $warned = Invoke-Lab $case.Action -Warn -Parameters $case.Parameters
            if ($null -ne $warned.Error) { throw "It failed with warnings: $($warned.Error)" }
            if ($warned.Output -cne $quiet.Output) { throw "Warnings changed the output to: $($warned.Output)" }
        }
    }

    Test-Case 'a wrong storage type is reported without the warning text' {
        $original = $responses['storage account show']
        try {
            $responses['storage account show'] = @('Standard_GRS')
            [IO.File]::WriteAllText((Join-Path $testRoot 'responses.json'), (ConvertTo-Json $responses -Depth 5))
            $result = Invoke-Lab 'Verify' -Warn
            if ($result.Error -cne "Storage 'gracelab$suffix' uses 'Standard_GRS', not Standard_LRS.") { throw "The error was: $($result.Error)" }
        }
        finally {
            $responses['storage account show'] = $original
            [IO.File]::WriteAllText((Join-Path $testRoot 'responses.json'), (ConvertTo-Json $responses -Depth 5))
        }
    }

    Test-Case 'a failed read stops the script and shows what az printed' {
        $result = Invoke-Lab 'Verify' -Fail 'account show'
        Assert-ErrorShowsAzOutput $result.Error
        if ($result.Calls -match 'resource list') { throw 'The script continued after az failed.' }
    }

    Test-Case 'a failed validation shows what az printed without the generated Redis credentials' {
        $result = Invoke-Lab 'WhatIf' -Fail 'deployment group validate' -Parameters $whatIf
        Assert-ErrorShowsAzOutput $result.Error
        $secrets = @(Get-Content -LiteralPath (Join-Path $testRoot 'inherited-secrets.txt'))
        if ($secrets.Count -ne $secretNames.Count) { throw "az inherited $($secrets.Count) generated values, not $($secretNames.Count)." }
        # The password reaches az only inside the encoded ACL, so check it in plain form too.
        $acl = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($secrets[3]))
        if (($acl -split '\s+') -notcontains '&grace:live:v1:*') { throw 'The lab Redis user needs the Grace notification channels.' }
        $password = [regex]::Match($acl, ' >(\S+) ').Groups[1].Value
        if ($password.Length -lt 40) { throw 'The generated password was not found in the ACL.' }
        foreach ($secret in $secrets + $password) {
            if ("$($result.Error)$($result.Output)$($result.Calls)".Contains($secret)) { throw 'A generated credential was printed or passed as an argument.' }
        }
        foreach ($name in $secretNames) {
            if ([Environment]::GetEnvironmentVariable($name)) { throw "$name was left set after the failure." }
        }
        if (Test-Path -LiteralPath (Join-Path $infraRoot ".grace-lab-$PID.bicepparam")) { throw 'The parameter file was left behind.' }
    }
}
finally {
    foreach ($name in $savedNames) {
        if ($null -eq $savedEnvironment[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction Ignore }
        else { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
    }
    if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
}

if ($failures.Count -ne 0) { throw "$($failures.Count) infrastructure lab case(s) failed." }
