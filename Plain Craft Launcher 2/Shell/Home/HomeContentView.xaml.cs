using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

public partial class HomeContentView : IRefreshable
{
    private HomepageWidget? requestedWidget;
    internal ContentControl HomepageHost => HomepageContentSlot;

    public HomeContentView()
    {
        InitializeComponent();
        Loaded += (_, _) => { JavaLaunchSession.LogChanged += RenderLog; RenderLog(); };
        Unloaded += (_, _) => JavaLaunchSession.LogChanged -= RenderLog;
        void RenderLog() => LabLog.Text = JavaLaunchSession.LogText;
        Loaded += (_, _) =>
        {
            ModSetup.LaunchLogVisibilityChanged += RefreshLaunchLogVisibility;
            Init();
        };
        Unloaded += (_, _) => ModSetup.LaunchLogVisibilityChanged -= RefreshLaunchLogVisibility;
    }

    void IRefreshable.Refresh()
    {
        PanBack.ScrollToHome();
        HomepageContent.RequestRefresh();
    }

    internal void RequestWidget(HomepageWidget? widget) => requestedWidget = widget;

    internal void RevealRequestedWidget()
    {
        if (requestedWidget is not { } widget) return;
        requestedWidget = null;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsLoaded || HomepageHost.Content is not CustomHomepageView homepage ||
                homepage.FindWidgetTarget(widget.Target) is not { IsVisible: true } section) return;

            if (section is WorkspaceCard { IsSwapped: true } card) card.IsSwapped = false;
            if (section is ExpandableSection { IsExpanded: false } expandable) expandable.IsExpanded = true;
            // 页面有自己的滚动容器，定位到目标板块的标题。
            var top = section.TranslatePoint(new Point(), PanMain).Y;
            PanBack.ScrollToVerticalOffset(Math.Max(0, top));
        }));
    }

    private void Init()
    {
        PanBack.ScrollToHome();
        PanScroll = PanBack; // 不知道为啥不能在 XAML 设置
        RefreshLaunchLogVisibility();
        RefreshCommunityHint();
    }

    private void RefreshLaunchLogVisibility() =>
        PanLog.Visibility = ModBase.modeDebug || States.UI.ShowLaunchLog ? Visibility.Visible : Visibility.Collapsed;

    // 普通来源说明沿用原状态键；恢复设置或快速返回页面时还原关闭动画留下的尺寸与交互状态。
    private void RefreshCommunityHint()
    {
        SymbioMotion.Reset(PanHint);
        PanHint.TriggerForceResize();
        PanHint.Opacity = 1d;
        PanHint.RenderTransform = null;
        PanHint.IsHitTestVisible = true;
        PanHint.Visibility = States.Hint.CEMessage
            ? Visibility.Visible
            : Visibility.Collapsed;
        LabHint1.Text = Lang.Text("Launch.Right.CommunityHint.Message");
    }

    // 关闭普通信息提示，不触发确认或身份问答。
    private void BtnHintClose_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        States.Hint.CEMessage = false;
        ModAnimation.AniDispose(PanHint, false);
    }
}
