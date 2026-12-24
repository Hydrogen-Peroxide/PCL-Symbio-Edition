using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PCL.Network;
using PCL.Core.App.Localization;

namespace PCL;

public partial class PageSpeedLeft
{
    private const int watcherInterval = 300;

    // 定时器任务
    private readonly Dictionary<ModLoader.LoaderBase, (MyCard Card, DownloadTaskRows Rows)> rightCards = new();

    // 初始化
    private bool isLoad;

    public PageSpeedLeft()
    {
        InitializeComponent();
        Loaded += Page_Loaded;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        // 进入时就刷新一次显示
        Watcher();

        // 如果在页面切换动画的 “上一页消失” 部分已经完成了下载，就直接尝试返回
        TryReturnToHome();

        if (isLoad)
            return;
        isLoad = true;

        // 监控定时器
        var timer = new DispatcherTimer { Interval = new TimeSpan(0, 0, 0, 0, watcherInterval) };
        timer.Tick += (_, _) => Watcher();
        timer.Start();

        // 非调试模式隐藏线程数
        if (!ModBase.modeDebug)
        {
            RowDefinitions[12].Height = new GridLength(0d);
            RowDefinitions[13].Height = new GridLength(0d);
            RowDefinitions[14].Height = new GridLength(0d);
            RowDefinitions[15].Height = new GridLength(0d);
        }
    }

    private void Watcher()
    {
        if (ModMain.frmMain.pageCurrent != FormMain.PageType.TaskManager)
            return;
        try
        {
            #region 更新左边栏

            if (!ModLoader.loaderTaskbar.Any())
            {
                // 无任务
                LabProgress.Text = Lang.Number(1d, "P0");
                LabSpeed.Text = ModBase.GetString(0) + "/s";
                LabFile.Text = Lang.Number(0, "N0");
                LabThread.Text = Lang.Number(0, "N0") + " / " + Lang.Number(ModNet.NetTaskThreadLimit, "N0");
            }
            else
            {
                // 有任务，输出基本信息
                var tasks = ModLoader.loaderTaskbar.Where(l => l.show).ToList(); // 筛选掉启动 MC 的任务（#6270）
                var rawPercent = tasks.Any()
                    ? ModBase.MathClamp(
                        tasks.Average(l => l.Progress),
                        0, 1)
                    : 1d;
                var predictText = Lang.Number(rawPercent, "P2");
                LabProgress.Text = rawPercent > 0.999999d ? Lang.Number(1d, "P0") : predictText;
                LabSpeed.Text = ModBase.GetString(ModNet.NetManager.Speed) + "/s";
                LabFile.Text = ModNet.NetManager.FileRemain < 0 ? "0*" : Lang.Number(ModNet.NetManager.FileRemain, "N0");
                LabThread.Text = Lang.Number(ModNet.NetManager.ThreadCount, "N0") + " / " +
                                 Lang.Number(ModNet.NetTaskThreadLimit, "N0");
            }
        }

        #endregion

        catch (Exception ex)
        {
            ModBase.Log(
                ex,
                "任务管理左栏监视出错",
                ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Speed.Error.OperationFailed"));
        }

        if (ModMain.frmSpeedRight is null || ModMain.frmSpeedRight.PanMain is null)
            return;
        try
        {
            foreach (var Loader in ModLoader.loaderTaskbar.ToList())
                TaskRefresh(Loader);
        }
        catch (Exception ex)
        {
            ModBase.Log(
                ex,
                "任务管理右栏监视出错",
                ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Speed.Error.OperationFailed"));
        }
    }

    public void TaskRefresh(ModLoader.LoaderBase loader)
    {
        if (loader is not ModLoader.LoaderCombo combo || !loader.show) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => TaskRefresh(loader));
            return;
        }

        try
        {
            if (loader.State is ModBase.LoadState.Finished or ModBase.LoadState.Aborted)
            {
                if (rightCards.Remove(loader, out var finished))
                    ModAnimation.AniDispose(finished.Card, true, _ => TryReturnToHome());
                return;
            }

            if (!rightCards.TryGetValue(loader, out var entry))
            {
                // 经典界面与宿主的程序集不同，不能由运行时 XAML 猜测 MyCard 的来源。
                var card = new MyCard { Title = loader.name, Margin = new Thickness(0, 0, 0, 15) };
                var rows = new DownloadTaskRows();
                var cancel = new MyIconButton
                {
                    Name = "BtnCancel",
                    SvgIcon = "lucide/x", Height = 25d, Width = 25d,
                    Margin = new Thickness(0d, 10d, 10d, 0d), LogoScale = 1.1d,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
                };
                cancel.Click += (_, _) =>
                {
                    if (!rightCards.Remove(loader)) return;
                    ModLoader.loaderTaskbar.Remove(loader);
                    ModAnimation.AniDispose(card, true, _ => TryReturnToHome());
                    ModBase.Log($"[Taskbar] 关闭任务管理卡片：{loader.name}，且移出任务列表");
                    ModBase.RunInThread(() => loader.Abort());
                };
                card.Children.Add(rows);
                card.Children.Add(cancel);
                ModMain.frmSpeedRight.PanMain.Children.Insert(0, card);
                entry = (card, rows);
                rightCards.Add(loader, entry);
            }

            if (loader.State == ModBase.LoadState.Failed)
                entry.Rows.ShowFailure(loader.Error?.ToString() ?? Lang.Text("Speed.Error.OperationFailed"));
            else
                entry.Rows.Refresh(combo.GetLoaderList());
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "刷新任务管理显示失败", ModBase.LogLevel.Feedback,
                userSummary: Lang.Text("Speed.Error.OperationFailed"));
        }
    }

    public void TaskRemove(ModLoader.LoaderBase loader)
    {
        ModBase.RunInUiWait(() =>
        {
            if (rightCards.Remove(loader, out var entry))
                ModMain.frmSpeedRight.PanMain.Children.Remove(entry.Card);
        });
    }

    /// <summary>
    ///     若没有任务，尝试返回主页。
    /// </summary>
    private void TryReturnToHome()
    {
        if (ModMain.frmSpeedRight.PanMain.Children.Count == 0 &&
            ModMain.frmMain.pageCurrent == FormMain.PageType.TaskManager) ModMain.frmMain.PageBack();
    }
}
