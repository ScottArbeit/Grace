[CmdletBinding()]
param(
    [switch]$Fast,
    [switch]$Full,
    [switch]$SkipFormat,
    [switch]$SkipBuild,
    [switch]$SkipTests,
    [switch]$ReportHostedTestNames,
    # With -Full, runs only one part of the tests. Validate gives each part of a pull request's tests its own runner.
    [ValidateSet("", "unit", "branch", "restart", "storage", "rest")]
    [string]$Shard = "",
    [string]$Configuration = "Release"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$startTime = Get-Date
$exitCode = 0
$script:nativeExitCode = 0
$formatDisabled = $true

function Get-GraceBuildProperties {
    $properties = @()

    if (-not [string]::IsNullOrWhiteSpace($env:GraceBuildKind)) {
        $properties += "-p:GraceBuildKind=$env:GraceBuildKind"
    }

    if (-not [string]::IsNullOrWhiteSpace($env:GraceBuildNumber)) {
        $properties += "-p:GraceBuildNumber=$env:GraceBuildNumber"
    }

    if (-not [string]::IsNullOrWhiteSpace($env:GraceSourceRevisionId)) {
        $properties += "-p:GraceSourceRevisionId=$env:GraceSourceRevisionId"
    }

    [string[]]$properties
}

function Write-Section([string]$Title) {
    Write-Host ""
    Write-Host ("== {0} ==" -f $Title)
}

function Get-FormatTargets {
    $targets = @()
    $git = Get-Command git -ErrorAction SilentlyContinue
    $separator = [System.IO.Path]::DirectorySeparatorChar
    $prefix = "src{0}" -f $separator
    $isCi = $env:GITHUB_ACTIONS -eq "true" -or $env:CI -eq "true"

    if ($isCi -and $null -ne $git) {
        $diffPaths = @()
        $event = $null

        if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_EVENT_PATH) -and (Test-Path $env:GITHUB_EVENT_PATH)) {
            try {
                $event = Get-Content $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
            } catch {
                $event = $null
            }
        }

        if ($env:GITHUB_EVENT_NAME -like "pull_request*") {
            $baseSha =
                if ($null -ne $event -and $null -ne $event.pull_request) { $event.pull_request.base.sha } else { $null }

            if ([string]::IsNullOrWhiteSpace($baseSha) -and -not [string]::IsNullOrWhiteSpace($env:GITHUB_BASE_SHA)) {
                $baseSha = $env:GITHUB_BASE_SHA
            }

            if (-not [string]::IsNullOrWhiteSpace($baseSha)) {
                $null = & git fetch --no-tags --depth=1 origin $baseSha 2>$null
                $diffPaths = & git diff --name-only $baseSha HEAD 2>$null
                if ($LASTEXITCODE -ne 0) {
                    $diffPaths = @()
                }
            }
        } elseif ($env:GITHUB_EVENT_NAME -eq "push") {
            $baseSha = if ($null -ne $event) { $event.before } else { $null }
            $headSha = if ($null -ne $event) { $event.after } else { $null }

            if ([string]::IsNullOrWhiteSpace($baseSha) -and -not [string]::IsNullOrWhiteSpace($env:GITHUB_EVENT_BEFORE)) {
                $baseSha = $env:GITHUB_EVENT_BEFORE
            }

            if ([string]::IsNullOrWhiteSpace($headSha) -and -not [string]::IsNullOrWhiteSpace($env:GITHUB_SHA)) {
                $headSha = $env:GITHUB_SHA
            }

            if (-not [string]::IsNullOrWhiteSpace($baseSha) -and -not [string]::IsNullOrWhiteSpace($headSha)) {
                $null = & git fetch --no-tags --depth=1 origin $baseSha $headSha 2>$null
                $diffPaths = & git diff --name-only $baseSha $headSha 2>$null
                if ($LASTEXITCODE -ne 0) {
                    $diffPaths = @()
                }
            }
        }

        if (-not $diffPaths -or $diffPaths.Count -eq 0) {
            $diffPaths = & git diff --name-only HEAD~1 HEAD 2>$null
            if ($LASTEXITCODE -ne 0) {
                $diffPaths = @()
            }
        }

        foreach ($path in $diffPaths) {
            if ([string]::IsNullOrWhiteSpace($path)) {
                continue
            }

            $path = $path -replace "[\\/]", $separator
            if (-not $path.StartsWith($prefix)) {
                continue
            }

            $extension = [System.IO.Path]::GetExtension($path).ToLowerInvariant()
            if ($extension -in @(".fs", ".fsi", ".fsx")) {
                $targets += $path
            }
        }

        return [string[]]($targets | Select-Object -Unique)
    }

    if ($null -ne $git) {
        $statusLines = & git status --porcelain
        foreach ($line in $statusLines) {
            if ([string]::IsNullOrWhiteSpace($line)) {
                continue
            }

            $path = $line.Substring(3)
            if ($path -match " -> ") {
                $path = $path.Split(" -> ")[-1]
            }

            $path = $path -replace "[\\/]", $separator
            if (-not $path.StartsWith($prefix)) {
                continue
            }

            $extension = [System.IO.Path]::GetExtension($path).ToLowerInvariant()
            if ($extension -in @(".fs", ".fsi", ".fsx")) {
                $targets += $path
            }
        }
    }

    [string[]]($targets | Select-Object -Unique)
}

function Invoke-External([string]$Label, [scriptblock]$Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "$Label failed with exit code $LASTEXITCODE."
    }
}

function Join-TestFilter([string[]]$Terms) {
    if ($null -eq $Terms -or $Terms.Length -eq 0) {
        throw "At least one test filter term is required."
    }

    $Terms -join "|"
}

function Get-FSharpProjectTypeFilterTerms([string]$ProjectPath) {
    if (-not (Test-Path $ProjectPath)) {
        throw "Test project '$ProjectPath' was not found."
    }

    $projectDirectory = Split-Path -Path $ProjectPath -Parent
    [xml]$project = Get-Content -Path $ProjectPath -Raw
    $terms = @()

    foreach ($compileItem in $project.SelectNodes("//Compile")) {
        $include = $compileItem.Include
        if ([string]::IsNullOrWhiteSpace($include)) {
            continue
        }

        $sourcePath = Join-Path $projectDirectory $include
        if (-not (Test-Path $sourcePath)) {
            throw "Compile item '$include' from '$ProjectPath' was not found."
        }

        $namespace = $null
        foreach ($line in Get-Content -Path $sourcePath) {
            if ($line -match '^\s*namespace\s+([A-Za-z0-9_.]+)') {
                $namespace = $Matches[1]
                continue
            }

            if ($line -match '^\s*type\s+(?!private\b)([A-Za-z_][A-Za-z0-9_]*)') {
                if ([string]::IsNullOrWhiteSpace($namespace)) {
                    continue
                }

                $terms += "FullyQualifiedName~$namespace.$($Matches[1])"
            }
        }
    }

    [string[]]($terms | Select-Object -Unique)
}

function Get-ServerUnitTestFilterTerms {
    $terms = Get-FSharpProjectTypeFilterTerms "src/Grace.Server.Unit.Tests/Grace.Server.Unit.Tests.fsproj"
    if ($terms.Length -eq 0) {
        throw "No server unit test filter terms were discovered."
    }

    [string[]]$terms
}

function Get-FastTestFilterTerms {
    $terms = @(
        "FullyQualifiedName~Grace.Authorization.Tests",
        "FullyQualifiedName~Grace.CLI.Tests",
        "FullyQualifiedName~Grace.Operations.Tests",
        "FullyQualifiedName~Grace.Types.Tests"
    )

    [string[]]($terms + (Get-ServerUnitTestFilterTerms))
}

function Get-FastTestFilter {
    Join-TestFilter (Get-FastTestFilterTerms)
}

# -Full runs every test with no time limit of its own, so one test that never finishes holds the job until its own
# timeout. The VSTest blame collector stops a test host that goes 10 minutes without a test starting or finishing, takes
# no dump, and writes a sequence file naming any test that started and didn't finish.
function Get-FullTestHangArguments([string]$ResultsDirectory) {
    [string[]]@(
        "--blame-hang",
        "--blame-hang-timeout", "10m",
        "--blame-hang-dump-type", "none",
        "--results-directory", $ResultsDirectory
    )
}

function Get-ReportableName([string]$Name) {
    $maxLength = 300
    $marker = "..."
    $clean = ($Name -replace "\p{C}", "?").Trim()
    if ($clean.Length -gt $maxLength) {
        $clean = $clean.Substring(0, $maxLength - $marker.Length) + $marker
    }

    $clean
}

# Names, from the blame collector's sequence files, each test that started and didn't finish, with its project. Prints
# a bounded list of names, never the files' contents. A folder or file it can't read is counted and skipped, so the tests
# it can find are still named; when it finds none, the phase is unknown, since what it couldn't read may name one.
function Write-FullTestHangReport([string]$ResultsDirectory) {
    $maxReported = 10
    $folderErrors = @()
    $sequenceFiles = @(
        if (Test-Path -LiteralPath $ResultsDirectory) {
            Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -Force -File -Filter "Sequence_*.xml" `
                -ErrorAction SilentlyContinue -ErrorVariable folderErrors
        }
    )

    $incomplete = @()
    $unreadable = 0
    foreach ($file in $sequenceFiles) {
        $settings = [System.Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        try {
            $reader = [System.Xml.XmlReader]::Create($file.FullName, $settings)
            try {
                $document = [System.Xml.XmlDocument]::new()
                $document.Load($reader)
            } finally {
                $reader.Dispose()
            }
        } catch {
            $unreadable++
            continue
        }

        foreach ($test in $document.SelectNodes("/TestSequence/Test[@Completed='False']")) {
            $name = $test.GetAttribute("Name")
            if ([string]::IsNullOrWhiteSpace($name)) {
                $name = $test.GetAttribute("DisplayName")
            }

            $project = [System.IO.Path]::GetFileNameWithoutExtension(($test.GetAttribute("Source") -replace "\\", "/").Split("/")[-1])
            $incomplete += [pscustomobject]@{ Name = $name; Project = $project }
        }
    }

    Write-Host ""
    foreach ($test in $incomplete | Select-Object -First $maxReported) {
        Write-Host ("Hang diagnostic: incomplete test: {0} (project {1})" -f (Get-ReportableName $test.Name), (Get-ReportableName $test.Project))
    }

    if ($incomplete.Count -gt $maxReported) {
        Write-Host ("Hang diagnostic: {0} more incomplete test(s) not listed." -f ($incomplete.Count - $maxReported))
    }

    if ($folderErrors.Count -gt 0) {
        Write-Host ("Hang diagnostic: {0} item(s) in the results folder could not be read." -f $folderErrors.Count)
    }

    if ($unreadable -gt 0) {
        Write-Host ("Hang diagnostic: {0} sequence file(s) could not be read." -f $unreadable)
    }

    if ($incomplete.Count -gt 0) {
        return
    }

    if ($folderErrors.Count -gt 0 -or $unreadable -gt 0) {
        Write-Host "Hang diagnostic: phase: unknown (results incomplete). What could not be read may name a test that was left running."
    } elseif ($sequenceFiles.Count -eq 0) {
        Write-Host "Hang diagnostic: no test was left running; the blame collector wrote no sequence file."
        Write-Host "Hang diagnostic: phase: outside any test (a failing test, or test host startup, fixture setup or teardown, or shutdown). The project summaries above show which project did not pass."
    } else {
        Write-Host ("Hang diagnostic: {0} sequence file(s) named no incomplete test." -f $sequenceFiles.Count)
    }
}

# A passing run leaves only empty folders. Removes them one at a time, deepest first, each with a delete that fails on a
# folder that isn't empty, so no file is ever removed. Anything it can't read or remove is kept, and cleanup never changes
# the test outcome.
function Remove-EmptyTestResultsDirectory([string]$ResultsDirectory) {
    try {
        if (-not (Test-Path -LiteralPath $ResultsDirectory)) {
            return
        }

        $readErrors = @()
        $entries = @(Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -Force -ErrorAction SilentlyContinue -ErrorVariable readErrors)
        if ($readErrors.Count -gt 0 -or @($entries | Where-Object { -not $_.PSIsContainer }).Count -gt 0) {
            Write-Host "Test results folder kept: it holds files or could not be fully read."
            return
        }

        $folders = @($entries | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object { $_.FullName }) + $ResultsDirectory
        foreach ($folder in $folders) {
            [System.IO.Directory]::Delete($folder, $false)
        }
    } catch {
        Write-Host "Test results folder kept: it could not be removed."
    }
}

# The Grace.Server.Tests classes that have a shard of their own, chosen so that the shards take about as long as each
# other. The rest shard runs every hosted class not named here, so a new or renamed class always runs in exactly one.
$hostedShards = [ordered]@{
    branch  = "BranchServer", "PhysicalDeletionAspireTests"
    restart = "SharedGraceServerRestartScenarios", "ContributorOwnedWorkGateServer", "DirectoryVersionServer"
    storage = "StorageUsageAspireTests", "CacheServerIntegrationTests", "ServiceBusEventingIntegrationTests", "ManifestCounterCapacityAspireTests", "VisibilityServer"
}

# Returns the arguments of each `dotnet test` command that a shard runs. With no shard, one command runs the solution.
# Only Grace.Server.Tests gets a filter. A filter would drop explicit tests from the other projects' results, and the
# PR outcome report reads those to find the grain tests that run in their own process.
function Get-FullTestCommand([string]$Shard) {
    $hostedProject = "src/Grace.Server.Tests/Grace.Server.Tests.fsproj"
    switch ($Shard) {
        "" { return , @("src/Grace.slnx") }
        "unit" {
            [xml]$solution = Get-Content -LiteralPath "src/Grace.slnx" -Raw
            foreach ($project in $solution.SelectNodes("//Project[contains(@Path, '.Tests/')]")) {
                if ("src/$($project.Path)" -ne $hostedProject) { , @("src/$($project.Path)") }
            }
        }
        "rest" {
            $classes = $hostedShards.Values | ForEach-Object { $_ }
            , @($hostedProject, "--filter", (($classes | ForEach-Object { "FullyQualifiedName!~Grace.Server.Tests.$_" }) -join "&"))
        }
        default {
            , @($hostedProject, "--filter", (($hostedShards[$Shard] | ForEach-Object { "FullyQualifiedName~Grace.Server.Tests.$_" }) -join "|"))
        }
    }
}

function Invoke-FullSolutionTests([string]$Configuration) {
    $runName = "{0:yyyyMMdd-HHmmss}-{1}" -f (Get-Date), [guid]::NewGuid().ToString("N").Substring(0, 8)
    $resultsDirectory = Join-Path (Get-Location).Path (Join-Path "TestResults/validate-full" $runName)
    $hangArguments = Get-FullTestHangArguments $resultsDirectory
    if ($ReportHostedTestNames) { $hangArguments += @("--logger", "trx") }

    # The exit code is read here, never through an exception, whatever the caller's preference. A failing project doesn't
    # stop the ones after it, and the first failure's code is kept.
    $PSNativeCommandUseErrorActionPreference = $false
    $testExitCode = 0
    foreach ($command in @(Get-FullTestCommand $Shard)) {
        $project, $filterArguments = $command
        $filterArguments = @($filterArguments | Where-Object { $_ })
        Write-Host ("Running: dotnet test `"{0}`" -c {1} --no-build --no-restore {2}" -f $project, $Configuration, (($hangArguments + $filterArguments) -join " "))
        dotnet test $project -c $Configuration --no-build --no-restore @hangArguments @filterArguments
        if ($testExitCode -eq 0) { $testExitCode = $LASTEXITCODE }
    }

    if ($ReportHostedTestNames) {
        try {
            & (Join-Path $PSScriptRoot "write-hosted-test-results.ps1") -ResultsDirectory $resultsDirectory -Checkout $env:GraceSourceRevisionId -PullRequestHead $env:GRACE_TEST_RESULTS_HEAD_SHA
        } catch {
            Write-Host "Named hosted test results could not be reported."
        }
    }

    if ($testExitCode -ne 0) {
        $script:nativeExitCode = $testExitCode
        # The report is best effort: it never changes the exit code.
        try {
            Write-FullTestHangReport $resultsDirectory
        } catch {
            Write-Host "Hang diagnostic: the report could not be completed."
        }

        throw "Grace solution tests failed with exit code $testExitCode."
    }

    Remove-EmptyTestResultsDirectory $resultsDirectory
}

function Invoke-SolutionTests([string]$Configuration, [bool]$UseFastFilter) {
    $testFilter = if ($UseFastFilter) { Get-FastTestFilter } else { $null }

    Write-Host "Test target: src/Grace.slnx"
    if ($UseFastFilter) {
        Write-Host ("Test filter: {0}" -f $testFilter)
    } else {
        Write-Host ($Shard ? "Test shard: $Shard." : "Test filter: none (-Full runs every test project in src/Grace.slnx).")
        Write-Host "Progress note: without -Shard, the Aspire-backed test assembly generally runs for 20-25 minutes after the faster assemblies finish."
        Write-Host "Progress note: VSTest may buffer test-host progress output; wait for the Grace.Server.Tests summary before treating quiet output as a hang."
        Write-Host "Hang timeout: a test host that goes 10 minutes without a test starting or finishing is stopped (no dump), and any unfinished test is named."
    }

    $previousServerCleanup = $env:GRACE_TEST_SERVER_CLEANUP
    $setServerCleanupForRun = -not $UseFastFilter -and [string]::IsNullOrWhiteSpace($env:GRACE_TEST_SERVER_CLEANUP)

    if ($setServerCleanupForRun) {
        $env:GRACE_TEST_SERVER_CLEANUP = "0"
        Write-Host "Server-side test cleanup: skipped for this validate.ps1 -Full run. Set GRACE_TEST_SERVER_CLEANUP=1 to enable it."
    }

    try {
        if ($UseFastFilter) {
            Write-Host ("Running: dotnet test `"src/Grace.slnx`" -c {0} --no-build --no-restore --filter `"{1}`"" -f $Configuration, $testFilter)
            Invoke-External "Grace solution tests" {
                dotnet test "src/Grace.slnx" -c $Configuration --no-build --no-restore --filter $testFilter
            }
        } else {
            Invoke-FullSolutionTests $Configuration
        }
    } finally {
        if ($setServerCleanupForRun) {
            if ($null -eq $previousServerCleanup) {
                Remove-Item Env:\GRACE_TEST_SERVER_CLEANUP -ErrorAction SilentlyContinue
            } else {
                $env:GRACE_TEST_SERVER_CLEANUP = $previousServerCleanup
            }
        }
    }
}

try {
    if (-not $Fast -and -not $Full) {
        $Fast = $true
    }

    if ($Fast -and $Full) {
        throw "Choose either -Fast or -Full, not both."
    }

    if ($Shard -and -not $Full) {
        throw "-Shard needs -Full."
    }

    if ($formatDisabled) {
#        Write-Section "Format"
#        Write-Host "Skipped (temporarily disabled pending full repo formatting)."
    } elseif (-not $SkipFormat) {
        Write-Section "Format"
        #Invoke-External "dotnet tool restore" { dotnet tool restore }

        $formatTargets = Get-FormatTargets
        if (-not $formatTargets -or $formatTargets.Length -eq 0) {
            Write-Host "No changed F# files detected. Skipping format check."
        } else {
            $separator = [System.IO.Path]::DirectorySeparatorChar
            $prefix = "src{0}" -f $separator
            $relativeTargets =
                $formatTargets
                | ForEach-Object { $_.Substring($prefix.Length) }

            Push-Location "src"
            try {
                & dotnet tool run fantomas --check @relativeTargets
                if ($LASTEXITCODE -ne 0) {
                    if ($LASTEXITCODE -eq 1) {
                        throw "Formatting drift detected. Run 'dotnet tool run fantomas --recurse .' from ./src to apply formatting."
                    }

                    throw "Fantomas failed with exit code $LASTEXITCODE."
                }
            } finally {
                Pop-Location
            }
        }
    } else {
        Write-Section "Format"
        Write-Host "Skipped (-SkipFormat)."
    }

    $graceBuildProperties = @(Get-GraceBuildProperties)

    if (-not $SkipBuild) {
        Write-Section "Build"
        Write-Host "Build properties: " -ForegroundColor Green -NoNewline
        if ($graceBuildProperties.Count -eq 0) {
            Write-Host "(none)" -ForegroundColor DarkYellow -NoNewline
        } else {
            $graceBuildProperties | ForEach-Object {
                Write-Host "$_; " -ForegroundColor DarkYellow -NoNewline
            }
        }
        Write-Host ""
        Invoke-External "Grace solution build" { dotnet build "src/Grace.slnx" -c $Configuration @graceBuildProperties }
    } else {
        Write-Section "Build"
        Write-Host "Skipped (-SkipBuild)."
    }

    if (-not $SkipTests) {
        Write-Section "Test"
        Invoke-SolutionTests $Configuration $Fast
    } else {
        Write-Section "Test"
        Write-Host "Skipped (-SkipTests)."
    }
} catch {
    $exitCode = if ($script:nativeExitCode -ne 0) { $script:nativeExitCode } else { 1 }
    $message =
        if ($null -ne $_.Exception -and -not [string]::IsNullOrWhiteSpace($_.Exception.Message)) {
            $_.Exception.Message
        } else {
            $_.ToString()
        }

    Write-Error ("Validation failed: {0}" -f $message)
} finally {
    $elapsed = (Get-Date) - $startTime
    Write-Host ""
    Write-Host ("Elapsed: {0:c}" -f $elapsed)

    if ($exitCode -ne 0) {
        exit $exitCode
    }
}
