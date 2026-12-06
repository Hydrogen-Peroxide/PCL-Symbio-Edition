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
        Loaded += (_, _) =>
        {
            var currentOption = IsLegacyCurrent ? LegacyOption : ModernOption;
            var currentBadge = IsLegacyCurrent ? LegacyBadge : ModernBadge;
            currentBadge.Visibility = Visibility.Visible;
            currentOption.SetResourceReference(Control.BorderBrushProperty, "ShellStyleSelectedStroke");
            currentOption.SetResourceReference(AutomationProperties.ItemStatusProperty, "Setup.Ui.Style.Current");
        };
    }

    public void FocusCurrent() => (IsLegacyCurrent ? LegacyOption : ModernOption).Focus();

    private void ModernOption_Click(object sender, RoutedEventArgs e) => StyleRequested?.Invoke(this, false);

    private void LegacyOption_Click(object sender, RoutedEventArgs e) => StyleRequested?.Invoke(this, true);
}
