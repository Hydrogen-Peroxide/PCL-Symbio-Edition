using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PCL.Core.App.Localization;
using PCLLF.Wpf.Motion;

namespace PCL;

public partial class HomepageWidgetsView : UserControl
{
    private const int PageSize = 4;
    private const double PageTravel = 28;
    private const double PageViewportHeight = 168;
    private int page;
    private DispatcherOperation? queuedEntrance;

    internal event Action<HomepageWidget?>? OpenRequested;

    public HomepageWidgetsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => RenderPage();
        Unloaded += (_, _) => CancelEntrance();
        RenderPage();
    }

    private void RenderPage(int direction = 0)
    {
        if (DataContext is not HomepagePreview preview)
        {
            CancelEntrance();
            Visibility = Visibility.Collapsed;
            WidgetItems.ItemsSource = null;
            return;
        }

        Visibility = Visibility.Visible;
        SourceTitle.Text = preview.Title;
        var pages = Math.Max(1, (preview.Widgets.Count + PageSize - 1) / PageSize);
        // 为两行卡片留出固定空间，最后一页项目较少时页眉也不会跳动。
        WidgetItems.MinHeight = pages > 1 ? PageViewportHeight : 0;
        page = Math.Clamp(page, 0, pages - 1);
        var previousWidgets = WidgetItems.ItemsSource as HomepageWidget[] ?? [];
        var widgets = preview.Widgets.Skip(page * PageSize).Take(PageSize).ToArray();
        if (!previousWidgets.SequenceEqual(widgets))
        {
            WidgetItems.ItemsSource = widgets;
            if (widgets.Length == 0) CancelEntrance();
            else if (direction != 0 || previousWidgets.Length == 0) QueueEntrance(direction);
        }
        Pager.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        PreviousButton.IsEnabled = page > 0;
        NextButton.IsEnabled = page < pages - 1;
        PageNumber.Text = Lang.Text("Launch.Homepage.Widgets.Page", Lang.Number(page + 1), Lang.Number(pages));
    }

    private void QueueEntrance(int direction)
    {
        CancelEntrance();
        if (!MotionPreferences.AllowsAnimation) return;

        // 容器生成前先隐藏新一页，避免出现在终点后再跳回动画起点。
        WidgetItems.Opacity = 0;
        queuedEntrance = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            queuedEntrance = null;
            WidgetItems.Opacity = 1;
            if (!IsLoaded || !IsVisible || ModAnimation.AniExitsAnyControl()) return;

            var items = Enumerable.Range(0, WidgetItems.Items.Count)
                .Select(WidgetItems.ItemContainerGenerator.ContainerFromIndex).OfType<UIElement>();
            var offset = direction == 0 ? new Vector(0, StaggeredEntrance.Rise) : new Vector(direction * PageTravel, 0);
            StaggeredEntrance.Play(direction < 0 ? items.Reverse() : items, offset);
        }));
    }

    private void CancelEntrance()
    {
        queuedEntrance?.Abort();
        queuedEntrance = null;
        WidgetItems.Opacity = 1;
    }

    private void PreviousPage(object sender, RoutedEventArgs e)
    {
        page--;
        RenderPage(-1);
        if (!PreviousButton.IsEnabled) NextButton.Focus();
    }

    private void NextPage(object sender, RoutedEventArgs e)
    {
        page++;
        RenderPage(1);
        if (!NextButton.IsEnabled) PreviousButton.Focus();
    }

    private void OpenHomepage(object sender, RoutedEventArgs e) => OpenRequested?.Invoke(null);

    private void OpenWidget(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: HomepageWidget widget }) OpenRequested?.Invoke(widget);
    }
}
