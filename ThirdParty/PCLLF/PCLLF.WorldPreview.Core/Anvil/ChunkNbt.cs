// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Buffers.Binary;
using System.Text;
namespace PCLLF.WorldPreview.Core;

/// <summary>Forward-only NBT reader. Array views are valid until the region buffer is returned.</summary>
internal ref struct ChunkNbt(ReadOnlyMemory<byte> input, CancellationToken token)
{
    int position;
    int remainingTags = 250_000;
    readonly ReadOnlyMemory<byte> data = input;
    readonly CancellationToken ct = token;
    public int Byte()
    {
        if (position >= data.Length) throw new InvalidDataException();
        return data.Span[position++];
    }
    public int Int() => BinaryPrimitives.ReadInt32BigEndian(Take(4).Span);
    ReadOnlyMemory<byte> Take(int n)
    {
        if ((uint)n > (uint)(data.Length - position)) throw new InvalidDataException();
        var bytes = data.Slice(position, n);
        position += n;
        return bytes;
    }
    public ReadOnlySpan<byte> StringBytes() => Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2).Span)).Span;
    public string Text() => Encoding.UTF8.GetString(StringBytes());
    public int Count(int max)
    {
        int n = Int();
        if ((uint)n > (uint)max) throw new InvalidDataException();
        return n;
    }
    public ReadOnlyMemory<byte> Array(int stride, int max) => Take(checked(Count(max) * stride));
    public bool Next(out int type, out ReadOnlySpan<byte> name)
    {
        if (--remainingTags < 0) throw new InvalidDataException();
        if ((remainingTags & 255) == 0) ct.ThrowIfCancellationRequested();
        type = Byte();
        name = type != 0 ? StringBytes() : default;
        return type != 0;
    }

    public void Skip(int type, int depth = 0)
    {
        if (depth > 48) throw new InvalidDataException();
        switch (type)
        {
            case 1: case 2: Take(type); break;
            case 3: case 5: Take(4); break;
            case 4: case 6: Take(8); break;
            case 7:
            case 11:
            case 12:
                Array(type == 7 ? 1 : type == 11 ? 4 : 8, data.Length);
                break;
            case 8: StringBytes(); break;
            case 9:
                int element = Byte(), count = Count(250_000);
                int width = element switch { 1 => 1, 2 => 2, 3 or 5 => 4, 4 or 6 => 8, _ => 0 };
                if (width != 0) { Take(count * width); break; }
                remainingTags -= count;
                if (remainingTags < 0) throw new InvalidDataException();
                for (int i = 0; i < count; i++) Skip(element, depth + 1);
                break;
            case 10:
                while (Next(out int child, out _)) Skip(child, depth + 1);
                break;
            default: throw new InvalidDataException();
        }
    }
}
