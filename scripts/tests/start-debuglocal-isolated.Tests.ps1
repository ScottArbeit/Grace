[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Checks `start-debuglocal.ps1 -Isolated` without Docker, a network call to Service Bus, or any real credential: run
# identity, the AppHost environment and command line, the AppHost build that gets no Service Bus connection string,
# which processes, containers, and topic a stop may touch and what it reports, when a new launch must wait for a stop,
# the launcher lock, which endpoint gets a PAT, and that no file the launcher writes holds the PAT.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Force
$startScript = Join-Path $PSScriptRoot '../start-debuglocal.ps1'
$serviceBusSources = @('DebugLocalServiceBus.fsproj', 'Program.fs' | ForEach-Object { Join-Path $PSScriptRoot "../DebugLocalServiceBus/$_" })
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$scratch = Join-Path ([IO.Path]::GetTempPath()) "grace-1258-$([guid]::NewGuid().ToString('N'))"
$rootA = Join-Path $scratch 'worktree-a'
$rootB = Join-Path $scratch 'worktree b with spaces'
$launchSettings = Join-Path $repoRoot 'src/Grace.Aspire.AppHost/Properties/launchSettings.json'
$fakeKey = 'ZmFrZS1rZXktZm9yLWdyYWNlLTEyNTgtdGVzdHMtb25seQ=='
$fakeConnection = "Endpoint=sb://grace-1258-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=$fakeKey"
$fakeNamespace = 'grace-1258-fake.servicebus.windows.net'
$script:failures = [Collections.Generic.List[string]]::new()

function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  if ($Condition) { Write-Output "PASS: $Case" } else { $script:failures.Add("$Case $Detail"); Write-Output "FAIL: $Case $Detail" }
}

function Assert-Throws([string] $Case, [scriptblock] $Action, [string] $Pattern, [string] $MustNotContain = $null) {
  $message = $null
  try { & $Action | Out-Null } catch { $message = $_.Exception.Message }
  $ok = $null -ne $message -and $message -match $Pattern -and ([string]::IsNullOrEmpty($MustNotContain) -or -not $message.Contains($MustNotContain))
  Assert-That $Case $ok "message: $message"
}

function Get-EnvironmentValues($Plan) { return @($Plan.Environment.Values | Where-Object { $null -ne $_ } | ForEach-Object { [string] $_ }) }

# The runtime root names a directly started executable reads, which a check clears first and puts back after.
$dotnetRootNames = @('DOTNET_ROOT', 'DOTNET_ROOT_X86', 'DOTNET_ROOT_X64', 'DOTNET_ROOT_ARM', 'DOTNET_ROOT_ARM64')

<#
  Writes a stand-in for a private install's dotnet.exe in $Folder: only the executable headers that name its machine
  type, nothing that runs. Returns its path.
#>
function New-FakeMuxer([string] $Folder, [uint16] $Machine) {
  New-Item -ItemType Directory -Path $Folder -Force | Out-Null
  $bytes = [byte[]]::new(0x48)
  $bytes[0] = 0x4D; $bytes[1] = 0x5A
  [BitConverter]::GetBytes([int] 0x40).CopyTo($bytes, 0x3C)
  $bytes[0x40] = 0x50; $bytes[0x41] = 0x45
  [BitConverter]::GetBytes($Machine).CopyTo($bytes, 0x44)
  $path = Join-Path $Folder 'dotnet.exe'
  [IO.File]::WriteAllBytes($path, $bytes)
  return $path
}

# ----- Run identity -----

$idA = Get-IsolatedRunId -RepoRoot $rootA
$idB = Get-IsolatedRunId -RepoRoot $rootB
Assert-That 'run ids have the wt-<12 hex> shape' ($idA -cmatch '^wt-[0-9a-f]{12}$' -and $idB -cmatch '^wt-[0-9a-f]{12}$') "$idA $idB"
Assert-That 'two worktrees get different run ids' ($idA -ne $idB)
Assert-That 'one worktree keeps its run id across path spelling' ((Get-IsolatedRunId -RepoRoot ($rootA.ToUpperInvariant() + '\')) -eq $idA)
Assert-That 'the longest container name stays inside Aspire''s 64-character limit' ((Get-IsolatedContainerNames -RunId $idA | Measure-Object -Property Length -Maximum).Maximum -le 64)

# ----- Two plans -----

$planA = New-IsolatedDebugLocalPlan -RepoRoot $rootA -LaunchSettingsPath $launchSettings -UserProfile $scratch
$planB = New-IsolatedDebugLocalPlan -RepoRoot $rootB -LaunchSettingsPath $launchSettings -UserProfile $scratch

Assert-That 'each plan names its own run' ($planA.RunId -eq $idA -and $planB.RunId -eq $idB)
Assert-That 'the two stacks share no container name' (@($planA.ContainerNames | Where-Object { $planB.ContainerNames -contains $_ }).Count -eq 0)
Assert-That 'container names are the AppHost''s run-suffixed names' (($planA.ContainerNames -join ',') -ceq "cosmosdb-emulator-$idA,azurite-$idA,redis-$idA")
foreach ($name in 'StateRoot', 'AzuriteData', 'AddressFile', 'LauncherState', 'LauncherLock', 'CliEnvironment', 'CliEnvironmentSh', 'LogDirectory') {
  Assert-That "the two stacks keep $name apart" ($planA.Paths.$name -ne $planB.Paths.$name -and $planA.Paths.$name.Contains($idA) -and $planB.Paths.$name.Contains($idB))
}
Assert-That 'Grace.Server records its address where the AppHost puts it' ($planA.Paths.AddressFile -eq (Join-Path $scratch ".grace/aspire/test-runs/$idA/grace-server.address"))
Assert-That 'no AppHost setting names port 1234' (@((Get-EnvironmentValues $planA) + (Get-EnvironmentValues $planB) | Where-Object { $_ -match '(^|\D)1234(\D|$)' }).Count -eq 0)
Assert-That 'each stack gets its own grace-test topic' ($planA.ServiceBusTopic -cmatch '^grace-test-[0-9a-f]{32}$' -and $planA.ServiceBusTopic -ne $planB.ServiceBusTopic)

$environmentA = $planA.Environment
Assert-That 'the AppHost runs as the worktree''s run' ($environmentA['GRACE_TESTING'] -eq '1' -and $environmentA['GRACE_TEST_RUN_ID'] -eq $idA -and $environmentA['ASPIRE_RESOURCE_MODE'] -eq 'Local')
Assert-That 'the AppHost gets no fixed ports' ($environmentA.Contains('GRACE_TEST_FIXED_PORTS') -and $null -eq $environmentA['GRACE_TEST_FIXED_PORTS'])
Assert-That 'the AppHost gets the run''s topic and subscription, and no namespace' ($environmentA['grace__azure_service_bus__topic'] -eq $planA.ServiceBusTopic -and $environmentA['grace__azure_service_bus__subscription'] -eq 'grace-server' -and $environmentA.Contains('grace__azure_service_bus__namespace') -and $null -eq $environmentA['grace__azure_service_bus__namespace'])
Assert-That 'the plan carries no Service Bus key and drops the CLI''s and test namespace''s settings' (-not $environmentA.Contains('grace__azure_service_bus__connectionstring') -and $environmentA.Contains('GRACE_TEST_SERVICEBUS_CONNECTION_STRING') -and $null -eq $environmentA['GRACE_TEST_SERVICEBUS_CONNECTION_STRING'] -and $null -eq $environmentA['GRACE_SERVER_URI'] -and $null -eq $environmentA['GRACE_TOKEN'])
foreach ($name in 'ASPNETCORE_URLS', 'DOTNET_DASHBOARD_OTLP_ENDPOINT_URL', 'DOTNET_RESOURCE_SERVICE_ENDPOINT_URL', 'OTLP_ENDPOINT_URL', 'OTEL_EXPORTER_OTLP_ENDPOINT') {
  Assert-That "the AppHost takes no $name from the shell or the profile" ($environmentA.Contains($name) -and $null -eq $environmentA[$name])
}
Assert-That 'the plan keeps the DebugLocal profile''s other settings' ($environmentA['ASPNETCORE_ENVIRONMENT'] -eq 'Development')
Assert-That 'the AppHost gets only the run marker as its arguments' ((@($planA.AppHostArgs) -join '|') -ceq "--grace-isolated-run-id=$idA" -and $planA.AppHostCommandLine -ceq "--grace-isolated-run-id=$idA") "args: $($planA.AppHostCommandLine)"

# ----- The AppHost is built and found as build steps, then its executable alone gets the connection string -----

# Two bounded checks of the same worktree must never reuse a developer's stack or each other.
$checkA = New-ValidationRunId
$checkB = New-ValidationRunId
$plans = foreach ($check in $checkA,$checkB) {
  New-IsolatedDebugLocalPlan -RepoRoot $rootA -LaunchSettingsPath $launchSettings -UserProfile $scratch -ValidationRunId $check
}
Assert-That 'validation has private state, logs, emulator names and endpoints' (
  $checkA -ne $checkB -and $checkA -ne $idA -and
  $plans[0].Paths.StateRoot -ne $plans[1].Paths.StateRoot -and
  $plans[0].Paths.LogDirectory -ne $planA.Paths.LogDirectory -and
  $plans[0].Environment.GRACE_TEST_RUN_ID -eq $checkA -and
  $plans[1].AppHostCommandLine -ceq "--grace-isolated-run-id=$checkB" -and
  $plans[0].ServiceBusTopic -ne $plans[1].ServiceBusTopic -and
  @($plans[0].ContainerNames | Where-Object { $_ -in $plans[1].ContainerNames }).Count -eq 0)
$projectA = Join-Path $rootA 'src/Grace.Aspire.AppHost/Grace.Aspire.AppHost.csproj'
$planNoBuild = New-IsolatedDebugLocalPlan -RepoRoot $rootA -LaunchSettingsPath $launchSettings -UserProfile $scratch -NoBuild
Assert-That 'the launch builds the AppHost first, with build servers off' ((($planA.BuildArgs | Select-Object -First 2) -join '|') -ceq "build|$projectA" -and $planA.BuildArgs -contains '--disable-build-servers') "build: $($planA.BuildCommandLine)"
Assert-That 'with -NoBuild the launch builds nothing' ($null -eq $planNoBuild.BuildArgs -and $null -eq $planNoBuild.BuildCommandLine)
Assert-That 'the plan never runs the AppHost through dotnet run' (@($planA.PSObject.Properties.Name | Where-Object { $_ -like 'Dotnet*' }).Count -eq 0 -and $planA.AppHostCommandLine -notmatch '(^|\s)(run|--project|--no-build)(\s|$)')

# Each step runs as a real child process of a session that has both connection string names set to a synthetic value.
# Recorders stand in for dotnet, MSBuild, and the AppHost, and write down which names they inherited and whether their
# standard input held anything, never a value.
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
$syntheticConnection = 'grace-1258-synthetic-connection'
$recorder = Join-Path $scratch 'build-recorder.ps1'
$recorded = Join-Path $scratch 'build-recorder.out'
Set-Content -LiteralPath $recorder -Encoding utf8NoBOM -Value @(
  'param([int] $ExitCode)'
  "`$seen = @(foreach (`$name in 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING', 'grace__azure_service_bus__connectionstring') { if ([Environment]::GetEnvironmentVariable(`$name)) { `$name } })"
  '$stdin = [Console]::In.ReadToEnd()'
  '$servers = "node reuse: $env:MSBUILDDISABLENODEREUSE; msbuild server: $env:DOTNET_CLI_USE_MSBUILD_SERVER; shared compilation: $env:UseSharedCompilation"'
  "Set-Content -LiteralPath '$recorded' -Value ('ran; inherited: ' + (`$seen -join ',') + '; stdin: ' + `$stdin.Length + '; ' + `$servers)"
  'Write-Output "build output"'
  '[Console]::Error.WriteLine("build errors")'
  'exit $ExitCode'
)
$connectionNames = @('GRACE_TEST_SERVICEBUS_CONNECTION_STRING', 'grace__azure_service_bus__connectionstring')
$savedConnections = @{}
foreach ($name in $connectionNames) { $savedConnections[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
  foreach ($name in $connectionNames) { [Environment]::SetEnvironmentVariable($name, $syntheticConnection) }
  $recordingPlan = [pscustomobject]@{ RepoRoot = $scratch; BuildArgs = @('-NoProfile', '-NonInteractive', '-File', $recorder, '0') }
  $buildLog = Join-Path $scratch 'build.log'
  Invoke-IsolatedAppHostBuild -Plan $recordingPlan -LogPath $buildLog -FilePath (Get-Process -Id $PID).Path
  $buildSaw = (Get-Content -Raw -LiteralPath $recorded).Trim()
  Assert-That 'the AppHost build inherits neither Service Bus connection string name, reads nothing on its standard input, and starts no build server' ($buildSaw -ceq 'ran; inherited: ; stdin: 0; node reuse: 1; msbuild server: 0; shared compilation: false') "recorder: $buildSaw"
  Assert-That 'the AppHost build''s output and errors go to its logs' ((Get-Content -Raw -LiteralPath $buildLog).Trim() -ceq 'build output' -and (Get-Content -Raw -LiteralPath "$buildLog.err").Trim() -ceq 'build errors')
  Assert-That 'the launcher keeps its own connection strings for the run' (@($connectionNames | Where-Object { [Environment]::GetEnvironmentVariable($_) -cne $syntheticConnection }).Count -eq 0)
  $failingPlan = [pscustomobject]@{ RepoRoot = $scratch; BuildArgs = @('-NoProfile', '-NonInteractive', '-File', $recorder, '3') }
  Assert-Throws 'a failed AppHost build stops the launch and names its log' { Invoke-IsolatedAppHostBuild -Plan $failingPlan -LogPath (Join-Path $scratch 'failed-build.log') -FilePath (Get-Process -Id $PID).Path } 'failed with exit code 3\. See .*failed-build\.log'

  # MSBuild says where the AppHost builds to, and the launch starts the executable beside that assembly, or stops when
  # there is none. A fake MSBuild answers, and records which names it inherited and whether its standard input held
  # anything.
  New-Item -ItemType Directory -Path $rootA -Force | Out-Null
  $builtAppHost = Join-Path $scratch 'Grace.Aspire.AppHost.exe'
  Set-Content -LiteralPath $builtAppHost -Value 'stand-in for a built AppHost'
  $msbuildSaw = Join-Path $scratch 'fake-msbuild.saw'
  $fakeMsbuild = @{}
  foreach ($case in @(@('built', "echo $(Join-Path $scratch 'Grace.Aspire.AppHost.dll')"), @('unbuilt', "echo $(Join-Path $scratch 'missing\Grace.Aspire.AppHost.dll')"), @('failing', 'exit /b 1'))) {
    $fakeMsbuild[$case[0]] = Join-Path $scratch "fake-msbuild-$($case[0]).cmd"
    Set-Content -LiteralPath $fakeMsbuild[$case[0]] -Encoding ascii -Value @(
      '@echo off'
      "if defined GRACE_TEST_SERVICEBUS_CONNECTION_STRING echo test namespace>> ""$msbuildSaw"""
      "if defined grace__azure_service_bus__connectionstring echo grace-server>> ""$msbuildSaw"""
      'set "stdinline="'
      'set /p stdinline='
      "if defined stdinline echo stdin>> ""$msbuildSaw"""
      $case[1]
    )
  }
  $resolved = $null
  try { $resolved = Resolve-IsolatedAppHostExecutable -Plan $planA -FilePath $fakeMsbuild['built'] } catch { $resolved = $_.Exception.Message }
  Assert-That 'the launch starts the built AppHost executable MSBuild points to' ($resolved -ceq $builtAppHost) "resolved: $resolved"
  Assert-Throws 'a launch stops when the AppHost isn''t built' { Resolve-IsolatedAppHostExecutable -Plan $planNoBuild -FilePath $fakeMsbuild['unbuilt'] } 'AppHost isn''t built: .*missing.*Grace\.Aspire\.AppHost\.exe doesn''t exist\. Run without -NoBuild'
  Assert-Throws 'a launch stops when MSBuild can''t say where the AppHost builds to' { Resolve-IsolatedAppHostExecutable -Plan $planNoBuild -FilePath $fakeMsbuild['failing'] } 'MSBuild couldn''t say where'
  $msbuildInherited = if (Test-Path -LiteralPath $msbuildSaw) { (Get-Content -LiteralPath $msbuildSaw) -join ', ' } else { '' }
  Assert-That 'the MSBuild that finds the AppHost inherits neither connection string name and reads nothing on its standard input' ($msbuildInherited -eq '') "inherited: $msbuildInherited"

  # A directly started executable finds the runtime of the dotnet that built it by the rule `dotnet run` uses: for an
  # app with no runtime identifier, DOTNET_ROOT_<that dotnet's architecture> names its folder, unless that one name
  # already has a value that isn't empty. Plain DOTNET_ROOT doesn't count. Stand-ins for a private install's dotnet.exe
  # sit in folders with spaces.
  foreach ($name in $dotnetRootNames) { $savedConnections[$name] = [Environment]::GetEnvironmentVariable($name); Set-IsolatedEnvironmentValue -Name $name -Value $null }
  $privateDotnet = Join-Path $scratch 'private dotnet x64'
  $fakeMuxer = New-FakeMuxer $privateDotnet 0x8664
  $fakeArmMuxer = New-FakeMuxer (Join-Path $scratch 'private dotnet arm64') 0xAA64
  $privateRoot = @{ DOTNET_ROOT_X64 = $privateDotnet } | ConvertTo-Json -Compress
  Assert-That 'the dotnet on PATH is a Windows executable of an architecture .NET runs on' ((Get-IsolatedExecutableArchitecture -Path (Get-IsolatedDotnetPath)) -cmatch '^(X86|X64|ARM|ARM64)$')
  Assert-That 'an x64 dotnet''s folder becomes DOTNET_ROOT_X64' (((Get-IsolatedDotnetRootSettings -DotnetPath $fakeMuxer) | ConvertTo-Json -Compress) -ceq $privateRoot)
  Assert-That 'an ARM64 dotnet''s folder becomes DOTNET_ROOT_ARM64' (((Get-IsolatedDotnetRootSettings -DotnetPath $fakeArmMuxer) | ConvertTo-Json -Compress) -ceq (@{ DOTNET_ROOT_ARM64 = (Split-Path -Parent $fakeArmMuxer) } | ConvertTo-Json -Compress))
  Assert-That 'a DOTNET_ROOT_X64 the settings already set wins' ((Get-IsolatedDotnetRootSettings -DotnetPath $fakeMuxer -Environment @{ DOTNET_ROOT_X64 = 'C:\explicit dotnet' }).Count -eq 0)
  Assert-That 'an empty DOTNET_ROOT_X64 in the settings counts as unset' (((Get-IsolatedDotnetRootSettings -DotnetPath $fakeMuxer -Environment @{ DOTNET_ROOT_X64 = '' }) | ConvertTo-Json -Compress) -ceq $privateRoot)
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT_X64' -Value 'C:\explicit dotnet'
  Assert-That 'a DOTNET_ROOT_X64 the launcher already has wins' ((Get-IsolatedDotnetRootSettings -DotnetPath $fakeMuxer).Count -eq 0)
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT_X64' -Value $null
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT' -Value 'C:\machine-wide dotnet'
  Assert-That 'a machine-wide DOTNET_ROOT doesn''t stop DOTNET_ROOT_X64' (((Get-IsolatedDotnetRootSettings -DotnetPath $fakeMuxer) | ConvertTo-Json -Compress) -ceq $privateRoot)
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT' -Value $null
  Assert-Throws 'a file that isn''t an executable names no architecture' { Get-IsolatedExecutableArchitecture -Path $recorder } "isn't a Windows executable"

  # The AppHost process alone gets the string, under Grace.Server's name, with the plan's settings and the run marker.
  # The settings handed over leave out the plan's own clearing of the test namespace name, so the start itself must
  # keep the name the launcher's environment has from the AppHost. The AppHost gets the runtime root of the dotnet that
  # built it, or the one already set.
  #
  # A dummy AppHost reads end of input at once, while the launcher that started it still runs and waits for word of
  # it, so no writer the launcher holds can be what ends its input. After the launcher exits, the dummy, and a child it
  # starts with its own standard input, still read end of input; its standard input handle takes no writes; and its
  # output and errors reach the launch's logs. The launcher's own standard input holds text, which an AppHost that
  # inherited it would read.
  $appHostSettings = @{}
  foreach ($key in $planA.Environment.Keys) { if ($key -ne 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING') { $appHostSettings[$key] = $planA.Environment[$key] } }
  $appHostRecorder = Join-Path $scratch 'apphost-recorder.ps1'
  $appHostRecorded = Join-Path $scratch 'apphost-recorder.out'
  $appHostStarted = Join-Path $scratch 'apphost-started.out'
  $appHostAtEof = Join-Path $scratch 'apphost-at-eof.out'
  $appHostStdout = Join-Path $scratch 'apphost.out'
  $appHostStderr = Join-Path $scratch 'apphost.err'
  Set-Content -LiteralPath $appHostRecorder -Encoding utf8NoBOM -Value @(
    '$launcherPid = [int] $args[0]'
    '$earlyStdin = [Console]::In.ReadToEnd().Length'
    '$launcherRanAtEof = $null -ne (Get-Process -Id $launcherPid -ErrorAction SilentlyContinue)'
    "Set-Content -LiteralPath '$appHostAtEof' -Value `$earlyStdin"
    '$deadline = (Get-Date).AddSeconds(30)'
    'while ($null -ne (Get-Process -Id $launcherPid -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }'
    '$launcherExited = $null -eq (Get-Process -Id $launcherPid -ErrorAction SilentlyContinue)'
    "`$server = `$env:grace__azure_service_bus__connectionstring -ceq 'grace-1258-fake-apphost-connection'"
    '$testName = $null -ne [Environment]::GetEnvironmentVariable(''GRACE_TEST_SERVICEBUS_CONNECTION_STRING'')'
    '$stdin = [Console]::In.ReadToEnd().Length'
    '$childStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)'
    'foreach ($argument in ''-NoProfile'', ''-NonInteractive'', ''-Command'', ''[Console]::In.ReadToEnd().Length'') { $childStart.ArgumentList.Add($argument) }'
    '$childStart.UseShellExecute = $false'
    '$childStart.RedirectStandardOutput = $true'
    '$child = [Diagnostics.Process]::Start($childStart)'
    '$childStdin = $child.StandardOutput.ReadToEnd().Trim()'
    '$child.WaitForExit()'
    '$writable = try { $stream = [IO.FileStream]::new([Console]::OpenStandardInputHandle(), [IO.FileAccess]::Write, 1); $stream.WriteByte(0); $stream.Flush(); ''yes'' } catch { "no ($($_.Exception.GetBaseException().GetType().Name))" }'
    'Write-Output ''dummy AppHost output'''
    '[Console]::Error.WriteLine(''dummy AppHost errors'')'
    "Set-Content -LiteralPath '$appHostRecorded' -Value (""pid: `$PID; launcher exited: `$launcherExited; server: `$server; test name: `$testName; run: `$env:GRACE_TEST_RUN_ID; stdin while the launcher ran: `$earlyStdin; launcher ran then: `$launcherRanAtEof; stdin: `$stdin; child stdin: `$childStdin; stdin writable: `$writable; root x64: `$env:DOTNET_ROOT_X64; root: `$env:DOTNET_ROOT; args: `$(`$args[1..(`$args.Count - 1)] -join '|')"")"
  )
  $appHostSettingsFile = Join-Path $scratch 'apphost-settings.xml'
  $appHostSettings | Export-Clixml -LiteralPath $appHostSettingsFile
  $appHostStarter = Join-Path $scratch 'apphost-starter.ps1'
  Set-Content -LiteralPath $appHostStarter -Encoding utf8NoBOM -Value @(
    "Import-Module '$(Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1')'"
    "`$appHost = Start-IsolatedAppHost -FilePath '$((Get-Process -Id $PID).Path)' -Arguments @('-NoProfile', '-NonInteractive', '-File', '$appHostRecorder', [string] `$PID, '$($planA.AppHostArgs[0])') ``"
    "  -WorkingDirectory '$scratch' -Environment (Import-Clixml -LiteralPath '$appHostSettingsFile') -ConnectionString 'grace-1258-fake-apphost-connection' -DotnetPath '$fakeMuxer' ``"
    "  -StdoutLog '$appHostStdout' -StderrLog '$appHostStderr'"
    "Set-Content -LiteralPath '$appHostStarted' -Value `$appHost.Id"
    '$deadline = (Get-Date).AddSeconds(30)'
    "while (-not (Test-Path -LiteralPath '$appHostAtEof') -and (Get-Date) -lt `$deadline) { Start-Sleep -Milliseconds 100 }"
  )
  <# Runs the starter, which exits once the dummy AppHost reports end of input, and returns what the dummy recorded. #>
  function Invoke-AppHostRecorder {
    foreach ($file in $appHostRecorded, $appHostStarted, $appHostAtEof) { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file } }
    $null = 'launcher standard input text, synthetic' | & (Get-Process -Id $PID).Path -NoProfile -NonInteractive -File $appHostStarter
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path -LiteralPath $appHostRecorded) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    if (-not (Test-Path -LiteralPath $appHostRecorded)) { return [pscustomobject]@{ Saw = 'the dummy AppHost recorded nothing within 60 seconds'; StartedId = $null } }
    Start-Sleep -Milliseconds 200
    return [pscustomobject]@{ Saw = (Get-Content -Raw -LiteralPath $appHostRecorded).Trim(); StartedId = (Get-Content -Raw -LiteralPath $appHostStarted -ErrorAction SilentlyContinue) }
  }
  $run = Invoke-AppHostRecorder
  $appHostSaw = $run.Saw
  Assert-That 'the started AppHost gets the string under Grace.Server''s name only, with the plan''s settings and the run marker' ($appHostSaw -clike "*; server: True; test name: False; run: $idA; *; args: --grace-isolated-run-id=$idA") "recorder: $appHostSaw"
  Assert-That 'the launcher gets the AppHost process itself' ($null -ne $run.StartedId -and $appHostSaw -clike "pid: $("$($run.StartedId)".Trim()); *") "started: $($run.StartedId); recorder: $appHostSaw"
  Assert-That 'the started AppHost reads end of input while the launcher that started it still runs' ($appHostSaw -clike '*; stdin while the launcher ran: 0; launcher ran then: True; *') "recorder: $appHostSaw"
  Assert-That 'the started AppHost, and a child it starts, read end of input after the launcher has exited' ($appHostSaw -clike '*; launcher exited: True; *; stdin: 0; child stdin: 0; *') "recorder: $appHostSaw"
  Assert-That 'the started AppHost''s standard input handle takes no writes' ($appHostSaw -clike '*; stdin writable: no (*') "recorder: $appHostSaw"
  $appHostLogged = "$(Get-Content -Raw -LiteralPath $appHostStdout)".Trim()
  $appHostErrorLogged = "$(Get-Content -Raw -LiteralPath $appHostStderr)".Trim()
  Assert-That 'the started AppHost''s output and errors reach the launch''s logs' ($appHostLogged -ceq 'dummy AppHost output' -and $appHostErrorLogged -ceq 'dummy AppHost errors') "output log: '$appHostLogged'; error log: '$appHostErrorLogged'"
  Assert-That 'the started AppHost finds the runtime of the dotnet that built it' ($appHostSaw -clike "*; root x64: $privateDotnet; root: ; *") "recorder: $appHostSaw"
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT' -Value 'C:\machine-wide dotnet'
  $machineWideSaw = (Invoke-AppHostRecorder).Saw
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT' -Value $null
  Assert-That 'the started AppHost gets DOTNET_ROOT_X64 beside a machine-wide DOTNET_ROOT' ($machineWideSaw -clike "*; root x64: $privateDotnet; root: C:\machine-wide dotnet; *") "recorder: $machineWideSaw"
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT_X64' -Value 'C:\explicit dotnet'
  $explicitSaw = (Invoke-AppHostRecorder).Saw
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT_X64' -Value $null
  Assert-That 'the started AppHost keeps a DOTNET_ROOT_X64 the launcher already has' ($explicitSaw -clike '*; root x64: C:\explicit dotnet; root: ; *') "recorder: $explicitSaw"
  Assert-That 'starting the AppHost leaves the plan without the string' (-not $planA.Environment.Contains('grace__azure_service_bus__connectionstring'))
  Assert-That 'starting the AppHost leaves no runtime root name in the launcher''s environment' (@($dotnetRootNames | Where-Object { [Environment]::GetEnvironmentVariables().Contains($_) }).Count -eq 0)
} finally {
  foreach ($name in $savedConnections.Keys) { Set-IsolatedEnvironmentValue -Name $name -Value $savedConnections[$name] }
}

# ----- Command lines keep paths with spaces whole -----

$projectB = Join-Path $rootB 'src/Grace.Aspire.AppHost/Grace.Aspire.AppHost.csproj'
Assert-That 'a worktree path with spaces is quoted in the build command line' ($planB.BuildCommandLine.Contains("""$projectB"""))
$echoScript = Join-Path $scratch 'echo-arguments.ps1'
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
Set-Content -LiteralPath $echoScript -Value '$args | ConvertTo-Json -Compress -AsArray | Set-Content -LiteralPath $env:GRACE_1258_ECHO_OUT -Encoding utf8NoBOM'
$echoOut = Join-Path $scratch 'echo.json'
$sentArguments = @($planB.AppHostArgs) + @($projectB, 'a "quoted" word', 'C:\trailing slash\', '')
$echo = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList (Join-CommandLine -Arguments (@('-NoProfile', '-NonInteractive', '-File', $echoScript) + $sentArguments)) `
  -Environment @{ GRACE_1258_ECHO_OUT = $echoOut } -NoNewWindow -Wait -PassThru
$received = @(Get-Content -Raw -LiteralPath $echoOut | ConvertFrom-Json)
Assert-That 'Start-Process delivers every argument whole, spaces, quotes, and trailing backslashes included' ($echo.ExitCode -eq 0 -and (($received | ConvertTo-Json -Compress) -ceq ($sentArguments | ConvertTo-Json -Compress))) "received: $($received | ConvertTo-Json -Compress)"

# ----- The default profile is unchanged -----

$profile = (Get-Content -Raw $launchSettings | ConvertFrom-Json).profiles.DebugLocal
Assert-That 'the DebugLocal profile still fixes its ports' ($profile.environmentVariables.GRACE_TEST_FIXED_PORTS -eq '1' -and $profile.environmentVariables.GRACE_TESTING -eq '1' -and $profile.applicationUrl -eq 'https://localhost:15010')

# ----- Process ownership -----

$t0 = [datetime]::new(2026, 12, 6, 12, 0, 0, [DateTimeKind]::Utc)
function New-Process([int] $Id, [int] $Parent, [int] $Minute, [string] $Name, [string] $CommandLine) {
  [pscustomobject]@{ ProcessId = $Id; ParentProcessId = $Parent; CreationDate = $t0.AddMinutes($Minute); Name = $Name; CommandLine = $CommandLine }
}

function New-ProcessTable {
  , [Collections.Generic.List[object]] @(
    New-Process 100 1 0 'dotnet.exe' """C:\Program Files\dotnet\dotnet.exe"" run --project ""$rootA\src\Grace.Aspire.AppHost\Grace.Aspire.AppHost.csproj"" --no-launch-profile -- --grace-isolated-run-id=$idA"
    New-Process 101 100 1 'dotnet.exe' """C:\Program Files\dotnet\dotnet.exe"" ""C:\Program Files\dotnet\sdk\MSBuild.dll"" -nologo -nodemode:1 -nodeReuse:true"
    New-Process 102 100 2 'Grace.Aspire.AppHost.exe' """$rootA\src\Grace.Aspire.AppHost\bin\Debug\net11.0\Grace.Aspire.AppHost.exe"" --grace-isolated-run-id=$idA"
    New-Process 103 102 3 'dcp.exe' 'dcp.exe start-apiserver --monitor 102'
    New-Process 106 103 3 'dotnet.exe' """C:\Program Files\dotnet\dotnet.exe"" run --project $rootA\src\Grace.Server\Grace.Server.fsproj --no-build --no-launch-profile"
    New-Process 104 106 4 'Grace.Server.exe' "$rootA\src\Grace.Server\bin\Debug\net11.0\Grace.Server.exe"
    New-Process 105 7 5 'Grace.Server.exe' 'recorded at launch, parent since exited'
    New-Process 107 102 4 'VBCSCompiler.exe' 'VBCSCompiler.exe -pipename:abc'
    New-Process 200 1 0 'dotnet.exe' "dotnet run --project $rootB\src\Grace.Aspire.AppHost\Grace.Aspire.AppHost.csproj --no-launch-profile -- --grace-isolated-run-id=$idB"
    New-Process 202 200 2 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe --grace-isolated-run-id=$idB"
    New-Process 203 202 3 'dcp.exe' 'dcp.exe start-apiserver --monitor 202'
    New-Process 300 1 0 'dotnet.exe' "dotnet run --project $rootA\src\Grace.Aspire.AppHost\Grace.Aspire.AppHost.csproj --launch-profile DebugLocal"
    New-Process 301 300 1 'Grace.Aspire.AppHost.exe' 'Grace.Aspire.AppHost.exe'
    New-Process 400 1 0 'LM Studio.exe' '"C:\Program Files\LM Studio\LM Studio.exe" --port 1234'
    New-Process 500 1 9 'notepad.exe' 'a process that reuses a recorded process id'
    New-Process 600 102 -5 'svchost.exe' 'an older process whose parent id now names the AppHost'
    New-Process 700 1 0 'dotnet.exe' "dotnet run -- --grace-isolated-run-id=${idA}x"
  )
}

$stateA = [pscustomobject]@{
  RunId               = $idA
  ServiceBusTopic     = $planA.ServiceBusTopic
  ServiceBusNamespace = $fakeNamespace
  Processes           = @(
    [pscustomobject]@{ ProcessId = 100; CreatedTicks = $t0.Ticks; Name = 'dotnet.exe' }
    [pscustomobject]@{ ProcessId = 105; CreatedTicks = $t0.AddMinutes(5).Ticks; Name = 'Grace.Server.exe' }
    [pscustomobject]@{ ProcessId = 500; CreatedTicks = $t0.AddMinutes(8).Ticks; Name = 'Grace.Server.exe' }
  )
}

$ownedIds = @(Select-IsolatedOwnedProcesses -RunId $idA -State $stateA -ProcessTable (New-ProcessTable) | ForEach-Object ProcessId | Sort-Object)
Assert-That 'a stack owns its recorded launcher, the AppHost, Aspire''s processes and Grace.Server below it, and its recorded processes, never a build server' (($ownedIds -join ',') -eq '100,102,103,104,105,106') "owned: $($ownedIds -join ',')"
$copiedState = [pscustomobject]@{ RunId = $idB; Processes = @([pscustomobject]@{ ProcessId = 202; CreatedTicks = $t0.AddMinutes(2).Ticks }) }
$ownedWithCopiedState = @(Select-IsolatedOwnedProcesses -RunId $idA -State $copiedState -ProcessTable (New-ProcessTable) | ForEach-Object ProcessId | Sort-Object)
Assert-That 'another run''s launcher state grants nothing, and neither does the run''s marker' ($ownedWithCopiedState.Count -eq 0) "owned: $($ownedWithCopiedState -join ',')"
$ownedWithoutState = @(Select-IsolatedOwnedProcesses -RunId $idA -State $null -ProcessTable (New-ProcessTable))
Assert-That 'without a launcher record, processes carrying the run''s marker are not owned' ($ownedWithoutState.Count -eq 0) "owned: $(@($ownedWithoutState | ForEach-Object ProcessId) -join ',')"
$unresolvedWithoutState = @(Select-IsolatedUnresolvedProcesses -RunId $idA -ProcessTable (New-ProcessTable) | ForEach-Object ProcessId | Sort-Object)
Assert-That 'without a launcher record, the processes carrying the run''s marker are an unresolved launch, and no other run''s are' (($unresolvedWithoutState -join ',') -eq '100,102') "unresolved: $($unresolvedWithoutState -join ',')"
$unresolvedWithState = @(Select-IsolatedUnresolvedProcesses -RunId $idA -ProcessTable (New-ProcessTable) -OwnedProcessIds @($ownedIds))
Assert-That 'marked processes the launcher state owns aren''t unresolved' ($unresolvedWithState.Count -eq 0) "unresolved: $(@($unresolvedWithState | ForEach-Object ProcessId) -join ',')"
$unresolvedBlocker = Get-IsolatedUnresolvedBlocker -RunId $idA -UnresolvedProcesses @((New-ProcessTable) | Where-Object { $_.ProcessId -eq 102 })
Assert-That 'an unresolved launch blocks a new one and names its process' ($null -ne $unresolvedBlocker -and $unresolvedBlocker.Contains('102 (Grace.Aspire.AppHost.exe)', [StringComparison]::Ordinal)) "blocker: $unresolvedBlocker"
Assert-That 'no unresolved launch blocks nothing' ($null -eq (Get-IsolatedUnresolvedBlocker -RunId $idA -UnresolvedProcesses @()))
Assert-That 'MSBuild nodes and compiler servers are shared build servers; Aspire''s dotnet run is not' ((Test-SharedBuildServerCommandLine '"dotnet.exe" "C:\sdk\MSBuild.dll" -nologo -nodemode:1 -nodeReuse:true') -and (Test-SharedBuildServerCommandLine 'VBCSCompiler.exe -pipename:x') -and -not (Test-SharedBuildServerCommandLine 'dotnet run --project Grace.Server.fsproj --no-build'))

# ----- Stop -----

<#
  Runs a stop against a fake machine. $Script picks how the machine behaves: 'orchestrator' (Aspire stops the rest when
  the AppHost goes), 'stubborn' (only explicit stops end a process), 'late-child' (Grace.Server starts a child after the
  first look), 'kill-ignored' (one process survives every stop), 'kill-refused' (the OS refuses one stop),
  'container-stays' (docker rm leaves a container), and 'late-container' (the stack's redis container comes back once
  after the stop removes it).
#>
function Invoke-FakeStop([string] $Script, [scriptblock] $DeleteTopic, $State = $stateA, [scriptblock] $ListContainers = $null) {
  $table = New-ProcessTable
  $context = [pscustomobject]@{ Stopped = [Collections.Generic.List[int]]::new(); Removed = [Collections.Generic.List[string]]::new(); Waits = 0; Looks = 0; Recreated = $false }
  $containers = [Collections.Generic.List[string]]::new([string[]] @("cosmosdb-emulator-$idA", "azurite-$idA", "redis-$idA", "redis-$idB", "azurite-$idB", 'redis-0123456789abcdef0123456789abcdef', 'azurite', 'lmstudio-helper', "redis-${idA}x"))
  $getTable = {
    $context.Looks++
    if ($Script -eq 'late-child' -and $context.Looks -eq 2) { $table.Add((New-Process 108 104 6 'git.exe' 'git.exe fetch')) }
    , $table.ToArray()
  }.GetNewClosure()
  $stopProcess = {
    param($Process)
    $id = [int] $Process.ProcessId
    $context.Stopped.Add($id)
    if ($Script -eq 'kill-refused' -and $id -eq 104) { throw 'Access is denied.' }
    if (-not ($Script -eq 'kill-ignored' -and $id -eq 104)) { $table.RemoveAll([Predicate[object]] { param($p) $p.ProcessId -eq $id }) | Out-Null }
    if ($Script -eq 'orchestrator' -and $id -eq 102) { $table.RemoveAll([Predicate[object]] { param($p) $p.ProcessId -in 103, 104, 105, 106 }) | Out-Null }
    'killed'
  }.GetNewClosure()
  if ($null -eq $ListContainers) { $ListContainers = { , $containers.ToArray() }.GetNewClosure() }
  $removeContainer = {
    param($Name)
    $context.Removed.Add($Name)
    if ($Script -ne 'container-stays') { [void] $containers.Remove($Name) }
    if ($Script -eq 'late-container' -and -not $context.Recreated -and $Name -ceq "redis-$idA") { $context.Recreated = $true; $containers.Add($Name) }
  }.GetNewClosure()
  $result = Stop-IsolatedDebugLocal -RunId $idA -State $State `
    -GetProcessTable $getTable -StopProcess $stopProcess -ListContainers $ListContainers -RemoveContainer $removeContainer `
    -DeleteTopic $DeleteTopic -Wait { $context.Waits++ }.GetNewClosure() -ExitWaitSeconds 3 -KillWaitSeconds 3
  return [pscustomobject]@{ Result = $result; Stopped = @($context.Stopped); Removed = @($context.Removed); Waits = $context.Waits }
}

$deleted = [Collections.Generic.List[string]]::new()
$deleteTopic = { param($Topic, $Namespace) $deleted.Add("$Topic@$Namespace"); 'deleted' }.GetNewClosure()
$clean = Invoke-FakeStop -Script 'orchestrator' -DeleteTopic $deleteTopic
Assert-That 'a stop stops the marked launcher and AppHost, and lets Aspire stop the rest' (($clean.Stopped -join ',') -eq '100,102') "stopped: $($clean.Stopped -join ',')"
Assert-That 'a stop reports only the processes it stopped as stopped' (($clean.Result.Actions -match '^stopped process') -join '|' -eq 'stopped process 100 (dotnet.exe)|stopped process 102 (Grace.Aspire.AppHost.exe)') "actions: $($clean.Result.Actions -join '|')"
Assert-That 'a stop removes exactly its own three containers' ((($clean.Removed | Sort-Object) -join ',') -ceq ((@("azurite-$idA", "cosmosdb-emulator-$idA", "redis-$idA") | Sort-Object) -join ',')) "removed: $($clean.Removed -join ',')"
Assert-That 'a stop deletes its own topic from the namespace it was created in' (($deleted -join ',') -eq "$($planA.ServiceBusTopic)@$fakeNamespace")
Assert-That 'a clean stop is complete and leaves nothing to retry' ($clean.Result.Complete -and $clean.Result.TopicCleared -and @($clean.Result.RemainingProcesses).Count -eq 0)
Assert-That 'a clean stop saw none of its containers left' ($clean.Result.ContainersVerified -eq $true)

$stubborn = Invoke-FakeStop -Script 'stubborn' -DeleteTopic $null
Assert-That 'a stop stops its own processes that outlive the AppHost, and nothing else' ((($stubborn.Stopped | Sort-Object -Unique) -join ',') -eq '100,102,103,104,105,106' -and $stubborn.Waits -ge 3) "stopped: $($stubborn.Stopped -join ','); waits: $($stubborn.Waits)"
Assert-That 'without the test namespace key a stop keeps the topic for a later stop' (-not $stubborn.Result.Complete -and -not $stubborn.Result.TopicCleared -and @($stubborn.Result.Actions | Where-Object { $_ -match '^left Service Bus topic' }).Count -eq 1)

$late = Invoke-FakeStop -Script 'late-child' -DeleteTopic $deleteTopic
Assert-That 'a stop finds and stops a child its stack started after the first look' ($late.Stopped -contains 108 -and $late.Result.Complete) "stopped: $($late.Stopped -join ','); complete: $($late.Result.Complete)"

$ignored = Invoke-FakeStop -Script 'kill-ignored' -DeleteTopic $deleteTopic
Assert-That 'a stop whose kill didn''t end a process says so and isn''t complete' (-not $ignored.Result.Complete -and @($ignored.Result.Actions | Where-Object { $_ -eq 'could not stop process 104 (Grace.Server.exe)' }).Count -eq 1 -and @($ignored.Result.Actions | Where-Object { $_ -match '^stopped process 104' }).Count -eq 0) "actions: $($ignored.Result.Actions -join '|')"
Assert-That 'a process a stop couldn''t end stays recorded for the next stop' ((@($ignored.Result.RemainingProcesses | ForEach-Object ProcessId) -join ',') -eq '104' -and $ignored.Result.RemainingProcesses[0].CreatedTicks -eq $t0.AddMinutes(4).Ticks)

$refused = Invoke-FakeStop -Script 'kill-refused' -DeleteTopic $deleteTopic
Assert-That 'a refused stop reports the OS''s reason' (-not $refused.Result.Complete -and @($refused.Result.Actions | Where-Object { $_ -eq 'could not stop process 104 (Grace.Server.exe): Access is denied.' }).Count -eq 1) "actions: $($refused.Result.Actions -join '|')"

$containerStays = Invoke-FakeStop -Script 'container-stays' -DeleteTopic $deleteTopic
Assert-That 'a container docker didn''t remove is reported, not claimed' (-not $containerStays.Result.Complete -and @($containerStays.Result.Actions | Where-Object { $_ -match '^could not remove container' }).Count -eq 3 -and @($containerStays.Result.Actions | Where-Object { $_ -match '^removed container' }).Count -eq 0)
Assert-That 'a stop tries a container that stays a bounded number of times and doesn''t verify it gone' ($containerStays.Result.ContainersVerified -eq $false -and $containerStays.Removed.Count -eq 9) "removals: $($containerStays.Removed.Count); verified: $($containerStays.Result.ContainersVerified)"
$noDocker = Invoke-FakeStop -Script 'orchestrator' -DeleteTopic $deleteTopic -ListContainers { throw 'docker ps exited with code 1.' }
Assert-That 'a stop that can''t list containers says so and isn''t complete' (-not $noDocker.Result.Complete -and @($noDocker.Result.Actions | Where-Object { $_ -match '^could not check this stack''s containers: docker ps exited' }).Count -eq 1)
Assert-That 'a stop that can''t list containers doesn''t verify them gone' ($noDocker.Result.ContainersVerified -eq $false)
$lateContainer = Invoke-FakeStop -Script 'late-container' -DeleteTopic $deleteTopic
Assert-That 'a container that comes back during a stop is removed again, and the stop is complete only once none is left' ($lateContainer.Result.Complete -and $lateContainer.Result.ContainersVerified -eq $true -and @($lateContainer.Removed | Where-Object { $_ -ceq "redis-$idA" }).Count -eq 2 -and @($lateContainer.Result.Actions | Where-Object { $_ -match '^removed container' }).Count -eq 3) "removed: $($lateContainer.Removed -join ','); actions: $($lateContainer.Result.Actions -join '|')"

# ----- A new launch waits for a stop that didn't finish -----

# A launch lists the containers itself: what an earlier stop listed may have come from another Docker context.
$othersOnly = { , @("redis-$idB", 'azurite', "redis-${idA}x") }
$finishedStop = [pscustomobject]@{ RunId = $idA; Processes = @(); ServiceBusTopic = $null }
Assert-That 'a worktree with no launcher state and no container may start' ($null -eq (Get-IsolatedStartBlocker -RunId $idA -State $null -ListContainers $othersOnly))
Assert-That 'a stack whose last stop finished may start again' ($null -eq (Get-IsolatedStartBlocker -RunId $idA -State $finishedStop -ListContainers $othersOnly))
$unfinished = [ordered]@{
  'its state records a process'                 = @{ State = [pscustomobject]@{ RunId = $idA; Processes = @([pscustomobject]@{ ProcessId = 104 }); ServiceBusTopic = $null }; List = $othersOnly }
  'its state records a topic'                   = @{ State = [pscustomobject]@{ RunId = $idA; Processes = @(); ServiceBusTopic = $planA.ServiceBusTopic }; List = $othersOnly }
  'Docker lists one of its containers now'      = @{ State = $finishedStop; List = { , @("redis-$idB", "azurite-$idA") } }
  'it has no state but Docker lists a container' = @{ State = $null; List = { , @("cosmosdb-emulator-$idA") } }
  'Docker can''t list containers'               = @{ State = $finishedStop; List = { throw 'docker ps exited with code 1.' } }
}
foreach ($case in $unfinished.GetEnumerator()) {
  $blocker = Get-IsolatedStartBlocker -RunId $idA -State $case.Value.State -ListContainers $case.Value.List
  Assert-That "a new launch waits for a stop when $($case.Key)" ($null -ne $blocker -and $blocker -match 'didn''t finish' -and $blocker -match '-Isolated -Stop') "blocker: $blocker"
}
Assert-That 'a blocked launch names the container Docker lists' ((Get-IsolatedStartBlocker -RunId $idA -State $finishedStop -ListContainers $unfinished['Docker lists one of its containers now'].List) -match "container\(s\) azurite-$idA\)")

$mismatch = Invoke-FakeStop -Script 'orchestrator' -DeleteTopic { param($Topic, $Namespace) throw "Topic $Topic was created in $Namespace, but GRACE_TEST_SERVICEBUS_CONNECTION_STRING names other.servicebus.windows.net; nothing was deleted." }
Assert-That 'a topic a stop couldn''t delete stays recorded, with the reason' (-not $mismatch.Result.Complete -and -not $mismatch.Result.TopicCleared -and @($mismatch.Result.Actions | Where-Object { $_ -match '^could not delete Service Bus topic .*nothing was deleted' }).Count -eq 1)
Assert-That 'a stop still finishes its other steps when the topic delete fails' (@($mismatch.Result.Actions | Where-Object { $_ -match '^removed container' }).Count -eq 3)

foreach ($other in 101, 107, 200, 202, 203, 300, 301, 400, 500, 600, 700) {
  Assert-That "a stop never touches process $other" (($clean.Stopped + $stubborn.Stopped + $late.Stopped + $ignored.Stopped) -notcontains $other)
}

# Stop-OwnedProcess ends a process only while its id still names the process with the recorded creation time.
$sleeper = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60' -PassThru -WindowStyle Hidden
try {
  $sleeperRecord = [pscustomobject]@{ ProcessId = $sleeper.Id; CreationDate = $sleeper.StartTime.ToUniversalTime() }
  $impostor = [pscustomobject]@{ ProcessId = $sleeper.Id; CreationDate = $sleeper.StartTime.ToUniversalTime().AddMinutes(-3) }
  $impostorOutcome = Stop-OwnedProcess -Process $impostor
  Assert-That 'a stop leaves a process that reuses a recorded id' ($impostorOutcome -eq 'gone' -and -not $sleeper.HasExited) "outcome: $impostorOutcome"
  $ownOutcome = Stop-OwnedProcess -Process $sleeperRecord
  $sleeper.WaitForExit(10000) | Out-Null
  Assert-That 'a stop ends the recorded process and says it did' ($ownOutcome -eq 'killed' -and $sleeper.HasExited) "outcome: $ownOutcome"
  Assert-That 'a process that already exited is gone, not stopped' ((Stop-OwnedProcess -Process $sleeperRecord) -eq 'gone')
} finally {
  if (-not $sleeper.HasExited) { $sleeper.Kill() }
}

# ----- Which endpoint gets a PAT -----

$launchedAt = $t0.AddMinutes(1)
$ownership = @{
  'fresh, and only this stack listens' = Test-IsolatedEndpointOwned -RunId $idA -State $stateA -Address 'http://127.0.0.1:50080' -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt -ProcessTable (New-ProcessTable) -ListenerProcessIds @(104)
  'written before this launch'         = Test-IsolatedEndpointOwned -RunId $idA -State $stateA -Address 'http://127.0.0.1:50080' -AddressWrittenAtUtc $t0 -LaunchedAtUtc $launchedAt -ProcessTable (New-ProcessTable) -ListenerProcessIds @(104)
  'another stack listens'              = Test-IsolatedEndpointOwned -RunId $idA -State $stateA -Address 'http://127.0.0.1:50080' -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt -ProcessTable (New-ProcessTable) -ListenerProcessIds @(202)
  'a foreign process listens too'      = Test-IsolatedEndpointOwned -RunId $idA -State $stateA -Address 'http://127.0.0.1:50080' -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt -ProcessTable (New-ProcessTable) -ListenerProcessIds @(104, 400)
  'nothing listens'                    = Test-IsolatedEndpointOwned -RunId $idA -State $stateA -Address 'http://127.0.0.1:50080' -AddressWrittenAtUtc $t0.AddMinutes(5) -LaunchedAtUtc $launchedAt -ProcessTable (New-ProcessTable) -ListenerProcessIds @()
}
Assert-That 'the launcher trusts an address this launch''s Grace.Server wrote and alone listens on' ($ownership['fresh, and only this stack listens'].Owned)
foreach ($case in 'written before this launch', 'another stack listens', 'a foreign process listens too', 'nothing listens') {
  Assert-That "the launcher trusts no address when $case" (-not $ownership[$case].Owned) "reason: $($ownership[$case].Reason)"
}
Assert-That 'a refused address names the foreign listener' ($ownership['a foreign process listens too'].Reason -match 'process\(es\) 400 outside this stack')

# ----- One start or stop at a time -----

$lockPaths = Get-IsolatedRunPaths -RunId $idA -UserProfile $scratch
$firstLock = Enter-IsolatedRunLock -Paths $lockPaths
try {
  Assert-Throws 'a second start or stop of the same worktree waits its turn' { Enter-IsolatedRunLock -Paths $lockPaths } 'Another start or stop of this worktree'
  $otherLock = Enter-IsolatedRunLock -Paths (Get-IsolatedRunPaths -RunId $idB -UserProfile $scratch)
  Assert-That 'another worktree''s start or stop isn''t blocked' ($null -ne $otherLock)
  Exit-IsolatedRunLock -Lock $otherLock
} finally {
  Exit-IsolatedRunLock -Lock $firstLock
}
$reLock = Enter-IsolatedRunLock -Paths $lockPaths
Assert-That 'the lock frees when its holder lets go' ($null -ne $reLock)
Exit-IsolatedRunLock -Lock $reLock

# ----- The endpoint files, and no PAT in any file -----

$savedUri = $env:GRACE_SERVER_URI
$savedToken = $env:GRACE_TOKEN
try {
  $paths = Get-IsolatedRunPaths -RunId $idA -UserProfile $scratch
  New-Item -ItemType Directory -Path $paths.StateRoot -Force | Out-Null
  Set-Content -LiteralPath $paths.AddressFile -Value @('https://127.0.0.1:50443', 'http://127.0.0.1:50080')
  Assert-That 'the stack''s endpoint is the http address its Grace.Server recorded' ((Read-IsolatedServerAddress -AddressFile $paths.AddressFile) -eq 'http://127.0.0.1:50080')
  Assert-That 'a stack with no recorded address has no endpoint yet' ($null -eq (Read-IsolatedServerAddress -AddressFile (Get-IsolatedRunPaths -RunId $idB -UserProfile $scratch).AddressFile))

  $fakePat = "grace-pat-1258-$([guid]::NewGuid().ToString('N'))"
  Write-IsolatedLauncherState -Path $paths.LauncherState -State $stateA
  Publish-IsolatedCliAccess -Paths $paths -GraceServerUri 'http://127.0.0.1:50080' -CreateToken { $fakePat }.GetNewClosure()
  Assert-That 'the launching session gets this stack''s endpoint and PAT' ($env:GRACE_SERVER_URI -eq 'http://127.0.0.1:50080' -and $env:GRACE_TOKEN -eq $fakePat)
  $holding = @(Get-ChildItem -LiteralPath $scratch -Recurse -File | Where-Object { (Get-Content -Raw -LiteralPath $_.FullName) -match [regex]::Escape($fakePat) } | ForEach-Object FullName)
  Assert-That 'no file the launcher writes holds the PAT' ($holding.Count -eq 0) "found in: $($holding -join ', ')"
  # The endpoint files may name GRACE_TOKEN only to drop another stack's; none gives it a value.
  $tokenSettings = @(Get-ChildItem -LiteralPath $paths.StateRoot -Recurse -File | Where-Object { (Get-Content -Raw -LiteralPath $_.FullName) -match '\$env:GRACE_TOKEN\s*=|export\s+GRACE_TOKEN|GRACE_TOKEN\s*=' } | ForEach-Object FullName)
  Assert-That 'no file the launcher writes sets GRACE_TOKEN' ($tokenSettings.Count -eq 0) "found in: $($tokenSettings -join ', ')"

  # A shell that loads the PowerShell endpoint file drops any PAT it had, whichever stack it pointed at: a shell already
  # on this endpoint may hold the PAT of another stack that had the same port before.
  $fromOther = & pwsh -NoProfile -NonInteractive -Command "`$env:GRACE_SERVER_URI = 'http://127.0.0.1:60080'; `$env:GRACE_TOKEN = 'grace-pat-1258-other-synthetic'; . '$($paths.CliEnvironment)'; `"`$env:GRACE_SERVER_URI|`$([string]::IsNullOrEmpty(`$env:GRACE_TOKEN))`""
  Assert-That 'the PowerShell endpoint file points a shell at this stack and drops another stack''s PAT' ($fromOther -ceq 'http://127.0.0.1:50080|True') "got: $fromOther"
  $fromSamePort = & pwsh -NoProfile -NonInteractive -Command "`$env:GRACE_SERVER_URI = 'http://127.0.0.1:50080'; `$env:GRACE_TOKEN = 'grace-pat-1258-same-port-synthetic'; . '$($paths.CliEnvironment)'; `"`$env:GRACE_SERVER_URI|`$([string]::IsNullOrEmpty(`$env:GRACE_TOKEN))`""
  Assert-That 'a shell already on this endpoint drops a PAT another stack on the same port could have issued' ($fromSamePort -ceq 'http://127.0.0.1:50080|True') "got: $fromSamePort"
  $shLines = @(Get-Content -LiteralPath $paths.CliEnvironmentSh)
  Assert-That 'the bash / zsh endpoint file does the same' ($shLines.Count -eq 2 -and $shLines[0] -ceq 'unset GRACE_TOKEN' -and $shLines[1] -ceq "export GRACE_SERVER_URI='http://127.0.0.1:50080'") "lines: $($shLines -join ' / ')"
  Assert-That 'the endpoint files live under the run''s own folder' ($paths.CliEnvironment.StartsWith($paths.StateRoot) -and $paths.CliEnvironment -ne (Get-IsolatedRunPaths -RunId $idB -UserProfile $scratch).CliEnvironment)

  # A PAT request that fails changes neither the session nor the endpoint files.
  $pathsB = Get-IsolatedRunPaths -RunId $idB -UserProfile $scratch
  $env:GRACE_SERVER_URI = 'http://127.0.0.1:60080'
  $env:GRACE_TOKEN = 'grace-pat-1258-other-synthetic'
  Assert-Throws 'a PAT request that returns no token stops the launch' { Publish-IsolatedCliAccess -Paths $pathsB -GraceServerUri 'http://127.0.0.1:50090' -CreateToken { '' } } 'no token was returned'
  Assert-That 'a failed PAT request leaves the session on its old stack and writes no endpoint file' ($env:GRACE_SERVER_URI -ceq 'http://127.0.0.1:60080' -and $env:GRACE_TOKEN -ceq 'grace-pat-1258-other-synthetic' -and -not (Test-Path -LiteralPath $pathsB.CliEnvironment) -and -not (Test-Path -LiteralPath $pathsB.CliEnvironmentSh))

  # Without a PAT request, the session keeps no PAT: this launch didn't issue the one it had, whatever endpoint it was on.
  Publish-IsolatedCliAccess -Paths $pathsB -GraceServerUri 'http://127.0.0.1:50090'
  Assert-That 'a session moved to a stack without a new PAT drops the other stack''s PAT' ($env:GRACE_SERVER_URI -ceq 'http://127.0.0.1:50090' -and [string]::IsNullOrEmpty($env:GRACE_TOKEN))
  $env:GRACE_TOKEN = 'grace-pat-1258-same-port-synthetic'
  Publish-IsolatedCliAccess -Paths $pathsB -GraceServerUri 'http://127.0.0.1:50090'
  Assert-That 'a session already on that endpoint drops a PAT another stack on the same port could have issued' ($env:GRACE_SERVER_URI -ceq 'http://127.0.0.1:50090' -and [string]::IsNullOrEmpty($env:GRACE_TOKEN))
} finally {
  $env:GRACE_SERVER_URI = $savedUri
  $env:GRACE_TOKEN = $savedToken
}

# ----- Service Bus helper -----

function New-FakeServiceBusRunner([int] $ExitCode, [string[]] $Output, [string] $ErrorText = '') {
  return { param($Arguments, $ConnectionString) [pscustomobject]@{ ExitCode = $ExitCode; Output = $Output; Error = $ErrorText } }.GetNewClosure()
}

Assert-That 'the launcher reads the namespace the helper names' ((Get-IsolatedServiceBusNamespace -Runner (New-FakeServiceBusRunner 0 @("namespace=$fakeNamespace", 'topic.AutoDeleteOnIdle=01:00:00'))) -eq $fakeNamespace)
$handed = [Collections.Generic.List[string]]::new()
$handingRunner = { param($Arguments, $ConnectionString) $handed.Add("$($Arguments[0]):$($ConnectionString -ceq $fakeConnection)"); [pscustomobject]@{ ExitCode = 0; Output = @("namespace=$fakeNamespace", 'deleted'); Error = '' } }.GetNewClosure()
$null = Get-IsolatedServiceBusNamespace -ConnectionString $fakeConnection -Runner $handingRunner
$null = New-IsolatedServiceBusTopic -Topic $planA.ServiceBusTopic -ConnectionString $fakeConnection -Runner $handingRunner
$null = Remove-IsolatedServiceBusTopic -Topic $planA.ServiceBusTopic -Namespace $fakeNamespace -ConnectionString $fakeConnection -Runner $handingRunner
Assert-That 'each helper call hands the helper the connection string it was given' (($handed -join ',') -ceq 'describe:True,create:True,delete:True') "handed: $($handed -join ',')"
Assert-That 'creating a topic returns the namespace it was created in' ((New-IsolatedServiceBusTopic -Topic $planA.ServiceBusTopic -Runner (New-FakeServiceBusRunner 0 @("namespace=$fakeNamespace"))) -eq $fakeNamespace)
Assert-That 'deleting a topic that is already gone counts as done' ((Remove-IsolatedServiceBusTopic -Topic $planA.ServiceBusTopic -Namespace $fakeNamespace -Runner (New-FakeServiceBusRunner 0 @('absent'))) -eq 'absent')
Assert-Throws 'a failed helper run stops with its reason' { New-IsolatedServiceBusTopic -Topic $planA.ServiceBusTopic -Runner (New-FakeServiceBusRunner 4 @() 'Creating topic x in y failed: ServiceBusException (MessagingEntityAlreadyExists).') } 'MessagingEntityAlreadyExists'
Assert-Throws 'a helper run that reports nothing isn''t taken as a delete' { Remove-IsolatedServiceBusTopic -Topic $planA.ServiceBusTopic -Namespace $fakeNamespace -Runner (New-FakeServiceBusRunner 0 @()) } "didn't report what happened"

$isolationModule = Get-Module DebugLocalIsolation
$savedConnections = @{}
foreach ($name in $connectionNames + $dotnetRootNames) { $savedConnections[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
  foreach ($name in $connectionNames) { [Environment]::SetEnvironmentVariable($name, $syntheticConnection) }
  foreach ($name in $dotnetRootNames) { Set-IsolatedEnvironmentValue -Name $name -Value $null }

  # The helper is built as a build step, from a session that has both names set. The real build runs first; then a fake
  # dotnet records which names the build inherited, whether its standard input held anything, and what it was asked to
  # build, for a helper project whose path has spaces.
  & $isolationModule { $script:ServiceBusHelperBuilt = $false }
  $helper = Get-IsolatedServiceBusHelper
  Assert-That 'the launcher runs the built helper executable' ($helper -like '*\DebugLocalServiceBus\bin\DebugLocalServiceBus.exe' -and (Test-Path -LiteralPath $helper -PathType Leaf)) "helper: $helper"

  $dotnetSaw = Join-Path $scratch 'fake-dotnet.saw'
  $fakeDotnet = Join-Path $scratch 'fake-dotnet.cmd'
  Set-Content -LiteralPath $fakeDotnet -Encoding ascii -Value @(
    '@echo off'
    "echo call: %~1 %~2>> ""$dotnetSaw"""
    "if defined GRACE_TEST_SERVICEBUS_CONNECTION_STRING echo inherited test namespace>> ""$dotnetSaw"""
    "if defined grace__azure_service_bus__connectionstring echo inherited grace-server>> ""$dotnetSaw"""
    'set "stdinline="'
    'set /p stdinline='
    "if defined stdinline echo stdin>> ""$dotnetSaw"""
    'exit /b 0'
  )
  $spacedHelper = Join-Path $scratch 'helper checkout with spaces/DebugLocalServiceBus'
  New-Item -ItemType Directory -Path (Join-Path $spacedHelper 'bin') -Force | Out-Null
  $spacedProject = Join-Path $spacedHelper 'DebugLocalServiceBus.fsproj'
  Set-Content -LiteralPath (Join-Path $spacedHelper 'bin/DebugLocalServiceBus.exe') -Value 'stand-in for a built helper'
  $realHelperPaths = & $isolationModule { @($script:ServiceBusProject, $script:ServiceBusHelper) }
  try {
    & $isolationModule { param($Project, $Folder) $script:ServiceBusProject = $Project; $script:ServiceBusHelper = Join-Path $Folder 'bin/DebugLocalServiceBus.exe'; $script:ServiceBusHelperBuilt = $false } $spacedProject $spacedHelper
    $null = Get-IsolatedServiceBusHelper -FilePath $fakeDotnet
    $dotnetLines = @(Get-Content -LiteralPath $dotnetSaw)
    Assert-That 'the helper''s build inherits neither connection string name and reads nothing on its standard input' (($dotnetLines -join ' / ') -ceq "call: build $spacedProject") "dotnet saw: $($dotnetLines -join ' / ')"
    $null = Get-IsolatedServiceBusHelper -FilePath $fakeDotnet
    Assert-That 'the helper is built once per launcher run' (@(Get-Content -LiteralPath $dotnetSaw).Count -eq 1)
  } finally {
    & $isolationModule { param($Paths) $script:ServiceBusProject = $Paths[0]; $script:ServiceBusHelper = $Paths[1]; $script:ServiceBusHelperBuilt = $true } $realHelperPaths
  }

  # The helper process gets the connection string on its standard input and neither connection string name in its
  # environment, though the launcher's environment has both. A recorder stands in for the built helper and prints only
  # what it saw, never a value.
  $helperRecorder = Join-Path $scratch 'helper-recorder.ps1'
  Set-Content -LiteralPath $helperRecorder -Encoding utf8NoBOM -Value @(
    "`$handed = [Console]::In.ReadLine()"
    "`$seen = @(foreach (`$name in 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING', 'grace__azure_service_bus__connectionstring') { if ([Environment]::GetEnvironmentVariable(`$name)) { `$name } })"
    "'stdin: ' + (`$handed -ceq '$fakeConnection')"
    "'inherited: ' + (`$seen -join ',')"
    "'arguments: ' + (`$args -join ' ')"
    "'root x64: ' + `$env:DOTNET_ROOT_X64 + '; root: ' + `$env:DOTNET_ROOT"
    'if ($args[0] -ceq ''fail'') { exit 7 }'
  )
  $privateDotnet = Join-Path $scratch 'private dotnet for the helper'
  $fakeMuxer = New-FakeMuxer $privateDotnet 0x8664
  function Invoke-HelperRecorder([string[]] $Arguments) {
    return Invoke-IsolatedServiceBusProcess -FilePath (Get-Process -Id $PID).Path -Prefix @('-NoProfile', '-NonInteractive', '-File', $helperRecorder) -Arguments $Arguments -ConnectionString $fakeConnection -DotnetPath $fakeMuxer
  }
  <# Names the runtime root variables in this process's environment, empty ones included. #>
  function Get-PresentRootNames { return @($dotnetRootNames | Where-Object { [Environment]::GetEnvironmentVariables().Contains($_) }) -join ',' }
  $helperRun = Invoke-HelperRecorder @('create', $planA.ServiceBusTopic)
  $helperSaw = @($helperRun.Output) -join ' | '
  Assert-That 'the helper finds the runtime of the dotnet that built it' (@($helperRun.Output) -ccontains "root x64: $privateDotnet; root: ") "recorder: $helperSaw"
  $afterSuccess = Get-PresentRootNames
  Assert-That 'a helper run that succeeds leaves no runtime root name in the launcher''s environment' ($afterSuccess -ceq '') "present: $afterSuccess"
  $failedRun = Invoke-HelperRecorder @('fail')
  $afterFailure = Get-PresentRootNames
  Assert-That 'a helper run that fails leaves no runtime root name in the launcher''s environment' ($failedRun.ExitCode -eq 7 -and $afterFailure -ceq '') "exit $($failedRun.ExitCode); present: $afterFailure"
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT' -Value 'C:\machine-wide dotnet'
  $machineWideRun = Invoke-HelperRecorder @('describe')
  Assert-That 'the helper gets DOTNET_ROOT_X64 beside a machine-wide DOTNET_ROOT' (@($machineWideRun.Output) -ccontains "root x64: $privateDotnet; root: C:\machine-wide dotnet") "recorder: $(@($machineWideRun.Output) -join ' | ')"
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT' -Value $null
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT_X64' -Value 'C:\explicit dotnet'
  $explicitRun = Invoke-HelperRecorder @('describe')
  $explicitAfter = [Environment]::GetEnvironmentVariable('DOTNET_ROOT_X64')
  Set-IsolatedEnvironmentValue -Name 'DOTNET_ROOT_X64' -Value $null
  Assert-That 'the helper keeps a DOTNET_ROOT_X64 the launcher already has, and so does the launcher' (@($explicitRun.Output) -ccontains 'root x64: C:\explicit dotnet; root: ' -and $explicitAfter -ceq 'C:\explicit dotnet') "recorder: $(@($explicitRun.Output) -join ' | '); after: $explicitAfter"
  Assert-That 'the helper gets the connection string on its standard input' ($helperRun.ExitCode -eq 0 -and $helperSaw.Contains('stdin: True')) "recorder: $helperSaw"
  Assert-That 'the helper inherits neither connection string name' (@($helperRun.Output) -ccontains 'inherited: ') "recorder: $helperSaw"
  Assert-That 'the helper gets its arguments, and no argument carries the connection string' ($helperSaw.Contains("arguments: create $($planA.ServiceBusTopic)") -and -not $helperSaw.Contains($fakeKey)) "recorder: $helperSaw"
  Assert-That 'the launcher keeps its own connection strings after the helper runs' (@($connectionNames | Where-Object { [Environment]::GetEnvironmentVariable($_) -cne $syntheticConnection }).Count -eq 0)
} finally {
  foreach ($name in $savedConnections.Keys) { Set-IsolatedEnvironmentValue -Name $name -Value $savedConnections[$name] }
}

# The built helper itself, with a synthetic connection string and no network call.
function Invoke-ServiceBusHelper([string] $Connection, [string[]] $Arguments) {
  $result = Invoke-IsolatedServiceBusProcess -FilePath $helper -Arguments $Arguments -ConnectionString $Connection
  return [pscustomobject]@{ ExitCode = $result.ExitCode; Output = ((@($result.Output) -join "`n") + "`n" + $result.Error) }
}

$described = Invoke-ServiceBusHelper $fakeConnection @('describe')
Assert-That 'the helper uses the hosted harness''s topic and subscription options' ($described.ExitCode -eq 0 -and $described.Output -match "namespace=$([regex]::Escape($fakeNamespace))" -and $described.Output -match 'topic.AutoDeleteOnIdle=01:00:00' -and $described.Output -match 'topic.DefaultMessageTimeToLive=01:00:00' -and $described.Output -match 'subscription.Name=grace-server' -and $described.Output -match 'subscription.LockDuration=00:01:00' -and $described.Output -match 'subscription.DefaultMessageTimeToLive=01:00:00') "output: $($described.Output)"
$wrongNamespace = Invoke-ServiceBusHelper $fakeConnection @('delete', $planA.ServiceBusTopic, 'other.servicebus.windows.net')
Assert-That 'the helper deletes nothing when the namespace isn''t the one the topic was created in' ($wrongNamespace.ExitCode -eq 3 -and $wrongNamespace.Output -match 'nothing was deleted') "exit $($wrongNamespace.ExitCode): $($wrongNamespace.Output)"
foreach ($case in @(
    @{ Name = 'an emulator connection string'; Value = "$fakeConnection;UseDevelopmentEmulator=true" },
    @{ Name = 'an entity-scoped connection string'; Value = "$fakeConnection;EntityPath=topic" },
    @{ Name = 'a connection string for another host'; Value = $fakeConnection.Replace('servicebus.windows.net', 'example.com') },
    @{ Name = 'a missing connection string'; Value = '' }
  )) {
  $refusedRun = Invoke-ServiceBusHelper $case.Value @('describe')
  Assert-That "the helper refuses $($case.Name) and never prints the key" ($refusedRun.ExitCode -eq 2 -and -not $refusedRun.Output.Contains($fakeKey)) "exit $($refusedRun.ExitCode): $($refusedRun.Output)"
}
$badTopic = Invoke-ServiceBusHelper $fakeConnection @('create', 'graceeventstream')
Assert-That 'the helper creates only grace-test topics' ($badTopic.ExitCode -eq 2)

# ----- Dry runs of the script itself -----

<#
  Runs $Script, this checkout's launcher unless named, with $Arguments as typed on its command line, its run folders
  defaulted to the scratch profile, never the real one. $Environment adds to the environment it starts with.
  -WithoutProcessApis makes the launcher's check report the process APIs missing, as on PowerShell 7.6.
#>
function Invoke-StartScript([string[]] $Arguments, [string] $Connection = $null, [string] $Script = $startScript, [hashtable] $Environment = @{}, [switch] $WithoutProcessApis) {
  $saved = @{ GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING }
  foreach ($name in $Environment.Keys) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
  try {
    $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $Connection
    foreach ($name in $Environment.Keys) { Set-IsolatedEnvironmentValue -Name $name -Value $Environment[$name] }
    $tokens = @(foreach ($argument in $Arguments) { if ($argument.StartsWith('-')) { $argument } else { "'$($argument.Replace("'", "''"))'" } })
    $missingApis = if ($WithoutProcessApis) { "`$global:PSDefaultParameterValues['Assert-IsolatedStartSupported:SimulateMissingProcessApis'] = `$true; " } else { '' }
    $command = "$missingApis`$global:PSDefaultParameterValues['Get-IsolatedRunPaths:UserProfile'] = '$scratch'; & '$Script' $($tokens -join ' ')"
    $output = & pwsh -NoProfile -NonInteractive -Command $command 2>&1 | Out-String
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
  } finally {
    foreach ($name in $saved.Keys) { Set-IsolatedEnvironmentValue -Name $name -Value $saved[$name] }
  }
}

$stopAlone = Invoke-StartScript @('-Stop')
Assert-That '-Stop alone refuses, so it never reaches a default stack' ($stopAlone.ExitCode -ne 0 -and $stopAlone.Output -match '-Stop applies only with -Isolated')
$shortTimeout = Invoke-StartScript @('-St', '25', '-Stop')
Assert-That '-St still names -StartupTimeoutSeconds beside -Stop' ($shortTimeout.ExitCode -ne 0 -and $shortTimeout.Output -match '-Stop applies only with -Isolated' -and $shortTimeout.Output -notmatch 'ambiguous') "output: $($shortTimeout.Output)"
$withUri = Invoke-StartScript @('-Isolated', '-GraceServerUri', 'http://localhost:5000')
Assert-That '-Isolated refuses a fixed server URI' ($withUri.ExitCode -ne 0 -and $withUri.Output -match "GraceServerUri doesn't apply with -Isolated")
$invalidStop = Invoke-StartScript @('-Isolated','-Stop','-StopValidationRun','wt-000000001258')
Assert-That 'a validation stop refuses developer stack ids' ($invalidStop.ExitCode -ne 0 -and $invalidStop.Output -match 'local validation run id')
$activeStop = Invoke-StartScript @('-Isolated','-Stop','-StopValidationRun',(New-ValidationRunId))
Assert-That 'a validation stop refuses a live launcher' ($activeStop.ExitCode -ne 0 -and $activeStop.Output -match 'launcher may still be running')
$noKey = Invoke-StartScript @('-Isolated', '-NoBuild')
Assert-That '-Isolated without the test namespace stops before starting anything' ($noKey.ExitCode -ne 0 -and $noKey.Output -match 'needs GRACE_TEST_SERVICEBUS_CONNECTION_STRING' -and $noKey.Output -notmatch 'Starting this worktree')
$emulatorKey = Invoke-StartScript @('-Isolated', '-NoBuild') "$fakeConnection;UseDevelopmentEmulator=true"
Assert-That '-Isolated with an emulator connection string stops before starting anything, without printing the key' ($emulatorKey.ExitCode -ne 0 -and $emulatorKey.Output -match 'must identify an Azure Service Bus namespace' -and $emulatorKey.Output -notmatch 'Starting this worktree' -and -not $emulatorKey.Output.Contains($fakeKey)) "output: $($emulatorKey.Output)"

# A start or stop of this worktree's stack waits while another holds its lock. The held lock is this checkout's run's
# lock under the scratch profile, where the wrapper points the script.
$ownPaths = Get-IsolatedRunPaths -RunId (Get-IsolatedRunId -RepoRoot $repoRoot) -UserProfile $scratch
$heldLock = Enter-IsolatedRunLock -Paths $ownPaths
try {
  $blockedStop = Invoke-StartScript @('-Isolated', '-Stop')
  Assert-That 'a stop waits while another start or stop of the same worktree runs' ($blockedStop.ExitCode -ne 0 -and $blockedStop.Output -match 'Another start or stop of this worktree' -and $blockedStop.Output -notmatch 'Stopping isolated DebugLocal stack') "output: $($blockedStop.Output)"
} finally {
  Exit-IsolatedRunLock -Lock $heldLock
}

# A fake docker stands in for Docker: it records each call and which connection string names it inherited, never their
# values, and lists the names in GRACE_1258_FAKE_CONTAINERS.
$fakeDockerBin = Join-Path $scratch 'fake-docker'
New-Item -ItemType Directory -Path $fakeDockerBin -Force | Out-Null
$dockerSaw = Join-Path $scratch 'fake-docker.saw'
Set-Content -LiteralPath (Join-Path $fakeDockerBin 'docker.cmd') -Encoding ascii -Value @(
  '@echo off'
  "echo call: %1 %2>> ""$dockerSaw"""
  "if defined GRACE_TEST_SERVICEBUS_CONNECTION_STRING echo inherited test namespace>> ""$dockerSaw"""
  "if defined grace__azure_service_bus__connectionstring echo inherited grace-server>> ""$dockerSaw"""
  'if defined GRACE_1258_FAKE_CONTAINERS echo %GRACE_1258_FAKE_CONTAINERS%'
  'exit /b 0'
)
$withFakeDocker = @{ Path = "$fakeDockerBin;$env:Path"; grace__azure_service_bus__connectionstring = 'grace-1258-synthetic-connection' }

# A stop's Docker commands inherit neither connection string name, though the launcher started with both.
$stopWithKey = Invoke-StartScript @('-Isolated', '-Stop') $fakeConnection -Environment $withFakeDocker
$dockerLines = @(Get-Content -LiteralPath $dockerSaw -ErrorAction SilentlyContinue)
Assert-That 'a stop lists containers through Docker' ($stopWithKey.ExitCode -eq 0 -and @($dockerLines | Where-Object { $_ -like 'call: ps *' }).Count -gt 0) "exit $($stopWithKey.ExitCode); docker saw: $($dockerLines -join ' / '); output: $($stopWithKey.Output)"
Assert-That 'a stop''s Docker commands inherit neither connection string name the launcher started with' (@($dockerLines | Where-Object { $_ -like 'inherited*' }).Count -eq 0) "docker saw: $($dockerLines -join ' / ')"

# Dry launches from a scratch worktree with the launcher scripts, the helper's sources, the launch settings, and an
# AppHost project that builds nothing and says its build goes to a file that doesn't exist: each launch must stop
# before it creates a topic.
$dryRoot = Join-Path $scratch 'dry worktree'
New-Item -ItemType Directory -Path (Join-Path $dryRoot 'scripts/DebugLocalServiceBus'), (Join-Path $dryRoot 'src/Grace.Aspire.AppHost/Properties') -Force | Out-Null
Copy-Item -LiteralPath $startScript, (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Destination (Join-Path $dryRoot 'scripts')
Copy-Item -LiteralPath $serviceBusSources -Destination (Join-Path $dryRoot 'scripts/DebugLocalServiceBus')
Copy-Item -LiteralPath $launchSettings -Destination (Join-Path $dryRoot 'src/Grace.Aspire.AppHost/Properties')
Set-Content -LiteralPath (Join-Path $dryRoot 'src/Grace.Aspire.AppHost/Grace.Aspire.AppHost.csproj') -Encoding utf8NoBOM -Value @(
  '<Project>'
  '  <PropertyGroup><TargetPath>$(MSBuildProjectDirectory)\bin\Debug\Grace.Aspire.AppHost.dll</TargetPath></PropertyGroup>'
  '</Project>'
)
$dryScript = Join-Path $dryRoot 'scripts/start-debuglocal.ps1'
$dryRunId = Get-IsolatedRunId -RepoRoot $dryRoot
$dryPaths = Get-IsolatedRunPaths -RunId $dryRunId -UserProfile $scratch

# On a PowerShell without the process APIs a start needs, a start stops before it writes, builds, calls Docker or creates
# a topic, and says which PowerShell it needs. This runs first: the launches after it write those things.
$dockerCallsBefore = @(Get-Content -LiteralPath $dockerSaw -ErrorAction SilentlyContinue).Count
$withoutApis = Invoke-StartScript @('-Isolated') $fakeConnection -Script $dryScript -Environment $withFakeDocker -WithoutProcessApis
$written = @(@((Join-Path $dryRoot '.grace'), (Join-Path $dryRoot 'scripts/DebugLocalServiceBus/bin'), (Join-Path $dryRoot 'scripts/DebugLocalServiceBus/obj'), (Join-Path $dryRoot 'src/Grace.Aspire.AppHost/bin'), $dryPaths.StateRoot, $dryPaths.LauncherState) | Where-Object { Test-Path -LiteralPath $_ })
$versionPattern = "needs PowerShell 7\.7 or later.*This is PowerShell $([regex]::Escape("$($PSVersionTable.PSVersion)"))"
Assert-That 'without the process APIs a start fails and names the PowerShell it needs and the one running' ($withoutApis.ExitCode -ne 0 -and ($withoutApis.Output -replace '\s+', ' ') -match $versionPattern) "exit $($withoutApis.ExitCode); output: $($withoutApis.Output)"
Assert-That 'without the process APIs a start prepares, builds and creates nothing' ($withoutApis.Output -notmatch 'Preparing isolated|Building|Creating this stack' -and $written.Count -eq 0 -and @(Get-Content -LiteralPath $dockerSaw -ErrorAction SilentlyContinue).Count -eq $dockerCallsBefore) "left: $($written -join ', '); output: $($withoutApis.Output)"

# A refused start leaves the session that ran it as it was: run with & from another folder, it changes neither the
# location, the loaded modules nor the environment. The session reports what changed, never a value.
$sessionCheck = Join-Path $scratch 'session-check.ps1'
Set-Content -LiteralPath $sessionCheck -Encoding utf8NoBOM -Value @(
  'param([string] $Launcher, [string] $Elsewhere, [string] $Connection, [string] $DockerBin)'
  '$env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $Connection'
  '$env:grace__azure_service_bus__connectionstring = ''grace-1258-synthetic-connection'''
  '$env:Path = "$DockerBin;$env:Path"'
  '$global:PSDefaultParameterValues[''Assert-IsolatedStartSupported:SimulateMissingProcessApis''] = $true'
  "`$global:PSDefaultParameterValues['Get-IsolatedRunPaths:UserProfile'] = '$scratch'"
  'Set-Location -LiteralPath $Elsewhere'
  '$locationBefore = (Get-Location).Path'
  '$modulesBefore = @(Get-Module | ForEach-Object Name | Sort-Object) -join '','''
  '$environmentBefore = @(Get-ChildItem Env: | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" })'
  '$message = '''''
  'try { & $Launcher -Isolated } catch { $message = $_.Exception.Message }'
  '$locationAfter = (Get-Location).Path'
  '$modulesAfter = @(Get-Module | ForEach-Object Name | Sort-Object) -join '','''
  '$environmentAfter = @(Get-ChildItem Env: | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" })'
  '$changedNames = @(Compare-Object $environmentBefore $environmentAfter | ForEach-Object { ($_.InputObject -split ''='', 2)[0] } | Sort-Object -Unique) -join '','''
  '[pscustomobject]@{ Message = $message; LocationKept = $locationBefore -eq $locationAfter; ModulesBefore = $modulesBefore; ModulesAfter = $modulesAfter; IsolationLoaded = $null -ne (Get-Module -Name DebugLocalIsolation); ChangedNames = $changedNames } | ConvertTo-Json -Compress'
)
$elsewhere = Join-Path $scratch 'elsewhere'
New-Item -ItemType Directory -Path $elsewhere -Force | Out-Null
$sessionJson = & pwsh -NoProfile -NonInteractive -File $sessionCheck -Launcher $dryScript -Elsewhere $elsewhere -Connection $fakeConnection -DockerBin $fakeDockerBin 2>&1 | Out-String
$session = try { @($sessionJson -split "`r?`n" | Where-Object { $_.StartsWith('{') })[-1] | ConvertFrom-Json } catch { $null }
$fullMessage = "^An isolated start needs PowerShell 7\.7 or later, the first release on \.NET 11, whose process APIs it starts the AppHost with\. This is PowerShell $([regex]::Escape("$($PSVersionTable.PSVersion)")) on \.NET $([regex]::Escape("$([Environment]::Version)"))\. No stack was started\. -Isolated -Stop still works on PowerShell 7\.6\.$"
Assert-That 'a refused start run with & names the PowerShell it needs, the one running, and the stop that still works' ($null -ne $session -and $session.Message -match $fullMessage) "session: $sessionJson"
Assert-That 'a refused start leaves the caller in its own folder' ($null -ne $session -and $session.LocationKept) "session: $sessionJson"
Assert-That 'a refused start loads no module, DebugLocalIsolation included' ($null -ne $session -and $session.ModulesBefore -ceq $session.ModulesAfter -and -not $session.IsolationLoaded) "session: $sessionJson"
Assert-That 'a refused start leaves the caller''s environment as it was' ($null -ne $session -and $session.ChangedNames -eq '') "session: $sessionJson"

# A stop runs on that PowerShell, so it can clean up a stack a later PowerShell started.
$stopWithoutApis = Invoke-StartScript @('-Isolated', '-Stop') -Environment $withFakeDocker -WithoutProcessApis
Assert-That 'without the process APIs a stop still runs' ($stopWithoutApis.ExitCode -eq 0 -and $stopWithoutApis.Output -match 'Stopping isolated DebugLocal stack' -and $stopWithoutApis.Output -notmatch 'needs PowerShell 7\.7') "exit $($stopWithoutApis.ExitCode); output: $($stopWithoutApis.Output)"

# A launch lists Docker's containers itself, whatever an earlier stop recorded, and waits while one of its own is there.
$listed = Invoke-StartScript @('-Isolated', '-NoBuild') $fakeConnection -Script $dryScript -Environment ($withFakeDocker + @{ GRACE_1258_FAKE_CONTAINERS = "redis-$dryRunId" })
Assert-That 'a launch waits while Docker lists one of its containers now' ($listed.ExitCode -ne 0 -and $listed.Output -match "didn't finish \(container\(s\) redis-$dryRunId\)" -and $listed.Output -notmatch 'Creating this stack') "exit $($listed.ExitCode); output: $($listed.Output)"
Assert-That 'on this PowerShell a start goes past the process API check' ($listed.Output -match 'Preparing isolated DebugLocal stack' -and $listed.Output -notmatch 'needs PowerShell 7\.7') "output: $($listed.Output)"
Assert-That 'the launch''s own Docker listing inherits neither connection string name'(@(Get-Content -LiteralPath $dockerSaw | Where-Object { $_ -like 'inherited*' }).Count -eq 0)

# With -NoBuild and no built AppHost, the launch stops before it records or creates anything.
$unbuilt = Invoke-StartScript @('-Isolated', '-NoBuild') $fakeConnection -Script $dryScript -Environment $withFakeDocker
Assert-That 'a -NoBuild launch without a built AppHost stops before it creates a topic' ($unbuilt.ExitCode -ne 0 -and ($unbuilt.Output -replace '[\s|]', '') -match 'Thisworktree''sAppHostisn''tbuilt:\S*bin\\Debug\\Grace\.Aspire\.AppHost\.exedoesn''texist\.Runwithout-NoBuild' -and $unbuilt.Output -notmatch 'Creating this stack' -and -not (Test-Path -LiteralPath $dryPaths.LauncherState)) "exit $($unbuilt.ExitCode); output: $($unbuilt.Output)"

# ----- The live gate leaves stacks it didn't start -----

# Two scratch worktrees with the launcher scripts, and a process carrying the first one's run marker, as a stack someone
# else started would. The gate must refuse to run and must not stop that process.
$gateRoots = @((Join-Path $scratch 'gate a'), (Join-Path $scratch 'gate-b'))
foreach ($gateRoot in $gateRoots) {
  New-Item -ItemType Directory -Path (Join-Path $gateRoot 'scripts/DebugLocalServiceBus') -Force | Out-Null
  Copy-Item -LiteralPath $startScript, (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Destination (Join-Path $gateRoot 'scripts')
  Copy-Item -LiteralPath $serviceBusSources -Destination (Join-Path $gateRoot 'scripts/DebugLocalServiceBus')
}
$gateRunId = Get-IsolatedRunId -RepoRoot $gateRoots[0]
$preexisting = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList "-NoProfile -NonInteractive -Command ""Start-Sleep -Seconds 120 # --grace-isolated-run-id=$gateRunId""" -PassThru -WindowStyle Hidden
$savedConnection = $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING
try {
  Start-Sleep -Milliseconds 500
  $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $fakeConnection
  $gate = & pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'start-debuglocal-isolated.Live.ps1') -WorktreeA $gateRoots[0] -WorktreeB $gateRoots[1] -NoBuild 2>&1 | Out-String
  $gateExit = $LASTEXITCODE
  Assert-That 'the live gate refuses to run beside a stack it didn''t start' ($gateExit -ne 0 -and $gate -match 'is already running' -and $gate -notmatch 'Final stop') "exit $gateExit; output: $gate"
  Assert-That 'the live gate leaves that stack running' (-not $preexisting.HasExited)
} finally {
  $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $savedConnection
  if (-not $preexisting.HasExited) { $preexisting.Kill() }
  $preexisting.WaitForExit(10000) | Out-Null
}

if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }

if ($script:failures.Count -gt 0) {
  throw "$($script:failures.Count) check(s) failed:`n$($script:failures -join "`n")"
}

Write-Output 'All isolated DebugLocal launcher checks passed.'
