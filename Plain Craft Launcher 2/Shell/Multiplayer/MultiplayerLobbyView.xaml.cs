using System.Windows;
using PCLLF.Wpf.Motion;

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

        if (!changed || !IsLoaded || !MotionPreferences.AllowsAnimation) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (ReferenceEquals(activeEditionView, nextView))
                SymbioMotion.EnterDepth(nextView, 14, .98, SymbioMotion.Pop);
            SymbioMotion.EnterDepth(LabModeHint, 4, .99, SymbioMotion.Pop);
        }));
    }
}
