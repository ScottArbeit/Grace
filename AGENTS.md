# Agent Instructions

Grace is a pre-production F# (.NET 11) VCS; do not add backward-compatibility shims unless asked, and do not add new
Markdown docs (edit existing docs only when your change makes them wrong).

- **Plan in chat** unless asked to track or implement work; follow `CONTRIBUTING.md` for issues, branches, PRs, and
  reviews.
- **Stop and ask** (with a recommendation) before introducing a new domain term, durable state machine, authority
  boundary, public contract, or product rule not decided by the request.
- Format touched F# files from `./src` with `dotnet tool run fantomas <files>`, build in Release before `--no-build`
  tests, and follow existing code, types, and contract tests.
