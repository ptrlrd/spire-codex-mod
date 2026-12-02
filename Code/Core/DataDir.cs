using System;
using System.IO;

namespace SpireCodex.Core;

// Where the mod keeps its own files (journals, markers, sign-in, consent). Normally
// %APPDATA%\SpireCodex. A test copy of the game sets SPIRECODEX_DATA_DIR so its files stay in
// the test folder: Windows resolves ApplicationData itself and ignores a changed APPDATA.
public static class DataDir
{
    public const string EnvVar = "SPIRECODEX_DATA_DIR";

    public static string Root { get; } = Resolve(Environment.GetEnvironmentVariable(EnvVar));

    public static string Resolve(string? overrideDir) =>
        string.IsNullOrWhiteSpace(overrideDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpireCodex")
            : Path.GetFullPath(overrideDir.Trim());
}
