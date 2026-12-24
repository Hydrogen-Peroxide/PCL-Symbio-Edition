// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Globalization;
using System.Runtime.InteropServices;
using static PCLLF.WorldPreview.Core.CubiomesBridge;
namespace PCLLF.WorldPreview.Core;

public sealed partial class SeedWorldSource(long seed, string version) : IWorldTileSource, IVoxelChunkSource
{
    public static readonly string[] Versions = ["26.2","26.1","1.21.5","1.21.4","1.21.3","1.21.1","1.20","1.19","1.19.2","1.18","1.17",
        "1.16","1.16.1","1.15","1.14","1.13","1.12","1.11","1.10","1.9","1.8","1.7","1.6","1.5","1.4","1.3","1.2","1.1","1.0"];
    public static readonly string[] Structures = ["", "沙漠神殿", "丛林神庙", "女巫小屋", "雪屋", "村庄", "海底废墟", "沉船", "海底神殿", "林地府邸", "掠夺者前哨站", "废弃传送门", "下界废弃传送门", "远古城市", "埋藏的宝藏", "废弃矿井", "沙漠水井", "紫晶洞", "下界要塞", "堡垒遗迹", "末地城", "末地折跃门", "末地岛", "古迹废墟", "试炼密室", "要塞"];
    public static long ParseSeed(string input)
    {
        input = input.Trim();
        if (long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)) return value;
        int hash = 0;
        foreach (char c in input) hash = unchecked(hash * 31 + c);
        return hash;
    }
    public string SourceId => $"{seed} / Java {version}";
    public string VersionLabel => version == "1.21.5" ? "1.21.5–11" : version;
    public bool Experimental => version is "26.2" or "26.1" or "1.21.5" or "1.0";
    public static string ResolveVersion(string? gameVersion)
    {
        if (!Version.TryParse(gameVersion, out var v)) return Versions[0];
        if (v.Major == 1)
        {
            if (v.Minor == 21 && v.Build <= 1) return "1.21.1";
            if (v.Minor == 21 && v.Build == 2) return "1.21.3";
            if (v.Minor == 16 && v.Build <= 1) return "1.16.1";
            if (v.Minor == 19 && v.Build <= 2) return "1.19.2";
        }
        return Versions.FirstOrDefault(s => new Version(s) <= v) ?? Versions[0];
    }
    public int TilePixelSize => 128;
    public bool SupportsYSlice2D => true;
    readonly CubiomesPool pool = new(seed, version);
    public long Seed => seed;
    public string TargetVersion => version;
    public ChunkFidelity Fidelity => ChunkFidelity.ApproximateHeightmap;
    public bool LegacyHeight => Version.Parse(version) < new Version(1, 18);
    public void Dispose() => pool.Dispose();

    public WorldFeaturePin Spawn()
    {
        using var lease = pool.Rent(WorldDimension.Overworld, default);
        pcl_cb_get_spawn(lease.Handle, out int x, out int z);
        return new(x, z, "出生点");
    }
    public IReadOnlyList<string> BiomeNames(CancellationToken ct)
    {
        using var lease = pool.Rent(WorldDimension.Overworld, ct);
        return pool.Names(lease.Handle).Where(name => name.Length != 0).Distinct().Order().ToArray();
    }
    public Task<WorldTilePixels?> RenderTileAsync(TileKey key, TileRenderOptions options, CancellationToken ct) =>
        Task.Run<WorldTilePixels?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (key.ZoomLevel is < 0 or > 6) throw new ArgumentOutOfRangeException(nameof(key));
            using var lease = pool.Rent(key.Dimension, ct);
            var g = lease.Handle;
            int n = TilePixelSize, scale = 1 << key.ZoomLevel, nativeScale = 1 << (key.ZoomLevel & ~1);
            int ratio = scale / nativeScale, count = ratio * n;
            int[] pixels = new int[count * count], ids = new int[count * count];
            int x = checked(key.TileX * count), z = checked(key.TileZ * count);
            int layer = BiomeY(key.Dimension, key.SliceY);
            if (pcl_cb_sample_biomes(g, nativeScale, x, layer, z, count, count, ids, pixels) == 0) throw new InvalidDataException("无法预测这片区域。");
            ct.ThrowIfCancellationRequested();
            if (ratio == 2)
            {
                for (int j = 0; j < n; j++) for (int i = 0; i < n; i++)
                {
                    ids[j * n + i] = ids[j * 2 * count + i * 2];
                    pixels[j * n + i] = pixels[j * 2 * count + i * 2];
                }
                Array.Resize(ref ids, n * n);
                Array.Resize(ref pixels, n * n);
            }
            // Keep coastlines clear without the saturated diagnostic palette of the native library.
            for (int i = 0; i < pixels.Length; i++)
            {
                int rgb = ids[i] switch
                {
                    0 or 44 or 45 or 46 => 0x487ea7,
                    24 or 47 or 48 or 49 => 0x315777,
                    7 => 0x64a3ce,
                    1 => 0xa2be76,
                    4 => 0x55815a,
                    5 => 0x467568,
                    14 or 15 => 0xb687a5,
                    16 => 0xe5d5a4,
                    _ => ((pixels[i] & 0xfefefe) >> 1) + 0x434849
                };
                pixels[i] = unchecked((int)0xff000000) | rgb;
            }
            var names = pool.Names(g);
            Span<int> keys = stackalloc int[256];
            for (int i = 0; i < names.Length; i++) keys[i] = BiomeKey.Of(names[i]);
            for (int i = 0; i < ids.Length; i++) ids[i] = keys[ids[i] & 255];
            if (options.Slime) TintSlime(key, seed, pixels, n);
            short[]? elevations = null;
            if (scale <= 4)
            {
                int side = n * scale / 4 + 1;
                float[] heights = HeightGrid(g, key.Dimension, (key.TileX * n * scale) >> 2, (key.TileZ * n * scale) >> 2, side);
                elevations = new short[n * n];
                for (int j = 0; j < n; j++) for (int i = 0; i < n; i++)
                    elevations[j * n + i] = (short)Interpolate(heights, side, i * scale, j * scale);
                if (options.Shade) SaveWorldSource.Hillshade(pixels, elevations, n);
            }
            return new(pixels, n) { Biomes = ids, Heights = elevations };
        }, ct);

    int BiomeY(WorldDimension dim, int slice) => slice == WorldHeight.For(dim, LegacyHeight).Surface ? 64 : slice;
    public static void TintSlime(TileKey key, long value, int[] pixels, int n)
    {
        if (key.Dimension != WorldDimension.Overworld || key.ZoomLevel > 4) return;
        int step = 16 >> key.ZoomLevel;
        for (int j = 0; j < n; j += step) for (int i = 0; i < n; i += step)
        {
            int bx = (key.TileX * n + i) << key.ZoomLevel, bz = (key.TileZ * n + j) << key.ZoomLevel;
            if (pcl_cb_is_slime_chunk(value, bx >> 4, bz >> 4) == 0) continue;
            for (int b = 0; b < step; b++) for (int a = 0; a < step; a++)
            {
                int k = (j + b) * n + i + a;
                if (pixels[k] == 0) continue;
                int alpha = (int)((uint)pixels[k] >> 24);
                int green = ((29 * alpha / 255) << 16) | ((125 * alpha / 255) << 8) | (39 * alpha / 255);
                pixels[k] = (alpha << 24) | (((pixels[k] & 0xfefefe) >> 1) + green);
            }
        }
    }
    public WorldPointProbe? ProbePoint(WorldDimension dimension, int blockX, int blockZ, int sliceY)
    {
        using var lease = pool.Rent(dimension, default);
        var g = lease.Handle;
        int[] ids = new int[1];
        int layer = BiomeY(dimension, sliceY);
        if (pcl_cb_sample_biomes(g, 1, blockX, layer, blockZ, 1, 1, ids, new int[1]) == 0) return null;
        var heights = HeightGrid(g, dimension, blockX >> 2, blockZ >> 2, 2);
        int top = Interpolate(heights, 2, blockX & 3, blockZ & 3);
        return new("", pool.Names(g)[ids[0] & 255], sliceY == WorldHeight.For(dimension, LegacyHeight).Surface ? top : sliceY);
    }
    public Task<IReadOnlyList<WorldFeaturePin>> QueryFeaturesAsync(WorldDimension dimension, int minBlockX, int minBlockZ,
        int maxBlockX, int maxBlockZ, FeatureFilter filter, CancellationToken ct) =>
        Task.Run<IReadOnlyList<WorldFeaturePin>>(() =>
        {
            using var lease = pool.Rent(dimension, ct);
            var g = lease.Handle;
            var result = new List<WorldFeaturePin>();
            int limit = Math.Clamp(filter.MaxCount, 1, 256);
            int midX = (int)(((long)minBlockX + maxBlockX) >> 1);
            int midZ = (int)(((long)minBlockZ + maxBlockZ) >> 1);
            int[] pairs = new int[512];
            var groups = new List<WorldFeaturePin[]>();
            foreach (int type in filter.Types.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                if (!InDimension(type, dimension)) continue;
                int x0 = Math.Max(-30000000, minBlockX), z0 = Math.Max(-30000000, minBlockZ);
                int x1 = Math.Min(30000000, maxBlockX), z1 = Math.Min(30000000, maxBlockZ);
                // Keep dense single-chunk feature scans bounded even on a wide monitor.
                if (type is 14 or 15 or 16 or 17 or 21 or 22)
                {
                    x0 = Math.Max(x0, midX - 1360); z0 = Math.Max(z0, midZ - 1360);
                    x1 = Math.Min(x1, midX + 1360); z1 = Math.Min(z1, midZ + 1360);
                }
                int count = pcl_cb_find_structures(g, type, x0, z0, x1, z1, pairs, pairs.Length / 2);
                if (count == 0) continue;
                var points = new WorldFeaturePin[count];
                for (int i = 0; i < count; i++) points[i] = new(pairs[i * 2], pairs[i * 2 + 1], Structures[type], type);
                groups.Add(points.OrderBy(p => Distance(p.X, p.Z, midX, midZ)).ToArray());
            }
            // Give every enabled structure a chance to appear before spending the remaining pin budget.
            for (int i = 0; result.Count < limit && groups.Any(group => group.Length > i); i++)
                foreach (var group in groups) if (group.Length > i && result.Count < limit) result.Add(group[i]);
            return result;
        }, ct);
}
