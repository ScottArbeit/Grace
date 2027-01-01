#Requires -Version 7.7
<#
  Build Grace.CLI.Tests in Release and Grace.Aspire.AppHost in Debug. Then run in a new process:
  pwsh -NoProfile -File ./scripts/tests/diff-isolated.Live.ps1
  Requires the designated test SQL database and Service Bus namespace. Use a dedicated worktree.
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/../DebugLocalIsolation.psm1" -DisableNameChecking
Import-Module "$PSScriptRoot/IsolatedLiveGate.psm1" -DisableNameChecking

$root = (Resolve-Path "$PSScriptRoot/../..").Path
$id = Get-IsolatedRunId -RepoRoot $root
$paths = Get-IsolatedRunPaths -RunId $id
$launcher = Join-Path $root 'scripts/start-debuglocal.ps1'
$previous = Read-IsolatedLauncherState -Path $paths.LauncherState
$blocker = Get-IsolatedStartBlocker -RunId $id -State $previous
if ($blocker) { throw $blocker }
if ([string]::IsNullOrWhiteSpace($env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING) -or
    [string]::IsNullOrWhiteSpace($env:GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING)) {
  throw 'Set both designated test connections before running the isolated Diff test.'
}

$bin = "$root/src/Grace.CLI.Tests/bin/Release/net11.0"
$cli = (Resolve-Path "$bin/grace.dll").Path
$hook = (Resolve-Path "$bin/Grace.CLI.Tests.dll").Path
$nonce = [guid]::NewGuid().ToString('N')
$base = Join-Path $root "TestResults/grace-tests-user-$nonce"
$work = "$base\t\repo"
$owner = "diff$($nonce.Substring(0, 10))"

# Invoke the CLI with the same guarded profile as the CLI test suite.
function Invoke-DiffCli {
  $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
  $start.WorkingDirectory = $work
  $start.UseShellExecute = $false
  $start.RedirectStandardOutput = $true
  $start.RedirectStandardError = $true
  foreach ($key in @($start.Environment.Keys)) {
    if ($key -like 'grace*') { $null = $start.Environment.Remove($key) }
  }
  $start.Environment['GRACE_SERVER_URI'] = $env:GRACE_SERVER_URI
  $start.Environment['GRACE_TOKEN'] = $env:GRACE_TOKEN
  $start.Environment['DOTNET_STARTUP_HOOKS'] = $hook
  $start.Environment['GRACE_CLI_TESTS_REAL_PROFILE'] = [Environment]::GetFolderPath('UserProfile')
  $start.Environment['GRACE_CLI_TESTS_OWNED_PROFILE'] = $base
  $start.Environment['GRACE_CLI_TESTS_USER_DIRECTORY'] = "$base\.grace"
  foreach ($key in 'TMP', 'TEMP', 'TMPDIR') { $start.Environment[$key] = "$base\t" }
  $start.ArgumentList.Add($cli)
  foreach ($arg in $args) { $start.ArgumentList.Add($arg) }
  $proc = [Diagnostics.Process]::Start($start)
  try {
    $stdout = $proc.StandardOutput.ReadToEndAsync()
    $stderr = $proc.StandardError.ReadToEndAsync()
    if (!$proc.WaitForExit(90000)) {
      $proc.Kill($true)
      $proc.WaitForExit()
      throw "Timed out running grace $($args[0]) $($args[1])."
    }
    $output = ($stdout.Result + $stderr.Result).Replace($env:GRACE_TOKEN, '[redacted]')
    if ($proc.ExitCode -ne 0) { throw "grace $($args[0]) $($args[1]) failed. $output" }
    return $output
  } finally {
    $proc.Dispose()
  }
}

# A zero exit code alone does not show whether Grace printed the edit.
function Assert-TextDiff([string] $Output) {
  if (!$Output.Contains('Change example.txt') -or $Output -notmatch "(?m)^-\s+(?:\d+:\s+)?before$owner\s*$" -or
      $Output -notmatch "(?m)^\+\s+(?:\d+:\s+)?after$owner\s*$") {
    throw "Expected example.txt to change from before$owner to after$owner. $Output"
  }
}

$null = New-Item -ItemType Directory -Path $base
$ownedTopic = $null
$oldSql = $env:grace__operations__sql__connectionstring
$oldLocalOnly = $env:grace__operations__sql__local_only
$oldUri = $env:GRACE_SERVER_URI
$oldToken = $env:GRACE_TOKEN
try {
  # The launcher checks the listener against its Windows job before issuing the PAT.
  $env:grace__operations__sql__connectionstring = $env:GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING
  $env:grace__operations__sql__local_only = 'false'
  $env:GRACE_TOKEN = $null
  $env:GRACE_SERVER_URI = $null
  $started = [datetime]::UtcNow
  & $launcher -Isolated -NoBuild -StartupTimeoutSeconds 360
  $state = Read-IsolatedLauncherState -Path $paths.LauncherState
  if ($state.StartedAtUtc.ToUniversalTime() -lt $started -or $state.RepoRoot -ne $root -or
      $state.RunId -ne $id -or $state.ServiceBusTopic -cnotmatch '^grace-test-[a-f0-9]{32}$') {
    throw 'Expected a new isolated stack for this worktree.'
  }
  $ownedTopic = $state.ServiceBusTopic
  if (!$env:GRACE_TOKEN -or !$env:GRACE_SERVER_URI -or $state.GraceServerUri -cne $env:GRACE_SERVER_URI -or
      !([uri]$env:GRACE_SERVER_URI).IsLoopback) { throw 'Expected an authenticated loopback endpoint.' }

  $null = New-Item -ItemType Directory -Path "$base/.grace", "$base/t", $work
  $null = Initialize-GateCliConfig -Directory $work -ServerUri $env:GRACE_SERVER_URI
  $null = Invoke-DiffCli owner create --owner-name $owner --do-not-switch
  $null = Invoke-DiffCli organization create --owner-name $owner --organization-name sandbox --do-not-switch
  $null = Invoke-DiffCli repository create --owner-name $owner --organization-name sandbox --repository-name sample --do-not-switch
  $null = Invoke-DiffCli connect "$owner/sandbox/sample" --server-address $env:GRACE_SERVER_URI
  Set-Content "$work/seed.txt" 'seed'
  $null = Invoke-DiffCli repository init
  $null = Invoke-DiffCli branch create --branch-name diffcheck --parent-branch-name main
  Set-Content "$work/example.txt" "before$owner"
  $null = Invoke-DiffCli branch save --message first
  Set-Content "$work/example.txt" "after$owner"
  $diff = Invoke-DiffCli diff save
  Assert-TextDiff $diff

  # Compare the two saved roots again without consulting the working tree.
  $saves = (Invoke-DiffCli branch get-saves --output json | ConvertFrom-Json).ReturnValue[1]
  $first = @($saves | Where-Object ReferenceText -eq 'first')
  $second = @($saves | Where-Object ReferenceText -ne 'first')
  if ($first.Count -ne 1 -or $second.Count -ne 1) { throw 'Expected one explicit Save and one from diff save.' }
  $a = [guid] $first[0].DirectoryId
  $b = [guid] $second[0].DirectoryId
  if ($a -eq $b -or $a -eq [guid]::Empty -or $b -eq [guid]::Empty) { throw 'Expected two distinct saved roots.' }
  Assert-TextDiff (Invoke-DiffCli diff directoryid --directory-version-id-1 $a --directory-version-id-2 $b)
  Write-Output $diff
} finally {
  try {
    if ($ownedTopic) {
      $current = Read-IsolatedLauncherState -Path $paths.LauncherState
      if ($current.ServiceBusTopic -ne $ownedTopic) { throw 'Stack changed. Refusing to stop another launch.' }
      & $launcher -Isolated -Stop
      $remaining = Read-IsolatedLauncherState -Path $paths.LauncherState
      $blocker = Get-IsolatedStartBlocker -RunId $id -State $remaining
      if ($blocker) { throw $blocker }
    }
  } finally {
    $env:grace__operations__sql__connectionstring = $oldSql
    $env:grace__operations__sql__local_only = $oldLocalOnly
    $env:GRACE_TOKEN = $oldToken
    $env:GRACE_SERVER_URI = $oldUri
    if ((Resolve-Path -LiteralPath $base).Path -ne (Join-Path $root "TestResults/grace-tests-user-$nonce")) {
      throw 'Refusing to remove an unexpected CLI profile.'
    }
    Remove-Item -LiteralPath $base -Recurse -Force
  }
}
Write-Output "PASS $id compared saved roots $a and $b."
