// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCLLF.WorldPreview.Core;

public sealed record WorldPin(string Source, WorldDimension Dimension, int X, int Y, int Z, string Note);
public sealed class WorldPinStore(string? filename = null)
{
    static readonly Lock Gate = new();
    readonly string path = filename ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PCL Symbio Edition", "WorldPreview", "pins.json");
    public static string SourceKey(string sourceId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)));
    List<WorldPin> Read()
    {
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("标记文件过大。");
        var items = JsonSerializer.Deserialize<List<WorldPin>>(File.ReadAllBytes(path)) ?? throw new InvalidDataException();
        if (items.Any(p => p == null || p.Note == null || p.Source == null || p.Note.Length > 128 ||
            Math.Abs((long)p.X) > 30000000 || Math.Abs((long)p.Z) > 30000000)) throw new InvalidDataException("标记内容无效。");
        return items;
    }
    public IReadOnlyList<WorldPin> Load(string id)
    {
        lock (Gate) return Read().Where(p => p.Source == id).ToArray();
    }
    public void Save(WorldPin point, bool remove = false)
    {
        lock (Gate)
        {
            var all = Read();
            all.RemoveAll(p => p.Source == point.Source && p.Dimension == point.Dimension && p.X == point.X && p.Y == point.Y && p.Z == point.Z);
            if (!remove)
            {
                if (all.Count >= 8000) throw new InvalidOperationException("标记数量已达上限。");
                if (point.Note.Length > 128 || Math.Abs((long)point.X) > 30000000 || Math.Abs((long)point.Z) > 30000000)
                    throw new ArgumentOutOfRangeException(nameof(point));
                all.Add(point);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(all);
                if (payload.Length > 4 * 1024 * 1024) throw new InvalidDataException("标记文件已满。");
                File.WriteAllBytes(temp, payload);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
    }
}
