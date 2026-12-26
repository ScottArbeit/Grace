# Runs the real runner around a synthetic child while Windows' answers about the run's processes are scripted, and
# checks that an unconfirmed teardown says why and doesn't hide a failed child's own exit code. Each case runs a
# temporary copy of run-bounded.ps1 in which only the imports for QueryInformationJobObject and IsProcessInJob are
# replaced, so everything else is the runner's own code.
# The scripted IsProcessInJob never confirms membership, so a scripted case can never stop a process.
#Requires -Version 7.6
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'These checks require Windows.' }
. (Join-Path $PSScriptRoot 'fixtures/run-bounded-isolation.ps1')
$root = [IO.Directory]::CreateTempSubdirectory('bounded-members-').FullName
$environment = New-RunBoundedIsolatedEnvironment $root ([guid]::NewGuid().ToString('N'))
$source = [IO.File]::ReadAllText([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../run-bounded.ps1')))
$pwsh = Join-Path $PSHOME 'pwsh.exe'

# Replaces the one native import of $Name in $Text with $Replacement.
function Edit-Import([string]$Text, [string]$Name, [string]$Replacement) {
    $pattern = '\[DllImport\("kernel32\.dll", SetLastError = true\)\]\s*static extern bool ' + $Name + '\([^;]*\);'
    if ([regex]::Matches($Text, $pattern).Count -ne 1) { throw "Expected one import of $Name." }
    [regex]::Replace($Text, $pattern, [Text.RegularExpressions.MatchEvaluator] { $Replacement })
}

# Runs a copy of the runner whose process query answers with $Answer, C# that sets assigned, listed, and error from
# call (1 for the first query) and room (how many process IDs the buffer holds). Every listed ID is $ListedId. The child
# exits with $ChildExit.
function Invoke-ScriptedRunner([string]$Name, [string]$Answer, [string]$ListedId, [int]$ChildExit) {
    $query = @"
static int call;
    static bool QueryInformationJobObject(IntPtr job, int informationClass, IntPtr information, int length, out int returned)
    {
        int room = (length - 8) / IntPtr.Size, assigned = 1, listed = 1, error = 0;
        call++;
        returned = 0;
        $Answer
        if (error == 0 || error == ErrorMoreData)
        {
            Marshal.WriteInt32(information, 0, assigned);
            Marshal.WriteInt32(information, 4, listed);
            for (int i = 0; i < listed; i++) Marshal.WriteIntPtr(information, 8 + i * IntPtr.Size, (IntPtr)$ListedId);
        }

        Marshal.SetLastPInvokeError(error);
        return error == 0;
    }
"@
    $text = Edit-Import $source 'QueryInformationJobObject' $query
    $text = Edit-Import $text 'IsProcessInJob' 'static bool IsProcessInJob(IntPtr process, IntPtr job, out bool result) { result = false; return false; }'
    $runner = Join-Path $root "$Name.ps1"
    [IO.File]::WriteAllText($runner, $text)

    $info = [Diagnostics.ProcessStartInfo]::new($pwsh)
    $info.WorkingDirectory = $root
    $info.Environment.Clear()
    foreach ($key in $environment.Keys) { $info.Environment[$key] = $environment[$key] }
    foreach ($argument in '-NoProfile', '-NonInteractive', '-File', $runner, '-TimeoutSeconds', '30', '--',
        $pwsh, '-NoProfile', '-NonInteractive', '-Command', "'PRIVATE1256'; exit $ChildExit") { $info.ArgumentList.Add($argument) }
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(60000)) {
            $process.Kill($true)
            throw "$Name timed out."
        }

        @{ Code = $process.ExitCode; Out = $stdout.Result; Err = $stderr.Result }
    } finally { $process.Dispose() }
}

$self = 'Process.GetCurrentProcess().Id'
$cases = @(
    # Windows needs a larger buffer and then lists every process.
    @{ Name = 'larger-buffer'; Id = $self; Answer = 'assigned = 1000; listed = Math.Min(room, 1000); if (room < 1000) error = ErrorMoreData;' }
    # An exiting process is assigned but not listed for two queries, then gone.
    @{ Name = 'brief-short-list'; Id = $self; Answer = 'if (call < 3) { assigned = 2; listed = 1; }' }
    # The same short list never resolves, although every buffer has room. The runner grows it until allocation fails.
    @{ Name = 'lasting-short-list'; Id = $self; Answer = 'assigned = 2; listed = 1;'
        Why = 'Teardown check: OutOfMemoryException; last process query: error 0, assigned 2, listed 1, room for 67108864.' }
    # The query fails for a reason that a larger buffer can't fix.
    @{ Name = 'failed-query'; Id = $self; Answer = 'error = 6;'
        Why = 'Teardown check: Win32Exception; last process query: error 6, assigned -1, listed -1, room for 256.' }
    # The command fails and the query fails too. The caller gets the command's own exit code, not 125.
    @{ Name = 'failed-command'; Id = $self; Answer = 'error = 6;'; ChildExit = 17
        Why = 'Teardown check: Win32Exception; last process query: error 6, assigned -1, listed -1, room for 256.' }
    # The query works, but a listed process can't be shown to have stopped.
    @{ Name = 'unconfirmed-process'; Id = "$PID"; Answer = ''
        Why = 'Teardown check: 1 process(es) not shown to have stopped; last process query: error 0, assigned 1, listed 1, room for 256.' }
)

$failures = 0
try {
    foreach ($case in $cases) {
        $childExit = [int]$case.ChildExit
        $result = Invoke-ScriptedRunner $case.Name $case.Answer $case.Id $childExit
        $lines = @($result.Out -split '\r?\n')
        $why = @($lines | Where-Object { $_.StartsWith('Teardown check:') })
        $problems = @(
            if (($result.Out + $result.Err).Contains('PRIVATE1256')) { 'child output or an argument was printed' }
            if ($case.Why) {
                $expected = if ($childExit) { $childExit } else { 125 }
                if ($result.Code -ne $expected) { "returned $($result.Code), not $expected" }
                if ($lines -cnotcontains 'Teardown: could not confirm that every owned process stopped.') { 'the unconfirmed teardown line is missing' }
                if ($lines -cnotcontains "Result: the command exited with code $childExit; exit code $expected.") { 'the Result line is missing' }
                if ($result.Err.TrimEnd() -cne 'run-bounded: failed: teardown could not confirm that every owned process stopped.') { 'stderr is not exactly the fixed reason' }
                if ($why.Count -ne 1 -or $why[0] -cne $case.Why) { "the reason was '$($why -join ' | ')'" }
            } else {
                if ($result.Code -ne 0) { "returned $($result.Code), not 0" }
                if ($lines -cnotcontains 'Teardown: stopped 0 owned process(es); 0 remain.') { 'the confirmed teardown line is missing' }
                if ($result.Err) { 'stderr is not empty' }
                if ($why.Count) { 'a confirmed teardown printed a reason' }
            }
        )
        if ($problems.Count) {
            $failures++
            Write-Output "FAIL: $($case.Name): $($problems -join '; ')"
        } else {
            Write-Output "PASS: $($case.Name)"
        }
    }
} finally {
    # Only the unique directory created by this check belongs to us.
    [IO.Directory]::Delete($root, $true)
}

if ($failures) { exit 1 }
