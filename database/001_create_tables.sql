-- All times are UTC.

CREATE TABLE dbo.Members
(
    SalesforceId         char(18)      NOT NULL,
    FirstName            nvarchar(40)  NULL,
    LastName             nvarchar(80)  NOT NULL,
    Email                nvarchar(80)  NULL,
    Country              nvarchar(80)  NULL,
    SalesforceModifiedAt datetime2(3)  NOT NULL,
    IsDeleted            bit           NOT NULL,

    CONSTRAINT PK_Members PRIMARY KEY (SalesforceId)
);

CREATE TABLE dbo.Certifications
(
    SalesforceId         char(18)      NOT NULL,
    Name                 nvarchar(80)  NOT NULL,
    MemberId             char(18)      NOT NULL,
    CertificateType      nvarchar(255) NOT NULL,
    IssuedOn             date          NOT NULL,
    Status               nvarchar(255) NULL,
    CreditHours          decimal(5, 1) NULL,
    ExpiresOn            date          NULL,
    SalesforceModifiedAt datetime2(3)  NOT NULL,
    IsDeleted            bit           NOT NULL,

    CONSTRAINT PK_Certifications PRIMARY KEY (SalesforceId),
    -- No cascade: rows are marked deleted, never erased.
    CONSTRAINT FK_Certifications_Members FOREIGN KEY (MemberId) REFERENCES dbo.Members (SalesforceId)
);

CREATE INDEX IX_Certifications_MemberId ON dbo.Certifications (MemberId);

CREATE TABLE dbo.ChangeLog
(
    Id            bigint         IDENTITY(1, 1) NOT NULL,
    ReplayId      varbinary(128) NOT NULL,
    RecordId      char(18)       NOT NULL,
    Entity        nvarchar(80)   NOT NULL,
    ChangeType    nvarchar(20)   NOT NULL,
    -- Field names only, never values.
    ChangedFields nvarchar(max)  NOT NULL,
    CommittedAt   datetime2(3)   NOT NULL,
    AppliedAt     datetime2(3)   NOT NULL,

    CONSTRAINT PK_ChangeLog PRIMARY KEY (Id)
);

-- This is what stops an event from being applied twice.
CREATE UNIQUE INDEX IX_ChangeLog_ReplayId_RecordId ON dbo.ChangeLog (ReplayId, RecordId);

CREATE TABLE dbo.StreamState
(
    Topic    nvarchar(255)  NOT NULL,
    ReplayId varbinary(128) NULL,

    CONSTRAINT PK_StreamState PRIMARY KEY (Topic)
);
