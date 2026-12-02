targetScope = 'resourceGroup'

@minLength(3)
@maxLength(18)
param namePrefix string = 'radiomanager'
param location string = 'westeurope'

@description('Use primaryStorageAccountName from the successful foundation deployment in this resource group.')
@minLength(3)
@maxLength(24)
param storageAccountName string

@description('Shared storage namespace, not a tenant or an authorization boundary.')
@minLength(1)
param workspace string = 'main'

@description('GHCR owner/package path only, with no registry prefix, tag or digest. The package must remain private.')
param webImagePath string
@description('Exact 64-character SHA-256 hexadecimal digest of the existing private web image, without sha256:.')
@minLength(64)
@maxLength(64)
param webImageDigest string
@description('GHCR owner/package path for the finite RadioManager.Cloud executable; not the existing always-running Worker.')
param cloudImagePath string
@minLength(64)
@maxLength(64)
param cloudImageDigest string

@secure()
param registryUsername string
@description('Pre-existing read:packages-only GHCR pull credential. Not exposed to application environment variables.')
@secure()
param registryReadToken string

@secure()
param googleClientId string
@secure()
param googleClientSecret string
@description('Secure object { values: ["approved@example.com", ...] }; non-empty explicit approved addresses.')
@secure()
param approvedEmails object

@secure()
param telegramToken string
@minValue(1)
param telegramBotId int
@secure()
param telegramUsername string
@description('JSON object mapping approved positive Telegram user IDs to internal user names.')
@secure()
param telegramUsers string
@secure()
param telegramWebhookSecret string


@secure()
param modelEndpoint string
@secure()
param modelKey string
@secure()
param modelDeployment string

@description('Emit embedding settings only when explicitly enabled; no Qdrant or Ollama service is created.')
param embeddingEnabled bool = false
@secure()
param embeddingEndpoint string = ''
@secure()
param embeddingModel string = ''
@secure()
param embeddingKey string = ''
@description('Expected model identity returned by the embeddings API; separate from the requested deployment name.')
param embeddingVersion string = ''
@description('Operator-declared deployment revision; not a verified model-weight digest.')
param embeddingRevision string = ''
@minValue(0)
@maxValue(4096)
param embeddingDimensions int = 0
@allowed(['Bearer', 'AzureApiKey'])
param embeddingAuthentication string = 'AzureApiKey'
param embeddingDocumentPrefix string = ''
param embeddingQueryPrefix string = ''

param imageEnabled bool = false
@secure()
param imageEndpoint string = ''
@secure()
param imageKey string = ''
@secure()
param imageDeployment string = ''
param voiceEnabled bool = false
@secure()
param voiceEndpoint string = ''
@secure()
param voiceKey string = ''
@secure()
param voiceModel string = ''
param researchEnabled bool = true

@description('Normally empty: use the platform HTTPS origin. An override does not configure DNS, certificates or a custom domain; bind that host separately before use. No path, query, credentials or trailing slash.')
param hostPublicOrigin string = ''

@description('Optional single IPv4 address of an independently verified additional managed HTTPS ingress peer. Web only; empty grants no additional trust.')
param acaIngressPeer string = ''

@description('UTC reconciliation schedule. Every five minutes initially; the application must reconcile bounded work and exit.')
param reconcileCron string = '*/5 * * * *'
@minValue(30)
@maxValue(1800)
param workerTimeoutSeconds int = 900
@minValue(30)
@maxValue(240)
param reconcileTimeoutSeconds int = 240

@description('Enable for production after foundation enableBackupStorage=true. Uses only the separate export identity.')
param enableBackup bool = false
@minLength(3)
@maxLength(24)
param backupStorageAccountName string = 'rmb${uniqueString(subscription().subscriptionId, resourceGroup().id, namePrefix)}'
@description('UTC daily backup schedule. Retention is a separate explicit storage policy, not implicit deletion by this job.')
param backupCron string = '0 3 * * *'
@minValue(60)
@maxValue(3600)
param backupTimeoutSeconds int = 900

resource environment 'Microsoft.App/managedEnvironments@2025-07-01' existing = {
  name: '${namePrefix}-env'
}
resource webIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = {
  name: '${namePrefix}-web-id'
}
resource workerIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = {
  name: '${namePrefix}-worker-id'
}
resource storage 'Microsoft.Storage/storageAccounts@2025-06-01' existing = {
  name: storageAccountName
}
resource recoveryIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = if (enableBackup) {
  name: '${namePrefix}-recovery-id'
}
resource backupStorage 'Microsoft.Storage/storageAccounts@2025-06-01' existing = if (enableBackup) {
  name: backupStorageAccountName
}

var webName = '${namePrefix}-web'
var platformOrigin = 'https://${webName}.${environment.properties.defaultDomain}'
var publicOrigin = empty(hostPublicOrigin) ? platformOrigin : hostPublicOrigin
var webImage = 'ghcr.io/${webImagePath}@sha256:${webImageDigest}'
var cloudImage = 'ghcr.io/${cloudImagePath}@sha256:${cloudImageDigest}'
var registry = [{ server: 'ghcr.io', username: registryUsername, passwordSecretRef: 'ghcr-read-token' }]
// Opaque deployment-change token only. The reconciler receives neither endpoint nor embedding credentials.
// Actual vector compatibility is checked independently by the worker/query representation identity.
var vectorConfigurationRevision = guid(string(embeddingEnabled), embeddingEndpoint, embeddingModel, embeddingVersion,
  embeddingRevision, string(embeddingDimensions), embeddingAuthentication, embeddingDocumentPrefix, embeddingQueryPrefix)
var vectorConfiguration = '${embeddingEnabled ? 'enabled' : 'disabled'}:${vectorConfigurationRevision}'
var storageEnvironment = [
  { name: 'RADIOMANAGER_STORAGE_ACCOUNT', value: storage.name }
  { name: 'RADIOMANAGER_WORKSPACE', value: workspace }
  { name: 'RadioManager__StorageMode', value: 'Azure' }
  { name: 'RadioManager__HostingMode', value: 'AzureContainerApps' }
  { name: 'RADIOMANAGER_TABLE', value: 'radiomanager' }
  { name: 'RADIOMANAGER_RECORDS_CONTAINER', value: 'records' }
  { name: 'RADIOMANAGER_ATTACHMENTS_CONTAINER', value: 'attachments' }
  { name: 'RADIOMANAGER_VECTORS_CONTAINER', value: 'vectors' }
  { name: 'RADIOMANAGER_WORK_QUEUE', value: 'work' }
  { name: 'RADIOMANAGER_POISON_QUEUE', value: 'poison' }
]
var modelSecrets = [
  { name: 'model-endpoint', value: modelEndpoint }
  { name: 'model-key', value: modelKey }
  { name: 'model-deployment', value: modelDeployment }
]
var modelEnvironment = [
  { name: 'RADIOMANAGER_MODEL_ENDPOINT', secretRef: 'model-endpoint' }
  { name: 'RADIOMANAGER_MODEL_KEY', secretRef: 'model-key' }
  { name: 'RADIOMANAGER_MODEL_DEPLOYMENT', secretRef: 'model-deployment' }
]
var embeddingSecrets = embeddingEnabled ? [
  { name: 'embedding-endpoint', value: embeddingEndpoint }
  { name: 'embedding-model', value: embeddingModel }
  { name: 'embedding-key', value: embeddingKey }
] : []
var embeddingEnvironment = embeddingEnabled ? [
  { name: 'RADIOMANAGER_EMBEDDING_ENDPOINT', secretRef: 'embedding-endpoint' }
  { name: 'RADIOMANAGER_EMBEDDING_MODEL', secretRef: 'embedding-model' }
  { name: 'RADIOMANAGER_EMBEDDING_KEY', secretRef: 'embedding-key' }
  { name: 'RADIOMANAGER_EMBEDDING_ENABLED', value: 'true' }
  { name: 'RADIOMANAGER_EMBEDDING_VERSION', value: embeddingVersion }
  { name: 'RADIOMANAGER_EMBEDDING_REVISION', value: empty(embeddingRevision) ? embeddingVersion : embeddingRevision }
  { name: 'RADIOMANAGER_EMBEDDING_DIMENSIONS', value: string(embeddingDimensions) }
  { name: 'RADIOMANAGER_EMBEDDING_AUTH', value: embeddingAuthentication }
  { name: 'RADIOMANAGER_EMBEDDING_DOCUMENT_PREFIX', value: embeddingDocumentPrefix }
  { name: 'RADIOMANAGER_EMBEDDING_QUERY_PREFIX', value: embeddingQueryPrefix }
] : []
var mediaSecrets = concat(imageEnabled ? [
  { name: 'image-endpoint', value: imageEndpoint }
  { name: 'image-key', value: imageKey }
  { name: 'image-deployment', value: imageDeployment }
] : [], voiceEnabled ? [
  { name: 'voice-endpoint', value: voiceEndpoint }
  { name: 'voice-key', value: voiceKey }
  { name: 'voice-model', value: voiceModel }
] : [])
var mediaEnvironment = concat(imageEnabled ? [
  { name: 'RADIOMANAGER_IMAGE_ENABLED', value: 'true' }
  { name: 'RADIOMANAGER_IMAGE_ENDPOINT', secretRef: 'image-endpoint' }
  { name: 'RADIOMANAGER_IMAGE_KEY', secretRef: 'image-key' }
  { name: 'RADIOMANAGER_IMAGE_DEPLOYMENT', secretRef: 'image-deployment' }
] : [], voiceEnabled ? [
  { name: 'RADIOMANAGER_VOICE_ENABLED', value: 'true' }
  { name: 'RADIOMANAGER_VOICE_ENDPOINT', secretRef: 'voice-endpoint' }
  { name: 'RADIOMANAGER_VOICE_KEY', secretRef: 'voice-key' }
  { name: 'RADIOMANAGER_VOICE_MODEL', secretRef: 'voice-model' }
  { name: 'RADIOMANAGER_VOICE_FFMPEG', value: '/usr/bin/ffmpeg' }
] : [])
var googleEmailSecrets = [for (email, i) in approvedEmails.values: { name: 'google-email-${i}', value: email }]
var googleEmailEnvironment = [for (_, i) in approvedEmails.values: { name: 'Google__ApprovedEmails__${i}', secretRef: 'google-email-${i}' }]
var workerEnvironment = concat(storageEnvironment, modelEnvironment, embeddingEnvironment, mediaEnvironment, [
  { name: 'AZURE_CLIENT_ID', value: workerIdentity.properties.clientId }
  { name: 'RadioManager__PublicOrigin', value: publicOrigin }
  { name: 'RADIOMANAGER_TELEGRAM_TOKEN', secretRef: 'telegram-token' }
  { name: 'RADIOMANAGER_TELEGRAM_USERNAME', secretRef: 'telegram-username' }
  { name: 'RADIOMANAGER_TELEGRAM_USERS', secretRef: 'telegram-users' }
  { name: 'RADIOMANAGER_BATCH_SIZE', value: '1' }
  { name: 'RADIOMANAGER_CONCURRENCY', value: '1' }
  { name: 'RADIOMANAGER_JOB_TIMEOUT_SECONDS', value: string(workerTimeoutSeconds) }
  { name: 'RADIOMANAGER_RESEARCH_ENABLED', value: researchEnabled ? 'true' : 'false' }
])
var workerSecrets = concat([
  { name: 'ghcr-read-token', value: registryReadToken }
  { name: 'telegram-token', value: telegramToken }
  { name: 'telegram-username', value: telegramUsername }
  { name: 'telegram-users', value: telegramUsers }
], modelSecrets, embeddingSecrets, mediaSecrets)

resource web 'Microsoft.App/containerApps@2025-07-01' = {
  name: webName
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${webIdentity.id}': {} }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      maxInactiveRevisions: 2
      registries: registry
      identitySettings: [{ identity: webIdentity.id, lifecycle: 'Main' }]
      secrets: concat([
        { name: 'ghcr-read-token', value: registryReadToken }
        { name: 'google-client-id', value: googleClientId }
        { name: 'google-client-secret', value: googleClientSecret }
        { name: 'telegram-username', value: telegramUsername }
        { name: 'telegram-users', value: telegramUsers }
        { name: 'telegram-webhook-secret', value: telegramWebhookSecret }
      ], googleEmailSecrets, embeddingSecrets)
      ingress: {
        external: true
        allowInsecure: false
        targetPort: 8080
        transport: 'auto'
        stickySessions: { affinity: 'sticky' }
        traffic: [{ latestRevision: true, weight: 100 }]
      }
    }
    template: {
      terminationGracePeriodSeconds: 60
      containers: [
        {
          name: 'web'
          image: webImage
          command: ['dotnet', 'RadioManager.Web.dll']
          args: []
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: concat(storageEnvironment, embeddingEnvironment, googleEmailEnvironment, [
            { name: 'AZURE_CLIENT_ID', value: webIdentity.properties.clientId }
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'ASPNETCORE_HTTP_PORTS', value: '8080' }
            { name: 'RadioManager__AcaIngressPeer', value: acaIngressPeer }
            { name: 'RadioManager__PublicOrigin', value: publicOrigin }
            { name: 'RADIOMANAGER_KEYS_CONTAINER', value: 'keys' }
            { name: 'Google__ClientId', secretRef: 'google-client-id' }
            { name: 'Google__ClientSecret', secretRef: 'google-client-secret' }
            { name: 'RADIOMANAGER_TELEGRAM_BOT_ID', value: string(telegramBotId) }
            { name: 'RADIOMANAGER_TELEGRAM_USERNAME', secretRef: 'telegram-username' }
            { name: 'RADIOMANAGER_TELEGRAM_USERS', secretRef: 'telegram-users' }
            { name: 'RADIOMANAGER_TELEGRAM_WEBHOOK_SECRET', secretRef: 'telegram-webhook-secret' }
          ])
          // TCP avoids inventing an anonymous readiness route or bypassing origin/auth checks.
          probes: [
            { type: 'Startup', tcpSocket: { port: 8080 }, periodSeconds: 5, timeoutSeconds: 2, failureThreshold: 60 }
            { type: 'Readiness', tcpSocket: { port: 8080 }, periodSeconds: 10, timeoutSeconds: 2, failureThreshold: 3 }
            { type: 'Liveness', tcpSocket: { port: 8080 }, periodSeconds: 30, timeoutSeconds: 2, failureThreshold: 3 }
          ]
        }
      ]
      scale: {
        minReplicas: 0
        maxReplicas: 1
        cooldownPeriod: 300
        pollingInterval: 30
        rules: [{ name: 'http', http: { metadata: { concurrentRequests: '10' } } }]
      }
    }
  }
}

resource worker 'Microsoft.App/jobs@2025-07-01' = {
  name: '${namePrefix}-work'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${workerIdentity.id}': {} }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Event'
      replicaTimeout: workerTimeoutSeconds
      replicaRetryLimit: 0
      registries: registry
      secrets: workerSecrets
      identitySettings: [{ identity: workerIdentity.id, lifecycle: 'Main' }]
      eventTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
        scale: {
          minExecutions: 0
          maxExecutions: 2
          pollingInterval: 60
          rules: [
            {
              name: 'storage-work'
              type: 'azure-queue'
              identity: workerIdentity.id
              metadata: {
                accountName: storage.name
                queueName: 'work'
                queueLength: '1'
              }
            }
          ]
        }
      }
    }
    template: {
      containers: [
        {
          name: 'work'
          image: cloudImage
          command: ['dotnet', 'RadioManager.Cloud.dll', 'work']
          args: []
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: workerEnvironment
        }
      ]
    }
  }
}

resource reconcile 'Microsoft.App/jobs@2025-07-01' = {
  name: '${namePrefix}-reconcile'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${workerIdentity.id}': {} }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: reconcileTimeoutSeconds
      replicaRetryLimit: 0
      registries: registry
      secrets: [{ name: 'ghcr-read-token', value: registryReadToken }]
      identitySettings: [{ identity: workerIdentity.id, lifecycle: 'Main' }]
      scheduleTriggerConfig: {
        cronExpression: reconcileCron
        parallelism: 1
        replicaCompletionCount: 1
      }
    }
    template: {
      containers: [
        {
          name: 'reconcile'
          image: cloudImage
          command: ['dotnet', 'RadioManager.Cloud.dll', 'reconcile']
          args: []
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: concat(storageEnvironment, [
            { name: 'AZURE_CLIENT_ID', value: workerIdentity.properties.clientId }
            { name: 'RADIOMANAGER_BATCH_SIZE', value: '1' }
            { name: 'RADIOMANAGER_JOB_TIMEOUT_SECONDS', value: string(reconcileTimeoutSeconds) }
            { name: 'RADIOMANAGER_VECTOR_CONFIGURATION', value: vectorConfiguration }
          ])
        }
      ]
    }
  }
}

resource backup 'Microsoft.App/jobs@2025-07-01' = if (enableBackup) {
  name: '${namePrefix}-backup'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${recoveryIdentity!.id}': {} }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: backupTimeoutSeconds
      replicaRetryLimit: 0
      registries: registry
      secrets: [{ name: 'ghcr-read-token', value: registryReadToken }]
      identitySettings: [{ identity: recoveryIdentity!.id, lifecycle: 'Main' }]
      scheduleTriggerConfig: {
        cronExpression: backupCron
        parallelism: 1
        replicaCompletionCount: 1
      }
    }
    template: {
      containers: [
        {
          name: 'backup'
          image: cloudImage
          command: ['dotnet', 'RadioManager.Cloud.dll', 'backup']
          args: []
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'AZURE_CLIENT_ID', value: recoveryIdentity!.properties.clientId }
            { name: 'RADIOMANAGER_RECOVERY_CLIENT_ID', value: recoveryIdentity!.properties.clientId }
            { name: 'RADIOMANAGER_RUNTIME_CLIENT_IDS', value: '${webIdentity.properties.clientId},${workerIdentity.properties.clientId}' }
            { name: 'RADIOMANAGER_STORAGE_ACCOUNT', value: storage.name }
            { name: 'RADIOMANAGER_WORKSPACE', value: workspace }
            { name: 'RADIOMANAGER_BACKUP_CONTAINER_URI', value: '${backupStorage!.properties.primaryEndpoints.blob}backups' }
            { name: 'RADIOMANAGER_KEY_RING_URI', value: '${storage.properties.primaryEndpoints.blob}keys/${workspace}.xml' }
            { name: 'RADIOMANAGER_MAINTENANCE_TIMEOUT_SECONDS', value: string(backupTimeoutSeconds - 15) }
          ]
        }
      ]
    }
  }
}

output webAppName string = web.name
output webAppId string = web.id
output platformUrl string = 'https://${web.properties.configuration.ingress.fqdn}'
output publicUrl string = publicOrigin
output googleCallbackUrl string = '${publicOrigin}/signin-google'
output telegramWebhookUrl string = '${publicOrigin}/telegram/webhook'
output workJobName string = worker.name
output workJobId string = worker.id
output reconcileJobName string = reconcile.name
output reconcileJobId string = reconcile.id
output backupJob object = enableBackup ? { name: backup!.name, id: backup!.id, schedule: backupCron } : {}
output deployedImages object = { web: webImage, cloud: cloudImage }
