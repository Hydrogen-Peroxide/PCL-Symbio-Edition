using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using PCL.Core.App;

namespace PCL;

/// <summary>
///     基岩版本地实例的显示名称、目录定位与复制。
///     文件夹名（版本标识）保持不变，重命名只修改卡片上显示的别名，避免破坏注册、隔离与加载器配置。
/// </summary>
public static class ModBedrockInstance
{
    private const string MetadataFileName = ".pcl-instance.json";

    /// <summary>
    ///     基岩版数据根目录。默认在启动器目录下的 .minecraft\bedrock，可在基岩版页面改为其它磁盘。
    /// </summary>
    public static string DataRoot
    {
        get
        {
            var custom = Config.Launch.BedrockFolder;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                try
                {
                    return Path.GetFullPath(custom);
                }
                catch (Exception ex)
                {
                    ModBase.Log($"[Bedrock] 自定义下载路径无效（{custom}）：{ex.Message}", ModBase.LogLevel.Hint);
                }
            }

            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".minecraft", "bedrock");
        }
    }

    public static string VersionsDirectory => BedrockLibraryScanner.Resolve(DataRoot);

    private static string GetMetadataPath(string versionsDirectory, string versionId) =>
        Path.Combine(versionsDirectory, versionId, MetadataFileName);

    /// <summary>读取实例显示名称；没有设置或读取失败时回退到版本标识。</summary>
    public static string GetDisplayName(string versionsDirectory, string versionId) =>
        GetDisplayName(versionsDirectory, versionId, BedrockLibraryScanner.Find(versionsDirectory, versionId)?.Name);

    internal static string GetDisplayName(string versionsDirectory, string versionId, string? fallback)
    {
        fallback ??= versionId;
        try
        {
            var path = GetMetadataPath(versionsDirectory, versionId);
            if (!File.Exists(path)) return fallback;

            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var name = node?["displayName"]?.GetValue<string>()?.Trim();
            return string.IsNullOrEmpty(name) ? fallback : name;
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 读取实例显示名失败（{versionId}）: {ex.Message}", ModBase.LogLevel.Normal);
            return fallback;
        }
    }

    /// <summary>设置实例显示名称；传入空值或与版本标识相同的名称时删除别名。</summary>
    public static void SetDisplayName(string versionsDirectory, string versionId, string? displayName)
    {
        var path = GetMetadataPath(versionsDirectory, versionId);
        var name = displayName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Equals(versionId, StringComparison.Ordinal))
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new JsonObject { ["displayName"] = name }.ToJsonString());
    }

    /// <summary>返回实例所在目录；已解包时优先返回解包目录。</summary>
    public static string GetInstanceFolder(string versionsDirectory, string versionId)
    {
        var found = BedrockLibraryScanner.Find(versionsDirectory, versionId);
        if (found is not null) return found.Directory;
        // 刚解包尚未完成扫描时，图标不能等到下次打开页面才被读到。
        var extracted = ModBedrockUwp.GetVersionDirectory(Path.Combine(versionsDirectory, "extracted"), versionId);
        return Directory.Exists(extracted) ? extracted : ModBedrockUwp.GetVersionDirectory(versionsDirectory, versionId);
    }

    /// <summary>为新副本生成不冲突的版本标识，例如「26.45 副本」「26.45 副本 2」。</summary>
    public static string CreateCopyId(string versionsDirectory, string versionId)
    {
        var baseName = $"{versionId} 副本";
        var candidate = baseName;
        var index = 2;
        while (Directory.Exists(Path.Combine(versionsDirectory, candidate)) ||
               Directory.Exists(Path.Combine(versionsDirectory, "extracted", candidate)))
            candidate = $"{baseName} {index++}";
        return candidate;
    }

    /// <summary>复制便携版实例的安装包目录与解包目录，并继承显示名称与加载器配置由调用方处理。</summary>
    public static void CopyPortableInstance(string versionsDirectory, string sourceId, string targetId,
        Action<string>? onProgress = null)
    {
        var sourcePackage = ModBedrockUwp.GetVersionDirectory(versionsDirectory, sourceId);
        var targetPackage = ModBedrockUwp.GetVersionDirectory(versionsDirectory, targetId);
        var extracted = Path.Combine(versionsDirectory, "extracted");
        var sourceExtracted = ModBedrockUwp.GetVersionDirectory(extracted, sourceId);
        var targetExtracted = ModBedrockUwp.GetVersionDirectory(extracted, targetId);
        if (!Directory.Exists(sourcePackage) && !Directory.Exists(sourceExtracted))
            throw new DirectoryNotFoundException($"找不到源实例目录：{sourcePackage}");
        if (Directory.Exists(targetPackage) || Directory.Exists(targetExtracted))
            throw new IOException($"目标实例目录已存在：{targetPackage}");

        var copied = 0;
        var sourceMetadata = ModBedrockInstance.GetDisplayName(versionsDirectory, sourceId);
        try
        {
            if (Directory.Exists(sourcePackage))
                CopyDirectory(sourcePackage, targetPackage, ref copied, onProgress);

            if (Directory.Exists(sourceExtracted))
                CopyDirectory(sourceExtracted, targetExtracted, ref copied, onProgress);

            SetDisplayName(versionsDirectory, targetId, sourceMetadata + " 副本");
        }
        catch
        {
            // 复制失败时清理半成品，避免列表里出现无法启动的残缺实例
            try { if (Directory.Exists(targetPackage)) Directory.Delete(targetPackage, true); } catch { }
            try { if (Directory.Exists(targetExtracted)) Directory.Delete(targetExtracted, true); } catch { }
            throw;
        }

        ModBase.Log($"[Bedrock] 已复制实例 {sourceId} -> {targetId}（{copied} 个文件）", ModBase.LogLevel.Normal);
    }

    private static void CopyDirectory(string source, string target, ref int copied, Action<string>? onProgress)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            var name = Path.GetFileName(file);
            // 别名由目标实例单独写入，避免复制成源实例的显示名
            if (name.Equals(MetadataFileName, StringComparison.OrdinalIgnoreCase) ||
                name.Equals(BedrockInstanceIcon.FileName, StringComparison.OrdinalIgnoreCase)) continue;

            File.Copy(file, Path.Combine(target, name), true);
            copied++;
            if (copied % 200 == 0) onProgress?.Invoke($"已复制 {copied} 个文件…");
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)), ref copied, onProgress);
        }
    }

    private static void CopyIcon(string source, string target, string sourcePackage)
    {
        // 只在安装目录上复制元数据，避免把解包后的游戏图标带进安装目录。
        if (!source.Equals(sourcePackage, StringComparison.OrdinalIgnoreCase)) return;
        var icon = Path.Combine(source, BedrockInstanceIcon.FileName);
        if (File.Exists(icon)) File.Copy(icon, Path.Combine(target, BedrockInstanceIcon.FileName), true);
    }

    public static string GetChannel(string versionId) =>
        BedrockLibraryScanner.Find(VersionsDirectory, versionId)?.Channel ?? BedrockLibraryScanner.ChannelFromName(versionId);

    /// <summary>
    ///     额外的外部版本目录（例如其它启动器的 bedrock_versions），用 ; 分隔。
    ///     旧配置作为独立目录保留，避免同名实例互相覆盖。
    /// </summary>
    public static IReadOnlyList<string> ExternalDirectories
    {
        get
        {
            var raw = Config.Launch.BedrockExternalFolders;
            if (string.IsNullOrWhiteSpace(raw)) return [];

            var result = new List<string>();
            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                try
                {
                    var full = Path.GetFullPath(trimmed);
                    if (Directory.Exists(full) && !result.Contains(full, StringComparer.OrdinalIgnoreCase))
                        result.Add(full);
                }
                catch (Exception ex)
                {
                    ModBase.Log($"[Bedrock] 外部版本目录无效（{trimmed}）：{ex.Message}", ModBase.LogLevel.Debug);
                }
            }

            return result;
        }
    }

    /// <summary>登记一个外部版本目录；已存在时不重复添加。</summary>
    public static void AddExternalDirectory(string path)
    {
        var trimmed = path?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        var list = ExternalDirectories.ToList();
        if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            list.Add(trimmed);

        Config.Launch.BedrockExternalFolders = string.Join(";", list);
        ModBase.Log($"[Bedrock] 已登记外部版本目录：{trimmed}", ModBase.LogLevel.Normal);
    }

    /// <summary>移除一个已登记的外部版本目录。</summary>
    public static void RemoveExternalDirectory(string path)
    {
        var list = ExternalDirectories
            .Where(item => !string.Equals(item, path, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Config.Launch.BedrockExternalFolders = string.Join(";", list);
    }

    /// <summary>当前选中的基岩版实例（版本目录名）。</summary>
    public static string SelectedVersionId { get; set; } = "";

    internal static BedrockLocalInstance? GetSelectedInstance()
    {
        var root = VersionsDirectory;
        var configured = Config.Launch.BedrockSelectedVersion;
        var game = BedrockLibraryScanner.Find(root, configured);
        return game != null || configured == SelectedVersionId ? game : BedrockLibraryScanner.Find(root, SelectedVersionId);
    }

    // 版本标识只在当前目录内唯一。外部目录在左侧单独选择，避免同名实例串用路径。
    internal static List<BedrockLocalInstance> GetInstances(string versionsDirectory)
    {
        var instances = BedrockLibraryScanner.Enumerate(versionsDirectory).ToList();
        instances.Sort((a, b) => ModDownload.CompareBedrockVersions(b.Id, a.Id));
        return instances;
    }

    public static List<string> GetLocalVersions() =>
        GetInstances(VersionsDirectory).Select(instance => instance.Id).ToList();
}
