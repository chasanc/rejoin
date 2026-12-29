// Rejoin in Azure, switched on only for demos. Deployed into one resource group by .github/workflows/azure.yml.

param location string = resourceGroup().location

@description('The one public IPv4 address that may open the status page and reach the database.')
@secure()
param allowedIp string

param image string
param registryUser string

@secure()
param registryToken string

@secure()
param sqlPassword string

@secure()
param salesforceLoginUrl string

@secure()
param salesforceClientId string

@secure()
param salesforceClientSecret string

// azure/app and azure/setup use the same names.
var appName = 'rejoin'
var databaseName = 'Rejoin'
var sqlLogin = 'rejoinadmin'

resource sqlServer 'Microsoft.Sql/servers@2023-08-01' = {
  name: 'rejoin-${uniqueString(resourceGroup().id)}'
  location: location
  properties: {
    administratorLogin: sqlLogin
    administratorLoginPassword: sqlPassword
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
  }
}

resource database 'Microsoft.Sql/servers/databases@2023-08-01' = {
  parent: sqlServer
  name: databaseName
  location: location
  sku: {
    name: 'GP_S_Gen5'
    tier: 'GeneralPurpose'
    family: 'Gen5'
    capacity: 2
  }
  properties: {
    // Never costs money: at the end of the free amount the database stops until next month.
    // It also pauses after 15 idle minutes, which the free offer fixes.
    useFreeLimit: true
    freeLimitExhaustionBehavior: 'AutoPause'
    maxSizeBytes: 34359738368
    requestedBackupStorageRedundancy: 'Local'
  }
}

// 0.0.0.0 is Azure's name for "Azure services", which includes other customers' resources: the password guards that.
resource allowAzure 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: sqlServer
  name: 'AllowAllWindowsAzureIps'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

resource allowMyIp 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: sqlServer
  name: 'my-ip'
  properties: {
    startIpAddress: allowedIp
    endIpAddress: allowedIp
  }
}

resource environment 'Microsoft.App/managedEnvironments@2026-01-01' = {
  name: 'rejoin-env'
  location: location
  properties: {
    // No log storage, so nothing is billed for it. The live log stream still works.
    appLogsConfiguration: {
      destination: 'none'
    }
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
  }
}

resource app 'Microsoft.App/containerApps@2026-01-01' = {
  name: appName
  location: location
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      // Single mode starts the new revision before it stops the old one, so the workflow stops the app first.
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 5080
        allowInsecure: false
        ipSecurityRestrictions: [
          {
            name: 'my-ip'
            action: 'Allow'
            ipAddressRange: '${allowedIp}/32'
          }
        ]
      }
      registries: [
        {
          server: 'ghcr.io'
          username: registryUser
          passwordSecretRef: 'registry-token'
        }
      ]
      secrets: [
        { name: 'registry-token', value: registryToken }
        {
          name: 'connection-string'
          // The long timeout and the retries wait for a paused database to resume.
          value: 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Database=${databaseName};User Id=${sqlLogin};Password=${sqlPassword};Encrypt=True;Connect Timeout=120;ConnectRetryCount=10;ConnectRetryInterval=10'
        }
        { name: 'salesforce-login-url', value: salesforceLoginUrl }
        { name: 'salesforce-client-id', value: salesforceClientId }
        { name: 'salesforce-client-secret', value: salesforceClientSecret }
      ]
    }
    template: {
      containers: [
        {
          name: appName
          image: image
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: [
            // The page answers only to its own address.
            { name: 'AllowedHosts', value: '${appName}.${environment.properties.defaultDomain}' }
            { name: 'ConnectionStrings__Rejoin', secretRef: 'connection-string' }
            { name: 'Salesforce__LoginUrl', secretRef: 'salesforce-login-url' }
            { name: 'Salesforce__ClientId', secretRef: 'salesforce-client-id' }
            { name: 'Salesforce__ClientSecret', secretRef: 'salesforce-client-secret' }
          ]
        }
      ]
      // Rejoin must run exactly once.
      scale: {
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
  // DbUp needs the database and the rule that lets the app in.
  dependsOn: [
    database
    allowAzure
  ]
}
