-- All times are UTC.

CREATE TABLE dbo.Outbox
(
    Id              bigint        IDENTITY(1, 1) NOT NULL,
    CertificationId char(18)      NOT NULL,
    State           nvarchar(10)  NOT NULL CONSTRAINT DF_Outbox_State DEFAULT N'Pending',
    Attempts        int           NOT NULL CONSTRAINT DF_Outbox_Attempts DEFAULT 0,
    NextAttemptAt   datetime2(3)  NOT NULL CONSTRAINT DF_Outbox_NextAttemptAt DEFAULT SYSUTCDATETIME(),
    -- The error code, then a colon and Salesforce's message.
    LastError       nvarchar(max) NULL,
    CreatedAt       datetime2(3)  NOT NULL CONSTRAINT DF_Outbox_CreatedAt DEFAULT SYSUTCDATETIME(),

    CONSTRAINT PK_Outbox PRIMARY KEY (Id),
    CONSTRAINT FK_Outbox_Certifications FOREIGN KEY (CertificationId) REFERENCES dbo.Certifications (SalesforceId),
    CONSTRAINT CK_Outbox_State CHECK (State IN (N'Pending', N'Sent', N'Failed'))
);

CREATE INDEX IX_Outbox_State_CertificationId ON dbo.Outbox (State, CertificationId);
GO

-- A trigger, so that an edit made directly in SQL is caught too.
CREATE TRIGGER dbo.TR_Certifications_Outbox ON dbo.Certifications
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;

    -- inserted holds the new rows and deleted the old ones, any number of them.
    -- EXCEPT treats two NULLs as equal, which = and <> do not.
    -- The binary collation makes a change of letter case count as a change.
    INSERT INTO dbo.Outbox (CertificationId)
    SELECT i.SalesforceId
    FROM inserted AS i
    JOIN deleted AS d ON d.SalesforceId = i.SalesforceId
    WHERE EXISTS (
        SELECT i.Status COLLATE Latin1_General_BIN2, i.CreditHours, i.ExpiresOn
        EXCEPT
        SELECT d.Status COLLATE Latin1_General_BIN2, d.CreditHours, d.ExpiresOn);
END;
