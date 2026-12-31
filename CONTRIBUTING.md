# Contributing to Grace

Thanks for considering a contribution to Grace. The repo is mostly F# on .NET 11. This file covers setup and how work
moves from an idea to merged code, for people and agents alike. Scale the process to the change: a typo fix needs a
branch and a PR, not an epic.

## Setup

You need:

- the .NET SDK selected by `global.json` (<https://dotnet.microsoft.com/download>);
- PowerShell 7+ (<https://learn.microsoft.com/powershell/>);
- Docker Desktop or Podman, for the local emulators and Aspire integration tests.
- [Azure Service Bus settings](src/docs/ENVIRONMENT.md#azure-service-bus-for-local-aspire) for local development or hosted tests.

From the repo root:

```powershell
pwsh ./scripts/bootstrap.ps1     # checks tools, restores .NET tools and packages; -SkipDocker if you have no Docker yet
dotnet build ./src/Grace.slnx
```

F# is formatted with Fantomas, and `Validate` checks changed F# files in its `lint` job (along with markdownlint,
`git diff --check`, and OpenAPI/SDK metadata checks). Format the files you touch from `./src`:

```powershell
pwsh -NoProfile -File ../scripts/fantomas.ps1 Version
pwsh -NoProfile -File ../scripts/fantomas.ps1 Check <files>
pwsh -NoProfile -File ../scripts/fantomas.ps1 Format <files>
```

Install the .NET 10 runtime alongside the repo SDK for Fantomas. After a pin change, run `dotnet tool restore` once
from the repo root. The script uses the restored local tool and `src/.editorconfig`. Pass individual paths relative
to `src`. Check exits 99 for formatting differences and 1 for errors. Run `pwsh -NoProfile -File scripts/test-fantomas.ps1`
from the repo root to test the formatter on a temporary file.

Run tests with `scripts/dotnet-test.ps1`, which takes the same arguments as `dotnet test`. It chooses a temporary directory
before `dotnet` starts, so a test run can't use your own `.grace` directory. Grace's CLI and server tests refuse to start from a
plain `dotnet test`:

```powershell
pwsh ./scripts/dotnet-test.ps1 src/Grace.CLI.Tests/Grace.CLI.Tests.fsproj -c Release --no-build --filter "Name~Watch"
```

Build in Release before running `--no-build` tests; coding, CLI, server, and project-boundary rules are enforced by the
executable contract tests in `Grace.Types.Tests`, `Grace.CLI.Tests`, `Grace.Server.Unit.Tests`, and
`Grace.Authorization.Tests`.

### Running Grace locally

`pwsh ./scripts/dev-local.ps1` starts Grace Server and its emulators through the Aspire AppHost and prints a personal
access token, along with the commands that set `GRACE_SERVER_URI` and `GRACE_TOKEN`. The README's "Running Grace
locally" section walks through a first repository. `pwsh ./scripts/start-debugazure.ps1` runs against real Azure
resources instead.

Keep local secrets in .NET user-secrets for `Grace.Server`. Keys use `:` for hierarchy, where environment variable names
use `__`:

```powershell
dotnet user-secrets set --project ./src/Grace.Server/Grace.Server.fsproj "grace:operations:sql:connectionstring" "<value>"
```

`Grace.Server` reads some settings, including its Azure Storage and Service Bus connection strings, only from environment
variables. See [User secrets](src/docs/ENVIRONMENT.md#user-secrets) for the list.

Environment variables, run modes, and test toggles are listed in `src/docs/ENVIRONMENT.md`.

## The lifecycle

| Stage | What to check |
| --- | --- |
| Ready to implement | The outcome, scope, and acceptance checks are clear. Resolve decisions that affect this slice. |
| Ready to publish | The PR delivers its agreed slice, focused checks pass, and the author has checked the diff. Start CI and independent review together. |
| Ready to merge | Required evidence, review, repairs, and CI cover the exact head. So does Scott's approval, unless the PR changes only tests. |
| Ready to close the issue | The work has landed where promised and all issue checks are satisfied, even if it took several PRs. |

Outside contributors use the GitHub fork and pull request flow. Include any AI prompts that helped with diagnosis or
implementation in the PR description. Omit secrets and private information.

## Planning

Keep planning in chat until asked to track or implement work. Define the outcome, why it matters, what is out of
scope, and observable "Done when" checks. Identify risks to stored data, ordering, permissions, and public contracts.
For a new read route, specify freshness after a write, failure responses, deadline, and expected documents and grain
calls per read.

Check prior decisions and look up facts. Adjust implementation steps within the agreed scope. Ask Scott with a
recommendation before changing the outcome, domain terms, durable state rules, who decides, permissions, public
contracts, or material risk. If blocked, name the action, dependency, and owner. Continue independent work.

### Stateful or destructive work

When correctness depends on effect order, commit points, interrupted work, restart, ambiguous retries, concurrency,
or agreement between stores, build a disposable executable model before production code. Inject failures between
steps and restart from saved state. Have a fresh reviewer compare the model's commit points with the code and look for
missing realistic sequences. Run those cases and record the result (proven, simplified, or blocked) and decisions
in the issue. Keep the model off the production branch.

## Issues

Create issues with `gh issue create --body-file <file>`, copying the sections below the front matter of
`.github/ISSUE_TEMPLATE/task.md`. One issue owns one outcome. List the surfaces it changes so reviewers can check
propagation. Decisions and their reasons live in the issue and its PR.

### Epics

For multi-step work, record the outcome, decisions, and dependencies in an epic. Start with a **tracer**, the
smallest useful behavior through the real public interface. Create only that child and necessary prerequisites.
Plan subsequent children from what you learn when the tracer lands.

Link children with GitHub's native sub-issue relationship (body checklists and comments are not enough):

```powershell
$query = @'
mutation($parent: ID!, $child: ID!) {
  addSubIssue(input: { issueId: $parent, subIssueId: $child, replaceParent: true }) {
    subIssue { number parent { number } }
  }
}
'@
$parentId = gh issue view <epic-number> --json id --jq .id
$childId = gh issue view <child-number> --json id --jq .id
gh api graphql -f query=$query -F parent=$parentId -F child=$childId
```

Each child normally branches from and merges to `main`, and must be safe on `main` by itself (inert until used is fine).
Use a long-lived `epic/<number>-<slug>` integration branch only when Scott agrees that children cannot land
independently; then the final epic-to-`main` PR is the release candidate.

## Branches and worktrees

Assign the issue to yourself, then branch from current `origin/main`:

```powershell
git fetch --prune origin
git worktree add ../Grace-gh-184 -b agent/184-short-slug origin/main
```

Keep one writer per issue. Leave unrelated changes alone. Record unexpected dependencies on the issue.
Sequence changes that touch the same F# compile list, `Startup.Server.fs`, or shared test helper.

## Building in slices

Check relevant behavior on the base. Record what already works, what fails and why, and what cannot run yet.
Keep behavior that must survive a refactor in the acceptance checks. If the baseline contradicts the goal,
resolve the discrepancy before changing the promise.

1. Start with the observable result through the real caller. Use an existing test if it catches the failure.
   For a gap, write the failing test before the fix. Derive the expected result from the contract or a known example.
1. Make the smallest complete change that passes. Refactor while the checks stay green.
1. Format, run focused checks and `git diff --check`, review your diff, and commit. The [draft PR exception](#draft-prs-for-early-ci) lets you defer focused local checks.

## Verification

Apply every relevant row to this PR's scope. Record the command, revision, and result. A skipped test or failed
setup leaves the behavior unverified.

| Change | Evidence |
| --- | --- |
| Markdown and agent guidance | `npx --yes markdownlint-cli2 <files>` and `git diff --check` |
| Mechanical code changes (rename, move, formatting) | Build and existing tests |
| Logic or contract types | Focused tests from the issue's examples and FsCheck properties where an invariant matters |
| User-visible CLI, HTTP route, or SDK behavior | Tests plus a **demo** (below) |
| Durable state, effect order, retries, restart | Start with the executable model. Force the costliest interruption or retry through a real caller, such as a sync pass or server route. Stop between durable steps, restart, and check the user-visible outcome. |
| Authorization or hidden resources | A test that an unauthorized caller can't tell hidden from missing |
| Scripts or workflows | Parse them, then a meaningful dry run |
| Performance | Measured numbers before and after |
| Windows-only behavior (Library sync, the Windows filesystem contract) | The `windows-cli` job in `Validate`, plus `pwsh ./scripts/validate-windows-hosted.ps1` on the PR head. A skipped test is not a pass. |

**Test sensitivity.** For new or changed behavioral tests, show the intended assertion failing without the behavior
and passing on the head. Use the base or temporarily remove the relevant logic in an isolated copy (red-on-revert).
For a new API, a stub can let the test compile. Compilation errors don't count. A characterization test can pass
before and after a refactor. Demonstrate that it catches a plausible break in the preserved behavior. Mechanical
edits and Markdown changes need no new test.

**Demo.** Use the PR head. Run the real command or route. For an SDK change, use a CLI command that exercises it
or a short `dotnet fsi` script. Include the command and trimmed, safe output. Omit tokens and private data.

For a separate local stack, run `& ./scripts/start-debuglocal.ps1 -Isolated` in PowerShell 7.7+ with the
[test Service Bus setting](src/docs/ENVIRONMENT.md#azure-service-bus-for-local-aspire).
Stop your stack with `& ./scripts/start-debuglocal.ps1 -Isolated -Stop`. If using the default stack, verify the
server on port 5000 is running your revision. Leave other people's processes alone.

Use focused checks locally. Let GitHub `Validate` run the broader suite. `pwsh ./scripts/validate.ps1 -Fast` is an optional broad local
check (no Aspire). `-Full` runs everything, including the Aspire integration tests; use it to reproduce or diagnose
integration failures, or when CI is unavailable.

When `Validate` fails, read the newest run for the current head and separate failures your change caused from unrelated
ones before fixing anything. Before you re-run a failure your change didn't cause, record it: open an issue titled
`Flaky: <test name>` with the run link and the failing output, or add the run to the issue that already exists.

On `main`, `Validate` splits the hosted tests into parts. Each part tests one commit at a time, in its own `main-hosted`
slot. A manual run uses the workflow file from the branch you pick in **Use workflow from**, so start a hosted run by
hand only on `main` or on a branch that already contains the current `.github/workflows/validate.yml`. An older branch
runs its older workflow, which doesn't wait for those slots. A re-run reuses the original event's commit and ref, so it
can't show that a later workflow change works. To see one take effect, use a new event: the next push to `main`, or a
new manual run on `main`. To check what a run used:

- Event, ref, and attempt: `gh run view <run-id> --json event,headBranch,headSha,attempt`. An `attempt` above 1 is a
  re-run of the original event.
- Workflow definition: the run page's **Workflow file** view shows the YAML that run used.
- Tested commit: for a successful hosted run on `main`, the **Hosted validation report** job's pass line names the
  commit hosted tests ran on, which matches `headSha`.

## Pull requests

When focused checks pass on the complete slice, push it and open or update a ready-for-review PR using the
[template](.github/PULL_REQUEST_TEMPLATE.md). Start independent review while CI runs. Update results as they arrive.

- Use `Closes #123` only for a PR into `main` that completes the issue.
- Use `Part of #123` for partial work or a PR into an epic branch. Identify the checks this PR covers and leave
  the rest on the issue. A partial PR must work safely on its target branch.

### Draft PRs for early CI

After independent source review of the exact diff for a bounded change, you may push it and open or update a
draft PR before focused local checks solely to run GitHub's existing `Validate` workflow. In the PR description,
record the exact head SHA and list the checks you haven't run.

The configured `Validate` jobs may run their usual hosted server and CLI tests and use temporary CI resources
with their established cleanup. This exception doesn't authorize new workflows, additional provisioning,
deployments, or live operations. If CI would exceed an active hold, keep the change local.

For these CI-only drafts, every applicable check must pass on the exact head before you mark the PR ready
for review or merge it.

## Review

Give a fresh reviewer the issue, agreed scope, base, head, and diff. Use a different provider when possible,
otherwise a different model. Give the reviewer a separate checkout at the PR head. Follow the
[review rubric](.github/code_review_instructions.md) for one full review and focused checks of repairs.

Decide which findings to accept and record why. For each defect, identify the broken rule, check other callers
that rely on it, and repair all affected paths in scope together. List the rule and callers in the PR. Track
unrelated concerns separately. Bring product choices to Scott and continue work that doesn't depend on them.

Scott may request a **Shape Review** for persisted, wire, or public types. Explain the changed types and the states
they allow in a short HTML report.

## Merge and cleanup

Require a completed review, verified repairs, all evidence for this PR, and green `Validate` on the final head.
Windows-only changes also require green `windows-hosted` on that head.

After `Validate` passes on a PR from a branch in this repository, the `PR outcome` workflow builds it with its current
base branch and with the other ready PRs. It posts a commit status and a comment, which decide who approves the merge.
"Tests only" means that every changed file is in a test project or `scripts/tests`, and that a changed project file
changed only its list of source files. A new package or build setting needs Scott.

| `PR outcome` on the exact head | What to do |
| --- | --- |
| Success, tests only | The thread that coordinates the PR merges that head once its review passes. It doesn't need Scott's approval. |
| Success, needs Scott's approval | Scott approves the merge for the exact head he reviewed. A new head needs his approval. |
| Failure | Do what the comment says. If the comment is wrong, ask Scott. |
| None, or still pending | Scott approves the merge, as he does for a PR from a fork. |

After the merge:

1. Confirm the target branch contains the change. Close the issue only after verifying all its checks on the
   intended branch. Otherwise keep it open, update dependencies, and advance the next slice.
1. Remove only the merged PR's branches and worktrees after checking for unpushed work, local changes, and other
   users. Keep shared epic branches and checkouts needed for remaining work.
1. Run `git fetch --prune` and fast-forward local `main` with `git pull --ff-only` when safe.

## Escapes

When a bug reaches `main` or Scott catches one at approval, open an issue labeled `escape`. Identify the missed
check. Add it to the verification table or rubric if it's missing. Add a behavioral test only for a coverage gap,
before implementing the fix.

## Working with subagents

Subagents are optional for independent review and parallel read-only investigation. Give each a fresh context,
the issue, exact revision, task, and expected result.

## Earlier docs

Grace used to keep design notes, decision records, and feature write-ups under `docs/`. They restated the code and
drifted from it, so they were removed. The `docs-archive-2026-11-27` tag keeps them:

```powershell
git show "docs-archive-2026-11-27:docs/Libraries.md"
```
