using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;
using PCLLF.Wpf.Glass;
using PCLLF.Wpf.Motion;

namespace PCL;

/// <summary>
///     The PCL SE "Symbio" launcher shell (Fluent 2): wallpaper stage, title bar with edition SelectorBar,
///     an acrylic launch card on home, an acrylic content surface hosting the legacy pages, and a
///     taskbar-style dock. All launcher operations are raised as events; FormMain decides what they do and
///     pushes a <see cref="SymbioShellState" /> back.
/// </summary>
public partial class SymbioShell : UserControl
{
    private static readonly SpringParameters EntranceSpring = SymbioMotion.PageEntrance;
    private static readonly SpringParameters PressSpring = MotionTokens.Press;
    private static readonly SpringParameters TooltipSpring = new(.26, .8);

    private const double SheetTravel = 30;
    private const double SheetDepth = .05;
    private const double DockPressedScale = .82;

    private readonly SpringMotion _sheetMotion;
    private readonly SpringMotion _heroMotion;
    private readonly SpringMotion _accountFlip;
    private readonly LeafSelectionMotion _editionMotion;
    private readonly LeafSelectionMotion _indicatorMotion;
    private readonly SpringMotion _labelXMotion;
    private readonly SpringMotion _labelOpacityMotion;
    private readonly Button[] _dockButtons;
    private readonly Dictionary<Button, (SpringMotion X, SpringMotion Y)> _dockAttraction = new();
    private readonly CompositionMotionClock _dockPointerClock = new();
    private readonly Action<double> _applyDockPointer;
    private readonly GuideStep[] _guideSteps;

    private SymbioShellState _state = new();
    private bool _labelPlaced;
    private Point _dockPointer;
    private Button? _hoveredDockButton;
    private bool _layoutPending;
    private int _guideIndex;
    private bool _guideOpen;
    private bool _guideAnimating;
    private double _accountFadeFrom = 1;
    private SymbioShellState? _shownAccount;
    private ImageSource? _fallbackInstanceIcon;

    private readonly record struct GuideStep(string TitleKey, string BodyKey, Func<FrameworkElement?> Target);

    public event Action<SymbioDestination>? NavigationRequested;
    internal event Action<FormMain.PageSubType>? ToolRequested;
    public event Action<bool>? EditionRequested;
    internal event EventHandler? HomeDetailsRequested;
    internal event Action<HomepageWidget?>? CustomHomepageRequested;
    internal ContentControl HomepageHost => HomepageContentSlot;
    private void HomeDetailsButton_Click(object sender, RoutedEventArgs e) => HomeDetailsRequested?.Invoke(this, e);
    public event EventHandler? StartRequested;
    public event EventHandler? CancelRequested;
    public event EventHandler? SelectInstanceRequested;
    public event EventHandler? InstanceSettingsRequested;
    public event EventHandler? AccountRequested;
    public event EventHandler? BackRequested;
    public event EventHandler? MinimizeRequested;
    public event EventHandler? CloseRequested;
    public event EventHandler? DragRequested;

    public SymbioShell()
    {
        InitializeComponent();
        InlineHomepage.OpenRequested += widget => CustomHomepageRequested?.Invoke(widget);
        Board.AttachColumns(LeftBoard, LeftWidgetScroll, WidgetScroll);
        LibraryScroll.SizeChanged += (_, _) =>
        {
            LibraryCards.Columns = Math.Clamp((int)(LibraryScroll.ActualWidth / 180), 1, 4);
            LibraryTip.Visibility = LibraryScroll.ActualWidth > 835 ? Visibility.Visible : Visibility.Collapsed;
        };
        Board.HistoryChanged += () => UndoWidgets.IsEnabled = Board.CanUndo;
        Board.LayoutChanged += UpdateHomeLayout;
        WidgetCanvas.SizeChanged += (_, _) => DrawWidgetSlots();
        HomeLayer.SizeChanged += (_, _) => WidgetLibrary.MaxHeight = Math.Clamp(HomeLayer.ActualHeight * .52, 165, 266);
        Board.ToolRequested += page => ToolRequested?.Invoke(page);
        Board.Play += history => RecentRequested?.Invoke(history);
        _guideSteps =
        [
            new("Symbio.Guide.Welcome.Title", "Symbio.Guide.Welcome.Body", static () => null),
            new("Symbio.Guide.Edition.Title", "Symbio.Guide.Edition.Body", () => EditionHost),
            new("Symbio.Guide.Launch.Title", "Symbio.Guide.Launch.Body", () => HeroHost),
            new("Symbio.Guide.Navigation.Title", "Symbio.Guide.Navigation.Body", () => DockLayer),
            new("Symbio.Guide.Account.Title", "Symbio.Guide.Account.Body", () => AccountChip)
        ];
        InitializeDockPlacement();
        _dockButtons = [DockLaunch, DockDownload, DockLan, DockSkinLibrary, DockSetup, DockTools];
        foreach (var button in _dockButtons) InitializeDockIconMotion(button);
        _applyDockPointer = ApplyDockPointer;

        GlassSurface.PinBackdrop(SheetLayer, SheetLayer.RenderTransform);
        GlassSurface.PinBackdrop(HeroHost, HeroHost.RenderTransform);
        _sheetMotion = new SpringMotion(this, 0, ApplySheet, EntranceSpring);
        _heroMotion = new SpringMotion(this, 0, ApplyHeroContent, EntranceSpring);
        _accountFlip = new SpringMotion(AccountContent, 1, ApplyAccountFace, new SpringParameters(.36, 1, .001, .01));
        _editionMotion = new LeafSelectionMotion(EditionPill);
        _indicatorMotion = new LeafSelectionMotion(DockIndicator);
        _labelXMotion = new SpringMotion(this, 0, value => DockLabelTranslation.X = value, TooltipSpring);
        _labelOpacityMotion = new SpringMotion(this, 0, value => DockLabel.Opacity = Math.Clamp(value, 0, 1), TooltipSpring);

        Loaded += (_, _) => ScheduleLayout();
        Unloaded += (_, _) => ClearDockPointer();
        SizeChanged += (_, _) => ScheduleLayout();
        DockItems.SizeChanged += (_, _) => ScheduleLayout();
        EditionItems.SizeChanged += (_, _) => ScheduleLayout();
        ApplyState(_state, true);
    }

    internal void ShowGuide()
    {
        if (_guideOpen) return;
        if (!IsLoaded)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ShowGuide));
            return;
        }

        _guideIndex = 0;
        _guideOpen = true;
        GuideOverlay.Visibility = Visibility.Visible;
        GuideOverlay.IsHitTestVisible = true;
        GuideOverlay.Focus();
        UpdateGuide();
        PlayGuideEnter();
    }

    private void UpdateGuide()
    {
        if (!_guideOpen) return;

        var step = _guideSteps[_guideIndex];
        GuideEyebrow.Text = Lang.Text("Symbio.Guide.Eyebrow");
        GuideTitle.Text = Lang.Text(step.TitleKey);
        GuideBody.Text = Lang.Text(step.BodyKey);
        GuideStepText.Text = Lang.Text("Symbio.Guide.Step", _guideIndex + 1, _guideSteps.Length);
        GuideTrack.Update(_guideIndex, _guideSteps.Length);
        GuideSkipButton.Content = Lang.Text("Symbio.Guide.Skip");
        GuideNextButton.Content = Lang.Text(_guideIndex == _guideSteps.Length - 1
            ? "Symbio.Guide.Finish"
            : "Symbio.Guide.Next");
        PositionGuide();
    }

    private bool IsChoosingStyle => GuideStyleContent.Visibility == Visibility.Visible;

    private void PositionGuide()
    {
        const double inset = 24d;
        var panelHeight = Math.Max(0d, ActualHeight - DetachedDockBand);
        var availableWidth = Math.Max(0d, ActualWidth - inset * 2);
        var availableHeight = Math.Max(0d, panelHeight - inset * 2);
        if (availableWidth == 0 || availableHeight == 0) return;

        GuideCard.Width = Math.Min(IsChoosingStyle ? 720d : 420d, availableWidth);
        GuideCard.MaxHeight = availableHeight;
        GuideCard.Measure(new Size(GuideCard.Width, availableHeight));
        var cardWidth = GuideCard.DesiredSize.Width;
        var cardHeight = GuideCard.DesiredSize.Height;
        var targetRect = IsChoosingStyle ? null : GetGuideTargetRect(_guideSteps[_guideIndex].Target());

        var x = (ActualWidth - cardWidth) / 2d;
        var y = (panelHeight - cardHeight) / 2d;
        GuideSpotlight.Visibility = targetRect.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (targetRect is { } rect)
        {
            Canvas.SetLeft(GuideSpotlight, rect.Left);
            Canvas.SetTop(GuideSpotlight, rect.Top);
            GuideSpotlight.Width = rect.Width;
            GuideSpotlight.Height = rect.Height;

            if (_guideIndex == 1)
            {
                x = rect.Left + (rect.Width - cardWidth) / 2d;
                y = rect.Bottom + 12d;
            }
            else if (_guideIndex == 2)
            {
                x = rect.Right + 16d;
                y = rect.Top;
            }
            else if (_guideIndex == 3)
            {
                y = DockAtTop ? rect.Bottom + 12d : rect.Top - cardHeight - 12d;
            }
            else if (_guideIndex == 4)
            {
                x = rect.Right - cardWidth;
                y = rect.Bottom + 12d;
            }
        }

        Canvas.SetLeft(GuideCard, Math.Clamp(x, inset, Math.Max(inset, ActualWidth - cardWidth - inset)));
        Canvas.SetTop(GuideCard, Math.Clamp(y, inset, Math.Max(inset, panelHeight - cardHeight - inset)));
    }

    private Rect? GetGuideTargetRect(FrameworkElement? target)
    {
        if (target is not { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 })
            return null;
        try
        {
            var rect = target.TransformToVisual(GuideOverlay).TransformBounds(new Rect(target.RenderSize));
            rect.Inflate(6, 4);
            rect.Intersect(new Rect(GuideOverlay.RenderSize));
            return rect.IsEmpty ? null : rect;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void CompleteGuide()
    {
        _guideOpen = false;
        _guideAnimating = false;
        States.UI.SymbioGuideCompleted = true;
        GuideOverlay.IsHitTestVisible = false;
        GuideOverlay.Visibility = Visibility.Collapsed;
    }

    private void FinishGuideTransition()
    {
        _guideAnimating = false;
        GuideCard.IsEnabled = true;
        if (!_guideOpen) return;

        if (IsChoosingStyle)
            GuideStylePicker.FocusCurrent();
        else
            GuideNextButton.Focus();
    }

    private void PlayGuideEnter()
    {
        if (!_guideOpen) return;
        GuideCard.BeginAnimation(UIElement.OpacityProperty, null);
        GuideCardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        GuideCardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        GuideCardTranslation.BeginAnimation(TranslateTransform.YProperty, null);

        if (ShouldSnap)
        {
            GuideCard.Opacity = 1;
            GuideCardScale.ScaleX = GuideCardScale.ScaleY = 1;
            GuideCardTranslation.Y = 0;
            FinishGuideTransition();
            return;
        }

        _guideAnimating = true;
        GuideOverlay.Focus();
        GuideCard.IsEnabled = false;
        GuideCard.Opacity = 0;
        GuideCardScale.ScaleX = GuideCardScale.ScaleY = .96;
        GuideCardTranslation.Y = 14;

        var duration = new Duration(TimeSpan.FromMilliseconds(260));
        var opacity = new DoubleAnimation(0, 1, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        opacity.Completed += (_, _) => FinishGuideTransition();
        GuideCard.BeginAnimation(UIElement.OpacityProperty, opacity);
        GuideCardScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(.96, 1, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        GuideCardScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(.96, 1, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        GuideCardTranslation.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(14, 0, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void PlayGuideExit(Action completed)
    {
        if (ShouldSnap)
        {
            completed();
            return;
        }

        _guideAnimating = true;
        GuideOverlay.Focus();
        GuideCard.IsEnabled = false;
        var duration = new Duration(TimeSpan.FromMilliseconds(130));
        var opacity = new DoubleAnimation(0, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        opacity.Completed += (_, _) =>
        {
            if (_guideOpen) completed();
        };
        GuideCard.BeginAnimation(UIElement.OpacityProperty, opacity);
        GuideCardTranslation.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, -8, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
    }

    private void GuideNextButton_Click(object sender, RoutedEventArgs e)
    {
        if (_guideAnimating) return;
        PlayGuideExit(() =>
        {
            if (_guideIndex == _guideSteps.Length - 1)
            {
                GuideStepContent.Visibility = Visibility.Collapsed;
                GuideStyleContent.Visibility = Visibility.Visible;
                PositionGuide();
            }
            else
            {
                _guideIndex++;
                UpdateGuide();
            }
            PlayGuideEnter();
        });
    }

    private void GuideSkipButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_guideAnimating) CompleteGuide();
    }

    private void GuideStyleRequested(object? sender, bool useLegacy)
    {
        if (!_guideOpen || _guideAnimating) return;

        if (useLegacy && (Window.GetWindow(this) is not FormMain main || !LegacyLauncherSwitch.TrySwitchToLegacy(main)))
        {
            GuideStyleError.Text = Lang.Text("Setup.Ui.Style.SwitchFailed");
            GuideStyleError.Visibility = Visibility.Visible;
            PositionGuide();
            return;
        }

        CompleteGuide();
    }

    private void GuideOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void GuideOverlay_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CompleteGuide();
            e.Handled = true;
        }
    }

    private void GuideOverlay_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_guideOpen)
            PositionGuide();
    }

    private bool ShouldSnap => !IsLoaded || !MotionPreferences.AllowsAnimation;

    #region Hosting

    /// <summary>Places the legacy right-hand page container inside the content surface.</summary>
    internal event EventHandler? TitleHelpRequested;
    private void SeasonalHelp_Click(object sender, RoutedEventArgs e) => TitleHelpRequested?.Invoke(this, e);

    internal void SetStageBrush(Brush? brush)
    {
        if (brush is null) ShellRoot.SetResourceReference(Panel.BackgroundProperty, "SyWindowFallback");
        else ShellRoot.Background = brush;
    }

    internal void SetBrand(int mode, string customText, bool alignLeft, bool alternate)
    {
        TitleIdentity.Visibility = mode == 0 ? Visibility.Collapsed : Visibility.Visible;
        BrandIcon.Visibility = mode is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
        BrandText.Visibility = mode is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
        BrandText.Text = mode == 2 ? customText : alternate ? "PLC SE" : "PCL SE";
        CustomBrandImage.Visibility = mode == 3 ? Visibility.Visible : Visibility.Collapsed;
        SeasonalLogo.Visibility = SeasonalHelp.Visibility = mode == 4 ? Visibility.Visible : Visibility.Collapsed;
        EditionHost.HorizontalAlignment = mode == 0 && !alignLeft ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    }

    internal void LoadBrandImage(string? path)
    {
        CustomBrandImage.Source = null;
        if (path is null || !System.IO.File.Exists(path)) return;
        var image = new System.Windows.Media.Imaging.BitmapImage();
        using var stream = System.IO.File.OpenRead(path);
        image.BeginInit();
        image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        CustomBrandImage.Source = image;
    }

    public void SetPageContent(UIElement? content)
    {
        if (!ReferenceEquals(PageContent.Content, content)) PageContent.Content = content;
    }

    /// <summary>Places the legacy left-hand page container (secondary navigation) beside the content.</summary>
    public void SetHostedSidebar(UIElement? content)
    {
        if (!ReferenceEquals(SidebarHost.Child, content)) SidebarHost.Child = content;
    }

    public void SetHostedPageHeader(UIElement? header)
    {
        var visibility = header is null ? Visibility.Collapsed : Visibility.Visible;
        if (ReferenceEquals(HostedPageHeader.Content, header) && HostedPageHeader.Visibility == visibility) return;
        HostedPageHeader.Content = header;
        HostedPageHeader.Visibility = visibility;
        UpdateSheetHeaderLayout();
    }

    private void UpdateSheetHeaderLayout()
    {
        // 让两栏从页头下方一起排版，返回按钮改变页头高度时也能保持对齐。
        var sidebarOnly = _state.Destination == SymbioDestination.Setup &&
                          SidebarHost.Visibility == Visibility.Visible && HostedPageHeader.Content is null;
        if (sidebarOnly == (Grid.GetColumnSpan(SheetHeader) == 1)) return;

        Grid.SetColumnSpan(SheetHeader, sidebarOnly ? 1 : 2);
        SheetHeader.Margin = sidebarOnly ? new Thickness(12, 20, 16, 0) : new Thickness(12, 10, 16, 10);
    }

    /// <summary>Respects the legacy "hide feature" preferences for the three optional destinations.</summary>
    public void SetDestinationVisibility(Visibility download, Visibility setup, Visibility tools)
    {
        if (DockDownload.Visibility == download && DockSetup.Visibility == setup && DockTools.Visibility == tools) return;
        DockDownload.Visibility = download;
        DockSetup.Visibility = setup;
        DockTools.Visibility = tools;
        ScheduleLayout();
    }

    private bool? _materialEnabled;
    private Color? _fallbackColor;

    public void SetBackdrop(ImageSource? wallpaper, double opacity, bool materialEnabled)
    {
        // 壁纸属性会由整个工作台继承，单独调透明度时也无需重新下发采样源。
        opacity = Math.Clamp(opacity, 0, 1);
        if (WallpaperImage.Opacity != opacity) WallpaperImage.Opacity = opacity;
        if (_materialEnabled == materialEnabled && ReferenceEquals(WallpaperImage.Source, wallpaper)) return;

        _materialEnabled = materialEnabled;
        WallpaperImage.Source = wallpaper;
        WallpaperImage.Visibility = wallpaper is null ? Visibility.Collapsed : Visibility.Visible;
        GlassMaterial.SetIsEnabled(ShellRoot, materialEnabled && wallpaper is not null);
        GlassMaterial.SetWallpaperSource(ShellRoot, materialEnabled ? wallpaper : null);
        GlassMaterial.SetWallpaperHost(ShellRoot, !materialEnabled || wallpaper is null ? null : WallpaperImage);
        if (!materialEnabled) WallpaperBlurCache.Release(WallpaperImage);
    }

    private Action? _videoEnded;

    /// <summary>把视频背景桥接进 shell：视频作为壁纸层直接播放，玻璃面使用纯色 fallback tint。</summary>
    public void SetVideoBackdrop(Uri? source, double opacity, bool materialEnabled)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        WallpaperImage.Visibility = Visibility.Collapsed;
        WallpaperImage.Source = null;
        WallpaperBlurCache.Release(WallpaperImage);
        _materialEnabled = materialEnabled;

        if (source is null)
        {
            WallpaperVideo.Stop();
            WallpaperVideo.Source = null;
            WallpaperVideo.Visibility = Visibility.Collapsed;
            GlassMaterial.SetWallpaperSource(ShellRoot, null);
            GlassMaterial.SetWallpaperHost(ShellRoot, null);
            GlassMaterial.SetIsEnabled(ShellRoot, false);
            ShellRoot.Background = (Brush)FindResource("SyWindowFallback");
            return;
        }

        var isNewSource = !ReferenceEquals(WallpaperVideo.Source, source);
        if (isNewSource)
        {
            WallpaperVideo.Stop();
            WallpaperVideo.Source = source;
        }
        WallpaperVideo.Visibility = Visibility.Visible;
        WallpaperVideo.Opacity = opacity;
        if (isNewSource) WallpaperVideo.Play();

        // 视频模式下毛玻璃不对视频取样（MediaElement 渲染到中间位图会得到黑帧），
        // 玻璃面使用纯色 fallback tint；ShellRoot 透明让下层视频画面透出。
        GlassMaterial.SetIsEnabled(ShellRoot, false);
        GlassMaterial.SetWallpaperHost(ShellRoot, null);
        GlassMaterial.SetWallpaperSource(ShellRoot, null);
        ShellRoot.Background = Brushes.Transparent;
    }

    /// <summary>由 ModVideoBack 驱动的播放控制（游戏启动暂停、最小化暂停等）。</summary>
    public void ShellVideoPlay() => WallpaperVideo.Play();
    public void ShellVideoPause() => WallpaperVideo.Pause();
    public void ShellVideoStop()
    {
        WallpaperVideo.Stop();
        WallpaperVideo.Source = null;
        WallpaperVideo.Visibility = Visibility.Collapsed;
        WallpaperVideo.Position = TimeSpan.Zero;
        ShellRoot.Background = (Brush)FindResource("SyWindowFallback");
    }

    private void WallpaperVideo_MediaEnded(object sender, RoutedEventArgs e)
    {
        WallpaperVideo.Position = TimeSpan.Zero;
        WallpaperVideo.Play();
        VideoEnded?.Invoke();
    }

    /// <summary>视频播放到结尾时通知宿主（与旧版 MediaEnded 行为一致：从头循环）。</summary>
    public event Action? VideoEnded;

    public void SetMaterialFallback(Color color)
    {
        if (_fallbackColor == color) return;
        _fallbackColor = color;
        GlassMaterial.SetFallbackColor(ShellRoot, color);
    }

    #endregion

    #region State

    public void SetState(SymbioShellState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ApplyState(state, false);
    }

    private void UpdateLaunchProgress(SymbioShellState state, SymbioShellState previous, bool initial)
    {
        if (initial || previous.LaunchStatus != state.LaunchStatus) LaunchStatusText.Text = state.LaunchStatus;
        if (initial || previous.IsLaunching != state.IsLaunching)
            LaunchProgressPanel.Visibility = state.IsLaunching ? Visibility.Visible : Visibility.Collapsed;
        if (initial || previous.IsLaunching != state.IsLaunching || previous.LaunchProgress.HasValue != state.LaunchProgress.HasValue)
            LaunchProgressBar.IsIndeterminate = state.IsLaunching && state.LaunchProgress is null;
        if (!initial && previous.LaunchProgress == state.LaunchProgress) return;

        LaunchProgressBar.Value = Math.Clamp(state.LaunchProgress ?? 0, 0, 1);
        static double? Percent(double? progress) => progress.HasValue ? Math.Round(progress.Value * 100) : null;
        var percent = Percent(state.LaunchProgress);
        if (initial || percent != Percent(previous.LaunchProgress))
            LaunchPercentText.Text = percent is { } value ? $"{value}%" : string.Empty;
    }

    private void ApplyState(SymbioShellState state, bool initial)
    {
        var previous = _state;
        _state = state;
        if (!state.IsHome && Board.IsEditing) Board.SetEditing(false);
        Board.UpdateState(state);
        var pageChanged = initial || previous.Destination != state.Destination;
        var editionChanged = initial || previous.IsBedrock != state.IsBedrock;
        var homeChanged = initial || previous.IsHome != state.IsHome;
        var identityChanged = editionChanged || previous.AccountIdentity != state.AccountIdentity;
        var snap = initial || ((homeChanged || identityChanged) && ShouldSnap);

        // 切换子页时不重置正在运行的进场动画，也不重建无关的动态资源引用。
        if (homeChanged)
        {
            _sheetMotion.Retarget(state.IsHome ? 0 : 1, snap);
            ApplySheet(_sheetMotion.Value);
        }
        if (editionChanged)
        {
            if (!snap && state.IsHome)
            {
                _heroMotion.Snap(state.IsBedrock ? 1 : -1);
                _heroMotion.Retarget(0);
            }
            SetForeground(JavaButton, state.IsBedrock ? "SyTextSecondary" : "SyText");
            SetForeground(BedrockButton, state.IsBedrock ? "SyText" : "SyTextSecondary");
            JavaText.FontWeight = state.IsBedrock ? FontWeights.Normal : FontWeights.SemiBold;
            BedrockText.FontWeight = state.IsBedrock ? FontWeights.SemiBold : FontWeights.Normal;
            EditionBadgeText.Text = state.IsBedrock ? "基岩版" : "Java 版";
        }

        if (identityChanged)
        {
            if (snap) _accountFlip.Snap(1);
            else
            {
                _accountFadeFrom = AccountContent.Opacity;
                _accountFlip.Snap(0);
                _accountFlip.Retarget(1);
            }
        }
        else if (previous.AccountName != state.AccountName || previous.AccountDetail != state.AccountDetail ||
                 !ReferenceEquals(previous.AccountAvatar, state.AccountAvatar)) ApplyAccountFace(_accountFlip.Value);

        if (initial || previous.InstanceName != state.InstanceName || previous.InstanceDescription != state.InstanceDescription)
        {
            InstanceNameText.Text = string.IsNullOrWhiteSpace(state.InstanceName) ? "选择实例" : state.InstanceName;
            InstanceNameText.ToolTip = InstanceNameText.Text;
            InstanceDescriptionText.Text = state.InstanceDescription;
            InstanceDescriptionText.Visibility = string.IsNullOrWhiteSpace(state.InstanceDescription) ? Visibility.Collapsed : Visibility.Visible;
        }
        if (initial || !ReferenceEquals(previous.InstanceIcon, state.InstanceIcon))
            InstanceImage.Source = state.InstanceIcon ?? FallbackInstanceIcon();
        if (initial || previous.IsLaunching != state.IsLaunching || previous.HasInstance != state.HasInstance)
        {
            InstanceSettingsButton.IsEnabled = state.HasInstance && !state.IsLaunching;
            SelectInstanceButton.IsEnabled = !state.IsLaunching;
        }
        if (initial || previous.IsLaunching != state.IsLaunching || previous.CanCancelLaunch != state.CanCancelLaunch ||
            previous.CanLaunch != state.CanLaunch || previous.LaunchText != state.LaunchText)
        {
            var canCancel = state.IsLaunching && state.CanCancelLaunch;
            LaunchButton.IsEnabled = canCancel || (!state.IsLaunching && state.CanLaunch);
            LaunchButtonText.Text = canCancel ? "取消启动"
                : state.IsLaunching ? "正在启动"
                : string.IsNullOrWhiteSpace(state.LaunchText) ? "启动游戏" : state.LaunchText;
            LaunchIcon.Icon = canCancel ? "lucide/x" : "lucide/play";
            AutomationProperties.SetName(LaunchButton, LaunchButtonText.Text);
        }
        UpdateLaunchProgress(state, previous, initial);

        if (initial || previous.CanGoBack != state.CanGoBack)
            BackButton.Visibility = state.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
        if (initial || previous.PageTitle != state.PageTitle)
        {
            PageTitleText.Text = state.PageTitle;
            PageTitleText.Visibility = string.IsNullOrWhiteSpace(state.PageTitle) ? Visibility.Collapsed : Visibility.Visible;
        }
        if (pageChanged || previous.ShowSidebar != state.ShowSidebar || previous.SidebarWidth != state.SidebarWidth)
        {
            var showSidebar = state.ShowSidebar && state.SidebarWidth > 1;
            SidebarHost.Visibility = showSidebar ? Visibility.Visible : Visibility.Collapsed;
            SidebarHost.Width = showSidebar ? state.SidebarWidth : double.NaN;
            UpdateSheetHeaderLayout();
        }

        if (pageChanged)
        {
            for (var i = 0; i < _dockButtons.Length; i++)
            {
                var selected = i == (int)state.Destination;
                AutomationProperties.SetItemStatus(_dockButtons[i], selected ? "当前页面" : string.Empty);
            }
        }
        if (homeChanged || pageChanged || editionChanged) ScheduleLayout();
    }

    private ImageSource? FallbackInstanceIcon()
    {
        if (_fallbackInstanceIcon is not null) return _fallbackInstanceIcon;
        try
        {
            var image = new BitmapImage(new Uri("pack://application:,,,/Plain Craft Launcher 2;component/Images/Icons/NoIcon.png", UriKind.Absolute));
            image.Freeze();
            _fallbackInstanceIcon = image;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            // A missing fallback only leaves the icon frame empty.
        }

        return _fallbackInstanceIcon;
    }

    private void ApplyAccountFace(double value)
    {
        var progress = Math.Clamp(value, 0, 1);
        AccountContent.Opacity = progress < .5 ? _accountFadeFrom * (1 - 2 * progress) : 2 * progress - 1;
        if (progress < .5) return;
        if (_shownAccount is not { } shown || shown.AccountName != _state.AccountName ||
            shown.AccountDetail != _state.AccountDetail)
        {
            var accountName = string.IsNullOrWhiteSpace(_state.AccountName) ? "未登录" : _state.AccountName;
            AccountNameText.Text = accountName;
            AccountDetailText.Text = _state.AccountDetail;
            AccountDetailText.Visibility = string.IsNullOrWhiteSpace(_state.AccountDetail) ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(AccountChip, $"当前账号：{accountName}");
            AccountChip.ToolTip = "切换账号";
        }
        _shownAccount = _state;
        var avatar = _state.AccountAvatar;
        if (!ReferenceEquals(AccountAvatarImage.Source, avatar)) AccountAvatarImage.Source = avatar;
        var fallback = avatar is null ? Visibility.Visible : Visibility.Collapsed;
        if (AccountFallbackIcon.Visibility != fallback) AccountFallbackIcon.Visibility = fallback;
    }

    private static void SetForeground(Control control, string resourceKey) =>
        control.SetResourceReference(ForegroundProperty, resourceKey);

    #endregion

    #region Motion

    private void ApplySheet(double value)
    {
        // value may overshoot past 0/1 on the under-damped spring; scale and offset follow it, opacity is clamped.
        var p = Math.Clamp(value, 0, 1);
        SheetLayer.Opacity = Math.Clamp(value * 1.4, 0, 1);
        SheetTranslation.Y = SheetTravel * (1 - value);
        SheetScale.ScaleX = SheetScale.ScaleY = 1 - SheetDepth * (1 - value);
        SheetLayer.Visibility = !_state.IsHome || p > MotionTokens.VisibilityThreshold ? Visibility.Visible : Visibility.Hidden;
        SheetLayer.IsHitTestVisible = !_state.IsHome;

        // The launch card sinks back as the sheet rises, and springs up again on the way home.
        HomeLayer.Opacity = 1 - Math.Clamp(value * 1.4, 0, 1);
        HeroTranslation.Y = 20 * value;
        HeroScale.ScaleX = HeroScale.ScaleY = 1 - .04 * value;
        WidgetTranslation.Y = LeftWidgetTranslation.Y = ShouldSnap ? 0 : 14 * value;
        HomeLayer.Visibility = _state.IsHome || p < 1 - MotionTokens.VisibilityThreshold ? Visibility.Visible : Visibility.Hidden;
        HomeLayer.IsHitTestVisible = _state.IsHome;

        // The edition selector only applies to the home stage.
        EditionHost.Opacity = 1 - p;
        EditionHostTranslation.Y = -4 * p;
        EditionHost.IsHitTestVisible = _state.IsHome;
        EditionHost.Visibility = _state.IsHome || p < 1 - MotionTokens.VisibilityThreshold ? Visibility.Visible : Visibility.Hidden;
    }

    private void ApplyHeroContent(double value)
    {
        // value runs from ±1 (entering from the side of the chosen edition) to 0 (rest), overshooting a little.
        HeroContent.Opacity = 1 - Math.Min(1, Math.Abs(value) * 1.2);
        HeroContentTranslation.X = 26 * value;
        Board.Opacity = LeftBoard.Opacity = ShouldSnap ? 1 : HeroContent.Opacity;
        WidgetTranslation.X = LeftWidgetTranslation.X = ShouldSnap ? 0 : 18 * value;
    }

    private void InitializeDockIconMotion(Button button)
    {
        if (button.Content is not FrameworkElement icon) return;
        var scale = new ScaleTransform(1, 1);
        var offset = new TranslateTransform();
        icon.RenderTransformOrigin = new Point(.5, .5);
        icon.RenderTransform = new TransformGroup { Children = { scale, offset } };
        _dockAttraction.Add(button, (
            new SpringMotion(icon, 0, value => offset.X = value, MotionTokens.Press),
            new SpringMotion(icon, 0, value => offset.Y = value, MotionTokens.Press)));
        var motion = new SpringMotion(icon, 1, value => scale.ScaleX = scale.ScaleY = value, PressSpring);
        button.PreviewMouseLeftButtonDown += (_, _) => motion.Retarget(DockPressedScale, ShouldSnap);
        button.PreviewMouseLeftButtonUp += (_, _) => motion.Retarget(1, ShouldSnap);
        button.MouseLeave += (_, _) => motion.Retarget(1, ShouldSnap);
    }

    private void DockItems_MouseMove(object sender, MouseEventArgs e) => QueueDockPointer(e.GetPosition(DockItems));

    private void QueueDockPointer(Point pointer)
    {
        _dockPointer = pointer;
        // 高频鼠标可能在同一帧内送来多次坐标，只需处理最后一次。
        if (!_dockPointerClock.IsSubscribed) _dockPointerClock.Start(_applyDockPointer);
    }

    private void ApplyDockPointer(double _)
    {
        _dockPointerClock.Stop();
        UpdateDockAttraction(_dockPointer);
        RefreshDockLabel();
    }

    private void DockItems_MouseLeave(object sender, MouseEventArgs e) => ClearDockPointer();

    private void ClearDockPointer()
    {
        _dockPointerClock.Stop();
        UpdateDockAttraction(null);
        _hoveredDockButton = null;
        HideDockLabel();
    }

    private void RefreshDockLabel(bool layoutChanged = false)
    {
        Button? hovered = null;
        foreach (var button in _dockButtons)
        {
            if (!button.IsVisible || !button.IsMouseOver) continue;
            hovered = button;
            break;
        }
        if (hovered == _hoveredDockButton && !layoutChanged) return;
        _hoveredDockButton = hovered;
        if (hovered is not null) ShowDockLabel(hovered);
        else HideDockLabel();
    }

    private void UpdateDockAttraction(Point? pointer)
    {
        var snap = ShouldSnap;
        foreach (var (button, motion) in _dockAttraction)
        {
            var movement = new Vector();
            if (!snap && pointer is Point position && button.IsVisible)
            {
                // 只移动图标，按钮的悬停和点击区域保持稳定。
                var slot = LayoutInformation.GetLayoutSlot(button);
                var center = new Point(slot.Left + slot.Width / 2, slot.Top + slot.Height / 2);
                var delta = position - center;
                var strength = Math.Max(0, 1 - delta.Length / 56);
                movement = delta * (.40 * strength);
            }
            RetargetDockAxis(motion.X, movement.X, snap);
            RetargetDockAxis(motion.Y, movement.Y, snap);
        }
    }

    private static void RetargetDockAxis(SpringMotion motion, double target, bool snap)
    {
        if ((snap && motion.IsRunning) ||
            (target != motion.Target && (target == 0 || Math.Abs(target - motion.Target) >= .15)))
            motion.Retarget(target, snap);
    }

    private void ShowDockLabel(Button button)
    {
        var text = AutomationProperties.GetName(button);
        if (DockLabelText.Text != text)
        {
            DockLabelText.Text = text;
            DockLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        var center = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), DockLayer).X;
        var x = center - DockLabel.DesiredSize.Width / 2;
        if (!_labelPlaced || DockLabel.Opacity < .05)
        {
            _labelXMotion.Snap(x);
            _labelPlaced = true;
        }
        else if (_labelXMotion.Target != x) _labelXMotion.Retarget(x, ShouldSnap);
        if (_labelOpacityMotion.Target != 1) _labelOpacityMotion.Retarget(1, ShouldSnap);
    }

    private void HideDockLabel()
    {
        if (_labelOpacityMotion.Target != 0) _labelOpacityMotion.Retarget(0, ShouldSnap);
    }

    private void PlaceIndicators(bool immediate)
    {
        var button = _dockButtons[(int)_state.Destination];
        if (button.ActualWidth > 0 && button.Visibility == Visibility.Visible && DockIndicator.Parent is UIElement dockParent)
        {
            DockIndicator.Visibility = Visibility.Visible;
            var slot = LayoutInformation.GetLayoutSlot(button);
            var origin = DockItems.TranslatePoint(new Point(0, 0), dockParent).X;
            var x = origin + slot.Left + slot.Width / 2 - DockIndicator.Width / 2;
            _indicatorMotion.MoveTo(button, x, immediate);
        }
        else
        {
            DockIndicator.Visibility = Visibility.Hidden;
            _indicatorMotion.MoveTo(null, 0, true);
        }

        var item = _state.IsBedrock ? BedrockButton : JavaButton;
        if (item.ActualWidth > 0)
        {
            var left = item.TranslatePoint(new Point(item.ActualWidth / 2 - EditionPill.Width / 2, 0), EditionHost).X;
            _editionMotion.MoveTo(item, left, immediate);
        }
    }

    private void ScheduleLayout()
    {
        if (_layoutPending) return;
        _layoutPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _layoutPending = false;
            PlaceIndicators(ShouldSnap);
            if (_hoveredDockButton is not null) RefreshDockLabel(layoutChanged: true);
        }));
    }

    #endregion

    #region Input

    private void ShellRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source) return;
        if (IsWithin(source, PageContent) || IsWithin(source, SidebarHost) ||
            IsWithin(source, HostedPageHeader) || IsWithin(source, Board) || IsWithin(source, InlineHomepage) || IsWithin(source, LeftBoard) ||
            IsWithin(source, WidgetLibrary)) return;
        for (var item = source; item is not null && !ReferenceEquals(item, ShellRoot); item = Parent(item))
            if (item is ButtonBase or TextBoxBase) return;
        DragRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private static DependencyObject? Parent(DependencyObject item) =>
        item is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item);

    private static bool IsWithin(DependencyObject source, DependencyObject ancestor)
    {
        for (var item = source; item is not null; item = Parent(item))
            if (ReferenceEquals(item, ancestor)) return true;
        return false;
    }

    private void DockButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var index))
            NavigationRequested?.Invoke((SymbioDestination)index);
    }

    internal event Action<HomePlayHistory>? RecentRequested;

    private void UpdateHomeLayout()
    {
        var edit = Board.IsEditing;
        WidgetLibrary.Visibility = Visibility.Collapsed;
        WidgetCanvas.Visibility = WidgetTools.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
        HeroHost.Visibility = edit ? Visibility.Collapsed : Visibility.Visible;
        DockLayer.Visibility = edit && !DockDetached ? Visibility.Hidden : Visibility.Visible;
        LeftWidgetArea.Visibility = edit || LeftBoard.Children.Count > 0 ? Visibility.Visible : Visibility.Hidden;
        var top = edit ? 0 : DockAtTop ? InsideSheetTop : 8;
        LeftWidgetArea.Margin = new Thickness(20, top, 0, edit ? 0 : 6);
        WidgetArea.Margin = new Thickness(0, top, 20, edit ? 0 : HeroHost.Margin.Bottom - 6);
        HomeLayer.Margin = new Thickness(0, 0, 0, edit ? DetachedDockBand : 0);
        DrawWidgetSlots();
    }

    private void DrawWidgetSlots()
    {
        if (!Board.IsEditing || WidgetCanvas.ActualWidth <= 0) return;
        var columns = WidgetCanvas.ActualWidth < 2 * WidgetBoard.TwoColumnWidth ? 2 : 4;
        var rows = (int)Math.Ceiling(WidgetCanvas.ActualHeight / WidgetBoard.RowHeight);
        if (WidgetCanvas.ColumnDefinitions.Count == columns && WidgetCanvas.RowDefinitions.Count == rows) return;
        WidgetCanvas.Children.Clear();
        WidgetCanvas.ColumnDefinitions.Clear();
        WidgetCanvas.RowDefinitions.Clear();
        for (var column = 0; column < columns; column++) WidgetCanvas.ColumnDefinitions.Add(new ColumnDefinition());
        for (var row = 0; row < rows; row++)
        {
            WidgetCanvas.RowDefinitions.Add(new RowDefinition { Height = new GridLength(WidgetBoard.RowHeight) });
            for (var column = 0; column < columns; column++)
            {
                var slot = new Border { Margin = new Thickness(6), Opacity = .32 };
                slot.SetResourceReference(Border.CornerRadiusProperty, "SyRadiusOverlay");
                slot.SetResourceReference(Border.BackgroundProperty, "SyCardFill");
                Grid.SetRow(slot, row);
                Grid.SetColumn(slot, column);
                WidgetCanvas.Children.Add(slot);
            }
        }
    }

    private void AddWidget_Click(object sender, RoutedEventArgs e)
    {
        if (WidgetLibrary.IsVisible) WidgetLibrary.Visibility = Visibility.Collapsed;
        else OpenLibrary();
    }

    private void FinishEditing_Click(object sender, RoutedEventArgs e)
    {
        Board.SetEditing(false);
        if (!ShouldSnap) StaggeredEntrance.Play([HeroHost, LeftWidgetArea, WidgetArea], new Vector(0, 18));
    }

    private void OpenLibrary()
    {
        var entering = !Board.IsEditing;
        Board.SetEditing(true);
        WidgetLibrary.Visibility = Visibility.Visible;
        WidgetSearch.Clear();
        Board.ShowLibrary(WidgetFilters, LibraryCards, LibraryEmpty, LibraryScroll, WidgetLibrary, HomePlayHistory.Read());
        if (ShouldSnap) return;
        if (entering)
        {
            StaggeredEntrance.Play([WidgetTools, WidgetCanvas], new Vector(0, -14));
            StaggeredEntrance.Play([LeftWidgetArea, WidgetArea], new Vector(0, 16));
        }
        var lift = new TranslateTransform();
        WidgetLibrary.RenderTransform = lift;
        var duration = TimeSpan.FromMilliseconds(310);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        lift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(54, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        WidgetLibrary.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    private void WidgetSearch_Changed(object sender, TextChangedEventArgs e)
    {
        Board.FilterLibrary(WidgetSearch.Text);
    }

    private void CloseLibrary_Click(object sender, RoutedEventArgs e) => WidgetLibrary.Visibility = Visibility.Collapsed;
    private void UndoWidgets_Click(object sender, RoutedEventArgs e) => Board.Undo();
    private void OrganizeWidgets_Click(object sender, RoutedEventArgs e) => Board.Organize();
    private void ResetWidgets_Click(object sender, RoutedEventArgs e) => Board.ResetLayout();

    private void JavaButton_Click(object sender, RoutedEventArgs e) => EditionRequested?.Invoke(false);
    private void BedrockButton_Click(object sender, RoutedEventArgs e) => EditionRequested?.Invoke(true);

    private void LaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_state.IsLaunching) CancelRequested?.Invoke(this, EventArgs.Empty);
        else StartRequested?.Invoke(this, EventArgs.Empty);
    }

    private void SelectInstanceButton_Click(object sender, RoutedEventArgs e) => SelectInstanceRequested?.Invoke(this, EventArgs.Empty);
    private void InstanceSettingsButton_Click(object sender, RoutedEventArgs e) => InstanceSettingsRequested?.Invoke(this, EventArgs.Empty);
    private void AccountChip_Click(object sender, RoutedEventArgs e) => AccountRequested?.Invoke(this, EventArgs.Empty);
    private void BackButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);
    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => MinimizeRequested?.Invoke(this, EventArgs.Empty);
    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    #endregion
}
