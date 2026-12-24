using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.App.Localization;
using PCLLF.Wpf.Motion;
using SvgGlyph = PCL.Core.UI.Controls.SvgIcon.SvgIcon;

namespace PCL;

public sealed class CopyFeedbackButton : IconActionButton
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(CopyFeedbackButton),
        new PropertyMetadata("", (d, e) => ((CopyFeedbackButton)d).label.Text = (string)e.NewValue));

    private readonly TextBlock label = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock copied = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly SvgGlyph check = new() { Icon = "lucide/check", RenderTransformOrigin = new Point(.5, .5) };
    private readonly ScaleTransform checkScale = new();
    private readonly TranslateTransform labelOffset = new();
    private readonly TranslateTransform copiedOffset = new();
    private readonly Grid captions = new() { ClipToBounds = true, Margin = new Thickness(7, 0, 0, 0) };
    private readonly DispatcherTimer reset = new() { Interval = TimeSpan.FromMilliseconds(1400) };
    private readonly SpringMotion confirmation;

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public CopyFeedbackButton()
    {
        SvgIcon = "lucide/copy";
        check.SetBinding(SvgGlyph.IconBrushProperty, new Binding(nameof(Foreground)) { Source = this });
        check.RenderTransform = checkScale;
        var icons = new Grid { Width = 16, Height = 16, Children = { Glyph, check } };
        copied.Text = Lang.Text("Common.Action.Copied");
        label.RenderTransform = labelOffset;
        copied.RenderTransform = copiedOffset;
        captions.Children.Add(label);
        captions.Children.Add(copied);
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { icons, captions }
        };
        SetResourceReference(StyleProperty, "SyCopyButton");
        SetBinding(AutomationProperties.NameProperty, new Binding(nameof(Text)) { Source = this });
        confirmation = new SpringMotion(this, 0, ApplyConfirmation, MotionTokens.Reveal);
        reset.Tick += (_, _) => Restore();
        Unloaded += (_, _) => Restore(immediate: true);
    }

    internal void CopyText(string text) => ModBase.ClipboardSet(text, false, () =>
    {
        if (!ShowCopied()) HintService.Hint(Lang.Text("Common.Hint.Copied"), HintType.Success);
    });

    internal bool ShowCopied()
    {
        if (!IsLoaded || !IsVisible) return false;
        copied.Text = Lang.Text("Common.Action.Copied");
        AutomationProperties.SetItemStatus(this, copied.Text);
        confirmation.Retarget(1);
        reset.Stop();
        reset.Start();
        return true;
    }

    private void Restore(bool immediate = false)
    {
        reset.Stop();
        ClearValue(AutomationProperties.ItemStatusProperty);
        confirmation.Retarget(0, immediate);
    }

    private void ApplyConfirmation(double value)
    {
        var progress = Math.Clamp(value, 0, 1);
        var lineHeight = captions.ActualHeight;
        label.Opacity = Glyph.Opacity = 1 - progress;
        copied.Opacity = check.Opacity = progress;
        labelOffset.Y = -lineHeight * progress;
        copiedOffset.Y = lineHeight * (1 - progress);
        checkScale.ScaleX = checkScale.ScaleY = .65 + .35 * progress;
    }
}
