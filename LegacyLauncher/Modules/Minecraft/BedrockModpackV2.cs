using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.Logging;

namespace PCL;

/// <summary>
///     解析 Round Studio 基岩版整合包规范 v2（pack.json + mods/packs/worlds）。
///     规范本身不含游戏本体：导入时读取版本要求，由启动器下载对应基岩版，
///     再把 mods / packs / worlds 铺进版本目录与隔离数据目录。
/// </summary>
internal static class BedrockModpackV2
{
    internal sealed record AuthorInfo(string Name, IReadOnlyList<string> Links);

    internal sealed record PackInfo(
        string Name, string Description, string Version, bool AskLicence,
        IReadOnlyList<AuthorInfo> Authors, string BuildType, string VersionStr);

    /// <summary>读取 zip 里的 pack.json；缺失或不是 v2 规范时返回 null 并写出原因。</summary>
    internal static PackInfo? ReadPackJson(string zipPath, out string? error)
    {
        error = null;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry("pack.json");
            if (entry is null)
            {
                error = "缺少 pack.json（不是基岩版整合包规范 v2）";
                return null;
            }

            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("packVersion", out var versionNode) &&
                versionNode.ValueKind == JsonValueKind.Number && versionNode.GetInt32() != 2)
            {
                error = "pack.json 不是 v2 规范";
                return null;
            }

            var authors = new List<AuthorInfo>();
            if (root.TryGetProperty("author", out var authorNode) && authorNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var author in authorNode.EnumerateArray())
                {
                    if (author.ValueKind != JsonValueKind.Object) continue;
                    var links = new List<string>();
                    if (author.TryGetProperty("links", out var linkNode) && linkNode.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var link in linkNode.EnumerateArray())
                        {
                            if (link.ValueKind == JsonValueKind.String) links.Add(link.GetString() ?? "");
                        }
                    }

                    authors.Add(new AuthorInfo(author.TryGetProperty("name", out var nameNode)
                        ? nameNode.GetString() ?? "" : "", links));
                }
            }

            string buildType = "UWP";
            var versionStr = "";
            if (root.TryGetProperty("versionInfo", out var infoNode) && infoNode.ValueKind == JsonValueKind.Object)
            {
                buildType = infoNode.TryGetProperty("buildType", out var typeNode) &&
                            typeNode.ValueKind == JsonValueKind.String
                    ? typeNode.GetString() ?? "UWP" : "UWP";
                versionStr = infoNode.TryGetProperty("versionStr", out var strNode)
                    ? strNode.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(versionStr) &&
                    infoNode.TryGetProperty("version", out var versionArray) &&
                    versionArray.ValueKind == JsonValueKind.Array)
                {
                    var segments = versionArray.EnumerateArray()
                        .Where(node => node.ValueKind == JsonValueKind.Number)
                        .Select(node => node.TryGetInt32(out var value) ? value : 0)
                        .ToList();
                    // 「1.26.60.02」这类四段版本的第二段之后才带补丁，规范允许前导零
                    versionStr = segments.Count > 0 ? string.Join('.', segments) : "";
                }
            }

            return new PackInfo(
                root.TryGetProperty("name", out var packName) && packName.ValueKind == JsonValueKind.String
                    ? packName.GetString() ?? "" : "",
                root.TryGetProperty("description", out var packDescription) &&
                packDescription.ValueKind == JsonValueKind.String ? packDescription.GetString() ?? "" : "",
                root.TryGetProperty("version", out var packVersion) && packVersion.ValueKind == JsonValueKind.Array
                    ? string.Join('.', packVersion.EnumerateArray()
                        .Select(node => node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var v) ? v : 0))
                    : "",
                root.TryGetProperty("mostAllowLicence", out var licenceNode) &&
                licenceNode.ValueKind == JsonValueKind.True,
                authors, buildType, versionStr);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or
                                   UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    ///     把整合包里的内容释放到对应位置。目标目录已存在时跳过同名文件，避免覆盖用户数据。
    ///     返回各类别导入数量。
    /// </summary>
    internal static (int Mods, int Packs, int Worlds) ExtractContents(string zipPath, string versionDirectory,
        string worldsDirectory, Action<double>? reportProgress, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name) && !entry.FullName.EndsWith("/"))
            .Where(entry => entry.FullName.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) ||
                            entry.FullName.StartsWith("packs/", StringComparison.OrdinalIgnoreCase) ||
                            entry.FullName.StartsWith("worlds/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var done = 0;
        var mods = 0;
        var packs = 0;
        var worlds = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var firstSegment = relative.Split(Path.DirectorySeparatorChar)[0].ToLowerInvariant();
            var secondSegment = relative.Split(Path.DirectorySeparatorChar) is { Length: > 1 } s ? s[1] : "";
            // Path.GetRelativePath 会把 ".." 归一化吞掉，越界检测必须在原始条目名上做
            if (relative.Split(Path.DirectorySeparatorChar)
                    .Any(segment => segment is ".." or "."))
                throw new InvalidDataException("整合包包含越界路径：" + entry.FullName);
            string destinationRoot;
            if (firstSegment == "mods")
            {
                // dll.mods 的 hotInject 对应 mods 目录，preload 对应 preload 目录
                destinationRoot = Path.Combine(versionDirectory, "mods");
                mods++;
            }
            else if (firstSegment == "packs")
            {
                // packs/resource_packs/... → 数据目录的 resource_packs；保持第二级目录名
                var segments = relative.Split(Path.DirectorySeparatorChar);
                if (segments.Length < 2) continue;
                destinationRoot = Path.Combine(GetPacksRoot(versionDirectory), segments[1]);
                packs++;
            }
            else
            {
                // worlds/*.mcworld 是打包存档，需要解包成存档文件夹
                destinationRoot = worldsDirectory;
                worlds++;
            }

            var destination = Path.Combine(destinationRoot,
                Path.GetRelativePath(
                    firstSegment == "packs" ? $"{firstSegment}/{secondSegment}" : firstSegment,
                    relative).Replace('/', Path.DirectorySeparatorChar));
            if (!Path.GetFullPath(destination).StartsWith(
                    Path.GetFullPath(destinationRoot) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("整合包包含越界路径：" + entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (firstSegment == "worlds" && entry.Name.EndsWith(".mcworld", StringComparison.OrdinalIgnoreCase))
            {
                // .mcworld 是 zip：解包成独立存档目录
                var worldName = Path.GetFileNameWithoutExtension(entry.Name);
                var worldDir = Path.Combine(destinationRoot, worldName);
                if (!Directory.Exists(worldDir))
                {
                    var tempWorld = Path.Combine(Path.GetTempPath(), "PCL-mcworld-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        ZipFile.ExtractToDirectory(CreateTempCopy(archive, entry), tempWorld, overwriteFiles: true);
                        Directory.Move(tempWorld, worldDir);
                    }
                    finally
                    {
                        try { if (Directory.Exists(tempWorld)) Directory.Delete(tempWorld, true); } catch { }
                    }
                }
            }
            else if (firstSegment == "worlds" && entry.Name.EndsWith(".mctemplate", StringComparison.OrdinalIgnoreCase))
            {
                var target = Path.Combine(destinationRoot, entry.Name);
                if (!File.Exists(target)) entry.ExtractToFile(target, overwrite: false);
            }
            else if (!File.Exists(destination))
            {
                entry.ExtractToFile(destination, overwrite: false);
            }

            done++;
            if (entries.Count > 0) reportProgress?.Invoke((double)done / entries.Count);
        }

        return (mods, packs, worlds);
    }

    private static string GetPacksRoot(string versionDirectory)
    {
        // 包文件要放进游戏的共享数据目录（com.mojang）。版本隔离的 junction 指向版本自己的
        // 隔离数据目录，导入到隔离目录即可同时支持隔离开/关两种场景。
        var isolationRoot = ModBedrockIsolation.GetIsolationRoot(
            Path.GetFileName(versionDirectory.TrimEnd(Path.DirectorySeparatorChar)));
        return Path.Combine(isolationRoot, "com.mojang");
    }

    /// <summary>ZipArchiveEntry 无法独立解压到任意流目标时，复制出临时 zip 再解。</summary>
    private static string CreateTempCopy(ZipArchive archive, ZipArchiveEntry entry)
    {
        var path = Path.Combine(Path.GetTempPath(), "PCL-mcworld-" + Guid.NewGuid().ToString("N") + ".zip");
        using var source = entry.Open();
        using var target = File.Create(path);
        source.CopyTo(target);
        return path;
    }

    /// <summary>按 v2 规范的 versionStr 匹配数据源里的基岩版；匹配不到时给出最近的候选。</summary>
    internal static string? MatchVersionKey(string versionStr, JsonObject? catalog, out string? suggestions)
    {
        suggestions = null;
        if (catalog is null || string.IsNullOrWhiteSpace(versionStr)) return null;

        var normalized = versionStr.Trim();
        string? key = null;
        string? packageVersion = null;

        var segments = normalized.Split('.');
        key = normalized;
        // mcappx 的 packageVersion（ID）形如 1.21.12021：主版本后把 minor*100+patch 拼成一段。
        if (segments.Length == 4 &&
            int.TryParse(segments[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) &&
            int.TryParse(segments[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor) &&
            int.TryParse(segments[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var patch))
            packageVersion = $"1.{major}.{minor * 100 + patch}";

        // 直接按 key 找
        if (key is not null && catalog.ContainsKey(key)) return key;

        // 按 packageVersion（mcappx ID）找
        if (packageVersion is not null)
        {
            foreach (var pair in catalog)
            {
                if (pair.Value is JsonObject data &&
                    string.Equals((string?)data["ID"], packageVersion, StringComparison.OrdinalIgnoreCase))
                    return pair.Key;
            }
        }

        // 前缀匹配（整合包写 "1.26.60" 时可匹配 "26.60.x" 最新版）
        if (key is not null)
        {
            var prefixMatches = catalog.Where(pair => pair.Key.StartsWith(key + ".", StringComparison.Ordinal))
                .Select(pair => pair.Key).ToList();
            if (prefixMatches.Count > 0)
            {
                suggestions = string.Join(", ", prefixMatches.Take(5));
                return prefixMatches[^1];
            }
        }

            suggestions = string.Join(", ", catalog.Select(pair => pair.Key).TakeLast(5));
        return null;
    }
}
