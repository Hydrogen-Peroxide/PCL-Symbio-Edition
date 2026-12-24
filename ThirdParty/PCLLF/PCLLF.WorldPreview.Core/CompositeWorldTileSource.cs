// SPDX-License-Identifier: MPL-2.0
#nullable enable
namespace PCLLF.WorldPreview.Core;

/// <summary>Preserve the save wherever a real column exists, including known air and End void.</summary>
public sealed class CompositeWorldTileSource(SaveWorldSource save, SeedWorldSource seed) : IWorldTileSource, IVoxelChunkSource
{
    public SaveWorldSource Save => save;
    public SeedWorldSource Seed => seed;
    public string SourceId => save.SourceId;
    public int TilePixelSize => save.TilePixelSize;
    public bool SupportsYSlice2D => true;
    public ChunkFidelity Fidelity => ChunkFidelity.FullBlocks;
    public bool Overlay { get; set; } = true;
    public double Opacity { get; set; } = .65;
    public async Task<WorldTilePixels?> RenderTileAsync(TileKey key, TileRenderOptions options, CancellationToken ct)
    {
        bool show = Overlay;
        double opacity = Math.Clamp(Opacity, 0, 1);
        var data = await save.RenderTileAsync(key, options, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (show && (data?.Explored == null || Array.IndexOf(data.Explored, (byte)0) >= 0))
        {
            var predicted = await seed.RenderTileAsync(key, options with { Slime = false }, ct).ConfigureAwait(false);
            if (predicted != null) data = Merge(data, predicted, opacity);
        }
        if (data != null && options.Slime) SeedWorldSource.TintSlime(key, seed.Seed, data.Bgra, data.Size);
        return data;
    }
    internal static WorldTilePixels Merge(WorldTilePixels? actual, WorldTilePixels predicted, double opacity)
    {
        int n = predicted.Size, pixels = n * n;
        var target = actual ?? new WorldTilePixels(new int[pixels], n)
        {
            Heights = new short[pixels],
            Biomes = new int[pixels],
            Explored = new byte[pixels]
        };
        if (target.Size != n) throw new InvalidDataException();
        for (int i = 0; i < pixels; i++)
        {
            if (target.Explored?[i] == 1 || (uint)target.Bgra[i] >> 24 != 0) continue;
            int color = predicted.Bgra[i];
            int Channel(int shift) => (int)Math.Round(((color >> shift) & 255) * opacity) << shift;
            target.Bgra[i] = Channel(24) | Channel(16) | Channel(8) | Channel(0);
            if (target.Biomes != null) target.Biomes[i] = predicted.Biomes?[i] ?? 0;
            if (target.Heights != null) target.Heights[i] = predicted.Heights?[i] ?? short.MinValue;
        }
        return target;
    }
    public async Task<IReadOnlyList<WorldFeaturePin>> QueryFeaturesAsync(WorldDimension dim, int x0, int z0, int x1, int z1,
        FeatureFilter filter, CancellationToken ct)
    {
        var local = await save.QueryFeaturesAsync(dim, x0, z0, x1, z1, filter, ct).ConfigureAwait(false);
        if (!Overlay) return local;
        var projected = await seed.QueryFeaturesAsync(dim, x0, z0, x1, z1, filter, ct).ConfigureAwait(false);
        return [.. local, .. projected];
    }
    public WorldPointProbe? ProbePoint(WorldDimension dim, int x, int z, int y) =>
        save.ProbePoint(dim, x, z, y) ?? (Overlay ? seed.ProbePoint(dim, x, z, y) : null);
    public async Task<ChunkColumnData?> LoadChunkAsync(ChunkKey key, CancellationToken ct)
    {
        var local = await Task.Run(() => save.ReadChunk(key, ct), ct).ConfigureAwait(false);
        if (local.Status != ChunkStatus.Missing || !Overlay) return local.Data;
        return await seed.LoadChunkAsync(key, ct).ConfigureAwait(false);
    }
    public void Dispose() { save.Dispose(); seed.Dispose(); }
}
