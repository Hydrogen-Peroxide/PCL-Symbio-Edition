using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PCL;

/// <summary>统一的联机大厅，负责在 Java（陶瓦）与基岩版（PaperConnect）之间切换。</summary>
public partial class MultiplayerLobbyView
{
    private readonly LanWorkspaceView javaView;
    private readonly PaperConnectWorkspaceView bedrockView;
    private FrameworkElement? activeEditionView;

    public MultiplayerLobbyView(bool initialBedrock)
    {
        InitializeComponent();
        javaView = new LanWorkspaceView();
        bedrockView = new PaperConnectWorkspaceView();
        SelectEdition(initialBedrock);
    }

    private void BtnJava_Click(object sender, RoutedEventArgs e) => SelectEdition(false);

    private void BtnBedrock_Click(object sender, RoutedEventArgs e) => SelectEdition(true);

    private void SelectEdition(bool bedrock)
    {
        var nextView = bedrock ? (FrameworkElement)bedrockView : javaView;
        var changed = !ReferenceEquals(activeEditionView, nextView);
        activeEditionView = nextView;
        ContentHost.Content = nextView;
        BtnJava.ColorType = bedrock ? SymbioButton.ColorState.Normal : SymbioButton.ColorState.Highlight;
        BtnBedrock.ColorType = bedrock ? SymbioButton.ColorState.Highlight : SymbioButton.ColorState.Normal;
        LabModeHint.Text = bedrock
            ? "基岩版使用 PaperConnect。开房前请先在 Minecraft 世界中选择「对局域网开放」。"
            : "Java 版使用陶瓦联机。开房前请先启动 Minecraft 并进入世界。";

        if (!changed || !IsLoaded) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (!ReferenceEquals(activeEditionView, nextView)) return;

            var transform = new TranslateTransform(0, 10);
            ContentHost.Opacity = 0;
            ContentHost.RenderTransform = transform;
            ContentHost.RenderTransformOrigin = new Point(.5, .08);

            var duration = new Duration(TimeSpan.FromMilliseconds(220));
            var storyboard = new Storyboard();
            var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = new QuadraticEase() };
            var rise = new DoubleAnimation(10, 0, duration) { EasingFunction = new QuadraticEase() };
            Storyboard.SetTarget(fade, ContentHost);
            Storyboard.SetTargetProperty(fade, new PropertyPath(UIElement.OpacityProperty));
            Storyboard.SetTarget(rise, transform);
            Storyboard.SetTargetProperty(rise, new PropertyPath(TranslateTransform.YProperty));
            storyboard.Children.Add(fade);
            storyboard.Children.Add(rise);
            storyboard.Completed += (_, _) => ContentHost.RenderTransform = null;
            storyboard.Begin();
        }));
    }
}
