using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using PCL.Core.App.Localization;
using PCL.Core.Link.McPing;
using PCL.Core.Link.McPing.Model;
using PCL.Core.Minecraft;
using PCL.Core.UI;

namespace PCL;

public partial class ServerStatusView : Grid
{
    private const string fallbackImageUri =
        "pack://application:,,,/Plain Craft Launcher 2;component/Images/Icons/DefaultServer.png";

    private static readonly DependencyProperty AddressProperty = DependencyProperty.Register(nameof(Address),
        typeof(string), typeof(ServerStatusView), new PropertyMetadata(string.Empty, OnAddressChanged));

    public ServerStatusView()
    {
        InitializeComponent();
    }

    private bool widget;
    private bool online;
    private bool showDescription;

    internal void UseWidgetLayout(string address)
    {
        widget = true;
        VerticalAlignment = VerticalAlignment.Center;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SetRowSpan(ImgServerLogo, 2);
        ImgServerLogo.Margin = new Thickness(0, 0, 10, 0);
        var host = new TextBlock
        {
            Text = address, FontSize = 14, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 4)
        };
        host.SetResourceReference(TextBlock.ForegroundProperty, "SyText");
        SetColumn(host, 1);
        Children.Add(host);
        SetRow(LabServerDesc, 1);
        LabServerDesc.FontSize = 13;
        LabServerDesc.TextWrapping = TextWrapping.NoWrap;
        LabServerDesc.TextTrimming = TextTrimming.CharacterEllipsis;
        LabServerDesc.Margin = new Thickness(0);
        SetRow(ServerMetrics, 1);
        SetColumn(ServerMetrics, 1);
        ServerMetrics.Visibility = Visibility.Collapsed;
        ServerMetrics.Orientation = Orientation.Horizontal;
        ServerMetrics.HorizontalAlignment = HorizontalAlignment.Left;
        ServerMetrics.Margin = new Thickness(0);
        LabServerPlayer.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        LabServerLatency.Margin = new Thickness(8, 0, 0, 0);
        SetRow(MotdRenderer, 2);
        SetColumn(MotdRenderer, 0);
        SetColumnSpan(MotdRenderer, 2);
        MotdRenderer.Width = double.NaN;
        MotdRenderer.Height = 42;
        MotdRenderer.ClipToBounds = true;
        MotdRenderer.Margin = new Thickness(0, 10, 0, 0);
        SetWidgetSize(default);
    }

    internal void SetWidgetSize(Size size)
    {
        showDescription = size.Height >= 115 && size.Width >= 300;
        ImgServerLogo.Width = ImgServerLogo.Height = size.Width < 180 ? 34 : showDescription ? 54 : 42;
        MotdRenderer.Visibility = online && showDescription ? Visibility.Visible : Visibility.Collapsed;
    }

    public string Address
    {
        get => (string)(GetValue(AddressProperty));
        set => SetValue(AddressProperty, value);
    }

    private static void OnAddressChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var server = (ServerStatusView)d;
        d.Dispatcher.BeginInvoke(new Func<Task>(() => server.UpdateServerInfoAsync(e.NewValue?.ToString())));
    }

    public async Task UpdateServerInfoAsync(string address)
    {
        if (address is null)
            return;
        address = address.Replace("：", ":");
        // 预先重置UI状态
        if (widget)
        {
            online = false;
            ServerMetrics.Visibility = MotdRenderer.Visibility = Visibility.Collapsed;
            LabServerDesc.Visibility = Visibility.Visible;
            LabServerDesc.ToolTip = null;
            LabServerDesc.SetResourceReference(TextBlock.ForegroundProperty, "SyTextSecondary");
        }
        else LabServerDesc.Foreground = Brushes.White;
        LabServerDesc.Text = Lang.Text("Tools.ServerQuery.State.Querying");
        LabServerPlayer.Text = "-/-";
        LabServerPlayer.ToolTip = null;
        LabServerLatency.Text = string.Empty;
        ImageLoaderHelper.SetFallbackImage(ImgServerLogo, fallbackImageUri);

        try
        {
            // 获取可达地址（DNS解析）
            var addr = await ServerAddressResolver.GetResolvedServerAddressAsync(address);

            // Ping服务器
            using (var query = McPingServiceFactory.CreateService(addr.Host, addr.Ip, addr.Port))
            {
                var ret = await query.PingAsync();

                if (ret is null) throw new Exception(Lang.Text("Tools.ServerQuery.State.NoInfo"));

                // 处理服务器图标
                await ImageLoaderHelper.SetServerLogoAsync(ret.Favicon, ImgServerLogo);

                // 更新UI
                UpdateServerStatus(ret);
            }
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[ServerStatusView] 信息查询失败");
            var message = Lang.Text("Tools.ServerQuery.Error.UnableToConnect", ex.Message);
            if (widget)
            {
                LabServerDesc.Text = Lang.Text("Widgets.ServerUnavailable");
                LabServerDesc.ToolTip = message;
                LabServerDesc.SetResourceReference(TextBlock.ForegroundProperty, "SyCritical");
            }
            else
            {
                LabServerDesc.Text = message;
                LabServerDesc.Foreground = Brushes.Red;
            }
            ImageLoaderHelper.SetFallbackImage(ImgServerLogo, fallbackImageUri);
        }
    }

    private void UpdateServerStatus(McPingResult ret)
    {
        // 延迟颜色判断
        var latencyColor = ret.Latency < 150 ? "a" : ret.Latency < 400 ? "6" : "c";

        // 更新描述
        LabServerDesc.Text = Lang.Text("Tools.ServerQuery.Title.MinecraftServer");
        MotdRenderer.RenderMotd(ret.Description, false, 2, 14);
        MotdRenderer.RenderCanvas();

        // 更新玩家信息
        LabServerPlayer.Text = $"{ret.Players.Online}/{ret.Players.Max}";
        ModStyle.MinecraftFormatter.SetColorfulTextLab($"§{latencyColor}{ret.Latency}ms", LabServerLatency, false);

        // 玩家列表提示
        if (ret.Players.Samples is not null && ret.Players.Samples.Any())
        {
            LabServerPlayer.ToolTip = string.Join("\r\n", ret.Players.Samples.Select(x => x.Name));
            ToolTipService.SetPlacement(LabServerPlayer, PlacementMode.Mouse);
        }
        if (widget)
        {
            online = true;
            LabServerDesc.Visibility = Visibility.Collapsed;
            ServerMetrics.Visibility = Visibility.Visible;
            MotdRenderer.Visibility = showDescription ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
