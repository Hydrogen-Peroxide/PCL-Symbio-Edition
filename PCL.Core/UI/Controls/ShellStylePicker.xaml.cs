using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;

namespace PCL;

public partial class ShellStylePicker : UserControl
{
    public bool IsLegacyCurrent { get; set; }

    public event EventHandler<bool>? StyleRequested;

    public ShellStylePicker()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Options.Columns = e.NewSize.Width < 640 ? 1 : 2;
        Loaded += (_, _) =>
        {
            var (current, other) = IsLegacyCurrent ? (LegacyOption, ModernOption) : (ModernOption, LegacyOption);
            other.ClearValue(BorderBrushProperty);
            AutomationProperties.SetItemStatus(other, string.Empty);
            current.SetResourceReference(BorderBrushProperty, "SyAccentFill");
            current.SetResourceReference(AutomationProperties.ItemStatusProperty, "Setup.Ui.Style.Current");
        };
    }

    public void FocusCurrent() => (IsLegacyCurrent ? LegacyOption : ModernOption).Focus();

    private void ModernOption_Click(object sender, RoutedEventArgs e) => StyleRequested?.Invoke(this, false);

    private void LegacyOption_Click(object sender, RoutedEventArgs e) => StyleRequested?.Invoke(this, true);
}
