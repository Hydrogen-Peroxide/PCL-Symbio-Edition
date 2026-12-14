using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCLLF.Wpf.Motion;

namespace PCL;

internal sealed class PlaybackWave : Control
{
    private const double MinimumVisibleStep = .15;
    private static readonly Geometry Bars = CreateBars();
    private static readonly double WaveWidth = Bars.Bounds.Right;
    private readonly RectangleGeometry playedClip = new();
    private readonly DrawingGroup played = new();
    private readonly GeometryDrawing foreground = new() { Geometry = Bars };
    private readonly SpringMotion progress;

    public PlaybackWave()
    {
        IsHitTestVisible = false;
        played.ClipGeometry = playedClip;
        played.Children.Add(foreground);
        progress = new SpringMotion(this, 0, SetClip, MotionTokens.Reveal);
    }

    public void Update(double value)
    {
        var previous = progress.Target;
        var snap = value < previous || ModAnimation.AniExitsAnyControl() || !MotionPreferences.AllowsAnimation;
        if (value == previous && (!snap || !progress.IsRunning)) return;
        // 播放中的采样间隔远小于波形的可见变化，累计后再启动插值。
        if (!snap && value < 1 && (value - previous) * WaveWidth < MinimumVisibleStep) return;
        progress.Retarget(value, snap);
    }

    private void SetClip(double value) =>
        playedClip.Rect = new Rect(0, 0, WaveWidth * Math.Clamp(value, 0, 1), 12);

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ForegroundProperty) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        foreground.Brush = Foreground;
        context.PushOpacity(.32);
        context.DrawGeometry(Foreground, null, Bars);
        context.Pop();
        context.DrawDrawing(played);
    }

    private static Geometry CreateBars()
    {
        var geometry = new GeometryGroup();
        double[] heights = [4, 7, 10, 6, 12, 8, 5];
        for (var i = 0; i < heights.Length; i++)
        {
            var height = heights[i];
            geometry.Children.Add(new RectangleGeometry(new Rect(4 * i, (12 - height) / 2, 2.5, height), 1.25, 1.25));
        }
        geometry.Freeze();
        return geometry;
    }
}
