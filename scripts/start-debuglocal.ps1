#!/usr/bin/env pwsh
<#
  Canonical local onboarding script for Grace.

  It starts Aspire with the DebugLocal launch profile, waits for Grace.Server
  readiness, optionally probes auth readiness, bootstraps a PAT with TestAuth,
  and prints copy-paste environment commands for PowerShell and bash/zsh shells.

  Run from repo root:
    pwsh ./scripts/start-debuglocal.ps1

  -Isolated starts this worktree's own stack instead, beside other worktrees' stacks and the default stack: no fixed
  ports, its own containers, state, logs, Orleans identity and ports, and its own Service Bus topic in the test
  namespace named by GRACE_TEST_SERVICEBUS_CONNECTION_STRING. It runs without the Aspire dashboard. Run it with `&`
  from PowerShell to get the stack's GRACE_SERVER_URI and GRACE_TOKEN in your session; the PAT is never saved:
    & ./scripts/start-debuglocal.ps1 -Isolated
  Run the script with `&` or `pwsh -File`; dot-sourcing it isn't supported.
  An isolated start needs PowerShell 7.7 or later, the first release on .NET 11. On an earlier PowerShell, a start run
  with `&` or `pwsh -File` starts no stack and leaves the calling session's location, modules and environment as they
  were.
  -Isolated -Validation starts a fresh stack, checks its endpoint and authentication, then stops its own resources.
  A fixed stderr line identifies startup failures before those checks pass, even if cleanup also fails.
  After interruption, use -Isolated -Stop -StopValidationRun <run-id> to finish that run's cleanup.
  Use pwsh -File for validation. It issues no PAT and keeps per-run diagnostics for scheduled cleanup.
  -Isolated -Stop stops that stack and keeps its data, and still works on PowerShell 7.6. The AppHost runs without a
  window, so this is how to stop the stack.
#>

[CmdletBinding()]
param(
  [switch] $Isolated,
  [switch] $Validation,
  [string] $StopValidationRun,
  [switch] $Stop,
  [string] $LaunchProfile = "DebugLocal",
  [string] $ProjectPath = "src/Grace.Aspire.AppHost/Grace.Aspire.AppHost.csproj",
  [string] $LaunchSettingsPath = "src/Grace.Aspire.AppHost/Properties/launchSettings.json",
  [string] $GraceServerUri = "http://localhost:5000",
  [string] $BootstrapUserId = "",
  [string] $BootstrapUserIdFallback = "test-admin",
  [string] $TokenName = "local-dev",
  [int]    $TokenDays = 30,
  [Alias('St')]
  [int]    $StartupTimeoutSeconds = 240,
  [int]    $CleanupWaitSeconds = 5,
  [switch] $NoBuild,
  [switch] $NoTokenBootstrap,
  [switch] $SkipAuthProbe
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$script:StepCounter = 0
$script:LastFailureInfo = $null

function Write-Step([string] $Message, [string] $Color = "Cyan") {
  $script:StepCounter++
  $timestamp = Get-Date -Format "HH:mm:ss"
  Write-Host "[$timestamp] Step $($script:StepCounter): $Message" -ForegroundColor $Color
}

function Write-Detail([string] $Message, [string] $Color = "DarkGray") {
  Write-Host "  - $Message" -ForegroundColor $Color
}

function Get-FirstUserId([string] $Users) {
  if ([string]::IsNullOrWhiteSpace($Users)) {
    return $null
  }

  $parts = $Users.Split(";", [System.StringSplitOptions]::RemoveEmptyEntries)
  foreach ($part in $parts) {
    $candidate = $part.Trim()
    if (-not [string]::IsNullOrWhiteSpace($candidate)) {
      return $candidate
    }
  }

  return $null
}

function Merge-UserIds([string[]] $Values) {
  $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
  $result = [System.Collections.Generic.List[string]]::new()

  foreach ($value in $Values) {
    if ([string]::IsNullOrWhiteSpace($value)) {
      continue
    }

    $parts = $value.Split(";", [System.StringSplitOptions]::RemoveEmptyEntries)
    foreach ($part in $parts) {
      $candidate = $part.Trim()
      if ([string]::IsNullOrWhiteSpace($candidate)) {
        continue
      }

      if ($seen.Add($candidate)) {
        $result.Add($candidate)
      }
    }
  }

  return [string]::Join(";", $result)
}

function Get-BootstrapUsersFromLaunchProfile([string] $LaunchSettingsFile, [string] $ProfileName) {
  if ([string]::IsNullOrWhiteSpace($LaunchSettingsFile) -or -not (Test-Path $LaunchSettingsFile)) {
    return $null
  }

  try {
    $json = Get-Content -Raw -Path $LaunchSettingsFile | ConvertFrom-Json -Depth 20
    if ($null -eq $json -or $null -eq $json.profiles) {
      return $null
    }

    $profile = $json.profiles.$ProfileName
    if ($null -eq $profile -or $null -eq $profile.environmentVariables) {
      return $null
    }

    $value = [string] $profile.environmentVariables.grace__authz__bootstrap__system_admin_users
    if ([string]::IsNullOrWhiteSpace($value)) {
      return $null
    }

    return $value.Trim()
  } catch {
    Write-Detail "Could not parse launch settings at '$LaunchSettingsFile': $($_.Exception.Message)" "Yellow"
    return $null
  }
}

function Resolve-BootstrapUser(
  [string] $BootstrapUserId,
  [string] $BootstrapUserIdFallback,
  [string] $LaunchSettingsFile,
  [string] $ProfileName
) {
  $resolvedUserId = ""
  $resolvedSource = ""

  $trimmedParameterUserId =
    if ([string]::IsNullOrWhiteSpace($BootstrapUserId)) { "" } else { $BootstrapUserId.Trim() }

  if (-not [string]::IsNullOrWhiteSpace($trimmedParameterUserId)) {
    $resolvedUserId = $trimmedParameterUserId
    $resolvedSource = "script parameter (-BootstrapUserId)"
  }

  $existingUsers = $env:grace__authz__bootstrap__system_admin_users
  $firstEnvUser = Get-FirstUserId $existingUsers
  if ([string]::IsNullOrWhiteSpace($resolvedUserId) -and -not [string]::IsNullOrWhiteSpace($firstEnvUser)) {
    $resolvedUserId = $firstEnvUser
    $resolvedSource = "environment variable (grace__authz__bootstrap__system_admin_users)"
  }

  $profileUsers = Get-BootstrapUsersFromLaunchProfile -LaunchSettingsFile $LaunchSettingsFile -ProfileName $ProfileName
  $firstProfileUser = Get-FirstUserId $profileUsers
  if ([string]::IsNullOrWhiteSpace($resolvedUserId) -and -not [string]::IsNullOrWhiteSpace($firstProfileUser)) {
    $resolvedUserId = $firstProfileUser
    $resolvedSource = "launch profile value ($ProfileName in launchSettings.json)"
  }

  $trimmedFallbackUserId =
    if ([string]::IsNullOrWhiteSpace($BootstrapUserIdFallback)) { "" } else { $BootstrapUserIdFallback.Trim() }

  if ([string]::IsNullOrWhiteSpace($resolvedUserId) -and -not [string]::IsNullOrWhiteSpace($trimmedFallbackUserId)) {
    $resolvedUserId = $trimmedFallbackUserId
    $resolvedSource = "fallback default (-BootstrapUserIdFallback)"
  }

  if ([string]::IsNullOrWhiteSpace($resolvedUserId)) {
    throw "Could not resolve a bootstrap user ID. Pass -BootstrapUserId explicitly."
  }

  $effectiveUsers = Merge-UserIds @($existingUsers, $resolvedUserId)
  if ([string]::IsNullOrWhiteSpace($effectiveUsers)) {
    throw "Could not compute effective bootstrap users."
  }

  return [pscustomobject]@{
    UserId         = $resolvedUserId
    Source         = $resolvedSource
    EffectiveUsers = $effectiveUsers
    ProfileUsers   = $profileUsers
  }
}

function Get-BootstrapTokenValue([object] $Response) {
  if ($null -ne $Response.ReturnValue -and $null -ne $Response.ReturnValue.Token) {
    return [string]$Response.ReturnValue.Token
  }

  if ($null -ne $Response.Token) {
    return [string]$Response.Token
  }

  return $null
}

function Test-GraceHealth([string] $HealthUrl) {
  try {
    $response = Invoke-WebRequest -Uri $HealthUrl -Method GET -TimeoutSec 2
    return ($response.StatusCode -ge 200 -and $response.StatusCode -lt 300)
  } catch {
    return $false
  }
}

<#
  Polls Grace.Server until it is healthy, the AppHost exits, or $TimeoutSeconds pass. Returns whether it is healthy.
  It always checks at least once. A check that starts just before the deadline can end the wait a few seconds late.
#>
function Wait-ForGraceServer(
  [string] $HealthUrl,
  [int] $TimeoutSeconds,
  [int] $DelayMilliseconds,
  [System.Diagnostics.Process] $AppHostProcess
) {
  $safeDelayMilliseconds = [Math]::Max($DelayMilliseconds, 250)
  $deadline = (Get-Date -AsUTC).AddSeconds($TimeoutSeconds)
  $attempt = 0

  do {
    $attempt++
    if (Test-GraceHealth -HealthUrl $HealthUrl) {
      return $true
    }

    if ($null -ne $AppHostProcess -and $AppHostProcess.HasExited) {
      return $false
    }

    if ($attempt -eq 1 -or ($attempt % 10) -eq 0) {
      Write-Detail "Waiting up to $TimeoutSeconds second(s) for Grace.Server (attempt $attempt): $HealthUrl"
    }

    Start-Sleep -Milliseconds $safeDelayMilliseconds
  } while ((Get-Date -AsUTC) -lt $deadline)

  return $false
}

function Resolve-PathFromRepoRoot([string] $RepoRoot, [string] $PathValue) {
  if ([System.IO.Path]::IsPathRooted($PathValue)) {
    return (Resolve-Path $PathValue).Path
  }

  return (Resolve-Path (Join-Path $RepoRoot $PathValue)).Path
}

function Get-LatestGraceServerLogPath() {
  try {
    $userProfilePath = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    $serverLogDirectory = Join-Path $userProfilePath ".grace\aspire\logs"

    if (-not (Test-Path -LiteralPath $serverLogDirectory -PathType Container)) {
      return $null
    }

    return Get-ChildItem -LiteralPath $serverLogDirectory -File -Filter "*.log" |
      Sort-Object -Property LastWriteTimeUtc -Descending |
      Select-Object -First 1 -ExpandProperty FullName
  } catch {
    return $null
  }
}

function New-FailureInfo(
  [string] $Stage,
  [string] $Classification,
  [Nullable[int]] $StatusCode,
  [bool] $Retryable,
  [string] $Message,
  [string] $Hint
) {
  return [pscustomobject]@{
    Stage          = $Stage
    Classification = $Classification
    StatusCode     = $StatusCode
    Retryable      = $Retryable
    Message        = $Message
    Hint           = $Hint
  }
}

function Set-LastFailureInfo([object] $FailureInfo) {
  if ($null -ne $FailureInfo) {
    $script:LastFailureInfo = $FailureInfo
  }
}

function Get-HttpStatusCode([System.Management.Automation.ErrorRecord] $ErrorRecord) {
  if ($null -eq $ErrorRecord -or $null -eq $ErrorRecord.Exception) {
    return $null
  }

  $response = $null
  if ($ErrorRecord.Exception.PSObject.Properties.Match("Response").Count -gt 0) {
    $response = $ErrorRecord.Exception.Response
  }

  if ($null -eq $response) {
    return $null
  }

  if ($response.PSObject.Properties.Match("StatusCode").Count -eq 0) {
    return $null
  }

  try {
    return [int]$response.StatusCode
  } catch {
    return $null
  }
}

function Get-WebFailureInfo(
  [System.Management.Automation.ErrorRecord] $ErrorRecord,
  [string] $Stage,
  [string] $GraceServerUri,
  [string] $BootstrapUserId
) {
  $message = "Unknown error."
  if ($null -ne $ErrorRecord -and $null -ne $ErrorRecord.ErrorDetails -and -not [string]::IsNullOrWhiteSpace($ErrorRecord.ErrorDetails.Message)) {
    $message = $ErrorRecord.ErrorDetails.Message.Trim()
  } elseif ($null -ne $ErrorRecord -and $null -ne $ErrorRecord.Exception -and -not [string]::IsNullOrWhiteSpace($ErrorRecord.Exception.Message)) {
    $message = $ErrorRecord.Exception.Message.Trim()
  }

  $statusCode = Get-HttpStatusCode -ErrorRecord $ErrorRecord
  $classification = "unknown"
  $retryable = $false
  $hint = "Check AppHost logs and runtime metadata snapshot for details."

  if ($null -ne $statusCode) {
    if ($statusCode -in @(401, 403)) {
      $classification = "authorization"
      $retryable = $false
      $hint =
        "Ensure '$BootstrapUserId' is in grace__authz__bootstrap__system_admin_users, and verify GRACE_TESTING=1 for local TestAuth."
    } elseif ($statusCode -in @(400, 404)) {
      $classification = "configuration"
      $retryable = $false
      $hint =
        "Verify DebugLocal configuration is active and auth endpoints are available at $GraceServerUri."
    } elseif ($statusCode -in @(408, 425, 429) -or $statusCode -ge 500) {
      $classification = "transient"
      $retryable = $true
      $hint =
        "The server may still be converging. The script will retry bounded transient failures."
    }
  } else {
    if ($message -match "(?i)timed out|timeout|refused|actively refused|connection reset|remote name could not be resolved|no such host|503") {
      $classification = "transient"
      $retryable = $true
      $hint =
        "The server appears unreachable or still starting. Verify startup logs and wait for health readiness."
    } elseif ($message -match "(?i)certificate|ssl|tls") {
      $classification = "configuration"
      $retryable = $false
      $hint =
        "TLS configuration failed for local endpoint. Verify URI and local certificate setup."
    }
  }

  if ($Stage -eq "auth probe" -and $classification -ne "transient") {
    $hint = "$hint You can bypass this preflight with -SkipAuthProbe if intentionally testing without auth probe."
  }

  if ($Stage -eq "token bootstrap" -and $retryable) {
    $retryable = $false
    $hint = "The PAT create outcome may be uncertain, so the request was not replayed. Inspect the preserved failure and server logs before retrying with a new token name."
  }

  return New-FailureInfo `
    -Stage $Stage `
    -Classification $classification `
    -StatusCode $statusCode `
    -Retryable $retryable `
    -Message $message `
    -Hint $hint
}

# Only DebugLocal can continue to TestAuth when Grace reports no OIDC client configuration.
function Test-OidcNotConfigured([object] $Failure) {
  if ($LaunchProfile -ne 'DebugLocal' -or $Failure.StatusCode -ne 400) { return $false }
  try {
    $graceError = ConvertFrom-Json -InputObject $Failure.Message -NoEnumerate -ErrorAction Stop
    return $graceError.Error -is [string] -and
      $graceError.Error -ceq 'OIDC authentication is not configured. Set grace__auth__oidc__authority, grace__auth__oidc__audience, and grace__auth__oidc__cli_client_id.'
  } catch {
    return $false
  }
}

# Check OIDC first and require TestAuth before the ordinary launcher requests a PAT.
function Invoke-AuthProbe(
  [string] $GraceServerUri,
  [string] $BootstrapUserId
) {
  Write-Step "Running auth readiness probe." "Green"

  $oidcConfigUri = "$GraceServerUri/authenticate/oidc/config"
  $authMeUri = "$GraceServerUri/authenticate/me"
  $headers = @{ "x-grace-user-id" = $BootstrapUserId }

  Write-Detail "Probe 1/2: GET $oidcConfigUri"
  try {
    $null = Invoke-WebRequest -Method Get -Uri $oidcConfigUri -TimeoutSec 10
  } catch {
    $failure = Get-WebFailureInfo -ErrorRecord $_ -Stage "auth probe" -GraceServerUri $GraceServerUri -BootstrapUserId $BootstrapUserId
    if (-not (Test-OidcNotConfigured -Failure $failure)) {
      Set-LastFailureInfo -FailureInfo $failure
      $statusSegment = if ($null -eq $failure.StatusCode) { "no-http-status" } else { [string]$failure.StatusCode }
      throw "Auth probe failed at /authenticate/oidc/config (classification=$($failure.Classification), status=$statusSegment). $($failure.Hint)"
    }
    Write-Detail "OIDC is not configured. Checking TestAuth." "Yellow"
  }

  Write-Detail "Probe 2/2: GET $authMeUri (x-grace-user-id=$BootstrapUserId)"
  try {
    $null = Invoke-WebRequest -Method Get -Uri $authMeUri -Headers $headers -TimeoutSec 10
  } catch {
    $failure = Get-WebFailureInfo -ErrorRecord $_ -Stage "auth probe" -GraceServerUri $GraceServerUri -BootstrapUserId $BootstrapUserId
    Set-LastFailureInfo -FailureInfo $failure
    $statusSegment = if ($null -eq $failure.StatusCode) { "no-http-status" } else { [string]$failure.StatusCode }
    throw "Auth probe failed at /authenticate/me (classification=$($failure.Classification), status=$statusSegment). $($failure.Hint)"
  }

  Write-Detail "Auth readiness probe passed." "Green"
}

function Invoke-TokenBootstrap(
  [string] $GraceServerUri,
  [string] $BootstrapUserId,
  [string] $RequestBodyJson
) {
  $tokenUri = "$GraceServerUri/authenticate/token/create"
  $headers = @{ "x-grace-user-id" = $BootstrapUserId }
  $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

  Write-Detail "Token bootstrap -> POST $tokenUri"

  try {
    $response = Invoke-RestMethod `
      -Method Post `
      -Uri $tokenUri `
      -Headers $headers `
      -ContentType "application/json" `
      -Body $RequestBodyJson `
      -TimeoutSec 20

    $stopwatch.Stop()
    return [pscustomobject]@{
      Response       = $response
      Attempts       = 1
      ElapsedSeconds = [Math]::Round($stopwatch.Elapsed.TotalSeconds, 2)
    }
  } catch {
    $failure = Get-WebFailureInfo -ErrorRecord $_ -Stage "token bootstrap" -GraceServerUri $GraceServerUri -BootstrapUserId $BootstrapUserId
    Set-LastFailureInfo -FailureInfo $failure
    $stopwatch.Stop()

    $statusSegment = if ($null -eq $failure.StatusCode) { "no-http-status" } else { [string]$failure.StatusCode }
    throw (
      "Token bootstrap failed after one non-replayed request in $([Math]::Round($stopwatch.Elapsed.TotalSeconds, 2))s " +
      "(classification=$($failure.Classification), status=$statusSegment). Failure: $($failure.Message) $($failure.Hint)"
    )
  }
}

function Get-DebugLocalDotnetProcesses([string] $ProjectPath, [string] $LaunchProfile) {
  $matches = [System.Collections.Generic.List[object]]::new()

  $normalizedProjectPath = $ProjectPath.Replace("/", "\").ToLowerInvariant()
  $normalizedLaunchProfile = $LaunchProfile.ToLowerInvariant()

  $candidates = @()
  try {
    $candidates = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='dotnet'" -ErrorAction Stop
  } catch {
    Write-Detail "Unable to inspect existing dotnet processes: $($_.Exception.Message)" "Yellow"
    return @()
  }

  foreach ($candidate in $candidates) {
    $commandLine = [string]$candidate.CommandLine
    if ([string]::IsNullOrWhiteSpace($commandLine)) {
      continue
    }

    $normalizedCommandLine = $commandLine.Replace("/", "\").ToLowerInvariant()
    if (-not $normalizedCommandLine.Contains($normalizedProjectPath)) {
      continue
    }

    if (-not $normalizedCommandLine.Contains("--launch-profile")) {
      continue
    }

    if (-not $normalizedCommandLine.Contains($normalizedLaunchProfile)) {
      continue
    }

    $matches.Add([pscustomobject]@{
      ProcessId   = [int]$candidate.ProcessId
      Name        = [string]$candidate.Name
      CommandLine = $commandLine
    })
  }

  return @($matches)
}

function Stop-ProcessWithDiagnostics(
  [int] $ProcessId,
  [int] $WaitSeconds,
  [string] $Context
) {
  $result = [ordered]@{
    Context   = $Context
    ProcessId = $ProcessId
    Success   = $false
    Message   = ""
  }

  $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
  if ($null -eq $process) {
    $result.Success = $true
    $result.Message = "Process $ProcessId is not running."
    return [pscustomobject]$result
  }

  try {
    Stop-Process -Id $ProcessId -ErrorAction Stop
    Wait-Process -Id $ProcessId -Timeout ([Math]::Max($WaitSeconds, 1)) -ErrorAction SilentlyContinue
  } catch {
    Write-Detail "Graceful stop attempt failed for PID ${ProcessId}: $($_.Exception.Message)" "Yellow"
  }

  $stillRunning = $null -ne (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)
  if ($stillRunning) {
    try {
      Stop-Process -Id $ProcessId -Force -ErrorAction Stop
      Wait-Process -Id $ProcessId -Timeout ([Math]::Max($WaitSeconds, 1)) -ErrorAction SilentlyContinue
    } catch {
      $result.Success = $false
      $result.Message = "Failed to stop process ${ProcessId}: $($_.Exception.Message)"
      return [pscustomobject]$result
    }
  }

  $stillRunning = $null -ne (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)
  if ($stillRunning) {
    $result.Success = $false
    $result.Message = "Process $ProcessId is still running after force-stop attempt."
  } else {
    $result.Success = $true
    $result.Message = "Process $ProcessId stopped successfully."
  }

  return [pscustomobject]$result
}

function Write-LogTail([string] $LogPath, [int] $TailLines = 20) {
  if ([string]::IsNullOrWhiteSpace($LogPath) -or -not (Test-Path $LogPath)) {
    return
  }

  Write-Detail "Recent log tail ($TailLines lines): $LogPath" "Yellow"
  Get-Content -Path $LogPath -Tail $TailLines | ForEach-Object {
    Write-Host "    $_" -ForegroundColor DarkYellow
  }
}

function Save-RuntimeMetadataSnapshot(
  [string] $RepoRoot,
  [string] $ScriptDirectory,
  [string] $LogRoot,
  [string] $RunId,
  [System.Collections.Generic.List[string]] $DiagnosticsNotes
) {
  $metadataScriptPath = Join-Path $ScriptDirectory "collect-runtime-metadata.ps1"
  if (-not (Test-Path $metadataScriptPath)) {
    $DiagnosticsNotes.Add("Runtime metadata script was not found at '$metadataScriptPath'.")
    return $null
  }

  $metadataPath = Join-Path $LogRoot "start-debuglocal-$RunId.runtime-metadata.json"
  try {
    & $metadataScriptPath -WorkspacePath $RepoRoot -OutputFormat Json -OutputPath $metadataPath | Out-Null
    $DiagnosticsNotes.Add("Runtime metadata snapshot written to '$metadataPath'.")
    return $metadataPath
  } catch {
    $DiagnosticsNotes.Add("Failed to write runtime metadata snapshot: $($_.Exception.Message)")
    return $null
  }
}

function Write-FailureDiagnostics(
  [string] $RepoRoot,
  [string] $ScriptDirectory,
  [string] $LogRoot,
  [string] $RunId,
  [string] $GraceServerUri,
  [string] $HealthUrl,
  [string] $BootstrapUserId,
  [string] $StdoutLog,
  [string] $StderrLog,
  [System.Collections.Generic.List[string]] $CleanupNotes,
  [System.Management.Automation.ErrorRecord] $ErrorRecord
) {
  Write-Step "Collecting failure diagnostics." "Red"

  if ($null -eq $script:LastFailureInfo) {
    $fallbackMessage =
      if ($null -ne $ErrorRecord -and $null -ne $ErrorRecord.Exception) {
        $ErrorRecord.Exception.Message
      } else {
        "Unknown failure"
      }

    $script:LastFailureInfo = New-FailureInfo `
      -Stage "startup workflow" `
      -Classification "unknown" `
      -StatusCode $null `
      -Retryable $false `
      -Message $fallbackMessage `
      -Hint "Inspect logs and runtime metadata for root cause."
  }

  Write-Detail "Failure stage: $($script:LastFailureInfo.Stage)" "Red"
  Write-Detail "Failure classification: $($script:LastFailureInfo.Classification)" "Red"
  Write-Detail "Failure message: $($script:LastFailureInfo.Message)" "Red"
  if ($null -ne $script:LastFailureInfo.StatusCode) {
    Write-Detail "HTTP status: $($script:LastFailureInfo.StatusCode)" "Red"
  }
  Write-Detail "Suggested next step: $($script:LastFailureInfo.Hint)" "Yellow"

  $runtimeMetadataPath = Save-RuntimeMetadataSnapshot `
    -RepoRoot $RepoRoot `
    -ScriptDirectory $ScriptDirectory `
    -LogRoot $LogRoot `
    -RunId $RunId `
    -DiagnosticsNotes $CleanupNotes

  if (-not [string]::IsNullOrWhiteSpace($runtimeMetadataPath)) {
    Write-Detail "Runtime metadata: $runtimeMetadataPath" "Yellow"
  }

  if (-not [string]::IsNullOrWhiteSpace($StdoutLog)) {
    Write-Detail "AppHost stdout log: $StdoutLog" "Yellow"
    Write-LogTail -LogPath $StdoutLog -TailLines 20
  }

  if (-not [string]::IsNullOrWhiteSpace($StderrLog)) {
    Write-Detail "AppHost stderr log: $StderrLog" "Yellow"
    Write-LogTail -LogPath $StderrLog -TailLines 20
  }

  $failureSummary = [ordered]@{
    generated_at_utc = (Get-Date).ToUniversalTime().ToString("o")
    grace_server_uri = $GraceServerUri
    health_url = $HealthUrl
    bootstrap_user_id = $BootstrapUserId
    stage = $script:LastFailureInfo.Stage
    classification = $script:LastFailureInfo.Classification
    status_code = $script:LastFailureInfo.StatusCode
    message = $script:LastFailureInfo.Message
    hint = $script:LastFailureInfo.Hint
    stdout_log = $StdoutLog
    stderr_log = $StderrLog
    runtime_metadata = $runtimeMetadataPath
    cleanup_notes = @($CleanupNotes)
  }

  $summaryPath = Join-Path $LogRoot "start-debuglocal-$RunId.failure.json"
  try {
    $failureSummary | ConvertTo-Json -Depth 6 | Set-Content -Path $summaryPath -Encoding utf8NoBOM
    Write-Detail "Failure summary JSON: $summaryPath" "Yellow"
  } catch {
    Write-Detail "Failed to write failure summary JSON: $($_.Exception.Message)" "Yellow"
  }
}

<#
  Stops an isolated start when this PowerShell's .NET lacks the process APIs the launcher starts the AppHost with: a
  pipe it can create, and a start that takes explicit standard handles and a list of handles to inherit. .NET 11 added
  them; PowerShell 7.7 is the first release on .NET 11. Tests set -SimulateMissingProcessApis through
  $PSDefaultParameterValues; nothing can make the check pass without the APIs.
#>
function Assert-IsolatedStartSupported {
  [CmdletBinding()]
  param([switch] $SimulateMissingProcessApis)

  $present = -not $SimulateMissingProcessApis
  foreach ($property in 'InheritedHandles', 'StandardInputHandle', 'StandardOutputHandle', 'StandardErrorHandle') {
    $present = $present -and $null -ne [Diagnostics.ProcessStartInfo].GetProperty($property)
  }
  $present = $present -and @([Microsoft.Win32.SafeHandles.SafeFileHandle].GetMethods() | Where-Object { $_.IsStatic -and $_.Name -eq 'CreateAnonymousPipe' }).Count -gt 0
  if (-not $present) {
    throw "An isolated start needs PowerShell 7.7 or later, the first release on .NET 11, whose process APIs it starts the AppHost with. This is PowerShell $($PSVersionTable.PSVersion) on .NET $([Environment]::Version). No stack was started. -Isolated -Stop still works on PowerShell 7.6."
  }
}

# A start checks this PowerShell before it changes anything; run with & or pwsh -File, that leaves the caller's
# location, loaded modules and environment as they were. A stop
# doesn't need these APIs.
if ($Isolated -and -not $Stop) { Assert-IsolatedStartSupported }

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = (Resolve-Path (Join-Path $scriptDir "..")).Path
Set-Location $repoRoot

if ($Stop -and -not $Isolated) {
  throw "-Stop applies only with -Isolated. Stop a default DebugLocal stack with the Stop-Process command this script printed when it started it."
}

if ($Isolated -and $PSBoundParameters.ContainsKey("GraceServerUri")) {
  throw "-GraceServerUri doesn't apply with -Isolated: the stack's Grace.Server picks its own port, and the script reports it."
}

if ($Isolated -and $PSBoundParameters.ContainsKey("LaunchProfile")) {
  throw "-LaunchProfile doesn't apply with -Isolated: an isolated stack starts from the DebugLocal profile's settings without its fixed ports."
}

if ($Isolated -and $SkipAuthProbe) {
  throw "-SkipAuthProbe doesn't apply with -Isolated: an isolated stack's PAT request runs only after its TestAuth probe of /authenticate/me passes."
}

if ($Validation -and (!$Isolated -or $Stop)) { throw 'Validation requires -Isolated without -Stop.' }
if ($PSBoundParameters.ContainsKey('StopValidationRun')) {
  $scope = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("windows/$([Environment]::MachineName)"))).Substring(0,8).ToLowerInvariant()
  if (!$Isolated -or !$Stop -or $StopValidationRun -cnotmatch "^([1-9]\d{0,9})-$scope-[a-f0-9]{8}-[a-f0-9]{12}$") {
    throw 'Use -Isolated -Stop with a local validation run id.'
  }
  try {
    $owner = [Diagnostics.Process]::GetProcessById([int]$Matches[1])
    $owner.Dispose()
    throw 'The validation launcher may still be running.'
  } catch [ArgumentException] { }
}
$logRoot = Join-Path $repoRoot ".grace/logs"
if (!$Validation) { New-Item -ItemType Directory -Path $logRoot -Force | Out-Null }

if ($Isolated) {
  # Include setup failures before the stack has a lock. Keep the original error and exit behavior.
  $validationChecksPassed = $false
  trap {
    if ($Validation -and !$validationChecksPassed) {
      [Console]::Error.WriteLine('Isolated DebugLocal validation startup failed.')
    }
    break
  }

  Import-Module (Join-Path $scriptDir "DebugLocalIsolation.psm1") -Force
  $validationRunId = if ($Validation) { New-ValidationRunId }
  $isolatedRunId = if ($Validation) { $validationRunId } elseif ($StopValidationRun) { $StopValidationRun } else { Get-IsolatedRunId -RepoRoot $repoRoot }
  $isolatedPaths = Get-IsolatedRunPaths -RunId $isolatedRunId
  if ($Validation) {
    $logRoot = $isolatedPaths.LogDirectory
    New-Item -ItemType Directory -Path $logRoot -ErrorAction Stop | Out-Null
  }

  # The test namespace's connection string stays in memory, and no file or log the launcher writes holds it. While the
  # launcher holds its lock, neither connection string name is in its environment, so the processes it starts, Docker
  # commands included, get the string only when it hands it over: on the Service Bus helper's standard input, and in
  # the AppHost's environment.
  $serviceBusConnection = $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING
  $deleteTopic = $null
  if (-not [string]::IsNullOrWhiteSpace($serviceBusConnection)) {
    $deleteTopic = { param($Topic, $Namespace) Remove-IsolatedServiceBusTopic -Topic $Topic -Namespace $Namespace -ConnectionString $serviceBusConnection }
  }

  # Stops this worktree's stack, keeps its data, and keeps in the launcher state whatever it couldn't clean up, so the
  # next stop retries it. Returns whether cleanup finished.
  $stopIsolatedStack = {
    param([string] $Reason)
    Write-Step "Stopping isolated DebugLocal stack $isolatedRunId ($Reason)." "Yellow"
    $currentState = Read-IsolatedLauncherState -Path $isolatedPaths.LauncherState
    if ($StopValidationRun -and ($null -eq $currentState -or $currentState.RunId -cne $StopValidationRun -or
        $currentState.RepoRoot -ne $repoRoot -or $currentState.Validation -ne $true)) {
      throw 'Missing matching validation record for this checkout.'
    }
    $result = Stop-IsolatedDebugLocal -RunId $isolatedRunId -State $currentState -DeleteTopic $deleteTopic -ExitWaitSeconds ([Math]::Max($CleanupWaitSeconds, 1) * 6)
    foreach ($action in $result.Actions) { Write-Detail $action ($(if ($action -like 'could not*' -or $action -like 'left*') { "Red" } else { "DarkGray" })) }
    if ($result.Actions.Count -eq 0) { Write-Detail "Nothing of run $isolatedRunId was running." }
    if ($null -ne $currentState) {
      $currentState.Processes = @($result.RemainingProcesses)
      # Kept apart from Processes, so a later stop reports them again and a launch waits for them; they grant nothing.
      $currentState | Add-Member -NotePropertyName UnresolvedProcesses -NotePropertyValue @($result.UnresolvedProcesses) -Force
      if ($result.TopicCleared) {
        $currentState.ServiceBusTopic = $null
        $currentState.ServiceBusNamespace = $null
      }
      $stoppedAt = if ($result.Complete) { (Get-Date).ToUniversalTime().ToString("o") } else { $null }
      $currentState | Add-Member -NotePropertyName StoppedAtUtc -NotePropertyValue $stoppedAt -Force
      Write-IsolatedLauncherState -Path $isolatedPaths.LauncherState -State $currentState
    }
    Write-Detail "Kept this stack's data under $($isolatedPaths.StateRoot)."
    return $result.Complete
  }

  if ($Stop) {
    $isolatedLock = Enter-IsolatedRunLock -Paths $isolatedPaths
    $savedServiceBusSettings = Remove-IsolatedServiceBusSettings
    try {
      $stopComplete = & $stopIsolatedStack "requested with -Stop"
    } finally {
      Restore-IsolatedServiceBusSettings -Saved $savedServiceBusSettings
      Exit-IsolatedRunLock -Lock $isolatedLock
    }

    if (-not $stopComplete) {
      throw "Stopping isolated DebugLocal stack $isolatedRunId didn't finish; the steps above say what's left. Running the same stop again retries only what it owns, which the launcher state keeps. A process it reports as unresolved is kept in that state apart from what it owns, and another stop reports it again but leaves it alone: check that process before you end it yourself, then stop again so the launch is unblocked."
    }

    return
  }

  $isolatedRunStamp = Get-Date -Format "yyyyMMdd-HHmmss"
  $isolatedStdoutLog = Join-Path $logRoot "start-debuglocal-$isolatedRunId-$isolatedRunStamp.stdout.log"
  $isolatedStderrLog = Join-Path $logRoot "start-debuglocal-$isolatedRunId-$isolatedRunStamp.stderr.log"
  $isolatedNeedsCleanup = $false
  $isolatedError = $null
  # This launch's job, once it starts an AppHost; the reuse path has none and trusts the record.
  $runJob = $null
  $isolatedLock = Enter-IsolatedRunLock -Paths $isolatedPaths
  $savedServiceBusSettings = Remove-IsolatedServiceBusSettings

  try {
    Write-Step "Preparing isolated DebugLocal stack for this worktree."
    Write-Detail "Repo root: $repoRoot"
    Write-Detail "Run id: $isolatedRunId"
    Write-Detail "State: $($isolatedPaths.StateRoot)"

    if (-not $IsWindows) {
      throw "Isolated DebugLocal runs on Windows for now: it finds its own processes through Win32_Process."
    }

    if ($null -eq $deleteTopic) {
      throw "Isolated DebugLocal needs GRACE_TEST_SERVICEBUS_CONNECTION_STRING: a Manage connection string for the Azure Service Bus test namespace, the one the hosted tests use."
    }

    $serviceBusNamespace = Get-IsolatedServiceBusNamespace -ConnectionString $serviceBusConnection
    $bootstrap = Resolve-BootstrapUser `
      -BootstrapUserId $BootstrapUserId `
      -BootstrapUserIdFallback $BootstrapUserIdFallback `
      -LaunchSettingsFile (Resolve-PathFromRepoRoot -RepoRoot $repoRoot -PathValue $LaunchSettingsPath) `
      -ProfileName "DebugLocal"
    Write-Detail "Bootstrap user ID: $($bootstrap.UserId) ($($bootstrap.Source))"

    # Reads a time the launcher state recorded; ConvertFrom-Json may already have made it a DateTime.
    $readUtc = {
      param($Value)
      if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
      return [datetime]::Parse([string] $Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
    }

    # Returns this stack's Grace.Server address once Grace.Server wrote it after $LaunchedAtUtc, answers health checks,
    # and is the only process listening on it; otherwise $null, with the reason in $script:IsolatedEndpointReason. A
    # refused endpoint also keeps that look's process table and listener ids in $script:IsolatedEndpointEvidence, so a
    # launch that times out can describe where its listeners' ancestry was lost without looking again. With $Job, the
    # launch's own job decides whether the one listener is this stack's, asked through one handle to that listener held
    # across a second listener read; without it, the record does.
    $readOwnedEndpoint = {
      param($State, [datetime] $LaunchedAtUtc, $Job = $null)
      $script:IsolatedEndpointEvidence = $null
      $address = Read-IsolatedServerAddress -AddressFile $isolatedPaths.AddressFile
      if ($null -eq $address) {
        $script:IsolatedEndpointReason = "Grace.Server hasn't recorded an address yet"
        return $null
      }

      $addressWrittenAtUtc = (Get-Item -LiteralPath $isolatedPaths.AddressFile).LastWriteTimeUtc
      $processTable = Get-ProcessTable
      $port = ([Uri] $address).Port
      # ProcessIds is $null for an Unknown read, which readiness refuses, and empty when the port is Free.
      $listenerRead = Read-IsolatedTcpListeners -Port $port
      $listenerProcessIds = $listenerRead.ProcessIds
      $membership = @{}
      if ($null -ne $Job) {
        $membership.Pinned = $null
        $candidate = Get-IsolatedPinCandidate -Read $listenerRead
        if ($null -ne $candidate) {
          $membership.Pinned = Get-IsolatedPinnedListener -Job $Job -ProcessId $candidate -ReadListeners { (Read-IsolatedTcpListeners -Port $port).ProcessIds }.GetNewClosure()
        }
      }
      $ownership = Test-IsolatedEndpointOwned `
        -RunId $isolatedRunId `
        -State $State `
        -Address $address `
        -AddressWrittenAtUtc $addressWrittenAtUtc `
        -LaunchedAtUtc $LaunchedAtUtc `
        -ProcessTable $processTable `
        -ListenerProcessIds $listenerProcessIds @membership
      $script:IsolatedEndpointReason = $ownership.Reason
      if (-not $ownership.Owned) {
        $script:IsolatedEndpointEvidence = [pscustomobject]@{ State = $State; ProcessTable = $processTable; ListenerProcessIds = $listenerProcessIds; LaunchedAtUtc = $LaunchedAtUtc }
      }
      if (-not $ownership.Owned -or -not (Test-GraceHealth -HealthUrl "$address/healthz")) { return $null }
      return $address
    }

    $isolatedState = Read-IsolatedLauncherState -Path $isolatedPaths.LauncherState
    $isolatedServerUri = $null
    $preflightTable = @(Get-ProcessTable)
    $ownedNow = @(Select-IsolatedOwnedProcesses -RunId $isolatedRunId -State $isolatedState -ProcessTable $preflightTable)
    $unresolvedNow = @(Select-IsolatedUnresolvedProcesses -RunId $isolatedRunId -ProcessTable $preflightTable `
        -OwnedProcessIds @($ownedNow | ForEach-Object { [int] $_.ProcessId }))
    # An earlier stop's unresolved processes block too, until a stop sees them gone.
    $unresolvedKept = if ($null -ne $isolatedState -and $null -ne $isolatedState.PSObject.Properties['UnresolvedProcesses']) { @($isolatedState.UnresolvedProcesses) } else { @() }
    $unresolvedNow = @($unresolvedNow) + @($unresolvedKept | Where-Object { $null -ne $_ -and @($unresolvedNow | ForEach-Object { [int] $_.ProcessId }) -notcontains [int] $_.ProcessId })
    $unresolvedBlocker = Get-IsolatedUnresolvedBlocker -RunId $isolatedRunId -UnresolvedProcesses $unresolvedNow
    if ($null -ne $unresolvedBlocker) { throw $unresolvedBlocker }

    if ($ownedNow.Count -gt 0) {
      if ($null -ne $isolatedState) {
        $isolatedServerUri = & $readOwnedEndpoint $isolatedState (& $readUtc $isolatedState.StartedAtUtc)
      }

      if ($null -eq $isolatedServerUri) {
        throw "This worktree's isolated stack is still running ($($ownedNow.Count) process(es)), but its endpoint isn't ready: $($script:IsolatedEndpointReason). Stop it with: pwsh ./scripts/start-debuglocal.ps1 -Isolated -Stop"
      }

      Write-Step "This worktree's isolated stack is already healthy at $isolatedServerUri; reusing it." "Green"
    } else {
      $startBlocker = Get-IsolatedStartBlocker -RunId $isolatedRunId -State $isolatedState
      if ($null -ne $startBlocker) { throw $startBlocker }

      $recordedAddress = Read-IsolatedServerAddress -AddressFile $isolatedPaths.AddressFile
      if ($null -ne $recordedAddress) {
        $recordedPort = ([Uri] $recordedAddress).Port
        $portPlan = Get-IsolatedRecordedPortPlan -Port $recordedPort -Read (Read-IsolatedTcpListeners -Port $recordedPort)
        if ($portPlan.KeepAddress) {
          Write-Detail $portPlan.Message
        } else {
          Remove-Item -LiteralPath $isolatedPaths.AddressFile -Force
          Write-Detail $portPlan.Message "Yellow"
        }
      }

      $plan = New-IsolatedDebugLocalPlan -ValidationRunId $validationRunId `
        -RepoRoot $repoRoot `
        -ProjectPath (Resolve-PathFromRepoRoot -RepoRoot $repoRoot -PathValue $ProjectPath) `
        -LaunchSettingsPath (Resolve-PathFromRepoRoot -RepoRoot $repoRoot -PathValue $LaunchSettingsPath) `
        -BootstrapUsers $bootstrap.EffectiveUsers `
        -NoBuild:$NoBuild

      # The AppHost is built, and its executable found, before anything of the stack exists, without the Service Bus
      # connection string, standard input, or build servers; the launch below starts that executable itself.
      if ($null -ne $plan.BuildArgs) {
        $isolatedBuildLog = Join-Path $logRoot "start-debuglocal-$isolatedRunId-$isolatedRunStamp.build.log"
        Write-Step "Building this worktree's AppHost, without the Service Bus connection string or build servers."
        Write-Detail "Command: dotnet $($plan.BuildCommandLine)"
        Write-Detail "Build log: $isolatedBuildLog"
        Invoke-IsolatedAppHostBuild -Plan $plan -LogPath $isolatedBuildLog
      }
      $appHostExecutable = Resolve-IsolatedAppHostExecutable -Plan $plan

      # Record the topic before creating it, so a stop deletes it even if this launch fails partway.
      $launchedAtUtc = (Get-Date).ToUniversalTime()
      $newState = [pscustomobject]@{
        Validation          = [bool]$Validation
        RunId               = $isolatedRunId
        RepoRoot            = $repoRoot
        StartedAtUtc        = $launchedAtUtc.ToString("o")
        ServiceBusNamespace = $serviceBusNamespace
        ServiceBusTopic     = $plan.ServiceBusTopic
        GraceServerUri      = $null
        StdoutLog           = $isolatedStdoutLog
        StderrLog           = $isolatedStderrLog
        Processes           = @()
      }
      Write-IsolatedLauncherState -Path $isolatedPaths.LauncherState -State $newState
      $isolatedNeedsCleanup = $true

      Write-Step "Creating this stack's Service Bus topic in the test namespace $serviceBusNamespace."
      $createdNamespace = New-IsolatedServiceBusTopic -Topic $plan.ServiceBusTopic -ConnectionString $serviceBusConnection
      if ($createdNamespace -ne $serviceBusNamespace) {
        throw "The Service Bus helper created topic $($plan.ServiceBusTopic) in $createdNamespace, not $serviceBusNamespace."
      }
      Write-Detail "Topic: $($plan.ServiceBusTopic); subscription: $($plan.ServiceBusSubscription)"

      Write-Step "Starting this worktree's Grace.Aspire.AppHost in the background." "Green"
      Write-Detail "Command: $appHostExecutable $($plan.AppHostCommandLine)"
      Write-Detail "AppHost stdout log: $isolatedStdoutLog"
      Write-Detail "AppHost stderr log: $isolatedStderrLog"

      # Only this process gets the connection string. The AppHost takes it out of its own environment before Aspire
      # starts anything, and gives it to Grace.Server alone. It joins this launch's job before it runs, so everything
      # it starts is a member; this launcher holds the job's only handle until it exits.
      $runJob = New-IsolatedRunJob
      $appHostProcess = Start-IsolatedAppHost `
        -FilePath $appHostExecutable `
        -Arguments $plan.AppHostArgs `
        -WorkingDirectory $repoRoot `
        -Environment $plan.Environment `
        -ConnectionString $serviceBusConnection `
        -StdoutLog $isolatedStdoutLog `
        -StderrLog $isolatedStderrLog `
        -Job $runJob

      $launcher = Get-ProcessTable | Where-Object { $_.ProcessId -eq $appHostProcess.Id } | Select-Object -First 1
      if ($null -ne $launcher) { $newState.Processes = @(ConvertTo-ProcessRecord -Process $launcher) }
      Write-IsolatedLauncherState -Path $isolatedPaths.LauncherState -State $newState
      Write-Detail "Launcher PID: $($appHostProcess.Id)"

      Write-Step "Waiting for this stack's Grace.Server to record a new address, listen on it alone, and become healthy."
      $deadline = (Get-Date).AddSeconds($StartupTimeoutSeconds)
      $script:IsolatedEndpointReason = "Grace.Server hasn't recorded an address yet"
      $script:IsolatedEndpointEvidence = $null
      $attempt = 0
      while ($null -eq $isolatedServerUri) {
        if ($appHostProcess.HasExited) { throw "AppHost exited early with code $($appHostProcess.ExitCode). See $isolatedStdoutLog." }
        if ((Get-Date) -gt $deadline) {
          # Once per failed launch, from the last refused look: where each unowned listener's ancestry was lost. It
          # diagnoses only that; it doesn't prove whether Aspire's orchestrator would stay inside a Windows job object.
          $listenerDiagnostic = $null
          if ($null -ne $script:IsolatedEndpointEvidence) {
            try {
              $evidence = $script:IsolatedEndpointEvidence
              $listenerDiagnostic = Get-IsolatedListenerDiagnostic -RunId $isolatedRunId -State $evidence.State -ProcessTable $evidence.ProcessTable `
                -ListenerProcessIds $evidence.ListenerProcessIds -LaunchedAtUtc $evidence.LaunchedAtUtc
            } catch {
              $listenerDiagnostic = 'listener diagnostic unavailable'
            }
          }
          $diagnosticText = if ([string]::IsNullOrEmpty($listenerDiagnostic)) { '' } else { " Listener ancestry: $listenerDiagnostic." }
          throw "This stack's Grace.Server wasn't ready within $StartupTimeoutSeconds second(s): $($script:IsolatedEndpointReason).$diagnosticText See $isolatedStdoutLog."
        }

        $isolatedServerUri = & $readOwnedEndpoint $newState $launchedAtUtc $runJob
        if ($null -eq $isolatedServerUri) {
          $attempt++
          if ($attempt % 20 -eq 1) { Write-Detail "Waiting: $($script:IsolatedEndpointReason)." }
          Start-Sleep -Milliseconds 500
        }
      }

      # The record holds only what the run owns by its record and ancestry: job membership grants readiness, never
      # anything a later Stop may end.
      $newState.GraceServerUri = $isolatedServerUri
      $newState.Processes = @(Select-IsolatedOwnedProcesses -RunId $isolatedRunId -State $newState -ProcessTable (Get-ProcessTable) |
          ForEach-Object { ConvertTo-ProcessRecord -Process $_ })
      Write-IsolatedLauncherState -Path $isolatedPaths.LauncherState -State $newState
      Write-Detail "Grace.Server is healthy at $isolatedServerUri; recorded $($newState.Processes.Count) process(es) of this stack." "Green"
    }

    # The TestAuth probe goes only to the endpoint this stack owns now, and must pass before any PAT request.
    Write-Step "Running auth readiness probe through TestAuth." "Green"
    $probeState = Read-IsolatedLauncherState -Path $isolatedPaths.LauncherState
    $probeOwnedUri = & $readOwnedEndpoint $probeState (& $readUtc $probeState.StartedAtUtc) $runJob
    Invoke-IsolatedTestAuthProbe -Isolated:$Isolated -SkipAuthProbe:$SkipAuthProbe -GraceServerUri $isolatedServerUri -OwnedServerUri $probeOwnedUri -BootstrapUserId $bootstrap.UserId
    Write-Detail "Auth readiness probe passed." "Green"

    # Check the endpoint again right before the PAT request, so the PAT goes only to this stack's Grace.Server.
    $currentState = Read-IsolatedLauncherState -Path $isolatedPaths.LauncherState
    $confirmedUri = & $readOwnedEndpoint $currentState (& $readUtc $currentState.StartedAtUtc) $runJob
    if ($confirmedUri -ne $isolatedServerUri) {
      throw "This stack's Grace.Server endpoint changed before the PAT request: $($script:IsolatedEndpointReason). No PAT was requested."
    }

    if ($Validation) {
      $validationChecksPassed = $true
      Write-Step "Validation endpoint and authentication checks passed."
      return
    }

    $createToken = $null
    if (-not $NoTokenBootstrap) {
      $createToken = {
        Write-Step "Creating a personal access token for this stack using TestAuth context." "Green"
        $requestBody = @{
          TokenName        = if ([string]::IsNullOrWhiteSpace($TokenName)) { "local-dev" } else { $TokenName.Trim() }
          ExpiresInSeconds = [int64]($TokenDays * 86400L)
          NoExpiry         = $false
        } | ConvertTo-Json
        $tokenBootstrapResult = Invoke-TokenBootstrap -GraceServerUri $isolatedServerUri -BootstrapUserId $bootstrap.UserId -RequestBodyJson $requestBody
        Get-BootstrapTokenValue -Response $tokenBootstrapResult.Response
      }
    }

    Publish-IsolatedCliAccess -Paths $isolatedPaths -GraceServerUri $isolatedServerUri -CreateToken $createToken

    Write-Step "Isolated DebugLocal stack $isolatedRunId is ready." "Green"
    Write-Detail "Grace server URI: $isolatedServerUri"
    Write-Detail "No Aspire dashboard: Grace.Server has the test namespace's connection string, which the dashboard would show."
    if ($null -ne $createToken) {
      Write-Detail "Set GRACE_SERVER_URI and GRACE_TOKEN in this PowerShell session, if you ran this script with '&'. The PAT isn't saved anywhere." "Green"
    }
    Write-Host ""
    Write-Host "Point another shell at this stack's endpoint (PowerShell):" -ForegroundColor Cyan
    Write-Host "  . '$($isolatedPaths.CliEnvironment)'"
    Write-Host ""
    Write-Host "Point another shell at this stack's endpoint (bash/zsh):" -ForegroundColor Cyan
    Write-Host "  . '$($isolatedPaths.CliEnvironmentSh)'"
    Write-Host ""
    Write-Detail "Stop command: pwsh ./scripts/start-debuglocal.ps1 -Isolated -Stop" "Yellow"
  } catch {
    $isolatedError = $_
    if ($isolatedNeedsCleanup -and !$Validation) {
      $null = & $stopIsolatedStack "startup failed"
    }
    throw $isolatedError
  } finally {
    try {
      if ($Validation -and $isolatedNeedsCleanup) {
        try {
          if (!(& $stopIsolatedStack "validation ended")) { throw 'Validation cleanup is incomplete.' }
          Write-Step "Validation resources stopped."
        } catch {
          if ($null -eq $isolatedError) { throw }
          Write-Warning "Cleanup also failed for validation run $isolatedRunId. Retry its stop."
        }
      }
    } finally {
      if ($null -ne $runJob) { $runJob.Dispose() }
      Restore-IsolatedServiceBusSettings -Saved $savedServiceBusSettings
      Exit-IsolatedRunLock -Lock $isolatedLock
    }
  }

  return
}

$runId = Get-Date -Format "yyyyMMdd-HHmmss"
$resolvedProjectPath = ""
$resolvedLaunchSettingsPath = ""
$healthUrl = "$GraceServerUri/healthz"
$appHostProcess = $null
$stdoutLog = ""
$stderrLog = ""
$resolvedBootstrapUserId = ""
$resolvedBootstrapSource = ""
$cleanupNotes = [System.Collections.Generic.List[string]]::new()
$startedAppHostThisRun = $false
$capturedError = $null
$failed = $false

try {
  $resolvedProjectPath = Resolve-PathFromRepoRoot -RepoRoot $repoRoot -PathValue $ProjectPath
  $resolvedLaunchSettingsPath = Resolve-PathFromRepoRoot -RepoRoot $repoRoot -PathValue $LaunchSettingsPath
  $healthUrl = "$GraceServerUri/healthz"

  Write-Step "Preparing DebugLocal startup context."
  Write-Detail "Canonical script: pwsh ./scripts/start-debuglocal.ps1"
  Write-Detail "Compatibility alias: pwsh ./scripts/dev-local.ps1"
  Write-Detail "Repo root: $repoRoot"
  Write-Detail "Project path: $resolvedProjectPath"
  Write-Detail "Launch settings path: $resolvedLaunchSettingsPath"
  Write-Detail "Launch profile: $LaunchProfile"
  Write-Detail "Grace server URI: $GraceServerUri"
  Write-Detail "Startup timeout (seconds): $StartupTimeoutSeconds"
  Write-Detail "NoBuild: $NoBuild"
  Write-Detail "NoTokenBootstrap: $NoTokenBootstrap"
  Write-Detail "SkipAuthProbe: $SkipAuthProbe"

  Write-Step "Resolving bootstrap user identity with deterministic precedence."

  $bootstrap = Resolve-BootstrapUser `
    -BootstrapUserId $BootstrapUserId `
    -BootstrapUserIdFallback $BootstrapUserIdFallback `
    -LaunchSettingsFile $resolvedLaunchSettingsPath `
    -ProfileName $LaunchProfile
  $resolvedBootstrapUserId = $bootstrap.UserId
  $resolvedBootstrapSource = $bootstrap.Source
  $effectiveBootstrapUsers = $bootstrap.EffectiveUsers
  $launchProfileBootstrapUsers = $bootstrap.ProfileUsers

  $env:grace__authz__bootstrap__system_admin_users = $effectiveBootstrapUsers

  $graceTestingValue = $env:GRACE_TESTING
  $graceTestingSource =
    if ([string]::IsNullOrWhiteSpace($graceTestingValue)) {
      $env:GRACE_TESTING = "1"
      "script defaulted to 1 for TestAuth"
    } else {
      "inherited from shell"
    }

  Write-Detail "Resolved bootstrap user ID: $resolvedBootstrapUserId" "Green"
  Write-Detail "Resolved bootstrap source: $resolvedBootstrapSource" "Green"
  Write-Detail "Effective bootstrap users env value: $effectiveBootstrapUsers" "Green"
  Write-Detail "Launch profile bootstrap users value: $(if ([string]::IsNullOrWhiteSpace($launchProfileBootstrapUsers)) { '<none>' } else { $launchProfileBootstrapUsers })"
  Write-Detail "GRACE_TESTING: $($env:GRACE_TESTING) ($graceTestingSource)"

  $serverAlreadyRunning = Test-GraceHealth -HealthUrl $healthUrl
  if ($serverAlreadyRunning) {
    Write-Step "Grace.Server is already healthy; skipping AppHost startup." "Green"
  } else {
    $staleProcesses = Get-DebugLocalDotnetProcesses -ProjectPath $resolvedProjectPath -LaunchProfile $LaunchProfile
    if ($staleProcesses) {
      Write-Step "Detected $($staleProcesses.Count) stale DebugLocal AppHost process(es); cleaning up before startup." "Yellow"
      foreach ($staleProcess in $staleProcesses) {
        Write-Detail "Stale process PID $($staleProcess.ProcessId): $($staleProcess.CommandLine)" "Yellow"
        $cleanupResult = Stop-ProcessWithDiagnostics -ProcessId $staleProcess.ProcessId -WaitSeconds $CleanupWaitSeconds -Context "stale-process-cleanup"
        $note = "stale-process-cleanup pid=$($cleanupResult.ProcessId) success=$($cleanupResult.Success) message='$($cleanupResult.Message)'"
        $cleanupNotes.Add($note)
        Write-Detail $note ($(if ($cleanupResult.Success) { "Green" } else { "Red" }))
      }
    }

    Write-Step "Starting Grace.Aspire.AppHost in the background." "Green"

    $stdoutLog = Join-Path $logRoot "start-debuglocal-$runId.stdout.log"
    $stderrLog = Join-Path $logRoot "start-debuglocal-$runId.stderr.log"

    # Start-Process joins its arguments with spaces and adds no quotes, so quote the values that can contain a space.
    $dotnetArgs = @("run", "--project", "`"$resolvedProjectPath`"", "--launch-profile", "`"$LaunchProfile`"")
    if ($NoBuild) {
      $dotnetArgs += "--no-build"
    }

    Write-Detail "AppHost stdout log: $stdoutLog"
    Write-Detail "AppHost stderr log: $stderrLog"
    Write-Detail "Command: dotnet $($dotnetArgs -join ' ')"

    $appHostProcess = Start-Process `
      -FilePath "dotnet" `
      -ArgumentList $dotnetArgs `
      -WorkingDirectory $repoRoot `
      -RedirectStandardOutput $stdoutLog `
      -RedirectStandardError $stderrLog `
      -PassThru

    $startedAppHostThisRun = $true
    Write-Detail "AppHost PID: $($appHostProcess.Id)"

    Write-Step "Waiting for Grace.Server health endpoint."
    $healthy = Wait-ForGraceServer -HealthUrl $healthUrl -TimeoutSeconds $StartupTimeoutSeconds -DelayMilliseconds 1000 -AppHostProcess $appHostProcess

    if (-not $healthy) {
      if ($null -ne $appHostProcess -and $appHostProcess.HasExited) {
        $message = "AppHost exited early with code $($appHostProcess.ExitCode)."
        Write-Detail $message "Red"
        Set-LastFailureInfo -FailureInfo (New-FailureInfo -Stage "server startup" -Classification "configuration" -StatusCode $null -Retryable $false -Message $message -Hint "Inspect AppHost logs for startup errors and launch profile configuration.")
      } else {
        $message = "Grace.Server health check timed out after $StartupTimeoutSeconds second(s)."
        Write-Detail $message "Red"
        Set-LastFailureInfo -FailureInfo (New-FailureInfo -Stage "server startup" -Classification "transient" -StatusCode $null -Retryable $true -Message $message -Hint "The runtime did not reach healthy state in time. Check AppHost logs and consider increasing -StartupTimeoutSeconds.")
      }

      throw "Grace.Server did not become healthy at $healthUrl."
    }

    Write-Detail "Grace.Server is healthy." "Green"
  }

  if (-not $SkipAuthProbe) {
    Invoke-AuthProbe -GraceServerUri $GraceServerUri -BootstrapUserId $resolvedBootstrapUserId
  } else {
    Write-Step "Auth readiness probe skipped by request (-SkipAuthProbe)." "Yellow"
  }

  if (-not $NoTokenBootstrap) {
    Write-Step "Creating a personal access token using TestAuth context." "Green"

    $requestedTokenName =
      if ([string]::IsNullOrWhiteSpace($TokenName)) {
        "local-dev"
      } else {
        $TokenName.Trim()
      }

    $expiresInSeconds = [int64]($TokenDays * 86400L)
    $requestBody = @{
      TokenName        = $requestedTokenName
      ExpiresInSeconds = $expiresInSeconds
      NoExpiry         = $false
    } | ConvertTo-Json

    Write-Detail "Token user ID: $resolvedBootstrapUserId"
    Write-Detail "Token name: $requestedTokenName"
    Write-Detail "Token lifetime (days): $TokenDays"

    $tokenBootstrapResult = Invoke-TokenBootstrap `
      -GraceServerUri $GraceServerUri `
      -BootstrapUserId $resolvedBootstrapUserId `
      -RequestBodyJson $requestBody

    Write-Detail "Token bootstrap completed in $($tokenBootstrapResult.Attempts) attempt(s), $($tokenBootstrapResult.ElapsedSeconds)s total." "Green"

    $token = Get-BootstrapTokenValue -Response $tokenBootstrapResult.Response

    if ([string]::IsNullOrWhiteSpace($token)) {
      Set-LastFailureInfo -FailureInfo (
        New-FailureInfo `
          -Stage "token bootstrap" `
          -Classification "unknown" `
          -StatusCode $null `
          -Retryable $false `
          -Message "Token endpoint returned success, but token value was empty." `
          -Hint "Verify auth response shape and inspect server logs for serialization or contract errors."
      )
      throw "Token creation succeeded but no token was returned."
    }

    $env:GRACE_SERVER_URI = $GraceServerUri
    $env:GRACE_TOKEN = $token

    Write-Detail "Set GRACE_SERVER_URI and GRACE_TOKEN for this shell." "Green"

    Write-Host ""
    Write-Host "Copy/paste (PowerShell):" -ForegroundColor Cyan
    Write-Host "  `$env:GRACE_SERVER_URI = `"$GraceServerUri`""
    Write-Host "  `$env:GRACE_TOKEN      = `"$token`""

    $powerShellEnvironmentCommands = @"
`$env:GRACE_SERVER_URI = "$GraceServerUri"
`$env:GRACE_TOKEN      = "$token"
"@

    try {
      Set-Clipboard -Value $powerShellEnvironmentCommands -ErrorAction Stop
      Write-Detail "Copied PowerShell environment commands to the clipboard." "Green"
    } catch {
      Write-Detail "Could not copy PowerShell environment commands to the clipboard: $($_.Exception.Message)" "Yellow"
    }

    Write-Host ""
    Write-Host "Copy/paste (bash/zsh):" -ForegroundColor Cyan
    Write-Host "  export GRACE_SERVER_URI=`"$GraceServerUri`""
    Write-Host "  export GRACE_TOKEN=`"$token`""
    Write-Host ""
  } else {
    Write-Step "Token bootstrap skipped by request (-NoTokenBootstrap)." "Yellow"
  }

  Write-Step "DebugLocal startup workflow is complete." "Green"
  Write-Detail "Bootstrap user ID: $resolvedBootstrapUserId"
  Write-Detail "Bootstrap source: $resolvedBootstrapSource"
  Write-Detail "Grace server URI: $GraceServerUri"

  if ($null -ne $appHostProcess) {
    Write-Detail "AppHost PID: $($appHostProcess.Id)"
    Write-Detail "Stop command: Stop-Process -Id $($appHostProcess.Id)" "Yellow"
  }

  if (-not [string]::IsNullOrWhiteSpace($stdoutLog)) {
    Write-Detail "AppHost stdout log: $stdoutLog"
  }

  if (-not [string]::IsNullOrWhiteSpace($stderrLog)) {
    Write-Detail "AppHost stderr log: $stderrLog"
  }

  $serverLogPath = Get-LatestGraceServerLogPath
  if ([string]::IsNullOrWhiteSpace($serverLogPath)) {
    Write-Detail "Grace.Server log: could not locate a log file under '$([Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile))\.grace\aspire\logs'." "Yellow"
  } else {
    Write-Detail "Grace.Server log: $serverLogPath"
  }
} catch {
  $capturedError = $_
  $failed = $true
} finally {
  if ($failed) {
    if ($null -ne $appHostProcess -and $startedAppHostThisRun) {
      Write-Step "Running failure-path cleanup for AppHost process." "Yellow"
      $cleanupResult = Stop-ProcessWithDiagnostics -ProcessId $appHostProcess.Id -WaitSeconds $CleanupWaitSeconds -Context "failure-cleanup"
      $note = "failure-cleanup pid=$($cleanupResult.ProcessId) success=$($cleanupResult.Success) message='$($cleanupResult.Message)'"
      $cleanupNotes.Add($note)
      Write-Detail $note ($(if ($cleanupResult.Success) { "Green" } else { "Red" }))
    } elseif ($null -ne $appHostProcess) {
      $note = "failure-cleanup skipped for pid=$($appHostProcess.Id) because process was not started by this run."
      $cleanupNotes.Add($note)
      Write-Detail $note "Yellow"
    } else {
      $note = "failure-cleanup skipped because no AppHost process was created."
      $cleanupNotes.Add($note)
      Write-Detail $note "Yellow"
    }

    Write-FailureDiagnostics `
      -RepoRoot $repoRoot `
      -ScriptDirectory $scriptDir `
      -LogRoot $logRoot `
      -RunId $runId `
      -GraceServerUri $GraceServerUri `
      -HealthUrl $healthUrl `
      -BootstrapUserId $resolvedBootstrapUserId `
      -StdoutLog $stdoutLog `
      -StderrLog $stderrLog `
      -CleanupNotes $cleanupNotes `
      -ErrorRecord $capturedError

    if ($null -ne $capturedError) {
      throw $capturedError
    }

    throw "DebugLocal startup failed."
  }
}
