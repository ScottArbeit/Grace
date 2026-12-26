#Requires -Version 7.6
<#
.SYNOPSIS
Creates an editable variant of everything that instructs an agent working on Grace.
.DESCRIPTION
With no -From, it copies this computer's live setup. With -From, it copies an existing variant. Edit the copy, then
compare it with Invoke-AgentEval.ps1. A variant contains:

  global/CLAUDE.md          the user's global instructions
  project/                  files laid over the Grace checkout, starting with AGENTS.md
  skills/<name>/            every skill the agent can load
  settings.json             Claude Code settings, including hooks ({VARIANT} becomes the variant's path)
  append-system-prompt.md   text added to Claude Code's system prompt (starts empty)

Variants hold private instructions, so they live outside the repository.
.EXAMPLE
./New-AgentEvalVariant.ps1 baseline
./New-AgentEvalVariant.ps1 candidate -From baseline
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[\w.-]+$')][string] $Name,
    [string] $From,
    [string] $StateRoot = (Join-Path $HOME '.grace-agent-evals')
)
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'
$new = Join-Path $StateRoot "variants/$Name"
if (Test-Path -LiteralPath $new) { throw "Variant '$Name' already exists at $new." }
if ($From) {
    Copy-Item -LiteralPath (Join-Path $StateRoot "variants/$From") -Destination $new -Recurse
}
else {
    $repo = git -C $PSScriptRoot rev-parse --show-toplevel
    $null = New-Item -ItemType Directory -Force "$new/global", "$new/project", "$new/skills"
    Copy-Item (Join-Path $HOME '.claude/CLAUDE.md') "$new/global/CLAUDE.md"
    Copy-Item (Join-Path $repo 'AGENTS.md') "$new/project/AGENTS.md"
    foreach ($skill in Get-ChildItem (Join-Path $HOME '.claude/skills') -Directory) {
        $source = (Get-Item $skill.FullName).ResolveLinkTarget($true)?.FullName ?? $skill.FullName
        if (-not (Test-Path (Join-Path $source 'SKILL.md'))) { continue }
        # Skip large assets: the cases need a skill's instructions, not its media.
        foreach ($file in Get-ChildItem $source -Recurse -File | Where-Object { $_.Length -lt 200KB -and $_.FullName -notmatch '[\\/](node_modules|\.git)[\\/]' }) {
            $to = Join-Path "$new/skills/$($skill.Name)" ([IO.Path]::GetRelativePath($source, $file.FullName))
            $null = New-Item -ItemType Directory -Force (Split-Path $to)
            Copy-Item -LiteralPath $file.FullName $to
        }
    }
    '{ "defaultShell": "powershell" }' | Set-Content "$new/settings.json"
    '' | Set-Content "$new/append-system-prompt.md" -NoNewline
}
$new
