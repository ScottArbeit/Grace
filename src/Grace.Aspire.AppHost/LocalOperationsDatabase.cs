using Aspire.Hosting.ApplicationModel;
using Microsoft.Data.SqlClient;
using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>Windows ARM64 cannot run the x64 SQL container. Give each local AppHost its own LocalDB instance
/// and keep it awake across Grace.Server restarts. Only resolving the server's setting starts SQL.</summary>
internal sealed class LocalOperationsDatabase : IValueProvider, IDisposable
{
    internal static bool UseLocalDb => OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64;

    private readonly string name = $"GraceOperations{Guid.NewGuid():N}";
    private readonly Lock gate = new();
    private SqlConnection? master;
    private string? connectionString;
    private bool created;

    /// <summary>Run the LocalDB tool against only the instance named by this AppHost.</summary>
    private string LocalDb(string command, params string[] options)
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

    /// <summary>Use the instance's pipe directly because the ARM64 client cannot load the x64 LocalDB lookup DLL.</summary>
    public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (connectionString is null)
            {
                if (!created)
                {
                    LocalDb("create", "-s");
                    created = true;
                }

                var info = LocalDb("info");
                var pipeStart = info.IndexOf(@"np:\\.\pipe\LOCALDB#", StringComparison.OrdinalIgnoreCase);
                if (pipeStart < 0) throw new InvalidOperationException($"LocalDB did not report a pipe for {name}.");
                var settings = new SqlConnectionStringBuilder
                {
                    DataSource = info[pipeStart..].Split('\n')[0].Trim(),
                    IntegratedSecurity = true, TrustServerCertificate = true, Pooling = false, InitialCatalog = "master"
                };
                master?.Dispose();
                master = new SqlConnection(settings.ConnectionString);
                master.Open();
                using var command = master.CreateCommand();
                command.CommandText = $"IF DB_ID(N'{name}') IS NULL CREATE DATABASE [{name}]";
                command.ExecuteNonQuery();
                settings.InitialCatalog = name;
                settings.Pooling = true;
                connectionString = settings.ConnectionString;
            }
            return ValueTask.FromResult<string?>(connectionString);
        }
    }

    /// <summary>Remove this session's database files before deleting the private instance.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (!created) return;
            try
            {
                if (master?.State == System.Data.ConnectionState.Open)
                {
                    using var command = master.CreateCommand();
                    command.CommandText = $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
                    command.ExecuteNonQuery();
                }
            }
            finally
            {
                master?.Dispose();
                LocalDb("stop", "-k");
                LocalDb("delete");
                created = false;
            }
        }
    }
}
