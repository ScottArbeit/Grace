[CmdletBinding()]
param()
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

# Checks the diagnostic a timed-out isolated launch reports about listeners outside its stack, using only process
# tables and listener ids written here. Nothing here lists, starts, or queries a real process, port, or file: these
# checks import the module and call its pure functions. The diagnostic shows where a listener's ancestry was lost; it
# doesn't prove whether Aspire's orchestrator would stay inside a Windows job object.

Import-Module (Join-Path $PSScriptRoot '../DebugLocalIsolation.psm1') -Force
$script:failures = [Collections.Generic.List[string]]::new()

function Assert-That([string] $Case, [bool] $Condition, [string] $Detail = '') {
  if ($Condition) { Write-Output "PASS: $Case" } else { $script:failures.Add("$Case $Detail"); Write-Output "FAIL: $Case $Detail" }
}

$runId = 'wt-0000000000aa'
$otherRunId = 'wt-0000000000bb'
$marker = "--grace-isolated-run-id=$runId"
$t0 = [datetime]::new(2026, 12, 9, 12, 0, 0, [DateTimeKind]::Utc)
$launchedAt = $t0.AddMinutes(1)

function New-Process([int] $Id, [int] $Parent, $Minute, [string] $Name, [string] $CommandLine = '') {
  $created = if ($null -eq $Minute) { $null } else { $t0.AddMinutes($Minute) }
  [pscustomobject]@{ ProcessId = $Id; ParentProcessId = $Parent; CreationDate = $created; Name = $Name; CommandLine = $CommandLine }
}

# The launcher's state records the AppHost it started, as it does before the readiness wait.
$state = [pscustomobject]@{
  RunId     = $runId
  Processes = @([pscustomobject]@{ ProcessId = 102; CreatedTicks = $t0.AddMinutes(1).Ticks; Name = 'Grace.Aspire.AppHost.exe' })
}

function Get-Diagnostic($Table, [int[]] $Listeners) {
  Get-IsolatedListenerDiagnostic -RunId $runId -State $state -ProcessTable $Table -ListenerProcessIds $Listeners -LaunchedAtUtc $launchedAt
}

function Get-Verdict($Table, [int[]] $Listeners) {
  Test-IsolatedEndpointOwned -RunId $runId -State $state -Address 'http://127.0.0.1:50080' -AddressWrittenAtUtc $t0.AddMinutes(5) `
    -LaunchedAtUtc $launchedAt -ProcessTable $Table -ListenerProcessIds $Listeners
}

# Every diagnostic is built from these words, the counts, and punctuation, and nothing else.
$allowedWord = '^(\d+|listener|s|outside|this|stack|image|created|ancestry|stop|more|none|GraceServer|Dotnet|Dcp|DcpCtrl|AppHost|Other|Absent|BeforeLaunch|AfterLaunch|Unknown|ReachedOwned|ParentMissing|ParentIdReused|ParentNewerThanChild|BuildServer|ReachedRoot|DepthLimit)$'
function Test-OnlyFixedWords([string] $Text) {
  return @([regex]::Split($Text, '[^A-Za-z0-9]+') | Where-Object { $_ -ne '' -and $_ -notmatch $allowedWord }).Count -eq 0
}

# ----- An intact chain: the stack owns its listener, so there is nothing to describe -----

$intact = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-Process 103 102 2 'dcp.exe' 'dcp.exe start-apiserver --monitor 102'
  New-Process 104 103 3 'dcpctrl.exe' 'dcpctrl.exe run-controllers'
  New-Process 105 104 4 'Grace.Server.exe' 'C:\worktree\src\Grace.Server\bin\Debug\net11.0\Grace.Server.exe'
)
Assert-That 'an intact chain is owned' ((Get-Verdict $intact @(105)).Owned)
Assert-That 'an intact chain has no listener to describe' ($null -eq (Get-Diagnostic $intact @(105)))

# ----- A chain broken at DCP: the first dcp exited after starting the one that runs on -----

$brokenAtDcp = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-Process 108 103 2 'dcp.exe' 'dcp.exe start-apiserver --detached'
  New-Process 109 108 3 'dcpctrl.exe' 'dcpctrl.exe run-controllers'
  New-Process 110 109 4 'Grace.Server.exe' 'C:\worktree\src\Grace.Server\bin\Debug\net11.0\Grace.Server.exe'
)
$brokenDiagnostic = Get-Diagnostic $brokenAtDcp @(110)
Assert-That 'a chain broken at DCP names the lost parent and the ancestors still found' ($brokenDiagnostic -ceq '1 listener(s) outside this stack: #1 image=GraceServer created=AfterLaunch ancestry=DcpCtrl>Dcp stop=ParentMissing') "got: $brokenDiagnostic"
Assert-That 'a chain broken at DCP holds only fixed words' (Test-OnlyFixedWords $brokenDiagnostic) "got: $brokenDiagnostic"

# ----- The verdict is the same before and after the diagnostic, for the same inputs -----

$before = Get-Verdict $brokenAtDcp @(110)
$null = Get-Diagnostic $brokenAtDcp @(110)
$after = Get-Verdict $brokenAtDcp @(110)
Assert-That 'the diagnostic leaves the refusal as it was' ((-not $before.Owned) -and (-not $after.Owned) -and $before.Reason -ceq $after.Reason -and $before.Reason -match 'outside this stack') "before: $($before.Reason); after: $($after.Reason)"
Assert-That 'the diagnostic leaves the process table as it was' (@($brokenAtDcp).Count -eq 4 -and $brokenAtDcp[3].Name -ceq 'Grace.Server.exe')

# ----- A parent id another, newer process now holds -----

$reused = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-Process 120 121 4 'Grace.Server.exe' 'Grace.Server.exe'
  New-Process 121 1 9 'notepad.exe' 'notepad.exe'
)
$reusedDiagnostic = Get-Diagnostic $reused @(120)
Assert-That 'a parent id a newer process holds stops the walk as reused' ($reusedDiagnostic -ceq '1 listener(s) outside this stack: #1 image=GraceServer created=AfterLaunch ancestry=(none) stop=ParentIdReused') "got: $reusedDiagnostic"

# An older process whose parent id now names this stack's AppHost: the AppHost is newer than it.
$olderChild = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-Process 600 102 -5 'svchost.exe' 'svchost.exe -k netsvcs'
)
$olderDiagnostic = Get-Diagnostic $olderChild @(600)
Assert-That 'an owned parent newer than its child is named as such' ($olderDiagnostic -ceq '1 listener(s) outside this stack: #1 image=Other created=BeforeLaunch ancestry=(none) stop=ParentNewerThanChild') "got: $olderDiagnostic"

# ----- A shared build server never counts, and the walk says so -----

$buildServer = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-Process 130 102 2 'VBCSCompiler.exe' 'VBCSCompiler.exe -pipename:abc'
)
$buildServerDiagnostic = Get-Diagnostic $buildServer @(130)
Assert-That 'a build server listener stops the walk as a build server' ($buildServerDiagnostic -ceq '1 listener(s) outside this stack: #1 image=Other created=AfterLaunch ancestry=(none) stop=BuildServer') "got: $buildServerDiagnostic"

# ----- Depth stops at 8 ancestors -----

$deep = [Collections.Generic.List[object]]::new()
$deep.Add((New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"))
for ($id = 200; $id -le 211; $id++) { $deep.Add((New-Process $id ($id - 1) 2 'dotnet.exe' 'dotnet.exe')) }
$deepDiagnostic = Get-Diagnostic $deep @(211)
$deepAncestry = ([regex]::Match($deepDiagnostic, 'ancestry=([^ ]+)')).Groups[1].Value
Assert-That 'the walk reports at most 8 ancestors and says it stopped at the depth limit' (@($deepAncestry -split '>').Count -eq 8 -and $deepDiagnostic -match 'stop=DepthLimit$') "got: $deepDiagnostic"

# ----- At most 4 listeners are described, and the rest are counted -----

$many = [Collections.Generic.List[object]]::new()
$many.Add((New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"))
for ($id = 300; $id -le 305; $id++) { $many.Add((New-Process $id 0 0 'LM Studio.exe' '"C:\Program Files\LM Studio\LM Studio.exe" --port 1234')) }
$manyDiagnostic = Get-Diagnostic $many @(300, 301, 302, 303, 304, 305)
Assert-That 'six unowned listeners give four descriptions and +2 more' ($manyDiagnostic.StartsWith('6 listener(s) outside this stack: ') -and ([regex]::Matches($manyDiagnostic, '#\d ')).Count -eq 4 -and $manyDiagnostic.EndsWith('; +2 more')) "got: $manyDiagnostic"

# ----- An unapproved name is Other, and its raw name, path, and arguments never appear -----

Assert-That 'an unapproved image is Other with no name, path, port, or process id in the text' ($manyDiagnostic -match 'image=Other created=BeforeLaunch ancestry=\(none\) stop=ReachedRoot' -and
  $manyDiagnostic -notmatch 'LM Studio|Program Files|1234|30[0-5]' -and (Test-OnlyFixedWords $manyDiagnostic)) "got: $manyDiagnostic"

# ----- A listener whose creation time the table doesn't give -----

$unknownTime = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-Process 140 141 $null 'dotnet.exe' 'dotnet.exe Grace.Server.dll'
)
$unknownDiagnostic = Get-Diagnostic $unknownTime @(140)
Assert-That 'a listener with no creation time is Unknown' ($unknownDiagnostic -ceq '1 listener(s) outside this stack: #1 image=Dotnet created=Unknown ancestry=(none) stop=ParentMissing') "got: $unknownDiagnostic"

# ----- Launch timing compares the creation time with the launch time exactly: at the launch time or later is after it -----

function New-ProcessAt([int] $Id, [datetime] $Created) {
  [pscustomobject]@{ ProcessId = $Id; ParentProcessId = 0; CreationDate = $Created; Name = 'LM Studio.exe'; CommandLine = '' }
}
$aroundLaunch = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-ProcessAt 160 $launchedAt.AddMilliseconds(-5)
  New-ProcessAt 161 $launchedAt
)
$fiveBefore = Get-Diagnostic $aroundLaunch @(160)
$atLaunch = Get-Diagnostic $aroundLaunch @(161)
Assert-That 'a listener created 5 ms before the launch started before it' ($fiveBefore -match 'created=BeforeLaunch ') "got: $fiveBefore"
Assert-That 'a listener created exactly at the launch time started after it' ($atLaunch -match 'created=AfterLaunch ') "got: $atLaunch"

# ----- One owned and one foreign listener: the endpoint is still refused, and only the foreign one is described -----

$withForeign = @($intact) + @(New-Process 400 0 0 'LM Studio.exe' '"C:\Program Files\LM Studio\LM Studio.exe" --port 1234')
$foreignVerdict = Get-Verdict $withForeign @(105, 400)
$foreignDiagnostic = Get-Diagnostic $withForeign @(105, 400)
Assert-That 'an owned listener beside a foreign one is still refused' (-not $foreignVerdict.Owned -and $foreignVerdict.Reason -match 'process\(es\) 400 outside this stack') "reason: $($foreignVerdict.Reason)"
Assert-That 'only the foreign listener is described' ($foreignDiagnostic -ceq '1 listener(s) outside this stack: #1 image=Other created=BeforeLaunch ancestry=(none) stop=ReachedRoot') "got: $foreignDiagnostic"

# ----- Another run's marker grants nothing, and a listener that left the table is Absent -----

$otherRun = @(
  New-Process 102 1 1 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe $marker"
  New-Process 150 0 2 'Grace.Aspire.AppHost.exe' "Grace.Aspire.AppHost.exe --grace-isolated-run-id=$otherRunId"
  New-Process 151 150 3 'Grace.Server.exe' 'Grace.Server.exe'
)
$otherDiagnostic = Get-Diagnostic $otherRun @(151, 999)
Assert-That 'another run''s stack and a vanished listener are both described' ($otherDiagnostic -ceq '2 listener(s) outside this stack: #1 image=GraceServer created=AfterLaunch ancestry=AppHost stop=ReachedRoot; #2 image=Absent created=Unknown ancestry=(none) stop=ParentMissing') "got: $otherDiagnostic"

if ($script:failures.Count -gt 0) {
  throw "$($script:failures.Count) check(s) failed:`n$($script:failures -join "`n")"
}

Write-Output 'All isolated listener diagnostic checks passed.'
