# Exercise the documented command with a synthetic dotnet.exe. Never resolve or launch the installed SDK.
#Requires -Version 7.6
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'These checks require Windows.' }
. (Join-Path $PSScriptRoot 'fixtures/run-bounded-isolation.ps1')
$root = [IO.Directory]::CreateTempSubdirectory('bounded-profile-').FullName
$environment = New-RunBoundedIsolatedEnvironment $root ([guid]::NewGuid().ToString('N'))
$runner = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../run-bounded.ps1'))
$fake = Join-Path $root 'dotnet.exe'

# Capture both streams privately and report only which check failed.
function Invoke-IsolatedProgram([string]$File, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.WorkingDirectory = $root
    $info.Environment.Clear()
    foreach ($key in $environment.Keys) { $info.Environment[$key] = $environment[$key] }
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $child = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if (-not $child.WaitForExit(30000)) {
            $child.Kill($true)
            throw 'Synthetic check timed out.'
        }
        @{ Code = $child.ExitCode; Out = $stdout.Result; Err = $stderr.Result }
    } finally { $child.Dispose() }
}

try {
    $source = Join-Path $root 'child.cs'
    @'
// Simulate a failed launch with misleading resource names on both streams.
class Child {
    // Return a distinctive failure even when the profile matches.
    static int Main() {
        System.Console.WriteLine("DebugLocal grace-cache started PRIVATE1256");
        System.Console.Error.WriteLine("grace-server stopped PRIVATE1256");
        return 17;
    }
}
'@ | Set-Content -LiteralPath $source
    $compiler = Join-Path $environment.SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    $build = Invoke-IsolatedProgram $compiler @('/nologo', "/out:$fake", $source)
    if ($build.Code -ne 0) { throw 'Synthetic child compilation failed.' }

    $expected = @(
        'Requested profile: DebugLocal'
        'Expected resources: grace-server, redis, azurite, cosmos'
        'Optional resource: grace-cache'
        'Resource startup and cleanup are unverified.'
    )
    # A failed isolated launch must still describe the request without claiming cleanup.
    $fakeShell = Join-Path $root 'pwsh.exe'
    Copy-Item -LiteralPath $fake -Destination $fakeShell
    $isolated = Invoke-IsolatedProgram (Join-Path $PSHOME 'pwsh.exe') @(
        '-NoProfile','-File',$runner,'-TimeoutSeconds','10','--',$fakeShell,
        '-NoProfile','-File','./scripts/start-debuglocal.ps1','-Isolated','-Validation'
    )
    if ($isolated.Code -ne 17 -or $isolated.Err -or $isolated.Out.Contains('PRIVATE1256') -or
        !$isolated.Out.Contains('Requested profile: isolated DebugLocal validation') -or
        !$isolated.Out.Contains('Expected resources: grace-server, redis, azurite, cosmos')) {
        throw 'Isolated failure lost its status, privacy or resource summary.'
    }
    foreach ($case in @(
        @{ Name = 'local'; Project = 'src/Grace.Aspire.AppHost'; Profile = 'DebugLocal'; Local = $true }
        @{ Name = 'project-file'; Project = '.\src\Grace.Aspire.AppHost\Grace.Aspire.AppHost.csproj'; Profile = 'DebugLocal'; Local = $true }
        @{ Name = 'other-profile'; Project = 'src/Grace.Aspire.AppHost'; Profile = 'PRIVATE1256'; Local = $false }
        @{ Name = 'other-project'; Project = 'src/PRIVATE1256'; Profile = 'DebugLocal'; Local = $false }
    )) {
        $result = Invoke-IsolatedProgram (Join-Path $PSHOME 'pwsh.exe') @(
            '-NoProfile', '-File', $runner, '-TimeoutSeconds', '10', '--', $fake,
            'run', '--project', $case.Project, '--launch-profile', $case.Profile
        )
        if ($result.Code -ne 17 -or $result.Err -or $result.Out.Contains('PRIVATE1256')) {
            throw "$($case.Name) failed exit or privacy check."
        }
        $summary = @($result.Out -split '\r?\n' | Where-Object { $_ -match 'profile|resource|grace-|redis|azurite|cosmos' })
        if ($case.Local) {
            if (($summary -join "`n") -cne ($expected -join "`n")) { throw 'Missing or incorrect DebugLocal resource summary.' }
        } elseif ($summary.Count) { throw "$($case.Name) reported unexpected resources." }
        Write-Output "$($case.Name) passed"
    }
} finally {
    # Only the unique directory created by this check belongs to us.
    [IO.Directory]::Delete($root, $true)
}
