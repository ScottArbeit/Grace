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

<# Reads a file's bytes, sharing it with any process that has it open for writing or deleting. #>
function Read-GateFileBytes {
  param([Parameter(Mandatory)][string] $Path)
  $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
  try {
    $memory = [IO.MemoryStream]::new()
    $stream.CopyTo($memory)
    return , $memory.ToArray()
  } finally {
    $stream.Dispose()
  }
}

<#
  Records each of $Path's files as it is now: its length and the SHA-256 of its bytes. The gate takes this before it
  launches anything, so what a file holds beyond what it held then is this run's, whatever the clock or a file's write
  time says. A file it can't read isn't recorded, so all of it counts as this run's.
#>
function New-GateFileSnapshot {
  param([AllowEmptyCollection()][string[]] $Path)
  $snapshot = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
  foreach ($file in $Path) {
    try { $bytes = Read-GateFileBytes -Path $file } catch { continue }
    $snapshot[$file] = [pscustomobject]@{ Length = $bytes.Length; Hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) }
  }
  return , $snapshot
}

<#
  Returns where this run's bytes begin in $Bytes: past the bytes $Record says the file held before the run, when the
  file still starts with exactly those bytes, or 0 when the file is new or was rewritten.
#>
function Get-GateNewBytesStart {
  param([Parameter(Mandatory)][AllowEmptyCollection()][byte[]] $Bytes, $Record)
  if ($null -eq $Record -or $Bytes.Length -lt $Record.Length) { return 0 }
  $sha = [Security.Cryptography.SHA256]::Create()
  try { $prefix = [Convert]::ToHexString($sha.ComputeHash($Bytes, 0, $Record.Length)) } finally { $sha.Dispose() }
  if ($prefix -ceq $Record.Hash) { return $Record.Length }
  return 0
}

<#
  Returns each of $Path's files that holds one of $Secrets, as UTF-8 or UTF-16 bytes, and each file it couldn't read,
  marked "(unreadable)", since the gate can't show that file holds none. With -Before, a file only counts when a secret
  ends in what it holds beyond what the snapshot recorded. It names files only, never a secret or an error's text. It
  reads files that running processes still have open for writing. A file that is gone by the time it is read holds
  nothing.
#>
function Find-GateFilesHoldingSecrets {
  param([AllowEmptyCollection()][string[]] $Path, [AllowEmptyCollection()][string[]] $Secrets, $Before)
  $wanted = @($Secrets | Where-Object { -not [string]::IsNullOrEmpty($_) })
  $found = [Collections.Generic.List[string]]::new()
  if ($wanted.Count -eq 0) { return $found.ToArray() }
  # Latin-1 maps each byte to one character, so an ordinal search of this text is a search of the bytes.
  $needles = @(foreach ($secret in $wanted) { foreach ($encoding in [Text.Encoding]::UTF8, [Text.Encoding]::Unicode) { [Text.Encoding]::Latin1.GetString($encoding.GetBytes($secret)) } })
  foreach ($file in $Path) {
    try {
      $bytes = Read-GateFileBytes -Path $file
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
      continue
    } catch {
      if ($_.Exception.InnerException -is [IO.FileNotFoundException] -or $_.Exception.InnerException -is [IO.DirectoryNotFoundException]) { continue }
      $found.Add("$file (unreadable)")
      continue
    }
    $record = $null
    if ($null -ne $Before) { [void] $Before.TryGetValue($file, [ref] $record) }
    $newFrom = Get-GateNewBytesStart -Bytes $bytes -Record $record
    $text = [Text.Encoding]::Latin1.GetString($bytes)
    $holds = $false
    foreach ($needle in $needles) {
      # A secret that ends past $newFrom was written, at least in part, by this run.
      $from = [Math]::Max(0, $newFrom - $needle.Length + 1)
      if ($from -le $text.Length -and $text.IndexOf($needle, $from, [StringComparison]::Ordinal) -ge 0) { $holds = $true }
    }
    if ($holds) { $found.Add($file) }
  }
  return $found.ToArray()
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
