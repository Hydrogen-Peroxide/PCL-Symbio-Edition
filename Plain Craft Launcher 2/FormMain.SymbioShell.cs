using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

/// <summary>
///     Host adapter between FormMain's legacy page system and the Symbio shell.
///     The shell owns presentation; routing, launching and accounts stay with the existing pages and modules.
/// </summary>
public partial class FormMain
{
    private SymbioShell? shell;
    private SymbioAccountPanel? shellAccountPanel;
    private CustomHomepageView? customHomepage;
    private ContentControl? customHomepageHost;
    private bool shellAccountPageOpen;
    private bool IsShellHome => (pageCurrent.page is PageType.Launch or PageType.Bedrock) && !shellAccountPageOpen;
    private SymbioShellState shellState = new();

    /// <summary>RefreshShell 的合并标记：1 表示本帧已排过一次刷新。</summary>
    private int shellRefreshPending;

    /// <summary>右下角悬浮按钮与面板边缘的间距（与 FormMain.xaml 里 PanExtraButtons 的 Margin 保持一致）。</summary>
    private const double ExtraButtonMargin = 14;

    /// <summary>外置 Dock 时，扩展按钮与主面板底边之间的安全间距。</summary>
    private const double ExtraButtonInsideGap = 10;

    private static bool IsDetachedDock(int placement) => placement == 1;

    internal SymbioShell? Stage => shell;
    internal IRefreshable? InlineHomepageRefresh =>
        ReferenceEquals(customHomepageHost, shell?.HomepageHost) ? customHomepage : null;
    internal bool BedrockMode { get; private set; }

    private bool IsBedrockShell => BedrockMode || pageCurrent.page == PageType.Bedrock ||
                                   pageCurrent.page == PageType.BedrockLibrary ||
                                   pageCurrent.page == PageType.BedrockInstanceSelect ||
                                   pageCurrent.page == PageType.BedrockInstance;

    private void SwitchEdition(bool bedrock)
    {
        BedrockMode = bedrock;
        if (bedrock) BedrockLaunchSession.Current.DetectBedrockInstallation();
        RefreshShell();
    }

    internal void ImportBedrockPackage()
    {
        if (BedrockLaunchSession.Current.IsImporting) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Lang.Text("Bedrock.Import.DialogTitle"),
            Filter = Lang.Text("Bedrock.Import.Filter"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        BedrockLaunchSession.Current.ImportPackage(dialog.FileName);
    }

    internal void ImportBedrockModpack()
    {
        if (BedrockLaunchSession.Current.IsImporting) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Lang.Text("Bedrock.Modpack.DialogTitle"),
            Filter = Lang.Text("Bedrock.Modpack.Filter"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        _ = BedrockLaunchSession.Current.ImportModpackV2Async(dialog.FileName);
    }

    private void LaunchRecent(HomePlayHistory history)
    {
        if (history.Bedrock)
        {
            SwitchEdition(true);
            if (!ModBedrockInstance.GetLocalVersions().Contains(history.Instance))
            {
                PageChange(PageType.BedrockInstanceSelect);
                return;
            }
            BedrockLaunchSession.Current.SelectVersion(history.Instance);
        }
        else
        {
            SwitchEdition(false);
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(history.Instance));
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(ModFolder.mcFolderSelected))
            {
                PageChange(PageType.InstanceSelect);
                return;
            }
            var instance = new McInstance(name);
            if (!string.Equals(instance.PathInstance, history.Instance, StringComparison.OrdinalIgnoreCase) || !instance.Check())
            {
                PageChange(PageType.InstanceSelect);
                return;
            }
            ModInstanceList.McMcInstanceSelected = instance;
            States.Game.SelectedInstance = instance.Name;
        }
        LaunchSelectedEdition();
    }

    private void LaunchSelectedEdition()
    {
        if (BedrockMode)
            BedrockLaunchSession.Current.RequestLaunch();
        else if (JavaLaunchSession.Action(!Config.Preference.Hide.PageDownload || ShellNavigation.RevealHidden) == JavaLaunchAction.Download)
            PageChange(PageType.Download, PageSubType.DownloadInstall);
        else
            JavaLaunchSession.TryLaunch();
    }

    private readonly bool alternateBrand = PCL.Core.Utils.RandomUtils.NextInt(1, 1000) == 233;
    internal void RefreshBrand() => shell?.SetBrand(
        PCL.Core.UI.Theme.ThemeService.CurrentTheme == ColorTheme.HmclBlue ? 4 : (int)Config.Preference.WindowTitleType,
        Config.Preference.WindowTitleCustomText, Config.Preference.TopBarLeftAlign, alternateBrand);
    internal void LoadBrandImage(string? path) => shell?.LoadBrandImage(path);

    private void StartWorkspaceWarmup(object? sender, EventArgs e)
    {
        ContentRendered -= StartWorkspaceWarmup;
        if (Config.Preference.LowUsageMode) return;

        var steps = new Queue<Action>(
        [
            () =>
            {
                if (Config.Preference.Hide.PageDownload) return;
                (ModMain.frmDownloadLeft ??= new DownloadNavigation()).PrepareJavaInstaller();
            },
            () =>
            {
                if (Config.Preference.Hide.PageSetup) return;
                (ModMain.frmSetupLeft ??= new SettingsNavigation()).PageGet(PageSubType.SetupLaunch);
            },
            () =>
            {
                if (Config.Preference.Hide.PageTools || Config.Preference.Hide.ToolsTest) return;
                (ModMain.frmToolsLeft ??= new ToolsNavigation()).PageGet(PageSubType.ToolsTest);
            },
            () => multiplayerLobby ??= new MultiplayerLobbyView(),
            () => skinLibraryPage ??= new SkinLibraryView()
        ]);

        // 仅构造控件，分开排队给首页留出渲染和响应输入的时间。
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.ApplicationIdle, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(420)
        };
        void Stop()
        {
            timer.Stop();
            PreviewMouseDown -= Postpone;
            PreviewKeyDown -= Postpone;
            Closed -= OnClosed;
        }
        void OnClosed(object? _, EventArgs args) => Stop();
        void Postpone(object? _, System.Windows.Input.InputEventArgs args)
        {
            timer.Stop();
            timer.Start();
        }

        timer.Tick += (_, _) =>
        {
            if (Config.Preference.LowUsageMode)
            {
                Stop();
                return;
            }
            if (!IsShellHome || !IsVisible || WindowState == WindowState.Minimized) return;
            try
            {
                steps.Dequeue()();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[Control] 页面预初始化失败", ModBase.LogLevel.Debug);
            }
            if (steps.Count == 0) Stop();
        };
        PreviewMouseDown += Postpone;
        PreviewKeyDown += Postpone;
        Closed += OnClosed;
        timer.Start();
    }

    private void AttachShell()
    {
        var view = new SymbioShell();
        var accountPanel = new SymbioAccountPanel();
        shell = view;
        shellAccountPanel = accountPanel;
        ModBedrockAccounts.AvatarChanged += RefreshBedrockAvatar;
        Closed += (_, _) => ModBedrockAccounts.AvatarChanged -= RefreshBedrockAvatar;

        view.ToolRequested += page =>
        {
            if (!ToolsNavigation.CanOpen(page)) return;
            LeaveAccountPage();
            PageChange(PageType.Tools, page);
            RefreshShell();
        };
        view.NavigationRequested += destination =>
        {
            LeaveAccountPage();
            switch (destination)
            {
                case SymbioDestination.Launch:
                    PageChange(PageType.Launch);
                    break;
                case SymbioDestination.Download: PageChange(PageType.Download); break;
                case SymbioDestination.Lan: PageChange(PageType.Lan); break;
                case SymbioDestination.SkinLibrary: PageChange(PageType.SkinLibrary); break;
                case SymbioDestination.Setup: PageChange(PageType.Setup); break;
                case SymbioDestination.Tools: PageChange(PageType.Tools); break;
            }
            RefreshShell();
        };
        view.EditionRequested += SwitchEdition;
        view.HomeDetailsRequested += (_, _) => PageChange(PageType.LaunchLogs);
        view.CustomHomepageRequested += widget =>
        {
            homeContent ??= new HomeContentView();
            homeContent.RequestWidget(widget);
            PageChange(PageType.HomeContent);
        };
        view.MinimizeRequested += (_, args) => BtnTitleMin_Click(this, args);
        view.CloseRequested += (_, args) => BtnTitleClose_Click(this, args);
        view.DragRequested += (_, _) => BeginNonModalDrag();
        view.BackRequested += (_, _) =>
        {
            if (shellAccountPageOpen)
            {
                LeaveAccountPage();
                RefreshShell();
            }
            else
            {
                PageBack();
            }
        };
        BedrockLaunchSession.Current.StateChanged += RefreshShellLaunch;
        BedrockLaunchSession.Current.LibraryChanged += RefreshShell;
        BedrockLaunchSession.Current.CatalogRequested += () => PageChange(PageType.Download, PageSubType.DownloadBedrock);
        ShellNavigation.VisibilityChanged += ShellNavigation.RefreshVisibility;
        JavaLaunchSession.Changed += RefreshShell;
        ProfileSkins.AvatarChanged += RefreshShell;
        Loaded += (_, _) => JavaLaunchSession.Initialize();
        LiveGameLogs.SessionsChanged += () => ModBase.RunInUi(() => BtnExtraLog?.ShowRefresh());
        view.StartRequested += (_, _) => LaunchSelectedEdition();
        view.RecentRequested += LaunchRecent;
        view.CancelRequested += (_, _) =>
        {
            if (!BedrockMode) JavaLaunchSession.Cancel();
        };
        view.SelectInstanceRequested += (_, _) =>
            PageChange(IsBedrockShell ? PageType.BedrockInstanceSelect : PageType.InstanceSelect);
        view.InstanceSettingsRequested += (_, _) => OpenShellInstanceSettings();
        view.AccountRequested += (_, _) => ShowAccountPage();

        HookAccountPanel(accountPanel);
        ModLaunch.mcLaunchLoader.OnStateChangedUi += (_, _, _) => RefreshShell();
        // Theme and colour-mode changes rewrite the PCL ramp; the shell palette follows right after.
        PCL.Core.UI.Theme.ThemeService.ColorModeChanged += (_, _) => ModBase.RunInUi(RefreshShell);
        PCL.Core.UI.Theme.ThemeService.ColorThemeChanged += _ => ModBase.RunInUi(RefreshShell);
        void RefreshContrast(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast)) RefreshShell();
        }
        SystemParameters.StaticPropertyChanged += RefreshContrast;
        Closed += (_, _) => SystemParameters.StaticPropertyChanged -= RefreshContrast;

        ContentRendered += StartWorkspaceWarmup;
        view.TitleHelpRequested += BtnTitleHelp_Click;
        PanForm.Children.Remove(PanMain);
        Grid.SetRow(view, 0);
        Grid.SetRowSpan(view, 2);
        Grid.SetColumnSpan(view, 2);
        PanForm.Children.Insert(PanForm.Children.IndexOf(PanHint), view);

        // Detached dock: the window shape becomes main panel + dock island (see SymbioShell.Dock.cs).
        view.WindowShapeChanged += (_, _) => UpdateWindowShape();
        ApplyDockPlacement(Config.Preference.DockPlacement);

        // The left page frame becomes the sheet's secondary column; PanMain keeps only the right page.
        var sidebarFrame = (Border)PanMainLeft.Parent;
        PanMain.Children.Remove(sidebarFrame);
        view.SetHostedSidebar(sidebarFrame);
        view.SetPageContent(PanMain);
        // 窗口刚创建：必须同帧拿到正确状态，不能等 Background 派发
        RefreshShellNow();
        view.Loaded += (_, _) =>
        {
            if (!States.UI.SymbioGuideCompleted)
                view.ShowGuide();
        };
    }

    private void OpenShellInstanceSettings()
    {
        if (!IsBedrockShell)
        {
            var instance = ModInstanceList.McMcInstanceSelected;
            if (instance is null && !string.IsNullOrWhiteSpace(States.Game.SelectedInstance) &&
                !string.IsNullOrWhiteSpace(ModFolder.mcFolderSelected))
                instance = new McInstance(States.Game.SelectedInstance);

            if (instance is null || !Directory.Exists(instance.PathInstance))
            {
                PageChange(PageType.InstanceSelect);
                return;
            }

            ModInstanceList.McMcInstanceSelected = instance;
            InstanceWorkspace.Current = instance;
            PageChange(PageType.InstanceSetup);
            return;
        }

        var versions = ModBedrockInstance.GetLocalVersions();
        var configured = Config.Launch.BedrockSelectedVersion;
        var version = versions.FirstOrDefault(item =>
            string.Equals(item, configured, StringComparison.OrdinalIgnoreCase));
        version ??= versions.FirstOrDefault(item =>
            string.Equals(item, ModBedrockInstance.SelectedVersionId, StringComparison.OrdinalIgnoreCase));
        version ??= versions.FirstOrDefault();
        if (version is null)
        {
            PageChange(PageType.BedrockInstanceSelect);
            return;
        }

        // 页面标题和设置子页都以配置项为准；只更新内存选中项会导致标题显示“未知”。
        ModBedrockInstance.SelectedVersionId = version;
        BedrockLaunchSession.Current.SelectVersion(version);
        BedrockInstanceWorkspace.CurrentVersion = version;
        ModMain.frmBedrockInstanceLeft ??= new BedrockInstanceNavigation();
        ModMain.frmBedrockInstanceLeft.pageID = PageSubType.VersionSetup;
        PageChange(PageType.BedrockInstance, PageSubType.VersionSetup);
    }

    private void HookAccountPanel(SymbioAccountPanel accountPanel)
    {
        accountPanel.BedrockLoginRequested += () => StartBedrockAccountLogin(() =>
        {
            accountPanel.RefreshAccounts();
            RefreshShell();
        });
        accountPanel.AccountsChanged += RefreshShell;
        accountPanel.SkinLibraryRequested += () =>
        {
            LeaveAccountPage();
            PageChange(PageType.SkinLibrary);
            RefreshShell();
        };
    }

    internal void ShowAccountLogin(ModLaunch.McLoginType type, string? server = null)
    {
        ShowAccountPage();
        shellAccountPanel?.OpenLogin(type, server);
    }

    /// <summary>Opens the account page inside the sheet. Shared by the title bar and the Bedrock sidebar.</summary>
    internal void ShowAccountPage()
    {
        if (shell is not { } view || shellAccountPanel is not { } panel) return;
        shellAccountPageOpen = true;
        panel.ShowFor(BedrockMode);
        view.SetPageContent(panel);
        RefreshShell();
        panel.PlayPageTransition();
    }

    /// <summary>
    ///     LF-style page entrance: the new page rises in on an under-damped spring from 97 %; moving forward along
    ///     the dock (or deeper into a sub-page) enters from below, moving back enters from above.
    /// </summary>
    private void PlayShellPageEntrance()
    {
        static int Order(PageType page) => page switch
        {
            PageType.Launch or PageType.Bedrock => 0,
            PageType.Download => 1,
            PageType.Lan => 2,
            PageType.SkinLibrary => 3,
            PageType.Setup => 4,
            PageType.Tools => 5,
            _ => 6 // sub-pages sit "below" their parents
        };

        var direction = Order(pageCurrent.page) >= Order(pageLast.page) ? 1 : -1;
        SymbioMotion.EnterPage(PanMainRight, 9 * direction, .99, SymbioMotion.PageEntrance);
    }

    private void LeaveAccountPage()
    {
        if (!shellAccountPageOpen || shell is not { } view) return;
        shellAccountPageOpen = false;
        view.SetPageContent(PanMain);
    }

    /// <summary>
    ///     合并刷新：多个数据源（启动状态、实例列表、主题、账号）会在同一瞬间各调一次，
    ///     这里用一次性 Background 派发把它们压成一帧，避免 24 个调用点叠加成"每来一条刷一次"。
    /// </summary>
    internal void RefreshShell()
    {
        if (shell is null) return;
        if (Interlocked.Exchange(ref shellRefreshPending, 1) != 0) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref shellRefreshPending, 0);
            RefreshShellCore();
        }));
    }

    /// <summary>立即刷新，用于窗口刚创建、必须同帧拿到正确状态的场景。</summary>
    internal void RefreshShellNow()
    {
        Interlocked.Exchange(ref shellRefreshPending, 0);
        RefreshShellCore();
    }

    private void RefreshShellCore()
    {
        if (shell is not { } view) return;

        SymbioPalette.Apply(ThemeManager.IsDarkMode);
        // Fluent acrylic fallback colours (AcrylicInAppFillColorDefault fallback).
        view.SetMaterialFallback(SymbioPalette.MaterialFallback);
        var hide = Config.Preference.Hide;
        static Visibility Destination(bool hidden) => hidden && !ShellNavigation.RevealHidden ? Visibility.Collapsed : Visibility.Visible;
        view.SetDestinationVisibility(Destination(hide.PageDownload), Destination(hide.PageSetup), Destination(hide.PageTools));
        BtnExtraShutdown.ShowRefresh();
        RefreshShellBackdrop(view);

        var isBedrock = BedrockMode;
        var isSkinLibrary = pageCurrent.page == PageType.SkinLibrary;
        // Pages without an explicit width get the standard column; empty placeholder pages get none.
        var sidebarWidth = PanMainLeft.Child switch
        {
            FrameworkElement { Width: var width } when double.IsFinite(width) => width,
            Panel { Children.Count: > 0 } => 216d,
            _ => 0d
        };
        view.SetHostedPageHeader(isSkinLibrary && !shellAccountPageOpen ? skinLibraryHeader : null);

        var (accountName, accountDetail, accountAvatar, accountIdentity) = ResolveShellAccount(isBedrock);
        // 子页面不显示启动卡片，返回主页时再解析实例元数据和图标。
        var instance = IsShellHome ? ResolveShellInstance(isBedrock) :
            (HasInstance: shellState.HasInstance, Name: shellState.InstanceName,
                Description: shellState.InstanceDescription, Icon: shellState.InstanceIcon);
        var launch = ResolveShellLaunch(isBedrock);

        var next = new SymbioShellState
        {
            IsHome = IsShellHome,
            Destination = pageCurrent.page switch
            {
                PageType.Download => SymbioDestination.Download,
                PageType.Lan => SymbioDestination.Lan,
                PageType.SkinLibrary => SymbioDestination.SkinLibrary,
                PageType.Setup => SymbioDestination.Setup,
                PageType.Tools => SymbioDestination.Tools,
                _ => SymbioDestination.Launch
            },
            PageTitle = ShellPageTitle(),
            CanGoBack = shellAccountPageOpen || pageStack.Any() || !string.IsNullOrEmpty(PageNameGet(pageCurrent)),
            ShowSidebar = !isSkinLibrary && !shellAccountPageOpen,
            SidebarWidth = sidebarWidth,
            IsBedrock = isBedrock,
            AccountName = accountName,
            AccountDetail = accountDetail,
            AccountAvatar = accountAvatar,
            AccountIdentity = accountIdentity,
            HasInstance = instance.HasInstance,
            InstanceName = instance.Name,
            InstanceDescription = instance.Description,
            InstanceIcon = instance.Icon,
            CanLaunch = launch.CanLaunch,
            LaunchText = launch.Text,
            IsLaunching = launch.IsLaunching,
            CanCancelLaunch = launch.CanCancel,
            LaunchStatus = launch.Status,
            LaunchProgress = launch.Progress
        };
        UpdateHomepageHost(next.IsHome ? view.HomepageHost :
            pageCurrent.page == PageType.HomeContent && !shellAccountPageOpen ? homeContent?.HomepageHost : null);
        // 状态没变就不重推一遍：record 是值比较，能挡掉大部分无效刷新（尤其是启动进度条那种高频回调）
        if (next == shellState) return;
        shellState = next;
        view.SetState(next);
    }

    private void UpdateHomepageHost(ContentControl? host)
    {
        if (ReferenceEquals(host, customHomepageHost)) return;
        // 主页和详情复用同一棵控件树，保留自定义交互和文件监听状态。
        if (customHomepageHost is not null) customHomepageHost.Content = null;
        customHomepageHost = host;
        if (host is null) return;
        customHomepage ??= new CustomHomepageView();
        customHomepage.SetPreviewMode(ReferenceEquals(host, shell?.HomepageHost));
        host.Content = customHomepage;
        if (ReferenceEquals(host, homeContent?.HomepageHost)) homeContent?.RevealRequestedWidget();
    }

    /// <summary>
    ///     Cheap refresh used by the launch progress timers: only the launch fields of the last snapshot change.
    /// </summary>
    internal void RefreshShellLaunch()
    {
        if (shell is not { } view) return;
        var launch = ResolveShellLaunch(shellState.IsBedrock);
        if (launch.CanLaunch == shellState.CanLaunch && launch.IsLaunching == shellState.IsLaunching &&
            launch.CanCancel == shellState.CanCancelLaunch && launch.Text == shellState.LaunchText &&
            launch.Status == shellState.LaunchStatus && launch.Progress == shellState.LaunchProgress) return;
        var next = shellState with
        {
            CanLaunch = launch.CanLaunch,
            LaunchText = launch.Text,
            IsLaunching = launch.IsLaunching,
            CanCancelLaunch = launch.CanCancel,
            LaunchStatus = launch.Status,
            LaunchProgress = launch.Progress
        };
        shellState = next;
        view.SetState(shellState);
    }

    private string ShellPageTitle()
    {
        if (shellAccountPageOpen) return Lang.Text("Symbio.Account.Title");

        return pageCurrent.page switch
        {
            PageType.Download => Lang.Text("Main.Tab.Download"),
            PageType.Setup => Lang.Text("Main.Tab.Settings"),
            PageType.Tools => Lang.Text("Main.Tab.Tools"),
            PageType.Lan => Lang.Text("Main.Title.Lan"),
            PageType.SkinLibrary => string.Empty, // the hosted header already carries the title
            PageType.Bedrock => Lang.Text("Main.Tab.Bedrock"),
            _ => PageNameGet(pageCurrent)
        };
    }

    /// <summary>Applies the dock placement setting (0 = bottom, 1 = detached, 2 = top).</summary>
    internal void ApplyDockPlacement(int placement)
    {
        if (shell is null) return;
        shell.DockDetached = IsDetachedDock(placement);
        shell.DockAtTop = placement == 2;
        UpdateWindowShape();
    }

    /// <summary>Clips the window to the shell's shape: the rounded panel, or panel + detached dock island.</summary>
    internal void UpdateWindowShape()
    {
        var size = PanBack.RenderSize;
        // 拉伸窗口时每帧都会触发；尺寸和 Dock 状态都没变时跳过，避免重复分配几何对象和改写 Margin。
        if (size == _lastShapedSize && (shell?.DetachedDockBand ?? 0) == _lastShapedDockBand) return;
        _lastShapedSize = size;
        _lastShapedDockBand = shell?.DetachedDockBand ?? 0;
        RectForm.Rect = new Rect(size);
        var shape = shell?.BuildWindowShape(PanBack, size);
        PanBack.Clip = shape ?? (Geometry)RectForm;

        // 遮罩仍覆盖外置导航栏，弹窗只在主面板内测量，避免底部按钮被窗口轮廓裁掉。
        var dockBand = shell?.DetachedDockBand ?? 0;
        if (PanMsg is not null)
            PanMsg.Margin = new Thickness(0, 0, 0, dockBand);

        // 外置 Dock 时窗口被裁成「主面板 + Dock 岛」，主面板底部上方留出一条透明带；
        // 右下角的悬浮按钮（启动器扩展按钮）必须整体上移到主面板以内，Dock 本身仍保持外置。
        if (PanExtraButtons is not null)
            PanExtraButtons.Margin = new Thickness(0, 0, ExtraButtonMargin,
                ExtraButtonMargin + dockBand + ExtraButtonInsideGap);
    }

    private Size _lastShapedSize;
    private double _lastShapedDockBand = -1;

    private void RefreshShellBackdrop(SymbioShell view)
    {
        // A user wallpaper is drawn by the shell itself so every glass surface can sample it.
        var userWallpaper = ImgBack.Visibility == Visibility.Visible && ImgBack.Background is ImageBrush brush
            ? brush.ImageSource
            : null;
        var videoSource = ImgBack.Visibility == Visibility.Visible ? VideoBack.Source : null;
        var isVideo = videoSource is not null;
        var videoOpacity = userWallpaper is null && isVideo ? Config.Preference.Background.WallpaperOpacity / 1000d : 0;

        // 视频模式：shell 内部的 MediaElement 播放视频，旧 MediaElement 暂停避免双份解码；
        // ModVideoBack 的播放/暂停/停止通过 ShellPlay/ShellPause/ShellStop 委托同时驱动两边。
        ModVideoBack.ShellPlay = () => view.ShellVideoPlay();
        ModVideoBack.ShellPause = () => view.ShellVideoPause();
        ModVideoBack.ShellStop = () =>
        {
            view.ShellVideoStop();
            RefreshShellBackdrop(view);
        };

        if (isVideo)
        {
            // 视频在 shell 内部播放：旧画布不再渲染视频避免双份解码。
            ImgBack.Opacity = 0;
            VideoBack.Pause();
            view.SetVideoBackdrop(videoSource, videoOpacity, !Config.Preference.LowUsageMode);
            return;
        }

        ModVideoBack.ShellPlay = null;
        ModVideoBack.ShellPause = null;
        ModVideoBack.ShellStop = null;

        if (ImgBack.Opacity != videoOpacity) ImgBack.Opacity = videoOpacity;
        view.SetVideoBackdrop(null, 0, false);

        ImageSource? backdrop = userWallpaper;
        var opacity = userWallpaper is null ? 1 : Config.Preference.Background.WallpaperOpacity / 1000d;
        if (backdrop is null)
            backdrop = SymbioBackdrop.Create(SymbioPalette.AccentHue(), SymbioPalette.IsDark, SymbioPalette.BackdropChroma);

        // Frosted glass is the shell's base material (LF-style), not tied to PCL's old "advanced material" switch.
        // Windows "transparency effects off" and high contrast still fall back to solid surfaces inside GlassMaterial.
        view.SetBackdrop(backdrop, opacity, !Config.Preference.LowUsageMode);
    }

    private void RefreshBedrockAvatar(ModBedrockAccounts.Entry entry)
    {
        if (ModBedrockAccounts.IsActive(entry)) RefreshShell();
    }

    private (string Name, string Detail, ImageSource? Avatar, string Identity) ResolveShellAccount(bool isBedrock)
    {
        if (isBedrock)
        {
            var active = ModBedrockAccounts.Active;
            if (active is null) return ("未登录", "基岩版 · Xbox", null, "");
            return (active.Gamertag, "基岩版 · Xbox", SymbioAvatars.Bedrock(active), active.Xuid);
        }

        var profile = ModProfile.selectedProfile;
        if (profile is null) return ("未登录", "Java 版", null, "");
        var kind = profile.Type switch
        {
            ModLaunch.McLoginType.Ms => "正版",
            ModLaunch.McLoginType.Legacy => "离线",
            ModLaunch.McLoginType.Auth => "外置",
            _ => string.Empty
        };
        return (profile.Username, string.IsNullOrEmpty(kind) ? "Java 版" : $"Java 版 · {kind}", SymbioAvatars.Java(profile),
            $"{profile.Type}:{profile.Server}:{profile.Uuid}");
    }

    private (bool HasInstance, string Name, string Description, ImageSource? Icon) ResolveShellInstance(bool isBedrock)
    {
        if (isBedrock)
        {
            var game = ModBedrockInstance.GetSelectedInstance();
            if (game == null)
                return (false, Lang.Text("Bedrock.Select.Title"), Lang.Text("Bedrock.Status.NotSelected"), BedrockIcon());
            var icon = BedrockInstanceIcon.GetPath(ModBedrockInstance.VersionsDirectory, game.Id);
            return (true, ModBedrockInstance.GetDisplayName(ModBedrockInstance.VersionsDirectory, game.Id, game.Name),
                Lang.Text("Bedrock.Select.Instances"), icon is null ? BedrockIcon() : SymbioAvatars.Load(icon));
        }

        var instance = ModInstanceList.McMcInstanceSelected;
        if (instance is null)
        {
            var saved = States.Game.SelectedInstance;
            if (string.IsNullOrWhiteSpace(saved) || string.IsNullOrWhiteSpace(ModFolder.mcFolderSelected))
                return (false, "选择实例", "还没有选中实例", null);

            // 后台检查完成时会推送实例详情，期间只显示名称，避免重复读取同一个实例。
            instance = new McInstance(saved);
            if (!JavaLaunchSession.Ready) return (true, instance.Name, string.Empty, null);
        }
        if (!instance.IsLoaded)
        {
            try
            {
                instance.Load();
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "[Shell] 读取实例信息失败", ModBase.LogLevel.Debug);
            }
        }

        var description = instance.Info?.vanilla?.ToString() ?? string.Empty;
        return (true, instance.Name, description, JavaInstanceIcon(instance));
    }

    private static ImageSource? BedrockIcon() => SymbioAvatars.Load(Path.Combine(ModBase.pathImage, "Blocks", "Grass.png"));

    private static ImageSource? JavaInstanceIcon(McInstance instance)
    {
        var source = instance.Logo;
        if (string.IsNullOrWhiteSpace(source)) return null;
        if (!source.StartsWith("pack://", StringComparison.OrdinalIgnoreCase) && !Path.IsPathRooted(source) &&
            !string.IsNullOrWhiteSpace(instance.PathInstance))
            source = Path.Combine(instance.PathInstance, source);
        return SymbioAvatars.Load(source);
    }

    private (bool CanLaunch, string Text, bool IsLaunching, bool CanCancel, string Status, double? Progress) ResolveShellLaunch(bool isBedrock)
    {
        if (isBedrock)
        {
            var session = BedrockLaunchSession.Current;
            return (session.CanExecute, "启动基岩版", session.IsLaunching, false, session.Detail,
                session.IsLaunching && !session.IsWaitingForWindow ? session.Progress : null);
        }

        if (ModLaunch.mcLaunchLoader.State == ModBase.LoadState.Loading)
        {
            var (stage, progress) = JavaLaunchSession.ReadProgress();
            return (false, Lang.Text("Launch.Home.Button.Launch"), true, true, stage, progress);
        }

        var action = JavaLaunchSession.Action(!Config.Preference.Hide.PageDownload || ShellNavigation.RevealHidden);
        var text = Lang.Text(action switch
        {
            JavaLaunchAction.Loading => "Launch.Home.Button.Loading",
            JavaLaunchAction.Download => "Launch.Home.Button.Download",
            _ => "Launch.Home.Button.Launch"
        });
        return (JavaLaunchSession.CanExecute(action), text, false, false, string.Empty, null);
    }

    private static int bedrockLoginRunning;

    private static void StartBedrockAccountLogin(Action? onSuccess = null)
    {
        // The device-code flow waits for the browser; concurrent flows would overwrite each other's account.
        if (Interlocked.Exchange(ref bedrockLoginRunning, 1) == 1)
        {
            HintService.Hint(Lang.Text("Bedrock.Account.Waiting"), HintType.Info);
            return;
        }

        ModBase.RunInNewThread(() =>
        {
            using var cancellation = new CancellationTokenSource();
            try
            {
                var result = ModMain.frmMain!.Verification.RunAsync<BLoaderXUserLogin.LoginResult>(
                    true, cancellation, BLoaderXUserLogin.LoginAsync).GetAwaiter().GetResult();

                // Persist the account: a memory-only session falls back to the system Xbox account after restart.
                var account = ModBedrockAccounts.SaveLogin(result);
                ModBedrockAccounts.QueueAvatar(account, result.Session, refresh: true);
                if (string.IsNullOrWhiteSpace(result.RefreshToken))
                    ModBase.Log("[Bedrock] 本次登录未取得 refresh_token，账号将按票据有效期缓存，过期后需重新登录",
                        ModBase.LogLevel.Debug);

                ModBase.RunInUi(() =>
                {
                    onSuccess?.Invoke();
                });
                HintService.Hint(Lang.Text("Bedrock.Account.Switched", result.Session.XblGamertag), HintType.Success);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                HintService.Hint(Lang.Text("Launch.Account.Auth.Cancelled"), HintType.Info);
            }
            catch (Exception ex)
            {
                ModBase.Log(ex, "基岩版 Xbox 登录失败", ModBase.LogLevel.Hint,
                    userSummary: Lang.Text("Symbio.Account.SwitchFailed", ex.Message));
                HintService.Hint(Lang.Text("Symbio.Account.SwitchFailed", ex.Message), HintType.Error);
            }
            finally
            {
                Interlocked.Exchange(ref bedrockLoginRunning, 0);
            }
        }, "Bedrock Xbox Login");
    }

    /// <summary>
    ///     非模态窗口拖动。WPF 的 DragMove() 是同步模态循环：拖动期间 UI 线程只泵取拖动消息，
    ///     hover 判定和所有动画都会冻结，手感像「隔山打牛」。改用系统原生拖动消息后
    ///     移动由 OS 接管，UI 线程保持响应，hover 与动画照常工作。
    /// </summary>
    private void BeginNonModalDrag()
    {
        if (WindowState == WindowState.Maximized) return;
        if (Mouse.LeftButton != MouseButtonState.Pressed) return;
        if (PresentationSource.FromVisual(this) is not System.Windows.Interop.HwndSource source) return;

        // 先释放 WPF 的鼠标捕获，否则 SendMessage 后系统拖动收不到后续鼠标输入
        Mouse.Capture(null);
        ReleaseCapture();
        _ = SendMessage(source.Handle, WmNcButtonDown, HtCaption, 0);
    }

    private const int WmNcButtonDown = 0x00A1; // WM_NCLBUTTONDOWN
    private const int HtCaption = 2; // HTCAPTION

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);
}
