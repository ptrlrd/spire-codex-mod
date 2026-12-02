using System.Text.Json;
using SpireCodex.Replay;
using Xunit;

namespace SpireCodex.Tests;

// v10 action stream: the game's net structs become journal values a replayer can rebuild the
// INetAction from, and no net id ever reaches the journal.
public sealed class NetActionRowsTests
{
    private const ulong Host = 76561190000000001;
    private const ulong Client = 76561190000000002;

    private static readonly NetActionRows.Context Ctx = new()
    {
        SlotOf = id => id == Host ? 0 : id == Client ? 1 : null,
        CombatCard = net => (41, "STRIKE_SILENT"),
        CardModel = card => (null, "CARD.SHIV"),
    };

    // Stand-ins named as the game's types, which the walker recognises by name.
    private struct NetCombatCard
    {
        public uint CombatCardIndex { get; set; }
    }

    private struct NetDeckCard
    {
        public uint DeckIndex { get; set; }
    }

    private sealed record ModelId(string Category, string Entry)
    {
        public override string ToString() => Category + "." + Entry;
    }

    private struct NetPlayCardAction
    {
        public NetCombatCard card;
        public ModelId modelId;
        public uint? targetId;
    }

    private struct NetUsePotionAction
    {
        public uint potionIndex;
        public uint? targetId;
        public ulong? targetPlayerId;
        public bool enqueuedInCombat;
    }

    private struct MapCoord
    {
        public int col;
        public int row;
    }

    private struct NetMoveToMapCoordAction
    {
        public MapCoord destination;
    }

    private enum PlayerChoiceType { None, CanonicalCard, CombatCard, Index }

    private class CardModel { }

    private sealed class SilentShiv : CardModel { }

    private struct NetPlayerChoiceResult
    {
        public PlayerChoiceType type;
        public List<CardModel>? canonicalCards;
        public List<NetCombatCard>? combatCards;
        public List<NetDeckCard>? deckCards;
        public ulong? mutableCardOwner;
        public List<int>? indexes;
        public ulong? playerId;
    }

    [Fact]
    public void APlayCardKeepsTheGamesFieldsAndAddsTheCardHandle()
    {
        var play = new NetPlayCardAction
        {
            card = new NetCombatCard { CombatCardIndex = 12 },
            modelId = new ModelId("CARD", "STRIKE_SILENT"),
            targetId = 3,
        };
        var args = NetActionRows.Fields(play, Ctx);

        var card = Assert.IsType<Dictionary<string, object?>>(args["card"]);
        Assert.Equal(12L, card["combat_card_index"]);
        Assert.Equal(41, card["c"]);
        Assert.Equal("STRIKE_SILENT", card["id"]);
        Assert.Equal("CARD.STRIKE_SILENT", args["model_id"]);
        Assert.Equal(3L, args["target_id"]);
        Assert.Equal("NetPlayCardAction", NetActionRows.NetActionName(play));
    }

    [Fact]
    public void APlayerIdBecomesASlotAndIsNeverWritten()
    {
        var potion = new NetUsePotionAction { potionIndex = 1, targetPlayerId = Client, enqueuedInCombat = true };
        var args = NetActionRows.Fields(potion, Ctx);

        Assert.Equal(1, args["target_player_slot"]);
        Assert.False(args.ContainsKey("target_player_id"));
        Assert.False(args.ContainsKey("target_id")); // null fields are left out
        Assert.Equal(1L, args["potion_index"]);
        Assert.Equal(true, args["enqueued_in_combat"]);

        // an unknown player id is dropped, not written
        var stranger = NetActionRows.Fields(new NetUsePotionAction { targetPlayerId = 42 }, Ctx);
        Assert.False(stranger.ContainsKey("target_player_slot"));
        Assert.DoesNotContain(stranger.Values, v => v is ulong);
    }

    [Fact]
    public void NestedStructsBecomeObjects()
    {
        var move = new NetMoveToMapCoordAction { destination = new MapCoord { col = 3, row = 7 } };
        var args = NetActionRows.Fields(move, Ctx);
        var dest = Assert.IsType<Dictionary<string, object?>>(args["destination"]);
        Assert.Equal(3, dest["col"]);
        Assert.Equal(7, dest["row"]);
    }

    [Fact]
    public void AChoiceResultKeepsEveryCardFormAndSlotsItsPlayers()
    {
        var result = new NetPlayerChoiceResult
        {
            type = PlayerChoiceType.CombatCard,
            canonicalCards = new List<CardModel> { new SilentShiv() },
            combatCards = new List<NetCombatCard> { new() { CombatCardIndex = 5 } },
            deckCards = new List<NetDeckCard> { new() { DeckIndex = 2 } },
            mutableCardOwner = Host,
            indexes = new List<int> { 0, 2 },
            playerId = Client,
        };
        var row = NetActionRows.Fields(result, Ctx);

        Assert.Equal("CombatCard", row["type"]);
        Assert.Equal(0, row["mutable_card_owner_slot"]);
        Assert.Equal(1, row["player_slot"]);
        var canonical = Assert.IsType<List<object?>>(row["canonical_cards"]);
        Assert.Equal("CARD.SHIV", Assert.IsType<Dictionary<string, object?>>(canonical[0])["model_id"]);
        var combat = Assert.IsType<List<object?>>(row["combat_cards"]);
        Assert.Equal(5L, Assert.IsType<Dictionary<string, object?>>(combat[0])["combat_card_index"]);
        var deck = Assert.IsType<List<object?>>(row["deck_cards"]);
        Assert.Equal(2L, Assert.IsType<Dictionary<string, object?>>(deck[0])["deck_index"]);
        Assert.Equal(new List<object?> { 0, 2 }, row["indexes"]);

        // nothing that could be a net id survives anywhere in the row
        var json = JsonSerializer.Serialize(row);
        Assert.DoesNotMatch(@"\d{17,}", json);
    }

    [Fact]
    public void SlotKeysFollowTheFieldName()
    {
        Assert.Equal("target_player_slot", NetActionRows.SlotKey("target_player_id"));
        Assert.Equal("player_slot", NetActionRows.SlotKey("player_id"));
        Assert.Equal("mutable_card_owner_slot", NetActionRows.SlotKey("mutable_card_owner"));
    }
}
