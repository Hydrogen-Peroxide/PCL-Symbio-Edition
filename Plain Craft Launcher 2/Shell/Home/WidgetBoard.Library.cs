using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using PCL.Core.App.Localization;
using PCL.Core.UI.Controls.SvgIcon;

namespace PCL;

public sealed partial class WidgetBoard
{
    private enum Category { All, Game, Stats, Info, Custom }
    private readonly Dictionary<Kind, int> preferredSizes = [];
    private Action<string>? applySearch;

    private static Category Group(Kind kind) => kind switch
    {
        Kind.World or Kind.Recent or Kind.Server or Kind.Skin => Category.Game,
        Kind.Statistics or Kind.Calendar or Kind.Monitor => Category.Stats,
        Kind.Shortcut => Category.Custom,
        _ => Category.Info
    };

    internal void FilterLibrary(string text) => applySearch?.Invoke(text.Trim());

    internal void ShowLibrary(WrapPanel filters, UniformGrid cards, TextBlock empty, ScrollViewer scroll,
        FrameworkElement library, HomePlayHistory history)
    {
        var category = Category.All;
        var search = "";
        filters.Children.Clear();
        cards.Children.Clear();
        foreach (var kind in new[] { Kind.World, Kind.News, Kind.Greeting, Kind.Clock, Kind.Recent, Kind.Calendar,
                     Kind.Statistics, Kind.Monitor, Kind.Skin, Kind.Server, Kind.Shortcut })
            cards.Children.Add(LibraryCard(kind, library, history));

        void Filter()
        {
            foreach (Button button in filters.Children)
                button.SetResourceReference(StyleProperty, (Category)button.Tag == category ? "HomeSelected" : "HomeQuiet");
            var matches = 0;
            foreach (FrameworkElement card in cards.Children)
            {
                var kind = (Kind)card.Tag;
                var visible = (category == Category.All || Group(kind) == category) &&
                    (Lang.Text("Widgets." + kind).Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                     kind.ToString().Contains(search, StringComparison.OrdinalIgnoreCase));
                card.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (visible) matches++;
            }
            empty.Visibility = matches == 0 ? Visibility.Visible : Visibility.Collapsed;
            scroll.ScrollToTop();
        }

        foreach (var group in Enum.GetValues<Category>())
        {
            var filter = ActionButton(Lang.Text("Widgets." + group), () =>
            {
                category = group;
                Filter();
            });
            filter.Tag = group;
            filters.Children.Add(filter);
        }
        applySearch = text =>
        {
            search = text;
            Filter();
        };
        Filter();
    }

    private Border LibraryCard(Kind kind, FrameworkElement library, HomePlayHistory history)
    {
        var existing = tiles.Find(item => item.Kind == kind);
        var size = existing?.Size ?? preferredSizes.GetValueOrDefault(kind,
            kind is Kind.World or Kind.News or Kind.Skin or Kind.Calendar ? 2 :
            kind is Kind.Server or Kind.Greeting or Kind.Recent or Kind.Shortcut ? 1 : 0);
        var body = new StackPanel();
        var preview = new Border
        {
            BorderThickness = new Thickness(1), Padding = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = Preview(kind, history), ClipToBounds = true
        };
        preview.SetResourceReference(Border.CornerRadiusProperty, "SyRadiusOverlay");
        preview.SetResourceReference(Border.BackgroundProperty, "SyFrostFill");
        preview.SetResourceReference(Border.BorderBrushProperty, "SySurfaceStroke");
        var stage = new Grid { Height = 84, Background = Brushes.Transparent, Children = { preview } };
        body.Children.Add(stage);
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 5) };
        var add = ActionButton(Lang.Text(existing == null ? "Widgets.Insert" : "Widgets.Added"),
            () => AddTile(kind, size, null, null));
        add.IsEnabled = existing == null;
        add.FontSize = 12;
        add.Padding = new Thickness(7, 2, 7, 2);
        DockPanel.SetDock(add, Dock.Right);
        row.Children.Add(add);
        var name = Label(Lang.Text("Widgets." + kind), 13);
        name.FontWeight = FontWeights.SemiBold;
        var description = Label(Lang.Text("Widgets.Desc." + kind), 11);
        description.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        description.ToolTip = description.Text;
        row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, description } });
        body.Children.Add(row);
        var bottom = new DockPanel();
        var dimensions = Label("", 11);
        dimensions.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        dimensions.Margin = new Thickness(5, 0, 0, 0);
        DockPanel.SetDock(dimensions, Dock.Right);
        bottom.Children.Add(dimensions);
        var choices = new UniformGrid { Columns = 3 };
        bottom.Children.Add(choices);
        body.Children.Add(bottom);

        void ShowSize()
        {
            preview.Width = size == 0 ? 84 : 150;
            preview.Height = size == 1 ? 68 : 84;
            dimensions.Text = Lang.Text("Widgets.Size" + size);
            foreach (Button option in choices.Children)
                option.SetResourceReference(StyleProperty, (int)option.Tag == size ? "HomeSelected" : "HomeQuiet");
        }

        foreach (var choice in new[] { 0, 1, 2 })
        {
            var option = ActionButton(Lang.Text("Widgets.Scale" + choice), () =>
            {
                size = preferredSizes[kind] = choice;
                if (existing != null && existing.Size != choice) Resize(existing, choice);
                else ShowSize();
            });
            option.Tag = choice;
            option.FontSize = 12;
            option.Padding = new Thickness(1);
            choices.Children.Add(option);
        }
        ShowSize();
        if (existing == null)
        {
            stage.Cursor = Cursors.Hand;
            stage.ToolTip = Lang.Text("Widgets.Place");
            var start = new Point();
            var shift = new TranslateTransform();
            preview.RenderTransform = shift;
            stage.MouseLeftButtonDown += (_, e) =>
            {
                start = e.GetPosition(stage);
                stage.CaptureMouse();
                e.Handled = true;
            };
            stage.MouseMove += (_, e) =>
            {
                if (!stage.IsMouseCaptured) return;
                var delta = e.GetPosition(stage) - start;
                library.Opacity = delta.Length > 12 ? .18 : 1;
                shift.X = Math.Clamp(delta.X, -12, 12);
                shift.Y = Math.Clamp(delta.Y, -12, 12);
                var column = DropColumn(e);
                var target = FindCard(column, e);
                foreach (var card in Cards()) card.Opacity = card == target ? .65 : 1;
            };
            stage.LostMouseCapture += (_, _) =>
            {
                shift.X = shift.Y = 0;
                library.Opacity = 1;
                foreach (var card in Cards()) card.Opacity = 1;
            };
            stage.MouseLeftButtonUp += (_, e) =>
            {
                if (!stage.IsMouseCaptured) return;
                stage.ReleaseMouseCapture();
                if ((e.GetPosition(stage) - start).Length <= 12) return;
                var column = DropColumn(e);
                if (column != null) AddTile(kind, size, column, FindCard(column, e)?.Tag as Tile);
            };
        }
        var frame = new Border { Margin = new Thickness(4),
            Padding = new Thickness(10), Child = body, Tag = kind };
        frame.SetResourceReference(Border.CornerRadiusProperty, "SyRadiusOverlay");
        frame.SetResourceReference(Border.BackgroundProperty, "SyCardFill");
        return frame;
    }

    private void AddTile(Kind kind, int size, Grid? destination, Tile? target)
    {
        if (tiles.Any(item => item.Kind == kind)) return;
        var left = destination == null ? tiles.Count == 2 && tiles.All(item => item.Left != true) : destination == leftBoard;
        var tile = new Tile(kind, size) { Left = left };
        tiles.Insert(target == null ? tiles.Count : tiles.IndexOf(target), tile);
        Save();
        Dispatcher.InvokeAsync(() => Cards().FirstOrDefault(card => card.Tag == tile)?.BringIntoView(),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static SvgIcon WidgetIcon(Kind kind)
    {
        var icon = new SvgIcon { Width = 14, Height = 14, Margin = new Thickness(0, 0, 6, 0),
            Icon = "lucide/" + (kind switch
            {
                Kind.Statistics => "gauge",
                Kind.Calendar => "grid-2x2",
                Kind.Recent => "play",
                Kind.Server => "server",
                Kind.Monitor => "cpu",
                Kind.News => "scroll-text",
                Kind.World => "globe",
                Kind.Skin or Kind.Greeting => "user",
                Kind.Clock => "gauge",
                _ => "download"
            }) };
        icon.SetResourceReference(SvgIcon.IconBrushProperty, "SyAccentText");
        return icon;
    }

    private FrameworkElement Preview(Kind kind, HomePlayHistory history)
    {
        if (kind is Kind.News or Kind.World)
        {
            var story = news?.NewsItems.FirstOrDefault();
            var image = kind == Kind.World ? currentWorld?.Image : story?.Image;
            var name = kind == Kind.World ? currentWorld?.Name : story?.Title;
            if (kind == Kind.News && (!Uri.TryCreate(image, UriKind.Absolute, out var uri) ||
                                      uri.Scheme is not ("https" or "http"))) image = null;
            if (!string.IsNullOrEmpty(image) && !string.IsNullOrEmpty(name))
            {
                var headline = CoverText(10, true);
                headline.Text = name;
                headline.VerticalAlignment = VerticalAlignment.Bottom;
                headline.Margin = new Thickness(6);
                var radius = (CornerRadius)FindResource("SyRadiusControl");
                return new Grid { Children =
                {
                    new AssetImage { Address = image, LoadingSource = null, Stretch = Stretch.Fill, CenterCrop = true,
                        CornerRadius = radius, ThumbnailSize = 256 },
                    new Border { Background = new LinearGradientBrush(Colors.Transparent, Color.FromArgb(195, 0, 0, 0), 90),
                        CornerRadius = radius, Child = headline }
                } };
            }
        }
        if (kind == Kind.Clock) return AnalogClock(false);
        if (kind == Kind.Shortcut)
        {
            var icons = new UniformGrid { Columns = 2 };
            foreach (var option in ShortcutOptions)
            {
                var glyph = new SvgIcon { Icon = "lucide/" + option.Icon, Width = 16, Height = 16 };
                glyph.SetResourceReference(SvgIcon.IconBrushProperty, "SyAccentText");
                icons.Children.Add(glyph);
            }
            return icons;
        }
        if (kind == Kind.Calendar) return Calendar(history, false);
        if (kind == Kind.Greeting) return Greeting(false);
        if (kind == Kind.Skin && state.AccountAvatar != null)
            return new Image { Source = state.AccountAvatar, Height = 48 };
        if (kind == Kind.Recent)
        {
            var launch = Label("▶  " + Lang.Text("Widgets.Recent"), 10);
            launch.SetResourceReference(TextBlock.ForegroundProperty, "SyPrimaryButtonText");
            launch.HorizontalAlignment = HorizontalAlignment.Center;
            var strip = new Border { Padding = new Thickness(3), Child = launch };
            strip.SetResourceReference(Border.CornerRadiusProperty, "SyRadiusControl");
            strip.SetResourceReference(Border.BackgroundProperty, "SyAccentFill");
            return new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children =
            {
                Label(RecentName(history), 11), new Border { Height = 6 }, strip
            } };
        }
        var icon = WidgetIcon(kind);
        icon.Width = icon.Height = 20;
        icon.Margin = new Thickness(0, 0, 0, 4);
        var caption = Label(kind switch
        {
            Kind.Statistics => Lang.Text("Widgets.Minutes", history.TotalSeconds / 60),
            Kind.Monitor => Lang.Text("Widgets.Memory", PCL.Core.Utils.OS.KernelInterop.GetMemoryLoadPercent()),
            Kind.Skin => state.AccountName,
            _ => Lang.Text("Widgets." + kind)
        }, 11);
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        return new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { icon, caption } };
    }
}
