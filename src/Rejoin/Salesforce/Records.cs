namespace Rejoin.Salesforce;

// The property names are the Salesforce field names, so no mapping is needed to read them.
public sealed record SalesforceContact(
    string Id,
    string? FirstName,
    string LastName,
    string? Email,
    string? MailingCountry,
    DateTime SystemModstamp);

public sealed record SalesforceCertification(
    string Id,
    string Name,
    string Member__c,
    string Certificate_Type__c,
    DateOnly Issued_On__c,
    string? Status__c,
    decimal? Credit_Hours__c,
    DateOnly? Expires_On__c,
    DateTime SystemModstamp);
