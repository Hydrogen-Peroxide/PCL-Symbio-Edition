// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace PCLLF.WorldPreview.Core.Worker;

/// <summary>Only registry data and structures from opted-in packs are staged. Code, functions,
/// scripts and launch arguments from an instance are not executed during automatic world previews.</summary>
public sealed class WorldDataPack
{
    const int MaxBytes = 64 * 1024 * 1024;
    readonly string path;
    readonly bool directory;
    public string Fingerprint { get; }
    public string Name => Path.GetFileName(path);
    WorldDataPack(string path, string hash, bool directory = false) { this.path = path; Fingerprint = hash; this.directory = directory; }
    public static WorldDataPack? Inspect(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(file) || !Path.Exists(file) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return null;
        if (Directory.Exists(file))
        {
            if (!File.Exists(Path.Combine(file, "pack.mcmeta"))) return null;
            string? hash = Folder(file, null, ct);
            return hash == null ? null : new(file, hash, true);
        }
        if (new FileInfo(file).Length > 512L * 1024 * 1024) return null;
        using var input = File.OpenRead(file);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, true);
        if (archive.Entries.Count > 100000 || !archive.Entries.Any(e => Allowed(e.FullName) && Terrain(e.FullName))) return null;
        input.Position = 0;
        return new(file, Convert.ToHexString(SHA256.HashData(input)));
    }
    static bool Terrain(string name) => name.Contains("/worldgen/", StringComparison.Ordinal) || name.Contains("/dimension", StringComparison.Ordinal);
    static bool Allowed(string item)
    {
        if (item == "pack.mcmeta") return true;
        if (!item.StartsWith("data/", StringComparison.Ordinal) || item.Contains("..", StringComparison.Ordinal) ||
            item.Length > 1024 || item.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '_' or '-' or '.'))) return false;
        if (item.EndsWith(".nbt", StringComparison.Ordinal)) return item.Contains("/structure/", StringComparison.Ordinal) || item.Contains("/structures/", StringComparison.Ordinal);
        return item.EndsWith(".json", StringComparison.Ordinal) && (Terrain(item) || item.Contains("/tags/", StringComparison.Ordinal));
    }
    static string? Folder(string folder, ZipArchive? target, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 24,
            IgnoreInaccessible = false
        };
        var files = Directory.EnumerateFiles(folder, "*", options).Take(100001).Select(file =>
            (File: file, Id: Path.GetRelativePath(folder, file).Replace('\\', '/'))).Where(f => Allowed(f.Id)).OrderBy(f => f.Id, StringComparer.Ordinal).ToArray();
        if (files.Length > 100000 || !files.Any(f => Terrain(f.Id))) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int n = 0;
        foreach (var (file, id) in files)
        {
            ct.ThrowIfCancellationRequested();
            using var input = File.OpenRead(file);
            if (input.Length > MaxBytes - n) throw new InvalidDataException();
            byte[] data = new byte[input.Length];
            input.ReadExactly(data); n += data.Length;
            hash.AppendData(Encoding.UTF8.GetBytes(id));
            hash.AppendData(SHA256.HashData(data));
            if (target == null) continue;
            using var output = target.CreateEntry(id, CompressionLevel.Fastest).Open();
            output.Write(data);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    internal void Stage(string scratch, int index, int format, CancellationToken ct)
    {
        var folder = Path.Combine(scratch, "preview", "datapacks");
        Directory.CreateDirectory(folder);
        using var target = ZipFile.Open(Path.Combine(folder, $"terrain-{index:00}.zip"), ZipArchiveMode.Create);
        if (directory)
        {
            if (Folder(path, target, ct) != Fingerprint) throw new InvalidDataException("数据包已更新。");
            return;
        }
        using var stream = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(stream)) != Fingerprint) throw new InvalidDataException("数据包已更新。");
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.GetEntry("pack.mcmeta") == null)
        {
            // Fabric mods can publish data resources without a standalone pack manifest.
            using var file = target.CreateEntry("pack.mcmeta").Open();
            JsonSerializer.Serialize(file, new
            {
                pack = new
                {
                    pack_format = format,
                    min_format = format,
                    max_format = format,
                    description = "PCLLF preview data"
                }
            });
        }
        byte[] buffer = new byte[32768];
        int bytes = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!Allowed(entry.FullName)) continue;
            if (entry.Length > MaxBytes) throw new InvalidDataException();
            using var input = entry.Open();
            using var output = target.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();
            int n;
            while ((n = input.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                bytes += n;
                if (bytes > MaxBytes) throw new InvalidDataException("世界生成数据包超过读取限制。");
                output.Write(buffer, 0, n);
            }
        }
    }
}
