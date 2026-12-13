# Grace Code Review Instructions

Pin the base and head SHAs. Read the issue, agreed PR scope, and three-dot diff. Include affected callers,
consumers, tests, and generated files. Review the whole change once in the order below.

## 1. Evidence

Use the [verification table](../CONTRIBUTING.md#verification) for what this PR promises. Check each result
against the reviewed revision, including test sensitivity, demos, and applicable lint and CI results.

- Report missing, stale, or inconclusive evidence for this PR first. Spot-check doubtful results.
- List running checks separately. Continue review, then verify their results before merge. A skipped test or
  failed setup leaves the behavior unverified.
- Keep agreed later work on the linked issue. Flag an omission if the PR cannot deliver its own promised behavior
  safely without it.

For logic, contract types, or durable state, choose up to five plausible mistakes in changed conditions or values.
In a scratch checkout at the reviewed SHA, introduce one mistake at a time, run the relevant tests, and restore
the checkout between cases. Report which mistakes the tests caught and which they missed. For each survivor,
describe the wrong behavior the tests accepted. Report any required check you couldn't run.

## 2. What can go

Identify what can be removed while preserving the agreed behavior and handling credible failures. Check abstractions,
options, fallbacks, retries, and defensive branches. Flag partially wired flags, fields, routes, or timers. Each
accepted input must be implemented, rejected, or documented as informational.

## 3. Defects

Describe a realistic trigger, the steps to failure, and the impact. Support each defect with a failing test, a
reproduction, or direct evidence in the code. Consider ordinary mistakes, dependencies, retries, cancellation,
redelivery, and restarts. Exclude speculative chains of failures, unsupported callers, deliberate misuse, and
manually corrupted state. Include uncommon but credible cases of unauthorized access, broken isolation, permanent
data loss, or irreversible external effects. Explain why the case matters.

Check these Grace-specific risks.

- **Types and data.** Look for invalid states, duplicate stored facts, positional coupling, ambiguous booleans or
  nulls, and wire or persisted shapes that disagree with in-memory types.
- **Permissions and ordering.** Check for stale state after waits before writes, materialization, SAS issuance, or
  publication. Check permissions before revealing resources. Verify retries, replays, and partial failures.
- **Contracts.** Trace changes through types, parameters, routes, permissions, manifests, actors, CLI options,
  help, JSON, SDKs, OpenAPI, generated metadata, and tests where applicable.
- **Tests.** Look for checks of intermediate state, sleeps, setups no caller can produce, and substitutes that
  hide the failure under test.
- **Free ports.** Avoid releasing a selected port before binding it. Bind port 0 and read it back.
- **F#.** Look for new `async { }` where `task { }` belongs and actor calls that drop `CorrelationId`.
  Use `RequestContext.Set` and `CreateActorProxy` helpers in place of raw `IGrainFactory.GetGrain`.

Grace is pre-production. Skip migration or compatibility for data that doesn't exist. Refer new product decisions
to Scott. Suggest separate issues for unrelated work.

## Review passes

- **First review.** Give a verdict on the reviewed scope (pass, pass with accepted risk, needs repair, needs
  Scott's decision, or split). Name the reviewed SHA and list outstanding merge requirements separately.
- **Fix check.** Verify accepted findings, the repair diff, directly affected behavior, and current CI. Confirm the
  PR names each broken rule and that the other callers relying on it now satisfy it. Report new blockers separately
  and finish independent checks. A new head alone doesn't reopen unchanged code.

## Finding format

```md
### [P1|P2|P3] [evidence|remove|defect] Short imperative title

**Location:** `path:line`
**Trigger and sequence:** ... (defects only)
**Impact:** ...
**Proof or fix:** ...
```

If there are no blocking findings, say so.
