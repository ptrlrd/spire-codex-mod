using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using SpireCodex.Core;

namespace SpireCodex.Replay;

// v10 action stream: the game's own replay events (CombatReplayEvent: GameAction, HookAction,
// ResumeAction, PlayerChoice) written as journal rows, so a co-op run can be driven from one
// player's journal. This file turns the game's network structs (INetAction, NetPlayerChoiceResult)
// into journal values. It is pure, so the tests can feed it stand-in structs.
//
// The rule that matters: no Steam id or net id is ever written. Every ulong is a player id in
// these structs (NetUsePotionAction.targetPlayerId, NetPlayerChoiceResult.playerId and
// mutableCardOwner), so every ulong becomes that player's slot under a `_slot` key, or is left
// out when the slot is unknown.
internal static class NetActionRows
{
    private const int MaxDepth = 4;
    private const int MaxItems = 256;

    // How a value the walker cannot convert generically is written. A card handle resolver, for
    // instance, turns a NetCombatCard into { combat_card_index, c, id }.
    internal sealed class Context
    {
        public Func<ulong, int?> SlotOf { get; init; } = _ => null;

        // A NetCombatCard -> (journal card handle `c`, bare card id), when the card is known.
        public Func<object, (int? C, string? Id)> CombatCard { get; init; } = _ => (null, null);

        // A CardModel (canonical or mutable) -> (journal card handle `c` or null, ModelId string).
        public Func<object, (int? C, string? ModelId)> CardModel { get; init; } = _ => (null, null);
    }

    // The fields of a struct or object, as a journal object: snake_case keys, game values. Null
    // fields are left out (ReplayLine drops nulls the same way).
    public static Dictionary<string, object?> Fields(object value, Context ctx)
        => Fields(value, ctx, 0);

    private static Dictionary<string, object?> Fields(object value, Context ctx, int depth)
    {
        var o = new Dictionary<string, object?>();
        var type = value.GetType();
        foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            Put(o, f.Name, f.FieldType, () => f.GetValue(value), ctx, depth);
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || p.GetGetMethod() == null) continue;
            if (p.DeclaringType == typeof(object)) continue;
            Put(o, p.Name, p.PropertyType, () => p.GetValue(value), ctx, depth);
        }
        return o;
    }

    private static void Put(Dictionary<string, object?> o, string name, Type declared, Func<object?> read,
                            Context ctx, int depth)
    {
        object? v;
        try { v = read(); }
        catch { return; }
        if (v == null) return;
        var key = CoopRows.Snake(name) ?? name;
        if (IsPlayerId(declared, v))
        {
            if (ctx.SlotOf(Convert.ToUInt64(v)) is { } slot) o[SlotKey(key)] = slot;
            return;
        }
        var w = Value(v, ctx, depth + 1);
        if (w != null) o[key] = w;
    }

    private static bool IsPlayerId(Type declared, object v)
        => v is ulong || Nullable.GetUnderlyingType(declared) == typeof(ulong) || declared == typeof(ulong);

    // target_player_id -> target_player_slot, player_id -> player_slot, mutable_card_owner ->
    // mutable_card_owner_slot.
    public static string SlotKey(string snake)
        => snake.EndsWith("_id", StringComparison.Ordinal) ? snake[..^3] + "_slot"
            : snake == "id" ? "slot" : snake + "_slot";

    // One value: primitives as they are, enums by name, ModelId as "CATEGORY.ENTRY", cards through
    // the context, lists item by item, anything else by its fields. A ulong outside a named field
    // (an element of a list of player ids) is a player id too and becomes a slot.
    public static object? Value(object? v, Context ctx, int depth = 0)
    {
        switch (v)
        {
            case null: return null;
            case string s: return s;
            case bool or int or long or float or double or decimal:
                return v;
            case uint u: return (long)u;
            case short or ushort or byte or sbyte: return Convert.ToInt32(v);
            case ulong id: return ctx.SlotOf(id);
            case Enum e: return e.ToString();
        }
        var type = v.GetType();
        switch (type.Name)
        {
            case "ModelId":
                return v.ToString();
            case "NetCombatCard":
            {
                var index = Reflect.GetMember(v, "CombatCardIndex") as uint?;
                if (index == null) return null;
                var (c, id) = ctx.CombatCard(v);
                var card = new Dictionary<string, object?> { ["combat_card_index"] = (long)index.Value };
                if (c != null) card["c"] = c;
                if (id != null) card["id"] = id;
                return card;
            }
            case "NetDeckCard":
                return Reflect.GetMember(v, "DeckIndex") is uint deck
                    ? new Dictionary<string, object?> { ["deck_index"] = (long)deck }
                    : null;
        }
        if (IsCardModel(type))
        {
            var (c, modelId) = ctx.CardModel(v);
            var card = new Dictionary<string, object?>();
            if (modelId != null) card["model_id"] = modelId;
            if (c != null) card["c"] = c;
            return card.Count > 0 ? card : null;
        }
        if (depth >= MaxDepth) return null;
        if (v is IEnumerable list)
        {
            var items = new List<object?>();
            foreach (var item in list)
            {
                if (items.Count >= MaxItems) break;
                items.Add(Value(item, ctx, depth + 1));
            }
            return items;
        }
        var fields = Fields(v, ctx, depth);
        return fields.Count > 0 ? fields : null;
    }

    private static bool IsCardModel(Type? t)
    {
        for (; t != null; t = t.BaseType)
            if (t.Name == "CardModel") return true;
        return false;
    }

    // INetAction class name -> the row's `net_action`, kept as the game's name so a replayer can
    // find the type (ActionTypes) without a table: "NetPlayCardAction".
    public static string NetActionName(object action) => action.GetType().Name;
}
