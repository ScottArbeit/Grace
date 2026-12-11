[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Unit cases for generate-sdk-clients.ps1 that use temporary files only. Dot-sourcing loads its functions without
# running generation; the exact-rename helpers are then wrapped so a case can make one chosen rename fail.
. (Join-Path $PSScriptRoot 'generate-sdk-clients.ps1')

$script:FailFileMove = $null
$script:FailDirectoryMove = $null

function Move-ExactFile {
    param([string] $Source, [string] $Destination)
    if ($null -ne $script:FailFileMove -and (& $script:FailFileMove $Source)) {
        throw "Injected failure moving $Source."
    }

    [IO.File]::Move($Source, $Destination)
}

function Move-ExactDirectory {
    param([string] $Source, [string] $Destination)
    if ($null -ne $script:FailDirectoryMove -and (& $script:FailDirectoryMove $Source)) {
        throw "Injected failure moving $Source."
    }

    [IO.Directory]::Move($Source, $Destination)
}

function New-Fixture {
    $root = Join-Path ([IO.Path]::GetTempPath()) "grace-sdk-publish-test-$([guid]::NewGuid().ToString('N'))"
    $fixture = [pscustomobject]@{
        root = $root
        clientA = Join-Path $root 'client-a'
        clientB = Join-Path $root 'client-b'
        report = Join-Path $root 'generator-report.json'
        metadata = Join-Path $root 'metadata.txt'
    }

    Write-Utf8NoBomLfFile (Join-Path $fixture.clientA 'old-a.ts') "old a`n"
    Write-Utf8NoBomLfFile (Join-Path $fixture.clientB 'pkg/old_b.py') "old b`n"
    # Bytes the publisher never writes (CRLF, no final newline) show that a restore is byte-for-byte.
    [IO.File]::WriteAllBytes($fixture.report, [Text.Encoding]::UTF8.GetBytes("{`r`n  `"old`": true`r`n}"))
    [IO.File]::WriteAllBytes($fixture.metadata, [Text.Encoding]::UTF8.GetBytes("old metadata`r`n"))
    return $fixture
}

function New-ClientFiles {
    param([hashtable] $Entries)
    $files = [System.Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($key in $Entries.Keys) {
        $files[$key] = $Entries[$key]
    }

    return , $files
}

function Get-Clients {
    param($Fixture)
    return @(
        [pscustomobject]@{ directory = $Fixture.clientA; files = (New-ClientFiles @{ 'new-a.ts' = "new a`n"; 'models/m.ts' = "model`n" }) },
        [pscustomobject]@{ directory = $Fixture.clientB; files = (New-ClientFiles @{ 'pkg/new_b.py' = "new b`n" }) }
    )
}

function Get-GeneratedFileList {
    param($Fixture)
    return @(
        [pscustomobject]@{ path = $Fixture.report; text = "{ `"new`": true }`n" },
        [pscustomobject]@{ path = $Fixture.metadata; text = "new metadata`n" }
    )
}

# Every file and directory under the fixture root, with file contents hashed, so any change or leftover shows up.
function Get-TreeSnapshot {
    param([string] $Root)
    return @(Get-ChildItem -LiteralPath $Root -Recurse -Force | ForEach-Object {
            $relative = [IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/')
            if ($_.PSIsContainer) { "dir  $relative" } else { "file $relative $(Get-FileSha256 $_.FullName)" }
        } | Sort-Object -CaseSensitive)
}

function Invoke-Publish {
    param([object[]] $GeneratedFiles, [object[]] $Clients)
    $messages = & {
        try {
            Publish-GeneratedOutputs $GeneratedFiles $Clients
            'RESULT: succeeded'
        }
        catch {
            "RESULT: threw $($_.Exception.Message)"
        }
    } 6>&1
    return @($messages | ForEach-Object { "$_" })
}

$script:Passed = 0
$script:Failed = 0
function Invoke-Case {
    param([string] $Name, [scriptblock] $Body)
    $script:FailFileMove = $null
    $script:FailDirectoryMove = $null
    $fixture = New-Fixture
    try {
        & $Body $fixture
        $script:Passed++
        Write-Host "[PASS] $Name"
    }
    catch {
        $script:Failed++
        Write-Host "[FAIL] $Name`: $($_.Exception.Message)"
    }
    finally {
        Remove-Item -LiteralPath $fixture.root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Assert-True {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) {
        throw $Message
    }
}

function Assert-SameTree {
    param([string[]] $Expected, [string[]] $Actual)
    $difference = @(Compare-Object $Expected $Actual -CaseSensitive)
    Assert-True ($difference.Count -eq 0) "Tree changed: $(($difference | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')"
}

Invoke-Case 'Publishing every client and metadata file succeeds and leaves no staging or backup paths' {
    param($f)
    $messages = Invoke-Publish (Get-GeneratedFileList $f) (Get-Clients $f)
    Assert-True ($messages -contains 'RESULT: succeeded') "Publish failed: $($messages -join ' | ')"

    $expected = @(
        'dir  client-a', 'dir  client-a/models', "file client-a/models/m.ts $(Get-FileSha256 (Join-Path $f.clientA 'models/m.ts'))",
        "file client-a/new-a.ts $(Get-FileSha256 (Join-Path $f.clientA 'new-a.ts'))",
        'dir  client-b', 'dir  client-b/pkg', "file client-b/pkg/new_b.py $(Get-FileSha256 (Join-Path $f.clientB 'pkg/new_b.py'))",
        "file generator-report.json $(Get-FileSha256 $f.report)", "file metadata.txt $(Get-FileSha256 $f.metadata)"
    ) | Sort-Object -CaseSensitive
    Assert-SameTree $expected (Get-TreeSnapshot $f.root)
    Assert-True ([IO.File]::ReadAllText((Join-Path $f.clientA 'new-a.ts')) -ceq "new a`n") 'client-a was not published.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $f.clientB 'pkg/new_b.py')) -ceq "new b`n") 'client-b was not published.'
    Assert-True ([IO.File]::ReadAllText($f.report) -ceq "{ `"new`": true }`n") 'The report was not published.'
    Assert-True ([IO.File]::ReadAllText($f.metadata) -ceq "new metadata`n") 'The metadata was not published.'
}

Invoke-Case 'A single client publishes the same way when it is the only target' {
    param($f)
    $messages = Invoke-Publish (Get-GeneratedFileList $f) @((Get-Clients $f)[0])
    Assert-True ($messages -contains 'RESULT: succeeded') "Publish failed: $($messages -join ' | ')"
    Assert-True ([IO.File]::ReadAllText((Join-Path $f.clientA 'new-a.ts')) -ceq "new a`n") 'client-a was not published.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $f.clientB 'pkg/old_b.py')) -ceq "old b`n") 'client-b was touched.'
    Assert-True (@(Get-ChildItem -LiteralPath $f.root -Force | Where-Object Name -match '-[0-9a-f]{32}$').Count -eq 0) 'Staging or backup paths were left.'
}

Invoke-Case 'A swap failure on the last target restores every client, the report and the metadata byte-for-byte' {
    param($f)
    $before = Get-TreeSnapshot $f.root
    $script:FailFileMove = { param($source) $source -like "$($f.metadata).incoming-*" }.GetNewClosure()
    $messages = Invoke-Publish (Get-GeneratedFileList $f) (Get-Clients $f)
    Assert-True (@($messages | Where-Object { $_ -like 'RESULT: threw*' }).Count -eq 1) "Publish did not fail: $($messages -join ' | ')"
    Assert-True (@($messages | Where-Object { $_ -like '`[FAIL`] Publication failed: Injected failure moving*metadata.txt.incoming-*' }).Count -eq 1) "The failure was not reported: $($messages -join ' | ')"
    Assert-True (@($messages | Where-Object { $_ -like '`[FAIL`] Not *' }).Count -eq 0) "A path was reported unrestored: $($messages -join ' | ')"
    Assert-SameTree $before (Get-TreeSnapshot $f.root)
}

Invoke-Case 'A restore failure on one path still restores the rest and names the failed path' {
    param($f)
    $before = Get-TreeSnapshot $f.root
    $clientABefore = @($before | Where-Object { $_ -like '* client-a*' })
    $script:FailFileMove = { param($source) $source -like "$($f.metadata).incoming-*" }.GetNewClosure()
    $script:FailDirectoryMove = { param($source) $source -like "$($f.clientA).previous-*" }.GetNewClosure()
    $messages = Invoke-Publish (Get-GeneratedFileList $f) (Get-Clients $f)
    Assert-True (@($messages | Where-Object { $_ -like 'RESULT: threw*2 problem(s)*' }).Count -eq 1) "Publish did not fail with two problems: $($messages -join ' | ')"
    $notRestored = @($messages | Where-Object { $_ -like '`[FAIL`] Not restored: *' })
    Assert-True ($notRestored.Count -eq 1) "Expected one unrestored path: $($messages -join ' | ')"
    Assert-True ($notRestored[0] -like "*Not restored: $($f.clientA) (*previous copy kept at $($f.clientA).previous-*") "The unrestored path or its backup was not named: $($notRestored[0])"

    $after = Get-TreeSnapshot $f.root
    Assert-SameTree @($before | Where-Object { $_ -notlike '* client-a*' }) @($after | Where-Object { $_ -notlike '* client-a*' -and $_ -notlike '* client-a.previous-*' })
    Assert-True (-not (Test-Path -LiteralPath $f.clientA)) 'The rejected client-a output was left in place.'
    $backup = @(Get-ChildItem -LiteralPath $f.root -Directory -Force | Where-Object Name -like 'client-a.previous-*')
    Assert-True ($backup.Count -eq 1) 'The client-a backup was not kept.'
    $backupSnapshot = @(Get-TreeSnapshot $backup[0].FullName | ForEach-Object { $_ -replace '^(dir  |file )', '$1client-a/' })
    Assert-SameTree @($clientABefore | Where-Object { $_ -ne 'dir  client-a' }) $backupSnapshot
}

Invoke-Case 'Freshness enumeration skips caches and build output but still lists extra source files' {
    param($f)
    $client = Join-Path $f.root 'python-client'
    Write-Utf8NoBomLfFile (Join-Path $client 'models/model.py') "x = 1`n"
    $fresh = Get-TrackedGeneratedClientFiles $client
    Write-Utf8NoBomLfFile (Join-Path $client '__pycache__/__init__.cpython-313.pyc') 'bytecode'
    Write-Utf8NoBomLfFile (Join-Path $client 'models/__pycache__/model.cpython-313.pyc') 'bytecode'
    Write-Utf8NoBomLfFile (Join-Path $client 'build/lib/copy.py') "x = 1`n"
    Write-Utf8NoBomLfFile (Join-Path $client 'grace_sdk.egg-info/PKG-INFO') 'info'
    $withCaches = Get-TrackedGeneratedClientFiles $client
    Assert-True ((@($withCaches.Keys) -join ',') -ceq (@($fresh.Keys) -join ',')) "Caches were listed: $(@($withCaches.Keys) -join ', ')"

    Write-Utf8NoBomLfFile (Join-Path $client 'models/extra.py') "y = 2`n"
    Write-Utf8NoBomLfFile (Join-Path $client 'models/__pycache__.py') "z = 3`n"
    $withExtra = Get-TrackedGeneratedClientFiles $client
    Assert-True ($withExtra.ContainsKey('models/extra.py') -and $withExtra.ContainsKey('models/__pycache__.py') -and $withExtra.Count -eq 3) "Extra sources were not listed: $(@($withExtra.Keys) -join ', ')"
}

Invoke-Case 'Check rejects a case-only change to a recorded generator option in the report and passes the unchanged report' {
    param($f)
    # Check runs the real generator, so it runs against a temporary copy of the tracked SDK tree and projection.
    $sourceRoot = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
    $copyRoot = Join-Path $f.root 'repo'
    foreach ($relative in @(git -C $sourceRoot ls-files -- sdk src/OpenAPI/Grace.OpenAPI.3.1.2.yaml)) {
        $destination = Join-Path $copyRoot $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
        Copy-Item -LiteralPath (Join-Path $sourceRoot $relative) -Destination $destination
    }

    git init --quiet $copyRoot
    Assert-True ($LASTEXITCODE -eq 0) 'git init failed for the temporary copy.'

    function Invoke-CopyCheck {
        Push-Location $copyRoot
        try {
            $output = @(pwsh -NoProfile -File ./sdk/scripts/generate-sdk-clients.ps1 -Mode Check *>&1 | ForEach-Object { "$_" })
            return [pscustomobject]@{ exitCode = $LASTEXITCODE; failures = @($output | Where-Object { $_ -like '`[FAIL`]*' }) }
        }
        finally {
            Pop-Location
        }
    }

    $unchanged = Invoke-CopyCheck
    Assert-True ($unchanged.exitCode -eq 0 -and $unchanged.failures.Count -eq 0) "Check failed on the unchanged report: $($unchanged.failures -join ' | ')"

    $reportPath = Join-Path $copyRoot 'sdk/generated/generator-report.json'
    $report = [IO.File]::ReadAllText($reportPath)
    $option = '"supportsES6=true,importFileExtension=.js,modelPropertyNaming=original"'
    Assert-True (([regex]::Matches($report, [regex]::Escape($option))).Count -eq 1) 'The report fixture does not record the TypeScript generator option exactly once.'
    [IO.File]::WriteAllText($reportPath, $report.Replace($option, $option.Replace('modelPropertyNaming', 'modelpropertynaming')))

    $caseOnly = Invoke-CopyCheck
    Assert-True ($caseOnly.exitCode -ne 0) 'Check passed a case-only change to the report.'
    Assert-True ($caseOnly.failures.Count -eq 1 -and $caseOnly.failures[0] -match '^\[FAIL\] Stale sdk[\\/]generated[\\/]generator-report\.json\.$') "Check did not name only the report: $($caseOnly.failures -join ' | ')"
}

Write-Host "$script:Passed passed, $script:Failed failed."
if ($script:Failed -gt 0) {
    exit 1
}
