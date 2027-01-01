@description('Globally unique Cosmos DB account name.')
param name string

@description('Azure region for the Cosmos DB account.')
param location string

@description('Tags applied to Cosmos DB resources.')
param tags object

@description('Whether to use consumption-based serverless request units.')
param serverless bool

@description('Enable seven days of continuous backups. Otherwise leave the account policy unspecified.')
param continuousBackup bool = false

@description('Provisioned database throughput. Ignored by the serverless profile.')
@minValue(400)
param provisionedThroughput int = 400

@description('Microsoft Entra principal that runs Grace during infrastructure validation.')
param developerPrincipalId string

@description('Optional managed-identity principal that runs Grace Server.')
param graceServerPrincipalId string = ''

@description('Grace Cosmos DB database name.')
param databaseName string = 'grace-dev'

@description('Grace event container name.')
param containerName string = 'grace-events'

var cosmosDataContributorRoleDefinitionId = '${account.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'

resource account 'Microsoft.DocumentDB/databaseAccounts@2024-05-15' = {
  name: name
  location: location
  tags: tags
  kind: 'GlobalDocumentDB'
  properties: {
    ...(continuousBackup ? {
      backupPolicy: {
        type: 'Continuous'
        continuousModeProperties: {
          tier: 'Continuous7Days'
        }
      }
    } : {})
    capabilities: serverless ? [
      {
        name: 'EnableServerless'
      }
    ] : []
    consistencyPolicy: {
      defaultConsistencyLevel: 'Session'
    }
    databaseAccountOfferType: 'Standard'
    disableKeyBasedMetadataWriteAccess: true
    enableAutomaticFailover: false
    enableFreeTier: false
    locations: [
      {
        failoverPriority: 0
        isZoneRedundant: false
        locationName: location
      }
    ]
    minimalTlsVersion: 'Tls12'
    publicNetworkAccess: 'Enabled'
  }
}

resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-05-15' = {
  parent: account
  name: databaseName
  properties: serverless ? {
    resource: {
      id: databaseName
    }
  } : {
    options: {
      throughput: provisionedThroughput
    }
    resource: {
      id: databaseName
    }
  }
}

resource container 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-05-15' = {
  parent: database
  name: containerName
  properties: {
    resource: {
      id: containerName
      indexingPolicy: {
        // The Reminder sweep uses this order for pages and its reverse for the upper bound.
        compositeIndexes: [
          [
            {
              path: '/_ts'
              order: 'ascending'
            }
            {
              path: '/id'
              order: 'ascending'
            }
          ]
        ]
        automatic: true
        // No query looks inside a DirectoryVersion's Files. Indexing them raised the cost of creating one with 100 files from 25 to 144 RU.
        // Before adding a query that filters or sorts on Files, put this path back in the index.
        excludedPaths: [
          {
            path: '/State/[]/Event/created/Files/*'
          }
        ]
        indexingMode: 'consistent'
        includedPaths: [
          {
            path: '/*'
          }
        ]
      }
      partitionKey: {
        kind: 'MultiHash'
        paths: [
          '/PartitionKey'
          '/PartitionKey2'
          '/PartitionKey3'
        ]
        version: 2
      }
    }
  }
}

// Grace Server does not create these containers, so the lab provisions the same layouts as the AppHost.
var libraryContainers = [
  {
    name: 'grace-library-control'
    paths: [
      '/PartitionKey'
    ]
  }
  {
    name: 'grace-library-changes'
    paths: [
      '/PartitionKey'
      '/PartitionKey2'
    ]
  }
  {
    name: 'grace-library-current'
    paths: [
      '/PartitionKey'
      '/PartitionKey2'
    ]
  }
  {
    name: 'grace-library-receipts'
    paths: [
      '/PartitionKey'
      '/PartitionKey2'
      '/PartitionKey3'
    ]
  }
  {
    name: 'grace-library-baselines'
    paths: [
      '/PartitionKey'
      '/PartitionKey2'
      '/PartitionKey3'
    ]
  }
]

resource libraryContainerResources 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-05-15' = [
  for libraryContainer in libraryContainers: {
    parent: database
    name: libraryContainer.name
    properties: {
      resource: {
        id: libraryContainer.name
        indexingPolicy: {
          automatic: true
          indexingMode: 'consistent'
          includedPaths: [
            {
              path: '/*'
            }
          ]
        }
        partitionKey: {
          kind: length(libraryContainer.paths) == 1 ? 'Hash' : 'MultiHash'
          paths: libraryContainer.paths
          version: 2
        }
      }
    }
  }
]

resource developerAccess 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-05-15' = {
  parent: account
  name: guid(account.id, developerPrincipalId, cosmosDataContributorRoleDefinitionId)
  properties: {
    principalId: developerPrincipalId
    roleDefinitionId: cosmosDataContributorRoleDefinitionId
    scope: account.id
  }
}

resource graceServerAccess 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-05-15' = if (!empty(graceServerPrincipalId)) {
  parent: account
  name: guid(account.id, graceServerPrincipalId, cosmosDataContributorRoleDefinitionId)
  properties: {
    principalId: graceServerPrincipalId
    roleDefinitionId: cosmosDataContributorRoleDefinitionId
    scope: account.id
  }
}

output accountName string = account.name
output endpoint string = account.properties.documentEndpoint
output databaseName string = database.name
output containerName string = container.name
