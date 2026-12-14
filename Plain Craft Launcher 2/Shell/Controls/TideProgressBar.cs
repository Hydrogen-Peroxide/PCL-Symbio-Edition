using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class TideProgressBar : ProgressBar
{
    private static readonly SpringParameters LevelSpring = new(.34, 1, .001, .008);

    private readonly RectangleGeometry track = new();
    private readonly GeometryDrawing trackDrawing = new();
    private readonly GeometryDrawing front = new();
    private readonly GeometryDrawing back = new();
    private readonly WaveEdge frontEdge = new();
    private readonly WaveEdge backEdge = new();
    private readonly DrawingGroup drawing = new();
    private readonly CompositionMotionClock sweep = new();
    private readonly SpringMotion level;
    private double sweepStart;
    private double phase;

    public TideProgressBar()
    {
        trackDrawing.Geometry = track;
        front.Geometry = frontEdge.Geometry;
        back.Geometry = backEdge.Geometry;
        drawing.ClipGeometry = track;
        drawing.Children.Add(trackDrawing);
        drawing.Children.Add(new DrawingGroup { Opacity = .35, Children = { back } });
        drawing.Children.Add(front);
        level = new SpringMotion(this, 0, DrawLevel, LevelSpring);
        SetResourceReference(StyleProperty, "SyProgress");
        Loaded += (_, _) => UpdateMode();
        IsVisibleChanged += (_, _) => UpdateMode();
        Unloaded += (_, _) => sweep.Stop();
    }

    private double Fraction => Maximum > Minimum ? (Value - Minimum) / (Maximum - Minimum) : 0;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (level is null) return;

        if (e.Property == IsIndeterminateProperty) UpdateMode();
        else if (e.Property == ValueProperty || e.Property == MinimumProperty || e.Property == MaximumProperty)
        {
            if (!IsIndeterminate) level.Retarget(Fraction, ModAnimation.AniExitsAnyControl());
        }
        else if (e.Property == ForegroundProperty || e.Property == BackgroundProperty) InvalidateVisual();
    }

    private void UpdateMode()
    {
        if (!IsIndeterminate)
        {
            var wasSweeping = sweep.IsSubscribed;
            sweep.Stop();
            level.Retarget(Fraction, wasSweeping || !IsVisible || ModAnimation.AniExitsAnyControl());
            DrawLevel(level.Value);
            return;
        }

        level.Snap(Fraction);
        if (IsLoaded && IsVisible && MotionPreferences.AllowsAnimation)
        {
            if (!sweep.IsSubscribed)
            {
                phase = 0;
                sweepStart = sweep.TimestampSeconds;
                sweep.Start(SweepFrame);
            }
        }
        else
        {
            sweep.Stop();
            DrawSweep();
        }
    }

    private void SweepFrame(double now)
    {
        if (!MotionPreferences.AllowsAnimation || !IsVisible)
        {
            sweep.Stop();
            DrawSweep();
            return;
        }
        phase = (phase + (now - sweepStart) * MotionPreferences.PlaybackRate / 1.35) % 1;
        sweepStart = now;
        DrawSweep();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        var radius = RenderSize.Height / 2;
        track.Rect = new Rect(RenderSize);
        track.RadiusX = track.RadiusY = radius;
        if (IsIndeterminate) DrawSweep();
        else DrawLevel(level.Value);
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        trackDrawing.Brush = Background;
        front.Brush = back.Brush = Foreground;
        context.DrawDrawing(drawing);
    }

    private void DrawLevel(double value)
    {
        if (IsIndeterminate) return;
        var end = ActualWidth * Math.Clamp(value, 0, 1);
        // 水沿只在追赶新进度时起伏，静止后收成平直边缘。
        var wave = Math.Clamp(Math.Abs(value - Fraction) * 28, 0, ActualHeight);
        frontEdge.Move(0, end, ActualHeight, wave);
        backEdge.Move(0, end + Math.Min(wave, end), ActualHeight, -wave);
    }

    private void DrawSweep()
    {
        var width = ActualWidth * .26;
        var start = sweep.IsSubscribed ? (ActualWidth + width) * phase - width : (ActualWidth - width) / 2;
        var wave = sweep.IsSubscribed ? ActualHeight * .85 : 0;
        frontEdge.Move(start, start + width, ActualHeight, wave);
        backEdge.Move(start, start + width + wave, ActualHeight, -wave);
    }

    private sealed class WaveEdge
    {
        private readonly PathFigure figure = new() { IsClosed = true };
        private readonly LineSegment top = new();
        private readonly BezierSegment edge = new();
        private readonly LineSegment bottom = new();

        public PathGeometry Geometry { get; } = new();

        public WaveEdge()
        {
            figure.Segments.Add(top);
            figure.Segments.Add(edge);
            figure.Segments.Add(bottom);
            Geometry.Figures.Add(figure);
        }

        public void Move(double left, double right, double height, double wave)
        {
            var bend = Math.Clamp(wave, -(right - left), right - left);
            figure.StartPoint = new Point(left, 0);
            top.Point = new Point(right, 0);
            edge.Point1 = new Point(right + bend, height * .25);
            edge.Point2 = new Point(right - bend, height * .75);
            edge.Point3 = new Point(right, height);
            bottom.Point = new Point(left, height);
        }
    }
}
