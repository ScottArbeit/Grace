# Dot-sourced by run-bounded.Tests.ps1 and its launcher. Builds the environment block for every process they launch
# from nothing: operating-system and runtime prerequisites taken from OS APIs, a private temp and profile folder, a
# launch nonce, and the synthetic variables a case names. No value is copied from the launching process's environment.
#
# A launched suite checks its environment in two steps. It first reads the one variable GRACE_RUN_BOUNDED_ISOLATED by
# name and compares it with the nonce its launcher passed on the command line; a process its launcher didn't build has
# no matching nonce, and the suite refuses without looking at anything else. Only then does it list its variable names
# (never copying a value) and require exactly the allowed set, compared ordinally with duplicates and '='-prefixed
# entries kept.
#
# This check catches an accidental direct launch. It is not what isolates the suite: a caller that puts the same nonce
# in both places can pass it with any values under the allowed names. Isolation comes from the launcher building the
# environment block from nothing, without first reading its own environment.

$RunBoundedIsolationMarker = "GRACE_RUN_BOUNDED_ISOLATED"

# Every key an isolated process has, apart from the synthetic variables a case adds.
$RunBoundedIsolatedKeys = @(
    "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATHEXT", "Path", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
    "OS", "TEMP", "TMP", "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA", "PSModulePath", "POWERSHELL_TELEMETRY_OPTOUT",
    "POWERSHELL_UPDATECHECK", $RunBoundedIsolationMarker
)

# The synthetic variables cases may add.
$RunBoundedSyntheticKeys = @("FAKE1256_SERVICE_TOKEN", "RUN_BOUNDED_FAKE_ARGS_FILE")

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class GraceRunBoundedEnvironmentNames
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetEnvironmentStringsW();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool FreeEnvironmentStringsW(IntPtr block);

    // The names in this process's environment block, in block order, duplicates and '='-prefixed entries (per-drive
    // directories) included. A name ends at the first '=' after its first character. The scan reads through each value
    // only to find its terminator; no value is copied.
    public static string[] Read()
    {
        IntPtr block = GetEnvironmentStringsW();
        if (block == IntPtr.Zero) throw new InvalidOperationException("the environment block could not be read.");
        var names = new List<string>();
        try
        {
            int offset = 0;
            while (Marshal.ReadInt16(block, offset) != 0)
            {
                int start = offset;
                int length = 0;
                while (true)
                {
                    char c = (char)Marshal.ReadInt16(block, offset);
                    if (c == '\0' || (c == '=' && length > 0)) break;
                    length++;
                    offset += 2;
                }

                names.Add(Marshal.PtrToStringUni(IntPtr.Add(block, start), length));
                while (Marshal.ReadInt16(block, offset) != 0) offset += 2;
                offset += 2;
            }
        }
        finally
        {
            FreeEnvironmentStringsW(block);
        }

        return names.ToArray();
    }

    // True when both lists hold the same names the same number of times, compared ordinally (case-sensitive).
    public static bool SameNames(string[] expected, string[] actual)
    {
        if (expected.Length != actual.Length) return false;
        var left = (string[])expected.Clone();
        var right = (string[])actual.Clone();
        Array.Sort(left, StringComparer.Ordinal);
        Array.Sort(right, StringComparer.Ordinal);
        for (int i = 0; i < left.Length; i++)
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        return true;
    }
}
"@

# Returns the isolated environment for processes that use $Root as their temp and profile folder. $Nonce identifies
# the launch.
function New-RunBoundedIsolatedEnvironment([string]$Root, [string]$Nonce) {
    if ($Nonce -notmatch '^[0-9a-f]{32}$') { throw "the launch nonce must be 32 lowercase hexadecimal digits." }
    $windows = [Environment]::GetFolderPath([Environment+SpecialFolder]::Windows)
    $system = [Environment]::GetFolderPath([Environment+SpecialFolder]::System)
    $pwshDirectory = [IO.Path]::GetDirectoryName([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
    $temp = Join-Path $Root "temp"
    $userProfile = Join-Path $Root "profile"
    $roaming = Join-Path $userProfile "AppData\Roaming"
    $local = Join-Path $userProfile "AppData\Local"
    foreach ($directory in $temp, $roaming, $local) { [void][IO.Directory]::CreateDirectory($directory) }

    $architecture = switch ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
        "Arm64" { "ARM64" }
        "X86" { "x86" }
        default { "AMD64" }
    }

    [ordered]@{
        SystemRoot = $windows
        windir = $windows
        SystemDrive = [IO.Path]::GetPathRoot($windows).TrimEnd('\')
        ComSpec = Join-Path $system "cmd.exe"
        PATHEXT = ".COM;.EXE;.BAT;.CMD"
        Path = ($pwshDirectory, $system, $windows, (Join-Path $system "Wbem")) -join ";"
        NUMBER_OF_PROCESSORS = "$([Environment]::ProcessorCount)"
        PROCESSOR_ARCHITECTURE = $architecture
        OS = "Windows_NT"
        TEMP = $temp
        TMP = $temp
        USERPROFILE = $userProfile
        HOME = $userProfile
        APPDATA = $roaming
        LOCALAPPDATA = $local
        PSModulePath = Join-Path $pwshDirectory "Modules"
        POWERSHELL_TELEMETRY_OPTOUT = "1"
        POWERSHELL_UPDATECHECK = "Off"
        $RunBoundedIsolationMarker = $Nonce
    }
}

# Throws unless $Keys are exactly the isolated keys plus $Synthetic, compared ordinally.
function Assert-RunBoundedEnvironmentKeys([string[]]$Keys, [string[]]$Synthetic = @()) {
    foreach ($key in $Synthetic) {
        if ($key -cnotin $RunBoundedSyntheticKeys) { throw "the synthetic variable $key is not on the allowed list." }
    }

    if (-not [GraceRunBoundedEnvironmentNames]::SameNames([string[]](@($RunBoundedIsolatedKeys) + @($Synthetic)), [string[]]@($Keys))) {
        throw "the environment for a launch does not have exactly the allowed keys."
    }
}

# Replaces $StartInfo's environment with $Environment plus $Synthetic, then checks the exact key set. Throws if any key
# is missing or extra; the caller has not started the process yet. Only for a launcher whose own environment is already
# the isolated one: the first use of ProcessStartInfo.Environment copies the launcher's whole environment. The suite
# calls it only after Test-RunBoundedIsolated passed; the harness never calls it and passes an explicit block instead.
function Set-RunBoundedEnvironment([Diagnostics.ProcessStartInfo]$StartInfo, $Environment, [hashtable]$Synthetic = @{}) {
    # $Environment alone must be exactly the isolated keys, so check it together with the synthetic names it will get.
    Assert-RunBoundedEnvironmentKeys (@($Environment.Keys) + @($Synthetic.Keys)) @($Synthetic.Keys)
    $StartInfo.Environment.Clear()
    foreach ($key in $Environment.Keys) { $StartInfo.Environment[$key] = $Environment[$key] }
    foreach ($key in $Synthetic.Keys) { $StartInfo.Environment[$key] = $Synthetic[$key] }
    Assert-RunBoundedEnvironmentKeys @($StartInfo.Environment.Keys) @($Synthetic.Keys)
}

# True only when GRACE_RUN_BOUNDED_ISOLATED equals $Nonce and the variable names are exactly the allowed set (ordinal,
# duplicates and '='-prefixed entries kept). The marker is read by name first; names are listed only after it matches,
# and no other value is read. This catches an accidental direct launch; see the note at the top of this file.
function Test-RunBoundedIsolated([string]$Nonce) {
    if ($Nonce -cnotmatch '^[0-9a-f]{32}$') { return $false }
    if (-not [string]::Equals([Environment]::GetEnvironmentVariable($RunBoundedIsolationMarker), $Nonce, [StringComparison]::Ordinal)) { return $false }
    [GraceRunBoundedEnvironmentNames]::SameNames([string[]]$RunBoundedIsolatedKeys, [GraceRunBoundedEnvironmentNames]::Read())
}
