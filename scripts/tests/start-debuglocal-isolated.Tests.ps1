[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Checks `start-debuglocal.ps1 -Isolated` without Docker, Service Bus, or any credential: run identity, ports, the
# AppHost environment, CLI configuration, and which processes, containers, and topic a stop may touch.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Force
$startScript = Join-Path $PSScriptRoot '../start-debuglocal.ps1'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$scratch = Join-Path ([IO.Path]::GetTempPath()) "grace-1258-$([guid]::NewGuid().ToString('N'))"
$rootA = Join-Path $scratch 'worktree-a'
$rootB = Join-Path $scratch 'worktree-b'
$fakeKey = 'ZmFrZS1rZXktZm9yLWdyYWNlLTEyNTgtdGVzdHMtb25seQ=='
$fakeConnection = "Endpoint=sb://grace-1258-fake.servicebus.windows.net/;SharedAccessKeyName=fake-policy;SharedAccessKey=$fakeKey"
$hostedRunIdPattern = '^\d+-[0-9a-f]{8}-[0-9a-f]{8}-[0-9a-f]{12}$'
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

# ----- Run identity -----

$idA = Get-IsolatedRunId -RepoRoot $rootA
$idB = Get-IsolatedRunId -RepoRoot $rootB
Assert-That 'run ids have the wt-<12 hex> shape' ($idA -cmatch '^wt-[0-9a-f]{12}$' -and $idB -cmatch '^wt-[0-9a-f]{12}$') "$idA $idB"
Assert-That 'two worktrees get different run ids' ($idA -ne $idB)
Assert-That 'one worktree keeps its run id across path spelling' ((Get-IsolatedRunId -RepoRoot ($rootA.ToUpperInvariant() + '\')) -eq $idA)
Assert-That 'the hosted harness never takes a run id for one of its own orphans' ($idA -notmatch $hostedRunIdPattern -and $idB -notmatch $hostedRunIdPattern)
Assert-That 'the longest container name stays inside Aspire''s 64-character limit' ((Get-IsolatedContainerNames -RunId $idA | Measure-Object -Property Length -Maximum).Maximum -le 64)

# ----- Two plans -----

$planA = New-IsolatedDebugLocalPlan -RepoRoot $rootA -LaunchSettingsPath (Join-Path $repoRoot 'src/Grace.Aspire.AppHost/Properties/launchSettings.json') -UserProfile $scratch
$planB = New-IsolatedDebugLocalPlan -RepoRoot $rootB -LaunchSettingsPath (Join-Path $repoRoot 'src/Grace.Aspire.AppHost/Properties/launchSettings.json') -UserProfile $scratch
$portsA = @($planA.Ports.Dashboard, $planA.Ports.Otlp, $planA.Ports.ResourceService)
$portsB = @($planB.Ports.Dashboard, $planB.Ports.Otlp, $planB.Ports.ResourceService)
$reserved = Get-IsolatedReservedPorts

Assert-That 'each plan names its own run' ($planA.RunId -eq $idA -and $planB.RunId -eq $idB)
Assert-That 'the two stacks share no container name' (@($planA.ContainerNames | Where-Object { $planB.ContainerNames -contains $_ }).Count -eq 0)
Assert-That 'container names are the AppHost''s run-suffixed names' (($planA.ContainerNames -join ',') -ceq "cosmosdb-emulator-$idA,azurite-$idA,redis-$idA")
foreach ($name in 'StateRoot', 'AzuriteData', 'AddressFile', 'LauncherState', 'CliEnvironment', 'CliEnvironmentSh', 'LogDirectory') {
  Assert-That "the two stacks keep $name apart" ($planA.Paths.$name -ne $planB.Paths.$name -and $planA.Paths.$name.Contains($idA) -and $planB.Paths.$name.Contains($idB))
}
Assert-That 'Grace.Server records its address where the AppHost puts it' ($planA.Paths.AddressFile -eq (Join-Path $scratch ".grace/aspire/test-runs/$idA/grace-server.address"))
Assert-That 'each stack gets three different ports' ((@($portsA | Select-Object -Unique).Count -eq 3) -and (@($portsB | Select-Object -Unique).Count -eq 3))
Assert-That 'no stack asks for a reserved port, 1234 among them' (@(($portsA + $portsB) | Where-Object { $reserved -contains $_ }).Count -eq 0 -and $reserved -contains 1234)
Assert-That 'no AppHost setting names port 1234' (@((Get-EnvironmentValues $planA) + (Get-EnvironmentValues $planB) | Where-Object { $_ -match '(^|\D)1234(\D|$)' }).Count -eq 0)
Assert-That 'the two dashboards differ' ($planA.DashboardUrl -ne $planB.DashboardUrl -and $planA.Environment['ASPNETCORE_URLS'] -eq $planA.DashboardUrl)
Assert-That 'each stack gets its own grace-test topic' ($planA.ServiceBusTopic -cmatch '^grace-test-[0-9a-f]{32}$' -and $planA.ServiceBusTopic -ne $planB.ServiceBusTopic)

$environmentA = $planA.Environment
Assert-That 'the AppHost runs as the worktree''s run' ($environmentA['GRACE_TESTING'] -eq '1' -and $environmentA['GRACE_TEST_RUN_ID'] -eq $idA -and $environmentA['ASPIRE_RESOURCE_MODE'] -eq 'Local')
Assert-That 'the AppHost gets no fixed ports' ($environmentA.Contains('GRACE_TEST_FIXED_PORTS') -and $null -eq $environmentA['GRACE_TEST_FIXED_PORTS'])
Assert-That 'the AppHost gets the run''s topic and subscription, and no namespace' ($environmentA['grace__azure_service_bus__topic'] -eq $planA.ServiceBusTopic -and $environmentA['grace__azure_service_bus__subscription'] -eq 'grace-server' -and $environmentA.Contains('grace__azure_service_bus__namespace') -and $null -eq $environmentA['grace__azure_service_bus__namespace'])
Assert-That 'the plan carries no Service Bus key and drops the CLI''s and test namespace''s settings' (-not $environmentA.Contains('grace__azure_service_bus__connectionstring') -and $null -eq $environmentA['GRACE_TEST_SERVICEBUS_CONNECTION_STRING'] -and $null -eq $environmentA['GRACE_SERVER_URI'] -and $null -eq $environmentA['GRACE_TOKEN'])
Assert-That 'the plan keeps the DebugLocal profile''s other settings' ($environmentA['ASPNETCORE_ENVIRONMENT'] -eq 'Development' -and $environmentA['ASPIRE_ALLOW_UNSECURED_TRANSPORT'] -eq 'true')
Assert-That 'the AppHost starts without a launch profile and carries the run marker' (($planA.DotnetArgs -contains '--no-launch-profile') -and ($planA.DotnetArgs -notcontains '--launch-profile') -and $planA.DotnetArgs[-1] -ceq "--grace-isolated-run-id=$idA")

$picks = [Collections.Generic.Queue[int]]::new([int[]] @(1234, 5000, 1234, 40001, 40001, 18888, 40002, 40003))
$pickedPlan = New-IsolatedDebugLocalPlan -RepoRoot $rootA -UserProfile $scratch -PortPicker { $picks.Dequeue() }
Assert-That 'port selection skips reserved and repeated ports' (($pickedPlan.Ports.Dashboard, $pickedPlan.Ports.Otlp, $pickedPlan.Ports.ResourceService) -join ',' -eq '40001,40002,40003')

# ----- The default profile is unchanged -----

$profile = (Get-Content -Raw (Join-Path $repoRoot 'src/Grace.Aspire.AppHost/Properties/launchSettings.json') | ConvertFrom-Json).profiles.DebugLocal
Assert-That 'the DebugLocal profile still fixes its ports' ($profile.environmentVariables.GRACE_TEST_FIXED_PORTS -eq '1' -and $profile.environmentVariables.GRACE_TESTING -eq '1' -and $profile.applicationUrl -eq 'https://localhost:15010')

# ----- Process ownership -----

$t0 = [datetime]::new(2026, 12, 6, 12, 0, 0, [DateTimeKind]::Utc)
function New-Process([int] $Id, [int] $Parent, [int] $Minute, [string] $Name, [string] $CommandLine) {
  [pscustomobject]@{ ProcessId = $Id; ParentProcessId = $Parent; CreationDate = $t0.AddMinutes($Minute); Name = $Name; CommandLine = $CommandLine }
}

function New-ProcessTable {
  , [Collections.Generic.List[object]] @(
    New-Process 100 1 0 'dotnet.exe' """C:\Program Files\dotnet\dotnet.exe"" run --project $rootA\src\Grace.Aspire.AppHost\Grace.Aspire.AppHost.csproj --no-launch-profile -- --grace-isolated-run-id=$idA"
    New-Process 101 100 1 'dotnet.exe' """C:\Program Files\dotnet\dotnet.exe"" ""C:\Program Files\dotnet\sdk\MSBuild.dll"" /nodemode:1 /nodeReuse:true"
    New-Process 102 100 2 'Grace.Aspire.AppHost.exe' """$rootA\src\Grace.Aspire.AppHost\bin\Debug\net11.0\Grace.Aspire.AppHost.exe"" --grace-isolated-run-id=$idA"
    New-Process 103 102 3 'dcp.exe' 'dcp.exe start-apiserver --monitor 102'
    New-Process 104 103 4 'Grace.Server.exe' "$rootA\src\Grace.Server\bin\Debug\net11.0\Grace.Server.exe"
    New-Process 105 7 5 'Grace.Server.exe' 'recorded at launch, parent since exited'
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
  RunId           = $idA
  ServiceBusTopic = $planA.ServiceBusTopic
  Processes       = @(
    [pscustomobject]@{ ProcessId = 105; CreatedTicks = $t0.AddMinutes(5).Ticks; Name = 'Grace.Server.exe' }
    [pscustomobject]@{ ProcessId = 500; CreatedTicks = $t0.AddMinutes(8).Ticks; Name = 'Grace.Server.exe' }
  )
}

$ownedIds = @(Select-IsolatedOwnedProcesses -RunId $idA -State $stateA -ProcessTable (New-ProcessTable) | ForEach-Object ProcessId | Sort-Object)
Assert-That 'a stop owns only its launcher, AppHost, their stack descendants, and recorded processes' (($ownedIds -join ',') -eq '100,102,103,104,105') "owned: $($ownedIds -join ',')"
$copiedState = [pscustomobject]@{ RunId = $idB; Processes = @([pscustomobject]@{ ProcessId = 202; CreatedTicks = $t0.AddMinutes(2).Ticks }) }
$ownedWithCopiedState = @(Select-IsolatedOwnedProcesses -RunId $idA -State $copiedState -ProcessTable (New-ProcessTable) | ForEach-Object ProcessId | Sort-Object)
Assert-That 'another run''s launcher state grants nothing' (($ownedWithCopiedState -join ',') -eq '100,102,103,104') "owned: $($ownedWithCopiedState -join ',')"
Assert-That 'dotnet run is recognised as the launcher' ((Test-DotnetRunCommandLine '"C:\Program Files\dotnet\dotnet.exe" run --project x') -and -not (Test-DotnetRunCommandLine 'Grace.Aspire.AppHost.exe --grace-isolated-run-id=x'))

# ----- Stop -----

function Invoke-FakeStop([bool] $OrchestratorCleansUp, [scriptblock] $DeleteTopic, $State = $stateA) {
  $table = New-ProcessTable
  $context = [pscustomobject]@{ Stopped = [Collections.Generic.List[int]]::new(); Removed = [Collections.Generic.List[string]]::new(); Waits = 0 }
  $stopProcess = {
    param($ProcessId)
    $context.Stopped.Add($ProcessId)
    $table.RemoveAll([Predicate[object]] { param($p) $p.ProcessId -eq $ProcessId }) | Out-Null
    if ($OrchestratorCleansUp -and $ProcessId -eq 102) {
      $table.RemoveAll([Predicate[object]] { param($p) $p.ProcessId -in 103, 104, 105 }) | Out-Null
    }
  }.GetNewClosure()
  $listContainers = {
    , @("cosmosdb-emulator-$idA", "azurite-$idA", "redis-$idA", "redis-$idB", "azurite-$idB", 'redis-0123456789abcdef0123456789abcdef', 'azurite', 'lmstudio-helper', "redis-${idA}x")
  }.GetNewClosure()
  $removeContainer = { param($Name) $context.Removed.Add($Name); $true }.GetNewClosure()
  $actions = Stop-IsolatedDebugLocal -RunId $idA -State $State `
    -GetProcessTable { , $table.ToArray() }.GetNewClosure() `
    -StopProcess $stopProcess -ListContainers $listContainers -RemoveContainer $removeContainer `
    -DeleteTopic $DeleteTopic -Wait { $context.Waits++ }.GetNewClosure() -ExitWaitSeconds 3
  return [pscustomobject]@{ Actions = $actions; Stopped = @($context.Stopped); Removed = @($context.Removed); Waits = $context.Waits }
}

$deleted = [Collections.Generic.List[string]]::new()
$clean = Invoke-FakeStop -OrchestratorCleansUp $true -DeleteTopic { param($Topic) $deleted.Add($Topic) }.GetNewClosure()
Assert-That 'a stop stops the marked launcher and AppHost, and lets Aspire stop the rest' (($clean.Stopped -join ',') -eq '100,102') "stopped: $($clean.Stopped -join ',')"
Assert-That 'a stop removes exactly its own three containers' ((($clean.Removed | Sort-Object) -join ',') -ceq ((@("azurite-$idA", "cosmosdb-emulator-$idA", "redis-$idA") | Sort-Object) -join ',')) "removed: $($clean.Removed -join ',')"
Assert-That 'a stop deletes its own topic' (($deleted -join ',') -eq $planA.ServiceBusTopic)

$stubborn = Invoke-FakeStop -OrchestratorCleansUp $false -DeleteTopic $null
Assert-That 'a stop stops its own processes that outlive the AppHost, and nothing else' ((($stubborn.Stopped | Sort-Object) -join ',') -eq '100,102,103,104,105' -and $stubborn.Waits -eq 3) "stopped: $($stubborn.Stopped -join ','); waits: $($stubborn.Waits)"
Assert-That 'without the test namespace key a stop says it left the topic to expire' (@($stubborn.Actions | Where-Object { $_ -match 'left Service Bus topic .* idle' }).Count -eq 1)
foreach ($other in 101, 200, 202, 203, 300, 301, 400, 500, 600, 700) {
  Assert-That "a stop never touches process $other" (($clean.Stopped + $stubborn.Stopped) -notcontains $other)
}

# ----- Service Bus -----

$credential = ConvertFrom-TestServiceBusConnectionString -ConnectionString $fakeConnection
Assert-That 'the test namespace connection string parses' ($credential.Namespace -eq 'grace-1258-fake.servicebus.windows.net' -and $credential.KeyName -eq 'fake-policy')
Assert-Throws 'a missing connection string stops the launch' { ConvertFrom-TestServiceBusConnectionString -ConnectionString '' } 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING'
Assert-Throws 'an emulator connection string stops the launch' { ConvertFrom-TestServiceBusConnectionString -ConnectionString "$fakeConnection;UseDevelopmentEmulator=true" } 'Azure Service Bus namespace' $fakeKey
Assert-Throws 'an entity-scoped connection string stops the launch' { ConvertFrom-TestServiceBusConnectionString -ConnectionString "$fakeConnection;EntityPath=topic" } 'Azure Service Bus namespace' $fakeKey
Assert-Throws 'a connection string for another host stops the launch' { ConvertFrom-TestServiceBusConnectionString -ConnectionString $fakeConnection.Replace('servicebus.windows.net', 'example.com') } 'Azure Service Bus namespace' $fakeKey

$now = [DateTimeOffset]::FromUnixTimeSeconds(1800000000)
$sas = New-ServiceBusSasToken -ResourceUri 'https://grace-1258-fake.servicebus.windows.net/Topic' -KeyName 'fake-policy' -Key $fakeKey -Now $now -LifetimeSeconds 3600
$expectedResource = [Uri]::EscapeDataString('https://grace-1258-fake.servicebus.windows.net/topic')
$hmac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($fakeKey))
$expectedSignature = [Uri]::EscapeDataString([Convert]::ToBase64String($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$expectedResource`n1800003600"))))
Assert-That 'the SAS token signs the resource and expiry' ($sas -ceq "SharedAccessSignature sr=$expectedResource&sig=$expectedSignature&se=1800003600&skn=fake-policy" -and -not $sas.Contains($fakeKey))

$requests = New-ServiceBusTopicCreateRequests -Namespace $credential.Namespace -Topic $planA.ServiceBusTopic
Assert-That 'creating a topic is a topic PUT, then a grace-server subscription PUT' (($requests | ForEach-Object { "$($_.Method) $($_.Uri)" }) -join '|' -ceq "PUT https://$($credential.Namespace)/$($planA.ServiceBusTopic)?api-version=2021-05|PUT https://$($credential.Namespace)/$($planA.ServiceBusTopic)/subscriptions/grace-server?api-version=2021-05")
$topicXml = [xml] $requests[0].Body
$subscriptionXml = [xml] $requests[1].Body
Assert-That 'the topic expires after an hour idle, like the hosted harness''s' ((@($topicXml.entry.content.TopicDescription.ChildNodes | ForEach-Object LocalName) -join ',') -eq 'DefaultMessageTimeToLive,AutoDeleteOnIdle' -and $topicXml.entry.content.TopicDescription.AutoDeleteOnIdle -eq 'PT1H')
Assert-That 'the subscription matches the hosted harness''s' ((@($subscriptionXml.entry.content.SubscriptionDescription.ChildNodes | ForEach-Object LocalName) -join ',') -eq 'LockDuration,DefaultMessageTimeToLive' -and $subscriptionXml.entry.content.SubscriptionDescription.LockDuration -eq 'PT1M')
$deleteRequest = New-ServiceBusTopicDeleteRequest -Namespace $credential.Namespace -Topic $planA.ServiceBusTopic
Assert-That 'deleting a topic is one DELETE of that topic' ("$($deleteRequest.Method) $($deleteRequest.Uri)" -ceq "DELETE https://$($credential.Namespace)/$($planA.ServiceBusTopic)?api-version=2021-05")

$sent = [Collections.Generic.List[object]]::new()
$created = Invoke-ServiceBusManagementRequest -Request $requests[0] -Credential $credential -Send { param($Method, $Uri, $Headers, $Body) $sent.Add($Headers); 201 }.GetNewClosure()
Assert-That 'a request carries a SAS header, never the key' ($created -eq 201 -and $sent[0].Authorization.StartsWith('SharedAccessSignature sr=') -and -not $sent[0].Authorization.Contains($fakeKey))
Assert-That 'deleting a topic that is already gone counts as done' ((Invoke-ServiceBusManagementRequest -Request $deleteRequest -Credential $credential -Send { 404 }) -eq 404)
Assert-Throws 'a refused create names the request and status, not the key' { Invoke-ServiceBusManagementRequest -Request $requests[0] -Credential $credential -Send { 409 } } 'PUT .* returned HTTP 409' $fakeKey
Assert-Throws 'a failed send never repeats the exception text' { Invoke-ServiceBusManagementRequest -Request $requests[0] -Credential $credential -Send { throw "boom $fakeConnection" } } 'PUT .* failed' $fakeKey

# ----- Endpoint and CLI configuration -----

try {
  $paths = Get-IsolatedRunPaths -RunId $idA -UserProfile $scratch
  New-Item -ItemType Directory -Path $paths.StateRoot -Force | Out-Null
  Set-Content -LiteralPath $paths.AddressFile -Value @('https://127.0.0.1:50443', 'http://127.0.0.1:50080')
  Assert-That 'the stack''s endpoint is the http address its Grace.Server recorded' ((Read-IsolatedServerAddress -AddressFile $paths.AddressFile) -eq 'http://127.0.0.1:50080')
  Assert-That 'a stack with no recorded address has no endpoint yet' ($null -eq (Read-IsolatedServerAddress -AddressFile (Get-IsolatedRunPaths -RunId $idB -UserProfile $scratch).AddressFile))

  Write-IsolatedCliEnvironment -Paths $paths -GraceServerUri 'http://127.0.0.1:50080' -Token 'grace-pat-1258-fake'
  $cliEnvironment = & pwsh -NoProfile -NonInteractive -Command ". '$($paths.CliEnvironment)'; `"`$env:GRACE_SERVER_URI|`$env:GRACE_TOKEN`""
  Assert-That 'the PowerShell CLI file sets this stack''s endpoint and token' ($cliEnvironment -eq 'http://127.0.0.1:50080|grace-pat-1258-fake') "got: $cliEnvironment"
  $shellFile = Get-Content -Raw -LiteralPath $paths.CliEnvironmentSh
  Assert-That 'the bash / zsh CLI file sets the same' ($shellFile.Contains("export GRACE_SERVER_URI='http://127.0.0.1:50080'") -and $shellFile.Contains("export GRACE_TOKEN='grace-pat-1258-fake'"))
  Assert-That 'the CLI files live under the run''s own folder' ($paths.CliEnvironment.StartsWith($paths.StateRoot) -and $paths.CliEnvironment -ne (Get-IsolatedRunPaths -RunId $idB -UserProfile $scratch).CliEnvironment)
} finally {
  if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

# ----- Dry runs of the script itself -----

function Invoke-StartScript([string[]] $Arguments) {
  $saved = $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING
  try {
    $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $null
    $output = & pwsh -NoProfile -NonInteractive -File $startScript @Arguments 2>&1 | Out-String
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
  } finally {
    $env:GRACE_TEST_SERVICEBUS_CONNECTION_STRING = $saved
  }
}

$stopAlone = Invoke-StartScript @('-Stop')
Assert-That '-Stop alone refuses, so it never reaches a default stack' ($stopAlone.ExitCode -ne 0 -and $stopAlone.Output -match '-Stop applies only with -Isolated')
$withUri = Invoke-StartScript @('-Isolated', '-GraceServerUri', 'http://localhost:5000')
Assert-That '-Isolated refuses a fixed server URI' ($withUri.ExitCode -ne 0 -and $withUri.Output -match "GraceServerUri doesn't apply with -Isolated")
$noKey = Invoke-StartScript @('-Isolated', '-NoBuild')
Assert-That '-Isolated without the test namespace stops before starting anything' ($noKey.ExitCode -ne 0 -and $noKey.Output -match 'needs GRACE_TEST_SERVICEBUS_CONNECTION_STRING' -and $noKey.Output -notmatch 'Starting this worktree')

if ($script:failures.Count -gt 0) {
  throw "$($script:failures.Count) check(s) failed:`n$($script:failures -join "`n")"
}

Write-Output 'All isolated DebugLocal launcher checks passed.'
