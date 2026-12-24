// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Numerics;
using PCLLF.WorldPreview.Core;
using PCLLF.WorldPreview.Core.VoxelEngine;

namespace PCLLF.WorldPreview.Wpf;

/// <summary>The far-field samples the very same surface cache as the overhead map. All coordinates
/// are relative to the current center chunk until the tile lookup.</summary>
internal sealed class MapHorizon : IVoxelBackground
{
    readonly TilePyramidLayer.Tile?[] tiles;
    readonly int x0, z0, width, height, shift, mask, level, originX, originZ;
    readonly float ground, reach;
    readonly int top;
    public MapHorizon(TilePyramidLayer layer, TileKey[] keys, ChunkedVoxelVolume volume, float ground, int top)
    {
        this.ground = ground;
        this.top = top;
        originX = volume.OriginX;
        originZ = volume.OriginZ;
        reach = -volume.Bounds.MinX;
        level = keys[0].ZoomLevel;
        shift = BitOperations.Log2((uint)layer.Size);
        mask = layer.Size - 1;
        x0 = keys.Min(k => k.TileX); z0 = keys.Min(k => k.TileZ);
        width = keys.Max(k => k.TileX) - x0 + 1;
        height = keys.Max(k => k.TileZ) - z0 + 1;
        tiles = new TilePyramidLayer.Tile?[width * height];
        foreach (var key in keys) tiles[(key.TileZ - z0) * width + key.TileX - x0] = layer.Get(key);
    }
    int At(float localX, float localZ, out int y)
    {
        int x = (originX + (int)MathF.Floor(localX)) >> level;
        int z = (originZ + (int)MathF.Floor(localZ)) >> level;
        int tx = (x >> shift) - x0, tz = (z >> shift) - z0;
        y = short.MinValue;
        if ((uint)tx >= width || (uint)tz >= height || tiles[tz * width + tx] is not { Display: { } pixels } tile) return 0;
        int i = ((z & mask) << shift) + (x & mask);
        y = tile.Data?.Heights?[i] ?? short.MinValue;
        return pixels[i];
    }
    public int Sample(Vector3 origin, Vector3 direction)
    {
        if (direction.Y > -.001f) return 0;
        float t = (ground - origin.Y) / direction.Y;
        if (t < 0) return 0;
        var point = origin + direction * t;
        int color = At(point.X, point.Z, out int y);
        // Reproject the height field to preserve the terrain's relief past the block window.
        if (y != short.MinValue)
        {
            float next = (Math.Min(y, top) + 1 - origin.Y) / direction.Y;
            var sample = origin + direction * next;
            int candidate = At(sample.X, sample.Z, out _);
            if (candidate != 0) color = candidate;
        }
        if (color == 0) return 0;
        float fog = Math.Clamp((Math.Max(Math.Abs(point.X), Math.Abs(point.Z)) - reach * .7f) / 600, .02f, .28f);
        int a = (int)((uint)color >> 24);
        int Channel(int shift, float fogColor) => (int)(((color >> shift) & 255) * (1 - fog) + fogColor * fog * (a / 255f)) << shift;
        return (a << 24) | Channel(16, 174) | Channel(8, 200) | Channel(0, 220);
    }
    public float Haze(Vector3 p)
    {
        float edge = Math.Max(Math.Abs(p.X - 8), Math.Abs(p.Z - 8)) - (reach + 8);
        return edge > -.001f ? 1 : Math.Clamp((edge + 24) / 24, 0, .98f);
    }
    internal (int X, int Z, int W, int H, int Zoom, int Ground, int Reach) Parameters =>
        (x0 << shift, z0 << shift, width << shift, height << shift, level, (int)ground, (int)reach);
    internal bool SameTexture(MapHorizon other) =>
        width == other.width && height == other.height && tiles.AsSpan().SequenceEqual(other.tiles);
    internal void Pack(Span<int> colors, Span<int> heights)
    {
        colors.Clear();
        heights.Fill(short.MinValue);
        int n = 1 << shift;
        for (int i = 0; i < tiles.Length; i++)
        {
            if (tiles[i] is not { Display: { } display } tile) continue;
            int start = i / width * n * n * width + i % width * n;
            for (int j = 0; j < n; j++)
            {
                int dst = start + j * width * n;
                display.AsSpan(j * n, n).CopyTo(colors[dst..]);
                if (tile.Data?.Heights is { } y) for (int k = 0; k < n; k++) heights[dst + k] = y[j * n + k];
            }
        }
    }
}
