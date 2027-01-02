# Grace Environment Inventory

This document summarizes environment dependencies, onboarding variables, and runtime settings used by Grace.
Primary sources are `src/Grace.Shared/Constants.Shared.fs` (`EnvironmentVariables`) and Aspire host
configuration in `src/Grace.Aspire.AppHost/Program.Aspire.AppHost.cs`.

## Docker Dependencies (Local Aspire)

Local Aspire runs containers and emulators for:

- Azurite (Azure Storage emulator: blob, queue, table)
- Azure Cosmos DB emulator
- Redis

The Aspire dashboard defaults to <http://localhost:18888>. Grace Server sends its traces to the dashboard's OTLP endpoint,
whose port the launch profile sets. To send them elsewhere, set `grace__otlp_endpoint`.

## Aspire Run Modes

- `ASPIRE_RESOURCE_MODE` (not in `EnvironmentVariables`):
  - `Local` (default): runs Azurite, the Cosmos emulator, and Redis locally and connects to Azure Service Bus.
  - `Azure`: uses real Azure resources from config, user secrets, or environment.

## User secrets

`Grace.Server` loads .NET user secrets only when `ASPNETCORE_ENVIRONMENT` is `Development`. They override appsettings, and
environment variables override them, even when the variable is blank. Write a key with `:` where the environment variable
name has `__`. For example, `grace__azure_storage__diff_container_name` becomes `grace:azure_storage:diff_container_name`.

`Grace.Server` reads these documented settings only from environment variables, so it ignores them in user secrets and appsettings:

- Azure Storage: `grace__azure_storage__connectionstring`, `grace__azure_storage__account_name`,
  `grace__azure_storage__endpoint_suffix`, and `grace__azure_storage__key`
- Cosmos DB: `grace__azurecosmosdb__endpoint`, and `grace__azurecosmosdb__connectionstring` for main storage and for
  choosing between the connection string and the Azure identity
- Pub-sub: `grace__pubsub__system` and every `grace__azure_service_bus__*` setting
- `grace__authz__bootstrap__system_admin_users` and `grace__authz__bootstrap__system_admin_groups`
- `grace__log_directory`
- `GRACE_TESTING`

`Grace.Aspire.AppHost` uses the same user secrets file. In a run it starts, it can read some of these settings from that
file and pass them to `Grace.Server` as environment variables. A `Grace.Server` you start directly gets only the
variables you set.

## Webhook signing secrets

In Development, set `Grace:Webhooks:EncryptionKey` in the Grace.Server user secrets to the Base64 encoding of 32 random bytes.
Use a separate development key. Keep it across restarts and use the same key on servers that share a Repository.

Grace uses this key to encrypt each rule's signing secret in the Repository's webhook document. Save the signing secret
when you run `grace webhook create` or `grace webhook rotate-secret`. Give the receiver the exact text Grace returns.
The receiver uses its UTF-8 bytes as the HMAC-SHA256 key. The public version in `x-grace-webhook-signature-key-id`
identifies which signing secret to use.

If the encryption key is missing or invalid, Create and RotateSecret return HTTP 503. If Grace cannot recover a signing
secret, it schedules the delivery for retry without sending it. Replacing the encryption key makes existing signing
secrets unreadable until you restore the original key or rotate each affected rule and update its receiver.

## Azure Service Bus for Local Aspire

For DebugLocal, set `grace__azure_service_bus__connectionstring` to a development SAS policy with Send and Listen. Set `grace__azure_service_bus__topic` and
`grace__azure_service_bus__subscription` to an existing development topic and subscription. The defaults are
`graceeventstream` and `grace-server`.

Webhook retries stay in server memory by default. After [verifying the storage lifecycle policy](../../infra/README.md#deployment-hold-for-existing-storage-accounts),
set both webhook retry settings below to use Service Bus. Startup rejects a partial pair or reuse of the Grace event Topic.
Fixed-port DebugLocal and DebugAzure forward explicit settings. Isolated DebugLocal runs clear both settings.

For `Grace.Server.Tests` and `scripts/validate.ps1 -Full`, supply
`GRACE_TEST_SERVICEBUS_CONNECTION_STRING` from a Standard test namespace. Use a namespace-scoped SAS policy with
Manage, Send, and Listen. The tests create a unique topic and two subscriptions and delete the topic at teardown.
Azure deletes the topic after an hour of inactivity if teardown cannot run. Validate uses the repository secret of
the same name. Pull requests from forks run the non-hosted test projects without that secret. An
[isolated DebugLocal stack](#isolated-debuglocal-for-parallel-worktrees) uses the same setting and the same topic
pattern.

## Test Toggles

- `GRACE_TESTING`: enables test mode in Aspire and local TestAuth paths.
- `GRACE_TEST_SERVER_CLEANUP`: whether `Grace.Server.Tests` deletes its shared test Repositories, Organization, and
  Owner when the run ends. `1`, `true`, or `yes` turns this on, and any other value turns it off. If it is unset or
  blank, `scripts/dotnet-test.ps1` deletes them and `scripts/validate.ps1 -Full` doesn't.
- `GRACE_TEST_TEMPORARY_DIRECTORY`: the temporary directory that `scripts/dotnet-test.ps1` chose for a test run. Only
  that script sets it. `Grace.CLI.Tests` and `Grace.Server.Tests` don't start from `dotnet test` without it, or when
  `TMP`, `TEMP`, or `TMPDIR` differs from it.
- `GRACE_TEST_CLEANUP_ID`: names the records that `scripts/dotnet-test.ps1` reads to report whether a test run removed its
  user directories. Only that script sets it.
- `GRACE_LISTEN_ADDRESS_FILE`: a file where `Grace.Server` or `Grace.Cache` writes the HTTP addresses it bound, one
  per line, once it starts. Hosted test runs start `Grace.Server`, and their own `Grace.Cache` processes, on port `0`
  and read the port back from this file, so no other process can take the port between choosing it and binding it.

## Auth Forwarding In Aspire

`Grace.Aspire.AppHost` forwards these auth settings into `Grace.Server` when present:

- `grace__auth__oidc__authority`
- `grace__auth__oidc__audience`
- `grace__auth__oidc__cli_client_id` (publish mode)
- `grace__authz__bootstrap__system_admin_users`
- `grace__authz__bootstrap__system_admin_groups`

## DebugAzure Authorization Startup

Use `scripts/start-debugazure.ps1` to start the Azure-backed development profile. The script builds the CLI, starts
Aspire, waits for `grace authenticate whoami`, and checks `SystemAdmin` on the system resource.

PowerShell:

```powershell
pwsh ./scripts/start-debugazure.ps1
```

bash / zsh:

```bash
pwsh ./scripts/start-debugazure.ps1
```

If the current identity is already authorized, startup does not change authorization. If the check is denied, the
script restarts Aspire once with that exact authenticated Grace user ID as a bootstrap candidate. Grace seeds the
assignment only when the durable system assignment list is empty. If assignments already exist, the restart cannot
grant access and the script stops with a message that an existing SystemAdmin must grant the role.

The script never uses the DebugLocal `test-admin` fallback and does not print tokens or the bootstrap user ID. Successful
startup leaves Aspire running and prints its process ID plus stdout and stderr log paths under `.grace/logs`.

## DebugLocal Onboarding Variables

For local onboarding, `scripts/start-debuglocal.ps1` is canonical.
`scripts/dev-local.ps1` remains a compatibility alias.

Bootstrap user resolution order is deterministic:

1. `-BootstrapUserId` script parameter.
2. First user in shell env `grace__authz__bootstrap__system_admin_users`.
3. First user in launch profile value
   `grace__authz__bootstrap__system_admin_users` from
   `src/Grace.Aspire.AppHost/Properties/launchSettings.json`.
4. `-BootstrapUserIdFallback` (defaults to `test-admin`).

The script prints both the resolved bootstrap user and the source used.

`GRACE_TESTING` behavior during onboarding:

- if `GRACE_TESTING` is already set in your shell, the script keeps that value;
- if unset, the script sets `GRACE_TESTING=1` for local TestAuth startup.

Debug/TestAuth mode is additive when OIDC is configured. Grace PAT bearer tokens still use the `GracePat` scheme,
interactive OIDC/MSA bearer tokens use JWT bearer validation, and explicit `x-grace-user-id` requests still use
TestAuth for first-time local bootstrap. `GRACE_TOKEN` remains PAT-only; do not put OIDC access tokens in it.

Use this path when you want zero external auth for a new local environment:

PowerShell:

```powershell
pwsh ./scripts/start-debuglocal.ps1 -GraceServerUri "http://localhost:5000" -SkipAuthProbe
```

bash / zsh:

```bash
pwsh ./scripts/start-debuglocal.ps1 --GraceServerUri "http://localhost:5000" -SkipAuthProbe
```

The script creates a PAT through explicit TestAuth headers so the first local SystemAdmin can get started without an
OIDC tenant. `-SkipAuthProbe` is required for this true zero-OIDC path because the default preflight checks
`/authenticate/oidc/config` before TestAuth PAT creation. Omit it when OIDC/MSA settings are configured and you want
the script to verify `/authenticate/oidc/config` and `/authenticate/me` before creating the PAT.

Use this path when the server has OIDC/MSA settings and you want normal interactive auth:

PowerShell:

```powershell
$env:GRACE_SERVER_URI="http://localhost:5000"
Remove-Item Env:GRACE_TOKEN -ErrorAction SilentlyContinue
grace authenticate login
grace authenticate whoami --output Verbose
grace authenticate token create --name "local-dev" --expires-in 30d --output Verbose
```

bash / zsh:

```bash
export GRACE_SERVER_URI="http://localhost:5000"
unset GRACE_TOKEN
grace authenticate login
grace authenticate whoami --output Verbose
grace authenticate token create --name "local-dev" --expires-in 30d --output Verbose
```

Authentication proves the caller identity. The first authenticated OIDC/MSA caller still needs authorization: seed a
SystemAdmin assignment with `grace__authz__bootstrap__system_admin_users` or have an existing admin grant the needed
role before protected operations will succeed. An authenticated caller that maps to a Grace User can create a PAT before
RBAC grants; that PAT still authorizes protected operations only through Grace's normal authorization checks.

`GRACE_TOKEN` takes precedence over M2M and interactive credentials. Clear stale or revoked PAT values before testing
interactive OIDC/MSA login, otherwise the CLI may keep sending the stale PAT even after `grace authenticate login` succeeds.

Scope creation uses normal authorization in DebugLocal and production:

- owner creation requires `SystemAdmin` or the support operation `SystemOperate` on the system resource;
- organization creation requires `OwnerAdmin` or `OwnerWrite` on the parent owner;
- repository creation requires `OrganizationAdmin` or `OrganizationWrite` on the parent organization;
- branch creation requires `RepositoryAdmin` or `RepositoryWrite` on the parent repository.

After successful scope creation, Grace ensures the authenticated creator has effective admin authority on the new scope.
Grace creates a direct matching admin grant (`OwnerAdmin`, `OrganizationAdmin`, `RepositoryAdmin`, or `BranchAdmin`) only
when inherited admin authority does not already apply. Non-scope creation such as DirectoryVersion, directory save,
reference creation, artifacts, promotion sets, reminders, validation records, and work items does not create admin
grants.

## DebugLocal Reliability Switches

These are script parameters (not environment variables):

- `-SkipAuthProbe`: skip auth preflight (`/authenticate/oidc/config`, `/authenticate/me`).
- `-NoTokenBootstrap`: skip PAT creation.
- `-StartupTimeoutSeconds`: set health wait timeout.
- `-CleanupWaitSeconds`: set process cleanup wait timeout.

PAT bootstrap sends one create request after the health and auth readiness checks pass. A failed or uncertain create is
not replayed because token creation is non-idempotent. The failure diagnostics preserve the endpoint error so a storage
failure is not replaced by a later duplicate-name response.

PowerShell:

```powershell
pwsh ./scripts/start-debuglocal.ps1 `
  -StartupTimeoutSeconds 300 `
  -CleanupWaitSeconds 10
```

bash / zsh:

```bash
pwsh ./scripts/start-debuglocal.ps1 \
  --StartupTimeoutSeconds 300 \
  --CleanupWaitSeconds 10
```

## Isolated DebugLocal For Parallel Worktrees

`-Isolated` starts a DebugLocal stack that belongs to one worktree, so two worktrees on one Windows machine can each run
their own stack beside each other and beside a default DebugLocal stack. A start needs PowerShell 7.7 or later, the
first release on .NET 11, and `GRACE_TEST_SERVICEBUS_CONNECTION_STRING`, the same test-namespace setting the hosted
tests use. On an earlier PowerShell, a start run with `&` or `pwsh -File` starts no stack and leaves the calling
session's location, modules, and environment as they were; `-Isolated -Stop` still works on PowerShell 7.6.

Run the script with `&` or `pwsh -File`; dot-sourcing it isn't supported. Run it with `&` from PowerShell, so the
stack's `GRACE_SERVER_URI` and `GRACE_TOKEN` land in your session. From bash or zsh, start `pwsh` first. The PAT stays
in that session's memory; no file, log, or state the launcher writes holds it.

An isolated stack runs in test mode, so its auth preflight asks only `/authenticate/me`, through TestAuth as the
bootstrap user, and needs no OIDC settings. It goes only to the endpoint the stack owns, over local http with no proxy
or redirect, must name exactly that user, and must pass before the PAT request. `-Isolated` refuses `-SkipAuthProbe`.

```powershell
& ./scripts/start-debuglocal.ps1 -Isolated
& ./scripts/start-debuglocal.ps1 -Isolated -Stop
```

The AppHost runs without a window, so stop the stack with `-Isolated -Stop`.

To point another shell at the stack's endpoint, dot-source the file the script prints:
`~/.grace/aspire/test-runs/<run-id>/cli-environment.ps1`, or `cli-environment.sh` for bash / zsh. It sets
`GRACE_SERVER_URI` only.

The run id is `wt-` plus a hash of the worktree's path. An isolated stack:

- asks for no fixed port: Aspire picks the emulator host ports, including Cosmos Data Explorer's, Grace.Server binds port
  `0` and records the port in the run folder, and Orleans gets a leased silo and gateway pair;
- names its containers, Orleans cluster, and Orleans service with the run id, and keeps Azurite data, the
  Grace.Server address, launcher state, the endpoint files, and Grace.Server's request logs (its `TEMP`) under
  `~/.grace/aspire/test-runs/<run-id>`, with Grace.Server logs under `~/.grace/aspire/logs/test-runs/<run-id>`;
- creates a `grace-test-<guid>` topic with a `grace-server` subscription in the test namespace, with the same Azure SDK
  calls and options as the hosted tests (`scripts/DebugLocalServiceBus`), and never uses the developer's namespace,
  topic, or user secrets for Service Bus;
- runs without the Aspire dashboard: Grace.Server inherits the connection string from the AppHost process, and the
  dashboard would show it among Grace.Server's environment variables. Grace.Server sends no traces and no Azure Monitor
  telemetry.

The launcher sends the PAT request only to an address that Grace.Server wrote after this launch started, and only when
every process listening on it belongs to the stack. One start or stop of a worktree's stack runs at a time; a second one
stops with a message. A restart binds the port Grace.Server recorded last time, unless another process now holds it,
and reuses the run's Azurite data.

`-Isolated -Stop` stops only the processes the launch recorded and their descendants, then removes only the run's own
containers and deletes its topic from the namespace it was created in. It keeps the run's data. It reports only what it
verified. When something it owns is left, it keeps that in the launcher state, exits with an error, and the next stop
retries it; a start refuses to run until that stop finishes. Stop never ends a process that carries the run's marker
but that the launch didn't record, such as an AppHost whose launcher exited before recording it, or a process holding
a recorded id whose creation time can't be read. Stop reports that process as unresolved, keeps it in the launcher
state apart from what it owns, and exits with an error. Running Stop again reports it again and still leaves it alone,
so retrying helps only with what Stop owns. Check the reported process before you end it by hand; a start refuses to
run until a stop finds its id gone, or held by a process it can verify is another one.

## DebugLocal Diagnostics Artifacts

On failure, onboarding writes artifacts under `.grace/logs`:

- `start-debuglocal-<run-id>.stdout.log`
- `start-debuglocal-<run-id>.stderr.log`
- `start-debuglocal-<run-id>.failure.json`
- `start-debuglocal-<run-id>.runtime-metadata.json`

These capture failure classification, retryability, cleanup notes, and runtime metadata for troubleshooting.

## Environment Variables (Canonical List)

### Telemetry

- `grace__applicationinsightsconnectionstring`: Application Insights connection string (optional).

### Storage (Azure)

- `grace__azure_storage__connectionstring`: Azure Storage connection string.
- `grace__azure_storage__account_name`: Storage account name override (managed identity path).
- `grace__azure_storage__endpoint_suffix`: Storage endpoint suffix override.
- `grace__azure_storage__key`: Storage account key.
- `grace__azure_storage__directoryversion_container_name`: Directory version container name.
- `grace__azure_storage__diff_container_name`: Diff container name (default `diffs`). `Grace.Server` creates the container
  when it saves the first diff.
- `grace__azure_storage__zipfile_container_name`: Zip container name.

### Cosmos DB (Azure)

- `grace__azurecosmosdb__connectionstring`: Cosmos DB connection string.
- `grace__azurecosmosdb__endpoint`: Cosmos endpoint (managed identity path).
- `grace__azurecosmosdb__database_name`: Cosmos database name.
- `grace__azurecosmosdb__container_name`: Cosmos container name.

### Service Bus (Azure)

- `grace__azure_service_bus__connectionstring`: Service Bus connection string.
- `grace__azure_service_bus__namespace`: Service Bus namespace.
- `grace__azure_service_bus__topic`: Service Bus topic name.
- `grace__azure_service_bus__subscription`: Service Bus subscription name.
- `grace__azure_service_bus__webhook_retry_topic` selects the dedicated retry Topic, for example `gracewebhookretries`.
- `grace__azure_service_bus__webhook_retry_subscription` selects its only Subscription, for example `grace-server`.
  All Grace Server instances share that Subscription.

Every `GraceEvent` goes to the event Topic as one JSON message, so other subscriptions on it receive the same events. A
`directoryVersionEvent` whose event is `created` carries only `DirectoryVersionId`, `OwnerId`, `OrganizationId`, and
`RepositoryId`, along with the event metadata. A subscriber that needs the DirectoryVersion's files or child
DirectoryVersions gets them from the Grace API with those IDs.

`/directory/get` answers `DirectoryDoesNotExist` (HTTP 400, "The directory was not found.") until a Reference makes the
DirectoryVersion visible to the caller, so a subscriber may need to wait and retry.

Older servers put the complete DirectoryVersion in `created`. Before you deploy a server that sends the shorter message,
update every external subscriber that reads the file or child DirectoryVersion lists from it. The updated Grace server
still accepts the older, complete messages.

### Operations SQL

- `grace__operations__sql__connectionstring` selects the persistent SQL Server 2025 development database on Workstation
  for DebugLocal, including isolated launches. DebugAzure and the infrastructure lab point it at Azure SQL.
- `grace__operations__sql__local_only=true` runs DebugLocal, including isolated launches, without Operations SQL. Set it
  or the connection string, not both. The server still counts current storage, but it keeps no storage history, so that
  history is Unknown and never zero. The server logs this once. Changes made in this mode stay missing from the history
  if you add a database later. DebugAzure ignores this setting, and a deployed server refuses to start with it. Both
  still require SQL.
- `GRACE_TEST_OPERATIONS_SQL_CONNECTION_STRING` selects the separate SQL Server 2025 test database on Workstation.
  Local hosted tests require this setting in the test process and never fall back to the development database.
  Both local databases have the `ops` schema and `ops.RepositoryStorageChange` table provisioned in advance.
- Hosted GitHub Actions jobs set `GRACE_TEST_OPERATIONS_SQL_CONTAINER=1` to start a per-run Aspire SQL Server
  container with the `2025-latest` tag. Leave this unset for local runs.

### Redis

- `grace__redis__host`: optional Redis host for ten-minute repository-counter
  recent results.
- `grace__redis__authentication_mode`: set to `MicrosoftEntra` for Azure Managed Redis. When omitted, Grace preserves
  the existing local or infrastructure-lab path selected by `grace__redis__tls`.
- `grace__redis__port`: Redis port; defaults to `6379` when a host is set.
- `grace__redis__tls`: set to `true` for the infrastructure lab endpoint.
- `grace__redis__username`: Redis ACL username required when TLS is enabled.
- `grace__redis__password`: Redis ACL password required when TLS is enabled.
- `grace__redis__ca_certificate`: Base64-encoded PEM custom root required when TLS is enabled.

The infrastructure lab runner supplies all five secure-endpoint settings to `DebugAzure`, validates the generated CA
and DNS hostname, completes authenticated `PING`, and clears its parent-process copies before reporting readiness.
When these lab settings are absent, `DebugAzure` retains the existing unauthenticated local Redis container.

The production-shaped Container App sets `MicrosoftEntra`, the public TLS hostname, and port `10000`, but no Redis
username, password, access key, token, or custom CA. Grace uses the user-assigned identity selected by `AZURE_CLIENT_ID`
with `Microsoft.Azure.StackExchangeRedis`; the extension refreshes tokens and reauthenticates the RESP3 connection.
The Azure Managed Redis database disables access keys and assigns the identity the stable `default` policy. That policy
allows all commands and keys; a narrower custom ACL is outside this Product V1 deployment.

When Redis is not configured or cannot be reached, recent-result reads return
unknown. Addition processing may continue because retaining content is safe.
Removal processing pauses, or withholds its decrement workflow, until Redis
confirms the bounded completed result. Durable exact relationships and bounded
counter/workflow snapshots remain responsible for correctness.

### Orleans

- `grace__orleans__clusterid`: Orleans cluster ID.
- `grace__orleans__serviceid`: Orleans service ID.
- `grace__orleans__siloport` and `grace__orleans__gatewayport`: the ports the Orleans silo listens on for other silos
  and for clients. Set both or neither; without them, the silo uses Orleans' defaults, `11111` and `30000`, as DebugLocal
  does. Hosted test runs set them to a pair the AppHost leases for the run (silo ports from `11112`, gateway ports from
  `30001`), so overlapping runs on one machine never share a silo. The lease holds a loopback UDP socket on each port
  number, which no other process or account on the machine can bind until the test process exits. A test run in WSL 2
  has its own network stack, so it doesn't coordinate with a Windows run. Orleans listens with `SO_REUSEADDR`, so on Windows a
  second silo on a port another listener holds starts without an error. When these are set, `Grace.Server` stops at
  startup if another listener shares either port.

### Grace Cache

- `Cache__DatabasePath` and `Cache__ManagedRoot`: where `Grace.Cache` keeps its database file and the ZIPs it stores.
  Set both or neither: the database records which ZIPs its managed root holds, so setting only one stops startup.
  With neither set, a DebugLocal run uses `Grace/Cache/DebugLocal` in your local application data, and
  `dotnet run --project src/Grace.Cache` with its launch profile uses `Grace/Cache/Standalone`, so the two can run at
  once. Any other launch of `Grace.Cache` exits at startup unless both are set. A `GRACE_TEST_FIXED_PORTS` test run keeps
  them in its own run folder. Other hosted test runs don't host `Grace.Cache`; each test that needs one starts its own
  with paths it owns.
- `GRACE_CACHE_MAX_CONCURRENT_FILLS`: how many different ZIPs `Grace.Cache` fills at once (default `4`).

### Pub/Sub Routing

- `grace__pubsub__system`: Pub/sub provider selector. Set it to `AzureServiceBus` for a working server. If it is unset,
  blank, or not a provider name Grace recognizes, `Grace.Server` still starts and logs
  `Grace pub-sub: provider UnknownPubSubProvider.` Event publishing is then off, and ordinary Repository work, such as
  creating a Repository or saving changes, doesn't work.

### Auth (OIDC / Auth0)

- `grace__auth__oidc__authority`
- `grace__auth__oidc__audience`
- `grace__auth__oidc__cli_client_id`
- `grace__auth__oidc__cli_redirect_port`
- `grace__auth__oidc__cli_scopes`
- `grace__auth__oidc__m2m_client_id`
- `grace__auth__oidc__m2m_client_secret`
- `grace__auth__oidc__m2m_scopes`

### Auth (Microsoft, Deprecated)

- `grace__auth__microsoft__client_id`
- `grace__auth__microsoft__client_secret`
- `grace__auth__microsoft__tenant_id`
- `grace__auth__microsoft__authority`
- `grace__auth__microsoft__api_scope`
- `grace__auth__microsoft__cli_client_id`

### Auth (PAT Defaults)

- `grace__auth__pat__default_lifetime_days`
- `grace__auth__pat__max_lifetime_days`
- `grace__auth__pat__allow_no_expiry`

### Authorization (Bootstrap)

- `grace__authz__bootstrap__system_admin_users`: semicolon-delimited user IDs to seed SystemAdmin at system
  scope when no assignments exist.
- `grace__authz__bootstrap__system_admin_groups`: semicolon-delimited group IDs to seed SystemAdmin at system
  scope when no assignments exist.

### Metrics

`/metrics` needs a signed-in caller with SystemAdmin at system scope. Grace Server returns 401 without a sign-in and 403
to a caller without SystemAdmin. No setting allows anonymous access.

### CLI / Client

- `GRACE_SERVER_URI`: Grace server base URL (include port, omit trailing slash).
- `GRACE_TOKEN`: Grace PAT for non-interactive auth. OIDC/MSA access tokens are not valid here. This value wins before
  M2M and interactive login.
- `GRACE_TOKEN_FILE`: not supported; local plaintext token file storage is intentionally disabled.

### Work-item descriptions

- `grace__text_content__max_characters` (configuration key `grace:text_content:max_characters`): positive integer
  limit for one work-item description. The default is `65,536` Unicode scalar values, not UTF-16 code units or UTF-8
  bytes.

Set this once for each `Grace.Server` process; it is a system-wide setting for every owner served by that process, not
an owner-level override. Grace uses it when validating description text for work-item create and `description set`
storage. Text over the limit is rejected before storage. An absent or whitespace value uses the default; a malformed,
zero, or negative value prevents the server from starting.

PowerShell:

```powershell
$env:grace__text_content__max_characters="65536"
```

bash / zsh:

```bash
export grace__text_content__max_characters="65536"
```

### Visibility

- `grace__visibility__contributor_owned_work_enabled`: `Grace.Server` reads this setting once at startup.
  A missing or blank value means `false`. The server ignores surrounding whitespace and letter case when reading
  `true` or `false`. Any other value prevents startup. When the setting is `false`, `POST /branch/create` refuses
  `Ownership = ContributorOwned` and `POST /promotion-set/create` refuses `ContributorOwned` ownership or `Private`
  visibility. Hosted tests default this setting to `true`. The change that opens Visibility after the Issue #655 audit removes this setting.

### Libraries

- `grace__libraries__token_secret`: base64 HMAC key protecting Library cursors and grants.

### Reminders

- `grace__reminder__batch__size`: the most due reminders one check loads, default `1000`. An absent or whitespace value
  uses the default; anything but a positive integer prevents the server from starting.
- `grace__reminder__interval__seconds`: seconds between checks for due reminders; a whole number from `1` to
  `4294967`, default `60`. Any other value uses `60`. Hosted test runs use `5`.
- `grace__reclaim__batch_size` (configuration key `grace:reclaim:batch_size`): how many steps one delivery of a
  DirectoryVersion's reclaim reminder takes, default `100`. A step handles one file or child link (release or unlink),
  or verifies one stays gone, so a delivery reads, changes and follows up at most this many. A directory with n files
  and child links takes about 2n divided by this value deliveries, each deferred one minute; the reminder stores where
  the next delivery continues. An absent or whitespace value uses the default; a malformed, zero, or negative value
  prevents the server from starting.

### Diagnostics

- `grace__debug_environment`: debug environment marker (for example, `Local`, `Azure`).
- `grace__log_directory`: Grace server log directory.
