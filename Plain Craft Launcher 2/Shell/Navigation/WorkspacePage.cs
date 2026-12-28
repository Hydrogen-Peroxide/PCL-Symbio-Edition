using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using PCL.Core.App.Localization;
using PCLLF.Wpf.Motion;
using static PCL.ModLoader;

namespace PCL;

public class WorkspacePage : AdornerDecorator
{
    public static readonly DependencyProperty PanScrollProperty = DependencyProperty.Register(
        nameof(PanScroll), typeof(System.Windows.Controls.ScrollViewer), typeof(WorkspacePage));
    public System.Windows.Controls.ScrollViewer? PanScroll
    {
        get => (System.Windows.Controls.ScrollViewer?)GetValue(PanScrollProperty);
        set => SetValue(PanScrollProperty, value);
    }

    private readonly PageLifecycle lifecycle;
    private readonly Dictionary<DispatcherTimer, Action> timers = new();
    private long transition;
    public WorkspacePhase PageState => lifecycle.State;
    public event Action? PageEnter;
    public event Action? PageExit;

    // 进场期间以整页位图代替真实控件树合成，落位后立即切回。捕捉失败只影响该次动画。
    private Image? entranceBitmap;
    private FrameworkElement? entranceSource;

    protected virtual bool UseEntranceBitmap => true;

    public WorkspacePage() => lifecycle = new(() => pageLoader?.State, Render, Schedule, Cancel);

    private void Cancel()
    {
        transition++;
        foreach (var timer in timers.Keys)
        {
            timer.Stop();
            timer.Tick -= OnTimerTick;
        }
        timers.Clear();
        EndEntranceBitmap();
    }

    private void Schedule(int ms, Action completed)
    {
        // 状态落位和位图撤销的时机不同，两者都必须能执行。
        var scheduled = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(1, ms))
        };
        timers.Add(scheduled, completed);
        scheduled.Tick += OnTimerTick;
        scheduled.Start();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (sender is not DispatcherTimer scheduled) return;
        scheduled.Stop();
        scheduled.Tick -= OnTimerTick;
        if (timers.Remove(scheduled, out var completed)) completed();
    }

    private void Render(bool entering, PageSection[] sections)
    {
        var elements = sections.Select(section => section switch
        {
            PageSection.Common => panAlways,
            PageSection.Loader => panLoader,
            _ => panContent ?? Child as FrameworkElement
        }).OfType<FrameworkElement>().Distinct().ToArray();
        if (entering) TriggerEnterAnimation(elements);
        else TriggerExitAnimation(elements);
    }

    public void PageOnEnter() { PageEnter?.Invoke(); lifecycle.Enter(); }
    public void PageOnExit() { PageExit?.Invoke(); lifecycle.Leave(); }
    internal void DetachFromWorkspace()
    {
        PageExit?.Invoke();
        PageOnForceExit();
    }
    public void PageOnContentExit() => lifecycle.ReplaceContent();
    public void PageOnForceExit()
    {
        lifecycle.Detach();
        foreach (var element in new[] { panAlways, panLoader, panContent ?? Child as FrameworkElement }.OfType<FrameworkElement>())
        {
            SymbioMotion.Reset(element);
            element.Visibility = Visibility.Collapsed;
        }
    }

    #region 加载器

    private ModLoader.LoaderBase pageLoader;
    private Func<object>? pageLoaderInputInvoke;
    private LoadingIndicator? pageLoaderUi;
    private FrameworkElement panLoader;
    private FrameworkElement panContent;
    private FrameworkElement? panAlways;
    private bool pageLoaderAutoRun;

    // 初始化
    /// <summary>
    ///     表明页面存在需要在后台执行的加载器。
    /// </summary>
    /// <param name="loaderUi">LoadingIndicator 控件。</param>
    /// <param name="panLoader">LoadingIndicator 控件对应的卡片。</param>
    /// <param name="panContent">加载结束后出现的内容容器。</param>
    /// <param name="panAlways">无论是否在加载总是要显示的容器。可以为 Nothing。</param>
    /// <param name="realLoader">在工作线程执行的加载器。</param>
    /// <param name="finishedInvoke">当加载器执行完成，在 UI 线程触发的 UI 初始化事件。</param>
    public void PageLoaderInit(LoadingIndicator loaderUi, FrameworkElement panLoader, FrameworkElement panContent,
        FrameworkElement? panAlways, ModLoader.LoaderBase realLoader, Action<ModLoader.LoaderBase>? finishedInvoke = null,
        Func<object>? inputInvoke = null, bool autoRun = true)
    {
        // 初始化参数
        this.panLoader = panLoader;
        this.panContent = panContent;
        this.panAlways = panAlways;
        pageLoader = realLoader;
        pageLoaderUi = loaderUi;
        pageLoaderInputInvoke = inputInvoke;
        pageLoaderAutoRun = autoRun;
        // 添加结束 Invoke
        if (finishedInvoke is not null)
            realLoader.PreviewFinish += _ => Dispatcher.Invoke(() =>
            {
                // 退场时先让加载器完成，保留结果渲染直到页面可以安全更新。
                if (!lifecycle.TryDeferUntilExit(() =>
                    {
                        try
                        {
                            finishedInvoke(realLoader);
                        }
                        catch (Exception ex)
                        {
                            ModBase.Log(ex, $"初始化加载器 {realLoader.name} 的页面内容失败", ModBase.LogLevel.Feedback,
                                userSummary: Lang.Text("Application.Loader.Error.OperationFailed"));
                        }
                    }))
                    finishedInvoke(realLoader);
            });
        realLoader.OnStateChangedUi += (loader, newState, oldState) =>
            ModBase.RunInUi(() => lifecycle.LoaderChanged(newState, oldState));
        // 隐藏 UI
        panLoader.Visibility = Visibility.Collapsed;
        panContent.Visibility = Visibility.Collapsed;
        panAlways?.Visibility = Visibility.Collapsed;
        // 初次运行加载器
        if (pageLoaderAutoRun)
        {
            if (pageLoader is ModLoader.LoaderTask task)
            {
                task.Start(task.StartGetInputNoType(null, pageLoaderInputInvoke));
            }
            else
            {
                object? input = null;
                if (pageLoaderInputInvoke is not null)
                    input = pageLoaderInputInvoke();
                pageLoader.Start(input);
            }
        }

        if (pageLoader.State == ModBase.LoadState.Finished && finishedInvoke is not null)
            ModBase.RunInUiWait(() => finishedInvoke(realLoader)); // 加载器已提前完成，直接触发事件
        // 设置加载环
        pageLoaderUi.State = realLoader;
        pageLoaderUi.Click += (_, _) =>
        {
            if (realLoader.State == ModBase.LoadState.Failed) PageLoaderRestart();
        }; // 点击重试事件
    }

    // 重试
    public void PageLoaderRestart(object input = null, bool isForceRestart = true) // 由外部调用的重试
    {
        if (!pageLoaderAutoRun)
            return;
        if (pageLoader is LoaderTask task)
        {
            pageLoader.Start(task.StartGetInputNoType(input, pageLoaderInputInvoke), isForceRestart);
        }
        else
        {
            if (input is null && pageLoaderInputInvoke is not null)
                input = pageLoaderInputInvoke();
            pageLoader.Start(input, isForceRestart);
        }
    }

    #endregion

    private void TriggerEnterAnimation(params FrameworkElement[] elements)
    {
        foreach (var element in elements.OfType<StackPanel>()) (element as SettingsGroupPanel ?? FindGroupPanel(element))?.Regroup();
        var animated = new List<UIElement>();
        foreach (var element in elements)
        {
            if (element is null) continue;
            element.Visibility = Visibility.Visible;
            SymbioMotion.Reset(element);
            element.Opacity = 1d;
            VisitControls(element, Prepare, includeCollapsed: true);
        }

        void Prepare(FrameworkElement control, bool visible)
        {
            // 切回缓存页时，折叠项也要清除离场状态，但不能参与本次进场。
            if (!control.IsHitTestVisible) control.IsHitTestVisible = true;
            if (control.Opacity != 1d) control.Opacity = 1d;
            if (control.RenderTransform is TranslateTransform) control.RenderTransform = null;
            if (!visible) return;
            if (control is ProminentAction extraButton) extraButton.Show = true;
            else animated.Add(control);
        }

        BeginEntranceBitmap(elements);
        if (entranceBitmap is null) SymbioMotion.Stagger(animated);
        var finish = (int)Math.Ceiling(SymbioMotion.StaggerDuration(animated.Count).TotalMilliseconds);
        Schedule(finish, lifecycle.Entered);
        if (entranceBitmap is not null) Schedule(finish + 80, EndEntranceBitmap);
    }

    private static SettingsGroupPanel? FindGroupPanel(System.Windows.DependencyObject root)
    {
        var queue = new Queue<System.Windows.DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is SettingsGroupPanel panel) return panel;
            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        return null;
    }

    private void BeginEntranceBitmap(FrameworkElement[] elements)
    {
        if (!UseEntranceBitmap || !MotionPreferences.AllowsAnimation || Child is not FrameworkElement target) return;
        // 刚切换可见性的区域要等布局完成，否则捕捉到的可能还是加载提示或空白。
        if (!target.IsLoaded || !target.IsVisible || !target.IsMeasureValid || !target.IsArrangeValid ||
            target.ActualWidth < 40 || target.ActualHeight < 40 ||
            elements.Any(element => !element.IsVisible || !element.IsMeasureValid || !element.IsArrangeValid)) return;
        if (target is System.Windows.Controls.ScrollViewer { ScrollableHeight: > 40 }) return; // 长页首屏外的内容无法一次捕捉
        try
        {
            double dpi = VisualTreeHelper.GetDpi(target).DpiScaleX;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(target.ActualWidth * dpi), (int)Math.Ceiling(target.ActualHeight * dpi),
                96 * dpi, 96 * dpi, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(target);
            bitmap.Freeze();
            var image = new Image { Source = bitmap, Stretch = Stretch.None, IsHitTestVisible = false };
            entranceSource = target;
            entranceBitmap = image;
            Child = image;
            SymbioMotion.EnterPage(image, 9, .99, SymbioMotion.PageEntrance, cache: true);
        }
        catch
        {
            // 捕捉失败不影响切页，只放弃这一次位图进场。
            EndEntranceBitmap();
        }
    }

    private void EndEntranceBitmap()
    {
        if (entranceBitmap is null) return;
        var image = entranceBitmap;
        entranceBitmap = null;
        var source = entranceSource;
        entranceSource = null;
        if (ReferenceEquals(Child, image)) Child = source;
        SymbioMotion.Reset(image);
    }

    // 退出动画：the whole page drifts up a little, shrinks and fades on a quick spring (LF page exit)
    private void TriggerExitAnimation(params FrameworkElement[] elements)
    {
        var realElements = elements.Where(e => e is not null).ToList();
        foreach (var element in realElements)
        foreach (var control in GetAllAnimControls(element))
            if (control is ProminentAction extraButton)
                extraButton.Show = false;
            else
                control.IsHitTestVisible = false;

        var ticket = transition;
        if (realElements.Count == 0) { lifecycle.Exited(); return; }
        int remaining = realElements.Count;
        foreach (var element in realElements)
            SymbioMotion.ExitDepth(element, -8, .98, () =>
            {
                if (ticket != transition) return;
                element.Visibility = Visibility.Collapsed;
                if (--remaining == 0) lifecycle.Exited();
            });
    }

    /// <summary>
    ///     禁用页面切换动画的控件列表。
    /// </summary>
    public List<FrameworkElement> disabledPageAnimControls = new();

    /// <summary>
    ///     遍历获取所有需要生成动画的控件。
    /// </summary>
    internal IEnumerable<FrameworkElement> GetAllAnimControls(FrameworkElement element, bool ignoreInvisibility = false)
    {
        var allControls = new List<FrameworkElement>();
        VisitControls(element, (control, _) => allControls.Add(control), ignoreInvisibility);
        return allControls;
    }

    private void VisitControls(FrameworkElement element, Action<FrameworkElement, bool> visit,
        bool includeCollapsed, bool visible = true)
    {
        visible &= element.Visibility != Visibility.Collapsed;
        if (!includeCollapsed && !visible) return;

        if (element is WorkspaceCard or SettingsCard or SettingsExpander or SymbioNotice or ProminentAction
            or TextBlock or SymbioButton or ShellStylePicker)
        {
            if (!disabledPageAnimControls.Contains(element)) visit(element, visible);
        }
        else if (element is ContentControl { Content: FrameworkElement content })
        {
            VisitControls(content, visit, includeCollapsed, visible);
        }
        else if (element is Panel panel)
        {
            var children = panel.Children;
            for (int i = 0; i < children.Count; i++)
                if (children[i] is FrameworkElement child)
                    VisitControls(child, visit, includeCollapsed, visible);
        }
    }
}
