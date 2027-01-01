using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using PCL.Core.App.Localization;

namespace PCL;

internal static partial class ModBedrockLeviLamina
{
    /// <summary>已下载到缓存目录的单个 LeviLamina 安装包及其释放位置。</summary>
    internal sealed record LeviLaminaArchive(string Label, string ArchivePath, bool IsDirectory, string EntryOrPrefix,
        string TargetPath, string? PackageVersion = null);

    /// <summary>下载完成、等待释放到游戏目录的 LeviLamina 安装包集合。</summary>
    internal sealed record LeviLaminaPackageSet(string Version, IReadOnlyList<LeviLaminaArchive> Archives,
        string? PreLoaderVersion = null);

    private static string GetMarkerPath(string gameDirectory) => Path.Combine(gameDirectory, ".pcl-levilamina.json");

    private static string PreLoaderDescriptor(string? version)
    {
        var descriptor = new JsonObject
        {
            ["name"] = "PreLoader",
            ["entry"] = "PreLoader.dll",
            ["type"] = "preloader-bootstrap"
        };
        if (!string.IsNullOrWhiteSpace(version)) descriptor["version"] = version;
        return descriptor.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static InvalidDataException MissingFile(string name) =>
        new(Lang.Text("Bedrock.Loader.LeviLamina.Incomplete", name));

    internal static void InstallPackages(string gameDirectory, LeviLaminaPackageSet packages, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        gameDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameDirectory));
        var work = BedrockFileSystem.GetChildPath(gameDirectory, $".pcl-levilamina-{Guid.NewGuid():N}");
        var staging = Path.Combine(work, "new");
        var backup = Path.Combine(work, "old");
        var changes = new Stack<(string Target, string? Original)>();
        var created = new Stack<string>();
        var keepBackup = false;
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var archive in packages.Archives)
            {
                token.ThrowIfCancellationRequested();
                var target = BedrockFileSystem.GetChildPath(staging, archive.TargetPath);
                using var zip = ZipFile.OpenRead(archive.ArchivePath);
                if (archive.IsDirectory) ExtractZipDirectory(zip, archive.EntryOrPrefix, target, token);
                else ExtractZipFile(zip, archive.EntryOrPrefix, target);
            }

            // 旧实例里的同名文件不能用来证明新包完整。
            foreach (var name in new[] { "LeviLamina", "PreLoader" })
            {
                if (!File.Exists(Path.Combine(staging, "mods", name, name + ".dll")))
                    throw MissingFile(name + ".dll");
            }

            File.WriteAllText(Path.Combine(staging, "mods", "PreLoader", "bloader.json"),
                PreLoaderDescriptor(packages.PreLoaderVersion));
            var marker = new JsonObject { ["version"] = packages.Version };
            if (!string.IsNullOrWhiteSpace(packages.PreLoaderVersion))
                marker["preloaderVersion"] = packages.PreLoaderVersion;

            // 只覆盖本次包内文件，保留用户自己的模组和配置。版本标记必须最后落位。
            var files = Directory.GetFiles(staging, "*", SearchOption.AllDirectories);
            var markerPath = GetMarkerPath(staging);
            File.WriteAllText(markerPath, marker.ToJsonString());
            foreach (var source in files.Append(markerPath))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(staging, source);
                var target = BedrockFileSystem.GetChildPath(gameDirectory, relative);
                var parent = Path.GetDirectoryName(target)!;
                if (!Directory.Exists(parent))
                {
                    CreateParents(gameDirectory, parent, created);
                }

                if (File.Exists(target))
                {
                    var original = Path.Combine(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                    File.Move(target, original);
                    // 即使下一次移动失败，也要能找回刚移走的原件。
                    changes.Push((target, original));
                    File.Move(source, target);
                }
                else
                {
                    File.Move(source, target);
                    changes.Push((target, null));
                }
            }
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            // 取消时也必须完成回滚，单个文件恢复失败不能阻止其他文件恢复。
            var failures = new List<Exception>();
            foreach (var (target, original) in changes)
            {
                try
                {
                    BedrockFileSystem.EnsureNoReparsePoints(gameDirectory, target);
                    if (original is null) File.Delete(target);
                    else File.Move(original, target, true);
                }
                catch (Exception ex) { failures.Add(ex); }
            }
            foreach (var dir in created)
            {
                try { Directory.Delete(dir); }
                catch (IOException) { /* 其他进程已向目录写入文件时保留目录。 */ }
                catch (UnauthorizedAccessException ex) { failures.Add(ex); }
            }
            if (failures.Count == 0) throw;
            keepBackup = true;
            failures.Insert(0, error);
            throw new AggregateException(Lang.Text("Bedrock.Loader.LeviLamina.Rollback", work), failures);
        }
        finally
        {
            if (!keepBackup && Directory.Exists(work))
            {
                try { Directory.Delete(work, true); }
                catch (Exception ex) { ModBase.Log(ex, $"[Bedrock] 清理 LeviLamina 暂存目录失败：{work}", ModBase.LogLevel.Debug); }
            }
        }
    }

    private static void CreateParents(string root, string directory, Stack<string> created)
    {
        if (directory == root || Directory.Exists(directory)) return;
        CreateParents(root, Path.GetDirectoryName(directory)!, created);
        Directory.CreateDirectory(directory);
        created.Push(directory);
    }

    private static void ExtractZipFile(ZipArchive archive, string entryName, string destinationPath)
    {
        var entry = archive.GetEntry(entryName)
                    ?? throw MissingFile(entryName);
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        entry.ExtractToFile(destinationPath, true);
    }

    private static void ExtractZipDirectory(ZipArchive archive, string prefix, string destinationDirectory,
        CancellationToken token)
    {
        var root = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(root);
        var extracted = 0;
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.FullName.EndsWith('/')) continue;
            token.ThrowIfCancellationRequested();

            var relative = entry.FullName[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            var target = BedrockFileSystem.GetChildPath(root, relative);

            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            entry.ExtractToFile(target, true);
            extracted++;
        }

        if (extracted == 0)
            throw MissingFile(prefix);
    }
}
