using ModificationsKnown.Core.Common;
using ModificationsKnown.Core.Nexus;

namespace ModificationsKnown.Tests;

public sealed class NexusVersionTextTests
{
    [Theory]
    [InlineData("5.5.6", "Together-67-5-5-5-1700000000.zip", "5.5.6")]
    [InlineData("v1", "Together-67-5-5-5-1700000000.zip", "5.5.5")]
    [InlineData(null, "Together-123-5-5-5-1700000000.zip", null)]
    [InlineData(null, "nxm-67-3685.zip", null)]
    public void ResolveLegacyUploadUsesTheVersionOrAnArchiveNameBoundToTheMod(string? version, string name, string? expected) =>
        Assert.Equal(expected, NexusVersionText.ResolveLegacyFile("67", version, name, null));

    [Fact]
    public void ExtractsSemanticVersionFromVersionNameWhenApiVersionIsVPrefixOnly()
    {
        var version = new NexusFileVersion(
            "1", "2", "Warning Editor 1.8.3-v1", "v1", "Main", null, true);
        var file = new NexusModFile("f", "Warning Editor 1.8.3-v1", true, null, 1);

        Assert.Equal("1.8.3-v1", NexusVersionText.Resolve(version, file));
        Assert.False(VersionText.IsNewer("1.8.1-v2", "1.8.3-v1"));
    }
}
