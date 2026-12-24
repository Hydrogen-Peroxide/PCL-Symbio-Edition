// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Runtime.CompilerServices;
namespace PCLLF.WorldPreview.Core.VoxelEngine;

/// <summary>One immutable chunk. Share the source's packed palettes and indices, never expand into block objects.</summary>
public sealed class ChunkSlot
{
    sealed class Layer
    {
        internal readonly VoxelMaterial?[] Palette;
        internal readonly ushort[]? Indices;
        internal readonly byte[] Octants = new byte[8];
        internal Layer(ChunkColumnData.Section section, IVoxelMaterials materials, CancellationToken ct)
        {
            Palette = new VoxelMaterial?[section.Palette.Length];
            for (int i = 0; i < Palette.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var block = section.Palette[i];
                if (!block.Air) Palette[i] = materials.Resolve(block);
            }
            Indices = section.Blocks;
            if (Indices == null)
            {
                if (Palette[0] != null) Array.Fill(Octants, byte.MaxValue);
                return;
            }
            for (int i = 0; i < 4096; i++)
            {
                if (Palette[Indices[i]] == null) continue;
                int x = i & 15, z = (i >> 4) & 15, y = i >> 8;
                Octants[Index(x, y, z, 3)] |= (byte)(1 << Index(x, y, z, 2));
            }
        }
    }
    readonly Layer?[] layers;
    readonly byte[]?[]? lighting;
    internal bool HasLight => lighting != null;
    internal int LightAt(int x, int y, int z)
    {
        int layer = (y >> 4) - bottom;
        if (lighting == null || (uint)layer >= lighting.Length || lighting[layer] is not { } data) return 15;
        int i = ((y & 15) << 8) | ((z & 15) << 4) | (x & 15);
        return (data[i >> 1] >> ((i & 1) * 4)) & 15;
    }
    readonly int bottom;
    internal readonly ChunkColumnData Data;
    public ChunkKey Key => Data.Key;
    public ChunkFidelity Fidelity => Data.Fidelity;
    public int? SurfaceSlice => Data.SurfaceSlice;
    public long Bytes { get; }
    internal VoxelMaterial? MaterialAt(int section, int index) => layers[section - bottom]?.Palette[index];
    public short[] ColumnMaxY { get; } = new short[256];
    public ChunkSlot(ChunkColumnData data, IVoxelMaterials materials, CancellationToken ct, int? surfaceSlice = null)
    {
        if (surfaceSlice.HasValue) data = data.SurfaceBand(surfaceSlice.Value);
        Data = data;
        bottom = data.MinY >> 4;
        layers = new Layer?[(data.MaxY >> 4) - bottom + 1];
        long size = data.Bytes + 1024;
        foreach (var s in data.Sections.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (s.Light != null)
            {
                lighting ??= new byte[layers.Length][];
                lighting[s.Y - bottom] = s.Light;
            }
            if (s.Palette.Length == 1 && s.Palette[0].Air) continue;
            layers[s.Y - bottom] = new(s, materials, ct);
            size += s.Palette.Length * 8 + 128;
        }
        for (int i = 0; i < 256; i++)
        {
            int y = data.Top(i & 15, i >> 4, surfaceSlice ?? int.MaxValue).Y;
            ColumnMaxY[i] = y == int.MinValue ? short.MinValue : (short)y;
        }
        Bytes = size;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Index(int x, int y, int z, int shift) => ((x >> shift) & 1) | (((z >> shift) & 1) << 1) | (((y >> shift) & 1) << 2);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal VoxelMaterial? Get(int x, int y, int z, out int step)
    {
        int index = (y >> 4) - bottom;
        if ((uint)index >= layers.Length || layers[index] is not { } layer) { step = 16; return null; }
        int octants = layer.Octants[Index(x, y, z, 3)];
        if (octants == 0) { step = 8; return null; }
        if ((octants & (1 << Index(x, y, z, 2))) == 0) { step = 4; return null; }
        step = 1;
        return layer.Palette[layer.Indices?[((y & 15) << 8) | ((z & 15) << 4) | (x & 15)] ?? 0];
    }
}

/// <summary>Snapshot for one frame. Origin is subtracted in double precision before rays are cast.</summary>
public sealed class ChunkedVoxelVolume : IVoxelVolume
{
    readonly ChunkSlot?[] slots;
    readonly int radius, side;
    public ChunkKey Center { get; }
    public int OriginX => Center.ChunkX << 4;
    public int OriginZ => Center.ChunkZ << 4;
    public VoxelBounds Bounds { get; }
    public int Loaded { get; }
    public int Exact { get; }
    internal bool SameContent(ChunkedVoxelVolume other) => other.Center == Center && other.Bounds == Bounds && slots.AsSpan().SequenceEqual(other.slots);
    public bool HasLight { get; }
    internal ReadOnlySpan<ChunkSlot?> Slots => slots;
    internal ChunkedVoxelVolume(ChunkKey center, int radius, WorldHeight limits, ChunkSlot?[] slots)
    {
        this.slots = slots; this.radius = radius;
        Center = center;
        side = 2 * radius + 1;
        int min = limits.Min, max = limits.Max;
        foreach (var slot in slots) if (slot != null)
        {
            Loaded++;
            HasLight |= slot.HasLight;
            if (slot.Fidelity == ChunkFidelity.FullBlocks) Exact++;
            min = Math.Min(min, slot.Data.MinY);
            max = Math.Max(max, slot.Data.MaxY);
        }
        Bounds = new(-16 * radius, min, -16 * radius, 16 * radius + 15, max, 16 * radius + 15);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ChunkSlot? Column(int x, int z)
    {
        int cx = (x >> 4) + radius, cz = (z >> 4) + radius;
        return (uint)cx < side && (uint)cz < side ? slots[cz * side + cx] : null;
    }
    public bool HasColumn(int x, int z) => Column(x, z) != null;
    public string BiomeAt(int x, int y, int z) => Column(x, z)?.Data.BiomeAt(x, y, z) ?? "";
    public VoxelMaterial? At(int x, int y, int z, out int step)
    {
        var slot = Column(x, z);
        if (slot != null) return slot.Get(x, y, z, out step);
        step = 16;
        return null;
    }
}

/// <summary>Publish fully built columns in one step. Out-of-order approximate results cannot replace real data.</summary>
public sealed class VoxelChunkWindow
{
    public const long DefaultBudget = 150L * 1024 * 1024;
    readonly ByteLru<ChunkKey, ChunkSlot> cache;
    readonly Lock gate = new();
    public VoxelChunkWindow(long budget = DefaultBudget) { cache = new(budget); }
    public long Bytes => cache.Bytes;
    public int Count => cache.Count;
    public ChunkSlot? Get(ChunkKey key) => cache.TryGet(key, out var slot) ? slot : null;
    public void Publish(ChunkSlot slot)
    {
        lock (gate)
        {
            if (slot.Fidelity == ChunkFidelity.ApproximateHeightmap && Get(slot.Key)?.Fidelity == ChunkFidelity.FullBlocks) return;
            cache.Put(slot.Key, slot, slot.Bytes);
        }
    }
    public void Clear() => cache.Clear();
    public ChunkedVoxelVolume Snapshot(ChunkKey center, int radius, WorldHeight height, int? slice = null)
    {
        if (radius is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(radius));
        int side = radius * 2 + 1;
        var slots = new ChunkSlot?[side * side];
        for (int z = -radius; z <= radius; z++) for (int x = -radius; x <= radius; x++)
        {
            var slot = Get(new(center.Dimension, center.ChunkX + x, center.ChunkZ + z));
            if (slot?.SurfaceSlice is { } y && y != slice) continue;
            slots[(z + radius) * side + x + radius] = slot;
        }
        return new(center, radius, height, slots);
    }

    public static IEnumerable<ChunkKey> Spiral(ChunkKey center, int radius)
    {
        yield return center;
        for (int r = 1; r <= radius; r++) for (int i = -r; i < r; i++)
        {
            yield return new(center.Dimension, center.ChunkX + i, center.ChunkZ - r);
            yield return new(center.Dimension, center.ChunkX + r, center.ChunkZ + i);
            yield return new(center.Dimension, center.ChunkX - i, center.ChunkZ + r);
            yield return new(center.Dimension, center.ChunkX - r, center.ChunkZ - i);
        }
    }
}
