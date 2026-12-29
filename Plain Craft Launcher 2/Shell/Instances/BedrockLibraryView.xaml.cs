using System.Windows;
using System.Windows.Controls;
using PCL.Core.App;
using PCL.Core.App.Localization;

namespace PCL;

public partial class BedrockLibraryView : IRefreshable
{
    private readonly Dictionary<string, SelectionRow> _items = [];
    private int _scanGeneration;
    private string? _versionsPath;
    private List<BedrockLocalInstance> _instances = [];

    public BedrockLibraryView()
    {
        InitializeComponent();
        SearchBox.HintText = Lang.Text("Select.Instance.Search.Hint");
        SearchBox.TextChanged += (_, _) => RenderInstances();
        Loaded += (_, _) =>
        {
            BedrockLaunchSession.Current.LibraryChanged += RefreshInstances;
            RefreshInstances();
        };
        Unloaded += (_, _) => BedrockLaunchSession.Current.LibraryChanged -= RefreshInstances;
    }

    public void Refresh()
    {
        Folders.RefreshFolders();
        RefreshInstances();
    }

    /// <summary>
    ///     重建实例列表：与 Java 版一致，按通道分组为带数量的卡片，并支持搜索。
    /// </summary>
    private async void RefreshInstances()
    {
        var generation = ++_scanGeneration;
        var root = ModBedrockInstance.VersionsDirectory;
        if (_versionsPath != root)
        {
            _versionsPath = root;
            _items.Clear();
            _instances.Clear();
            PanInstances.Children.Clear();
        }

        List<BedrockLocalInstance> instances;
        try
        {
            instances = await Task.Run(() => ModBedrockInstance.GetInstances(root)
                .Select(item => item with { Name = ModBedrockInstance.GetDisplayName(root, item.Id, item.Name) }).ToList());
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Bedrock] 读取实例列表失败", ModBase.LogLevel.Debug);
            return;
        }
        if (!IsLoaded || generation != _scanGeneration) return;

        var configured = Config.Launch.BedrockSelectedVersion;
        var current = instances.FirstOrDefault(item => item.Id.Equals(configured, StringComparison.OrdinalIgnoreCase))
                      ?? instances.FirstOrDefault();
        ModBedrockInstance.SelectedVersionId = current?.Id ?? "";
        if (_instances.SequenceEqual(instances) && PanInstances.Children.Count > 0)
        {
            foreach (var (id, row) in _items)
                if (row.Checked != (id == current?.Id)) row.SetChecked(id == current?.Id, false, false);
            return;
        }
        _instances = instances;
        RenderInstances();
    }

    private void RenderInstances()
    {
        if (PanInstances == null) return;
        _items.Clear();
        PanInstances.Children.Clear();
        if (_instances.Count == 0)
        {
            PanInstances.Children.Add(CreateEmptyText(Lang.Text("Bedrock.Select.NoInstances"), true));
            return;
        }

        var keyword = (SearchBox.Text ?? "").Trim();
        var matches = _instances.Where(item => item.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            item.Name?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true ||
            item.Version?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true).ToLookup(item => item.Channel);

        foreach (var channel in new[] { "release", "preview", "beta" })
        {
            var group = matches[channel].ToList();
            if (group.Count != 0) PanInstances.Children.Add(BuildChannelCard(channel, group));
        }

        if (PanInstances.Children.Count == 0)
            PanInstances.Children.Add(CreateEmptyText(Lang.Text("Bedrock.Select.NoMatch"), false));
    }

    private WorkspaceCard BuildChannelCard(string channel, List<BedrockLocalInstance> versions)
    {
        var content = new StackPanel { Tag = "install", Margin = new Thickness(15, 36, 15, 0) };
        void Install(StackPanel stack)
        {
            foreach (var game in versions)
            {
                var details = new List<string> { ChannelLabel(channel), Lang.Text(game.IsGdk ? "Bedrock.Select.Gdk" : "Bedrock.Select.Uwp") };
                if (!string.IsNullOrEmpty(game.Version) && game.Version != game.Name) details.Add(game.Version);
                if (game.IsPackageOnly) details.Add(Lang.Text("Bedrock.Local.Tag.Downloaded"));
                var item = new SelectionRow
                {
                    Title = game.Name ?? game.Id,
                    Info = string.Join(" · ", details),
                    ToolTip = game.Package ?? game.Directory,
                    Logo = LogoFor(game, channel),
                    Type = SelectionRow.CheckType.CheckBox,
                    Height = 46,
                    Tag = game.Id
                };
                item.Click += (_, args) =>
                {
                    args.Handled = true;
                    SelectVersion(game.Id);
                };
                _items[game.Id] = item;
                stack.Children.Add(item);
                if (game.Id == ModBedrockInstance.SelectedVersionId) item.SetChecked(true, false, false);
            }
        }

        var card = new WorkspaceCard
        {
            Title = $"{ChannelLabel(channel)}  ({versions.Count})",
            Margin = new Thickness(0, 0, 0, 8),
            SwapControl = content,
            InstallMethod = Install
        };
        card.Children.Add(content);
        card.StackInstall();
        return card;
    }

    private static UIElement CreateEmptyText(string text, bool withPath)
    {
        var panel = new StackPanel();
        var hint = new TextBlock
        {
            Text = text,
            Margin = new Thickness(6, 12, 6, 0),
            FontSize = 12.5d,
            TextWrapping = TextWrapping.Wrap
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        panel.Children.Add(hint);

        if (withPath)
        {
            var pathHint = new TextBlock
            {
                Text = ModBedrockInstance.VersionsDirectory,
                Margin = new Thickness(6, 6, 6, 0),
                FontSize = 11.5d,
                TextWrapping = TextWrapping.Wrap
            };
            pathHint.SetResourceReference(TextBlock.ForegroundProperty, "SyTextTertiary");
            panel.Children.Add(pathHint);
        }

        return panel;
    }

    /// <summary>选中实例：同时写入配置，启动按钮与左右页面都跟随它。</summary>
    private void SelectVersion(string versionId)
    {
        ModBedrockInstance.SelectedVersionId = versionId;
        BedrockLaunchSession.Current.SelectVersion(versionId);
        // 点一下就让左侧状态和右侧「当前实例」跟着变，不用等确定
        ModMain.frmMain.RefreshShell();
        // 与 Java 版一致：选完实例直接回主页，不用再手动返回
        ModMain.frmMain.PageBack();
    }

    private static string ChannelLabel(string channel) => channel switch
    {
        "preview" => Lang.Text("Download.Bedrock.Channel.Preview"),
        "beta" => Lang.Text("Download.Bedrock.Channel.Beta"),
        _ => Lang.Text("Download.Bedrock.Channel.Release")
    };

    private static string LogoFor(BedrockLocalInstance game, string channel) =>
        BedrockInstanceIcon.GetPath(ModBedrockInstance.VersionsDirectory, game.Id) ?? LogoFor(channel);

    private static string LogoFor(string channel) => channel switch
    {
        "preview" => ModBase.pathImage + "Blocks/CommandBlock.png",
        "beta" => ModBase.pathImage + "Blocks/GoldBlock.png",
        _ => ModBase.pathImage + "Blocks/Grass.png"
    };
}
