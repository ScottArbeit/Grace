-- Run as the configured Entra administrator in the deployed Operations database.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF SCHEMA_ID(N'ops') IS NULL EXEC(N'CREATE SCHEMA ops AUTHORIZATION dbo');

IF OBJECT_ID(N'ops.RepositoryStorageChange', N'U') IS NULL
    CREATE TABLE ops.RepositoryStorageChange (
        RepositoryId uniqueidentifier NOT NULL,
        CounterKey binary(32) NOT NULL,
        StoragePoolId nvarchar(max) NOT NULL,
        ManifestAddress nvarchar(max) NOT NULL,
        Revision bigint NOT NULL,
        LogicalBytesDelta bigint NOT NULL,
        RecordedAtSeconds bigint NOT NULL,
        RecordedAtNanoseconds int NOT NULL,
        PRIMARY KEY (RepositoryId, CounterKey, Revision)
    );

-- Use the managed identity's client ID as the binary SID for both creation and verification.
IF DATABASE_PRINCIPAL_ID(N'GraceServer') IS NULL
    CREATE USER [GraceServer] WITH SID = $(ClientSid), TYPE = E;

IF NOT EXISTS (
    SELECT 1 FROM sys.database_principals
    WHERE name = N'GraceServer' AND type = 'E' AND sid = $(ClientSid)
)
    THROW 50001, 'GraceServer does not match the deployed managed identity.', 1;

GRANT SELECT, INSERT ON OBJECT::ops.RepositoryStorageChange TO [GraceServer];
COMMIT TRANSACTION;
