# Grace - Version Control for the AI Era

<!-- markdownlint-disable MD013 -->

grace _(n)_ -

1. elegance and beauty of movement, form, or expression
2. a pleasing or charming quality
3. goodwill or favor
4. a sense of propriety and consideration for others [^grace]

![Grace orange mark](./Assets/Orange3.svg)

Grace is a **version control system** designed and built for the AI Era.

Grace is designed for kindness to humans, and velocity for agents. It's meant to help you stay calm, in-control, and in-flow as you ship code at agentic speed.

It has all of the basics you'd expect from a version control system, plus primitives that help you monitor your agents, capture the work they're doing, and review that work in real-time, with approval rules that you set.

Grace assumes that AI belongs in the version control system, reacting to events and generating whatever you need to get code from idea to agent to production.

Along with version control, Grace is designed to capture the work items, the prompts, the specifications, the model versions, and so much more - everything that goes into doing agentic coding - so you and your agents have the best possible context to complete the work successfully, and review it with confidence.

All you have to do is tell your agents to run `grace agent bootstrap` at the start of every session. It prints a short guide that names the current Owner, Organization, Repository, and Branch, and shows your agents which Grace commands to use and when.

In the repository, you define which events call your webhooks, and which promotions need approval before they go through, and Grace Server will do the rest.

Of course it's fast. Grace is multitenant, built for massive repositories, insane numbers of developers and agents, and ludicrous amounts of code and binary files of any size.

It ships with a promotion queue - Grace doesn't do merges, it does promotions - and automatically handles promotion conflict resolution according to rules and confidence levels you set. If you give Grace Server an OpenRouter key and choose a model, Grace can ask that model to suggest how to resolve conflicts in text files. When the model's confidence meets the level you set, Grace uses its suggestion. When it doesn't, the promotion waits for you to decide.

> ⚠️👷🏻🚧 Grace is an alpha, and is going through rapid evolution with breaking changes, but it's ready for feedback and contributions. It is not ready for or intended for production usage at this time.

![Grace orange mark](./Assets/Orange3.svg)

## Technology stack

Grace is a modern, fast, powerful centralized version control system. It's made up of a web API, with a CLI (and soon a GUI).

Grace is written primarily in **F#**, and uses:

- **ASP.NET Core** for the HTTP API
- **Orleans** for the virtual-actor and distributed-systems core
- **Microsoft Azure PaaS services**[^1]:
  - **Azure Cosmos DB** for actor state storage (repos, branches, references, directory versions, etc.) at ludicrous scale and speed
  - **Azure Blob Storage** for objects and artifacts, including (virtually) unlimited-size binary files
  - **Azure Service Bus** for event streams that you can hook into
  - Local development uses emulators alongside Azure Service Bus
- **SignalR** for live client-server coordination (`grace watch`)
- **Redis** (used by SignalR and for caching)
- **Aspire** to orchestrate everything for both local dev and cloud deployment
- **Avalonia** (I think) for a fully cross-platform GUI, including WASM

[^1]: Grace is designed to be adaptable to AWS and other cloud providers, and with coding agents, it should be not easy but not too hard to do. I just haven't done it yet.

## Development process

Grace work, by people and agents alike, starts from a GitHub issue with a goal and "Done when" checks anyone can run, moves through focused vertical slices on a branch from `origin/main`, and lands through one pull request with an independent review. See [CONTRIBUTING.md](./CONTRIBUTING.md) for setup and the full process.

## Running Grace locally

The fastest way to understand Grace is to run it locally and poke at it.

Grace is designed as a multitenant, massively scalable, centralized, cloud-native version control system, so running it locally isn't quite as simple as "download this one executable and run it". Grace uses [Aspire](https://aspire.dev) to make running Grace as simple as possible, with configurations for using either local emulators or actual Azure services.

### Normal development and debugging

In normal development and debugging, there are three steps to running Grace.

1. Run the Aspire AppHost project. The AppHost will start the local emulators (if requested), and run Grace Server.
2. Use the Grace CLI to do Grace stuff.
3. Stop the Aspire AppHost. The AppHost will stop the local emulators and Grace Server as it exits.

### First time setup

The first-time steps use local emulators for storage and test authentication for Grace. Configure a development Service Bus topic and subscription before starting Aspire. See [Azure Service Bus for Local Aspire](src/docs/ENVIRONMENT.md#azure-service-bus-for-local-aspire).

Grace Server also needs one of these settings before it starts:

- `grace__operations__sql__connectionstring`, the connection string of an existing SQL Server 2025 database, where Grace keeps its storage history.
- `grace__operations__sql__local_only=true`, to run on your own machine without SQL Server. Grace then keeps no storage history. See [Operations SQL](src/docs/ENVIRONMENT.md#operations-sql).

1. **Install prerequisites** for your platform:
   - [.NET SDK 11.0.100](https://dotnet.microsoft.com/en-us/download), selected by `global.json`
   - [PowerShell 7+](https://learn.microsoft.com/en-us/powershell/scripting/install/install-powershell)
   - A container runtime
     - Aspire supports [Docker Desktop](https://www.docker.com/get-started/) and [Podman](https://podman-desktop.io/).
     - [Rancher](https://www.rancher.com/products/rancher-desktop) is not officially supported, but with Moby/dockerd it should work.

    NOTE: If using Podman, set the [container runtime](https://aspire.dev/app-host/configuration/#common-configuration) to `podman`:

    PowerShell:

    ```powershell
    $env:ASPIRE_CONTAINER_RUNTIME="podman"
    ```

    bash/zsh:

    ```bash
    export ASPIRE_CONTAINER_RUNTIME=podman
    ```

2. **Clone the Grace repo**: `git clone https://github.com/ScottArbeit/Grace.git` or `gh repo clone ScottArbeit/Grace`.
3. **Build the solution**: `dotnet build ./src/Grace.slnx` to sanity-check your environment.
4. **Publish the CLI**: `dotnet publish ./src/Grace.CLI -c Release`. The published `grace` is compiled ahead of time for your computer, so commands start faster than from the `dotnet build` output. Publish again after you pull or change the CLI.
5. **Create an alias to make your life easier**: Add an alias to your profile called `grace` that points to the published CLI. The publish command prints its folder. These examples are for x64. On Windows on Arm, use `win-arm64` instead of `win-x64`.

   PowerShell:

   ```powershell
   Set-Alias -Name grace -Value \<repo-path\>\src\Grace.CLI\bin\Release\net11.0\win-x64\publish\grace.exe
   ```

   bash / zsh:

   ```bash
   alias grace="\<repo-path\>/src/Grace.CLI/bin/Release/net11.0/linux-x64/publish/grace"
   ```

6. **Choose a test repository**: You can create an empty directory to start with a blank repo in, or you can copy or clone some code into a directory to start with that code.

7. **Start Grace Server**: Run `pwsh ./scripts/dev-local.ps1` to start Grace Server using Aspire. This will automatically generate a personal access token that you'll use for authentication.

    When `dev-local.ps1` finishes, it will output your new token, along with exact copy/paste commands to set `GRACE_SERVER_URI` and `GRACE_TOKEN`, the first environment variables you'll need.

8. **Create Owner, Organization, and Repository**: Copy and paste (or modify if you want) the scripts below to set up your first Grace repo.

    ```powershell
    # Create an owner, organization, and repo
    grace owner create --owner-name demo
    grace organization create --owner-name demo --organization-name sandbox
    grace repository create --owner-name demo --organization-name sandbox --repository-name hello

    # Connect to it (writes local Grace config for this working directory)
    grace connect demo/sandbox/hello

    # Initialize the repo with the contents of the current directory
    grace repository init
    ```

    To see your current state:

    ```powershell
    grace status
    ```

    Your first Branch, `main`, accepts Promotions but not Checkpoints or Commits. Create a child Branch before you make your first ones. Grace switches to the new Branch for you:

    ```powershell
    grace branch create --branch-name first-change --parent-branch-name main
    grace checkpoint -m "First checkpoint"
    grace commit -m "First commit"
    ```

    To see what's changed in your branch vs. previous states, use `grace diff`:

    ```powershell
    grace diff commit
    grace diff promotion
    grace diff checkpoint
    ```

### Run a separate server for each worktree (Windows only)

`-Isolated` starts a server that belongs to one worktree, beside any others. It runs only on Windows and has its own requirements. See [Isolated DebugLocal](src/docs/ENVIRONMENT.md#isolated-debuglocal-for-parallel-worktrees).

### Verify the CLI can talk to the server

Once you have `GRACE_SERVER_URI` and `GRACE_TOKEN` set, run:

```powershell
grace authenticate whoami
```

Run `grace doctor` to check your configuration, authentication environment, and local state.
Every diagnostic run checks Grace Server at `/healthz`, even when you select only local checks.
If Doctor cannot reach the server or the health check fails, it reports the failure and exits with code 1.

```powershell
grace doctor
grace --output Json doctor --select Status
```

To run only the server checks, use `--check Server`. To run one check, select it by ID. The principal check uses a valid
`GRACE_TOKEN` when available. The working-tree scan uses the authenticated SDK to read the Repository Library
catalog and excludes Library paths. If Doctor cannot read the catalog, it fails the check without scanning files.

```powershell
grace doctor --check Server
grace doctor --check server.healthz.reachable
grace doctor --check working-tree.scan
```

Use `grace doctor --help`, `--list-checks`, `--schema`, or `--examples` without a server connection.

### Machine-readable CLI output

Agents, CI jobs, and scripts can request parseable CLI output with `--output Json`. Contracted commands emit exactly
one JSON document to stdout, using Grace's existing `GraceReturnValue<T>` envelope on success and `GraceError` envelope
on failure. Use `--schema` and `--examples` to inspect a command's registry-derived contract without executing it.

PowerShell:

```powershell
grace --output Json maintenance stats
grace maintenance stats --schema
grace maintenance stats --examples
grace --output Json maintenance stats --select DirectoryCount
grace --output Json doctor --select Status
```

bash / zsh:

```bash
grace --output Json maintenance stats
grace maintenance stats --schema
grace maintenance stats --examples
grace --output Json maintenance stats --select DirectoryCount
grace --output Json doctor --select Status
```

`--select` is a V1 projection over `ReturnValue` only. Selectors such as `DirectoryCount` or
`Summary.DirectoryCount` are valid; selectors for envelope metadata, predicates, wildcards, functions, renames,
computed fields, and streaming output are explicit V2 deferrals.

### File an issue if anything seems confusing or rough

The intention is for this first-time setup to be as easy as possible. If you run into any problems, please file an issue so we can make it smoother.

### Running Grace and Git in the same directory

You can use Git and Grace side-by-side in the same directory. You just have to make sure they ignore each other's object directories, `.git` and `.grace`.

#### Tell Git to ignore Grace

`.grace` is Grace's version of the `.git` directory.

To ignore it, add the path `.grace/` to your `.gitignore`.

#### Tell Grace to ignore Git

Grace's `.graceignore` file, by default, ignores the `.git` directory.

If it happens to be missing, add the path `/.git/*` to `.graceignore` in the root of your repository.

> Again, ⚠️👷🏻🚧 Grace is an alpha, and still has some alpha-like bugs. For now, I recommend testing Grace either on 1) repos that you won't be sad if something bad happens, or; 2) repos where you're comfortable running `git reset` to restore to a known-good version if you need it.

![Grace orange mark](./Assets/Orange3.svg)

## Architecture

### 1) Grace Server is a modern web API that uses an actor system

Grace is built on **Orleans**. Most domain behavior is implemented as virtual actors, which makes it effortless and natural to scale up and scale out.

- HTTP API: `src/Grace.Server`
- Actor implementations: `src/Grace.Actors`
- Domain types and events: `src/Grace.Types`
- Shared utilities and DTOs: `src/Grace.Shared`

### 2) Grace is event-sourced

A version control system is \<waves hands\> just a series of modifications to files and branches and repositories over time. Grace stores every modification to every entity as an event, as the source of truth. Grace then uses those events to pre-compute and cache projections that help you and your agents go faster.

### 3) Files are stored in object storage

Grace relies on cloud object storage systems to provide a safe and infinitely scalable storage layer. Grace currently
uses Azure Blob Storage, with the intention of adding the ability to run it on AWS S3 and others. Small and regular
files use the repository-scoped whole-file path. Eligible large files use manifest-backed content-addressed storage:
clients split content into ContentBlocks, upload only missing payloads, and finalize a FileManifest that lets Grace
reconstruct the file without tying content identity to a repository path.

### 4) `grace watch` for effortless, background update tracking

`grace watch` scans the working directory when it starts to get current state and notice any changes that happened while it wasn't running, and then continuously watches for changes, saving new file and directory versions to Grace Server, all generally within a second of the file being saved. This background processing saves time in every session, as other Grace commands like `grace commit` detect `grace watch` and can skip the costly directory rescans and other work that `grace watch` has already taken care of.

Grace has other commands that agents are meant to use to capture the complete context of the work being done.

Together, they give us a step-by-step audit trail of everything an agent has done and is doing, and why, that you can watch and review in real-time from your computer.

### 5) “Continuous review” for rapid validation of changes

Grace’s review system is designed to bring human review and approvals together in one harmonious flow.

Key concepts include:

- **Promotion sets** (one or more promotions that you review and apply together)
- **Promotion conflicts** (see which files conflict, and choose how to resolve each one)
- **Review reports** (a promotion set's status, what still needs attention, and what to do next, in Markdown or JSON)

Grace now also has webhook and approval primitives for automation around review and promotion workflows:

- `webhook`: a post-event outbound HTTP notification rule for committed facts
- `approval policy`: pre-transition gate configuration
- `approval request`: durable runtime decision state generated by Grace

![Grace orange mark](./Assets/Orange3.svg)

## Roadmap

Grace is evolving quickly. Strap in....

### GUI

- Native GUI for Windows, MacOS, Linux Desktop, Android, iOS, and WASM.
- Not Electron.

### Continue the object storage layer rewrite

- Keep hardening manifest-backed content-addressable storage for efficient object storage and network transfer
- Expand automatic chunking, dedupe discovery, rebuild, garbage collection, and compaction coverage for large files

### Multi-hash semantics

- Keep hardening the BLAKE3 plus SHA-256 version-hash model across CLI, SDK, OpenAPI, and verification flows
- Ensure that Grace is not locked into just one hashing algorithm
- Preserve the boundary between BLAKE3 content-addressable storage identities and version graph hashes

### Grace Cache for CI/CD and in-office scenarios

- A separate service you run near your CI agents or in your office, not a `grace` command
- Saves time and bandwidth: `grace connect` gets a repository's files from the Cache instead of downloading them from object storage again
- Grace Server still decides who may read; the Cache serves only callers who hold a grant signed by Server
- Today: an early version works when the Cache runs on the same machine as the CLI. Run `grace connect --cache-required` with `--cache-uri` or `GRACE_CACHE_URI`; when the Cache doesn't have the files yet, the CLI asks it to fetch them
- Next: one Cache shared by CI agents on a network, which fetches from object storage by itself when it doesn't have the files (read-through)
- Later: pre-fetch the branches and versions you want by listening to repository events using SignalR, and per-file caching for in-office users

### Improved database backpressure handling

### AI review of changes, with prompts you write and models you choose, and agent skills to help you create and update the review policies

### Ergonomics

- smoother onboarding
- better defaults

### Repeatable performance benchmarking

### Even more unit tests

### Even more integration tests

![Grace orange mark](./Assets/Orange3.svg)

## Grace at NDC Oslo 2023

I gave my first conference talk about Grace at NDC Oslo 2023. Grace has changed _a lot_ since then, but this was the
original idea. You can watch the [NDC Oslo talk on YouTube](https://youtu.be/lW0gxMbyLEM):

[![Grace at NDC Oslo](https://github.com/ScottArbeit/Grace/assets/2406993/2f20bf3a-9907-42d3-8596-84a7e1334f55)](https://youtu.be/lW0gxMbyLEM)

![Grace orange mark](./Assets/Orange3.svg)

## Contributing

If you want to help shape Grace:

- Read `CONTRIBUTING.md` for setup and the development process
- AI submissions are expected and welcomed, and useful AI prompts should be included in the PR description
- Open issues for rough edges, missing docs, or confusing workflows

[^grace]: Definition excerpted from <https://www.thefreedictionary.com/grace>.
