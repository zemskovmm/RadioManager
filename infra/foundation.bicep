targetScope = 'resourceGroup'

@description('Lower-case resource prefix; keep stable after the first deployment.')
@minLength(3)
@maxLength(18)
param namePrefix string = 'radiomanager'

@description('Keep aligned with the existing Foundry resource group; does not modify Foundry.')
param location string = 'westeurope'

@description('Globally unique primary account name. Keep stable; changing it does not migrate data.')
@minLength(3)
@maxLength(24)
param storageAccountName string = 'rm${uniqueString(subscription().subscriptionId, resourceGroup().id, namePrefix)}'

@description('Provision a separate backup destination and unattached export identity. This does not run backups or choose retention/RPO/RTO.')
param enableBackupStorage bool = false

@minLength(3)
@maxLength(24)
param backupStorageAccountName string = 'rmb${uniqueString(subscription().subscriptionId, resourceGroup().id, namePrefix)}'

var blobContributor = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
var blobReader = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1')
var tableContributor = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3')
var tableReader = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '76199698-9eea-4c19-bc75-cec21354c6b6')
var queueContributor = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '974c5e8b-45b9-4653-ba55-5f855dd0fb88')
var queueSender = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'c6a89b2d-59bc-44d0-9896-0f6e12d7b80a')
var containerNames = ['records', 'attachments', 'vectors', 'keys']

resource environment 'Microsoft.App/managedEnvironments@2025-07-01' = {
  name: '${namePrefix}-env'
  location: location
  properties: {
    appLogsConfiguration: {
      destination: ''
    }
    // A workload-profile environment with Consumption as its ONLY profile.
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
    publicNetworkAccess: 'Enabled'
    zoneRedundant: false
  }
}

resource storage 'Microsoft.Storage/storageAccounts@2025-06-01' = {
  name: storageAccountName
  location: location
  kind: 'StorageV2'
  sku: {
    name: 'Standard_LRS'
  }
  properties: {
    accessTier: 'Hot'
    supportsHttpsTrafficOnly: true
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    defaultToOAuthAuthentication: true
    allowCrossTenantReplication: false
    publicNetworkAccess: 'Enabled'
    encryption: {
      keySource: 'Microsoft.Storage'
      services: {
        blob: { enabled: true }
        table: { enabled: true }
        queue: { enabled: true }
      }
    }
  }
}

resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2025-06-01' = {
  parent: storage
  name: 'default'
  properties: {}
}

resource containers 'Microsoft.Storage/storageAccounts/blobServices/containers@2025-06-01' = [for containerName in containerNames: {
  parent: blobs
  name: containerName
  properties: {
    publicAccess: 'None'
  }
}]

resource tables 'Microsoft.Storage/storageAccounts/tableServices@2025-06-01' = {
  parent: storage
  name: 'default'
  properties: {}
}

resource recordsTable 'Microsoft.Storage/storageAccounts/tableServices/tables@2025-06-01' = {
  parent: tables
  name: 'radiomanager'
  properties: {}
}

resource queues 'Microsoft.Storage/storageAccounts/queueServices@2025-06-01' = {
  parent: storage
  name: 'default'
  properties: {}
}

resource work 'Microsoft.Storage/storageAccounts/queueServices/queues@2025-06-01' = {
  parent: queues
  name: 'work'
  properties: {}
}

resource poison 'Microsoft.Storage/storageAccounts/queueServices/queues@2025-06-01' = {
  parent: queues
  name: 'poison'
  properties: {}
}

resource webIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: '${namePrefix}-web-id'
  location: location
}

resource workerIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: '${namePrefix}-worker-id'
  location: location
}

resource webTableRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(recordsTable.id, webIdentity.id, tableContributor)
  scope: recordsTable
  properties: {
    roleDefinitionId: tableContributor
    principalId: webIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource workerTableRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(recordsTable.id, workerIdentity.id, tableContributor)
  scope: recordsTable
  properties: {
    roleDefinitionId: tableContributor
    principalId: workerIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// Web edits records/originals and owns cookie keys; vectors are derived by the worker.
resource webBlobRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (containerName, i) in containerNames: {
  name: guid(containers[i].id, webIdentity.id, containerName == 'vectors' ? blobReader : blobContributor)
  scope: containers[i]
  properties: {
    roleDefinitionId: containerName == 'vectors' ? blobReader : blobContributor
    principalId: webIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}]

// Worker has no access to web cookie keys.
resource workerBlobRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for i in range(0, 3): {
  name: guid(containers[i].id, workerIdentity.id, blobContributor)
  scope: containers[i]
  properties: {
    roleDefinitionId: blobContributor
    principalId: workerIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}]

resource webWorkRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(work.id, webIdentity.id, queueSender)
  scope: work
  properties: {
    roleDefinitionId: queueSender
    principalId: webIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// Queue-scoped contributor permits visibility updates, message settlement and KEDA properties reads.
resource workerWorkRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(work.id, workerIdentity.id, queueContributor)
  scope: work
  properties: {
    roleDefinitionId: queueContributor
    principalId: workerIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource workerPoisonRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(poison.id, workerIdentity.id, queueSender)
  scope: poison
  properties: {
    roleDefinitionId: queueSender
    principalId: workerIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource backupStorage 'Microsoft.Storage/storageAccounts@2025-06-01' = if (enableBackupStorage) {
  name: backupStorageAccountName
  location: location
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    accessTier: 'Hot'
    supportsHttpsTrafficOnly: true
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    defaultToOAuthAuthentication: true
    allowCrossTenantReplication: false
    publicNetworkAccess: 'Enabled'
    encryption: {
      keySource: 'Microsoft.Storage'
      services: { blob: { enabled: true } }
    }
  }
}

resource backupBlobs 'Microsoft.Storage/storageAccounts/blobServices@2025-06-01' = if (enableBackupStorage) {
  parent: backupStorage
  name: 'default'
  properties: {}
}

resource backups 'Microsoft.Storage/storageAccounts/blobServices/containers@2025-06-01' = if (enableBackupStorage) {
  parent: backupBlobs
  name: 'backups'
  properties: { publicAccess: 'None' }
}

resource recoveryIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = if (enableBackupStorage) {
  name: '${namePrefix}-recovery-id'
  location: location
}

// Attached only to the dedicated backup job, never Web/work/reconcile. Export-only on the source.
resource recoveryTableRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (enableBackupStorage) {
  name: guid(recordsTable.id, recoveryIdentity.id, tableReader)
  scope: recordsTable
  properties: {
    roleDefinitionId: tableReader
    principalId: recoveryIdentity!.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource recoveryBlobRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for i in [0, 1, 3]: if (enableBackupStorage) {
  name: guid(containers[i].id, recoveryIdentity.id, blobReader)
  scope: containers[i]
  properties: {
    roleDefinitionId: blobReader
    principalId: recoveryIdentity!.properties.principalId
    principalType: 'ServicePrincipal'
  }
}]

resource recoveryDestinationRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (enableBackupStorage) {
  name: guid(backups.id, recoveryIdentity.id, blobContributor)
  scope: backups
  properties: {
    roleDefinitionId: blobContributor
    principalId: recoveryIdentity!.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

output environmentName string = environment.name
output environmentId string = environment.id
output environmentDefaultDomain string = environment.properties.defaultDomain
output primaryStorageAccountName string = storage.name
output primaryStorageAccountId string = storage.id
output storageEndpoints object = storage.properties.primaryEndpoints
output storageNames object = {
  table: recordsTable.name
  recordsContainer: 'records'
  attachmentsContainer: 'attachments'
  vectorsContainer: 'vectors'
  keysContainer: 'keys'
  workQueue: work.name
  poisonQueue: poison.name
}
output webManagedIdentity object = {
  name: webIdentity.name
  resourceId: webIdentity.id
  clientId: webIdentity.properties.clientId
  principalId: webIdentity.properties.principalId
}
output workerManagedIdentity object = {
  name: workerIdentity.name
  resourceId: workerIdentity.id
  clientId: workerIdentity.properties.clientId
  principalId: workerIdentity.properties.principalId
}
output backup object = enableBackupStorage ? {
  accountName: backupStorage.name
  accountId: backupStorage.id
  blobEndpoint: backupStorage!.properties.primaryEndpoints.blob
  containerName: 'backups'
  recoveryIdentityId: recoveryIdentity.id
  recoveryClientId: recoveryIdentity!.properties.clientId
  recoveryPrincipalId: recoveryIdentity!.properties.principalId
} : {}
