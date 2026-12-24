// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace PCLLF.WorldPreview.Core;

// All handles are read-only and shared with the game, including external .mcc files.
internal sealed class AnvilRegionReader : IDisposable
{
    internal const int Limit = 8 * 1024 * 1024;
    readonly FileStream file;
    readonly byte[] header = new byte[8192];
    readonly string directory;
    readonly long writeTime;
    public AnvilRegionReader(string directory, int rx, int rz)
    {
        this.directory = directory;
        string path = Path.Combine(directory, $"r.{rx}.{rz}.mca");
        writeTime = File.GetLastWriteTimeUtc(path).Ticks;
        file = Open(path);
        try { file.ReadExactly(header); }
        catch { file.Dispose(); throw; }
    }
    static FileStream Open(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        return new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
    }
    public void Dispose() => file.Dispose();
    static int Offset(ChunkKey key) => 4 * ((key.ChunkX & 31) + (key.ChunkZ & 31) * 32);
    uint Location(ChunkKey key) => BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(Offset(key)));
    public ulong Stamp(ChunkKey key)
    {
        uint loc = Location(key);
        if (loc == 0) return 0;
        uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4096 + Offset(key)));
        // Editors and very old worlds sometimes leave the chunk clock zero.
        if (timestamp == 0) timestamp = (uint)(writeTime ^ (writeTime >> 32));
        return ((ulong)timestamp << 32) | loc;
    }
    public ChunkColumnData? Read(ChunkKey key, CancellationToken ct, int? ceiling = null)
    {
        ct.ThrowIfCancellationRequested();
        uint loc = Location(key);
        if (loc == 0) return null;
        long offset = (loc >> 8) * 4096L;
        if (offset < 8192 || offset + 5 > file.Length) throw new InvalidDataException();
        file.Position = offset;
        Span<byte> prefix = stackalloc byte[5];
        file.ReadExactly(prefix);
        int size = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (size < 1 || size + 4L > (loc & 255) * 4096L || offset + 4 + size > file.Length) throw new InvalidDataException();
        using var external = (prefix[4] & 128) != 0 ? Open(Path.Combine(directory, $"c.{key.ChunkX}.{key.ChunkZ}.mcc")) : null;
        if (external?.Length > Limit) throw new InvalidDataException();
        int n = external == null ? size - 1 : (int)external.Length;
        var bytes = ArrayPool<byte>.Shared.Rent(n);
        try
        {
            (external ?? file).ReadExactly(bytes.AsSpan(0, n));
            var result = Decode(key, bytes, n, prefix[4] & 127, ct, ceiling);
            // Do not cache data under the wrong location when an Anvil writer moved this chunk.
            Span<byte> current = stackalloc byte[4];
            if (RandomAccess.Read(file.SafeFileHandle, current, Offset(key)) != 4 ||
               BinaryPrimitives.ReadUInt32BigEndian(current) != loc) throw new InvalidDataException();
            return result;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    internal static ChunkColumnData? Decode(ChunkKey key, byte[] bytes, int n, int codec, CancellationToken ct, int? ceiling = null)
    {
        if (n > Limit || n < 0 || n > bytes.Length) throw new InvalidDataException();
        if (codec == 3) return ChunkDecoder.Parse(key, bytes.AsMemory(0, n), ct, ceiling);
        if (codec == 4) return ChunkDecoder.Parse(key, Lz4BlockDecoder.Decode(bytes.AsSpan(0, n), Limit, ct), ct, ceiling);
        using var input = new MemoryStream(bytes, 0, n, false);
        using Stream unpack = codec switch
        {
            1 => new GZipStream(input, CompressionMode.Decompress),
            2 => new ZLibStream(input, CompressionMode.Decompress),
            _ => throw new InvalidDataException()
        };
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int end = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (end == buffer.Length)
                {
                    if (end >= Limit) throw new InvalidDataException();
                    var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.CopyTo(bigger, 0);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
                int count = unpack.Read(buffer.AsSpan(end));
                if (count == 0) break;
                end += count;
            }
            return ChunkDecoder.Parse(key, buffer.AsMemory(0, end), ct, ceiling);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
