#Requires -Version 7.7
# Launch the bounded runner's synthetic tests with an empty, private Windows profile.
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'This launcher requires Windows.' }
. (Join-Path $PSScriptRoot 'tests/fixtures/run-bounded-isolation.ps1')
$nonce = [guid]::NewGuid().ToString('N')
$stamp = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N')
$root = Join-Path $env:TEMP "grace-windows-hosted/results/$stamp"
New-Item -ItemType Directory -Path $root -ErrorAction Stop | Out-Null
$lease = [IO.File]::Open("$root/.active",'CreateNew','Write','None')
try {
    $settings = New-RunBoundedIsolatedEnvironment $root $nonce
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $root
    $info.Environment.Clear()
    foreach ($key in $settings.Keys) { $info.Environment[$key] = $settings[$key] }
    Assert-RunBoundedEnvironmentKeys @($info.Environment.Keys)
    foreach ($arg in '-NoProfile','-NonInteractive','-File',"$PSScriptRoot/tests/run-bounded.Tests.ps1",'-LaunchNonce',$nonce,'-ResultsFile',"$root/results.json") {
        $info.ArgumentList.Add($arg)
    }
    $child = [Diagnostics.Process]::Start($info)
    try {
        $child.WaitForExit()
        $code = $child.ExitCode
    } finally { $child.Dispose() }
    Write-Output "Synthetic results in $root"
    exit $code
} finally {
    $lease.Dispose()
    [IO.Directory]::SetLastWriteTimeUtc($root,[DateTime]::UtcNow)
}
