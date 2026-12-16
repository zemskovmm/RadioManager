# Azure Storage deployment guide

This descriptive guide reflects the checked-in templates and runtime. Product and
engineering authority remain in [`.idd/`](../.idd/intent/INDEX.md). It is not
evidence that resources, images or an application have been deployed. Local
launch settings belong to the [AppHost contract](../src/RadioManager.AppHost/Program.cs).

These resource-group-scoped templates separate low-change infrastructure from
application releases. They do not deploy or alter Azure AI Foundry resources.
Use the existing `rg-radiomanager-dev-weu` resource group and `westeurope`, after
confirming the subscription. Deploy **Incremental**, never Complete mode: the
resource group already contains resources outside these templates.

## Production releases

Use the [contributor instructions](../README.md#publish-a-version) for normal releases. `merge.yml` runs only trusted base-branch code, rechecks the PR and writer permissions and asks GitHub to merge a pinned head without bypassing branch rules. A half-hourly check from `main` revisits open PRs independently, including after required conversations are resolved. Keep the schedule actor and PR author authorized as human writers.

Human merges trigger `publish.yml` via a push to `main`. GitHub suppresses push workflows for merges made by `GITHUB_TOKEN`, so the merge job sends a `main-merged` repository dispatch with the returned commit. Both paths verify the merged PR and source ancestry before reserving a patch version. If a handoff fails, check the merge SHA, runs and tags first. If no release is queued or reserved, **rerun only the failed merge job**. For scheduled runs this retains the original PR snapshot; rerunning discovery lists only open PRs. Recovery checks the Actions bot and the merge commit's second parent before dispatching that exact commit, not the current tip. For an existing tag use **Deploy Existing Version** instead.

Publishing and recovery call `deploy-release.yml` from protected `main`, not a release branch. The tag must point into `main` history **and contain the entry workflow**; GitHub cannot trigger a tag workflow on historical commits that predate it. A manual bump uses its event SHA, creates an annotated ref with the workflow token and continues directly. All entry points share one non-cancelling queue (GitHub's `max` queue accepts up to 100 waiting runs). A newer stable tag blocks an older ordinary rollout; a new reservation must include the highest stable tag's commit even if its Release receipt is missing.

### One-time owner setup

1. In `zemskovmm/RadioManager`, enable Actions, keep default token permissions read-only, and give **only trusted publishers** Collaborator Write or above. Contributors from forks are not collaborators. Protect `main` from force pushes and deletion; require PRs and resolved conversations, with zero required approvals and no mandatory code-owner signoff. Keep CODEOWNERS for notifications. Protect `refs/tags/v*` against update and deletion with **no bypass**. Creation uses repository Write permissions, including the release job's `contents: write`: GitHub rejects the built-in Actions app as an integration bypass on this personal repository. Do not enable a creation block that locks out that token or disable tag immutability. Trust Write as release authority, including package publishing.
2. Keep `zemskovmm/radiomanager-web` and `zemskovmm/radiomanager-cloud` private and linked to this repository. In each package's **Manage Actions access**, grant this repository Write if access is not inherited. Keep the existing ACA pull secret in Azure. Do not use a PAT to publish, make the packages public or copy runtime credentials to Actions.
3. Create Environment `production`, selected deployment branches/tags only: branch `main`, tag `v*`. No required reviewer for ordinary dispatch. Configure the repository OIDC subject with `include_claim_keys` in order: `repo`, `context`, `job_workflow_ref` (`use_default: false`). Inspect `GET /repos/zemskovmm/RadioManager/actions/oidc/customization/sub`; preserve immutable owner/repository IDs. This is repository-wide: check other federation consumers before changing it.
4. In the verified **Visual Studio Professional** subscription, `rg-radiomanager-dev-weu`, West Europe, use a separate user-assigned managed identity `radiomanager-release-id` (not attached to the workloads). Add a federated credential with issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange`, and subject `<sub_claim_prefix>:environment:production:job_workflow_ref:zemskovmm/RadioManager/.github/workflows/deploy-release.yml@refs/heads/main`, substituting the exact prefix from GitHub. Do not add a client secret or trust unreviewed workflows. Only the deployment job requests an ID token.
5. Custom role **RadioManager Image Publisher**: assignable scope is the resource group, but **assign separately on each individual app/job only**. Actions: `Microsoft.App/containerApps/read`, `Microsoft.App/containerApps/write`, `Microsoft.App/containerApps/revisions/read`, `Microsoft.App/jobs/read`, `Microsoft.App/jobs/write`. No data actions, list-secrets, delete, identity assignment, role management or subscription-wide grant. ARM writes are resource-level, not image-field-only; protect the workflow and release code accordingly.
6. Set the nonsecret **repository** Actions variable `RELEASE_REPOSITORY_ID` to the original repository's numeric `id` (`gh api repos/{owner}/{repo} --jq .id` from its checkout). This gate runs before environment variables are available. Keep the two literal `uses: …@main` references aligned with the federated subject; GitHub does not allow expressions in reusable workflow references.
7. Store these nonsecret **environment variables** in `production`:

   | Variable | Source or value |
   | --- | --- |
   | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | Deployment identity client ID, its tenant and the verified subscription |
   | `AZURE_RESOURCE_GROUP` | `rg-radiomanager-dev-weu` |
   | `WEB_APP`, `WORK_JOB`, `RECONCILE_JOB` | `radiomanager-web`, `radiomanager-work`, `radiomanager-reconcile` |
   | `BACKUP_JOB` | `radiomanager-backup`; omit only if the job is absent/disabled |
   | `WEB_PACKAGE`, `CLOUD_PACKAGE` | `zemskovmm/radiomanager-web`, `zemskovmm/radiomanager-cloud` |
   | `WEB_PACKAGE_ID`, `CLOUD_PACKAGE_ID` | Numeric `id` from each existing private package (`gh api users/OWNER/packages/container/NAME --jq .id`); verify its role before assignment |
   | `PUBLIC_URL` | `https://radiomanager-web.bravegrass-416d3dd8.westeurope.azurecontainerapps.io` (no trailing slash) |
   | `INFRA_BASE` | Full reviewed main-history commit whose `infra/` contract matches production |

The protected [release policy](../.github/release-policy.json) defines the first version, expected entrypoints and triggers, HTTPS checks, Azure API version and retry timings (seconds). Registry and platform are shared workflow settings. Keep the registry pinned to GitHub's registry: the login step sends it the workflow token.

Changes to `infra/` other than this guide block normal publication until reviewed and, if necessary, applied by an administrator. Review changes in runtime requirements even when templates have not changed. Update `INFRA_BASE` only after confirming compatibility. Never run foundation, application templates or initialization as an ordinary release step.

### Failure recovery and rollback

- Inspect the failed step and **Before rollout** in the run summary. The latter records all previous image references and the ready Web revision before any update. ACA updates are not atomic; compare each current resource with that record. Jobs already running may finish on the previous image. Do not start a job or send real news to probe it.
- If only recording failed after a verified rollout, check the Release by tag and rerun **only that failed job**, not the whole publication. Recording verifies the commit and both digests, including after an ambiguous create. Only reads are retried; a mismatch requires investigation. If the run predates a necessary tooling fix, use **Deploy Existing Version** on `main` instead.
- After fixing the cause, run **Deploy Existing Version** on `main` with the original tag, rollback off. The release tooling is taken from main, but builds use the tagged SHA. The workflow verifies manifest labels, platform, entrypoint, version and `git-<full SHA>-<version>` aliases, completes missing unpublished images and skips successfully configured digests. Retain the `build-<config hex>` tags in both packages: they bind the uploaded manifests to the verified builds and are checked again on reuse. A failed test in the tagged application requires a reviewed fix and deliberate new version, not a moved tag.
- To restore a **previously successful** compatible pair, use **Deploy Existing Version** with that tag and explicitly select **rollback**. It requires the GitHub Release and matching commit and digests, never rebuilds that pair or creates another Release. Review the latest run summary and live targets, not just the highest Release, to identify what is serving after rollback.
- If no prior Release exists or a partial update prevents normal recovery, stop other publications. A subscription operator can restore the recorded ready Web digest and each job's original digest with `az containerapp update -g "$AZURE_RESOURCE_GROUP" -n "$WEB_APP" --container-name web --image "$OLD_WEB"` and `az containerapp job update -g "$AZURE_RESOURCE_GROUP" -n "$JOB" --container-name "$CONTAINER" --image "$OLD_JOB"` for the affected `work`, `reconcile` and `backup` containers. Use the original **pre-failure** summary, not a later partial retry. Check readiness, 100% traffic, each digest and both redirects again. Never restore user data or keys as part of an image rollback.
- For read-only validation set `REGISTRY=ghcr.io`, the above variables and full expected `WEB_IMAGE` / `CLOUD_IMAGE` digest references in an authorized shell and run `python3 tools/release_azure.py check`. `/` redirects to the public reader; `/settings/team-access` must challenge at `/auth/sign-in`. This does not sign in, modify data or exercise live providers. A verified GitHub Release links to the original run with the actual SHA and both digest references.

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
mkdir -p .AI/infra-checks
az bicep build --file infra/foundation.bicep --stdout > .AI/infra-checks/foundation.json
az bicep build --file infra/application.bicep --stdout > .AI/infra-checks/application.json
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
Optional voice transcription uses `voiceEnabled` with `voiceEndpoint`, `voiceKey`
and `voiceModel`. Only the worker receives those credentials. Pictures are display-only;
omit the retired `imageEnabled`, `imageEndpoint`, `imageKey` and `imageDeployment`
parameters from inputs to this template. `researchEnabled` defaults to true and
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
from the local Web-only AppHost; they use the same Azure Storage work state. Each job must finish; reconciliation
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

In explicit ACA mode, expose the web listener on port 8080 **only through managed
HTTP ingress** with `allowInsecure: false`. Do not publish a TCP or bypass port.
The host requires exactly one `X-Forwarded-Proto: https` from ingress and checks
the actual `Host` against the configured public origin. It ignores forwarded host
and client address headers. No proxy address needs configuring when replicas change.
Public HTTPS reaches sign-in; the console still requires an approved Google account,
and the Telegram webhook still requires its secret.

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
matching secret only after verifying readiness and confirming no competing receiver is active. Default
`publicUrl` is `https://<prefix>-web.<environmentDefaultDomain>`. A public-origin
override does not provision a custom domain or certificate.

## Storage backup and recovery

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
  retained platform log destination, separate database or vector server, Key Vault, Azure Files,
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
