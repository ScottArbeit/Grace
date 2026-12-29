<#
.SYNOPSIS
Checks the hosted and help launchers with only recording stand-ins on PATH.

.DESCRIPTION
Every checkout, temporary directory and junction belongs to this script. The Windows framework compiler builds a
stand-in named dotnet.exe. It records its settings and never loads an assembly. Only the success case runs a
stand-in test launcher that writes a synthetic TRX. The interruption cases use the real launcher and a recorder
that sends Ctrl+C only on a private console shared with the test's own pwsh.
The default cases check launcher reporting and direct recorder exit. They do not test delivery to descendants.
Pass -DetachedChild to run only interrupt with another recorder on a separate console. The test stops
a surviving recorder and reports failure. Exit 130 alone does not establish descendant cleanup.
Pass -ScriptsUnderTest to check another revision's launchers.
Pass -IgnoreCtrlC to run only the interruption cases with a recorder that ignores Ctrl+C. A launcher may
stop the recorder itself. If it survives ten seconds, the test stops it, verifies its exit and reports failure.
#>
[CmdletBinding()]
param([string]$ScriptsUnderTest = (Split-Path $PSScriptRoot), [switch]$IgnoreCtrlC, [switch]$DetachedChild)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'These checks use Windows junctions and the Windows framework compiler.' }
if ($DetachedChild -and $IgnoreCtrlC) { throw 'Run the interruption probes separately.' }
$scripts = [IO.Path]::GetFullPath($ScriptsUnderTest)
$parent = & "$PSScriptRoot/../test-directory.ps1" -Path (Split-Path (Split-Path $PSScriptRoot))
$work = [IO.Path]::Combine($parent, "synthetic-$([guid]::NewGuid().ToString('N'))")
$bin = Join-Path $work 'bin'
$failures = [Collections.Generic.List[string]]::new()
$arm64 = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [Runtime.InteropServices.Architecture]::Arm64

# The git stand-in can change a path after the launcher first checked it.
$tools = @'
$tool = [IO.Path]::GetFileNameWithoutExtension($PSCommandPath)
"$tool $args|$env:HOME|$env:USERPROFILE|$env:DOTNET_CLI_HOME|$env:TMP|$env:TEMP|$env:TMPDIR" |
    Add-Content -LiteralPath "$env:CASE_ROOT/calls"
if ($env:SCENARIO -in 'safe', 'success' -and -not [IO.Directory]::Exists($env:TMP)) { throw 'Missing temporary directory.' }
if ($tool -eq 'docker') { 'linux' }
elseif ($tool -eq 'gh') {
    if ($env:SCENARIO -eq 'replaced' -and $args -contains 'state=failure') {
        if (-not $env:USERPROFILE.StartsWith("$env:CASE_ROOT\temp\grace-windows-hosted\results\")) { throw 'Expected a synthetic home.' }
        Rename-Item -LiteralPath $env:USERPROFILE -NewName 'original'
        $null = [IO.Directory]::CreateDirectory($env:TMP)
        Set-Content -LiteralPath "$env:USERPROFILE/keep" -Value 'replacement'
    }
    'synthetic/repository'
}
elseif ($args -contains '--show-toplevel') { $env:CASE_ROOT }
elseif ($args -contains 'rev-parse') { 'a' * 40 }
elseif ($args -contains '--name-only') { 'src/Grace.CLI/Example.fs' }
elseif ($args -contains 'add') {
    $checkout = $args[[array]::IndexOf($args, '--detach') + 1]
    if (-not $env:USERPROFILE.StartsWith("$env:CASE_ROOT\temp\grace-windows-hosted\results\")) {
        throw 'Expected a synthetic home.'
    }
    $packages = [IO.Directory]::CreateDirectory("$env:USERPROFILE/.nuget/packages")
    Set-Content -LiteralPath "$packages/copy" -Value 'package'
    Set-Content -LiteralPath "$env:USERPROFILE/../evidence" -Value 'keep'
    if ($env:SCENARIO -eq 'worktree') {
        New-Item -ItemType Junction -Path $checkout -Target "$env:CASE_ROOT/other" | Out-Null
        exit 0
    }
    $null = [IO.Directory]::CreateDirectory("$checkout/scripts")
    $null = [IO.Directory]::CreateDirectory("$checkout/src/Grace.Server.Tests")
    Set-Content -LiteralPath "$checkout/src/Grace.Server.Tests/Grace.Server.Tests.fsproj" -Value ''
    Set-Content -LiteralPath "$checkout/scripts/dotnet-test.ps1" -Value 'throw "Unexpected test attempt"'
    if ($env:SCENARIO -eq 'success') {
        Copy-Item -LiteralPath "$env:CASE_ROOT/write-trx.ps1" -Destination "$checkout/scripts/dotnet-test.ps1"
    } elseif ($env:SCENARIO -eq 'hosted-interrupt') {
        Get-ChildItem -LiteralPath "$env:CASE_ROOT/scripts" -File | Copy-Item -Destination "$checkout/scripts"
    } elseif ($env:SCENARIO -eq 'linked-cache') {
        Set-Content -LiteralPath "$env:CASE_ROOT/other/keep" -Value 'outside'
        New-Item -ItemType Junction -Path "$packages/linked" -Target "$env:CASE_ROOT/other" | Out-Null
    } elseif ($env:SCENARIO -eq 'changed') {
        New-Item -ItemType Junction -Path "$checkout/TestResults" -Target "$env:CASE_ROOT/other" | Out-Null
    } elseif ($env:SCENARIO -eq 'home') {
        Rename-Item -LiteralPath $env:USERPROFILE -NewName 'original'
        New-Item -ItemType Junction -Path $env:USERPROFILE -Target "$env:CASE_ROOT/other" | Out-Null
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
using System.Runtime.InteropServices;
public class Recorder {
    [DllImport("kernel32.dll")] static extern uint GetConsoleProcessList([Out] uint[] ids, uint size);
    [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    static string Read(string name) { return Environment.GetEnvironmentVariable(name); }
    // Interrupt after selection, with and without a profile on disk. Never signal the caller's console.
    static int Interrupt(string root) {
        string temp = Read("TMP");
        if (!temp.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase)) return 20;
        string records = Path.Combine(temp, "grace-tests-cleanup-" + Guid.ParseExact(Read("GRACE_TEST_CLEANUP_ID"), "N").ToString("N"));
        string name = "grace-tests-user-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(@"\\?\" + records);
        string record = Path.Combine(records, name);
        File.WriteAllText(@"\\?\" + record, "selected\n");
        if (Read("SCENARIO") == "interrupt") {
            Directory.CreateDirectory(@"\\?\" + Path.Combine(temp, name));
            File.AppendAllText(@"\\?\" + record, "created\n");
        }
        // Wait for the descendant to log its identity before checking the sender console.
        if (Read("DETACHED_CHILD") == "1") {
            var start = new System.Diagnostics.ProcessStartInfo(typeof(Recorder).Assembly.Location, "detached");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            using (var child = System.Diagnostics.Process.Start(start)) {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(root, "ready"))) {
                    if (child.WaitForExit(25) || timer.ElapsedMilliseconds > 10000) return 25;
                }
            }
        }
        uint launcher = uint.Parse(File.ReadAllText(Path.Combine(root, "launcher")));
        uint self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        uint[] ids = new uint[2];
        if (GetConsoleProcessList(ids, 2) != 2 || Array.IndexOf(ids, launcher) < 0 || Array.IndexOf(ids, self) < 0) return 21;
        if (Read("IGNORE_CTRL_C") == "1") {
            if (!SetConsoleCtrlHandler(IntPtr.Zero, true)) return 24;
            File.WriteAllText(Path.Combine(root, "ignoring"), self.ToString());
        }
        File.WriteAllText(Path.Combine(root, "record"), record);
        if (!GenerateConsoleCtrlEvent(0, 0)) return 22;
        // Outlast both the launcher's 60-second timeout and the 10-second recorder grace period.
        System.Threading.Thread.Sleep(120000);
        return 23;
    }
    public static int Main(string[] args) {
        string root = Read("CASE_ROOT");
        using (var self = System.Diagnostics.Process.GetCurrentProcess()) {
            File.AppendAllText(Path.Combine(root, "recorders"),
                self.Id + "|" + self.StartTime.ToUniversalTime().Ticks + Environment.NewLine);
        }
        string line = string.Join(" ", args);
        foreach (string key in new[] { "HOME", "USERPROFILE", "DOTNET_CLI_HOME", "TMP", "TEMP", "TMPDIR",
                "DOTNET_STARTUP_HOOKS", "GRACE_CLI_TESTS_OWNED_PROFILE", "GRACE_CLI_TESTS_USER_DIRECTORY",
                "GRACE_CLI_TESTS_REAL_PROFILE" }) line += "|" + Read(key);
        File.AppendAllText(Path.Combine(root, "dotnet"), line + "|" + Environment.CurrentDirectory + Environment.NewLine);
        if (!Directory.Exists(Read("TMP"))) return 17;
        // Verify that the sender's console broadcast cannot reach this recorder.
        if (args[0] == "detached") {
            uint[] ids = new uint[1];
            if (GetConsoleProcessList(ids, 1) != 1 || ids[0] != System.Diagnostics.Process.GetCurrentProcess().Id) return 26;
            File.WriteAllText(Path.Combine(root, "ready"), ids[0].ToString());
            System.Threading.Thread.Sleep(30000);
            return 27;
        }
        if (args[0] == "test") return Interrupt(root);
        if (args[0] == "build") {
            if (args[1].Contains("Grace.Server.Tests")) {
                File.WriteAllText(Path.Combine(root, "build-certificate-setting"), Read("DOTNET_GENERATE_ASPNET_CERTIFICATE"));
                return Read("SCENARIO") == "success" || Read("SCENARIO") == "hosted-interrupt" ? 0 : 19;
            }
            int output = Array.IndexOf(args, "--output");
            string bin = output < 0 ? Path.Combine(root, args[1], "bin/Release/net11.0") : args[output + 1];
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "grace.dll"), "");
            if (Read("SCENARIO") != "missing") File.WriteAllText(Path.Combine(bin, "Grace.CLI.Tests.dll"), "");
        } else {
            File.AppendAllText(Path.Combine(root, "help-hosts"), typeof(Recorder).Assembly.Location + Environment.NewLine);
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
        'success' {
            Copy-Item -LiteralPath "$scripts/test-results.ps1" -Destination $root
            Set-Content -LiteralPath "$root/write-trx.ps1" -Value @'
$directory = $args[[array]::IndexOf($args, '--results-directory') + 1]
$name = $args[[array]::IndexOf($args, '--logger') + 1].Split('=')[-1]
Set-Content -LiteralPath "$env:CASE_ROOT/test-certificate-setting" -Value $env:DOTNET_GENERATE_ASPNET_CERTIFICATE
Set-Content -LiteralPath "$directory/$name" -Value '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results><UnitTestResult testName="synthetic" outcome="Passed"/></Results></TestRun>'
exit 0
'@
        }
        { $_ -in 'unsafe', 'help-unsafe' } { $temp = Join-Path $root '.GRACE/scratch' }
        'root' { New-Item -ItemType Junction -Path $hosted -Target $other | Out-Null }
        'results' { New-Item -ItemType Junction -Path "$hosted/results" -Target $other -Force | Out-Null }
        'file' { Set-Content -LiteralPath $hosted -Value 'leave alone' }
    }
    $interrupt = $Scenario -in 'interrupt', 'hosted-interrupt'
    if ($interrupt) {
        $null = [IO.Directory]::CreateDirectory("$root/scripts")
        foreach ($name in 'dotnet-test.ps1', 'test-directory.ps1') {
            Copy-Item -LiteralPath "$scripts/$name" -Destination "$root/scripts/$name"
        }
        # Also allow -ScriptsUnderTest to check a revision that predates interruption reporting.
        if ([IO.File]::Exists("$scripts/report-test-interruption.ps1")) {
            Copy-Item -LiteralPath "$scripts/report-test-interruption.ps1" -Destination $root
            Copy-Item -LiteralPath "$scripts/report-test-interruption.ps1" -Destination "$root/scripts"
        }
    }
    $info = [Diagnostics.ProcessStartInfo]::new("$PSHOME/pwsh.exe")
    $info.CreateNoWindow = $interrupt
    $info.WorkingDirectory = $root
    $info.RedirectStandardError = $info.RedirectStandardOutput = $true
    $command = if ($HelpCheck) {
        'build-pr-evidence.ps1', '-Check', 'help', '-Base', 'base', '-Head', 'head', '-OutputDirectory', "$root/output"
    } elseif ($Scenario -eq 'interrupt') { 'scripts/dotnet-test.ps1', 'example.fsproj' }
    else { 'validate-windows-hosted.ps1', '-Sha', ('a' * 40) }
    if (-not $HelpCheck -and -not $interrupt -and $Scenario -ne 'success') { $command += '-KeepWorktree' }
    $options = @('-NoProfile', '-NonInteractive')
    # A pwsh option with a value must not hide -File when Ctrl+C interrupts either launcher.
    if ($interrupt) { $options += '-ExecutionPolicy', (Get-ExecutionPolicy).ToString() }
    foreach ($arg in $options + '-File' + $command) { $info.ArgumentList.Add($arg) }
    $info.Environment['PATH'] = $bin
    if ($HelpCheck -and $arm64) {
        # Give each case its own installation so a missing host cannot fall through to an installed SDK.
        $sdk = Join-Path $root 'sdk'
        $x64 = $Scenario -eq 'help-x64' ? $sdk : (Join-Path $sdk 'x64')
        [void][IO.Directory]::CreateDirectory($x64)
        Copy-Item -LiteralPath "$bin/git.ps1" -Destination $sdk
        if ($x64 -ne $sdk) { Copy-Item -LiteralPath "$bin/dotnet.exe" -Destination $sdk }
        $runtime = Join-Path $x64 'shared/Microsoft.NETCore.App/11.0.1'
        [void][IO.Directory]::CreateDirectory($runtime)
        if ($Scenario -ne 'help-no-runtime') { [IO.File]::WriteAllText("$runtime/coreclr.dll", '') }
        if ($Scenario -ne 'help-no-host') {
            $source = $Scenario -eq 'help-wrong-host' ? "$bin/dotnet.exe" : "$bin/x64.exe"
            Copy-Item -LiteralPath $source -Destination "$x64/dotnet.exe"
        }
        $info.Environment['PATH'] = $sdk
    }
    $info.Environment['CASE_ROOT'] = $root
    $info.Environment['DETACHED_CHILD'] = $DetachedChild ? '1' : '0'
    $info.Environment['SCENARIO'] = $Scenario
    $info.Environment['IGNORE_CTRL_C'] = $IgnoreCtrlC ? '1' : '0'
    # Both interruption cases expect the local message with the cleanup records path.
    if ($interrupt) { [void]$info.Environment.Remove('GITHUB_ACTIONS') }
    $info.Environment['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = 'true'
    # The hosted runner must override even a caller that enables certificate generation.
    if (-not $HelpCheck) { $info.Environment['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'true' }
    foreach ($name in 'TMP', 'TEMP', 'TMPDIR') { $info.Environment[$name] = $temp }
    foreach ($name in 'HOME', 'USERPROFILE', 'DOTNET_CLI_HOME') { $info.Environment[$name] = "$root/caller" }
    $child = [Diagnostics.Process]::Start($info)
    if ($interrupt) { [IO.File]::WriteAllText("$root/launcher", "$($child.Id)") }
    $stderr = $child.StandardError.ReadToEndAsync()
    $stdout = $child.StandardOutput.ReadToEndAsync()
    if ($interrupt) {
        # PowerShell can wait for the recorder even after Ctrl+C. Start checking at the signal, not at launcher exit.
        $startup = [Diagnostics.Stopwatch]::StartNew()
        while (-not [IO.File]::Exists("$root/record") -and -not $child.WaitForExit(50)) {
            if ($startup.Elapsed.TotalSeconds -ge 60) {
                $child.Kill($true)
                if (-not $child.WaitForExit(10000)) { throw "Launcher cleanup failed in $Scenario." }
                throw "Recorder did not reach Ctrl+C in $Scenario."
            }
        }
        # Match creation time and our private executable before stopping a surviving recorder.
        $recorders = @(Get-Content -LiteralPath "$root/recorders")
        if (-not $recorders.Count) { throw 'No recorder reported its identity.' }
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        $survivors = [Collections.Generic.List[string]]::new()
        foreach ($entry in $recorders) {
            if ($entry -notmatch '^([0-9]+)\|([0-9]+)$') { throw 'Invalid recorder identity.' }
            try { $recorder = [Diagnostics.Process]::GetProcessById([int]$Matches[1]) }
            catch [ArgumentException] { continue } # The process has already exited.
            try {
                if ($recorder.HasExited) { continue }
                if ($recorder.StartTime.ToUniversalTime().Ticks -ne [long]$Matches[2]) { continue }
                if (-not $recorder.WaitForExit([Math]::Max(0, 10000 - [int]$deadline.ElapsedMilliseconds))) {
                    if ($recorder.MainModule.FileName -ne (Join-Path $bin 'dotnet.exe')) {
                        throw "Recorder cleanup refused for unverified process $($recorder.Id)."
                    }
                    $recorder.Kill()
                    if (-not $recorder.WaitForExit(10000)) { throw "Recorder cleanup failed for $($recorder.Id)." }
                    $survivors.Add("$($recorder.Id) (forced exit confirmed)")
                }
            } finally { $recorder.Dispose() }
        }
    }
    if (-not $child.WaitForExit(60000)) {
        $child.Kill($true)
        if (-not $child.WaitForExit(10000)) { throw "Launcher cleanup failed in $Scenario." }
        throw "Launcher timed out in $Scenario. Launcher exit confirmed."
    }
    if ($IgnoreCtrlC) {
        $ignored = [IO.File]::ReadAllText("$root/ignoring")
        if ($recorders[-1].Split('|')[0] -ne $ignored) { throw 'The test recorder did not register to ignore Ctrl+C.' }
        Write-Host "$Scenario recorder $ignored ignored Ctrl+C. Exit confirmed."
    }
    $output = $stdout.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    $log = $output + $stderr.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
    $calls = @(Get-Content -LiteralPath "$root/calls" -ErrorAction Ignore)
    $dotnet = @(Get-Content -LiteralPath "$root/dotnet" -ErrorAction Ignore)
    if ($interrupt) {
        if ($recorders.Count -ne $dotnet.Count) { throw 'Missing recorder identity.' }
        if (![IO.File]::Exists("$root/record")) { throw "The recorder did not start. $log" }
        $record = [IO.File]::ReadAllText("$root/record")
        $records = Split-Path $record
        $profilePath = Join-Path (Split-Path $records) (Split-Path $record -Leaf)
        $expected = $Scenario -eq 'interrupt' ? "selected`ncreated`n" : "selected`n"
        if (-not $record.StartsWith("$root\") -or [IO.File]::ReadAllText($record) -cne $expected -or
            [IO.Directory]::Exists($profilePath) -ne ($Scenario -eq 'interrupt')) { throw "Lost interruption evidence. $log" }
        if ($child.ExitCode -ne 130 -or $stderr.Result -notmatch 'interrupted' -or -not $stderr.Result.Contains($records) -or
            $log -match 'Test user directory cleanup:') { throw "Expected interruption and records path, exit $($child.ExitCode). $log" }
        if ($DetachedChild) {
            $descendant = [IO.File]::ReadAllText("$root/ready")
            if ($recorders.Count -ne 2 -or $recorders[1].Split('|')[0] -ne $descendant) { throw 'Missing detached recorder.' }
            Write-Host "Launcher exited 130 and retained records. Detached recorder PID $descendant."
        }
        if ($survivors.Count) { throw "Recorder survived interruption in $Scenario. Cleanup $survivors" }
        if ($Scenario -eq 'hosted-interrupt' -and ($calls -match 'worktree remove|state=(success|failure)' -or
            @($calls -match 'state=error').Count -ne 1 -or [IO.Directory]::Exists($dotnet[0].Split('|')[1]))) {
            throw "Expected one error status, retained worktree and removed home. $log"
        }
    } elseif ($HelpCheck) {
        $helps = @($dotnet -match ' --help\|')
        if ($Scenario -notin 'help', 'help-x64') {
            $expected = $Scenario -eq 'failed' ? 1 : 0
            if ($helps.Count -ne $expected -or $child.ExitCode -eq 0 -or (Test-Path -LiteralPath "$root/output/build-help.json")) {
                throw "Unexpected help calls or success for $Scenario ($($helps.Count)). $log"
            }
            if ($Scenario -eq 'help-unsafe') {
                if ($dotnet.Count -or $log -notmatch 'Refusing to run Grace tests') { throw "Did not refuse before building. $log" }
            } elseif ($dotnet.Count -eq 0) { throw "The synthetic build never ran. $log" }
            if ($Scenario -in 'help-no-host', 'help-wrong-host', 'help-no-runtime' -and $log -notmatch 'x64 dotnet') {
                throw "The failure did not identify the missing x64 host or runtime. $log"
            }
            return
        }
        if ($child.ExitCode -ne 0 -or $helps.Count -ne 4) { throw "Expected two levels of help on each revision. $log" }
        $expectedHost = Join-Path ($arm64 ? $x64 : $bin) 'dotnet.exe'
        $hosts = @(Get-Content -LiteralPath "$root/help-hosts")
        if ($hosts.Count -ne 4 -or @($hosts -ne $expectedHost).Count) { throw "Wrong help host. $hosts" }
        $report = Get-Content -LiteralPath "$root/output/build-help.json" -Raw | ConvertFrom-Json
        if ($report.commandsWithHelp -ne 2) { throw "Wrong help count. $log" }
        # On Windows the hook gets the original path from the OS, even with a synthetic USERPROFILE.
        $original = [Environment]::GetFolderPath('UserProfile', 'DoNotVerify')
        $seen = @()
        foreach ($line in $helps) {
            $fields = $line.Split('|')
            if (-not $original -or $fields[10] -cne $original) { throw 'Help received the wrong original profile.' }
            $owned = $fields[8]
            if ($fields[0].EndsWith(' example --help')) {
                if ($owned -ne $seen[-1]) { throw 'The nested command lost its profile.' }
            } else {
                if ($owned -in $seen) { throw 'Both revisions used the same profile.' }
                $seen += $owned
            }
            if (-not $owned.StartsWith("$temp\") -or $owned -notmatch '\\grace-tests-user-[a-f0-9]{32}$' -or
                $fields[7] -ne ([IO.Path]::Combine((Split-Path $fields[0]), 'Grace.CLI.Tests.dll')) -or
                $fields[9] -ne "$owned\.grace" -or $fields[11] -ne "$owned\t" -or
                @($fields[4..6] -ne "$owned\t").Count) { throw 'Missing help redirect.' }
        }
    } elseif ($Scenario -in 'safe', 'success', 'linked-cache', 'replaced') {
        if ($dotnet.Count -ne 1) { throw "Expected the recording build. $log" }
        if ((Get-Content -LiteralPath "$root/build-certificate-setting") -cne 'false') {
            throw 'The hosted build did not disable ASP.NET certificate generation.'
        }
        $runHome = $dotnet[0].Split('|')[1]
        foreach ($line in $calls + $dotnet) {
            $fields = $line.Split('|')
            if (-not $runHome.StartsWith("$hosted\results\") -or @($fields[1..3] -ne $runHome).Count -or
                @($fields[4..6] -ne "$runHome\t").Count) {
                throw "Unredirected child. $line"
            }
        }
        $results = Split-Path $runHome
        if ((Get-Content -LiteralPath "$results/evidence") -ne 'keep') { throw 'Lost sibling evidence.' }
        if ($Scenario -eq 'success') {
            if ((Get-Content -LiteralPath "$root/test-certificate-setting") -cne 'false') {
                throw 'The test launcher did not inherit disabled ASP.NET certificate generation.'
            }
            $trx = [IO.Directory]::GetFiles($results, '*.trx')
            if ($child.ExitCode -or $log -notmatch 'Posted windows-hosted = success' -or $trx.Count -ne 1 -or
                (Get-Content -LiteralPath $trx[0]) -notmatch 'testName="synthetic"') { throw "Expected a preserved TRX. $log" }
            foreach ($verb in 'add', 'remove') {
                if (-not ($calls -match " -c core\.longpaths=true worktree $verb ")) { throw "Missing long paths for worktree $verb." }
            }
        } elseif (-not $child.ExitCode -or $log -notmatch 'build failed with exit code 19') {
            throw "Expected the recording build to fail. $log"
        }
        if ($Scenario -in 'linked-cache', 'replaced') {
            $file = $Scenario -eq 'replaced' ? "$runHome/keep" : "$other/keep"
            $expected = $Scenario -eq 'replaced' ? 'replacement' : 'outside'
            if ((Get-Content -LiteralPath $file) -ne $expected -or $log -notmatch 'Could not remove the run home') {
                throw "Expected a cleanup warning and untouched file. $log"
            }
            if ($Scenario -eq 'linked-cache' -and (Get-Content -LiteralPath "$runHome/.nuget/packages/copy") -ne 'package') {
                throw 'Cleanup removed part of a linked cache.'
            }
        } elseif ([IO.Directory]::GetFileSystemEntries($results, 'home').Length) {
            throw 'Left the run home and package cache behind.'
        }
    } else {
        if ($Scenario -in 'worktree', 'changed', 'profile', 'home') {
            if (-not ($calls -match 'worktree add')) { throw "The stand-in did not create the junction. $log" }
            if ($Scenario -in 'profile', 'home' -and $calls[-1] -notmatch 'worktree add') { throw 'Started another program with the linked profile.' }
            if ($Scenario -eq 'home') {
                $results = Split-Path $calls[-1].Split('|')[1]
                if (-not ([IO.File]::GetAttributes("$results/home") -band [IO.FileAttributes]::ReparsePoint) -or
                    (Get-Content -LiteralPath "$results/original/.nuget/packages/copy") -ne 'package') {
                    throw 'Cleanup changed the replacement or the renamed home.'
                }
            }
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
    if ($arm64 -and -not $IgnoreCtrlC) {
        $compiler.ArgumentList.Clear()
        foreach ($arg in '/nologo', '/platform:x64', "/out:$bin\x64.exe", "$work\Recorder.cs") { $compiler.ArgumentList.Add($arg) }
        $process = [Diagnostics.Process]::Start($compiler)
        $process.WaitForExit()
        if ($process.ExitCode) { throw 'Could not compile the x64 stand-in.' }
    }
    # The cleanup record nests two GUIDs under a hosted checkout. Allow long paths in the Framework recorder.
    Set-Content -LiteralPath "$bin/dotnet.exe.config" -Value @'
<configuration><runtime>
  <AppContextSwitchOverrides value="Switch.System.IO.UseLegacyPathHandling=false;Switch.System.IO.BlockLongPaths=false"/>
</runtime></configuration>
'@
    $cases = 'unsafe', 'root', 'results', 'file', 'worktree', 'changed', 'profile', 'home', 'safe', 'success', 'linked-cache', 'replaced',
        'help', 'help-unsafe', 'missing', 'failed', 'interrupt', 'hosted-interrupt'
    if ($arm64) { $cases += 'help-x64', 'help-no-host', 'help-wrong-host', 'help-no-runtime' }
    foreach ($case in $cases) {
        if ($DetachedChild -and $case -ne 'interrupt') { continue }
        if ($IgnoreCtrlC -and $case -notin 'interrupt', 'hosted-interrupt') { continue }
        try {
            Invoke-Case $case -HelpCheck:($case -like 'help*' -or $case -in 'missing', 'failed')
            Write-Host "PASS $case"
        } catch {
            $failures.Add($case)
            Write-Host "FAIL $case. $($_.Exception.Message)"
        }
    }
} finally {
    if ((Split-Path $work) -eq $parent -and (Split-Path $work -Leaf) -match '^synthetic-[a-f0-9]{32}$') {
        $null = & "$PSScriptRoot/../test-directory.ps1" -Path $work -Require Existing
        # Windows removes the junctions created by the cases without descending through them.
        [IO.Directory]::Delete($work, $true)
    }
}
if ($failures.Count) { throw "Failed checks: $failures" }
