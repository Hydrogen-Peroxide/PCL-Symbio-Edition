using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class ButtonRipple : FrameworkElement
{
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(
        nameof(Brush), typeof(Brush), typeof(ButtonRipple));

    public static readonly DependencyProperty CornerRadiusProperty = Border.CornerRadiusProperty.AddOwner(typeof(ButtonRipple),
        new PropertyMetadata(default(CornerRadius)));

    [ThreadStatic] private static Wave? spare;
    [ThreadStatic] private static bool warmupScheduled;
    private static event Action? MotionDisabled;
    private Wave? active;
    private ButtonBase? button;

    public Brush? Brush { get => (Brush?)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public CornerRadius CornerRadius { get => (CornerRadius)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    static ButtonRipple()
    {
        SystemParameters.StaticPropertyChanged += OnSystemMotionChanged;
    }

    public ButtonRipple()
    {
        IsHitTestVisible = false;
        Loaded += Attach;
        Unloaded += Detach;
        IsVisibleChanged += StopWhenUnavailable;
        IsEnabledChanged += StopWhenUnavailable;
    }

    internal static void StopActiveRipples() => ModBase.RunInUi(() => MotionDisabled?.Invoke());

    private static void OnSystemMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))
            ModBase.RunInUi(() => { if (!MotionPreferences.AllowsAnimation) MotionDisabled?.Invoke(); });
    }

    private void Attach(object sender, RoutedEventArgs e)
    {
        if (button is not null || TemplatedParent is not ButtonBase owner) return;
        button = owner;
        button.PreviewMouseLeftButtonDown += OnPress;
        button.PreviewKeyDown += OnKeyPress;

        // 首个常用画刷在空闲时预热；其他按钮共用这一份，不随列表长度增加。
        if (warmupScheduled || Brush is not { IsFrozen: true } brush || !IsVisible) return;
        warmupScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (spare is null && MotionDisabled is null && MotionPreferences.AllowsAnimation)
                spare = new Wave(brush, MotionPreferences.FrameRateLimit);
        }));
    }

    private void Detach(object sender, RoutedEventArgs e)
    {
        Stop();
        if (button is null) return;
        button.PreviewMouseLeftButtonDown -= OnPress;
        button.PreviewKeyDown -= OnKeyPress;
        button = null;
    }

    private void OnPress(object sender, MouseButtonEventArgs e) => Play(e.GetPosition(this));

    private void OnKeyPress(object sender, KeyEventArgs e)
    {
        if (!e.IsRepeat && e.Key is Key.Space or Key.Enter)
            Play(new Point(ActualWidth / 2, ActualHeight / 2));
    }

    private void Play(Point position)
    {
        if (!IsVisible || !IsEnabled || !MotionPreferences.AllowsAnimation ||
            ModAnimation.AniExitsAnyControl() || ActualWidth <= 0 || ActualHeight <= 0 || Brush is not { } brush) return;

        var fps = MotionPreferences.FrameRateLimit;
        if (active is null || !active.Matches(brush, fps))
        {
            Stop();
            if (spare is { } cached && cached.Matches(brush, fps))
            {
                spare = null;
                active = cached;
            }
            else active = new Wave(brush, fps);

            active.Clock.Completed += Finish;
            MotionDisabled += Stop;
            AddVisualChild(active);
        }
        active.Play(position, RenderSize, CornerRadius.TopLeft, brush);
    }

    private void Finish(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, active?.Clock)) Stop();
    }

    private void StopWhenUnavailable(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue) Stop();
    }

    private void Stop()
    {
        if (active is not { } wave) return;
        active = null;
        MotionDisabled -= Stop;
        wave.Clock.Completed -= Finish;
        wave.Clock.Controller!.Stop();
        RemoveVisualChild(wave);
        if (wave.CanCache) spare = wave;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Stop();
    }

    protected override int VisualChildrenCount => active is null ? 0 : 1;

    protected override Visual GetVisualChild(int index) => index == 0 && active is { } wave
        ? wave
        : throw new ArgumentOutOfRangeException(nameof(index));

    private sealed class Wave : ContainerVisual
    {
        private const int RingCount = 3;
        private readonly ContainerVisual rings = new();
        private readonly EllipseGeometry circle = new();
        private readonly RectangleGeometry bounds = new();
        private readonly int frameRate;
        private readonly Brush? frozenSource;
        private readonly List<SolidColorBrush>? inks;
        private readonly double opacity;
        internal bool CanCache => inks is not null || frozenSource is not null;
        internal ClockGroup Clock { get; }

        internal Wave(Brush source, int fps)
        {
            frozenSource = source.IsFrozen ? source : null;
            inks = source is SolidColorBrush ? new(RingCount + 1) : null;
            opacity = source.Opacity;
            frameRate = fps;
            Clip = bounds;
            Children.Add(rings);
            var timeline = new ParallelTimeline { FillBehavior = FillBehavior.Stop };
            Timeline.SetDesiredFrameRate(timeline, fps);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            var duration = new Duration(TimeSpan.FromMilliseconds(460));
            for (var i = 0; i < RingCount; i++)
            {
                var delay = TimeSpan.FromMilliseconds(i * 70);
                var opacity = (.62 - .10 * i) * source.Opacity;
                timeline.Children.Add(new DoubleAnimation(.1, 1, duration) { BeginTime = delay, EasingFunction = ease });
                timeline.Children.Add(new DoubleAnimation(opacity, 0, duration) { BeginTime = delay });
                if (i == 0) timeline.Children.Add(new DoubleAnimation(opacity * .18, 0, duration));
            }
            timeline.Freeze();
            Clock = (ClockGroup)timeline.CreateClock(hasControllableRoot: true);
            Clock.Controller!.Stop();

            var index = 0;
            for (var i = 0; i < RingCount; i++)
            {
                var scale = new ScaleTransform(.1, .1);
                var expand = (AnimationClock)Clock.Children[index++];
                scale.ApplyAnimationClock(ScaleTransform.ScaleXProperty, expand);
                scale.ApplyAnimationClock(ScaleTransform.ScaleYProperty, expand);
                var stroke = CreateBrush(source, (AnimationClock)Clock.Children[index++]);
                var fill = i == 0 ? CreateBrush(source, (AnimationClock)Clock.Children[index++]) : null;
                var ring = new DrawingVisual { Transform = scale };
                using (var drawing = ring.RenderOpen()) drawing.DrawGeometry(fill, new Pen(stroke, 2.2), circle);
                rings.Children.Add(ring);
            }
        }

        private Brush CreateBrush(Brush source, AnimationClock fade)
        {
            var brush = source is SolidColorBrush solid ? new SolidColorBrush(solid.Color) : source.CloneCurrentValue();
            if (brush is SolidColorBrush ink) inks!.Add(ink);
            brush.Opacity = 0;
            brush.ApplyAnimationClock(Brush.OpacityProperty, fade);
            return brush;
        }

        internal bool Matches(Brush brush, int fps) =>
            frameRate == fps && (ReferenceEquals(frozenSource, brush) ||
                (inks is not null && brush is SolidColorBrush && brush.Opacity == opacity));

        internal void Play(Point position, Size size, double corner, Brush brush)
        {
            if (inks is not null && brush is SolidColorBrush solid && inks[0].Color != solid.Color)
                foreach (var ink in inks) ink.Color = solid.Color;
            var x = Math.Clamp(position.X, 0, size.Width);
            var y = Math.Clamp(position.Y, 0, size.Height);
            var dx = Math.Max(x, size.Width - x);
            var dy = Math.Max(y, size.Height - y);
            var radius = Math.Sqrt(dx * dx + dy * dy) * 1.24;
            var rect = new Rect(size);
            if (bounds.Rect != rect) bounds.Rect = rect;
            if (bounds.RadiusX != corner) bounds.RadiusX = bounds.RadiusY = corner;
            if (circle.RadiusX != radius) circle.RadiusX = circle.RadiusY = radius;
            rings.Offset = new Vector(x, y);
            Clock.Controller!.SpeedRatio = MotionPreferences.PlaybackRate;
            Clock.Controller.Begin();
        }
    }
}
