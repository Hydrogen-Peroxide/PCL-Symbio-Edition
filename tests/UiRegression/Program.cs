using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;
using PCL.Core.App;
using PCL.Core.Minecraft;
using PCLLF.Wpf.Motion;
using Path = System.Windows.Shapes.Path;

namespace PCL;

internal static class Program
{
    private static void Require(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    [STAThread]
    public static void Main()
    {
        _ = new Application();
        TestMenu();
        TestTasks();
        TestLabyMod();
        TestDependencyScan();
        TestLegacyPalette();
        TestShellStylePicker();
        TestEntranceCache();
    }

    private static void TestEntranceCache()
    {
        var card = new Border { Opacity = .8 };
        var existing = new BitmapCache();
        var custom = new Border { CacheMode = existing };
        var label = new TextBlock();
        void Play() => StaggeredEntrance.Play([card, custom, label], new Vector(0, 6), item => item is Border);
        static void Unload(FrameworkElement item) => item.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));

        MotionPreferences.SetDisableAllMotion(true);
        Play();
        Require(!StaggeredEntrance.IsPlaying && card.CacheMode is null && card.Opacity == .8,
            "disabled entrances leave cards unchanged");

        MotionPreferences.SetDisableAllMotion(false);
        if (!MotionPreferences.AllowsAnimation) return;
        Play();
        Require(card.CacheMode is BitmapCache && card.Opacity == 0 && StaggeredEntrance.PinsBackdrop(card) &&
                !StaggeredEntrance.PinsBackdrop(custom) && label.CacheMode is null &&
                ReferenceEquals(custom.CacheMode, existing), "only opted-in cards without a cache get a temporary bitmap");
        Play();
        Unload(card);
        Unload(custom);
        Unload(label);
        Require(!StaggeredEntrance.IsPlaying && !StaggeredEntrance.PinsBackdrop(card) &&
                card.ReadLocalValue(UIElement.CacheModeProperty) == DependencyProperty.UnsetValue &&
                card.Opacity == .8 && ReferenceEquals(custom.CacheMode, existing),
            "restarting then unloading an entrance releases its cache and restores opacity");

        Play();
        var replacement = new BitmapCache();
        card.CacheMode = replacement;
        Unload(card);
        Unload(custom);
        Unload(label);
        Require(ReferenceEquals(card.CacheMode, replacement), "an interrupted entrance preserves a replacement cache");

        var translated = new Border { RenderTransform = new TranslateTransform(4, 8) };
        var scaled = new Border { LayoutTransform = new ScaleTransform(1.5, 1.5) };
        var bound = new Border();
        bound.SetBinding(UIElement.CacheModeProperty, new System.Windows.Data.Binding(nameof(Border.CacheMode)) { Source = label });
        StaggeredEntrance.Play([translated, scaled, bound], new Vector(0, 6), _ => true);
        Require(!StaggeredEntrance.PinsBackdrop(translated) && !StaggeredEntrance.PinsBackdrop(scaled),
            "existing transforms keep live backdrop coordinates");
        Require(bound.CacheMode is null && bound.GetBindingExpression(UIElement.CacheModeProperty) is not null,
            "a cache binding is preserved even when its current value is null");
        Unload(translated);
        Unload(scaled);
        Unload(bound);
        Require(translated.RenderTransform.Value.OffsetY == 8 && !StaggeredEntrance.IsPlaying,
            "unloading restores the original transform and stops the animation clock");
    }

    private static void TestShellStylePicker()
    {
        var picker = new ShellStylePicker();
        picker.Resources["Setup.Ui.Style.Current"] = "Current";
        picker.Resources["SyAccentFill"] = Brushes.SteelBlue;
        var modern = (Button)picker.FindName("ModernOption");
        var classic = (Button)picker.FindName("LegacyOption");

        foreach (var legacy in new[] { false, true, false })
        {
            picker.IsLegacyCurrent = legacy;
            picker.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var (current, other) = legacy ? (classic, modern) : (modern, classic);
            current.ApplyTemplate();
            other.ApplyTemplate();
            Require(AutomationProperties.GetItemStatus(current) == "Current" &&
                    AutomationProperties.GetItemStatus(other) == string.Empty &&
                    current.BorderBrush == Brushes.SteelBlue && other.BorderBrush == Brushes.Transparent &&
                    ((FrameworkElement)current.Template.FindName("Status", current)).Visibility == Visibility.Visible &&
                    ((FrameworkElement)other.Template.FindName("Status", other)).Visibility == Visibility.Collapsed,
                $"only the current shell shows a checkmark and accent border (legacy={legacy})");
            picker.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        }
    }

    private static void TestLegacyPalette()
    {
        var resources = Application.Current.Resources;
        resources["ColorBrush2"] = Brushes.RoyalBlue;
        SymbioPalette.Apply(false, SymbioColorScheme.Forest, null);
        var lobby = new Grid();
        var window = new Window { Content = lobby };
        window.Resources.MergedDictionaries.Add(SymbioPalette.LegacyResources);
        var button = new Button();
        button.SetResourceReference(Control.BackgroundProperty, "SyPrimaryButtonFill");
        lobby.Children.Add(button);
        var keys = new[] { "SyAccentFill", "SyAccentText", "SyFrostFill", "SyFrostHover",
            "SyButtonFill", "SyPrimaryButtonFill", "SyPrimaryButtonText", "GlassAccentBrush" };
        foreach (var dark in new[] { false, true })
        {
            SymbioPalette.Apply(dark, SymbioColorScheme.Forest, null);
            var before = keys.Select(key => lobby.FindResource(key)).ToArray();
            var title = resources["SyTitleBarFill"];
            foreach (var scheme in Enum.GetValues<SymbioColorScheme>())
            {
                SymbioPalette.Apply(dark, scheme, scheme == SymbioColorScheme.Custom ? Colors.Red : null);
                Require(keys.Select(key => lobby.FindResource(key)).SequenceEqual(before),
                    $"classic lobby stays independent of {scheme} (dark={dark})");
            }
            SymbioPalette.Apply(dark, SymbioColorScheme.Custom, Colors.LimeGreen);
            if (SystemParameters.HighContrast) continue;
            Require(((SolidColorBrush)button.Background).Color == Colors.RoyalBlue &&
                    ((SolidColorBrush)resources["SyPrimaryButtonFill"]).Color != Colors.RoyalBlue &&
                    !ReferenceEquals(title, resources["SyTitleBarFill"]),
                $"only modern controls follow custom colors (dark={dark})");
        }
        resources["ColorBrush2"] = Brushes.SteelBlue;
        SymbioPalette.Apply(true, SymbioColorScheme.Custom, Colors.LimeGreen);
        if (!SystemParameters.HighContrast)
            Require(((SolidColorBrush)button.Background).Color == Colors.SteelBlue,
                "classic lobby still follows its own theme");
        window.Close();
    }

    private static void TestMenu()
    {
        var item = new MyMenuItem { Icon = "M0,0 L10,0 0,10 Z" };
        foreach (var part in new[] { "ContentPresenter", "Path", "ContentPresenter" })
        {
            item.Template = (ControlTemplate)XamlReader.Parse($"""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="MenuItem">
                    <Grid><{part} Name="Icon"/></Grid>
                </ControlTemplate>
                """);
            item.ApplyTemplate();
            item.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var icon = item.Template.FindName("Icon", item);
            Require(icon is Path { Data: not null } or ContentPresenter { Content: Path { Data: not null } },
                "server menu with " + part);
        }
        using var source = typeof(Program).Assembly.GetManifestResourceStream("ServerCard.xaml")!;
        var icons = XDocument.Load(source).Descendants().Where(x => x.Name.LocalName == "MyMenuItem")
            .Select(x => (string?)x.Attribute("Icon")).OfType<string>().ToList();
        var presenter = (ContentPresenter)item.Template.FindName("Icon", item);
        Require(icons.Count > 0 && icons.All(data =>
        {
            item.Icon = data;
            return presenter.Content is Path { Data: not null };
        }), "server settings menu icons from ServerCard.xaml");
        var custom = new Path { Fill = Brushes.Red };
        item.Icon = custom;
        Require(custom.Fill == Brushes.Red, "preserve custom icon brush");
        item.Icon = null;
        Require(((ContentPresenter)item.Template.FindName("Icon", item)).Content == null, "remove old menu icon");
    }

    private static void TestTasks()
    {
        var rows = new DownloadTaskRows();
        var task = new ModLoader.LoaderBase { name = """{Binding} <pack> & "mod" """ };
        rows.Refresh([task]);
        Require(rows.Children[0] is Path && ((TextBlock)rows.Children[1]).Text == task.name, "literal task name");
        task.State = ModBase.LoadState.Loading;
        task.Progress = 0.5;
        rows.Refresh([task]);
        Require(rows.Children[0] is TextBlock text && text.Text.Contains("50"), "download progress");
        task.Progress = 0.0125;
        rows.Refresh([task]);
        Require(((TextBlock)rows.Children[0]).Text == PCL.Core.App.Localization.Lang.Number(0.0125, "P2"),
            "show fractional early download progress");
        rows.ShowFailure("test <error>");
        Require(((TextBlock)rows.Children[1]).Text == "test <error>", "download failure");
        rows.Refresh([task, new ModLoader.LoaderBase()]);
        Require(rows.RowDefinitions.Count == 2 && rows.Children.Count == 4, "retry with different task count");

        var install = new ModLoader.LoaderBase
        {
            name = "LeviLamina",
            State = ModBase.LoadState.Loading,
            ShowProgressPercentage = false
        };
        rows.Refresh([install]);
        Require(((TextBlock)rows.Children[0]).Text == PCL.Core.App.Localization.Lang.Text("Speed.Progress.Working"),
            "installation without measured progress displays its working state");
        install.CompletionWarning = "Loader unavailable";
        install.State = ModBase.LoadState.Finished;
        rows.Refresh([install]);
        Require(rows.Children[0] is TextBlock { Text: "!", ToolTip: "Loader unavailable" },
            "installation with a missing dependency displays a warning");
    }

    private static void TestDependencyScan()
    {
        var calls = 0;
        var scan = new ModDependencyScan(() => Interlocked.Increment(ref calls));
        scan.Start(enabled: false);
        Require(calls == 0, "no automatic scan when disabled");
        Parallel.For(0, 16, _ => scan.Start());
        Require(calls == 1, "manual dependency view schedules only once");
        var next = new ModDependencyScan(() => Interlocked.Increment(ref calls));
        next.Start(enabled: true);
        next.Start();
        Require(calls == 2, "new mod list schedules its own automatic scan");
    }

    private static void TestLabyMod()
    {
        var manifest = JsonNode.Parse("""
            {"production":{"labyModVersion":"4.1","commitReference":"prod","minecraftVersions":[{"version":"1.21"}]},
             "snapshot":{"labyModVersion":"4.2","commitReference":"dev","minecraftVersions":[null,{"version":"1.21"}]}}
            """)!.AsObject();
        var releases = LabyModRelease.ForMinecraft(manifest, "1.21").ToArray();
        Require(releases.Length == 2 && releases[0].ToListEntry()["commitReference"]?.ToString() == "prod" &&
            releases[1].Channel == "snapshot", "stable and snapshot selection");
        manifest.Remove("production");
        Require(LabyModRelease.ForMinecraft(manifest, "1.21").Single().CommitReference == "dev", "missing channel");
        Require(!LabyModRelease.ForMinecraft(manifest, "1.19").Any(), "unsupported Minecraft version");
        manifest["snapshot"]!["commitReference"] = "";
        Require(!LabyModRelease.ForMinecraft(manifest, "1.21").Any(), "incomplete release");
    }
}
