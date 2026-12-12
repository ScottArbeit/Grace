using Aspire.Hosting.ApplicationModel;
using Microsoft.Data.SqlClient;
using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>Windows ARM64 cannot run the x64 SQL container. Give each local AppHost its own LocalDB instance
/// and keep it awake across Grace.Server restarts. Only resolving the server's setting starts SQL.</summary>
internal sealed class LocalOperationsDatabase : IValueProvider, IDisposable
{
    internal static bool UseLocalDb => OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64;

    internal const string OwnerArgument = "--own-local-operations-database";
    private readonly Lock gate = new();
    private Process? owner;
    private string? connectionString;
    private bool disposed;

    /// <summary>The launcher can kill AppHost without running Dispose. Only AppHost holds the write end
    /// of the owner's input pipe, so either closing it or exiting the process tells the owner to clean up.</summary>
    public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (owner is null)
            {
                var start = new ProcessStartInfo("dotnet")
                {
                    CreateNoWindow = true, UseShellExecute = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true,
                    ArgumentList = { typeof(LocalOperationsDatabase).Assembly.Location, OwnerArgument }
                };
                var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the LocalDB owner.");
                try
                {
                    connectionString = child.StandardOutput.ReadLine()
                        ?? throw new InvalidOperationException("LocalDB exited before providing a connection.");
                    owner = child;
                }
                catch
                {
                    child.StandardInput.Close();
                    child.Dispose();
                    throw;
                }
            }
            return ValueTask.FromResult(connectionString);
        }
    }

    /// <summary>Normal shutdown waits for removal and reports an unsuccessful cleanup.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (owner is null) return;
            using var child = owner;
            owner = null;
            child.StandardInput.Close();
            child.WaitForExit();
            if (child.ExitCode != 0) throw new InvalidOperationException($"LocalDB cleanup failed with exit code {child.ExitCode}.");
        }
    }

    /// <summary>Run the LocalDB tool against only the instance named by this AppHost.</summary>
    private static string LocalDb(string name, string command, params string[] options)
    {
        var start = new ProcessStartInfo("SqlLocalDB.exe")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
            ArgumentList = { command, name }
        };
        foreach (var option in options) start.ArgumentList.Add(option);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start SqlLocalDB.exe.");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"SqlLocalDB {command} failed for {name} with exit code {process.ExitCode}.");
        return output;
    }

    /// <summary>Use the instance's current pipe because the ARM64 client cannot load the x64 lookup DLL.</summary>
    private static SqlConnection OpenMaster(string name)
    {
        var info = LocalDb(name, "info");
        var pipeStart = info.IndexOf(@"np:\\.\pipe\LOCALDB#", StringComparison.OrdinalIgnoreCase);
        if (pipeStart < 0) throw new InvalidOperationException($"LocalDB did not report a pipe for {name}.");
        var settings = new SqlConnectionStringBuilder
        {
            DataSource = info[pipeStart..].Split('\n')[0].Trim(),
            IntegratedSecurity = true, TrustServerCertificate = true, Pooling = false, InitialCatalog = "master"
        };
        var master = new SqlConnection(settings.ConnectionString);
        master.Open();
        return master;
    }

    /// <summary>Drop the database while LocalDB still knows where its data and log files live.</summary>
    private static void DropDatabase(SqlConnection master, string name)
    {
        using var command = master.CreateCommand();
        command.CommandText = $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        command.ExecuteNonQuery();
    }

    /// <summary>A failed stop may have taken effect. Always attempt deletion and report every failure.</summary>
    internal static void StopAndDelete(Action stop, Action delete)
    {
        try
        {
            stop();
        }
        catch (Exception stopError)
        {
            try
            {
                delete();
            }
            catch (Exception deleteError)
            {
                throw new AggregateException(stopError, deleteError);
            }
            throw;
        }

        delete();
    }

    /// <summary>Own exactly one fresh instance. No caller supplies a database name, path or cleanup target.</summary>
    internal static void RunOwner()
    {
        var name = $"GraceOperations{Guid.NewGuid():N}";
        LocalDb(name, "create", "-s");
        try
        {
            using var master = OpenMaster(name);
            try
            {
                using var command = master.CreateCommand();
                command.CommandText = $"CREATE DATABASE [{name}]";
                command.ExecuteNonQuery();
                var settings = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = name, Pooling = true };
                Console.WriteLine(settings.ConnectionString);
                Console.ReadLine();
            }
            finally
            {
                try
                {
                    DropDatabase(master, name);
                }
                catch (Exception error) when (error is SqlException or InvalidOperationException)
                {
                    // A stopped instance gets a new pipe on restart. Retry before discarding the catalog.
                    LocalDb(name, "start");
                    using var retry = OpenMaster(name);
                    DropDatabase(retry, name);
                }
            }
        }
        finally
        {
            StopAndDelete(() => LocalDb(name, "stop", "-k"), () => LocalDb(name, "delete"));
        }
    }
}
