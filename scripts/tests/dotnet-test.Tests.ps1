<#
.SYNOPSIS
Tests that Grace's test command is safe before dotnet and MSBuild start.

.DESCRIPTION
Runs scripts/dotnet-test.ps1 and validate.ps1 with a made-up .grace directory as the caller's temporary directory and a small
program named dotnet.exe first on PATH. That program records what it was given and runs no tests. The checks of
UserDirectoryIsolation.targets run the real MSBuild on a project whose VSTest target only prints the selected directory. The
checks of validate-windows-hosted.ps1 have only stand-ins on PATH, for git, gh, docker and dotnet, so nothing real can start.

The cleanup checks run the real launcher, UserDirectoryIsolation.targets and ProfileCleanup.fs. An F# script stands in for the test
process and uses a made-up profile, so no Grace assembly is loaded.

One check gives an unused drive letter to a made-up directory for a moment, with subst, and takes it back.

Everything it creates is in TestResults, in one directory that it removes. It never looks for a real .grace directory.
-ScriptsUnderTest and -TargetsUnderTest run the same checks against another revision's files. ProfileCleanup.fs comes from the
directory that has the targets file.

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

# As dotnet, it records its arguments and settings, one per line. STANDIN_PROFILE makes it leave a profile behind, as a failed test
# run does, and "unreadable" also stops anyone from listing the directory that holds it. As git, gh and docker, it answers what
# validate-windows-hosted.ps1 asks. It never removes a worktree, and only records that it was told to. STANDIN_CLEANUP makes it run
# the real MSBuild on cleanup.proj, which starts the stand-in for a test process.
$standInSource = @"
using System;
using System.IO;
using System.Collections.Generic;
using System.Security.AccessControl;
using System.Security.Principal;
public static class StandIn {
    static int Answer(string name, string[] args) {
        var command = string.Join(" ", args);
        if (name == "docker") Console.WriteLine("linux");
        else if (name == "gh") Console.WriteLine("synthetic/synthetic");
        else if (command.Contains("--show-toplevel")) Console.WriteLine(Environment.CurrentDirectory);
        else if (command.Contains("rev-parse")) Console.WriteLine(new string('a', 40));
        else if (command.Contains("worktree add")) {
            var checkout = args[Array.IndexOf(args, "--detach") + 1];
            var project = Directory.CreateDirectory(Path.Combine(checkout, "src", "Grace.Server.Tests"));
            File.WriteAllText(Path.Combine(project.FullName, "Grace.Server.Tests.fsproj"), "");
            var scripts = Path.Combine(checkout, "scripts");
            Directory.CreateDirectory(scripts);
            foreach (var file in new[] { "dotnet-test.ps1", "test-directory.ps1" })
                File.Copy(Path.Combine(Environment.GetEnvironmentVariable("STANDIN_SCRIPTS"), file), Path.Combine(scripts, file));
        }
        else if (command.Contains("worktree remove")) File.WriteAllText(Environment.GetEnvironmentVariable("STANDIN_RECORD") + ".removed", command);
        return 0;
    }
    public static int Main(string[] args) {
        var program = Path.GetFileNameWithoutExtension(AppDomain.CurrentDomain.FriendlyName);
        if (program != "dotnet") return Answer(program, args);
        if (args[0] == "build") return 0;
        var lines = new List<string>();
        foreach (var arg in args) lines.Add("arg=" + arg);
        foreach (var name in new[] { "TMP", "TEMP", "TMPDIR", "GRACE_TEST_TEMPORARY_DIRECTORY", "MSBUILDDISABLENODEREUSE" })
            lines.Add(name + "=" + Environment.GetEnvironmentVariable(name));
        var temporary = Environment.GetEnvironmentVariable("TMP");
        lines.Add("empty=" + (Directory.Exists(temporary) && Directory.GetFileSystemEntries(temporary).Length == 0));
        var record = Environment.GetEnvironmentVariable("STANDIN_RECORD");
        if (File.Exists(record)) File.Move(record, record + ".first");
        File.WriteAllLines(record, lines);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STANDIN_CLEANUP"))) {
            var info = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("STANDIN_DOTNET"),
                "msbuild \"" + args[1] + "\" -t:VSTest -nologo -v:minimal -nodeReuse:false") { UseShellExecute = false };
            using (var process = System.Diagnostics.Process.Start(info)) { process.WaitForExit(); return process.ExitCode; }
        }
        var profile = Environment.GetEnvironmentVariable("STANDIN_PROFILE");
        if (!string.IsNullOrEmpty(profile)) {
            Directory.CreateDirectory(Path.Combine(temporary, "grace-tests-user-" + Guid.NewGuid().ToString("N")));
            if (profile == "unreadable") {
                var access = Directory.GetAccessControl(temporary, AccessControlSections.Access);
                access.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.ListDirectory, AccessControlType.Deny));
                Directory.SetAccessControl(temporary, access);
            }
        }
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
    Remove-Item -LiteralPath $record, "$record.first", "$record.removed" -ErrorAction Ignore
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

# Copies the scripts under test to a made-up checkout. Its path may contain characters that PowerShell reads as a wildcard.
function New-Checkout([string]$Path) {
    [IO.Directory]::CreateDirectory([IO.Path]::Combine($Path, 'scripts')) | Out-Null
    foreach ($script in Get-ChildItem -LiteralPath $scripts -Filter '*.ps1') { [IO.File]::Copy($script.FullName, [IO.Path]::Combine($Path, 'scripts', $script.Name)) }
}

# Runs a check on what a run left in its temporary directory, then removes it. The directory may still refuse to be listed.
function Assert-KeptProfile([string]$Directory) {
    if (-not [IO.Directory]::Exists($Directory)) { throw "The run deleted $Directory." }
    & "$env:SystemRoot/System32/icacls.exe" $Directory /reset /q | Out-Null
    $kept = @(Get-ChildItem -LiteralPath $Directory -Filter 'grace-tests-user-*').Count
    Remove-Item -LiteralPath $Directory -Recurse -Force
    Assert-Equal $kept 1 'The number of kept profiles'
}

# Runs the launcher with a stand-in test process that ends as $Scenario says. Checks the exit code and the launcher's one cleanup
# line, and returns the temporary directory. $Expected is a pattern for what follows "Test user directory cleanup: ".
function Assert-Cleanup([string]$Script, [string]$Scenario, [int]$Exit, [string]$Expected) {
    $run = Invoke-Script $Script @((Join-Path $work 'cleanup.proj')) @{
        STANDIN_CLEANUP = $Scenario; STANDIN_DOTNET = $realDotnet; DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    }
    $lines = @($run.Output -split '\r?\n' | Where-Object { $_ -match '^Test user directory cleanup: ' })
    if ($lines.Count -ne 1 -or $lines[0] -cnotmatch "^Test user directory cleanup: $Expected") { throw "It reported: $($run.Output)" }
    Write-Host "      $($lines[0])"
    Assert-Equal $run.Exit $Exit 'The exit code'
    (Read-Record).TMP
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
    foreach ($program in 'git', 'gh', 'docker') { Copy-Item -LiteralPath "$standIn/dotnet.exe" -Destination "$standIn/$program.exe" }

    Set-Content -LiteralPath (Join-Path $work 'synthetic.proj') -Value @"
<Project>
  <Import Project="$targets" />
  <Target Name="VSTest"><Message Importance="high" Text="SELECTED=`$(VSTestCLIRunSettings)" /></Target>
</Project>
"@

    Set-Content -LiteralPath (Join-Path $work 'cleanup.proj') -Value @"
<Project>
  <Import Project="$targets" />
  <Target Name="VSTest">
    <Exec Command="&quot;$realDotnet&quot; fsi --nologo --load:&quot;$(Join-Path (Split-Path $targets) 'ProfileCleanup.fs')&quot; --exec &quot;$(Join-Path $work 'TestProcess.fsx')&quot; &quot;`$(TestUserDirectory)&quot;" />
  </Target>
</Project>
"@

    # Does what UserDirectorySetUp does with a profile, and ends in the way that STANDIN_CLEANUP names.
    Set-Content -LiteralPath (Join-Path $work 'TestProcess.fsx') -Value @'
open System
open System.IO
open Grace.CLI.Tests

let directory = fsi.CommandLineArgs[1]
let profile = Path.GetDirectoryName directory
let aspireRuns = Path.Combine(directory, "aspire", "test-runs")
let scenario = Environment.GetEnvironmentVariable "STANDIN_CLEANUP"
let failedTests = if scenario = "failed test" then 1 else 0
let remove (path: string) = if scenario <> "false claim" then Directory.Delete(path, true)

if scenario <> "never created" then
    Directory.CreateDirectory directory |> ignore
    ProfileCleanup.record profile "created"
    if scenario = "stopped" then Diagnostics.Process.GetCurrentProcess().Kill()
    if scenario = "Aspire state" then Directory.CreateDirectory(Path.Combine(aspireRuns, "run")) |> ignore
    let openFile = if scenario = "locked file" then File.Create(Path.Combine(directory, "locked.txt")) else null
    ProfileCleanup.finish remove failedTests aspireRuns profile |> ignore
    if not (isNull openFile) then openFile.Dispose()

exit failedTests
'@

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

    Test-Case 'a kept profile is not deleted when the checkout path looks like a wildcard' {
        $checkout = Join-Path $work 'Grace[7]'
        New-Checkout $checkout
        $run = Invoke-Script ([IO.Path]::Combine($checkout, 'scripts/dotnet-test.ps1')) @('x.fsproj') @{ STANDIN_PROFILE = '1'; STANDIN_EXIT = '1' }
        $seen = Read-Record
        Assert-Equal $run.Exit 1 'The exit code'
        if (-not $seen.TMP.StartsWith($checkout)) { throw "The temporary directory was $($seen.TMP)." }
        Assert-KeptProfile $seen.TMP
    }

    Test-Case 'a temporary directory that cannot be listed is kept' {
        $run = Invoke-Script $launcher @('x.fsproj') @{ STANDIN_PROFILE = 'unreadable'; STANDIN_EXIT = '1' }
        Assert-KeptProfile (Read-Record).TMP
        Assert-Equal $run.Exit 1 'The exit code'
        if ($run.Output -notmatch "Kept this test run's temporary directory") { throw "It did not say so: $($run.Output)" }
    }

    $said = 'grace-tests-user-[0-9a-f]{32}, because the test process'
    Test-Case 'the launcher reports a removed profile and removes its own directory' {
        $directory = Assert-Cleanup $launcher 'success' 0 "removed $said said that it removed it\. It is not on disk\."
        if (Test-Path -LiteralPath $directory) { throw "The run left $directory behind." }
    }

    Test-Case 'the launcher reports a profile that was never created' {
        $directory = Assert-Cleanup $launcher 'never created' 0 "missing $said did not say that it created it"
        if (Test-Path -LiteralPath $directory) { throw "The run left $directory behind." }
    }

    foreach ($case in @(
            @{ Scenario = 'failed test'; Exit = 1; Why = 'kept it \(failed tests: 1\)' }
            @{ Scenario = 'Aspire state'; Exit = 0; Why = "kept it \(Aspire left state for a run it didn't clean up\)" }
            @{ Scenario = 'locked file'; Exit = 0; Why = 'could not remove all of it \(.*locked\.txt.*\)' }
            @{ Scenario = 'stopped'; Exit = 1; Why = 'created it and stopped before cleanup' }
            @{ Scenario = 'false claim'; Exit = 0; Why = 'said that it removed it' })) {
        Test-Case "the launcher reports why a profile stays: $($case.Scenario)" {
            Assert-KeptProfile (Assert-Cleanup $launcher $case.Scenario $case.Exit "kept $said $($case.Why)\. It is still on disk\.")
        }
    }

    Test-Case 'the launcher reports a kept profile that has no record' {
        $run = Invoke-Script $launcher @('x.fsproj') @{ STANDIN_PROFILE = '1' }
        Assert-KeptProfile (Read-Record).TMP
        if ($run.Output -notmatch 'cleanup: kept grace-tests-user-[0-9a-f]{32}, because it has no readable record') { throw "It reported: $($run.Output)" }
    }

    Test-Case 'outside Windows the launcher reports only its own profile and leaves the rest of /tmp' {
        $checkout = Join-Path $work 'shared'
        $temporary = Join-Path $checkout 'tmp'
        $other = Join-Path $temporary "grace-tests-user-$('0' * 32)"
        New-Checkout $checkout
        New-Item -ItemType Directory -Path $other | Out-Null
        foreach ($script in 'dotnet-test.ps1', 'test-directory.ps1') {
            $copy = Join-Path $checkout "scripts/$script"
            Set-Content -LiteralPath $copy -Value (Get-Content -LiteralPath $copy -Raw).Replace('$IsWindows', '$false').Replace("'/tmp'", "'$($temporary.Substring(2).Replace('\', '/'))'")
        }
        $null = Assert-Cleanup (Join-Path $checkout 'scripts/dotnet-test.ps1') 'success' 0 "removed $said"
        if (-not (Test-Path -LiteralPath $other)) { throw "It removed another run's profile." }
        Assert-Equal @(Get-ChildItem -LiteralPath $temporary -Filter 'grace-tests-*').Count 1 'The number of Grace entries in /tmp'
        $null = Assert-Cleanup (Join-Path $checkout 'scripts/dotnet-test.ps1') 'failed test' 1 "kept $said kept it"
        Assert-Equal @(Get-ChildItem -LiteralPath $temporary -Filter 'grace-tests-user-*').Count 2 'The number of profiles in /tmp'
        Assert-Equal @(Get-ChildItem -LiteralPath $temporary -Filter 'grace-tests-cleanup-*').Count 0 'The number of records left in /tmp'
    }

    foreach ($left in '', '1', 'unreadable') {
        $expected = $left ? 'keeps' : 'removes'
        Test-Case "validate-windows-hosted.ps1 $expected its worktree when the launcher's profile is '$left'" {
            $safeTemp = Join-Path $work 'h'
            New-Item -ItemType Directory -Path $safeTemp -Force | Out-Null
            $run = Invoke-Script (Join-Path $scripts 'validate-windows-hosted.ps1') @('-Sha', ('a' * 40)) @{
                PATH = $standIn; TMP = $safeTemp; TEMP = $safeTemp; STANDIN_SCRIPTS = $scripts; STANDIN_PROFILE = $left; STANDIN_EXIT = '1'
            }
            $seen = Read-Record
            if (-not $seen.TMP.StartsWith($safeTemp)) { throw "The temporary directory was $($seen.TMP)." }
            if ($left) { Assert-KeptProfile $seen.TMP }
            Assert-Equal (Test-Path -LiteralPath "$record.removed") (-not $left) 'Whether it told git to remove the worktree'
            if ($left -and $run.Output -notmatch 'Kept worktree') { throw "It did not say so: $($run.Output)" }
        }
    }

    Test-Case 'a checkout on a substituted drive is refused before anything is looked up or created' {
        $used = (Get-PSDrive -PSProvider FileSystem).Name
        $drive = 'Z'..'E' | Where-Object { "$_" -notin $used } | Select-Object -First 1
        $checkout = Join-Path $protected 'checkout'
        New-Checkout $checkout
        New-Item -ItemType Junction -Path (Join-Path $protected 'linked') -Target $checkout | Out-Null
        & "$env:SystemRoot/System32/subst.exe" "${drive}:" $protected
        if ($LASTEXITCODE -ne 0) { throw 'subst failed.' }
        try {
            $run = Invoke-Script "${drive}:\checkout\scripts\dotnet-test.ps1" @('x.fsproj')
            # This comes before the next call, because Invoke-Script removes the record.
            if (Test-Path -LiteralPath $record) { throw 'dotnet was started.' }
            # A lookup would find the link first and report that instead.
            $linked = Invoke-Script (Join-Path $scripts 'test-directory.ps1') @('-Path', "${drive}:\linked\TestResults")
        } finally {
            & "$env:SystemRoot/System32/subst.exe" "${drive}:" /D
        }
        if (Test-Path -LiteralPath (Join-Path $checkout 'TestResults')) { throw 'It created TestResults.' }
        foreach ($refused in $run, $linked) {
            if ($refused.Exit -eq 0 -or $refused.Output -notmatch 'ordinary local drive') { throw "It did not refuse the drive: $($refused.Output)" }
        }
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

    foreach ($place in 'a directory', 'a link', 'a file', 'missing') {
        $expected = $place -eq 'a directory' ? 'uses' : 'refuses'
        Test-Case "outside Windows the launcher $expected /tmp when it is $place" {
            # The copies take the scripts' path for other systems, with a made-up directory instead of /tmp. Windows reads a path
            # that starts with / on the current drive, which is this repository's.
            $checkout = Join-Path $work "other-$([guid]::NewGuid().ToString('N').Substring(0, 4))"
            $temporary = Join-Path $checkout 'tmp'
            $written = $temporary.Substring(2).Replace('\', '/')
            New-Checkout $checkout
            foreach ($script in 'dotnet-test.ps1', 'test-directory.ps1') {
                $copy = Join-Path $checkout "scripts/$script"
                Set-Content -LiteralPath $copy -Value (Get-Content -LiteralPath $copy -Raw).Replace('$IsWindows', '$false').Replace("'/tmp'", "'$written'")
            }
            switch ($place) {
                'a directory' { New-Item -ItemType Directory -Path $temporary | Out-Null }
                'a link' { New-Item -ItemType Junction -Path $temporary -Target $protected | Out-Null }
                'a file' { New-Item -ItemType File -Path $temporary | Out-Null }
            }
            $run = Invoke-Script (Join-Path $checkout 'scripts/dotnet-test.ps1') @('x.fsproj')
            if ($place -eq 'a directory') {
                Assert-Equal $run.Exit 0 'The exit code'
                Assert-Equal (Read-Record).TMP $written 'TMP'
            } else {
                if (Test-Path -LiteralPath $record) { throw 'dotnet was started.' }
                if ($run.Exit -eq 0 -or $run.Output -notmatch 'Refusing to run Grace tests') { throw "It did not refuse: $($run.Output)" }
            }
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

    $chosen = Join-Path $work 'chosen (a b)'
    New-Item -ItemType Directory -Path $chosen | Out-Null

    # Not $name, because that is Test-Case's own parameter inside the check.
    foreach ($changed in $temporaryVariables) {
        Test-Case "MSBuild refuses an inherited launcher setting when $changed differs from it" {
            $settings = @{ TMP = $chosen; TEMP = $chosen; TMPDIR = $chosen; GRACE_TEST_TEMPORARY_DIRECTORY = $chosen }
            $settings[$changed] = $unsafeTemp
            $run = Invoke-Target $settings
            if ($run.Exit -eq 0 -or $run.Output -match 'SELECTED=') { throw "It started the tests: $($run.Output.Trim())" }
            if ($run.Output -notmatch 'dotnet-test\.ps1') { throw "It did not name the launcher: $($run.Output.Trim())" }
        }
    }

    Test-Case 'MSBuild selects the profile from the launcher directory' {
        $run = Invoke-Target @{ TMP = $chosen; TEMP = $chosen; TMPDIR = $chosen; GRACE_TEST_TEMPORARY_DIRECTORY = $chosen }
        $prefix = [regex]::Escape($chosen + '\grace-tests-user-')
        if ($run.Exit -ne 0 -or $run.Output -notmatch "GRACE_CLI_TESTS_USER_DIRECTORY=$prefix[0-9a-f]{32}\\\.grace\s*$") { throw "It selected: $($run.Output.Trim())" }
        if (@(Get-ChildItem -LiteralPath $chosen -Filter 'grace-tests-user-*').Count -gt 0) { throw 'Selecting a profile created it.' }
    }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}

if ($failures.Count -gt 0) {
    Write-Host "$($failures.Count) check(s) failed."
    exit 1
}
Write-Host 'All checks passed.'
