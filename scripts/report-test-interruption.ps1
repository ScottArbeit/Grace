# Report from finally even when Ctrl+C has stopped the output pipeline.
param([Parameter(Mandatory)][string]$Message)

[Console]::Error.WriteLine($Message)

# On Ctrl+C, pwsh -File can return zero even when a nested script exits with 130.
# Set the batch process's exit code without bypassing the caller's remaining finally blocks.
# Never ask an interactive host to exit. Stop at the first unrecognized option (including -NoExit
# and -Command) so arguments to a command or script can't be mistaken for pwsh options.
if ($Host.Name -ne 'ConsoleHost') { return }
$command = [Environment]::GetCommandLineArgs()
for ($i = 1; $i -lt $command.Length; $i++) {
    $word = $command[$i]
    if ($word -in '-NoProfile', '-NonInteractive', '-NoLogo') { continue }
    if ($word -in '-ExecutionPolicy', '-ep', '-ex') {
        $i++ # Skip the policy value so the scan can reach -File.
        continue
    }
    if ($word -in '-File', '-f' -or $word -match '^[^-].*\.ps1$') { $Host.SetShouldExit(130) }
    break
}
