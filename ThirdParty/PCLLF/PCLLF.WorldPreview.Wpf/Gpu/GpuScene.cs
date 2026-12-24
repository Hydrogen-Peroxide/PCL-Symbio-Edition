// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PCLLF.WorldPreview.Core.VoxelEngine;
using Device = PCLLF.WorldPreview.Wpf.Gpu.D3D11Native.Device;

namespace PCLLF.WorldPreview.Wpf.Gpu;

/// <summary>GPU scene compiler. Reuse packed immutable columns across window moves and skip uploads for camera-only changes.</summary>
internal sealed class GpuScene
{
    readonly Dictionary<VoxelMaterial, int> ids = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<VoxelTexture, int> tiles = new(ReferenceEqualityComparer.Instance);
    readonly List<int> materialWords = [0, 0, 0, 0, 0, 0], textureWords = [], triangleWords = [];
    readonly ConditionalWeakTable<ChunkSlot, PackedColumn> columns = new();
    IVoxelVolume? previous;
    MapHorizon? horizon;
    int[] directory = [], biomes = [];
    readonly List<int> cells = [];
    // Draw is serialized by the renderer. Each cached column owns only its exact-sized copy.
    readonly List<int> columnScratch = [];
    int uploadedMaterialCount = -1, gridX, gridZ, tintWidth, lightOffset;
    sealed record PackedColumn(int[] Bricks, int[] Cells, int Bottom, int[]? Lights);
    static readonly int[] Zero = [0];

    int Texture(VoxelTexture texture)
    {
        if (tiles.TryGetValue(texture, out int id)) return id;
        if (tiles.Count >= 16384) throw new NotSupportedException("贴图数量超过 GPU 页表上限。");
        id = tiles.Count;
        tiles.Add(texture, id);
        textureWords.AddRange(texture.Pixels);
        return id;
    }
    static void Add(List<int> words, Vector3 v)
    {
        words.Add(BitConverter.SingleToInt32Bits(v.X));
        words.Add(BitConverter.SingleToInt32Bits(v.Y));
        words.Add(BitConverter.SingleToInt32Bits(v.Z));
    }
    static void Add(List<int> words, Vector2 v)
    {
        words.Add(BitConverter.SingleToInt32Bits(v.X));
        words.Add(BitConverter.SingleToInt32Bits(v.Y));
    }
    int Material(VoxelMaterial? m)
    {
        if (m == null) return 0;
        if (ids.TryGetValue(m, out int i)) return i;
        if (ids.Count >= 65534 || m.Triangles.Length > 4096 || triangleWords.Count > 12_000_000)
            throw new NotSupportedException("模型超出 GPU 材质预算。");
        ids.Add(m, i = ids.Count + 1);
        materialWords.Add(Texture(m.Top));
        materialWords.Add(Texture(m.Bottom));
        materialWords.Add(Texture(m.Side));
        materialWords.Add((m.Opaque ? 1 : 0) | (m.Emits ? 2 : 0) | ((int)m.Tint << 2) |
            (m.TintTopOnly ? 16 : 0) | ((m.SideOverlay == null ? 0 : Texture(m.SideOverlay) + 1) << 8));
        materialWords.Add(triangleWords.Count / 20);
        materialWords.Add(m.Triangles.Length);
        foreach (ref readonly var t in m.Triangles.AsSpan())
        {
            Add(triangleWords, t.A); Add(triangleWords, t.Normal); Add(triangleWords, t.AlongU); Add(triangleWords, t.AlongV);
            Add(triangleWords, t.Uv); Add(triangleWords, t.U); Add(triangleWords, t.V);
            triangleWords.Add(BitConverter.SingleToInt32Bits(t.Light));
            triangleWords.Add(Texture(t.Texture) | (t.Tinted ? 0x10000 : 0));
        }
        return i;
    }
    static int Encode(ReadOnlySpan<ushort> brick, List<int> packed)
    {
        if (brick.IndexOfAnyExcept(brick[0]) < 0) return brick[0] == 0 ? 0 : brick[0] | int.MinValue;
        int first = packed.Count;
        if (first >= 32 * 1024 * 1024) throw new NotSupportedException("GPU 体素缓冲已满。");
        packed.AddRange(MemoryMarshal.Cast<ushort, int>(brick));
        return first + 1;
    }
    PackedColumn CompileColumn(ChunkSlot slot)
    {
        var data = slot.Data;
        int first = data.MinY >> 4, count = (data.MaxY >> 4) - first + 1;
        int[] bricks = new int[count * 8];
        int[]? lights = slot.HasLight ? new int[count] : null;
        var packed = columnScratch;
        packed.Clear();
        Span<ushort> values = stackalloc ushort[512];
        foreach (var section in data.Sections.Values)
        {
            int offset = (section.Y - first) * 8;
            // Reuse the cell buffer. A positive address points at 512 words of packed
            // nibbles, zero means daylight, and negative values encode constant levels.
            if (section.Light is { } light)
            {
                int l = light[0] & 15;
                if (light.AsSpan().IndexOfAnyExcept((byte)(l * 17)) < 0) lights![section.Y - first] = -1 - l;
                else
                {
                    lights![section.Y - first] = packed.Count + 1;
                    packed.AddRange(MemoryMarshal.Cast<byte, int>(light.AsSpan()));
                }
            }
            if (section.Blocks == null)
            {
                int mat = Material(slot.Get(0, section.Y << 4, 0, out _));
                if (mat != 0) bricks.AsSpan(offset, 8).Fill(int.MinValue | mat);
                continue;
            }
            var palette = new ushort[section.Palette.Length];
            for (int i = 0; i < palette.Length; i++) palette[i] = (ushort)Material(slot.MaterialAt(section.Y, i));
            for (int b = 0; b < 8; b++)
            {
                int start = ((b & 4) << 9) | ((b & 2) << 6) | ((b & 1) << 3);
                for (int i = 0; i < 512; i++)
                    values[i] = palette[section.Blocks[start + ((i & 448) << 2) + ((i & 56) << 1) + (i & 7)]];
                bricks[offset + b] = Encode(values, packed);
            }
        }
        return new(bricks, packed.ToArray(), data.MinY, lights);
    }
    void PackWorld(ChunkedVoxelVolume volume, CancellationToken ct)
    {
        var b = volume.Bounds;
        int width = b.MaxX - b.MinX + 1, length = b.MaxZ - b.MinZ + 1;
        tintWidth = width >> 2;
        int size = 3 * tintWidth * (length >> 2);
        const int maxWords = 32 * 1024 * 1024;
        // Pack first, then reserve one contiguous upload buffer. Avoid retaining a chain
        // of doubled large arrays as the first view streams in.
        int words = 0;
        foreach (var slot in volume.Slots)
        {
            if (slot == null) continue;
            ct.ThrowIfCancellationRequested();
            words += columns.GetValue(slot, CompileColumn).Cells.Length;
            if (words > maxWords) throw new NotSupportedException("场景超过显存上限。");
        }
        if (cells.Capacity < words) cells.Capacity = Math.Min(maxWords, words + words / 8);
        if (biomes.Length != size) biomes = new int[size];
        foreach (var slot in volume.Slots)
        {
            if (slot == null) continue;
            ct.ThrowIfCancellationRequested();
            int ox = (slot.Key.ChunkX << 4) - volume.OriginX - b.MinX;
            int oz = (slot.Key.ChunkZ << 4) - volume.OriginZ - b.MinZ;
            var col = columns.GetValue(slot, CompileColumn);
            int first = cells.Count;
            cells.AddRange(col.Cells);
            if (col.Lights != null)
            {
                int stride = (gridX >> 1) * (gridZ >> 1);
                int start = lightOffset + ((col.Bottom >> 4) - (b.MinY >> 4)) * stride +
                    (oz >> 4) * (gridX >> 1) + (ox >> 4);
                for (int j = 0; j < col.Lights.Length; j++)
                {
                    int address = col.Lights[j];
                    directory[start + j * stride] = address > 0 ? first + address : address;
                }
            }
            for (int i = 0; i < col.Bricks.Length; i++)
            {
                int v = col.Bricks[i];
                if (v == 0) continue;
                int x = (ox >> 3) + (i & 1), z = (oz >> 3) + ((i >> 1) & 1), y = ((col.Bottom - b.MinY) >> 3) + (i >> 2);
                directory[(y * gridZ + z) * gridX + x] = v > 0 ? v + first : v;
            }
            for (int z = 0; z < 16; z += 4) for (int x = 0; x < 16; x += 4)
            {
                int i = (((oz + z) >> 2) * tintWidth + ((ox + x) >> 2)) * 3;
                string biome = slot.Data.BiomeAt(x, slot.ColumnMaxY[z * 16 + x], z);
                for (int k = 0; k < 3; k++) biomes[i + k] = VoxelLighting.BaseColour((VoxelTint)(k + 1), biome);
            }
        }
    }
    void PackProjection(BoundedVoxelVolume volume, CancellationToken ct)
    {
        Span<ushort> page = stackalloc ushort[512];
        foreach (var (bx, by, bz) in volume.OccupiedBricks())
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < 512; i++)
            {
                int x = bx + (i & 7), y = by + (i >> 6), z = bz + ((i >> 3) & 7);
                page[i] = (ushort)(volume.Bounds.Contains(x, y, z) ? Material(volume.At(x, y, z, out _)) : 0);
            }
            directory[((by >> 3) * gridZ + (bz >> 3)) * gridX + (bx >> 3)] = Encode(page, cells);
        }
    }
    void Upload(Device device, IVoxelVolume volume, CancellationToken ct)
    {
        if (ReferenceEquals(previous, volume) || previous is ChunkedVoxelVolume last &&
            volume is ChunkedVoxelVolume world && last.SameContent(world)) return;
        previous = null;
        var b = volume.Bounds;
        gridX = (b.MaxX - b.MinX + 8) >> 3; gridZ = (b.MaxZ - b.MinZ + 8) >> 3;
        long size = (long)gridX * gridZ * ((b.MaxY - b.MinY + 8) >> 3);
        if (size > 8 * 1024 * 1024) throw new NotSupportedException("稀疏投影使用 CPU 目录。");
        lightOffset = 0;
        if (volume is ChunkedVoxelVolume { HasLight: true })
        {
            lightOffset = (int)size;
            size += (gridX >> 1) * (gridZ >> 1) * ((b.MaxY >> 4) - (b.MinY >> 4) + 1);
        }
        if (directory.Length != size) directory = new int[size]; else Array.Clear(directory);
        tintWidth = 0;
        cells.Clear();
        if (volume is ChunkedVoxelVolume map) PackWorld(map, ct);
        else if (volume is BoundedVoxelVolume schematic) PackProjection(schematic, ct);
        else throw new NotSupportedException();
        ct.ThrowIfCancellationRequested();
        device.Upload(0, directory);
        device.Upload(1, cells.Count > 0 ? CollectionsMarshal.AsSpan(cells) : Zero);
        if (ids.Count != uploadedMaterialCount)
        {
            device.Upload(2, CollectionsMarshal.AsSpan(materialWords));
            device.Upload(3, textureWords.Count > 0 ? CollectionsMarshal.AsSpan(textureWords) : Zero);
            device.Upload(4, triangleWords.Count > 0 ? CollectionsMarshal.AsSpan(triangleWords) : Zero);
            uploadedMaterialCount = ids.Count;
        }
        device.Upload(7, biomes.Length == 0 ? Zero : biomes);
        previous = volume;
    }

    internal void Draw(Device device, IVoxelVolume volume, FrameView view, int w, int h, VoxelQuality quality, IVoxelBackground? background, CancellationToken ct)
    {
        Upload(device, volume, ct);
        Span<int> args = stackalloc int[40];
        args.Clear();
        var f = MemoryMarshal.Cast<int, float>(args);
        Vector(f, view.Eye, view.Near);
        Vector(f[4..], view.Forward, 2 * view.Right.Length() * 16 / view.Width);
        Vector(f[8..], view.Right, w);
        Vector(f[12..], view.Up, h);
        var bounds = volume.Bounds;
        args[16] = bounds.MinX; args[17] = bounds.MinY; args[18] = bounds.MinZ; args[19] = view.Top;
        args[20] = bounds.MaxX; args[21] = bounds.MaxY; args[22] = bounds.MaxZ;
        args[23] = (view.Orthographic ? 1 : 0) | (quality.AmbientOcclusion ? 2 : 0) | (quality.Shadows ? 4 : 0) | (quality.SliceEdge ? 8 : 0);
        args[24] = gridX; args[25] = gridZ; args[26] = tintWidth; args[27] = lightOffset;
        if (background is MapHorizon sky && volume is ChunkedVoxelVolume world)
        {
            var p = sky.Parameters;
            args[28] = world.OriginX; args[29] = world.OriginZ; args[30] = p.Ground; args[31] = p.Reach;
            args[32] = p.X; args[33] = p.Z; args[34] = p.W; args[35] = p.H; args[36] = p.Zoom;
            if (horizon == null || !sky.SameTexture(horizon))
            {
                if ((long)p.W * p.H > 8_388_608) throw new NotSupportedException();
                var a = System.Buffers.ArrayPool<int>.Shared.Rent(p.W * p.H * 2);
                try
                {
                    var colors = a.AsSpan(0, p.W * p.H);
                    var heights = a.AsSpan(colors.Length, colors.Length);
                    sky.Pack(colors, heights);
                    device.Upload(5, colors); device.Upload(6, heights);
                }
                finally { System.Buffers.ArrayPool<int>.Shared.Return(a); }
                horizon = sky;
            }
        }
        ct.ThrowIfCancellationRequested();
        device.Draw(w, h, args);

        static void Vector(Span<float> dst, Vector3 v, float w) { dst[0] = v.X; dst[1] = v.Y; dst[2] = v.Z; dst[3] = w; }
    }
}
