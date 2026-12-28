using System.Windows;

namespace PCL;

/// <summary>统一的联机大厅，负责在 Java（陶瓦）与基岩版（PaperConnect）之间切换。</summary>
public partial class MultiplayerLobbyView
{
    private readonly LanWorkspaceView javaView;
    private readonly PaperConnectWorkspaceView bedrockView;
    private FrameworkElement? activeEditionView;

    internal MultiplayerLobbyView()
    {
        InitializeComponent();
        javaView = new LanWorkspaceView();
        bedrockView = new PaperConnectWorkspaceView();
    }

    public MultiplayerLobbyView(bool initialBedrock) : this() => SelectEdition(initialBedrock);

    internal void EnsureInitialEdition(bool bedrock)
    {
        if (activeEditionView is null) SelectEdition(bedrock);
    }

    internal static (FrameworkElement View, Action<bool> SelectEdition) CreateForLegacy(bool initialBedrock)
    {
        var lobby = new MultiplayerLobbyView(initialBedrock);
        lobby.EditionTabs.Visibility = Visibility.Collapsed;
        lobby.Margin = new Thickness(0, 10, 0, 0);
        return (lobby, lobby.SelectEdition);
    }

    private void BtnJava_Click(object sender, RoutedEventArgs e) => SelectEdition(false);

    private void BtnBedrock_Click(object sender, RoutedEventArgs e) => SelectEdition(true);

    private void SelectEdition(bool bedrock)
    {
        var nextView = bedrock ? (FrameworkElement)bedrockView : javaView;
        var changed = !ReferenceEquals(activeEditionView, nextView);
        activeEditionView = nextView;
        ContentHost.Content = nextView;
        BtnJava.IsChecked = !bedrock;
        BtnBedrock.IsChecked = bedrock;
        if (changed) LobbyScroll.ScrollToTop();

        if (!changed || !IsLoaded) return;
        SymbioMotion.Reset(ContentHost);
        SymbioMotion.EnterDepth(ContentHost, 8, 1, SymbioMotion.Pop);
    }
}
