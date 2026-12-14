using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class SignalReturn : Control
{
    private static readonly PathGeometry Route = Geometry.Parse("M5,8 L16,8 L27,2 L47,2 L47,5 L28,5 L17,11 L5,11 Z").GetFlattenedPathGeometry();
    private readonly EllipseGeometry signal = new(new Point(5, 8), 2, 2);
    private readonly CompositionMotionClock clock = new();
    private double lastFrame;
    private double phase;

    static SignalReturn() => Route.Freeze();

    public SignalReturn()
    {
        Loaded += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => Refresh();
        Unloaded += (_, _) => clock.Stop();
    }

    private void Refresh()
    {
        if (!IsLoaded || !IsVisible || !MotionPreferences.AllowsAnimation)
        {
            clock.Stop();
            phase = 0;
            MoveSignal();
        }
        else if (!clock.IsSubscribed)
        {
            lastFrame = clock.TimestampSeconds;
            clock.Start(Advance);
        }
    }

    private void Advance(double now)
    {
        if (!IsVisible || !MotionPreferences.AllowsAnimation)
        {
            Refresh();
            return;
        }
        phase = (phase + (now - lastFrame) * MotionPreferences.PlaybackRate / 1.65) % 1;
        lastFrame = now;
        MoveSignal();
    }

    private void MoveSignal()
    {
        Route.GetPointAtFractionLength(phase, out var point, out _);
        signal.Center = point;
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        context.PushOpacity(.33);
        context.DrawGeometry(null, new Pen(Foreground, 1), Route);
        context.Pop();
        context.DrawGeometry(Foreground, null, signal);
    }
}
