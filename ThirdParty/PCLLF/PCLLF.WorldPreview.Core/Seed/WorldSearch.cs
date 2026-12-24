// SPDX-License-Identifier: MPL-2.0
#nullable enable
using static PCLLF.WorldPreview.Core.CubiomesBridge;
namespace PCLLF.WorldPreview.Core;

/// <summary>Expanding, bounded search. Results of a coarse biome sample are refined on the block grid before use.</summary>
public sealed partial class SeedWorldSource
{
    public static bool InDimension(int type, WorldDimension dim) => dim switch
    {
        WorldDimension.Nether => type is 12 or 18 or 19,
        WorldDimension.End => type is 20 or 21 or 22,
        _ => type is >= 1 and <= 25 and not (12 or 18 or 19 or 20 or 21 or 22)
    };
    public Task<WorldFeaturePin?> FindStructureAsync(WorldDimension dim, int x, int z, int type, CancellationToken ct)
    {
        if (!InDimension(type, dim)) return Task.FromResult<WorldFeaturePin?>(null);
        return Task.Run<WorldFeaturePin?>(() =>
        {
            const int WorldLimit = 30000000;
            const int TileSize = 2048;
            const int Cap = 2048;
            using var lease = pool.Rent(dim, ct);
            var g = lease.Handle;
            int[] pairs = new int[Cap * 2];
            WorldFeaturePin? best = null;
            long nearest = long.MaxValue;
            bool hasPrev = false;
            int px0 = 0, pz0 = 0, px1 = 0, pz1 = 0;

            void ScanTile(int tx0, int tz0, int tx1, int tz1)
            {
                ct.ThrowIfCancellationRequested();
                if (MinDistance(tx0, tz0, tx1, tz1, x, z) >= nearest) return;
                int count = pcl_cb_find_structures(g, type, tx0, tz0, tx1, tz1, pairs, Cap);
                for (int i = 0; i < count; i++)
                {
                    int sx = pairs[i * 2], sz = pairs[i * 2 + 1];
                    long d = Distance(sx, sz, x, z);
                    if (d < nearest)
                    {
                        nearest = d;
                        best = new(sx, sz, Structures[type], type);
                    }
                }
                // Subdivide if a dense tile filled the native buffer so no closer candidate is truncated.
                if (count >= Cap && (tx0 < tx1 || tz0 < tz1))
                {
                    int mx = tx0 + ((tx1 - tx0) >> 1);
                    int mz = tz0 + ((tz1 - tz0) >> 1);
                    if (tx0 < tx1 && tz0 < tz1)
                    {
                        ScanTile(tx0, tz0, mx, mz);
                        ScanTile(mx + 1, tz0, tx1, mz);
                        ScanTile(tx0, mz + 1, mx, tz1);
                        ScanTile(mx + 1, mz + 1, tx1, tz1);
                    }
                    else if (tx0 < tx1)
                    {
                        ScanTile(tx0, tz0, mx, tz1);
                        ScanTile(mx + 1, tz0, tx1, tz1);
                    }
                    else
                    {
                        ScanTile(tx0, tz0, tx1, mz);
                        ScanTile(tx0, mz + 1, tx1, tz1);
                    }
                }
            }

            void ScanRect(int rx0, int rz0, int rx1, int rz1)
            {
                if (rx0 > rx1 || rz0 > rz1 || MinDistance(rx0, rz0, rx1, rz1, x, z) >= nearest) return;
                for (int tz = rz0; tz <= rz1; tz += TileSize)
                {
                    int tz1 = (int)Math.Min((long)rz1, (long)tz + TileSize - 1);
                    for (int tx = rx0; tx <= rx1; tx += TileSize)
                    {
                        int tx1 = (int)Math.Min((long)rx1, (long)tx + TileSize - 1);
                        ScanTile(tx, tz, tx1, tz1);
                    }
                }
            }

            for (int r = 64; r <= 16384; r *= 2)
            {
                ct.ThrowIfCancellationRequested();
                long lx0 = Math.Max(-WorldLimit, (long)x - r), lx1 = Math.Min(WorldLimit, (long)x + r);
                long lz0 = Math.Max(-WorldLimit, (long)z - r), lz1 = Math.Min(WorldLimit, (long)z + r);
                if (lx0 > lx1 || lz0 > lz1) continue;
                int x0 = (int)lx0, x1 = (int)lx1, z0 = (int)lz0, z1 = (int)lz1;
                if (type == 25)
                {
                    // Strongholds are enumerated globally (at most 128) rather than by region grid.
                    ScanTile(x0, z0, x1, z1);
                }
                else if (!hasPrev)
                {
                    ScanRect(x0, z0, x1, z1);
                    hasPrev = true;
                    px0 = x0; pz0 = z0; px1 = x1; pz1 = z1;
                }
                else
                {
                    if (z0 < pz0) ScanRect(x0, z0, x1, pz0 - 1);
                    if (z1 > pz1) ScanRect(x0, pz1 + 1, x1, z1);
                    if (x0 < px0) ScanRect(x0, pz0, px0 - 1, pz1);
                    if (x1 > px1) ScanRect(px1 + 1, pz0, x1, pz1);
                    px0 = x0; pz0 = z0; px1 = x1; pz1 = z1;
                }
                if (nearest <= (long)r * r) break;
            }
            return best;
        }, ct);
    }

    public Task<WorldFeaturePin?> FindBiomeAsync(WorldDimension dim, int x, int z, int slice, string biome, CancellationToken ct) =>
        Task.Run<WorldFeaturePin?>(() =>
        {
            using var lease = pool.Rent(dim, ct);
            var g = lease.Handle;
            int id = Array.IndexOf(pool.Names(g), BiomeKey.Short(biome));
            if (id < 0) return null;
            int y = BiomeY(dim, slice);
            int[] ids = new int[128 * 128], pixels = new int[128 * 128];
            WorldFeaturePin? best = null;
            long nearest = long.MaxValue;
            void Sample(int centerX, int centerZ, int scale, int radius)
            {
                int cx = (int)Math.Floor((double)centerX / scale), cz = (int)Math.Floor((double)centerZ / scale);
                int side = radius * 2;
                ct.ThrowIfCancellationRequested();
                if (pcl_cb_sample_biomes(g, scale, cx - radius, y, cz - radius, side, side, ids, pixels) == 0) return;
                for (int i = 0; i < side * side; i++)
                {
                    if (ids[i] != id) continue;
                    int sx = (cx - radius + i % side) * scale, sz = (cz - radius + i / side) * scale;
                    if (Math.Abs(sx) > 29999984 || Math.Abs(sz) > 29999984) continue;
                    long d = Distance(x, z, sx, sz);
                    if (d >= nearest) continue;
                    best = new(sx, sz, biome, -2);
                    nearest = d;
                }
            }
            foreach (int scale in new[] { 1, 4, 16, 64 })
            {
                Sample(x, z, scale, 64);
                if (best != null) break;
            }
            if (best is { } coarse)
            {
                best = null; nearest = long.MaxValue;
                Sample(coarse.X, coarse.Z, 1, 64);
            }
            return best;
        }, ct);
    static long Distance(int x, int z, int x2, int z2)
    {
        long dx = (long)x - x2, dz = (long)z - z2;
        return dx * dx + dz * dz;
    }
    static long MinDistance(int x0, int z0, int x1, int z1, int x, int z) =>
        Distance(Math.Clamp(x, x0, x1), Math.Clamp(z, z0, z1), x, z);
}
