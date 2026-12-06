<#
.SYNOPSIS
A synthetic child process for run-bounded.Tests.ps1. It prints fake data only.

.DESCRIPTION
Each mode imitates one way a validation child behaves: interleaved output on both streams, a startup failure, an
unhandled exception, a hang, a hang that ignores Ctrl+C, a forced exit, grandchildren, fake secret-shaped values, and
a flood of long lines. Every process writes its ID to <PidDirectory>/<id>.pid so the test can check it stopped.
#>
param(
    [Parameter(Mandatory)]
    [ValidateSet("interleaved", "startup-failure", "throw", "hang", "hang-ignore-interrupt", "kill-self", "spawn", "spawn-hang", "secrets", "flood")]
    [string]$Mode,

    [Parameter(Mandatory)]
    [string]$PidDirectory,

    [int]$ExitCode = 0,

    # Accepted and ignored: the test passes a fake secret here to prove arguments are never printed.
    [string]$Marker = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Write-FakeOut([string]$Text) { [Console]::Out.WriteLine($Text) }
function Write-FakeErr([string]$Text) { [Console]::Error.WriteLine($Text) }

[IO.File]::WriteAllText((Join-Path $PidDirectory "$PID.pid"), "$PID")

# Starts two grandchildren that ignore Ctrl+C and share this process's output pipes, and waits until they are running.
function Start-Grandchildren {
    $before = @(Get-ChildItem -LiteralPath $PidDirectory -Filter *.pid).Count
    foreach ($index in 1..2) {
        Start-Process -FilePath ([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName) -NoNewWindow -ArgumentList @(
            "-NoProfile", "-NonInteractive", "-File", $PSCommandPath, "-Mode", "hang-ignore-interrupt", "-PidDirectory", $PidDirectory
        ) | Out-Null
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while (@(Get-ChildItem -LiteralPath $PidDirectory -Filter *.pid).Count -lt $before + 2) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "The grandchildren did not start." }
        Start-Sleep -Milliseconds 100
    }

    Write-FakeOut "Spawned 2 grandchildren."
}

switch ($Mode) {
    "interleaved" {
        Write-FakeOut "noise: restoring packages for the fake solution"
        Write-FakeErr "noise: a warning nobody needs"
        Write-FakeOut "Grace pub-sub: provider AzureServiceBus; namespace <not shown for connection-string authentication>; topic fake-topic-1256; subscription fake-sub-1256; authentication connection string."
        Write-FakeErr "noise: stderr chatter 1"
        Write-FakeOut "Using CosmosDB database 'fake-db-1256' and container 'fake-container-1256'."
        Write-FakeErr "Now listening on: http://127.0.0.1:5999"
        Write-FakeOut "noise: stdout chatter 2"
        Write-FakeOut "  Failed Grace.Fake.Tests.ReturnsServiceUnavailable [12 ms]"
        Write-FakeOut "  Error Message:"
        Write-FakeOut "   Expected: 503 But was: 403"
        Write-FakeOut "  Stack Trace:"
        Write-FakeOut "     at Grace.Fake.Tests.ReturnsServiceUnavailable() in FakeTests.fs:line 42"
        Write-FakeErr "noise: stderr chatter 3"
        Write-FakeOut "Failed!  - Failed:     1, Passed:     3, Skipped:     0, Total:     4, Duration: 1 s - Grace.Fake.Tests.dll (net11.0)"
        Write-FakeErr "fake.fsproj(3,1): error FS0039: The value 'fakeValue' is not defined."
        Write-FakeOut "noise: stdout chatter 4"
        exit $ExitCode
    }
    "startup-failure" {
        Write-FakeOut "noise: fake host booting"
        Write-FakeErr "Unhandled exception. System.InvalidOperationException: Fake startup failure: the storage emulator at http://127.0.0.1:10000 did not answer."
        Write-FakeErr "   at Grace.Fake.Startup.Main(String[] args)"
        exit 3
    }
    "throw" {
        Write-FakeOut "noise: about to fail"
        throw [InvalidOperationException]::new("Fake unhandled failure in the child.")
    }
    "hang" {
        Write-FakeOut "Now listening on: http://127.0.0.1:5998"
        while ($true) { Start-Sleep -Milliseconds 200 }
    }
    "hang-ignore-interrupt" {
        Write-FakeOut "Now listening on: http://127.0.0.1:5997"
        try {
            while ($true) { Start-Sleep -Milliseconds 200 }
        } finally {
            # PowerShell does not interrupt a finally block, so Ctrl+C can't end this process.
            while ($true) { Start-Sleep -Milliseconds 200 }
        }
    }
    "kill-self" {
        Write-FakeOut "Application started."
        Write-FakeErr "noise: about to be killed"
        Stop-Process -Id $PID -Force
    }
    "spawn" {
        Start-Grandchildren
        exit $ExitCode
    }
    "spawn-hang" {
        Start-Grandchildren
        while ($true) { Start-Sleep -Milliseconds 200 }
    }
    "secrets" {
        $jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJmYWtlMTI1NiJ9.ZmFrZXNpZ25hdHVyZTEyNTY"
        Write-FakeOut "  Failed Grace.Fake.Tests.SecretsStayHidden [3 ms]"
        Write-FakeOut "  Error Message:"
        Write-FakeOut "   Connection failed for Endpoint=sb://fake1256.servicebus.windows.net/;SharedAccessKeyName=FakePolicy;SharedAccessKey=FAKEsak1256QwErTyUiOp0987="
        Write-FakeOut "   Request header Authorization: Bearer FAKEbearer1256abcdef"
        Write-FakeOut "   Token $jwt rejected"
        Write-FakeOut "  Stack Trace:"
        Write-FakeOut "     at Grace.Fake.Tests.SecretsStayHidden() in FakeTests.fs:line 7"
        Write-FakeErr "Unhandled exception. System.Exception: grace_pat_v1_RkFLRTEyNTY.fakepat1256fakepat.RkFLRVBBVDEyNTY leaked"
        Write-FakeErr "noise: DefaultEndpointsProtocol=https;AccountName=fake1256;AccountKey=FAKEaccountKey1256/abc+def==;EndpointSuffix=core.windows.net"
        Write-FakeErr "noise: GRACE_TOKEN=FAKEgraceToken1256value"
        Write-FakeErr "noise: x-api-key: FAKEapikey1256"
        Write-FakeOut "noise: https://fake1256.blob.core.windows.net/c/b?sv=2024-01-01&sig=FAKEsig1256Signature%3D"
        Write-FakeOut "noise: ghp_FAKEgithub1256TokenABCDEFGHIJKLMNOP"
        Write-FakeOut "noise: Q0FGRWtleTEyNTZGQUtFa2V5MTI1NkZBS0VrZXkxMjU2RkFLRWtleTEyNTY0NTY3ODkwYWJj"
        Write-FakeOut "  Failed Grace.Fake.Tests.EnvironmentValueStaysHidden [1 ms]"
        Write-FakeOut "  Error Message:"
        Write-FakeOut ("   the configured value was {0}" -f $env:FAKE1256_SERVICE_TOKEN)
        Write-FakeErr ("noise: raw {0}" -f $env:FAKE1256_SERVICE_TOKEN)
        exit 1
    }
    "flood" {
        Write-FakeOut ("Application started. " + ("x" * 5000))
        foreach ($index in 1..250) { Write-FakeOut ("Now listening on: http://127.0.0.1:{0}" -f (6000 + $index)) }
        foreach ($index in 1..500) { Write-FakeErr "noise: flood $index" }
        exit 0
    }
}
