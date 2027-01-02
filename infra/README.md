# Grace Azure infrastructure profiles

Grace keeps its disposable infrastructure exercise separate from its future development and production topology.
Both entry points share focused resource modules, but they make different capacity choices intentionally.

## Profiles

| Profile | Cosmos DB | Azure SQL Database | Azure Managed Redis | Intended use |
| --- | --- | --- | --- | --- |
| `main.lab.bicep` | Serverless | General Purpose serverless | TLS-only ACI Redis container | Short-lived infrastructure practice |
| `main.production.bicep` | Provisioned throughput | General Purpose serverless | Caller-selected SKU, two-node high availability | One production-shaped Grace Server deployment |

The production-shaped profile deliberately has no parameter file. It requires explicit Cosmos throughput and Redis SKU
values. Those choices need workload analysis before real development or production deployment. Azure SQL uses the
accepted General Purpose serverless baseline: `GP_S_Gen5_1`, 0.5 minimum and 1 maximum vCore, 15-minute auto-pause, and
32 GiB maximum data storage. The profile requests the monthly Azure SQL free allowance when the subscription is eligible
and keeps the database online at paid serverless rates after the allowance is exhausted. The profile also creates a
Basic Azure Container Registry, one user-assigned managed identity,
a Container Apps environment, and one externally reachable Grace Server replica. The Container App uses the identity
to pull an immutable image without registry administrator credentials and to authenticate to Azure Managed Redis. The
Redis database disables access-key authentication and grants that identity the stable `default` data-plane policy,
which intentionally permits all Redis commands and keys for this Product V1 slice. Private networking and environment-specific
reliability decisions remain separate work.

## Restore the production Cosmos database

`main.production.bicep` enables point-in-time restore for the last seven days. The lab keeps its existing policy.
Azure includes backups at no extra charge in this tier. [Microsoft's pricing example](https://learn.microsoft.com/en-us/azure/cosmos-db/continuous-backup-restore-introduction)
uses USD 0.15 per GB restored. Reapply role assignments and network settings on the restored account before
connecting Grace. A Cosmos restore cannot recover deleted blobs, so check that the files it references still exist.

## Deployment hold for existing storage accounts

**Before any deployment to an existing account, export its current lifecycle policy.** Keep the export with the deployment
records. If the account has no policy, record that result. If you can't read the policy, stop.

Azure replaces the entire account policy when you deploy [storage.bicep](modules/storage.bicep). The template contains
only the webhook retry rule. Preserve every existing rule in the proposed policy before deployment.

1. Review the complete `what-if` result against the export. Stop if any unrelated rule would change or disappear.
1. Verify that `expireWebhookRetries` deletes only block Blobs under `zipfiles/webhook-retries/` after seven days.
   Regular ZIPs use `Grace-ZipFiles/`.
1. After an authorized deployment, read back the account policy. Compare it with the export and the reviewed change.
   Confirm that every unrelated rule is unchanged before enabling Service Bus retries.

The templates can provision the retry Topic and Subscription without enabling them on Grace Server. Leave both
[webhook retry settings](../src/docs/ENVIRONMENT.md#azure-service-bus-for-local-aspire) unset until you verify the
seven-day lifecycle rule. Enable them together in a separate, authorized configuration change.

The partitioned broker check is still outstanding. In an authorized test namespace, receive a scheduled retry on the
Topic's own Subscription. Using one client and the received partition key, schedule a replacement and complete the
original in one transaction. Verify that commit delivers only the replacement at its due time. Repeat with rollback
and verify that only the original returns. Check lock renewal during a slow attempt and recovery after restart.

## Deployment hold for webhook signing

Decision 1668R1A requires a dedicated encryption key in an existing Azure Key Vault. Before deployment, verify that
the Grace Server managed identity can read the approved secret and that it contains the Base64 encoding of 32 random
bytes. Set `webhookEncryptionKeySecretUrl` to the HTTPS secret identifier. Use a versioned identifier to keep the
key stable. Never pass the key itself as a template argument.

The production template uses that identity to resolve the Container Apps secret `webhook-encryption-key` and
injects it as `Grace__Webhooks__EncryptionKey` on each replica. The template creates no vault and grants no vault access.
If you publish through Aspire instead, bind its secret parameter `webhook-encryption-key` to the same vault secret
in your deployment system. Grace reads the in-process configuration and makes no Key Vault call per delivery.

Keep the encryption key separate from the Repository document and from the development key. Replacing it prevents
Grace from reading previously encrypted signing secrets. See [webhook signing secrets](../src/docs/ENVIRONMENT.md#webhook-signing-secrets)
for the effect on deliveries and receivers.

## Build and deploy Grace Server

The production container listens for HTTP on port 5000. Container Apps terminates public HTTPS and forwards requests to
that port. A TCP startup probe checks that the process is listening; readiness and liveness probes call the existing
`/healthz` route without changing that route's dependency semantics. The profile fixes both minimum and maximum replicas
at one.

The first deployment is intentionally explicit because the immutable image must exist before the Container App can run.
Create the identity and registry, build the image in ACR, and then deploy the complete profile. These commands create
billable Azure resources; review the subscription, resource group, names, cost, and cleanup plan before running them.

Both profiles create the five Library containers in the Grace database. The production deployment prompts for
`libraryTokenSecret`. Supply a base64 encoding of at least 32 random bytes at the secure prompt. Keep it in your
secret store and reuse it on every deployment so existing Library cursors remain valid. Keep the value out of
command arguments and deployment outputs. The Container App setting `grace__libraries__token_secret` references
the `library-token-secret` secret.

Run the deployment from an Azure network as the configured Microsoft Entra SQL administrator with the
PowerShell `SqlServer` module available. The setup connection uses `Active Directory Default`. Verify that
the credential it selects belongs to the administrator named by `developerPrincipalId` and `developerPrincipalName`.
Selecting an Azure subscription alone does not establish that identity. The production firewall lets any Azure network reach SQL sign-in.
SQL accepts only Entra identities. The lab still allows the specified client IP.

The SQL step after the template deployment creates the `ops` schema and storage history table if missing.
It converts the managed identity's client ID to the binary SID for the `GraceServer` database user. Grace Server
uses that same client ID to sign in. Azure role assignments still use the principal ID. Setup stops if an existing
user has a different SID. It grants only `SELECT` and `INSERT` on `ops.RepositoryStorageChange`. If setup fails, correct the failure
and rerun the step before accepting traffic. The storage meter retries pending changes when SQL becomes available.

PowerShell:

```powershell
$subscriptionId = '<subscription-id>'
$resourceGroupName = '<resource-group-name>'
$location = '<azure-region>'
$environmentName = 'development'
$deploymentSuffix = '<stable-unique-suffix>'
$identityName = "grace-server-$environmentName-$deploymentSuffix"
$registryName = "grace$($environmentName.Replace('-', ''))$($deploymentSuffix.Replace('-', ''))acr".ToLowerInvariant()
$oidcAuthority = '<oidc-authority>'
$oidcAudience = '<oidc-audience>'
$oidcCliClientId = '<oidc-cli-client-id>'
$webhookEncryptionKeySecretUrl = 'https://<vault-name>.vault.azure.net/secrets/<secret-name>/<version>'
$bootstrapSystemAdminUsers = '<grace-user-id>'

az account set --subscription $subscriptionId

az deployment group create `
    --resource-group $resourceGroupName `
    --name grace-server-identity `
    --template-file ./infra/modules/managed-identity.bicep `
    --parameters name=$identityName location=$location tags='{}'

$principalId = az identity show `
    --resource-group $resourceGroupName `
    --name $identityName `
    --query principalId `
    --output tsv
```

**Stop here on the first deployment.** Have the vault owner verify that the identity identified by `$principalId`
can read the secret at `$webhookEncryptionKeySecretUrl` and that the vault's network rules allow access from the
Container Apps environment this deployment will create.
Continue in the same PowerShell session only after both checks pass.

```powershell
az deployment group create `
    --resource-group $resourceGroupName `
    --name grace-container-registry `
    --template-file ./infra/modules/container-registry.bicep `
    --parameters name=$registryName location=$location tags='{}' imagePullPrincipalId=$principalId

az acr build `
    --registry $registryName `
    --image grace-server:tracer `
    --file ./src/Grace.Server/Dockerfile `
    ./src

$digest = az acr repository show `
    --name $registryName `
    --image grace-server:tracer `
    --query digest `
    --output tsv
$image = "$registryName.azurecr.io/grace-server@$digest"

$deployment = az deployment group create `
    --resource-group $resourceGroupName `
    --name grace-production `
    --query properties.outputs `
    --output json `
    --template-file ./infra/main.production.bicep `
    --parameters `
        environmentName=$environmentName `
        deploymentSuffix=$deploymentSuffix `
        location=$location `
        developerPrincipalId='<developer-object-id>' `
        developerPrincipalName='<developer-upn>' `
        cosmosProvisionedThroughput=1000 `
        redisSkuName='<managed-redis-sku>' `
        graceServerImage=$image `
        webhookEncryptionKeySecretUrl=$webhookEncryptionKeySecretUrl `
        oidcAuthority=$oidcAuthority `
        oidcAudience=$oidcAudience `
        oidcCliClientId=$oidcCliClientId `
        bootstrapSystemAdminUsers=$bootstrapSystemAdminUsers
if ($LASTEXITCODE -ne 0) { throw 'Production deployment failed.' }

$outputs = $deployment | ConvertFrom-Json
$clientId = [guid]::Parse($outputs.graceServerIdentityClientId.value)
$sid = [Convert]::ToHexString($clientId.ToByteArray())
Invoke-Sqlcmd -ConnectionString $outputs.sqlConnectionString.value `
    -InputFile ./infra/Initialize-Operations.sql `
    -Variable "ClientSid=0x$sid" -AbortOnError -ErrorAction Stop

$fqdn = $outputs.graceServerFqdn.value

Invoke-WebRequest -Uri "https://$fqdn/healthz"
```

The complete deployment outputs the registry login server, public Grace Server hostname, deployed revision name, and
managed-identity client and principal IDs. Re-running the complete deployment with a new digest creates
a new immutable Container Apps revision. Do not pass registry passwords, administrator credentials, or access tokens as
application settings. Grace receives only the Redis hostname, port, and explicit `MicrosoftEntra` mode. The server uses
the same user-assigned identity selected by `AZURE_CLIENT_ID`; the Microsoft Redis extension acquires and refreshes its
token, and startup must complete an authenticated `PING` before the configured integration is ready.

Azure applies the SQL free allowance only when the subscription and database are eligible. The
[current free offer](https://learn.microsoft.com/azure/azure-sql/database/free-offer) supports up to ten free-offer
General Purpose databases per subscription. If no free-offer slot is available, resolve eligibility before deployment;
do not change the exhaustion behavior to `AutoPause`, because that would make Grace unavailable for the rest of the
month after the allowance is consumed.

## Lab resources

The lab profile creates these top-level billable resources in one disposable resource group:

- Standard LRS StorageV2 account, Grace blob containers and the seven-day webhook retry lifecycle policy
- Cosmos DB for NoSQL serverless account, database, and a MultiHash v2 container with ordered paths
  `/PartitionKey`, `/PartitionKey2`, and `/PartitionKey3`. For a fresh pre-production store, set
  `primaryContainerName` to an unused name such as `grace-events-hpk` in the lab or production template.
  Set `grace__azurecosmosdb__container_name` to that same name for local Aspire or a separately configured
  server. Leave scalar containers intact. Grace rejects them at startup and does not migrate their data.
  The lab also creates the five `grace-library-*` containers with the partition-key paths the Aspire AppHost uses,
  because Grace Server does not create them.
- Service Bus Standard namespace with separate partitioned Topics for Grace events and webhook retries.
  Keep `grace-server` as the only Subscription on `gracewebhookretries`. All servers share that Subscription
  and its dead-letter queue. Adding another matching Subscription would copy every retry to it.
- Azure SQL Database General Purpose serverless database with Microsoft Entra-only administration
- Public TLS-only Azure Container Instances group running `redis:7.4-alpine`

The template grants the signed-in developer the Storage blob/table, Cosmos DB data contributor, and Service Bus data
owner roles needed by Grace's `DefaultAzureCredential` development path. It does not emit resource keys or passwords.
The Redis container exposes only port 6380 on a certificate-valid public DNS name. Each runner invocation generates a
short-lived CA, server certificate, ACL username, and password, deploys them through secure Bicep parameters, starts
`DebugAzure`, and completes an authenticated TLS `PING` before clearing parent-process secrets and reporting readiness.
The production-shaped profile retains Azure Managed Redis because ACI is only a fast disposable lab substitute.

## Cost boundary

The August 2026 retail estimate for one light West US 2 deployment, validation run, and teardown within approximately one
hour is less than USD 0.65. Use USD 1 as the conservative one-attempt budget. Azure SQL compute dominates the estimate.
The lab is not designed to remain deployed.

## Run the lab

The wrapper verifies the subscription name and ID before every operation. `WhatIf` registers the six required resource
providers and creates the otherwise free disposable resource group before running Azure validation and `what-if`.
Each action prints timestamped progress messages before long-running or externally visible steps. By default, the local
date in `yyyyMMdd` form becomes the deployment suffix and the matching `rg-grace-infra-lab-<suffix>` resource group
name. Pass `-DeploymentSuffix` and `-ResourceGroupName` explicitly when operating a lab created on a different date.

PowerShell:

```powershell
$subscriptionId = '<subscription-id>'

pwsh ./scripts/Invoke-GraceInfrastructureLab.ps1 `
    -Action Build `
    -SubscriptionId $subscriptionId

pwsh ./scripts/Invoke-GraceInfrastructureLab.ps1 `
    -Action WhatIf `
    -SubscriptionId $subscriptionId
```

Review the complete `what-if` result before deployment. It must contain only the resource types listed above plus their
child resources, deployments, and role assignments.

Before running `Deploy`, set `grace:libraries:token_secret` in the [shared .NET user secrets file](../src/docs/ENVIRONMENT.md#user-secrets)
for `Grace.Aspire.AppHost`. Use a base64 encoding of at least 32 random bytes. `DebugAzure` requires this key,
and the lab wrapper doesn't prompt for it. Keep the value out of command arguments and deployment outputs.

`Deploy` also starts `DebugAzure` and leaves it running after the authenticated Redis readiness proof. Generated Redis
credentials and private keys are never written to the repository or printed by the runner. Stop any existing
`DebugAzure` process first: deployment fails before rotating credentials when `http://localhost:5000` already has a
listener, so an older child cannot satisfy readiness for the new run.

PowerShell:

```powershell
pwsh ./scripts/Invoke-GraceInfrastructureLab.ps1 `
    -Action Deploy `
    -SubscriptionId $subscriptionId

pwsh ./scripts/Invoke-GraceInfrastructureLab.ps1 `
    -Action Verify `
    -SubscriptionId $subscriptionId
```

## Tear down the lab

Removal requires an explicit switch and accepts deletion asynchronously. Verify removal in a later command so a long
Azure deletion does not hide progress or prevent interruption.

PowerShell:

```powershell
pwsh ./scripts/Invoke-GraceInfrastructureLab.ps1 `
    -Action Remove `
    -SubscriptionId $subscriptionId `
    -ConfirmRemove

pwsh ./scripts/Invoke-GraceInfrastructureLab.ps1 `
    -Action VerifyRemoved `
    -SubscriptionId $subscriptionId
```

The removal path accepts only resource group names beginning with `rg-grace-infra-lab-`, verifies the complete resource
group ID against the selected subscription, and then deletes that exact group.
