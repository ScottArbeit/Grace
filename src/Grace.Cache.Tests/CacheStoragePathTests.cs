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

    private static FSharpResult<Tuple<string, string>, string> Resolve(
        IReadOnlyDictionary<string, string> configured,
        string? launchProfile,
        string localApplicationData) =>
        Host.resolveStoragePaths(
            FuncConvert.FromFunc<string, string>(key => configured.TryGetValue(key, out var value) ? value : null!),
            launchProfile!,
            localApplicationData);

    /// <summary>The Grace.Cache launch profile with no settings defaults both paths under local application data.</summary>
    [Test]
    public void LaunchProfileDefaultsMissingPathsUnderLocalApplicationData()
    {
        var result = Resolve(new Dictionary<string, string>(), LaunchProfileName, LocalApplicationData);

        Assert.That(result.IsOk, Is.True, result.IsError ? result.ErrorValue : string.Empty);
        Assert.That(
            result.ResultValue,
            Is.EqualTo(Tuple.Create(
                Path.Combine(LocalApplicationData, "Grace", "Cache", "cache.db"),
                Path.Combine(LocalApplicationData, "Grace", "Cache", "managed"))));
    }

    /// <summary>A configured path wins over the launch profile's default, one setting at a time.</summary>
    [Test]
    public void ConfiguredPathWinsOverTheLaunchProfileDefault()
    {
        var configuredDatabase = Path.Combine(Path.GetTempPath(), "grace-cache-configured", "cache.db");
        var result = Resolve(
            new Dictionary<string, string> { ["Cache:DatabasePath"] = configuredDatabase },
            LaunchProfileName,
            LocalApplicationData);

        Assert.That(result.IsOk, Is.True);
        Assert.That(
            result.ResultValue,
            Is.EqualTo(Tuple.Create(configuredDatabase, Path.Combine(LocalApplicationData, "Grace", "Cache", "managed"))));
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
}
