# A synthetic child for run-bounded.Tests.ps1. It writes the arguments it received after this script's path, exactly as
# the process got them, to $env:RUN_BOUNDED_FAKE_ARGS_FILE as JSON. There is no param block, so PowerShell's binder
# can't reshape them first.
$ErrorActionPreference = "Stop"

$processArguments = [Environment]::GetCommandLineArgs()
$self = [Array]::FindIndex($processArguments, [Predicate[string]] {
        param($argument)
        try { [IO.Path]::GetFullPath($argument) -eq $PSCommandPath } catch { $false }
    })
$received = if ($self + 1 -lt $processArguments.Count) { $processArguments[($self + 1)..($processArguments.Count - 1)] } else { @() }
[IO.File]::WriteAllText($env:RUN_BOUNDED_FAKE_ARGS_FILE, (ConvertTo-Json -InputObject @($received) -Compress))
[Console]::Out.WriteLine("Application started.")
exit 0
