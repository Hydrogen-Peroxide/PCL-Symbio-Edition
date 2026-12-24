using System.IO;

namespace PCL;

internal static class WorldSaveFolders
{
    internal static List<string> Scan(string root)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root, "*", new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        }).Where(dir => File.Exists(Path.Combine(dir, "level.dat"))).ToList();
    }

    internal static bool AffectsList(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var directory = Path.GetDirectoryName(name);
        return string.IsNullOrEmpty(directory) ||
            (string.IsNullOrEmpty(Path.GetDirectoryName(directory)) &&
             Path.GetFileName(name).Equals("level.dat", StringComparison.OrdinalIgnoreCase));
    }
}
