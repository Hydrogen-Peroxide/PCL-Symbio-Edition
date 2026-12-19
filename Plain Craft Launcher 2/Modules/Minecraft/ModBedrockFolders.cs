using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using PCL.Core.App;

namespace PCL;

/// <summary>
///     基岩版数据目录（DataRoot）的探测与记录。
///     自动列出常见位置（启动器目录、各磁盘的 .minecraft\bedrock 等），并持久化手动添加的目录。
/// </summary>
public static class ModBedrockFolders
{
    private const string IndexFileName = "bedrock-folders.json";

    /// <summary>一个可选的数据目录。</summary>
    public sealed class Folder
    {
        /// <summary>目录完整路径。</summary>
        public string Path = "";

        /// <summary>手动添加或探测得到的显示名称。</summary>
        public string Alias = "";

        /// <summary>是否为启动器默认目录（不可移除）。</summary>
        public bool IsDefault;

        /// <summary>该目录下的实例数量。</summary>
        public int InstanceCount;

        public string VersionsPath = "";

        /// <summary>列表里显示的名字：与 Java 版一致，直接用文件夹本身的名字。</summary>
        public string Title
        {
            get
            {
                var trimmed = Path.TrimEnd(System.IO.Path.DirectorySeparatorChar,
                    System.IO.Path.AltDirectorySeparatorChar);
                var name = System.IO.Path.GetFileName(trimmed);
                return string.IsNullOrEmpty(name) ? Path : name;
            }
        }

        public override string ToString() => Path;
    }

    private static string IndexPath =>
        System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".minecraft", IndexFileName);

    private static string Normalize(string path)
    {
        var full = System.IO.Path.GetFullPath(path.Trim());
        return Path.TrimEndingDirectorySeparator(full);
    }

    public static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>启动器默认目录：&lt;启动器目录&gt;\.minecraft\bedrock。</summary>
    public static string DefaultPath =>
        System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".minecraft", "bedrock");

    /// <summary>读取手动添加的目录（路径 + 别名）。</summary>
    private static List<Folder> LoadManual()
    {
        var result = new List<Folder>();
        try
        {
            if (!File.Exists(IndexPath)) return result;
            var root = JsonNode.Parse(File.ReadAllText(IndexPath)) as JsonObject;
            var list = root?["folders"] as JsonArray;
            if (list is null) return result;
            foreach (var item in list)
            {
                if (item is not JsonObject obj) continue;
                var path = obj["path"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(path)) continue;
                try
                {
                    result.Add(new Folder { Path = Normalize(path), Alias = obj["alias"]?.GetValue<string>() ?? "" });
                }
                catch (Exception ex)
                {
                    ModBase.Log($"[Bedrock] 忽略无效的数据目录记录（{path}）：{ex.Message}", ModBase.LogLevel.Debug);
                }
            }
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 读取数据目录列表失败：{ex.Message}", ModBase.LogLevel.Normal);
        }

        return result;
    }

    private static void SaveManual(IEnumerable<Folder> folders)
    {
        try
        {
            var array = new JsonArray();
            foreach (var folder in folders)
                array.Add(new JsonObject { ["path"] = folder.Path, ["alias"] = folder.Alias });
            var directory = System.IO.Path.GetDirectoryName(IndexPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(IndexPath, new JsonObject { ["folders"] = array }.ToJsonString(
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            ModBase.Log($"[Bedrock] 保存数据目录列表失败：{ex.Message}", ModBase.LogLevel.Hint);
        }
    }

    /// <summary>猜测一个易读的别名，例如「D 盘用户目录」。</summary>
    private static string GuessAlias(string path)
    {
        var trimmed = path.TrimEnd(System.IO.Path.DirectorySeparatorChar);
        var name = System.IO.Path.GetFileName(trimmed);
        var parent = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(trimmed) ?? "");
        if (string.IsNullOrEmpty(name)) return trimmed;
        return string.IsNullOrEmpty(parent) ? name : parent + @"\" + name;
    }

    public static List<Folder> Enumerate()
    {
        var result = new List<Folder>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Push(string path, string alias = "", bool isDefault = false, bool automatic = false)
        {
            try
            {
                var full = Normalize(path);
                if (!isDefault && !Directory.Exists(full)) return;
                var versions = BedrockLibraryScanner.Resolve(full);
                if (!seen.Add(versions)) return;
                var count = BedrockLibraryScanner.Enumerate(versions).Count();
                if (automatic && count == 0)
                {
                    seen.Remove(versions);
                    return;
                }
                result.Add(new Folder
                {
                    Path = full,
                    VersionsPath = versions,
                    Alias = string.IsNullOrWhiteSpace(alias) ? GuessAlias(full) : alias,
                    IsDefault = isDefault,
                    InstanceCount = count
                });
            }
            catch (Exception ex)
            {
                ModBase.Log($"[Bedrock] 跳过无效的数据目录（{path}）：{ex.Message}", ModBase.LogLevel.Debug);
            }
        }

        Push(DefaultPath, isDefault: true);
        void Discover(string root, bool automatic = true, string alias = "")
        {
            if (!Directory.Exists(root)) return;
            Push(root, alias, automatic: automatic);
            // 同一启动器可能同时保存两套目录，分别列出才能区分同名版本。
            var standard = Path.Combine(root, "versions");
            if (Directory.Exists(Path.Combine(root, "bedrock_versions")) && Directory.Exists(standard))
                Push(standard, automatic: true);
        }

        foreach (var folder in LoadManual()) Discover(folder.Path, false, folder.Alias);
        foreach (var path in ModBedrockInstance.ExternalDirectories) Discover(path);

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var config = Path.Combine(roaming, "RoundStudio", "BedrockBoot2", "BedrockBoot.Config", "Config.json");
        foreach (var path in BedrockLibraryScanner.BootFolders(config)) Discover(path);
        foreach (var path in BedrockLaunchSession.Current.RegisteredLibraries) Discover(path);

        var javaFolders = ModFolder.mcFolderList.ToArray().Select(folder => folder.Location)
            .Prepend(ModFolder.mcFolderSelected).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var java in javaFolders)
        {
            if (string.IsNullOrWhiteSpace(java)) continue;
            Discover(Path.Combine(java, "bedrock"));
            Discover(Path.Combine(java, "bedrock_versions"));
        }

        void Probe(string parent)
        {
            if (string.IsNullOrWhiteSpace(parent)) return;
            Discover(Path.Combine(parent, ".minecraft", "bedrock"));
            Discover(Path.Combine(parent, "bedrock_versions"));
            Discover(Path.Combine(parent, "BedrockBoot"));
        }

        Probe(AppContext.BaseDirectory);
        Probe(roaming);
        Probe(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Probe(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                var root = drive.RootDirectory.FullName;
                Probe(root);
                foreach (var launcher in new[] { "PCL2CE", "PCL2", "PCL" })
                {
                    Discover(Path.Combine(root, launcher, "bedrock_versions"));
                    Discover(Path.Combine(root, launcher, ".minecraft", "bedrock"));
                }
            }
            catch (Exception ex)
            {
                ModBase.Log($"[Bedrock] 探测磁盘 {drive.Name} 失败：{ex.Message}", ModBase.LogLevel.Debug);
            }
        }

        var configured = Config.Launch.BedrockFolder;
        if (!string.IsNullOrWhiteSpace(configured)) Discover(configured, false);
        return result;
    }

    public static bool IsCurrent(Folder folder) => SamePath(folder.VersionsPath, ModBedrockInstance.VersionsDirectory);

    public static void Switch(Folder folder)
    {
        Config.Launch.BedrockFolder = folder.IsDefault ? "" : folder.Path;
        Config.Launch.BedrockSelectedVersion = "";
        ModBedrockInstance.SelectedVersionId = "";
        BedrockInstanceWorkspace.CurrentVersion = null;
        ModBase.Log($"[Bedrock] 切换数据目录：{folder.Path}", ModBase.LogLevel.Normal);
        BedrockLaunchSession.Current.NotifyLibraryChanged();
        BedrockLaunchSession.Current.DetectBedrockInstallation();
    }

    public static Folder? Add(string path, IReadOnlyList<Folder> knownFolders)
    {
        var full = Normalize(path);
        var versions = BedrockLibraryScanner.Resolve(full);
        if (knownFolders.Any(folder => SamePath(folder.VersionsPath, versions))) return null;

        var manual = LoadManual();
        var folder = new Folder
        {
            Path = full, VersionsPath = versions, Alias = GuessAlias(full),
            InstanceCount = BedrockLibraryScanner.Enumerate(versions).Count()
        };
        manual.Add(folder);
        SaveManual(manual);
        ModBase.Log($"[Bedrock] 已添加数据目录：{full}", ModBase.LogLevel.Normal);
        ModBase.RunInUi(BedrockLaunchSession.Current.NotifyLibraryChanged);
        return folder;
    }

    public static bool LooksValid(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            if (!Directory.EnumerateFileSystemEntries(path).Any()) return true;
            var versions = BedrockLibraryScanner.Resolve(path);
            return BedrockLibraryScanner.Enumerate(versions).Any() ||
                   (Directory.Exists(versions) && !Directory.EnumerateFileSystemEntries(versions).Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
