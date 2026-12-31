namespace PCL;

internal static class ModBase
{
    internal enum LogLevel { Debug, Normal, Hint }

    internal static void Log(string message, LogLevel level = LogLevel.Normal) { }
    internal static void Log(Exception exception, string message, LogLevel level) { }
}

internal static class ModBedrockGdk
{
    internal static bool IsGdkBuild(string directory) => false;
}

internal static class ModBedrockIsolation
{
    internal static string? OverrideIsolationRootForTests { get; set; }
    internal static bool IsAnyGameRunning() => false;
    internal static string GetIsolationRoot(string versionId) => OverrideIsolationRootForTests is { } root
        ? Path.Combine(root, versionId) : "";
    internal static string GetSharedRoot(string gameDirectory) => "";
}

internal static class ModBedrockMods
{
    internal const string ModsFolderName = "mods";
    internal const string PreloadFolderName = "preload";
}

internal static class ModBedrockAccounts
{
    internal static string? ActiveXuid => null;
}
