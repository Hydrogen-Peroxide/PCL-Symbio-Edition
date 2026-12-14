using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class StepTrack : Canvas
{
    private const double Spacing = 14;
    private const double DotSize = 6;
    private readonly Border rail = new() { Height = 2, CornerRadius = new CornerRadius(1) };
    private readonly Border completed = new() { Height = 2, CornerRadius = new CornerRadius(1) };
    private readonly ScaleTransform lineScale = new(0, 1);
    private readonly List<Border> dots = [];
    private int activeStep = -1;

    public StepTrack()
    {
        Height = 12;
        IsHitTestVisible = false;
        rail.SetResourceReference(Border.BackgroundProperty, "SyControlStrongStroke");
        completed.SetResourceReference(Border.BackgroundProperty, "SyAccentFill");
        completed.RenderTransform = lineScale;
    }

    internal void Update(int current, int count)
    {
        if (count != dots.Count) Build(count);
        if (current == activeStep || current < 0 || current >= count) return;

        var animate = current > 0 && activeStep >= 0 && IsVisible && MotionPreferences.AllowsAnimation;
        activeStep = current;
        for (var i = 0; i < dots.Count; i++)
            dots[i].SetResourceReference(Border.BackgroundProperty, i <= current ? "SyAccentFill" : "SyControlStrongStroke");
        var fraction = count == 1 ? 0 : (double)current / (count - 1);
        SymbioMotion.Spring(completed, "guideSteps", () => lineScale.ScaleX, value => lineScale.ScaleX = value,
            fraction, MotionTokens.Spatial, immediate: !animate);
        if (!animate) return;
        var node = dots[current];
        SymbioMotion.SpringScale(node, .72, immediate: true);
        SymbioMotion.SpringScale(node, 1, new SpringParameters(.37, .54));
    }

    private void Build(int count)
    {
        Children.Clear();
        dots.Clear();
        activeStep = -1;
        rail.Width = completed.Width = Math.Max(0, count - 1) * Spacing;
        Width = rail.Width + DotSize;
        foreach (var track in new[] { rail, completed })
        {
            SetLeft(track, DotSize / 2);
            SetTop(track, 5);
            Children.Add(track);
        }
        for (var i = 0; i < count; i++)
        {
            var dot = new Border { Width = DotSize, Height = DotSize, CornerRadius = new CornerRadius(DotSize / 2) };
            SetLeft(dot, i * Spacing);
            SetTop(dot, (Height - DotSize) / 2);
            dots.Add(dot);
            Children.Add(dot);
        }
    }
}
