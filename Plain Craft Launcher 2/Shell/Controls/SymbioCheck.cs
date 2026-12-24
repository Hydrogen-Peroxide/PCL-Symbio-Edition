using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using PCLLF.Wpf.Motion;

namespace PCL;

[ContentProperty(nameof(Inlines))]
public sealed class SymbioCheck : CheckBox
{
    private static readonly SpringParameters KnobSpring = new(.30, .72);
    private static readonly SpringParameters InkSpring = new(.38, 1);
    private static readonly SpringParameters StrokeSpring = new(.30, 1);
    private const double InkRadius = 35;
    private const double CheckStrokeLength = 8.5;

    private readonly TextBlock label = new();
    private bool userChange;
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string),
        typeof(SymbioCheck), new PropertyMetadata("", (d, e) => ((SymbioCheck)d).label.Text = e.NewValue as string));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public InlineCollection Inlines => label.Inlines;

    public SymbioCheck()
    {
        Content = label;
        SetResourceReference(StyleProperty, "SyCheck");
        PressFeedback.SetIsEnabled(this, true);
    }

    public new bool? Checked { get => IsChecked; set => SetChecked(value, false); }
    public event Action<object, bool>? Change;
    public event Action<object, ModBase.RouteEventArgs>? PreviewChange;

    protected override void OnToggle() => SetChecked(IsThreeState ? IsChecked switch
        { true => null, false => true, null => false } : IsChecked != true, true);

    public void SetChecked(bool? value, bool user)
    {
        var next = IsThreeState ? value : value == true;
        if (IsChecked == next) return;
        if (user && next == true)
        {
            var args = new ModBase.RouteEventArgs(true);
            PreviewChange?.Invoke(this, args);
            if (args.handled) return;
        }
        userChange = user;
        try { SetCurrentValue(IsCheckedProperty, next); }
        finally { userChange = false; }
    }

    protected override void OnChecked(RoutedEventArgs e) { base.OnChecked(e); StateChanged(); }
    protected override void OnUnchecked(RoutedEventArgs e) { base.OnUnchecked(e); StateChanged(); }
    protected override void OnIndeterminate(RoutedEventArgs e) { base.OnIndeterminate(e); StateChanged(); }
    private void StateChanged()
    {
        UpdateGlyph();
        if (!IsLoaded) return;
        Change?.Invoke(this, userChange);
        ModMain.RaiseCustomEvent(this);
    }
    public override void OnApplyTemplate() { base.OnApplyTemplate(); UpdateGlyph(); }
    private void UpdateGlyph()
    {
        if (GetTemplateChild("CheckGlyph") is Path check)
        {
            var selected = IsChecked == true;
            SymbioMotion.Spring(check, "checkStroke", () => check.StrokeDashOffset, offset =>
            {
                check.StrokeDashOffset = offset;
                check.Opacity = Math.Clamp((CheckStrokeLength - offset) * 2, 0, 1);
            }, selected ? 0 : CheckStrokeLength, StrokeSpring, immediate: !selected);
        }
        if (GetTemplateChild("MixedGlyph") is FrameworkElement mixed)
            SymbioMotion.SpringScale(mixed, IsChecked is null ? 1 : 0, MotionTokens.Toggle);
        if (GetTemplateChild("SwitchKnob") is FrameworkElement knob)
            SymbioMotion.SpringTranslateX(knob, IsChecked == true ? 20 : 0, KnobSpring);

        if (GetTemplateChild("SwitchInk") is not FrameworkElement { Clip: EllipseGeometry reveal } ink) return;
        if (reveal.IsFrozen) ink.Clip = reveal = reveal.CloneCurrentValue();

        // 让主题色跟着滑块铺开，快速拨回时从当前圆弧收拢。
        SymbioMotion.Spring(ink, "switchInk", () => reveal.RadiusX / InkRadius, value =>
        {
            var progress = Math.Clamp(value, 0, 1);
            reveal.Center = new Point(10 + 20 * progress, 10);
            reveal.RadiusX = reveal.RadiusY = InkRadius * progress;
        }, IsChecked == true ? 1 : 0, InkSpring);
    }
}
