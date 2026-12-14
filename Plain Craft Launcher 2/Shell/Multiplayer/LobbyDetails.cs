using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PCL;

public sealed class LobbyDetails : StackPanel
{
    private readonly ToggleButton optionsButton = CreateToggle("lucide/settings", "Tools.Lan.ConnectionOptions", new Thickness(0, 0, 6, 0));
    private readonly ToggleButton helpButton = CreateToggle("lucide/circle-help", "Tools.Lan.Help", new Thickness(6, 0, 0, 0));
    private readonly Border panel = new() { Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel optionsHost = new();
    private readonly StackPanel helpHost = new();

    public UIElementCollection Options => optionsHost.Children;
    public UIElementCollection Help => helpHost.Children;

    public LobbyDetails()
    {
        optionsButton.Click += Details_Click;
        helpButton.Click += Details_Click;
        Children.Add(new UniformGrid { Columns = 2, Children = { optionsButton, helpButton } });
        panel.SetResourceReference(StyleProperty, "LobbyActionCard");
        panel.Child = new Grid { Children = { optionsHost, helpHost } };
        Children.Add(panel);
    }

    private static ToggleButton CreateToggle(string icon, string key, Thickness margin)
    {
        var button = new ToggleButton { Tag = icon, Margin = margin };
        button.SetResourceReference(StyleProperty, "LobbyDetailsToggle");
        button.SetResourceReference(ContentControl.ContentProperty, key);
        return button;
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        var options = sender == optionsButton;
        var selected = options ? optionsButton : helpButton;
        var other = options ? helpButton : optionsButton;
        other.IsChecked = false;
        optionsHost.Visibility = options ? Visibility.Visible : Visibility.Collapsed;
        helpHost.Visibility = options ? Visibility.Collapsed : Visibility.Visible;
        panel.Visibility = selected.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (panel.Visibility != Visibility.Visible) return;

        SymbioMotion.Reset(panel);
        SymbioMotion.EnterDepth(panel, 6, 1, SymbioMotion.Pop);
        // 长表单只滚到首项，避免直接跳到最下面而看不到开头。
        Dispatcher.InvokeAsync(() =>
        {
            if (panel.IsVisible) BringIntoView(new Rect(0, 0, ActualWidth, Math.Min(ActualHeight, 160)));
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
