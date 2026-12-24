// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
namespace PCLLF.WorldPreview.Core;

/// <summary>Cache only the natural surface. Slices must not replace the far view or the next opening.</summary>
internal sealed class RegionSurfaceCache : IDisposable
{
    const int HeaderLength = 16 + 1024 * 16;
    const int RecordSize = 256 * (4 + 4 + 2);
    const int Version = 4;
    readonly FileStream stream;
    readonly byte[] header = new byte[HeaderLength];
    readonly byte[] block = new byte[RecordSize];
    static ReadOnlySpan<byte> Magic => "LFMC"u8;
    public static string WorldFolder(string save)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(save)).ToUpperInvariant())));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PCL Symbio Edition", "WorldPreviewCache", "saves", key);
    }
    public static RegionSurfaceCache? TryOpen(string folder, WorldDimension dim, int x, int z, int surface)
    {
        try
        {
            string path = Path.Combine(folder, ((int)dim).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            return new(Path.Combine(path, $"r.{x}.{z}.tilecache"), surface);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }
    RegionSurfaceCache(string path, int surface)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        stream = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
        try
        {
            if (stream.Length >= HeaderLength) stream.ReadExactly(header);
            if (!header.AsSpan(0, 4).SequenceEqual(Magic) || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4)) != Version ||
                BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8)) != surface)
            {
                Array.Clear(header);
                Magic.CopyTo(header);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), Version);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), surface);
                RandomAccess.Write(stream.SafeFileHandle, header, 0);
            }
        }
        catch { stream.Dispose(); throw; }
    }
    public void Dispose() => stream.Dispose();

    static ulong Checksum(ReadOnlySpan<byte> bytes, ulong stamp)
    {
        ulong h = stamp ^ 0xcbf29ce484222325UL;
        foreach (ulong value in MemoryMarshal.Cast<byte, ulong>(bytes)) h = unchecked((h ^ value) * 0x100000001b3UL);
        return h;
    }
    static int Index(ChunkKey key) => (key.ChunkZ & 31) * 32 + (key.ChunkX & 31);
    public bool TryGet(ChunkKey key, ulong stamp, SurfaceSamples target)
    {
        int i = Index(key);
        var entry = header.AsSpan(16 + 16 * i, 16);
        if (stamp == 0 || BinaryPrimitives.ReadUInt64LittleEndian(entry) != stamp) return false;
        try
        {
            if (RandomAccess.Read(stream.SafeFileHandle, block, HeaderLength + i * RecordSize) != block.Length ||
               Checksum(block, stamp) != BinaryPrimitives.ReadUInt64LittleEndian(entry[8..])) return false;
            block.AsSpan().CopyTo(target.Buffer);
            return true;
        }
        catch (IOException) { return false; }
    }
    public void Store(ChunkKey key, ulong stamp, SurfaceSamples samples)
    {
        int index = Index(key);
        Span<byte> entry = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(entry, stamp);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], Checksum(samples.Buffer, stamp));
        try
        {
            RandomAccess.Write(stream.SafeFileHandle, samples.Buffer, HeaderLength + index * RecordSize);
            RandomAccess.Write(stream.SafeFileHandle, entry, 16 + 16 * index);
        }
        catch (IOException) { /* A full cache volume must not prevent reading the world. */ }
    }
}

internal sealed class SurfaceSamples
{
    public byte[] Buffer { get; } = new byte[2560];
    public Span<int> Colors => MemoryMarshal.Cast<byte, int>(Buffer.AsSpan(0, 1024));
    public Span<int> Biomes => MemoryMarshal.Cast<byte, int>(Buffer.AsSpan(1024, 1024));
    public Span<short> Heights => MemoryMarshal.Cast<byte, short>(Buffer.AsSpan(2048, 512));
    public void Fill(ChunkColumnData col, int ceiling)
    {
        for (int i = 0; i < 256; i++)
        {
            int x = i & 15, z = i >> 4;
            var (block, y, water) = col.Top(x, z, ceiling);
            var biome = col.BiomeAt(x, block.Air ? ceiling : y, z);
            Colors[i] = block.Air ? 0 : SaveWorldSource.Color(block, water) | unchecked((int)0xff000000);
            Biomes[i] = BiomeKey.Of(biome);
            Heights[i] = block.Air ? short.MinValue : (short)y;
        }
    }
}
