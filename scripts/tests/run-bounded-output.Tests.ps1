#Requires -Version 7.6
# Check the shared output limit in a fixed order without starting the runner or a child process.
using namespace System.Management.Automation.Language

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Load only the output functions and their literal settings. The runner's entry point owns a Windows job.
$path = Join-Path $PSScriptRoot '../run-bounded.ps1'
$parseErrors = $null
$ast = [Parser]::ParseFile($path, [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count) { throw "Could not parse the bounded runner: $($parseErrors[0].Message)" }
$functions = 'Select-Trusted', 'Get-TrustedOrText', 'Get-StatusLine', 'Write-ChildLine', 'Write-StdOut', 'Write-StdErr'
$settings = 'TrustedNames', 'MaxLineLength', 'MaxAllowedLines', 'streamState', 'isolatedValidation',
    'startupFailure', 'allowedPrinted', 'allowedDropped', 'longLines'
foreach ($statement in $ast.EndBlock.Statements) {
    if ($statement -is [FunctionDefinitionAst] -and $statement.Name -in $functions) {
        . ([scriptblock]::Create($statement.Extent.Text))
    } elseif ($statement -is [AssignmentStatementAst] -and $statement.Left.VariablePath.UserPath -in $settings) {
        Set-Variable -Name $statement.Left.VariablePath.UserPath -Value $statement.Right.Expression.SafeGetValue()
    }
}

# Supply the same fields the stream reader puts on its queue.
function Send-SyntheticLine([string]$Text, [switch]$Stderr) {
    Write-ChildLine @{ Text = $Text; Length = $Text.Length; IsError = $Stderr.IsPresent; HasEmbeddedReturn = $false }
}

$stdout = [IO.StringWriter]::new()
$stderr = [IO.StringWriter]::new()
$originalOut = [Console]::Out
$originalError = [Console]::Error
try {
    [Console]::SetOut($stdout)
    [Console]::SetError($stderr)
    Send-SyntheticLine 'unrelated child output'
    foreach ($index in 1..99) {
        Send-SyntheticLine 'Build succeeded.'
        Send-SyntheticLine 'Passed: 1' -Stderr
    }
    Send-SyntheticLine 'Application started.'
    Send-SyntheticLine '  Failed Synthetic.Tests.Example [3 ms]' -Stderr
    Send-SyntheticLine 'Total tests: 101'
    Send-SyntheticLine 'Test Run Failed.' -Stderr
} finally {
    [Console]::SetOut($originalOut)
    [Console]::SetError($originalError)
}

$newline = [Environment]::NewLine
$expectedOut = ("[out] Build succeeded.$newline" * 99) + "[out] Application started.$newline"
$expectedError = ("[err] Passed: 1$newline" * 99) + "[err] A test failed (name not shown).$newline"
if ($stdout.ToString() -cne $expectedOut) { throw 'Unexpected stdout at the shared 200-line limit.' }
if ($stderr.ToString() -cne $expectedError) { throw 'Expected stderr to end with the anonymous failure at line 200.' }
if ($allowedDropped -ne 2 -or $streamState[$false].HeldBack -ne 2 -or $streamState[$true].HeldBack -ne 1) {
    throw 'Expected one suppressed status per stream and one unrelated stdout line.'
}
Write-Output 'PASS: stdout and stderr share 200 status lines, including the failure at line 200.'
