using System;
using System.Reflection;

namespace SpireCodex.Replay;

// Cairn Playback's replay status, read by reflection: no reference to that mod, and without it
// everything here reads "not replaying". The contract (Cairn Playback 0.9.10 and later,
// CairnPlayback.PlaybackStatus):
//   - static bool IsReplaying: a replay drives the current run, already true when the replayed
//     run starts and until the replay stops, finishes or hands the run over;
//   - static event Action<string, int, string> HandedOff(tape path, index of the last record the
//     replay performed, reason): raised after IsReplaying turns false, when the player plays on
//     (Take over, or a replayed in-progress recording reaching its resume point).
//
// Why the journal cares: a replay is not a run the player played. Journalled like one it would be
// a second journal of the same seed, open competitive mode for it and could be mistaken for the
// player's own run. ReplayRecorder holds such a journal aside and keeps it only when the replay
// hands the run over (see ReplayRecorder.HoldsReplay).
internal static class PlaybackLink
{
    public const string TypeName = "CairnPlayback.PlaybackStatus";
    public const string AssemblyName = "CairnPlayback";

    private static PropertyInfo? _isReplaying;
    private static bool _subscribed;

    // Looks for the status type until found. Cheap once found; a lookup scans the loaded assemblies.
    public static Type? Locate()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != AssemblyName) continue;
            try
            {
                if (assembly.GetType(TypeName, throwOnError: false) is { } type) return type;
            }
            catch { }
        }
        return null;
    }

    // Binds to `type` (tests pass a stand-in). False when it lacks a static bool IsReplaying.
    public static bool Bind(Type? type, Action<string, int, string>? onHandedOff)
    {
        if (type == null) return false;
        var prop = type.GetProperty("IsReplaying", BindingFlags.Public | BindingFlags.Static);
        if (prop?.PropertyType != typeof(bool) || prop.GetMethod == null) return false;
        _isReplaying = prop;
        var evt = type.GetEvent("HandedOff", BindingFlags.Public | BindingFlags.Static);
        if (!_subscribed && onHandedOff != null && evt?.EventHandlerType == typeof(Action<string, int, string>))
        {
            evt.AddEventHandler(null, onHandedOff);
            _subscribed = true;
        }
        return true;
    }

    // True while Cairn Playback drives the run; false when it does not, is not loaded or cannot be read.
    public static bool IsReplaying(Action<string, int, string>? onHandedOff)
    {
        if (_isReplaying == null && !Bind(Locate(), onHandedOff)) return false;
        try { return _isReplaying!.GetValue(null) is true; }
        catch { return false; }
    }

    // For tests: forget the bound type.
    internal static void Reset()
    {
        _isReplaying = null;
        _subscribed = false;
    }
}
