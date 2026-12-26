[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Checks how start-debuglocal.ps1 (without -Isolated) and start-debugazure.ps1 launch the AppHost, and how long
# start-debuglocal.ps1 waits for Grace.Server. Each script runs as a copy in a temporary folder whose path contains
# spaces, with a stand-in `dotnet` that records its arguments and exits, so nothing here builds Grace or starts Aspire,
# a server, or a cloud resource. The scripts' readiness requests go only to a loopback port with no listener.
# The wait runs against a synthetic clock. Windows only: start-debugazure.ps1 is, and the stand-in is a .cmd file.

if (-not $IsWindows) { Write-Output 'SKIPPED: these checks run only on Windows.'; return }

$script:failures = [Collections.Generic.List[string]]::new()
$scripts = Join-Path $PSScriptRoot '..'
$pwsh = (Get-Process -Id $PID).Path
$scratch = Join-Path ([IO.Path]::GetTempPath()) "grace-1780-launch-$([guid]::NewGuid().ToString('N'))"

<# Records and prints one check's result. #>
function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  if ($Condition) { Write-Output "PASS: $Case" } else { $script:failures.Add("$Case $Detail"); Write-Output "FAIL: $Case $Detail" }
}

<# Returns a loopback port nothing listens on now. #>
function Get-UnusedPort {
  $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
  $listener.Start()
  try { return $listener.LocalEndpoint.Port } finally { $listener.Stop() }
}

<#
  Runs a copy of a launch script from a clone path that contains spaces, with the stand-in dotnet first on PATH.
  Returns the script's exit code, its output, and the arguments of each `dotnet run`.
#>
function Invoke-LaunchCopy([string] $ScriptName, [string[]] $Arguments) {
  $root = Join-Path $scratch "$([IO.Path]::GetFileNameWithoutExtension($ScriptName)) clone with spaces"
  $bin = Join-Path $scratch 'bin'
  $record = Join-Path $scratch "$ScriptName.jsonl"
  $project = Join-Path $root 'src\Grace.Aspire.AppHost\Grace.Aspire.AppHost.csproj'
  $settings = Join-Path $root 'src\Grace.Aspire.AppHost\Properties\launchSettings.json'
  $null = New-Item -ItemType Directory -Force -Path $bin, (Join-Path $root 'scripts'), (Split-Path $settings)
  Copy-Item -LiteralPath (Join-Path $scripts $ScriptName) -Destination (Join-Path $root 'scripts')
  Set-Content -LiteralPath $project -Value '<Project />'
  Set-Content -LiteralPath $settings -Value '{ "profiles": {} }'
  Set-Content -LiteralPath (Join-Path $bin 'record.ps1') -Value @'
ConvertTo-Json -Compress -InputObject @($args) | Add-Content -LiteralPath $env:GRACE_1780_RECORD
exit $(if ($args[0] -eq 'run') { 7 } else { 0 })
'@
  Set-Content -LiteralPath (Join-Path $bin 'dotnet.cmd') -Value "@""$pwsh"" -NoProfile -NonInteractive -File ""%~dp0record.ps1"" %*"

  $start = [Diagnostics.ProcessStartInfo]::new($pwsh)
  foreach ($argument in @('-NoProfile', '-NonInteractive', '-File', (Join-Path $root "scripts\$ScriptName")) + $Arguments) { $start.ArgumentList.Add($argument) }
  $start.RedirectStandardOutput = $true
  $start.RedirectStandardError = $true
  $start.Environment['PATH'] = "$bin;$env:PATH"
  $start.Environment['GRACE_1780_RECORD'] = $record
  $process = [Diagnostics.Process]::Start($start)
  try {
    $output = $process.StandardOutput.ReadToEndAsync()
    $errors = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(60000)) { $process.Kill($true); throw "$ScriptName did not exit within 60 seconds." }
    $runs = @(if (Test-Path -LiteralPath $record) { Get-Content -LiteralPath $record | ForEach-Object { , @($_ | ConvertFrom-Json) } | Where-Object { $_[0] -eq 'run' } })
    return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output.Result + $errors.Result; Runs = $runs; Project = $project }
  } finally { $process.Dispose() }
}

<# Checks that a launch passed exactly the expected arguments to one `dotnet run`, then reported that it exited. #>
function Assert-Launch([string] $Case, $Launch, [string[]] $Expected) {
  $received = @($Launch.Runs | ForEach-Object { ConvertTo-Json -Compress -InputObject @($_) })
  $want = ConvertTo-Json -Compress -InputObject $Expected
  Assert-That $Case ($received.Count -eq 1 -and $received[0] -ceq $want) "wanted: $want; received: $($received -join ' / '); output: $($Launch.Output)"
  Assert-That "$Case, and the script reports the early exit" ($Launch.ExitCode -ne 0 -and $Launch.Output -match 'exited (early )?with code 7') "exit $($Launch.ExitCode); output: $($Launch.Output)"
}

# Load only the wait function, so its clock, sleep, and health check can be replaced below.
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $scripts 'start-debuglocal.ps1'), [ref] $null, [ref] $null)
$wait = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Wait-ForGraceServer' }, $true))
if ($wait.Count -ne 1) { throw 'start-debuglocal.ps1 should define Wait-ForGraceServer once.' }

<#
  Runs the real Wait-ForGraceServer on a synthetic clock where each health check takes $ProbeSeconds. The server is
  healthy from $HealthyAfter seconds. Returns the wait's answer, the synthetic seconds it took, and the check count.
#>
function Invoke-SyntheticWait([int] $TimeoutSeconds, [double] $ProbeSeconds, [double] $HealthyAfter = [double]::PositiveInfinity, $AppHost = $null) {
  $clock = @{ Seconds = 0.0; Probes = 0 }
  function Get-Date([switch] $AsUTC) { [datetime]::new(2026, 12, 25, 0, 0, 0, [DateTimeKind]::Utc).AddSeconds($clock.Seconds) }
  function Start-Sleep([int] $Milliseconds) { $clock.Seconds += $Milliseconds / 1000 }
  function Write-Detail { }
  function Test-GraceHealth([string] $HealthUrl) {
    if (++$clock.Probes -gt 1000) { throw 'The wait did not end.' }
    $clock.Seconds += $ProbeSeconds
    $clock.Seconds -ge $HealthyAfter
  }
  . ([scriptblock]::Create($wait[0].Extent.Text))
  $healthy = Wait-ForGraceServer -HealthUrl 'http://synthetic.invalid/healthz' -TimeoutSeconds $TimeoutSeconds -DelayMilliseconds 1000 -AppHostProcess $AppHost
  return [pscustomobject]@{ Healthy = $healthy; Seconds = $clock.Seconds; Probes = $clock.Probes }
}

$savedLocation = Get-Location
try {
  $null = New-Item -ItemType Directory -Path $scratch
  $uri = "http://127.0.0.1:$(Get-UnusedPort)"

  $local = Invoke-LaunchCopy 'start-debuglocal.ps1' @('-GraceServerUri', $uri, '-SkipAuthProbe', '-NoTokenBootstrap', '-NoBuild', '-LaunchProfile', 'Debug Local')
  Assert-Launch 'start-debuglocal.ps1 passes a project path and a profile with spaces whole' $local @('run', '--project', $local.Project, '--launch-profile', 'Debug Local', '--no-build')

  $azure = Invoke-LaunchCopy 'start-debugazure.ps1' @('-GraceServerUri', $uri)
  Assert-Launch 'start-debugazure.ps1 passes a project path with spaces whole' $azure @('run', '--project', $azure.Project, '--launch-profile', 'DebugAzure')

  # A check may start just before the deadline, so the wait may end one 2-second check and one 1-second pause late.
  foreach ($probeSeconds in 0, 0.7, 2) {
    $result = Invoke-SyntheticWait -TimeoutSeconds 30 -ProbeSeconds $probeSeconds
    Assert-That "a 30-second wait ends on time when each check takes $probeSeconds s" (-not $result.Healthy -and $result.Seconds -ge 30 -and $result.Seconds -le 33) "healthy: $($result.Healthy); took $($result.Seconds) s"
  }

  $late = Invoke-SyntheticWait -TimeoutSeconds 30 -ProbeSeconds 2 -HealthyAfter 25
  Assert-That 'a server that becomes healthy before the deadline is accepted' ($late.Healthy -and $late.Seconds -lt 30) "healthy: $($late.Healthy); took $($late.Seconds) s"

  $child = Start-Process -FilePath $pwsh -ArgumentList '-NoProfile -NonInteractive -Command exit 7' -WindowStyle Hidden -PassThru
  $child.WaitForExit()
  $exited = Invoke-SyntheticWait -TimeoutSeconds 30 -ProbeSeconds 2 -AppHost $child
  Assert-That 'the wait stops at once when the AppHost has exited' (-not $exited.Healthy -and $exited.Probes -eq 1) "healthy: $($exited.Healthy); checks: $($exited.Probes)"
} finally {
  Set-Location $savedLocation
  if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}

if ($script:failures.Count -gt 0) { throw "$($script:failures.Count) launch check(s) failed." }
Write-Output 'All launch checks passed.'
