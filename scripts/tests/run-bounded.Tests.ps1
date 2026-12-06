# Runs run-bounded.ps1 as a real process around synthetic children and checks what its caller receives: stdout, stderr,
# and the exit code. Every value the children print is fake. Each case also checks that no process the run started is
# still running, and the suite checks that a process it started outside the run survives.
[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$script:wrapper = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../run-bounded.ps1'))
$script:fakeChild = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'fixtures/run-bounded-fake-child.ps1'))
$script:pwsh = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
$script:workRoot = Join-Path ([IO.Path]::GetTempPath()) "grace-run-bounded-$([guid]::NewGuid().ToString('N'))"
$script:passed = 0

# Fake secret-shaped values the 'secrets' child prints or receives. None may reach the caller.
$script:fakeSecrets = @(
    'FAKEsak1256QwErTyUiOp0987'
    'FAKEbearer1256abcdef'
    'eyJhbGciOiJIUzI1NiJ9'
    'ZmFrZXNpZ25hdHVyZTEyNTY'
    'RkFLRTEyNTY'
    'fakepat1256fakepat'
    'FAKEaccountKey1256'
    'FAKEgraceToken1256value'
    'FAKEapikey1256'
    'FAKEsig1256Signature'
    'FAKEgithub1256Token'
    'Q0FGRWtleTEyNTZGQUtFa2V5MTI1NkZBS0VrZXkxMjU2'
    'FAKEenvValue1256xyz'
    'FAKEargument1256secret'
)

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "FAIL: $Message" }
}

function Assert-Contains([string]$Text, [string]$Expected, [string]$Where) {
    Assert-True $Text.Contains($Expected) "expected $Where to contain '$Expected'. It was:`n$Text"
}

function Assert-NotContains([string]$Text, [string]$Unexpected, [string]$Where) {
    Assert-True (-not $Text.Contains($Unexpected)) "expected $Where not to contain '$Unexpected'. It was:`n$Text"
}

function Write-Pass([string]$Case) {
    $script:passed++
    Write-Output "PASS: $Case"
}

# Starts the wrapper as its own process with its own (hidden) console, around the fake child, and returns the caller's
# view of it. $WhileRunning gets the wrapper process and the case's PID directory while the run is in progress.
function Invoke-Bounded {
    param(
        [string]$Case,
        [string[]]$WrapperOptions = @(),
        [string[]]$ChildArguments,
        [hashtable]$Environment = @{},
        [scriptblock]$WhileRunning,
        [int]$WaitSeconds = 120
    )

    $pidDirectory = Join-Path $script:workRoot ($Case -replace '[^A-Za-z0-9]+', '-')
    [void](New-Item -ItemType Directory -Path $pidDirectory)

    $startInfo = [Diagnostics.ProcessStartInfo]::new($script:pwsh)
    $arguments = @('-NoProfile', '-NonInteractive', '-File', $script:wrapper) + @('-Label', $Case) + $WrapperOptions +
        @('--', $script:pwsh, '-NoProfile', '-NonInteractive', '-File', $script:fakeChild, '-PidDirectory', $pidDirectory) + $ChildArguments
    foreach ($argument in $arguments) { $startInfo.ArgumentList.Add($argument) }
    foreach ($key in $Environment.Keys) { $startInfo.Environment[$key] = $Environment[$key] }
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true

    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($startInfo)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    try {
        if ($WhileRunning) { & $WhileRunning $process $pidDirectory }
        if (-not $process.WaitForExit($WaitSeconds * 1000)) { throw "FAIL: $Case did not finish within ${WaitSeconds}s." }
        if (-not ($stdout.Wait(30000) -and $stderr.Wait(30000))) {
            # Only a process that inherited the runner's output pipes can hold them open after it exits.
            $survivors = @(Get-RunningFakeProcesses $pidDirectory | ForEach-Object Id) -join ', '
            throw "FAIL: $Case's output streams stayed open; fake processes still running: $survivors"
        }
    } finally {
        if (-not $process.HasExited) { $process.Kill($true) }
    }

    [pscustomobject]@{
        ExitCode = $process.ExitCode
        Stdout = $stdout.Result
        Stderr = $stderr.Result
        Seconds = $watch.Elapsed.TotalSeconds
        PidDirectory = $pidDirectory
    }
}

function Wait-PidFiles([string]$PidDirectory, [int]$Count) {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while (@(Get-ChildItem -LiteralPath $PidDirectory -Filter *.pid).Count -lt $Count) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "FAIL: only $(@(Get-ChildItem -LiteralPath $PidDirectory -Filter *.pid).Count) of $Count fake processes started." }
        Start-Sleep -Milliseconds 100
    }
}

# The fake processes under $Directory that are still running. A running process with a recorded ID that started after
# its PID file was written is a reused ID, not a fake process.
function Get-RunningFakeProcesses([string]$Directory) {
    foreach ($file in @(Get-ChildItem -LiteralPath $Directory -Filter *.pid -Recurse -ErrorAction SilentlyContinue)) {
        $id = [int][IO.File]::ReadAllText($file.FullName)
        Get-Process -Id $id -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -le $file.CreationTime.AddSeconds(1) }
    }
}

# Every fake process the case started must have stopped.
function Assert-NothingLeftRunning($Result, [int]$ExpectedProcesses, [string]$Case) {
    $files = @(Get-ChildItem -LiteralPath $Result.PidDirectory -Filter *.pid)
    Assert-True ($files.Count -eq $ExpectedProcesses) "$Case expected $ExpectedProcesses fake process(es), found $($files.Count)"
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        $running = @(Get-RunningFakeProcesses $Result.PidDirectory)
        if ($running.Count -gt 0) { Start-Sleep -Milliseconds 100 }
    } while ($running.Count -gt 0 -and [DateTime]::UtcNow -lt $deadline)
    Assert-True ($running.Count -eq 0) "$Case left fake process(es) running: $(@($running | ForEach-Object Id) -join ', ')"
}

function Assert-Bounded($Result, [string]$Case) {
    foreach ($line in ($Result.Stdout + "`n" + $Result.Stderr) -split "`r?`n") {
        # Allowed lines carry a six-character prefix, tail lines two spaces; the text itself is capped at 400 + the
        # shortening note.
        Assert-True ($line.Length -le 440) "$Case printed a line of $($line.Length) characters"
    }
}

function Send-CtrlC([int]$TargetProcessId) {
    $sender = Join-Path $script:workRoot 'send-ctrl-c.ps1'
    [IO.File]::WriteAllText($sender, @'
param([int]$TargetProcessId)
Add-Type -Namespace GraceRunBoundedTests -Name ConsoleControl -MemberDefinition @"
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool FreeConsole();
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(uint processId);
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetConsoleCtrlHandler(System.IntPtr handler, bool add);
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);
"@
[void][GraceRunBoundedTests.ConsoleControl]::FreeConsole()
if (-not [GraceRunBoundedTests.ConsoleControl]::AttachConsole($TargetProcessId)) { [Environment]::Exit(2) }
[void][GraceRunBoundedTests.ConsoleControl]::SetConsoleCtrlHandler([IntPtr]::Zero, $true)
if (-not [GraceRunBoundedTests.ConsoleControl]::GenerateConsoleCtrlEvent(0, 0)) { [Environment]::Exit(3) }
[Environment]::Exit(0)
'@)
    $startInfo = [Diagnostics.ProcessStartInfo]::new($script:pwsh)
    foreach ($argument in '-NoProfile', '-NonInteractive', '-File', $sender, '-TargetProcessId', "$TargetProcessId") { $startInfo.ArgumentList.Add($argument) }
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($startInfo)
    if (-not $process.WaitForExit(30000)) { $process.Kill(); throw 'FAIL: the Ctrl+C sender did not finish.' }
    Assert-True ($process.ExitCode -eq 0) "the Ctrl+C sender failed with exit code $($process.ExitCode)"
}

[void](New-Item -ItemType Directory -Path $script:workRoot)

# A process this suite starts outside any run. No run may stop it.
$sentinelInfo = [Diagnostics.ProcessStartInfo]::new($script:pwsh)
foreach ($argument in '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 900') { $sentinelInfo.ArgumentList.Add($argument) }
$sentinelInfo.UseShellExecute = $false
$sentinelInfo.CreateNoWindow = $true
$sentinel = [Diagnostics.Process]::Start($sentinelInfo)

try {
    # Positive control: status, resource names, and test failures get through on the stream they came from; noise and
    # stack frames are held back; the command's own exit code comes back.
    $case = 'interleaved output that fails with exit code 7'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'interleaved', '-ExitCode', '7')
    Assert-True ($result.ExitCode -eq 7) "$case returned $($result.ExitCode), not 7"
    Assert-Contains $result.Stdout "== $case ==" 'stdout'
    Assert-Contains $result.Stdout 'Started: pwsh' 'stdout'
    Assert-Contains $result.Stdout '[out] Grace pub-sub: provider AzureServiceBus; namespace <not shown for connection-string authentication>; topic fake-topic-1256; subscription fake-sub-1256' 'stdout'
    Assert-Contains $result.Stdout "[out] Using CosmosDB database 'fake-db-1256' and container 'fake-container-1256'." 'stdout'
    Assert-Contains $result.Stdout '[out]   Failed Grace.Fake.Tests.ReturnsServiceUnavailable [12 ms]' 'stdout'
    Assert-Contains $result.Stdout '[out]    Expected: 503 But was: 403' 'stdout'
    Assert-Contains $result.Stdout '[out] Failed!  - Failed:     1, Passed:     3' 'stdout'
    Assert-Contains $result.Stderr '[err] Now listening on: http://127.0.0.1:5999' 'stderr'
    Assert-Contains $result.Stderr "[err] fake.fsproj(3,1): error FS0039: The value 'fakeValue' is not defined." 'stderr'
    Assert-NotContains $result.Stdout '[err]' 'stdout'
    Assert-NotContains $result.Stderr '[out]' 'stderr'
    Assert-NotContains $result.Stdout 'noise:' 'stdout'
    Assert-NotContains $result.Stdout 'at Grace.Fake.Tests' 'stdout'
    Assert-Contains $result.Stdout 'Held back: 5 stdout line(s), 3 stderr line(s)' 'stdout'
    Assert-Contains $result.Stderr 'Last 5 of 5 held-back stdout line(s):' 'stderr'
    Assert-Contains $result.Stderr '  noise: stderr chatter 3' 'stderr'
    Assert-Contains $result.Stdout 'Teardown: stopped 0 owned process(es); 0 remain.' 'stdout'
    Assert-Contains $result.Stdout 'Result: the command exited with code 7; exit code 7.' 'stdout'
    Assert-NothingLeftRunning $result 1 $case
    Write-Pass $case

    $case = 'interleaved output that succeeds'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'interleaved')
    Assert-True ($result.ExitCode -eq 0) "$case returned $($result.ExitCode), not 0"
    Assert-Contains $result.Stdout '[out]    Expected: 503 But was: 403' 'stdout'
    Assert-NotContains $result.Stderr 'held-back' 'stderr'
    Assert-NotContains $result.Stderr 'noise:' 'stderr'
    Assert-Contains $result.Stdout 'Result: the command exited with code 0; exit code 0.' 'stdout'
    Assert-NothingLeftRunning $result 1 $case
    Write-Pass $case

    $case = 'a startup failure'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'startup-failure')
    Assert-True ($result.ExitCode -eq 3) "$case returned $($result.ExitCode), not 3"
    Assert-Contains $result.Stderr '[err] Unhandled exception. System.InvalidOperationException: Fake startup failure: the storage emulator at http://127.0.0.1:10000 did not answer.' 'stderr'
    Assert-Contains $result.Stderr '  noise: fake host booting' 'stderr'
    Assert-Contains $result.Stdout 'Result: the command exited with code 3; exit code 3.' 'stdout'
    Assert-NothingLeftRunning $result 1 $case
    Write-Pass $case

    $case = 'an unhandled exception'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'throw')
    Assert-True ($result.ExitCode -eq 1) "$case returned $($result.ExitCode), not 1"
    Assert-Contains $result.Stderr 'Fake unhandled failure in the child.' 'stderr'
    Assert-Contains $result.Stdout 'Result: the command exited with code 1; exit code 1.' 'stdout'
    Assert-NothingLeftRunning $result 1 $case
    Write-Pass $case

    $case = 'a child that is force-killed'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'kill-self')
    $killed = if ($IsWindows) { -1 } else { 137 }
    Assert-True ($result.ExitCode -eq $killed) "$case returned $($result.ExitCode), not $killed"
    Assert-Contains $result.Stdout '[out] Application started.' 'stdout'
    Assert-Contains $result.Stdout "Result: the command exited with code $killed; exit code $killed." 'stdout'
    Assert-NothingLeftRunning $result 1 $case
    Write-Pass $case

    $case = 'grandchildren that outlive a successful child'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'spawn') -WrapperOptions @('-GraceSeconds', '2')
    Assert-True ($result.ExitCode -eq 0) "$case returned $($result.ExitCode), not 0"
    Assert-Contains $result.Stdout 'Teardown: stopped 2 owned process(es); 0 remain.' 'stdout'
    Assert-Contains $result.Stdout 'Result: the command exited with code 0; exit code 0.' 'stdout'
    Assert-True ($result.Seconds -lt 40) "$case took $($result.Seconds)s"
    Assert-NothingLeftRunning $result 3 $case
    Write-Pass $case

    $case = 'a hang that reaches the time limit'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'spawn-hang') -WrapperOptions @('-TimeoutSeconds', '15', '-GraceSeconds', '2')
    Assert-True ($result.ExitCode -eq 124) "$case returned $($result.ExitCode), not 124"
    Assert-Contains $result.Stdout '[out] Now listening on: http://127.0.0.1:5997' 'stdout'
    Assert-Contains $result.Stdout 'Teardown: stopped 3 owned process(es); 0 remain.' 'stdout'
    Assert-Contains $result.Stdout 'Result: timed out after 15s; exit code 124.' 'stdout'
    Assert-NothingLeftRunning $result 3 $case
    Write-Pass $case

    $case = 'a run interrupted with Ctrl+C'
    if ($IsWindows) {
        $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'spawn-hang') -WrapperOptions @('-GraceSeconds', '3') -WhileRunning {
            param($Wrapper, $PidDirectory)
            Wait-PidFiles $PidDirectory 3
            Start-Sleep -Milliseconds 500
            Send-CtrlC $Wrapper.Id
        }
        Assert-True ($result.ExitCode -eq 130) "$case returned $($result.ExitCode), not 130"
        Assert-Contains $result.Stdout 'Result: interrupted; exit code 130.' 'stdout'
        Assert-Contains $result.Stdout '; 0 remain.' 'stdout'
        Assert-NothingLeftRunning $result 3 $case
        Write-Pass $case
    } else {
        Write-Output "SKIP: $case (the Ctrl+C sender is Windows-only)"
    }

    $case = 'the runner itself force-killed'
    if ($IsWindows) {
        $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'spawn-hang') -WhileRunning {
            param($Wrapper, $PidDirectory)
            Wait-PidFiles $PidDirectory 3
            $Wrapper.Kill()
        }
        Assert-Contains $result.Stdout 'Started: pwsh' 'stdout'
        Assert-NotContains $result.Stdout 'Result:' 'stdout'
        Assert-NothingLeftRunning $result 3 $case
        Write-Pass $case
    } else {
        Write-Output "SKIP: $case (only a Windows job object stops the group when the runner dies)"
    }

    $case = 'fake secrets in allowed lines, held-back lines, arguments, and the environment'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'secrets', '-Marker', 'SharedAccessKey=FAKEargument1256secret') `
        -Environment @{ FAKE1256_SERVICE_TOKEN = 'FAKEenvValue1256xyz' }
    Assert-True ($result.ExitCode -eq 1) "$case returned $($result.ExitCode), not 1"
    $all = $result.Stdout + $result.Stderr
    foreach ($secret in $script:fakeSecrets) { Assert-NotContains $all $secret 'the output' }
    Assert-Contains $result.Stdout '[out]   Failed Grace.Fake.Tests.SecretsStayHidden [3 ms]' 'stdout'
    Assert-Contains $result.Stdout 'Endpoint=sb://fake1256.servicebus.windows.net/;' 'stdout'
    Assert-Contains $result.Stdout 'SharedAccessKey=<redacted>' 'stdout'
    Assert-NotContains $result.Stdout 'at Grace.Fake.Tests.SecretsStayHidden' 'stdout'
    Assert-NotContains $result.Stdout '[out] noise:' 'stdout'
    Assert-Contains $result.Stdout '[out]   Failed Grace.Fake.Tests.EnvironmentValueStaysHidden [1 ms]' 'stdout'
    Assert-Contains $result.Stdout 'Authorization: <redacted>' 'stdout'
    Assert-Contains $result.Stdout 'Token <redacted-jwt> rejected' 'stdout'
    Assert-Contains $result.Stdout '[out]    the configured value was <redacted-env>' 'stdout'
    Assert-Contains $result.Stderr '[err] Unhandled exception. System.Exception: <redacted-grace-pat> leaked' 'stderr'
    Assert-Contains $result.Stderr 'AccountKey=<redacted>' 'stderr'
    Assert-Contains $result.Stderr 'GRACE_TOKEN=<redacted>' 'stderr'
    Assert-Contains $result.Stderr 'x-api-key: <redacted>' 'stderr'
    Assert-Contains $result.Stderr 'sig=<redacted>' 'stderr'
    Assert-Contains $result.Stderr '<redacted-token>' 'stderr'
    Assert-Contains $result.Stderr '<redacted-key>' 'stderr'
    Assert-Contains $result.Stderr 'noise: raw <redacted-env>' 'stderr'
    Assert-Contains $result.Stdout 'Started: pwsh' 'stdout'
    Assert-Contains $result.Stdout 'with 10 argument(s)' 'stdout'
    Assert-NothingLeftRunning $result 1 $case
    Write-Pass $case

    $case = 'a flood of allowed and long lines'
    $result = Invoke-Bounded -Case $case -ChildArguments @('-Mode', 'flood')
    Assert-True ($result.ExitCode -eq 0) "$case returned $($result.ExitCode), not 0"
    $printed = @($result.Stdout -split "`r?`n" | Where-Object { $_.StartsWith('[out] ') }).Count
    Assert-True ($printed -eq 200) "$case printed $printed allowed lines, not 200"
    Assert-Contains $result.Stdout '... (+4621 characters)' 'stdout'
    Assert-Contains $result.Stdout 'Allowed-line limit of 200 reached; 51 more allowed line(s) held back.' 'stdout'
    Assert-Contains $result.Stdout 'Held back: 51 stdout line(s), 500 stderr line(s); 1 line(s) shortened to 400 characters.' 'stdout'
    Assert-Bounded $result $case
    Assert-NothingLeftRunning $result 1 $case
    Write-Pass $case

    $case = 'a command that does not exist'
    $startInfo = [Diagnostics.ProcessStartInfo]::new($script:pwsh)
    foreach ($argument in '-NoProfile', '-NonInteractive', '-File', $script:wrapper, '-Label', $case, '--', 'grace-run-bounded-no-such-command-1256') { $startInfo.ArgumentList.Add($argument) }
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($startInfo)
    $stdout = $process.StandardOutput.ReadToEnd()
    $stderr = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    Assert-True ($process.ExitCode -eq 125) "$case returned $($process.ExitCode), not 125"
    Assert-Contains $stderr "run-bounded: The command 'grace-run-bounded-no-such-command-1256' was not found." 'stderr'
    Assert-Contains $stdout 'Result: the run did not start; exit code 125.' 'stdout'
    Write-Pass $case

    $case = 'a run inside the caller''s session is refused'
    $startInfo = [Diagnostics.ProcessStartInfo]::new($script:pwsh)
    foreach ($argument in '-NoProfile', '-NonInteractive', '-Command', "& '$($script:wrapper)' -Label refused -- pwsh; 'caller still running'; exit `$LASTEXITCODE") { $startInfo.ArgumentList.Add($argument) }
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($startInfo)
    $stdout = $process.StandardOutput.ReadToEnd()
    $stderr = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    Assert-True ($process.ExitCode -eq 125) "$case returned $($process.ExitCode), not 125"
    Assert-Contains $stderr 'Run this script as its own process' 'stderr'
    Assert-Contains $stdout 'caller still running' 'stdout'
    Write-Pass $case

    Assert-True (-not $sentinel.HasExited) 'a process started outside the runs was stopped'
    Write-Pass 'a process started outside the runs is still running'
} finally {
    if (-not $sentinel.HasExited) { $sentinel.Kill() }
    $sentinel.WaitForExit()
    # A failed case can leave fake processes behind; they are this suite's own, so it stops them.
    foreach ($survivor in @(Get-RunningFakeProcesses $script:workRoot)) {
        Write-Output "Stopping fake process $($survivor.Id) that a failed case left running."
        $survivor.Kill()
    }

    Remove-Item -LiteralPath $script:workRoot -Recurse -ErrorAction SilentlyContinue
}

Write-Output "All $($script:passed) run-bounded checks passed."
