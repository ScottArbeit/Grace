targetScope = 'resourceGroup'

@description('Fresh primary Cosmos container for the three-level actor partition key.')
param primaryContainerName string = 'grace-events'

@description('Short stable suffix used to make globally unique lab resource names.')
@minLength(3)
@maxLength(12)
param deploymentSuffix string

@description('Azure region for disposable lab resources.')
param location string = resourceGroup().location

@description('Object ID of the Microsoft Entra user who validates the lab.')
param developerPrincipalId string

@description('User principal name of the Microsoft Entra user who administers the lab SQL database.')
param developerPrincipalName string

@description('Public IPv4 address allowed to connect to Azure SQL during the lab run.')
param clientIpAddress string = ''

@secure()
@description('Base64-encoded PEM certificate for the per-run lab CA.')
param redisCaCertificate string

@secure()
@description('Base64-encoded PEM certificate for the Redis TLS server.')
param redisServerCertificate string

@secure()
@description('Base64-encoded PEM private key for the Redis TLS server.')
param redisServerPrivateKey string

@secure()
@description('Base64-encoded Redis ACL file containing the generated per-run credential.')
param redisAclFile string

@description('Common tags added to disposable lab resources.')
param tags object = {
  environment: 'infrastructure-lab'
  lifecycle: 'disposable'
  project: 'Grace'
}

var normalizedSuffix = toLower(replace(deploymentSuffix, '-', ''))
var storageName = take('gracelab${normalizedSuffix}', 24)
var cosmosName = take('grace-cosmos-lab-${normalizedSuffix}', 44)
var serviceBusName = take('grace-sb-lab-${normalizedSuffix}', 50)
var sqlServerName = take('grace-sql-lab-${normalizedSuffix}', 63)
var redisContainerGroupName = take('grace-redis-lab-${normalizedSuffix}', 63)
var cosmosDatabaseName = 'grace-lab'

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

module storage 'modules/storage.bicep' = {
  name: 'storage'
  params: {
    developerPrincipalId: developerPrincipalId
    location: location
    name: storageName
    tags: tags
  }
}

module cosmos 'modules/cosmos.bicep' = {
  name: 'cosmos'
  params: {
    databaseName: cosmosDatabaseName
    containerName: primaryContainerName
    developerPrincipalId: developerPrincipalId
    location: location
    name: cosmosName
    serverless: true
    tags: tags
  }
}

resource cosmosAccount 'Microsoft.DocumentDB/databaseAccounts@2024-05-15' existing = {
  name: cosmosName
}

resource cosmosDatabase 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-05-15' existing = {
  parent: cosmosAccount
  name: cosmosDatabaseName
}

resource libraryContainerResources 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-05-15' = [
  for libraryContainer in libraryContainers: {
    parent: cosmosDatabase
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
    dependsOn: [
      cosmos
    ]
  }
]

module serviceBus 'modules/service-bus.bicep' = {
  name: 'service-bus'
  params: {
    developerPrincipalId: developerPrincipalId
    location: location
    name: serviceBusName
    tags: tags
  }
}

module sql 'modules/sql.bicep' = {
  name: 'sql'
  params: {
    administratorLogin: developerPrincipalName
    administratorObjectId: developerPrincipalId
    clientIpAddress: clientIpAddress
    location: location
    maxSizeBytes: 34359738368
    name: sqlServerName
    serverless: true
    skuCapacity: 1
    skuName: 'GP_S_Gen5_1'
    tags: tags
    tenantId: tenant().tenantId
  }
}

module redisContainer 'modules/redis-container.bicep' = {
  name: 'redis-container'
  params: {
    aclFile: redisAclFile
    caCertificate: redisCaCertificate
    dnsNameLabel: redisContainerGroupName
    location: location
    name: redisContainerGroupName
    serverCertificate: redisServerCertificate
    serverPrivateKey: redisServerPrivateKey
    tags: tags
  }
}

output profile string = 'infrastructure-lab'
output storageAccountName string = storage.outputs.accountName
output cosmosEndpoint string = cosmos.outputs.endpoint
output cosmosDatabaseName string = cosmos.outputs.databaseName
output cosmosContainerName string = cosmos.outputs.containerName
output serviceBusNamespace string = serviceBus.outputs.namespaceName
output serviceBusEventTopic string = serviceBus.outputs.eventTopicName
output serviceBusEventSubscription string = serviceBus.outputs.eventSubscriptionName
output sqlConnectionString string = sql.outputs.entraConnectionString
output redisContainerGroupName string = redisContainer.outputs.containerGroupName
output redisContainerImage string = redisContainer.outputs.image
output redisEndpoint string = redisContainer.outputs.fqdn
output redisTlsPort int = redisContainer.outputs.tlsPort
