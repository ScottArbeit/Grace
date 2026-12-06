#Requires -Version 7.4
<#
  Helpers for `start-debuglocal.ps1 -Isolated`: one DebugLocal stack per worktree, beside other worktrees' stacks and
  the default DebugLocal stack on the same machine.

  A worktree's stack is named by its run id, which comes from the worktree's full path. The AppHost treats it like a
  hosted test run's id: it suffixes the emulator containers and the Orleans cluster and service ids with it, leases
  Orleans ports for it, keeps the run's Azurite data and Grace.Server address under its own folder, and lets Aspire pick
  every emulator host port. The run id doesn't have the hosted harness's `<pid>-<scope>-<start>-<guid>` shape, so the
  harness's orphan cleanup never takes an isolated stack's containers or folders.

  Stop and cleanup find what a stack owns by its run id: the processes it recorded at launch (process id plus creation
  time, so a reused process id doesn't count), the processes whose command line carries the run's marker, their
  descendants, and the containers whose names the AppHost derives from the run id. Nothing is found by port.
#>

Set-StrictMode -Version Latest

# Every port the default DebugLocal profile or a nearby tool fixes. An isolated stack never asks for one of them, so it
# can't take the default stack's ports or whatever holds 1234 on this machine.
$script:ReservedPorts = @(1234, 5000, 5001, 6379, 8081, 10000, 10001, 10002, 11111, 15009, 15010, 16196, 18888, 18889, 30000)

$script:ContainerPrefixes = @('cosmosdb-emulator', 'azurite', 'redis')
$script:ServiceBusSubscription = 'grace-server'
$script:ServiceBusApiVersion = '2021-05'
$script:ServiceBusLifetime = 'PT1H'
$script:MarkerName = '--grace-isolated-run-id'

function Get-IsolatedReservedPorts { return , $script:ReservedPorts }

<# Returns a worktree's run id: `wt-` and 12 hex characters of a hash of its full path, case-insensitively. #>
function Get-IsolatedRunId {
  param([Parameter(Mandatory)][string] $RepoRoot)

  $normalized = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/').ToLowerInvariant()
  $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($normalized))
  return 'wt-' + [Convert]::ToHexString($hash).Substring(0, 12).ToLowerInvariant()
}

<# Returns the command-line argument that marks a stack's AppHost processes as the run's own. #>
function Get-IsolatedRunMarker {
  param([Parameter(Mandatory)][string] $RunId)
  return "$script:MarkerName=$RunId"
}

<# Reports whether a command line carries the run's marker as a whole argument. #>
function Test-IsolatedRunMarker {
  param([string] $CommandLine, [Parameter(Mandatory)][string] $RunId)

  if ([string]::IsNullOrWhiteSpace($CommandLine)) { return $false }
  $marker = [regex]::Escape((Get-IsolatedRunMarker -RunId $RunId))
  return [regex]::IsMatch($CommandLine, "(^|[\s""])$marker($|[\s""])")
}

<# Returns the folders and files a run keeps. The AppHost derives the same state, log, and address paths from the run id. #>
function Get-IsolatedRunPaths {
  param([Parameter(Mandatory)][string] $RunId, [string] $UserProfile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile))

  $aspireRoot = Join-Path (Join-Path $UserProfile '.grace') 'aspire'
  $stateRoot = Join-Path (Join-Path $aspireRoot 'test-runs') $RunId
  return [pscustomobject]@{
    StateRoot      = $stateRoot
    AzuriteData    = Join-Path $stateRoot 'azurite'
    AddressFile    = Join-Path $stateRoot 'grace-server.address'
    LauncherState  = Join-Path $stateRoot 'debuglocal-isolated.json'
    CliEnvironment = Join-Path $stateRoot 'cli-environment.ps1'
    CliEnvironmentSh = Join-Path $stateRoot 'cli-environment.sh'
    LogDirectory   = Join-Path (Join-Path (Join-Path $aspireRoot 'logs') 'test-runs') $RunId
  }
}

<# Returns the names of the emulator containers the AppHost creates for a run. #>
function Get-IsolatedContainerNames {
  param([Parameter(Mandatory)][string] $RunId)
  return , @($script:ContainerPrefixes | ForEach-Object { "$_-$RunId" })
}

<# Asks the OS for a free loopback TCP port. #>
function Get-FreeLoopbackPort {
  $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
  try {
    $listener.Start()
    return ([Net.IPEndPoint] $listener.LocalEndpoint).Port
  } finally {
    $listener.Stop()
  }
}

<# Picks $Count different ports from $PortPicker, skipping every reserved port. #>
function Select-IsolatedPorts {
  param([int] $Count, [scriptblock] $PortPicker = { Get-FreeLoopbackPort })

  $chosen = [Collections.Generic.List[int]]::new()
  for ($attempt = 0; $chosen.Count -lt $Count; $attempt++) {
    if ($attempt -ge 100) { throw "Could not find $Count free loopback ports outside the reserved DebugLocal ports." }
    $port = [int] (& $PortPicker)
    if ($port -le 0 -or $script:ReservedPorts -contains $port -or $chosen.Contains($port)) { continue }
    $chosen.Add($port)
  }

  return , $chosen.ToArray()
}

<# Returns the environment the DebugLocal launch profile sets, or an empty table when it can't be read. #>
function Get-LaunchProfileEnvironment {
  param([string] $LaunchSettingsPath, [string] $ProfileName = 'DebugLocal')

  $result = [ordered]@{}
  if ([string]::IsNullOrWhiteSpace($LaunchSettingsPath) -or -not (Test-Path -LiteralPath $LaunchSettingsPath)) { return $result }

  $json = Get-Content -Raw -LiteralPath $LaunchSettingsPath | ConvertFrom-Json -Depth 20
  $launchProfile = $json.profiles.$ProfileName
  if ($null -eq $launchProfile -or $null -eq $launchProfile.environmentVariables) { return $result }

  foreach ($property in $launchProfile.environmentVariables.PSObject.Properties) {
    $result[$property.Name] = [string] $property.Value
  }

  return $result
}

<#
  Returns what an isolated launch from $RepoRoot starts: the run id, its ports, the AppHost command, and the environment
  for the AppHost process. A $null value removes a variable the developer's shell may carry. The Service Bus connection
  string isn't in the plan; the launch adds it from GRACE_TEST_SERVICEBUS_CONNECTION_STRING.
#>
function New-IsolatedDebugLocalPlan {
  param(
    [Parameter(Mandatory)][string] $RepoRoot,
    [string] $ProjectPath = 'src/Grace.Aspire.AppHost/Grace.Aspire.AppHost.csproj',
    [string] $LaunchSettingsPath = 'src/Grace.Aspire.AppHost/Properties/launchSettings.json',
    [string] $BootstrapUsers = 'test-admin',
    [switch] $NoBuild,
    [scriptblock] $PortPicker = { Get-FreeLoopbackPort },
    [string] $UserProfile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
  )

  $root = [IO.Path]::GetFullPath($RepoRoot)
  $runId = Get-IsolatedRunId -RepoRoot $root
  $project = if ([IO.Path]::IsPathRooted($ProjectPath)) { $ProjectPath } else { Join-Path $root $ProjectPath }
  $launchSettings = if ([IO.Path]::IsPathRooted($LaunchSettingsPath)) { $LaunchSettingsPath } else { Join-Path $root $LaunchSettingsPath }
  $ports = Select-IsolatedPorts -Count 3 -PortPicker $PortPicker
  $dashboardPort, $otlpPort, $resourceServicePort = $ports[0], $ports[1], $ports[2]
  $topic = "grace-test-$([guid]::NewGuid().ToString('N'))"

  $environment = Get-LaunchProfileEnvironment -LaunchSettingsPath $launchSettings
  foreach ($name in 'ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT') {
    if (-not $environment.Contains($name)) { $environment[$name] = 'Development' }
  }

  $environment['ASPIRE_RESOURCE_MODE'] = 'Local'
  $environment['ASPIRE_ALLOW_UNSECURED_TRANSPORT'] = 'true'
  $environment['GRACE_TESTING'] = '1'
  $environment['GRACE_TEST_RUN_ID'] = $runId
  $environment['GRACE_TEST_FIXED_PORTS'] = $null
  $environment['ASPNETCORE_URLS'] = "http://localhost:$dashboardPort"
  $environment['DOTNET_DASHBOARD_OTLP_ENDPOINT_URL'] = "http://localhost:$otlpPort"
  $environment['DOTNET_RESOURCE_SERVICE_ENDPOINT_URL'] = "http://localhost:$resourceServicePort"
  $environment['grace__authz__bootstrap__system_admin_users'] = $BootstrapUsers
  $environment['grace__azure_service_bus__namespace'] = $null
  $environment['grace__azure_service_bus__topic'] = $topic
  $environment['grace__azure_service_bus__subscription'] = $script:ServiceBusSubscription
  # The CLI's settings and the test namespace's Manage key are never the stack's own.
  $environment['GRACE_SERVER_URI'] = $null
  $environment['GRACE_TOKEN'] = $null
  $environment['GRACE_TEST_SERVICEBUS_CONNECTION_STRING'] = $null

  $dotnetArgs = @('run', '--project', $project, '--no-launch-profile')
  if ($NoBuild) { $dotnetArgs += '--no-build' }
  $dotnetArgs += @('--', (Get-IsolatedRunMarker -RunId $runId))

  return [pscustomobject]@{
    RunId                  = $runId
    RepoRoot               = $root
    Paths                  = Get-IsolatedRunPaths -RunId $runId -UserProfile $UserProfile
    ContainerNames         = Get-IsolatedContainerNames -RunId $runId
    DashboardUrl           = "http://localhost:$dashboardPort"
    Ports                  = [pscustomobject]@{ Dashboard = $dashboardPort; Otlp = $otlpPort; ResourceService = $resourceServicePort }
    ServiceBusTopic        = $topic
    ServiceBusSubscription = $script:ServiceBusSubscription
    DotnetArgs             = $dotnetArgs
    Environment            = $environment
  }
}

<# Reads the http address a run's Grace.Server recorded, or $null while it has recorded none. #>
function Read-IsolatedServerAddress {
  param([Parameter(Mandatory)][string] $AddressFile)

  if (-not (Test-Path -LiteralPath $AddressFile -PathType Leaf)) { return $null }
  try {
    foreach ($line in [IO.File]::ReadAllLines($AddressFile)) {
      $uri = $null
      if ([Uri]::TryCreate($line.Trim(), [UriKind]::Absolute, [ref] $uri) -and $uri.Scheme -eq 'http') {
        return $uri.GetLeftPart([UriPartial]::Authority)
      }
    }
  } catch [IO.IOException] {
    # Grace.Server replaces the file while a reader has it open; read again later.
  }

  return $null
}

<# Parses a Service Bus connection string for the hosted-test namespace, the way the hosted test harness checks it. #>
function ConvertFrom-TestServiceBusConnectionString {
  param([string] $ConnectionString)

  $setting = 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING'
  if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
    throw "Isolated DebugLocal needs ${setting}: a Manage connection string for the Azure Service Bus test namespace."
  }

  $segments = @{}
  foreach ($segment in $ConnectionString.Split(';', [StringSplitOptions]::RemoveEmptyEntries)) {
    $index = $segment.IndexOf('=')
    if ($index -gt 0) { $segments[$segment.Substring(0, $index).Trim()] = $segment.Substring($index + 1).Trim() }
  }

  $endpoint = $null
  $valid =
    $segments.ContainsKey('Endpoint') -and
    [Uri]::TryCreate($segments['Endpoint'], [UriKind]::Absolute, [ref] $endpoint) -and
    $endpoint.Host.EndsWith('.servicebus.windows.net', [StringComparison]::OrdinalIgnoreCase) -and
    -not $segments.ContainsKey('EntityPath') -and
    -not $ConnectionString.Contains('UseDevelopmentEmulator=true', [StringComparison]::OrdinalIgnoreCase) -and
    -not [string]::IsNullOrWhiteSpace($segments['SharedAccessKeyName']) -and
    -not [string]::IsNullOrWhiteSpace($segments['SharedAccessKey'])

  if (-not $valid) { throw "$setting must be a SAS connection string for an Azure Service Bus namespace." }

  return [pscustomobject]@{ Namespace = $endpoint.Host.ToLowerInvariant(); KeyName = $segments['SharedAccessKeyName']; Key = $segments['SharedAccessKey'] }
}

<# Returns a SAS authorization header value for one resource URI. #>
function New-ServiceBusSasToken {
  param(
    [Parameter(Mandatory)][string] $ResourceUri,
    [Parameter(Mandatory)][string] $KeyName,
    [Parameter(Mandatory)][string] $Key,
    [DateTimeOffset] $Now = [DateTimeOffset]::UtcNow,
    [int] $LifetimeSeconds = 3600
  )

  $encodedUri = [Uri]::EscapeDataString($ResourceUri.ToLowerInvariant())
  $expiry = $Now.ToUnixTimeSeconds() + $LifetimeSeconds
  $hmac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($Key))
  try {
    $signature = [Convert]::ToBase64String($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$encodedUri`n$expiry")))
  } finally {
    $hmac.Dispose()
  }

  return "SharedAccessSignature sr=$encodedUri&sig=$([Uri]::EscapeDataString($signature))&se=$expiry&skn=$KeyName"
}

<#
  Returns the requests that create a run's topic and its Grace.Server subscription, in order. They match the hosted
  test harness: Azure deletes the topic after an hour without use if the stop path never runs.
#>
function New-ServiceBusTopicCreateRequests {
  param([Parameter(Mandatory)][string] $Namespace, [Parameter(Mandatory)][string] $Topic, [string] $Subscription = $script:ServiceBusSubscription)

  $connect = 'http://schemas.microsoft.com/netservices/2010/10/servicebus/connect'
  $topicBody =
    "<entry xmlns=""http://www.w3.org/2005/Atom""><content type=""application/xml"">" +
    "<TopicDescription xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"" xmlns=""$connect"">" +
    "<DefaultMessageTimeToLive>$script:ServiceBusLifetime</DefaultMessageTimeToLive>" +
    "<AutoDeleteOnIdle>$script:ServiceBusLifetime</AutoDeleteOnIdle>" +
    "</TopicDescription></content></entry>"
  $subscriptionBody =
    "<entry xmlns=""http://www.w3.org/2005/Atom""><content type=""application/xml"">" +
    "<SubscriptionDescription xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"" xmlns=""$connect"">" +
    "<LockDuration>PT1M</LockDuration>" +
    "<DefaultMessageTimeToLive>$script:ServiceBusLifetime</DefaultMessageTimeToLive>" +
    "</SubscriptionDescription></content></entry>"

  return , @(
    [pscustomobject]@{ Method = 'PUT'; Uri = "https://$Namespace/$Topic`?api-version=$script:ServiceBusApiVersion"; Resource = "https://$Namespace/$Topic"; Body = $topicBody }
    [pscustomobject]@{ Method = 'PUT'; Uri = "https://$Namespace/$Topic/subscriptions/$Subscription`?api-version=$script:ServiceBusApiVersion"; Resource = "https://$Namespace/$Topic"; Body = $subscriptionBody }
  )
}

<# Returns the request that deletes a run's topic and its subscriptions. #>
function New-ServiceBusTopicDeleteRequest {
  param([Parameter(Mandatory)][string] $Namespace, [Parameter(Mandatory)][string] $Topic)
  return [pscustomobject]@{ Method = 'DELETE'; Uri = "https://$Namespace/$Topic`?api-version=$script:ServiceBusApiVersion"; Resource = "https://$Namespace/$Topic"; Body = $null }
}

<#
  Sends one Service Bus management request. $Send replaces the HTTP call in tests. A failure names the method, the
  topic URI, and the status, never the key or the authorization header. A delete of a topic that's already gone counts
  as done.
#>
function Invoke-ServiceBusManagementRequest {
  param(
    [Parameter(Mandatory)] $Request,
    [Parameter(Mandatory)] $Credential,
    [scriptblock] $Send = {
      param($Method, $Uri, $Headers, $Body)
      $parameters = @{ Method = $Method; Uri = $Uri; Headers = $Headers; TimeoutSec = 60; SkipHttpErrorCheck = $true }
      if ($null -ne $Body) { $parameters.Body = $Body; $parameters.ContentType = 'application/atom+xml;type=entry;charset=utf-8' }
      [int] (Invoke-WebRequest @parameters).StatusCode
    }
  )

  $headers = @{ Authorization = New-ServiceBusSasToken -ResourceUri $Request.Resource -KeyName $Credential.KeyName -Key $Credential.Key }
  $status = $null
  try {
    $status = [int] (& $Send $Request.Method $Request.Uri $headers $Request.Body)
  } catch {
    throw "Service Bus $($Request.Method) $($Request.Uri) failed: $($_.Exception.GetType().Name)."
  }

  if ($status -ge 200 -and $status -lt 300) { return $status }
  if ($Request.Method -eq 'DELETE' -and $status -eq 404) { return $status }
  throw "Service Bus $($Request.Method) $($Request.Uri) returned HTTP $status."
}

<# Reads a run's launcher state, or $null when the run has none. #>
function Read-IsolatedLauncherState {
  param([Parameter(Mandatory)][string] $Path)
  if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
  return Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -Depth 10
}

<# Writes a run's launcher state. It holds no credential. #>
function Write-IsolatedLauncherState {
  param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)] $State)
  New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
  $temporary = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
  $State | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $temporary -Encoding utf8NoBOM
  Move-Item -LiteralPath $temporary -Destination $Path -Force
}

<# Describes one process for the launcher state: its id and creation time, which together name it even after its id is reused. #>
function ConvertTo-ProcessRecord {
  param([Parameter(Mandatory)] $Process)
  return [pscustomobject]@{
    ProcessId    = [int] $Process.ProcessId
    CreatedTicks = ([datetime] $Process.CreationDate).ToUniversalTime().Ticks
    Name         = [string] $Process.Name
  }
}

<# Lists running processes as ProcessId, ParentProcessId, CreationDate, Name, and CommandLine. #>
function Get-ProcessTable {
  if (-not $IsWindows) { throw 'Isolated DebugLocal reads the process table through Win32_Process, which only Windows has.' }
  return @(Get-CimInstance Win32_Process | ForEach-Object {
      [pscustomobject]@{
        ProcessId       = [int] $_.ProcessId
        ParentProcessId = [int] $_.ParentProcessId
        CreationDate    = $_.CreationDate
        Name            = [string] $_.Name
        CommandLine     = [string] $_.CommandLine
      }
    })
}

<# Reports whether a command line is `dotnet run`, the launcher that builds and starts the AppHost. #>
function Test-DotnetRunCommandLine {
  param([string] $CommandLine)
  return -not [string]::IsNullOrWhiteSpace($CommandLine) -and [regex]::IsMatch($CommandLine, '(?i)(^|[\\/\s"])dotnet(\.exe)?"?\s+run\s')
}

<#
  Returns the processes a run owns, from a process table: each process the launcher recorded that still has the same id
  and creation time, each process whose command line carries the run's marker, and every descendant of those that
  started no earlier than its parent. Descendants of `dotnet run` itself don't count: they are build servers that
  other builds on the machine share. A process id the OS has reused, another worktree's stack, the default DebugLocal
  stack, and whatever listens on a reserved port are never in it.
#>
function Select-IsolatedOwnedProcesses {
  param([Parameter(Mandatory)][string] $RunId, $State, [Parameter(Mandatory)] $ProcessTable)

  $byId = [Collections.Generic.Dictionary[int, object]]::new()
  foreach ($process in $ProcessTable) { $byId[[int] $process.ProcessId] = $process }
  $ticksOf = { param($process) ([datetime] $process.CreationDate).ToUniversalTime().Ticks }

  $owned = [Collections.Generic.Dictionary[int, object]]::new()
  $order = [Collections.Generic.List[int]]::new()
  $add = { param($process) if (-not $owned.ContainsKey([int] $process.ProcessId)) { $owned[[int] $process.ProcessId] = $process; $order.Add([int] $process.ProcessId) } }

  if ($null -ne $State -and $State.RunId -eq $RunId) {
    foreach ($record in @($State.Processes)) {
      if ($null -eq $record) { continue }
      $process = $null
      if ($byId.TryGetValue([int] $record.ProcessId, [ref] $process) -and (& $ticksOf $process) -eq [long] $record.CreatedTicks) { & $add $process }
    }
  }

  foreach ($process in $ProcessTable) {
    if (Test-IsolatedRunMarker -CommandLine $process.CommandLine -RunId $RunId) { & $add $process }
  }

  do {
    $added = $false
    foreach ($process in $ProcessTable) {
      if ($owned.ContainsKey([int] $process.ProcessId)) { continue }
      $parent = $null
      if (-not $owned.TryGetValue([int] $process.ParentProcessId, [ref] $parent)) { continue }
      if (Test-DotnetRunCommandLine -CommandLine $parent.CommandLine) { continue }
      if ((& $ticksOf $process) -ge (& $ticksOf $parent)) {
        & $add $process
        $added = $true
      }
    }
  } while ($added)

  return @($order | ForEach-Object { $owned[$_] })
}

<# Returns the run's own containers among the names Docker lists: exact names only. #>
function Select-IsolatedOwnedContainers {
  param([Parameter(Mandatory)][string] $RunId, [string[]] $ContainerNames)
  $own = Get-IsolatedContainerNames -RunId $RunId
  return @($ContainerNames | Where-Object { $own -ccontains $_.Trim() } | ForEach-Object { $_.Trim() })
}

<#
  Stops one run's stack and keeps its data. It stops the marked AppHost processes first so Aspire's orchestrator can
  remove the run's containers, waits for the run's other processes to exit, stops any that remain, removes any of the
  run's own containers that are left, and deletes the run's Service Bus topic. Every effect goes through a parameter so
  tests can replace it. Returns a list of what it did.
#>
function Stop-IsolatedDebugLocal {
  param(
    [Parameter(Mandatory)][string] $RunId,
    $State,
    [scriptblock] $GetProcessTable = { Get-ProcessTable },
    [scriptblock] $StopProcess = { param($ProcessId) Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue },
    [scriptblock] $ListContainers = {
      $names = & docker ps -a --format '{{.Names}}' 2>$null
      if ($LASTEXITCODE -ne 0) { throw "docker ps exited with code $LASTEXITCODE." }
      , @($names)
    },
    [scriptblock] $RemoveContainer = { param($Name) & docker rm -f $Name 2>$null | Out-Null; $LASTEXITCODE -eq 0 },
    [scriptblock] $DeleteTopic = $null,
    [scriptblock] $Wait = { param($Seconds) Start-Sleep -Seconds $Seconds },
    [int] $ExitWaitSeconds = 30
  )

  $actions = [Collections.Generic.List[string]]::new()
  $owned = @(Select-IsolatedOwnedProcesses -RunId $RunId -State $State -ProcessTable (& $GetProcessTable))
  $marked = @($owned | Where-Object { Test-IsolatedRunMarker -CommandLine $_.CommandLine -RunId $RunId })
  foreach ($process in $marked) {
    & $StopProcess ([int] $process.ProcessId)
    $actions.Add("stopped process $($process.ProcessId) ($($process.Name))")
  }

  $remaining = @()
  for ($waited = 0; $waited -le $ExitWaitSeconds; $waited++) {
    $table = & $GetProcessTable
    $liveIds = @{}
    foreach ($process in $table) { $liveIds[[int] $process.ProcessId] = $process }
    $remaining = @($owned | Where-Object {
        $live = $liveIds[[int] $_.ProcessId]
        $null -ne $live -and ([datetime] $live.CreationDate).ToUniversalTime().Ticks -eq ([datetime] $_.CreationDate).ToUniversalTime().Ticks
      })
    if ($remaining.Count -eq 0 -or $waited -eq $ExitWaitSeconds) { break }
    & $Wait 1
  }

  foreach ($process in $remaining) {
    & $StopProcess ([int] $process.ProcessId)
    $actions.Add("stopped process $($process.ProcessId) ($($process.Name)) that outlived its AppHost")
  }

  try {
    foreach ($name in (Select-IsolatedOwnedContainers -RunId $RunId -ContainerNames (& $ListContainers))) {
      if (& $RemoveContainer $name) { $actions.Add("removed container $name") } else { $actions.Add("could not remove container $name") }
    }
  } catch {
    $actions.Add("could not list containers: $($_.Exception.Message)")
  }

  if ($null -ne $State -and $State.RunId -eq $RunId -and -not [string]::IsNullOrWhiteSpace([string] $State.ServiceBusTopic)) {
    if ($null -eq $DeleteTopic) {
      $actions.Add("left Service Bus topic $($State.ServiceBusTopic) for Azure to delete after an hour idle: no test namespace connection string")
    } else {
      try {
        & $DeleteTopic ([string] $State.ServiceBusTopic)
        $actions.Add("deleted Service Bus topic $($State.ServiceBusTopic)")
      } catch {
        $actions.Add("could not delete Service Bus topic $($State.ServiceBusTopic): $($_.Exception.Message)")
      }
    }
  }

  return , $actions.ToArray()
}

<# Writes the CLI environment for a run's stack, for PowerShell and for bash / zsh, under the run's own folder. #>
function Write-IsolatedCliEnvironment {
  param([Parameter(Mandatory)] $Paths, [Parameter(Mandatory)][string] $GraceServerUri, [string] $Token)

  New-Item -ItemType Directory -Path $Paths.StateRoot -Force | Out-Null
  $powerShell = @("`$env:GRACE_SERVER_URI = '$GraceServerUri'")
  $shell = @("export GRACE_SERVER_URI='$GraceServerUri'")
  if (-not [string]::IsNullOrWhiteSpace($Token)) {
    $powerShell += "`$env:GRACE_TOKEN = '$Token'"
    $shell += "export GRACE_TOKEN='$Token'"
  }

  Set-Content -LiteralPath $Paths.CliEnvironment -Value $powerShell -Encoding utf8NoBOM
  Set-Content -LiteralPath $Paths.CliEnvironmentSh -Value $shell -Encoding utf8NoBOM
}

Export-ModuleMember -Function *
