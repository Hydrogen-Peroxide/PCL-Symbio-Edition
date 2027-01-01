using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PCLLF.Wpf.Motion;

namespace PCL;

public partial class NavigationEntry
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(NavigationEntry),
        new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(string), typeof(NavigationEntry));
    public static readonly DependencyProperty ActionHintProperty = DependencyProperty.Register(nameof(ActionHint), typeof(string), typeof(NavigationEntry),
        new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty ActionIconProperty = DependencyProperty.Register(nameof(ActionIcon), typeof(string), typeof(NavigationEntry),
        new PropertyMetadata(null, (d, _) => ((NavigationEntry)d).ConfigureAction()));
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Icon { get => (string)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string ActionHint { get => (string)GetValue(ActionHintProperty); set => SetValue(ActionHintProperty, value); }
    public string ActionIcon { get => (string)GetValue(ActionIconProperty); set => SetValue(ActionIconProperty, value); }
    public object? ActionTag { get; set; }
    public bool IsDestination { get; set; } = true;
    public bool Selected { get => isSelected; set => Select(value); }
    public event Action<object, ModBase.RouteEventArgs>? Chosen;
    public event RoutedEventHandler? Invoked;
    public event RoutedEventHandler? ActionRequested;

    public NavigationEntry()
    {
        InitializeComponent();
        MouseEnter += UpdateActionHover;
        PreviewMouseMove += UpdateActionHover;
        MouseLeave += (_, _) => RefreshAction(null);
        Secondary.IsKeyboardFocusedChanged += (_, _) => RefreshAction(PointerX);
    }

    private double? PointerX => IsMouseOver ? Mouse.GetPosition(this).X : null;

    private void ConfigureAction()
    {
        var hasAction = !string.IsNullOrEmpty(ActionIcon);
        // 按钮叠在整行上，只给文字预留空间，悬停时不改变选中背景和布局。
        if (hasAction) Primary.Padding = new Thickness(12, 0, 36, 0);
        else Primary.ClearValue(PaddingProperty);
        Secondary.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
        RefreshAction(PointerX);
    }

    private void UpdateActionHover(object sender, MouseEventArgs e)
    {
        if (Secondary.Visibility == Visibility.Visible)
            RefreshAction(e.GetPosition(this).X);
    }

    private void RefreshAction(double? pointerX)
    {
        // 鼠标点击也会留下键盘焦点，移开后只为键盘导航保留按钮。
        var focused = Secondary.IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is not MouseDevice;
        var show = Secondary.Visibility == Visibility.Visible && (pointerX >= ActualWidth / 2 || focused);
        if (Secondary.IsHitTestVisible == show) return;
        Secondary.IsHitTestVisible = show;
        SymbioMotion.Fade(Secondary, show ? 1 : 0, immediate: !IsVisible || focused);
    }

    public void Select(bool selected, bool notify = true)
    {
        if (Selected == selected) return;
        var group = Parent as Panel;
        var previous = selected && group is not null
            ? group.Children.OfType<NavigationEntry>().FirstOrDefault(row => !ReferenceEquals(this, row) && row.Selected)
            : null;
        var from = group is not null && previous?.SelectionMarker is { IsVisible: true } oldMarker
            ? oldMarker.TranslatePoint(new Point(), group).Y
            : (double?)null;
        SetSelectionVisual(selected);
        if (!selected) return;
        if (group is not null)
        {
            foreach (var row in group.Children.OfType<NavigationEntry>())
                if (!ReferenceEquals(this, row) && row.Selected) row.SetSelectionVisual(false);
            if (from is double previousY && SelectionMarker is { IsVisible: true } marker &&
                MotionPreferences.AllowsAnimation && !ModAnimation.AniExitsAnyControl())
            {
                // 使用上一项指示条当前显示的位置，连点时也能接着滑。
                var offset = SymbioMotion.Translate(marker);
                var restingY = marker.TranslatePoint(new Point(), group).Y - offset.Y;
                SymbioMotion.Stop(marker, "ty");
                offset.Y = previousY - restingY;
                SymbioMotion.SpringTranslateY(marker, 0, MotionTokens.Spatial);
            }
        }
        if (notify && Tag is not null && IsInitialized) Chosen?.Invoke(this, new ModBase.RouteEventArgs());
    }

    private FrameworkElement? SelectionMarker =>
        Primary.IsLoaded ? Primary.Template?.FindName("Pill", Primary) as FrameworkElement : null;
    private void SetSelectionVisual(bool selected)
    {
        isSelected = selected;
        Primary.Tag = selected ? "Selected" : null;
    }
    private bool isSelected;
    private void Choose(object sender, RoutedEventArgs e)
    {
        if (IsDestination) Select(true);
        Invoked?.Invoke(this, e);
    }
    private void ExecuteSecondary(object sender, RoutedEventArgs e)
    {
        Secondary.Tag = ActionTag ?? Tag;
        ActionRequested?.Invoke(Secondary, e);
        e.Handled = true;
    }
}
