#Requires -Version 7.4
<#
  Live check for `start-debuglocal.ps1 -Isolated` on one Windows machine. It starts DebugLocal stacks from two worktrees
  of the same commit at once, bootstraps each one's PAT, writes a distinct owner through each worktree's own Grace CLI,
  reads it back only from its own stack, restarts the first stack, and stops the second while the first stays healthy.
  Throughout, it checks that whatever listens on port 1234 or 5000 keeps the same process.

  It needs Docker and GRACE_TEST_SERVICEBUS_CONNECTION_STRING in the environment, and it never prints a token.

    pwsh ./scripts/tests/start-debuglocal-isolated.Live.ps1 -WorktreeA <path> -WorktreeB <path>
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string] $WorktreeA,
  [Parameter(Mandatory)][string] $WorktreeB,
  [int] $StartupTimeoutSeconds = 600,
  [switch] $NoBuild
)

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Force
$WorktreeA = (Resolve-Path $WorktreeA).Path
$WorktreeB = (Resolve-Path $WorktreeB).Path
if ($WorktreeA -eq $WorktreeB) { throw 'Pass two different worktrees.' }
if ([string]::IsNullOrWhiteSpace($env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING)) { throw 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING is not set.' }

$logRoot = Join-Path ([IO.Path]::GetTempPath()) "grace-1258-live-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
New-Item -ItemType Directory -Path $logRoot -Force | Out-Null
$suffix = [guid]::NewGuid().ToString('N').Substring(0, 8)
$script:failures = [Collections.Generic.List[string]]::new()

function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  if ($Condition) { Write-Host "PASS: $Case" -ForegroundColor Green } else { $script:failures.Add("$Case $Detail"); Write-Host "FAIL: $Case $Detail" -ForegroundColor Red }
}

function Get-Stack([string] $Root) {
  $runId = Get-IsolatedRunId -RepoRoot $Root
  [pscustomobject]@{ Root = $Root; RunId = $runId; Paths = Get-IsolatedRunPaths -RunId $runId; Cli = Join-Path $Root 'src/Grace.CLI/bin/Debug/net11.0/grace.exe' }
}

# Runs start-debuglocal.ps1 in a worktree with its output in a log file, and returns the process.
function Start-Launcher($Stack, [string[]] $Arguments, [string] $Label) {
  $log = Join-Path $logRoot "$Label.log"
  $process = Start-Process -FilePath pwsh -WorkingDirectory $Stack.Root -PassThru -NoNewWindow `
    -ArgumentList (@('-NoProfile', '-NonInteractive', '-File', (Join-Path $Stack.Root 'scripts/start-debuglocal.ps1')) + $Arguments + @('-StartupTimeoutSeconds', $StartupTimeoutSeconds)) `
    -RedirectStandardOutput $log -RedirectStandardError "$log.err"
  $null = $process.Handle # keeps the exit code readable after exit
  return $process
}

function Wait-Launchers([object[]] $Processes) {
  foreach ($process in $Processes) { $process.WaitForExit(); }
  return @($Processes | ForEach-Object { $_.ExitCode })
}

# Reads a stack's endpoint and token from its CLI file without printing either.
function Read-CliEnvironment($Stack) {
  $text = Get-Content -Raw -LiteralPath $Stack.Paths.CliEnvironment
  [pscustomobject]@{
    Uri   = [regex]::Match($text, "GRACE_SERVER_URI = '([^']+)'").Groups[1].Value
    Token = [regex]::Match($text, "GRACE_TOKEN = '([^']+)'").Groups[1].Value
  }
}

# Runs this worktree's Grace CLI against one stack from a scratch folder and returns its exit code.
function Invoke-Grace($Stack, $Cli, [string[]] $Arguments, [string] $Label) {
  $work = Join-Path $logRoot "cli-$($Stack.RunId)"
  New-Item -ItemType Directory -Path $work -Force | Out-Null
  $log = Join-Path $logRoot "$Label.log"
  $process = Start-Process -FilePath $Stack.Cli -ArgumentList $Arguments -WorkingDirectory $work -NoNewWindow -Wait -PassThru `
    -Environment @{ GRACE_SERVER_URI = $Cli.Uri; GRACE_TOKEN = $Cli.Token } -RedirectStandardOutput $log -RedirectStandardError "$log.err"
  return $process.ExitCode
}

function Test-Healthy([string] $Uri) {
  try { return (Invoke-WebRequest -Uri "$Uri/healthz" -TimeoutSec 5).StatusCode -eq 200 } catch { return $false }
}

# Returns each of the run's containers with its Docker id, so a test can see a container wasn't recreated.
function Get-ContainerIds($Stack) {
  $ids = [ordered]@{}
  foreach ($name in (Get-IsolatedContainerNames -RunId $Stack.RunId)) {
    $ids[$name] = [string] (& docker ps --filter "name=^/$name$" --format '{{.ID}}')
  }
  return $ids
}

function Get-ListenerOwner([int] $Port) {
  @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | ForEach-Object OwningProcess | Sort-Object -Unique) -join ','
}

$a = Get-Stack $WorktreeA
$b = Get-Stack $WorktreeB
Write-Host "Logs: $logRoot"
Write-Host "Worktree A: $($a.Root) (run $($a.RunId))"
Write-Host "Worktree B: $($b.Root) (run $($b.RunId))"
$port1234Owner = Get-ListenerOwner 1234
$port5000Owner = Get-ListenerOwner 5000
Write-Host "Before: port 1234 owner '$port1234Owner'; port 5000 owner '$port5000Owner'"

try {
  if (-not $NoBuild) {
    foreach ($stack in $a, $b) {
      & dotnet build (Join-Path $stack.Root 'src/Grace.CLI/Grace.CLI.fsproj') -c Debug -v q -nologo | Out-File (Join-Path $logRoot "build-cli-$($stack.RunId).log")
      if ($LASTEXITCODE -ne 0) { throw "Grace CLI build failed in $($stack.Root)." }
    }
  }

  # 1. Both stacks start at the same time.
  $codes = Wait-Launchers @((Start-Launcher $a @('-Isolated') 'start-a'), (Start-Launcher $b @('-Isolated') 'start-b'))
  Assert-That 'both isolated stacks start at the same time' (($codes -join ',') -eq '0,0') "exit codes: $($codes -join ',')"
  $cliA = Read-CliEnvironment $a
  $cliB = Read-CliEnvironment $b
  Assert-That 'each stack publishes its own endpoint and token' ($cliA.Uri -ne $cliB.Uri -and $cliA.Token -ne '' -and $cliB.Token -ne '' -and $cliA.Token -ne $cliB.Token)
  Assert-That 'both stacks are healthy' ((Test-Healthy $cliA.Uri) -and (Test-Healthy $cliB.Uri))
  $containersA = Get-ContainerIds $a
  $containersB = Get-ContainerIds $b
  Assert-That 'each stack runs its own three containers' (@($containersA.Values + $containersB.Values | Where-Object { $_ -ne '' }).Count -eq 6)
  foreach ($log in 'start-a.log', 'start-b.log') {
    Assert-That "$log carries no token" (-not (Get-Content -Raw (Join-Path $logRoot $log)).Contains($cliA.Token) -and -not (Get-Content -Raw (Join-Path $logRoot $log)).Contains($cliB.Token))
  }

  # 2. Each stack takes a distinct owner through the real CLI and sees only its own.
  $ownerA = "fixture-a-$suffix"
  $ownerB = "fixture-b-$suffix"
  Assert-That 'stack A creates its owner' ((Invoke-Grace $a $cliA @('owner', 'create', '--owner-name', $ownerA, '--do-not-switch') 'create-a') -eq 0)
  Assert-That 'stack B creates its owner' ((Invoke-Grace $b $cliB @('owner', 'create', '--owner-name', $ownerB, '--do-not-switch') 'create-b') -eq 0)
  Assert-That 'stack A reads its owner' ((Invoke-Grace $a $cliA @('owner', 'get', '--owner-name', $ownerA) 'get-a-a') -eq 0)
  Assert-That 'stack B reads its owner' ((Invoke-Grace $b $cliB @('owner', 'get', '--owner-name', $ownerB) 'get-b-b') -eq 0)
  Assert-That 'stack A does not have B''s owner' ((Invoke-Grace $a $cliA @('owner', 'get', '--owner-name', $ownerB) 'get-a-b') -ne 0)
  Assert-That 'stack B does not have A''s owner' ((Invoke-Grace $b $cliB @('owner', 'get', '--owner-name', $ownerA) 'get-b-a') -ne 0)

  # 3. Stack A restarts; B keeps serving its data from the same containers.
  $stopA = Wait-Launchers @(Start-Launcher $a @('-Isolated', '-Stop') 'restart-stop-a')
  Assert-That 'stack A stops for its restart' ($stopA[0] -eq 0)
  Assert-That 'stack B stays healthy while A is down' (Test-Healthy $cliB.Uri)
  Assert-That 'stack B still reads its owner while A is down' ((Invoke-Grace $b $cliB @('owner', 'get', '--owner-name', $ownerB) 'get-b-b-during') -eq 0)
  $startA = Wait-Launchers @(Start-Launcher $a @('-Isolated', '-NoBuild') 'restart-start-a')
  Assert-That 'stack A starts again' ($startA[0] -eq 0)
  $cliA2 = Read-CliEnvironment $a
  Assert-That 'stack A keeps its endpoint across the restart' ($cliA2.Uri -eq $cliA.Uri) "before $($cliA.Uri), after $($cliA2.Uri)"
  Assert-That 'stack A is healthy after its restart' (Test-Healthy $cliA2.Uri)
  Assert-That 'stack A keeps its Azurite folder' (Test-Path -LiteralPath $a.Paths.AzuriteData)
  $ownerA2 = "fixture-a2-$suffix"
  Assert-That 'stack A takes a write after its restart' ((Invoke-Grace $a $cliA2 @('owner', 'create', '--owner-name', $ownerA2, '--do-not-switch') 'create-a2') -eq 0)
  Assert-That 'restarted stack A still does not have B''s owner' ((Invoke-Grace $a $cliA2 @('owner', 'get', '--owner-name', $ownerB) 'get-a2-b') -ne 0)
  $keptA = (Invoke-Grace $a $cliA2 @('owner', 'get', '--owner-name', $ownerA) 'get-a2-a') -eq 0
  Write-Host "INFO: stack A's pre-restart owner after the restart: $(if ($keptA) { 'present' } else { 'gone (the Cosmos emulator keeps no data across a restart, as in default DebugLocal)' })"
  $containersB2 = Get-ContainerIds $b
  Assert-That 'stack B''s containers are the same ones after A''s restart' ((($containersB2.Values) -join ',') -eq (($containersB.Values) -join ','))

  # 4. Stack B stops; A keeps going.
  $stopB = Wait-Launchers @(Start-Launcher $b @('-Isolated', '-Stop') 'stop-b')
  Assert-That 'stack B stops' ($stopB[0] -eq 0)
  Assert-That 'stack B is down' (-not (Test-Healthy $cliB.Uri))
  Assert-That 'stack B''s containers are gone' (@((Get-ContainerIds $b).Values | Where-Object { $_ -ne '' }).Count -eq 0)
  Assert-That 'stack B''s processes are gone' (@(Select-IsolatedOwnedProcesses -RunId $b.RunId -State (Read-IsolatedLauncherState -Path $b.Paths.LauncherState) -ProcessTable (Get-ProcessTable)).Count -eq 0)
  Assert-That 'stack B keeps its data folder' (Test-Path -LiteralPath $b.Paths.AzuriteData)
  Assert-That 'stack B''s stop deleted its topic' ((Get-Content -Raw (Join-Path $logRoot 'stop-b.log')) -match 'deleted Service Bus topic grace-test-')
  Assert-That 'stack A stays healthy after B stops' (Test-Healthy $cliA2.Uri)
  Assert-That 'stack A still reads its owner after B stops' ((Invoke-Grace $a $cliA2 @('owner', 'get', '--owner-name', $ownerA2) 'get-a2-a2') -eq 0)
  $containersA2 = Get-ContainerIds $a
  Assert-That 'stack A''s containers survive B''s stop' (@($containersA2.Values | Where-Object { $_ -ne '' }).Count -eq 3)
} finally {
  foreach ($stack in $a, $b) {
    $final = Wait-Launchers @(Start-Launcher $stack @('-Isolated', '-Stop') "final-stop-$($stack.RunId)")
    Write-Host "Final stop of $($stack.RunId): exit $($final[0])"
  }

  Assert-That 'whatever held port 1234 still holds it' ((Get-ListenerOwner 1234) -eq $port1234Owner) "before '$port1234Owner', after '$(Get-ListenerOwner 1234)'"
  Assert-That 'whatever held port 5000 still holds it' ((Get-ListenerOwner 5000) -eq $port5000Owner) "before '$port5000Owner', after '$(Get-ListenerOwner 5000)'"
}

if ($script:failures.Count -gt 0) { throw "$($script:failures.Count) live check(s) failed. Logs: $logRoot" }
Write-Host "All live isolated DebugLocal checks passed. Logs: $logRoot" -ForegroundColor Green
