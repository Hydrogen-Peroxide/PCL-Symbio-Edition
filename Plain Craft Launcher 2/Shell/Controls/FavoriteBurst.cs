using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using PCLLF.Wpf.Motion;

namespace PCL;

internal sealed class FavoriteBurst : Adorner
{
    private const int SparkCount = 6;
    private readonly FrameworkElement glyph;
    private readonly AdornerLayer layer;
    private readonly CompositionMotionClock clock = new();
    private readonly DrawingGroup drawing = new();
    private readonly DrawingGroup haloLayer = new();
    private readonly DrawingGroup sparkLayer = new();
    private readonly EllipseGeometry halo = new();
    private readonly EllipseGeometry[] sparks = new EllipseGeometry[SparkCount];
    private double elapsed;
    private double lastFrame;

    private FavoriteBurst(FrameworkElement glyph, AdornerLayer layer, Brush brush) : base(glyph)
    {
        this.glyph = glyph;
        this.layer = layer;
        IsHitTestVisible = false;
        haloLayer.Children.Add(new GeometryDrawing(null, new Pen(brush, 1.6), halo));
        drawing.Children.Add(haloLayer);
        drawing.Children.Add(sparkLayer);
        for (var i = 0; i < sparks.Length; i++)
        {
            sparks[i] = new EllipseGeometry();
            sparkLayer.Children.Add(new GeometryDrawing(brush, null, sparks[i]));
        }
        glyph.Unloaded += GlyphUnloaded;
    }

    public static void Play(FrameworkElement glyph, Brush brush)
    {
        if (AdornerLayer.GetAdornerLayer(glyph) is not { } layer) return;
        var burst = layer.GetAdorners(glyph)?.OfType<FavoriteBurst>().FirstOrDefault();
        if (burst is null)
        {
            burst = new FavoriteBurst(glyph, layer, brush);
            layer.Add(burst);
        }
        burst.elapsed = 0;
        burst.lastFrame = burst.clock.TimestampSeconds;
        burst.ApplyFrame();
        if (!burst.clock.IsSubscribed) burst.clock.Start(burst.Advance);
    }

    protected override void OnRender(DrawingContext drawingContext) => drawingContext.DrawDrawing(drawing);

    private void Advance(double now)
    {
        elapsed += (now - lastFrame) * MotionPreferences.PlaybackRate;
        lastFrame = now;
        if (elapsed >= .47 || !glyph.IsVisible || !MotionPreferences.AllowsAnimation)
        {
            Stop();
            return;
        }
        ApplyFrame();
    }

    private void ApplyFrame()
    {
        var center = new Point(glyph.ActualWidth / 2, glyph.ActualHeight / 2);
        var progress = Math.Clamp(elapsed / .42, 0, 1);
        var remaining = 1 - progress;
        halo.Center = center;
        halo.RadiusX = halo.RadiusY = 6 + (1 - remaining * remaining) * 18;
        haloLayer.Opacity = remaining * .75;

        var sparkProgress = Math.Clamp((elapsed - .05) / .42, 0, 1);
        var travel = 1 - Math.Pow(1 - sparkProgress, 3);
        sparkLayer.Opacity = elapsed < .05 ? 0 : 1 - sparkProgress;
        for (var i = 0; i < sparks.Length; i++)
        {
            var angle = i * Math.Tau / sparks.Length + .23;
            var distance = 5 + travel * (i % 2 == 0 ? 20 : 15);
            sparks[i].Center = center + new Vector(Math.Cos(angle), Math.Sin(angle)) * distance;
            sparks[i].RadiusX = sparks[i].RadiusY = 2.2 - 1.5 * sparkProgress;
        }
    }

    private void GlyphUnloaded(object sender, RoutedEventArgs e) => Stop();

    private void Stop()
    {
        clock.Stop();
        glyph.Unloaded -= GlyphUnloaded;
        layer.Remove(this);
    }
}
