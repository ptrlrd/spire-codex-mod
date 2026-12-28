using System;
using System.Collections.Generic;
using System.IO;

namespace SpireCodex.Api;

// Which of the game's save profiles may upload. Kept free of game and Godot types so the test
// project can compile it.
//
// A slot is the profile number the game shows (1-based); null means it could not be determined.
// Slot N covers both the modded and the vanilla copy of profile N.
public static class ProfileFilter
{
    // enabled[0] is profile 1. With nothing excluded every run uploads, known profile or not, so
    // players who never touch the setting see no change. With anything excluded, a run whose
    // profile is unknown stays local: it can be sent later, but an upload cannot be taken back.
    public static bool Allows(int? slot, IReadOnlyList<bool> enabled)
    {
        var excludesAny = false;
        foreach (var on in enabled) excludesAny |= !on;
        if (!excludesAny) return true;
        return slot is { } n && n >= 1 && n <= enabled.Count && enabled[n - 1];
    }

    // The profile a finished run belongs to, read from where the game saved it:
    // <root>/[modded/]profile<N>/.../<start_time>.run
    public static int? SlotFromRunPath(string root, string path)
    {
        try
        {
            var parts = Path.GetRelativePath(root, path).Split('/', '\\');
            var at = parts.Length > 1 && parts[0].Equals("modded", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            const string prefix = "profile";
            // The last part is the file name, never the profile folder.
            if (at >= parts.Length - 1 || !parts[at].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
            return int.TryParse(parts[at].AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
        }
        catch { return null; }
    }
}
