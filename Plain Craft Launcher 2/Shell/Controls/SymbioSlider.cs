using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class SymbioSlider : Slider
{
    public static readonly DependencyProperty ValueHintProperty = DependencyProperty.Register(
        nameof(ValueHint), typeof(string), typeof(SymbioSlider), new PropertyMetadata(""));
    public string ValueHint { get => (string)GetValue(ValueHintProperty); private set => SetValue(ValueHintProperty, value); }

    private readonly DispatcherTimer hideHint = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private Popup? hint;
    private Track? track;
    private ScaleTransform? gripScale;
    private RotateTransform? gripRotation;
    private OdometerText? hintDigits;
    private bool reverting;
    private bool dragging;
    public Delegate? getHintText;
    public event Action<object, bool>? Change;
    public event Action<object, ModBase.RouteEventArgs>? PreviewChange;

    public SymbioSlider()
    {
        Minimum = 0;
        Maximum = 100;
        IsSnapToTickEnabled = true;
        TickFrequency = 1;
        SmallChange = LargeChange = 1;
        IsMoveToPointEnabled = true;
        SetResourceReference(StyleProperty, "SySlider");
        hideHint.Tick += (_, _) => HideHint();
        Unloaded += (_, _) => HideHint();
        AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(BeginHint));
        AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(EndHint));
    }

    public int MaxValue { get => (int)Maximum; set => SetCurrentValue(MaximumProperty, (double)Math.Max(0, value)); }
    public uint ValueByKey
    {
        get => (uint)SmallChange;
        set
        {
            SetCurrentValue(SmallChangeProperty, (double)value);
            SetCurrentValue(LargeChangeProperty, (double)value);
        }
    }

    public int StepValue
    {
        get => (int)Math.Round(base.Value);
        set => SetCurrentValue(ValueProperty, Math.Clamp((double)value, Minimum, Maximum));
    }

    public override void OnApplyTemplate()
    {
        HideHint();
        base.OnApplyTemplate();
        hint = GetTemplateChild("PART_ValueHint") as Popup;
        track = GetTemplateChild("PART_Track") as Track;
        hintDigits = GetTemplateChild("PART_HintDigits") as OdometerText;
        if (track?.Thumb is { } thumb)
        {
            gripScale = new ScaleTransform();
            gripRotation = new RotateTransform();
            thumb.RenderTransform = new TransformGroup { Children = { gripScale, gripRotation } };
        }
    }

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        if (reverting) return;
        var notify = !ModAnimation.AniExitsAnyControl();
        if (notify)
        {
            var e = new ModBase.RouteEventArgs();
            PreviewChange?.Invoke(this, e);
            if (e.handled)
            {
                reverting = true;
                try { SetCurrentValue(ValueProperty, oldValue); }
                finally { reverting = false; }
                if (dragging && IsMouseCaptureWithin) Mouse.Capture(null);
                HideHint();
                return;
            }
        }
        base.OnValueChanged(oldValue, newValue);
        if (notify) Change?.Invoke(this, false);
        if (hint?.IsOpen == true) RefreshPopup();
        if (notify && IsSnapToTickEnabled && (dragging || IsKeyboardFocusWithin)) NudgeGrip(newValue - oldValue);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (dragging && e.Key is Key.Left or Key.Right) return;
        base.OnKeyDown(e);
        if (e.Key is Key.Left or Key.Right) ShowHintBriefly();
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (!dragging) ShowHintBriefly();
    }

    public void RefreshPopup()
    {
        if (hint is null || getHintText is null) return;
        ValueHint = getHintText.DynamicInvoke(StepValue)?.ToString() ?? "";
        hintDigits?.Update(StepValue, ValueHint);
        hint.IsOpen = true;
    }

    private void ShowHintBriefly()
    {
        if (getHintText is null) return;
        RefreshPopup();
        hideHint.Stop();
        hideHint.Start();
    }

    private void BeginHint(object sender, DragStartedEventArgs e)
    {
        dragging = true;
        hideHint.Stop();
        RefreshPopup();
        SetGrip(true);
    }

    private void EndHint(object sender, DragCompletedEventArgs e)
    {
        dragging = false;
        HideHint();
        SetGrip(false);
    }

    private void HideHint()
    {
        hideHint.Stop();
        if (hint is not null) hint.IsOpen = false;
    }

    private void SetGrip(bool held)
    {
        if (track?.Thumb is not { } thumb || gripScale is not { } scale) return;
        SymbioMotion.Spring(thumb, "sliderGrip", () => scale.ScaleX, value =>
        {
            scale.ScaleX = value;
            scale.ScaleY = 1 - (value - 1) * .6;
        }, held ? 1.24 : 1, MotionTokens.Press);
    }

    private void NudgeGrip(double delta)
    {
        if (track?.Thumb is not { } thumb || gripRotation is not { } rotation ||
            !MotionPreferences.AllowsAnimation || ModAnimation.AniExitsAnyControl()) return;
        const string channel = "sliderNotch";
        SymbioMotion.Stop(thumb, channel);
        rotation.Angle = -Math.Sign(delta) * 15;
        SymbioMotion.Spring(thumb, channel, () => rotation.Angle, value => rotation.Angle = value, 0,
            MotionTokens.Press);
    }
}
