<#
.SYNOPSIS
Starts one command for run-bounded.Tests.ps1, only after the test has put this process in a job object it owns.

.DESCRIPTION
The test starts this script with an isolated environment, assigns it to a new job object, and only then creates
-GoFile. Until -GoFile exists this script starts nothing, so every process the command starts is a member of the
test's job from its first instruction.

Before it starts anything, this script installs a console control handler that consumes Ctrl+C for this process only;
handlers aren't inherited, so the command and its descendants still receive Ctrl+C. If the handler can't be installed
it exits 98 without starting anything. The command comes from -CommandFile, a JSON array of the program and its
arguments, and inherits this process's console, environment, and standard output and error. Once the command has
started, this script creates -StartedFile. When -KillFile appears, it stops the command's own process (not its
descendants) through the handle it got from starting it. It exits with the command's exit code, or 97 when -GoFile
never appeared.
#>
param(
    [Parameter(Mandatory)][string]$GoFile,
    [Parameter(Mandatory)][string]$KillFile,
    [Parameter(Mandatory)][string]$CommandFile,
    [Parameter(Mandatory)][string]$StartedFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Add-Type -TypeDefinition @"
using System.Runtime.InteropServices;

public static class GraceRunBoundedShimConsole
{
    delegate bool Handler(uint controlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleCtrlHandler(Handler handler, bool add);

    // Kept for the life of the process so the handler is never collected.
    static readonly Handler consume = controlType => controlType == 0;

    public static bool ConsumeCtrlC() { return SetConsoleCtrlHandler(consume, true); }
}
"@

$deadline = [DateTime]::UtcNow.AddSeconds(60)
while (-not (Test-Path -LiteralPath $GoFile)) {
    # The test never created -GoFile; nothing was started.
    if ([DateTime]::UtcNow -gt $deadline) { [Environment]::Exit(97) }
    Start-Sleep -Milliseconds 20
}

if (-not [GraceRunBoundedShimConsole]::ConsumeCtrlC()) { [Environment]::Exit(98) }

# System.Text.Json keeps every argument a string; ConvertFrom-Json would turn date-like text into dates.
$command = [Text.Json.JsonSerializer]::Deserialize([IO.File]::ReadAllText($CommandFile), [string[]], [Text.Json.JsonSerializerOptions]::Default)
$startInfo = [Diagnostics.ProcessStartInfo]::new($command[0])
for ($index = 1; $index -lt $command.Count; $index++) { $startInfo.ArgumentList.Add($command[$index]) }
$startInfo.UseShellExecute = $false
$child = [Diagnostics.Process]::Start($startInfo)
[IO.File]::WriteAllText($StartedFile, "")

$killed = $false
try {
    while (-not $child.WaitForExit(100)) {
        if (-not $killed -and (Test-Path -LiteralPath $KillFile)) {
            $killed = $true
            try { $child.Kill() } catch [InvalidOperationException] { }
        }
    }
} finally {
    while (-not $child.HasExited) { Start-Sleep -Milliseconds 100 }
}

$child.WaitForExit()
[Environment]::Exit($child.ExitCode)
