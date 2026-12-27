namespace Grace.Operations.Data

open Microsoft.Data.SqlClient
open System
open System.Data
open System.Threading

/// Chooses whether schema initialization may connect to `master` to create the operations database.
type OperationsUsageSchemaBootstrapMode =

    /// Opens only the configured target database, which supports least-privilege users without `master` access.
    | TargetDatabaseOnly = 1

    /// Opens `master` first to create the configured target database when an admin bootstrap caller opts in.
    | CreateDatabaseIfMissing = 2

/// Describes the SQL connections needed for an operations usage schema initialization pass.
type internal OperationsUsageSchemaBootstrapPlan =
    {
        TargetDatabaseName: string option
        SchemaConnectionString: string
        DatabaseCreationConnectionString: string option
    }

/// Builds schema initialization plans without opening SQL connections.
[<RequireQualifiedAccess>]
module internal OperationsUsageSchemaBootstrapPlan =

    /// Creates a plan that uses the target database by default and connects to `master` only for explicit bootstrap.
    let create connectionString mode =
        let builder = SqlConnectionStringBuilder(connectionString)

        let targetDatabaseName =
            if String.IsNullOrWhiteSpace builder.InitialCatalog then
                None
            else
                Some builder.InitialCatalog

        let databaseCreationConnectionString =
            match mode, targetDatabaseName with
            | OperationsUsageSchemaBootstrapMode.CreateDatabaseIfMissing, Some _ ->
                let masterBuilder = SqlConnectionStringBuilder(connectionString)
                masterBuilder.InitialCatalog <- "master"
                Some masterBuilder.ConnectionString
            | _ -> None

        {
            TargetDatabaseName = targetDatabaseName
            SchemaConnectionString = connectionString
            DatabaseCreationConnectionString = databaseCreationConnectionString
        }

/// Provides SQL Server command text for the operations database and its schema.
[<RequireQualifiedAccess>]
module OperationsUsageSql =

    /// Names the SQL schema used by Grace operations data.
    [<Literal>]
    let SchemaName = "ops"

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

    /// Creates the configured operations database when SQL Server does not already contain it.
    [<Literal>]
    let CreateDatabaseIfMissing =
        """
IF DB_ID(@DatabaseName) IS NULL
BEGIN
    DECLARE @CreateDatabaseSql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@DatabaseName);
    EXEC(@CreateDatabaseSql);
END;
"""

/// Ensures the operations database and its `ops` schema exist before a caller writes operations data.
type OperationsUsageSchema(connectionString: string, ?bootstrapMode: OperationsUsageSchemaBootstrapMode) =

    /// Describes whether this schema pass is target-only or explicit admin bootstrap.
    let bootstrapMode = defaultArg bootstrapMode OperationsUsageSchemaBootstrapMode.TargetDatabaseOnly

    /// Captures the connection strings used by this schema pass without opening SQL connections.
    let bootstrapPlan = OperationsUsageSchemaBootstrapPlan.create connectionString bootstrapMode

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

    /// Creates the configured operations database when the connection string points at a database that is absent.
    let ensureDatabaseCreatedAsync cancellationToken =
        task {
            match bootstrapPlan.DatabaseCreationConnectionString, bootstrapPlan.TargetDatabaseName with
            | Some databaseCreationConnectionString, Some databaseName ->
                use! connection = openConnectionAsync databaseCreationConnectionString cancellationToken
                use command = connection.CreateCommand()
                command.CommandType <- CommandType.Text
                command.CommandText <- OperationsUsageSql.CreateDatabaseIfMissing

                let parameter = command.Parameters.Add("@DatabaseName", SqlDbType.NVarChar, 128)
                parameter.Value <- databaseName
                let! _ = command.ExecuteNonQueryAsync cancellationToken
                return ()
            | _ -> return ()
        }

    /// Creates the database (in explicit bootstrap mode), the `ops` schema and the storage change table when absent.
    member _.EnsureCreatedAsync(cancellationToken: CancellationToken) =
        task {
            do! ensureDatabaseCreatedAsync cancellationToken
            use! connection = openConnectionAsync bootstrapPlan.SchemaConnectionString cancellationToken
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
