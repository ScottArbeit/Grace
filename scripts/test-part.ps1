<#
.SYNOPSIS
Says which project and which tests belong to one part of the Full test suite.

.DESCRIPTION
Validate runs the Full suite on several machines at once, one part on each. validate.ps1 -Full -Part runs one part.

The unit part builds every project in src/Grace.slnx except Grace.Server.Tests, so a project that no test uses still has
to compile, and runs the tests in them. The other parts split Grace.Server.Tests by class, because its tests share one
Grace.Server and mostly run one at a time.

Each class or namespace listed below runs only in the part that lists it. The server-other part runs everything that no
part lists, so a new, renamed, or misspelled class still runs exactly once. To move work between the parts, compare the
"Run" times that write-hosted-test-results.ps1 prints at the end of each part, and move a class to a shorter part.

The script returns the part's Target (what to restore, build, and test, relative to the repository) and its Filter (a
VSTest filter, or an empty string for every test in the target). For the unit part it also writes the solution filter
that Target names.

.EXAMPLE
./scripts/test-part.ps1 -Part server-restart

.EXAMPLE
./scripts/test-part.ps1 -List

.EXAMPLE
./scripts/test-part.ps1 -List -ChangedPaths README.md, src/Grace.Types.Tests/Common.Types.Tests.fs
#>
[CmdletBinding(DefaultParameterSetName = "Part")]
param(
    [Parameter(Mandatory, ParameterSetName = "Part")][string]$Part,

    # Returns the name of every part instead.
    [Parameter(Mandatory, ParameterSetName = "List")][switch]$List,

    # The files that a pull request changes, relative to the repository. When none of them can affect Grace.Server.Tests,
    # the list has only the unit part. With no paths, the list has every part.
    [Parameter(ParameterSetName = "List")][AllowEmptyCollection()][string[]]$ChangedPaths = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$serverProject = "Grace.Server.Tests/Grace.Server.Tests.fsproj"
$otherServerPart = "server-other"

# Each entry is the start of a test's full name. The dot after a class name keeps BranchServer from also matching a
# class such as BranchServerCli. A class with constructor arguments has "(" there instead, so its entry has no dot.
$serverTests = [ordered]@{
    # The event tests read every event that earlier tests published, one at a time, and give up after 45 seconds. They
    # run first here, before the restart tests. Don't move them behind a class that publishes many events.
    "server-restart"  = @(
        "Grace.Server.Tests.ServiceBusEventingIntegrationTests."
        "Grace.Server.Tests.SharedGraceServerRestartScenarios."
    )
    "server-storage"  = @(
        "Grace.Server.TestDiagnostics."
        "Grace.Server.Tests.StorageUsageAspireTests."
        "Grace.Server.Tests.CacheServerIntegrationTests."
        "Grace.Server.Tests.DirectoryVersionServer."
        "Grace.Server.Tests.LibrarySizeDiagnosisHttpTests."
    )
    "server-branch"   = @(
        "Grace.Server.Tests.BranchServer."
        "Grace.Server.Tests.ContributorOwnedWorkGateServer"
        "Grace.Server.Tests.RepositoryReadRoutes."
        "Grace.Server.Tests.StorageManifestUploadSessionRoutes."
        "Grace.Server.Tests.VisibilityServer."
    )
    "server-deletion" = @(
        "Grace.Server.Tests.PhysicalDeletionAspireTests."
        "Grace.Server.Tests.PromotionSetRouteIntegrationTests."
    )
}

$parts = @("unit") + @($serverTests.Keys) + $otherServerPart

$source = Join-Path $PSScriptRoot "../src"

if ($List) {
    if ($ChangedPaths.Count -eq 0) { return $parts }
    # Files that no build of Grace.Server.Tests reads: Markdown, the generated SDK clients, and the project files and
    # *.Tests.fs files of the other test projects, except the files that Grace.Server.Tests links to from its own project
    # file. Every other file runs every part.
    $withoutServerTests = '\.md$|^sdk/|^src/(?!Grace\.Server\.Tests/)[^/]+\.Tests/(.+\.Tests\.(fs|cs)|[^/]+\.(fs|cs)proj)$'
    $projectPath = Join-Path $source $serverProject
    [xml]$project = Get-Content -LiteralPath $projectPath -Raw
    # Full paths, so each link matches however the project file writes it.
    $projectFolder = Split-Path $projectPath
    $linked = @($project.SelectNodes("//@Include").Value -replace '\\', '/' | ForEach-Object { [IO.Path]::GetFullPath($_, $projectFolder) })
    $needsServerTests = @($ChangedPaths | Where-Object {
            $_ -cnotmatch $withoutServerTests -or [IO.Path]::GetFullPath("../$_", $source) -in $linked
        }).Count -gt 0
    return $(if ($needsServerTests) { $parts } else { "unit" })
}
if ($Part -cnotin $parts) { throw "There is no test part named '$Part'. The parts are: $($parts -join ', ')." }

if ($Part -ceq "unit") {
    # Read from the solution, so a new project joins this part without a change here.
    [xml]$solution = Get-Content -LiteralPath (Join-Path $source "Grace.slnx") -Raw
    $allProjects = @($solution.SelectNodes("//Project") | ForEach-Object Path)
    $projects = @($allProjects | Where-Object { $_ -cne $serverProject })
    if ($projects.Count -ne $allProjects.Count - 1) { throw "src/Grace.slnx doesn't list $serverProject exactly once." }
    $solutionFilter = @{ solution = @{ path = "../Grace.slnx"; projects = $projects } }
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $source "obj")
    ConvertTo-Json -InputObject $solutionFilter -Depth 5 | Set-Content -LiteralPath (Join-Path $source "obj/unit-tests.slnf")
    return [pscustomobject]@{ Target = "src/obj/unit-tests.slnf"; Filter = "" }
}

$filter = if ($Part -ceq $otherServerPart) {
    @($serverTests.Values | ForEach-Object { $_ } | ForEach-Object { "FullyQualifiedName!~$_" }) -join "&"
} else {
    @($serverTests[$Part] | ForEach-Object { "FullyQualifiedName~$_" }) -join "|"
}

[pscustomobject]@{ Target = "src/$serverProject"; Filter = $filter }
