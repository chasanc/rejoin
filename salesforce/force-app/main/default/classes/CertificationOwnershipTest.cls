/**
 * This class contains unit tests for validating the behavior of Apex classes
 * and triggers.
 *
 * Unit tests are class methods that verify whether a particular piece
 * of code is working properly. Unit test methods take no arguments,
 * commit no data to the database, and are flagged with the testMethod
 * keyword in the method definition.
 *
 * All test methods in an org are executed whenever Apex code is deployed
 * to a production org to confirm correctness, ensure code
 * coverage, and prevent regressions. All Apex classes are
 * required to have at least 75% code coverage in order to be deployed
 * to a production org. In addition, all triggers must have some code coverage.
 * 
 * The @isTest class annotation indicates this class only contains test
 * methods. Classes defined with the @isTest annotation do not count against
 * the org size limit for all Apex scripts.
 *
 * See the Apex Language Reference for more information about Testing and Code Coverage.
 */
@isTest
private class CertificationOwnershipTest {

    @TestSetup
    static void createData(){
        Profile p = [SELECT Id FROM Profile WHERE Name='Minimum Access - Salesforce'];
        User staffUser = new User(
            LastName = 'TestStaff',
            Alias = 'tstaff',
            Email = 'testuser@example.com',
            Username = 'teststaff' + DateTime.now().getTime() + '@example.com',
            ProfileId = p.Id,
            EmailEncodingKey='UTF-8',
            LanguageLocaleKey='en_US',
            LocaleSidKey='en_US',
            TimeZoneSidKey='GMT'
        );

        User integrationUser = new User(
            LastName = 'TestIntegration',
            Alias = 'testintg',
            Email = 'testintegration@example.com',
            Username = 'testintegration' + DateTime.now().getTime() + '@example.com',
            ProfileId = p.Id,
            EmailEncodingKey='UTF-8',
            LanguageLocaleKey='en_US',
            LocaleSidKey='en_US',
            TimeZoneSidKey='GMT'
        );

        insert new List<User>{ staffUser, integrationUser };

        // assign the permission set to the user
        PermissionSet psStaff = [SELECT Id FROM PermissionSet WHERE Name='Rejoin_Staff'];
        PermissionSet psIntegration = [SELECT Id FROM PermissionSet WHERE Name='Rejoin_Integration'];
        insert new List<PermissionSetAssignment>{
            new PermissionSetAssignment(AssigneeId = staffUser.Id, PermissionSetId = psStaff.Id),
            new PermissionSetAssignment(AssigneeId = integrationUser.Id, PermissionSetId = psIntegration.Id)
        };

        System.runAs(staffUser){
            // insert a contact with Lastname
            Contact member = new Contact(
                LastName = 'Test Staff Contact'
            );
            insert member;
            // create a certification
            Certification__c certification = new Certification__c(
                Member__c = member.Id,
                Certificate_Type__c = 'Risk Analyst',
                Issued_On__c = Date.newInstance(2026, 1, 15),
                Status__c = 'Pending'
            );
            insert certification;
        }
    }
    @isTest
    static void setupCreatesOneCertification() {
        Assert.areEqual(1, [SELECT COUNT() FROM Certification__c]);
    }

    //staff cannot change the status of a certification
    @isTest
    static void staffCannotChangeStatus() {
        User staffUser = [SELECT Id FROM User WHERE LastName = 'TestStaff' LIMIT 1];
        Certification__c certification = [SELECT Id FROM Certification__c LIMIT 1];

        certification.Status__c = 'Active';

        Database.SaveResult result;

        System.RunAs(staffUser){
            result = Database.update(certification, false);
            Assert.isFalse(result.isSuccess());
            Database.Error error = result.getErrors()[0];
            Assert.areEqual(StatusCode.FIELD_CUSTOM_VALIDATION_EXCEPTION, error.getStatusCode());
            Assert.areEqual('Status is managed in SQL Server and cannot be changed here.', error.getMessage());
            certification = [SELECT Status__c FROM Certification__c WHERE Id = :certification.Id LIMIT 1];
            Assert.areEqual('Pending', certification.Status__c);
        }
    }

    //staff cannot change the credit hours of a certification
    @isTest
    static void staffCannotChangeCreditHours() {
        User staffUser = [SELECT Id FROM User WHERE LastName = 'TestStaff' LIMIT 1];
        Certification__c certification = [SELECT Id FROM Certification__c LIMIT 1];

        certification.Credit_Hours__c = 5;

        Database.SaveResult result;

        System.RunAs(staffUser){
            result = Database.update(certification, false);
            Assert.isFalse(result.isSuccess());
            Database.Error error = result.getErrors()[0];
            Assert.areEqual(StatusCode.FIELD_CUSTOM_VALIDATION_EXCEPTION, error.getStatusCode());
            Assert.areEqual('Credit Hours are managed in SQL Server and cannot be changed here.', error.getMessage());
            certification = [SELECT Credit_Hours__c FROM Certification__c WHERE Id = :certification.Id LIMIT 1];
            Assert.areEqual(0, certification.Credit_Hours__c);
        }
    }
    //staff cannot change the expiry date of a certification
    @isTest
    static void staffCannotChangeExpiryDate() {
        User staffUser = [SELECT Id FROM User WHERE LastName = 'TestStaff' LIMIT 1];
        Certification__c certification = [SELECT Id FROM Certification__c LIMIT 1];

        certification.Expires_On__c = Date.newInstance(2030, 1, 1);

        Database.SaveResult result;

        System.RunAs(staffUser){
            result = Database.update(certification, false);
            Assert.isFalse(result.isSuccess());
            Database.Error error = result.getErrors()[0];
            Assert.areEqual(StatusCode.FIELD_CUSTOM_VALIDATION_EXCEPTION, error.getStatusCode());
            Assert.areEqual('Expires on date is managed in SQL Server and cannot be changed here.', error.getMessage());
            certification = [SELECT Expires_On__c FROM Certification__c WHERE Id = :certification.Id LIMIT 1];
            Assert.areEqual(null, certification.Expires_On__c);
        }
    }

    @Istest
    static void staffCanChangeIssueDate() {
        User staffUser = [SELECT Id FROM User WHERE LastName = 'TestStaff' LIMIT 1];
        Certification__c certification = [SELECT Id FROM Certification__c LIMIT 1];

        certification.Issued_On__c = Date.newInstance(2026, 2, 1);

        Database.SaveResult result;

        System.RunAs(staffUser){
            result = Database.update(certification, false);
            Assert.isTrue(result.isSuccess(), String.valueOf(result.getErrors()));
            certification = [SELECT Issued_On__c FROM Certification__c WHERE Id = :certification.Id LIMIT 1];
            Assert.areEqual(Date.newInstance(2026, 2, 1), certification.Issued_On__c);
        }
    }

    @Istest
    static void integrationCanChangeSqlOwnedFields() {
        User integrationUser = [SELECT Id FROM User WHERE LastName = 'TestIntegration' LIMIT 1];
        Certification__c certification = [SELECT Id FROM Certification__c LIMIT 1];

        certification.Credit_Hours__c = 5;
        certification.Status__c = 'Active';
        certification.Expires_On__c = Date.newInstance(2030, 1, 1);

        Database.SaveResult result;

        System.RunAs(integrationUser){
            result = Database.update(certification, false);
            Assert.isTrue(result.isSuccess(), String.valueOf(result.getErrors()));
            certification = [SELECT Status__c, Credit_Hours__c, Expires_On__c FROM Certification__c WHERE Id = :certification.Id LIMIT 1];
            Assert.areEqual('Active', certification.Status__c);
            Assert.areEqual(5, certification.Credit_Hours__c);
            Assert.areEqual(Date.newInstance(2030, 1, 1), certification.Expires_On__c);
        }
    }

    @Istest
    static void staffCanCreateWithSqlOwnedFields() {
        User staffUser = [SELECT Id FROM User WHERE LastName = 'TestStaff' LIMIT 1];

        System.RunAs(staffUser){
            Certification__c certification = new Certification__c(
                Member__c = [SELECT Id FROM Contact WHERE LastName = 'Test Staff Contact' LIMIT 1].Id,
                Certificate_Type__c = 'Risk Analyst',
                Credit_Hours__c = 5,
                Expires_On__c = Date.newInstance(2030, 1, 1),
                Issued_On__c = Date.newInstance(2026, 1, 15),
                Status__c = 'Active'
            );
            Database.SaveResult result = Database.insert(certification, false);
            Assert.isTrue(result.isSuccess(), String.valueOf(result.getErrors()));
            certification = [SELECT Status__c, Credit_Hours__c, Expires_On__c FROM Certification__c WHERE Id = :certification.Id LIMIT 1];
            Assert.areEqual('Active', certification.Status__c);
            Assert.areEqual(5, certification.Credit_Hours__c);
            Assert.areEqual(Date.newInstance(2030, 1, 1), certification.Expires_On__c);
        }
    }

    @isTest
    static void oneBadRecordDoesNotBlockTheOthers() {
        User staffUser = [SELECT Id FROM User WHERE LastName = 'TestStaff' LIMIT 1];
        Date newIssueDate = Date.newInstance(2026, 2, 1);

        System.runAs(staffUser){
            Contact member = [SELECT Id FROM Contact WHERE LastName = 'Test Staff Contact' LIMIT 1];
            List<Certification__c> certifications = new List<Certification__c>();
            for (Integer i = 0; i < 200; i++) {
                certifications.add(new Certification__c(
                    Member__c = member.Id,
                    Certificate_Type__c = 'Risk Analyst',
                    Issued_On__c = Date.newInstance(2026, 1, 15),
                    Status__c = 'Pending'
                ));
            }
            insert certifications;

            for (Certification__c certification : certifications) {
                certification.Issued_On__c = newIssueDate;
            }
            // The last record, so a trigger that only checks the first one fails this test.
            certifications[199].Status__c = 'Active';

            List<Database.SaveResult> results = Database.update(certifications, false);

            Integer savedCount = 0;
            for (Database.SaveResult result : results) {
                if (result.isSuccess()) {
                    savedCount++;
                }
            }
            Assert.areEqual(199, savedCount);
            Assert.isFalse(results[199].isSuccess());
            Assert.areEqual('Status is managed in SQL Server and cannot be changed here.', results[199].getErrors()[0].getMessage());
            Assert.areEqual(199, [SELECT COUNT() FROM Certification__c WHERE Issued_On__c = :newIssueDate]);
        }
    }
}