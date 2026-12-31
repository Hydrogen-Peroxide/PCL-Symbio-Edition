using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;
using PCL.Core.App;

namespace PCL;

public enum BedrockAddonKind
{
    Resource,
    Behavior
}

public sealed record BedrockAddonEntry(
    BedrockAddonKind Kind,
    string Name,
    string Description,
    string Directory,
    string ParentDirectory,
    string Uuid,
    string Version,
    string? IconPath,
    long Size,
    bool IsEnabled,
    bool IsDevelopment,
    IReadOnlyList<BedrockAddonDependency> Dependencies);

public sealed record BedrockAddonDependency(string Uuid, string Version, string? Name, string RequiredBy);

public sealed record BedrockAddonImportResult(
    int Imported,
    int Unsupported,
    int Failed,
    IReadOnlyList<BedrockAddonDependency> MissingDependencies);

/// <summary>
///     定位基岩版实际使用的 com.mojang 目录，并管理资源包与行为包。
///     禁用的包移动到同级 *.disabled 目录，保证游戏不再扫描，同时保留原包内容以便恢复。
/// </summary>
public static class ModBedrockAddons
{
    private const string DisabledSuffix = ".disabled";
    private const string ImportTempDirectory = ".pcl-import";
    private static readonly string[] PackageFamilies =
    [
        "Microsoft.MinecraftUWP_8wekyb3d8bbwe",
        "Microsoft.Minecraft_8wekyb3d8bbwe",
        "Microsoft.MinecraftWindowsBeta_8wekyb3d8bbwe",
        "Microsoft.MinecraftPreview_8wekyb3d8bbwe",
        "Microsoft.MinecraftBeta_8wekyb3d8bbwe"
    ];

    /// <summary>返回当前实例实际读取游戏数据的 com.mojang 目录。</summary>
    public static string DataDirectory
        => GetDataDirectory(SelectedDataVersion());

    internal static string WorldDataDirectory
        => GetDataDirectory(SelectedDataVersion(), forWorlds: true);

    internal static IEnumerable<string> FindWorldFolders()
    {
        var versionId = SelectedDataVersion();
        var preferred = GetDataDirectory(versionId, forWorlds: true);
        IEnumerable<string> roots = [preferred];
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            var instance = ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory, versionId);
            if (ModBedrockGdk.IsGdkBuild(instance))
            {
                var profileRoot = Config.Launch.BedrockVersionIsolation
                    ? ModBedrockIsolation.GetIsolationRoot(versionId)
                    : ModBedrockIsolation.GetSharedRoot(instance);
                roots = roots.Concat(UserProfileCandidates(profileRoot));
            }
        }
        else
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            roots = roots.Concat(UserProfileCandidates(Path.Combine(roaming, "Minecraft Bedrock")));
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(root => WorldSaveFolders.Scan(Path.Combine(root, "minecraftWorlds")));
    }

    private static string? SelectedDataVersion()
    {
        var versionId = Config.Launch.BedrockSelectedVersion;
        return string.IsNullOrWhiteSpace(versionId) ? ModBedrockInstance.SelectedVersionId : versionId;
    }

    internal static string GetDataDirectory(string? versionId, bool forWorlds = false)
    {
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            var instanceDirectory = ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory,
                versionId);
            if (Directory.Exists(instanceDirectory))
            {
                string[] localCandidates = [
                    Path.Combine(instanceDirectory, "games", "com.mojang"),
                    Path.Combine(instanceDirectory, "data", "games", "com.mojang"),
                    Path.Combine(instanceDirectory, "data", "com.mojang"),
                    Path.Combine(instanceDirectory, "com.mojang"),
                    instanceDirectory
                ];
                var local = forWorlds ? FindWorldRoot(localCandidates.Append(Path.Combine(instanceDirectory, "data"))) :
                    FindBestMojangRoot(localCandidates);
                if (local is not null) return local;

                if (ModBedrockGdk.IsGdkBuild(instanceDirectory))
                {
                    if (Config.Launch.BedrockVersionIsolation)
                    {
                        var isolated = ModBedrockIsolation.GetIsolationRoot(versionId);
                        return (forWorlds ? FindWorldRoot(UserProfileCandidates(isolated, ModBedrockAccounts.ActiveXuid)) : null)
                            ?? Path.Combine(isolated, "games", "com.mojang");
                    }

                    var shared = ModBedrockIsolation.GetSharedRoot(instanceDirectory);
                    var sharedMojang = Path.Combine(shared, "games", "com.mojang");
                    var profile = forWorlds ? FindWorldRoot(UserProfileCandidates(shared, ModBedrockAccounts.ActiveXuid)) :
                        FindBestMojangRoot(UserProfileCandidates(shared));
                    return profile ?? sharedMojang;
                }
            }
        }

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string>();
        foreach (var family in PackageFamilies)
        {
            var package = Path.Combine(localAppData, "Packages", family);
            candidates.Add(Path.Combine(package, "LocalState", "games", "com.mojang"));
            candidates.Add(Path.Combine(package, "RoamingState", "games", "com.mojang"));
        }

        foreach (var profile in new[] { "Minecraft Bedrock", "Minecraft Bedrock Preview" })
            candidates.AddRange(UserProfileCandidates(Path.Combine(roaming, profile),
                forWorlds ? ModBedrockAccounts.ActiveXuid : null));

        return (forWorlds ? FindWorldRoot(candidates) : null) ?? FindBestMojangRoot(candidates) ?? candidates[0];
    }

    public static IReadOnlyList<BedrockAddonEntry> Scan() => Scan(DataDirectory);

    internal static IReadOnlyList<BedrockAddonEntry> Scan(string root)
    {
        var result = new List<BedrockAddonEntry>();
        foreach (var kind in Enum.GetValues<BedrockAddonKind>())
        foreach (var location in GetLocations(root, kind))
        {
            if (!Directory.Exists(location.Directory)) continue;
            try
            {
                foreach (var directory in Directory.GetDirectories(location.Directory))
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                    var manifest = Path.Combine(directory, "manifest.json");
                    if (!File.Exists(manifest)) continue;
                    try
                    {
                        result.Add(ReadEntry(directory, location, kind));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                                   FormatException or InvalidDataException or NotSupportedException)
                    {
                        ModBase.Log($"[Bedrock] 跳过无效附加包（{directory}）：{ex.Message}",
                            ModBase.LogLevel.Debug);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ModBase.Log($"[Bedrock] 读取附加包目录失败（{location.Directory}）：{ex.Message}",
                    ModBase.LogLevel.Debug);
            }
        }

        return result
            .OrderByDescending(entry => entry.IsEnabled)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static BedrockAddonImportResult Import(IEnumerable<string> files)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
            throw new InvalidOperationException("BedrockGameRunning");

        var imported = 0;
        var unsupported = 0;
        var failed = 0;
        var root = DataDirectory;
        var tempRoot = Path.Combine(root, ImportTempDirectory);
        Directory.CreateDirectory(tempRoot);

        foreach (var file in files.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var temp = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                ZipFile.ExtractToDirectory(file, temp);
                var count = ImportExtracted(root, temp, Path.GetFileNameWithoutExtension(file));
                imported += count;
                if (count == 0) unsupported++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                           JsonException or FormatException or NotSupportedException)
            {
                failed++;
                ModBase.Log($"[Bedrock] 导入附加包失败（{file}）：{ex.Message}", ModBase.LogLevel.Hint);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                }
                catch (Exception ex)
                {
                    ModBase.Log($"[Bedrock] 清理附加包临时目录失败（{temp}）：{ex.Message}",
                        ModBase.LogLevel.Debug);
                }
            }
        }

        try
        {
            if (Directory.Exists(tempRoot) && !Directory.EnumerateFileSystemEntries(tempRoot).Any())
                Directory.Delete(tempRoot);
        }
        catch
        {
            // 临时目录清理失败不影响已经导入的附加包
        }

        return new(imported, unsupported, failed, GetMissingDependencies());
    }

    /// <summary>
    ///     判断文件是否应交给基岩版附加包导入。
    ///     .mcpack / .mcaddon 是专用扩展名；.zip 需要读取清单，避免误抢 Java 整合包或存档。
    /// </summary>
    public static bool IsAddonFile(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".mcpack" or ".mcaddon") return true;
        if (extension != ".zip") return false;

        try
        {
            using var archive = ZipFile.OpenRead(path);
            if (archive.Entries.Any(IsAddonManifestEntry)) return true;
            // .mcaddon 内部常直接放 .mcpack；普通 zip 若包含这些专用包，也按基岩版附加包处理。
            return archive.Entries.Any(entry => Path.GetExtension(entry.FullName).ToLowerInvariant()
                is ".mcpack" or ".mcaddon");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                       JsonException or FormatException or NotSupportedException)
        {
            ModBase.Log($"[Bedrock] 识别附加包压缩包失败（{path}）：{ex.Message}", ModBase.LogLevel.Debug);
            return false;
        }
    }

    /// <summary>列出清单声明但当前数据目录里没有的附加包依赖。</summary>
    public static IReadOnlyList<BedrockAddonDependency> GetMissingDependencies()
    {
        var entries = Scan();
        var provided = entries
            .Select(entry => entry.Uuid)
            .Where(uuid => uuid.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return entries
            .Where(entry => entry.IsEnabled)
            .SelectMany(entry => entry.Dependencies.Select(dependency => (entry, dependency)))
            .Where(item => !provided.Contains(item.dependency.Uuid))
            .Select(item => item.dependency)
            .GroupBy(dependency => dependency.Uuid, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    /// <summary>停用或重新启用包。移动前后都保证包目录仍是数据目录内的直接子目录。</summary>
    public static void SetEnabled(BedrockAddonEntry entry, bool enabled)
    {
        if (entry.IsEnabled == enabled) return;
        if (ModBedrockIsolation.IsAnyGameRunning())
            throw new InvalidOperationException("BedrockGameRunning");
        if (!Directory.Exists(entry.Directory) ||
            (File.GetAttributes(entry.Directory) & FileAttributes.ReparsePoint) != 0)
            throw new DirectoryNotFoundException(entry.Directory);

        var sourceRoot = entry.ParentDirectory;
        var activeRoot = sourceRoot.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase)
            ? sourceRoot[..^DisabledSuffix.Length]
            : sourceRoot;
        var targetRoot = enabled ? activeRoot : activeRoot + DisabledSuffix;
        if (!IsManagedPackPath(sourceRoot, entry.Directory))
            throw new IOException(entry.Directory);

        Directory.CreateDirectory(targetRoot);
        var target = Path.Combine(targetRoot, Path.GetFileName(entry.Directory));
        if (BedrockFileSystem.Exists(target))
            throw new IOException(target);

        Directory.Move(entry.Directory, target);
        ModBase.Log($"[Bedrock] 已{(enabled ? "启用" : "停用")}附加包：{target}", ModBase.LogLevel.Normal);
    }

    public static void Delete(BedrockAddonEntry entry)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
            throw new InvalidOperationException("BedrockGameRunning");
        if (!IsManagedPackPath(entry.ParentDirectory, entry.Directory) || !Directory.Exists(entry.Directory))
            throw new DirectoryNotFoundException(entry.Directory);
        if ((File.GetAttributes(entry.Directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(entry.Directory);

        Directory.Delete(entry.Directory, true);
        ModBase.Log($"[Bedrock] 已删除附加包：{entry.Directory}", ModBase.LogLevel.Normal);
    }

    private static int ImportExtracted(string dataRoot, string extractedRoot, string fallbackName)
    {
        var imported = 0;
        var manifests = FindPackManifests(extractedRoot).ToList();
        foreach (var manifest in manifests)
            imported += ImportPack(dataRoot, Path.GetDirectoryName(manifest)!, fallbackName);

        foreach (var archive in Directory.EnumerateFiles(extractedRoot, "*", SearchOption.AllDirectories)
                     .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".mcpack" or ".mcaddon" or ".zip")
                     .ToList())
        {
            var nestedRoot = archive + ".pcl-extracted";
            try
            {
                Directory.CreateDirectory(nestedRoot);
                ZipFile.ExtractToDirectory(archive, nestedRoot);
                imported += ImportExtracted(dataRoot, nestedRoot,
                    Path.GetFileNameWithoutExtension(archive));
            }
            finally
            {
                if (Directory.Exists(nestedRoot)) Directory.Delete(nestedRoot, true);
            }
        }

        return imported;
    }

    private static int ImportPack(string dataRoot, string packDirectory, string fallbackName)
    {
        var manifestPath = Path.Combine(packDirectory, "manifest.json");
        if (!File.Exists(manifestPath)) return 0;
        var manifest = ParseManifest(manifestPath);
        var kinds = DetectKinds(manifest);
        if (kinds.Count == 0) return 0;

        var header = manifest["header"];
        var name = (string?)header?["name"];
        name = string.IsNullOrWhiteSpace(name) ? fallbackName : name.Trim();
        var uuid = (string?)header?["uuid"] ?? "";
        var safeName = SafeDirectoryName(name, "Pack");
        var suffix = uuid.Length >= 8 ? "-" + uuid[..8] : "";
        var imported = 0;

        foreach (var kind in kinds)
        {
            var destinationRoot = ActiveDirectory(dataRoot, kind);
            Directory.CreateDirectory(destinationRoot);
            var destination = UniquePath(destinationRoot, safeName + suffix);
            CopyDirectory(packDirectory, destination);
            imported++;
            ModBase.Log($"[Bedrock] 已导入{KindName(kind)}：{destination}", ModBase.LogLevel.Normal);
        }

        return imported;
    }

    private static IEnumerable<string> FindPackManifests(string root)
    {
        foreach (var manifest in Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories)
                     .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar,
                         Path.AltDirectorySeparatorChar).Any(part => part.EndsWith(".pcl-extracted",
                         StringComparison.OrdinalIgnoreCase))))
        {
            var relative = Path.GetRelativePath(root, manifest);
            if (relative.Count(character => character is '\\' or '/') > 3) continue;
            var valid = false;
            try
            {
                valid = DetectKinds(ParseManifest(manifest)).Count > 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                           FormatException)
            {
                ModBase.Log($"[Bedrock] 跳过无效附加包清单 {manifest}：{ex.Message}", ModBase.LogLevel.Debug);
            }
            if (valid) yield return manifest;
        }
    }

    private static BedrockAddonEntry ReadEntry(string directory, PackLocation location, BedrockAddonKind fallbackKind)
    {
        var manifest = ParseManifest(Path.Combine(directory, "manifest.json"));
        var header = manifest["header"];
        var name = (string?)header?["name"];
        var description = (string?)header?["description"] ?? "";
        var iconPath = Path.Combine(directory, "pack_icon.png");
        return new(fallbackKind,
            string.IsNullOrWhiteSpace(name) ? Path.GetFileName(directory) : name.Trim(),
            description.Trim(),
            directory,
            location.Directory,
            (string?)header?["uuid"] ?? "",
            FormatVersion(header?["version"]),
            File.Exists(iconPath) ? iconPath : null,
            DirectorySize(directory),
            location.Enabled,
            location.Development,
            ReadDependencies(manifest, string.IsNullOrWhiteSpace(name) ? Path.GetFileName(directory) : name.Trim()));
    }

    private static JsonObject ParseManifest(string path)
    {
        var json = File.ReadAllText(path).TrimStart('\uFEFF');
        return JsonNode.Parse(json) as JsonObject ?? throw new FormatException(path);
    }

    private static IReadOnlyList<BedrockAddonDependency> ReadDependencies(JsonObject manifest, string requiredBy)
    {
        if (manifest["dependencies"] is not JsonArray dependencies) return [];
        var result = new List<BedrockAddonDependency>();
        foreach (var dependency in dependencies.OfType<JsonObject>())
        {
            var uuid = (string?)dependency["uuid"];
            if (string.IsNullOrWhiteSpace(uuid)) continue;
            var name = ((string?)dependency["name"] ?? (string?)dependency["packName"])?.Trim();
            result.Add(new(uuid.Trim(), FormatVersion(dependency["version"]),
                string.IsNullOrWhiteSpace(name) ? null : name, requiredBy));
        }

        return result;
    }

    private static bool IsAddonManifestEntry(ZipArchiveEntry entry)
    {
        if (!entry.FullName.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var reader = new StreamReader(entry.Open());
            var manifest = JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
            return manifest is not null && DetectKinds(manifest).Count > 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or FormatException)
        {
            return false;
        }
    }

    private static List<BedrockAddonKind> DetectKinds(JsonObject manifest)
    {
        var result = new List<BedrockAddonKind>();
        if (manifest["modules"] is not JsonArray modules) return result;
        foreach (var module in modules.OfType<JsonObject>())
        {
            var type = ((string?)module["type"])?.Trim().ToLowerInvariant();
            switch (type)
            {
                case "resources":
                case "resource":
                    if (!result.Contains(BedrockAddonKind.Resource)) result.Add(BedrockAddonKind.Resource);
                    break;
                case "data":
                case "script":
                case "javascript":
                case "server":
                    if (!result.Contains(BedrockAddonKind.Behavior)) result.Add(BedrockAddonKind.Behavior);
                    break;
            }
        }

        return result;
    }

    internal static IEnumerable<string> UserProfileCandidates(string root, string? preferredXuid = null)
    {
        if (ulong.TryParse(preferredXuid, out var xuid))
            yield return Path.Combine(root, "Users", xuid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "games", "com.mojang");
        yield return Path.Combine(root, "games", "com.mojang");
        yield return Path.Combine(root, "Users", "Shared", "games", "com.mojang");

        var users = Path.Combine(root, "Users");
        if (!Directory.Exists(users)) yield break;

        string[] userDirectories;
        try
        {
            userDirectories = Directory.GetDirectories(users);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ModBase.Log($"[Bedrock] 读取用户数据目录失败：{ex.Message}", ModBase.LogLevel.Debug);
            yield break;
        }

        foreach (var user in userDirectories)
            yield return Path.Combine(user, "games", "com.mojang");
    }

    // 判断实际世界文件，避免空存档目录和只有资源包的 Shared 目录截断查找。
    internal static string? FindWorldRoot(IEnumerable<string> candidates) =>
        candidates.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(candidate =>
            WorldSaveFolders.Scan(Path.Combine(candidate, "minecraftWorlds")).Count > 0);

    private static string? FindBestMojangRoot(IEnumerable<string> candidates)
    {
        string? best = null;
        var bestScore = int.MinValue;
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(candidate)) continue;
            var score = 10;
            if (Directory.Exists(Path.Combine(candidate, "resource_packs")) ||
                Directory.Exists(Path.Combine(candidate, "development_resource_packs"))) score += 20;
            if (Directory.Exists(Path.Combine(candidate, "behavior_packs")) ||
                Directory.Exists(Path.Combine(candidate, "development_behavior_packs"))) score += 20;
            if (Directory.Exists(Path.Combine(candidate, "minecraftWorlds"))) score += 10;
            if (score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best;
    }

    private static IEnumerable<PackLocation> GetLocations(string root, BedrockAddonKind kind)
    {
        var activeName = kind == BedrockAddonKind.Resource ? "resource_packs" : "behavior_packs";
        var developmentName = "development_" + activeName;
        yield return new(Path.Combine(root, activeName), true, false);
        yield return new(Path.Combine(root, activeName + DisabledSuffix), false, false);
        yield return new(Path.Combine(root, developmentName), true, true);
        yield return new(Path.Combine(root, developmentName + DisabledSuffix), false, true);
    }

    private static string ActiveDirectory(string root, BedrockAddonKind kind) => Path.Combine(root,
        kind == BedrockAddonKind.Resource ? "resource_packs" : "behavior_packs");

    private static string KindName(BedrockAddonKind kind) =>
        kind == BedrockAddonKind.Resource ? "资源包" : "行为包";

    private static string FormatVersion(JsonNode? node) => node is JsonArray array
        ? string.Join('.', array.Select(item => item?.ToString() ?? "0"))
        : node?.ToString() ?? "";

    private static string SafeDirectoryName(string name, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sanitized = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim()
            .TrimEnd('.');
        if (string.IsNullOrWhiteSpace(sanitized)) sanitized = fallback;
        return sanitized.Length <= 64 ? sanitized : sanitized[..64];
    }

    private static string UniquePath(string parent, string name)
    {
        var candidate = Path.Combine(parent, name);
        var index = 2;
        while (BedrockFileSystem.Exists(candidate))
            candidate = Path.Combine(parent, $"{name} ({index++})");
        return candidate;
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

    private static bool IsManagedPackPath(string parent, string packDirectory)
    {
        if (!Directory.Exists(parent) || !Directory.Exists(packDirectory)) return false;
        var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var fullPack = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packDirectory));
        if (!string.Equals(Path.GetDirectoryName(fullPack), fullParent, StringComparison.OrdinalIgnoreCase))
            return false;

        var dataRoot = Path.GetDirectoryName(fullParent);
        if (dataRoot is null) return false;
        return GetLocations(dataRoot, BedrockAddonKind.Resource).Concat(
                GetLocations(dataRoot, BedrockAddonKind.Behavior))
            .Any(location => string.Equals(Path.TrimEndingDirectorySeparator(location.Directory), fullParent,
                StringComparison.OrdinalIgnoreCase));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (var directory in Directory.GetDirectories(source))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private readonly record struct PackLocation(string Directory, bool Enabled, bool Development);
}
