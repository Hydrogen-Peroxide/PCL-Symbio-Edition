using System.IO;
using System.Text.Json.Nodes;

namespace PCL;

public enum BedrockManagedModKind
{
    PluginDirectory,
    DllFile
}

public sealed record BedrockManagedMod(
    string Name,
    string Path,
    string RootName,
    BedrockManagedModKind Kind,
    string? PackageId,
    string? Version,
    long Size,
    bool IsEnabled,
    bool IsRequired,
    DateTime LastWriteTime);

/// <summary>
///     管理基岩版 DLL 插件。停用时移出加载器扫描目录，避免依赖某个加载器恰好认识 .disabled 后缀。
/// </summary>
public static class ModBedrockManagedMods
{
    private static readonly string[] RootNames = ["mods", "plugins", "preload"];
    private const string DisabledRootSuffix = ".disabled";

    public static IReadOnlyList<BedrockManagedMod> Scan(string? gameDirectory)
    {
        var result = new List<BedrockManagedMod>();
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory)) return result;

        foreach (var rootName in RootNames)
        {
            var activeRoot = Path.Combine(gameDirectory, rootName);
            var disabledRoot = activeRoot + DisabledRootSuffix;
            AddEntries(result, gameDirectory, rootName, activeRoot, true);
            AddEntries(result, gameDirectory, rootName, disabledRoot, false);
        }

        return result
            .OrderByDescending(mod => mod.IsEnabled)
            .ThenBy(mod => mod.RootName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static void SetEnabled(BedrockManagedMod mod, bool enabled)
    {
        if (mod.IsEnabled == enabled) return;
        if (mod.IsRequired && !enabled)
            throw new InvalidOperationException("BedrockModRequired");
        if (ModBedrockIsolation.IsAnyGameRunning())
            throw new InvalidOperationException("BedrockGameRunning");

        var sourceRoot = GetRoot(mod, mod.IsEnabled);
        var targetRoot = GetRoot(mod, enabled);
        if (!IsDirectChild(sourceRoot, mod.Path))
            throw new IOException(mod.Path);
        if (!BedrockFileSystem.Exists(mod.Path) || BedrockFileSystem.IsReparsePoint(mod.Path))
            throw new IOException(mod.Path);

        Directory.CreateDirectory(targetRoot);
        var target = Path.Combine(targetRoot, Path.GetFileName(mod.Path));
        if (BedrockFileSystem.Exists(target))
            throw new IOException(target);

        Directory.Move(mod.Path, target);
        ModBase.Log(
            $"[Bedrock] 已{(enabled ? "启用" : "停用")}插件：{target}",
            ModBase.LogLevel.Normal);
    }

    public static void DisablePath(string gameDirectory, string path)
    {
        var mod = Scan(gameDirectory).FirstOrDefault(item =>
            string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        if (mod is null) return;
        if (mod.IsRequired) return;
        SetEnabled(mod, false);
    }

    public static IReadOnlyList<BedrockManagedMod> GetSuspiciousMods(string? gameDirectory, int count = 3)
    {
        return Scan(gameDirectory)
            .Where(mod => mod.IsEnabled && !mod.IsRequired)
            .OrderByDescending(mod => mod.LastWriteTime)
            .Take(count)
            .ToList();
    }

    private static void AddEntries(List<BedrockManagedMod> result, string gameDirectory, string rootName,
        string root, bool enabled)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var directory in Directory.GetDirectories(root))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                var (name, packageId, version) = ReadManifest(directory);
                var directoryName = Path.GetFileName(directory);
                result.Add(new(
                    string.IsNullOrWhiteSpace(name) ? directoryName : name!,
                    directory,
                    rootName,
                    BedrockManagedModKind.PluginDirectory,
                    packageId,
                    version,
                    DirectorySize(directory),
                    enabled,
                    IsRequired(rootName, directoryName),
                    Directory.GetLastWriteTime(directory)));
            }

            foreach (var file in Directory.GetFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                if (!string.Equals(Path.GetExtension(file), ".dll", StringComparison.OrdinalIgnoreCase)) continue;
                var fileName = Path.GetFileName(file);
                result.Add(new(
                    Path.GetFileNameWithoutExtension(file),
                    file,
                    rootName,
                    BedrockManagedModKind.DllFile,
                    null,
                    null,
                    new FileInfo(file).Length,
                    enabled,
                    IsRequired(rootName, fileName),
                    File.GetLastWriteTime(file)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ModBase.Log($"[Bedrock] 读取插件目录失败（{root}）：{ex.Message}", ModBase.LogLevel.Debug);
        }
    }

    private static string GetRoot(BedrockManagedMod mod, bool enabled)
    {
        var rootName = enabled ? mod.RootName : mod.RootName + DisabledRootSuffix;
        return Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(mod.Path))!, rootName);
    }

    private static bool IsDirectChild(string root, string path)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        return string.Equals(Path.GetFullPath(root), parent, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRequired(string rootName, string name)
    {
        return rootName == ModBedrockMods.ModsFolderName &&
               string.Equals(name, "LeviLamina", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Name, string? PackageId, string? Version) ReadManifest(string directory)
    {
        try
        {
            var path = Path.Combine(directory, "manifest.json");
            if (!File.Exists(path)) return (null, null, null);
            var node = JsonNode.Parse(File.ReadAllText(path).TrimStart('\uFEFF'));
            var name = node?["name"]?.ToString()?.Trim();
            var packageId = node?["tooth"]?.ToString()?.Trim();
            var version = node?["version"]?.ToString()?.Trim();
            return (string.IsNullOrWhiteSpace(name) ? null : name,
                string.IsNullOrWhiteSpace(packageId) ? null : packageId,
                string.IsNullOrWhiteSpace(version) ? null : version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                       InvalidOperationException)
        {
            return (null, null, null);
        }
    }

    private static long DirectorySize(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Sum(file => file.Length);
        }
        catch
        {
            return 0;
        }
    }
}
