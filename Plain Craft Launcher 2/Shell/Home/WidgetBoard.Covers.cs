using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
        var image = new AssetImage { Stretch = Stretch.UniformToFill, LoadingSource = null, FallbackSource = null };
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
            refresh.Add(RefreshWorld);
            refresh.Add(() =>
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
            });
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

    private void RefreshWorld()
    {
        var bedrock = state.IsBedrock;
        var instance = bedrock ? null : ModInstanceList.McMcInstanceSelected;
        var key = bedrock ? "bedrock:" + Config.Launch.BedrockSelectedVersion + "|" + ModBedrockInstance.SelectedVersionId :
            instance?.PathInstance;
        if (worldKey == key && (worldRequest != null || DateTime.UtcNow < nextWorldRefresh)) return;
        if (worldKey != key) currentWorld = null;
        worldKey = key;
        nextWorldRefresh = DateTime.UtcNow.AddMinutes(1);
        worldRequest?.Cancel();
        worldRequest = new CancellationTokenSource();
        _ = LoadWorldAsync(instance, bedrock, worldRequest);
    }

    private async Task LoadWorldAsync(McInstance? instance, bool bedrock, CancellationTokenSource request)
    {
        try
        {
            var token = request.Token;
            var world = await Task.Run(async () =>
            {
                if (!bedrock && instance == null) return null;
                var path = bedrock ? Path.Combine(ModBedrockAddons.DataDirectory, "minecraftWorlds") :
                    Path.Combine(instance!.PathIndie, "saves");
                if (bedrock)
                {
                    var folder = WorldSaveFolders.Scan(path).MaxBy(dir => File.GetLastWriteTimeUtc(Path.Combine(dir, "level.dat")));
                    if (folder == null) return null;
                    return new WorldCover(BedrockWorldsView.ReadWorldName(folder) ?? Path.GetFileName(folder),
                        Path.Combine(folder, "world_icon.jpeg"), File.GetLastWriteTime(Path.Combine(folder, "level.dat")), null);
                }
                var saves = await new SaveManager().ScanSaveFoldersAsync(path, token);
                var latest = saves.FirstOrDefault();
                if (latest == null) return null;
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
                    played.ToLocalTime(), latest, ReadHud(instance!, latest.IsHardcore), quickPlay);
            }, token);
            if (!token.IsCancellationRequested) currentWorld = world;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Widgets] 读取最近存档失败", ModBase.LogLevel.Debug);
        }
        finally
        {
            if (worldRequest == request) worldRequest = null;
            request.Dispose();
        }
    }

    private sealed record Icons(BitmapSource Empty, BitmapSource Half, BitmapSource Full);
    private sealed record Hud(Icons Hearts, Icons Food);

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

    private static Hud? ReadHudJar(string path, bool hardcore)
    {
        using var jar = ZipFile.OpenRead(path);
        const string gui = "assets/minecraft/textures/gui/";
        const string hud = gui + "sprites/hud/";
        BitmapSource? Read(string name)
        {
            var entry = jar.GetEntry(name + ".png");
            if (entry == null || entry.Length > 1024 * 1024) return null;
            using var stream = entry.Open();
            // ZIP 解压流不支持定位，直接交给 WPF 会触发异步下载解码器。
            using var buffer = new MemoryStream((int)entry.Length);
            stream.CopyTo(buffer);
            buffer.Position = 0;
            var frame = BitmapFrame.Create(buffer, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }

        var heart = hardcore ? "heart/hardcore_" : "heart/";
        if (Read(hud + (hardcore ? "heart/container_hardcore" : "heart/container")) is { } container &&
            Read(hud + heart + "half") is { } half && Read(hud + heart + "full") is { } full &&
            Read(hud + "food_empty") is { } emptyFood && Read(hud + "food_half") is { } halfFood &&
            Read(hud + "food_full") is { } fullFood)
            return new Hud(new Icons(container, half, full), new Icons(emptyFood, halfFood, fullFood));

        // 旧客户端把 HUD 存在同一张图集里，按原始 256 像素坐标换算。
        var atlas = Read(gui + "icons") ?? Read("gui/icons");
        if (atlas == null || atlas.PixelWidth < 256 || atlas.PixelHeight < 256) return null;
        var scale = atlas.PixelWidth / 256;
        BitmapSource Sprite(int x, int y)
        {
            var sprite = new CroppedBitmap(atlas, new Int32Rect(x * scale, y * scale, 9 * scale, 9 * scale));
            sprite.Freeze();
            return sprite;
        }
        Icons Row(int y) => new(Sprite(16, y), Sprite(61, y), Sprite(52, y));
        return new Hud(Row(hardcore ? 45 : 0), Row(27));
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

        var points = (int)Math.Ceiling(Math.Clamp(value, 0, 20));
        var artwork = new DrawingGroup();
        using (var dc = artwork.Open())
        {
            for (var i = 0; i < 10; i++)
            {
                var bounds = new Rect((health ? i : 9 - i) * 8, 0, 9, 9);
                dc.DrawImage(icons.Empty, bounds);
                if (points > i * 2)
                    dc.DrawImage(points == i * 2 + 1 ? icons.Half : icons.Full, bounds);
            }
        }
        artwork.Freeze();
        var image = new Image { Source = new DrawingImage(artwork), Width = 162, Height = 18,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0),
            SnapsToDevicePixels = true, ToolTip = description };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }
}
