// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCLLF.WorldPreview.Core;

namespace PCLLF.WorldPreview.Wpf;

/// <summary>Frozen map tiles shared by the 2D plane and the 3D horizon. Cache payload includes both CPU and WPF pixels.</summary>
internal sealed class TilePyramidLayer(IWorldTileSource source)
{
    const long Limit = 120L * 1024 * 1024;
    readonly ByteLru<TileKey, Tile> cache = new(Limit);
    public long Bytes => cache.Bytes;
    public int Size => source.TilePixelSize;
    public sealed record Tile(WorldTilePixels? Data, BitmapSource? Image, int[]? Display)
    {
        public long Bytes => (Data?.Bytes ?? 0) + 8L * (Display?.Length ?? 0) + 512;
    }
    public readonly record struct Options(bool Slime, bool Borders, int Highlight);
    public void Clear() { lock (cache) cache.Clear(); }
    public Tile? Get(TileKey key) => cache.TryGet(key, out var tile) ? tile : null;
    public async Task<Tile> LoadAsync(TileKey key, Options options, CancellationToken ct)
    {
        if (cache.TryGet(key, out var known)) return known;
        WorldTilePixels? data;
        try
        {
            data = await source.RenderTileAsync(key, new(true, options.Slime), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
        {
            return new(new(new int[Size * Size], Size, 0, 1), null, null);
        }
        ct.ThrowIfCancellationRequested();
        int[]? display = null;
        BitmapSource? image = null;
        if (data != null)
        {
            display = data.Bgra;
            if (data.Biomes is { } biomes && (options.Highlight != 0 || options.Borders))
            {
                display = (int[])display.Clone();
                for (int i = 0; i < display.Length; i++)
                {
                    if (display[i] == 0) continue;
                    int col = display[i], id = biomes[i], a = col & unchecked((int)0xff000000);
                    if (options.Highlight != 0 && options.Highlight != id) display[i] = a | ((col & 0xfcfcfc) >> 2);
                    else if (options.Borders && ((i % Size != 0 && biomes[i - 1] != id) || (i >= Size && biomes[i - Size] != id)))
                        display[i] = a | ((col & 0xfefefe) >> 1);
                }
            }
            image = BitmapSource.Create(Size, Size, 96, 96, PixelFormats.Pbgra32, null, display, Size * 4);
            image.Freeze();
        }
        ct.ThrowIfCancellationRequested();
        var tile = new Tile(data, image, display);
        // A single damaged chunk must not hide its entire 128-pixel tile.
        // Explicit refresh clears partial and missing entries before retrying them.
        lock (cache)
        {
            ct.ThrowIfCancellationRequested();
            cache.Put(key, tile, tile.Bytes);
        }
        return tile;
    }
    public TileKey[] Visible(WorldDimension dim, int slice, double x, double z, double scale, double w, double h, bool oblique, double pitch)
    {
        // Retain a small skirt for the next pan, including the corners when the map is rotated.
        int zoom = (int)Math.Clamp(Math.Floor(Math.Log2(scale)), 0, 6);
        double rx = w * .5 * scale, rz = h * .5 * scale;
        if (oblique)
        {
            double extent = Math.Sqrt(rx * rx + rz * rz) * Math.Min(2.5, 1 / Math.Sin(pitch * Math.PI / 180));
            rx = rz = extent;
        }
        while (zoom < 6 && 4 * rx * rz / Math.Pow(Size << zoom, 2) > 155) zoom++;
        int span = Size << zoom;
        int x0 = (int)Math.Floor((x - rx) / span), x1 = (int)Math.Floor((x + rx) / span);
        int z0 = (int)Math.Floor((z - rz) / span), z1 = (int)Math.Floor((z + rz) / span);
        List<TileKey> keys = [];
        for (int j = z0; j <= z1; j++) for (int i = x0; i <= x1; i++) keys.Add(new(dim, zoom, i, j, slice));
        return keys.OrderBy(k => Math.Abs((k.TileX + .5) * span - x) + Math.Abs((k.TileZ + .5) * span - z)).ToArray();
    }

    // Always project all visible tiles. While switching levels the coarser or finer adjacent
    // level remains visible until the requested tile arrives.
    public void Draw(DrawingContext dc, TileKey key, double left, double top, double scale, double dpi)
    {
        int span = Size << key.ZoomLevel;
        var rect = Rectangle(key.TileX, key.TileZ, span);
        if (Get(key) is { } tile)
        {
            if (tile.Image != null) dc.DrawImage(tile.Image, rect);
            return;
        }
        dc.PushClip(new RectangleGeometry(rect));
        for (int l = 1; l <= 2 && l + key.ZoomLevel <= 6; l++)
        {
            var parent = key with { ZoomLevel = key.ZoomLevel + l, TileX = key.TileX >> l, TileZ = key.TileZ >> l };
            if (Get(parent)?.Image is { } image)
            {
                dc.DrawImage(image, Rectangle(parent.TileX, parent.TileZ, span << l));
                break;
            }
        }
        if (key.ZoomLevel > 0) for (int j = 0; j < 2; j++) for (int i = 0; i < 2; i++)
        {
            var child = key with { ZoomLevel = key.ZoomLevel - 1, TileX = key.TileX * 2 + i, TileZ = key.TileZ * 2 + j };
            if (Get(child)?.Image is { } image) dc.DrawImage(image, Rectangle(child.TileX, child.TileZ, span >> 1));
        }
        dc.Pop();

        Rect Rectangle(int tx, int tz, int width)
        {
            double Round(double v) => Math.Round(v / scale);
            double x = Round(tx * width - left), z = Round(tz * width - top);
            return new(x, z, Round((tx + 1) * width - left) - x, Round((tz + 1) * width - top) - z);
        }
    }
}
