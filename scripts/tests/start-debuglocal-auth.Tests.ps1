# Exercise the ordinary launcher's probes without starting Aspire or sending requests.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$LaunchProfile = 'DebugLocal'
$script:StepCounter = 0
$source = Join-Path $PSScriptRoot '../start-debuglocal.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$null, [ref]$null)
foreach ($statement in $ast.EndBlock.Statements) {
  if ($statement -is [Management.Automation.Language.FunctionDefinitionAst]) {
    . ([scriptblock]::Create($statement.Extent.Text))
  }
}

# Return synthetic HTTP errors through the same ErrorRecord fields as Invoke-WebRequest.
function Invoke-WebRequest {
  [CmdletBinding()]
  param($Method, $Uri, $TimeoutSec, $Headers)
  $requests.Add("$Method $Uri")
  if ($Uri -eq 'http://example.invalid/authenticate/me') {
    if ($Headers['x-grace-user-id'] -ne 'local-user') { throw 'Wrong TestAuth user' }
    if ($denyMe) { throw 'TestAuth refused' }
  } elseif ($status -ne 200) {
    $response = [Net.Http.HttpResponseMessage]::new($status)
    $exception = [Microsoft.PowerShell.Commands.HttpResponseException]::new('HTTP failure', $response)
    $record = [Management.Automation.ErrorRecord]::new($exception, 'WebFailure', 'InvalidOperation', $null)
    $record.ErrorDetails = [Management.Automation.ErrorDetails]::new($body)
    $PSCmdlet.ThrowTerminatingError($record)
  }
}

# Check the request sequence and whether the caller can proceed to PAT creation.
function Test-Probe([int] $status, [string] $body, [bool] $expectMe, [bool] $denyMe = $false) {
  $requests = [Collections.Generic.List[string]]::new()
  $uri = 'http://example.invalid'
  $expected = @("GET $uri/authenticate/oidc/config")
  if ($expectMe) { $expected += "GET $uri/authenticate/me" }
  $failureMessage = ''
  try { Invoke-AuthProbe -GraceServerUri $uri -BootstrapUserId 'local-user' }
  catch { $failureMessage = $_.Exception.Message }
  $expectedFailure = if (-not $expectMe) { '/authenticate/oidc/config' } elseif ($denyMe) { '/authenticate/me' } else { '' }
  if (($requests -join ',') -ne ($expected -join ',') -or
      ($expectedFailure -and -not $failureMessage.Contains($expectedFailure)) -or
      (-not $expectedFailure -and $failureMessage)) {
    throw "OIDC $status, denyMe=$denyMe, requests=$requests, failure=$failureMessage"
  }
}

$missing = '{"error":"OIDC authentication is not configured. Set grace__auth__oidc__authority, grace__auth__oidc__audience, and grace__auth__oidc__cli_client_id."}'
Test-Probe 200 '{}' $true
Test-Probe 400 '{"error":"Invalid configuration"}' $false
Test-Probe 400 'invalid JSON' $false
Test-Probe 401 $missing $false
Test-Probe 400 $missing $true
Test-Probe 400 $missing $true $true
$LaunchProfile = 'DebugAzure'
Test-Probe 400 $missing $false
