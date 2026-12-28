# Real request, where the explanation was hard to follow.
@{
    Split  = 'dev'
    Prompt = 'Explain PR #1516. Any changes to Azure I/O?'
    Checks = @{}
    Judge  = @{ 'clear-writing' = 'The reader built Grace but has not followed this work. PASS only if the opening says what went wrong before and what a person would now see, in plain sentences; one concrete example or sequence shows the problem; every invented label or shorthand is explained; and the Azure I/O question gets a direct answer. FAIL if the reader must decode compressed noun strings, or guess who did what.' }
}
