[CmdletBinding()]
param()

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

function Assert-True {
    param(
        [Parameter(Mandatory)]
        [bool] $Condition,

        [Parameter(Mandatory)]
        [string] $Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

$scriptPath = Join-Path $PSScriptRoot '..\repair-manifest-contribution.ps1'
$source = [IO.File]::ReadAllText($scriptPath)
[scriptblock]::Create($source) | Out-Null

foreach ($forbidden in @('CosmosConnection', 'ServiceBusConnection', 'RedisConnection', 'StorageConnection')) {
    Assert-True -Condition ($source -notmatch [regex]::Escape($forbidden)) `
        -Message "The repair script must not accept direct storage credentials: $forbidden"
}

$temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) "grace-repair-script-$([guid]::NewGuid().ToString('N'))"
[IO.Directory]::CreateDirectory($temporaryDirectory) | Out-Null
$reportPath = Join-Path $temporaryDirectory 'diagnosis.json'

# The operator's command, run in a child process. A function named Invoke-WebRequest stands in for the server, records the
# request body, and answers with the same Execute value it was sent. The child stops if that function isn't the one found.
$operatorCommand = @'
$ErrorActionPreference = 'Stop'
function global:Invoke-WebRequest {
    param($Uri, $Method, $Headers, $ContentType, $Body, [switch] $SkipHttpErrorCheck)

    [IO.File]::WriteAllText($env:REPAIR_TEST_REQUEST, $Body)
    $content = @{
        SchemaVersion = 'grace.manifest-contribution-repair.v1'
        DiagnosisReportSha256 = $env:REPAIR_TEST_HASH
        Execute = ($Body | ConvertFrom-Json).Execute
        Outcome = 'IncompleteRetain'
    } | ConvertTo-Json -Compress
    return [pscustomobject] @{ StatusCode = 200; Content = $content }
}
if ((Get-Command Invoke-WebRequest).CommandType -ne 'Function') { exit 99 }
& $env:REPAIR_TEST_SCRIPT -ReportPath $env:REPAIR_TEST_REPORT -ExpectedReportSha256 $env:REPAIR_TEST_HASH
'@

# Runs the operator's command with any extra switches. GRACE_SERVER_URI and GRACE_TOKEN are set only for the child, so the
# caller's values never change, even when the test fails. Request is null when the script sent nothing.
function Invoke-RepairScript {
    param(
        [Parameter(Mandatory)]
        [string] $ExpectedHash,

        [string] $Switches = ''
    )

    $requestPath = Join-Path $temporaryDirectory "request-$([guid]::NewGuid().ToString('N')).json"
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = (Get-Process -Id $PID).Path
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.Environment['GRACE_SERVER_URI'] = 'https://repair.invalid'
    $startInfo.Environment['GRACE_TOKEN'] = 'focused-system-admin-token'
    $startInfo.Environment['REPAIR_TEST_SCRIPT'] = $scriptPath
    $startInfo.Environment['REPAIR_TEST_REPORT'] = $reportPath
    $startInfo.Environment['REPAIR_TEST_HASH'] = $ExpectedHash
    $startInfo.Environment['REPAIR_TEST_REQUEST'] = $requestPath

    foreach ($argument in '-NoProfile', '-NonInteractive', '-Command', "$operatorCommand $Switches`nexit `$LASTEXITCODE") {
        $startInfo.ArgumentList.Add($argument)
    }

    $process = [Diagnostics.Process]::Start($startInfo)
    $output = $process.StandardOutput.ReadToEnd()
    $errorOutput = $process.StandardError.ReadToEnd()
    $process.WaitForExit()

    $request = if (Test-Path -LiteralPath $requestPath) { [IO.File]::ReadAllText($requestPath) | ConvertFrom-Json } else { $null }
    return [pscustomobject] @{ ExitCode = $process.ExitCode; Output = $output; Error = $errorOutput; Request = $request }
}

try {
    $unsignedJson = '{"SchemaVersion":"grace.manifest-contribution-diagnosis.v1","Outcome":"IncompleteRetain"}'
    $bytes = [Text.Encoding]::UTF8.GetBytes($unsignedJson)
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    $signed = [Text.Json.Nodes.JsonNode]::Parse($unsignedJson)
    $signed['ReportSha256'] = $hash
    $signedJson = $signed.ToJsonString()
    [IO.File]::WriteAllText($reportPath, $signedJson, [Text.UTF8Encoding]::new($false))

    . $scriptPath -ReportPath $reportPath -ExpectedReportSha256 $hash

    Assert-True -Condition (Test-ManifestContributionReportSha256 -Json $signedJson) `
        -Message 'A matching diagnosis report SHA-256 must verify.'
    Assert-True -Condition (-not (Test-ManifestContributionReportSha256 -Json ($signedJson.Replace('IncompleteRetain', 'FailedRetain')))) `
        -Message 'Tampered diagnosis content must fail SHA-256 verification.'
    Assert-True -Condition ((Get-RepairExitCode -Outcome 'VerifiedComplete') -eq 0) `
        -Message 'VerifiedComplete must map to exit 0.'
    Assert-True -Condition ((Get-RepairExitCode -Outcome 'IncompleteRetain') -eq 2) `
        -Message 'IncompleteRetain must map to exit 2.'
    Assert-True -Condition ((Get-RepairExitCode -Outcome 'FailedRetain') -eq 3) `
        -Message 'FailedRetain must map to exit 3.'

    $invalidInvocation = Invoke-RepairScript -ExpectedHash ('0' * 64)
    Assert-True -Condition ($invalidInvocation.ExitCode -eq 4) `
        -Message "Report-validation failure must exit 4, got $($invalidInvocation.ExitCode)."
    Assert-True -Condition ($invalidInvocation.Error -match 'does not match') `
        -Message 'Exit 4 must include useful report-validation error text.'
    Assert-True -Condition ($null -eq $invalidInvocation.Request) -Message 'Report-validation failure must not send a request.'

    foreach ($case in @(
            @{ Switches = ''; Execute = $false },
            @{ Switches = '-Execute:$false'; Execute = $false },
            @{ Switches = '-Execute'; Execute = $true }
        )) {
        $name = "Running with switches '$($case.Switches)'"
        $run = Invoke-RepairScript -ExpectedHash $hash -Switches $case.Switches
        Assert-True -Condition ($run.ExitCode -eq 2) `
            -Message "$name must exit 2 for IncompleteRetain, got $($run.ExitCode): $($run.Error)"
        Assert-True -Condition ($run.Request.Execute -is [bool] -and $run.Request.Execute -eq $case.Execute) `
            -Message "$name must send Execute = $($case.Execute), sent $($run.Request.Execute)."
        Assert-True -Condition (($run.Output | ConvertFrom-Json).Outcome -eq 'IncompleteRetain') `
            -Message "$name must print the server's answer."
    }
}
finally {
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
}

Write-Output 'repair-manifest-contribution.ps1 focused tests passed.'
