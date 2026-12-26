using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace PCL;

/// <summary>
///     基岩版世界目录探测、备份与恢复。备份内写入元数据，恢复时优先回到原来的数据根目录。
/// </summary>
public static class ModBedrockWorldBackup
{
    private const string MetadataEntryName = "pcl-bedrock-backup.json";

    public static List<string> GetWorldsRoots()
    {
        var roots = new List<string>();

        void Add(string path)
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path) &&
                !roots.Contains(path, StringComparer.OrdinalIgnoreCase))
                roots.Add(path);
        }

        Add(GetPreferredWorldsRoot());

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Add(Path.Combine(roaming, "Minecraft Bedrock", "minecraftWorlds"));
        Add(Path.Combine(roaming, "Minecraft Bedrock", "Users", "Shared", "games", "com.mojang",
            "minecraftWorlds"));

        var users = Path.Combine(roaming, "Minecraft Bedrock", "Users");
        if (Directory.Exists(users))
            foreach (var user in Directory.GetDirectories(users))
                Add(Path.Combine(user, "games", "com.mojang", "minecraftWorlds"));

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Add(Path.Combine(local, "Packages", "Microsoft.MinecraftUWP_8wekyb3d8bbwe", "LocalState",
            "games", "com.mojang", "minecraftWorlds"));

        return roots;
    }

    public static string GetPreferredWorldsRoot()
    {
        return Path.Combine(ModBedrockAddons.DataDirectory, "minecraftWorlds");
    }

    /// <summary>返回基岩版世界名称与目录。</summary>
    public static List<(string Name, string Path)> GetWorlds()
    {
        var result = new List<(string Name, string Path)>();
        foreach (var root in GetWorldsRoots())
        foreach (var directory in SafeDirectories(root))
        {
            if (!File.Exists(Path.Combine(directory, "level.dat"))) continue;
            result.Add((Path.GetFileName(directory), directory));
        }

        return result;
    }

    /// <summary>把所有基岩版世界压缩到一个 zip，返回备份的世界数量。</summary>
    public static int BackupAll(string zipPath, Action<string>? onProgress = null)
    {
        var roots = GetWorldsRoots();
        var worlds = new JsonArray();
        var count = 0;

        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        if (File.Exists(zipPath)) File.Delete(zipPath);

        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            for (var rootIndex = 0; rootIndex < roots.Count; rootIndex++)
            {
                foreach (var directory in SafeDirectories(roots[rootIndex]))
                {
                    if (!File.Exists(Path.Combine(directory, "level.dat"))) continue;
                    var folderName = Path.GetFileName(directory);
                    var prefix = $"worlds/{rootIndex}/{folderName}/";
                    onProgress?.Invoke(folderName);

                    foreach (var file in SafeFiles(directory, "*", SearchOption.AllDirectories))
                    {
                        var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
                        archive.CreateEntryFromFile(file, prefix + relative, CompressionLevel.Optimal);
                    }

                    worlds.Add(new JsonObject
                    {
                        ["name"] = folderName,
                        ["rootIndex"] = rootIndex,
                        ["root"] = roots[rootIndex],
                        ["entryPrefix"] = prefix
                    });
                    count++;
                }
            }

            var metadata = new JsonObject
            {
                ["formatVersion"] = 1,
                ["createdAt"] = DateTime.Now.ToString("O"),
                ["worlds"] = worlds
            };
            var entry = archive.CreateEntry(MetadataEntryName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(metadata.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        return count;
    }

    /// <summary>从启动器生成的备份恢复世界，返回恢复的世界数量。</summary>
    public static int RestoreAll(string zipPath, Action<string>? onProgress = null)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
            throw new InvalidOperationException("BedrockGameRunning");

        using var archive = ZipFile.OpenRead(zipPath);
        var roots = GetWorldsRoots();
        var restored = 0;

        var metadataEntry = archive.GetEntry(MetadataEntryName);
        if (metadataEntry is not null)
        {
            using var reader = new StreamReader(metadataEntry.Open());
            var metadata = JsonNode.Parse(reader.ReadToEnd())?["worlds"] as JsonArray;
            if (metadata is null) throw new InvalidDataException("BedrockBackupMetadataInvalid");

            foreach (var node in metadata.OfType<JsonObject>())
            {
                var folderName = node["name"]?.ToString();
                var entryPrefix = node["entryPrefix"]?.ToString();
                if (string.IsNullOrWhiteSpace(folderName) || string.IsNullOrWhiteSpace(entryPrefix))
                    throw new InvalidDataException("BedrockBackupMetadataInvalid");
                if (!entryPrefix.StartsWith("worlds/", StringComparison.OrdinalIgnoreCase) ||
                    !entryPrefix.EndsWith('/'))
                    throw new InvalidDataException("BedrockBackupMetadataInvalid");

                var rootIndex = (int?)node["rootIndex"] ?? -1;
                var storedRoot = node["root"]?.ToString();
                var root = !string.IsNullOrWhiteSpace(storedRoot)
                    ? ResolveStoredRoot(storedRoot, roots)
                    : rootIndex >= 0 && rootIndex < roots.Count ? roots[rootIndex] : GetPreferredWorldsRoot();
                onProgress?.Invoke(folderName);
                var destination = BedrockFileSystem.GetChildPath(root, folderName);
                RestoreEntries(archive, entryPrefix, destination);
                restored++;
            }

            return restored;
        }

        // 兼容没有元数据的旧备份。
        var prefixes = archive.Entries
            .Where(entry => entry.FullName.StartsWith("worlds/", StringComparison.OrdinalIgnoreCase))
            .Select(entry => string.Join('/', entry.FullName.Split('/').Take(3)) + "/")
            .Where(prefix => prefix.Count(character => character == '/') == 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var prefix in prefixes)
        {
            var folderName = prefix.TrimEnd('/').Split('/')[^1];
            onProgress?.Invoke(folderName);
            var destination = BedrockFileSystem.GetChildPath(GetPreferredWorldsRoot(), folderName);
            RestoreEntries(archive, prefix, destination);
            restored++;
        }

        return restored;
    }

    private static void RestoreEntries(ZipArchive archive, string prefix, string destination)
    {
        var temporary = Path.Combine(Path.GetTempPath(), "PCL-Bedrock-Restore", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporary);
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var relative = entry.FullName[prefix.Length..];
                if (relative.Length == 0) continue;

                var target = Path.GetFullPath(Path.Combine(temporary,
                    relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(Path.GetFullPath(temporary) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    throw new IOException("BedrockBackupEntryOutsideArchive");

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }

            if (!File.Exists(Path.Combine(temporary, "level.dat")))
                throw new InvalidDataException("BedrockBackupWorldInvalid");
            BedrockFileSystem.ReplaceDirectory(temporary, destination);
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        }
    }

    private static string ResolveStoredRoot(string storedRoot, IReadOnlyList<string> roots)
    {
        try
        {
            var full = Path.GetFullPath(storedRoot);
            var matched = roots.FirstOrDefault(root =>
                string.Equals(Path.GetFullPath(root), full, StringComparison.OrdinalIgnoreCase));
            return matched ?? GetPreferredWorldsRoot();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return GetPreferredWorldsRoot();
        }
    }

    private static string[] SafeDirectories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch
        {
            return [];
        }
    }

    private static string[] SafeFiles(string path, string pattern, SearchOption option)
    {
        try
        {
            if (!Directory.Exists(path)) return [];
            return Directory.GetFiles(path, pattern, new EnumerationOptions
            {
                RecurseSubdirectories = option == SearchOption.AllDirectories,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            });
        }
        catch
        {
            return [];
        }
    }
}
