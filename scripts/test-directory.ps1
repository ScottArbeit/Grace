<#
.SYNOPSIS
Returns a directory that Grace's test scripts may create files in, or fails.

.DESCRIPTION
Refuses a path that is in a .grace directory, or that could lead to one through a short name, a link, or a substituted or network
drive. It reads the path's text first, then asks Windows what the drive is, and then looks at one directory at a time from the
top, so it never looks inside a directory it refuses. A directory that doesn't exist yet is allowed. UserDirectoryIsolation.fs
checks the temporary directory again, more strictly, in each test process.

.EXAMPLE
./scripts/test-directory.ps1 -Path C:\Source\Grace
#>
[CmdletBinding()]
param(
    # Without a path, this checks the temporary directory as the environment variables spell it. [IO.Path]::GetTempPath() would
    # look up short names on disk first.
    [string]$Path = $(if (-not $IsWindows) { $env:TMPDIR ? $env:TMPDIR : '/tmp' } else { $env:TMP ? $env:TMP : $env:TEMP }),

    # A launcher can require a fresh name before creating a directory, then require that it exists before use.
    [ValidateSet('Either', 'New', 'Existing')]
    [string]$Require = 'Either'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Stop-Refused([string]$Problem) {
    throw "Refusing to run Grace tests: '$Path' $Problem, so they could use the developer's real .grace directory."
}

$separators = $IsWindows ? '[\\/]' : '/'
if ($Path -notmatch ($IsWindows ? '^[A-Za-z]:[\\/]' : '^/')) { Stop-Refused "isn't a full path on a local drive" }
$names = @($Path.Substring($IsWindows ? 3 : 1) -split $separators | Where-Object { $_ })
if ($names -contains '.grace') { Stop-Refused 'is in a .grace directory' }
if ($names -contains '..') { Stop-Refused "isn't a plain path" }
# Windows can make up a name such as GRACE~1 for .grace, drops a dot or space at the end of a name, and reads a colon as a stream.
if ($IsWindows -and @($names -match '~|[. ]$|:').Count -gt 0) { Stop-Refused 'has a name that Windows could read as another one' }

# A drive can stand for another directory, and then looking at anything on it looks in that directory. An ordinary drive gives
# \Device\HarddiskVolume3. This reads Windows' list of drives and opens nothing. UserDirectoryIsolation.fs has the same rule.
if ($IsWindows) {
    $kernel = Add-Type -Namespace GraceTests -Name DriveList -PassThru -MemberDefinition @"
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
public static extern uint QueryDosDeviceW(string drive, [Out] char[] device, uint length);
"@
    $buffer = [char[]]::new(32768)
    $length = $kernel::QueryDosDeviceW($Path.Substring(0, 2), $buffer, $buffer.Length)
    $device = [string]::new($buffer, 0, $length).Split([char]0)[0]
    if ($device -cnotmatch '^\\Device\\HarddiskVolume[0-9]+\z') { Stop-Refused "isn't on an ordinary local drive" }
}

$directory = $IsWindows ? $Path.Substring(0, 3) : '/'
foreach ($name in $names) {
    $directory = [IO.Path]::Combine($directory, $name)
    # Only a missing entry allows creation. Other failures, including access denied, must stop the caller.
    try {
        $attributes = [IO.File]::GetAttributes($directory)
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        if ($Require -eq 'Existing') { Stop-Refused "is missing '$directory'" }
        return $Path
    }
    if ($attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { Stop-Refused "goes through a link at '$directory'" }
    if (-not $attributes.HasFlag([IO.FileAttributes]::Directory)) { Stop-Refused "isn't a directory at '$directory'" }
}

if ($Require -eq 'New') { Stop-Refused 'already exists' }
$Path
