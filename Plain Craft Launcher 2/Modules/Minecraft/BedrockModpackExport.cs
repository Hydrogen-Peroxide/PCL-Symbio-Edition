using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PCL.Core.App.Localization;
using PCL.Core.UI;

namespace PCL;

internal static class BedrockModpackExport
{
    internal const string DefaultVersion = "1.0.0";
    private const string Extension = ".mcpint";
    private const string HotInjectDirectory = "hotinject";

    internal static async Task ExportWithDialogAsync(string instanceId, string name, string packVersion,
        string? iconPath = null)
    {
        if (!System.Version.TryParse(packVersion.Trim(), out var version) || version.Build < 0)
        {
            HintService.Hint(Lang.Text("Bedrock.InstanceExport.InvalidVersion"), HintType.Error);
            return;
        }

        name = name.Trim();
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var fileName = string.Concat($"{name} {version}".Select(character =>
            invalidCharacters.Contains(character) ? '_' : character));
        var path = SystemDialogs.SelectSaveFile(Lang.Text("Bedrock.InstanceExport.SelectSaveTitle"),
            fileName + Extension, Lang.Text("Bedrock.InstanceExport.PackFilter"));
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            HintService.Hint(Lang.Text("Bedrock.InstanceExport.InvalidExtension"), HintType.Error);
            return;
        }

        try
        {
            await Task.Run(() => Create(path, instanceId, name, version, iconPath));
            HintService.Hint(Lang.Text("Bedrock.InstanceExport.Success", path), HintType.Success);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"导出基岩版整合包失败：{instanceId}", ModBase.LogLevel.Normal);
            HintService.Hint(Lang.Text("Bedrock.InstanceExport.Failed", ex.Message), HintType.Error);
        }
    }

    internal static void Create(string path, string instanceId, string name, Version packVersion, string? iconPath = null)
    {
        var instance = BedrockLibraryScanner.Find(ModBedrockInstance.VersionsDirectory, instanceId)
            ?? throw new InvalidOperationException(Lang.Text("Bedrock.InstanceExport.NoVersion"));
        var catalog = ModDownload.cachedBedrockRawData ?? ModDownload.LoadBedrockDataCache();
        var (gameVersion, versionStr) = ResolveGameVersion(instance.Id, instance.Version, catalog);
        var dataDirectory = ModBedrockAddons.GetDataDirectory(instanceId);
        // 未单独选图时继承实例自己的图标，换台机器也能保留封面。
        var sourceIcon = iconPath ?? BedrockInstanceIcon.GetPath(ModBedrockInstance.VersionsDirectory, instanceId);
        Write(path, name, packVersion, gameVersion, versionStr, instance.IsGdk, instance.Directory,
            ModBedrockLoader.GetLoader(instanceId), ModBedrockAddons.Scan(dataDirectory), sourceIcon);
    }

    internal static (Version Version, string VersionStr) ResolveGameVersion(string id, string? detectedVersion,
        JsonObject? catalog)
    {
        var openBracket = id.LastIndexOf('[');
        var label = openBracket >= 0 && id.EndsWith(']') ? id[(openBracket + 1)..^1] : id;
        var key = label.Trim().Split(' ', 2)[0];
        var catalogId = catalog?[key] is JsonObject entry ? entry["ID"]?.ToString() : null;

        if (Version.TryParse(catalogId, out var packageVersion))
            return (ExpandPackageVersion(packageVersion), key);
        if (Version.TryParse(key, out var localVersion))
            return (localVersion, key);
        if (Version.TryParse(detectedVersion, out var detected))
        {
            var expanded = ExpandPackageVersion(detected);
            return (expanded, expanded.ToString());
        }

        throw new InvalidDataException(Lang.Text("Bedrock.InstanceExport.UnknownGameVersion", id));
    }

    private static Version ExpandPackageVersion(Version version) =>
        version.Major <= 1 && version.Build >= 100 && version.Revision <= 0
            ? new Version(version.Major, version.Minor, version.Build / 100, version.Build % 100)
            : version;

    internal static void Write(string path, string name, Version packVersion, Version gameVersion, string versionStr,
        bool isGdk, string instanceDirectory, string loader, IReadOnlyList<BedrockAddonEntry> addons,
        string? iconPath = null)
    {
        path = Path.GetFullPath(path);
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dllMods = new JsonObject();
        var llMods = new JsonObject();
        // 先验证再创建临时包，避免图片有误时留下可供下载的不完整产物。
        if (iconPath is not null) BedrockInstanceIcon.Validate(iconPath);

        if (isGdk)
        {
            var mods = ModBedrockManagedMods.Scan(instanceDirectory);
            foreach (var mod in mods.Where(mod => mod.IsEnabled && !mod.IsRequired))
            {
                var fileName = Path.GetFileName(mod.Path);
                if (mod.Kind == BedrockManagedModKind.DllFile)
                {
                    if (mod.RootName == ModBedrockMods.PreloadFolderName ||
                        mod.RootName == ModBedrockMods.ModsFolderName && loader == ModBedrockLoader.LeviLamina)
                        AddDll(mod.Path, "preload");
                }
                else if (loader == ModBedrockLoader.LeviLamina &&
                         mod.RootName == ModBedrockMods.ModsFolderName &&
                         !BedrockFileSystem.IsReparsePoint(mod.Path) &&
                         File.Exists(Path.Combine(mod.Path, "manifest.json")))
                {
                    llMods.Add(fileName, new JsonObject { ["name"] = fileName });
                    AddDirectory(mod.Path, $"mods/ll.mods/{fileName}");
                }
            }

            var hotInject = Path.Combine(instanceDirectory, HotInjectDirectory);
            if (Directory.Exists(hotInject) && !BedrockFileSystem.IsReparsePoint(hotInject))
            {
                foreach (var file in Directory.EnumerateFiles(hotInject, "*.dll")) AddDll(file, "hotInject");
            }

            // 由导入器安装匹配游戏版本的 LeviLamina，避免把本机加载器当作普通模组分发。
            if (loader == ModBedrockLoader.LeviLamina)
                llMods.Add("github.com/LiteLDev/LeviLamina", new JsonObject { ["name"] = "LeviLamina" });
        }

        foreach (var addon in addons.Where(addon => addon.IsEnabled))
        {
            var folder = addon.Kind == BedrockAddonKind.Resource ? "resource_packs" : "behavior_packs";
            if (addon.IsDevelopment) folder = "development_" + folder;
            AddDirectory(addon.Directory, $"packs/{folder}/{Path.GetFileName(addon.Directory)}");
        }

        var metadata = new
        {
            packVersion = 2,
            name,
            description = "",
            author = Array.Empty<object>(),
            version = Parts(packVersion),
            mostAllowLicence = false,
            versionInfo = new
            {
                buildType = isGdk ? "GDK" : "UWP",
                version = Parts(gameVersion),
                versionStr
            }
        };

        // 完成压缩后才替换目标文件，读取素材失败时仍保留用户已有的整合包。
        var temporaryPath = Path.Combine(Path.GetDirectoryName(path)!, ".pcl-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                using (var manifest = archive.CreateEntry("pack.json").Open())
                    JsonSerializer.Serialize(manifest, metadata);
                if (iconPath is not null)
                    archive.CreateEntryFromFile(iconPath, BedrockInstanceIcon.FileName, CompressionLevel.Optimal);
                if (llMods.Count != 0 || dllMods.Count != 0)
                {
                    using var manifest = archive.CreateEntry("mods/manifest.json").Open();
                    JsonSerializer.Serialize(manifest, new JsonObject { ["ll.mods"] = llMods, ["dll.mods"] = dllMods });
                }
                foreach (var (entry, source) in sources)
                    archive.CreateEntryFromFile(source, entry, CompressionLevel.Optimal);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }

        void AddDll(string file, string type)
        {
            if (BedrockFileSystem.IsReparsePoint(file)) return;
            var fileName = Path.GetFileName(file);
            AddSource(file, $"mods/dll.mods/{fileName}");
            dllMods.Add(fileName, new JsonObject { ["file"] = fileName, ["type"] = type, ["delay"] = 0 });
        }

        void AddDirectory(string directory, string entryRoot)
        {
            if (BedrockFileSystem.IsReparsePoint(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         AttributesToSkip = FileAttributes.ReparsePoint
                     }))
                AddSource(file, $"{entryRoot}/{Path.GetRelativePath(directory, file).Replace('\\', '/')}");
        }

        void AddSource(string file, string entry)
        {
            if (Path.GetFullPath(file).Equals(path, StringComparison.OrdinalIgnoreCase)) return;
            if (!sources.TryAdd(entry, file))
                throw new InvalidDataException(Lang.Text("Bedrock.InstanceExport.DuplicateEntry", entry));
        }
    }

    private static int[] Parts(Version version) => version.Revision >= 0
        ? [version.Major, version.Minor, version.Build, version.Revision]
        : [version.Major, version.Minor, Math.Max(0, version.Build)];
}
