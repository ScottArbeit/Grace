namespace Grace.Operations.Data

open Microsoft.Data.SqlClient
open System
open System.Data
open System.Threading

/// Provides SQL Server commands for the operations schema and storage changes.
[<RequireQualifiedAccess>]
module OperationsUsageSql =

    /// Creates the operations schema when it is absent.
    [<Literal>]
    let CreateSchema = "IF SCHEMA_ID(N'ops') IS NULL EXEC(N'CREATE SCHEMA ops');"

    /// Keep the counter's exact UTC instant. The digest keeps variable-length keys within SQL index limits.
    [<Literal>]
    let CreateStorageChanges =
        """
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
"""

    /// Insert the batch in one atomic statement. Only an exact replay can skip a row. A different payload or
    /// a digest collision hits the unique key and fails the sweep instead of acknowledging missing data.
    [<Literal>]
    let InsertStorageChanges =
        """
WITH Batch AS (
    SELECT *, HASHBYTES('SHA2_256', HASHBYTES('SHA2_256', StoragePoolId)
                                + HASHBYTES('SHA2_256', ManifestAddress)) AS CounterKey
    FROM OPENJSON(@Changes) WITH (
        StoragePoolId nvarchar(max), ManifestAddress nvarchar(max), Revision bigint,
        LogicalBytesDelta bigint, RecordedAtSeconds bigint, RecordedAtNanoseconds int
    )
)
INSERT ops.RepositoryStorageChange
    (RepositoryId, CounterKey, StoragePoolId, ManifestAddress, Revision,
     LogicalBytesDelta, RecordedAtSeconds, RecordedAtNanoseconds)
SELECT @RepositoryId, b.CounterKey, b.StoragePoolId, b.ManifestAddress, b.Revision,
       b.LogicalBytesDelta, b.RecordedAtSeconds, b.RecordedAtNanoseconds
FROM Batch AS b
WHERE NOT EXISTS (
    SELECT 1 FROM ops.RepositoryStorageChange AS s WITH (UPDLOCK, HOLDLOCK)
    WHERE s.RepositoryId = @RepositoryId AND s.CounterKey = b.CounterKey AND s.Revision = b.Revision
      AND CONVERT(varbinary(max), s.StoragePoolId) = CONVERT(varbinary(max), b.StoragePoolId)
      AND CONVERT(varbinary(max), s.ManifestAddress) = CONVERT(varbinary(max), b.ManifestAddress)
      AND s.LogicalBytesDelta = b.LogicalBytesDelta AND s.RecordedAtSeconds = b.RecordedAtSeconds
      AND s.RecordedAtNanoseconds = b.RecordedAtNanoseconds
);
"""

/// Initializes the operations schema in an existing database.
type OperationsUsageSchema(connectionString: string) =

    /// Opens the SQL connection used for one schema initialization pass.
    let openConnectionAsync databaseConnectionString cancellationToken =
        task {
            let connection = new SqlConnection(databaseConnectionString)
            do! connection.OpenAsync cancellationToken
            return connection
        }

    /// Executes a schema command against the operations database.
    let executeCommandAsync (connection: SqlConnection) commandText cancellationToken =
        task {
            use command = connection.CreateCommand()
            command.CommandType <- CommandType.Text
            command.CommandText <- commandText
            let! _ = command.ExecuteNonQueryAsync cancellationToken
            return ()
        }

    /// Creates the `ops` schema and storage change table when absent.
    member _.EnsureCreatedAsync(cancellationToken: CancellationToken) =
        task {
            use! connection = openConnectionAsync connectionString cancellationToken
            do! executeCommandAsync connection OperationsUsageSql.CreateSchema cancellationToken
            do! executeCommandAsync connection OperationsUsageSql.CreateStorageChanges cancellationToken
        }

/// One writer per server. Retry setup after failures and keep it off the Reference and empty sweep paths.
type OperationsStorageChanges(connectionString: string) =
    let setup = new SemaphoreSlim(1, 1)
    let mutable ready = false

    /// Deployment prepares SQL for the managed identity. Local and lab writers still initialize on first use.
    member _.RecordAsync(repositoryId: Guid, changes: string, cancellationToken: CancellationToken) =
        task {
            if String.IsNullOrWhiteSpace connectionString then
                invalidOp "Operations SQL is required to retain storage meter changes."

            do! setup.WaitAsync cancellationToken

            try
                if not ready then
                    let authentication =
                        SqlConnectionStringBuilder(
                            connectionString
                        )
                            .Authentication

                    if authentication
                       <> SqlAuthenticationMethod.ActiveDirectoryManagedIdentity then
                        do!
                            OperationsUsageSchema(connectionString)
                                .EnsureCreatedAsync cancellationToken

                    ready <- true
            finally
                setup.Release() |> ignore

            use connection = new SqlConnection(connectionString)
            do! connection.OpenAsync cancellationToken
            use command = connection.CreateCommand()
            command.CommandText <- OperationsUsageSql.InsertStorageChanges
            command.Parameters.Add("@RepositoryId", SqlDbType.UniqueIdentifier).Value <- repositoryId
            command.Parameters.Add("@Changes", SqlDbType.NVarChar, -1).Value <- changes
            let! _ = command.ExecuteNonQueryAsync cancellationToken
            return ()
        }
