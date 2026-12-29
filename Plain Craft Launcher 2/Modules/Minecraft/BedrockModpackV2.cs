using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using PCL.Core.IO.Net.Http;

namespace PCL;

/// <summary>
///     Round Studio 基岩版整合包规范 v2 导入实现（pack.json + mods/manifest.json + mods/packs/worlds）。
///     兼容规范后缀 .mcpint 与通用 .zip：本启动器只识别并安装规范 v2 的整合包。
/// </summary>
internal static class BedrockModpackV2
{
    internal sealed record AuthorInfo(string Name, IReadOnlyList<string> Links);

    internal sealed record PackInfo(
        string Name, string Description, string Version, bool AskLicence,
        IReadOnlyList<AuthorInfo> Authors, string BuildType, string VersionStr);

    internal sealed record DllModEntry(string FileName, string Type, int DelayMs, string? Source, string? ReleaseTag);

    internal sealed record LlmModEntry(string Name, string Key, string FolderName, string EntryDll,
        string? Source, string? ReleaseTag, string? MinLeviLamina);

    internal sealed record ModManifestInfo(
        IReadOnlyList<DllModEntry> DllMods,
        IReadOnlyList<LlmModEntry> LlmMods,
        string? CoreLeviLaminaVersion,
        string? MinLeviLaminaVersion);

    internal static bool IsDedicatedPackFileName(string fileName) =>
        string.Equals(Path.GetExtension(fileName), ".mcpint", StringComparison.OrdinalIgnoreCase);

    internal static bool TrySaveIcon(string archivePath, string versionId, out string? iconPath)
    {
        iconPath = null;
        BedrockInstanceIcon.CopyPackIcon(archivePath, versionId);
        iconPath = BedrockInstanceIcon.GetPath(ModBedrockInstance.VersionsDirectory, versionId);
        return iconPath is not null;
    }

    internal static PackInfo? ReadPackJson(string zipPath, out string? error)
    {
        error = null;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry("pack.json");
            if (entry is null)
            {
                error = "缺少 pack.json（不是 Round Studio 基岩版整合包规范 v2）";
                return null;
            }

            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("packVersion", out var versionNode) &&
                versionNode.ValueKind == JsonValueKind.Number && versionNode.GetInt32() != 2)
            {
                error = "pack.json 的 packVersion 不是 2";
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
                            if (link.ValueKind == JsonValueKind.String) links.Add(link.GetString() ?? "");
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

    internal static ModManifestInfo ReadModManifest(string zipPath)
    {
        var dllMods = new List<DllModEntry>();
        var llmMods = new List<LlmModEntry>();
        string? coreVersion = null;
        string? minLevi = null;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            string? manifestText = null;
            var rootManifest = archive.GetEntry("mods/manifest.json");
            if (rootManifest is not null)
            {
                using var reader = new StreamReader(rootManifest.Open(), System.Text.Encoding.UTF8);
                manifestText = reader.ReadToEnd();
            }

            JsonObject? root = null;
            if (!string.IsNullOrWhiteSpace(manifestText))
            {
                try { root = JsonNode.Parse(manifestText) as JsonObject; }
                catch (Exception ex) { ModBase.Log(ex, "[Bedrock] mods/manifest.json 解析失败", ModBase.LogLevel.Normal); }
            }

            // 先读包内 ll.mods/<目录>/manifest.json 获取 entry 字段与真实目录名映射
            var localEntries = new Dictionary<string, (string EntryDll, string LocalName)>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                var full = entry.FullName.Replace('\\', '/');
                if (!full.StartsWith("mods/ll.mods/", StringComparison.OrdinalIgnoreCase) ||
                    !full.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = full.Split('/');
                if (parts.Length != 4) continue; // mods / ll.mods / <dir> / manifest.json
                var folder = parts[2];
                try
                {
                    using var sr = new StreamReader(entry.Open(), System.Text.Encoding.UTF8);
                    if (JsonNode.Parse(sr.ReadToEnd()) is JsonObject obj)
                    {
                        var entryDll = obj["entry"]?.ToString() ?? folder + ".dll";
                        var localName = obj["name"]?.ToString() ?? folder;
                        localEntries[folder] = (entryDll, localName);
                    }
                }
                catch (Exception) { }
            }

            var handledFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root?["dll.mods"] is JsonObject dllObj)
            {
                foreach (var (key, value) in dllObj)
                {
                    if (value is not JsonObject node) continue;
                    var file = node["file"]?.ToString();
                    if (string.IsNullOrWhiteSpace(file)) file = key;
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    var type = node["type"]?.ToString() ?? "preload";
                    var delay = 0;
                    if (node["delay"] is JsonValue jv && jv.TryGetValue<int>(out var d)) delay = Math.Max(0, d);
                    string? source = null, tag = null;
                    if (node["info"] is JsonObject info)
                    {
                        source = info["source"]?.ToString();
                        tag = info["releaseTag"]?.ToString();
                    }
                    dllMods.Add(new DllModEntry(Path.GetFileName(file), type, delay, source, tag));
                }
            }

            if (root?["ll.mods"] is JsonObject llmObj)
            {
                foreach (var (key, value) in llmObj)
                {
                    if (value is not JsonObject node) continue;
                    var name = node["name"]?.ToString() ?? key;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    string? minV = null;
                    if (node["minLeviLaminaVersion"] is JsonArray minArr)
                    {
                        var nums = minArr.Where(n => n is not null).Select(n => n!.GetValue<int>()).ToList();
                        if (nums.Count > 0) minV = string.Join('.', nums);
                    }
                    if (!string.IsNullOrWhiteSpace(minV) && (minLevi is null || CompareVersions(minV, minLevi) > 0))
                        minLevi = minV;

                    var folder = localEntries.Keys.FirstOrDefault(f =>
                        f.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                        key.EndsWith("/" + f, StringComparison.OrdinalIgnoreCase) ||
                        (localEntries.TryGetValue(f, out var info) &&
                         info.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))) ?? name;
                    handledFolders.Add(folder);
                    var entryDll = localEntries.TryGetValue(folder, out var local) ? local.EntryDll : name + ".dll";
                    string? source = null, tag = null;
                    if (node["info"] is JsonObject info)
                    {
                        source = info["source"]?.ToString();
                        tag = info["releaseTag"]?.ToString();
                    }
                    llmMods.Add(new LlmModEntry(name, key, folder, entryDll, source, tag, minV));
                    if (IsLeviLaminaCore(key, name) && !string.IsNullOrWhiteSpace(tag))
                        coreVersion = tag.TrimStart('v', 'V');
                }
            }

            // 清单未列出的 ll.mods 目录（有内置文件的）也纳入导入范围
            foreach (var folder in localEntries.Keys)
            {
                if (handledFolders.Contains(folder)) continue;
                var (entryDll, localName) = localEntries[folder];
                llmMods.Add(new LlmModEntry(localName, folder, folder, entryDll, null, null, null));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            ModBase.Log(ex, "[Bedrock] 解析整合包 mods/manifest.json 失败", ModBase.LogLevel.Normal);
        }

        return new ModManifestInfo(dllMods, llmMods, coreVersion, minLevi);
    }

    private static bool IsLeviLaminaCore(string key, string name) =>
        name.Equals("LeviLamina", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("/LeviLamina", StringComparison.OrdinalIgnoreCase);

    internal static string NormalizePackageKey(string id)
    {
        var s = (id ?? "").Trim();
        var hash = s.IndexOf('#');
        if (hash >= 0) s = s[..hash];
        foreach (var prefix in new[] { "https://github.com/", "http://github.com/", "github.com/" })
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return "github.com/" + s[prefix.Length..].TrimEnd('/');
        return s.TrimEnd('/');
    }

    private static string? NormalizeGithubSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var s = source.Trim();
        if (!s.Contains("github.com/", StringComparison.OrdinalIgnoreCase)) return null;
        return NormalizePackageKey(s);
    }

    /// <summary>
    ///     铺放整合包文件：
    ///     - ll.mods/&lt;目录&gt;/ → 版本目录 mods/&lt;目录&gt;/（LeviLamina 读取的目录）
    ///     - dll.mods：manifest 中 type 为 preload 的放 preload/（启动器直接注入）；其余若存在 LeviLamina 则作为普通插件放 plugins/ 之外的 mods/<名称>/ 避免被误注入？——统一按 BedrockBoot 约定：非 preload 放 mods 根目录由加载器处理，但 LeviLamina 模组必须是目录。这里将非 ll.mods 的独立 hotInject DLL 放在 hotinject/ 目录并在导入摘要里提示。
    /// </summary>
    internal static (int Mods, int Packs, int Worlds) ExtractContents(string zipPath, string versionDirectory,
        string worldsDirectory, Action<double>? reportProgress, CancellationToken token)
    {
        var manifestInfo = ReadModManifest(zipPath);
        var dllTypeByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in manifestInfo.DllMods) dllTypeByName[d.FileName] = d.Type;

        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name) && !entry.FullName.EndsWith("/"))
            .Where(entry => entry.FullName.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) ||
                            entry.FullName.StartsWith("packs/", StringComparison.OrdinalIgnoreCase) ||
                            entry.FullName.StartsWith("worlds/", StringComparison.OrdinalIgnoreCase) ||
                            entry.FullName.StartsWith("config/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var done = 0;
        var mods = 0;
        var packs = 0;
        var worlds = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var segments = relative.Split(Path.DirectorySeparatorChar);
            var firstSegment = segments[0].ToLowerInvariant();
            if (segments.Any(segment => segment is ".." or "."))
                throw new InvalidDataException("整合包包含越界路径：" + entry.FullName);

            string destinationRoot;
            string subRelative;
            if (firstSegment == "mods")
            {
                var second = segments.Length > 1 ? segments[1] : "";
                if (second.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (second.Equals("ll.mods", StringComparison.OrdinalIgnoreCase) && segments.Length > 2)
                {
                    var llmDir = segments[2];
                    if (llmDir.Equals("LeviLamina", StringComparison.OrdinalIgnoreCase)) continue;
                    mods++;
                    destinationRoot = Path.Combine(versionDirectory, "mods", llmDir);
                    subRelative = Path.Combine(segments.Skip(3).ToArray());
                }
                else if (second.Equals("dll.mods", StringComparison.OrdinalIgnoreCase) && segments.Length > 2)
                {
                    mods++;
                    var fileName = segments[2];
                    var type = dllTypeByName.TryGetValue(fileName, out var t) ? t : "preload";
                    destinationRoot = Path.Combine(versionDirectory,
                        type.Equals("preload", StringComparison.OrdinalIgnoreCase) ? "preload" : "hotinject");
                    subRelative = Path.Combine(segments.Skip(2).ToArray());
                }
                else
                {
                    mods++;
                    destinationRoot = Path.Combine(versionDirectory, "mods");
                    subRelative = Path.Combine(segments.Skip(1).ToArray());
                }
            }
            else if (firstSegment == "packs")
            {
                if (segments.Length < 2) continue;
                packs++;
                destinationRoot = Path.Combine(GetPacksRoot(versionDirectory), segments[1]);
                subRelative = Path.Combine(segments.Skip(2).ToArray());
            }
            else if (firstSegment == "worlds")
            {
                worlds++;
                destinationRoot = worldsDirectory;
                subRelative = Path.Combine(segments.Skip(1).ToArray());
            }
            else
            {
                destinationRoot = Path.Combine(versionDirectory, "config");
                subRelative = Path.Combine(segments.Skip(1).ToArray());
            }

            if (string.IsNullOrEmpty(subRelative)) continue;
            var destination = Path.GetFullPath(Path.Combine(destinationRoot, subRelative));
            if (!destination.StartsWith(Path.GetFullPath(destinationRoot) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("整合包包含越界路径：" + entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            if (firstSegment == "worlds" && entry.Name.EndsWith(".mcworld", StringComparison.OrdinalIgnoreCase))
            {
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
                if (!File.Exists(destination)) entry.ExtractToFile(destination, overwrite: false);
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

    /// <summary>
    ///     为缺少本体的模组补齐文件。优先走启动器自带的 LL 模组下载模块（ModBedrockLipRegistry，
    ///     会处理依赖、写 tooth_lock.json 供「DLL 模组与插件」页启停管理），注册表不可达或找不到该包时
    ///     回退到整合包 manifest 记录的 GitHub Release 资产。
    ///     注意：LeviLamina 本体（ll.mods/LeviLamina）不在此处处理，由 ModBedrockLeviLamina 通过 lip 安装。
    /// </summary>
    internal static int InstallMissingMods(ModManifestInfo manifest, string versionDirectory, string gameVersion,
        Action<string>? onProgress, CancellationToken token)
    {
        var installed = 0;

        // 1. 预取 PCL SE 自带 lip 注册表（与「LL 模组下载」页共用同一数据源）
        List<ModBedrockLipRegistry.LipPackage>? lipPackages = null;
        if (manifest.LlmMods.Any(mod => !IsLeviLaminaCore(mod.Key, mod.Name) &&
                                        (!string.IsNullOrWhiteSpace(mod.Source) || !string.IsNullOrWhiteSpace(mod.ReleaseTag))))
        {
            try
            {
                lipPackages = ModBedrockLipRegistry.GetAll();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[Bedrock] 读取 lip 模组注册表失败，回退到整合包 Release 源", ModBase.LogLevel.Normal);
            }
        }

        foreach (var mod in manifest.LlmMods)
        {
            token.ThrowIfCancellationRequested();
            if (IsLeviLaminaCore(mod.Key, mod.Name) || IsLeviLaminaCore(mod.FolderName, mod.Name)) continue;

            if (string.IsNullOrWhiteSpace(mod.Source) || string.IsNullOrWhiteSpace(mod.ReleaseTag)) continue;
            var targetDir = Path.Combine(versionDirectory, "mods", mod.FolderName);
            var entryDllPath = Path.Combine(targetDir, mod.EntryDll);
            if (File.Exists(entryDllPath) && new FileInfo(entryDllPath).Length > 0) continue;

            onProgress?.Invoke($"正在下载模组 {mod.Name} ({mod.ReleaseTag})…");
            var installedViaLip = false;
            if (lipPackages is not null)
            {
                var sourceId = NormalizeGithubSource(mod.Source);
                var package = lipPackages.FirstOrDefault(p =>
                    string.Equals(NormalizePackageKey(p.Id), sourceId, StringComparison.OrdinalIgnoreCase));
                if (package is not null)
                {
                    try
                    {
                        ModBedrockLipRegistry.Install(package, versionDirectory, gameVersion);
                        // lip 安装的目录名通常等于包名；若与整合包目录名不同则保持一致性检测
                        installedViaLip = Directory.Exists(targetDir) &&
                            Directory.EnumerateFiles(targetDir, "*.dll", SearchOption.TopDirectoryOnly).Any();
                        if (!installedViaLip)
                        {
                            // lip 可能装到了同名不同大小写的目录
                            var anyDir = Directory.Exists(Path.Combine(versionDirectory, "mods"))
                                ? Directory.GetDirectories(Path.Combine(versionDirectory, "mods"))
                                    .FirstOrDefault(d => Path.GetFileName(d).Equals(package.Name, StringComparison.OrdinalIgnoreCase) ||
                                        Path.GetFileName(d).Equals(mod.FolderName, StringComparison.OrdinalIgnoreCase))
                                : null;
                            if (anyDir is not null &&
                                Directory.EnumerateFiles(anyDir, "*.dll", SearchOption.TopDirectoryOnly).Any())
                                installedViaLip = true;
                        }
                        if (installedViaLip) installed++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ModBase.Log(ex, $"[Bedrock] 通过 lip 安装 {package.Id} 失败，回退到 GitHub Release 源", ModBase.LogLevel.Normal);
                    }
                }
            }

            if (installedViaLip) continue;
            if (string.IsNullOrWhiteSpace(mod.Source) || string.IsNullOrWhiteSpace(mod.ReleaseTag)) continue;
            try
            {
                DownloadAndExtractModArchive(mod.Source!, mod.ReleaseTag!, targetDir, mod.EntryDll,
                    mod.Name, mod.FolderName, token);
                if (File.Exists(entryDllPath)) installed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ModBase.Log(ex, $"[Bedrock] 模组 {mod.Name} 从 {mod.Source}@{mod.ReleaseTag} 下载失败",
                    ModBase.LogLevel.Hint);
            }
        }

        foreach (var dll in manifest.DllMods)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(dll.Source) || string.IsNullOrWhiteSpace(dll.ReleaseTag)) continue;
            var isPreload = dll.Type.Equals("preload", StringComparison.OrdinalIgnoreCase);
            var targetDir = Path.Combine(versionDirectory, isPreload ? "preload" : "hotinject");
            var destDll = Path.Combine(targetDir, dll.FileName);
            if (File.Exists(destDll) && new FileInfo(destDll).Length > 0) continue;

            onProgress?.Invoke($"正在下载 DLL 模组 {dll.FileName}…");
            try
            {
                DownloadAndExtractModArchive(dll.Source!, dll.ReleaseTag!, targetDir, dll.FileName,
                    Path.GetFileNameWithoutExtension(dll.FileName), "", token, flatOnly: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ModBase.Log(ex, $"[Bedrock] DLL 模组 {dll.FileName} 拉取失败", ModBase.LogLevel.Hint);
            }
        }

        return installed;
    }

    private static void DownloadAndExtractModArchive(string source, string tag, string targetDir,
        string expectedEntry, string modName, string folderName, CancellationToken token, bool flatOnly = false)
    {
        var cleanSource = source.Trim();
        foreach (var prefix in new[] { "https://", "http://" })
            if (cleanSource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                cleanSource = cleanSource[prefix.Length..];
        if (cleanSource.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase))
            cleanSource = cleanSource["github.com/".Length..];
        var segments = cleanSource.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) throw new InvalidDataException($"无法识别模组仓库地址：{source}");
        var owner = segments[0];
        var repo = segments[1];

        var apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/tags/{tag}";
        string releaseJson;
        using (var response = HttpRequest.Create(apiUrl).WithHeader("Accept", "application/vnd.github+json")
                   .SendAsync(retryTimes: 1, cancellationToken: token).GetAwaiter().GetResult())
        {
            releaseJson = response.AsStringAsync(token).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw new IOException($"GitHub API HTTP {(int)response.StatusCode}：{owner}/{repo}@{tag}");
        }

        if (JsonNode.Parse(releaseJson) is not JsonObject release || release["assets"] is not JsonArray assets)
            throw new InvalidDataException("GitHub Release 响应中没有 assets 列表。");

        string? bestAssetUrl = null;
        var bestScore = int.MinValue;
        foreach (var item in assets)
        {
            if (item is not JsonObject a) continue;
            var name = a["name"]?.ToString() ?? "";
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("server", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("pdb", StringComparison.OrdinalIgnoreCase)) continue;
            var url = a["browser_download_url"]?.ToString();
            if (string.IsNullOrWhiteSpace(url)) continue;
            var score = 1;
            if (name.Contains("client", StringComparison.OrdinalIgnoreCase)) score += 100;
            if (name.Contains("windows", StringComparison.OrdinalIgnoreCase)) score += 30;
            if (name.Contains("levi", StringComparison.OrdinalIgnoreCase)) score += 20;
            if (name.Contains("BedrockBoot", StringComparison.OrdinalIgnoreCase)) score += 15;
            if (name.StartsWith(modName + "-", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(folderName + "-", StringComparison.OrdinalIgnoreCase)) score += 10;
            if (score > bestScore)
            {
                bestScore = score;
                bestAssetUrl = url;
            }
        }

        if (bestAssetUrl is null)
            throw new InvalidDataException($"{owner}/{repo} 的 {tag} 没有可用的客户端压缩包。");

        var tempZip = Path.Combine(Path.GetTempPath(), $"pcl-modpack-mod-{Guid.NewGuid():N}.zip");
        try
        {
            ModBase.Log($"[Bedrock] 下载整合包模组压缩包 {bestAssetUrl}", ModBase.LogLevel.Normal);
            BedrockDownload.DownloadArchiveAsync([bestAssetUrl,
                $"https://gh-proxy.com/{bestAssetUrl}",
                $"https://ghproxy.net/{bestAssetUrl}"], tempZip, token).GetAwaiter().GetResult();

            using var archive = ZipFile.OpenRead(tempZip);
            var relEntry = archive.Entries.FirstOrDefault(e =>
                e.FullName.Replace('\\', '/').EndsWith("/" + expectedEntry, StringComparison.OrdinalIgnoreCase) ||
                e.FullName.Replace('\\', '/').Equals(expectedEntry, StringComparison.OrdinalIgnoreCase));
            if (relEntry is null)
                throw new InvalidDataException($"下载的压缩包中找不到 {expectedEntry}。");

            if (flatOnly)
            {
                Directory.CreateDirectory(targetDir);
                relEntry.ExtractToFile(Path.Combine(targetDir, expectedEntry), overwrite: true);
                return;
            }

            var fullName = relEntry.FullName.Replace('\\', '/');
            var lastSlash = fullName.LastIndexOf('/');
            var entryPrefix = lastSlash < 0 ? "" : fullName[..(lastSlash + 1)];
            foreach (var e in archive.Entries)
            {
                var eName = e.FullName.Replace('\\', '/');
                if (!eName.StartsWith(entryPrefix, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrEmpty(e.Name)) continue;
                var rel = eName[entryPrefix.Length..];
                if (rel.Contains("..", StringComparison.Ordinal)) continue;
                var dest = Path.GetFullPath(Path.Combine(targetDir, rel));
                if (!dest.StartsWith(Path.GetFullPath(targetDir) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!File.Exists(dest) || e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    e.ExtractToFile(dest, overwrite: true);
            }
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    private static string GetPacksRoot(string versionDirectory)
    {
        var versionId = Path.GetFileName(versionDirectory.TrimEnd(Path.DirectorySeparatorChar));
        return Path.Combine(ModBedrockIsolation.GetIsolationRoot(versionId), "games", "com.mojang");
    }

    internal static string GetWorldsRoot(string versionId) =>
        Path.Combine(ModBedrockIsolation.GetIsolationRoot(versionId), "games", "com.mojang", "minecraftWorlds");

    private static string CreateTempCopy(ZipArchive archive, ZipArchiveEntry entry)
    {
        var path = Path.Combine(Path.GetTempPath(), "PCL-mcworld-" + Guid.NewGuid().ToString("N") + ".zip");
        using var source = entry.Open();
        using var target = File.Create(path);
        source.CopyTo(target);
        return path;
    }

    internal static string? MatchVersionKey(string versionStr, JsonObject? catalog, out string? suggestions)
    {
        suggestions = null;
        if (string.IsNullOrWhiteSpace(versionStr) || catalog is null) return null;
        var normalized = versionStr.Trim();
        if (catalog.ContainsKey(normalized)) return normalized;

        string? packageVersion = null;
        var parts = normalized.Split('.');
        if (parts.Length == 4 &&
            int.TryParse(parts[0], out _) && int.TryParse(parts[1], out _) &&
            int.TryParse(parts[2], out _) && int.TryParse(parts[3], out _))
        {
            // mcappx ID 格式：1.26.60.05 -> 1.26.6005（第三段 * 100 + 第四段）
            packageVersion = $"{parts[0]}.{parts[1]}.{int.Parse(parts[2]) * 100 + int.Parse(parts[3])}";
        }

        var manifestId = parts.Length == 4 && parts[3] == "0" ? string.Join('.', parts.Take(3)) : null;
        foreach (var pair in catalog)
        {
            if (pair.Value is not JsonObject obj || obj["ID"]?.ToString() is not { } id) continue;
            if (id.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                id.Equals(packageVersion, StringComparison.OrdinalIgnoreCase) ||
                id.Equals(manifestId, StringComparison.OrdinalIgnoreCase))
                return pair.Key;
        }

        // mcappx 新版 key 也可能省略尾部的 .0（1.26.60.05 对应 key 1.26.60.5）或 key 是 1.26.60（不精确匹配，
        // 仅在无精确匹配时从 suggestion 里找同主系列的最新补丁）
        var prefix = string.Join('.', normalized.Split('.').Take(3)) + ".";
        var prefixMatches = catalog.Select(p => p.Key)
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(k => ParseLastSegment(k)).ToList();
        if (prefixMatches.Count > 0)
        {
            suggestions = string.Join("、", prefixMatches.Take(5));
            return prefixMatches[0];
        }

        suggestions = string.Join("、", catalog.Select(p => p.Key).TakeLast(5));
        return null;
    }

    private static int ParseLastSegment(string key)
    {
        var last = key.Split('.').LastOrDefault() ?? "0";
        return int.TryParse(last, out var v) ? v : 0;
    }

    internal static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.').Select(s => int.TryParse(s, out var v) ? v : 0).ToArray();
        var pb = b.Split('.').Select(s => int.TryParse(s, out var v) ? v : 0).ToArray();
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var va = i < pa.Length ? pa[i] : 0;
            var vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }
}
