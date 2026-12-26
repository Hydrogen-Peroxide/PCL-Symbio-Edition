using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PCLLF.Wpf.Motion;

namespace PCL;

public sealed class SymbioSelect : ComboBox
{
    public static readonly DependencyProperty HintTextProperty = DependencyProperty.Register(
        nameof(HintText), typeof(string), typeof(SymbioSelect), new PropertyMetadata(""));
    public static readonly DependencyProperty DropDownWidthSyncProperty = DependencyProperty.Register(
        nameof(DropDownWidthSync), typeof(bool), typeof(SymbioSelect), new PropertyMetadata(true));

    public string HintText { get => (string)GetValue(HintTextProperty); set => SetValue(HintTextProperty, value); }
    public bool DropDownWidthSync { get => (bool)GetValue(DropDownWidthSyncProperty); set => SetValue(DropDownWidthSyncProperty, value); }
    public event TextChangedEventHandler? TextChanged;

    private SymbioTextField? editor;
    private FrameworkElement? chevron;
    private FrameworkElement? selectionText;

    public override void OnApplyTemplate()
    {
        if (editor is not null) editor.ValidatedTextChanged -= NotifyText;
        base.OnApplyTemplate();
        editor = GetTemplateChild("PART_EditableTextBox") as SymbioTextField;
        if (editor is not null) editor.ValidatedTextChanged += NotifyText;
        chevron = GetTemplateChild("DropDownChevron") as FrameworkElement;
        selectionText = GetTemplateChild("SelectionText") as FrameworkElement;
        UpdateChevron(immediate: true);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsDropDownOpenProperty) UpdateChevron();
    }

    private void UpdateChevron(bool immediate = false)
    {
        if (chevron is not null)
            SymbioMotion.SpringRotate(chevron, IsDropDownOpen ? 180 : 0, MotionTokens.Reveal, immediate);
    }

    private void NotifyText(object sender, RoutedEventArgs e)
    {
        if (!IsEditable || e is not TextChangedEventArgs changed) return;
        // 对外保持事件源为组合框，避免页面事件把内部文本框误当成组合框。
        TextChanged?.Invoke(this, changed);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        if (!IsLoaded || ModAnimation.AniExitsAnyControl()) return;
        if (!IsEditable && selectionText is { IsVisible: true } caption &&
            e.RemovedItems.Count != 0 && e.AddedItems.Count != 0 && MotionPreferences.AllowsAnimation)
        {
            SymbioMotion.Stop(caption, "reveal");
            caption.Opacity = .25;
            var offset = SymbioMotion.Translate(caption);
            SymbioMotion.Reveal(caption, true, value => offset.Y = 8 * (1 - Math.Clamp(value, 0, 1)),
                MotionTokens.Reveal);
        }
        ModMain.RaiseCustomEvent(this);
    }

    protected override DependencyObject GetContainerForItemOverride() => new SelectOption();
}

public sealed class SymbioDropDownPopup : Popup
{
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        // 在 WPF 处理窗口显隐前读取设置，让原生弹出层管理键盘和鼠标捕获。
        if (e.Property == IsOpenProperty)
            SetCurrentValue(PopupAnimationProperty,
                PlacementTarget is FrameworkElement { IsLoaded: true, IsVisible: true } &&
                MotionPreferences.AllowsAnimation && !ModAnimation.AniExitsAnyControl()
                    ? PopupAnimation.Fade
                    : PopupAnimation.None);
        base.OnPropertyChanged(e);
    }
}

public sealed class SelectOption : ComboBoxItem
{
    public SelectOption() => SetResourceReference(StyleProperty, "SySelectOption");
    public override string ToString() => Content?.ToString() ?? "";
    public static implicit operator string(SelectOption option) => option.ToString();
}
