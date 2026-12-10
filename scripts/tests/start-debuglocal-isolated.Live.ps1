#Requires -Version 7.7
<#
  Live check for `start-debuglocal.ps1 -Isolated` on one Windows machine. It starts DebugLocal stacks from two worktrees
  of the same commit at once, bootstraps each one's PAT, writes a distinct owner through each worktree's own Grace CLI,
  reads it back only from its own stack, restarts the first stack, and stops the second while the first stays healthy.
  Throughout, it checks that whatever listens on port 1234 or 5000 keeps the same process.

  It needs Docker and GRACE_TEST_SERVICEBUS_CONNECTION_STRING in the environment, and takes both Service Bus connection
  string names out of its own process's environment, so run it with pwsh as shown below. It refuses to start while either
  worktree's isolated stack is already running. It owns a stack only once its own launcher job started it, stops only
  the stacks it owns, and fails when a final stop doesn't finish. Each PAT stays in
  memory: a launch runs in a background job, which hands back the endpoint and PAT it set, and the gate passes them to
  the CLI's process environment. It never prints or writes a PAT. It fails if any file of the gate, or anything this run
  added to a file of a stack it launched, holds a PAT it was handed or the test namespace's key: the run folder,
  Grace.Server's log folder, and the launcher's AppHost logs for the run. It checks once both stacks start, each stack
  again right after the gate stops it for the last time, and its own files and any stack it couldn't stop at the end.
  It records the stacks' files before it launches anything, so earlier runs' logs in the same folders don't count.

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
Import-Module (Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1') -Force
$WorktreeA = (Resolve-Path $WorktreeA).Path
$WorktreeB = (Resolve-Path $WorktreeB).Path
if ($WorktreeA -eq $WorktreeB) { throw 'Pass two different worktrees.' }
if ([string]::IsNullOrWhiteSpace($env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING)) { throw 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING is not set.' }

$logRoot = Join-Path ([IO.Path]::GetTempPath()) "grace-1258-live-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
New-Item -ItemType Directory -Path $logRoot -Force | Out-Null
$suffix = [guid]::NewGuid().ToString('N').Substring(0, 8)
$ownerNotFound = 'The owner was not found.'
$script:failures = [Collections.Generic.List[string]]::new()
$script:owned = New-GateLedger
# What no file may hold: every PAT a launch hands back, and the test namespace's key. They stay in memory.
$script:secrets = [Collections.Generic.List[string]]::new([string[]] @(Get-GateServiceBusSecrets -ConnectionString $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING))
# The test namespace's connection string stays in this process's memory, not its environment: only the launcher jobs
# get it, so the builds, Grace CLI runs, and Docker commands the gate starts inherit neither connection string name.
$script:serviceBusConnection = $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING
$null = Remove-IsolatedServiceBusSettings
# The stacks this run launched; the gate checks only their files.
$script:launched = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
# The stacks whose files had their last check, right after the gate stopped them.
$script:scanned = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

<#
  Returns $Text with each secret the gate knows redacted. If redaction fails, it returns a fixed placeholder, never the
  raw text, and never throws, so printing a message can't stop the gate collecting or stopping its launches.
#>
function Get-GatePrintableText([string] $Text) {
  try { return Hide-GateSecrets -Text $Text -Secrets $script:secrets.ToArray() } catch { return '<withheld: this text could not be redacted>' }
}

<# Reports a check. A detail can carry an error's text, so any secret the gate knows is redacted from it. #>
function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  $Detail = Get-GatePrintableText $Detail
  if ($Condition) { Write-Host "PASS: $Case" -ForegroundColor Green } else { $script:failures.Add("$Case $Detail"); Write-Host "FAIL: $Case $Detail" -ForegroundColor Red }
}

function Get-Stack([string] $Root) {
  $runId = Get-IsolatedRunId -RepoRoot $Root
  [pscustomobject]@{ Root = $Root; RunId = $runId; Paths = Get-IsolatedRunPaths -RunId $runId; Cli = Join-Path $Root 'src/Grace.CLI/bin/Debug/net11.0/grace.exe' }
}

<#
  Starts `start-debuglocal.ps1` from a worktree in a background job, with all its output in a log file. The job hands
  back the GRACE_SERVER_URI and GRACE_TOKEN the script set in its session, in memory, or the error that stopped it. A
  start's job also hands back the identity of the launch it started, which it captures the moment the launch succeeds,
  or $null when the launch wasn't its own.
#>
function Start-Launcher($Stack, [string[]] $Arguments, [string] $Label) {
  $log = Join-Path $logRoot "$Label.log"
  $gateModule = Join-Path $PSScriptRoot 'IsolatedLiveGate.psm1'
  Start-Job -WorkingDirectory $Stack.Root -ArgumentList (Join-Path $Stack.Root 'scripts/start-debuglocal.ps1'), $Arguments, $StartupTimeoutSeconds, $log, $gateModule, $Stack.RunId, $Stack.Paths.LauncherState, $script:serviceBusConnection -ScriptBlock {
    param($Script, $Arguments, $Timeout, $Log, $GateModule, $RunId, $LauncherState, $ServiceBusConnection)
    # The launcher reads the test namespace's connection string from its environment and takes it out before it starts
    # anything.
    $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $ServiceBusConnection
    $parameters = @{ StartupTimeoutSeconds = $Timeout }
    foreach ($argument in $Arguments) { $parameters[$argument.TrimStart('-')] = $true }
    $jobStartedTicks = (Get-Process -Id $PID).StartTime.ToUniversalTime().Ticks
    # The job inherits the gate's environment. A PAT is the launch's only if the launch set it.
    $inheritedToken = $env:GRACE_TOKEN
    try {
      & $Script @parameters *> $Log
    } catch {
      # The gate still learns any PAT the launch handed back before it failed, so it can look for it in files.
      $token = if ($env:GRACE_TOKEN -cne $inheritedToken) { $env:GRACE_TOKEN } else { $null }
      return [pscustomobject]@{ Ok = $false; Uri = $null; Token = $token; Error = $_.Exception.Message; Identity = $null }
    }
    $uri = $env:GRACE_SERVER_URI
    $token = if ($env:GRACE_TOKEN -cne $inheritedToken) { $env:GRACE_TOKEN } else { $null }
    try {
      # Any error reading the launch's identity, even one a command would only report, means the gate can't own it. The
      # preference is set globally because the probe's commands live in modules, which read the global one.
      $global:ErrorActionPreference = 'Stop'
      $identity = $null
      if ($Arguments -notcontains '-Stop') {
        Import-Module $GateModule
        $identity = Get-LaunchIdentity -RunId $RunId -State (Read-GateLauncherState -Path $LauncherState) -ProcessTable (Get-ProcessTable) -JobProcessId $PID -JobStartedTicks $jobStartedTicks
      }
      [pscustomobject]@{ Ok = $true; Uri = $uri; Token = $token; Error = $null; Identity = $identity }
    } catch {
      [pscustomobject]@{ Ok = $false; Uri = $null; Token = $token; Error = "the launch's identity couldn't be read: $($_.Exception.Message)"; Identity = $null }
    }
  }
}

<# Starts a stack in a launcher job; Wait-OwnedStacks records it as the gate's own only if that job started it. #>
function Start-OwnedStack($Stack, [string[]] $Arguments, [string] $Label) {
  [void] $script:launched.Add($Stack.RunId)
  return [pscustomobject]@{ Stack = $Stack; Job = Start-Launcher $Stack $Arguments $Label }
}

<# Waits for the launches Start-OwnedStack began and returns their results, recording each launch its own job started. #>
function Wait-OwnedStacks([object[]] $Launches) {
  $results = Wait-Launchers @($Launches | ForEach-Object Job)
  for ($i = 0; $i -lt $Launches.Count; $i++) {
    if ($results[$i].Ok -and -not (Register-GateLaunch -Ledger $script:owned -Stack $Launches[$i].Stack -Identity $results[$i].Identity)) {
      Write-Host "Launcher for $($Launches[$i].Stack.RunId) reported success, but the launch wasn't its own; the gate doesn't own that stack." -ForegroundColor Yellow
      $results[$i] = [pscustomobject]@{ Ok = $false; Uri = $null; Token = $null; Error = 'the gate did not start this stack'; Identity = $null }
    }
  }
  return @($results)
}

<#
  Stops a launch the gate owns, and forgets it once the stop finished. When the launcher state no longer records that
  launch, or can't be read, the gate fails instead of stopping it.
#>
function Stop-OwnedStack($Launch, [string] $Label) {
  $stack = $Launch.Stack
  $refusal = Get-GateStopRefusal -Identity $Launch.Identity -LauncherStatePath $stack.Paths.LauncherState
  if ($null -ne $refusal) {
    return [pscustomobject]@{ Ok = $false; Uri = $null; Token = $null; Error = $refusal; Identity = $null }
  }
  $result = (Wait-Launchers @(Start-Launcher $stack @('-Isolated', '-Stop') $Label))[0]
  if ($result.Ok) { Unregister-GateStack -Ledger $script:owned -Stack $stack }
  return $result
}

<#
  Waits for launcher jobs and returns their results, recording each PAT they hand back. An error a job reports doesn't
  stop the gate collecting every job's result, so it still knows each PAT and each launch it must stop.
#>
function Wait-Launchers([object[]] $Jobs) {
  $results = foreach ($job in $Jobs) {
    $relayed = $null
    $result = Receive-Job -Job $job -Wait -AutoRemoveJob -ErrorAction SilentlyContinue -ErrorVariable relayed | Select-Object -Last 1
    if (@($relayed).Count -gt 0) { Write-Host "A launcher job reported $(@($relayed).Count) error(s)." -ForegroundColor Yellow }
    if ($null -eq $result) { [pscustomobject]@{ Ok = $false; Uri = $null; Token = $null; Error = 'the launcher job returned nothing' } } else { $result }
  }
  foreach ($result in @($results)) {
    $token = $result.PSObject.Properties['Token']
    if ($null -ne $token -and -not [string]::IsNullOrEmpty([string] $token.Value)) { $script:secrets.Add([string] $token.Value) }
    if (-not $result.Ok) { Write-Host "Launcher failed: $(Get-GatePrintableText ([string] $result.Error))" -ForegroundColor Yellow }
  }
  return @($results)
}

<# Runs this worktree's Grace CLI against one stack from a scratch folder and returns its exit code and output. #>
function Invoke-Grace($Stack, $Access, [string[]] $Arguments, [string] $Label) {
  $work = Join-Path $logRoot "cli-$($Stack.RunId)"
  New-Item -ItemType Directory -Path $work -Force | Out-Null
  $log = Join-Path $logRoot "$Label.log"
  # The CLI runs owner commands only beside a Grace configuration; the scratch folder gets one, from this worktree's own
  # CLI, pointed at this stack, before the command runs. Writing it needs no PAT, so the writer gets none.
  $null = Initialize-GateCliConfig -Directory $work -ServerUri $Access.Uri -WriteConfig {
    param([string] $Directory)
    $writer = Start-Process -FilePath $Stack.Cli -ArgumentList (Join-CommandLine -Arguments @('config', 'write', '--directory', $Directory)) -WorkingDirectory $Directory -NoNewWindow -Wait -PassThru `
      -Environment @{ GRACE_TOKEN = $null } -RedirectStandardOutput "$log.config" -RedirectStandardError "$log.config.err"
    $writer.ExitCode
  }
  $process = Start-Process -FilePath $Stack.Cli -ArgumentList (Join-CommandLine -Arguments $Arguments) -WorkingDirectory $work -NoNewWindow -Wait -PassThru `
    -Environment @{ GRACE_SERVER_URI = $Access.Uri; GRACE_TOKEN = $Access.Token } -RedirectStandardOutput $log -RedirectStandardError "$log.err"
  $output = (Get-Content -Raw -LiteralPath $log) + (Get-Content -Raw -LiteralPath "$log.err")
  return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = "$output" }
}

<# Reports whether a CLI run failed because the owner isn't on that stack, and not for any other reason. #>
function Test-OwnerNotFound($Run) { return $Run.ExitCode -ne 0 -and $Run.Output.Contains($ownerNotFound) }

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

<#
  Checks that nothing this run added to a file of $Stack holds a PAT a launch handed back or the test namespace's key.
  A stack this run never launched isn't checked: nothing in its files is this run's. With -Last, this is the stack's
  last check: the gate has just stopped it, and a later launch from its worktree isn't this run's. A failure names the
  files, never a secret.
#>
function Assert-NoSecretInStack($Stack, [string] $When, [switch] $Last) {
  if (-not $script:launched.Contains($Stack.RunId)) { return }
  $holding = @(Find-GateFilesHoldingSecrets -Path @(Get-GateStackFiles -Stack $Stack) -Secrets $script:secrets.ToArray() -Before $script:before[$Stack.RunId])
  Assert-That "no file of stack $($Stack.RunId) holds a PAT or the Service Bus key $When" ($holding.Count -eq 0) "found in: $($holding -join ', ')"
  if ($Last) { [void] $script:scanned.Add($Stack.RunId) }
}

<#
  Checks that no file of this gate holds a PAT a launch handed back or the test namespace's key, and does the same for
  each stack it launched that hasn't had its last check. The gate's files are all this run's, so they're checked even
  when the run stopped before it launched anything. A failure names the files, never a secret.
#>
function Assert-NoSecretInFiles([string] $When) {
  $gateFiles = @(Get-ChildItem -LiteralPath $logRoot -Recurse -File -Force -ErrorAction SilentlyContinue | ForEach-Object FullName)
  $holding = @(Find-GateFilesHoldingSecrets -Path $gateFiles -Secrets $script:secrets.ToArray())
  Assert-That "no file of this gate holds a PAT or the Service Bus key $When" ($holding.Count -eq 0) "found in: $($holding -join ', ')"
  foreach ($stack in $a, $b) {
    if (-not $script:scanned.Contains($stack.RunId)) { Assert-NoSecretInStack $stack $When }
  }
}

# A stack's running processes: the ones its launcher state owns, the ones carrying its marker unrecorded, the recorded
# ones whose identity can't be verified, and the unresolved entries its state keeps.
function Get-RunningProcesses($Stack) {
  $table = @(Get-ProcessTable)
  $launcherState = Read-IsolatedLauncherState -Path $Stack.Paths.LauncherState
  return @(Select-IsolatedBlockingProcesses -RunId $Stack.RunId -State $launcherState -ProcessTable $table)
}

$a = Get-Stack $WorktreeA
$b = Get-Stack $WorktreeB
Write-Host "Logs: $logRoot"
Write-Host "Worktree A: $($a.Root) (run $($a.RunId))"
Write-Host "Worktree B: $($b.Root) (run $($b.RunId))"
# What each stack's files hold before this run launches anything; only what the run adds to them is its own. Each stack
# has its own snapshot, so a file of one stack is never matched to the other's history.
$script:before = @{ $a.RunId = New-GateFileSnapshot -Path @(Get-GateStackFiles -Stack $a); $b.RunId = New-GateFileSnapshot -Path @(Get-GateStackFiles -Stack $b) }
$port1234Owner = Get-ListenerOwner 1234
$port5000Owner = Get-ListenerOwner 5000
Write-Host "Before: port 1234 owner '$port1234Owner'; port 5000 owner '$port5000Owner'"

try {
  foreach ($stack in $a, $b) {
    $running = @(Get-RunningProcesses $stack)
    if ($running.Count -gt 0) {
      throw "Worktree $($stack.Root)'s isolated stack $($stack.RunId) is already running ($($running.Count) process(es)). Stop it first; this gate stops only the stacks it starts."
    }
  }

  if (-not $NoBuild) {
    # The builds start no build server, and the gate's environment holds no Service Bus connection string for them.
    foreach ($stack in $a, $b) {
      # All of the build's output, its errors too, goes to a log the gate checks, never to the gate's own output.
      & dotnet build (Join-Path $stack.Root 'src/Grace.CLI/Grace.CLI.fsproj') -c Debug -v q -nologo --disable-build-servers *> (Join-Path $logRoot "build-cli-$($stack.RunId).log")
      if ($LASTEXITCODE -ne 0) { throw "Grace CLI build failed in $($stack.Root)." }
    }
  }

  # 1. Both stacks start at the same time.
  $accessA, $accessB = Wait-OwnedStacks @((Start-OwnedStack $a @('-Isolated') 'start-a'), (Start-OwnedStack $b @('-Isolated') 'start-b'))
  Assert-That 'both isolated stacks start at the same time' ($accessA.Ok -and $accessB.Ok)
  if (-not ($accessA.Ok -and $accessB.Ok)) { throw 'Both stacks must start before the gate can compare them.' }
  Assert-That 'each stack hands back its own endpoint and PAT' ($accessA.Uri -ne $accessB.Uri -and -not [string]::IsNullOrWhiteSpace($accessA.Token) -and -not [string]::IsNullOrWhiteSpace($accessB.Token) -and $accessA.Token -ne $accessB.Token)
  Assert-That 'both stacks are healthy' ((Test-Healthy $accessA.Uri) -and (Test-Healthy $accessB.Uri))
  $containersA = Get-ContainerIds $a
  $containersB = Get-ContainerIds $b
  Assert-That 'each stack runs its own three containers' (@($containersA.Values + $containersB.Values | Where-Object { $_ -ne '' }).Count -eq 6)
  Assert-NoSecretInFiles 'once both stacks start'

  # 2. Each stack takes a distinct owner through the real CLI and sees only its own.
  $ownerA = "fixture-a-$suffix"
  $ownerB = "fixture-b-$suffix"
  Assert-That 'stack A creates its owner' ((Invoke-Grace $a $accessA @('owner', 'create', '--owner-name', $ownerA, '--do-not-switch') 'create-a').ExitCode -eq 0)
  Assert-That 'stack B creates its owner' ((Invoke-Grace $b $accessB @('owner', 'create', '--owner-name', $ownerB, '--do-not-switch') 'create-b').ExitCode -eq 0)
  Assert-That 'stack A reads its owner' ((Invoke-Grace $a $accessA @('owner', 'get', '--owner-name', $ownerA) 'get-a-a').ExitCode -eq 0)
  Assert-That 'stack B reads its owner' ((Invoke-Grace $b $accessB @('owner', 'get', '--owner-name', $ownerB) 'get-b-b').ExitCode -eq 0)
  Assert-That 'stack A says B''s owner was not found' (Test-OwnerNotFound (Invoke-Grace $a $accessA @('owner', 'get', '--owner-name', $ownerB) 'get-a-b'))
  Assert-That 'stack B says A''s owner was not found' (Test-OwnerNotFound (Invoke-Grace $b $accessB @('owner', 'get', '--owner-name', $ownerA) 'get-b-a'))

  # 3. Stack A restarts; B keeps serving its data from the same containers.
  $stopA = Stop-OwnedStack $script:owned[$a.RunId] 'restart-stop-a'
  Assert-That 'stack A stops for its restart' ($stopA.Ok) "$($stopA.Error)"
  Assert-That 'stack B stays healthy while A is down' (Test-Healthy $accessB.Uri)
  Assert-That 'stack B still reads its owner while A is down' ((Invoke-Grace $b $accessB @('owner', 'get', '--owner-name', $ownerB) 'get-b-b-during').ExitCode -eq 0)
  $accessA2 = (Wait-OwnedStacks @(Start-OwnedStack $a @('-Isolated', '-NoBuild') 'restart-start-a'))[0]
  Assert-That 'stack A starts again' ($accessA2.Ok)
  Assert-That 'stack A keeps its endpoint across the restart' ($accessA2.Uri -eq $accessA.Uri) "before $($accessA.Uri), after $($accessA2.Uri)"
  Assert-That 'stack A is healthy after its restart' (Test-Healthy $accessA2.Uri)
  Assert-That 'stack A keeps its Azurite folder' (Test-Path -LiteralPath $a.Paths.AzuriteData)
  $ownerA2 = "fixture-a2-$suffix"
  Assert-That 'stack A takes a write after its restart' ((Invoke-Grace $a $accessA2 @('owner', 'create', '--owner-name', $ownerA2, '--do-not-switch') 'create-a2').ExitCode -eq 0)
  Assert-That 'restarted stack A says B''s owner was not found' (Test-OwnerNotFound (Invoke-Grace $a $accessA2 @('owner', 'get', '--owner-name', $ownerB) 'get-a2-b'))
  $keptA = (Invoke-Grace $a $accessA2 @('owner', 'get', '--owner-name', $ownerA) 'get-a2-a').ExitCode -eq 0
  Write-Host "INFO: stack A's pre-restart owner after the restart: $(if ($keptA) { 'present' } else { 'gone (the Cosmos emulator keeps no data across a restart, as in default DebugLocal)' })"
  $containersB2 = Get-ContainerIds $b
  Assert-That 'stack B''s containers are the same ones after A''s restart' ((($containersB2.Values) -join ',') -eq (($containersB.Values) -join ','))

  # 4. Stack B stops; A keeps going.
  $stopB = Stop-OwnedStack $script:owned[$b.RunId] 'stop-b'
  Assert-That 'stack B stops' ($stopB.Ok) "$($stopB.Error)"
  if ($stopB.Ok) { Assert-NoSecretInStack $b 'once the gate stopped it' -Last }
  Assert-That 'stack B is down' (-not (Test-Healthy $accessB.Uri))
  Assert-That 'stack B''s containers are gone' (@((Get-ContainerIds $b).Values | Where-Object { $_ -ne '' }).Count -eq 0)
  Assert-That 'stack B''s processes are gone' (@(Get-RunningProcesses $b).Count -eq 0)
  Assert-That 'stack B keeps its data folder' (Test-Path -LiteralPath $b.Paths.AzuriteData)
  Assert-That 'stack B''s stop deleted its topic' ((Get-Content -Raw (Join-Path $logRoot 'stop-b.log')) -match 'deleted Service Bus topic grace-test-')
  Assert-That 'stack A stays healthy after B stops' (Test-Healthy $accessA2.Uri)
  Assert-That 'stack A still reads its owner after B stops' ((Invoke-Grace $a $accessA2 @('owner', 'get', '--owner-name', $ownerA2) 'get-a2-a2').ExitCode -eq 0)
  $containersA2 = Get-ContainerIds $a
  Assert-That 'stack A''s containers survive B''s stop' (@($containersA2.Values | Where-Object { $_ -ne '' }).Count -eq 3)
} finally {
  # Each stack's files have their last check right after the gate stops it, before the next stop: once stopped, the
  # stack is free to be launched again from its worktree, and that launch's files aren't this run's.
  $stopAndCheck = {
    param($Launch)
    $result = Stop-OwnedStack $Launch "final-stop-$($Launch.Stack.RunId)"
    if ($result.Ok) { Assert-NoSecretInStack $Launch.Stack 'once the gate stopped it' -Last }
    $result
  }
  foreach ($final in (Invoke-GateFinalStops -Ledger $script:owned -StopLaunch $stopAndCheck)) {
    Assert-That "the final stop of stack $($final.RunId) finishes" ($final.Ok) "incomplete: $($final.Error)"
  }
  # Files written later in the run, by a restart, a stop, or a log flushed at exit, are checked too.
  Assert-NoSecretInFiles 'at the end of the run'

  Assert-That 'whatever held port 1234 still holds it' ((Get-ListenerOwner 1234) -eq $port1234Owner) "before '$port1234Owner', after '$(Get-ListenerOwner 1234)'"
  Assert-That 'whatever held port 5000 still holds it' ((Get-ListenerOwner 5000) -eq $port5000Owner) "before '$port5000Owner', after '$(Get-ListenerOwner 5000)'"
  Write-Host "Failed live checks: $($script:failures.Count)"
}

if ($script:failures.Count -gt 0) { throw "$($script:failures.Count) live check(s) failed. Logs: $logRoot" }
Write-Host "All live isolated DebugLocal checks passed. Logs: $logRoot" -ForegroundColor Green
