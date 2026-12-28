# Agent Instructions

Grace is a pre-production F# (.NET 11) VCS; do not add backward-compatibility shims unless asked, and do not add new
Markdown docs (edit existing docs only when your change makes them wrong).

- **Plan in chat** unless asked to track or implement work; follow `CONTRIBUTING.md` for issues, branches, PRs, and
  reviews.
- **Stop and ask** (with a recommendation) before introducing a new domain term, durable state machine, authority
  boundary, public contract, or product rule not decided by the request.
- Read a CI job's log with `gh run view --job <job-id> --log-failed`. For the full log, or while the run is still going,
  use `gh api --allow-escape-sequences repos/ScottArbeit/Grace/actions/jobs/<job-id>/logs`. Without that flag `gh`
  refuses to print it.
- Format touched F# files from `./src` with `dotnet tool run fantomas <files>`, build in Release before `--no-build`
  tests, and follow existing code, types, and contract tests.
- Never hand-edit generated SDK client files or add Markdown anywhere under `sdk/`; fix the OpenAPI inputs, generator
  settings, or copy step, then run `pwsh ./sdk/scripts/generate-sdk-clients.ps1 -Mode Generate`.
