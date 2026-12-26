<#
.SYNOPSIS
Tests that Grace's test command is safe before dotnet and MSBuild start.

.DESCRIPTION
Runs scripts/dotnet-test.ps1 and validate.ps1 with a made-up .grace directory as the caller's temporary directory and a small
program named dotnet.exe first on PATH. That program records what it was given and runs no tests. The checks of
UserDirectoryIsolation.targets run the real MSBuild on a project whose VSTest target only prints the selected directory.

Everything it creates is in TestResults, in one directory that it removes. It never looks for a real .grace directory.
-ScriptsUnderTest and -TargetsUnderTest run the same checks against another revision's files.

.EXAMPLE
pwsh -NoProfile -File ./scripts/tests/dotnet-test.Tests.ps1
#>
[CmdletBinding()]
param(
    [string]$ScriptsUnderTest = (Split-Path $PSScriptRoot),
    [string]$TargetsUnderTest = (Join-Path $PSScriptRoot '../../src/Grace.CLI.Tests/UserDirectoryIsolation.targets')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $IsWindows) { throw 'These checks use a Windows stand-in for dotnet.' }

$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$scripts = [IO.Path]::GetFullPath($ScriptsUnderTest)
$targets = [IO.Path]::GetFullPath($TargetsUnderTest)
$work = Join-Path $repository "TestResults/dt$([guid]::NewGuid().ToString('N').Substring(0, 6))"
$standIn = Join-Path $work 'bin'
$record = Join-Path $work 'record.txt'
$protected = Join-Path $work 'user/.grace'
$unsafeTemp = Join-Path $protected 'temp'
$realDotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$temporaryVariables = 'TMP', 'TEMP', 'TMPDIR'
$failures = [Collections.Generic.List[string]]::new()

# Records its arguments and settings, one per line. STANDIN_PROFILE makes it leave a profile behind, as a failed test run does.
$standInSource = @"
using System;
using System.IO;
using System.Collections.Generic;
public static class StandIn {
    public static int Main(string[] args) {
        var lines = new List<string>();
        foreach (var arg in args) lines.Add("arg=" + arg);
        foreach (var name in new[] { "TMP", "TEMP", "TMPDIR", "GRACE_TEST_TEMPORARY_DIRECTORY", "MSBUILDDISABLENODEREUSE" })
            lines.Add(name + "=" + Environment.GetEnvironmentVariable(name));
        var temporary = Environment.GetEnvironmentVariable("TMP");
        lines.Add("empty=" + (Directory.Exists(temporary) && Directory.GetFileSystemEntries(temporary).Length == 0));
        var record = Environment.GetEnvironmentVariable("STANDIN_RECORD");
        if (File.Exists(record)) File.Move(record, record + ".first");
        File.WriteAllLines(record, lines);
        if (Environment.GetEnvironmentVariable("STANDIN_PROFILE") == "1")
            Directory.CreateDirectory(Path.Combine(temporary, "grace-tests-user-" + Guid.NewGuid().ToString("N")));
        else File.WriteAllText(Path.Combine(temporary, "leftover.txt"), "left behind");
        return int.Parse(Environment.GetEnvironmentVariable("STANDIN_EXIT") ?? "0");
    }
}
"@

# Runs one check and keeps going after a failure, so one run reports every failure.
function Test-Case([string]$Name, [scriptblock]$Check) {
    try {
        & $Check
        Write-Host "PASS  $Name"
    } catch {
        $failures.Add($Name)
        Write-Host "FAIL  ${Name}: $($_.Exception.Message)"
    }
}

function Assert-Equal($Actual, $Expected, [string]$What) {
    if ("$Actual" -cne "$Expected") { throw "$What was '$Actual', not '$Expected'." }
}

function Assert-Outside([string]$Path, [string]$What) {
    if (-not $Path) { throw "$What is empty." }
    if ([IO.Path]::GetFullPath($Path).StartsWith($protected, [StringComparison]::OrdinalIgnoreCase)) { throw "$What is in the protected directory: $Path" }
}

# Reads what the stand-in recorded, or fails when it never started.
function Read-Record {
    if (-not (Test-Path -LiteralPath $record)) { throw 'dotnet was not started.' }
    $lines = Get-Content -LiteralPath $record
    $settings = @{ Arguments = @($lines | Where-Object { $_.StartsWith('arg=') } | ForEach-Object { $_.Substring(4) }) }
    $lines | Where-Object { -not $_.StartsWith('arg=') } | ForEach-Object { $name, $value = $_ -split '=', 2; $settings[$name] = $value }
    $settings
}

# Runs a script in a new pwsh, from the repository, with the stand-in on PATH and the made-up temporary directory.
function Invoke-Script([string]$Script, [string[]]$Arguments, [hashtable]$Settings = @{}) {
    Remove-Item -LiteralPath $record, "$record.first" -ErrorAction Ignore
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    $info.WorkingDirectory = $repository
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    foreach ($argument in @('-NoProfile', '-NonInteractive', '-File', $Script) + $Arguments) { $info.ArgumentList.Add($argument) }
    foreach ($name in $temporaryVariables) { $info.Environment[$name] = $unsafeTemp }
    $info.Environment['PATH'] = "$standIn;$env:PATH"
    $info.Environment['STANDIN_RECORD'] = $record
    foreach ($name in $Settings.Keys) { $info.Environment[$name] = $Settings[$name] }
    $process = [Diagnostics.Process]::Start($info)
    $errors = $process.StandardError.ReadToEndAsync()
    $output = $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    [pscustomobject]@{ Exit = $process.ExitCode; Output = $output + $errors.Result }
}

# Runs the VSTest target of the synthetic project with the real MSBuild.
function Invoke-Target([hashtable]$Settings) {
    $info = [Diagnostics.ProcessStartInfo]::new($realDotnet)
    $info.WorkingDirectory = $work
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    foreach ($argument in 'msbuild', (Join-Path $work 'synthetic.proj'), '-t:VSTest', '-nologo', '-v:minimal', '-nodeReuse:false') { $info.ArgumentList.Add($argument) }
    $info.Environment['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    $info.Environment.Remove('GRACE_TEST_TEMPORARY_DIRECTORY') | Out-Null
    foreach ($name in $Settings.Keys) { $info.Environment[$name] = $Settings[$name] }
    $process = [Diagnostics.Process]::Start($info)
    $errors = $process.StandardError.ReadToEndAsync()
    $output = $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    [pscustomobject]@{ Exit = $process.ExitCode; Output = $output + $errors.Result }
}

New-Item -ItemType Directory -Path $standIn, $unsafeTemp | Out-Null
try {
    # Windows PowerShell can write a program without a project or a restore.
    Set-Content -LiteralPath (Join-Path $work 'StandIn.cs') -Value $standInSource
    & "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -Command "Add-Type -Path '$work/StandIn.cs' -OutputAssembly '$standIn/dotnet.exe' -OutputType ConsoleApplication"
    if (-not (Test-Path -LiteralPath "$standIn/dotnet.exe")) { throw 'Could not build the stand-in.' }

    Set-Content -LiteralPath (Join-Path $work 'synthetic.proj') -Value @"
<Project>
  <Import Project="$targets" />
  <Target Name="VSTest"><Message Importance="high" Text="SELECTED=`$(VSTestCLIRunSettings)" /></Target>
</Project>
"@

    $launcher = Join-Path $scripts 'dotnet-test.ps1'
    $awkward = @('src/A B.fsproj', '-c', 'Release', '--no-build', '-p:Name=Value', '--filter', 'A~B|C!=D&E', '--logger', 'trx;LogFileName=x.trx', '--', 'RunConfiguration.TreatNoTestsAsError=true')

    Test-Case 'dotnet gets a new, empty temporary directory outside the protected one' {
        $run = Invoke-Script $launcher @('x.fsproj')
        $seen = Read-Record
        Assert-Equal $run.Exit 0 'The exit code'
        foreach ($name in $temporaryVariables + 'GRACE_TEST_TEMPORARY_DIRECTORY') {
            Assert-Outside $seen[$name] $name
            Assert-Equal $seen[$name] $seen.TMP $name
        }
        Assert-Equal $seen.empty 'True' 'Whether the temporary directory was empty'
        Assert-Equal $seen.MSBUILDDISABLENODEREUSE '1' 'MSBUILDDISABLENODEREUSE'
        if (Test-Path -LiteralPath $seen.TMP) { throw "The run left $($seen.TMP) behind." }
        $null = Invoke-Script $launcher @('x.fsproj')
        if ((Read-Record).TMP -ceq $seen.TMP) { throw 'Two runs used the same directory.' }
    }

    Test-Case 'arguments reach dotnet test unchanged from the command line' {
        $null = Invoke-Script $launcher $awkward
        Assert-Equal ((Read-Record).Arguments -join "`n") ((@('test') + $awkward) -join "`n") 'The command'
    }

    Test-Case 'a calling script keeps its arguments, exit code and environment' {
        $caller = Join-Path $work 'caller.ps1'
        # Written the way validate.ps1, validate-windows-hosted.ps1 and validate.yml call it.
        Set-Content -LiteralPath $caller -Value @"
`$ErrorActionPreference = 'Stop'
Remove-Item Env:TMPDIR
`$before = (Get-ChildItem Env: | ForEach-Object { "`$(`$_.Name)=`$(`$_.Value)" }) -join "``n"
`$rest = @('--filter', 'A|B', '--', 'RunConfiguration.TreatNoTestsAsError=true')
& '$launcher' ('src/A B.fsproj') -c Release --no-build -p:Name=Value ``
    --logger "trx;LogFileName=x.trx" @rest | Out-Host
`$code = `$LASTEXITCODE
if (`$before -cne ((Get-ChildItem Env: | ForEach-Object { "`$(`$_.Name)=`$(`$_.Value)" }) -join "``n")) { exit 99 }
if (`$code -ne 7) { exit `$code }
# A '--' written in the call itself, after a property, and a script path among the caller's own arguments.
& '$launcher' x.fsproj -p:Other=1 '--' RunConfiguration.X=Y | Out-Null
exit `$LASTEXITCODE
"@
        $run = Invoke-Script $caller @($launcher, 'not-for-dotnet') @{ STANDIN_EXIT = '7' }
        Assert-Equal $run.Exit 7 'The exit code'
        $expected = 'test', 'src/A B.fsproj', '-c', 'Release', '--no-build', '-p:Name=Value', '--logger', 'trx;LogFileName=x.trx', '--filter', 'A|B', '--', 'RunConfiguration.TreatNoTestsAsError=true'
        Assert-Equal ((Get-Content -LiteralPath "$record.first" | Where-Object { $_.StartsWith('arg=') } | ForEach-Object { $_.Substring(4) }) -join "`n") ($expected -join "`n") 'The first command'
        Assert-Equal ((Read-Record).Arguments -join "`n") ("test`nx.fsproj`n-p:Other=1`n--`nRunConfiguration.X=Y") 'The second command'
    }

    Test-Case 'a profile that a test run kept is not deleted' {
        $run = Invoke-Script $launcher @('x.fsproj') @{ STANDIN_PROFILE = '1'; STANDIN_EXIT = '1' }
        $seen = Read-Record
        Assert-Equal $run.Exit 1 'The exit code'
        Assert-Equal @(Get-ChildItem -LiteralPath $seen.TMP -Filter 'grace-tests-user-*').Count 1 'The number of kept profiles'
        Remove-Item -LiteralPath $seen.TMP -Recurse
    }

    foreach ($place in 'a .grace directory', 'a short name', 'a link') {
        Test-Case "a checkout reached through $place is refused before anything is created" {
            $parent = Join-Path $work "refused-$([guid]::NewGuid().ToString('N').Substring(0, 4))"
            $name = switch ($place) { 'a .grace directory' { '.GRACE' } 'a short name' { 'GRACE~1' } default { 'linked' } }
            $actual = Join-Path $parent $(if ($place -eq 'a link') { 'actual' } else { $name })
            New-Item -ItemType Directory -Path (Join-Path $actual 'scripts') | Out-Null
            Copy-Item -Path (Join-Path $scripts '*.ps1') -Destination (Join-Path $actual 'scripts')
            if ($place -eq 'a link') { New-Item -ItemType Junction -Path (Join-Path $parent $name) -Target $actual | Out-Null }
            $run = Invoke-Script (Join-Path $parent "$name/scripts/dotnet-test.ps1") @('x.fsproj')
            if ($run.Output -notmatch 'Refusing to run Grace tests') { throw "It did not refuse: $($run.Output)" }
            if ($run.Exit -eq 0 -or (Test-Path -LiteralPath $record)) { throw 'dotnet was started.' }
            if (Test-Path -LiteralPath (Join-Path $actual 'TestResults')) { throw 'It created TestResults.' }
        }
    }

    foreach ($mode in @('-Fast'), @('-Full'), @('-Full', '-Part', 'unit')) {
        Test-Case "validate.ps1 $mode gives dotnet a safe temporary directory" {
            $run = Invoke-Script (Join-Path $scripts 'validate.ps1') (@($mode) + '-SkipFormat', '-SkipBuild')
            $seen = Read-Record
            Assert-Equal $run.Exit 0 'The exit code'
            Assert-Equal $seen.Arguments[0] 'test' 'The dotnet command'
            Assert-Outside $seen.TMP 'TMP'
            Assert-Outside $seen.GRACE_TEST_TEMPORARY_DIRECTORY 'GRACE_TEST_TEMPORARY_DIRECTORY'
        }
    }

    Test-Case 'MSBuild refuses to start tests without the launcher' {
        $run = Invoke-Target @{ TMP = $unsafeTemp; TEMP = $unsafeTemp }
        if ($run.Exit -eq 0 -or $run.Output -match 'SELECTED=') { throw "It started the tests: $($run.Output.Trim())" }
        if ($run.Output -notmatch 'dotnet-test\.ps1') { throw "It did not name the launcher: $($run.Output.Trim())" }
    }

    Test-Case 'MSBuild selects the profile from the launcher directory and not from TMP' {
        $chosen = Join-Path $work 'chosen (a b)'
        # A real launcher sets both. They differ here to show which one MSBuild uses.
        $run = Invoke-Target @{ TMP = $unsafeTemp; TEMP = $unsafeTemp; GRACE_TEST_TEMPORARY_DIRECTORY = $chosen }
        $prefix = [regex]::Escape($chosen + '\grace-tests-user-')
        if ($run.Exit -ne 0 -or $run.Output -notmatch "GRACE_CLI_TESTS_USER_DIRECTORY=$prefix[0-9a-f]{32}\\\.grace\s*$") { throw "It selected: $($run.Output.Trim())" }
        if (Test-Path -LiteralPath $chosen) { throw 'Selecting a profile created a directory.' }
    }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}

if ($failures.Count -gt 0) {
    Write-Host "$($failures.Count) check(s) failed."
    exit 1
}
Write-Host 'All checks passed.'
