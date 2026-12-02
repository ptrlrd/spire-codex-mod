using System;
using System.IO;
using SpireCodex.Core;
using Xunit;

namespace SpireCodex.Tests;

// A test copy of the game points the mod at its own folder; normal play is unchanged.
public sealed class DataDirTests
{
    [Fact]
    public void WithoutTheOverrideItIsAppDataSpireCodex()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpireCodex");
        Assert.Equal(expected, DataDir.Resolve(null));
        Assert.Equal(expected, DataDir.Resolve("  "));
    }

    [Fact]
    public void TheOverrideIsUsedAsIs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sts2-test-env", "host", "SpireCodex");
        Assert.Equal(dir, DataDir.Resolve(dir));
        Assert.Equal(dir, DataDir.Resolve(" " + dir + " "));
    }
}
