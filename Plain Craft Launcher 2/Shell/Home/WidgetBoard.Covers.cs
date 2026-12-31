using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.Minecraft.Saves;
using PCL.Core.Model.Tools.News;
using PCL.Core.ViewModel.Homepage;

namespace PCL;

public sealed partial class WidgetBoard
{
    private sealed record WorldCover(string Name, string Image, DateTime Date, SaveInfo? Info, Hud? Textures = null,
        bool QuickPlay = false);
    private CancellationTokenSource? worldRequest;
    private WorldCover? currentWorld;
    private string? worldKey;
    private DateTime nextWorldRefresh;
    private SaveManager? worldScanner;
    private bool showMeters;
    private Action? showWorld;
    private (string? Key, WorldCover? World) javaWorldCache;
    private (string? Key, WorldCover? World) bedrockWorldCache;

    private static TextBlock CoverText(double size, bool bold = false)
    {
        var text = Label("", size);
        text.Foreground = Brushes.White;
        text.FontWeight = bold ? FontWeights.Bold : FontWeights.Normal;
        text.Opacity = bold ? 1 : .84;
        return text;
    }

    private Grid CreateCover(Tile tile)
    {
        var large = tile.Size == 2;
        var root = new Grid { Background = new LinearGradientBrush(Color.FromRgb(47, 73, 92), Color.FromRgb(20, 25, 39), 42) };
        root.SizeChanged += (_, _) =>
        {
            var radius = Math.Max(0, ((CornerRadius)root.FindResource("SyRadiusOverlay")).TopLeft - 1);
            root.Clip = new RectangleGeometry(new Rect(root.RenderSize), radius, radius);
        };
        var image = new AssetImage { Stretch = Stretch.UniformToFill, LoadingSource = null, FallbackSource = null,
            ThumbnailSize = 768 };
        root.Children.Add(image);
        var shade = new LinearGradientBrush { StartPoint = new Point(.5, 0), EndPoint = new Point(.5, 1) };
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(editing ? (byte)155 : (byte)30, 7, 10, 21), 0));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(86, 7, 10, 21), .37));
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(231, 7, 10, 21), 1));
        root.Children.Add(new Border { Background = shade });
        var caption = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom,
            Margin = large ? new Thickness(20, 20, 20, 17) : new Thickness(13, 20, 13, 10) };
        root.Children.Add(caption);
        var title = CoverText(large ? 21 : 15, true);
        var date = CoverText(12);
        date.Margin = new Thickness(0, 4, 0, 0);
        if (tile.Kind == Kind.News)
        {
            title.TextWrapping = TextWrapping.Wrap;
            title.MaxHeight = large ? 61 : 43;
            caption.Children.Add(date);
            caption.Children.Add(title);
            image.Stretch = Stretch.Fill;
            image.CenterCrop = true;
            ConnectNews(root, caption, title, date, image);
        }
        else
        {
            var detail = CoverText(12);
            detail.Margin = new Thickness(0, 2, 0, 2);
            var meters = new StackPanel();
            caption.Children.Add(title);
            caption.Children.Add(detail);
            caption.Children.Add(meters);
            caption.Children.Add(date);
            WorldCover? shown = null;
            bool CanPlay() => !editing && !state.IsBedrock && !state.IsLaunching && state.CanLaunch &&
                currentWorld is { QuickPlay: true, Info: not null } &&
                worldKey == ModInstanceList.McMcInstanceSelected?.PathInstance;
            void PlayWorld()
            {
                if (CanPlay() && shown == currentWorld && shown?.Info is { } save)
                    JavaLaunchSession.TryLaunch(save.FolderPath);
            }
            root.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter || e.IsRepeat || !CanPlay()) return;
                e.Handled = true;
                PlayWorld();
            };
            root.MouseLeftButtonDown += (_, e) =>
            {
                if (!CanPlay()) return;
                e.Handled = root.CaptureMouse();
            };
            root.MouseLeftButtonUp += (_, e) =>
            {
                if (!root.IsMouseCaptured) return;
                root.ReleaseMouseCapture();
                e.Handled = true;
                if (new Rect(root.RenderSize).Contains(e.GetPosition(root))) PlayWorld();
            };
            title.Text = Lang.Text("Widgets.WorldLoading");
            refresh.Add(() => RefreshWorld());
            showWorld = () =>
            {
                root.Focusable = CanPlay();
                root.Cursor = root.Focusable ? Cursors.Hand : null;
                if (currentWorld == null)
                {
                    shown = null;
                    image.Address = null;
                    title.ToolTip = detail.ToolTip = null;
                    title.Text = Lang.Text(worldRequest == null ? "Widgets.NoWorld" : "Widgets.WorldLoading");
                    detail.Text = date.Text = "";
                    meters.Children.Clear();
                    return;
                }
                if (ReferenceEquals(shown, currentWorld)) return;
                shown = currentWorld;
                title.Text = shown.Name;
                title.ToolTip = shown.Name;
                image.Address = shown.Image;
                detail.Text = "";
                meters.Children.Clear();
                if (shown.Info is { } info)
                {
                    var parts = new List<string> { WorldDetailsView.GameModeName(info.IsHardcore ? GameMode.Hardcore : info.GameMode) };
                    if (info.Difficulty is { } difficulty && Enum.IsDefined(difficulty))
                        parts.Add(Lang.Text("Instance.Saves.Info.Difficulty." + difficulty));
                    if (info.DayTime is >= 0) parts.Add(Lang.Text("Widgets.Day", info.DayTime.Value / 24000 + 1));
                    detail.Text = string.Join(" · ", parts);
                    detail.ToolTip = detail.Text;
                    if (large)
                    {
                        if (info.Health is { } health) meters.Children.Add(Meter(health, true, shown.Textures?.Hearts));
                        if (info.FoodLevel is { } food) meters.Children.Add(Meter(food, false, shown.Textures?.Food));
                    }
                }
                date.Text = Lang.Text(shown.Info == null || shown.Info.LastPlayedUtc <= DateTime.UnixEpoch ?
                    "Widgets.WorldSaved" : "Widgets.WorldPlayed",
                    Lang.Date(shown.Date, "yyyy-MM-dd"));
            };
            refresh.Add(showWorld);
        }
        return root;
    }

    private void ConnectNews(Grid root, StackPanel caption, TextBlock title, TextBlock date, AssetImage image)
    {
        NewsItem? article = null;
        var outgoing = new Border { IsHitTestVisible = false };
        root.Children.Insert(1, outgoing);
        if (!editing)
        {
            root.Cursor = Cursors.Hand;
            root.Focusable = true;
            void Open()
            {
                if (article != null) news?._OpenReadCommand.Execute(article.Url);
                else if (news?.IsLoading != true) news = new NewsViewModel();
            }
            root.MouseLeftButtonDown += (_, e) => e.Handled = true;
            root.MouseLeftButtonUp += (_, _) => Open();
            root.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) Open();
            };
        }
        refresh.Add(() =>
        {
            news ??= new NewsViewModel();
            if (news.NewsItems.Count == 0)
            {
                title.Text = Lang.Text(news.IsLoading ? "Widgets.Loading" : "Widgets.Retry");
                return;
            }
            var index = (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond / 12 % news.NewsItems.Count);
            if (article == news.NewsItems[index]) return;
            var animate = article != null && !editing && root.IsVisible && SystemParameters.ClientAreaAnimation;
            if (animate)
            {
                if (image.Source is { } previous)
                {
                    outgoing.Background = new ImageBrush(previous)
                    {
                        Stretch = Stretch.UniformToFill, AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center
                    };
                    outgoing.Opacity = 1;
                    SymbioMotion.Fade(outgoing, 0, completed: () => outgoing.Background = null);
                }
                SymbioMotion.EnterDepth(caption, 10, 1, SymbioMotion.PageEntrance);
            }
            article = news.NewsItems[index];
            title.Text = article.Title;
            root.ToolTip = article.Title;
            date.Text = article.Time is > 0 and <= 253402300799 ? Lang.Date(article.PublishDate, "yyyy/MM/dd") : "";
            image.Address = Uri.TryCreate(article.Image, UriKind.Absolute, out var source) &&
                source.Scheme is "https" or "http" ? source.AbsoluteUri : null;
            // 提前缓存下一张，避免过渡结束后还在等待网络。
            if (!editing && news.NewsItems.Count > 1 &&
                Uri.TryCreate(news.NewsItems[(index + 1) % news.NewsItems.Count].Image, UriKind.Absolute, out var next) &&
                next.Scheme is "https" or "http" && !File.Exists(ImageCache.GetPath(next.AbsoluteUri)))
                _ = ImageCache.FetchAsync(next.AbsoluteUri);
        });
    }

    private bool RefreshWorld()
    {
        var bedrock = state.IsBedrock;
        var instance = bedrock ? null : ModInstanceList.McMcInstanceSelected;
        var key = bedrock ? $"bedrock:{Config.Launch.BedrockSelectedVersion}|{ModBedrockInstance.SelectedVersionId}|{state.AccountIdentity}" :
            instance?.PathInstance;
        if (worldKey == key && (worldRequest != null || DateTime.UtcNow < nextWorldRefresh)) return false;
        if (worldKey != key)
        {
            var cached = bedrock ? bedrockWorldCache : javaWorldCache;
            currentWorld = cached.Key == key ? cached.World : null;
            worldScanner = null;
        }
        worldKey = key;
        nextWorldRefresh = DateTime.UtcNow.AddMinutes(1);
        worldRequest?.Cancel();
        worldRequest = new CancellationTokenSource();
        _ = LoadWorldAsync(instance, bedrock, worldRequest);
        return true;
    }

    private async Task LoadWorldAsync(McInstance? instance, bool bedrock, CancellationTokenSource request)
    {
        try
        {
            var token = request.Token;
            var scanner = bedrock ? null : worldScanner ??= new SaveManager { CacheUnchangedSaves = true };
            var previous = currentWorld;
            var meters = showMeters;
            var world = await Task.Run(async () =>
            {
                if (!bedrock && instance == null) return null;
                if (bedrock)
                {
                    var folder = ModBedrockAddons.FindWorldFolders()
                        .MaxBy(dir => File.GetLastWriteTimeUtc(Path.Combine(dir, "level.dat")));
                    if (folder == null) return null;
                    return new WorldCover(BedrockWorldsView.ReadWorldName(folder) ?? Path.GetFileName(folder),
                        Path.Combine(folder, "world_icon.jpeg"), File.GetLastWriteTime(Path.Combine(folder, "level.dat")), null);
                }
                var saves = await scanner!.ScanSaveFoldersAsync(Path.Combine(instance!.PathIndie, "saves"), token);
                var latest = saves.FirstOrDefault();
                if (latest == null) return null;
                var needsHud = meters && (latest.Health != null || latest.FoodLevel != null);
                if (ReferenceEquals(previous?.Info, latest) && (!needsHud || previous.Textures != null))
                    return previous;
                var played = latest.LastPlayedUtc > DateTime.UnixEpoch ? latest.LastPlayedUtc : latest.ModifiedAt;
                var quickPlay = false;
                try
                {
                    quickPlay = new ModLaunch.LaunchArgument(instance!).HasArguments("--quickPlaySingleplayer") is true;
                }
                catch (Exception ex)
                {
                    ModBase.Log(ex, "[Widgets] 检查存档快捷启动失败", ModBase.LogLevel.Debug);
                }
                return new WorldCover(latest.LevelName, Path.Combine(latest.FolderPath, "icon.png"),
                    played.ToLocalTime(), latest, needsHud ? ReadHud(instance!, latest.IsHardcore) : null, quickPlay);
            }, token);
            if (!token.IsCancellationRequested && worldRequest == request)
            {
                if (Equals(currentWorld, world)) world = currentWorld;
                currentWorld = world;
                if (bedrock) bedrockWorldCache = (worldKey, world);
                else javaWorldCache = (worldKey, world);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Widgets] 读取最近存档失败", ModBase.LogLevel.Debug);
        }
        finally
        {
            if (worldRequest == request)
            {
                worldRequest = null;
                showWorld?.Invoke();
            }
            request.Dispose();
        }
    }

    private static Hud? ReadHud(McInstance instance, bool hardcore)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (visited.Add(instance.PathInstance))
            {
                var path = Path.Combine(instance.PathInstance, instance.Name + ".jar");
                if (File.Exists(path) && ReadHudJar(path, hardcore) is { } hud) return hud;
                var parent = instance.InheritInstanceName;
                if (string.IsNullOrWhiteSpace(parent) || Path.GetFileName(parent) != parent) break;
                instance = new McInstance(parent);
            }
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Widgets] 无法读取客户端状态栏材质", ModBase.LogLevel.Debug);
        }
        return null;
    }

    private static FrameworkElement Meter(float value, bool health, Icons? icons)
    {
        var description = Lang.Text(health ? "Widgets.Health" : "Widgets.Food", value);
        if (icons == null)
        {
            var label = CoverText(12);
            label.Text = description;
            return label;
        }

        var artwork = DrawMeter(value, health, icons);
        var image = new Image { Source = new DrawingImage(artwork), Width = 162, Height = 18,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0),
            SnapsToDevicePixels = true, ToolTip = description };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }
}
