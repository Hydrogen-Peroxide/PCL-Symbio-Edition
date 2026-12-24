// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Buffers.Binary;
using System.Numerics;
namespace PCLLF.WorldPreview.Core;

// Minecraft's lz4-java block stream, not an LZ4 frame.
internal static class Lz4BlockDecoder
{
    internal static byte[] Decode(ReadOnlySpan<byte> data, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        while (data.Length >= 21)
        {
            ct.ThrowIfCancellationRequested();
            if (!data[..8].SequenceEqual("LZ4Block"u8)) throw new InvalidDataException();
            int mode = data[8] >> 4, max = 1 << ((data[8] & 15) + 10);
            int packed = BinaryPrimitives.ReadInt32LittleEndian(data[9..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data[13..]);
            uint check = BinaryPrimitives.ReadUInt32LittleEndian(data[17..]);
            data = data[21..];
            if (size == 0 && packed == 0 && check == 0) return output.ToArray();
            if (packed <= 0 || packed > data.Length || size <= 0 || size > max || size + output.Length > limit)
                throw new InvalidDataException();
            byte[] buffer = new byte[size];
            if (mode == 1 && size == packed) data[..packed].CopyTo(buffer);
            else if (mode == 2) Unpack(data[..packed], buffer);
            else throw new InvalidDataException();
            var hash = Hash(buffer);
            if (check != hash && check != (hash & 0x0fffffff)) throw new InvalidDataException("LZ4 校验失败");
            output.Write(buffer);
            data = data[packed..];
        }
        throw new InvalidDataException();
    }
    private static int Length(ReadOnlySpan<byte> src, ref int i, int n)
    {
        if (n == 15)
        {
            byte extra;
            do { extra = src[i++]; n = checked(n + extra); } while (extra == 255);
        }
        return n;
    }
    private static void Unpack(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int i = 0, o = 0;
        while (i < src.Length)
        {
            byte token = src[i++];
            int literals = Length(src, ref i, token >> 4);
            src.Slice(i, literals).CopyTo(dst[o..]);
            i += literals; o += literals;
            if (i == src.Length) break;
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(src[i..]); i += 2;
            int count = checked(Length(src, ref i, token & 15) + 4);
            if (offset < 1 || offset > o || count > dst.Length - o) throw new InvalidDataException();
            for (int k = 0; k < count; k++, o++) dst[o] = dst[o - offset];
        }
        if (o != dst.Length) throw new InvalidDataException();
    }
    private static uint Hash(ReadOnlySpan<byte> bytes)
    {
        const uint a = 2654435761, b = 2246822519, c = 3266489917, d = 668265263, e = 374761393, seed = 0x9747b28c;
        static uint Mix(uint v, ReadOnlySpan<byte> part) =>
            BitOperations.RotateLeft(v + BinaryPrimitives.ReadUInt32LittleEndian(part) * b, 13) * a;
        uint h = unchecked(seed + e);
        int i = 0;
        if (bytes.Length >= 16)
        {
            uint x = unchecked(seed + a + b), y = unchecked(seed + b), z = seed, w = unchecked(seed - a);
            for (; i <= bytes.Length - 16; i += 16)
            {
                x = Mix(x, bytes[i..]); y = Mix(y, bytes[(i + 4)..]); z = Mix(z, bytes[(i + 8)..]); w = Mix(w, bytes[(i + 12)..]);
            }
            h = BitOperations.RotateLeft(x, 1) + BitOperations.RotateLeft(y, 7) + BitOperations.RotateLeft(z, 12) + BitOperations.RotateLeft(w, 18);
        }
        h += (uint)bytes.Length;
        for (; i <= bytes.Length - 4; i += 4) h = BitOperations.RotateLeft(h + BinaryPrimitives.ReadUInt32LittleEndian(bytes[i..]) * c, 17) * d;
        for (; i < bytes.Length; i++) h = BitOperations.RotateLeft(h + bytes[i] * e, 11) * a;
        h = (h ^ (h >> 15)) * b; h = (h ^ (h >> 13)) * c;
        return h ^ (h >> 16);
    }
}
