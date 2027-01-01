Set-StrictMode -Version 3.0

# Which isolated stacks the live gate (start-debuglocal-isolated.Live.ps1) owns, and when it may stop one. A launch
# belongs to the gate only when the gate's own launcher job started it. The job captures the launch's identity the moment
# its launch succeeds: the start time the launcher state records, and the marked process the job launched. The gate
# stops a stack only while the launcher state still records that same launch, so it never stops a stack someone
# relaunched from that worktree while the gate ran. Read-GateLauncherState is the only way the gate reads that state.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1')

# ----- Reading the launcher state -----
# The gate reads the launcher state's JSON itself, with no type coercion: ConvertFrom-Json turns a round-trip timestamp
# into a DateTime, and PowerShell casts a one-element array to its element, so neither can tell a field the launcher
# wrote from one that only converts to it. Every string the gate decides on is compared ordinally: PowerShell's -eq
# family compares by culture, which ignores characters such as a trailing NUL.

<# Reports whether two strings are the same characters. A $null equals only $null. #>
function Test-SameText {
  param([AllowNull()] $Left, [AllowNull()] $Right)
  return [string]::Equals([string] $Left, [string] $Right, [StringComparison]::Ordinal) -and (($null -eq $Left) -eq ($null -eq $Right))
}

<# Returns $Object's property named exactly $Name, or $null when it has none, or more than one that differs only in casing. #>
function Get-JsonProperty {
  param([Parameter(Mandatory)] $Object, [Parameter(Mandatory)][string] $Name)
  $found = @(foreach ($property in $Object.EnumerateObject()) { if ([string]::Equals($property.Name, $Name, [StringComparison]::OrdinalIgnoreCase)) { $property } })
  if ($found.Count -ne 1 -or -not (Test-SameText $found[0].Name $Name)) { return $null }
  return $found[0].Value
}

<# Returns $Object's property $Name when it is a JSON string, or $null. #>
function Get-JsonString {
  param([Parameter(Mandatory)] $Object, [Parameter(Mandatory)][string] $Name)
  $value = Get-JsonProperty -Object $Object -Name $Name
  if ($null -eq $value -or $value.ValueKind -ne [Text.Json.JsonValueKind]::String) { return $null }
  return $value.GetString()
}

<#
  Returns the UTC ticks of a start time in a form the launcher writes, or $null for any other text. A launch writes it
  round-trip ("o") in UTC. A stop reads the state back and rewrites it, and ConvertTo-Json then writes the same UTC time
  without the fraction's trailing zeros. The text must be exactly one of those two renderings of the time it parses to.
#>
function ConvertFrom-LaunchStartedAtUtc {
  param([AllowNull()][string] $Text)
  $culture = [Globalization.CultureInfo]::InvariantCulture
  $rewritten = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
  $parsed = [datetime]::MinValue
  $styles = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
  if (-not [datetime]::TryParseExact($Text, [string[]] @($rewritten), $culture, $styles, [ref] $parsed)) { return $null }
  if (-not (Test-SameText $parsed.ToString('o', $culture) $Text) -and -not (Test-SameText $parsed.ToString($rewritten, $culture) $Text)) { return $null }
  return $parsed.Ticks
}

<# Returns $Object's Processes as ProcessId and CreatedTicks records, or $null unless it is a JSON array of objects whose ProcessId and CreatedTicks are JSON integers. #>
function Get-LaunchProcesses {
  param([Parameter(Mandatory)] $Object)
  $value = Get-JsonProperty -Object $Object -Name 'Processes'
  if ($null -eq $value -or $value.ValueKind -ne [Text.Json.JsonValueKind]::Array) { return $null }
  $records = [Collections.Generic.List[object]]::new()
  foreach ($item in $value.EnumerateArray()) {
    if ($item.ValueKind -ne [Text.Json.JsonValueKind]::Object) { return $null }
    $processId = Get-JsonProperty -Object $item -Name 'ProcessId'
    $createdTicks = Get-JsonProperty -Object $item -Name 'CreatedTicks'
    [int] $id = 0
    [long] $ticks = 0
    if ($null -eq $processId -or $processId.ValueKind -ne [Text.Json.JsonValueKind]::Number -or -not $processId.TryGetInt32([ref] $id)) { return $null }
    if ($null -eq $createdTicks -or $createdTicks.ValueKind -ne [Text.Json.JsonValueKind]::Number -or -not $createdTicks.TryGetInt64([ref] $ticks)) { return $null }
    $records.Add([pscustomobject]@{ ProcessId = $id; CreatedTicks = $ticks })
  }
  return , $records.ToArray()
}

<#
  Reads the launcher state at $Path, or returns $null when there is none. It returns RunId, StartedTicks, and Processes,
  each $null unless the launcher wrote that field with exactly its type and form: RunId a JSON string, StartedAtUtc a
  JSON string in a UTC form the launcher writes, and Processes a JSON array of objects with JSON integer ProcessId and
  CreatedTicks.
  It throws when the file isn't one JSON object.
#>
function Read-GateLauncherState {
  param([Parameter(Mandatory)][string] $Path)
  if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
  $document = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($Path))
  try {
    $root = $document.RootElement
    if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Object) { throw "it isn't a JSON object" }
    return [pscustomobject]@{
      RunId        = Get-JsonString -Object $root -Name 'RunId'
      StartedTicks = ConvertFrom-LaunchStartedAtUtc -Text (Get-JsonString -Object $root -Name 'StartedAtUtc')
      Processes    = Get-LaunchProcesses -Object $root
    }
  } finally {
    $document.Dispose()
  }
}

<#
  Returns the identity of the launch a launcher job just finished, or $null when the job didn't start it. The job calls
  this right after its launch succeeded, with the state Read-GateLauncherState read and its own process id and start
  time. The launch is the job's only when a process carrying the run's marker is the job's child, started after the job,
  and the launcher state names the run, a launch that began after the job started, and that process. A launch that
  reused a running stack has an older state.
#>
function Get-LaunchIdentity {
  param([Parameter(Mandatory)][string] $RunId, $State, [object[]] $ProcessTable, [int] $JobProcessId, [long] $JobStartedTicks)

  if ($null -eq $State -or -not (Test-SameText $State.RunId $RunId) -or $null -eq $State.StartedTicks -or $null -eq $State.Processes) { return $null }
  if ($State.StartedTicks -lt $JobStartedTicks) { return $null }

  $launched = @($ProcessTable | Where-Object {
      [int] $_.ParentProcessId -eq $JobProcessId -and
      (Get-CreationTicks $_.CreationDate) -ge $JobStartedTicks -and
      (Test-IsolatedRunMarker -CommandLine $_.CommandLine -RunId $RunId)
    })
  foreach ($process in $launched) {
    $record = ConvertTo-ProcessRecord -Process $process
    $recorded = @($State.Processes | Where-Object { $_.ProcessId -eq $record.ProcessId -and (Test-SameCreation -Left $_.CreatedTicks -Right $record.CreatedTicks) })
    if ($recorded.Count -gt 0) {
      return [pscustomobject]@{ RunId = $RunId; StartedTicks = $State.StartedTicks; LauncherProcessId = $record.ProcessId; LauncherCreatedTicks = $record.CreatedTicks }
    }
  }
  return $null
}

<# Returns an empty ledger of the launches the gate owns, keyed by run id. #>
function New-GateLedger {
  return [Collections.Generic.Dictionary[string, object]]::new()
}

<# Records $Stack's launch as the gate's own when its job captured an identity, and returns whether it did. #>
function Register-GateLaunch {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)] $Stack, $Identity)
  if ($null -eq $Identity -or -not (Test-SameText $Identity.RunId $Stack.RunId)) { return $false }
  $Ledger[$Stack.RunId] = [pscustomobject]@{ Stack = $Stack; Identity = $Identity }
  return $true
}

<#
  Returns why the gate must not stop its launch now, or $null when the launcher state still records that launch. Only a
  state the gate fully reads, whose RunId is the JSON string of the same run, and whose StartedAtUtc is a UTC string in
  a form the launcher writes, with another time, is a relaunch. A state it can't read, one that is gone, or one without that run id or start
  time leaves the launch unverifiable. Either way the gate leaves the stack running.
#>
function Get-GateStopRefusal {
  param([Parameter(Mandatory)] $Identity, [Parameter(Mandatory)][string] $LauncherStatePath)

  $unverifiable = "stack $($Identity.RunId)'s launch can't be verified, so the gate leaves it running"
  try {
    $state = Read-GateLauncherState -Path $LauncherStatePath
  } catch {
    return "${unverifiable}: its launcher state couldn't be read: $($_.Exception.Message)"
  }
  if ($null -eq $state) { return "${unverifiable}: it has no launcher state" }
  if (-not (Test-SameText $state.RunId $Identity.RunId)) { return "${unverifiable}: its launcher state doesn't name run $($Identity.RunId)" }
  if ($null -eq $state.StartedTicks) { return "${unverifiable}: its launcher state has no start time" }
  if ($state.StartedTicks -ne $Identity.StartedTicks) { return "stack $($Identity.RunId) was relaunched outside the gate, so the gate leaves it running" }
  return $null
}

<#
  Runs the gate's final stop of every launch it still owns, one at a time, and returns one result per launch: RunId,
  Ok, and Error. A stop that throws becomes a failed result, so it never keeps the other launches from their stop.
#>
function Invoke-GateFinalStops {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)][scriptblock] $StopLaunch)

  foreach ($launch in @(Get-GateOwnedLaunches -Ledger $Ledger)) {
    try {
      $result = & $StopLaunch $launch
      [pscustomobject]@{ RunId = $launch.Stack.RunId; Ok = [bool] $result.Ok; Error = $result.Error }
    } catch {
      [pscustomobject]@{ RunId = $launch.Stack.RunId; Ok = $false; Error = $_.Exception.Message }
    }
  }
}

# ----- Files that must not hold a secret -----

<#
  Returns the secrets in a Service Bus connection string: each SharedAccessKey or SharedAccessSignature value, read the
  way the Azure SDK reads them, with segments split at ';', each name and value split at the first '=', whitespace
  around both trimmed, and names matched in any casing. A string with neither is returned whole, trimmed.
#>
function Get-GateServiceBusSecrets {
  param([AllowNull()][AllowEmptyString()][string] $ConnectionString)
  if ([string]::IsNullOrWhiteSpace($ConnectionString)) { return }
  $secrets = [Collections.Generic.List[string]]::new()
  foreach ($segment in $ConnectionString.Split(';')) {
    $separator = $segment.IndexOf('=')
    if ($separator -lt 0) { continue }
    $name = $segment.Substring(0, $separator).Trim()
    $value = $segment.Substring($separator + 1).Trim()
    $isSecret = [string]::Equals($name, 'SharedAccessKey', [StringComparison]::OrdinalIgnoreCase) -or [string]::Equals($name, 'SharedAccessSignature', [StringComparison]::OrdinalIgnoreCase)
    if ($isSecret -and $value.Length -gt 0) { $secrets.Add($value) }
  }
  if ($secrets.Count -eq 0) { $secrets.Add($ConnectionString.Trim()) }
  return $secrets.ToArray()
}

<#
  Returns a stack's files: under its run folder and Grace.Server's log folder, and the launcher's AppHost logs for that
  run in its worktree's .grace/logs. The run id comes from the worktree's path, so these folders also hold earlier
  runs' files; New-GateFileSnapshot and Find-GateFilesHoldingSecrets -Before tell them apart.
#>
function Get-GateStackFiles {
  param([Parameter(Mandatory)] $Stack)
  $files = [Collections.Generic.List[string]]::new()
  foreach ($directory in $Stack.Paths.StateRoot, $Stack.Paths.LogDirectory) {
    if (Test-Path -LiteralPath $directory -PathType Container) {
      foreach ($file in Get-ChildItem -LiteralPath $directory -Recurse -File -Force) { $files.Add($file.FullName) }
    }
  }
  $launcherLogs = Join-Path $Stack.Root '.grace/logs'
  if (Test-Path -LiteralPath $launcherLogs -PathType Container) {
    foreach ($file in Get-ChildItem -LiteralPath $launcherLogs -File -Force) {
      if ($file.Name.Contains($Stack.RunId, [StringComparison]::Ordinal)) { $files.Add($file.FullName) }
    }
  }
  return $files.ToArray()
}

# The most bytes the gate's file reads have held in memory at once; Get-GateReadHighWater reports it.
$script:gateReadHighWater = 0

<# Returns the most bytes the gate's file reads held in memory at once, and with -Reset starts counting again. #>
function Get-GateReadHighWater {
  param([switch] $Reset)
  $value = $script:gateReadHighWater
  if ($Reset) { $script:gateReadHighWater = 0 }
  return $value
}

function Update-GateReadHighWater([long] $Bytes) {
  if ($Bytes -gt $script:gateReadHighWater) { $script:gateReadHighWater = $Bytes }
}

<# Opens a file to read, sharing it with any process that has it open for writing or deleting. #>
function Open-GateFile {
  param([Parameter(Mandatory)][string] $Path)
  return [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
}

<#
  Returns the SHA-256 of a stream's next $Length bytes, or of the rest of it when $Length is negative, read through a
  buffer of $BufferSize bytes, and how many bytes it hashed.
#>
function Get-GateStreamHash {
  param([Parameter(Mandatory)][IO.Stream] $Stream, [long] $Length = -1, [Parameter(Mandatory)][int] $BufferSize)
  $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
  try {
    $buffer = [byte[]]::new($BufferSize)
    Update-GateReadHighWater $buffer.Length
    $total = 0L
    while ($Length -lt 0 -or $total -lt $Length) {
      $want = if ($Length -lt 0) { $buffer.Length } else { [int] [Math]::Min([long] $buffer.Length, $Length - $total) }
      $read = $Stream.Read($buffer, 0, $want)
      if ($read -le 0) { break }
      $hash.AppendData($buffer, 0, $read)
      $total += $read
    }
    return [pscustomobject]@{ Length = $total; Hash = [Convert]::ToHexString($hash.GetHashAndReset()) }
  } finally {
    $hash.Dispose()
  }
}

<#
  Records each of $Path's files as it is now: its length and the SHA-256 of its bytes, read through a fixed buffer. The
  gate takes one snapshot per stack before it launches anything, so what a file holds beyond what it held then is this
  run's, whatever the clock or a file's write time says. A file it can't open or read, as when another process locks a
  byte range of it, isn't recorded, so all of it counts as this run's.
#>
function New-GateFileSnapshot {
  param([AllowEmptyCollection()][string[]] $Path, [int] $BufferSize = 65536)
  $snapshot = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
  foreach ($file in $Path) {
    try {
      $stream = Open-GateFile -Path $file
      try { $snapshot[$file] = Get-GateStreamHash -Stream $stream -BufferSize $BufferSize } finally { $stream.Dispose() }
    } catch {
      continue
    }
  }
  return , $snapshot
}

<# Reports whether a stream's first bytes are exactly the bytes $Record describes. #>
function Test-GateStreamStartsWith {
  param([Parameter(Mandatory)][IO.Stream] $Stream, [Parameter(Mandatory)] $Record, [Parameter(Mandatory)][int] $BufferSize)
  if ($Stream.Length -lt $Record.Length) { return $false }
  $Stream.Position = 0
  $prefix = Get-GateStreamHash -Stream $Stream -Length $Record.Length -BufferSize $BufferSize
  return $prefix.Length -eq $Record.Length -and $prefix.Hash -ceq $Record.Hash
}

<#
  Reports whether a secret ends past byte $From of a stream. It reads through a buffer of $BufferSize bytes and keeps
  the last bytes of each read, one fewer than the longest needle, so a secret split across two reads is still found.
  Each needle is a secret's bytes as Latin-1 text, which maps each byte to one character.
#>
function Test-GateStreamHoldsSecret {
  param([Parameter(Mandatory)][IO.Stream] $Stream, [Parameter(Mandatory)][string[]] $Needles, [long] $From, [Parameter(Mandatory)][int] $BufferSize)
  $longest = ($Needles | Measure-Object -Property Length -Maximum).Maximum
  $start = [Math]::Max(0L, $From - ($longest - 1))
  $Stream.Position = $start
  $buffer = [byte[]]::new($BufferSize)
  $carry = ''
  $carryStart = $start
  while (($read = $Stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
    $window = $carry + [Text.Encoding]::Latin1.GetString($buffer, 0, $read)
    Update-GateReadHighWater ($buffer.Length + $window.Length)
    foreach ($needle in $Needles) {
      for ($at = $window.IndexOf($needle, [StringComparison]::Ordinal); $at -ge 0; $at = $window.IndexOf($needle, $at + 1, [StringComparison]::Ordinal)) {
        # A secret that ends past $From was written, at least in part, by this run.
        if ($carryStart + $at + $needle.Length -gt $From) { return $true }
      }
    }
    $keep = [Math]::Min($window.Length, $longest - 1)
    $carryStart += $window.Length - $keep
    $carry = $window.Substring($window.Length - $keep)
  }
  return $false
}

function Test-GateFileGone([Management.Automation.ErrorRecord] $ErrorRecord) {
  foreach ($exception in $ErrorRecord.Exception, $ErrorRecord.Exception.InnerException) {
    if ($exception -is [IO.FileNotFoundException] -or $exception -is [IO.DirectoryNotFoundException]) { return $true }
  }
  return $false
}

<#
  Reports whether the bytes $Record describes have left $Path: the path is gone, or the file there no longer starts with
  them. A file it can't read is taken to still hold them.
#>
function Test-GateRecordMoved {
  param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)] $Record, [Parameter(Mandatory)][int] $BufferSize)
  try {
    $stream = Open-GateFile -Path $Path
    try { return -not (Test-GateStreamStartsWith -Stream $stream -Record $Record -BufferSize $BufferSize) } finally { $stream.Dispose() }
  } catch {
    return (Test-GateFileGone $_)
  }
}

<#
  Returns each of $Path's files that holds one of $Secrets, as UTF-8 or UTF-16 bytes, and each file it couldn't read,
  marked "(unreadable)", since the gate can't show that file holds none. It names files only, never a secret or an
  error's text. It reads each file through a buffer of $BufferSize bytes, so a large file never sits in memory whole,
  and reads files that running processes still have open for writing. A file that is gone by the time it is read holds
  nothing.
  With -Before, one stack's snapshot, a file only counts when a secret ends past the bytes the snapshot recorded for it.
  A path the snapshot didn't record may be a renamed log: when it starts with exactly the bytes recorded for a file of
  the same snapshot whose bytes have left its path (the path is gone, or the file there no longer starts with them),
  only what follows them counts. Each file's recorded bytes are checked and its
  secrets searched through one open handle, and the recorded bytes are checked again after the search: a file truncated
  or rewritten in place meanwhile is searched whole.
  -BeforeSearch, for tests, runs with a file's path once its recorded bytes are checked and before its search.
#>
function Find-GateFilesHoldingSecrets {
  param([AllowEmptyCollection()][string[]] $Path, [AllowEmptyCollection()][string[]] $Secrets, $Before, [int] $BufferSize = 65536, [scriptblock] $BeforeSearch)
  $wanted = @($Secrets | Where-Object { -not [string]::IsNullOrEmpty($_) })
  $found = [Collections.Generic.List[string]]::new()
  if ($wanted.Count -eq 0) { return $found.ToArray() }
  $needles = @(foreach ($secret in $wanted) { foreach ($encoding in [Text.Encoding]::UTF8, [Text.Encoding]::Unicode) { [Text.Encoding]::Latin1.GetString($encoding.GetBytes($secret)) } })
  # A renamed log can only be one whose recorded bytes left its recorded path: the path is gone, or now holds a file that
  # doesn't start with them, as when a rotated log's name is reused. A file still at its path vouches for nothing else.
  $moved = [Collections.Generic.List[object]]::new()
  if ($null -ne $Before) {
    foreach ($pair in $Before.GetEnumerator()) {
      if (Test-GateRecordMoved -Path $pair.Key -Record $pair.Value -BufferSize $BufferSize) { $moved.Add($pair.Value) }
    }
  }

  foreach ($file in $Path) {
    try {
      $stream = Open-GateFile -Path $file
      try {
        $record = $null
        if ($null -ne $Before) { [void] $Before.TryGetValue($file, [ref] $record) }
        if ($null -eq $record) {
          foreach ($candidate in @($moved)) {
            if (Test-GateStreamStartsWith -Stream $stream -Record $candidate -BufferSize $BufferSize) {
              $record = $candidate
              [void] $moved.Remove($candidate)
              break
            }
          }
        }
        $from = 0L
        if ($null -ne $record -and (Test-GateStreamStartsWith -Stream $stream -Record $record -BufferSize $BufferSize)) { $from = $record.Length }
        if ($null -ne $BeforeSearch) { & $BeforeSearch $file }
        $holds = Test-GateStreamHoldsSecret -Stream $stream -Needles $needles -From $from -BufferSize $BufferSize
        # Truncated or rewritten in place since its recorded bytes were checked: none of it is known to be earlier.
        if (-not $holds -and $from -gt 0 -and -not (Test-GateStreamStartsWith -Stream $stream -Record $record -BufferSize $BufferSize)) {
          $holds = Test-GateStreamHoldsSecret -Stream $stream -Needles $needles -From 0 -BufferSize $BufferSize
        }
        if ($holds) { $found.Add($file) }
      } finally {
        $stream.Dispose()
      }
    } catch {
      if (Test-GateFileGone $_) { continue }
      $found.Add("$file (unreadable)")
    }
  }
  return $found.ToArray()
}

<#
  Returns $Text with each of $Secrets replaced by "<redacted>", compared ordinally, so the gate can print an error or a
  check's detail without printing a secret it knows.
#>
function Hide-GateSecrets {
  param([AllowNull()][AllowEmptyString()][string] $Text, [AllowEmptyCollection()][string[]] $Secrets)
  if ([string]::IsNullOrEmpty($Text)) { return $Text }
  foreach ($secret in @($Secrets | Where-Object { -not [string]::IsNullOrEmpty($_) } | Sort-Object -Property Length -Descending)) {
    $Text = $Text.Replace($secret, '<redacted>', [StringComparison]::Ordinal)
  }
  return $Text
}

# The members of the CLI's GraceConfiguration (Configuration.Shared.fs:23-71) a gate configuration writes, each with the
# value `grace config write` gives it. New-GateCliConfigJson assigns ConfigurationVersionId on each write,
# just as saveConfigFile does. The loader fills every member a file leaves out from the
# same initializers (Configuration.Shared.fs:20-21, 143-158), and rewrites RootDirectory, GraceDirectory,
# ObjectDirectory, GraceStatusFile, GraceObjectCacheFile, DirectoryVersionCache, and ConfigurationDirectory from the
# file's own location on every load (Configuration.Shared.fs:190-205), so this file leaves those out. The OwnerId,
# OrganizationId, RepositoryId, and BranchId initializers are Guid.Empty, which the serializer never writes
# (Constants.Shared.fs:50), and the Themes initializer is the default theme, so the file leaves them out too.
$script:GateCliConfigDefaults = [ordered]@{
  OwnerName             = ''
  OrganizationName      = ''
  RepositoryName        = ''
  BranchName            = ''
  DefaultBranchName     = ''
  LineEndings           = 'PlatformDependent'
  Prefetch              = @('')
  ObjectStorageProvider = 'unknown'
  ProgramVersion        = '0.1'
  ConfigurationVersion  = ''
}

<#
  Returns the Grace CLI configuration JSON for a gate CLI run in $Directory, pointed at $ServerUri: the members and
  values `grace config write` would write there (GateCliConfigDefaults), with StandardizedRootDirectory naming
  $Directory with '/' separators, as the CLI's initializer does for its working folder (Configuration.Shared.fs:51;
  Utilities.Shared.fs:294-298), and ServerUri the stack's endpoint. It holds no credential.
#>
function New-GateCliConfigJson {
  param([Parameter(Mandatory)][string] $Directory, [Parameter(Mandatory)][string] $ServerUri)

  $server = $null
  if (-not [Uri]::TryCreate($ServerUri, [UriKind]::Absolute, [ref] $server) -or $server.Scheme -cnotin 'http', 'https') {
    throw "'$ServerUri' isn't an absolute http address for the Grace CLI configuration."
  }
  $configuration = [ordered]@{}
  foreach ($entry in $script:GateCliConfigDefaults.GetEnumerator()) {
    if ($entry.Key -ceq 'ObjectStorageProvider') {
      $configuration['StandardizedRootDirectory'] = [IO.Path]::GetFullPath($Directory).Replace('\', '/')
    }
    $configuration[$entry.Key] = $entry.Value
    if ($entry.Key -ceq 'ObjectStorageProvider') { $configuration['ServerUri'] = $ServerUri }
  }
  $configuration['ConfigurationVersionId'] = [guid]::NewGuid()
  return ($configuration | ConvertTo-Json -Depth 3)
}

<#
  Gives a gate CLI run's scratch folder, $Directory, the Grace configuration the CLI needs, pointed at the stack's
  endpoint, and returns its path. The CLI runs an owner command only when .grace/graceconfig.json is in its working
  folder or a folder above it (Program.CLI.fs:1580 and 1649-1701, Configuration.Shared.fs:101-130), and the gate's
  scratch folders, under TEMP, have none. The gate writes that file itself and never runs the CLI for it: any CLI run
  that isn't introspection or `grace doctor` resolves the user configuration as it exits (Program.CLI.fs:1743-1764,
  HistoryStorage.CLI.fs:612-626), which creates ~/.grace/userconfig.json when it's missing
  (UserConfiguration.Shared.fs:158-169), and that folder is the profile Windows reports, not one a setting or an
  environment variable can move (UserConfiguration.Shared.fs:111-127). ServerUri names the stack; the SDK uses it only
  when GRACE_SERVER_URI is unset (Common.SDK.fs:32-38), so it names the same stack either way.
#>
function Initialize-GateCliConfig {
  param([Parameter(Mandatory)][string] $Directory, [Parameter(Mandatory)][string] $ServerUri)

  $json = New-GateCliConfigJson -Directory $Directory -ServerUri $ServerUri
  $graceDirectory = Join-Path $Directory '.grace'
  $null = New-Item -ItemType Directory -Path $graceDirectory -Force
  $path = Join-Path $graceDirectory 'graceconfig.json'
  [IO.File]::WriteAllText($path, $json)
  return $path
}

# The states `docker ps` reports for a container, running or not.
$script:GateContainerStates = @('created', 'restarting', 'running', 'removing', 'paused', 'exited', 'dead')

<#
  Reads each named container through Docker, running or stopped, and returns one result per name. Docker prints one
  record per container it lists, each the container's id, names, and state, and nothing else. Every record must parse:
  a hex id, a valid container name, and a known state. Present carries the one record whose name is exactly the
  container's. Absent means Docker exited zero and listed no record by that exact name, including no record at all.
  QueryFailed means Docker exited non-zero, couldn't be run, or gave no exit code; printed a record that doesn't parse,
  blank ones included; or listed two containers by that exact name. It is never read as absent, and its reason is a
  fixed message that never repeats Docker's output. $Query takes a name and returns its exit code and output lines,
  so tests can replace Docker.
#>
function Read-GateContainers {
  param(
    [Parameter(Mandatory)][string[]] $Names,
    [scriptblock] $Query = {
      param($Name)
      $lines = & docker ps -a --filter "name=^/$Name$" --format '{{.ID}}\t{{.Names}}\t{{.State}}' 2>$null
      [pscustomobject]@{ ExitCode = $LASTEXITCODE; Lines = @($lines) }
    }
  )

  foreach ($name in $Names) {
    $result = [pscustomobject]@{ Name = $name; Outcome = 'QueryFailed'; Rows = @(); ExitCode = $null; Reason = '' }
    try { $answer = & $Query $name } catch { $result.Reason = 'docker could not be run'; $result; continue }
    # The exit code must be there and be an integer: a missing one, null, a bool, or a string is a failed read, never 0.
    $exitProperty = if ($null -eq $answer) { $null } else { $answer.PSObject.Properties['ExitCode'] }
    if ($null -eq $exitProperty -or $exitProperty.Value -isnot [int]) { $result.Reason = 'docker gave no exit code'; $result; continue }
    $exitCode = [int] $exitProperty.Value
    $result.ExitCode = $exitCode
    if ($exitCode -ne 0) { $result.Reason = "docker exited with code $exitCode"; $result; continue }
    $rows = [Collections.Generic.List[object]]::new()
    $parsed = $true
    # Every record counts, blank or not: only no record at all is an empty listing.
    foreach ($line in @($answer.Lines)) {
      [string[]] $fields = @()
      if ($line -is [string]) { $fields = $line.Split("`t") }
      if ($fields.Count -ne 3 -or $fields[0] -cnotmatch '^[0-9a-f]{12,64}$' -or $fields[1] -cnotmatch '^[a-zA-Z0-9][a-zA-Z0-9_.-]+$' -or
        $script:GateContainerStates -cnotcontains $fields[2]) {
        $parsed = $false; break
      }
      # Docker's name filter is a pattern; only the container named exactly $name is this one.
      if ($fields[1] -ceq $name) { $rows.Add([pscustomobject]@{ Id = $fields[0]; Name = $fields[1]; State = $fields[2] }) }
    }
    if (-not $parsed) { $result.Reason = 'docker printed a record that does not parse'; $result; continue }
    if ($rows.Count -gt 1) { $result.Reason = 'docker listed more than one container by this exact name'; $result; continue }
    $result.Rows = $rows.ToArray()
    $result.Outcome = if ($rows.Count -eq 1) { 'Present' } else { 'Absent' }
    $result
  }
}

<#
  Decides from Read-GateContainers' results whether every container is gone: only when each was read and confirmed
  absent. A container that is present, whatever its state, or one whose read failed, keeps it from being gone; the
  detail names each, with only its validated id and state, or the fixed reason its read failed.
#>
function Get-GateContainersGone {
  param([object[]] $Reads)
  $reads = @($Reads)
  $detail = @(foreach ($read in $reads) {
      switch ($read.Outcome) {
        'Absent' { }
        'Present' { $row = $read.Rows[0]; "$($read.Name): present, id $($row.Id), state $($row.State)" }
        default { "$($read.Name): query failed, $($read.Reason)" }
      }
    })
  return [pscustomobject]@{ Gone = $reads.Count -gt 0 -and $detail.Count -eq 0; Detail = $detail -join '; ' }
}

<# Forgets $Stack once the gate stopped it. #>
function Unregister-GateStack {
  param([Parameter(Mandatory)] $Ledger, [Parameter(Mandatory)] $Stack)
  [void] $Ledger.Remove($Stack.RunId)
}

<# Returns the launches the gate still owns, each with its Stack and Identity. #>
function Get-GateOwnedLaunches {
  param([Parameter(Mandatory)] $Ledger)
  return @($Ledger.Values)
}

Export-ModuleMember -Function *
