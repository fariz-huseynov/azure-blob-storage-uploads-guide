// Storage for Files.Api and Files.Worker: one account, the uploads container, the two queues,
// a user-assigned managed identity with data-plane roles, and a lifecycle rule.
// Build only (no deployment in this guide): az bicep build --file infra/main.bicep

targetScope = 'resourceGroup'

@description('Short workload name used in resource names: letters and digits only.')
@minLength(2)
@maxLength(8)
param workloadName string = 'files'

@description('Environment name used in resource names, for example dev or prod.')
@maxLength(4)
param environmentName string = 'dev'

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Uploaded blobs are deleted this many days after their last change.')
@minValue(1)
param deleteAfterDays int = 30

var containerName = 'uploads'
var queueName = 'files-uploaded'
var poisonQueueName = 'files-uploaded-poison'

// Azure Verified Modules / CAF abbreviations: st = storage account, id = managed identity.
// Storage account names allow only 3-24 lowercase letters and digits and must be globally unique.
var storageAccountName = toLower(take('st${workloadName}${environmentName}${uniqueString(resourceGroup().id)}', 24))
var identityName = 'id-${workloadName}-${environmentName}'

// Built-in role definition IDs (the same in every tenant).
var roles = {
  storageBlobDataContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  storageQueueDataReader: '19e7f393-937e-4f77-808e-94535e297925'
  storageQueueDataMessageSender: 'c6a89b2d-59bc-44d0-9896-0f6e12d7b80a'
  storageQueueDataMessageProcessor: '8a0f0c08-91a1-4084-bc3d-661d67233fed'
}

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: identityName
  location: location
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageAccountName
  location: location
  kind: 'StorageV2'
  sku: {
    name: 'Standard_LRS'
  }
  properties: {
    // No account keys: connection strings, account SAS and service SAS stop working.
    // Clients authenticate with Microsoft Entra ID; SAS URLs must be user delegation SAS.
    allowSharedKeyAccess: false
    defaultToOAuthAuthentication: true
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
    minimumTlsVersion: 'TLS1_2'
    accessTier: 'Hot'
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource container 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: containerName
  properties: {
    publicAccess: 'None'
  }
}

resource queueService 'Microsoft.Storage/storageAccounts/queueServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource queue 'Microsoft.Storage/storageAccounts/queueServices/queues@2023-05-01' = {
  parent: queueService
  name: queueName
}

resource poisonQueue 'Microsoft.Storage/storageAccounts/queueServices/queues@2023-05-01' = {
  parent: queueService
  name: poisonQueueName
}

resource lifecycle 'Microsoft.Storage/storageAccounts/managementPolicies@2023-05-01' = {
  parent: storage
  name: 'default'
  properties: {
    policy: {
      rules: [
        {
          name: 'delete-old-uploads'
          enabled: true
          type: 'Lifecycle'
          definition: {
            filters: {
              blobTypes: [
                'blockBlob'
              ]
              prefixMatch: [
                '${containerName}/'
              ]
            }
            actions: {
              baseBlob: {
                delete: {
                  daysAfterModificationGreaterThan: deleteAfterDays
                }
              }
            }
          }
        }
      ]
    }
  }
}

// Data-plane roles for the identity both apps run as. Scoped to the account so the names stay
// readable; scope the blob role to the container or each queue role to its queue for tighter access.
//  - Blob Data Contributor: upload, read, delete, set metadata, and get a user delegation key.
//  - Queue Data Reader: the API's readiness check reads queue properties.
//  - Queue Data Message Sender: the API sends FileUploaded; the worker sends to the poison queue.
//  - Queue Data Message Processor: the worker receives and deletes messages.
var roleAssignments = [
  roles.storageBlobDataContributor
  roles.storageQueueDataReader
  roles.storageQueueDataMessageSender
  roles.storageQueueDataMessageProcessor
]

resource dataRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for roleId in roleAssignments: {
    name: guid(storage.id, identity.id, roleId)
    scope: storage
    properties: {
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleId)
      principalId: identity.properties.principalId
      principalType: 'ServicePrincipal'
    }
  }
]

@description('Storage:Blob:ServiceUri for both apps.')
output blobServiceUri string = storage.properties.primaryEndpoints.blob

@description('Storage:Queue:ServiceUri for both apps.')
output queueServiceUri string = storage.properties.primaryEndpoints.queue

@description('Client ID of the managed identity: set AZURE_CLIENT_ID to this in both apps.')
output identityClientId string = identity.properties.clientId

@description('Resource ID of the managed identity, to attach it to the app hosts.')
output identityId string = identity.id
