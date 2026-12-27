using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

public sealed record BedrockInstanceExportSummary(
    string Name,
    string Version,
    string GameVersion,
    string Loader,
    int Addons,
    int Plugins);

public sealed record BedrockInstanceExportImportResult(
    int PluginsInstalled,
    int AddonsInstalled,
    int Failed,
    IReadOnlyList<string> MissingDependencies,
    IReadOnlyList<string> ManualRequired);

/// <summary>
///     基岩版轻量实例：只记录插件与附加包的标识，不打包资源本体。
///     导入时按 Lip 包标识安装插件（连带解析其依赖），附加包按名称搜索 CurseForge 并校验 UUID。
/// </summary>
public static class ModBedrockInstanceExport
{
    private const string ManifestEntryName = "pcl-bedrock-instance.json";
    private const int CurrentFormatVersion = 1;
    private const int MaxDependencyRounds = 8;

    public static bool IsExportFile(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.GetEntry(ManifestEntryName) is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static BedrockInstanceExportSummary GetSummary(string path)
    {
        var manifest = ReadManifest(path);
        return new(
            manifest["name"]?.ToString() ?? "",
            manifest["version"]?.ToString() ?? "",
            manifest["gameVersion"]?.ToString() ?? "",
            manifest["loader"]?.ToString() ?? "",
            (manifest["addons"] as JsonArray)?.Count ?? 0,
            (manifest["plugins"] as JsonArray)?.Count ?? 0);
    }

    public static BedrockInstanceExportSummary Create(string zipPath, string name, string packVersion)
    {
        var gameVersion = GetSelectedVersion();
        var installDirectory = GetInstallDirectory(gameVersion);
        var loader = ModBedrockLoader.GetLoader(gameVersion);
        var addons = ModBedrockAddons.Scan();
        var plugins = ModBedrockManagedMods.Scan(installDirectory);

        var addonNodes = new JsonArray();
        foreach (var addon in addons)
        {
            addonNodes.Add(new JsonObject
            {
                ["name"] = addon.Name,
                ["uuid"] = addon.Uuid,
                ["version"] = addon.Version,
                ["kind"] = addon.Kind.ToString(),
                ["enabled"] = addon.IsEnabled
            });
        }

        var pluginNodes = new JsonArray();
        foreach (var plugin in plugins)
        {
            pluginNodes.Add(new JsonObject
            {
                ["name"] = plugin.Name,
                ["packageId"] = plugin.PackageId,
                ["version"] = plugin.Version,
                ["root"] = plugin.RootName,
                ["kind"] = plugin.Kind.ToString(),
                ["enabled"] = plugin.IsEnabled,
                ["required"] = plugin.IsRequired
            });
        }

        var manifest = new JsonObject
        {
            ["formatVersion"] = CurrentFormatVersion,
            ["game"] = "minecraft-bedrock",
            ["name"] = string.IsNullOrWhiteSpace(name) ? Lang.Text("Bedrock.InstanceExport.DefaultName", gameVersion) : name.Trim(),
            ["version"] = string.IsNullOrWhiteSpace(packVersion) ? "1.0.0" : packVersion.Trim(),
            ["gameVersion"] = gameVersion,
            ["loader"] = loader.ToString(),
            ["addons"] = addonNodes,
            ["plugins"] = pluginNodes
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        ModBase.Log($"[Bedrock] 已导出轻量实例（{addons.Count} 个附加包，{plugins.Count} 个插件）：{zipPath}",
            ModBase.LogLevel.Normal);
        return new(
            manifest["name"]!.ToString(),
            manifest["version"]!.ToString(),
            gameVersion,
            loader.ToString(),
            addons.Count,
            plugins.Count);
    }

    public static async Task<BedrockInstanceExportImportResult> ImportAsync(
        string zipPath,
        Action<string>? onProgress = null)
    {
        if (ModBedrockIsolation.IsAnyGameRunning())
            throw new InvalidOperationException(Lang.Text("Bedrock.InstanceExport.GameRunning"));

        var manifest = ReadManifest(zipPath);
        var targetGameVersion = GetSelectedVersion();
        var sourceGameVersion = manifest["gameVersion"]?.ToString();
        if (!string.IsNullOrWhiteSpace(sourceGameVersion) &&
            !string.Equals(sourceGameVersion, targetGameVersion, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Lang.Text("Bedrock.InstanceExport.GameVersionMismatch",
                sourceGameVersion, targetGameVersion));

        var installDirectory = GetInstallDirectory(targetGameVersion);
        var isGdkBuild = ModBedrockGdk.IsGdkBuild(installDirectory);
        var pluginsInstalled = 0;
        var addonsInstalled = 0;
        var failed = 0;
        var manual = new List<string>();

        var pluginNodes = (manifest["plugins"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var manifestLoader = manifest["loader"]?.ToString() ?? "";
        var needsLoader = string.Equals(manifestLoader, nameof(ModBedrockLoader.LeviLamina),
                               StringComparison.OrdinalIgnoreCase) ||
                           pluginNodes.Any(node => ReadBool(node, "required", false));
        if (needsLoader && isGdkBuild)
        {
            onProgress?.Invoke(Lang.Text("Bedrock.Loader.LeviLamina.Preparing"));
            try
            {
                ModBedrockLeviLamina.EnsureInstalled(installDirectory, targetGameVersion);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ModBase.Log(ex, "轻量实例导入时准备 LeviLamina 失败", ModBase.LogLevel.Hint);
            }
        }

        List<ModBedrockLipRegistry.LipPackage>? packages = null;
        if (pluginNodes.Any(node => !ReadBool(node, "required", false)))
        {
            try
            {
                packages = ModBedrockLipRegistry.GetAll();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ModBase.Log(ex, "轻量实例导入时读取 Lip 注册表失败", ModBase.LogLevel.Hint);
            }
        }

        foreach (var node in pluginNodes)
        {
            var name = node["name"]?.ToString()?.Trim();
            var packageId = node["packageId"]?.ToString()?.Trim();
            var displayName = string.IsNullOrWhiteSpace(name)
                ? string.IsNullOrWhiteSpace(packageId) ? packageId ?? "" : packageId!
                : name!;
            if (ReadBool(node, "required", false) || IsLeviLaminaCore(packageId))
                continue;

            if (!isGdkBuild)
            {
                failed++;
                manual.Add(Lang.Text("Bedrock.InstanceExport.PluginNotSupported", displayName));
                continue;
            }
            if (string.IsNullOrWhiteSpace(packageId))
            {
                failed++;
                manual.Add(Lang.Text("Bedrock.InstanceExport.PluginNotIdentified", displayName));
                continue;
            }

            var normalizedId = ModBedrockLipRegistry.NormalizePackageId(packageId);
            var package = packages?.FirstOrDefault(item =>
                string.Equals(ModBedrockLipRegistry.NormalizePackageId(item.Id), normalizedId,
                    StringComparison.OrdinalIgnoreCase));
            if (package is null)
            {
                failed++;
                manual.Add(Lang.Text("Bedrock.InstanceExport.PluginNotFound", displayName));
                continue;
            }

            onProgress?.Invoke(package.Name);
            try
            {
                ModBedrockLipRegistry.Install(package, installDirectory, targetGameVersion);
                pluginsInstalled++;
                if (!ReadBool(node, "enabled", true))
                {
                    var installed = ModBedrockManagedMods.Scan(installDirectory)
                        .FirstOrDefault(mod => string.Equals(
                            mod.PackageId is null ? null : ModBedrockLipRegistry.NormalizePackageId(mod.PackageId),
                            normalizedId, StringComparison.OrdinalIgnoreCase));
                    if (installed is { IsRequired: false })
                        ModBedrockManagedMods.SetEnabled(installed, false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failed++;
                manual.Add(Lang.Text("Bedrock.InstanceExport.PluginNotFound", displayName));
                ModBase.Log($"[Bedrock] 轻量实例导入插件失败（{packageId}）：{ex.Message}", ModBase.LogLevel.Hint);
            }
        }

        var addonNodes = (manifest["addons"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        foreach (var node in addonNodes)
        {
            var name = node["name"]?.ToString()?.Trim();
            var uuid = node["uuid"]?.ToString()?.Trim();
            var enabled = ReadBool(node, "enabled", true);
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(uuid))
            {
                failed++;
                manual.Add(Lang.Text("Bedrock.InstanceExport.AddonNotFound", name ?? uuid ?? "?"));
                continue;
            }

            try
            {
                var existing = ModBedrockAddons.Scan().FirstOrDefault(addon =>
                    string.Equals(addon.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    onProgress?.Invoke(name);
#if !LEGACY_LAUNCHER
                    var temporary = Path.Combine(Path.GetTempPath(), $"PCL-{Guid.NewGuid():N}.mcpack");
                    try
                    {
                        if (!await ModBedrockAddonCatalog.TryDownloadAsync(name, uuid, temporary).ConfigureAwait(false))
                        {
                            failed++;
                            manual.Add(Lang.Text("Bedrock.InstanceExport.AddonNotFound", name));
                            continue;
                        }

                        var import = ModBedrockAddons.Import([temporary]);
                        if (import.Imported == 0)
                        {
                            failed++;
                            manual.Add(Lang.Text("Bedrock.InstanceExport.AddonNotFound", name));
                            continue;
                        }

                        addonsInstalled += import.Imported;
                        existing = ModBedrockAddons.Scan().FirstOrDefault(addon =>
                            string.Equals(addon.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
                    }
                    finally
                    {
                        if (File.Exists(temporary)) File.Delete(temporary);
                    }
#else
                    failed++;
                    manual.Add(Lang.Text("Bedrock.InstanceExport.AddonNotFound", name));
                    continue;
#endif
                }
                else
                {
                    addonsInstalled++;
                }

                if (existing is not null && existing.IsEnabled != enabled)
                    ModBedrockAddons.SetEnabled(existing, enabled);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failed++;
                manual.Add(Lang.Text("Bedrock.InstanceExport.AddonNotFound", name));
                ModBase.Log($"[Bedrock] 轻量实例导入附加包失败（{name}）：{ex.Message}", ModBase.LogLevel.Hint);
            }
        }

        // 先补直接缺失的依赖；新导入的依赖包可能还有下一层依赖，最多追几轮避免死循环。
        // 经典界面不接入 ModBedrockAddonCatalog（耦合主程序的 ModDownload），缺失的依赖由导入服务提示手动处理。
#if !LEGACY_LAUNCHER
        var attemptedDependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var round = 0; round < MaxDependencyRounds; round++)
        {
            var missing = ModBedrockAddons.GetMissingDependencies()
                .Where(dependency => !attemptedDependencies.Contains(dependency.Uuid))
                .ToList();
            if (missing.Count == 0) break;
            foreach (var dependency in missing) attemptedDependencies.Add(dependency.Uuid);

            var dependencyResult = await ModBedrockAddonCatalog.InstallDependenciesAsync(missing,
                    name => onProgress?.Invoke(name))
                .ConfigureAwait(false);
            addonsInstalled += dependencyResult.Downloaded;
            failed += dependencyResult.Failed;
            manual.AddRange(dependencyResult.ManualRequired);
            if (dependencyResult.Downloaded == 0) break;
        }
#endif

        var unresolved = manual.Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new(pluginsInstalled, addonsInstalled, failed, unresolved, unresolved);
    }

    private static bool IsLeviLaminaCore(string? packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return false;
        var normalized = ModBedrockLipRegistry.NormalizePackageId(packageId);
        return normalized.EndsWith("/LeviLamina", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("/LeviLamina.Cpp", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("github.com/LiteLDev/LeviLamina", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadBool(JsonObject node, string key, bool fallback)
    {
        var value = node[key];
        if (value is null) return fallback;
        if (value is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out var boolValue)) return boolValue;
        return bool.TryParse(value.ToString(), out var parsed) ? parsed : fallback;
    }

    private static JsonObject ReadManifest(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry(ManifestEntryName);
        if (entry is null) throw new InvalidDataException(Lang.Text("Bedrock.InstanceExport.InvalidManifest"));

        using var reader = new StreamReader(entry.Open());
        var manifest = JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
        if (manifest is null ||
            manifest["formatVersion"]?.GetValue<int?>() is not CurrentFormatVersion ||
            !string.Equals(manifest["game"]?.ToString(), "minecraft-bedrock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Lang.Text("Bedrock.InstanceExport.InvalidManifest"));
        return manifest;
    }

    private static string GetSelectedVersion()
    {
        var version = Config.Launch.BedrockSelectedVersion;
        if (string.IsNullOrWhiteSpace(version)) version = ModBedrockInstance.SelectedVersionId;
        return string.IsNullOrWhiteSpace(version)
            ? throw new InvalidOperationException(Lang.Text("Bedrock.InstanceExport.NoVersion"))
            : version;
    }

    private static string GetInstallDirectory(string version)
    {
        return ModBedrockInstance.GetInstanceFolder(ModBedrockInstance.VersionsDirectory, version);
    }
}
