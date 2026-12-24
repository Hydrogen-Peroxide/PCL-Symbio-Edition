using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCL.Core.Model.Tools.News;
using PCL.Core.UI;
using PCL.Core.ViewModel.Homepage;
using PCL.Network;

namespace PCL;

internal sealed record HomepageWidget(string Title, string? Summary, object Target);
internal sealed record HomepagePreview(string Title, IReadOnlyList<HomepageWidget> Widgets);

internal sealed class CustomHomepageView : Border, IRefreshable
{
    private const int LocalFile = 1;
    private const int Online = 2;
    private const int Preset = 3;
    private const int OfficialFeed = 15;

    private static readonly DependencyPropertyKey PreviewPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(Preview), typeof(HomepagePreview), typeof(CustomHomepageView), new PropertyMetadata(null));
    public static readonly DependencyProperty PreviewProperty = PreviewPropertyKey.DependencyProperty;
    public HomepagePreview? Preview => (HomepagePreview?)GetValue(PreviewProperty);

    private readonly StackPanel PanCustom = new();
    private readonly SemaphoreSlim cacheWrite = new(1, 1);
    private NewsContentView? newsView;
    private string? loadedContent;
    private (int Type, int Preset, string Url) selection;
    private int revision;
    private int loadRequest;
    private bool refreshQueued;
    private bool feedPreviewQueued;
    private string? lastCheckedUrl;
    private long lastCheckTime;

    public CustomHomepageView()
    {
        Child = PanCustom;
        Grid.SetIsSharedSizeScope(PanCustom, true);
        Visibility = Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            HomepageContent.RefreshRequested += QueueRefresh;
            QueueRefresh();
        };
        Unloaded += (_, _) =>
        {
            HomepageContent.RefreshRequested -= QueueRefresh;
            loadRequest++;
            _DisposeHomepageLiveWatcher();
        };
    }

    void IRefreshable.Refresh() => HomepageContent.RequestRefresh();

    internal void SetPreviewMode(bool previewOnly)
    {
        // 摘要只需要文字，原始控件进入详情页后才参与布局和加载图片。
        Child = previewOnly ? null : PanCustom;
    }

    private static (int Type, int Preset, string Url) ReadSelection()
    {
        var homepage = Config.Preference.Homepage;
        var type = homepage.Type;
        return (type, type == Preset ? homepage.SelectedPreset : 0, type == Online ? homepage.CustomUrl?.Trim() ?? "" : "");
    }

    private void QueueRefresh()
    {
        if (refreshQueued) return;
        refreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            refreshQueued = false;
            if (IsLoaded) await RefreshAsync();
        }));
    }

    private async Task RefreshAsync()
    {
        var next = ReadSelection();
        var refresh = HomepageContent.Revision;
        var changed = selection != next;
        var forced = revision != refresh;
        selection = next;
        revision = refresh;
        var request = ++loadRequest;

        if (next.Type == LocalFile) _EnsureHomepageLiveWatcher();
        else _DisposeHomepageLiveWatcher();
        if (forced) lastCheckedUrl = null;
        if (changed || forced)
        {
            loadedContent = null;
            PanCustom.Children.Clear();
            Visibility = Visibility.Collapsed;
            PublishPreview();
        }

        try
        {
            if (next.Type == Preset && next.Preset == OfficialFeed)
            {
                if (PanCustom.Children.Count == 0)
                {
                    if (forced || newsView is null)
                    {
                        newsView = new NewsContentView();
                        if (newsView.DataContext is NewsViewModel model)
                            model.NewsItems.CollectionChanged += (_, _) => QueueFeedPreview();
                    }
                    PanCustom.Children.Add(newsView);
                    Visibility = Visibility.Visible;
                }
                PublishPreview();
                return;
            }

            if (next.Type == LocalFile)
            {
                var path = Path.Combine(ModBase.exePath, "PCL", "Custom.xaml");
                var content = await Task.Run(() => ModBase.ReadFile(path));
                if (IsCurrent(request)) LoadContent(content);
                return;
            }

            if (next.Type == Preset && next.Preset == 0)
            {
                if (changed || forced || PanCustom.Children.Count == 0)
                {
                    var hint = LauncherHints.GetRandomHint();
                    LoadContent($$"""
                        <local:WorkspaceCard Title="{DynamicResource Launch.Status.Trivia}" Margin="0,0,0,15">
                            <TextBlock Margin="25,38,23,15" FontSize="13.5" IsHitTestVisible="False" Text="{{hint}}" TextWrapping="Wrap" Foreground="{DynamicResource SyText}" />
                            <local:SymbioIconButton Height="22" Width="22" Margin="9" VerticalAlignment="Top" HorizontalAlignment="Right"
                                EventType="刷新主页" EventData="/" SvgIcon="lucide/refresh-cw"
                                AutomationProperties.Name="{DynamicResource Setup.Ui.Homepage.Refresh}" />
                        </local:WorkspaceCard>
                        """);
                }
                return;
            }

            if (next.Type == Preset && next.Preset == 1 && (changed || forced))
                HintService.Hint(Lang.Text("Launch.Homepage.Preset.EchoCave.Removed"));

            var url = next.Type == Preset ? PresetUrl(next.Preset) : next.Url;
            if (!string.IsNullOrWhiteSpace(url)) await LoadOnlineAsync(url, request);
        }
        catch (Exception ex)
        {
            if (!IsCurrent(request)) return;
            var message = Lang.Text("Launch.Error.OperationFailed");
            ModBase.Log(ex, "加载自定义主页失败", ModBase.LogLevel.Hint, userSummary: message);
        }
    }

    private bool IsCurrent(int request) =>
        IsLoaded && request == loadRequest && selection == ReadSelection() && revision == HomepageContent.Revision;

    private static string? PresetUrl(int preset) => preset switch
    {
        2 => "https://news.bugjump.net",
        3 => "https://pclsub.sodamc.com/",
        4 => "https://forgepixel.com/pcl_sub_file",
        5 => "https://pcl-bmcl.milu.ink/",
        6 => "https://raw.gitcode.com/WForst-Breeze/WhatsNewPCL/raw/main/Custom.xaml",
        7 => "https://pclhomeplazaoss.lingyunawa.top:26994/d/Homepages/Ext1nguisher/Custom.xaml",
        8 => "https://ddf.pcl-community.org/Custom.xaml",
        9 => "https://raw.gitcode.com/ENC_Euphony/PCL-AI-Summary-HomePage/raw/master/Custom.xaml",
        10 => "https://pcl.wyc-w.top/index.xaml",
        11 => "https://www.xxag.top/mkss",
        12 => "https://qawsedrftgyhujiko.fun/pcl2/Custom.xaml",
        13 => "https://bangumi.p.kaphia.qzz.io",
        14 => "https://s3.pysio.online/pcl2-ce/apiv2/pages/announce.xaml",
        _ => null
    };

    private async Task LoadOnlineAsync(string url, int request)
    {
        var cachePath = Path.Combine(ModBase.pathTemp, "Cache", "Custom.xaml");
        var cachedVersion = "";
        var hasCache = false;
        if (url == States.UI.SavedHomepageUrl)
        {
            var cached = await Task.Run(() => ModBase.ReadFile(cachePath));
            if (!IsCurrent(request)) return;
            if (!string.IsNullOrWhiteSpace(cached))
            {
                hasCache = true;
                LoadContent(cached);
                cachedVersion = States.UI.SavedHomepageVersion;
                if (url == lastCheckedUrl && Environment.TickCount64 - lastCheckTime < 600_000) return;
            }
        }
        if (!hasCache) HintService.Hint(Lang.Text("Launch.Homepage.Loading"));

        try
        {
            var versionUrl = url.Contains(".xaml")
                ? url.Replace(".xaml", ".xaml.ini")
                : url.BeforeFirst("?").TrimEnd('/') + "/version" + (url.Contains('?') ? "?" + url.AfterFirst("?") : "");
            var version = "";
            try
            {
                version = await Requester.FetchStringAsync(versionUrl);
                if (version.Length > 1000) version = "";
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "联网获取主页版本失败", ModBase.LogLevel.Developer);
            }

            if (!IsCurrent(request)) return;
            if (version.Length == 0 || version != cachedVersion)
            {
                var content = await Requester.FetchStringAsync(url);
                if (!IsCurrent(request)) return;
                LoadContent(content);
                await SaveCacheAsync(cachePath, url, version, content, request);
            }
            if (!IsCurrent(request)) return;
            lastCheckedUrl = url;
            lastCheckTime = Environment.TickCount64;
        }
        catch (Exception ex)
        {
            if (!IsCurrent(request)) return;
            var message = Lang.Text("Launch.Homepage.Error.Download", url);
            ModBase.Log(ex, "下载自定义主页失败", ModBase.LogLevel.Hint, userSummary: message);
        }
    }

    private async Task SaveCacheAsync(string path, string url, string version, string content, int request)
    {
        await cacheWrite.WaitAsync();
        try
        {
            if (!IsCurrent(request)) return;
            // 写入期间暂时隐藏缓存归属，避免切换地址时读到另一份主页。
            States.UI.SavedHomepageUrl = "";
            await Task.Run(() => ModBase.WriteFile(path, content));
            if (!IsCurrent(request)) return;
            States.UI.SavedHomepageVersion = version;
            States.UI.SavedHomepageUrl = url;
        }
        finally
        {
            cacheWrite.Release();
        }
    }

    #region 主页内容解析与热更新

    /// <summary>
    ///     从文本内容中加载主页。
    ///     必须在 UI 线程调用。
    /// </summary>
    private void LoadContent(string content)
    {
        if (content == loadedContent)
        {
            _QueueHomepageLivePatchApply();
            return;
        }
        loadedContent = content;
        PanCustom.Children.Clear();
        Visibility = Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(content))
        {
            PublishPreview();
            return;
        }

        var startedAt = Environment.TickCount64;
        try
        {
            var xaml = ModMain.ArgumentReplace(content);
            while (xaml.Contains("xmlns"))
                xaml = xaml.RegexReplace("xmlns[^\"']*(\"|')[^\"']*(\"|')", "").Replace("xmlns", "");
            xaml =
                $"<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:sys=\"clr-namespace:System;assembly=System.Runtime\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:local=\"clr-namespace:PCL;assembly=Plain Craft Launcher 2\">{xaml}</StackPanel>";
            PanCustom.Children.Add((UIElement)ModBase.GetObjectFromXML(xaml, out var sanitizeResult));
            Visibility = Visibility.Visible;
            PublishPreview();
            _ShowSanitizeHints(sanitizeResult);
            _QueueHomepageLivePatchApply();
        }
        catch (Exception ex)
        {
            var title = Lang.Text("Launch.Homepage.LoadFailed.Title");
            if (ModBase.modeDebug)
            {
                ModBase.Log(ex, "主页 XAML 加载失败");
                if (ModMain.MyMsgBox(
                        ex is UnauthorizedAccessException ? ex.Message : Lang.Text("Launch.Homepage.LoadFailed.Message", ex),
                        title, Lang.Text("Launch.Homepage.LoadFailed.Retry"), Lang.Text("Common.Action.Cancel")) == 1)
                    HomepageContent.RequestRefresh();
            }
            else ModBase.Log(ex, title, ModBase.LogLevel.Hint, userSummary: title);
            PublishPreview();
            return;
        }
        var elapsed = Environment.TickCount64 - startedAt;
        if (elapsed > 3000)
            HintService.Hint(Lang.Text("Launch.Homepage.SlowWarning", Lang.Number(elapsed / 1000d, "N1")));
    }

    private void PublishPreview()
    {
        if (selection.Type is not (LocalFile or Online or Preset))
        {
            ClearValue(PreviewPropertyKey);
            return;
        }

        var title = Lang.Text(selection switch
        {
            (Preset, 0, _) => "Launch.Status.Trivia",
            (Preset, 2, _) => "Launch.Homepage.Preview.MinecraftNews",
            (Preset, OfficialFeed, _) => "Setup.Ui.Homepage.Preset.McOfficialFeed",
            _ => "Launch.Homepage.Preview.Title"
        });
        HomepageWidget[] widgets;
        if (selection is (Preset, OfficialFeed, _))
        {
            widgets = newsView?.DataContext is NewsViewModel model
                ? model.NewsItems.Select(article => new HomepageWidget(article.Title, article.Description, article)).ToArray()
                : [];
        }
        else
        {
            widgets = CreateWidgets(title).ToArray();
        }
        if (Preview is not { } previous || previous.Title != title || !previous.Widgets.SequenceEqual(widgets))
            SetValue(PreviewPropertyKey, new HomepagePreview(title, widgets));
    }

    private void QueueFeedPreview()
    {
        if (feedPreviewQueued) return;
        feedPreviewQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            feedPreviewQueued = false;
            if (IsLoaded && selection is (Preset, OfficialFeed, _)) PublishPreview();
        }));
    }

    internal FrameworkElement? FindWidgetTarget(object target)
    {
        if (target is FrameworkElement section && PanCustom.IsAncestorOf(section)) return section;
        if (target is NewsItem article && newsView is { IsLoaded: true }) return newsView.FindArticle(article);
        return null;
    }

    private IEnumerable<HomepageWidget> CreateWidgets(string title)
    {
        var sections = WidgetSections(PanCustom).ToArray();
        for (var index = 0; index < sections.Length; index++)
        {
            var section = sections[index];
            var heading = WidgetHeading(section);
            // 有些旧主页把标题放在卡片外，合并到紧随其后的无标题卡片。
            if (section is ContentControl { Content: string } && heading is not null &&
                index + 1 < sections.Length && sections[index + 1] is WorkspaceCard next &&
                string.IsNullOrWhiteSpace(next.Title))
            {
                section = next;
                index++;
            }

            var text = PreviewElements(section)
                .Select(element => CleanText(element switch
                {
                    TextBlock block => block.Text,
                    Paragraph paragraph => new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text,
                    SelectionRow row => row.Title,
                    SymbioNotice notice => notice.Text,
                    _ => null
                }))
                .Where(text => text is not null)
                .Distinct()
                .Where(text => text != heading)
                .Take(2)
                .ToArray();
            if (heading is null && text.FirstOrDefault() is { Length: <= 46 } shortText)
            {
                yield return new HomepageWidget(shortText, text.ElementAtOrDefault(1), section);
                continue;
            }

            yield return new HomepageWidget(heading ?? title, text.FirstOrDefault(), section);
        }
    }

    private static string? CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Any(char.IsLetter) ? line : null;
    }

    private static string? WidgetHeading(FrameworkElement element) => CleanText(element switch
    {
        WorkspaceCard card => card.Title,
        ExpandableSection section => section.Title,
        HeaderedContentControl header => header.Header as string,
        SelectionRow row => row.Title,
        ContentControl { Content: string title } => title,
        _ => null
    });

    private static IEnumerable<FrameworkElement> WidgetSections(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<FrameworkElement>())
        {
            if (child.Visibility != Visibility.Visible) continue;
            if (child is WorkspaceCard or ExpandableSection or HeaderedContentControl ||
                child is not (Panel or Decorator or ScrollViewer) and not ContentControl { Content: FrameworkElement })
            {
                yield return child;
                continue;
            }
            foreach (var section in WidgetSections(child)) yield return section;
        }
    }

    private static IEnumerable<DependencyObject> PreviewElements(DependencyObject root)
    {
        if (root is UIElement { Visibility: not Visibility.Visible }) yield break;
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            foreach (var element in PreviewElements(child)) yield return element;
        }
    }

    private static void _ShowSanitizeHints(XamlEventSanitizer.SanitizeResult result)
    {
        foreach (var unsupported in result.UnsupportedTypesFound)
            HintService.Hint(Lang.Text("Event.Sanitize.UnsupportedTypeHint", unsupported), HintType.Error);

        foreach (var unknown in result.UnrecognizedTypes)
            HintService.Hint(Lang.Text("Event.Sanitize.UnknownTypeHint", unknown), HintType.Error);
    }

    private const string homepageLivePatchFileName = "CustomLive.json";
    private const string homepageLiveSupportFileName = "CustomLive.supported.json";
    // 补丁由外部工具写入，限定可修改的属性以保护启动器界面状态。
    private static readonly Dictionary<string, string> _homepageLiveAllowedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text"] = "Text",
        ["title"] = "Title",
        ["info"] = "Info",
        ["tooltip"] = "ToolTip",
        ["visibility"] = "Visibility",
        ["isEnabled"] = "IsEnabled",
        ["opacity"] = "Opacity"
    };
    private FileSystemWatcher? _homepageLiveWatcher;
    private DispatcherTimer? _homepageLivePatchTimer;
    private int _livePatchRead;

    private void _EnsureHomepageLiveWatcher()
    {
        if (_homepageLiveWatcher is not null) return;

        try
        {
            var directory = _GetHomepageLiveDirectory();
            Directory.CreateDirectory(directory);
            _WriteHomepageLiveSupportMarker(directory);

            _homepageLiveWatcher = new FileSystemWatcher(directory, homepageLivePatchFileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
            };
            _homepageLiveWatcher.Changed += (_, _) => _QueueHomepageLivePatchApply();
            _homepageLiveWatcher.Created += (_, _) => _QueueHomepageLivePatchApply();
            _homepageLiveWatcher.Renamed += (_, _) => _QueueHomepageLivePatchApply();
            _homepageLiveWatcher.EnableRaisingEvents = true;
            _QueueHomepageLivePatchApply();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Page] Failed to start custom homepage live patch watcher", ModBase.LogLevel.Developer);
        }
    }

    private void _DisposeHomepageLiveWatcher()
    {
        if (_homepageLiveWatcher is null) return;
        try
        {
            _homepageLiveWatcher?.Dispose();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Page] Failed to dispose custom homepage live patch watcher", ModBase.LogLevel.Developer);
        }

        _homepageLiveWatcher = null;

        try
        {
            if (_homepageLivePatchTimer != null)
            {
                _homepageLivePatchTimer.Stop();
                _homepageLivePatchTimer.Tick -= _HomepageLivePatchTimerTick;
                _homepageLivePatchTimer = null;
            }
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Page] Failed to dispose custom homepage live patch debounce timer", ModBase.LogLevel.Developer);
        }

        _DeleteHomepageLiveSupportMarker();
    }

    private void _QueueHomepageLivePatchApply()
    {
        ModBase.RunInUi(() =>
        {
            if (!IsLoaded || _homepageLiveWatcher is null) return;
            _livePatchRead++;
            _homepageLivePatchTimer ??= new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _homepageLivePatchTimer.Tick -= _HomepageLivePatchTimerTick;
            _homepageLivePatchTimer.Tick += _HomepageLivePatchTimerTick;
            _homepageLivePatchTimer.Stop();
            _homepageLivePatchTimer.Start();
        });
    }

    private async void _HomepageLivePatchTimerTick(object? sender, EventArgs e)
    {
        _homepageLivePatchTimer?.Stop();
        if (PanCustom.Children.Count == 0 || selection.Type != LocalFile) return;

        var request = loadRequest;
        var patchRead = _livePatchRead;
        var file = Path.Combine(_GetHomepageLiveDirectory(), homepageLivePatchFileName);
        try
        {
            var token = await Task.Run(() => File.Exists(file)
                ? JsonNode.Parse(_ReadHomepageLivePatchFile(file),
                    new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                : null);
            if (token is null || !IsCurrent(request) || patchRead != _livePatchRead) return;
            foreach (var patch in _EnumerateHomepageLivePatches(token))
                _ApplyHomepageLivePatch(patch);
            PublishPreview();
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Page] Failed to apply custom homepage live patches", ModBase.LogLevel.Developer);
        }
    }

    private static string _ReadHomepageLivePatchFile(string file)
    {
        Exception? lastException = null;
        for (var i = 0; i < 3; i++)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (Exception ex)
            {
                lastException = ex;
                Thread.Sleep(50);
            }
        }

        throw lastException ?? new IOException("Unable to read custom homepage live patch file.");
    }

    private static string _GetHomepageLiveDirectory()
    {
        return Path.Combine(ModBase.exePath, "PCL");
    }

    private static void _WriteHomepageLiveSupportMarker(string directory)
    {
        try
        {
            var marker = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true })
            {
                ["processId"] = Environment.ProcessId,
                ["processPath"] = Environment.ProcessPath ?? "",
                ["patchFile"] = homepageLivePatchFileName,
                ["startedAt"] = DateTime.Now.ToString("O", CultureInfo.InvariantCulture)
            };
            File.WriteAllText(Path.Combine(directory, homepageLiveSupportFileName), marker.ToJsonString());
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Page] Failed to write custom homepage live patch support marker", ModBase.LogLevel.Developer);
        }
    }

    private static void _DeleteHomepageLiveSupportMarker()
    {
        try
        {
            var file = Path.Combine(_GetHomepageLiveDirectory(), homepageLiveSupportFileName);
            if (!File.Exists(file)) return;

            var marker = (JsonObject)JsonNode.Parse(_ReadHomepageLivePatchFile(file),
                new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true })!;
            if (marker["processId"]?.GetValue<int>() == Environment.ProcessId)
                File.Delete(file);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Page] Failed to delete custom homepage live patch support marker", ModBase.LogLevel.Developer);
        }
    }

    private static IEnumerable<JsonObject> _EnumerateHomepageLivePatches(JsonNode token)
    {
        if (token is JsonObject obj)
        {
            if (obj["patches"] is JsonArray patches)
            {
                foreach (var patch in patches.OfType<JsonObject>())
                    yield return patch;
                yield break;
            }

            if (_TryGetString(obj, "target", "tag", "name") != null)
            {
                yield return obj;
                yield break;
            }

            foreach (var property in obj)
            {
                if (property.Value is not JsonObject patch) continue;
                patch = (JsonObject)JsonNode.Parse(patch.ToJsonString(),
                    new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true })!;
                patch["target"] ??= property.Key;
                yield return patch;
            }
        }
        else if (token is JsonArray array)
        {
            foreach (var patch in array.OfType<JsonObject>())
                yield return patch;
        }
    }

    private void _ApplyHomepageLivePatch(JsonObject patch)
    {
        var target = _TryGetString(patch, "target", "tag", "name");
        if (string.IsNullOrWhiteSpace(target)) return;

        foreach (var element in _FindElementsByTag(PanCustom, target))
            _ApplyHomepageLivePatchToElement(element, patch);
    }

    private void _ApplyHomepageLivePatchToElement(FrameworkElement element, JsonObject patch)
    {
        _SetPropertyIfPresent(element, patch, "text", "Text");
        _SetPropertyIfPresent(element, patch, "title", "Title");
        _SetPropertyIfPresent(element, patch, "info", "Info");
        _SetPropertyIfPresent(element, patch, "tooltip", "ToolTip");
        _SetPropertyIfPresent(element, patch, "toolTip", "ToolTip");
        _SetPropertyIfPresent(element, patch, "visibility", "Visibility");
        _SetPropertyIfPresent(element, patch, "isEnabled", "IsEnabled");
        _SetPropertyIfPresent(element, patch, "opacity", "Opacity");

        if (patch["properties"] is JsonObject properties)
        {
            foreach (var property in properties)
                _TrySetElementProperty(element, property.Key, property.Value?.ToString() ?? "");
        }

        var childrenXaml = _TryGetString(patch, "childrenXaml", "ChildrenXaml");
        if (!string.IsNullOrEmpty(childrenXaml) && element is Panel panel)
            _ReplacePanelChildren(panel, childrenXaml);
    }

    private static void _SetPropertyIfPresent(FrameworkElement element, JsonObject patch, string jsonName, string propertyName)
    {
        if (patch.TryGetPropertyValue(jsonName, out var value))
            _TrySetElementProperty(element, propertyName, value?.ToString() ?? "");
    }

    private static bool _TrySetElementProperty(FrameworkElement element, string propertyName, string value)
    {
        if (!_homepageLiveAllowedProperties.TryGetValue(propertyName, out var allowedPropertyName))
        {
            ModBase.Log($"[Page] Skipped unsupported live patch property {propertyName}", ModBase.LogLevel.Developer);
            return false;
        }

        propertyName = allowedPropertyName;
        var property = element.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
        if (property == null || !property.CanWrite) return false;

        try
        {
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var trimmedValue = value.Trim();
            object convertedValue;
            if (propertyType == typeof(string))
                convertedValue = value;
            else if (propertyType == typeof(object))
                convertedValue = value;
            else if (propertyType == typeof(bool) && bool.TryParse(trimmedValue, out var boolValue))
                convertedValue = boolValue;
            else if (propertyType == typeof(int) && int.TryParse(trimmedValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
                convertedValue = intValue;
            else if (propertyType == typeof(double) && double.TryParse(trimmedValue, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var doubleValue))
                convertedValue = doubleValue;
            else if (propertyType == typeof(Visibility))
            {
                if (!Enum.TryParse(trimmedValue, true, out Visibility visibilityValue))
                    return false;
                convertedValue = visibilityValue;
            }
            else if (propertyType.IsEnum && Enum.TryParse(propertyType, trimmedValue, true, out var enumValue))
                convertedValue = enumValue;
            else
                return false;

            property.SetValue(element, convertedValue);
            return true;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, $"[Page] Failed to set live patch property {propertyName}", ModBase.LogLevel.Developer);
            return false;
        }
    }

    private static void _ReplacePanelChildren(Panel panel, string childrenXaml)
    {
        var content = ModMain.ArgumentReplace(childrenXaml);
        while (content.Contains("xmlns"))
            content = content.RegexReplace("xmlns[^\"']*(\"|')[^\"']*(\"|')", "").Replace("xmlns", "");

        var wrapped =
            $"<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:sys=\"clr-namespace:System;assembly=System.Runtime\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:local=\"clr-namespace:PCL;assembly=Plain Craft Launcher 2\">{content}</StackPanel>";

        if (ModBase.GetObjectFromXML(wrapped) is not Panel parsedPanel) return;

        var children = parsedPanel.Children.OfType<UIElement>().ToList();
        parsedPanel.Children.Clear();
        panel.Children.Clear();
        foreach (var child in children)
            panel.Children.Add(child);
    }

    private static IEnumerable<FrameworkElement> _FindElementsByTag(DependencyObject root, string tag)
    {
        if (root is FrameworkElement element &&
            string.Equals(element.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            yield return element;

        int count;
        try
        {
            count = VisualTreeHelper.GetChildrenCount(root);
        }
        catch
        {
            yield break;
        }

        for (var i = 0; i < count; i++)
        {
            foreach (var child in _FindElementsByTag(VisualTreeHelper.GetChild(root, i), tag))
                yield return child;
        }
    }

    private static string? _TryGetString(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetPropertyValue(name, out var value))
                return value?.ToString();
        }

        return null;
    }

    #endregion
}
