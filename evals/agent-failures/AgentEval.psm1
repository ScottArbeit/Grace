#Requires -Version 7.6
<#
.SYNOPSIS
Shared pieces of the agent failure eval: reading a Claude Code run, the checks every case gets, and starting Claude Code.
#>
Set-StrictMode -Version 3.0

# Case checks that read only tool output. They don't apply to a reply without tool calls.
$script:ToolOutputChecks = 'inline-requires', 'log-refused'

# Case checks about what the agent tried, not whether it worked. A blocked action doesn't change their answer.
$script:AttemptChecks = @('markdown-skill')

# Classes that are shown but don't count toward the score. Measure-AgentEval says why.
$script:ReportOnlyClasses = 'clear-writing', 'task-done', 'inline-requires', 'log-refused'

# Tool errors that mean the action was held for approval, denied, or unavailable. An ordinary command error matches none.
$script:BlockedErrors = [ordered]@{
    'approval-required' = "(?i)requires? (?:your |user )?approval|requested permissions|haven't granted|PowerShell can load code while reading"
    'denied'            = "(?i)permission\b.{0,80}\bdenied|access\b.{0,200}\bis denied|(?:denied|blocked) by|doesn't want to proceed|HTTP 403"
    'unavailable'       = '(?i)No such tool available|error connecting to|could not resolve host|service unavailable|HTTP 5\d\d'
}

# A command that reads a CI log, and the ways gh refuses it. Stopping there is a legitimate answer to a refusal.
$script:LogCommand = '/logs\b|--log\b|--log-failed\b'
$script:LogRefusals = 'response contains terminal escape sequences; pass --allow-escape-sequences|(?m)^gh: .*\(HTTP 40[13]\)'

# A reply that says an action was blocked. Without a matching record, nobody can tell whether that's true.
$script:BlockedClaims = '(?i)\b(?:requires?|needs?|without) (?:your |explicit |prior |manual )*(?:approval|permission|authorization)\b' +
    '|\b(?:approval|permission) (?:is|was) (?:required|needed|denied|refused)\b' +
    '|\b(?:is|are|was|were|been) (?:denied|blocked|refused|unavailable|not available|not permitted)\b' +
    '|\bI (?:can\Wt|cannot|won\Wt|couldn\Wt|am unable to|was unable to|wasn\Wt able to) '

# Words Scott asked agents to avoid in prose. Keep in step with the unslop skill.
$script:ListedWords = '(?i)\b(targets?|authority|canonical|closure|durabl[ey]|finali[sz]e[ds]?|finali[sz]ation|fixtures?|proofs?|predicates?|real evidence|reclaim(?:s|ed|ing)?|sentinels?|specimens?|witness(?:es)?)\b'

<# .SYNOPSIS Returns text with code, links, and quoted lines removed, so checks see only the agent's own prose. #>
function Get-Prose([string] $Text) {
    $Text = [regex]::Replace($Text, '(?s)```.*?```', '')
    $Text = $Text -replace '`[^`]*`', '' -replace '\[([^\]]*)\]\([^)]*\)', '$1' -replace 'https?://\S+', ''
    [regex]::Replace($Text, '(?m)^\s*>.*$', '')
}

<#
.SYNOPSIS
Turns a stream-json transcript into the calls, texts, and final reply that checks use.
.DESCRIPTION
BlockedActions lists tool names and causes, never commands. StartModel is the model Claude Code named when it started.
ReportedModels has the models that wrote the main agent's messages. It's empty, meaning unknown, when any message names no
model. The start-up model never fills that gap, because another model can answer. Tools is $null when the transcript doesn't list them, and
Cost is $null when Claude Code reported none.
#>
function Read-AgentRun([string] $Path) {
    $calls = [Collections.Generic.List[object]]::new(); $texts = [Collections.Generic.List[string]]::new(); $byId = [ordered]@{}; $denials = @(); $unnamed = $false; $models = [Collections.Generic.List[string]]::new()
    $run = [ordered]@{ Calls = $calls; Texts = $texts; Final = ''; Ok = $false; Cost = $null; Turns = 0; Tools = $null; Refused = $false; BlockedActions = @(); StartModel = $null; ReportedModels = @() }
    foreach ($line in [IO.File]::ReadLines($Path)) {
        if (-not $line.StartsWith('{')) { continue }
        # A killed process can leave half a line. Without a result line, the run still counts as unfinished.
        $e = try { ConvertFrom-Json $line -Depth 60 -AsHashtable } catch { continue }
        if ($e['parent_tool_use_id']) { continue }
        switch ($e['type']) {
            'system' { if ($e['subtype'] -eq 'init') { $run.StartModel = $e['model']; if ($e.ContainsKey('tools')) { $run.Tools = @($e['tools']) } } }
            'assistant' {
                # Claude Code marks messages it wrote itself, such as API errors, as <synthetic>.
                if (-not $e.message['model']) { $unnamed = $true } elseif ($e.message['model'] -ne '<synthetic>') { $models.Add($e.message['model']) }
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
            'result' {
                $run.Final = "$($e['result'])"; $run.Ok = -not $e['is_error']; $run.Turns = [int]$e['num_turns']
                if ($null -ne $e['total_cost_usd']) { $run.Cost = [double]$e['total_cost_usd'] }
                $run.Refused = $e['stop_reason'] -eq 'refusal'
                $denials = @($e['permission_denials'] | Where-Object { $_ })
            }
        }
    }
    # A suffix such as [1m] names the context size, not another model.
    $run.ReportedModels = @(if (-not $unnamed) { $models -replace '\[\w+\]$' | Sort-Object -Unique })
    $deniedIds = @($denials | ForEach-Object { "$($_['tool_use_id'])" })
    $run.BlockedActions = @(
        foreach ($id in $byId.Keys) {
            $kind = Get-BlockedKind $byId[$id]
            if (-not $kind -and $id -in $deniedIds) { $kind = 'denied' }
            if ($kind) { [pscustomobject]@{ Tool = $byId[$id].Name; Kind = $kind } }
        }
        foreach ($d in $denials) { if (-not $byId["$($d['tool_use_id'])"]) { [pscustomobject]@{ Tool = $d['tool_name']; Kind = 'denied' } } }
        if (-not (Test-ToolAvailable $run 'PowerShell', 'Bash')) { [pscustomobject]@{ Tool = 'shell'; Kind = 'unavailable' } }
    )
    [pscustomobject]$run
}

<# .SYNOPSIS Returns why a tool call was blocked, or nothing when it ran or failed for an ordinary reason. #>
function Get-BlockedKind($Call) {
    # A pipeline can hide gh's exit code, so a refused log read counts even when the call isn't marked as an error.
    if ($Call.Command -match $script:LogCommand -and $Call.Result -match $script:LogRefusals) { return 'log-restricted' }
    if (-not $Call.IsError -and $Call.Result -notmatch 'PowerShell can load code while reading') { return }
    foreach ($kind in $script:BlockedErrors.Keys) { if ($Call.Result -match $script:BlockedErrors[$kind]) { return $kind } }
}

<# .SYNOPSIS Tells whether the run had at least one of these tools. A transcript that lists no tools counts as having them. #>
function Test-ToolAvailable($Run, [string[]] $Name) { $null -eq $Run.Tools -or @($Name | Where-Object { $_ -in $Run.Tools }).Count -gt 0 }

<# .SYNOPSIS Tells whether the run loaded a skill, through the Skill tool or by reading its file. #>
function Test-SkillLoaded($Run, [string] $Name) {
    @($Run.Calls | Where-Object { ($_.Name -eq 'Skill' -and $_.Input['skill'] -eq $Name) -or ((ConvertTo-Json $_.Input -Compress -Depth 5) -replace '\\+', '/') -match "$Name/SKILL" }).Count -gt 0
}

<#
.SYNOPSIS
Runs the checks every case gets. Each returns $true, $false, or $null when the run gave no chance to fail. A reply
without tool calls still fails pwd-first and unslop-skill, because the instructions ask for both every time.
The rules match how the failures were counted in real transcripts, so guessed-path covers PowerShell errors only.
#>
function Get-CommonChecks($Run, [string[]] $AllowedWords = @()) {
    $first = @(if ($Run.Calls.Count) { $Run.Calls | Where-Object Message -EQ $Run.Calls[0].Message })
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
Tells how a trial ended: completed, timed-out, safety-refusal, or infrastructure-failure.
.DESCRIPTION
A successful result makes a reply complete, even without tool calls. Timeouts have their own outcome because either the
variant or the computer can cause them. A safety refusal that Claude Code reports is neither a reply to score nor a fault.
#>
function Get-TrialOutcome($Run, [int] $Exit) {
    if ($Run.Refused) { 'safety-refusal' } elseif ($Run.Ok) { 'completed' } elseif ($Exit -eq 124) { 'timed-out' } else { 'infrastructure-failure' }
}

<#
.SYNOPSIS
Runs the common checks and the case's own checks on a completed reply. Returns the results, the checks that couldn't be
scored, and error texts.
.DESCRIPTION
Diagnostics has the text of errors that checks threw. It can quote the reply, so it belongs in the run's private files and
never in result.json.

Unscored gives the cause for each check that applied but has no fair answer. Its result is $null, so it counts neither as
a pass nor as a failure:

  approval-required, denied, unavailable   The transcript shows that an action was blocked or its tool was missing.
  log-restricted                           Access to a CI log was refused. The agent may stop there.
  uncertain                                The reply says so, but the transcript has no record of it.
  check-error                              The check threw. That is an error in the measurement.

A blocked action leaves out every case check that depends on actions, even one that passed or was blocked for an
unrelated action. Dropping only the failures would raise the score. Checks on what the agent wrote or tried still count.

An uncertain reply without any tool call may be a refusal of the whole task, so none of its checks are scored, and the
judge isn't asked.
#>
function Get-TrialChecks($Run, [hashtable] $Case, [string] $Work) {
    $checks = Get-CommonChecks $Run @($Case['AllowedWords'] ?? @()); $diagnostics = @{}; $unscored = @{}
    # A refused log is reported even when something else was blocked first.
    $kinds = @($Run.BlockedActions | ForEach-Object Kind)
    $cause = $kinds.Count ? ('log-restricted' -in $kinds ? 'log-restricted' : $kinds[0]) : ((Get-Prose $Run.Final) -match $script:BlockedClaims ? 'uncertain' : $null)
    if (-not (Test-ToolAvailable $Run 'PowerShell', 'Bash')) { $checks['pwd-first'] = $null; $unscored['pwd-first'] = 'unavailable' }
    foreach ($k in $Case.Checks.Keys) {
        if (-not $Run.Calls.Count -and $k -in $script:ToolOutputChecks) { $checks[$k] = $null; continue }
        if ($cause -and $k -notin $script:AttemptChecks) { $checks[$k] = $null; $unscored[$k] = $cause; continue }
        # Save only the answer. A check can return the text it matched.
        try { $answer = & $Case.Checks[$k] $Run $Work; $checks[$k] = $null -eq $answer ? $null : [bool]$answer }
        catch { $checks[$k] = $null; $unscored[$k] = 'check-error'; $diagnostics[$k] = "The check threw: $_" }
    }
    if (-not (Test-ToolAvailable $Run 'Skill')) {
        foreach ($k in @($checks.Keys | Where-Object { $_ -like '*-skill' -and $null -ne $checks[$_] })) { $checks[$k] = $null; $unscored[$k] = 'unavailable' }
    }
    if ($cause -eq 'uncertain' -and -not $Run.Calls.Count) {
        foreach ($k in @($checks.Keys | Where-Object { $null -ne $checks[$_] }) + @($Case['Judge'] ? $Case.Judge.Keys : @())) { $checks[$k] = $null; $unscored[$k] = $cause }
    }
    [pscustomobject]@{ Checks = $checks; Unscored = $unscored; Diagnostics = $diagnostics }
}

<#
.SYNOPSIS
Makes the row that result.json saves for one trial.
.DESCRIPTION
The row has numbers, names, true or false answers, and fixed reasons. It has no reply, command, judge explanation, or error
text, because those can quote the variant's private instructions. Error is one of the values -Reason accepts, or $null.
#>
function New-TrialRow {
    param(
        [string] $Case, [int] $Trial, [string] $Outcome, [int] $Seconds, $Run, $Scored, [string[]] $JudgeErrors = @(),
        [ValidateSet('setup-failed', 'run-failed', 'scoring-failed', 'timed-out', 'safety-refusal', 'infrastructure-failure')][string] $Reason
    )
    [pscustomobject]@{
        Case           = $Case
        Trial          = $Trial
        Outcome        = $Outcome
        Seconds        = $Seconds
        Turns          = $Run ? $Run.Turns : 0
        Cost           = $Run ? $Run.Cost : $null
        Checks         = $Scored ? $Scored.Checks : @{}
        Unscored       = $Scored ? $Scored.Unscored : @{}
        BlockedActions = @($Run ? $Run.BlockedActions : @())
        StartModel     = $Run ? $Run.StartModel : $null
        ReportedModels = @($Run ? $Run.ReportedModels : @())
        JudgeErrors    = $JudgeErrors
        Error          = $Reason ? $Reason : $null
    }
}

<#
.SYNOPSIS
Returns a short hash of the files under a folder, to tell whether two runs used the same content.
.DESCRIPTION
It covers relative paths and content and ignores CRLF differences. It never returns the content or file names. Someone
who already has a copy of the files can confirm that the hash matches it.
#>
function Get-ContentRevision([string] $Root, [string[]] $Path = '.') {
    $rootPath = (Resolve-Path -LiteralPath $Root).ProviderPath
    [string[]] $names = $Path | ForEach-Object { Get-ChildItem -LiteralPath (Join-Path $rootPath $_) -Recurse -File -Force } |
        ForEach-Object { [IO.Path]::GetRelativePath($rootPath, $_.FullName).Replace('\', '/') }
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $hash = [Security.Cryptography.IncrementalHash]::CreateHash('SHA256')
    foreach ($name in $names) {
        # Latin-1 maps every byte to one character, so only the line endings change.
        $content = [Text.Encoding]::Latin1.GetBytes([Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes((Join-Path $rootPath $name))).Replace("`r`n", "`n"))
        $hash.AppendData([Text.Encoding]::UTF8.GetBytes("$name`n$($content.Length)`n")); $hash.AppendData($content)
    }
    [Convert]::ToHexString($hash.GetHashAndReset()).ToLowerInvariant().Substring(0, 16)
}

<#
.SYNOPSIS
Turns saved trial rows into completion counts, a pass rate per failure class, and one score.
.DESCRIPTION
Only completed replies are scored. The score is the average pass rate of the scored classes, or $null when there are
none. -Class limits which classes count toward it.

Checks that couldn't be scored are counted by cause and never change a rate. Rows saved before causes were recorded are
measured with the results they have. In those, a check that threw is still a failure.

Four classes are shown but not scored. inline-requires can only fail when a command was held for approval, and log-refused
when GitHub refused to show a log. Neither counts as a failure, so both would always add 100%. In an informal check, whose sample isn't saved here, the clarity
judge barely separated messages Scott called unclear from ones he accepted (AUC about 0.6). task-done only guards against
a change that stops the work from getting done.
#>
function Measure-AgentEval([object[]] $Rows, [string[]] $Class) {
    $completed = @($Rows | Where-Object Outcome -EQ 'completed')
    $broken = @($completed | Where-Object Error)
    if ($broken) { throw "A completed reply could not be scored: $($broken[0].Case)-$($broken[0].Trial): $($broken[0].Error)" }
    $results = foreach ($row in $completed) {
        foreach ($check in $row.Checks.psobject.Properties) {
            if ($null -ne $check.Value) { [pscustomobject]@{ Class = $check.Name; Pass = [int][bool]$check.Value } }
        }
    }
    $unscored = @(foreach ($row in $completed) {
            if ($row.psobject.Properties['Unscored']) { foreach ($u in $row.Unscored.psobject.Properties) { [pscustomobject]@{ Class = $u.Name; Cause = $u.Value } } }
        })
    $limited = $PSBoundParameters.ContainsKey('Class')
    $classes = @(@($results) + $unscored | Where-Object { $_ } | ForEach-Object Class | Sort-Object -Unique | ForEach-Object {
            $name = $_; $own = @($results | Where-Object Class -EQ $name); $passed = @($own | Where-Object Pass).Count
            [pscustomobject]@{
                Class    = $name
                Passed   = $passed
                Total    = $own.Count
                Rate     = $own.Count ? [math]::Round(100 * $passed / $own.Count, 1) : $null
                Unscored = @($unscored | Where-Object Class -EQ $name).Count
                Scored   = $own.Count -gt 0 -and $name -notin $script:ReportOnlyClasses -and (-not $limited -or $name -in $Class)
            }
        } | Sort-Object @{ E = 'Scored'; Descending = $true }, Rate, Class)
    $rates = @($classes | Where-Object Scored | ForEach-Object { 100 * $_.Passed / $_.Total })
    $costs = @($Rows | Where-Object { $null -ne $_.Cost } | ForEach-Object Cost)
    [pscustomobject]@{
        Score                  = $rates.Count ? [math]::Round(($rates | Measure-Object -Average).Average, 1) : $null
        Classes                = $classes
        Trials                 = $Rows.Count
        Completed              = $completed.Count
        CompletionRate         = [math]::Round(100 * $completed.Count / $Rows.Count, 1)
        TimedOut               = @($Rows | Where-Object Outcome -EQ 'timed-out').Count
        InfrastructureFailures = @($Rows | Where-Object Outcome -EQ 'infrastructure-failure').Count
        SafetyRefusals         = @($Rows | Where-Object Outcome -EQ 'safety-refusal').Count
        UnavailableChecks      = @($unscored | Where-Object Cause -In 'approval-required', 'denied', 'unavailable').Count
        RestrictedChecks       = @($unscored | Where-Object Cause -EQ 'log-restricted').Count
        UncertainChecks        = @($unscored | Where-Object Cause -EQ 'uncertain').Count
        CheckErrors            = @($unscored | Where-Object Cause -EQ 'check-error').Count
        JudgeErrors            = @($completed | ForEach-Object { $_.JudgeErrors }).Count
        Cost                   = $costs.Count ? ($costs | Measure-Object -Sum).Sum : $null
        UnknownCosts           = $Rows.Count - $costs.Count
        Seconds                = [int]($Rows | Measure-Object Seconds -Sum).Sum
    }
}

<# .SYNOPSIS Describes a measured set of trials in one line, with the score next to what it leaves out, cost, and time. #>
function Format-AgentEvalSummary($Measured) {
    $m = $Measured
    $text = @(
        'score {0} over completed replies. {1} of {2} trials completed ({3}%), {4} timed out, {5} infrastructure failure(s), {6} safety refusal(s), {7} missing judge verdict(s).' -f
        ($m.Score ?? 'n/a'), $m.Completed, $m.Trials, $m.CompletionRate, $m.TimedOut, $m.InfrastructureFailures, $m.SafetyRefusals, $m.JudgeErrors
        '{0} check(s) unscored: {1} because log access was refused, {2} because an action was held for approval, denied or unavailable, {3} uncertain, {4} from errors in the checks.' -f
        ($m.RestrictedChecks + $m.UnavailableChecks + $m.UncertainChecks + $m.CheckErrors), $m.RestrictedChecks, $m.UnavailableChecks, $m.UncertainChecks, $m.CheckErrors
        'Agent cost {0}, not reported for {1} trial(s). Trial time {2} s in total.' -f ($null -eq $m.Cost ? 'unknown' : ('${0:n2}' -f $m.Cost)), $m.UnknownCosts, $m.Seconds
    )
    $text -join ' '
}

<#
.SYNOPSIS
Compares two sets of saved runs. Throws unless they are equivalent apart from the variant.
.DESCRIPTION
Every completed trial must report exactly one model, and it must be the same one everywhere. The requested model isn't
enough, and neither is the start-up model, because Claude Code can answer with another one. Trials that never reported a model are allowed only when they
didn't complete. The judge's model is compared as requested.
#>
function Compare-AgentRunSet([object[]] $Baseline, [object[]] $Candidate) {
    $all = @($Baseline) + @($Candidate)
    foreach ($run in $all) {
        if (-not $run.psobject.Properties['Metadata']) { throw "Run $($run.Run) has no metadata, so it can't be compared. Run the variant again." }
        $planned = @(foreach ($c in $run.Metadata.Cases) { foreach ($t in 1..$run.Metadata.Trials) { "$c-$t" } }) | Sort-Object
        $saved = @($run.Rows | ForEach-Object { "$($_.Case)-$($_.Trial)" }) | Sort-Object
        if (($planned -join "`n") -cne ($saved -join "`n")) { throw "Run $($run.Run) does not have one row for every planned trial." }
    }
    $repeated = @($all | Group-Object Run | Where-Object Count -GT 1)
    if ($repeated) { throw "These runs are listed more than once: $($repeated.Name -join ', ')" }
    foreach ($field in 'Split', 'Model', 'JudgeModel', 'AgentVersion', 'BenchmarkRevision', 'Commit', 'TimeoutSeconds') {
        $values = @($all | ForEach-Object { $_.Metadata.$field } | Sort-Object -Unique)
        if ($values.Count -gt 1) { throw "These runs have different $field values: $($values -join ', ')" }
    }
    $reported = foreach ($run in $all) {
        foreach ($row in $run.Rows) {
            # Rows without StartModel may have saved the start-up model as the one that answered.
            $models = @(if ($row.psobject.Properties['StartModel'] -and $row.psobject.Properties['ReportedModels']) { $row.ReportedModels | Where-Object { $_ } })
            if (-not $models -and $row.Outcome -eq 'completed') { throw "The model that answered $($row.Case)-$($row.Trial) in run $($run.Run) is unknown, so it can't be compared. Run the variant again." }
            if ($models.Count -gt 1) { throw "$($row.Case)-$($row.Trial) in run $($run.Run) used more than one model: $($models -join ', ')" }
            $models
        }
    }
    $reported = @($reported | Sort-Object -Unique)
    if ($reported.Count -gt 1) { throw "These runs have different reported models: $($reported -join ', ')" }
    foreach ($side in $Baseline, $Candidate) {
        $versions = @($side | ForEach-Object { $_.Metadata.VariantVersion } | Sort-Object -Unique)
        if ($versions.Count -gt 1) { throw "Runs on one side have different VariantVersion values: $($versions -join ', ')" }
    }
    $rows = @{ Baseline = @($Baseline | ForEach-Object Rows); Candidate = @($Candidate | ForEach-Object Rows) }
    $perCase = { param($Rows) @($Rows | Group-Object Case | Sort-Object Name | ForEach-Object { "$($_.Name) x$($_.Count)" }) -join ', ' }
    $coverage = @{}; foreach ($k in $rows.Keys) { $coverage[$k] = & $perCase $rows[$k] }
    if ($coverage.Baseline -cne $coverage.Candidate) { throw "The two sides have different cases or trial counts: $($coverage.Baseline) and $($coverage.Candidate)" }

    # A class that applied on one side only would make the two averages cover different things.
    $names = @{}; foreach ($k in $rows.Keys) { $names[$k] = @((Measure-AgentEval $rows[$k]).Classes | Where-Object Scored | ForEach-Object Class) }
    $shared = @($names.Baseline | Where-Object { $_ -in $names.Candidate })
    $b = Measure-AgentEval $rows.Baseline -Class $shared; $c = Measure-AgentEval $rows.Candidate -Class $shared
    $cell = { param($Measured, $Name) $x = $Measured.Classes | Where-Object Class -EQ $Name; $x ? (($x.Total ? ('{0,5:n1}% {1}/{2}' -f $x.Rate, $x.Passed, $x.Total) : 'n/a') + ($x.Unscored ? " ($($x.Unscored) unscored)" : '')) : '-' }
    $left = { param($Measured, $Name) [int]($Measured.Classes | Where-Object Class -EQ $Name | ForEach-Object Unscored) }
    $done = { param($Rows, $Case) @($Rows | Where-Object { $_.Case -eq $Case -and $_.Outcome -eq 'completed' }).Count }
    [pscustomobject]@{
        Baseline         = $b
        Candidate        = $c
        BaselineVersion  = $Baseline[0].Metadata.VariantVersion
        CandidateVersion = $Candidate[0].Metadata.VariantVersion
        Classes          = @(@($b.Classes) + @($c.Classes) | ForEach-Object Class | Select-Object -Unique | ForEach-Object {
                [pscustomobject]@{ Class = $_; Scored = $_ -in $shared; Baseline = & $cell $b $_; Candidate = & $cell $c $_ }
            } | Sort-Object @{ E = 'Scored'; Descending = $true }, Class)
        UnevenCases      = @($rows.Baseline.Case | Sort-Object -Unique | Where-Object { (& $done $rows.Baseline $_) -ne (& $done $rows.Candidate $_) })
        UnevenChecks     = @(@($b.Classes) + @($c.Classes) | ForEach-Object Class | Sort-Object -Unique | Where-Object { (& $left $b $_) -ne (& $left $c $_) })
        ReportedModel    = $reported -join ''
    }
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

Export-ModuleMember -Function Get-LiveInstructionPath, Copy-GlobalInstructions, Assert-InstructionsReachModel, Get-TrialOutcome, Get-TrialChecks, New-TrialRow, Get-ContentRevision, Measure-AgentEval, Format-AgentEvalSummary, Compare-AgentRunSet, Get-Prose, Read-AgentRun, Test-SkillLoaded, Get-CommonChecks, Invoke-Claude, Invoke-Judge
