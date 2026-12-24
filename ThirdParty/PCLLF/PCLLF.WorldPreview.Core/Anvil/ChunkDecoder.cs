// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
namespace PCLLF.WorldPreview.Core;

// DataVersion and Heightmaps can follow the sections. Record bounded slices as we advance the
// cursor; never materialize entities, ticks, or a second NBT object tree.
internal sealed class ChunkDecoder
{
    sealed class RawSection
    {
        internal int Y = int.MinValue;
        internal bool Modern;
        internal WorldBlock[] Palette = [];
        internal string[] Biomes = [];
        internal ReadOnlyMemory<byte> Blocks, Cells, Legacy, Meta, Add, SkyLight, BlockLight;
    }
    readonly List<RawSection> sections = [];
    ReadOnlyMemory<byte> surface, floor;
    string[]? legacyBiomes;
    int version;
    int? baseY;
    bool ungenerated;

    internal static ChunkColumnData? Parse(ChunkKey key, ReadOnlyMemory<byte> data, CancellationToken ct,
        int? surfaceCeiling = null)
    {
        var reader = new ChunkNbt(data, ct);
        if (reader.Byte() != 10) throw new InvalidDataException();
        reader.StringBytes();
        var decoder = new ChunkDecoder();
        decoder.Root(ref reader, key, false);
        // Partial chunks often carry 24 air palettes and a real biome before any terrain
        // exists. Only the vanilla generation status distinguishes them from a dug-out save.
        if (decoder.ungenerated) return null;
        return decoder.Build(key, ct, surfaceCeiling);
    }
    void Root(ref ChunkNbt r, ChunkKey key, bool level)
    {
        while (r.Next(out int t, out var name))
        {
            if (t == 3 && name.SequenceEqual("DataVersion"u8)) version = r.Int();
            else if (t == 8 && name.SequenceEqual("Status"u8))
            {
                ungenerated = BiomeKey.Short(r.Text()) is "empty" or "structure_starts" or "structure_references" or "biomes";
            }
            else if (!level && t == 10 && name.SequenceEqual("Level"u8)) Root(ref r, key, true);
            else if (t == 3 && name.SequenceEqual("xPos"u8)) { if (r.Int() != key.ChunkX) throw new InvalidDataException(); }
            else if (t == 3 && name.SequenceEqual("zPos"u8)) { if (r.Int() != key.ChunkZ) throw new InvalidDataException(); }
            else if (t == 3 && name.SequenceEqual("yPos"u8)) baseY = checked(r.Int() * 16);
            else if (t == 9 && (name.SequenceEqual("sections"u8) || name.SequenceEqual("Sections"u8)))
            {
                int type = r.Byte(), count = r.Count(256);
                if ((type != 10 && count > 0) || sections.Count + count > 256) throw new InvalidDataException();
                for (int i = 0; i < count; i++) ReadSection(ref r);
            }
            else if (t == 10 && name.SequenceEqual("Heightmaps"u8))
            {
                while (r.Next(out int type, out var field))
                {
                    if (type == 12 && field.SequenceEqual("WORLD_SURFACE"u8)) surface = r.Array(8, 256);
                    else if (type == 12 && field.SequenceEqual("OCEAN_FLOOR"u8)) floor = r.Array(8, 256);
                    else r.Skip(type);
                }
            }
            else if (t is 7 or 11 && name.SequenceEqual("Biomes"u8))
            {
                var bytes = r.Array(t == 7 ? 1 : 4, 4096).Span;
                int count = t == 7 ? bytes.Length : bytes.Length / 4;
                if (count is 256 or 1024)
                {
                    legacyBiomes = new string[count];
                    for (int i = 0; i < count; i++) legacyBiomes[i] = LegacyBiome(t == 7 ? bytes[i] : BinaryPrimitives.ReadInt32BigEndian(bytes[(i * 4)..]));
                }
            }
            else r.Skip(t);
        }
    }
    static string LegacyBiome(int id) => id switch
    {
        0 => "ocean",
        1 => "plains",
        2 => "desert",
        3 => "windswept_hills",
        4 => "forest",
        5 => "taiga",
        6 => "swamp",
        7 => "river",
        8 => "nether_wastes",
        9 => "the_end",
        10 => "frozen_ocean",
        11 => "frozen_river",
        12 => "snowy_plains",
        14 => "mushroom_fields",
        16 => "beach",
        21 => "jungle",
        24 => "deep_ocean",
        27 => "birch_forest",
        29 => "dark_forest",
        30 => "snowy_taiga",
        35 => "savanna",
        37 => "badlands",
        44 => "warm_ocean",
        45 => "lukewarm_ocean",
        46 => "cold_ocean",
        _ => ""
    };

    void ReadSection(ref ChunkNbt r)
    {
        var s = new RawSection();
        while (r.Next(out int t, out var name))
        {
            if (t == 1 && name.SequenceEqual("Y"u8)) s.Y = (sbyte)r.Byte();
            else if (t == 10 && name.SequenceEqual("block_states"u8))
            {
                s.Modern = true;
                while (r.Next(out int kind, out var field))
                {
                    if (kind == 9 && field.SequenceEqual("palette"u8)) s.Palette = ReadPalette(ref r);
                    else if (kind == 12 && field.SequenceEqual("data"u8)) s.Blocks = r.Array(8, 4096);
                    else r.Skip(kind);
                }
            }
            else if (t == 10 && name.SequenceEqual("biomes"u8))
            {
                while (r.Next(out int kind, out var field))
                {
                    if (kind == 9 && field.SequenceEqual("palette"u8))
                    {
                        if (r.Byte() != 8) throw new InvalidDataException();
                        s.Biomes = new string[r.Count(64)];
                        for (int i = 0; i < s.Biomes.Length; i++) s.Biomes[i] = r.Text();
                    }
                    else if (kind == 12 && field.SequenceEqual("data"u8)) s.Cells = r.Array(8, 64);
                    else r.Skip(kind);
                }
            }
            else if (t == 9 && name.SequenceEqual("Palette"u8)) s.Palette = ReadPalette(ref r);
            else if (t == 12 && name.SequenceEqual("BlockStates"u8)) s.Blocks = r.Array(8, 4096);
            else if (t == 7 && name.SequenceEqual("SkyLight"u8)) s.SkyLight = r.Array(1, 2048);
            else if (t == 7 && name.SequenceEqual("BlockLight"u8)) s.BlockLight = r.Array(1, 2048);
            else if (t == 7 && name.SequenceEqual("Blocks"u8)) s.Legacy = r.Array(1, 4096);
            else if (t == 7 && name.SequenceEqual("Data"u8)) s.Meta = r.Array(1, 2048);
            else if (t == 7 && name.SequenceEqual("Add"u8)) s.Add = r.Array(1, 2048);
            else r.Skip(t);
        }
        if (s.Legacy.IsEmpty && s.Palette.Length == 0) return;
        if (s.Y == int.MinValue) throw new InvalidDataException();
        sections.Add(s);
    }

    static WorldBlock[] ReadPalette(ref ChunkNbt r)
    {
        int tag = r.Byte();
        if (tag is not (8 or 10)) throw new InvalidDataException();
        var palette = new WorldBlock[r.Count(4096)];
        for (int i = 0; i < palette.Length; i++)
        {
            // 26.x uses a list of strings for simple states. In a mixed NBT list the strings
            // are wrapped in unnamed compounds alongside {id, properties} states.
            string? name = tag == 8 ? r.Text() : null;
            StringBuilder? properties = null;
            while (tag == 10 && r.Next(out int kind, out var key))
            {
                if (kind == 8 && (key.IsEmpty || key.SequenceEqual("Name"u8) || key.SequenceEqual("id"u8))) name = r.Text();
                else if (kind == 10 && (key.SequenceEqual("Properties"u8) || key.SequenceEqual("properties"u8)))
                {
                    while (r.Next(out int type, out var field))
                    {
                        if (type != 8) { r.Skip(type); continue; }
                        properties ??= new();
                        if (properties.Length > 0) properties.Append(',');
                        properties.Append(Encoding.UTF8.GetString(field)).Append('=').Append(r.Text());
                        if (properties.Length > 8192) throw new InvalidDataException();
                    }
                }
                else r.Skip(kind);
            }
            if (string.IsNullOrWhiteSpace(name) || name.Length > 1024) throw new InvalidDataException();
            palette[i] = new(name, properties?.ToString());
        }
        return palette;
    }

    ChunkColumnData? Build(ChunkKey key, CancellationToken ct, int? ceiling)
    {
        if (sections.Count == 0) return null;
        var col = new ChunkColumnData(key, version)
        {
            HeightBase = baseY ?? (version >= 2844 && key.Dimension == 0 ? -64 : 0),
            LegacyBiomes = legacyBiomes
        };
        // Use vanilla nine-bit height maps as hints only. Custom dimensions may use a different bit width.
        bool padded = version >= 2529;
        int size = (padded ? 37 : 36) * 8;
        if (surface.Length == size) col.SurfaceHeights = Unpack(surface.Span, 512, 256, 9, padded);
        if (floor.Length == size) col.OceanFloor = Unpack(floor.Span, 512, 256, 9, padded);
        int low = int.MinValue;
        if (ceiling.HasValue && col.SurfaceHeights is { } heights && heights.Min() > 0)
        {
            low = (Math.Min(ceiling.Value, col.HeightBase + heights.Min() - 1) - 20) >> 4;
        }
        foreach (var s in sections)
        {
            ct.ThrowIfCancellationRequested();
            if (s.Y < low || s.Y * 16 > ceiling) continue;
            if (!s.Legacy.IsEmpty)
            {
                if (s.Legacy.Length != 4096 || s.Add.Length is not (0 or 2048) || s.Meta.Length is not (0 or 2048))
                    throw new InvalidDataException();
                col.Sections.Add(s.Y, Legacy(s.Y, s.Legacy.Span, s.Add.Span, s.Meta.Span) with { Light = ceiling.HasValue ? null : DecodeLight(s) });
                continue;
            }
            var states = Unpack(s.Blocks.Span, s.Palette.Length, 4096, 4, s.Modern || padded);
            var cells = s.Biomes.Length < 2 ? null : Unpack(s.Cells.Span, s.Biomes.Length, 64, 1, true);
            col.Sections.Add(s.Y, new(s.Y, s.Palette, states, s.Biomes, cells, ceiling.HasValue ? null : DecodeLight(s)));
        }
        // Recheck lower sections if stale height hints or a cave slice left unresolved pixels.
        if (low != int.MinValue && sections.Any(s => s.Y < low))
        {
            for (int i = 0; i < 256; i++) if (col.Top(i & 15, i >> 4, ceiling!.Value).Block.Air)
                return Build(key, ct, null);
        }
        return col;
    }

    // A daylight preview needs only the brighter of sky and block light at each voxel.
    // Copy only the packed nibbles, not the entire backing NBT buffer.
    static byte[]? DecodeLight(RawSection section)
    {
        var sky = section.SkyLight.Span;
        var block = section.BlockLight.Span;
        if (sky.Length != 2048) return block.Length == 2048 ? block.ToArray() : null;
        if (sky.IndexOfAnyExcept((byte)255) < 0) return null;
        var light = sky.ToArray();
        if (block.Length == 2048)
            for (int i = 0; i < light.Length; i++)
                light[i] = (byte)(Math.Max(sky[i] & 15, block[i] & 15) | Math.Max(sky[i] & 240, block[i] & 240));
        return light;
    }

    static ushort[]? Unpack(ReadOnlySpan<byte> data, int count, int length, int minimum, bool padded)
    {
        if (count == 1) return null;
        if (count <= 0 || count > 4096) throw new InvalidDataException();
        int bits = Math.Max(minimum, BitOperations.Log2((uint)(count - 1)) + 1), per = 64 / bits;
        int words = padded ? (length + per - 1) / per : (length * bits + 63) / 64;
        if (data.Length < words * 8) throw new InvalidDataException();
        ulong mask = (1UL << bits) - 1;
        var ids = new ushort[length];
        int i = 0;
        for (int w = 0; w < words && i < length; w++)
        {
            ulong word = BinaryPrimitives.ReadUInt64BigEndian(data[(w * 8)..]);
            if (padded)
            {
                for (int k = 0; k < per && i < length; k++)
                {
                    var id = (ushort)(word & mask);
                    if (id >= count) throw new InvalidDataException();
                    ids[i++] = id;
                    word >>= bits;
                }
            }
            else
            {
                while (i < length && i * bits / 64 == w)
                {
                    int shift = i * bits % 64;
                    ulong value = word >> shift;
                    if (shift + bits > 64) value |= BinaryPrimitives.ReadUInt64BigEndian(data[((w + 1) * 8)..]) << (64 - shift);
                    if ((value & mask) >= (ulong)count) throw new InvalidDataException();
                    ids[i++] = (ushort)(value & mask);
                }
            }
        }
        return ids;
    }

    static ChunkColumnData.Section Legacy(int y, ReadOnlySpan<byte> blocks, ReadOnlySpan<byte> add, ReadOnlySpan<byte> meta)
    {
        static int Half(ReadOnlySpan<byte> array, int i) => array.IsEmpty ? 0 : array[i / 2] >> (i % 2 * 4) & 15;
        var ids = new ushort[4096];
        var indices = new Dictionary<int, ushort>();
        List<WorldBlock> palette = [];
        for (int i = 0; i < 4096; i++)
        {
            int id = blocks[i] + 256 * Half(add, i), state = id * 16 + Half(meta, i);
            if (!indices.TryGetValue(state, out ids[i]))
            {
                indices[state] = ids[i] = (ushort)palette.Count;
                palette.Add(LegacyBlocks.Convert(id, state & 15));
            }
        }
        return new(y, palette.ToArray(), ids, [], null);
    }
}
