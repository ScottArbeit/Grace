using System.Text.Json;
using Microsoft.FSharp.Core;
using NUnit.Framework;

namespace Grace.Cache.Tests;

/// <summary>Exercises how Grace.Cache chooses its database path and managed root at startup.</summary>
[TestFixture]
public sealed class CacheStoragePathTests
{
    private static readonly string LocalApplicationData = Path.Combine(Path.GetTempPath(), "grace-cache-local-app-data");

    /// <summary>The profile name in Grace.Cache's launchSettings.json, which dotnet run puts in DOTNET_LAUNCH_PROFILE.
    /// Written out here, not read from Host, so the tests fail if the code stops matching the real profile.</summary>
    private const string LaunchProfileName = "Grace.Cache";

    private const string HalfPairMessage =
        "Set both Cache__DatabasePath and Cache__ManagedRoot, or neither: the database and its managed root stay paired.";

    private static FSharpResult<Tuple<string, string>, string> Resolve(
        IReadOnlyDictionary<string, string> configured,
        string? launchProfile,
        string localApplicationData) =>
        Host.resolveStoragePaths(
            FuncConvert.FromFunc<string, string>(key => configured.TryGetValue(key, out var value) ? value : null!),
            launchProfile!,
            localApplicationData);

    /// <summary>The Grace.Cache launch profile with no settings defaults both paths to a Standalone folder under local
    /// application data, apart from DebugLocal's.</summary>
    [Test]
    public void LaunchProfileDefaultsBothPathsToTheStandaloneFolder()
    {
        var result = Resolve(new Dictionary<string, string>(), LaunchProfileName, LocalApplicationData);

        Assert.That(result.IsOk, Is.True, result.IsError ? result.ErrorValue : string.Empty);
        Assert.That(
            result.ResultValue,
            Is.EqualTo(Tuple.Create(
                Path.Combine(LocalApplicationData, "Grace", "Cache", "Standalone", "cache.db"),
                Path.Combine(LocalApplicationData, "Grace", "Cache", "Standalone", "managed"))));
    }

    /// <summary>Both configured paths are used as given, from the launch profile or any other launch.</summary>
    [TestCase(LaunchProfileName)]
    [TestCase(null)]
    public void BothConfiguredPathsAreUsedAsGiven(string? launchProfile)
    {
        var root = Path.Combine(Path.GetTempPath(), "grace-cache-configured");
        var configured = new Dictionary<string, string>
        {
            ["Cache:DatabasePath"] = Path.Combine(root, "cache.db"),
            ["Cache:ManagedRoot"] = Path.Combine(root, "managed"),
        };

        var result = Resolve(configured, launchProfile, LocalApplicationData);

        Assert.That(result.IsOk, Is.True, result.IsError ? result.ErrorValue : string.Empty);
        Assert.That(result.ResultValue, Is.EqualTo(Tuple.Create(Path.Combine(root, "cache.db"), Path.Combine(root, "managed"))));
    }

    /// <summary>One path without the other is refused, because the database records which ZIPs its managed root holds: a
    /// new database beside an old managed root would see files it has no record of.</summary>
    [TestCase(LaunchProfileName, "Cache:DatabasePath")]
    [TestCase(LaunchProfileName, "Cache:ManagedRoot")]
    [TestCase(null, "Cache:DatabasePath")]
    [TestCase(null, "Cache:ManagedRoot")]
    public void HalfAConfiguredPairIsRefused(string? launchProfile, string configuredKey)
    {
        var configured = new Dictionary<string, string>
        {
            [configuredKey] = Path.Combine(Path.GetTempPath(), "grace-cache-configured", "only-one"),
        };

        var result = Resolve(configured, launchProfile, LocalApplicationData);

        Assert.That(result.IsError, Is.True, result.IsOk ? result.ResultValue.ToString() : string.Empty);
        Assert.That(result.ErrorValue, Is.EqualTo(HalfPairMessage));
    }

    /// <summary>A launch from anywhere but the launch profile must configure both paths.</summary>
    [TestCase(null)]
    [TestCase("")]
    [TestCase("Another")]
    public void OtherLaunchesRequireBothPaths(string? launchProfile)
    {
        var result = Resolve(new Dictionary<string, string>(), launchProfile, LocalApplicationData);

        Assert.That(result.IsError, Is.True);
        Assert.That(result.ErrorValue, Is.EqualTo("Cache__DatabasePath is required."));
    }

    /// <summary>With no usable local application data folder there is no default: the launch fails with a clear reason
    /// instead of keeping the Cache in a path relative to wherever it was started.</summary>
    [TestCase("")]
    [TestCase("relative-folder")]
    public void LaunchProfileWithoutAnAbsoluteLocalApplicationDataFolderFails(string localApplicationData)
    {
        var result = Resolve(new Dictionary<string, string>(), LaunchProfileName, localApplicationData);

        Assert.That(result.IsError, Is.True, result.IsOk ? result.ResultValue.ToString() : string.Empty);
        Assert.That(result.ErrorValue, Does.Contain("local application data folder is unavailable"));
    }

    /// <summary>The checked-in launch profile is the one the resolver expects, and it names exactly one listener, which
    /// is all Grace.Cache accepts.</summary>
    [Test]
    public void CheckedInLaunchProfileHasTheExpectedNameAndOneListener()
    {
        var launchSettings = FindLaunchSettings();
        using var document = JsonDocument.Parse(File.ReadAllText(launchSettings));
        var profiles = document.RootElement.GetProperty("profiles");

        Assert.That(
            profiles.TryGetProperty(LaunchProfileName, out var profile),
            Is.True,
            $"{launchSettings} has no '{LaunchProfileName}' profile.");

        var urls = profile.GetProperty("applicationUrl")
            .GetString()!
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Assert.That(urls, Has.Length.EqualTo(1), $"The '{LaunchProfileName}' profile names {urls.Length} listeners.");
    }

    /// <summary>Finds Grace.Cache's launchSettings.json by walking up from the test output folder to the source tree.</summary>
    private static string FindLaunchSettings()
    {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "Grace.Cache", "Properties", "launchSettings.json");

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        Assert.Fail("Grace.Cache's launchSettings.json was not found above the test output folder.");
        return string.Empty;
    }
}
