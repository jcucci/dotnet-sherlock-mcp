using Sherlock.MCP.Runtime.Inspection;

namespace Sherlock.MCP.Tests;

public class NuGetVersionsTests
{
    [Fact]
    public void SortDescending_StableRanksAbovePrereleaseOfSameVersion()
    {
        Assert.Equal(["1.0.0", "1.0.0-rc.1", "1.0.0-beta"], NuGetVersions.SortDescending(["1.0.0-beta", "1.0.0", "1.0.0-rc.1"]));
    }

    [Fact]
    public void SortDescending_NumericPrereleaseIdentifiersCompareNumerically()
    {
        Assert.Equal(["2.0.0-beta.10", "2.0.0-beta.2", "2.0.0-beta"], NuGetVersions.SortDescending(["2.0.0-beta.2", "2.0.0-beta", "2.0.0-beta.10"]));
    }

    [Fact]
    public void SortDescending_HigherCoreVersionBeatsStability()
    {
        Assert.Equal(["2.0.0-alpha", "1.9.9", "1.2.0"], NuGetVersions.SortDescending(["1.2.0", "2.0.0-alpha", "1.9.9"]));
    }

    [Theory]
    [InlineData("1.0", "1.0.0")]
    [InlineData("1.0.0+build.5", "1.0.0")]
    [InlineData("1.0.0-BETA", "1.0.0-beta")]
    public void Compare_EquivalentVersions_TieBreakOnlyOnRawText(string left, string right)
    {
        var sign = Math.Sign(NuGetVersions.Compare(left, right));

        Assert.Equal(Math.Sign(StringComparer.OrdinalIgnoreCase.Compare(left, right)), sign);
    }

    [Fact]
    public void Compare_NumericIdentifierRanksBelowAlphanumeric()
    {
        Assert.True(NuGetVersions.Compare("1.0.0-1", "1.0.0-alpha") < 0);
    }

    [Theory]
    [InlineData("10.0.0", false)]
    [InlineData("10.0.0+abc-def", false)]
    [InlineData("10.0.0-preview.1", true)]
    [InlineData("10.0.0-preview.1+abc-def", true)]
    public void IsPrerelease_IgnoresHyphensInBuildMetadata(string version, bool expected) =>
        Assert.Equal(expected, NuGetVersions.IsPrerelease(version));

    [Fact]
    public void PickHighest_UsesSemVerPrereleaseOrderingAndBuildMetadata()
    {
        Assert.Equal("1.0.0-preview.10", NuGetVersions.PickHighest(["1.0.0-preview.2", "1.0.0-preview.10"]));
        Assert.Equal("10.0.0+abc-def", NuGetVersions.PickHighest(["9.0.0", "10.0.0+abc-def"]));
        Assert.Equal("1.2.3", NuGetVersions.PickHighest(["1.2.3", "1.2.4-preview.1"]));
    }
}
