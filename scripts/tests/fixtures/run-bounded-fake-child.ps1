<#
.SYNOPSIS
A synthetic child process for run-bounded.Tests.ps1. It prints fake data only.

.DESCRIPTION
Each mode imitates one way a validation child behaves: interleaved output on both streams, a startup failure, an
unhandled exception, a hang, a hang that ignores Ctrl+C, a forced exit, grandchildren, fake secret-shaped values in
allowed lines and in held-back lines, and floods of output. Every process creates one empty <guid>.started file in
-StateDirectory, so the test can wait until all of them have started. The files are never used to find or stop a
process; the test stops processes only through the job object it put them in.
#>
param(
    [Parameter(Mandatory)]
    [ValidateSet("interleaved", "startup-failure", "throw", "hang", "hang-ignore-interrupt", "kill-self", "spawn", "spawn-hang", "secrets", "flood",
        "more-secrets", "flood-forever", "huge-line", "spawn-locked", "locked-hang")]
    [string]$Mode,

    [Parameter(Mandatory)]
    [string]$StateDirectory,

    [int]$ExitCode = 0,

    # Accepted and ignored: the test passes a fake secret here to prove arguments are never printed.
    [string]$Marker = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Write-FakeOut([string]$Text) { [Console]::Out.WriteLine($Text) }
function Write-FakeErr([string]$Text) { [Console]::Error.WriteLine($Text) }
function Get-StartedCount { @(Get-ChildItem -LiteralPath $StateDirectory -Filter *.started).Count }

[IO.File]::WriteAllText((Join-Path $StateDirectory "$([guid]::NewGuid().ToString('N')).started"), "")

# Starts two grandchildren that ignore Ctrl+C and share this process's output pipes, and waits until they are running.
function Start-Grandchildren {
    $before = Get-StartedCount
    foreach ($index in 1..2) {
        Start-Process -FilePath ([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName) -NoNewWindow -ArgumentList @(
            "-NoProfile", "-NonInteractive", "-File", "`"$PSCommandPath`"", "-Mode", "hang-ignore-interrupt", "-StateDirectory", "`"$StateDirectory`""
        ) | Out-Null
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ((Get-StartedCount) -lt $before + 2) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "The grandchildren did not start." }
        Start-Sleep -Milliseconds 100
    }

    # Both started markers are visible. Leave the other modes and the existing output alone.
    if ($Mode -eq 'spawn' -and $StateDirectory -cmatch '\\(grace-run-bounded-[0-9a-f]{32})\\spawn-state\z') {
        $ready = [Diagnostics.Stopwatch]::GetTimestamp()
        try {
            $map = [IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting("Local\$($Matches[1])", [IO.MemoryMappedFiles.MemoryMappedFileRights]::Write)
            try {
                $view = $map.CreateViewAccessor(0, 8, [IO.MemoryMappedFiles.MemoryMappedFileAccess]::Write)
                try { $view.Write(0, $ready) } finally { $view.Dispose() }
            } finally { $map.Dispose() }
        } catch { } # Leave a missing sample rather than failing the child.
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
        # Allowed lines whose fields carry fake secret-shaped or plain-word values. Each must be replaced by fixed text.
        $environmentValue = $env:FAKE1256_SERVICE_TOKEN
        Write-FakeOut "  Failed fake passphrase here [3 ms]"
        Write-FakeOut "  Failed Grace.Fake.Tests.ghp_FAKEgithub1256TokenABCDEFGHIJKLMNOP [4 ms]"
        Write-FakeOut "Using CosmosDB database '$environmentValue' and container 'FAKEcontainerKey1256abcdefghijklmnop'."
        Write-FakeOut "Now listening on: http://fake1256hostsecret:5996"
        Write-FakeOut "Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 5 ms - eyJhbGciOiJIUzI1NiJ9.dll (fakeframework1256)"
        Write-FakeErr "Unhandled exception. grace_pat_FAKEpat1256value: leaked"
        Write-FakeErr "FAKEfileKey1256abcdefghijklmnopqrst.fs(3,1): error FAKEKEY1256: The value 'FAKEmessage1256secret' is not defined."
        Write-FakeErr "Grace pub-sub: provider FAKEprovider1256secret; namespace fake1256.servicebus.windows.net; topic grace_pat_FAKEtopic1256; subscription FAKEsubKey1256abcdefghijklmnopqrstuvw; authentication managed identity."

        # Lines that are not on the allow-list, on both streams. None may be printed.
        Write-FakeOut "  Error Message:"
        Write-FakeOut "   Connection failed for Endpoint=sb://fake1256.servicebus.windows.net/;SharedAccessKeyName=FakePolicy;SharedAccessKey=FAKEsak1256QwErTyUiOp0987="
        Write-FakeOut "   Request header Authorization: Bearer FAKEbearer1256abcdef"
        Write-FakeOut "   Token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJmYWtlMTI1NiJ9.ZmFrZXNpZ25hdHVyZTEyNTY rejected"
        Write-FakeOut "noise: https://fake1256.blob.core.windows.net/c/b?sv=2024-01-01&sig=FAKEsig1256Signature%3D"
        Write-FakeOut "noise: Q0FGRWtleTEyNTZGQUtFa2V5MTI1NkZBS0VrZXkxMjU2RkFLRWtleTEyNTY0NTY3ODkwYWJj"
        Write-FakeOut ("noise: the configured value was {0}" -f $environmentValue)
        Write-FakeErr "noise: DefaultEndpointsProtocol=https;AccountName=fake1256;AccountKey=FAKEaccountKey1256/abc+def==;EndpointSuffix=core.windows.net"
        Write-FakeErr "noise: GRACE_TOKEN=FAKEgraceToken1256value"
        Write-FakeErr "noise: x-api-key: FAKEapikey1256"
        Write-FakeErr ("noise: raw {0}" -f $environmentValue)
        exit 1
    }
    "more-secrets" {
        # Allowed lines whose fields carry userinfo, query values, and parameter values.
        Write-FakeOut "Now listening on: http://fakeuser1256:FAKEuserinfo1256pw@127.0.0.1:5999/fake-path?fake=FAKEquery1256"
        Write-FakeOut '  Failed Grace.Fake.Tests.Params(password: "FAKEparam1256secret") [2 ms]'
        Write-FakeErr "Unhandled exception. System.Exception: login to https://u:FAKEuserinfo1256exception@fake.example failed"
        Write-FakeErr "Grace pub-sub: provider AzureServiceBus; namespace https://u:FAKEuserinfo1256ns@fake.example; topic fake-topic; subscription fake-sub; authentication connection string."

        # Lines that are not on the allow-list, on both streams. None may be printed.
        Write-FakeOut '   Server=fake1256;Password="FAKE quoted1256 secret value";Database=fake'
        Write-FakeOut "   ClientSecret="
        Write-FakeOut "   FAKEsplit1256value"
        Write-FakeOut '   Password="FAKEmulti1256 start'
        Write-FakeOut '   FAKEmulti1256end" after the quote'
        Write-FakeErr "noise: -----BEGIN PRIVATE KEY-----"
        Write-FakeErr "noise: FAKEpem1256line"
        Write-FakeErr "noise: -----END PRIVATE KEY-----"
        Write-FakeErr "noise: https://fakeuser1256:FAKEuserinfo1256noise@fake.example/"
        exit 1
    }
    "flood-forever" {
        # Writes as fast as the reader allows, on both streams, until it is stopped. Every 128 pairs of lines it records how
        # many it has written in flood.progress, so the test can see that output is still flowing.
        $line = "noise: " + ("y" * 200)
        $progress = Join-Path $StateDirectory "flood.progress"
        for ($written = 1L; ; $written++) {
            [Console]::Out.WriteLine($line)
            [Console]::Error.WriteLine($line)
            if ($written % 128 -eq 0) {
                try { [IO.File]::WriteAllText($progress, "$written") } catch [IO.IOException] { }
            }
        }
    }
    "huge-line" {
        # 200 million characters with no line break, then a normal line.
        $chunk = "z" * 1MB
        foreach ($index in 1..200) { [Console]::Out.Write($chunk) }
        [Console]::Out.WriteLine()
        Write-FakeOut "Application started."
        exit 0
    }
    "spawn-locked" {
        Start-Process -FilePath ([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName) -NoNewWindow -ArgumentList @(
            "-NoProfile", "-NonInteractive", "-File", "`"$PSCommandPath`"", "-Mode", "locked-hang", "-StateDirectory", "`"$StateDirectory`""
        ) | Out-Null
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while (-not (Test-Path -LiteralPath (Join-Path $StateDirectory "locked.ready"))) {
            if ([DateTime]::UtcNow -gt $deadline) { throw "The locked grandchild did not start." }
            Start-Sleep -Milliseconds 100
        }

        Write-FakeOut "Spawned a grandchild that denies access to itself."
        exit 0
    }
    "locked-hang" {
        # Denies every access right to everyone on this process, so another unelevated process can't open it. Only a
        # job's kill-on-close or termination can still stop it.
        Add-Type -Namespace GraceRunBoundedFake -Name Security -MemberDefinition @"
[DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out System.IntPtr descriptor, out uint size);
[DllImport("advapi32.dll", SetLastError = true)]
public static extern bool SetKernelObjectSecurity(System.IntPtr handle, uint information, System.IntPtr descriptor);
[DllImport("kernel32.dll")]
public static extern System.IntPtr GetCurrentProcess();
"@
        $descriptor = [IntPtr]::Zero
        $size = 0
        if (-not [GraceRunBoundedFake.Security]::ConvertStringSecurityDescriptorToSecurityDescriptorW("D:(D;;GA;;;WD)", 1, [ref]$descriptor, [ref]$size)) { throw "SDDL conversion failed." }
        if (-not [GraceRunBoundedFake.Security]::SetKernelObjectSecurity([GraceRunBoundedFake.Security]::GetCurrentProcess(), 4, $descriptor)) { throw "Locking the process failed." }
        [IO.File]::WriteAllText((Join-Path $StateDirectory "locked.ready"), "")
        # It ends itself after five minutes, far longer than any case waits, so even a failed containment can't leave
        # it running for good.
        $deadline = [DateTime]::UtcNow.AddMinutes(5)
        while ([DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 200 }
        exit 0
    }
    "flood" {
        Write-FakeOut ("Application started. " + ("x" * 5000))
        foreach ($index in 1..250) { Write-FakeOut ("Now listening on: http://127.0.0.1:{0}" -f (6000 + $index)) }
        foreach ($index in 1..500) { Write-FakeErr "noise: flood $index" }
        exit 0
    }
}
