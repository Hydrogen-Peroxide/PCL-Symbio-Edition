// SPDX-License-Identifier: MPL-2.0
#nullable enable
using static PCLLF.WorldPreview.Core.CubiomesBridge;
namespace PCLLF.WorldPreview.Core;

public sealed partial class SeedWorldSource
{
    // The native surface is sampled on the same quart lattice for every chunk, including one
    // extra row/column for bilinear interpolation across negative and positive chunk boundaries.
    float[] HeightGrid(Generator g, WorldDimension dim, int x4, int z4, int side)
    {
        float[] cells = new float[side * side];
        if (dim != WorldDimension.Nether && pcl_cb_sample_approx_height(g, x4, z4, side, side, cells) != 0)
            return cells;
        // The library provides no Nether height field. Use a deliberately schematic lava shelf
        // while real blocks are unavailable, and only the central island in pre-1.9 End worlds.
        for (int z = 0; z < side; z++) for (int x = 0; x < side; x++)
        {
            double bx = x4 + x, bz = z4 + z;
            cells[z * side + x] = dim switch
            {
                WorldDimension.Nether => (float)(35 + 6 * Math.Sin(bx * .19 + (seed & 255)) * Math.Cos(bz * .24)),
                WorldDimension.End => bx * bx + bz * bz < 225 ? 58 : 0,
                _ => 63
            };
        }
        return cells;
    }
    static int Interpolate(float[] heights, int side, int x, int z)
    {
        int index = (z >> 2) * side + (x >> 2);
        float dx = (x & 3) * .25f, dz = (z & 3) * .25f;
        float a = float.Lerp(heights[index], heights[index + 1], dx);
        float b = float.Lerp(heights[index + side], heights[index + side + 1], dx);
        float h = float.Lerp(a, b, dz);
        return float.IsFinite(h) ? (int)MathF.Round(Math.Clamp(h, -64, 319)) : 0;
    }
    internal static readonly WorldBlock[] TerrainPalette = new[]{"air","stone","dirt","grass_block","water","sand","snow_block",
        "terracotta","netherrack","lava","end_stone","deepslate","basalt","crimson_nylium","warped_nylium"}
        .Select(s => new WorldBlock("minecraft:" + s)).ToArray();
    public Task<ChunkColumnData?> LoadChunkAsync(ChunkKey key, CancellationToken ct) =>
        Task.Run<ChunkColumnData?>(() => BuildTerrain(key, ct), ct);
    ChunkColumnData BuildTerrain(ChunkKey key, CancellationToken ct)
    {
        using var lease = pool.Rent(key.Dimension, ct);
        var g = lease.Handle;
        int x4 = key.ChunkX << 2, z4 = key.ChunkZ << 2;
        var grid = HeightGrid(g, key.Dimension, x4, z4, 5);
        var ids = new int[16];
        if (pcl_cb_sample_biomes(g, 4, x4, 64, z4, 4, 4, ids, new int[16]) == 0) throw new InvalidDataException();
        var names = pool.Names(g);
        string[] biomes = ids.Select(i => names[i & 255]).ToArray();
        ushort[] cells = new ushort[64];
        for (int i = 0; i < 64; i++) cells[i] = (ushort)(i & 15);
        bool nether = key.Dimension == WorldDimension.Nether, end = key.Dimension == WorldDimension.End;
        int sea = nether ? 31 : end ? -1 : 63;
        var range = WorldHeight.For(key.Dimension, LegacyHeight);
        var col = new ChunkColumnData(key, 0) { Fidelity = ChunkFidelity.ApproximateHeightmap };
        Span<int> heights = stackalloc int[256];
        Span<ushort> surface = stackalloc ushort[256];
        int high = range.Min;
        for (int i = 0; i < 256; i++)
        {
            int x = i & 15, z = i >> 4;
            string biome = biomes[(z >> 2) * 4 + (x >> 2)];
            int y = Interpolate(grid, 5, x, z);
            if (!end && !nether && (biome.Contains("ocean") || biome == "river")) y = Math.Min(y, 60);
            y = heights[i] = Math.Clamp(y, range.Min, range.Max);
            high = Math.Max(high, Math.Max(y, sea));
            surface[i] = (ushort)(end ? 10 : nether ? biome switch
            {
                "basalt_deltas" => 12,
                "crimson_forest" => 13,
                "warped_forest" => 14,
                _ => 8
            } : biome.Contains("badlands") ? 7 : biome.Contains("snow") || biome.Contains("frozen") || y > 155 ? 6 :
                biome.Contains("desert") || biome.Contains("beach") || y <= sea + 1 ? 5 : 3);
        }
        for (int sy = range.Min >> 4; sy <= high >> 4; sy++)
        {
            ct.ThrowIfCancellationRequested();
            var indices = new ushort[4096];
            bool uniform = true;
            for (int y = 0; y < 16; y++) for (int i = 0; i < 256; i++)
            {
                int level = sy * 16 + y, depth = heights[i] - level;
                ushort index = (ushort)(end ? (heights[i] > 0 && depth >= 0 && depth < Math.Min(35, heights[i] / 2) ? 10 : 0)
                    : depth < 0 ? level > sea ? 0 : nether ? 9 : 4
                    : depth == 0 ? surface[i] : nether ? 8 : depth <= 3 ? surface[i] == 5 ? 5 : 2 : level < 0 ? 11 : 1);
                indices[y * 256 + i] = index;
                if (index != indices[0]) uniform = false;
            }
            if (uniform && indices[0] == 0) continue;
            col.Sections[sy] = uniform ? new(sy, [TerrainPalette[indices[0]]], null, biomes, cells)
                : new(sy, TerrainPalette, indices, biomes, cells);
        }
        return col;
    }
}
