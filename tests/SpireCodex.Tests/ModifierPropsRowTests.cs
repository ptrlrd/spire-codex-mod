using SpireCodex.Replay;
using Xunit;

namespace SpireCodex.Tests;

// Fakes shaped like the game's ModifierModel -> ToSerializable() -> SerializableModifier.Props
// (SavedProperties: list fields of SavedProperty<T> {name, value}), read through the same
// reflection path the mod takes in game.
public sealed class ModifierPropsRowTests
{
    private sealed record FakeModelId(string Category, string Entry)
    {
        public override string ToString() => Category + "." + Entry;
    }

    private struct Prop<T>
    {
        public string name;
        public T value;
        public Prop(string n, T v) { name = n; value = v; }
    }

    private sealed class FakeProps
    {
        public List<Prop<int>>? ints;
        public List<Prop<bool>>? bools;
        public List<Prop<string>>? strings;
        public List<Prop<int[]>>? intArrays;
        public List<Prop<FakeModelId>>? modelIds;
        public List<Prop<object>>? cards;
    }

    private sealed class FakeSerializable(FakeProps? p)
    {
        public FakeProps? Props { get; } = p;
    }

    private sealed class FakeModifier(string id, FakeProps? p)
    {
        public string Id { get; } = id;
        public FakeSerializable ToSerializable() => new(p);
    }

    private static readonly FakeProps Regent = new()
    {
        modelIds = new() { new("CharacterModel", new FakeModelId("CHARACTER", "REGENT")) },
    };

    [Fact]
    public void CharacterCardsWritesTheRunHistoryShapeBesideModifiers()
    {
        var list = ModifierPropsRow.Read(new List<FakeModifier>
        {
            new("MODIFIER.SEALED_DECK", null),
            new("MODIFIER.CHARACTER_CARDS", Regent),
        });

        Assert.NotNull(list);
        Assert.Equal(2, list!.Count);
        Assert.Null(list[0]);
        var props = Assert.IsType<Dictionary<string, object?>>(list[1]);
        var row = Assert.IsType<Dictionary<string, object?>>(Assert.Single(Assert.IsType<List<object?>>(props["model_ids"])));
        Assert.Equal("CharacterModel", row["name"]);
        Assert.Equal("CHARACTER.REGENT", row["value"]);
        Assert.Single(props);
    }

    [Fact]
    public void NoSettingsLeavesTheKeyOut()
    {
        Assert.Null(ModifierPropsRow.Read(new List<FakeModifier> { new("MODIFIER.SEALED_DECK", null) }));
        Assert.Null(ModifierPropsRow.Read(new List<FakeModifier>()));
        Assert.Null(ModifierPropsRow.Read(null));
    }

    [Fact]
    public void EveryGroupIsWrittenAndCardsAreLeftOut()
    {
        var props = ModifierPropsRow.From(new FakeProps
        {
            ints = new() { new("Count", 2) },
            bools = new() { new("On", true) },
            strings = new() { new("Name", "x") },
            intArrays = new() { new("Values", new[] { 1, 2 }) },
            cards = new() { new("Card", new object()) },
        })!;

        Assert.Equal(new[] { "ints", "bools", "strings", "int_arrays" }, props.Keys);
        var values = (Dictionary<string, object?>)((List<object?>)props["int_arrays"]!)[0]!;
        Assert.Equal(new List<object?> { 1, 2 }, values["value"]);
    }

    [Fact]
    public void AModifierWithoutAnIdHasNoEntryAsInModifiers()
    {
        var list = ModifierPropsRow.Read(new List<FakeModifier> { new("", Regent), new("MODIFIER.CHARACTER_CARDS", Regent) });
        Assert.Single(list!);
    }
}
