using System;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Saves;
using SpireCodex.Api;

namespace SpireCodex.Core;

// The player's "which profiles upload" setting applied to the game.
internal static class UploadProfiles
{
    private static bool _warnedCurrent;
    private static bool _warnedPath;

    private static bool[] Enabled => new[]
    {
        SpireCodexConfig.UploadProfileOne,
        SpireCodexConfig.UploadProfileTwo,
        SpireCodexConfig.UploadProfileThree,
    };

    // For a finished .run file: judged by the folder it was saved in, never by the active profile.
    public static bool AllowsRunFile(string root, string path)
    {
        var slot = ProfileFilter.SlotFromRunPath(root, path);
        var allowed = ProfileFilter.Allows(slot, Enabled);
        if (!allowed && slot == null && !_warnedPath)
        {
            _warnedPath = true;
            MainFile.Logger.Info($"upload profiles: no profile folder in {path}; not uploading it " +
                                 "because a profile is excluded");
        }
        return allowed;
    }

    // For things sent while a run is being played (live status, competitive start). The game only
    // switches profiles from the menu, so the active profile is the run's profile.
    public static bool AllowsCurrent()
    {
        var enabled = Enabled;
        // Don't touch the game at all unless something is excluded.
        if (ProfileFilter.Allows(null, enabled)) return true;
        int? slot = null;
        try { slot = CurrentSlot(); }
        catch (Exception e)
        {
            if (!_warnedCurrent)
            {
                _warnedCurrent = true;
                MainFile.Logger.Info("upload profiles: cannot read the active profile (game version changed?); " +
                                     $"live status is off while a profile is excluded: {e.Message}");
            }
        }
        return ProfileFilter.Allows(slot, enabled);
    }

    // Separate and not inlined so a member removed by a game patch throws inside the caller's try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int? CurrentSlot() => SaveManager.Instance?.CurrentProfileId;
}
