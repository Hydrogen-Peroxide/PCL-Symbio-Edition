// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Collections.Concurrent;

namespace PCLLF.WorldPreview.Core;

public sealed class SaveWorldSource : IWorldTileSource, IVoxelChunkSource
{
    readonly string root;
    readonly WorldFeaturePin? player, spawn;
    readonly WorldDimension playerDimension, spawnDimension;
    readonly ByteLru<ChunkKey, (ulong Stamp, ChunkColumnData Column)> columns = new(24L * 1024 * 1024);
    readonly ConcurrentDictionary<WorldDimension, string> locations = [];
    readonly ConcurrentDictionary<WorldDimension, WorldHeight> heights = [];
    readonly bool legacy;
    volatile bool disposed;
    int generation;
    public SaveWorldSource(string folder, WorldFeaturePin? player = null, WorldFeaturePin? spawn = null,
        WorldDimension playerDimension = WorldDimension.Overworld, bool legacy = false, string? cacheFolder = null,
        WorldDimension spawnDimension = WorldDimension.Overworld)
    {
        root = Path.GetFullPath(folder);
        this.player = player;
        this.spawn = spawn;
        this.playerDimension = playerDimension;
        this.spawnDimension = spawnDimension;
        this.legacy = legacy;
        CacheDirectory = cacheFolder ?? RegionSurfaceCache.WorldFolder(root);
    }
    public string CacheDirectory { get; }
    public string SourceId => root;
    public int TilePixelSize => 128;
    public bool SupportsYSlice2D => true;
    public ChunkFidelity Fidelity => ChunkFidelity.FullBlocks;
    public long ColumnBytes => columns.Bytes;
    public void TrimColumns() { lock (columns) columns.Clear(); }
    public WorldHeight Height(WorldDimension dim) => heights.GetOrAdd(dim, d => WorldHeight.For(d, legacy));

    public void Refresh()
    {
        Interlocked.Increment(ref generation);
        TrimColumns();
        locations.Clear();
        heights.Clear();
    }
    public void Dispose() { disposed = true; Refresh(); }

    string Locate(WorldDimension dim)
    {
        string? Select(params string[] parts)
        {
            string path = root;
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
                if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            }
            return path;
        }
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return "";
        var name = dim switch { WorldDimension.Nether => "the_nether", WorldDimension.End => "the_end", _ => "overworld" };
        return Select("dimensions", "minecraft", name, "region") ??
            (dim == 0 ? Select("region") : Select(dim == WorldDimension.Nether ? "DIM-1" : "DIM1", "region")) ?? "";
    }
    AnvilRegionReader? OpenRegion(WorldDimension dim, int rx, int rz)
    {
        string dir = locations.GetOrAdd(dim, Locate);
        if (dir.Length == 0 || !File.Exists(Path.Combine(dir, $"r.{rx}.{rz}.mca"))) return null;
        try { return new(dir, rx, rz); }
        catch (FileNotFoundException) { return null; }
    }
    static bool Invalid(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or OverflowException or IndexOutOfRangeException;
    void Observe(ChunkColumnData column)
    {
        int min = column.MinY, max = column.MaxY;
        WorldDimension dim = column.Key.Dimension;
        var previous = Height(dim);
        // Empty padding sections above the Nether roof are common; do not make them the default slice.
        if (dim == WorldDimension.Nether && max <= 255) max = 127;
        if (min >= previous.Min && max <= previous.Max) return;
        heights.AddOrUpdate(dim, previous, (_, old) => new(Math.Min(min, old.Min), Math.Max(max, old.Max),
            old.Surface == old.Max ? Math.Max(max, old.Surface) : old.Surface));
    }
    ChunkColumnData? ReadColumn(ChunkKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (disposed) return null;
        int revision = Volatile.Read(ref generation);
        using var reader = OpenRegion(key.Dimension, key.ChunkX >> 5, key.ChunkZ >> 5);
        if (reader == null) return null;
        var stamp = reader.Stamp(key);
        if (stamp == 0) return null;
        if (columns.TryGet(key, out var hit) && hit.Stamp == stamp) return hit.Column;
        var col = reader.Read(key, ct);
        if (col != null)
        {
            lock (columns)
            {
                if (disposed || ct.IsCancellationRequested || revision != Volatile.Read(ref generation)) return null;
                Observe(col);
                columns.Put(key, (stamp, col), col.Bytes);
            }
        }
        return col;
    }
    public (ChunkStatus Status, ChunkColumnData? Data) ReadChunk(ChunkKey key, CancellationToken ct)
    {
        try
        {
            var data = ReadColumn(key, ct);
            return (data == null ? ChunkStatus.Missing : ChunkStatus.Loaded, data);
        }
        catch (Exception ex) when (Invalid(ex)) { return (ChunkStatus.TransientCorrupt, null); }
    }
    public Task<ChunkColumnData?> LoadChunkAsync(ChunkKey key, CancellationToken ct) =>
        Task.Run(() => ReadChunk(key, ct).Data, ct);
    public WorldPointProbe? ProbePoint(WorldDimension dimension, int blockX, int blockZ, int sliceY)
    {
        var col = ReadChunk(new(dimension, blockX >> 4, blockZ >> 4), default).Data;
        if (col == null) return null;
        var top = col.Top(blockX, blockZ, sliceY);
        return new(top.Block.Air ? "minecraft:air" : top.Block.Name,
            col.BiomeAt(blockX, top.Block.Air ? sliceY : top.Y, blockZ), top.Block.Air ? null : top.Y);
    }
    public Task<IReadOnlyList<WorldFeaturePin>> QueryFeaturesAsync(WorldDimension dimension, int minBlockX, int minBlockZ,
        int maxBlockX, int maxBlockZ, FeatureFilter filter, CancellationToken ct)
    {
        List<WorldFeaturePin> pins = [];
        if (playerDimension == dimension && player.HasValue) pins.Add(player.Value);
        if (spawnDimension == dimension && spawn.HasValue) pins.Add(spawn.Value);
        return Task.FromResult<IReadOnlyList<WorldFeaturePin>>(pins);
    }

    public Task<WorldTilePixels?> RenderTileAsync(TileKey key, TileRenderOptions options, CancellationToken ct) =>
        Task.Run(() => Render(key, options, ct), ct);

    WorldTilePixels? Render(TileKey key, TileRenderOptions options, CancellationToken ct)
    {
        if (key.ZoomLevel is < 0 or > 6) throw new ArgumentOutOfRangeException(nameof(key));
        int n = TilePixelSize, step = 1 << key.ZoomLevel, side = n * step / 16;
        int x0 = checked(key.TileX * side), z0 = checked(key.TileZ * side), x1 = x0 + side, z1 = z0 + side;
        var pixels = new int[n * n];
        var elevation = new short[n * n];
        var biomes = new int[n * n];
        var explored = new byte[n * n];
        Array.Fill(elevation, short.MinValue);
        var samples = new SurfaceSamples();
        int loaded = 0, skipped = 0, hits = 0;
        bool cacheSurface = key.SliceY == Height(key.Dimension).Surface;
        for (int rz = z0 >> 5; rz <= (z1 - 1) >> 5; rz++)
            for (int rx = x0 >> 5; rx <= (x1 - 1) >> 5; rx++)
            {
                ct.ThrowIfCancellationRequested();
                if (disposed) return null;
                try
                {
                    using var reader = OpenRegion(key.Dimension, rx, rz);
                    if (reader == null) continue;
                    using var cache = cacheSurface ? RegionSurfaceCache.TryOpen(CacheDirectory, key.Dimension, rx, rz, key.SliceY) : null;
                    int stride = Math.Max(1, step >> 4);
                    for (int z = Math.Max(z0, rz << 5); z < Math.Min(z1, (rz + 1) << 5); z += stride)
                        for (int x = Math.Max(x0, rx << 5); x < Math.Min(x1, (rx + 1) << 5); x += stride)
                        {
                            ct.ThrowIfCancellationRequested();
                            var chunk = new ChunkKey(key.Dimension, x, z);
                            var stamp = reader.Stamp(chunk);
                            // At overview scales, look for any generated chunk inside the pixel footprint.
                            if (stamp == 0 && stride > 1)
                            {
                                for (int a = 1; a < stride * stride && stamp == 0; a++)
                                {
                                    chunk = new(key.Dimension, x + (a % stride), z + a / stride);
                                    stamp = reader.Stamp(chunk);
                                }
                            }
                            if (stamp == 0) continue;
                            try
                            {
                                if (cache?.TryGet(chunk, stamp, samples) == true) hits++;
                                else
                                {
                                    var col = columns.TryGet(chunk, out var hit) && hit.Stamp == stamp ? hit.Column :
                                        reader.Read(chunk, ct, key.SliceY);
                                    if (col == null) continue;
                                    samples.Fill(col, key.SliceY);
                                    cache?.Store(chunk, stamp, samples);
                                }
                                loaded++;
                                int px = (x - x0) * 16 >> key.ZoomLevel, pz = (z - z0) * 16 >> key.ZoomLevel;
                                for (int j = 0; j < 16; j += step) for (int i = 0; i < 16; i += step)
                                {
                                    int target = (pz + (j >> key.ZoomLevel)) * n + px + (i >> key.ZoomLevel);
                                    int source = j * 16 + i;
                                    pixels[target] = samples.Colors[source];
                                    elevation[target] = samples.Heights[source];
                                    biomes[target] = samples.Biomes[source];
                                    explored[target] = 1;
                                }
                            }
                            catch (Exception ex) when (Invalid(ex)) { skipped++; }
                        }
                }
                catch (Exception ex) when (Invalid(ex)) { skipped++; }
            }
        if (loaded + skipped == 0) return null;
        if (options.Shade) Hillshade(pixels, elevation, n);
        return new(pixels, n, loaded, skipped) { Heights = elevation, Biomes = biomes, Explored = explored, CacheHits = hits };
    }

    internal static void Hillshade(int[] pixels, short[] heights, int n)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            if (pixels[i] == 0 || heights[i] == short.MinValue) continue;
            int diff = (i >= n && heights[i - n] != short.MinValue ? heights[i] - heights[i - n] : 0)
                + (i % n != 0 && heights[i - 1] != short.MinValue ? heights[i] - heights[i - 1] : 0);
            int delta = Math.Clamp(diff * 10, -45, 36);
            int Shade(int shift) => Math.Clamp(((pixels[i] >> shift) & 255) + delta, 0, 255) << shift;
            pixels[i] = unchecked((int)0xff000000) | Shade(16) | Shade(8) | Shade(0);
        }
    }

    internal static int Color(WorldBlock block, int water)
    {
        if (block.Water) return 0x478fc6 - Math.Min(water, 18) * 0x020301;
        string s = block.Name;
        if (s.Contains("leaves") || s.Contains("sapling")) return 0x42744a;
        if (s.Contains("grass") || s.Contains("moss") || s.Contains("fern")) return 0x88ae59;
        if (s.Contains("sand") || s.Contains("end_stone") || s.Contains("birch")) return 0xe2d6a0;
        if (s.Contains("ice")) return 0xa4d8ef;
        if (s.Contains("snow") || s.Contains("white_") || s.Contains("quartz")) return 0xeff2f5;
        if (s.Contains("lava") || s.Contains("fire")) return 0xf98130;
        if (s.Contains("nether") || s.Contains("crimson") || s.Contains("red_")) return 0x9a453c;
        if (s.Contains("dirt") || s.Contains("path") || s.Contains("podzol")) return 0x986b4c;
        if (s.Contains("wood") || s.Contains("planks") || s.Contains("log") || s.Contains("oak")) return 0xbd925f;
        if (s.Contains("deep") || s.Contains("black") || s.Contains("obsidian") || s.Contains("bedrock")) return 0x494852;
        if (s.Contains("terracotta") || s.EndsWith(":bricks")) return 0xc27650;
        if (s.Contains("warped") || s.Contains("prismarine")) return 0x368a87;
        return 0x959696;
    }
}
