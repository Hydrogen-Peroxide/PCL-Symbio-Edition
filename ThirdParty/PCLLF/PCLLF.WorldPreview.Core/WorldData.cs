// SPDX-License-Identifier: MPL-2.0
#nullable enable
namespace PCLLF.WorldPreview.Core;

public enum WorldDimension { Overworld = 0, Nether = -1, End = 1 }
public enum ChunkFidelity { ApproximateHeightmap, FullBlocks }
public enum ChunkStatus { Missing, Loaded, TransientCorrupt }
public readonly record struct TileKey(WorldDimension Dimension, int ZoomLevel, int TileX, int TileZ, int SliceY);
public readonly record struct ChunkKey(WorldDimension Dimension, int ChunkX, int ChunkZ);
public readonly record struct WorldFeaturePin(int X, int Z, string Label, int Type = 0);
public readonly record struct WorldPointProbe(string Block, string Biome, int? Height);
public readonly record struct TileRenderOptions(bool Shade = true, bool Slime = false);
public readonly record struct FeatureFilter(IReadOnlyList<int> Types, int MaxCount = 128);
public sealed record WorldTilePixels(int[] Bgra, int Size, int LoadedChunks = 0, int SkippedChunks = 0)
{
    // Never infer exploration from the colour. A generated void / air-only column is known too.
    public short[]? Heights { get; init; }
    public int[]? Biomes { get; init; }
    public byte[]? Explored { get; init; }
    public int CacheHits { get; init; }
    public long Bytes => 128 + 4L * Bgra.Length + (Heights?.Length ?? 0) * 2L +
        (Biomes?.Length ?? 0) * 4L + (Explored?.Length ?? 0);
}

public readonly record struct WorldHeight(int Min, int Max, int Surface)
{
    public static WorldHeight For(WorldDimension dim, bool legacy = false) => dim switch
    {
        WorldDimension.Nether => new(0, 127, 110),
        WorldDimension.End => new(0, 255, 255),
        _ => legacy ? new(0, 255, 255) : new(-64, 319, 319)
    };
}

public static class BiomeKey
{
    public static string Short(string id) => id.StartsWith("minecraft:", StringComparison.Ordinal) ? id[10..] : id;
    // Stable across processes, unlike string.GetHashCode. Zero represents an unknown biome.
    public static int Of(string? id)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        var text = id.AsSpan();
        if (text.StartsWith("minecraft:")) text = text[10..];
        uint h = 2166136261;
        foreach (char c in text) h = unchecked((h ^ c) * 16777619);
        return (int)(h | 1);
    }
}
public interface IWorldTileSource : IDisposable
{
    string SourceId { get; }
    int TilePixelSize { get; }
    bool SupportsYSlice2D { get; }
    Task<WorldTilePixels?> RenderTileAsync(TileKey key, TileRenderOptions options, CancellationToken ct);
    Task<IReadOnlyList<WorldFeaturePin>> QueryFeaturesAsync(WorldDimension dimension, int minBlockX, int minBlockZ,
        int maxBlockX, int maxBlockZ, FeatureFilter filter, CancellationToken ct);
    WorldPointProbe? ProbePoint(WorldDimension dimension, int blockX, int blockZ, int sliceY);
}
public interface IVoxelChunkSource : IDisposable
{
    ChunkFidelity Fidelity { get; }
    Task<ChunkColumnData?> LoadChunkAsync(ChunkKey key, CancellationToken ct);
}

public readonly record struct WorldBlock(string Name, string? Properties = null)
{
    public bool Air => Name is null or "minecraft:air" or "minecraft:cave_air" or "minecraft:void_air" or "minecraft:structure_void";
    public bool Water => Name is "minecraft:water" or "minecraft:bubble_column";
}
public sealed class ChunkColumnData(ChunkKey key, int version)
{
    internal sealed record Section(int Y, WorldBlock[] Palette, ushort[]? Blocks, string[] Biomes, ushort[]? Cells, byte[]? Light = null)
    {
        public WorldBlock Get(int x, int y, int z) => Palette[Blocks?[(y & 15) * 256 + (z & 15) * 16 + (x & 15)] ?? 0];
    }
    internal readonly Dictionary<int, Section> Sections = new();
    internal ushort[]? SurfaceHeights, OceanFloor;
    internal int HeightBase;
    internal string[]? LegacyBiomes;
    public ChunkFidelity Fidelity { get; internal set; } = ChunkFidelity.FullBlocks;
    internal int? SurfaceSlice { get; private set; }
    // For distant columns retain all sections intersecting the visible relief, including
    // the walls below it. Moving closer promotes the column to its full vertical extent.
    internal ChunkColumnData SurfaceBand(int ceiling)
    {
        int low = int.MaxValue, high = int.MinValue;
        for (int i = 0; i < 256; i++)
        {
            var top = Top(i & 15, i >> 4, ceiling);
            if (top.Block.Air) continue;
            low = Math.Min(low, top.Y - top.Water);
            high = Math.Max(high, top.Y);
        }
        var band = new ChunkColumnData(Key, DataVersion)
        {
            Fidelity = Fidelity,
            HeightBase = HeightBase,
            LegacyBiomes = LegacyBiomes,
            SurfaceSlice = ceiling
        };
        if (high == int.MinValue) return band;
        foreach (var (sy, section) in Sections)
            if (sy >= ((low - 12) >> 4) && sy <= ((high + 1) >> 4)) band.Sections.Add(sy, section);
        return band;
    }
    public IEnumerable<WorldBlock> States => Sections.Values.SelectMany(s => s.Palette);
    public ChunkKey Key => key;
    public int DataVersion => version;
    public int MinY => Sections.Count == 0 ? 0 : Sections.Keys.Min() * 16;
    public int MaxY => Sections.Count == 0 ? 0 : Sections.Keys.Max() * 16 + 15;
    public long Bytes => 1024 + (LegacyBiomes?.Length ?? 0) * 8L + (SurfaceHeights?.Length ?? 0) * 2L + (OceanFloor?.Length ?? 0) * 2L +
        Sections.Values.Sum(s => 160L + (s.Light?.Length ?? 0) + 2L * (s.Blocks?.Length ?? 0) +
        s.Palette.Sum(b => 80L + (b.Name.Length + (b.Properties?.Length ?? 0)) * 2) + s.Biomes.Sum(b => 32L + b.Length * 2) + (s.Cells?.Length ?? 0) * 2);
    public WorldBlock BlockAt(int x, int y, int z) => Sections.TryGetValue(y >> 4, out var section) ? section.Get(x, y, z) : default;
    public string BiomeAt(int x, int y, int z)
    {
        if (LegacyBiomes is { Length: 256 } plane) return plane[(z & 15) * 16 + (x & 15)];
        if (LegacyBiomes is { Length: 1024 } grid) return grid[Math.Clamp(y >> 2, 0, 63) * 16 + ((z & 15) >> 2) * 4 + ((x & 15) >> 2)];
        if (!Sections.TryGetValue(y >> 4, out var section) || section.Biomes.Length == 0) return "";
        int index = ((y & 15) >> 2) * 16 + ((z & 15) >> 2) * 4 + ((x & 15) >> 2);
        return section.Biomes[section.Cells?[index] ?? 0];
    }

    public (WorldBlock Block, int Y, int Water) Top(int x, int z, int ceiling = int.MaxValue)
    {
        int column = (z & 15) * 16 + (x & 15);
        if (SurfaceHeights is { } heights && heights[column] > 0)
        {
            int surface = HeightBase + heights[column] - 1;
            if (surface <= ceiling)
            {
                var value = BlockAt(x, surface, z);
                if (!value.Air)
                {
                    if (!value.Water) return (value, surface, 0);
                    if (OceanFloor is { } floor && floor[column] < heights[column])
                        return (value, surface, Math.Min(20, heights[column] - floor[column]));
                }
            }
        }
        int top = int.MinValue;
        WorldBlock block = default;
        // Descending sections; skip air palettes without walking their voxels.
        foreach (var section in Ordered)
        {
            int floor = section.Y * 16;
            if (floor > ceiling || (section.Blocks == null && section.Palette[0].Air)) continue;
            for (int y = Math.Min(floor + 15, ceiling); y >= floor; y--)
            {
                var value = section.Get(x, y, z);
                if (value.Air) continue;
                if (!value.Water) return top == int.MinValue ? (value, y, 0) : (block, top, top - y);
                if (top == int.MinValue) { top = y; block = value; }
                if (top - y >= 20) return (block, top, 20);
            }
        }
        return (block, top, top == int.MinValue ? 0 : 20);
    }
    private Section[]? ordered;
    private Section[] Ordered => ordered ??= Sections.Values.OrderByDescending(s => s.Y).ToArray();
}
