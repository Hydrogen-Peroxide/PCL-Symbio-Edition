using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace PCL;

public sealed record BedrockWorldSnapshot(string Name, string ArchivePath, DateTime CreatedAt, long Size,
    string WorldRoot);

public static class ModBedrockWorldSnapshots
{
    private const string SnapshotFolderName = ".pcl-backups";

    public static string GetSnapshotDirectory(string gameDirectory) => Path.Combine(gameDirectory, SnapshotFolderName);

    public static IReadOnlyList<BedrockWorldSnapshot> List(string gameDirectory)
    {
        var directory = GetSnapshotDirectory(gameDirectory);
        if (!Directory.Exists(directory)) return [];
        var result = new List<BedrockWorldSnapshot>();
        foreach (var file in Directory.GetFiles(directory, "*.zip"))
        {
            try
            {
                using var archive = ZipFile.OpenRead(file);
                var metadata = archive.GetEntry("snapshot.json") ??
                               throw new InvalidDataException("snapshot.json");
                using var stream = metadata.Open();
                using var reader = new StreamReader(stream);
                var json = JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
                var name = (string?)json?["name"] ?? Path.GetFileNameWithoutExtension(file);
                var createdAt = DateTime.TryParse((string?)json?["createdAt"], out var parsed)
                    ? parsed
                    : File.GetLastWriteTime(file);
                result.Add(new(name, file, createdAt, new FileInfo(file).Length,
                    (string?)json?["worldRoot"] ?? ""));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                           JsonException)
            {
                ModBase.Log($"[Bedrock] 跳过无效世界备份 {file}：{ex.Message}", ModBase.LogLevel.Debug);
            }
        }
        return result.OrderByDescending(item => item.CreatedAt).ToList();
    }

    public static BedrockWorldSnapshot Backup(string worldDirectory, string gameDirectory, string? displayName = null)
    {
        if (!Directory.Exists(worldDirectory)) throw new DirectoryNotFoundException(worldDirectory);
        var name = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(worldDirectory) : displayName.Trim();
        var directory = GetSnapshotDirectory(gameDirectory);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"{Sanitize(name)}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip");
        var metadata = new JsonObject
        {
            ["format"] = 1,
            ["name"] = name,
            ["worldRoot"] = worldDirectory,
            ["createdAt"] = DateTime.Now.ToString("O")
        };
        using var archive = ZipFile.Open(file, ZipArchiveMode.Create);
        var metadataEntry = archive.CreateEntry("snapshot.json", CompressionLevel.NoCompression);
        using (var stream = metadataEntry.Open())
        using (var writer = new StreamWriter(stream))
            writer.Write(metadata.ToJsonString());
        foreach (var source in Directory.EnumerateFiles(worldDirectory, "*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     IgnoreInaccessible = false,
                     AttributesToSkip = FileAttributes.ReparsePoint
                 }))
        {
            var relative = Path.GetRelativePath(worldDirectory, source).Replace('\\', '/');
            archive.CreateEntryFromFile(source, "world/" + relative, CompressionLevel.Optimal);
        }
        ModBase.Log($"[Bedrock] 已快速备份世界：{name} -> {file}", ModBase.LogLevel.Normal);
        return new(name, file, DateTime.Now, new FileInfo(file).Length, worldDirectory);
    }

    public static void Restore(BedrockWorldSnapshot snapshot, string worldsDirectory, string? gameDirectory = null)
    {
        if (!File.Exists(snapshot.ArchivePath)) throw new FileNotFoundException(snapshot.ArchivePath);
        if (ModBedrockIsolation.IsAnyGameRunning()) throw new InvalidOperationException("BedrockGameRunning");
        Directory.CreateDirectory(worldsDirectory);
        var name = string.IsNullOrWhiteSpace(snapshot.Name) ? Path.GetFileNameWithoutExtension(snapshot.ArchivePath)
            : snapshot.Name;
        // 优先回到备份时的原始世界文件夹名；显示名只在没有记录原始目录时使用，
        // 否则恢复后会出现一个同名新世界，旧存档仍然留在原文件夹里。
        var originalFolder = string.IsNullOrWhiteSpace(snapshot.WorldRoot)
            ? ""
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.WorldRoot)));
        var target = BedrockFileSystem.GetChildPath(worldsDirectory,
            Sanitize(string.IsNullOrWhiteSpace(originalFolder) ? name : originalFolder));
        if (BedrockFileSystem.IsReparsePoint(target))
            throw new IOException("目标存档目录不能是目录联接或符号链接。");
        var backupRoot = gameDirectory;
        if (string.IsNullOrWhiteSpace(backupRoot))
            backupRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(worldsDirectory)));
        if (!string.IsNullOrWhiteSpace(backupRoot) && Directory.Exists(target) &&
            File.Exists(Path.Combine(target, "level.dat")))
            Backup(target, backupRoot, "恢复前-" + name);

        var staging = target + ".pcl-restore-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            using (var archive = ZipFile.OpenRead(snapshot.ArchivePath))
            {
                foreach (var entry in archive.Entries)
                {
                    if (!entry.FullName.StartsWith("world/", StringComparison.OrdinalIgnoreCase) ||
                        entry.FullName.EndsWith('/')) continue;
                    var relative = entry.FullName["world/".Length..];
                    var destination = BedrockFileSystem.GetChildPath(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, true);
                }
            }
            if (!File.Exists(Path.Combine(staging, "level.dat")))
                throw new InvalidDataException("level.dat");
            BedrockFileSystem.ReplaceDirectory(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var result = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(result) ? "world" : result;
    }
}
