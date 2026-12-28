using SpireCodex.Api;
using Xunit;

namespace SpireCodex.Tests;

public class ProfileFilterTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "steam", "76561198000000000");

    private static string Run(params string[] parts) => Path.Combine(Root, Path.Combine(parts));

    [Theory]
    [InlineData(1, "profile1")]
    [InlineData(3, "profile3")]
    public void ReadsTheSlotFromAVanillaPath(int slot, string folder)
        => Assert.Equal(slot, ProfileFilter.SlotFromRunPath(Root, Run(folder, "saves", "history", "1.run")));

    [Fact]
    public void ReadsTheSlotFromAModdedPath()
        => Assert.Equal(2, ProfileFilter.SlotFromRunPath(Root, Run("modded", "profile2", "saves", "history", "1.run")));

    [Theory]
    [InlineData("saves", "history", "1.run")]
    [InlineData("modded", "saves", "1.run")]
    [InlineData("profile", "saves", "1.run")]
    [InlineData("profile-1", "saves", "1.run")]
    [InlineData("profile0", "saves", "1.run")]
    [InlineData("backup", "profile1", "1.run")]
    public void UnknownLayoutHasNoSlot(params string[] parts)
        => Assert.Null(ProfileFilter.SlotFromRunPath(Root, Run(parts)));

    [Fact]
    public void AFileNamedLikeAProfileIsNotAProfile()
        => Assert.Null(ProfileFilter.SlotFromRunPath(Root, Run("profile1")));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(null)]
    public void EverythingUploadsWhenNothingIsExcluded(int? slot)
        => Assert.True(ProfileFilter.Allows(slot, new[] { true, true, true }));

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public void OnlyTheEnabledProfileUploads(int slot, bool expected)
        => Assert.Equal(expected, ProfileFilter.Allows(slot, new[] { true, false, false }));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(4)]
    public void AnUnknownProfileStaysLocalOnceAnythingIsExcluded(int? slot)
        => Assert.False(ProfileFilter.Allows(slot, new[] { true, true, false }));
}
