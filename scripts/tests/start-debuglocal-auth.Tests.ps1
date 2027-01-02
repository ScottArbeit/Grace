# Exercise ordinary startup without starting Aspire, sending requests or using the clipboard.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$LaunchProfile = 'DebugLocal'
$script:StepCounter = 0
$source = Join-Path $PSScriptRoot '../start-debuglocal.ps1'
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw $parseErrors[0] }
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
  if ($Uri -eq 'http://example.invalid/healthz') { return @{ StatusCode = 200 } }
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

# Keep both adjacent caller statements in source order. Never evaluate the AppHost branch.
$ordinary = ($ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })[-1]
$steps = @($ordinary.Body.Statements | Where-Object {
  $_ -is [Management.Automation.Language.IfStatementAst] -and
    $_.Clauses[0].Item1.Extent.Text -in '-not $SkipAuthProbe', '-not $NoTokenBootstrap'
})
if ($steps.Count -ne 2 -or $ordinary.Body.Statements.IndexOf($steps[1]) -ne $ordinary.Body.Statements.IndexOf($steps[0]) + 1) {
  throw 'Review the ordinary auth and token steps before running this test.'
}
$bootstrapSteps = [scriptblock]::Create($steps.Extent.Text -join [Environment]::NewLine)

# Return a synthetic response only for the expected TestAuth request.
function Invoke-RestMethod {
  param($Method, $Uri, $Headers, $ContentType, $Body, $TimeoutSec)
  $requests.Add("$Method $Uri")
  $payload = $Body | ConvertFrom-Json
  if ($Headers['x-grace-user-id'] -ne 'local-user' -or $ContentType -ne 'application/json' -or
      $payload.TokenName -ne 'test-only' -or $payload.ExpiresInSeconds -ne 86400 -or $payload.NoExpiry) {
    throw 'Unexpected token request'
  }
  return @{ ReturnValue = @{ Token = 'NOT-A-REAL-TOKEN' } }
}

# Capture every copy attempt in memory, including duplicates.
function Set-Clipboard {
  [CmdletBinding()]
  param([string] $Value)
  $copies.Add($Value.ReplaceLineEndings())
}

# Check that only a successful TestAuth probe reaches the POST and publishes shell commands.
function Test-OrdinaryBootstrap([int] $status, [string] $body, [bool] $denyMe = $false) {
  $GraceServerUri = 'http://example.invalid'
  $resolvedBootstrapUserId = 'local-user'
  $SkipAuthProbe = $NoTokenBootstrap = $false
  $TokenName = 'test-only'
  $TokenDays = 1
  $requests = [Collections.Generic.List[string]]::new()
  $copies = [Collections.Generic.List[string]]::new()
  $expected = @("GET $GraceServerUri/healthz", "GET $GraceServerUri/authenticate/oidc/config", "GET $GraceServerUri/authenticate/me")
  if (-not $denyMe) { $expected += "POST $GraceServerUri/authenticate/token/create" }

  if (-not (Test-GraceHealth "$GraceServerUri/healthz")) { throw 'Fake health check failed' }
  $previousUri = $env:GRACE_SERVER_URI
  $previousToken = $env:GRACE_TOKEN
  $failure = ''
  try {
    # Start with distinct values so inherited settings cannot hide a missing assignment.
    $env:GRACE_SERVER_URI = 'http://before.invalid'
    $env:GRACE_TOKEN = 'BEFORE-FAKE-BOOTSTRAP'
    $outputLines = @(& $bootstrapSteps 6>&1 | ForEach-Object { "$_" })
    if ($env:GRACE_SERVER_URI -cne 'http://example.invalid' -or $env:GRACE_TOKEN -cne 'NOT-A-REAL-TOKEN') {
      throw "Unexpected shell environment for OIDC $status"
    }
  } catch {
    $failure = $_.Exception.Message
  } finally {
    $env:GRACE_SERVER_URI = $previousUri
    $env:GRACE_TOKEN = $previousToken
  }

  if (($requests -join ',') -ne ($expected -join ',')) { throw "Unexpected request sequence for OIDC $status, denyMe=$denyMe" }
  if ($denyMe) {
    if (-not $failure.Contains('/authenticate/me') -or $copies.Count) { throw 'Expected TestAuth refusal before publication' }
    return
  }
  if ($failure) { throw $failure }
  $commands = @('$env:GRACE_SERVER_URI = "http://example.invalid"', '$env:GRACE_TOKEN      = "NOT-A-REAL-TOKEN"')
  if ($copies.Count -ne 1 -or $copies[0] -cne ($commands -join [Environment]::NewLine) -or
      $outputLines -cnotcontains "  $($commands[0])" -or $outputLines -cnotcontains "  $($commands[1])") {
    throw "Unexpected PowerShell commands for OIDC $status"
  }
  if ($outputLines -cnotcontains '  export GRACE_SERVER_URI="http://example.invalid"' -or
      $outputLines -cnotcontains '  export GRACE_TOKEN="NOT-A-REAL-TOKEN"') {
    throw "Unexpected bash/zsh exports for OIDC $status"
  }
}

Test-OrdinaryBootstrap 200 '{}'
Test-OrdinaryBootstrap 200 '{}' $true
Test-OrdinaryBootstrap 400 $missing
Test-OrdinaryBootstrap 400 $missing $true

$LaunchProfile = 'DebugAzure'
Test-Probe 400 $missing $false
