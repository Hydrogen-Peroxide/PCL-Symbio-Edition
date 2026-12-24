using System.Windows;
using System.Windows.Media;
using PCLLF.Wpf.Motion;

namespace PCL;

internal sealed class LeafSelectionMotion
{
    private static readonly SpringParameters FlipSpring = new(.46, .9);
    private readonly FrameworkElement indicator;
    private readonly ScaleTransform scale = new();
    private readonly TranslateTransform offset = new();
    private readonly SpringMotion motion;
    private FrameworkElement? selected;
    private double fromX;
    private double targetX;
    private double fromFold;
    private double fold;

    public LeafSelectionMotion(FrameworkElement indicator)
    {
        this.indicator = indicator;
        indicator.RenderTransformOrigin = new Point(.5, .5);
        indicator.RenderTransform = new TransformGroup { Children = { scale, offset } };
        motion = new SpringMotion(indicator, 1, Apply, FlipSpring);
    }

    public void MoveTo(FrameworkElement? item, double x, bool immediate)
    {
        // 尺寸变化只校正位置，选中项变化才翻折。
        if (selected == item && !immediate && Math.Abs(x - targetX) < .01) return;
        var canFlip = !immediate && selected is not null && item is not null && selected != item;
        selected = item;

        fromX = offset.X;
        fromFold = fold;
        targetX = x;
        if (!canFlip || Math.Abs(fromX - targetX) < .01)
        {
            motion.Snap(1);
            return;
        }

        // 快速连按时沿用当前画面的位置和折叠程度。
        motion.Snap(0);
        motion.Retarget(1);
    }

    private void Apply(double value)
    {
        var progress = Math.Clamp(value, 0, 1);
        var bend = Math.Sin(Math.PI * progress);
        fold = progress == 1 ? 0 : Math.Clamp(fromFold * (1 - progress) + bend, 0, 1);
        scale.ScaleX = 1 - .76 * fold;
        scale.ScaleY = 1 + .32 * fold;
        offset.X = fromX + (targetX - fromX) * value;
        offset.Y = -3 * fold;
        indicator.Opacity = 1 - .24 * fold;
    }
}
