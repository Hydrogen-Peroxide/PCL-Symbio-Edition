using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace PCL;

public sealed record BedrockAddonCatalogResult(
    int Downloaded,
    int Failed,
    IReadOnlyList<string> ManualRequired);

/// <summary>
///     按 manifest 依赖的名称搜索 CurseForge，并用依赖 UUID 校验下载结果。
/// </summary>
public static class ModBedrockAddonCatalog
{
    public static async Task<BedrockAddonCatalogResult> InstallDependenciesAsync(
        IEnumerable<BedrockAddonDependency> dependencies, Action<string>? onProgress = null)
    {
        var downloaded = 0;
        var unresolved = new List<string>();
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = dependencies
            .Where(dependency => !string.IsNullOrWhiteSpace(dependency.Uuid))
            .GroupBy(dependency => dependency.Uuid, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        var tempRoot = Path.Combine(Path.GetTempPath(), "PCL-Bedrock-Dependencies", Guid.NewGuid().ToString("N"));

        try
        {
            for (var round = 0; round < 8; round++)
            {
                var batch = pending.Where(dependency => attempted.Add(dependency.Uuid)).ToList();
                if (batch.Count == 0) break;

                var completed = 0;
                foreach (var dependency in batch)
                {
                    if (string.IsNullOrWhiteSpace(dependency.Name))
                    {
                        unresolved.Add(Describe(dependency));
                        continue;
                    }

                    onProgress?.Invoke(dependency.Name);
                    var target = Path.Combine(tempRoot,
                        $"{SafeFileName(dependency.Name)}-{SafeFileName(dependency.Uuid)}.mcpack");
                    Directory.CreateDirectory(tempRoot);
                    try
                    {
                        if (await TryDownloadAsync(dependency.Name, dependency.Uuid, target).ConfigureAwait(false))
                        {
                            var import = ModBedrockAddons.Import([target]);
                            if (import.Imported > 0)
                            {
                                downloaded++;
                                completed++;
                                continue;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        ModBase.Log($"[Bedrock] 自动安装依赖失败（{dependency.Name}）：{ex.Message}",
                            ModBase.LogLevel.Hint);
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(target)) File.Delete(target);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            ModBase.Log($"[Bedrock] 清理依赖临时文件失败（{target}）：{ex.Message}",
                                ModBase.LogLevel.Debug);
                        }
                    }

                    unresolved.Add(Describe(dependency));
                }

                if (completed == 0) break;
                pending = ModBedrockAddons.GetMissingDependencies()
                    .Where(dependency => !attempted.Contains(dependency.Uuid))
                    .ToList();
                if (pending.Count == 0) break;
            }

            var remaining = pending.Concat(ModBedrockAddons.GetMissingDependencies())
                .Where(dependency => !attempted.Contains(dependency.Uuid))
                .GroupBy(dependency => dependency.Uuid, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First());
            foreach (var dependency in remaining)
                unresolved.Add(Describe(dependency));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
            catch (Exception ex)
            {
                ModBase.Log($"[Bedrock] 清理依赖下载临时目录失败（{tempRoot}）：{ex.Message}",
                    ModBase.LogLevel.Debug);
            }
        }

        var manual = unresolved.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new(downloaded, manual.Count, manual);
    }

    public static async Task<bool> TryDownloadAsync(string name, string uuid, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(uuid)) return false;

        var searchUrl =
            $"https://api.curseforge.com/v1/mods/search?gameId=78022&classId=4984&pageSize=10&searchFilter=" +
            Uri.EscapeDataString(name);
        var response = ModDownload.DlModRequest<JsonObject>(searchUrl);
        var results = response?["data"] as JsonArray;
        if (results is null) return false;
        foreach (var node in results.Take(5).OfType<JsonObject>())
        {
            ModComp.CompProject project;
            try
            {
                project = new(node);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ModBase.Log($"[Bedrock] 解析附加包搜索结果失败：{ex.Message}", ModBase.LogLevel.Debug);
                continue;
            }

            List<ModComp.CompFile> files;
            try
            {
                files = ModComp.CompFilesGet(project.Id, true)
                    .Where(file => file.Available)
                    .Where(file => Path.GetExtension(file.FileName).ToLowerInvariant() is ".mcpack" or ".mcaddon" or ".zip")
                    .OrderByDescending(file => file.ReleaseDate)
                    .Take(2)
                    .ToList();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ModBase.Log($"[Bedrock] 读取附加包文件列表失败（{project.RawName}）：{ex.Message}",
                    ModBase.LogLevel.Hint);
                continue;
            }

            foreach (var file in files)
            {
                var temporary = Path.Combine(Path.GetTempPath(), $"PCL-{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}");
                try
                {
                    var urls = file.DownloadUrls?.Where(url => !string.IsNullOrWhiteSpace(url)).ToList();
                    if (urls is not { Count: > 0 }) continue;
                    await BedrockDownload.DownloadArchiveAsync(urls, temporary,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    if (!ArchiveContainsUuid(temporary, uuid))
                    {
                        ModBase.Log($"[Bedrock] 下载的附加包 UUID 与依赖不匹配（{project.RawName} / {file.FileName}）",
                            ModBase.LogLevel.Hint);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    File.Move(temporary, targetPath, true);
                    return true;
                }
                catch (Exception ex)
                {
                    ModBase.Log($"[Bedrock] 下载附加包依赖失败（{project.RawName} / {file.FileName}）：{ex.Message}",
                        ModBase.LogLevel.Hint);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
        }

        return false;
    }

    public static bool ArchiveContainsUuid(string archivePath, string uuid)
    {
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            return ArchiveContainsUuid(archive, uuid);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                       JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool ArchiveContainsUuid(ZipArchive archive, string uuid)
    {
        foreach (var entry in archive.Entries)
        {
            var extension = Path.GetExtension(entry.FullName).ToLowerInvariant();
            if (entry.FullName.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var reader = new StreamReader(entry.Open());
                    var manifest = JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
                    var headerUuid = (string?)manifest?["header"]?["uuid"];
                    if (string.Equals(headerUuid, uuid, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
                {
                    // 单个清单损坏不代表整个压缩包无效，继续检查下一个。
                }
            }
            else if (extension is ".mcpack" or ".mcaddon" or ".zip")
            {
                try
                {
                    using var nested = new ZipArchive(entry.Open(), ZipArchiveMode.Read, leaveOpen: true);
                    if (ArchiveContainsUuid(nested, uuid)) return true;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
                {
                    // 嵌套包损坏时继续检查同级的其它候选。
                }
            }
        }

        return false;
    }

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        return new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
    }

    private static string Describe(BedrockAddonDependency dependency)
    {
        var name = string.IsNullOrWhiteSpace(dependency.Name) ? dependency.Uuid : dependency.Name;
        return string.IsNullOrWhiteSpace(dependency.Version) ? name : $"{name} ({dependency.Version})";
    }
}
