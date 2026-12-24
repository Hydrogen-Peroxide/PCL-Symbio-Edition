// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using PCLLF.WorldPreview.Core;
using Point = System.Windows.Point;

namespace PCLLF.WorldPreview.Wpf;

public sealed partial class HybridMapViewport
{
    static readonly Typeface FontFace = new("Microsoft YaHei UI");
    static readonly SolidColorBrush Badge = Freeze(new SolidColorBrush(Color.FromArgb(205, 25, 30, 39)));
    static readonly SolidColorBrush Line = Freeze(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)));
    static readonly Pen Stroke = Freeze(new Pen(Badge, 1.4));
    static readonly Pen GridPen = Freeze(new Pen(Line, .75));
    static readonly Brush Mark = Freeze(new SolidColorBrush(Color.FromRgb(254, 207, 94)));
    static T Freeze<T>(T resource) where T : Freezable { resource.Freeze(); return resource; }
    readonly List<(Point Location, MapSelection Pin)> targets = [];
    public IReadOnlyDictionary<int, string>? BiomeLegend { get; set; }
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (disposed || ActualWidth <= 0 || ActualHeight <= 0) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double left = camera.X - ActualWidth * Scale / 2, top = camera.Z - ActualHeight * Scale / 2;
        var frame = Is3D ? Frame : null;
        if (frame != null) dc.DrawImage(frame.Image, new Rect(RenderSize));
        else foreach (var key in visible)
        {
            if (key.Dimension == Dimension) layer.Draw(dc, key, left, top, Scale, dpi);
        }
        Point? Project(int x, int z, int? y = null)
        {
            if (frame == null) return new Point((x - left) / Scale, (z - top) / Scale);
            var volume = (PCLLF.WorldPreview.Core.VoxelEngine.ChunkedVoxelVolume)frame.View.Volume;
            int localX = x - volume.OriginX, localZ = z - volume.OriginZ;
            if (!y.HasValue)
            {
                var slot = volume.Column(localX, localZ);
                int h = slot?.ColumnMaxY[(z & 15) * 16 + (x & 15)] ?? short.MinValue;
                y = h == short.MinValue ? GroundY : Math.Min(Slice, h) + 1;
            }
            if (HybridMapCamera.Project(frame.View.Camera, new Vector3(localX, y.Value, localZ)) is not { } p) return null;
            return new Point(p.U * ActualWidth, p.V * ActualHeight);
        }
        if (GridLines && Scale <= 2)
        {
            int size = (int)(Math.Max(ActualWidth, ActualHeight) * Scale * 1.5) + 48;
            for (int i = -size >> 4; i <= size >> 4; i++)
            {
                int x = ((X >> 4) + i) << 4, z = ((Z >> 4) + i) << 4;
                if (Project(x, Z - size, GroundY) is { } a && Project(x, Z + size, GroundY) is { } b) dc.DrawLine(GridPen, a, b);
                if (Project(X - size, z, GroundY) is { } c && Project(X + size, z, GroundY) is { } d) dc.DrawLine(GridPen, c, d);
            }
        }
        targets.Clear();
        var occupied = new List<Rect>();
        void Label(Point p, string label, bool biome = false)
        {
            if (occupied.Count >= 60) return;
            var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, FontFace,
                biome ? 11 : 12, Brushes.White, dpi)
            { MaxTextWidth = 160, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            var rect = new Rect(p.X + (biome ? -text.Width / 2 : 9), p.Y - 11, text.Width + 12, 22);
            rect.X = Math.Max(2, Math.Min(rect.X, ActualWidth - rect.Width - 3));
            foreach (var other in occupied) if (rect.IntersectsWith(other)) return;
            dc.DrawRoundedRectangle(Badge, null, rect, 6, 6);
            dc.DrawText(text, new(rect.Left + 6, rect.Top + (22 - text.Height) / 2));
            rect.Inflate(5, 3);
            occupied.Add(rect);
        }
        void Pin(int x, int z, string name, Brush brush, int? y = null, bool selected = false)
        {
            if (Project(x, z, y) is not { } p || p.X < 5 || p.X > ActualWidth - 5 || p.Y < 10 || p.Y > ActualHeight - 10) return;
            targets.Add((p, new(x, y ?? Altitude(x, z), z, name)));
            dc.DrawEllipse(brush, Stroke, p, 5, 5);
            if (selected) dc.DrawEllipse(null, new Pen(Brushes.White, 2), p, 9, 9);
            Label(p, name);
        }
        if (Selection is { } point) Pin(point.X, point.Z, point.Name, Brushes.OrangeRed, point.Y, true);
        foreach (var bookmark in bookmarks) if (bookmark.Dimension == Dimension)
            Pin(bookmark.X, bookmark.Z, bookmark.Note, Brushes.LightSkyBlue, bookmark.Y);
        foreach (var pin in pins) Pin(pin.X, pin.Z, pin.Type > 0 && StructureName != null ? StructureName(pin.Type) : pin.Label, pin.Type <= 0 ? Brushes.White : Mark);
        if (BiomeLabels && BiomeLegend is { } names)
        {
            var seen = new HashSet<int>();
            foreach (var key in visible)
            {
                if (layer.Get(key)?.Data is not { Biomes: { } biomes } data) continue;
                int n = data.Size;
                for (int j = n / 4; j < n; j += n / 2) for (int i = n / 4; i < n; i += n / 2)
                {
                    int id = biomes[j * n + i];
                    if (seen.Contains(id) || !names.TryGetValue(id, out var name)) continue;
                    int bx = (key.TileX * n + i) << key.ZoomLevel, bz = (key.TileZ * n + j) << key.ZoomLevel;
                    if (Project(bx, bz) is not { } p || p.X < 30 || p.X > ActualWidth - 30 || p.Y < 12 || p.Y > ActualHeight - 12) continue;
                    Label(p, name, true);
                    seen.Add(id);
                }
            }
        }
    }
    int Altitude(int x, int z)
    {
        var slot = chunks?.Get(new(Dimension, x >> 4, z >> 4));
        var h = slot?.ColumnMaxY[(z & 15) * 16 + (x & 15)];
        return h is null or short.MinValue ? GroundY : Math.Min(h.Value, Slice) + 1;
    }
}
