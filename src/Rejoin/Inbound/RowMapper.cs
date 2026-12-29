using Rejoin.Data;
using Rejoin.Salesforce;

namespace Rejoin.Inbound;

// Writes a record that was just read from Salesforce into its row, or into a new row when there is none.
// The record is the newest state, so times are not compared.
public static class RowMapper
{
    public static Member Apply(SalesforceContact record, Member? row)
    {
        row ??= new Member { SalesforceId = record.Id, LastName = record.LastName };
        row.FirstName = record.FirstName;
        row.LastName = record.LastName;
        row.Email = record.Email;
        row.Country = record.MailingCountry;
        row.SalesforceModifiedAt = record.SystemModstamp;
        row.IsDeleted = false;
        return row;
    }

    public static Certification Apply(SalesforceCertification record, Certification? row)
    {
        // SQL owns these three, so Salesforce only gives a new row its starting values.
        row ??= new Certification
        {
            SalesforceId = record.Id,
            Name = record.Name,
            MemberId = record.Member__c,
            CertificateType = record.Certificate_Type__c,
            Status = record.Status__c,
            CreditHours = record.Credit_Hours__c,
            ExpiresOn = record.Expires_On__c,
        };
        row.Name = record.Name;
        row.MemberId = record.Member__c;
        row.CertificateType = record.Certificate_Type__c;
        row.IssuedOn = record.Issued_On__c;
        row.SalesforceModifiedAt = record.SystemModstamp;
        row.IsDeleted = false;
        return row;
    }
}
