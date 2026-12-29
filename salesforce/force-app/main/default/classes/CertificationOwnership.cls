public with sharing class CertificationOwnership {

    public static void  preventUnauthorizedEdit(List<Certification__c> newCertificates, Map<Id, Certification__c> oldCertificateById) {
        
        if(FeatureManagement.checkPermission('Edit_SQL_Owned_Fields')) {
            return;
        }
        for(Certification__c newCertificate : newCertificates) {
            Certification__c oldCertificate = oldCertificateById.get(newCertificate.Id);
            //Status
            if(newCertificate.Status__c != oldCertificate.Status__c) {
                newCertificate.Status__c.addError('Status is managed in SQL Server and cannot be changed here.');
            }
            // credit hours
            if(newCertificate.Credit_Hours__c != oldCertificate.Credit_Hours__c) {
                newCertificate.Credit_Hours__c.addError('Credit Hours are managed in SQL Server and cannot be changed here.');
            }
            // expiration date
            if(newCertificate.Expires_On__c != oldCertificate.Expires_On__c) {
                newCertificate.Expires_On__c.addError('Expires on date is managed in SQL Server and cannot be changed here.');
            }
        }
    }


}