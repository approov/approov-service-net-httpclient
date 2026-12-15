// ApproovService.MAUI.Tests/ApproovServiceVersionTelemetryTests.cs
using System.IO;
using Xunit;

namespace Approov.Tests;

[Collection("ApproovService")]
public class ApproovServiceVersionTelemetryTests : IDisposable
{
    public ApproovServiceVersionTelemetryTests()
    {
        // Reset shared state before each test in case a prior test class left it dirty
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    public void Dispose()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    [Fact]
    public void Initialize_RealConfig_SetsUserPropertyWithVersion()
    {
        ApproovService.Initialize("dummy-config");
        Assert.Equal("approov-service-maui/" + ApproovService.Version, ApproovService.LastUserProperty);
        Assert.Equal("3.7.1", ApproovService.Version);
    }

    [Fact]
    public void Initialize_SetUserPropertyThrows_StillInitializes()
    {
        // The SDK already accepted the configuration. The version telemetry is not part of
        // initialization, so its failure must not leave the layer uninitialized for good.
        ApproovService.UserPropertyShouldThrow = true;

        ApproovService.Initialize("dummy-config");

        Assert.True(ApproovService.IsApproovProtectionEnabled());
        Assert.Equal(1, ApproovService.InitCallCount);
    }

    [Fact]
    public void Initialize_BypassMode_DoesNotSetUserProperty()
    {
        ApproovService.Initialize("");
        Assert.Null(ApproovService.LastUserProperty);
    }

    [Fact]
    public void VersionString_MatchesChangelog()
    {
        // Walk up from the test bin directory to find CHANGELOG.md at the repo root
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "CHANGELOG.md")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        string changelog = File.ReadAllText(Path.Combine(dir!.FullName, "CHANGELOG.md"));
        Assert.Contains("[" + ApproovService.Version + "]", changelog);
    }
}
