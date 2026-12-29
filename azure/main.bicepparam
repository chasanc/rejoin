// Values come from environment variables, so no secret is in a file or in a command line.
using './main.bicep'

param image = readEnvironmentVariable('IMAGE')
param registryUser = readEnvironmentVariable('REGISTRY_USER')
param registryToken = readEnvironmentVariable('GHCR_READ_TOKEN')
param allowedIp = readEnvironmentVariable('ALLOWED_IP')
param sqlPassword = readEnvironmentVariable('SQL_ADMIN_PASSWORD')
param salesforceLoginUrl = readEnvironmentVariable('SALESFORCE_LOGIN_URL')
param salesforceClientId = readEnvironmentVariable('SALESFORCE_CLIENT_ID')
param salesforceClientSecret = readEnvironmentVariable('SALESFORCE_CLIENT_SECRET')
