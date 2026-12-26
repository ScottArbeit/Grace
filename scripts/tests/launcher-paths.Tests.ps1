<#
.SYNOPSIS
Checks the hosted and help launchers with only recording stand-ins on PATH.

.DESCRIPTION
Every checkout, temporary directory and junction belongs to this script. The Windows framework compiler builds a
stand-in named dotnet.exe. It records its settings, never loads an assembly, and stops the hosted script at build.
Pass -ScriptsUnderTest to check another revision's launchers.
#>
[CmdletBinding()]
param([string]$ScriptsUnderTest = (Split-Path $PSScriptRoot))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'These checks use Windows junctions and the Windows framework compiler.' }
$scripts = [IO.Path]::GetFullPath($ScriptsUnderTest)
$parent = & "$PSScriptRoot/../test-directory.ps1" -Path (Split-Path (Split-Path $PSScriptRoot))
$work = [IO.Path]::Combine($parent, "synthetic-$([guid]::NewGuid().ToString('N'))")
$bin = Join-Path $work 'bin'
$failures = [Collections.Generic.List[string]]::new()

# The git stand-in can change a path after the launcher first checked it.
$tools = @'
$tool = [IO.Path]::GetFileNameWithoutExtension($PSCommandPath)
"$tool $args|$env:HOME|$env:USERPROFILE|$env:DOTNET_CLI_HOME|$env:TMP|$env:TEMP|$env:TMPDIR" |
    Add-Content -LiteralPath "$env:CASE_ROOT/calls"
if ($tool -eq 'docker') { 'linux' }
elseif ($tool -eq 'gh') { 'synthetic/repository' }
elseif ($args -contains '--show-toplevel') { $env:CASE_ROOT }
elseif ($args -contains 'rev-parse') { 'a' * 40 }
elseif ($args -contains '--name-only') { 'src/Grace.CLI/Example.fs' }
elseif ($args -contains 'add') {
    $checkout = $args[[array]::IndexOf($args, '--detach') + 1]
    if ($env:SCENARIO -eq 'worktree') {
        New-Item -ItemType Junction -Path $checkout -Target "$env:CASE_ROOT/other" | Out-Null
        exit 0
    }
    $null = [IO.Directory]::CreateDirectory("$checkout/scripts")
    $null = [IO.Directory]::CreateDirectory("$checkout/src/Grace.Server.Tests")
    Set-Content -LiteralPath "$checkout/src/Grace.Server.Tests/Grace.Server.Tests.fsproj" -Value ''
    Set-Content -LiteralPath "$checkout/scripts/dotnet-test.ps1" -Value 'throw "Unexpected test attempt"'
    if ($env:SCENARIO -eq 'changed') {
        New-Item -ItemType Junction -Path "$checkout/TestResults" -Target "$env:CASE_ROOT/other" | Out-Null
    } elseif ($env:SCENARIO -eq 'profile') {
        if (-not $env:TMP.StartsWith("$env:CASE_ROOT\temp\")) { throw 'Expected a synthetic profile.' }
        Rename-Item -LiteralPath $env:TMP -NewName 'original'
        New-Item -ItemType Junction -Path $env:TMP -Target "$env:CASE_ROOT/other" | Out-Null
    }
}
exit 0
'@

$program = @'
using System;
using System.IO;
public class Recorder {
    static string Read(string name) { return Environment.GetEnvironmentVariable(name); }
    public static int Main(string[] args) {
        string root = Read("CASE_ROOT");
        string line = string.Join(" ", args);
        foreach (string key in new[] { "HOME", "USERPROFILE", "DOTNET_CLI_HOME", "TMP", "TEMP", "TMPDIR",
                "DOTNET_STARTUP_HOOKS", "GRACE_CLI_TESTS_OWNED_PROFILE", "GRACE_CLI_TESTS_USER_DIRECTORY",
                "GRACE_CLI_TESTS_REAL_PROFILE" }) line += "|" + Read(key);
        File.AppendAllText(Path.Combine(root, "dotnet"), line + "|" + Environment.CurrentDirectory + Environment.NewLine);
        if (args[0] == "build") {
            if (args[1].Contains("Grace.Server.Tests")) return 19;
            int output = Array.IndexOf(args, "--output");
            string bin = output < 0 ? Path.Combine(root, args[1], "bin/Release/net11.0") : args[output + 1];
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "grace.dll"), "");
            if (Read("SCENARIO") != "missing") File.WriteAllText(Path.Combine(bin, "Grace.CLI.Tests.dll"), "");
        } else {
            if (Read("SCENARIO") == "failed") {
                Console.WriteLine("Usage:\ngrace [options]");
                return 23;
            }
            Console.WriteLine(args.Length == 2 ? "Usage:\ngrace [options]\nCommands:\n  example" : "Usage:\ngrace example [options]");
        }
        return 0;
    }
}
'@

# Runs a fresh copy from a synthetic checkout, without access to programs on the caller's PATH.
function Invoke-Case([string]$Scenario, [switch]$HelpCheck) {
    $root = Join-Path $work $Scenario
    $temp = Join-Path $root 'temp'
    $hosted = Join-Path $temp 'grace-windows-hosted'
    $other = Join-Path $root 'other'
    foreach ($path in $temp, $other, "$root/caller", "$root/src/Grace.CLI.Tests") { $null = [IO.Directory]::CreateDirectory($path) }
    foreach ($file in 'test-directory.ps1', 'validate-windows-hosted.ps1', 'build-pr-evidence.ps1') {
        Copy-Item -LiteralPath "$scripts/$file" -Destination $root
    }
    Set-Content -LiteralPath "$root/src/Grace.CLI.Tests/UserDirectoryIsolation.fs" -Value ''
    switch ($Scenario) {
        { $_ -in 'unsafe', 'help-unsafe' } { $temp = Join-Path $root '.GRACE/scratch' }
        'root' { New-Item -ItemType Junction -Path $hosted -Target $other | Out-Null }
        'results' { New-Item -ItemType Junction -Path "$hosted/results" -Target $other -Force | Out-Null }
        'file' { Set-Content -LiteralPath $hosted -Value 'leave alone' }
    }
    $info = [Diagnostics.ProcessStartInfo]::new("$PSHOME/pwsh.exe")
    $info.WorkingDirectory = $root
    $info.RedirectStandardError = $info.RedirectStandardOutput = $true
    $command = if ($HelpCheck) {
        'build-pr-evidence.ps1', '-Check', 'help', '-Base', 'base', '-Head', 'head', '-OutputDirectory', "$root/output"
    } else { 'validate-windows-hosted.ps1', '-Sha', ('a' * 40), '-KeepWorktree' }
    foreach ($arg in @('-NoProfile', '-NonInteractive', '-File') + $command) { $info.ArgumentList.Add($arg) }
    $info.Environment['PATH'] = $bin
    $info.Environment['CASE_ROOT'] = $root
    $info.Environment['SCENARIO'] = $Scenario
    $info.Environment['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    foreach ($name in 'TMP', 'TEMP', 'TMPDIR') { $info.Environment[$name] = $temp }
    foreach ($name in 'HOME', 'USERPROFILE', 'DOTNET_CLI_HOME') { $info.Environment[$name] = "$root/caller" }
    $child = [Diagnostics.Process]::Start($info)
    $stderr = $child.StandardError.ReadToEndAsync()
    $output = $child.StandardOutput.ReadToEnd()
    $child.WaitForExit()
    $log = $output + $stderr.Result
    $calls = @(Get-Content -LiteralPath "$root/calls" -ErrorAction Ignore)
    $dotnet = @(Get-Content -LiteralPath "$root/dotnet" -ErrorAction Ignore)
    if ($HelpCheck) {
        $helps = @($dotnet -match ' --help\|')
        if ($Scenario -ne 'help') {
            $expected = $Scenario -eq 'failed' ? 1 : 0
            if ($helps.Count -ne $expected -or $child.ExitCode -eq 0 -or (Test-Path -LiteralPath "$root/output/build-help.json")) {
                throw "Unexpected help calls or success for $Scenario ($($helps.Count)). $log"
            }
            if ($Scenario -eq 'help-unsafe') {
                if ($dotnet.Count -or $log -notmatch 'Refusing to run Grace tests') { throw "Did not refuse before building. $log" }
            } elseif ($dotnet.Count -eq 0) { throw "The synthetic build never ran. $log" }
            return
        }
        if ($child.ExitCode -ne 0 -or $helps.Count -ne 4) { throw "Expected two levels of help on each revision. $log" }
        $report = Get-Content -LiteralPath "$root/output/build-help.json" -Raw | ConvertFrom-Json
        if ($report.commandsWithHelp -ne 2) { throw "Wrong help count. $log" }
        $seen = @()
        foreach ($line in $helps) {
            $fields = $line.Split('|')
            $owned = $fields[8]
            if ($fields[0].EndsWith(' example --help')) {
                if ($owned -ne $seen[-1]) { throw 'The nested command lost its profile.' }
            } else {
                if ($owned -in $seen) { throw 'Both revisions used the same profile.' }
                $seen += $owned
            }
            if (-not $owned.StartsWith("$temp\") -or $owned -notmatch '\\grace-tests-user-[a-f0-9]{32}$' -or
                $fields[7] -ne ([IO.Path]::Combine((Split-Path $fields[0]), 'Grace.CLI.Tests.dll')) -or
                $fields[9] -ne "$owned\.grace" -or -not $fields[10] -or $fields[11] -ne "$owned\t" -or
                @($fields[4..6] -ne "$owned\t").Count) { throw "Missing help redirect. $line" }
        }
    } elseif ($Scenario -eq 'safe') {
        if ($dotnet.Count -ne 1 -or $log -notmatch 'build failed with exit code 19') { throw "Expected the recording build. $log" }
        foreach ($line in $calls + $dotnet) {
            $fields = $line.Split('|')
            if (-not $fields[1].StartsWith("$hosted\") -or @($fields[1..3] -ne $fields[1]).Count -or
                @($fields[4..6] -ne "$($fields[1])\t").Count -or -not [IO.Directory]::Exists($fields[4])) {
                throw "Unredirected child. $line"
            }
        }
    } else {
        if ($Scenario -in 'worktree', 'changed', 'profile') {
            if (-not ($calls -match 'worktree add')) { throw "The stand-in did not create the junction. $log" }
            if ($Scenario -eq 'profile' -and $calls[-1] -notmatch 'worktree add') { throw 'Started another program with the linked profile.' }
        } elseif ($calls.Count) { throw "Started $($calls[0])" }
        if ($dotnet.Count -or $child.ExitCode -eq 0 -or $log -notmatch 'Refusing to run Grace tests' -or
            [IO.Directory]::GetFileSystemEntries($other).Length) { throw "Did not refuse safely. Exit $($child.ExitCode), builds $($dotnet.Count). $log" }
    }
}

New-Item -ItemType Directory -Path $work | Out-Null
try {
    $null = [IO.Directory]::CreateDirectory($bin)
    foreach ($name in 'git', 'gh', 'docker') { Set-Content -LiteralPath "$bin/$name.ps1" -Value $tools }
    Set-Content -LiteralPath "$work/Recorder.cs" -Value $program
    $compiler = [Diagnostics.ProcessStartInfo]::new("$env:SystemRoot/Microsoft.NET/Framework64/v4.0.30319/csc.exe")
    foreach ($name in 'TMP', 'TEMP', 'TMPDIR') { $compiler.Environment[$name] = $work }
    foreach ($arg in '/nologo', "/out:$bin\dotnet.exe", "$work\Recorder.cs") { $compiler.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($compiler)
    $process.WaitForExit()
    if ($process.ExitCode) { throw 'Could not compile the stand-in.' }
    foreach ($case in 'unsafe', 'root', 'results', 'file', 'worktree', 'changed', 'profile', 'safe', 'help', 'help-unsafe', 'missing', 'failed') {
        try {
            Invoke-Case $case -HelpCheck:($case -in 'help', 'help-unsafe', 'missing', 'failed')
            Write-Host "PASS $case"
        } catch {
            $failures.Add($case)
            Write-Host "FAIL $case. $($_.Exception.Message)"
        }
    }
} finally {
    if ((Split-Path $work) -eq $parent -and (Split-Path $work -Leaf) -match '^synthetic-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
if ($failures.Count) { throw "Failed checks: $failures" }
