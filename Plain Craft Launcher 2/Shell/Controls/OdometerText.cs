using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class OdometerText : Grid
{
    private readonly TextBlock previous = new() { IsHitTestVisible = false };
    private readonly TextBlock current = new();
    private readonly TranslateTransform previousOffset = new();
    private readonly TranslateTransform currentOffset = new();
    private readonly SpringMotion roll;
    private double lastValue;
    private int direction = 1;
    private bool hasValue;

    public OdometerText()
    {
        ClipToBounds = true;
        previous.RenderTransform = previousOffset;
        current.RenderTransform = currentOffset;
        Children.Add(previous);
        Children.Add(current);
        roll = new SpringMotion(this, 1, ApplyRoll, new SpringParameters(.24, 1, .002, .02));
        SizeChanged += (_, _) => ApplyRoll(roll.Value);
    }

    public void Update(double value, string text)
    {
        if (hasValue && text == current.Text) return;
        direction = value < lastValue ? -1 : 1;
        lastValue = value;
        previous.Text = current.Text;
        current.Text = text;
        if (hasValue && IsLoaded && IsVisible && MotionPreferences.AllowsAnimation && !ModAnimation.AniExitsAnyControl())
        {
            roll.Snap(0);
            roll.Retarget(1);
        }
        else roll.Snap(1);
        hasValue = true;
    }

    private void ApplyRoll(double value)
    {
        var progress = Math.Clamp(value, 0, 1);
        previous.Visibility = progress >= 1 ? Visibility.Collapsed : Visibility.Visible;
        previous.Opacity = 1 - progress;
        current.Opacity = progress;
        previousOffset.Y = -ActualHeight * direction * progress;
        currentOffset.Y = ActualHeight * direction * (1 - progress);
    }
}
