trigger CertificationTrigger on Certification__c (before update) {
    CertificationOwnership.preventUnauthorizedEdit(Trigger.new, Trigger.oldMap);
}