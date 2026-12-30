# Build a disposable copy. Only -Hosted starts Aspire, one explicit case per test process.
[CmdletBinding()]
param([switch] $Hosted)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$root = [IO.Directory]::CreateTempSubdirectory('grace34-').FullName
$probe = [IO.Directory]::CreateDirectory("$root/probe").FullName
$test = 'src/Grace.Server.Tests/PromotionSet.Integration.Server.Tests.fs'
$project = 'src/Grace.Server.Tests/Grace.Server.Tests.fsproj'
Write-Host "Private build and evidence in $root"
git -C $repo rev-parse HEAD
git -C $repo archive --format=zip "--output=$root/source.zip" HEAD src scripts global.json .config
[IO.Compression.ZipFile]::ExtractToDirectory("$root/source.zip", $root)
foreach ($path in $test, $project, 'src/Grace.Server.Tests/PromotionSetRestart.Measurement.Tests.fs') {
    Copy-Item -LiteralPath "$repo/$path" -Destination "$root/$path"
}

# Require each expected insertion site before compiling the copy.
function Add-Probe {
    param([string] $File, [string] $Anchor, [string] $Code, [int] $Count = 1)
    $path = "$root/src/$File"
    $source = [IO.File]::ReadAllText($path)
    $pattern = '(?m)^( *)' + [regex]::Escape($Anchor) + '(?=\r?$)'
    $sites = [regex]::Matches($source, $pattern)
    if ($sites.Count -ne $Count) { throw "Expected $Count sites for $Anchor in $File, found $($sites.Count)" }
    $result = [regex]::Replace($source, $pattern, {
        param($site)
        $indent = $site.Groups[1].Value
        $extra = ($Code.Replace('PROBE', $probe.Replace('"','""')) -split '\r?\n') -join ([Environment]::NewLine + $indent)
        $site.Value + [Environment]::NewLine + $indent + $extra
    })
    [IO.File]::WriteAllText($path, $result)
}

# Suspend after the selected Reference returns, before another step or publication can start.
Add-Probe Grace.Actors/PromotionSet.Actor.fs 'let! createReferenceResult = this.CreatePromotionReference(step, isTerminal, basedOnReferenceId, metadata)' @'
match createReferenceResult with
| Ok saved ->
    let key = Path.Combine(@"PROBE", $"{promotionSetDto.PromotionSetId}.{index+1}")
    if File.Exists key then
        File.Move(key, key + ".claimed")
        File.WriteAllText(key + ".pending", $"{Environment.ProcessId} {saved.ReferenceId} {promotionSetDto.Status}")
        File.Move(key + ".pending", key + ".hit")
        do! Task.Delay(System.Threading.Timeout.Infinite)
| Error _ -> ()
'@
Add-Probe Grace.Actors/PromotionSet.Actor.fs 'committedTerminal <- appliedReference state.State' @'
File.WriteAllText(Path.Combine(@"PROBE", $"{promotionSetDto.PromotionSetId}.active"), string Environment.ProcessId)
'@
# Drop the HTTP response after the actor returned success, before result200Ok writes headers.
Add-Probe Grace.Server/PromotionSet.Server.fs '| Ok graceReturnValue ->' @'
    let key = IO.Path.Combine(@"PROBE", $"{promotionSetId}.ack")
    if context.Request.Path.Value = "/promotion-set/apply" && IO.File.Exists key then
        IO.File.Move(key, key + ".claimed")
        context.Abort()
        IO.File.WriteAllText(key + ".pending", $"{Environment.ProcessId} aborted")
        IO.File.Move(key + ".pending", key + ".hit")
'@
# Count completed writes. JSON length is a separate measurement from provider bytes and charges.
Add-Probe Grace.Actors/Reference.Actor.fs 'do! state.WriteStateAsync()' @'
let observed = ReferenceDto.UpdateDto referenceEvent referenceDto
let bytes = System.Text.Encoding.UTF8.GetByteCount(Grace.Shared.Utilities.serialize state.State)
System.IO.File.WriteAllText(System.IO.Path.Combine(@"PROBE", $"{observed.ReferenceId}.{System.Guid.NewGuid()}.ref"), $"{referenceEvent.Metadata.CorrelationId} {bytes} {observed.ReferenceType}")
'@
Add-Probe Grace.Actors/Branch.Actor.fs 'do! state.WriteStateAsync()' @'
System.IO.File.WriteAllText(System.IO.Path.Combine(@"PROBE", $"{Guid.NewGuid()}.branch"), string branchEvent.Metadata.CorrelationId)
'@ 2
Add-Probe Grace.Actors/Branch.Actor.fs 'do! state.ClearStateAsync()' @'
System.IO.File.WriteAllText(System.IO.Path.Combine(@"PROBE", $"{Guid.NewGuid()}.branch"), "clear")
'@
Add-Probe Grace.Actors/PromotionSet.Actor.fs 'do! state.WriteStateAsync()' @'
File.WriteAllText(Path.Combine(@"PROBE", $"{Guid.NewGuid()}.set"), string normalizedMetadata.CorrelationId)
'@
Add-Probe Grace.Actors/PromotionQueue.Actor.fs 'do! state.WriteStateAsync()' @'
System.IO.File.WriteAllText(System.IO.Path.Combine(@"PROBE", $"{System.Guid.NewGuid()}.queue"), string correlationId)
'@
# Includes re-publications. A successful send does not establish subscriber delivery.
Add-Probe Grace.Actors/Reference.Actor.fs 'do! referencePublicationSender.Value.SendMessageAsync(message)' @'
let published = ReferenceDto.UpdateDto referenceEvent ReferenceDto.Default
System.IO.File.WriteAllText(System.IO.Path.Combine(@"PROBE", $"{published.ReferenceId}.{System.Guid.NewGuid()}.sent"), message.MessageId)
'@

$previous = $env:GRACE_34_PROBE
Push-Location $root
try {
    dotnet build $project -c Release -m:2 -v:q
    if ($Hosted) {
        if ($env:GRACE_TEST_FIXED_PORTS) { throw 'Use the default run-isolated Aspire endpoints.' }
        $env:GRACE_34_PROBE = $probe
        $failed = @()
        foreach ($case in 'CommitSample','AfterFirst','AfterTerminal','LostResponse') {
            try {
                pwsh -NoProfile -File scripts/dotnet-test.ps1 $project -c Release --no-build --filter "FullyQualifiedName=Grace.Server.Tests.PromotionSetRestartMeasurements.ApplyRestart$case" --logger "trx;LogFileName=$case.trx" --results-directory $root
                [xml] $run = Get-Content -Raw "$root/$case.trx"
                if ($run.TestRun.ResultSummary.Counters.passed -ne '1') { throw "Expected one passing test for $case" }
            } catch {
                Write-Warning $_
                $failed += $case
            }
        }
        if ($failed.Count) { throw "Failed or missing results for $failed" }
    }
} finally {
    $env:GRACE_34_PROBE = $previous
    Pop-Location
}
