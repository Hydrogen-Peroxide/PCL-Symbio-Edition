using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace PCL;

internal sealed record BedrockLocalInstance(string Id, string Directory, string? Package, bool IsGdk,
    string Channel, string? Version = null, string? Name = null)
{
    internal bool IsPackageOnly => Package != null;
}

internal static class BedrockLibraryScanner
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "versions", "bedrock_versions", "extracted", "cache", "loaders", "bedrock_assets", "version_save", "config"
    };

    internal static bool IsVersionsName(string name) =>
        name.Equals("versions", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("bedrock_versions", StringComparison.OrdinalIgnoreCase);

    internal static string Resolve(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (IsVersionsName(Path.GetFileName(root))) return root;
        var boot = Path.Combine(root, "bedrock_versions");
        var standard = Path.Combine(root, "versions");
        if (Directory.Exists(boot) && (!Directory.Exists(standard) || Enumerate(boot).Any())) return boot;
        if (Directory.Exists(standard)) return standard;
        // 旧版允许直接选择任意命名的版本集合。只有找到实例才能把它当成下载目标。
        return Enumerate(root).Any() ? root : standard;
    }

    private static IEnumerable<string> Children(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        try
        {
            return Directory.GetDirectories(directory, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static IEnumerable<BedrockLocalInstance> Enumerate(string versions)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Children(versions).Concat(Children(Path.Combine(versions, "extracted"))))
        {
            var id = Path.GetFileName(path);
            if (!seen.Add(id)) continue;
            if (Find(versions, id) is { } instance) yield return instance;
        }
    }

    internal static BedrockLocalInstance? Find(string versions, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith('.') || Reserved.Contains(id)) return null;
        try
        {
            var direct = ModBedrockUwp.GetVersionDirectory(versions, id);
            var extracted = Path.Combine(versions, "extracted", id);
            // 解包中断可能留下空目录，不能让它盖住可用的直接安装或原安装包。
            var game = ReadGame(Path.Combine(extracted, "inner"), id) ?? ReadGame(extracted, id) ?? ReadGame(direct, id);
            return game ?? FindPackage(versions, id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ModBase.Log($"[Bedrock] 跳过无法读取的实例 {id}：{ex.Message}", ModBase.LogLevel.Debug);
            return null;
        }
    }

    internal static BedrockLocalInstance? FindPackage(string versions, string id, bool? gdk = null)
    {
        try
        {
            var direct = ModBedrockUwp.GetVersionDirectory(versions, id);
            if (!Directory.Exists(direct)) return null;
            foreach (var package in Directory.EnumerateFiles(direct).Where(IsPackage).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (gdk.HasValue && IsGdkPackage(package) != gdk.Value) continue;
                if (new FileInfo(package).Length == 0) continue;
                if (IsGdkPackage(package))
                {
                    if (IsVersionsName(Path.GetFileName(versions)) ||
                        Path.GetFileName(package).Contains("Minecraft", StringComparison.OrdinalIgnoreCase))
                        return new(id, direct, package, true, ChannelFromName(id + " " + Path.GetFileName(package)));
                }
                else if (ReadPackage(package) is { } identity)
                    return new(id, direct, package, false, ChannelFromName(identity.Name), identity.Version);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ModBase.Log($"[Bedrock] 跳过无法读取的实例 {id}：{ex.Message}", ModBase.LogLevel.Debug);
        }
        return null;
    }

    internal sealed record Registration(string Name, string Version, string Signature, string Directory);

    internal static List<Registration> Registrations()
    {
        // 必须从同一条记录取路径、版本和签名，否则同时装预览版时可能混用两套信息。
        const string arguments = "-NoProfile -NonInteractive -Command \"Get-AppxPackage -Name 'Microsoft.Minecraft*' | " +
            "ForEach-Object { $_.Name + '|' + $_.Version + '|' + $_.SignatureKind + '|' + $_.InstallLocation }\"";
        var output = ModBase.ShellAndGetOutput("powershell.exe", arguments, timeout: 10000);
        var result = new List<Registration>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|', StringSplitOptions.TrimEntries);
            if (fields.Length != 4 || !IsGameIdentity(fields[0]) || !Path.IsPathFullyQualified(fields[3]) ||
                !Directory.Exists(fields[3])) continue;
            result.Add(new(fields[0], fields[1], fields[2], Path.TrimEndingDirectorySeparator(fields[3])));
        }
        return result.OrderBy(item => ChannelFromName(item.Name) != "release").ToList();
    }

    internal static string? LibraryForRegistration(string directory)
    {
        var parent = Directory.GetParent(directory);
        if (Path.GetFileName(directory).Equals("inner", StringComparison.OrdinalIgnoreCase) &&
            parent?.Parent?.Name.Equals("extracted", StringComparison.OrdinalIgnoreCase) == true)
            parent = parent.Parent;
        if (parent?.Name.Equals("extracted", StringComparison.OrdinalIgnoreCase) == true) parent = parent.Parent;
        // 系统的 WindowsApps 等共享目录不能作为可管理、可删除实例的版本库。
        return parent != null && IsVersionsName(parent.Name) ? parent.FullName : null;
    }

    internal static List<string> BootFolders(string configPath)
    {
        var paths = new List<string>();
        if (!File.Exists(configPath)) return paths;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(configPath));
            if (!json.RootElement.TryGetProperty("gameFolders", out var folders) ||
                folders.ValueKind != JsonValueKind.Array) return paths;
            foreach (var folder in folders.EnumerateArray())
            {
                if (folder.ValueKind != JsonValueKind.Object ||
                    !folder.TryGetProperty("gameFolderPath", out var path) || path.ValueKind != JsonValueKind.String)
                    continue;
                // 相对目录以 BedrockBoot.exe 为基准，不能套用 PCL 的启动路径。
                var value = path.GetString()?.Trim();
                if (!string.IsNullOrEmpty(value) && Path.IsPathFullyQualified(value) && !value.StartsWith(@"\\"))
                    paths.Add(value);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            ModBase.Log($"[Bedrock] 无法读取 BedrockBoot 目录：{ex.Message}", ModBase.LogLevel.Debug);
        }
        return paths;
    }

    internal static bool IsGameIdentity(string? name) => name?.ToLowerInvariant() is
        "microsoft.minecraftuwp" or "microsoft.minecraft" or "microsoft.minecraftwindowsbeta" or "microsoft.minecraftpreview";

    internal static string ChannelFromName(string name)
    {
        if (name.Contains("preview", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("WindowsBeta", StringComparison.OrdinalIgnoreCase)) return "preview";
        return name.Contains("beta", StringComparison.OrdinalIgnoreCase) ? "beta" : "release";
    }

    internal static bool IsGdkDirectory(string directory) =>
        File.Exists(Path.Combine(directory, "Minecraft.Windows.exe")) &&
        (File.Exists(Path.Combine(directory, "MicrosoftGame.Config")) ||
         File.Exists(Path.Combine(directory, "MicrosoftGame.Config.xml")) ||
         (Directory.Exists(Path.Combine(directory, "Installers")) &&
          !Directory.Exists(Path.Combine(directory, "AppxMetadata"))));

    private static BedrockLocalInstance? ReadGame(string directory, string id)
    {
        if (!File.Exists(Path.Combine(directory, "Minecraft.Windows.exe")) &&
            !File.Exists(Path.Combine(directory, "Minecraft.Win10.DX11.exe"))) return null;

        var gdk = IsGdkDirectory(directory);
        var manifest = ModBedrockUwp.ReadDirectoryManifest(directory);
        if (manifest != null && !IsGameIdentity(manifest.Value.Name)) return null;
        // UWP 没有有效清单就不能注册，GDK 则允许只有 MicrosoftGame.Config。
        if (!gdk && !Version.TryParse(manifest?.Version, out _)) return null;

        var info = ReadBootInfo(directory);
        var channel = manifest != null ? ChannelFromName(manifest.Value.Name) : info?.Channel ?? ChannelFromName(id);
        return new(id, directory, null, gdk, channel, info?.Version ?? manifest?.Version, info?.Name);
    }

    private static (string Name, string Version, string? Channel)? ReadBootInfo(string directory)
    {
        var path = Path.Combine(directory, "config", "BedrockBoot2", "config.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (!json.RootElement.TryGetProperty("info", out var info) ||
                !info.TryGetProperty("versionName", out var name) || string.IsNullOrWhiteSpace(name.GetString()) ||
                !info.TryGetProperty("version", out var version) || string.IsNullOrWhiteSpace(version.GetString())) return null;
            var type = info.TryGetProperty("versionType", out var value) ? value.ToString().ToLowerInvariant() : "";
            return (name.GetString()!, version.GetString()!, type switch
            {
                "0" or "preview" => "preview",
                "1" or "release" => "release",
                "beta" => "beta",
                _ => null
            });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool IsGdkPackage(string path) => Path.GetExtension(path).ToLowerInvariant() is ".msixvc" or ".xvc";

    internal static bool IsPackage(string path) => IsGdkPackage(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".appx" or ".msix" or ".appxbundle" or ".msixbundle";

    internal static (string Name, string Version)? ReadPackage(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.GetEntry("AppxManifest.xml") ?? archive.GetEntry("AppxMetadata/AppxBundleManifest.xml")
                ?? archive.Entries.FirstOrDefault(item => item.FullName.ToLowerInvariant() is
                    "appxmanifest.xml" or "appxmetadata/appxbundlemanifest.xml" or "appxbundlemanifest.xml");
            if (entry == null || entry.Length > 4 * 1024 * 1024) return null;
            using var stream = entry.Open();
            var identity = XDocument.Load(stream).Root?.Elements().FirstOrDefault(x => x.Name.LocalName == "Identity");
            var name = identity?.Attribute("Name")?.Value;
            var version = identity?.Attribute("Version")?.Value;
            return IsGameIdentity(name) && Version.TryParse(version, out _) ? (name!, version) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }
}
