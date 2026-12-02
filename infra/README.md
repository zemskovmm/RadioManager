# Azure deployment

These resource-group-scoped templates separate low-change infrastructure from
application releases. They do not deploy or alter Azure AI Foundry resources.
Use the existing `rg-radiomanager-dev-weu` resource group and `westeurope`, after
confirming the subscription. Deploy **Incremental**, never Complete mode: the
resource group already contains resources outside these templates.

## Before deployment

- Publish **private** Linux images to existing GHCR packages. Supply the package
  path as `owner/package` and the exact 64-hex-character digest **without**
  `sha256:`. The template constructs `ghcr.io/owner/package@sha256:<digest>`;
  there is no tag or public-image fallback. Bicep checks digest length, not hex
  syntax or registry existence. Validate both and the package's private visibility
  before deploying. No registry, token, GitHub federation or deployment role is
  created here.
- The deployer needs resource write permission and role-assignment creation
  permission for the exact Table, containers and queues. Ordinary Contributor
  alone cannot install the foundation RBAC assignments. Do not solve this with a
  subscription-wide deployment role.
- Use a protected ARM JSON parameter file in an ignored project-local private
  directory such as `.local/runtime/private/`, with owner-only permissions; keep
  it out of shell history, logs, container build context and Git.
  Application credentials are secure parameters stored as Container Apps secrets,
  not outputs. GHCR needs a pre-existing `read:packages`-only pull token; its token
  is not passed to the application. Registry username is a secure input but is
  necessarily a registry configuration field, not an ACA secret reference.
- The images must implement the runtime contract below. Compilation of these
  templates does not establish that an image contains a working executable.

## Build and deploy

Local compilation/lint does not contact the target resource group:

```sh
az bicep build --file infra/foundation.bicep --stdout > "$TMPDIR/radiomanager-foundation.json"
az bicep build --file infra/application.bicep --stdout > "$TMPDIR/radiomanager-application.json"
az bicep lint --file infra/foundation.bicep
az bicep lint --file infra/application.bicep
```

The following are operator deployment instructions, not evidence of a deployment:

```sh
az deployment group create --resource-group rg-radiomanager-dev-weu \
  --name radiomanager-foundation --mode Incremental \
  --template-file infra/foundation.bicep \
  --parameters namePrefix=radiomanager location=westeurope enableBackupStorage=true

az deployment group show --resource-group rg-radiomanager-dev-weu \
  --name radiomanager-foundation --query properties.outputs

# Set APPLICATION_PARAMETERS to the protected ARM JSON parameter file's path.
# Use foundation.primaryStorageAccountName as storageAccountName in that file.
az deployment group create --resource-group rg-radiomanager-dev-weu \
  --name radiomanager-application --mode Incremental \
  --template-file infra/application.bicep --parameters "@$APPLICATION_PARAMETERS"

az deployment group show --resource-group rg-radiomanager-dev-weu \
  --name radiomanager-application --query properties.outputs
```

Foundation parameters: `namePrefix` (default `radiomanager`, 3–18 lower-case
characters), `location` (`westeurope`), `storageAccountName` (deterministic global
name by default), `enableBackupStorage` (`false`), `backupStorageAccountName`
(deterministic separate name). Account names must be valid lower-case Azure
Storage names. Keep resource names stable; changing names does not migrate data.

Required application parameters:

- Non-secret: `storageAccountName`, `telegramBotId`, `webImagePath`, `webImageDigest`,
  `cloudImagePath`, `cloudImageDigest`.
- Secure strings: `registryUsername`, `registryReadToken`, `googleClientId`,
  `googleClientSecret`, `telegramToken`, `telegramUsername`, `telegramUsers`,
  `telegramWebhookSecret`, `modelEndpoint`, `modelKey`, `modelDeployment`.
- Secure object: `approvedEmails`, shaped as
  `{ "values": ["approved@example.com"] }`, with a non-empty approved list.
  `telegramUsers` is a JSON **string** mapping positive Telegram IDs to internal
  user names. `telegramUsername` is the bot username without `@`.

Optional application parameters: `namePrefix`, `location` (match foundation),
`workspace` (`main`), `hostPublicOrigin` (empty selects the platform HTTPS host),
`embeddingEnabled` (`false`), secure `embeddingEndpoint`, `embeddingModel`,
`embeddingKey`, plus `embeddingVersion` (the exact response model identity),
`embeddingDimensions`, `embeddingAuthentication` (`AzureApiKey` or `Bearer`),
optional `embeddingRevision` and document/query prefixes. Enabled embeddings
require a complete explicit configuration; no chat-model or guessed-weight fallback.
The representation fingerprint identifies declared provider configuration, not verified weights.
The reconciler receives only an opaque deployment-change token in
`RADIOMANAGER_VECTOR_CONFIGURATION`, not embedding credentials. Enabling embeddings
or changing their declared endpoint/model/representation settings creates durable
index work even when no editorial content changes; disabling them retires that wake.
Optional image and voice settings are enabled separately with `imageEnabled` and
`voiceEnabled` and their corresponding endpoint/key/deployment or model parameters.
Only the worker receives those credentials. `researchEnabled` defaults to true and
uses the configured preparation model. `reconcileCron` (`*/5 * * * *`, UTC),
`workerTimeoutSeconds` (`900`, range 30–1800), `reconcileTimeoutSeconds` (`240`,
range 30–240). The reconcile timeout is below the default five-minute interval;
changing the schedule can still produce overlaps.

For production, set `enableBackup=true` after foundation provisioning with
`enableBackupStorage=true`. `backupStorageAccountName` must identify the foundation
backup account (the default uses the same deterministic name), `backupCron`
defaults to `0 3 * * *` UTC, and `backupTimeoutSeconds` defaults to 900 (60–3600).
No retention/deletion policy is silently selected by either template.

## First start: initialize the workspace

After the first application deployment for a new workspace, run the guarded
initializer before testing sign-in or enabling Telegram delivery. The ARM
deployment creates resources, not the workspace's initial commit. Web startup
is deliberately read-only: without that commit the container exits and HTTPS
requests can time out while Azure retries it.

```sh
bash infra/initialize-workspace.sh "$RESOURCE_GROUP" "${NAME_PREFIX}-reconcile" "$STORAGE_ACCOUNT" "$WORKSPACE"
```

Use the primary account and workspace from the application deployment. The
script checks both against the deployed reconcile job and changes the command
for **one execution**, not its recurring schedule. Wait for `Workspace ready`,
then request the public homepage and confirm it serves or redirects to sign-in.
An existing valid workspace is checked, not replaced; nonempty storage without
a committed head is refused. Investigate a failed execution rather than deleting
workspace objects or weakening the web readiness check.

## Runtime and output contract

| Component | Command | Compute bounds |
| --- | --- | --- |
| Web | `dotnet RadioManager.Web.dll` | External HTTPS, internal HTTP 8080; single revision; 0–1 replicas |
| Queue event job | `dotnet RadioManager.Cloud.dll work` | 0–2 executions per scaling evaluation, one replica each, retry limit 0, bounded timeout |
| Scheduled reconcile | `dotnet RadioManager.Cloud.dll reconcile` | Every five minutes initially, one replica, retry limit 0, bounded timeout |
| Scheduled backup | `dotnet RadioManager.Cloud.dll backup` | Opt-in daily export, separate recovery identity, one replica, retry limit 0, bounded timeout |

Each container requests 0.25 vCPU / 0.5 GiB. The cloud executable is distinct
from the existing long-running Worker. Both commands must finish; reconciliation
only uses Storage and receives no model or Telegram credentials. Event evaluation
polls every 60 seconds; it uses managed identity, not a Storage connection string.
The execution cap is **not** a global distributed lock: durable leases, attempt
identities, queue visibility renewal, bounded retries, poison handling and lost
notification reconciliation remain application responsibilities.

All components receive `AZURE_CLIENT_ID`, `RADIOMANAGER_STORAGE_ACCOUNT`,
`RADIOMANAGER_WORKSPACE`, `RadioManager__StorageMode=Azure`,
`RadioManager__HostingMode=AzureContainerApps`, `RADIOMANAGER_TABLE=radiomanager`,
`RADIOMANAGER_RECORDS_CONTAINER=records`,
`RADIOMANAGER_ATTACHMENTS_CONTAINER=attachments`,
`RADIOMANAGER_VECTORS_CONTAINER=vectors`, `RADIOMANAGER_WORK_QUEUE=work`,
`RADIOMANAGER_POISON_QUEUE=poison`. Infer HTTPS public-cloud Table/Blob/Queue
endpoints from the account (`*.core.windows.net`); sovereign clouds are not
configured. The web additionally receives `RADIOMANAGER_KEYS_CONTAINER=keys`,
`ASPNETCORE_ENVIRONMENT=Production`, `ASPNETCORE_HTTP_PORTS=8080`,
`RadioManager__PublicOrigin`, `Google__ClientId`, `Google__ClientSecret`, indexed
`Google__ApprovedEmails__N`, and `RADIOMANAGER_TELEGRAM_WEBHOOK_SECRET`.
The event job receives the same resolved `RadioManager__PublicOrigin` as Web for
links in Telegram's Inbox and Review replies. Use an HTTPS origin that presenters
can reach; a link still requires normal console sign-in. The scheduled jobs do
not need this setting.

If the managed ingress starts using a peer outside the existing trusted networks,
correlate a normal HTTPS request with the transport peer on the serving replica.
Set the **web-only** `acaIngressPeer` parameter (`RadioManager__AcaIngressPeer`)
to that one verified IPv4 address. Leave it empty by default; remove or replace it
when the peer changes. The accepted [ACA-reserved](https://learn.microsoft.com/azure/container-apps/custom-virtual-networks#restrictions-for-subnet-address-ranges)
range `100.100.0.0/17` bounds the setting; only the configured address is added,
not the range. Keep this value in the deployment parameters for subsequent releases.

Web receives `RADIOMANAGER_TELEGRAM_BOT_ID` and secret-backed
`RADIOMANAGER_TELEGRAM_USERNAME`, `RADIOMANAGER_TELEGRAM_USERS`, not the bot token
or chat model credentials. Only the event job receives
`RADIOMANAGER_TELEGRAM_TOKEN`, `RADIOMANAGER_MODEL_ENDPOINT`,
`RADIOMANAGER_MODEL_KEY`, `RADIOMANAGER_MODEL_DEPLOYMENT` plus the approved Telegram
mapping. When enabled, embedding settings are
`RADIOMANAGER_EMBEDDING_ENDPOINT`, `RADIOMANAGER_EMBEDDING_MODEL`,
`RADIOMANAGER_EMBEDDING_KEY`, `RADIOMANAGER_EMBEDDING_VERSION`,
`RADIOMANAGER_EMBEDDING_REVISION`, `RADIOMANAGER_EMBEDDING_DIMENSIONS`,
`RADIOMANAGER_EMBEDDING_AUTH` and prefix settings; otherwise they are **omitted**. The event job also
receives `RADIOMANAGER_BATCH_SIZE=1` and `RADIOMANAGER_CONCURRENCY=1`;
reconcile receives `RADIOMANAGER_BATCH_SIZE=1`. Each job receives its matching
`RADIOMANAGER_JOB_TIMEOUT_SECONDS`, with application cleanup headroom below that limit.

Foundation outputs: `environmentName`, `environmentId`,
`environmentDefaultDomain`, `primaryStorageAccountName`, `primaryStorageAccountId`,
`storageEndpoints`, `storageNames`, `webManagedIdentity`, `workerManagedIdentity`,
`backup`. Identity objects contain `name`, `resourceId`, `clientId`, `principalId`.
`backup` is `{}` when disabled; otherwise it contains `accountName`, `accountId`,
`blobEndpoint`, `containerName`, `recoveryIdentityId`, `recoveryClientId`,
`recoveryPrincipalId`.

Application outputs: `webAppName`, `webAppId`, `platformUrl`, `publicUrl`,
`googleCallbackUrl` (exact `/signin-google` callback), `telegramWebhookUrl`
(`/telegram/webhook`), `workJobName`, `workJobId`, `reconcileJobName`,
`reconcileJobId`, `backupJob` (empty when disabled), `deployedImages`. Register the emitted callback on the existing
Google Web OAuth client and register the emitted Telegram webhook with its
matching secret only after verified readiness and the owned polling-to-webhook cutover. Default
`publicUrl` is `https://<prefix>-web.<environmentDefaultDomain>`. A public-origin
override does not provision a custom domain or certificate.

## Offline migration and recovery commands

`dotnet RadioManager.Cloud.dll migrate-mysql --quiesced` reads a consistent,
read-only MySQL snapshot and prepares a private staging archive plus a sibling
`.report.json`. Supply `RADIOMANAGER_MIGRATION_MYSQL`,
`RADIOMANAGER_MIGRATION_ATTACHMENTS` and `RADIOMANAGER_MIGRATION_ARCHIVE` through
protected environment configuration, never command-line credentials. The original
attachment directory must exist and the output archive must be a new file in a
private directory. Telegram conversion is registered automatically. Exit 3 and
`CloudMigrationBlocked` mean unresolved mappings; opaque archived rows do not
make those operational states safe to activate.

`dotnet RadioManager.Cloud.dll restore --quiesced --activate` reads
`RADIOMANAGER_RESTORE_ARCHIVE` and the normal managed-identity workspace settings.
It validates the package before accessing an already initialized, empty and
unserved destination. It does not merge into an occupied workspace, provision
resources, restart writers, switch Telegram delivery or restore authentication
keys. The current source and target must remain quiescent until the cutover and
restore checks are complete; the flags are explicit operator attestations, not a
mechanism that stops services.

`dotnet RadioManager.Cloud.dll backup` requires the dedicated recovery identity,
the distinct backup-account container and the source's private key-ring URI. The
scheduled job supplies these fields and a bounded execution timeout. Success
prints the exact immutable `.receipt.json` name; read that marker and verify its
referenced archive and separate `.keys` object before accepting the backup.
Private originals and authentication keys must never enter image layers or Git.

## Operational boundaries

- Only the Consumption profile exists. There is no Log Analytics workspace,
  retained platform log destination, database, Qdrant, Key Vault, Azure Files,
  private endpoint, load balancer or always-running worker. Cold starts and lost
  in-memory Blazor circuits after idle shutdown are expected; saved state and
  cookie keys must be durable. No retained logs means investigations need safe
  live logs and/or application-owned diagnostics.
- Primary Storage is Standard LRS, HTTPS-only, TLS 1.2 minimum, anonymous Blob
  access and Shared Key access disabled, with Azure-managed at-rest encryption.
  Endpoints are public **authenticated** endpoints, not private networking.
  Records, attachments and vectors are scoped separately; only web can read/write
  cookie keys. Built-in data-contributor roles include deletion within their
  narrow resource scopes. Application create-only immutable objects and
  conditional heads/commits are not Azure WORM retention.
- RBAC propagation can outlast deployment. Applications need bounded data-plane
  readiness retries. TCP probes prove only that the web port listens, not that
  authentication, Storage or a complete user journey works. The host must trust
  ACA forwarding correctly without accepting arbitrary client spoofed headers.
- `enableBackupStorage=true` adds a separate LRS account/private `backups`
  container and a recovery identity: read-only live Table and
  records/attachments/keys, contributor at the backup container. Serving identities
  cannot access it. Application `enableBackup=true` attaches this identity only to
  the dedicated backup job; the job receives neither model nor Telegram credentials.
  It exports one committed snapshot and referenced originals, verifies uploaded bytes,
  saves the private key ring separately, and publishes a receipt only after both
  uploads verify. A data-only archive is not authentication recovery. Provisioned
  resources or a schedule alone do not prove a successful backup or restore.
  Retention/deletion policy, immutable retention, cross-region protection and an
  accepted recovery-point/recovery-time objective still require explicit decisions.
- Incremental redeployment with backup disabled does not delete a previously
  created backup account or its RBAC. No lifecycle or automatic deletion is added.
  Secret-only updates may require explicitly restarting the intended revision or
  creating a new revision; deployment success alone does not prove adoption.

Schema references: [managed environment](https://learn.microsoft.com/en-us/azure/templates/microsoft.app/2025-07-01/managedenvironments),
[app](https://learn.microsoft.com/en-us/azure/templates/microsoft.app/2025-07-01/containerapps),
[job](https://learn.microsoft.com/en-us/azure/templates/microsoft.app/2025-07-01/jobs),
[Storage](https://learn.microsoft.com/en-us/azure/templates/microsoft.storage/2025-06-01/storageaccounts),
[Storage built-in roles](https://learn.microsoft.com/en-us/azure/role-based-access-control/built-in-roles/storage).
