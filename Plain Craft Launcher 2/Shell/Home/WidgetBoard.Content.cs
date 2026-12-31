using System.IO;
using System.Windows.Controls.Primitives;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using PCL.Core.UI.Controls.SvgIcon;
using PCL.Core.App.Localization;
using PCL.Core.Utils.OS;
using PCL.Core.ViewModel.Homepage;

namespace PCL;

public sealed partial class WidgetBoard
{
    private NewsViewModel? news;
    private ServerStatusView? server;
    private Border? serverBox;
    private string? queriedAddress;
    private DateTime nextQuery;
    private Task? query;

    private FrameworkElement CreateContent(Tile tile)
    {
        switch (tile.Kind)
        {
            case Kind.Greeting:
                return Greeting(true);
            case Kind.Calendar:
                return Calendar(new HomePlayHistory(), true);
            case Kind.Clock:
                var dial = AnalogClock(true);
                if (tile.Size == 0) return dial;
                var time = Label("", tile.Size == 2 ? 40 : 25);
                var date = Label("", 12);
                date.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
                refresh.Add(() =>
                {
                    time.Text = Lang.Date(DateTime.Now, "HH:mm");
                    date.Text = Lang.Date(DateTime.Now, "M");
                });
                return new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Children =
                {
                    dial, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { time, date } }
                } };
            case Kind.Statistics:
                var stats = Label("");
                HomePlayHistory? displayed = null;
                var lastDay = DateTime.MinValue;
                refresh.Add(() =>
                {
                    var history = HomePlayHistory.Read();
                    var day = DateTime.Today;
                    if (ReferenceEquals(displayed, history) && day == lastDay) return;
                    displayed = history;
                    lastDay = day;
                    var today = history.Day == day ? history.TodaySeconds : 0;
                    stats.Text = Lang.Text("Widgets.Times", today / 60, history.TotalSeconds / 60);
                });
                return stats;
            case Kind.Recent:
                var recent = Label("");
                var history = new HomePlayHistory();
                recent.FontWeight = FontWeights.SemiBold;
                var playIcon = new SvgIcon { Icon = "lucide/play", Width = 15, Height = 15,
                    Margin = new Thickness(10, 0, 0, 0) };
                playIcon.SetResourceReference(SvgIcon.IconBrushProperty, "SyAccentText");
                var row = new DockPanel { Children = { playIcon, recent } };
                DockPanel.SetDock(playIcon, Dock.Right);
                var launch = ActionButton(row, () => Play?.Invoke(history));
                launch.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                launch.MinHeight = 42;
                launch.Margin = new Thickness(0);
                refresh.Add(() =>
                {
                    var current = HomePlayHistory.Read();
                    var available = !string.IsNullOrEmpty(current.Instance);
                    launch.IsEnabled = available && !state.IsLaunching && !editing;
                    if (ReferenceEquals(history, current)) return;
                    history = current;
                    recent.Text = RecentName(history);
                    playIcon.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
                    launch.ToolTip = recent.Text;
                });
                return launch;
            case Kind.Monitor:
                return CreateMonitor();
            case Kind.Server:
                return CreateServer(tile);
            case Kind.Skin:
                var preview = new SkinPreviewView();
                string? source = null;
                refresh.Add(() =>
                {
                    var path = SkinLibraryView.GetAccountSkinSource();
                    var slim = SkinLibraryView.AccountUsesSlimSkin();
                    if (source == path && preview.SlimModel == slim) return;
                    preview.SlimModel = slim;
                    source = path;
                    preview.SetSkin(path);
                });
                return preview;
            case Kind.Shortcut:
                return CreateShortcut(tile);
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private static readonly (FormMain.PageSubType Page, string Key, string Icon)[] ShortcutOptions =
    [
        (FormMain.PageSubType.ToolsSaves, "Tools.Left.Saves.Title", "earth"),
        (FormMain.PageSubType.ToolsSeed, "Explorer.Seed", "globe"),
        (FormMain.PageSubType.ToolsSchematic, "Tools.Left.Schematic.Title", "box"),
        (FormMain.PageSubType.ToolsNetwork, "Tools.Online.Title", "ethernet-port")
    ];

    private FrameworkElement CreateShortcut(Tile tile)
    {
        // 旧布局只有一级导航 Target，缺少工具选择时默认展示所有支持的入口。
        var selected = ShortcutOptions.Select(option => option.Page)
            .Where(page => tile.Shortcuts?.Contains(page) != false).ToHashSet();
        if (selected.Count == 0) selected.UnionWith(ShortcutOptions.Select(option => option.Page));
        var grid = new UniformGrid { Columns = !editing && selected.Count == 1 ? 1 : 2 };
        var buttons = new Dictionary<FormMain.PageSubType, Button>();
        void UpdateSelection()
        {
            foreach (var (page, button) in buttons)
            {
                var enabled = selected.Contains(page);
                button.SetResourceReference(StyleProperty, enabled ? "HomePrimary" : "HomeButton");
                button.ToolTip = Lang.Text(enabled && selected.Count == 1 ? "Widgets.KeepOne" : "Widgets.ToggleShortcut");
                AutomationProperties.SetItemStatus(button, Lang.Text(enabled ? "Widgets.Included" : "Widgets.Excluded"));
            }
        }
        foreach (var (page, key, icon) in ShortcutOptions)
        {
            if (!editing && !selected.Contains(page)) continue;
            var text = Lang.Text(key);
            var glyph = new SvgIcon { Icon = "lucide/" + icon, Width = 15, Height = 15 };
            glyph.SetResourceReference(StyleProperty, "SyIcon");
            var caption = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 0, 0), FontSize = 12 };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Children = { glyph, caption } };
            var button = ActionButton(content, () =>
            {
                if (!editing)
                {
                    ToolRequested?.Invoke(page);
                    return;
                }
                if (selected.Count == 1 && selected.Contains(page)) return;
                if (!selected.Add(page)) selected.Remove(page);
                tile.Shortcuts = ShortcutOptions.Select(option => option.Page).Where(selected.Contains).ToArray();
                Persist();
                UpdateSelection();
            });
            AutomationProperties.SetName(button, text);
            button.ToolTip = text;
            button.Padding = new Thickness(2);
            button.MinHeight = 24;
            button.VerticalAlignment = VerticalAlignment.Stretch;
            button.SizeChanged += (_, _) =>
            {
                caption.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                glyph.Visibility = button.ActualWidth >= caption.DesiredSize.Width + 25 ? Visibility.Visible : Visibility.Collapsed;
                caption.Margin = new Thickness(glyph.IsVisible ? 5 : 0, 0, 0, 0);
            };
            buttons.Add(page, button);
            grid.Children.Add(button);
        }
        if (editing) UpdateSelection();
        return grid;
    }

    private FrameworkElement CreateServer(Tile tile)
    {
        if (editing)
        {
            var input = new TextBox { Text = tile.Address, Tag = Lang.Text("Widgets.Address"),
                ToolTip = Lang.Text("Widgets.Address"), MaxLength = 255 };
            input.SetResourceReference(StyleProperty, "HomeInput");
            input.TextChanged += (_, _) =>
            {
                tile.Address = input.Text.Trim();
            };
            input.LostKeyboardFocus += (_, _) => Persist();
            AutomationProperties.SetName(input, Lang.Text("Widgets.Address"));
            input.VerticalAlignment = VerticalAlignment.Center;
            return input;
        }
        if (string.IsNullOrWhiteSpace(tile.Address)) return Label(Lang.Text("Widgets.Configure"), 12);
        if (queriedAddress != tile.Address)
        {
            server = new ServerStatusView();
            server.UseWidgetLayout(tile.Address);
            queriedAddress = tile.Address;
            query = null;
            nextQuery = DateTime.MinValue;
        }
        var view = server!;
        if (serverBox is not null) serverBox.Child = null;
        refresh.Add(() =>
        {
            if (query is { IsCompleted: false } || DateTime.UtcNow < nextQuery) return;
            nextQuery = DateTime.UtcNow.AddMinutes(1);
            query = view.UpdateServerInfoAsync(tile.Address);
        });
        serverBox = new Border { Child = view, ToolTip = tile.Address };
        serverBox.SizeChanged += (_, e) => view.SetWidgetSize(e.NewSize);
        return serverBox;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private FrameworkElement CreateMonitor()
    {
        var monitor = Label("");
        long lastTotal = 0, lastIdle = 0;
        refresh.Add(() =>
        {
            var cpu = "—";
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                var total = kernel + user;
                if (lastTotal > 0 && total > lastTotal)
                    cpu = (1d - (double)(idle - lastIdle) / (total - lastTotal)).ToString("P0");
                lastIdle = idle;
                lastTotal = total;
            }
            monitor.Text = Lang.Text("Widgets.Usage", cpu, KernelInterop.GetMemoryLoadPercent());
        });
        return monitor;
    }
}
