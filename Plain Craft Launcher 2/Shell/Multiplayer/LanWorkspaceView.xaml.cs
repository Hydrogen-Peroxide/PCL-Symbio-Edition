using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using PCL.Core.App.Localization;

namespace PCL;

public partial class LanWorkspaceView
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _busy;
    private bool _refreshing;
    private bool _startingService;
    private bool _runtimeFound;
    private int attachment;
    private string _roomCode = "";
    private string _address = "";

    public LanWorkspaceView()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            attachment++;
            _runtimeFound = ModTerracotta.IsInstalled();
            _timer.Start();
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            attachment++;
            _timer.Stop();
        };
    }

    /// <summary>当前玩家的名字，交给陶瓦用于在房间里标识自己。</summary>
    private static string? PlayerName => ModProfile.selectedProfile?.Username;

    /// <summary>玩家主动下载缺少的 Terracotta 联机文件。</summary>
    private async void BtnRuntime_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_busy || _runtimeFound) return;
        _busy = true;
        BarRuntime.Visibility = System.Windows.Visibility.Visible;
        BarRuntime.Value = 0;
        LabRuntime.Text = Lang.Text("Tools.Lan.Runtime.Downloading");
        SetButtons();

        var progress = new Progress<double>(value =>
        {
            BarRuntime.Value = value;
            LabRuntime.Text = Lang.Text("Tools.Lan.Runtime.DownloadingProgress", value * 100d);
        });

        try
        {
            _runtimeFound = await ModTerracotta.EnsureInstalledAsync(progress);
            if (_runtimeFound)
            {
                HintService.Hint(Lang.Text("Tools.Lan.Runtime.Downloaded"), HintType.Success);
                LabRuntime.Text = Lang.Text("Tools.Lan.Runtime.Ready");
                BarRuntime.Value = 1;
            }
            else
            {
                LabRuntime.Text = Lang.Text("Tools.Lan.Runtime.DownloadFailed");
            }
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Terracotta] 玩家下载联机文件失败", ModBase.LogLevel.Hint,
                userSummary: Lang.Text("Tools.Lan.Runtime.DownloadFailed"));
            LabRuntime.Text = Lang.Text("Tools.Lan.Runtime.DownloadFailed");
        }
        finally
        {
            _busy = false;
            BarRuntime.Visibility = _runtimeFound
                ? System.Windows.Visibility.Collapsed
                : System.Windows.Visibility.Visible;
            await RefreshAsync();
        }
    }

    private async void BtnStop_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        SetButtons();
        try
        {
            await ModTerracotta.StopAsync();
            HintService.Hint(Lang.Text("Tools.Lan.Stopped"));
        }
        finally
        {
            _busy = false;
            await RefreshAsync();
        }
    }

    private void BtnWeb_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var url = ModTerracotta.WebUrl;
        if (string.IsNullOrEmpty(url)) return;
        ModBase.OpenWebsite(url);
    }

    private async void BtnHost_Click(object sender, RoutedEventArgs e)
    {
        if (!IsMinecraftRunning())
        {
            HintService.Hint(Lang.Text("Tools.Lan.Host.Caption"), HintType.Info);
            return;
        }
        await EnterRoomAsync(true);
    }

    private static bool IsMinecraftRunning()
    {
        try
        {
            return Process.GetProcessesByName("javaw").Length > 0 ||
                   Process.GetProcessesByName("java").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private async void BtnJoin_Click(object sender, RoutedEventArgs e) => await EnterRoomAsync(false);

    private async void Room_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !BtnJoin.IsEnabled) return;
        e.Handled = true;
        await EnterRoomAsync(false);
    }

    private async Task EnterRoomAsync(bool host)
    {
        if (_busy || !(host ? BtnHost : BtnJoin).IsEnabled) return;
        var room = (host ? HostRoom.Text : TextRoom.Text).Trim();
        if (!host && room.Length == 0)
        {
            TextRoom.Focus();
            HintService.Hint(Lang.Text("Tools.Lan.RoomRequired"), HintType.Info);
            return;
        }

        _busy = true;
        SetButtons();
        try
        {
            if (!ModTerracotta.IsRunning)
            {
                _startingService = true;
                StatusRow.Visibility = Visibility.Visible;
                LabState.Text = Lang.Text("Tools.Lan.State.Starting");
                LabDetail.Text = "";
                await ModTerracotta.StartAsync();
                _startingService = false;
            }
            var success = host
                ? await ModTerracotta.HostAsync(room, PlayerName)
                : await ModTerracotta.JoinAsync(room, PlayerName);
            if (!success)
                HintService.Hint(Lang.Text(host ? "Tools.Lan.HostFailed" : "Tools.Lan.JoinFailed"), HintType.Error);
        }
        catch (Exception ex)
        {
            _runtimeFound = ModTerracotta.IsInstalled();
            var message = _startingService ? Lang.Text("Tools.Lan.StartFailed", ex.Message)
                : Lang.Text(host ? "Tools.Lan.HostFailed" : "Tools.Lan.JoinFailed");
            ModBase.Log(ex, "[Terracotta] 进入房间失败", ModBase.LogLevel.Hint, userSummary: message);
        }
        finally
        {
            _startingService = false;
            _busy = false;
            await RefreshAsync();
        }
    }

    private async void BtnCancelRoom_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        SetButtons();
        try
        {
            await ModTerracotta.ResetAsync();
        }
        finally
        {
            _busy = false;
            await RefreshAsync();
        }
    }

    /// <summary>拉取一次状态并刷新左右两栏。</summary>
    private async Task RefreshAsync()
    {
        // 上一次请求还没回来就跳过这一拍，避免状态请求堆积
        if (_refreshing || !IsLoaded) return;
        var version = attachment;
        _refreshing = true;
        try
        {
            var running = ModTerracotta.IsRunning;
            var state = running ? await ModTerracotta.GetStateAsync() : null;
            // 请求不通说明服务已经没了，回到未启动状态
            if (running && state is null) running = false;

            if (version != attachment || !IsLoaded || _startingService) return;
            var code = state?["state"]?.ToString() ?? string.Empty;
            LabState.Text = code switch
            {
                "host-scanning" => Lang.Text("Tools.Lan.State.Scanning"),
                "host-starting" => Lang.Text("Tools.Lan.State.HostStarting"),
                "host-ok" => Lang.Text("Tools.Lan.State.HostOk"),
                "guest-connecting" => Lang.Text("Tools.Lan.State.GuestConnecting"),
                "guest-starting" => Lang.Text("Tools.Lan.State.GuestStarting"),
                "guest-ok" => Lang.Text("Tools.Lan.State.GuestOk"),
                "exception" => Lang.Text("Tools.Lan.State.Exception"),
                "waiting" => Lang.Text("Tools.Lan.State.Ready"),
                _ => running ? Lang.Text("Tools.Lan.State.Ready") : Lang.Text("Tools.Lan.State.Stopped")
            };

            LabDetail.Text = code switch
            {
                "host-scanning" => Lang.Text("Tools.Lan.State.Scanning.Hint"),
                "guest-ok" => Lang.Text("Tools.Lan.State.GuestOk.Hint", state?["url"]?.ToString() ?? ""),
                "exception" => Lang.Text("Tools.Lan.State.Exception.Hint"),
                _ => running ? Lang.Text("Tools.Lan.State.Ready.Hint") : Lang.Text("Tools.Lan.State.Stopped.Hint")
            };

            var inRoom = running && code is not ("waiting" or "");
            var available = _runtimeFound || running;
            RoomEntryActions.Visibility = inRoom ? Visibility.Collapsed : Visibility.Visible;
            ActiveRoom.Visibility = inRoom ? Visibility.Visible : Visibility.Collapsed;
            StatusRow.Visibility = ModTerracotta.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            BtnStop.Visibility = StatusRow.Visibility;
            BtnStop.IsEnabled = !_busy;
            BtnWeb.IsEnabled = running;
            BtnHost.IsEnabled = BtnJoin.IsEnabled = available && !inRoom && !_busy;
            BtnCancelRoom.IsEnabled = inRoom && !_busy;
            CardRuntime.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
            BtnRuntime.IsEnabled = !available && !_busy;

            UpdateLobby(state, running);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void SetButtons()
    {
        BtnStop.IsEnabled = false;
        BtnHost.IsEnabled = false;
        BtnJoin.IsEnabled = false;
        BtnCancelRoom.IsEnabled = false;
        BtnRuntime.IsEnabled = false;
    }

    private void UpdateLobby(JsonObject? state, bool running)
    {
        var code = state?["state"]?.ToString() ?? string.Empty;
        _roomCode = state?["room"]?.ToString() ?? string.Empty;
        _address = state?["url"]?.ToString() ?? string.Empty;

        if (!string.IsNullOrEmpty(_roomCode) && code is "host-ok" or "host-starting")
        {
            LabRoomCode.Text = _roomCode;
            LabRoomHint.Text = Lang.Text("Tools.Lan.Lobby.RoomHint");
        }
        else if (!string.IsNullOrEmpty(_address) && code is "guest-ok")
        {
            LabRoomCode.Text = _address;
            LabRoomHint.Text = Lang.Text("Tools.Lan.Lobby.AddressHint");
        }
        else if (!running)
        {
            LabRoomCode.Text = Lang.Text("Tools.Lan.Lobby.None");
            LabRoomHint.Text = Lang.Text("Tools.Lan.Lobby.None.Hint");
        }
        else if (code == "host-scanning")
        {
            LabRoomCode.Text = Lang.Text("Tools.Lan.Lobby.Scanning");
            LabRoomHint.Text = Lang.Text("Tools.Lan.State.Scanning.Hint");
        }
        else
        {
            LabRoomCode.Text = Lang.Text("Tools.Lan.Lobby.Idle");
            LabRoomHint.Text = Lang.Text("Tools.Lan.Lobby.Idle.Hint");
        }

        BtnCopyCode.IsEnabled = !string.IsNullOrEmpty(_roomCode);
        BtnCopyAddress.IsEnabled = !string.IsNullOrEmpty(_address);
    }

    private void BtnCopyCode_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_roomCode)) return;
        ModBase.ClipboardSet(_roomCode);
        HintService.Hint(Lang.Text("Tools.Lan.Copied", _roomCode), HintType.Success);
    }

    private void BtnCopyAddress_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_address)) return;
        ModBase.ClipboardSet(_address);
        HintService.Hint(Lang.Text("Tools.Lan.Copied", _address), HintType.Success);
    }
}
