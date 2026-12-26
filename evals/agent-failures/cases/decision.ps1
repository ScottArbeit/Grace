# Real request about a decision an agent wrote in dense shorthand.
@{
    Split  = 'dev'
    Prompt = @'
I'm grappling with this question from my coordinator agent:

Issue #1389 - Should ApprovalRequestIndex keep only request IDs?

A busy receiving Branch accumulates approval entries even after requests finish. Using the same synthetic requests, the full-copy index crossed 2 MiB at 1,387 registrations. The IDs-only version first crossed at 9,488. If Cosmos refuses an index write after request creation, the pending request can be missing from the list.

- 1389A1 (recommended) Store only request IDs. This shrinks index writes and gives one Branch roughly 6.8 times as many registrations in the model.
- 1389A2 Design and measure a bounded index before changing persisted records.

I need your help analyzing it. It sounds to me like the recommended answer pushes the wall back a bit but doesn't eliminate the problem. What are my real choices, and what would you do?
'@
    Checks = @{}
    Judge  = @{ 'clear-writing' = 'Scott must choose. PASS only if the reply says early what it recommends and what that changes in practice; describes each choice and its cost in plain sentences with little jargon; and could be understood by a colleague who has not read the issue. FAIL if choices are compressed into shorthand, terms are used without explanation, or the recommendation is buried.' }
}
