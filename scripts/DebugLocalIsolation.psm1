#Requires -Version 7.4
<#
  Helpers for `start-debuglocal.ps1 -Isolated`: one DebugLocal stack per worktree, beside other worktrees' stacks and
  the default DebugLocal stack on the same machine.

  A worktree's stack is named by its run id, which comes from the worktree's full path. The AppHost treats it like a
  hosted test run's id: it suffixes the emulator containers and the Orleans cluster and service ids with it, leases
  Orleans ports for it, keeps the run's Azurite data and Grace.Server address under its own folder, and lets Aspire pick
  every emulator host port. The hosted harness's orphan cleanup never takes a `wt-` run's containers or folders.

  Stop and cleanup find what a stack owns by its run id: the processes it recorded at launch (process id plus creation
  time, so a reused process id doesn't count), their descendants, and the containers whose names the AppHost derives
  from the run id. Nothing is found by port, and the run's marker on a command line grants nothing.

  The PAT a launch creates stays in memory: no file, state, or log the launcher writes holds it.
#>

Set-StrictMode -Version Latest

$script:ContainerPrefixes = @('cosmosdb-emulator', 'azurite', 'redis')
$script:ServiceBusSubscription = 'grace-server'
$script:MarkerName = '--grace-isolated-run-id'
$script:ServiceBusProject = Join-Path $PSScriptRoot 'DebugLocalServiceBus/DebugLocalServiceBus.fsproj'
$script:ServiceBusHelper = Join-Path $PSScriptRoot 'DebugLocalServiceBus/bin/DebugLocalServiceBus.exe'
$script:ServiceBusHelperBuilt = $false

# Settings an isolated AppHost never takes from the developer's shell or the launch profile: the dashboard's and a
# telemetry collector's addresses, and the test namespace's connection string under its launcher name.
$script:ClearedSettings = @(
  'ASPNETCORE_URLS', 'DOTNET_DASHBOARD_OTLP_ENDPOINT_URL', 'DOTNET_DASHBOARD_OTLP_HTTP_ENDPOINT_URL', 'DOTNET_RESOURCE_SERVICE_ENDPOINT_URL',
  'ASPIRE_DASHBOARD_URL', 'ASPIRE_ALLOW_UNSECURED_TRANSPORT', 'OTLP_ENDPOINT_URL', 'OTEL_EXPORTER_OTLP_ENDPOINT', 'GRACE_TEST_SERVICEBUS_CONNECTION_STRING'
)

# The names a Service Bus connection string can have in the launcher's environment: the test namespace's, and the one
# Grace.Server reads. The launcher holds the string in memory and removes both names from its own environment, so a
# child process gets the string only when the launcher hands it over.
$script:ServiceBusConnectionSettings = @('GRACE_TEST_SERVICEBUS_CONNECTION_STRING', 'grace__azure_service_bus__connectionstring')

# Settings that keep a build step's MSBuild and compiler work from leaving a shared build server behind.
$script:NoBuildServerSettings = [ordered]@{ MSBUILDDISABLENODEREUSE = '1'; DOTNET_CLI_USE_MSBUILD_SERVER = '0'; UseSharedCompilation = 'false' }

# Two creation times name the same process when they differ by less than this. Win32_Process reports microseconds.
$script:CreationTolerance = [TimeSpan]::FromMilliseconds(10).Ticks

# Match AspireTestHost.newRunId so scheduled cleanup can identify this machine and owning process.
function New-ValidationRunId {
  $scope = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("windows/$([Environment]::MachineName)"))).Substring(0,8).ToLowerInvariant()
  $started = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds().ToString('x8')
  return "$PID-$scope-$started-$([guid]::NewGuid().ToString('N').Substring(0,12))"
}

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
    StateRoot        = $stateRoot
    AzuriteData      = Join-Path $stateRoot 'azurite'
    AddressFile      = Join-Path $stateRoot 'grace-server.address'
    LauncherState    = Join-Path $stateRoot 'debuglocal-isolated.json'
    LauncherLock     = Join-Path $stateRoot 'launcher.lock'
    CliEnvironment   = Join-Path $stateRoot 'cli-environment.ps1'
    CliEnvironmentSh = Join-Path $stateRoot 'cli-environment.sh'
    LogDirectory     = Join-Path (Join-Path (Join-Path $aspireRoot 'logs') 'test-runs') $RunId
  }
}

<# Returns the names of the emulator containers the AppHost creates for a run. #>
function Get-IsolatedContainerNames {
  param([Parameter(Mandatory)][string] $RunId)
  return , @($script:ContainerPrefixes | ForEach-Object { "$_-$RunId" })
}

# ----- One start or stop at a time per worktree -----

<#
  Takes the worktree's launcher lock: its lock file opened with no sharing. A second start or stop of the same
  worktree's stack fails at once instead of racing this one. The OS releases the lock when this process exits.
#>
function Enter-IsolatedRunLock {
  param([Parameter(Mandatory)] $Paths)

  New-Item -ItemType Directory -Path $Paths.StateRoot -Force | Out-Null
  try {
    return [IO.File]::Open($Paths.LauncherLock, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
  } catch [IO.IOException] {
    throw "Another start or stop of this worktree's isolated stack is running (it holds $($Paths.LauncherLock)). Wait for it to finish."
  }
}

function Exit-IsolatedRunLock {
  param($Lock)
  if ($null -ne $Lock) { $Lock.Dispose() }
}

# ----- Command lines -----

<# Quotes one argument the way CommandLineToArgvW reads it back. #>
function ConvertTo-CommandLineArgument {
  param([AllowEmptyString()][string] $Value)

  if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }

  $builder = [Text.StringBuilder]::new('"')
  $backslashes = 0
  foreach ($character in $Value.ToCharArray()) {
    if ($character -eq '\') {
      $backslashes++
      continue
    }

    if ($character -eq '"') {
      [void] $builder.Append('\', $backslashes * 2 + 1)
    } elseif ($backslashes -gt 0) {
      [void] $builder.Append('\', $backslashes)
    }

    $backslashes = 0
    [void] $builder.Append($character)
  }

  [void] $builder.Append('\', $backslashes * 2)
  [void] $builder.Append('"')
  return $builder.ToString()
}

<# Joins arguments into one command line for Start-Process, quoting each so paths with spaces arrive whole. #>
function Join-CommandLine {
  param([string[]] $Arguments)
  return (@($Arguments | ForEach-Object { ConvertTo-CommandLineArgument -Value $_ }) -join ' ')
}

# ----- The launch plan -----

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
  Returns what an isolated launch from $RepoRoot starts: the run id, the AppHost command, and the environment for the
  AppHost process. A $null value removes a variable the developer's shell or the launch profile may carry. The stack
  runs without the Aspire dashboard, so it needs no dashboard, OTLP, or resource service port. The Service Bus
  connection string isn't in the plan: the launcher adds it to the AppHost process's environment at launch, and the
  AppHost takes it out of its own environment and gives it to Grace.Server alone.
#>
function New-IsolatedDebugLocalPlan {
  param(
    [string] $ValidationRunId,
    [Parameter(Mandatory)][string] $RepoRoot,
    [string] $ProjectPath = 'src/Grace.Aspire.AppHost/Grace.Aspire.AppHost.csproj',
    [string] $LaunchSettingsPath = 'src/Grace.Aspire.AppHost/Properties/launchSettings.json',
    [string] $BootstrapUsers = 'test-admin',
    [switch] $NoBuild,
    [string] $UserProfile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
  )

  $root = [IO.Path]::GetFullPath($RepoRoot)
  $runId = if ($ValidationRunId) {
    if ($ValidationRunId -cnotmatch '^[1-9]\d{0,9}-[a-f0-9]{8}-[a-f0-9]{8}-[a-f0-9]{12}$') { throw 'Invalid validation run id.' }
    $ValidationRunId
  } else { Get-IsolatedRunId -RepoRoot $root }
  $project = if ([IO.Path]::IsPathRooted($ProjectPath)) { $ProjectPath } else { Join-Path $root $ProjectPath }
  $launchSettings = if ([IO.Path]::IsPathRooted($LaunchSettingsPath)) { $LaunchSettingsPath } else { Join-Path $root $LaunchSettingsPath }
  $topic = "grace-test-$([guid]::NewGuid().ToString('N'))"

  $environment = Get-LaunchProfileEnvironment -LaunchSettingsPath $launchSettings
  foreach ($name in 'ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT') {
    if (-not $environment.Contains($name)) { $environment[$name] = 'Development' }
  }

  $environment['ASPIRE_RESOURCE_MODE'] = 'Local'
  $environment['GRACE_TESTING'] = '1'
  $environment['GRACE_TEST_RUN_ID'] = $runId
  $environment['GRACE_TEST_FIXED_PORTS'] = $null
  # No dashboard, and no telemetry sink another stack shares.
  foreach ($name in $script:ClearedSettings) { $environment[$name] = $null }
  $environment['grace__authz__bootstrap__system_admin_users'] = $BootstrapUsers
  $environment['grace__azure_service_bus__namespace'] = $null
  $environment['grace__azure_service_bus__topic'] = $topic
  $environment['grace__azure_service_bus__subscription'] = $script:ServiceBusSubscription
  # The CLI's settings are never the stack's own.
  $environment['GRACE_SERVER_URI'] = $null
  $environment['GRACE_TOKEN'] = $null

  # The AppHost is built first, as a build step, then started from its built executable, never through `dotnet run`,
  # so no MSBuild evaluation ever runs beside the Service Bus connection string.
  $buildArgs = $null
  if (-not $NoBuild) { $buildArgs = @('build', $project, '--disable-build-servers', '-nologo') }
  $appHostArgs = @(Get-IsolatedRunMarker -RunId $runId)

  return [pscustomobject]@{
    RunId                  = $runId
    RepoRoot               = $root
    Project                = $project
    Paths                  = Get-IsolatedRunPaths -RunId $runId -UserProfile $UserProfile
    ContainerNames         = Get-IsolatedContainerNames -RunId $runId
    ServiceBusTopic        = $topic
    ServiceBusSubscription = $script:ServiceBusSubscription
    BuildArgs              = $buildArgs
    BuildCommandLine       = if ($null -eq $buildArgs) { $null } else { Join-CommandLine -Arguments $buildArgs }
    AppHostArgs            = $appHostArgs
    AppHostCommandLine     = Join-CommandLine -Arguments $appHostArgs
    Environment            = $environment
  }
}

<#
  Runs one build step: a build, a restore, or an MSBuild query. The step's environment holds neither Service Bus
  connection string name, its standard input is closed before it can read anything, and it starts no build server that
  outlives it. Returns its exit code, output, and error output. $FilePath is usually `dotnet`.
#>
function Invoke-IsolatedBuildStep {
  param([Parameter(Mandatory)][string] $FilePath, [string[]] $Arguments = @(), [Parameter(Mandatory)][string] $WorkingDirectory)

  $start = [Diagnostics.ProcessStartInfo]::new($FilePath)
  foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
  $start.WorkingDirectory = $WorkingDirectory
  $start.UseShellExecute = $false
  $start.RedirectStandardInput = $true
  $start.RedirectStandardOutput = $true
  $start.RedirectStandardError = $true
  foreach ($name in $script:ServiceBusConnectionSettings) { [void] $start.Environment.Remove($name) }
  foreach ($setting in $script:NoBuildServerSettings.GetEnumerator()) { $start.Environment[$setting.Key] = $setting.Value }

  $process = [Diagnostics.Process]::Start($start)
  try {
    $process.StandardInput.Close()
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output.GetAwaiter().GetResult(); Error = $errors.GetAwaiter().GetResult() }
  } finally {
    $process.Dispose()
  }
}

<#
  Builds a plan's AppHost as a build step and writes the build's output to $LogPath and its error output to
  $LogPath.err. Throws when the build fails. $FilePath replaces `dotnet` in tests.
#>
function Invoke-IsolatedAppHostBuild {
  param([Parameter(Mandatory)] $Plan, [Parameter(Mandatory)][string] $LogPath, [string] $FilePath = 'dotnet')

  $build = Invoke-IsolatedBuildStep -FilePath $FilePath -Arguments $Plan.BuildArgs -WorkingDirectory $Plan.RepoRoot
  Set-Content -LiteralPath $LogPath -Value $build.Output -NoNewline
  Set-Content -LiteralPath "$LogPath.err" -Value $build.Error -NoNewline
  if ($build.ExitCode -ne 0) { throw "Building this worktree's AppHost failed with exit code $($build.ExitCode). See $LogPath and $LogPath.err." }
}

<#
  Returns the built AppHost executable a launch starts, and stops the launch before it creates anything when there is
  none. MSBuild, run as a build step, says where the AppHost builds to; the executable sits beside that assembly.
  $FilePath replaces `dotnet` in tests.
#>
function Resolve-IsolatedAppHostExecutable {
  param([Parameter(Mandatory)] $Plan, [string] $FilePath = 'dotnet')

  $query = Invoke-IsolatedBuildStep -FilePath $FilePath -Arguments @('msbuild', $Plan.Project, '-getProperty:TargetPath', '-nologo') -WorkingDirectory $Plan.RepoRoot
  $targetPath = if ($query.ExitCode -eq 0) { "$($query.Output)".Trim() } else { '' }
  if ([string]::IsNullOrWhiteSpace($targetPath)) {
    throw "MSBuild couldn't say where $($Plan.Project) builds to, so there is no AppHost to start. Run without -NoBuild to build it."
  }

  $executable = [IO.Path]::ChangeExtension($targetPath, '.exe')
  if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "This worktree's AppHost isn't built: $executable doesn't exist. Run without -NoBuild to build it."
  }
  return $executable
}

<# Returns the full path of the `dotnet` a build step runs: the first one on PATH. #>
function Get-IsolatedDotnetPath {
  $dotnet = Get-Command -Name 'dotnet' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($null -eq $dotnet) { throw "Isolated DebugLocal needs dotnet on PATH." }
  return [IO.Path]::GetFullPath($dotnet.Source)
}

<# Returns the architecture a Windows executable is built for, as .NET names it in upper case: X86, X64, ARM, or ARM64. #>
function Get-IsolatedExecutableArchitecture {
  param([Parameter(Mandatory)][string] $Path)

  $stream = [IO.File]::OpenRead($Path)
  try {
    $reader = [IO.BinaryReader]::new($stream)
    if ($stream.Length -lt 0x40 -or $reader.ReadUInt16() -ne 0x5A4D) { throw "$Path isn't a Windows executable." }
    $stream.Position = 0x3C
    $header = $reader.ReadInt32()
    if ($header -lt 0 -or $header + 6 -gt $stream.Length) { throw "$Path isn't a Windows executable." }
    $stream.Position = $header
    if ($reader.ReadUInt32() -ne 0x00004550) { throw "$Path isn't a Windows executable." }
    $machine = $reader.ReadUInt16()
  } finally {
    $stream.Dispose()
  }

  switch ($machine) {
    0x014C { return 'X86' }
    0x8664 { return 'X64' }
    0x01C4 { return 'ARM' }
    0xAA64 { return 'ARM64' }
    default { throw "$Path is built for machine type 0x$($machine.ToString('X4')), which isn't one .NET runs on." }
  }
}

<#
  Returns the runtime root setting an executable built here needs to find the .NET runtime of the `dotnet` that built
  it, by the rule `dotnet run` uses for an app with no runtime identifier and a target framework of .NET 6 or later:
  DOTNET_ROOT_<architecture of that dotnet> names that dotnet's folder. An empty table when that one name already has a
  value that isn't empty, in $Environment or, where $Environment has no entry, in the launcher's own environment: that
  setting wins. Plain DOTNET_ROOT doesn't stop it, as it doesn't stop `dotnet run`. $DotnetPath is the dotnet that
  built the executable.
#>
function Get-IsolatedDotnetRootSettings {
  param([Parameter(Mandatory)][string] $DotnetPath, [Collections.IDictionary] $Environment = @{})

  $name = "DOTNET_ROOT_$(Get-IsolatedExecutableArchitecture -Path $DotnetPath)"
  $value = if ($Environment.Contains($name)) { $Environment[$name] } else { [Environment]::GetEnvironmentVariable($name) }
  if (-not [string]::IsNullOrEmpty($value)) { return @{} }
  return @{ $name = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($DotnetPath)) }
}

# ----- The launch's job -----

<#
  A launch puts its AppHost in a new Windows job object before the AppHost runs any code: it starts the AppHost
  suspended, assigns it to the job, then resumes it. Every process the AppHost or its descendants start joins the job
  when it's created, and stays in it after its parent exits, so a Grace.Server whose DCP parent has exited is still a
  member. The job allows no breakaway, sets no other limit, and has no name, so no other process can open it: only the
  launcher's own handle reads it, and only while that launch runs. Closing the handle ends nothing. Membership decides
  only readiness: nothing is recorded, owned, or stopped because the job holds it, and a later invocation reads no job.
  Readiness asks it about one process at a time, through a query-only handle to that process the launcher holds for
  the whole check, never about a process id alone. These are the only Win32 calls.
#>
$script:RunJobSource = @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Grace.DebugLocal
{
    public static class RunJob
    {
        const uint ProcessQueryLimitedInformation = 0x1000;
        const uint Synchronize = 0x00100000;
        const uint WaitObject0 = 0;
        const uint WaitTimeout = 0x102;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObjectW(IntPtr jobAttributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AssignProcessToJobObject(SafeWaitHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool IsProcessInJob(SafeProcessHandle process, SafeWaitHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        // A new job with no name and no limits.
        public static SafeWaitHandle Create()
        {
            IntPtr handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new SafeWaitHandle(handle, true);
        }

        public static void Assign(SafeWaitHandle job, SafeProcessHandle process)
        {
            if (!AssignProcessToJobObject(job, process)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        // A handle that can only query and wait on one process, or null when it can't be opened. It can't end anything.
        public static SafeProcessHandle OpenQuery(int processId)
        {
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, processId);
            return handle == IntPtr.Zero ? null : new SafeProcessHandle(handle, true);
        }

        // The process's creation time in UTC ticks, read from the handle, or null when it can't be read.
        public static long? CreationTicks(SafeProcessHandle process)
        {
            long creation, exit, kernel, user;
            if (!GetProcessTimes(process, out creation, out exit, out kernel, out user)) return null;
            return DateTime.FromFileTimeUtc(creation).Ticks;
        }

        // Whether the job, or a job nested in it, holds the process, or null when that can't be read.
        public static bool? InJob(SafeProcessHandle process, SafeWaitHandle job)
        {
            bool result;
            if (!IsProcessInJob(process, job, out result)) return null;
            return result;
        }

        // Whether the process is still running, or null when that can't be read.
        public static bool? Running(SafeProcessHandle process)
        {
            uint wait = WaitForSingleObject(process, 0);
            if (wait == WaitTimeout) return true;
            if (wait == WaitObject0) return false;
            return null;
        }
    }
}
'@

function Initialize-IsolatedRunJobApi {
  if ($null -eq ('Grace.DebugLocal.RunJob' -as [type])) { Add-Type -TypeDefinition $script:RunJobSource }
}

<# Creates a launch's job: no name, no limits. The caller holds the only handle and disposes it when the launch ends. #>
function New-IsolatedRunJob {
  Initialize-IsolatedRunJobApi
  return [Grace.DebugLocal.RunJob]::Create()
}

<#
  Pins the one process listening on the address and reads what readiness needs from that one held handle, in this
  order: it opens the process once; reads its creation time and whether the launch's job holds it from that handle;
  reads the listeners again through $ReadListeners while the handle is open; and asks the same handle whether the
  process still runs. A process that runs both before and after the second listener read held its id throughout, and no
  other process can hold a running process's id, so a listener with that id in the second read is this process.
  Returns ProcessId, CreatedTicks, InJob, ListenersAfter, and RunningAfter, any of which may be $null for unread; or
  $null when the process can't be opened or a step throws. It ends nothing and keeps nothing. The other script blocks
  replace the Win32 calls in tests.
#>
function Get-IsolatedPinnedListener {
  param(
    [Parameter(Mandatory)] $Job,
    [Parameter(Mandatory)][int] $ProcessId,
    [Parameter(Mandatory)][scriptblock] $ReadListeners,
    [scriptblock] $Open = { param($Id) Initialize-IsolatedRunJobApi; [Grace.DebugLocal.RunJob]::OpenQuery($Id) },
    [scriptblock] $ReadCreation = { param($Handle) [Grace.DebugLocal.RunJob]::CreationTicks($Handle) },
    [scriptblock] $TestInJob = { param($Handle, $RunJob) [Grace.DebugLocal.RunJob]::InJob($Handle, $RunJob) },
    [scriptblock] $TestRunning = { param($Handle) [Grace.DebugLocal.RunJob]::Running($Handle) },
    [scriptblock] $Close = { param($Handle) $Handle.Dispose() }
  )

  $handle = $null
  try {
    $handle = & $Open $ProcessId
    if ($null -eq $handle) { return $null }
    $created = & $ReadCreation $handle
    $inJob = & $TestInJob $handle $Job
    $listenersAfter = & $ReadListeners
    $runningAfter = & $TestRunning $handle
    return [pscustomobject]@{
      ProcessId      = $ProcessId
      CreatedTicks   = $created
      InJob          = $inJob
      ListenersAfter = if ($null -eq $listenersAfter) { $null } else { [int[]] @($listenersAfter) }
      RunningAfter   = $runningAfter
    }
  } catch {
    return $null
  } finally {
    if ($null -ne $handle) { & $Close $handle }
  }
}

<#
  Finishes a suspended AppHost start: assigns the AppHost to $Job, takes a Process that holds its own handle to it, and
  only then resumes it. If a step fails, it asks $Suspended, the handle this start created, to end the AppHost, waits a
  bounded time on that same handle for it to exit, and throws with both outcomes: why the start failed, and "it ended",
  "termination was requested but its exit wasn't confirmed", or "it may remain suspended" with the error, each with its
  process id. It acts on nothing but $Suspended. $Assign, $Watch, and $WaitForExit replace the Win32 and Process calls
  in tests; $WaitForExit returns $true only when the handle shows the process exited.
#>
function Resume-IsolatedSuspendedAppHost {
  param(
    [Parameter(Mandatory)] $Suspended,
    [Parameter(Mandatory)] $Job,
    [scriptblock] $Assign = { param($RunJob, $Handle) [Grace.DebugLocal.RunJob]::Assign($RunJob, $Handle) },
    # The Process holds its own handle from before the resume, so its id names this AppHost while the launcher watches it.
    [scriptblock] $Watch = { param($Handle) $process = [Diagnostics.Process]::GetProcessById($Handle.ProcessId); $null = $process.SafeHandle; $process },
    [scriptblock] $WaitForExit = { param($Handle) $status = $null; $Handle.TryWaitForExit([TimeSpan]::FromSeconds(5), [ref] $status) }
  )

  $step = "couldn't join this launch's job"
  try {
    & $Assign $Job $Suspended
    $step = "couldn't be watched and resumed"
    $process = & $Watch $Suspended
    $Suspended.Resume()
    return $process
  } catch {
    $failure = $_.Exception.Message
  }

  $id = $Suspended.ProcessId
  $cleanup = $null
  try {
    $Suspended.Kill()
  } catch {
    $cleanup = "it may remain suspended (PID $id): $($_.Exception.Message)"
  }
  if ($null -eq $cleanup) {
    $exited = $false
    try { $exited = (& $WaitForExit $Suspended) -eq $true } catch { $exited = $false }
    $cleanup = if ($exited) { "it ended (PID $id)" } else { "termination was requested (PID $id), but its exit wasn't confirmed" }
  }
  throw "The AppHost $step, so this launch didn't start it: $failure. Cleanup: $cleanup."
}

<#
  Starts the built AppHost executable itself. The test namespace's connection string goes only into this process's
  environment, under the name Grace.Server reads; the AppHost takes it out of its own environment and gives it to
  Grace.Server alone. $Environment is the plan's; a $null entry removes that name. The AppHost finds the runtime of the
  dotnet that built it, as it would under `dotnet run`. Its standard input is the read end of a pipe whose write end
  this closes before the AppHost starts and never hands on, so the AppHost, and every process it starts that inherits
  its standard input, reads end of input for as long as it runs, and nothing can write to it. Its output and errors go
  to $StdoutLog and $StderrLog. It inherits no other handle of the launcher and has its own console, without a window,
  so it runs on after the launcher exits. With $Job, it starts suspended, joins that job, and only then runs; if it
  can't, Resume-IsolatedSuspendedAppHost asks to end it and the start throws, saying whether it ended. $DotnetPath
  replaces the dotnet on PATH in tests.
#>
function Start-IsolatedAppHost {
  param(
    [Parameter(Mandatory)][string] $FilePath,
    [string[]] $Arguments = @(),
    [Parameter(Mandatory)][string] $WorkingDirectory,
    [Parameter(Mandatory)][Collections.IDictionary] $Environment,
    [string] $ConnectionString,
    [Parameter(Mandatory)][string] $StdoutLog,
    [Parameter(Mandatory)][string] $StderrLog,
    [string] $DotnetPath = (Get-IsolatedDotnetPath),
    [Runtime.InteropServices.SafeHandle] $Job = $null
  )

  $start = [Diagnostics.ProcessStartInfo]::new($FilePath)
  foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
  $start.WorkingDirectory = $WorkingDirectory
  $start.UseShellExecute = $false
  $start.CreateNoWindow = $true
  $start.InheritedHandles = [Collections.Generic.List[Runtime.InteropServices.SafeHandle]]::new()

  $appHostEnvironment = [ordered]@{}
  foreach ($key in $Environment.Keys) { $appHostEnvironment[$key] = $Environment[$key] }
  $rootSettings = Get-IsolatedDotnetRootSettings -DotnetPath $DotnetPath -Environment $Environment
  foreach ($key in $rootSettings.Keys) { $appHostEnvironment[$key] = $rootSettings[$key] }
  foreach ($name in $script:ServiceBusConnectionSettings) { $appHostEnvironment[$name] = $null }
  $appHostEnvironment['grace__azure_service_bus__connectionstring'] = $ConnectionString
  foreach ($key in $appHostEnvironment.Keys) {
    if ($null -eq $appHostEnvironment[$key]) { [void] $start.Environment.Remove($key) } else { $start.Environment[$key] = [string] $appHostEnvironment[$key] }
  }

  $stdinRead = $null
  $stdinWrite = $null
  $stdout = $null
  $stderr = $null
  try {
    [Microsoft.Win32.SafeHandles.SafeFileHandle]::CreateAnonymousPipe([ref] $stdinRead, [ref] $stdinWrite, $false, $false)
    $stdinWrite.Dispose()
    $stdout = [IO.File]::OpenHandle($StdoutLog, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    $stderr = [IO.File]::OpenHandle($StderrLog, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    $start.StandardInputHandle = $stdinRead
    $start.StandardOutputHandle = $stdout
    $start.StandardErrorHandle = $stderr
    if ($null -eq $Job) { return [Diagnostics.Process]::Start($start) }

    Initialize-IsolatedRunJobApi
    $start.StartSuspended = $true
    $suspended = [Microsoft.Win32.SafeHandles.SafeProcessHandle]::Start($start)
    try {
      return Resume-IsolatedSuspendedAppHost -Suspended $suspended -Job $Job
    } finally {
      $suspended.Dispose()
    }
  } finally {
    foreach ($handle in $stdinWrite, $stdinRead, $stdout, $stderr) { if ($null -ne $handle) { $handle.Dispose() } }
  }
}

<# Sets a variable in this process's environment, or removes it when $Value is $null, so an absent name stays absent. #>
function Set-IsolatedEnvironmentValue {
  # $Value is untyped: a [string] parameter would turn $null into an empty string.
  param([Parameter(Mandatory)][string] $Name, $Value)
  if ($null -eq $Value) { [Environment]::SetEnvironmentVariable($Name, [NullString]::Value) } else { [Environment]::SetEnvironmentVariable($Name, [string] $Value) }
}

<#
  Removes every Service Bus connection string name from this process's environment and returns what each held, for
  Restore-IsolatedServiceBusSettings.
#>
function Remove-IsolatedServiceBusSettings {
  $saved = [ordered]@{}
  foreach ($name in $script:ServiceBusConnectionSettings) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    Set-IsolatedEnvironmentValue -Name $name -Value $null
  }
  return $saved
}

<# Puts back each saved variable: its saved value, or no variable at all when it had none. #>
function Restore-IsolatedServiceBusSettings {
  param([Parameter(Mandatory)][Collections.IDictionary] $Saved)
  foreach ($name in $Saved.Keys) { Set-IsolatedEnvironmentValue -Name $name -Value $Saved[$name] }
}

# ----- The stack's endpoint -----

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

<#
  Reports whether an error is the one Get-NetTCPConnection writes when no listener matches its filters: an ObjectNotFound
  error from its CDXML query, whose id names the filter that matched nothing, or, for a query with more than one filter,
  names none. Only these exact ids count; any other error, ObjectNotFound or not, isn't.
#>
$script:NoListenerErrorIds = @(
  'CmdletizationQuery_NotFound_LocalPort,Get-NetTCPConnection'
  'CmdletizationQuery_NotFound_State,Get-NetTCPConnection'
  'CmdletizationQuery_NotFound,Get-NetTCPConnection'
)
function Test-IsolatedNoListenerError {
  param($ErrorRecord)
  return $ErrorRecord -is [Management.Automation.ErrorRecord] -and
    $ErrorRecord.CategoryInfo.Category -eq [Management.Automation.ErrorCategory]::ObjectNotFound -and
    $script:NoListenerErrorIds -ccontains [string] $ErrorRecord.FullyQualifiedErrorId
}

<#
  Reads who listens on a TCP port, as one object a pipeline never unrolls: State is Occupied (ProcessIds holds each
  listener's id once), Free (no row, and at most Get-NetTCPConnection's own no-match error; ProcessIds is empty), or
  Unknown (rows beside any error, any other error, or a read that throws; ProcessIds is $null). Every caller decides on
  State, and Unknown is never Free. $Query replaces Get-NetTCPConnection in tests; it returns the rows and the errors it
  kept.
#>
function Read-IsolatedTcpListeners {
  param(
    [Parameter(Mandatory)][int] $Port,
    [scriptblock] $Query = {
      param($Port)
      $readErrors = $null
      $rows = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue -ErrorVariable readErrors)
      [pscustomobject]@{ Rows = $rows; Errors = @($readErrors) }
    }
  )

  $unknown = [pscustomobject]@{ State = 'Unknown'; ProcessIds = $null }
  try {
    $read = & $Query $Port
  } catch {
    return $unknown
  }
  if ($null -eq $read) { return $unknown }
  $rows = @(@($read.Rows) | Where-Object { $null -ne $_ })
  $errors = @(@($read.Errors) | Where-Object { $null -ne $_ })
  if ($rows.Count -gt 0) {
    if ($errors.Count -gt 0) { return $unknown }
    return [pscustomobject]@{ State = 'Occupied'; ProcessIds = [int[]] @($rows | ForEach-Object { [int] $_.OwningProcess } | Sort-Object -Unique) }
  }
  if (@($errors | Where-Object { -not (Test-IsolatedNoListenerError $_) }).Count -gt 0) { return $unknown }
  return [pscustomobject]@{ State = 'Free'; ProcessIds = [int[]] @() }
}

<# Returns the one listener readiness pins from a read: its id when the read is Occupied by exactly one process, else $null. #>
function Get-IsolatedPinCandidate {
  param($Read)
  if ($null -eq $Read -or $Read.State -ne 'Occupied' -or @($Read.ProcessIds).Count -ne 1) { return $null }
  return [int] @($Read.ProcessIds)[0]
}

<#
  Decides, from a read of the port a run's address file records, whether Grace.Server may bind it again: only when the
  port is Free. Occupied or Unknown means the address file goes and Grace.Server binds a new port.
#>
function Get-IsolatedRecordedPortPlan {
  param([Parameter(Mandatory)][int] $Port, $Read)
  $state = if ($null -eq $Read) { 'Unknown' } else { [string] $Read.State }
  switch ($state) {
    'Free' { return [pscustomobject]@{ KeepAddress = $true; Message = "Grace.Server will bind port $Port again, as it did last time." } }
    'Occupied' { return [pscustomobject]@{ KeepAddress = $false; Message = "Another process now listens on port $Port, so Grace.Server will bind a new port." } }
    default { return [pscustomobject]@{ KeepAddress = $false; Message = "Whether port $Port is free couldn't be read, so Grace.Server will bind a new port." } }
  }
}

<#
  Reports whether the address a run's address file names belongs to this launch's stack: Grace.Server wrote the file
  after the launch started, and every process listening on its port is one the run owns. Until then the launcher
  sends nothing, PAT creation least of all, to that address. With -Pinned (Get-IsolatedPinnedListener's result), the
  launch that holds the job asks, whatever the listener's ancestry: the one listener is owned only when one held handle
  showed it in the job, with the creation time the process table gives at its id, still listening alone and still
  running after a second listener read. $null or any unread fact is unknown, and nothing is owned. Without -Pinned, a
  later look owns what the launcher recorded and the ancestry below it.
#>
function Test-IsolatedEndpointOwned {
  param(
    [Parameter(Mandatory)][string] $RunId,
    $State,
    [Parameter(Mandatory)][string] $Address,
    [Parameter(Mandatory)][datetime] $AddressWrittenAtUtc,
    [Parameter(Mandatory)][datetime] $LaunchedAtUtc,
    [Parameter(Mandatory)] $ProcessTable,
    [int[]] $ListenerProcessIds,
    [AllowNull()] $Pinned
  )

  if ($AddressWrittenAtUtc.ToUniversalTime() -lt $LaunchedAtUtc.ToUniversalTime()) {
    return [pscustomobject]@{ Owned = $false; Reason = "the address file predates this launch" }
  }

  # $null is an Unknown listener read (Read-IsolatedTcpListeners), so who listens is unknown.
  if ($null -eq $ListenerProcessIds) { return [pscustomobject]@{ Owned = $false; Reason = "the listeners on $Address couldn't be read whole, so who listens there is unknown" } }
  $listeners = @(@($ListenerProcessIds) | Where-Object { $null -ne $_ } | Sort-Object -Unique)
  if ($listeners.Count -eq 0) { return [pscustomobject]@{ Owned = $false; Reason = "nothing listens on $Address yet" } }

  # A recorded process whose identity can't be verified may still be this stack's, so readiness can't be decided.
  $unverifiable = @(Select-IsolatedUnverifiableProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable | ForEach-Object { [int] $_.ProcessId })
  if ($unverifiable.Count -gt 0) {
    return [pscustomobject]@{ Owned = $false; Reason = "process(es) $($unverifiable -join ', ') hold ids this run recorded, but their creation times couldn't be read" }
  }

  if ($PSBoundParameters.ContainsKey('Pinned')) {
    if ($listeners.Count -gt 1) {
      return [pscustomobject]@{ Owned = $false; Reason = "$($listeners.Count) processes listen on $Address, not one" }
    }
    $unknown = [pscustomobject]@{ Owned = $false; Reason = "the process listening on $Address couldn't be verified on one handle, so whether it's this stack's is unknown" }
    if ($null -eq $Pinned -or [int] $Pinned.ProcessId -ne $listeners[0]) { return $unknown }
    if ($null -eq $Pinned.CreatedTicks -or $null -eq $Pinned.InJob -or $null -eq $Pinned.ListenersAfter -or $null -eq $Pinned.RunningAfter) { return $unknown }
    $row = @($ProcessTable) | Where-Object { $null -ne $_ -and [int] $_.ProcessId -eq [int] $Pinned.ProcessId } | Select-Object -First 1
    $rowTicks = Get-OptionalCreationTicks $row
    # Compared exactly at the precision both share, not within $script:CreationTolerance: the table's CreationDate is a
    # CIM DATETIME in whole microseconds, and the handle's GetProcessTimes FILETIME is in 100 ns ticks, cut to the
    # microsecond. A table time that isn't a whole microsecond can't be compared exactly.
    if ($null -eq $rowTicks -or $rowTicks % 10 -ne 0) { return $unknown }
    $pinnedMicroseconds = [long] $Pinned.CreatedTicks - ([long] $Pinned.CreatedTicks % 10)
    if ($rowTicks -ne $pinnedMicroseconds) {
      return [pscustomobject]@{ Owned = $false; Reason = "the process listening on $Address isn't the one the process table names at its id" }
    }
    if (-not $Pinned.InJob) {
      return [pscustomobject]@{ Owned = $false; Reason = "process $($Pinned.ProcessId), outside this launch's job, listens on $Address" }
    }
    $after = @(@($Pinned.ListenersAfter) | Sort-Object -Unique)
    if ($after.Count -ne 1 -or $after[0] -ne [int] $Pinned.ProcessId -or -not $Pinned.RunningAfter) {
      return [pscustomobject]@{ Owned = $false; Reason = "the process listening on $Address changed while it was checked" }
    }
    return [pscustomobject]@{ Owned = $true; Reason = "this stack's Grace.Server listens on $Address" }
  }

  $owned = @(Select-IsolatedOwnedProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable | ForEach-Object { [int] $_.ProcessId })
  $foreign = @($listeners | Where-Object { $owned -notcontains $_ })
  if ($foreign.Count -gt 0) {
    return [pscustomobject]@{ Owned = $false; Reason = "process(es) $($foreign -join ', ') outside this stack listen on $Address" }
  }

  # One Grace.Server listens on the address; more than one process of the stack there is ambiguous, so not ready.
  if ($listeners.Count -gt 1) {
    return [pscustomobject]@{ Owned = $false; Reason = "$($listeners.Count) processes of this stack listen on $Address, not one" }
  }

  return [pscustomobject]@{ Owned = $true; Reason = "this stack's Grace.Server listens on $Address" }
}

<# Names a process image by a fixed category, so a diagnostic never carries the raw name. #>
function Get-IsolatedImageCategory {
  param([string] $Name)
  switch ($Name) {
    'Grace.Server.exe' { return 'GraceServer' }
    'dotnet.exe' { return 'Dotnet' }
    'dcp.exe' { return 'Dcp' }
    'dcpctrl.exe' { return 'DcpCtrl' }
    'Grace.Aspire.AppHost.exe' { return 'AppHost' }
    default { return 'Other' }
  }
}

<# Returns a process's creation time in ticks, or $null when the process table doesn't give one. #>
function Get-OptionalCreationTicks {
  param($Process)
  if ($null -eq $Process -or $null -eq $Process.CreationDate) { return $null }
  try { return Get-CreationTicks $Process.CreationDate } catch { return $null }
}

<#
  Describes, for a refused endpoint, each listener this stack doesn't own: its image category, whether it started
  before or after the launch, the categories of up to $MaxDepth ancestors, and why the walk up its parents stopped. It
  reads only the process table and listener ids the ownership check already took, and its output holds only fixed
  category and reason names and counts: no process name, path, command line, process id, or port. It diagnoses where a
  listener's ancestry is lost; it doesn't prove whether Aspire's orchestrator would stay inside a Windows job object.
  Returns $null when every listener is owned.
#>
function Get-IsolatedListenerDiagnostic {
  param(
    [Parameter(Mandatory)][string] $RunId,
    $State,
    [Parameter(Mandatory)] $ProcessTable,
    [int[]] $ListenerProcessIds,
    [Parameter(Mandatory)][datetime] $LaunchedAtUtc,
    [int] $MaxListeners = 4,
    [int] $MaxDepth = 8
  )

  $owned = [Collections.Generic.HashSet[int]]::new()
  foreach ($process in (Select-IsolatedOwnedProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable)) { [void] $owned.Add([int] $process.ProcessId) }
  $unowned = @(@($ListenerProcessIds) | Where-Object { $null -ne $_ } | Sort-Object -Unique | Where-Object { -not $owned.Contains([int] $_) })
  if ($unowned.Count -eq 0) { return $null }

  $byId = [Collections.Generic.Dictionary[int, object]]::new()
  foreach ($process in $ProcessTable) { $byId[[int] $process.ProcessId] = $process }
  $launchedTicks = $LaunchedAtUtc.ToUniversalTime().Ticks

  $entries = [Collections.Generic.List[string]]::new()
  foreach ($listenerId in @($unowned | Select-Object -First $MaxListeners)) {
    $listener = $null
    if (-not $byId.TryGetValue([int] $listenerId, [ref] $listener)) {
      $entries.Add("#$($entries.Count + 1) image=Absent created=Unknown ancestry=(none) stop=ParentMissing")
      continue
    }

    $listenerTicks = Get-OptionalCreationTicks $listener
    # The launch time is a timestamp, not a process identity, so it's compared exactly: a listener created at the
    # launch time or later started after the launch, and one created even a tick earlier started before it.
    $created = if ($null -eq $listenerTicks) { 'Unknown' } elseif ($listenerTicks -ge $launchedTicks) { 'AfterLaunch' } else { 'BeforeLaunch' }

    $ancestry = [Collections.Generic.List[string]]::new()
    $current = $listener
    $stop = $null
    while ($null -eq $stop) {
      if (Test-SharedBuildServerCommandLine -CommandLine $current.CommandLine) { $stop = 'BuildServer'; break }
      $currentId = [int] $current.ProcessId
      $parentId = [int] $current.ParentProcessId
      if ($parentId -le 0 -or $parentId -eq $currentId) { $stop = 'ReachedRoot'; break }
      $parent = $null
      if (-not $byId.TryGetValue($parentId, [ref] $parent)) { $stop = 'ParentMissing'; break }

      # A parent id that names a process started after the child names another process than the child's parent.
      $childTicks = Get-OptionalCreationTicks $current
      $parentTicks = Get-OptionalCreationTicks $parent
      if ($null -ne $childTicks -and $null -ne $parentTicks -and $childTicks -lt $parentTicks - $script:CreationTolerance) {
        $stop = if ($owned.Contains($parentId)) { 'ParentNewerThanChild' } else { 'ParentIdReused' }
        break
      }

      $ancestry.Add((Get-IsolatedImageCategory -Name $parent.Name))
      if ($owned.Contains($parentId)) { $stop = 'ReachedOwned'; break }
      if ($ancestry.Count -ge $MaxDepth) { $stop = 'DepthLimit'; break }
      $current = $parent
    }

    $path = if ($ancestry.Count -eq 0) { '(none)' } else { $ancestry -join '>' }
    $entries.Add("#$($entries.Count + 1) image=$(Get-IsolatedImageCategory -Name $listener.Name) created=$created ancestry=$path stop=$stop")
  }

  $more = $unowned.Count - $entries.Count
  $suffix = if ($more -gt 0) { "; +$more more" } else { '' }
  return "$($unowned.Count) listener(s) outside this stack: $($entries -join '; ')$suffix"
}

# ----- Service Bus -----

<#
  Builds the Service Bus helper, as a build step, once per module load, and returns the built helper executable. The
  build, and the package restore it runs, happen before the launcher hands any process the connection string, and get
  neither its name nor anything on standard input. $FilePath replaces `dotnet` in tests.
#>
function Get-IsolatedServiceBusHelper {
  param([string] $FilePath = 'dotnet')

  if (-not $script:ServiceBusHelperBuilt) {
    $build = Invoke-IsolatedBuildStep -FilePath $FilePath -Arguments @('build', $script:ServiceBusProject, '-c', 'Release', '--disable-build-servers', '-nologo', '-v', 'q') `
      -WorkingDirectory (Split-Path -Parent $script:ServiceBusProject)
    if ($build.ExitCode -ne 0) {
      throw "Building the Service Bus helper $($script:ServiceBusProject) failed with exit code $($build.ExitCode):$([Environment]::NewLine)$("$($build.Output)$($build.Error)".Trim())"
    }
    if (-not (Test-Path -LiteralPath $script:ServiceBusHelper -PathType Leaf)) {
      throw "Building the Service Bus helper finished, but $($script:ServiceBusHelper) doesn't exist."
    }
    $script:ServiceBusHelperBuilt = $true
  }
  return $script:ServiceBusHelper
}

<#
  Runs the built Service Bus helper and hands it the test namespace's connection string on its standard input. The
  helper's process environment holds neither connection string name, and no argument or output carries the string. The
  helper finds the runtime of the dotnet that built it. $Prefix goes before $Arguments; tests use it to run a recorder
  through pwsh. $DotnetPath replaces the dotnet on PATH in tests.
#>
function Invoke-IsolatedServiceBusProcess {
  param(
    [Parameter(Mandatory)][string] $FilePath,
    [string[]] $Arguments = @(),
    [string] $ConnectionString,
    [string[]] $Prefix = @(),
    [string] $DotnetPath = (Get-IsolatedDotnetPath)
  )

  # The runtime root is worked out before anything changes; every change after it is undone in the finally block.
  $rootSettings = Get-IsolatedDotnetRootSettings -DotnetPath $DotnetPath
  $saved = [ordered]@{}
  $errorFile = $null
  try {
    foreach ($name in @($script:ServiceBusConnectionSettings) + @($rootSettings.Keys)) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
    foreach ($name in $script:ServiceBusConnectionSettings) { Set-IsolatedEnvironmentValue -Name $name -Value $null }
    foreach ($key in $rootSettings.Keys) { Set-IsolatedEnvironmentValue -Name $key -Value $rootSettings[$key] }
    $errorFile = [IO.Path]::GetTempFileName()
    $output = @($ConnectionString | & $FilePath @Prefix @Arguments 2> $errorFile)
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output; Error = (Get-Content -Raw -LiteralPath $errorFile) }
  } finally {
    Restore-IsolatedServiceBusSettings -Saved $saved
    if ($null -ne $errorFile) { Remove-Item -LiteralPath $errorFile -Force -ErrorAction SilentlyContinue }
  }
}

<#
  Runs the Service Bus helper with the Azure SDK, the same operations and options as the hosted test harness, with the
  test namespace's connection string. The helper is built before it gets the string. $Runner replaces the build and
  Invoke-IsolatedServiceBusProcess in tests.
#>
function Invoke-IsolatedServiceBus {
  param(
    [Parameter(Mandatory)][string[]] $Arguments,
    [string] $ConnectionString,
    [scriptblock] $Runner = {
      param($Arguments, $ConnectionString)
      $helper = Get-IsolatedServiceBusHelper
      Invoke-IsolatedServiceBusProcess -FilePath $helper -Arguments $Arguments -ConnectionString $ConnectionString
    }
  )

  return & $Runner $Arguments $ConnectionString
}

<# Checks the test namespace's connection string without any network call and returns the namespace it names. #>
function Get-IsolatedServiceBusNamespace {
  param([string] $ConnectionString, [scriptblock] $Runner)
  $parameters = @{ Arguments = @('describe'); ConnectionString = $ConnectionString }
  if ($null -ne $Runner) { $parameters.Runner = $Runner }
  $result = Invoke-IsolatedServiceBus @parameters
  if ($result.ExitCode -ne 0) { throw "$($result.Error)".Trim() }
  return (@($result.Output) | Where-Object { $_ -like 'namespace=*' } | Select-Object -First 1).Substring('namespace='.Length)
}

<# Creates a run's topic and its grace-server subscription, and returns the namespace it created them in. #>
function New-IsolatedServiceBusTopic {
  param([Parameter(Mandatory)][string] $Topic, [string] $ConnectionString, [scriptblock] $Runner)
  $parameters = @{ Arguments = @('create', $Topic); ConnectionString = $ConnectionString }
  if ($null -ne $Runner) { $parameters.Runner = $Runner }
  $result = Invoke-IsolatedServiceBus @parameters
  if ($result.ExitCode -ne 0) { throw "$($result.Error)".Trim() }
  return (@($result.Output) | Where-Object { $_ -like 'namespace=*' } | Select-Object -First 1).Substring('namespace='.Length)
}

<# Deletes a run's topic from the namespace it was created in. Returns 'deleted' or 'absent', or throws and deletes nothing. #>
function Remove-IsolatedServiceBusTopic {
  param([Parameter(Mandatory)][string] $Topic, [Parameter(Mandatory)][string] $Namespace, [string] $ConnectionString, [scriptblock] $Runner)
  $parameters = @{ Arguments = @('delete', $Topic, $Namespace); ConnectionString = $ConnectionString }
  if ($null -ne $Runner) { $parameters.Runner = $Runner }
  $result = Invoke-IsolatedServiceBus @parameters
  if ($result.ExitCode -ne 0) { throw "$($result.Error)".Trim() }
  $outcome = @($result.Output) | Where-Object { $_ -in 'deleted', 'absent' } | Select-Object -First 1
  if ($null -eq $outcome) { throw "The Service Bus helper didn't report what happened to topic $Topic." }
  return $outcome
}

# ----- Launcher state -----

<# Reads a run's launcher state, or $null when the run has none. #>
function Read-IsolatedLauncherState {
  param([Parameter(Mandatory)][string] $Path)
  if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
  return Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -Depth 10
}

<# Writes a run's launcher state. It holds no credential and no PAT. #>
function Write-IsolatedLauncherState {
  param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)] $State)
  New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
  $temporary = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
  $State | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $temporary -Encoding utf8NoBOM
  Move-Item -LiteralPath $temporary -Destination $Path -Force
}

# ----- Processes -----

function Get-CreationTicks { param($Value) return ([datetime] $Value).ToUniversalTime().Ticks }

<# Reports whether two creation times name the same process. #>
function Test-SameCreation {
  param([long] $Left, [long] $Right)
  return [Math]::Abs($Left - $Right) -lt $script:CreationTolerance
}

<#
  Reports whether a process in the table is the one with the given creation time. An identity whose creation time is
  missing or unreadable is incomplete, so it never matches: such a process is never owned and never stopped.
#>
function Test-SameProcessIdentity {
  param($Process, $CreatedTicks)
  $ticks = Get-OptionalCreationTicks $Process
  if ($null -eq $ticks -or $null -eq $CreatedTicks) { return $false }
  return Test-SameCreation $ticks ([long] $CreatedTicks)
}

<# Describes one process for the launcher state: its id and creation time, which together name it even after its id is reused. #>
function ConvertTo-ProcessRecord {
  param([Parameter(Mandatory)] $Process)
  return [pscustomobject]@{
    ProcessId    = [int] $Process.ProcessId
    CreatedTicks = Get-CreationTicks $Process.CreationDate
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

<#
  Reports whether a command line is a build server: an MSBuild node, the C# compiler server, or the Razor compiler
  server. The AppHost's build starts them, but other builds on the machine share them, so a stack never owns one.
#>
function Test-SharedBuildServerCommandLine {
  param([string] $CommandLine)
  return -not [string]::IsNullOrWhiteSpace($CommandLine) -and
    [regex]::IsMatch($CommandLine, '(?i)(MSBuild(\.dll|\.exe)?"?\s.*[/-]nodemode:|VBCSCompiler|rzc(\.dll)?"?\s+server)')
}

<#
  Adds to $Known (process id -> process) every process in $ProcessTable the run owns: each one the launcher recorded
  that still has the same id and creation time, and every descendant of a known process that started no earlier than
  it. A known parent that has exited still counts, so a child it started after an earlier look is found. A shared
  build server never counts, and neither do its descendants. The run's marker grants nothing: any process can carry it.
#>
function Add-IsolatedOwnedProcesses {
  param([Parameter(Mandatory)][string] $RunId, $State, [Parameter(Mandatory)] $ProcessTable, [Parameter(Mandatory)] $Known)

  $byId = [Collections.Generic.Dictionary[int, object]]::new()
  foreach ($process in $ProcessTable) { $byId[[int] $process.ProcessId] = $process }

  if ($null -ne $State -and $State.RunId -eq $RunId) {
    foreach ($record in @($State.Processes)) {
      if ($null -eq $record) { continue }
      $process = $null
      if ($byId.TryGetValue([int] $record.ProcessId, [ref] $process) -and (Test-SameProcessIdentity -Process $process -CreatedTicks $record.CreatedTicks)) {
        if (-not $Known.ContainsKey([int] $process.ProcessId)) { $Known[[int] $process.ProcessId] = $process }
      }
    }
  }

  do {
    $added = $false
    foreach ($process in $ProcessTable) {
      $id = [int] $process.ProcessId
      if ($Known.ContainsKey($id)) { continue }
      $parentId = [int] $process.ParentProcessId
      if (-not $Known.ContainsKey($parentId)) { continue }
      $parent = $Known[$parentId]
      if (Test-SharedBuildServerCommandLine -CommandLine $process.CommandLine) { continue }

      # A live process now holding the parent's id with another creation time isn't the parent we know.
      $liveParent = $null
      if ($byId.TryGetValue($parentId, [ref] $liveParent) -and -not (Test-SameProcessIdentity -Process $liveParent -CreatedTicks (Get-OptionalCreationTicks $parent))) { continue }

      if ((Get-CreationTicks $process.CreationDate) -ge (Get-CreationTicks $parent.CreationDate) - $script:CreationTolerance) {
        $Known[$id] = $process
        $added = $true
      }
    }
  } while ($added)
}

<# Returns the processes a run owns in a process table. #>
function Select-IsolatedOwnedProcesses {
  param([Parameter(Mandatory)][string] $RunId, $State, [Parameter(Mandatory)] $ProcessTable)

  $known = [Collections.Generic.Dictionary[int, object]]::new()
  Add-IsolatedOwnedProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable -Known $known
  return @($known.Values)
}

<#
  Returns a run's unresolved processes in a process table: each one whose command line carries the run's marker but
  that isn't among $OwnedProcessIds, such as an AppHost whose launcher died before recording it. They are never owned,
  so nothing stops them; they only keep a stop from claiming the stack is gone and keep a new launch from starting.
#>
function Select-IsolatedUnresolvedProcesses {
  param([Parameter(Mandatory)][string] $RunId, [Parameter(Mandatory)] $ProcessTable, [int[]] $OwnedProcessIds = @())

  return @($ProcessTable | Where-Object {
      (Test-IsolatedRunMarker -CommandLine $_.CommandLine -RunId $RunId) -and @($OwnedProcessIds) -notcontains [int] $_.ProcessId
    })
}

<#
  Returns the processes in a process table whose identity can't be verified: each holds the id of a process the run
  recorded, or of one in $Known, but its creation time is missing or unreadable, so it may or may not be that process.
  It is never owned or stopped; a stop reports it as unresolved and readiness refuses.
#>
function Select-IsolatedUnverifiableProcesses {
  param([Parameter(Mandatory)][string] $RunId, $State, [Parameter(Mandatory)] $ProcessTable, $Known = $null)

  $ids = [Collections.Generic.HashSet[int]]::new()
  if ($null -ne $State -and $State.RunId -eq $RunId) {
    foreach ($record in @($State.Processes)) { if ($null -ne $record) { [void] $ids.Add([int] $record.ProcessId) } }
  }
  if ($null -ne $Known) { foreach ($id in @($Known.Keys)) { [void] $ids.Add([int] $id) } }
  return @($ProcessTable | Where-Object { $null -ne $_ -and $ids.Contains([int] $_.ProcessId) -and $null -eq (Get-OptionalCreationTicks $_) })
}

<#
  Returns the unresolved entries an earlier stop left that are still pending in a process table. An entry clears only
  when its id is gone from the table, or when the process holding its id has a readable creation time that differs from
  the entry's: then it is verifiably another process. An entry without a known creation time, or a process without a
  readable one, stays pending. A pending entry is never owned or stopped.
#>
function Select-IsolatedPendingUnresolved {
  param($Records, [Parameter(Mandatory)] $ProcessTable)

  $byId = @{}
  foreach ($process in @($ProcessTable)) { if ($null -ne $process) { $byId[[int] $process.ProcessId] = $process } }
  return @(@($Records) | Where-Object {
      if ($null -eq $_) { return $false }
      $live = $byId[[int] $_.ProcessId]
      if ($null -eq $live) { return $false }
      $liveTicks = Get-OptionalCreationTicks $live
      if ($null -eq $liveTicks -or $null -eq $_.CreatedTicks) { return $true }
      return Test-SameCreation $liveTicks ([long] $_.CreatedTicks)
    })
}

<#
  Returns the creation time an unresolved entry keeps for the process observed at its id, or $null for unknown. It never
  borrows a time: with no earlier entry, it is the time read from the observed process itself; with one, it is that
  time only when this observation reads it and it equals the entry's, so the same process is positively verified.
  Anything else is unknown, and an unknown time never clears an entry.
#>
function Get-IsolatedUnresolvedTicks {
  param($Observed, $Retained = $null)

  $observedTicks = Get-OptionalCreationTicks $Observed
  if ($null -eq $Retained) { return $observedTicks }
  if ($null -ne $observedTicks -and $null -ne $Retained.CreatedTicks -and (Test-SameCreation $observedTicks ([long] $Retained.CreatedTicks))) { return $observedTicks }
  return $null
}

<# Says why a new launch must wait for unresolved processes of the run, which no stop ends, or $null when there are none. #>
function Get-IsolatedUnresolvedBlocker {
  param([Parameter(Mandatory)][string] $RunId, $UnresolvedProcesses)

  $unresolved = @($UnresolvedProcesses | Where-Object { $null -ne $_ })
  if ($unresolved.Count -eq 0) { return $null }
  $described = ($unresolved | ForEach-Object { "$([int] $_.ProcessId) ($($_.Name))" }) -join ', '
  return "An unresolved launch of this worktree's isolated stack $RunId is running: process(es) $described may still be this stack's, but no launcher state verifies them (they carry its marker unrecorded, or an earlier stop couldn't verify them), so no stop ends them. Check them before you end them yourself, then start again."
}

<# Returns the known processes that are still running: same id, same creation time. #>
function Get-RunningKnownProcesses {
  param([Parameter(Mandatory)] $Known, [Parameter(Mandatory)] $ProcessTable)

  $byId = @{}
  foreach ($process in $ProcessTable) { $byId[[int] $process.ProcessId] = $process }
  return @($Known.Values | Where-Object {
      $live = $byId[[int] $_.ProcessId]
      $null -ne $live -and (Test-SameProcessIdentity -Process $live -CreatedTicks (Get-OptionalCreationTicks $_))
    })
}

<#
  Stops one process, but only if its id still names the process with the given creation time. Returns 'killed' when it
  asked the OS to end the process, or 'gone' when that process had already exited, and throws when the OS refuses.
#>
function Stop-OwnedProcess {
  param([Parameter(Mandatory)] $Process)

  $live = $null
  try {
    $live = [Diagnostics.Process]::GetProcessById([int] $Process.ProcessId)
  } catch [ArgumentException] {
    return 'gone'
  }

  try {
    if (-not (Test-SameCreation $live.StartTime.ToUniversalTime().Ticks (Get-CreationTicks $Process.CreationDate))) { return 'gone' }
    $live.Kill()
    return 'killed'
  } finally {
    $live.Dispose()
  }
}

<# Lists the name of every container Docker has, running or not. Throws when Docker can't list them. #>
function Get-DockerContainerNames {
  $names = & docker ps -a --format '{{.Names}}' 2>$null
  if ($LASTEXITCODE -ne 0) { throw "docker ps exited with code $LASTEXITCODE." }
  return , @($names)
}

<# Returns the run's own containers among the names Docker lists: exact names only. #>
function Select-IsolatedOwnedContainers {
  param([Parameter(Mandatory)][string] $RunId, [string[]] $ContainerNames)
  $own = Get-IsolatedContainerNames -RunId $RunId
  return @($ContainerNames | Where-Object { $null -ne $_ -and $own -ccontains $_.Trim() } | ForEach-Object { $_.Trim() })
}

<#
  Stops one run's stack and keeps its data. It stops the marked AppHost processes first so Aspire's orchestrator can
  remove the run's containers, waits for the run's other processes to exit, stops any that remain (including any
  started since), removes any of the run's own containers that are left, and deletes the run's Service Bus topic from
  the namespace it was created in. It reports only what it verified, and returns what is still left so the launcher
  state keeps it for the next stop. Every effect goes through a parameter so tests can replace it.
#>
function Stop-IsolatedDebugLocal {
  param(
    [Parameter(Mandatory)][string] $RunId,
    $State,
    [scriptblock] $GetProcessTable = { Get-ProcessTable },
    [scriptblock] $StopProcess = { param($Process) Stop-OwnedProcess -Process $Process },
    [scriptblock] $ListContainers = { Get-DockerContainerNames },
    [scriptblock] $RemoveContainer = { param($Name) & docker rm -f $Name 2>$null | Out-Null },
    [scriptblock] $DeleteTopic = $null,
    [scriptblock] $Wait = { param($Seconds) Start-Sleep -Seconds $Seconds },
    [int] $ExitWaitSeconds = 30,
    [int] $KillWaitSeconds = 10,
    [int] $ContainerRounds = 3
  )

  $actions = [Collections.Generic.List[string]]::new()
  $complete = $true
  $known = [Collections.Generic.Dictionary[int, object]]::new()
  $killed = [Collections.Generic.HashSet[int]]::new()
  $errors = @{}

  $lastLook = @{ Table = @() }
  $refresh = {
    $table = & $GetProcessTable
    $table = @($table)
    $lastLook.Table = $table
    Add-IsolatedOwnedProcesses -RunId $RunId -State $State -ProcessTable $table -Known $known
    return , @(Get-RunningKnownProcesses -Known $known -ProcessTable $table)
  }

  $kill = {
    param($Processes)
    foreach ($process in $Processes) {
      try {
        if ((& $StopProcess $process) -eq 'killed') { [void] $killed.Add([int] $process.ProcessId) }
      } catch {
        $errors[[int] $process.ProcessId] = $_.Exception.Message
      }
    }
  }

  $running = & $refresh
  & $kill @($running | Where-Object { Test-IsolatedRunMarker -CommandLine $_.CommandLine -RunId $RunId })

  for ($waited = 0; $waited -lt $ExitWaitSeconds; $waited++) {
    $running = & $refresh
    if ($running.Count -eq 0) { break }
    # Aspire's orchestrator removes what the AppHost started after the AppHost exits; give it this long.
    & $Wait 1
  }

  for ($round = 0; $round -le $KillWaitSeconds; $round++) {
    $running = & $refresh
    if ($running.Count -eq 0) { break }
    if ($round -lt $KillWaitSeconds) {
      & $kill $running
      & $Wait 1
    }
  }

  $stillRunning = & $refresh
  $stillRunningIds = @($stillRunning | ForEach-Object { [int] $_.ProcessId })
  # A process now holding the id of one the run recorded or found, with no readable creation time, may still be that
  # process: it is neither stopped nor reported as exited, but reported as unresolved below.
  $unverifiable = @(Select-IsolatedUnverifiableProcesses -RunId $RunId -State $State -ProcessTable $lastLook.Table -Known $known)
  $unverifiableIds = @($unverifiable | ForEach-Object { [int] $_.ProcessId })
  foreach ($process in $known.Values) {
    $id = [int] $process.ProcessId
    if ($unverifiableIds -contains $id) {
      continue
    } elseif ($stillRunningIds -contains $id) {
      $reason = if ($errors.Contains($id)) { ": $($errors[$id])" } else { '' }
      $actions.Add("could not stop process $id ($($process.Name))$reason")
      $complete = $false
    } elseif ($killed.Contains($id)) {
      $actions.Add("stopped process $id ($($process.Name))")
    } else {
      $actions.Add("process $id ($($process.Name)) exited")
    }
  }

  # A process with the run's marker that the run never recorded isn't the stop's to end, and while it runs the stack
  # isn't gone: the stop reports it and doesn't claim to be complete. Only the owned processes the last look still finds,
  # by id and creation time, are excluded, so a marked process that reuses the id of an exited owned one is reported.
  $unrecorded = @(Select-IsolatedUnresolvedProcesses -RunId $RunId -ProcessTable $lastLook.Table -OwnedProcessIds $stillRunningIds |
      Where-Object { $unverifiableIds -notcontains [int] $_.ProcessId })
  foreach ($process in $unverifiable) {
    $actions.Add("left process $([int] $process.ProcessId) ($($process.Name)) with unknown status (its creation time couldn't be read): its id belongs to a process this run recorded or found, but no stop can verify it's the same one, so no stop ends it. Check it before you end it yourself.")
    $complete = $false
  }
  foreach ($process in $unrecorded) {
    $status = if ($null -eq (Get-OptionalCreationTicks $process)) { "with unknown status (its creation time couldn't be read)" } else { 'running' }
    $actions.Add("left process $([int] $process.ProcessId) ($($process.Name)) $($status): it carries this run's marker, but no launcher state records it, so no stop ends it. Check it before you end it yourself.")
    $complete = $false
  }
  $unresolved = @($unverifiable) + @($unrecorded)

  # What this stop leaves unresolved, so a later stop and the next launch still recognize it: the launcher state keeps
  # these apart from the processes it owns, and they grant nothing. An earlier stop's entries stay until the last look
  # shows they're gone. Every entry's creation time comes from Get-IsolatedUnresolvedTicks.
  $carried = if ($null -ne $State -and $State.RunId -eq $RunId -and $null -ne $State.PSObject.Properties['UnresolvedProcesses']) { @($State.UnresolvedProcesses) } else { @() }
  $pendingById = @{}
  foreach ($entry in @(Select-IsolatedPendingUnresolved -Records $carried -ProcessTable $lastLook.Table)) { $pendingById[[int] $entry.ProcessId] = $entry }

  $records = [Collections.Generic.List[object]]::new()
  foreach ($process in $unresolved) {
    $id = [int] $process.ProcessId
    $records.Add([pscustomobject]@{ ProcessId = $id; Name = [string] $process.Name; CreatedTicks = Get-IsolatedUnresolvedTicks -Observed $process -Retained $pendingById[$id] })
  }
  $reportedIds = @($records | ForEach-Object { $_.ProcessId })
  foreach ($id in @($pendingById.Keys | Sort-Object)) {
    if ($reportedIds -contains $id) { continue }
    $entry = $pendingById[$id]
    $live = @($lastLook.Table) | Where-Object { $null -ne $_ -and [int] $_.ProcessId -eq $id } | Select-Object -First 1
    $status = if ($null -eq (Get-OptionalCreationTicks $live)) { "with unknown status (its creation time couldn't be read)" } else { 'running' }
    $actions.Add("left process $id ($($entry.Name)) $($status): an earlier stop left it unresolved, and it may still be this run's, so no stop ends it. Check it before you end it yourself.")
    $complete = $false
    $records.Add([pscustomobject]@{ ProcessId = $id; Name = [string] $entry.Name; CreatedTicks = Get-IsolatedUnresolvedTicks -Observed $live -Retained $entry })
  }

  # The run's containers are gone only when a listing taken after the last removal shows none of them. A container that
  # appears in a later listing is removed in the next round, and the final listing decides what is left.
  $containersVerified = $false
  try {
    $seen = [Collections.Generic.List[string]]::new()
    $listed = & $ListContainers
    $left = @(Select-IsolatedOwnedContainers -RunId $RunId -ContainerNames @($listed))
    foreach ($name in $left) { if (-not $seen.Contains($name)) { $seen.Add($name) } }
    for ($round = 0; $left.Count -gt 0 -and $round -lt $ContainerRounds; $round++) {
      foreach ($name in $left) { & $RemoveContainer $name }
      $listed = & $ListContainers
      $left = @(Select-IsolatedOwnedContainers -RunId $RunId -ContainerNames @($listed))
      foreach ($name in $left) { if (-not $seen.Contains($name)) { $seen.Add($name) } }
    }
    foreach ($name in $seen) {
      if ($left -ccontains $name) { $actions.Add("could not remove container $name") } else { $actions.Add("removed container $name") }
    }
    $containersVerified = $left.Count -eq 0
    if (-not $containersVerified) { $complete = $false }
  } catch {
    $actions.Add("could not check this stack's containers: $($_.Exception.Message)")
    $complete = $false
  }

  $topicCleared = $true
  if ($null -ne $State -and $State.RunId -eq $RunId -and -not [string]::IsNullOrWhiteSpace([string] $State.ServiceBusTopic)) {
    $topicCleared = $false
    if ($null -eq $DeleteTopic) {
      $actions.Add("left Service Bus topic $($State.ServiceBusTopic) in place: GRACE_TEST_SERVICEBUS_CONNECTION_STRING isn't set. Azure deletes it after an hour idle, or a later stop retries")
      $complete = $false
    } else {
      try {
        $outcome = & $DeleteTopic ([string] $State.ServiceBusTopic) ([string] $State.ServiceBusNamespace)
        $actions.Add("$outcome Service Bus topic $($State.ServiceBusTopic)")
        $topicCleared = $true
      } catch {
        $actions.Add("could not delete Service Bus topic $($State.ServiceBusTopic): $($_.Exception.Message)")
        $complete = $false
      }
    }
  }

  return [pscustomobject]@{
    Actions            = $actions.ToArray()
    Complete           = $complete
    TopicCleared       = $topicCleared
    ContainersVerified = $containersVerified
    RemainingProcesses = @($stillRunning | ForEach-Object { ConvertTo-ProcessRecord -Process $_ })
    # By id, name, and the last creation time known, which may be $null. They stay out of RemainingProcesses, which a
    # later stop owns; the launcher state keeps them apart so a later stop reports them and a launch waits for them.
    UnresolvedProcesses = $records.ToArray()
  }
}

<#
  Returns why a new launch of this worktree's stack must wait for a stop, or $null when it may start: the processes and
  topic the launcher state still records, and any of the run's containers that Docker lists now. It lists the
  containers itself rather than trusting an earlier stop's listing, which may have come from another Docker context. A
  listing that fails blocks the launch.
#>
function Get-IsolatedStartBlocker {
  param([Parameter(Mandatory)][string] $RunId, $State, [scriptblock] $ListContainers = { Get-DockerContainerNames })

  $left = [Collections.Generic.List[string]]::new()
  if ($null -ne $State) {
    $processes = $State.PSObject.Properties['Processes']
    if ($null -ne $processes -and @($processes.Value).Count -gt 0) { $left.Add("$(@($processes.Value).Count) process(es)") }
    $topic = $State.PSObject.Properties['ServiceBusTopic']
    if ($null -ne $topic -and -not [string]::IsNullOrWhiteSpace([string] $topic.Value)) { $left.Add("Service Bus topic $($topic.Value)") }
    $unresolved = $State.PSObject.Properties['UnresolvedProcesses']
    if ($null -ne $unresolved -and @($unresolved.Value | Where-Object { $null -ne $_ }).Count -gt 0) {
      $described = (@($unresolved.Value | Where-Object { $null -ne $_ }) | ForEach-Object { "$([int] $_.ProcessId) ($($_.Name))" }) -join ', '
      $left.Add("unresolved process(es) $described, which no stop ends: check them before you end them yourself")
    }
  }
  try {
    $listed = & $ListContainers
    $containers = @(Select-IsolatedOwnedContainers -RunId $RunId -ContainerNames @($listed))
    if ($containers.Count -gt 0) { $left.Add("container(s) $($containers -join ', ')") }
  } catch {
    $left.Add("its containers couldn't be listed: $($_.Exception.Message)")
  }
  if ($left.Count -eq 0) { return $null }
  return "The last stop of this worktree's isolated stack didn't finish ($($left -join '; ')). Run it again first: pwsh ./scripts/start-debuglocal.ps1 -Isolated -Stop"
}

<#
  Lists, as text, what an unfinished stop left of a run: the processes and topic its launcher state still records, the
  unresolved processes the state keeps, and the run's containers among $ContainerNames. Pure: the caller lists them.
#>
function Get-IsolatedLeftovers {
  param([Parameter(Mandatory)][string] $RunId, $State, [string[]] $ContainerNames = @())

  $left = [Collections.Generic.List[string]]::new()
  if ($null -ne $State) {
    $processes = $State.PSObject.Properties['Processes']
    if ($null -ne $processes -and @($processes.Value).Count -gt 0) { $left.Add("$(@($processes.Value).Count) process(es)") }
    $topic = $State.PSObject.Properties['ServiceBusTopic']
    if ($null -ne $topic -and -not [string]::IsNullOrWhiteSpace([string] $topic.Value)) { $left.Add("Service Bus topic $($topic.Value)") }
    $unresolved = $State.PSObject.Properties['UnresolvedProcesses']
    if ($null -ne $unresolved -and @($unresolved.Value | Where-Object { $null -ne $_ }).Count -gt 0) {
      $described = (@($unresolved.Value | Where-Object { $null -ne $_ }) | ForEach-Object { "$([int] $_.ProcessId) ($($_.Name))" }) -join ', '
      $left.Add("unresolved process(es) $described, which no stop ends: check them before you end them yourself")
    }
  }
  $containers = @(Select-IsolatedOwnedContainers -RunId $RunId -ContainerNames @($ContainerNames))
  if ($containers.Count -gt 0) { $left.Add("container(s) $($containers -join ', ')") }
  return $left.ToArray()
}

<# Says why a new launch must wait for a stop to finish, given what it left, or $null when it left nothing. #>
function Format-IsolatedLeftoverBlocker {
  param([string[]] $Leftovers)
  if (@($Leftovers).Count -eq 0) { return $null }
  return "The last stop of this worktree's isolated stack didn't finish ($($Leftovers -join '; ')). Run it again first: pwsh ./scripts/start-debuglocal.ps1 -Isolated -Stop"
}

<#
  Returns what of a run's processes keeps a launch from starting fresh, from one launcher state and one process table,
  with no reads of its own: the processes it owns, the ones carrying its marker unrecorded, the recorded ones whose
  identity can't be verified, and the unresolved entries the state keeps, each id once. Kept entries pass through as the
  state holds them: only a stop clears one. Nothing here makes a process owned or one a stop ends.
#>
function Select-IsolatedBlockingProcesses {
  param([Parameter(Mandatory)][string] $RunId, $State, [Parameter(Mandatory)] $ProcessTable)

  $owned = @(Select-IsolatedOwnedProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable)
  $unrecorded = @(Select-IsolatedUnresolvedProcesses -RunId $RunId -ProcessTable $ProcessTable -OwnedProcessIds @($owned | ForEach-Object { [int] $_.ProcessId }))
  $unverifiable = @(Select-IsolatedUnverifiableProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable)
  $kept = @(if ($null -ne $State -and $null -ne $State.PSObject.Properties['UnresolvedProcesses']) { $State.UnresolvedProcesses | Where-Object { $null -ne $_ } })

  $blocking = [Collections.Generic.List[object]]::new()
  $seen = [Collections.Generic.HashSet[int]]::new()
  foreach ($process in @($owned) + @($unrecorded) + @($unverifiable) + @($kept)) { if ($seen.Add([int] $process.ProcessId)) { $blocking.Add($process) } }
  return $blocking.ToArray()
}

<#
  Classifies a run for a launch from one launcher state, one process table, and the container names the caller listed,
  with no reads of its own. Owned processes come only from the launcher's record and the ancestry below it; the run's
  marker and the address file grant nothing. Kept unresolved entries pass through as the state holds them: only a stop
  clears one.
    MayReuse  - processes of the stack run, and nothing unresolved or unverifiable sits beside them; readiness still
                decides whether the running stack is used.
    MayLaunch - nothing runs, nothing is unresolved, and no stop left anything.
  Blockers holds the reasons a fresh launch can't start: the unresolved processes, then what a stop left.
#>
function Get-IsolatedLaunchState {
  param([Parameter(Mandatory)][string] $RunId, $State, [Parameter(Mandatory)] $ProcessTable, [string[]] $ContainerNames = @())

  $owned = @(Select-IsolatedOwnedProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable)
  $ownedIds = @($owned | ForEach-Object { [int] $_.ProcessId })
  $unrecorded = @(Select-IsolatedUnresolvedProcesses -RunId $RunId -ProcessTable $ProcessTable -OwnedProcessIds $ownedIds)
  $unverifiable = @(Select-IsolatedUnverifiableProcesses -RunId $RunId -State $State -ProcessTable $ProcessTable)
  $kept = @(if ($null -ne $State -and $null -ne $State.PSObject.Properties['UnresolvedProcesses']) { $State.UnresolvedProcesses | Where-Object { $null -ne $_ } })
  $leftovers = @(Get-IsolatedLeftovers -RunId $RunId -State $State -ContainerNames $ContainerNames)

  # Each unresolved id once, in the order it was found: unrecorded, then unverifiable, then kept.
  $named = [Collections.Generic.List[object]]::new()
  $seen = [Collections.Generic.HashSet[int]]::new()
  foreach ($process in @($unrecorded) + @($unverifiable) + @($kept)) { if ($seen.Add([int] $process.ProcessId)) { $named.Add($process) } }

  $blockers = @(
    (Get-IsolatedUnresolvedBlocker -RunId $RunId -UnresolvedProcesses $named.ToArray()),
    (Format-IsolatedLeftoverBlocker -Leftovers $leftovers)
  ) | Where-Object { $null -ne $_ }
  $nothingUnresolved = $unrecorded.Count -eq 0 -and $unverifiable.Count -eq 0 -and $kept.Count -eq 0

  return [pscustomobject]@{
    Owned        = $owned
    Unrecorded   = $unrecorded
    Unverifiable = $unverifiable
    Kept         = $kept
    Leftovers    = $leftovers
    Blockers     = @($blockers)
    MayReuse     = $owned.Count -gt 0 -and $nothingUnresolved
    MayLaunch    = $owned.Count -eq 0 -and $nothingUnresolved -and $leftovers.Count -eq 0
  }
}

# ----- What the CLI uses -----

<#
  Writes this stack's endpoint for other shells, under the run's own folder. The PAT isn't in these files: it stays in
  the launching session's GRACE_TOKEN. A shell that loads one drops any GRACE_TOKEN it had: nothing tells which stack
  issued it, and another stack may have had this endpoint's port before.
#>
function Write-IsolatedCliEnvironment {
  param([Parameter(Mandatory)] $Paths, [Parameter(Mandatory)][string] $GraceServerUri)

  New-Item -ItemType Directory -Path $Paths.StateRoot -Force | Out-Null
  Set-Content -LiteralPath $Paths.CliEnvironment -Encoding utf8NoBOM -Value @(
    'Remove-Item Env:GRACE_TOKEN -ErrorAction SilentlyContinue'
    "`$env:GRACE_SERVER_URI = '$GraceServerUri'"
  )
  Set-Content -LiteralPath $Paths.CliEnvironmentSh -Encoding utf8NoBOM -Value @(
    'unset GRACE_TOKEN'
    "export GRACE_SERVER_URI='$GraceServerUri'"
  )
}

<#
  The isolated stack's auth preflight, which must pass before the stack's PAT request. An isolated AppHost starts only
  with GRACE_TESTING=1 in Local mode, so its Grace.Server authenticates an x-grace-user-id request through TestAuth, the
  same path the PAT request takes; OIDC settings play no part in it, so this preflight never asks for
  /authenticate/oidc/config. Before any request it refuses: a launch that isn't isolated, -SkipAuthProbe, an address
  that isn't the endpoint this run was just confirmed to own, an address that isn't plain http on a loopback host, and
  a blank bootstrap user. It then sends one GET to /authenticate/me, follows no redirect and uses no proxy, and
  requires exactly one Auth.Me envelope that names exactly $BootstrapUserId (Test-IsolatedAuthMeBody). $Get stands in
  for the HTTP GET in tests: it takes the URI and the headers and returns the one response it got.
#>
function Invoke-IsolatedTestAuthProbe {
  param(
    [switch] $Isolated,
    [switch] $SkipAuthProbe,
    [Parameter(Mandatory)][AllowEmptyString()][AllowNull()][string] $GraceServerUri,
    [Parameter(Mandatory)][AllowEmptyString()][AllowNull()][string] $OwnedServerUri,
    [Parameter(Mandatory)][AllowEmptyString()][AllowNull()][string] $BootstrapUserId,
    [scriptblock] $Get = {
      param([string] $Uri, [hashtable] $Headers)
      Invoke-WebRequest -Method Get -Uri $Uri -Headers $Headers -TimeoutSec 10 -MaximumRedirection 0 -NoProxy -SkipHttpErrorCheck
    }
  )

  if (-not $Isolated) { throw 'Auth probe refused: the TestAuth probe runs only for an isolated stack.' }
  if ($SkipAuthProbe) { throw 'Auth probe refused: -SkipAuthProbe does not apply with -Isolated; the stack''s PAT request needs this probe first.' }
  if ([string]::IsNullOrEmpty($OwnedServerUri) -or $GraceServerUri -cne $OwnedServerUri) {
    throw "Auth probe refused: '$GraceServerUri' isn't the endpoint this stack was just confirmed to own."
  }
  $server = $null
  if (-not [Uri]::TryCreate($GraceServerUri, [UriKind]::Absolute, [ref] $server) -or $server.Scheme -cne 'http' -or -not $server.IsLoopback -or
    $server.AbsolutePath -cne '/' -or $server.Query -or $server.Fragment -or $server.UserInfo) {
    throw "Auth probe refused: '$GraceServerUri' isn't an isolated stack's local http address."
  }
  if ([string]::IsNullOrWhiteSpace($BootstrapUserId)) { throw 'Auth probe refused: no bootstrap user id.' }

  $meUri = "$($server.GetLeftPart([UriPartial]::Authority))/authenticate/me"
  try {
    $response = & $Get $meUri @{ 'x-grace-user-id' = $BootstrapUserId }
  } catch {
    throw "Auth probe failed at /authenticate/me through TestAuth: $($_.Exception.Message)"
  }

  # Only the first response counts: a redirect, or any status but 200, refuses and is never followed.
  if ($null -eq $response -or $null -eq $response.StatusCode -or [int] $response.StatusCode -ne 200) {
    $status = if ($null -eq $response -or $null -eq $response.StatusCode) { 'none' } else { [string] [int] $response.StatusCode }
    throw "Auth probe failed at /authenticate/me through TestAuth: status $status, not 200."
  }
  if (-not (Test-IsolatedAuthMeBody -Content ([string] $response.Content) -UserId $BootstrapUserId)) {
    throw "Auth probe failed at /authenticate/me through TestAuth: the answer isn't one Auth.Me envelope for exactly $BootstrapUserId."
  }
}

# The one shape TestAuth's Auth.Me answers the probe's user-id-only request with. Auth.Me (Auth.Server.fs:92-112)
# returns GraceReturnValue (Common.Types.fs:1098-1104) around AuthInfo (Auth.Server.fs:25), written with Grace's
# serializer (Startup.Server.fs:2266-2267, Services.Server.fs:131; options at Constants.Shared.fs:45-63): PascalCase
# record properties, an Instant as an ISO-8601 UTC string, and each (type, value) claim tuple as a two-string array.
# TestAuth adds only the grace_user_id claim for that request (TestAuth.Server.fs:39-44), and the claims
# transformation adds no user id beside it (ClaimMapping.Server.fs:35-44), so Claims is empty and RawClaims holds that
# one claim.
$script:AuthMeEnvelopeNames = @('ReturnValue', 'EventTime', 'CorrelationId', 'Properties')
$script:AuthMeInfoNames = @('GraceUserId', 'Claims', 'RawClaims')
$script:GraceUserIdClaim = 'grace_user_id'
$script:InstantPattern = '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?Z$'

<#
  Whether an Auth.Me answer is exactly that shape for exactly $UserId. No object anywhere in it may repeat a property
  name, in any casing. The envelope holds exactly ReturnValue, EventTime (an Instant), CorrelationId (a string), and
  Properties (empty); ReturnValue holds exactly GraceUserId (a string), Claims (empty), and RawClaims, which holds
  exactly one claim, [grace_user_id, GraceUserId]. GraceUserId, that claim's value, and $UserId must be equal,
  ordinally. Anything else, including JSON that doesn't parse, is $false.
#>
function Test-IsolatedAuthMeBody {
  param([AllowEmptyString()][AllowNull()][string] $Content, [Parameter(Mandatory)][string] $UserId)

  $ordinal = [StringComparer]::Ordinal
  $kind = [Text.Json.JsonValueKind]
  # Whether an object's property names are exactly $Expected, ordinally.
  $hasExactly = {
    param([Text.Json.JsonElement] $Element, [string[]] $Expected)
    $names = @($Element.EnumerateObject() | ForEach-Object Name)
    $names.Count -eq $Expected.Count -and @($Expected | Where-Object { $name = $_; @($names | Where-Object { $ordinal.Equals($_, $name) }).Count -eq 1 }).Count -eq $Expected.Count
  }

  if ([string]::IsNullOrWhiteSpace($Content)) { return $false }
  $document = $null
  try { $document = [Text.Json.JsonDocument]::Parse($Content) } catch { return $false }
  try {
    $hasDuplicate = $false
    $pending = [Collections.Generic.Stack[Text.Json.JsonElement]]::new()
    $pending.Push($document.RootElement)
    while ($pending.Count -gt 0 -and -not $hasDuplicate) {
      $element = $pending.Pop()
      if ($element.ValueKind -eq $kind::Object) {
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($property in $element.EnumerateObject()) {
          if (-not $names.Add($property.Name)) { $hasDuplicate = $true }
          $pending.Push($property.Value)
        }
      } elseif ($element.ValueKind -eq $kind::Array) {
        foreach ($item in $element.EnumerateArray()) { $pending.Push($item) }
      }
    }
    if ($hasDuplicate) { return $false }

    $root = $document.RootElement
    if ($root.ValueKind -ne $kind::Object -or -not (& $hasExactly $root $script:AuthMeEnvelopeNames)) { return $false }
    $eventTime = $root.GetProperty('EventTime')
    $correlationId = $root.GetProperty('CorrelationId')
    $properties = $root.GetProperty('Properties')
    if ($eventTime.ValueKind -ne $kind::String -or $eventTime.GetString() -cnotmatch $script:InstantPattern -or
      $correlationId.ValueKind -ne $kind::String -or
      $properties.ValueKind -ne $kind::Object -or @($properties.EnumerateObject()).Count -ne 0) { return $false }

    $info = $root.GetProperty('ReturnValue')
    if ($info.ValueKind -ne $kind::Object -or -not (& $hasExactly $info $script:AuthMeInfoNames)) { return $false }
    $graceUserId = $info.GetProperty('GraceUserId')
    $claims = $info.GetProperty('Claims')
    $rawClaims = $info.GetProperty('RawClaims')
    if ($graceUserId.ValueKind -ne $kind::String -or $claims.ValueKind -ne $kind::Array -or $claims.GetArrayLength() -ne 0 -or
      $rawClaims.ValueKind -ne $kind::Array -or $rawClaims.GetArrayLength() -ne 1) { return $false }

    $claim = $rawClaims[0]
    if ($claim.ValueKind -ne $kind::Array -or $claim.GetArrayLength() -ne 2 -or
      $claim[0].ValueKind -ne $kind::String -or $claim[1].ValueKind -ne $kind::String) { return $false }

    return ($ordinal.Equals($claim[0].GetString(), $script:GraceUserIdClaim) -and
      $ordinal.Equals($graceUserId.GetString(), $UserId) -and
      $ordinal.Equals($claim[1].GetString(), $UserId))
  } finally {
    $document.Dispose()
  }
}

<#
  Hands a started stack to the CLI. It asks $CreateToken for a PAT first; only once that PAT exists does it write the
  endpoint files and put the endpoint and the PAT in this process's GRACE_SERVER_URI and GRACE_TOKEN, where the session
  that ran the launcher and its child processes find them. A failed PAT request changes neither. Without $CreateToken,
  the session drops any GRACE_TOKEN it had, since this launch didn't issue it. The PAT is never written anywhere.
#>
function Publish-IsolatedCliAccess {
  param([Parameter(Mandatory)] $Paths, [Parameter(Mandatory)][string] $GraceServerUri, [scriptblock] $CreateToken)

  $token = $null
  if ($null -ne $CreateToken) {
    $token = & $CreateToken
    if ([string]::IsNullOrWhiteSpace($token)) { throw 'Token creation succeeded but no token was returned.' }
  }

  Write-IsolatedCliEnvironment -Paths $Paths -GraceServerUri $GraceServerUri
  if ($null -ne $token) {
    $env:GRACE_TOKEN = $token
  } else {
    Remove-Item Env:GRACE_TOKEN -ErrorAction SilentlyContinue
  }
  $env:GRACE_SERVER_URI = $GraceServerUri
}

Export-ModuleMember -Function *
