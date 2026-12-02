using System.Collections;
using System.Collections.Generic;
using System.Linq;
using SpireCodex.Core;

namespace SpireCodex.Replay;

// Each run modifier's saved settings, as the header's `modifier_props`: a list beside `modifiers`
// (same order and length), each entry that modifier's `props` in the shape the run save and the
// run-history file write (`modifiers[].props`), or null when it has none:
//
//   "modifiers": ["SEALED_DECK", "CHARACTER_CARDS"],
//   "modifier_props": [null, {"model_ids": [{"name": "CharacterModel", "value": "CHARACTER.REGENT"}]}]
//
// Why: `modifiers` names a modifier but not its settings. The custom-run "character cards"
// modifier needs the character whose cards it adds (CharacterCards.CharacterModel, the only
// [SavedProperty] on a modifier in v0.114.0); without it the game throws, so a replay could only
// read it from the run-history file on the computer that played the run. A list beside the ids,
// not a map by id: a custom run can hold one modifier twice with different settings.
//
// The values come from the game's own ModifierModel.ToSerializable().Props (SavedProperties),
// what the run save writes, so nothing here can drift from the save. Card and card-array
// properties (a whole SerializableCard each) are not written; no modifier has one.
internal static class ModifierPropsRow
{
    // SavedProperties field -> run-history JSON key.
    private static readonly (string Field, string Json)[] Groups =
    {
        ("ints", "ints"), ("bools", "bools"), ("strings", "strings"),
        ("intArrays", "int_arrays"), ("modelIds", "model_ids"),
    };

    // `modifiers` is RunState.Modifiers. Null entries are skipped, as the header's `modifiers`
    // skips them. Null when no modifier has settings, so the caller's Set() drops the key.
    public static List<object?>? Read(object? modifiers)
    {
        if (modifiers is not IEnumerable items || modifiers is string) return null;
        var list = new List<object?>();
        var any = false;
        foreach (var modifier in items)
        {
            // As the header's `modifiers` (Sts2Access.ReadBareIds): no entry for a modifier without an id.
            if (modifier == null || string.IsNullOrEmpty(Reflect.GetMember(modifier, "Id")?.ToString())) continue;
            var props = From(Reflect.GetMember(Reflect.Call(modifier, "ToSerializable"), "Props"));
            any |= props != null;
            list.Add(props);
        }
        return any ? list : null;
    }

    // A SavedProperties (or anything shaped like it: list fields of {name, value}) in the
    // run-history JSON shape. Null when no property resolves.
    public static Dictionary<string, object?>? From(object? props)
    {
        if (props == null) return null;
        var map = new Dictionary<string, object?>();
        foreach (var (field, json) in Groups)
        {
            if (Reflect.GetMember(props, field) is not IEnumerable entries) continue;
            var rows = new List<object?>();
            foreach (var entry in entries)
            {
                if (Reflect.GetMember(entry, "name") is not string name) continue;
                var value = Value(Reflect.GetMember(entry, "value"));
                if (value == null) continue;
                rows.Add(new Dictionary<string, object?> { ["name"] = name, ["value"] = value });
            }
            if (rows.Count > 0) map[json] = rows;
        }
        return map.Count > 0 ? map : null;
    }

    // ints/bools/strings as they are; int arrays as a list; a ModelId as its "CATEGORY.ENTRY"
    // text, the form the save writes.
    private static object? Value(object? value) => value switch
    {
        null => null,
        int or bool or string => value,
        int[] ints => ints.Select(i => (object?)i).ToList(),
        _ => value.ToString(),
    };
}
