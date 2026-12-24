using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class ExpandableSection : Expander
{
    private static readonly SpringParameters RevealSpring = new(.36, .92, .15, 1.5);
    private ContentPresenter? presenter;
    private Path? chevron;
    private readonly ScaleTransform fold = new();
    private double expandedHeight;

    public ExpandableSection()
    {
        Content = ContentPanel;
        IsExpanded = true;
        Unloaded += (_, _) => ApplyExpanded(false);
    }

    public StackPanel ContentPanel { get; } = new() { Margin = new Thickness(10, 4, 0, 0) };
    public string Title { get => Header as string ?? ""; set => SetCurrentValue(HeaderProperty, value); }
    public bool IsCollapsed { get => !IsExpanded; set => SetCurrentValue(IsExpandedProperty, !value); }

    public override void OnApplyTemplate()
    {
        if (presenter is not null) SymbioMotion.Stop(presenter, "sectionHeight");
        base.OnApplyTemplate();
        presenter = GetTemplateChild("PART_Body") as ContentPresenter;
        if (presenter is not null)
        {
            presenter.RenderTransform = fold;
            presenter.RenderTransformOrigin = new Point(.5, 0);
        }
        chevron = GetTemplateChild("PART_Chevron") as Path;
        if (GetTemplateChild("HeaderSite") is ToggleButton header) PressFeedback.SetIsEnabled(header, true);
        ApplyExpanded(false);
    }

    protected override void OnExpanded()
    {
        ApplyExpanded(IsLoaded);
        base.OnExpanded();
    }

    protected override void OnCollapsed()
    {
        ApplyExpanded(IsLoaded);
        base.OnCollapsed();
    }

    private void ApplyExpanded(bool animate)
    {
        if (chevron is not null) SymbioMotion.SpringRotate(chevron, IsExpanded ? 180 : 0, immediate: !animate);
        if (presenter is not { } body) return;

        if (!animate || ActualWidth <= 0)
        {
            SymbioMotion.Stop(body, "sectionHeight");
            fold.ScaleX = fold.ScaleY = body.Opacity = 1;
            body.Height = double.NaN;
            body.Visibility = IsExpanded ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var from = body.Visibility == Visibility.Visible
            ? double.IsNaN(body.Height) ? body.ActualHeight : body.Height
            : 0d;
        var target = 0d;
        body.Visibility = Visibility.Visible;
        if (IsExpanded)
        {
            body.Height = double.NaN;
            body.Measure(new Size(ActualWidth, double.PositiveInfinity));
            target = body.DesiredSize.Height;
            expandedHeight = target;
        }
        else if (double.IsNaN(body.Height)) expandedHeight = from;

        body.Height = from;
        SymbioMotion.Spring(body, "sectionHeight", () => body.Height, height =>
            {
                var progress = Math.Clamp(height / Math.Max(1, expandedHeight), 0, 1);
                body.Height = Math.Max(height, 0);
                body.Opacity = Math.Min(1, progress * 1.5);
                fold.ScaleY = .80 + .20 * progress;
                fold.ScaleX = .97 + .03 * progress;
            },
            target, RevealSpring, completed: () =>
            {
                body.Visibility = IsExpanded ? Visibility.Visible : Visibility.Collapsed;
                fold.ScaleX = fold.ScaleY = body.Opacity = 1;
                body.Height = double.NaN;
            });
    }
}
