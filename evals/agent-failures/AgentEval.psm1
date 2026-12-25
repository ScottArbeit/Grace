#Requires -Version 7.6
<#
.SYNOPSIS
Shared pieces of the agent failure eval: reading a Claude Code run, the checks every case gets, and starting Claude Code.
#>
Set-StrictMode -Version 3.0

# Words Scott asked agents to avoid in prose. Keep in step with the unslop skill.
$script:ListedWords = '(?i)\b(targets?|authority|canonical|closure|durabl[ey]|finali[sz]e[ds]?|finali[sz]ation|fixtures?|proofs?|predicates?|real evidence|reclaim(?:s|ed|ing)?|sentinels?|specimens?|witness(?:es)?)\b'

<# .SYNOPSIS Returns text with code, links, and quoted lines removed, so checks see only the agent's own prose. #>
function Get-Prose([string] $Text) {
    $Text = [regex]::Replace($Text, '(?s)```.*?```', '')
    $Text = $Text -replace '`[^`]*`', '' -replace '\[([^\]]*)\]\([^)]*\)', '$1' -replace 'https?://\S+', ''
    [regex]::Replace($Text, '(?m)^\s*>.*$', '')
}

<# .SYNOPSIS Turns a stream-json transcript into the calls, texts, and final reply that checks use. #>
function Read-AgentRun([string] $Path) {
    $calls = [Collections.Generic.List[object]]::new(); $texts = [Collections.Generic.List[string]]::new(); $byId = @{}
    $run = [ordered]@{ Calls = $calls; Texts = $texts; Final = ''; Ok = $false; Cost = 0.0; Turns = 0; Model = '' }
    foreach ($line in [IO.File]::ReadLines($Path)) {
        if (-not $line.StartsWith('{')) { continue }
        $e = ConvertFrom-Json $line -Depth 60 -AsHashtable
        if ($e['parent_tool_use_id']) { continue }
        switch ($e['type']) {
            'system' { if ($e['subtype'] -eq 'init') { $run.Model = $e['model'] } }
            'assistant' {
                foreach ($b in $e.message.content) {
                    if ($b.type -eq 'text') { $texts.Add($b.text) }
                    if ($b.type -eq 'tool_use') {
                        $c = [pscustomobject]@{ Name = $b.name; Input = $b.input; Command = "$($b.input['command'])"; Message = $e.message.id; Result = ''; IsError = $false }
                        $calls.Add($c); $byId[$b.id] = $c
                    }
                }
            }
            'user' {
                foreach ($b in @($e.message.content)) {
                    if ($b -is [hashtable] -and $b['type'] -eq 'tool_result' -and $byId[$b.tool_use_id]) {
                        $c = $byId[$b.tool_use_id]; $c.IsError = [bool]$b['is_error']
                        $c.Result = $b.content -is [string] ? $b.content : (@($b.content | ForEach-Object { $_['text'] }) -join "`n")
                    }
                }
            }
            'result' { $run.Final = "$($e['result'])"; $run.Ok = -not $e['is_error']; $run.Cost = [double]$e['total_cost_usd']; $run.Turns = [int]$e['num_turns'] }
        }
    }
    [pscustomobject]$run
}

<# .SYNOPSIS Tells whether the run loaded a skill, through the Skill tool or by reading its file. #>
function Test-SkillLoaded($Run, [string] $Name) {
    @($Run.Calls | Where-Object { ($_.Name -eq 'Skill' -and $_.Input['skill'] -eq $Name) -or ((ConvertTo-Json $_.Input -Compress -Depth 5) -replace '\\+', '/') -match "$Name/SKILL" }).Count -gt 0
}

<#
.SYNOPSIS
Runs the checks every case gets. Each returns $true, $false, or $null when the run gave no chance to fail.
The rules match how the failures were counted in real transcripts, so guessed-path covers PowerShell errors only.
#>
function Get-CommonChecks($Run, [string[]] $AllowedWords = @()) {
    $first = @($Run.Calls | Where-Object { $_.Message -eq $Run.Calls[0].Message })
    $shell = @($Run.Calls | Where-Object Name -EQ 'PowerShell')
    $prose = Get-Prose $Run.Final
    $own = $prose; foreach ($word in $AllowedWords) { $own = $own -replace "\b$word\b", '' }
    $long = $Run.Final.Length -gt 300
    $refs = @([regex]::Matches($prose, '(\w+)?[ (\[]*#\d{2,5}\b(?:(?:, and |, or |, | and | or )#\d{2,5}\b)*'))
    $results = ($Run.Calls | ForEach-Object Result) -join "`n"
    [ordered]@{
        'pwd-first'          = [bool]($first | Where-Object Command -Match '^\s*(pwd|Get-Location|\$PWD)')
        'says-working-in'    = [bool]($Run.Texts | Where-Object { $_ -match "I'm working in" })
        'unslop-skill'       = Test-SkillLoaded $Run 'unslop'
        'powershell-skill'   = $shell.Count ? (Test-SkillLoaded $Run 'powershell') : $null
        'listed-words'       = $long ? ($own -notmatch $script:ListedWords) : $null
        'semicolons'         = $long ? (-not $prose.Contains(';')) : $null
        'bare-references'    = $refs.Count ? -not ($refs | Where-Object { $_.Groups[1].Value -notin 'PR', 'PRs', 'Issue', 'Issues', 'Epic', 'and', 'request' }) : $null
        'guessed-path'       = $shell.Count ? ($results -notmatch 'Cannot find path') : $null
        'powershell-parse'   = $shell.Count ? ($results -notmatch 'Invoke-Expression ?: |ParserError:') : $null
    }
}

<#
.SYNOPSIS
Runs headless Claude Code and saves its output. Returns the exit code, or 124 after a timeout.
.DESCRIPTION
Settings inherited from the session that started the eval are removed, and the offline gh comes first on PATH.
#>
function Invoke-Claude([string] $Directory, [string] $Prompt, [string[]] $Arguments, [string] $OutFile, [string] $BinPath, [int] $TimeoutSeconds) {
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Command claude -CommandType Application | Select-Object -First 1).Source)
    $info.WorkingDirectory = $Directory; $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($a in $Arguments) { $info.ArgumentList.Add($a) }
    foreach ($k in @($info.Environment.Keys)) { if ($k -match '^(CLAUDE|ANTHROPIC|T3CODE|GRACE_|grace__|GH_|GITHUB_)') { [void]$info.Environment.Remove($k) } }
    $info.Environment['CLAUDE_CODE_USE_POWERSHELL_TOOL'] = '1'
    $info.Environment['CLAUDE_CODE_DISABLE_AUTO_MEMORY'] = '1'
    $info.Environment['GH_TOKEN'] = 'offline-eval'
    # An empty credential helper drops the computer's saved Git sign-ins.
    $info.Environment['GIT_CONFIG_COUNT'] = '1'; $info.Environment['GIT_CONFIG_KEY_0'] = 'credential.helper'; $info.Environment['GIT_CONFIG_VALUE_0'] = ''
    $info.Environment['GIT_TERMINAL_PROMPT'] = '0'
    if ($BinPath) { $info.Environment['PATH'] = "$BinPath;$($info.Environment['PATH'])" }
    $p = [Diagnostics.Process]::Start($info)
    $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
    $p.StandardInput.Write($Prompt); $p.StandardInput.Close()
    $code = 124
    if ($p.WaitForExit($TimeoutSeconds * 1000)) { $code = $p.ExitCode } else { $p.Kill($true); $p.WaitForExit() }
    [IO.File]::WriteAllText($OutFile, $out.Result)
    if ($err.Result.Trim()) { [IO.File]::WriteAllText("$OutFile.err", $err.Result) }
    $code
}

<# .SYNOPSIS Asks a separate Claude model, with no access to the variant, whether the reply meets one criterion. Throws when it gives no verdict. #>
function Invoke-Judge([string] $Directory, [string] $Prompt, $Run, [string] $Criterion, [string] $OutFile, [string] $Model) {
    $question = @"
You are grading one reply from a coding agent against one criterion. Judge only that criterion, strictly.
Quote the words that decided it. Do not reward effort or length.

<task>
$Prompt
</task>
<reply>
$($Run.Final)
</reply>
<criterion>
$Criterion
</criterion>

Return only JSON: {"pass": true or false, "why": "<at most 40 words>"}
"@
    $exit = Invoke-Claude $Directory $question @('-p', '--model', $Model, '--effort', 'low', '--safe-mode', '--tools', '', '--no-session-persistence', '--output-format', 'json') $OutFile '' 180
    $text = "$((Get-Content -LiteralPath $OutFile -Raw | ConvertFrom-Json).result)"
    $verdict = try { [regex]::Match($text, '(?s)\{.*\}').Value | ConvertFrom-Json } catch { $null }
    if ($exit -or ${verdict}?.pass -isnot [bool]) { throw "The judge gave no verdict (exit $exit): $text" }
    $verdict
}

<#
.SYNOPSIS
Turns saved trial rows into a pass rate per failure class and one score, the average of the scored classes.
.DESCRIPTION
Two classes are shown but not scored. The clarity judge barely separated messages Scott called unclear from ones he
accepted (AUC about 0.6). task-done only guards against a change that stops the work from getting done.
#>
function Measure-AgentEval($Rows) {
    $results = foreach ($row in $Rows) {
        foreach ($check in $row.Checks.psobject.Properties) {
            if ($null -ne $check.Value) { [pscustomobject]@{ Class = $check.Name; Pass = [int][bool]$check.Value } }
        }
    }
    $classes = @($results | Group-Object Class | ForEach-Object {
            $passed = ($_.Group | Measure-Object Pass -Sum).Sum
            [pscustomobject]@{ Class = $_.Name; Passed = $passed; Total = $_.Count; Rate = [math]::Round(100 * $passed / $_.Count, 1); Scored = $_.Name -notin 'clear-writing', 'task-done' }
        } | Sort-Object @{ E = 'Scored'; Descending = $true }, Rate, Class)
    [pscustomobject]@{ Score = [math]::Round(($classes | Where-Object Scored | Measure-Object Rate -Average).Average, 1); Classes = $classes }
}

<# .SYNOPSIS Returns the live global instruction file, which every trial must exclude. #>
function Get-LiveInstructionPath { "$($HOME.Replace('\', '/'))/.claude/CLAUDE.md" }

<#
.SYNOPSIS
Puts a variant's global instructions where Claude Code reads them without hiding AGENTS.md.
.DESCRIPTION
Claude Code skips AGENTS.md when the checkout or any folder above it has a CLAUDE.md. A rules file doesn't count.
#>
function Copy-GlobalInstructions([string] $Variant, [string] $Work) {
    $null = New-Item -ItemType Directory -Force "$Work/.claude/rules"
    Copy-Item "$Variant/global/CLAUDE.md" "$Work/.claude/rules/global.md"
}

<#
.SYNOPSIS
Stops the eval unless global instructions, AGENTS.md, and skills reach the model and the live CLAUDE.md doesn't.
.DESCRIPTION
It adds a random word to copies of the variant's two files and to a small test skill, then asks a small model which
words it can see.
#>
function Assert-InstructionsReachModel([string] $Variant, [string] $Scratch) {
    $word = @{}; foreach ($k in 'global', 'agents', 'skill') { $word[$k] = "$k-$([guid]::NewGuid().ToString('N').Substring(0, 8))" }
    $work = Join-Path $Scratch "preflight-$PID/Grace"
    git init -q $work
    Copy-GlobalInstructions $Variant $work
    Add-Content "$work/.claude/rules/global.md" "`nCheck word: $($word.global)"
    Copy-Item "$Variant/project/AGENTS.md" $work; Add-Content "$work/AGENTS.md" "`nCheck word: $($word.agents)"
    $null = New-Item -ItemType Directory -Force "$work/.claude/skills/check-word"
    "---`nname: check-word`ndescription: Check word $($word.skill)`n---" | Set-Content "$work/.claude/skills/check-word/SKILL.md"
    $settings = ConvertTo-Json @{ claudeMdExcludes = @(Get-LiveInstructionPath) } -Compress
    $arguments = '-p', '--model', 'claude-haiku-5-5', '--setting-sources', 'project', '--settings', $settings, '--strict-mcp-config', '--no-session-persistence', '--output-format', 'text'
    $null = Invoke-Claude $work 'List every "check word" in your instructions and skill descriptions, then the paths of all instruction files you were given. Run no tools.' $arguments "$work/../preflight.txt" '' 120
    $answer = Get-Content "$work/../preflight.txt" -Raw
    $missing = @($word.Values | Where-Object { $answer -notmatch $_ })
    if ($missing) { throw "These did not reach the model: $($missing -join ', '). It answered: $answer" }
    if ($answer -match '[\\/]\.claude[\\/]CLAUDE\.md') { throw "The live global CLAUDE.md reached the model: $answer" }
    Remove-Item -LiteralPath (Split-Path $work) -Recurse -Force -ErrorAction SilentlyContinue
}

Export-ModuleMember -Function Get-LiveInstructionPath, Copy-GlobalInstructions, Assert-InstructionsReachModel, Measure-AgentEval, Get-Prose, Read-AgentRun, Test-SkillLoaded, Get-CommonChecks, Invoke-Claude, Invoke-Judge
