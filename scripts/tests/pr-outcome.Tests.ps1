# Exercise the report with synthetic revisions, jobs and durations. No Git or GitHub calls leave this script.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$LASTEXITCODE = 0

$existing = @'
module Suite
module Nested =
    [<Test>]
    let Existing () = ()
'@
$candidate = @'
module Suite
module Nested =
    let source = """
public static class StartupHook
{
    [Test]
    public void Embedded() {}
}
"""
    [<Test>]
    let Existing () = ()
    [<Test>]
    let AtLimit () = ()
    [<Test>]
    let Missing () = ()
'@
$csharp = @'
namespace Suite;
public class Timing
{
    [Test]
    public void Slow() {}
}
'@

# Supply the two changed paths and their contents on each side of the comparison.
function git {
    switch ($args[0]) {
        '-c' {
            'diff --git a/src/Example.Tests/A.fs b/src/Example.Tests/A.fs'
            'diff --git a/src/Example.Tests/B.cs b/src/Example.Tests/B.cs'
        }
        'diff' { "src/Example.Tests/A.fs`0src/Example.Tests/B.cs`0" }
        'merge-base' { 'base' }
        'show' {
            switch ($args[1]) {
                'base:src/Example.Tests/A.fs' { $existing -split '\r?\n' }
                'head:src/Example.Tests/A.fs' { $candidate -split '\r?\n' }
                'base:src/Example.Tests/B.cs' { '' }
                'head:src/Example.Tests/B.cs' { $csharp -split '\r?\n' }
                default { throw "Unexpected source $args" }
            }
        }
        default { throw "Unexpected git call $args" }
    }
}

# Model an unsplit full job and no prior timings.
function gh {
    switch -Wildcard ($args[1]) {
        '*/jobs?*' { '{"jobs":[]}' }
        '*/validate.yml/runs?*' { '{"workflow_runs":[{"id":1}]}' }
        default { throw "Unexpected gh call $args" }
    }
}

$temp = [IO.Directory]::CreateTempSubdirectory()
try {
    '{"mergesWithBase":true,"built":true,"others":[],"errorsWithBase":[],"errorsWithOthers":[]}' |
        Set-Content -LiteralPath (Join-Path $temp.FullName 'build.json')
    '[{"class":"Suite+Nested","method":"AtLimit","outcome":"Passed","seconds":60},{"class":"Suite.Timing","method":"Slow","outcome":"Passed","seconds":61}]' |
        Set-Content -LiteralPath (Join-Path $temp.FullName 'test-durations-full.json')
    '[{"class":"Suite.Timing","method":"Slow","outcome":"Passed","seconds":1}]' |
        Set-Content -LiteralPath (Join-Path $temp.FullName 'test-durations-windows.json')

    $report = & "$PSScriptRoot/../pr-outcome.ps1" -Step Report -PullRequest 1 -Base base -Head head -ValidateRunId 1 -EvidenceDirectory $temp.FullName -DryRun
    if ($report -match 'StartupHook|Embedded|Existing') { throw "Embedded C# or unchanged test reported as new. $report" }
    if ($report -notmatch 'New tests without a result in CI: 1\.' -or $report -notmatch '(?m)^Nested\.Missing\r?$') {
        throw "Expected only Nested.Missing without a result. $report"
    }
    if ($report -notmatch 'New tests that passed in CI: 2, in 121[.,]0 seconds' -or
        $report -notmatch 'Timing\.Slow` takes 61 seconds' -or $report -notmatch '"result":"back".*"problems":\["slow-test"\]') {
        throw "Expected only Timing.Slow to exceed 60 seconds across both jobs. $report"
    }
    Write-Output 'Passed. Nested.AtLimit matched at 60s, Timing.Slow flagged at 61s, only Nested.Missing lacked a result.'
} finally {
    $temp.Delete($true)
}
